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

        foreach (var (invoice, address) in monitored)
        {
            try
            {
                var seenTxIds = new HashSet<string>();
                // One entry per output: sum outputs of the same transaction paying
                // this address so the payment is not undercounted.
                foreach (var group in received[address!].Where(t => !string.IsNullOrEmpty(t.TxId)).GroupBy(t => t.TxId!))
                {
                    seenTxIds.Add(group.Key);
                    var first = group.First();
                    await HandlePaymentData(cryptoCode, pmi, invoice, group.Key,
                        group.Sum(t => t.Amount), first.Confirmations, first.Time);
                }

                // When listaddresstransactions returned the complete set of wallet
                // transactions for this address, any previously accounted payment
                // absent from the reply was evicted or double-spent.
                if (isComplete)
                {
                    var evicted = FindEvictedPayments(invoice, pmi, seenTxIds);
                    if (evicted.Count > 0)
                    {
                        await paymentService.UpdatePayments(evicted);
                        EventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Error updating payments for invoice {InvoiceId}", invoice.Id);
            }
        }
    }

    // Fetches what the wallet received on the given addresses, keyed by address.
    // dcrwallet walks its whole transaction history for each
    // listaddresstransactions call, so all addresses go in one request rather
    // than one request per invoice. Returns isComplete=true when the address-scoped
    // call succeeded, and false when it fell back to the truncated listtransactions window.
    internal static async Task<(ILookup<string, ListTransactionsEntry> Received, bool IsComplete)> GetReceivedByAddress(
        JsonRpcClient walletClient, string[] addresses, CancellationToken cancellationToken)
    {
        var received = new List<ListTransactionsEntry>();
        try
        {
            foreach (var chunk in addresses.Chunk(AddressesPerRequest))
            {
                var txs = await walletClient.ListAddressTransactionsAsync(chunk, cancellationToken);
                if (txs == null) continue;

                // The reply lists every output of each matching transaction, so
                // a transaction paying addresses in two chunks comes back in
                // both. Keeping only this chunk's addresses counts it once.
                var wanted = chunk.ToHashSet();
                received.AddRange(txs.Where(t =>
                    t.Category == "receive" && t.Address != null && wanted.Contains(t.Address)));
            }
            return (received.ToLookup(t => t.Address!), true);
        }
        catch (JsonRpcException)
        {
            // The wallet rejected the address-scoped call; fall back to its most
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

    internal static List<PaymentEntity> FindEvictedPayments(
        InvoiceEntity invoice, PaymentMethodId pmi, ISet<string> seenTxIds)
    {
        var evicted = new List<PaymentEntity>();
        foreach (var payment in invoice.GetPayments(true))
        {
            if (payment.PaymentMethodId != pmi)
                continue;
            var txId = payment.Details?.ToObject<DecredLikePaymentData>()?.TransactionId;
            if (!string.IsNullOrEmpty(txId) && !seenTxIds.Contains(txId))
            {
                payment.Status = PaymentStatus.Unaccounted;
                evicted.Add(payment);
            }
        }
        return evicted;
    }

    async Task HandlePaymentData(string cryptoCode, PaymentMethodId pmi, InvoiceEntity invoice,
        string txId, decimal amount, long confirmations, long time)
    {
        if (!handlers.TryGetValue(pmi, out var handler))
            return;

        var prompt = invoice.GetPaymentPrompt(pmi);
        if (prompt == null) return;

        var existing = invoice.GetPayments(false).FirstOrDefault(p =>
            p.PaymentMethodId == pmi &&
            p.Details?.ToObject<DecredLikePaymentData>()?.TransactionId == txId);

        var paymentData = new DecredLikePaymentData
        {
            TransactionId = txId,
            ConfirmationCount = confirmations,
            Address = prompt.Destination
        };

        var status = GetPaymentStatus(confirmations, prompt, invoice);

        if (existing != null)
        {
            var existingData = existing.Details?.ToObject<DecredLikePaymentData>();
            if (existingData == null || existingData.ConfirmationCount != confirmations || existing.Status != status)
            {
                existing.Status = status;
                existing.Details = JToken.FromObject(paymentData);
                await paymentService.UpdatePayments([existing]);
                EventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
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
            // Notify BTCPayServer that a payment was received so it updates the invoice status
            var updatedInvoice = payment.InvoiceEntity ?? await invoiceRepository.GetInvoice(invoice.Id);
            EventAggregator.Publish(new InvoiceEvent(updatedInvoice, InvoiceEvent.ReceivedPayment)
                { Payment = payment });
            EventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
        }

        logger.LogInformation(
            "Payment detected for invoice {InvoiceId}: {Amount} {CryptoCode}, tx {TxId}, {Confirmations} confirmations",
            invoice.Id, amount, cryptoCode, txId, confirmations);
    }

    internal static PaymentStatus GetPaymentStatus(long confirmations, PaymentPrompt prompt, InvoiceEntity invoice)
    {
        if (confirmations < 0)
            return PaymentStatus.Unaccounted;

        var promptDetails = prompt.Details?.ToObject<DecredPaymentPromptDetails>();
        var requiredConfirmations =
            DecredPaymentPromptDetails.RequiredConfirmations(promptDetails, invoice.SpeedPolicy);

        return confirmations >= requiredConfirmations
            ? PaymentStatus.Settled
            : PaymentStatus.Processing;
    }
}
