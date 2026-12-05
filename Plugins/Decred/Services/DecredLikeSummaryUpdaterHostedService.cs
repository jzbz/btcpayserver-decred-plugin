using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.RPC;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Decred.Services;

public class DecredLikeSummaryUpdaterHostedService(
    DecredRpcProvider rpcProvider,
    EventAggregator eventAggregator,
    ILogger<DecredLikeSummaryUpdaterHostedService> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // BackgroundService links StartAsync's token to ExecuteAsync's stopping
        // token; decouple them so a short host startup timeout cannot kill the
        // polling loop after StartAsync returns.
        cancellationToken.ThrowIfCancellationRequested();
        return base.StartAsync(CancellationToken.None);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cryptoCodes = rpcProvider.GetCryptoCodes().ToList();
                foreach (var cryptoCode in cryptoCodes)
                {
                    var previouslyAvailable = rpcProvider.IsAvailable(cryptoCode);
                    await rpcProvider.UpdateSummary(cryptoCode, stoppingToken);
                    var nowAvailable = rpcProvider.IsAvailable(cryptoCode);

                    if (previouslyAvailable != nowAvailable)
                        eventAggregator.Publish(new DecredRpcProvider.DecredDaemonStateChange(cryptoCode));

                    // Trigger a payment re-check on every poll cycle so the listener
                    // catches payments even without external notifications.
                    if (nowAvailable)
                        eventAggregator.Publish(new DecredEvent(cryptoCode, Stopwatch.GetTimestamp()));
                }

                // Poll every 15 seconds when available, 10 seconds when not
                var allAvailable = cryptoCodes.All(rpcProvider.IsAvailable);
                await Task.Delay(allAvailable ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(10),
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in summary updater loop");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }
}
