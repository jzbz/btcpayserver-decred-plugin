using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Services.Invoices;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredCheckoutTests
{
    static readonly PaymentMethodId DcrPmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");

    [UnitTest]
    public static void ModifyCheckoutModel_IgnoresUnaccountedPaymentsForConfirmations()
    {
        var network = new DecredLikeSpecificBtcPayNetwork
        {
            CryptoCode = "DCR",
            Divisibility = 8,
            UriScheme = "decred",
            CryptoImagePath = "decred.svg"
        };
        var linkExt = new DecredPaymentLinkExtension(network);
        var checkoutExt = new DecredCheckoutModelExtension(network, [linkExt]);
        var handler = new DecredLikePaymentMethodHandler(network, null);

        var invoice = new InvoiceEntity
        {
            Id = "inv-checkout-1",
            SpeedPolicy = SpeedPolicy.LowSpeed,
            Currency = "DCR",
            Price = 1m
        };
        var prompt = new PaymentPrompt
        {
            PaymentMethodId = DcrPmi,
            Currency = "DCR",
            Divisibility = 8,
            Destination = "DsCheckoutAddr1",
            Details = JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "default" }),
            ParentEntity = invoice
        };
        invoice.SetPaymentPrompt(DcrPmi, prompt);

        var unaccounted = new PaymentEntity
        {
            Id = "tx-replaced#DsCheckoutAddr1",
            PaymentMethodId = DcrPmi,
            Status = PaymentStatus.Unaccounted,
            Currency = "DCR",
            Value = 1m,
            Rate = 1m,
            InvoiceEntity = invoice,
            Details = JObject.FromObject(new DecredLikePaymentData
            {
                TransactionId = "tx-replaced",
                ConfirmationCount = 0,
                Address = "DsCheckoutAddr1"
            })
        };
        var valid = new PaymentEntity
        {
            Id = "tx-valid#DsCheckoutAddr1",
            PaymentMethodId = DcrPmi,
            Status = PaymentStatus.Processing,
            Currency = "DCR",
            Value = 1m,
            Rate = 1m,
            InvoiceEntity = invoice,
            Details = JObject.FromObject(new DecredLikePaymentData
            {
                TransactionId = "tx-valid",
                ConfirmationCount = 2,
                Address = "DsCheckoutAddr1"
            })
        };
        unaccounted.UpdateAmounts();
        valid.UpdateAmounts();
#pragma warning disable CS0618
        invoice.Payments = [unaccounted, valid];
        invoice.Rates["DCR"] = 1m;
#pragma warning restore CS0618

        var model = new CheckoutModel();
        var ctx = new CheckoutModelContext(model, new BTCPayServer.Data.StoreData(), new StoreBlob(), invoice, null, prompt, handler);
        checkoutExt.ModifyCheckoutModel(ctx);

        Assert.Equal<long?>(2L, model.ReceivedConfirmations,
            $"Unaccounted payment must not mask valid payment confirmations (expected 2, got {model.ReceivedConfirmations})");
        Assert.Equal<long?>(6L, model.RequiredConfirmations);

        // HighSpeed normalizes to MediumSpeed (2 confirmations on Decred for next-block PoS approval);
        // legacy explicit 0-threshold prompts still clamp to at least 1 confirmation on checkout.
        invoice.SpeedPolicy = SpeedPolicy.HighSpeed;
        var highSpeedModel = new CheckoutModel();
        checkoutExt.ModifyCheckoutModel(new CheckoutModelContext(
            highSpeedModel, new BTCPayServer.Data.StoreData(), new StoreBlob(), invoice, null, prompt, handler));
        Assert.Equal<long?>(2L, highSpeedModel.RequiredConfirmations);

        prompt.Details = JObject.FromObject(new DecredPaymentPromptDetails
        {
            AccountName = "default",
            InvoiceSettledConfirmationThreshold = 0
        });
        var zeroThresholdModel = new CheckoutModel();
        checkoutExt.ModifyCheckoutModel(new CheckoutModelContext(
            zeroThresholdModel, new BTCPayServer.Data.StoreData(), new StoreBlob(), invoice, null, prompt, handler));
        Assert.Equal<long?>(1L, zeroThresholdModel.RequiredConfirmations);
    }
}
