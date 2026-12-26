using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.RPC.Models;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.Services;

public class DecredListener(
    EventAggregator eventAggregator,
    InvoiceRepository invoiceRepository,
    DecredRpcProvider rpcProvider,
    PaymentMethodHandlerDictionary handlers,
    PaymentService paymentService,
    ILogger<DecredListener> logger) : EventHostedServiceBase(eventAggregator, logger)
{
    // dcrwallet caps a request at 4 MB; a thousand addresses is about 40 kB.
    const int AddressesPerRequest = 1000;

    // Matches BTCPay Server's default MaxTrackedConfirmation (6) so settled
    // payments on long-lived pending invoices stop generating DB writes every block.
    internal const int MaxTrackedConfirmations = 6;

    // Stopwatch timestamp of the most recent scan's start.
    long _lastScanStarted = long.MinValue;

    protected override void SubscribeToEvents()
    {
        Subscribe<DecredEvent>();
        Subscribe<DecredRpcProvider.DecredDaemonStateChange>();
    }

    protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
    {
        switch (evt)
        {
            case DecredRpcProvider.DecredDaemonStateChange stateChange:
                if (rpcProvider.IsAvailable(stateChange.CryptoCode))
                    await UpdateAnyPendingPayments(stateChange.CryptoCode, cancellationToken);
                break;

            case DecredEvent poll:
                // Events are handled one at a time, so re-checks requested while
                // a scan is running queue up behind it. A scan that started after
                // a request was made already covers it; running the backlog one
                // by one would only fall further behind.
                if (poll.RequestedAt > _lastScanStarted)
                    await UpdateAnyPendingPayments(poll.CryptoCode, cancellationToken);
                break;
        }
    }

    async Task UpdateAnyPendingPayments(string cryptoCode, CancellationToken cancellationToken)
    {
        _lastScanStarted = Stopwatch.GetTimestamp();

        var walletClient = rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null) return;

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var invoices = await invoiceRepository.GetMonitoredInvoices(pmi, cancellationToken);
        var monitored = invoices
            .Select(invoice => (Invoice: invoice, Address: invoice.GetPaymentPrompt(pmi)?.Destination))
            .Where(m => m.Address != null)
            .ToList();
        if (monitored.Count == 0) return;

        ILookup<string, ListTransactionsEntry> received;
        bool isComplete;
        try
        {
            (received, isComplete) = await GetReceivedByAddress(walletClient,
                monitored.Select(m => m.Address!).Distinct().ToArray(), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Error fetching {CryptoCode} transactions for {Count} monitored invoices",
                cryptoCode, monitored.Count);
            return;
        }

        var pendingUpdates = new List<(string InvoiceId, PaymentEntity Payment)>();

        foreach (var (invoice, address) in monitored)
        {
            try
            {
                var groups = received[address!]
                    .Where(t => !string.IsNullOrEmpty(t.TxId))
                    .GroupBy(t => t.TxId!)
                    .ToList();

                var prompt = invoice.GetPaymentPrompt(pmi);
                var existingByTxId = groups.Count > 0 || isComplete
                    ? IndexPaymentsByTxId(invoice, pmi)
                    : null;
                var requiredConfirmations = prompt != null
                    ? DecredPaymentPromptDetails.RequiredConfirmations(
                        prompt.Details?.ToObject<DecredPaymentPromptDetails>(),
                        invoice.SpeedPolicy)
                    : 1;

                var seenTxIds = new HashSet<string>();
                // One entry per output: sum outputs of the same transaction paying
                // this address so the payment is not undercounted.
                foreach (var group in groups)
                {
                    seenTxIds.Add(group.Key);
                    var first = group.First();
                    if (prompt != null)
                    {
                        await HandlePaymentDataCore(cryptoCode, pmi, invoice, prompt,
                            requiredConfirmations, existingByTxId!, pendingUpdates,
                            group.Key, group.Sum(t => t.Amount), first.Confirmations, first.Time);
                    }
                }

                // When listaddresstransactions returned the complete set of wallet
                // transactions for this address, any previously accounted payment
                // absent from the reply was evicted or double-spent.
                if (isComplete && existingByTxId != null)
                {
                    var evicted = FindEvictedPaymentsFromIndex(existingByTxId, seenTxIds);
                    foreach (var payment in evicted)
                        pendingUpdates.Add((invoice.Id, payment));
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Error updating payments for invoice {InvoiceId}", invoice.Id);
            }
        }

        if (pendingUpdates.Count > 0)
        {
            await FlushPaymentUpdatesAsync(
                pendingUpdates,
                paymentService.UpdatePayments,
                evt => EventAggregator.Publish(evt),
                logger,
                cancellationToken);
        }
    }

    internal static async Task FlushPaymentUpdatesAsync(
        List<(string InvoiceId, PaymentEntity Payment)> pendingUpdates,
        Func<List<PaymentEntity>, Task> updatePayments,
        Action<InvoiceNeedUpdateEvent> publishUpdate,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (pendingUpdates.Count == 0)
            return;

        try
        {
            await updatePayments(pendingUpdates.Select(u => u.Payment).ToList());
            var notified = new HashSet<string>();
            foreach (var (invoiceId, _) in pendingUpdates)
            {
                if (notified.Add(invoiceId))
                    publishUpdate(new InvoiceNeedUpdateEvent(invoiceId));
            }
            return;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Batched payment update failed for {Count} payment(s); falling back to per-payment updates",
                pendingUpdates.Count);
        }

        var fallbackNotified = new HashSet<string>();
        foreach (var (invoiceId, payment) in pendingUpdates)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                await updatePayments([payment]);
                if (fallbackNotified.Add(invoiceId))
                    publishUpdate(new InvoiceNeedUpdateEvent(invoiceId));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Error updating payment {PaymentId} for invoice {InvoiceId}",
                    payment.Id, invoiceId);
            }
        }
    }

    // Fetches what the wallet received on the given addresses, keyed by address.
    // dcrwallet walks its whole transaction history for each
    // listaddresstransactions call, so all addresses go in one request rather
    // than one request per invoice. Returns isComplete=true only when every
    // address-scoped chunk returned a non-null reply, and false if any chunk
    // returned null or fell back to the truncated listtransactions window.
    internal static async Task<(ILookup<string, ListTransactionsEntry> Received, bool IsComplete)> GetReceivedByAddress(
        JsonRpcClient walletClient, string[] addresses, CancellationToken cancellationToken)
    {
        var received = new List<ListTransactionsEntry>();
        try
        {
            var isComplete = true;
            foreach (var chunk in addresses.Chunk(AddressesPerRequest))
            {
                var txs = await walletClient.ListAddressTransactionsAsync(chunk, cancellationToken);
                if (txs == null)
                {
                    isComplete = false;
                    continue;
                }

                // The reply lists every output of each matching transaction, so
                // a transaction paying addresses in two chunks comes back in
                // both. Keeping only this chunk's addresses counts it once.
                var wanted = chunk.ToHashSet();
                received.AddRange(txs.Where(t =>
                    t.Category == "receive" && t.Address != null && wanted.Contains(t.Address)));
            }
            return (received.ToLookup(t => t.Address!), isComplete);
        }
        catch (JsonRpcException ex) when (ex.Code == -32601)
        {
            // Wallet does not support listaddresstransactions; fall back to its most
            // recent transactions, fetched once for all addresses.
            received.Clear();
            var wanted = addresses.ToHashSet();
            var txs = await walletClient.ListTransactionsAsync("*", 1000, 0, cancellationToken);
            if (txs != null)
                received.AddRange(txs.Where(t =>
                    t.Category == "receive" && t.Address != null && wanted.Contains(t.Address)));
            return (received.ToLookup(t => t.Address!), false);
        }
    }

    internal static Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)> IndexPaymentsByTxId(
        InvoiceEntity invoice, PaymentMethodId pmi)
    {
        var map = new Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)>();
        foreach (var payment in invoice.GetPayments(false))
        {
            if (payment.PaymentMethodId != pmi)
                continue;
            var data = payment.Details?.ToObject<DecredLikePaymentData>();
            if (!string.IsNullOrEmpty(data?.TransactionId))
                map.TryAdd(data.TransactionId, (payment, data));
        }
        return map;
    }

    static List<PaymentEntity> FindEvictedPaymentsFromIndex(
        Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)> indexed,
        ISet<string> seenTxIds)
    {
        var evicted = new List<PaymentEntity>();
        foreach (var (txId, entry) in indexed)
        {
            if (!entry.Entity.Accounted)
                continue;
            if (!seenTxIds.Contains(txId))
            {
                entry.Entity.Status = PaymentStatus.Unaccounted;
                evicted.Add(entry.Entity);
            }
        }
        return evicted;
    }

    internal static List<PaymentEntity> FindEvictedPayments(
        InvoiceEntity invoice, PaymentMethodId pmi, ISet<string> seenTxIds)
    {
        return FindEvictedPaymentsFromIndex(IndexPaymentsByTxId(invoice, pmi), seenTxIds);
    }

    internal static long CapTrackedConfirmations(long confirmations, int requiredConfirmations) =>
        confirmations < 0
            ? confirmations
            : Math.Min(confirmations, Math.Max(requiredConfirmations, MaxTrackedConfirmations));

    internal async Task HandlePaymentDataCore(string cryptoCode, PaymentMethodId pmi, InvoiceEntity invoice,
        PaymentPrompt prompt, int requiredConfirmations,
        Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)> existingByTxId,
        List<(string InvoiceId, PaymentEntity Payment)> pendingUpdates,
        string txId, decimal amount, long confirmations, long time)
    {
        if (!handlers.TryGetValue(pmi, out var handler))
            return;

        var trackedConfirmations = CapTrackedConfirmations(confirmations, requiredConfirmations);
        var paymentData = new DecredLikePaymentData
        {
            TransactionId = txId,
            ConfirmationCount = trackedConfirmations,
            Address = prompt.Destination
        };

        var status = GetPaymentStatusForRequiredConfirmations(confirmations, requiredConfirmations);

        if (existingByTxId.TryGetValue(txId, out var existingEntry))
        {
            var existing = existingEntry.Entity;
            var existingData = existingEntry.Data;
            if (existingData.ConfirmationCount != trackedConfirmations ||
                existing.Status != status ||
                existing.Value != amount)
            {
                existing.Value = amount;
                existing.UpdateAmounts();
                existing.Status = status;
                existing.Details = JToken.FromObject(paymentData);
                existingByTxId[txId] = (existing, paymentData);
                pendingUpdates.Add((invoice.Id, existing));
            }
            return;
        }

        // Never record a conflicted/invalidated transaction as a new payment.
        if (status == PaymentStatus.Unaccounted)
            return;

        var newPayment = new PaymentData
        {
            Id = $"{txId}#{prompt.Destination}",
            Created = time > 0 ? DateTimeOffset.FromUnixTimeSeconds(time) : DateTimeOffset.UtcNow,
            Status = status,
            Amount = amount,
            Currency = cryptoCode
        };
        newPayment.Set(invoice, handler, paymentData);

        var payment = await paymentService.AddPayment(newPayment);
        if (payment != null)
        {
            existingByTxId[txId] = (payment, paymentData);
            // Notify BTCPayServer that a payment was received so it updates the invoice status
            var updatedInvoice = payment.InvoiceEntity ?? await invoiceRepository.GetInvoice(invoice.Id);
            EventAggregator.Publish(new InvoiceEvent(updatedInvoice, InvoiceEvent.ReceivedPayment)
                { Payment = payment });
            EventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));

            logger.LogInformation(
                "Payment detected for invoice {InvoiceId}: {Amount} {CryptoCode}, tx {TxId}, {Confirmations} confirmations",
                invoice.Id, amount, cryptoCode, txId, confirmations);
        }
    }

    internal static PaymentStatus GetPaymentStatus(long confirmations, PaymentPrompt prompt, InvoiceEntity invoice)
    {
        var promptDetails = prompt.Details?.ToObject<DecredPaymentPromptDetails>();
        var requiredConfirmations =
            DecredPaymentPromptDetails.RequiredConfirmations(promptDetails, invoice.SpeedPolicy);

        return GetPaymentStatusForRequiredConfirmations(confirmations, requiredConfirmations);
    }

    static PaymentStatus GetPaymentStatusForRequiredConfirmations(long confirmations, int requiredConfirmations)
    {
        if (confirmations < 0)
            return PaymentStatus.Unaccounted;

        return confirmations >= requiredConfirmations
            ? PaymentStatus.Settled
            : PaymentStatus.Processing;
    }
}
