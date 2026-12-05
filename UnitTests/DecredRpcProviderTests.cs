using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredRpcProviderTests
{
    sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    static DecredRpcProvider CreateProvider(HttpMessageHandler handler)
    {
        var config = new DecredLikeConfiguration();
        config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://127.0.0.1:9110")
        };
        return new DecredRpcProvider(
            config,
            new FixedHttpClientFactory(new HttpClient(handler)),
            NullLogger<DecredRpcProvider>.Instance);
    }

    [UnitTest]
    public static async Task UpdateSummary_PublishesImmutableSnapshotAtomicallyAfterBothRpcs()
    {
        int poll = 0;
        var syncGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getinfo")
            {
                poll++;
                var blocks = poll == 1 ? 100 : 200;
                return StubHttpMessageHandler.JsonResponse(
                    $$"""{"result":{"version":1,"blocks":{{blocks}},"balance":0,"txfee":0},"error":null}""");
            }
            if (method == "syncstatus")
            {
                if (poll == 1)
                    return StubHttpMessageHandler.JsonResponse(
                        """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}""");

                syncStarted.TrySetResult();
                return await syncGate.Task;
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var provider = CreateProvider(handler);
        await provider.UpdateSummary("DCR");
        var before = provider.GetSummary("DCR");
        Assert.NotNull(before);
        Assert.Equal(100L, before.WalletHeight);
        Assert.True(before.Synced);

        var secondUpdate = provider.UpdateSummary("DCR");
        await syncStarted.Task;

        // While syncstatus is in-flight, readers must not see half-updated WalletHeight=200 paired with stale Synced=true.
        var during = provider.GetSummary("DCR");
        Assert.Equal(100L, during.WalletHeight,
            $"GetSummary mutated in-place during await: expected WalletHeight=100, got {during.WalletHeight}");

        syncGate.SetResult(StubHttpMessageHandler.JsonResponse(
            """{"result":{"synced":false,"initialblockdownload":true,"headersfetchprogress":0.5},"error":null}"""));
        await secondUpdate;

        var after = provider.GetSummary("DCR");
        Assert.Equal(200L, after.WalletHeight);
        Assert.False(after.Synced);
        Assert.Equal(100L, before.WalletHeight,
            "Previously captured summary snapshot was mutated in-place instead of replaced");
    }
}
