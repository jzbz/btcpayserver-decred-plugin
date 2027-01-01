using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredPaymentMethodHandlerTests
{
    sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    sealed class InMemoryAccountStore : IDecredAccountAssignmentStore
    {
        readonly Dictionary<(string StoreId, string CryptoCode), string> _map = new();

        public Task<string> GetAssignedAccountAsync(string storeId, string cryptoCode) =>
            Task.FromResult(_map.TryGetValue((storeId, cryptoCode.ToUpperInvariant()), out var acct) ? acct : null);

        public Task SetAssignedAccountAsync(string storeId, string cryptoCode, string accountName)
        {
            _map[(storeId, cryptoCode.ToUpperInvariant())] = DecredPaymentPromptDetails.NormalizeAccountName(accountName);
            return Task.CompletedTask;
        }
    }

    sealed class StubAuthService(bool isServerAdmin) : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(
            ClaimsPrincipal user, object resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(isServerAdmin ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        public Task<AuthorizationResult> AuthorizeAsync(
            ClaimsPrincipal user, object resource, string policyName) =>
            Task.FromResult(policyName == Policies.CanModifyServerSettings && !isServerAdmin
                ? AuthorizationResult.Failed()
                : AuthorizationResult.Success());
    }

    static async Task<(DecredLikePaymentMethodHandler Handler, PaymentMethodContext Context, Func<int> GetNewAddressCalls)>
        SetupAsync(bool makeAvailable, string accountName = "merchant")
    {
        int getNewAddressCalls = 0;
        var httpHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var json = JObject.Parse(body);
            var method = (string)json["method"];
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":100,"balance":0,"txfee":0},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}""");
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":true,"cointype":42,"txfee":0.0001},"error":null}""");
            if (method == "getnewaddress")
            {
                getNewAddressCalls++;
                Assert.Equal(accountName, (string)json["params"]![0]);
                return StubHttpMessageHandler.JsonResponse("""{"result":"DsFreshAddress123","error":null}""");
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var config = new DecredLikeConfiguration();
        config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://127.0.0.1:9110")
        };
        var rpcProvider = new DecredRpcProvider(
            config,
            new FixedHttpClientFactory(new HttpClient(httpHandler)),
            NullLogger<DecredRpcProvider>.Instance);
        if (makeAvailable)
            await rpcProvider.UpdateSummary("DCR");

        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, rpcProvider);
        var store = new StoreData { Id = "store-1" };
        var invoice = new InvoiceEntity { Id = "inv-1", Currency = "DCR" };
        var pmConfig = JObject.FromObject(new DecredPaymentPromptDetails
        {
            AccountName = accountName,
            InvoiceSettledConfirmationThreshold = 2
        });
        var context = new PaymentMethodContext(store, new StoreBlob(), pmConfig, handler, invoice, new InvoiceLogs(), null);
        return (handler, context, () => getNewAddressCalls);
    }

    [UnitTest]
    public static async Task BeforeFetchingRates_DoesNotReserveAddress()
    {
        var (handler, context, getCalls) = await SetupAsync(makeAvailable: true);
        await handler.BeforeFetchingRates(context);

        Assert.Equal("DCR", context.Prompt.Currency);
        Assert.Equal(8, context.Prompt.Divisibility);
        Assert.Equal(0, getCalls(), "BeforeFetchingRates must not call getnewaddress (criteria may still reject the invoice)");
    }

    [UnitTest]
    public static async Task ConfigurePrompt_ReservesAddressAndPopulatesPromptDetails()
    {
        var (handler, context, getCalls) = await SetupAsync(makeAvailable: true, accountName: "merchant");
        await handler.BeforeFetchingRates(context);
        await handler.ConfigurePrompt(context);

        Assert.Equal(1, getCalls());
        Assert.Equal("DsFreshAddress123", context.Prompt.Destination);
        Assert.True(context.TrackedDestinations.Contains("DsFreshAddress123"));
        var details = handler.ParsePaymentPromptDetails(context.Prompt.Details) as DecredPaymentPromptDetails;
        Assert.NotNull(details);
        Assert.Equal("merchant", details.AccountName);
        Assert.Equal(2, details.InvoiceSettledConfirmationThreshold);
    }

    [UnitTest]
    public static async Task ConfigurePrompt_WhenWalletUnavailable_ThrowsWithoutCallingGetNewAddress()
    {
        var (handler, context, getCalls) = await SetupAsync(makeAvailable: false);
        await handler.BeforeFetchingRates(context);

        await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => handler.ConfigurePrompt(context));
        Assert.Equal(0, getCalls());
    }

    [UnitTest]
    public static async Task ValidatePaymentMethodConfig_RejectsNonAdminAccountChangeEvenAfterDelete()
    {
        var accountStore = new InMemoryAccountStore();
        await accountStore.SetAssignedAccountAsync("store-1", "DCR", "store-a");
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null, accountStore);
        var store = new StoreData { Id = "store-1" };
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "merchant")], "Greenfield"));

        // Non-admin attempting to switch to another store's account after Greenfield DELETE (previousConfig == null)
        var modelState = new ModelStateDictionary();
        var ctx = new PaymentMethodConfigValidationContext(
            new StubAuthService(isServerAdmin: false),
            modelState,
            JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "store-b", InvoiceSettledConfirmationThreshold = 2 }),
            user,
            previousConfig: null,
            store);
        await handler.ValidatePaymentMethodConfig(ctx);

        Assert.NotNull(ctx.MissingPermission, "Non-admin changing assigned account after DELETE must fail with MissingPermission");
        Assert.Equal(Policies.CanModifyServerSettings, ctx.MissingPermission.Permission);

        // Non-admin keeping the admin-assigned account succeeds
        var okState = new ModelStateDictionary();
        var okCtx = new PaymentMethodConfigValidationContext(
            new StubAuthService(isServerAdmin: false),
            okState,
            JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "store-a", InvoiceSettledConfirmationThreshold = 2 }),
            user,
            previousConfig: null,
            store);
        await handler.ValidatePaymentMethodConfig(okCtx);
        Assert.True(okCtx.MissingPermission == null);
        Assert.True(okState.IsValid);

        // Zero and negative confirmation thresholds are rejected even for server admins
        foreach (var invalidThreshold in new[] { 0, -1 })
        {
            var badState = new ModelStateDictionary();
            var badCtx = new PaymentMethodConfigValidationContext(
                new StubAuthService(isServerAdmin: true),
                badState,
                JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "store-a", InvoiceSettledConfirmationThreshold = invalidThreshold }),
                user,
                previousConfig: null,
                store);
            await handler.ValidatePaymentMethodConfig(badCtx);
            Assert.False(badState.IsValid,
                $"Confirmation threshold {invalidThreshold} must fail ModelState validation");
        }

        // Server admin updating account persists the authoritative assignment
        var adminState = new ModelStateDictionary();
        var adminCtx = new PaymentMethodConfigValidationContext(
            new StubAuthService(isServerAdmin: true),
            adminState,
            JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "store-b", InvoiceSettledConfirmationThreshold = 3 }),
            user,
            previousConfig: null,
            store);
        await handler.ValidatePaymentMethodConfig(adminCtx);
        Assert.True(adminCtx.MissingPermission == null);
        Assert.True(adminState.IsValid);
        Assert.Equal("store-b", await accountStore.GetAssignedAccountAsync("store-1", "DCR"));
    }

    [UnitTest]
    public static async Task ConfigurePrompt_UsesAuthoritativeAssignedAccountOverTamperedConfig()
    {
        var accountStore = new InMemoryAccountStore();
        await accountStore.SetAssignedAccountAsync("store-1", "DCR", "assigned-acct");

        string requestedAcct = null;
        var httpHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var json = JObject.Parse(body);
            var method = (string)json["method"];
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse("""{"result":{"version":1,"blocks":100,"balance":0,"txfee":0},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse("""{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}""");
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse("""{"result":{"daemonconnected":true,"spv":true,"unlocked":true,"cointype":42,"txfee":0.0001},"error":null}""");
            if (method == "getnewaddress")
            {
                requestedAcct = (string)json["params"]![0];
                return StubHttpMessageHandler.JsonResponse("""{"result":"DsAssignedAddr","error":null}""");
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var config = new DecredLikeConfiguration();
        config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://127.0.0.1:9110")
        };
        var rpcProvider = new DecredRpcProvider(config, new FixedHttpClientFactory(new HttpClient(httpHandler)), NullLogger<DecredRpcProvider>.Instance);
        await rpcProvider.UpdateSummary("DCR");

        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, rpcProvider, accountStore);
        var store = new StoreData { Id = "store-1" };
        var invoice = new InvoiceEntity { Id = "inv-2", Currency = "DCR" };
        var pmConfig = JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "tampered-acct" });
        var context = new PaymentMethodContext(store, new StoreBlob(), pmConfig, handler, invoice, new InvoiceLogs(), null);

        await handler.BeforeFetchingRates(context);
        await handler.ConfigurePrompt(context);

        Assert.Equal("assigned-acct", requestedAcct);
        var details = handler.ParsePaymentPromptDetails(context.Prompt.Details) as DecredPaymentPromptDetails;
        Assert.Equal("assigned-acct", details!.AccountName);
    }

    [UnitTest]
    public static async Task BackfillStoresAsync_BackfillsLegacyStoresWithoutOverwritingAuthoritativeOrUnconfigured()
    {
        var accountStore = new InMemoryAccountStore();
        await accountStore.SetAssignedAccountAsync("store-authoritative", "DCR", "kept-acct");

        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null, accountStore);
        var handlers = new PaymentMethodHandlerDictionary([handler]);
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");

        var legacyStore = new StoreData { Id = "store-legacy" };
        legacyStore.SetPaymentMethodConfig(pmi, JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "  legacy-acct  " }));

        var authoritativeStore = new StoreData { Id = "store-authoritative" };
        authoritativeStore.SetPaymentMethodConfig(pmi, JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "stale-blob-acct" }));

        var unconfiguredStore = new StoreData { Id = "store-new" };

        var count = await DecredAccountAssignmentBackfillService.BackfillStoresAsync(
            [legacyStore, authoritativeStore, unconfiguredStore],
            handlers,
            accountStore);

        Assert.Equal(1, count);
        Assert.Equal("legacy-acct", await accountStore.GetAssignedAccountAsync("store-legacy", "DCR"));
        Assert.Equal("kept-acct", await accountStore.GetAssignedAccountAsync("store-authoritative", "DCR"));
        Assert.Null(await accountStore.GetAssignedAccountAsync("store-new", "DCR"));
    }

    [UnitTest]
    public static async Task ValidatePaymentMethodConfig_RejectsNonAdminOnUnassignedStore()
    {
        var accountStore = new InMemoryAccountStore();
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null, accountStore);
        var store = new StoreData { Id = "store-unassigned" };
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "merchant")], "Greenfield"));

        var modelState = new ModelStateDictionary();
        var ctx = new PaymentMethodConfigValidationContext(
            new StubAuthService(isServerAdmin: false),
            modelState,
            JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "default", InvoiceSettledConfirmationThreshold = 2 }),
            user,
            previousConfig: null,
            store);
        await handler.ValidatePaymentMethodConfig(ctx);

        Assert.NotNull(ctx.MissingPermission,
            "Non-admin must not be able to self-attach an unassigned store to the shared 'default' account");
        Assert.Equal(Policies.CanModifyServerSettings, ctx.MissingPermission.Permission);
        Assert.Null(await accountStore.GetAssignedAccountAsync("store-unassigned", "DCR"));
    }

    [UnitTest]
    public static void StripDetailsForNonOwner_RemovesInternalAccountName()
    {
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null);
        var details = new DecredPaymentPromptDetails
        {
            AccountName = "internal-merchant-acct",
            InvoiceSettledConfirmationThreshold = 3
        };

        handler.StripDetailsForNonOwner(details);

        Assert.Null(details.AccountName);
        Assert.Equal(3, details.InvoiceSettledConfirmationThreshold);
        var serialized = JObject.FromObject(details, handler.Serializer);
        Assert.False(serialized.ContainsKey("accountName"),
            "Stripped prompt details must omit internal accountName");
    }

    [UnitTest]
    public static async Task ConfigurePrompt_WrapsRpcExceptionsWithoutLeakingInternalDetails()
    {
        var httpHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse("""{"result":{"version":1,"blocks":100,"balance":0,"txfee":0},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse("""{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}""");
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse("""{"result":{"daemonconnected":true,"spv":true,"unlocked":true,"cointype":42,"txfee":0.0001},"error":null}""");
            if (method == "getnewaddress")
                return StubHttpMessageHandler.JsonResponse("""{"result":null,"error":{"code":-4,"message":"wallet error for secret-internal-acct"}}""");
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var config = new DecredLikeConfiguration();
        config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://127.0.0.1:9110")
        };
        var rpcProvider = new DecredRpcProvider(config, new FixedHttpClientFactory(new HttpClient(httpHandler)), NullLogger<DecredRpcProvider>.Instance);
        await rpcProvider.UpdateSummary("DCR");

        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, rpcProvider);
        var store = new StoreData { Id = "store-1" };
        var invoice = new InvoiceEntity { Id = "inv-err", Currency = "DCR" };
        var pmConfig = JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "secret-internal-acct" });
        var context = new PaymentMethodContext(store, new StoreBlob(), pmConfig, handler, invoice, new InvoiceLogs(), null);

        await handler.BeforeFetchingRates(context);
        var ex = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => handler.ConfigurePrompt(context));
        Assert.False(ex.Message.Contains("secret-internal-acct", StringComparison.Ordinal),
            "PaymentMethodUnavailableException must not leak internal wallet errors or account names");
    }

    sealed class FailingOnceAccountStore(string failStoreId) : IDecredAccountAssignmentStore
    {
        readonly Dictionary<(string StoreId, string CryptoCode), string> _map = new();

        public Task<string> GetAssignedAccountAsync(string storeId, string cryptoCode)
        {
            if (storeId == failStoreId)
                throw new InvalidOperationException("transient DB error");
            return Task.FromResult(_map.TryGetValue((storeId, cryptoCode.ToUpperInvariant()), out var acct) ? acct : null);
        }

        public Task SetAssignedAccountAsync(string storeId, string cryptoCode, string accountName)
        {
            _map[(storeId, cryptoCode.ToUpperInvariant())] = DecredPaymentPromptDetails.NormalizeAccountName(accountName);
            return Task.CompletedTask;
        }
    }

    [UnitTest]
    public static async Task BackfillStoresAsync_ContinuesRemainingStoresWhenOneStoreFails()
    {
        var accountStore = new FailingOnceAccountStore("store-broken");
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, null, accountStore);
        var handlers = new PaymentMethodHandlerDictionary([handler]);
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");

        var brokenStore = new StoreData { Id = "store-broken" };
        brokenStore.SetPaymentMethodConfig(pmi, JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "acct-broken" }));

        var healthyStore = new StoreData { Id = "store-healthy" };
        healthyStore.SetPaymentMethodConfig(pmi, JObject.FromObject(new DecredPaymentPromptDetails { AccountName = "acct-healthy" }));

        var count = await DecredAccountAssignmentBackfillService.BackfillStoresAsync(
            [brokenStore, healthyStore], handlers, accountStore);

        Assert.Equal(1, count);
        Assert.Equal("acct-healthy", await accountStore.GetAssignedAccountAsync("store-healthy", "DCR"));
    }
}
