using System.Threading.Tasks;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredLikePaymentMethodHandler : IPaymentMethodHandler
{
    readonly DecredLikeSpecificBtcPayNetwork _network;
    readonly DecredRpcProvider _rpcProvider;

    public DecredLikePaymentMethodHandler(
        DecredLikeSpecificBtcPayNetwork network,
        DecredRpcProvider rpcProvider)
    {
        _network = network;
        _rpcProvider = rpcProvider;
    }

    public PaymentMethodId PaymentMethodId =>
        PaymentTypes.CHAIN.GetPaymentMethodId(_network.CryptoCode);

    public JsonSerializer Serializer { get; } = new();

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = _network.CryptoCode;
        context.Prompt.Divisibility = _network.Divisibility;

        if (_rpcProvider.GetWalletClient(_network.CryptoCode) == null)
            context.Prompt.Inactive = true;

        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        var walletClient = _rpcProvider.GetWalletClient(_network.CryptoCode);
        if (walletClient == null || !_rpcProvider.IsAvailable(_network.CryptoCode))
            throw new PaymentMethodUnavailableException("Node not available");

        // Store prompt details (account name + settlement threshold from config)
        var storeConfig = ParsePaymentMethodConfig(context.PaymentMethodConfig) as DecredPaymentPromptDetails
            ?? new DecredPaymentPromptDetails();
        var account = string.IsNullOrWhiteSpace(storeConfig.AccountName) ? "default" : storeConfig.AccountName;

        // Reserve the address only after rates and payment method criteria pass,
        // avoiding address burn on rejected invoices or anonymous rate lookups.
        var address = await walletClient.SendCommandAsync<string>(
            "getnewaddress", [account, "ignore"]);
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

    public object ParsePaymentPromptDetails(JToken details)
    {
        return details?.ToObject<DecredPaymentPromptDetails>(Serializer);
    }

    public object ParsePaymentMethodConfig(JToken config)
    {
        return config?.ToObject<DecredPaymentPromptDetails>(Serializer)
            ?? new DecredPaymentPromptDetails();
    }

    public object ParsePaymentDetails(JToken details)
    {
        return details?.ToObject<DecredLikePaymentData>(Serializer);
    }
}
