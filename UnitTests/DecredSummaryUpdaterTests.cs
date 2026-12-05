using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredSummaryUpdaterTests
{
    sealed class EmptyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [UnitTest]
    public static async Task StartAsync_CancellingStartupToken_DoesNotStopBackgroundLoop()
    {
        var rpcProvider = new DecredRpcProvider(
            new DecredLikeConfiguration(),
            new EmptyHttpClientFactory(),
            NullLogger<DecredRpcProvider>.Instance);
        using var service = new DecredLikeSummaryUpdaterHostedService(
            rpcProvider,
            new EventAggregator(new Logs()),
            NullLogger<DecredLikeSummaryUpdaterHostedService>.Instance);

        using var startupCts = new CancellationTokenSource();
        await service.StartAsync(startupCts.Token);

        // Simulate host startup timeout/token completion after StartAsync has returned.
        startupCts.Cancel();
        await Task.Delay(50);

        var executeTask = service.ExecuteTask;
        Assert.NotNull(executeTask);
        Assert.False(executeTask.IsCompleted,
            "Cancelling StartAsync's startup token must not terminate ExecuteAsync");

        await service.StopAsync(CancellationToken.None);
        Assert.True(executeTask.IsCompleted, "StopAsync must stop ExecuteAsync cleanly");
    }
}
