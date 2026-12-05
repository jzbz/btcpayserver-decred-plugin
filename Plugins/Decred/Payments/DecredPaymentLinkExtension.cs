using System.Globalization;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredPaymentLinkExtension(DecredLikeSpecificBtcPayNetwork network) : IPaymentLinkExtension
{
    public PaymentMethodId PaymentMethodId { get; } = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
    {
        if (prompt.Destination == null)
            return null;

        var due = prompt.Calculate().Due;
        if (due <= 0)
            return $"{network.UriScheme}:{prompt.Destination}";

        return $"{network.UriScheme}:{prompt.Destination}?amount={due.ToString(CultureInfo.InvariantCulture)}";
    }
}
