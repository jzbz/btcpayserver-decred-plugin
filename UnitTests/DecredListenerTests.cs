using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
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

    static PaymentStatus InvokeGetPaymentStatus(long confirmations, PaymentPrompt prompt, InvoiceEntity invoice)
    {
        var method = typeof(DecredListener).GetMethod(
            "GetPaymentStatus", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(method, "DecredListener.GetPaymentStatus not found");
        return (PaymentStatus)method.Invoke(null, [confirmations, prompt, invoice]);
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

        var status = InvokeGetPaymentStatus(-1, prompt, invoice);
        Assert.Equal(PaymentStatus.Unaccounted, status,
            $"Conflicted tx (confirmations=-1) must be Unaccounted, got {status}");

        var highSpeedInvoice = CreateTestInvoice(SpeedPolicy.HighSpeed);
        var highSpeedStatus = InvokeGetPaymentStatus(-1, highSpeedInvoice.GetPaymentPrompt(DcrPmi), highSpeedInvoice);
        Assert.Equal(PaymentStatus.Unaccounted, highSpeedStatus,
            $"Conflicted tx under HighSpeed must be Unaccounted, got {highSpeedStatus}");
    }

    [UnitTest]
    public static void GetPaymentStatus_ZeroAndPositiveConfirmations_HonorsThreshold()
    {
        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var prompt = invoice.GetPaymentPrompt(DcrPmi);

        Assert.Equal(PaymentStatus.Processing, InvokeGetPaymentStatus(0, prompt, invoice));
        Assert.Equal(PaymentStatus.Settled, InvokeGetPaymentStatus(1, prompt, invoice));

        // Legacy HighSpeed invoices normalize to 1 confirmation (BTCPay 2.5+ policy).
        var highSpeed = CreateTestInvoice(SpeedPolicy.HighSpeed);
        var highSpeedPrompt = highSpeed.GetPaymentPrompt(DcrPmi);
        Assert.Equal(PaymentStatus.Processing, InvokeGetPaymentStatus(0, highSpeedPrompt, highSpeed));
        Assert.Equal(PaymentStatus.Settled, InvokeGetPaymentStatus(1, highSpeedPrompt, highSpeed));

        // Legacy 0-threshold prompts also require at least 1 confirmation.
        var zeroThreshold = CreateTestInvoice(SpeedPolicy.MediumSpeed, threshold: 0);
        var zeroPrompt = zeroThreshold.GetPaymentPrompt(DcrPmi);
        Assert.Equal(PaymentStatus.Processing, InvokeGetPaymentStatus(0, zeroPrompt, zeroThreshold));
        Assert.Equal(PaymentStatus.Settled, InvokeGetPaymentStatus(1, zeroPrompt, zeroThreshold));

        // Explicit thresholds > 1 are honored.
        var customThreshold = CreateTestInvoice(SpeedPolicy.MediumSpeed, threshold: 3);
        var customPrompt = customThreshold.GetPaymentPrompt(DcrPmi);
        Assert.Equal(PaymentStatus.Processing, InvokeGetPaymentStatus(2, customPrompt, customThreshold));
        Assert.Equal(PaymentStatus.Settled, InvokeGetPaymentStatus(3, customPrompt, customThreshold));
    }

    [UnitTest]
    public static async Task HandlePaymentData_NegativeConfirmationsNewTx_DoesNotInsertPayment()
    {
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null);
        var handlers = new PaymentMethodHandlerDictionary([handler]);
        var listener = new DecredListener(
            new EventAggregator(new Logs()), null, null, handlers, null, NullLogger<DecredListener>.Instance);

        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var prompt = invoice.GetPaymentPrompt(DcrPmi);
        var existingByTxId = DecredListener.IndexPaymentsByTxId(invoice, DcrPmi);
        var pendingUpdates = new List<(string InvoiceId, PaymentEntity Payment)>();

        // With _paymentService == null, attempting to insert a new payment throws NullReferenceException.
        // A conflicted new transaction (confirmations = -1) must be ignored without calling AddPayment.
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 1, existingByTxId, pendingUpdates,
            "tx-conflicted", 1.0m, -1L, 1700000000L);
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
                ConfirmationCount = 1,
                Address = "DsTestAddress1234567890"
            })
        };
        existingPayment.UpdateAmounts();
#pragma warning disable CS0618
        invoice.Payments = [existingPayment];
