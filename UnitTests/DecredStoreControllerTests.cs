using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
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

    static (DecredLikeStoreController Controller, StoreData Store, PaymentMethodHandlerDictionary Handlers) CreateController(
        bool isServerAdmin, string initialAccount, System.Net.Http.HttpMessageHandler rpcHandler = null)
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
        var handler = new DecredLikePaymentMethodHandler(network, rpcProvider);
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
}
