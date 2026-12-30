using System;
using System.Threading.Tasks;
using BTCPayServer.Client;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredLikePaymentMethodHandler(
    DecredLikeSpecificBtcPayNetwork network,
    DecredRpcProvider rpcProvider,
    IDecredAccountAssignmentStore? accountStore = null,
    ILogger<DecredLikePaymentMethodHandler>? logger = null) : IPaymentMethodHandler
{
    readonly ILogger<DecredLikePaymentMethodHandler> _logger =
        logger ?? NullLogger<DecredLikePaymentMethodHandler>.Instance;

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

        // Lazily backfill authoritative assignment if startup backfill missed a legacy store.
        if (assignedAccount == null && accountStore != null && !string.IsNullOrWhiteSpace(storeConfig.AccountName))
        {
            try
            {
                await accountStore.SetAssignedAccountAsync(context.Store.Id, network.CryptoCode, account);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to lazily backfill {CryptoCode} account assignment for store {StoreId}",
                    network.CryptoCode, context.Store.Id);
            }
        }

        // Reserve the address only after rates and payment method criteria pass,
        // avoiding address burn on rejected invoices or anonymous rate lookups.
        // Wrap wallet/transport failures in PaymentMethodUnavailableException so
        // internal RPC errors, account names, and stack traces never leak into InvoiceLogs.
        string? address;
        try
        {
            address = await walletClient.GetNewAddressAsync(account);
        }
        catch (Exception ex) when (ex is not PaymentMethodUnavailableException)
        {
            _logger.LogWarning(ex,
                "Failed to reserve a {CryptoCode} address for store {StoreId}",
                network.CryptoCode, context.Store.Id);
            throw new PaymentMethodUnavailableException("Could not generate a Decred address.");
        }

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

    public void StripDetailsForNonOwner(object details)
    {
        if (details is DecredPaymentPromptDetails promptDetails)
            promptDetails.AccountName = null;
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
        var currentAccount = assignedAccount ?? previousAccount;

        var isServerAdmin = (await validationContext.AuthorizationService.AuthorizeAsync(
            validationContext.User, Policies.CanModifyServerSettings)).Succeeded;

        if (!isServerAdmin)
        {
            if (currentAccount == null)
            {
                validationContext.SetMissingPermission(
                    Policies.CanModifyServerSettings,
                    "A server administrator must assign a Decred wallet account to this store before enabling Decred payments.");
                return;
            }

            if (!string.Equals(requestedAccount, currentAccount, StringComparison.Ordinal))
            {
                validationContext.SetMissingPermission(
                    Policies.CanModifyServerSettings,
                    "Only server administrators may assign or change the Decred wallet account for a store.");
                return;
            }
        }

        var effectiveAccount = isServerAdmin ? requestedAccount : currentAccount!;
        config.AccountName = effectiveAccount;
        validationContext.Config = JObject.FromObject(config, Serializer);

        if (validationContext.ModelState.IsValid && accountStore is { } store)
        {
            if (isServerAdmin || (assignedAccount == null && previousAccount != null))
            {
                await store.SetAssignedAccountAsync(
                    validationContext.Store.Id, network.CryptoCode, effectiveAccount);
            }
        }
    }

    public object ParsePaymentPromptDetails(JToken details) =>
        details?.ToObject<DecredPaymentPromptDetails>(Serializer) ?? new DecredPaymentPromptDetails();

    public object ParsePaymentMethodConfig(JToken config) =>
        config?.ToObject<DecredPaymentPromptDetails>(Serializer) ?? new DecredPaymentPromptDetails();

    public object ParsePaymentDetails(JToken details) =>
        details?.ToObject<DecredLikePaymentData>(Serializer) ?? new DecredLikePaymentData();
}
