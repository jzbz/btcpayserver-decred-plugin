using System.Threading.Tasks;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredLikePaymentMethodHandler(
    DecredLikeSpecificBtcPayNetwork network,
    DecredRpcProvider rpcProvider) : IPaymentMethodHandler
{
    public PaymentMethodId PaymentMethodId { get; } = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);

    public JsonSerializer Serializer { get; } = new();

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = network.CryptoCode;
        context.Prompt.Divisibility = network.Divisibility;

        if (rpcProvider.GetWalletClient(network.CryptoCode) == null)
            context.Prompt.Inactive = true;

        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        var walletClient = rpcProvider.GetWalletClient(network.CryptoCode);
        if (walletClient == null || !rpcProvider.IsAvailable(network.CryptoCode))
            throw new PaymentMethodUnavailableException("Node not available");

        // Store prompt details (account name + settlement threshold from config)
        var storeConfig = ParsePaymentMethodConfig(context.PaymentMethodConfig) as DecredPaymentPromptDetails
            ?? new DecredPaymentPromptDetails();
        var account = DecredPaymentPromptDetails.NormalizeAccountName(storeConfig.AccountName);

        // Reserve the address only after rates and payment method criteria pass,
        // avoiding address burn on rejected invoices or anonymous rate lookups.
        var address = await walletClient.GetNewAddressAsync(account);
        if (string.IsNullOrEmpty(address))
            throw new PaymentMethodUnavailableException("Wallet returned no address");

        var promptDetails = new DecredPaymentPromptDetails
        {
            AccountName = account,
            InvoiceSettledConfirmationThreshold = storeConfig.InvoiceSettledConfirmationThreshold
        };

        context.Prompt.Destination = address;
        context.Prompt.PaymentMethodFee = 0;
        context.Prompt.Details = JObject.FromObject(promptDetails, Serializer);

        context.TrackedDestinations.Add(address);
    }

    public object ParsePaymentPromptDetails(JToken details) =>
        details?.ToObject<DecredPaymentPromptDetails>(Serializer) ?? new DecredPaymentPromptDetails();

    public object ParsePaymentMethodConfig(JToken config) =>
        config?.ToObject<DecredPaymentPromptDetails>(Serializer) ?? new DecredPaymentPromptDetails();

    public object ParsePaymentDetails(JToken details) =>
        details?.ToObject<DecredLikePaymentData>(Serializer) ?? new DecredLikePaymentData();
}
