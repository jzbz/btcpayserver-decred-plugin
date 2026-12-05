using System.Net.Http;
using System.Reflection;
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

        var field = typeof(DecredLikeSummaryUpdaterHostedService).GetField(
            "_updateTask", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var updateTask = (Task)field.GetValue(service);
        Assert.NotNull(updateTask);
        Assert.False(updateTask.IsCompleted,
            "Cancelling StartAsync's startup token must not terminate UpdateLoop");

        await service.StopAsync(CancellationToken.None);
        Assert.True(updateTask.IsCompleted, "StopAsync must stop UpdateLoop cleanly");
    }
}
