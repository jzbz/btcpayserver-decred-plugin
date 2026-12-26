using System;
using System.Threading.Tasks;
using BTCPayServer.Client;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.Services;
using Microsoft.AspNetCore.Authorization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredLikePaymentMethodHandler(
    DecredLikeSpecificBtcPayNetwork network,
    DecredRpcProvider rpcProvider,
    IDecredAccountAssignmentStore? accountStore = null) : IPaymentMethodHandler
{
    public PaymentMethodId PaymentMethodId { get; } = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
    internal string CryptoCode => network.CryptoCode;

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

        // Store prompt details (admin-assigned account name + settlement threshold from config)
        var storeConfig = ParsePaymentMethodConfig(context.PaymentMethodConfig) as DecredPaymentPromptDetails
            ?? new DecredPaymentPromptDetails();
        var assignedAccount = accountStore != null
            ? await accountStore.GetAssignedAccountAsync(context.Store.Id, network.CryptoCode)
            : null;
        var account = DecredPaymentPromptDetails.NormalizeAccountName(assignedAccount ?? storeConfig.AccountName);

        // Reserve the address only after rates and payment method criteria pass,
        // avoiding address burn on rejected invoices or anonymous rate lookups.
        var address = await walletClient.GetNewAddressAsync(account);
        if (string.IsNullOrEmpty(address))
            throw new PaymentMethodUnavailableException("Wallet returned no address");

        var promptDetails = new DecredPaymentPromptDetails
        {
            AccountName = account,
            InvoiceSettledConfirmationThreshold = storeConfig.InvoiceSettledConfirmationThreshold is int threshold
                ? Math.Max(1, threshold)
                : null
        };

        context.Prompt.Destination = address;
        context.Prompt.PaymentMethodFee = 0;
        context.Prompt.Details = JObject.FromObject(promptDetails, Serializer);

        context.TrackedDestinations.Add(address);
    }

    public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        var config = ParsePaymentMethodConfig(validationContext.Config) as DecredPaymentPromptDetails
            ?? new DecredPaymentPromptDetails();

        if (config.InvoiceSettledConfirmationThreshold is < 1)
        {
            validationContext.ModelState.AddModelError(
                nameof(config.InvoiceSettledConfirmationThreshold),
                "The confirmation threshold must be at least 1.");
        }

        var requestedAccount = DecredPaymentPromptDetails.NormalizeAccountName(config.AccountName);
        var assignedAccount = accountStore != null
            ? await accountStore.GetAssignedAccountAsync(validationContext.Store.Id, network.CryptoCode)
            : null;
        var previousAccount = validationContext.PreviousConfig != null
            ? DecredPaymentPromptDetails.NormalizeAccountName(
                (ParsePaymentMethodConfig(validationContext.PreviousConfig) as DecredPaymentPromptDetails)?.AccountName)
            : null;
        var currentAccount = assignedAccount ?? previousAccount ?? DecredPaymentPromptDetails.DefaultAccountName;

        var isServerAdmin = (await validationContext.AuthorizationService.AuthorizeAsync(
            validationContext.User, Policies.CanModifyServerSettings)).Succeeded;

        if (!isServerAdmin && !string.Equals(requestedAccount, currentAccount, StringComparison.Ordinal))
        {
            validationContext.SetMissingPermission(
                Policies.CanModifyServerSettings,
                "Only server administrators may assign or change the Decred wallet account for a store.");
            return;
        }

        var effectiveAccount = isServerAdmin ? requestedAccount : currentAccount;
        config.AccountName = effectiveAccount;
        validationContext.Config = JObject.FromObject(config, Serializer);

        if (isServerAdmin && validationContext.ModelState.IsValid && accountStore is { } store)
        {
            await store.SetAssignedAccountAsync(
                validationContext.Store.Id, network.CryptoCode, effectiveAccount);
        }
    }

    public object ParsePaymentPromptDetails(JToken details) =>
        details?.ToObject<DecredPaymentPromptDetails>(Serializer) ?? new DecredPaymentPromptDetails();

    public object ParsePaymentMethodConfig(JToken config) =>
        config?.ToObject<DecredPaymentPromptDetails>(Serializer) ?? new DecredPaymentPromptDetails();

    public object ParsePaymentDetails(JToken details) =>
        details?.ToObject<DecredLikePaymentData>(Serializer) ?? new DecredLikePaymentData();
}
