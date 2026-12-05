using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredCheckoutModelExtension(
    DecredLikeSpecificBtcPayNetwork network,
    IEnumerable<IPaymentLinkExtension> paymentLinkExtensions) : ICheckoutModelExtension
{
    readonly IPaymentLinkExtension _paymentLinkExtension =
        paymentLinkExtensions.Single(p => p.PaymentMethodId == PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode));

    public PaymentMethodId PaymentMethodId { get; } = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
    public string Image => network.CryptoImagePath;
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
        context.Model.ShowRecommendedFee = false;

        var paymentData = context.InvoiceEntity.GetPayments(true)
            .Where(p => p.PaymentMethodId == PaymentMethodId)
            .Select(p => p.Details?.ToObject<DecredLikePaymentData>())
            .OfType<DecredLikePaymentData>()
            .MinBy(d => d.ConfirmationCount);

        if (paymentData != null)
        {
            var promptDetails = context.Handler.ParsePaymentPromptDetails(context.Prompt.Details)
                as DecredPaymentPromptDetails;
            context.Model.ReceivedConfirmations = paymentData.ConfirmationCount;
            context.Model.RequiredConfirmations = DecredPaymentPromptDetails.RequiredConfirmations(
                promptDetails, context.InvoiceEntity.SpeedPolicy);
        }

        var paymentLink = _paymentLinkExtension.GetPaymentLink(context.Prompt, context.UrlHelper);
        context.Model.InvoiceBitcoinUrl = paymentLink ?? "";
        context.Model.InvoiceBitcoinUrlQR = paymentLink ?? "";
    }
}
