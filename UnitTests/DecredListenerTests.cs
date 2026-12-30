using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.RPC.Models;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredListenerTests
{
    static readonly PaymentMethodId DcrPmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");

    static PaymentStatus EvaluateStatus(long confirmations, PaymentPrompt prompt, InvoiceEntity invoice)
    {
        var details = prompt.Details?.ToObject<DecredPaymentPromptDetails>();
        var required = DecredPaymentPromptDetails.RequiredConfirmations(details, invoice.SpeedPolicy);
        return DecredListener.GetPaymentStatusForRequiredConfirmations(confirmations, required);
    }

    static InvoiceEntity CreateTestInvoice(SpeedPolicy speedPolicy = SpeedPolicy.MediumSpeed, int? threshold = null)
    {
        var invoice = new InvoiceEntity
        {
            Id = "inv-test-1",
            SpeedPolicy = speedPolicy,
            Currency = "DCR"
        };
        var promptDetails = new DecredPaymentPromptDetails
        {
            AccountName = "default",
            InvoiceSettledConfirmationThreshold = threshold
        };
        var prompt = new PaymentPrompt
        {
            PaymentMethodId = DcrPmi,
            Destination = "DsTestAddress1234567890",
            Details = JObject.FromObject(promptDetails),
            ParentEntity = invoice
        };
        invoice.SetPaymentPrompt(DcrPmi, prompt);
        return invoice;
    }

    [UnitTest]
    public static void GetPaymentStatus_NegativeConfirmations_ReturnsUnaccounted()
    {
        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var prompt = invoice.GetPaymentPrompt(DcrPmi);

        var status = EvaluateStatus(-1, prompt, invoice);
        Assert.Equal(PaymentStatus.Unaccounted, status,
            $"Conflicted tx (confirmations=-1) must be Unaccounted, got {status}");

        var highSpeedInvoice = CreateTestInvoice(SpeedPolicy.HighSpeed);
        var highSpeedStatus = EvaluateStatus(-1, highSpeedInvoice.GetPaymentPrompt(DcrPmi), highSpeedInvoice);
        Assert.Equal(PaymentStatus.Unaccounted, highSpeedStatus,
            $"Conflicted tx under HighSpeed must be Unaccounted, got {highSpeedStatus}");
    }

    [UnitTest]
    public static void GetPaymentStatus_ZeroAndPositiveConfirmations_HonorsDecredPoSThreshold()
    {
        // Default MediumSpeed requires 2 confirmations on Decred so block N+1's PoS vote
        // approves the regular transaction tree before settlement.
        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var prompt = invoice.GetPaymentPrompt(DcrPmi);

        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(0, prompt, invoice));
        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(1, prompt, invoice));
        Assert.Equal(PaymentStatus.Settled, EvaluateStatus(2, prompt, invoice));

        // Legacy HighSpeed invoices normalize to MediumSpeed (2 confirmations).
        var highSpeed = CreateTestInvoice(SpeedPolicy.HighSpeed);
        var highSpeedPrompt = highSpeed.GetPaymentPrompt(DcrPmi);
        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(1, highSpeedPrompt, highSpeed));
        Assert.Equal(PaymentStatus.Settled, EvaluateStatus(2, highSpeedPrompt, highSpeed));

        // LowMediumSpeed requires 4 confirmations, LowSpeed requires 6.
        var lowMed = CreateTestInvoice(SpeedPolicy.LowMediumSpeed);
        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(3, lowMed.GetPaymentPrompt(DcrPmi), lowMed));
        Assert.Equal(PaymentStatus.Settled, EvaluateStatus(4, lowMed.GetPaymentPrompt(DcrPmi), lowMed));

        var low = CreateTestInvoice(SpeedPolicy.LowSpeed);
        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(5, low.GetPaymentPrompt(DcrPmi), low));
        Assert.Equal(PaymentStatus.Settled, EvaluateStatus(6, low.GetPaymentPrompt(DcrPmi), low));

        // Legacy explicit 0-threshold prompts clamp to 1 confirmation.
        var zeroThreshold = CreateTestInvoice(SpeedPolicy.MediumSpeed, threshold: 0);
        var zeroPrompt = zeroThreshold.GetPaymentPrompt(DcrPmi);
        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(0, zeroPrompt, zeroThreshold));
        Assert.Equal(PaymentStatus.Settled, EvaluateStatus(1, zeroPrompt, zeroThreshold));

        // Explicit thresholds > 1 are honored.
        var customThreshold = CreateTestInvoice(SpeedPolicy.MediumSpeed, threshold: 3);
        var customPrompt = customThreshold.GetPaymentPrompt(DcrPmi);
        Assert.Equal(PaymentStatus.Processing, EvaluateStatus(2, customPrompt, customThreshold));
        Assert.Equal(PaymentStatus.Settled, EvaluateStatus(3, customPrompt, customThreshold));
    }

    [UnitTest]
    public static async Task HandlePaymentData_NegativeConfirmationsAndNonPositiveAmount_Ignored()
    {
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null);
        var handlers = new PaymentMethodHandlerDictionary([handler]);
        var listener = new DecredListener(
            new EventAggregator(new Logs()), null, null, handlers, null, NullLogger<DecredListener>.Instance);

        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var prompt = invoice.GetPaymentPrompt(DcrPmi);
        var existingByKey = DecredListener.IndexPaymentsByKey(invoice, DcrPmi);
        var pendingUpdates = new List<(string InvoiceId, PaymentEntity Payment)>();

        // With _paymentService == null, attempting to insert a new payment throws NullReferenceException.
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 2, existingByKey, pendingUpdates,
            "tx-conflicted", 1.0m, -1L, 1700000000L);
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 2, existingByKey, pendingUpdates,
            "tx-zero", 0m, 2L, 1700000000L);
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 2, existingByKey, pendingUpdates,
            "tx-negative", -0.5m, 2L, 1700000000L);
        Assert.Equal(0, pendingUpdates.Count);
    }

    [UnitTest]
    public static async Task HandlePaymentDataCore_ReconcilesAmountAndCapsTrackedConfirmations()
    {
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null);
        var handlers = new PaymentMethodHandlerDictionary([handler]);
        var listener = new DecredListener(
            new EventAggregator(new Logs()), null, null, handlers, null, NullLogger<DecredListener>.Instance);

        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var prompt = invoice.GetPaymentPrompt(DcrPmi);
        var existingPayment = new PaymentEntity
        {
            Id = "tx-multi#DsTestAddress1234567890",
            PaymentMethodId = DcrPmi,
            Status = PaymentStatus.Settled,
            Currency = "DCR",
            Value = 0.6m,
            Rate = 1m,
            InvoiceEntity = invoice,
            Details = JObject.FromObject(new DecredLikePaymentData
            {
                TransactionId = "tx-multi",
                ConfirmationCount = 2,
                Address = "DsTestAddress1234567890"
            })
        };
        existingPayment.UpdateAmounts();
