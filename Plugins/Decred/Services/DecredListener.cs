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
                // by one would only fall further behind. Re-check availability so
                // a queued event never scans an unsynced wallet and evicts payments.
                if (poll.RequestedAt > _lastScanStarted && rpcProvider.IsAvailable(poll.CryptoCode))
                    await UpdateAnyPendingPayments(poll.CryptoCode, cancellationToken);
                break;
        }
    }

    internal static string[] GetInvoiceAddresses(InvoiceEntity invoice, PaymentMethodId pmi)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (invoice.Addresses != null)
        {
            foreach (var (entryPmi, address) in invoice.Addresses)
            {
                if (entryPmi == pmi && !string.IsNullOrEmpty(address))
                    set.Add(address);
            }
        }

        var destination = invoice.GetPaymentPrompt(pmi)?.Destination;
        if (!string.IsNullOrEmpty(destination))
            set.Add(destination);

        return set.ToArray();
    }

    async Task UpdateAnyPendingPayments(string cryptoCode, CancellationToken cancellationToken)
    {
        _lastScanStarted = Stopwatch.GetTimestamp();

        var walletClient = rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null) return;

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var invoices = await invoiceRepository.GetMonitoredInvoices(pmi, cancellationToken);
        var monitored = invoices
            .Select(invoice => (Invoice: invoice, Addresses: GetInvoiceAddresses(invoice, pmi)))
            .Where(m => m.Addresses.Length > 0)
            .ToList();
        if (monitored.Count == 0) return;

        ILookup<string, ListTransactionsEntry> received;
        bool isComplete;
        try
        {
            var allAddresses = monitored
                .SelectMany(m => m.Addresses)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            (received, isComplete) = await GetReceivedByAddress(
                walletClient, allAddresses, cancellationToken, logger);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Error fetching {CryptoCode} transactions for {Count} monitored invoices",
                cryptoCode, monitored.Count);
            return;
        }

        var pendingUpdates = new List<(string InvoiceId, PaymentEntity Payment)>();

        foreach (var (invoice, addresses) in monitored)
        {
            try
            {
                List<ListTransactionsEntry>? entries = null;
                foreach (var address in addresses)
                {
                    foreach (var tx in received[address])
                    {
                        if (!string.IsNullOrEmpty(tx.TxId) && tx.Amount > 0m)
                            (entries ??= []).Add(tx);
                    }
                }

                // Fast path: nothing received and reply wasn't complete enough for eviction checks.
                if (entries == null && !isComplete)
                    continue;

                var existingByKey = IndexPaymentsByKey(invoice, pmi);
                if (entries == null)
                {
                    if (existingByKey.Count > 0)
                    {
                        var evictedOnly = FindEvictedPaymentsFromIndex(existingByKey, new HashSet<string>(StringComparer.Ordinal));
                        foreach (var payment in evictedOnly)
                            pendingUpdates.Add((invoice.Id, payment));
                    }
                    continue;
                }

                var prompt = invoice.GetPaymentPrompt(pmi);
                var promptDetails = prompt?.Details != null && handlers.TryGetValue(pmi, out var h)
                    ? h.ParsePaymentPromptDetails(prompt.Details) as DecredPaymentPromptDetails
                    : prompt?.Details?.ToObject<DecredPaymentPromptDetails>();
                var requiredConfirmations = prompt != null
                    ? DecredPaymentPromptDetails.RequiredConfirmations(promptDetails, invoice.SpeedPolicy)
                    : 2;

                var groups = entries
                    .GroupBy(t => (TxId: t.TxId!, Address: t.Address!))
                    .ToList();

                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                // One entry per output: sum outputs of the same transaction paying
                // each invoice address so multi-output payments are not undercounted.
                foreach (var group in groups)
                {
                    var key = MakePaymentKey(group.Key.TxId, group.Key.Address);
                    seenKeys.Add(key);
                    var first = group.First();
                    var totalAmount = group.Sum(t => t.Amount);
                    if (prompt != null && totalAmount > 0m)
                    {
                        await HandlePaymentDataCore(cryptoCode, pmi, invoice, prompt,
                            requiredConfirmations, existingByKey, pendingUpdates,
                            group.Key.TxId, totalAmount, first.Confirmations, first.Time,
                            group.Key.Address);
                    }
                }

                // When listaddresstransactions returned the complete set of wallet
                // transactions for all monitored addresses, any previously accounted
                // payment absent from the reply was evicted or double-spent.
                if (isComplete && existingByKey.Count > 0)
                {
                    var evicted = FindEvictedPaymentsFromIndex(existingByKey, seenKeys);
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
    // listaddresstransactions call, so all addresses go in batches rather
    // than one request per invoice. Oversized chunks are bisected automatically,
    // and isolated chunk failures mark isComplete=false without aborting other
    // chunks. Returns isComplete=true only when every chunk succeeded with a
    // non-null reply.
    internal static async Task<(ILookup<string, ListTransactionsEntry> Received, bool IsComplete)> GetReceivedByAddress(
        JsonRpcClient walletClient, string[] addresses, CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        var received = new List<ListTransactionsEntry>();
        try
        {
            var isComplete = true;
            var succeededChunks = 0;
            Exception? lastError = null;

            foreach (var chunk in addresses.Chunk(AddressesPerRequest))
            {
                var (chunkComplete, chunkSucceeded, chunkError) = await FetchChunkWithBisectionAsync(
                    walletClient, chunk, received, cancellationToken, logger);
                if (!chunkComplete)
                    isComplete = false;
                succeededChunks += chunkSucceeded;
                if (chunkError != null)
                    lastError = chunkError;
            }

            if (succeededChunks == 0 && lastError != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastError).Throw();

            return (received.ToLookup(t => t.Address!), isComplete);
        }
        catch (JsonRpcException ex) when (ex.IsRpcError && ex.Code == -32601)
        {
            // Wallet does not support listaddresstransactions; fall back to its most
            // recent transactions, fetched once for all addresses.
            received.Clear();
            var wanted = addresses.ToHashSet(StringComparer.Ordinal);
            var txs = await walletClient.ListTransactionsAsync("*", 1000, 0, cancellationToken);
            if (txs != null)
            {
                received.AddRange(txs.Where(t =>
                    t.Category == "receive" && t.Amount > 0m &&
                    t.Address != null && wanted.Contains(t.Address)));
            }
            return (received.ToLookup(t => t.Address!), false);
        }
    }

    static async Task<(bool IsComplete, int SucceededChunks, Exception? LastError)> FetchChunkWithBisectionAsync(
        JsonRpcClient walletClient, string[] chunk, List<ListTransactionsEntry> received,
        CancellationToken cancellationToken, ILogger? logger)
    {
        try
        {
            var txs = await walletClient.ListAddressTransactionsAsync(chunk, cancellationToken);
            if (txs == null)
                return (false, 1, null);

            // The reply lists every output of each matching transaction, so
            // a transaction paying addresses in two chunks comes back in
            // both. Keeping only this chunk's addresses counts it once.
            var wanted = chunk.ToHashSet(StringComparer.Ordinal);
            received.AddRange(txs.Where(t =>
                t.Category == "receive" && t.Amount > 0m &&
                t.Address != null && wanted.Contains(t.Address)));
            return (true, 1, null);
        }
        catch (JsonRpcException ex) when (ex.IsRpcError && ex.Code == -32601)
        {
            throw;
        }
        catch (JsonRpcException ex) when (ex.IsResponseTooLarge && chunk.Length > 1)
        {
            var mid = chunk.Length / 2;
            var left = await FetchChunkWithBisectionAsync(
                walletClient, chunk[..mid], received, cancellationToken, logger);
            var right = await FetchChunkWithBisectionAsync(
                walletClient, chunk[mid..], received, cancellationToken, logger);
            return (
                left.IsComplete && right.IsComplete,
                left.SucceededChunks + right.SucceededChunks,
                right.LastError ?? left.LastError);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex,
                "Failed to fetch listaddresstransactions for chunk of {Count} address(es); continuing remaining chunks",
                chunk.Length);
            return (false, 0, ex);
        }
    }

    internal static string MakePaymentKey(string txId, string? address) =>
        string.IsNullOrEmpty(address) ? txId : $"{txId}#{address}";

    internal static Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)> IndexPaymentsByKey(
        InvoiceEntity invoice, PaymentMethodId pmi)
    {
        var map = new Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)>(StringComparer.Ordinal);
        foreach (var payment in invoice.GetPayments(false))
        {
            if (payment.PaymentMethodId != pmi)
                continue;
            var data = payment.Details?.ToObject<DecredLikePaymentData>();
            if (string.IsNullOrEmpty(data?.TransactionId))
                continue;

            var address = !string.IsNullOrEmpty(data.Address) ? data.Address : payment.Destination;
            var key = MakePaymentKey(data.TransactionId, address);
            map.TryAdd(key, (payment, data));
        }
        return map;
    }

    internal static List<PaymentEntity> FindEvictedPaymentsFromIndex(
        Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)> indexed,
        ISet<string> seenKeys)
    {
        var evicted = new List<PaymentEntity>();
        foreach (var (key, entry) in indexed)
        {
            if (!entry.Entity.Accounted)
                continue;
            if (!seenKeys.Contains(key))
            {
                entry.Entity.Status = PaymentStatus.Unaccounted;
                var updatedData = new DecredLikePaymentData
                {
                    TransactionId = entry.Data.TransactionId,
                    ConfirmationCount = -1,
                    Address = entry.Data.Address
                };
                entry.Entity.Details = JToken.FromObject(updatedData);
                evicted.Add(entry.Entity);
            }
        }
        return evicted;
    }

    internal static long CapTrackedConfirmations(long confirmations, int requiredConfirmations) =>
        confirmations < 0
            ? confirmations
            : Math.Min(confirmations, Math.Max(requiredConfirmations, MaxTrackedConfirmations));

    internal async Task HandlePaymentDataCore(string cryptoCode, PaymentMethodId pmi, InvoiceEntity invoice,
        PaymentPrompt prompt, int requiredConfirmations,
        Dictionary<string, (PaymentEntity Entity, DecredLikePaymentData Data)> existingByKey,
        List<(string InvoiceId, PaymentEntity Payment)> pendingUpdates,
        string txId, decimal amount, long confirmations, long time,
        string? receivingAddress = null)
    {
        if (amount <= 0m || !handlers.TryGetValue(pmi, out var handler))
            return;

        var address = !string.IsNullOrEmpty(receivingAddress) ? receivingAddress : prompt.Destination;
        var key = MakePaymentKey(txId, address);
        var trackedConfirmations = CapTrackedConfirmations(confirmations, requiredConfirmations);
        var paymentData = new DecredLikePaymentData
        {
            TransactionId = txId,
            ConfirmationCount = trackedConfirmations,
            Address = address
        };

        var status = GetPaymentStatusForRequiredConfirmations(confirmations, requiredConfirmations);

        if (existingByKey.TryGetValue(key, out var existingEntry) ||
            existingByKey.TryGetValue(txId, out existingEntry))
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
                existingByKey[key] = (existing, paymentData);
                pendingUpdates.Add((invoice.Id, existing));
            }
            return;
        }

        // Never record a conflicted/invalidated transaction as a new payment.
        if (status == PaymentStatus.Unaccounted)
            return;

        var newPayment = new PaymentData
        {
            Id = $"{txId}#{address}",
            Created = time > 0 ? DateTimeOffset.FromUnixTimeSeconds(time) : DateTimeOffset.UtcNow,
            Status = status,
            Amount = amount,
            Currency = cryptoCode
        };
        newPayment.Set(invoice, handler, paymentData);

        var payment = await paymentService.AddPayment(newPayment);
        if (payment != null)
        {
            existingByKey[key] = (payment, paymentData);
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

    internal static PaymentStatus GetPaymentStatusForRequiredConfirmations(long confirmations, int requiredConfirmations)
    {
        if (confirmations < 0)
            return PaymentStatus.Unaccounted;

        return confirmations >= requiredConfirmations
            ? PaymentStatus.Settled
            : PaymentStatus.Processing;
    }
}