#pragma warning restore CS0618

        var existingByTxId = DecredListener.IndexPaymentsByTxId(invoice, DcrPmi);
        var pendingUpdates = new List<(string InvoiceId, PaymentEntity Payment)>();

        // Amount grows from 0.6 to 1.0 while confirmations and status stay identical.
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 1, existingByTxId, pendingUpdates,
            "tx-multi", 1.0m, 1L, 1700000000L);
        Assert.Equal(1, pendingUpdates.Count, "Increased payment amount must queue a payment update");
        Assert.Equal(1.0m, existingPayment.Value);
        Assert.Equal(1.0m, existingPayment.PaidAmount.Gross);

        // Once tracked confirmations reach MaxTrackedConfirmations (6), higher confirmations do not rewrite DB.
        pendingUpdates.Clear();
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 1, existingByTxId, pendingUpdates,
            "tx-multi", 1.0m, 6L, 1700000000L);
        Assert.Equal(1, pendingUpdates.Count);
        Assert.Equal(6L, existingByTxId["tx-multi"].Data.ConfirmationCount);

        pendingUpdates.Clear();
        await listener.HandlePaymentDataCore(
            "DCR", DcrPmi, invoice, prompt, 1, existingByTxId, pendingUpdates,
            "tx-multi", 1.0m, 25L, 1700000000L);
        Assert.Equal(0, pendingUpdates.Count, "Confirmations past MaxTrackedConfirmations must not trigger redundant updates");
        Assert.Equal(6L, existingByTxId["tx-multi"].Data.ConfirmationCount);

        // Custom thresholds above 6 are still honored rather than prematurely capped at 6.
        Assert.Equal(10L, DecredListener.CapTrackedConfirmations(12L, requiredConfirmations: 10));
        Assert.Equal(8L, DecredListener.CapTrackedConfirmations(8L, requiredConfirmations: 10));
        Assert.Equal(-1L, DecredListener.CapTrackedConfirmations(-1L, requiredConfirmations: 1));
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
    public static void FindEvictedPayments_MarksMissingProcessingPaymentUnaccounted()
    {
        var method = typeof(DecredListener).GetMethod(
            "FindEvictedPayments", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(method, "DecredListener.FindEvictedPayments not found (evicted 0-conf payments are never reconciled)");

        var invoice = CreateTestInvoice(SpeedPolicy.MediumSpeed);
        var processingPayment = new PaymentEntity
        {
            Id = "tx-evicted#DsTestAddress1234567890",
            PaymentMethodId = DcrPmi,
            Status = PaymentStatus.Processing,
            Details = JObject.FromObject(new DecredLikePaymentData
            {
                TransactionId = "tx-evicted",
                ConfirmationCount = 0,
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
                ConfirmationCount = 0,
                Address = "DsTestAddress1234567890"
            })
        };
#pragma warning disable CS0618
        invoice.Payments = [processingPayment, stillPresentPayment];
#pragma warning restore CS0618

        var seenTxIds = new HashSet<string> { "tx-present" };
        var evicted = (List<PaymentEntity>)method.Invoke(null, [invoice, DcrPmi, seenTxIds]);

        Assert.Equal(1, evicted.Count);
        Assert.Equal("tx-evicted#DsTestAddress1234567890", evicted[0].Id);
        Assert.Equal(PaymentStatus.Unaccounted, evicted[0].Status);
        Assert.Equal(PaymentStatus.Processing, stillPresentPayment.Status);
    }

    [UnitTest]
    public static async Task GetReceivedByAddress_SetsIsCompleteFalseOnFallback()
    {
        var method = typeof(DecredListener).GetMethod(
            "GetReceivedByAddress", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var okHandler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(
            """{"result":[{"category":"receive","address":"DsAddr1","txid":"tx1","amount":1.0,"confirmations":1}],"error":null}"""));
        var okClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(okHandler));
        var okRes = await (Task<(ILookup<string, ListTransactionsEntry>, bool)>)method.Invoke(
            null, [okClient, new[] { "DsAddr1" }, CancellationToken.None]);
        Assert.True(okRes.Item2, "listaddresstransactions must report isComplete=true");
        Assert.Equal(1, okRes.Item1["DsAddr1"].Count());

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
        var fbRes = await (Task<(ILookup<string, ListTransactionsEntry>, bool)>)method.Invoke(
            null, [fbClient, new[] { "DsAddr1" }, CancellationToken.None]);
        Assert.False(fbRes.Item2, "listtransactions fallback must report isComplete=false");
        Assert.Equal(1, fbRes.Item1["DsAddr1"].Count());
    }

    [UnitTest]
    public static async Task GetReceivedByAddress_SetsIsCompleteFalseWhenAnyChunkReturnsNull()
    {
        var method = typeof(DecredListener).GetMethod(
            "GetReceivedByAddress", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var nullHandler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse("""{"result":null,"error":null}"""));
        var nullClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(nullHandler));
        var res = await (Task<(ILookup<string, ListTransactionsEntry>, bool)>)method.Invoke(
            null, [nullClient, new[] { "DsAddr1" }, CancellationToken.None]);
        Assert.False(res.Item2, "null listaddresstransactions result must report isComplete=false");
    }
}
