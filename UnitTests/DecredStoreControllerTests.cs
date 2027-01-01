using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Controllers;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredStoreControllerTests
{
    static readonly PaymentMethodId DcrPmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");

    sealed class StubAuthorizationService(bool allowServerAdmin) : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(
            ClaimsPrincipal user, object resource, IEnumerable<IAuthorizationRequirement> requirements)
            => Task.FromResult(allowServerAdmin ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        public Task<AuthorizationResult> AuthorizeAsync(
            ClaimsPrincipal user, object resource, string policyName)
        {
            if (policyName == Policies.CanModifyServerSettings)
                return Task.FromResult(allowServerAdmin ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            return Task.FromResult(AuthorizationResult.Success());
        }
    }

    sealed class EmptyHttpClientFactory : System.Net.Http.IHttpClientFactory
    {
        public System.Net.Http.HttpClient CreateClient(string name) => new();
    }

    sealed class FixedHttpClientFactory(System.Net.Http.HttpClient client) : System.Net.Http.IHttpClientFactory
    {
        public System.Net.Http.HttpClient CreateClient(string name) => client;
    }

    sealed class InMemoryTempDataProvider : ITempDataProvider
    {
        readonly Dictionary<string, object> _data = new();
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>(_data);
        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
            _data.Clear();
            foreach (var kv in values)
                _data[kv.Key] = kv.Value;
        }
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

    static (DecredLikeStoreController Controller, StoreData Store, PaymentMethodHandlerDictionary Handlers) CreateController(
        bool isServerAdmin,
        string initialAccount,
        System.Net.Http.HttpMessageHandler rpcHandler = null,
        IDecredAccountAssignmentStore accountStore = null,
        DecredSendTracker sendTracker = null,
        Func<StoreData, Task> updateStoreOverride = null,
        DecredRpcProvider rpcProviderOverride = null)
    {
        DecredRpcProvider rpcProvider;
        if (rpcProviderOverride != null)
        {
            rpcProvider = rpcProviderOverride;
        }
        else
        {
            var config = new DecredLikeConfiguration();
            System.Net.Http.IHttpClientFactory httpFactory = new EmptyHttpClientFactory();
            if (rpcHandler != null)
            {
                config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
                {
                    WalletRpcUri = new Uri("https://127.0.0.1:9110")
                };
                httpFactory = new FixedHttpClientFactory(new System.Net.Http.HttpClient(rpcHandler));
            }
            rpcProvider = new DecredRpcProvider(config, httpFactory, NullLogger<DecredRpcProvider>.Instance);
        }
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, rpcProvider, accountStore);
        var handlers = new PaymentMethodHandlerDictionary([handler]);

        var authService = new StubAuthorizationService(isServerAdmin);
        var logger = NullLogger<DecredLikeStoreController>.Instance;
        var controller = new DecredLikeStoreController(
            rpcProvider, handlers, null, authService, logger, accountStore, sendTracker, updateStoreOverride);
        var store = new StoreData { Id = "store-a" };
        if (initialAccount != null)
        {
            store.SetPaymentMethodConfig(DcrPmi, JObject.FromObject(new DecredPaymentPromptDetails
            {
                AccountName = initialAccount
            }));
        }

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "user")], "Cookies"))
        };
        httpContext.SetStoreData(store);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        controller.TempData = new TempDataDictionary(httpContext, new InMemoryTempDataProvider());
        return (controller, store, handlers);
    }

    [UnitTest]
    public static async Task SetStoreSettings_NonAdminCannotChangeAccountName()
    {
        var (controller, store, handlers) = CreateController(isServerAdmin: false, initialAccount: "store-a");
        var model = new DecredStoreViewModel
        {
            Enabled = true,
            AccountName = "store-b"
        };

        try
        {
            await controller.SetStoreDecredLikePaymentMethod("DCR", model);
        }
        catch (NullReferenceException)
        {
            // StoreRepository is null in offline unit test; StoreData is mutated right before UpdateStore.
        }

        var saved = store.GetPaymentMethodConfig<DecredPaymentPromptDetails>(DcrPmi, handlers);
        Assert.NotNull(saved);
        Assert.Equal("store-a", saved.AccountName,
            $"Non-admin store owner must not change AccountName from 'store-a' to '{saved.AccountName}'");
    }

    [UnitTest]
    public static async Task SetStoreSettings_ServerAdminCanChangeAccountNameAndPersistsAssignment()
    {
        var accountStore = new InMemoryAccountStore();
        await accountStore.SetAssignedAccountAsync("store-a", "DCR", "store-a");
        var storeSaves = 0;
        var (controller, store, handlers) = CreateController(
            isServerAdmin: true,
            initialAccount: "store-a",
            accountStore: accountStore,
            updateStoreOverride: _ =>
            {
                storeSaves++;
                return Task.CompletedTask;
            });
        var model = new DecredStoreViewModel
        {
            Enabled = true,
            AccountName = "store-b"
        };

        var result = await controller.SetStoreDecredLikePaymentMethod("DCR", model);
        Assert.True(result is RedirectToActionResult);
        Assert.Equal(1, storeSaves);

        var saved = store.GetPaymentMethodConfig<DecredPaymentPromptDetails>(DcrPmi, handlers);
        Assert.NotNull(saved);
        Assert.Equal("store-b", saved.AccountName);
        Assert.Equal("store-b", await accountStore.GetAssignedAccountAsync("store-a", "DCR"),
            "Server admin account change must persist to IDecredAccountAssignmentStore after UpdateStore");
    }

    [UnitTest]
    public static async Task StoreSettings_UnassignedStoreShowsDisabledAndBlocksNonAdminSelfAttach()
    {
        var accountStore = new InMemoryAccountStore();
        var storeSaves = 0;
        var (controller, store, _) = CreateController(
            isServerAdmin: false,
            initialAccount: null,
            accountStore: accountStore,
            updateStoreOverride: _ =>
            {
                storeSaves++;
                return Task.CompletedTask;
            });

        var getView = await controller.GetStoreDecredLikePaymentMethod("DCR") as ViewResult;
        Assert.NotNull(getView);
        var getModel = getView.Model as DecredStoreViewModel;
        Assert.NotNull(getModel);
        Assert.False(getModel.Enabled, "Unconfigured store must not show DCR as enabled");
        Assert.False(getModel.HasAssignedAccount);

        var postResult = await controller.SetStoreDecredLikePaymentMethod("DCR", new DecredStoreViewModel
        {
            Enabled = true,
            AccountName = "default"
        });
        Assert.True(postResult is ViewResult);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains("server administrator must assign", controller.ModelState[string.Empty]?.Errors[0].ErrorMessage);
        Assert.Equal(0, storeSaves);
        Assert.Null(store.GetPaymentMethodConfig(DcrPmi));
    }

    [UnitTest]
    public static async Task SetStoreSettings_RejectsZeroAndNegativeConfirmationThreshold()
    {
        foreach (var invalidThreshold in new[] { 0, -1 })
        {
            var (controller, _, _) = CreateController(isServerAdmin: true, initialAccount: "default");
            var model = new DecredStoreViewModel
            {
                Enabled = true,
                AccountName = "default",
                InvoiceSettledConfirmationThreshold = invalidThreshold
            };

            var result = await controller.SetStoreDecredLikePaymentMethod("DCR", model);
            Assert.True(result is ViewResult,
                $"Confirmation threshold {invalidThreshold} must return ViewResult with ModelState error");
            Assert.False(controller.ModelState.IsValid);
            var error = controller.ModelState[nameof(DecredStoreViewModel.InvoiceSettledConfirmationThreshold)]?.Errors[0].ErrorMessage;
            Assert.Contains("at least 1", error);
        }
    }

    static StubHttpMessageHandler CreateSendFailureHandler(Func<Exception> sendFromException)
    {
        return new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getbalance")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"balances":[{"accountname":"default","spendable":10.0,"total":10.0,"unconfirmed":0.0}],"totalspendable":10.0,"cumulativetotal":10.0,"totalunconfirmed":0.0},"error":null}""");
            if (method == "validateaddress")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"isvalid":true,"address":"DsValidDest","ismine":false},"error":null}""");
            if (method == "sendfrom")
                throw sendFromException();
            throw new InvalidOperationException($"Unexpected method {method}");
        });
    }

    [UnitTest]
    public static async Task WalletSend_TimeoutOnSendFrom_ConsumesTokenAndClearsModelStateToken()
    {
        var tracker = new DecredSendTracker();
        var token = tracker.IssueSubmissionToken();
        var handler = CreateSendFailureHandler(() => new TaskCanceledException("The request timed out."));
        var (controller, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: tracker);

        controller.ModelState.SetModelValue(nameof(DecredWalletSendViewModel.SubmissionToken), token, token);
        controller.ModelState.MarkFieldValid(nameof(DecredWalletSendViewModel.SubmissionToken));
        var model = new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.0m,
            ExpectedAccountName = "default",
            SubmissionToken = token
        };

        var result = await controller.WalletSend("DCR", model);

        Assert.True(result is ViewResult, "Timeout on sendfrom must return ViewResult with ModelState error");
        Assert.False(controller.ModelState.IsValid);
        var error = controller.ModelState[string.Empty]?.Errors[0].ErrorMessage;
        Assert.Contains("before retrying", error);
        Assert.False(controller.ModelState.ContainsKey(nameof(DecredWalletSendViewModel.SubmissionToken)),
            "ModelState[SubmissionToken] must be cleared so Razor renders the newly rotated token");
        Assert.False(string.Equals(token, model.SubmissionToken, StringComparison.Ordinal));
        Assert.Equal(DecredSendAcquireResult.DuplicateSubmission,
            tracker.TryAcquire("DCR", "default", token, out _));
    }

    [UnitTest]
    public static async Task WalletSend_Http504AndEmptyTxId_TreatedAsAmbiguousAndConsumeToken()
    {
        foreach (var badResponse in new[]
        {
            StubHttpMessageHandler.JsonResponse("<html>504 Gateway Timeout</html>", System.Net.HttpStatusCode.GatewayTimeout),
            StubHttpMessageHandler.JsonResponse("""{"result":"","error":null}""")
        })
        {
            var tracker = new DecredSendTracker();
            var token = tracker.IssueSubmissionToken();
            var handler = new StubHttpMessageHandler(async (req, _) =>
            {
                var body = await req.Content!.ReadAsStringAsync();
                var method = (string)JObject.Parse(body)["method"];
                if (method == "getbalance")
                    return StubHttpMessageHandler.JsonResponse(
                        """{"result":{"balances":[{"accountname":"default","spendable":10.0,"total":10.0,"unconfirmed":0.0}],"totalspendable":10.0,"cumulativetotal":10.0,"totalunconfirmed":0.0},"error":null}""");
                if (method == "validateaddress")
                    return StubHttpMessageHandler.JsonResponse(
                        """{"result":{"isvalid":true,"address":"DsValidDest","ismine":false},"error":null}""");
                if (method == "sendfrom")
                    return badResponse;
                throw new InvalidOperationException($"Unexpected method {method}");
            });

            var (controller, _, _) = CreateController(
                isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: tracker);
            var result = await controller.WalletSend("DCR", new DecredWalletSendViewModel
            {
                DestinationAddress = "DsValidDest",
                Amount = 1.0m,
                ExpectedAccountName = "default",
                SubmissionToken = token
            });

            Assert.True(result is ViewResult);
            Assert.False(controller.ModelState.IsValid);
            Assert.Contains("before retrying", controller.ModelState[string.Empty]?.Errors[0].ErrorMessage);
            Assert.Equal(DecredSendAcquireResult.DuplicateSubmission,
                tracker.TryAcquire("DCR", "default", token, out _));
        }
    }

    [UnitTest]
    public static async Task WalletSend_HttpRequestExceptionOnSendFrom_ReturnsViewWithModelError()
    {
        var tracker = new DecredSendTracker();
        var token = tracker.IssueSubmissionToken();
        var handler = CreateSendFailureHandler(() => new System.Net.Http.HttpRequestException("Connection reset"));
        var (controller, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: tracker);

        var result = await controller.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.0m,
            ExpectedAccountName = "default",
            SubmissionToken = token
        });

        Assert.True(result is ViewResult, "HttpRequestException on sendfrom must return ViewResult with ModelState error");
        Assert.False(controller.ModelState.IsValid);
        var error = controller.ModelState[string.Empty]?.Errors[0].ErrorMessage;
        Assert.Contains("before retrying", error);
        Assert.Equal(DecredSendAcquireResult.DuplicateSubmission,
            tracker.TryAcquire("DCR", "default", token, out _));
    }

    [UnitTest]
    public static async Task GetStoreSettings_ServerAdminPopulatesAccountsBalanceAndRecentTransactions()
    {
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var parsed = JObject.Parse(body);
            var method = (string)parsed["method"];
            if (method == "getbalance")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"balances":[{"accountname":"default","spendable":1.5,"total":2.0,"unconfirmed":0.5},{"accountname":"store-a","spendable":12.25,"total":14.75,"unconfirmed":2.5}],"totalspendable":13.75,"cumulativetotal":16.75,"totalunconfirmed":3.0},"error":null}""");
            if (method == "listtransactions")
            {
                var parms = (JArray)parsed["params"];
                Assert.Equal("store-a", (string)parms[0]);
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":[{"account":"store-a","address":"DsAddr1","amount":1.25,"category":"receive","confirmations":6,"time":1700000100,"txid":"tx_older"},{"account":"store-a","address":"DsAddr2","amount":-0.5,"category":"send","confirmations":2,"time":1700000200,"txid":"tx_newer"}],"error":null}""");
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var (controller, _, _) = CreateController(isServerAdmin: true, initialAccount: "store-a", rpcHandler: handler);
        var scopedKey = DecredLikeStoreController.GetReceiveAddressTempDataKey("store-a", "DCR");
        controller.TempData[scopedKey] = "DsReceiveAddr123";
        controller.TempData[DecredLikeStoreController.GetReceiveAddressTempDataKey("other-store", "DCR")] = "DsOtherStoreAddr";

        var result = await controller.GetStoreDecredLikePaymentMethod("DCR");
        var view = result as ViewResult;
        Assert.NotNull(view);
        var model = view.Model as DecredStoreViewModel;
        Assert.NotNull(model);

        Assert.Equal(2, model.AvailableAccounts.Count);
        Assert.Equal(12.25m, model.SpendableBalance);
        Assert.Equal(14.75m, model.TotalBalance);
        Assert.Equal(2.5m, model.UnconfirmedBalance);
        Assert.Equal("DsReceiveAddr123", model.GeneratedReceiveAddress);
        Assert.Equal(2, model.RecentTransactions.Count);
        Assert.Equal("tx_newer", model.RecentTransactions[0].TxId);
        Assert.Equal("tx_older", model.RecentTransactions[1].TxId);
    }

    [UnitTest]
    public static async Task GetStoreSettings_NonAdminDoesNotQuerySharedWalletAccountsOrTransactions()
    {
        var rpcCalls = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            rpcCalls.Add((string)JObject.Parse(body)["method"]);
            throw new InvalidOperationException("Non-admin settings view must not call wallet RPCs");
        });

        var (controller, _, _) = CreateController(isServerAdmin: false, initialAccount: "store-a", rpcHandler: handler);

        var result = await controller.GetStoreDecredLikePaymentMethod("DCR");
        var view = result as ViewResult;
        Assert.NotNull(view);
        var model = view.Model as DecredStoreViewModel;
        Assert.NotNull(model);

        Assert.Equal(0, rpcCalls.Count);
        Assert.Equal(0, model.AvailableAccounts.Count);
        Assert.Equal(0, model.RecentTransactions.Count);
    }

    [UnitTest]
    public static async Task CreateAccount_ServerAdminCallsCreateNewAccountRpc()
    {
        string createdAccount = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var parsed = JObject.Parse(body);
            Assert.Equal("createnewaccount", (string)parsed["method"]);
            createdAccount = (string)((JArray)parsed["params"])[0];
            return StubHttpMessageHandler.JsonResponse("""{"result":null,"error":null}""");
        });

        var (controller, _, _) = CreateController(isServerAdmin: true, initialAccount: "default", rpcHandler: handler);

        var blankResult = await controller.CreateAccount("DCR", "   ");
        Assert.True(blankResult is RedirectToActionResult);
        Assert.Null(createdAccount);
        Assert.Contains("required", controller.TempData[WellKnownTempData.ErrorMessage] as string);

        var result = await controller.CreateAccount("DCR", "  merchant-b  ");
        Assert.True(result is RedirectToActionResult);
        Assert.Equal("merchant-b", createdAccount);
        Assert.Contains("merchant-b", controller.TempData[WellKnownTempData.SuccessMessage] as string);
    }

    [UnitTest]
    public static async Task GenerateReceiveAddress_ServerAdminStoresAddressInTempData()
    {
        string requestedAccount = null;
        string gapPolicy = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var parsed = JObject.Parse(body);
            Assert.Equal("getnewaddress", (string)parsed["method"]);
            var parms = (JArray)parsed["params"];
            requestedAccount = (string)parms[0];
            gapPolicy = (string)parms[1];
            return StubHttpMessageHandler.JsonResponse("""{"result":"DsNewReceiveAddr99","error":null}""");
        });

        var (controller, _, _) = CreateController(isServerAdmin: true, initialAccount: "store-a", rpcHandler: handler);

        var result = await controller.GenerateReceiveAddress("DCR");
        Assert.True(result is RedirectToActionResult);
        Assert.Equal("store-a", requestedAccount);
        Assert.Equal("ignore", gapPolicy);
        var scopedKey = DecredLikeStoreController.GetReceiveAddressTempDataKey("store-a", "DCR");
        Assert.Equal("DsNewReceiveAddr99", controller.TempData[scopedKey] as string);
        Assert.Null(controller.TempData["DecredReceiveAddress"]);
        Assert.Contains("store-a", controller.TempData[WellKnownTempData.SuccessMessage] as string);
    }

    [UnitTest]
    public static void AdminWalletActions_RequireServerAdminAndAntiForgery()
    {
        var controllerType = typeof(DecredLikeStoreController);
        var classAuth = controllerType.GetCustomAttributes<AuthorizeAttribute>()
            .FirstOrDefault(a => a.Policy == Policies.CanModifyStoreSettings);
        Assert.NotNull(classAuth, "DecredLikeStoreController must require Policies.CanModifyStoreSettings");

        foreach (var actionName in new[] { nameof(DecredLikeStoreController.CreateAccount), nameof(DecredLikeStoreController.GenerateReceiveAddress) })
        {
            var method = controllerType.GetMethod(actionName);
            Assert.NotNull(method, $"Missing action {actionName}");
            Assert.True(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null,
                $"{actionName} must require ValidateAntiForgeryToken");
            var auth = method.GetCustomAttributes<AuthorizeAttribute>()
                .FirstOrDefault(a => a.Policy == Policies.CanModifyServerSettings);
            Assert.NotNull(auth, $"{actionName} must require Policies.CanModifyServerSettings");
        }

        var walletSendGet = controllerType.GetMethod(nameof(DecredLikeStoreController.WalletSend), [typeof(string)]);
        Assert.NotNull(walletSendGet, "Missing WalletSend(string) GET overload");
        Assert.NotNull(
            walletSendGet.GetCustomAttributes<AuthorizeAttribute>()
                .FirstOrDefault(a => a.Policy == Policies.CanModifyServerSettings),
            "WalletSend GET must require Policies.CanModifyServerSettings");

        var walletSendPost = controllerType.GetMethod(
            nameof(DecredLikeStoreController.WalletSend), [typeof(string), typeof(DecredWalletSendViewModel)]);
        Assert.NotNull(walletSendPost, "Missing WalletSend(string, DecredWalletSendViewModel) POST overload");
        Assert.True(walletSendPost.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null,
            "WalletSend POST must require ValidateAntiForgeryToken");
        Assert.NotNull(
            walletSendPost.GetCustomAttributes<AuthorizeAttribute>()
                .FirstOrDefault(a => a.Policy == Policies.CanModifyServerSettings),
            "WalletSend POST must require Policies.CanModifyServerSettings");

        var setMethod = controllerType.GetMethod(
            nameof(DecredLikeStoreController.SetStoreDecredLikePaymentMethod),
            [typeof(string), typeof(DecredStoreViewModel)]);
        Assert.NotNull(setMethod, "Missing SetStoreDecredLikePaymentMethod POST action");
        Assert.True(setMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null,
            "SetStoreDecredLikePaymentMethod POST must require ValidateAntiForgeryToken");
    }

    [UnitTest]
    public static async Task SetStoreSettings_WhenUpdateStoreFails_DoesNotMutateAssignedAccountStore()
    {
        var accountStore = new InMemoryAccountStore();
        await accountStore.SetAssignedAccountAsync("store-a", "DCR", "store-a");
        var (controller, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "store-a", accountStore: accountStore);

        await Assert.ThrowsAsync<NullReferenceException>(() =>
            controller.SetStoreDecredLikePaymentMethod("DCR", new DecredStoreViewModel
            {
                Enabled = true,
                AccountName = "store-b"
            }));

        Assert.Equal("store-a", await accountStore.GetAssignedAccountAsync("store-a", "DCR"),
            "SetAssignedAccountAsync must not commit before StoreRepository.UpdateStore succeeds");
    }

    [UnitTest]
    public static async Task WalletSend_ConcurrentAndDuplicateSubmissions_Rejected()
    {
        int sendCalls = 0;
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource<System.Net.Http.HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getbalance")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"balances":[{"accountname":"default","spendable":10.0,"total":10.0,"unconfirmed":0.0}],"totalspendable":10.0,"cumulativetotal":10.0,"totalunconfirmed":0.0},"error":null}""");
            if (method == "validateaddress")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"isvalid":true,"address":"DsValidDest","ismine":false},"error":null}""");
            if (method == "sendfrom")
            {
                sendCalls++;
                sendStarted.TrySetResult();
                return await releaseSend.Task;
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var sharedTracker = new DecredSendTracker();
        var (firstController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: sharedTracker);
        var (secondController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: sharedTracker);

        var getRes = await firstController.WalletSend("DCR") as ViewResult;
        Assert.NotNull(getRes);
        var getModel = getRes.Model as DecredWalletSendViewModel;
        Assert.NotNull(getModel);
        Assert.False(string.IsNullOrWhiteSpace(getModel.SubmissionToken));

        var firstTask = firstController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 4.0m,
            SubmissionToken = getModel.SubmissionToken
        });
        await sendStarted.Task;

        // Concurrent submission for same account with a distinct token must be rejected while sendfrom is in flight.
        var concurrentRes = await secondController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 4.0m,
            ExpectedAccountName = "default",
            SubmissionToken = sharedTracker.IssueSubmissionToken()
        });
        Assert.True(concurrentRes is ViewResult);
        Assert.False(secondController.ModelState.IsValid);
        Assert.Contains("already being sent", secondController.ModelState[string.Empty]?.Errors[0].ErrorMessage);
        Assert.Equal(1, sendCalls);

        // Missing SubmissionToken must fail closed instead of bypassing replay protection.
        var (noTokenController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: sharedTracker);
        var noTokenRes = await noTokenController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 4.0m,
            ExpectedAccountName = "default",
            SubmissionToken = ""
        });
        Assert.True(noTokenRes is ViewResult);
        Assert.False(noTokenController.ModelState.IsValid);
        Assert.Contains("Missing send form token", noTokenController.ModelState[string.Empty]?.Errors[0].ErrorMessage);
        Assert.Equal(1, sendCalls);

        releaseSend.SetResult(StubHttpMessageHandler.JsonResponse("""{"result":"txid-ok-1","error":null}"""));
        var firstRes = await firstTask;
        Assert.True(firstRes is RedirectToActionResult);

        // Replaying the consumed submission token after completion must also be rejected.
        var (replayController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler, sendTracker: sharedTracker);
        var replayRes = await replayController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 4.0m,
            SubmissionToken = getModel.SubmissionToken
        });
        Assert.True(replayRes is ViewResult);
        Assert.False(replayController.ModelState.IsValid);
        Assert.Contains("already submitted", replayController.ModelState[string.Empty]?.Errors[0].ErrorMessage);
        Assert.Equal(1, sendCalls);
    }

    [UnitTest]
    public static async Task GetStoreSettingsAndWalletSend_RpcReadFailures_SetLoadFailedFlags()
    {
        var failingHandler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse("Internal Server Error", System.Net.HttpStatusCode.InternalServerError));

        var (settingsController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "store-a", rpcHandler: failingHandler);
        var settingsView = await settingsController.GetStoreDecredLikePaymentMethod("DCR") as ViewResult;
        Assert.NotNull(settingsView);
        var settingsModel = settingsView.Model as DecredStoreViewModel;
        Assert.NotNull(settingsModel);
        Assert.True(settingsModel.BalanceLoadFailed, "BalanceLoadFailed must be true when getbalance fails");
        Assert.True(settingsModel.RecentTransactionsLoadFailed, "RecentTransactionsLoadFailed must be true when listtransactions fails");

        var (sendController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "store-a", rpcHandler: failingHandler);
        var sendGetView = await sendController.WalletSend("DCR") as ViewResult;
        Assert.NotNull(sendGetView);
        var sendGetModel = sendGetView.Model as DecredWalletSendViewModel;
        Assert.NotNull(sendGetModel);
        Assert.True(sendGetModel.BalanceLoadFailed);

        var sendPostView = await sendController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.0m
        });
        Assert.True(sendPostView is ViewResult);
        Assert.False(sendController.ModelState.IsValid);
        var balanceErr = sendController.ModelState[string.Empty]?.Errors[0].ErrorMessage;
        Assert.Contains("Could not load the current spendable balance", balanceErr);

        // Null listtransactions result must also set RecentTransactionsLoadFailed.
        var nullTxHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getbalance")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"balances":[{"accountname":"store-a","spendable":1.0,"total":1.0,"unconfirmed":0.0}]},"error":null}""");
            return StubHttpMessageHandler.JsonResponse("""{"result":null,"error":null}""");
        });
        var (nullTxController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "store-a", rpcHandler: nullTxHandler);
        var nullTxView = await nullTxController.GetStoreDecredLikePaymentMethod("DCR") as ViewResult;
        Assert.NotNull(nullTxView);
        var nullTxModel = nullTxView.Model as DecredStoreViewModel;
        Assert.NotNull(nullTxModel);
        Assert.True(nullTxModel.RecentTransactionsLoadFailed,
            "Null listtransactions result must set RecentTransactionsLoadFailed");
    }

    [UnitTest]
    public static async Task WalletSend_RejectsAccountSwitchToctouAndSubAtomPrecision()
    {
        var sendCalls = 0;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getbalance")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"balances":[{"accountname":"store-b","spendable":10.0,"total":10.0,"unconfirmed":0.0}]},"error":null}""");
            if (method == "validateaddress")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"isvalid":true,"address":"DsValidDest","ismine":false},"error":null}""");
            if (method == "sendfrom")
            {
                sendCalls++;
                return StubHttpMessageHandler.JsonResponse("""{"result":"tx-should-not-run","error":null}""");
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var tracker = new DecredSendTracker();
        var (controller, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "store-b", rpcHandler: handler, sendTracker: tracker);

        // Account switched from store-a to store-b between GET and POST -> rejected.
        var switchRes = await controller.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "  DsValidDest  ",
            Amount = 1.0m,
            ExpectedAccountName = "store-a",
            SubmissionToken = tracker.IssueSubmissionToken()
        });
        Assert.True(switchRes is ViewResult);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains("changed from 'store-a' to 'store-b'", controller.ModelState[string.Empty]?.Errors[0].ErrorMessage);
        Assert.Equal(0, sendCalls);

        // More than 8 decimal places -> rejected.
        var (precController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "store-b", rpcHandler: handler, sendTracker: tracker);
        var precRes = await precController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.000000001m,
            ExpectedAccountName = "store-b",
            SubmissionToken = tracker.IssueSubmissionToken()
        });
        Assert.True(precRes is ViewResult);
        Assert.False(precController.ModelState.IsValid);
        Assert.Contains("8 decimal places", precController.ModelState[nameof(DecredWalletSendViewModel.Amount)]?.Errors[0].ErrorMessage);
        Assert.Equal(0, sendCalls);
    }

    [UnitTest]
    public static async Task WatchingOnlyWallet_BlocksSendAndCreateAccountAndPopulatesViewModel()
    {
        var rpcCalls = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            rpcCalls.Add(method);
            return method switch
            {
                "getinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":500,"balance":5.0,"txfee":0.0001},"error":null}"""),
                "syncstatus" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}"""),
                "walletinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":false,"txfee":0.0001},"error":null}"""),
                "getbalance" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"balances":[{"accountname":"default","spendable":5.0,"total":5.0,"unconfirmed":0.0}]},"error":null}"""),
                "listtransactions" => StubHttpMessageHandler.JsonResponse("""{"result":[],"error":null}"""),
                _ => throw new InvalidOperationException($"Unexpected method {method}")
            };
        });

        var config = new DecredLikeConfiguration();
        config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://127.0.0.1:9110")
        };
        var rpcProvider = new DecredRpcProvider(
            config,
            new FixedHttpClientFactory(new System.Net.Http.HttpClient(handler)),
            NullLogger<DecredRpcProvider>.Instance);
        await rpcProvider.UpdateSummary("DCR");
        Assert.True(rpcProvider.GetSummary("DCR")!.IsWatchingOnly);

        var (controller, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcProviderOverride: rpcProvider);

        // Settings view reflects watch-only mode.
        var settingsResult = await controller.GetStoreDecredLikePaymentMethod("DCR") as ViewResult;
        Assert.NotNull(settingsResult);
        var model = settingsResult.Model as DecredStoreViewModel;
        Assert.NotNull(model);
        Assert.True(model.IsWatchingOnly);

        rpcCalls.Clear();

        // GET WalletSend redirects with watch-only notice and calls no RPCs.
        var sendGet = await controller.WalletSend("DCR") as RedirectToActionResult;
        Assert.NotNull(sendGet);
        Assert.Equal(nameof(DecredLikeStoreController.GetStoreDecredLikePaymentMethod), sendGet.ActionName);
        Assert.Contains("watch-only", controller.TempData[WellKnownTempData.ErrorMessage] as string);
        Assert.Equal(0, rpcCalls.Count);

        // POST WalletSend redirects with watch-only notice and never calls sendfrom.
        var sendPost = await controller.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.0m
        }) as RedirectToActionResult;
        Assert.NotNull(sendPost);
        Assert.Contains("watch-only", controller.TempData[WellKnownTempData.ErrorMessage] as string);
        Assert.Equal(0, rpcCalls.Count);

        // CreateAccount redirects with watch-only notice and never calls createnewaccount.
        var createAcct = await controller.CreateAccount("DCR", "store-2") as RedirectToActionResult;
        Assert.NotNull(createAcct);
        Assert.Contains("watch-only", controller.TempData[WellKnownTempData.ErrorMessage] as string);
        Assert.Equal(0, rpcCalls.Count);
    }

    [UnitTest]
    public static async Task ImportXpubAccount_ValidatesKeyAndImportsOverRpc()
    {
        // Action must require CanModifyServerSettings and anti-forgery.
        var method = typeof(DecredLikeStoreController).GetMethod(nameof(DecredLikeStoreController.ImportXpubAccount));
        Assert.NotNull(method);
        var authAttrs = method.GetCustomAttributes<AuthorizeAttribute>().ToArray();
        Assert.True(authAttrs.Any(a => a.Policy == Policies.CanModifyServerSettings),
            "ImportXpubAccount must be restricted to server administrators");
        Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());

        var validDpub = DecredExtendedKeyValidatorTests.MakeExtendedKey(0x02fda926, 0x02);
        var invalidDprv = DecredExtendedKeyValidatorTests.MakeExtendedKey(0x02fda4e8, 0x00);

        string capturedName = null;
        string capturedKey = null;
        int importCalls = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var parsed = JObject.Parse(body);
            Assert.Equal("importxpub", (string)parsed["method"]);
            importCalls++;
            capturedName = (string)parsed["params"]![0];
            capturedKey = (string)parsed["params"]![1];
            return StubHttpMessageHandler.JsonResponse("""{"result":null,"error":null}""");
        });

        var (controller, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: handler);

        // Private extended key rejected locally before any RPC call and never echoed.
        var privRes = await controller.ImportXpubAccount("DCR", "cold-store", invalidDprv) as RedirectToActionResult;
        Assert.NotNull(privRes);
        Assert.Equal(0, importCalls);
        var privErr = controller.TempData[WellKnownTempData.ErrorMessage] as string;
        Assert.Contains("Private extended keys cannot be imported", privErr);
        Assert.False(privErr.Contains(invalidDprv, StringComparison.Ordinal));

        // Reserved "imported" account name rejected locally.
        var reservedRes = await controller.ImportXpubAccount("DCR", "imported", validDpub) as RedirectToActionResult;
        Assert.NotNull(reservedRes);
        Assert.Equal(0, importCalls);
        Assert.Contains("reserved", controller.TempData[WellKnownTempData.ErrorMessage] as string);

        // Valid dpub succeeds with trimmed name and key.
        var okRes = await controller.ImportXpubAccount("DCR", "  cold-store  ", $"  {validDpub}  ") as RedirectToActionResult;
        Assert.NotNull(okRes);
        Assert.Equal(1, importCalls);
        Assert.Equal("cold-store", capturedName);
        Assert.Equal(validDpub, capturedKey);
        Assert.Contains("Imported watch-only account 'cold-store'", controller.TempData[WellKnownTempData.SuccessMessage] as string);

        // RPC error (e.g., wrong network) is surfaced cleanly.
        var errHandler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(
                """{"result":null,"error":{"code":-4,"message":"the provided serialized extended key is for the wrong network"}}"""));
        var (errController, _, _) = CreateController(
            isServerAdmin: true, initialAccount: "default", rpcHandler: errHandler);
        var errRes = await errController.ImportXpubAccount("DCR", "testnet-acct", validDpub) as RedirectToActionResult;
        Assert.NotNull(errRes);
        Assert.Contains("wrong network", errController.TempData[WellKnownTempData.ErrorMessage] as string);
    }
}
