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
        DecredSendTracker sendTracker = null)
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
        var rpcProvider = new DecredRpcProvider(config, httpFactory, NullLogger<DecredRpcProvider>.Instance);
        var network = new DecredLikeSpecificBtcPayNetwork { CryptoCode = "DCR", Divisibility = 8 };
        var handler = new DecredLikePaymentMethodHandler(network, rpcProvider, accountStore);
        var handlers = new PaymentMethodHandlerDictionary([handler]);

        var authService = new StubAuthorizationService(isServerAdmin);
        var logger = NullLogger<DecredLikeStoreController>.Instance;
        var ctor = typeof(DecredLikeStoreController).GetConstructors()[0];
        var ctorParams = ctor.GetParameters();
        var args = new object[ctorParams.Length];
        for (int i = 0; i < ctorParams.Length; i++)
        {
            var pt = ctorParams[i].ParameterType;
            if (pt == typeof(DecredRpcProvider)) args[i] = rpcProvider;
            else if (pt == typeof(PaymentMethodHandlerDictionary)) args[i] = handlers;
            else if (pt == typeof(StoreRepository)) args[i] = null;
            else if (pt == typeof(ILogger<DecredLikeStoreController>)) args[i] = logger;
            else if (pt == typeof(IAuthorizationService)) args[i] = authService;
            else if (pt == typeof(IDecredAccountAssignmentStore)) args[i] = accountStore;
            else if (pt == typeof(DecredSendTracker)) args[i] = sendTracker;
            else throw new InvalidOperationException($"Unexpected constructor param {pt}");
        }
        var controller = (DecredLikeStoreController)ctor.Invoke(args);
        var store = new StoreData { Id = "store-a" };
        store.SetPaymentMethodConfig(DcrPmi, JObject.FromObject(new DecredPaymentPromptDetails
        {
            AccountName = initialAccount
        }));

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
    public static async Task SetStoreSettings_ServerAdminCanChangeAccountName()
    {
        var (controller, store, handlers) = CreateController(isServerAdmin: true, initialAccount: "store-a");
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
        Assert.Equal("store-b", saved.AccountName);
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
    public static async Task WalletSend_TimeoutOnSendFrom_ReturnsViewWithModelError()
    {
        var handler = CreateSendFailureHandler(() => new TaskCanceledException("The request timed out."));
        var (controller, _, _) = CreateController(isServerAdmin: true, initialAccount: "default", rpcHandler: handler);

        var result = await controller.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.0m
        });

        Assert.True(result is ViewResult, "Timeout on sendfrom must return ViewResult with ModelState error");
        Assert.False(controller.ModelState.IsValid);
        var error = controller.ModelState[string.Empty]?.Errors[0].ErrorMessage;
        Assert.Contains("before retrying", error);
    }

    [UnitTest]
    public static async Task WalletSend_HttpRequestExceptionOnSendFrom_ReturnsViewWithModelError()
    {
        var handler = CreateSendFailureHandler(() => new System.Net.Http.HttpRequestException("Connection reset"));
        var (controller, _, _) = CreateController(isServerAdmin: true, initialAccount: "default", rpcHandler: handler);

        var result = await controller.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 1.0m
        });

        Assert.True(result is ViewResult, "HttpRequestException on sendfrom must return ViewResult with ModelState error");
        Assert.False(controller.ModelState.IsValid);
        var error = controller.ModelState[string.Empty]?.Errors[0].ErrorMessage;
        Assert.Contains("before retrying", error);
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
        controller.TempData["DecredReceiveAddress"] = "DsReceiveAddr123";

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
        Assert.Equal("DsNewReceiveAddr99", controller.TempData["DecredReceiveAddress"] as string);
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

        // Concurrent submission for same account (even without a token) must be rejected while sendfrom is in flight.
        var concurrentRes = await secondController.WalletSend("DCR", new DecredWalletSendViewModel
        {
            DestinationAddress = "DsValidDest",
            Amount = 4.0m
        });
        Assert.True(concurrentRes is ViewResult);
        Assert.False(secondController.ModelState.IsValid);
        Assert.Contains("already being sent", secondController.ModelState[string.Empty]?.Errors[0].ErrorMessage);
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
    }
}