#pragma warning disable CS0618
        invoice.Payments = [existingPayment];
#pragma warning restore CS0618

        var existingByKey = DecredListener.IndexPaymentsByKey(invoice, DcrPmi);
        var key = DecredListener.MakePaymentKey("tx-multi", "DsTestAddress1234567890");
        var pendingUpdates = new List<(string InvoiceId, PaymentEntity Payment)>();

        // Amount grows from 0.6 to 1.0 while confirmations and status stay identical.
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 2, existingByKey, pendingUpdates,
            "tx-multi", 1.0m, 2L, 1700000000L, "DsTestAddress1234567890");
        Assert.Equal(1, pendingUpdates.Count, "Increased payment amount must queue a payment update");
        Assert.Equal(1.0m, existingPayment.Value);
        Assert.Equal(1.0m, existingPayment.PaidAmount.Gross);

        // Once tracked confirmations reach MaxTrackedConfirmations (6), higher confirmations do not rewrite DB.
        pendingUpdates.Clear();
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 2, existingByKey, pendingUpdates,
            "tx-multi", 1.0m, 6L, 1700000000L, "DsTestAddress1234567890");
        Assert.Equal(1, pendingUpdates.Count);
        Assert.Equal(6L, existingByKey[key].Data.ConfirmationCount);

        pendingUpdates.Clear();
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 2, existingByKey, pendingUpdates,
            "tx-multi", 1.0m, 25L, 1700000000L, "DsTestAddress1234567890");
        Assert.Equal(0, pendingUpdates.Count, "Confirmations past MaxTrackedConfirmations must not trigger redundant updates");
        Assert.Equal(6L, existingByKey[key].Data.ConfirmationCount);

        // Custom thresholds above 6 are still honored rather than prematurely capped at 6.
        Assert.Equal(10L, DecredListener.CapTrackedConfirmations(12L, requiredConfirmations: 10));
        Assert.Equal(8L, DecredListener.CapTrackedConfirmations(8L, requiredConfirmations: 10));
        Assert.Equal(-1L, DecredListener.CapTrackedConfirmations(-1L, requiredConfirmations: 2));
    }

    [UnitTest]
    public static void GetInvoiceAddresses_IncludesBothAddressInvoicesAndPromptDestination()
    {
        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var otherPmi = PaymentTypes.CHAIN.GetPaymentMethodId("BTC");
        invoice.Addresses =
        [
            (DcrPmi, "DsEarlierLazyAddr"),
            (DcrPmi, "DsTestAddress1234567890"),
            (otherPmi, "bc1qOtherCoinAddr")
        ];

        var addresses = DecredListener.GetInvoiceAddresses(invoice, DcrPmi);
        Assert.Equal(2, addresses.Length);
        Assert.True(addresses.Contains("DsEarlierLazyAddr"));
        Assert.True(addresses.Contains("DsTestAddress1234567890"));
        Assert.False(addresses.Contains("bc1qOtherCoinAddr"));
    }

    [UnitTest]
    public static async Task GetReceivedByAddress_NonMethodNotFoundError_PropagatesWithoutFallback()
    {
        int calls = 0;
        var errHandler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return StubHttpMessageHandler.JsonResponse("Service Unavailable", System.Net.HttpStatusCode.ServiceUnavailable);
        });
        var client = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(errHandler));

        await Assert.ThrowsAsync<JsonRpcException>(() =>
            DecredListener.GetReceivedByAddress(client, ["DsAddr1"], CancellationToken.None));
        Assert.Equal(1, calls, "HTTP 503 on listaddresstransactions must propagate instead of falling back to listtransactions");

        calls = 0;
        var internalErrHandler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return StubHttpMessageHandler.JsonResponse("""{"result":null,"error":{"code":-32603,"message":"Internal error"}}""");
        });
        var internalClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(internalErrHandler));

        var ex = await Assert.ThrowsAsync<JsonRpcException>(() =>
            DecredListener.GetReceivedByAddress(internalClient, ["DsAddr1"], CancellationToken.None));
        Assert.Equal(-32603, ex.Code);
        Assert.Equal(1, calls);
    }

    [UnitTest]
    public static async Task GetReceivedByAddress_BisectsOversizedChunksAndFiltersNonPositiveAmounts()
    {
        var chunkSizes = new List<int>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var json = JObject.Parse(body);
            var addrs = ((JArray)json["params"]![0]!).Select(t => t.Value<string>()!).ToArray();
            chunkSizes.Add(addrs.Length);

            // Simulate >maxResponseBytes when 2+ addresses are queried together.
            if (addrs.Length > 1)
            {
                var huge = new string('a', 512);
                return StubHttpMessageHandler.JsonResponse($"{{\"result\":\"{huge}\",\"error\":null}}");
            }

            if (addrs[0] == "DsAddr1")
            {
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":[{"category":"receive","address":"DsAddr1","txid":"tx-good","amount":1.5,"confirmations":2},{"category":"receive","address":"DsAddr1","txid":"tx-zero","amount":0.0,"confirmations":2},{"category":"receive","address":"DsAddr1","txid":"tx-neg","amount":-0.1,"confirmations":2}],"error":null}""");
            }

            return StubHttpMessageHandler.JsonResponse(
                """{"result":[{"category":"receive","address":"DsAddr2","txid":"tx-good-2","amount":2.5,"confirmations":3}],"error":null}""");
        });

        var client = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(handler), maxResponseBytes: 384);
        var (received, isComplete) = await DecredListener.GetReceivedByAddress(
            client, ["DsAddr1", "DsAddr2"], CancellationToken.None);

        Assert.True(isComplete, "Successfully bisected chunks must still report isComplete=true");
        Assert.Equal(3, chunkSizes.Count);
        Assert.Equal(2, chunkSizes[0]);
        Assert.Equal(1, chunkSizes[1]);
        Assert.Equal(1, chunkSizes[2]);

        var addr1 = received["DsAddr1"].ToList();
        Assert.Equal(1, addr1.Count, "Zero and negative receive amounts must be filtered out");
        Assert.Equal("tx-good", addr1[0].TxId);
        Assert.Equal(1.5m, addr1[0].Amount);

        var addr2 = received["DsAddr2"].ToList();
        Assert.Equal(1, addr2.Count);
        Assert.Equal("tx-good-2", addr2[0].TxId);
    }

    [UnitTest]
    public static async Task FlushPaymentUpdatesAsync_BatchesOnceAndFallsBackPerItemOnError()
    {
        var p1 = new PaymentEntity { Id = "p1" };
        var p2 = new PaymentEntity { Id = "p2" };
        var p3 = new PaymentEntity { Id = "p3" };

        // Happy path: one batched UpdatePayments call and deduplicated invoice events.
        var batchCalls = new List<int>();
        var events = new List<string>();
        await DecredListener.FlushPaymentUpdatesAsync(
            [("inv-1", p1), ("inv-1", p2), ("inv-2", p3)],
            list =>
            {
                batchCalls.Add(list.Count);
                return Task.CompletedTask;
            },
            e => events.Add(e.InvoiceId),
            NullLogger<DecredListener>.Instance);
        Assert.Equal(1, batchCalls.Count);
        Assert.Equal(3, batchCalls[0]);
        Assert.Equal(2, events.Count);

        // Failure path: batch throws (e.g. p2 deleted concurrently), fallback still commits p1 and p3.
        var committed = new List<string>();
        var fallbackEvents = new List<string>();
        await DecredListener.FlushPaymentUpdatesAsync(
            [("inv-1", p1), ("inv-2", p2), ("inv-3", p3)],
            list =>
            {
                if (list.Count > 1 || list[0].Id == "p2")
                    throw new KeyNotFoundException("p2 deleted");
                committed.Add(list[0].Id);
                return Task.CompletedTask;
            },
            e => fallbackEvents.Add(e.InvoiceId),
            NullLogger<DecredListener>.Instance);

        Assert.Equal(2, committed.Count);
        Assert.True(committed.Contains("p1"));
        Assert.True(committed.Contains("p3"));
        Assert.Equal(2, fallbackEvents.Count);
        Assert.True(fallbackEvents.Contains("inv-1"));
        Assert.True(fallbackEvents.Contains("inv-3"));
    }

    [UnitTest]
    public static void FindEvictedPayments_MarksMissingPaymentUnaccountedAndResetsConfirmationCount()
    {
        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var processingPayment = new PaymentEntity
        {
            Id = "tx-evicted#DsTestAddress1234567890",
            PaymentMethodId = DcrPmi,
            Status = PaymentStatus.Processing,
            Details = JObject.FromObject(new DecredLikePaymentData
            {
                TransactionId = "tx-evicted",
                ConfirmationCount = 1,
                Address = "DsTestAddress1234567890"
            })
        };
        var stillPresentPayment = new PaymentEntity
        {
            Id = "tx-present#DsTestAddress1234567890",
            PaymentMethodId = DcrPmi,
            Status = PaymentStatus.Processing,
            Details = JObject.FromObject(new DecredLikePaymentData
            {
                TransactionId = "tx-present",
                ConfirmationCount = 1,
                Address = "DsTestAddress1234567890"
            })
        };
#pragma warning disable CS0618
        invoice.Payments = [processingPayment, stillPresentPayment];
#pragma warning restore CS0618

        var indexed = DecredListener.IndexPaymentsByKey(invoice, DcrPmi);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            DecredListener.MakePaymentKey("tx-present", "DsTestAddress1234567890")
        };
        var evicted = DecredListener.FindEvictedPaymentsFromIndex(indexed, seenKeys);

        Assert.Equal(1, evicted.Count);
        Assert.Equal("tx-evicted#DsTestAddress1234567890", evicted[0].Id);
        Assert.Equal(PaymentStatus.Unaccounted, evicted[0].Status);
        var evictedDetails = evicted[0].Details?.ToObject<DecredLikePaymentData>();
        Assert.NotNull(evictedDetails);
        Assert.Equal(-1L, evictedDetails!.ConfirmationCount,
            "Evicted payment ConfirmationCount must be reset to -1 so UI displays Conflicted instead of stale confirmations");
        Assert.Equal(PaymentStatus.Processing, stillPresentPayment.Status);
    }

    [UnitTest]
    public static async Task GetReceivedByAddress_SetsIsCompleteFalseOnFallback()
    {
        var okHandler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(
            """{"result":[{"category":"receive","address":"DsAddr1","txid":"tx1","amount":1.0,"confirmations":1}],"error":null}"""));
        var okClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(okHandler));
        var (okReceived, okComplete) = await DecredListener.GetReceivedByAddress(
            okClient, ["DsAddr1"], CancellationToken.None);
        Assert.True(okComplete, "listaddresstransactions must report isComplete=true");
        Assert.Equal(1, okReceived["DsAddr1"].Count());

        int calls = 0;
        var fbHandler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return calls == 1
                ? StubHttpMessageHandler.JsonResponse("""{"result":null,"error":{"code":-32601,"message":"Method not found"}}""")
                : StubHttpMessageHandler.JsonResponse(
                    """{"result":[{"category":"receive","address":"DsAddr1","txid":"tx1","amount":1.0,"confirmations":1}],"error":null}""");
        });
        var fbClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(fbHandler));
        var (fbReceived, fbComplete) = await DecredListener.GetReceivedByAddress(
            fbClient, ["DsAddr1"], CancellationToken.None);
        Assert.False(fbComplete, "listtransactions fallback must report isComplete=false");
        Assert.Equal(1, fbReceived["DsAddr1"].Count());
    }

    [UnitTest]
    public static async Task GetReceivedByAddress_SetsIsCompleteFalseWhenAnyChunkReturnsNull()
    {
        var nullHandler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse("""{"result":null,"error":null}"""));
        var nullClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(nullHandler));
        var (_, isComplete) = await DecredListener.GetReceivedByAddress(
            nullClient, ["DsAddr1"], CancellationToken.None);
        Assert.False(isComplete, "null listaddresstransactions reply must report isComplete=false");
    }
}
