using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Services;
using Microsoft.Extensions.Logging;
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
        int infoCalls = 0;
        int syncCalls = 0;
        var syncGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getinfo")
            {
                var call = System.Threading.Interlocked.Increment(ref infoCalls);
                var blocks = call == 1 ? 100 : 200;
                return StubHttpMessageHandler.JsonResponse(
                    $$"""{"result":{"version":1,"blocks":{{blocks}},"balance":0,"txfee":0},"error":null}""");
            }
            if (method == "syncstatus")
            {
                var call = System.Threading.Interlocked.Increment(ref syncCalls);
                if (call == 1)
                    return StubHttpMessageHandler.JsonResponse(
                        """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}""");

                syncStarted.TrySetResult();
                return await syncGate.Task;
            }
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":true,"cointype":42,"txfee":0.0001},"error":null}""");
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

    [UnitTest]
    public static async Task UpdateSummary_SyncStatusNonMethodNotFoundError_MarksWalletUnavailable()
    {
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":500,"balance":0,"txfee":0},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse("Service Unavailable", HttpStatusCode.ServiceUnavailable);
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":true,"cointype":42,"txfee":0.0001},"error":null}""");
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var provider = CreateProvider(handler);
        await provider.UpdateSummary("DCR");

        Assert.False(provider.IsAvailable("DCR"),
            "Transient HTTP 503 on syncstatus must not fall back to Blocks > 0 and mark wallet available");
        var summary = provider.GetSummary("DCR");
        Assert.NotNull(summary);
        Assert.False(summary.WalletAvailable);
        Assert.False(summary.Synced);
    }

    [UnitTest]
    public static async Task UpdateSummary_SyncStatusMethodNotFound_FallsBackToBlocksGtZero()
    {
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":500,"balance":0,"txfee":0},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":null,"error":{"code":-32601,"message":"Method not found"}}""");
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":null,"error":{"code":-32601,"message":"Method not found"}}""");
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var provider = CreateProvider(handler);
        await provider.UpdateSummary("DCR");

        Assert.True(provider.IsAvailable("DCR"),
            "Method-not-found (-32601) on syncstatus should fall back to Blocks > 0");
        Assert.Null(provider.GetSummary("DCR").HeadersFetchProgress);
    }

    [UnitTest]
    public static async Task UpdateSummary_CapturesHeadersFetchProgressFromSyncStatus()
    {
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":1234,"balance":0,"txfee":0},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":false,"initialblockdownload":true,"headersfetchprogress":0.425},"error":null}""");
            if (method == "walletinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":true,"cointype":42,"txfee":0.0001},"error":null}""");
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var provider = CreateProvider(handler);
        await provider.UpdateSummary("DCR");

        var summary = provider.GetSummary("DCR");
        Assert.NotNull(summary);
        Assert.True(summary.WalletAvailable);
        Assert.False(summary.Synced);
        Assert.Equal(1234L, summary.WalletHeight);
        Assert.Equal(0.425f, summary.HeadersFetchProgress);
    }

    sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [UnitTest]
    public static void Constructor_LogsWarningWhenTlsUnpinnedOrCleartextHttp()
    {
        var unpinnedConfig = new DecredLikeConfiguration();
        unpinnedConfig.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://dcrwallet:9110")
        };
        var unpinnedLogger = new RecordingLogger<DecredRpcProvider>();
        _ = new DecredRpcProvider(unpinnedConfig, new FixedHttpClientFactory(new HttpClient()), unpinnedLogger);
        Assert.Equal(1, unpinnedLogger.Entries.Count);
        Assert.Equal(LogLevel.Warning, unpinnedLogger.Entries[0].Level);
        Assert.Contains("BTCPAY_DCR_RPC_CERT", unpinnedLogger.Entries[0].Message);

        var httpConfig = new DecredLikeConfiguration();
        httpConfig.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("http://dcrwallet:9110")
        };
        var httpLogger = new RecordingLogger<DecredRpcProvider>();
        _ = new DecredRpcProvider(httpConfig, new FixedHttpClientFactory(new HttpClient()), httpLogger);
        Assert.Equal(1, httpLogger.Entries.Count);
        Assert.Equal(LogLevel.Warning, httpLogger.Entries[0].Level);
        Assert.Contains("cleartext", httpLogger.Entries[0].Message);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var pinnedConfig = new DecredLikeConfiguration();
        pinnedConfig.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://dcrwallet:9110"),
            RpcCertificate = cert
        };
        var pinnedLogger = new RecordingLogger<DecredRpcProvider>();
        _ = new DecredRpcProvider(pinnedConfig, new FixedHttpClientFactory(new HttpClient()), pinnedLogger);
        Assert.Equal(0, pinnedLogger.Entries.Count);

        // Embedded userinfo credentials in WalletRpcUri must never be logged.
        var credConfig = new DecredLikeConfiguration();
        credConfig.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://rpcuser:super-secret-pass@dcrwallet:9110")
        };
        var credLogger = new RecordingLogger<DecredRpcProvider>();
        _ = new DecredRpcProvider(credConfig, new FixedHttpClientFactory(new HttpClient()), credLogger);
        Assert.Equal(1, credLogger.Entries.Count);
        Assert.False(credLogger.Entries[0].Message.Contains("super-secret-pass", StringComparison.Ordinal),
            "WalletRpcUri userinfo must be stripped before logging");
        Assert.Contains("https://dcrwallet:9110", credLogger.Entries[0].Message);
    }

    [UnitTest]
    public static async Task UpdateSummary_ShutdownCancellation_PropagatesWithoutOverwritingSummary()
    {
        using var cts = new System.Threading.CancellationTokenSource();
        var logger = new RecordingLogger<DecredRpcProvider>();
        var handler = new StubHttpMessageHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"result":null,"error":null}"""));
        });

        var config = new DecredLikeConfiguration();
        config.DecredLikeConfigurationItems["DCR"] = new DecredLikeConfigurationItem
        {
            WalletRpcUri = new Uri("https://127.0.0.1:9110")
        };
        var provider = new DecredRpcProvider(config, new FixedHttpClientFactory(new HttpClient(handler)), logger);
        logger.Entries.Clear();

        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.UpdateSummary("DCR", cts.Token));
        Assert.Equal(0, logger.Entries.Count, "Shutdown cancellation must not log spurious wallet failure warnings");
        Assert.Null(provider.GetSummary("DCR"));
    }

    [UnitTest]
    public static async Task UpdateSummary_DetectsWatchingOnlyWalletFromWalletInfo()
    {
        // Case 1: dcrwallet watching-only omits "cointype" (omitempty on 0) and reports unlocked=false.
        var omittedCoinTypeHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            return method switch
            {
                "getinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":900,"balance":0,"txfee":0.0001},"error":null}"""),
                "syncstatus" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}"""),
                "walletinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":false,"txfee":0.0001},"error":null}"""),
                _ => throw new InvalidOperationException($"Unexpected method {method}")
            };
        });

        var woProvider = CreateProvider(omittedCoinTypeHandler);
        await woProvider.UpdateSummary("DCR");
        var woSummary = woProvider.GetSummary("DCR");
        Assert.NotNull(woSummary);
        Assert.True(woSummary.WalletAvailable);
        Assert.True(woSummary.Synced);
        Assert.True(woSummary.IsWatchingOnly, "Omitted cointype + unlocked=false must be detected as watch-only");

        // Case 2: explicit cointype=0 + unlocked=false is also watch-only.
        var explicitZeroHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            return method switch
            {
                "getinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":901,"balance":0,"txfee":0.0001},"error":null}"""),
                "syncstatus" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}"""),
                "walletinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":false,"cointype":0,"txfee":0.0001},"error":null}"""),
                _ => throw new InvalidOperationException($"Unexpected method {method}")
            };
        });

        var zeroProvider = CreateProvider(explicitZeroHandler);
        await zeroProvider.UpdateSummary("DCR");
        Assert.True(zeroProvider.GetSummary("DCR")!.IsWatchingOnly);

        // Case 3: locked hot wallet (unlocked=false, cointype=42) is NOT watch-only.
        var lockedHotHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            return method switch
            {
                "getinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":902,"balance":0,"txfee":0.0001},"error":null}"""),
                "syncstatus" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}"""),
                "walletinfo" => StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":false,"cointype":42,"txfee":0.0001},"error":null}"""),
                _ => throw new InvalidOperationException($"Unexpected method {method}")
            };
        });

        var lockedHotProvider = CreateProvider(lockedHotHandler);
        await lockedHotProvider.UpdateSummary("DCR");
        Assert.False(lockedHotProvider.GetSummary("DCR")!.IsWatchingOnly,
            "Locked hot wallet with non-zero cointype must not be classified as watch-only");

        // Case 4: transient walletinfo failure preserves IsWatchingOnly while marking unavailable.
        int callCount = 0;
        var transientHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var method = (string)JObject.Parse(body)["method"];
            if (method == "walletinfo")
            {
                if (System.Threading.Interlocked.Increment(ref callCount) > 1)
                    return StubHttpMessageHandler.JsonResponse("Service Unavailable", HttpStatusCode.ServiceUnavailable);
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"daemonconnected":true,"spv":true,"unlocked":false,"txfee":0.0001},"error":null}""");
            }
            if (method == "getinfo")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"version":1,"blocks":903,"balance":0,"txfee":0.0001},"error":null}""");
            if (method == "syncstatus")
                return StubHttpMessageHandler.JsonResponse(
                    """{"result":{"synced":true,"initialblockdownload":false,"headersfetchprogress":1.0},"error":null}""");
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var transientProvider = CreateProvider(transientHandler);
        await transientProvider.UpdateSummary("DCR");
        Assert.True(transientProvider.GetSummary("DCR")!.IsWatchingOnly);
        await transientProvider.UpdateSummary("DCR");
        var offline = transientProvider.GetSummary("DCR")!;
        Assert.False(offline.WalletAvailable);
        Assert.True(offline.IsWatchingOnly,
            "Transient outage must preserve IsWatchingOnly so Send stays hidden while offline");
    }
}
