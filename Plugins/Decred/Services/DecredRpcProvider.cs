using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.RPC.Models;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Decred.Services;

public class DecredRpcProvider
{
    readonly ImmutableDictionary<string, JsonRpcClient> _walletClients;
    readonly ILogger<DecredRpcProvider> _logger;
    readonly ConcurrentDictionary<string, DecredLikeSummary> _summaries = new();

    public class DecredDaemonStateChange
    {
        public string CryptoCode { get; set; }
    }

    public DecredRpcProvider(
        DecredLikeConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        ILogger<DecredRpcProvider> logger)
    {
        _logger = logger;
        var walletClients = ImmutableDictionary.CreateBuilder<string, JsonRpcClient>();

        foreach (var (cryptoCode, item) in configuration.DecredLikeConfigurationItems)
        {
            var walletHttpClient = httpClientFactory.CreateClient($"{cryptoCode}client");
            walletClients.Add(cryptoCode, new JsonRpcClient(item.WalletRpcUri, walletHttpClient));
        }

        _walletClients = walletClients.ToImmutable();
    }

    public DecredLikeSummary GetSummary(string cryptoCode)
    {
        _summaries.TryGetValue(cryptoCode, out var summary);
        return summary;
    }

    public IEnumerable<string> GetCryptoCodes() => _walletClients.Keys;

    public JsonRpcClient GetWalletClient(string cryptoCode) =>
        _walletClients.TryGetValue(cryptoCode, out var client) ? client : null;

    public bool IsAvailable(string cryptoCode) =>
        _summaries.TryGetValue(cryptoCode, out var s) && s.Synced && s.WalletAvailable;

    public async Task UpdateSummary(string cryptoCode, CancellationToken cancellationToken = default)
    {
        _summaries.TryGetValue(cryptoCode, out var previous);
        var previousAvailable = previous?.WalletAvailable ?? false;

        DecredLikeSummary updated;
        try
        {
            var walletClient = GetWalletClient(cryptoCode);
            if (walletClient == null)
            {
                _summaries[cryptoCode] = new DecredLikeSummary
                {
                    WalletAvailable = false,
                    Synced = false,
                    WalletHeight = previous?.WalletHeight ?? 0,
                    UpdatedAt = previous?.UpdatedAt ?? default
                };
                return;
            }

            var walletInfo = await walletClient.SendCommandAsync<WalletGetInfoResponse>(
                "getinfo", cancellationToken: cancellationToken);

            bool synced;
            float? headersFetchProgress = null;
            try
            {
                // dcrwallet reports its own sync state; trust it rather than
                // inferring from the block height.
                var syncStatus = await walletClient.SendCommandAsync<SyncStatusResponse>(
                    "syncstatus", cancellationToken: cancellationToken);
                synced = syncStatus.Synced;
                headersFetchProgress = syncStatus.HeadersFetchProgress;
            }
            catch (JsonRpcException ex) when (ex.Code == -32601)
            {
                // Wallet does not support syncstatus; fall back to the crude check.
                synced = walletInfo.Blocks > 0;
            }

            updated = new DecredLikeSummary
            {
                WalletHeight = walletInfo.Blocks,
                WalletAvailable = true,
                Synced = synced,
                HeadersFetchProgress = headersFetchProgress,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            updated = new DecredLikeSummary
            {
                WalletAvailable = false,
                Synced = false,
                WalletHeight = previous?.WalletHeight ?? 0,
                UpdatedAt = previous?.UpdatedAt ?? default
            };
            _logger.LogWarning(ex, "Failed to get wallet info for {CryptoCode}", cryptoCode);
        }

        _summaries[cryptoCode] = updated;

        if (previousAvailable != updated.WalletAvailable)
        {
            _logger.LogInformation("{CryptoCode} wallet availability changed to {Available}",
                cryptoCode, updated.WalletAvailable);
        }
    }
}

public class DecredLikeSummary
{
    public bool Synced { get; set; }
    public long WalletHeight { get; set; }
    public float? HeadersFetchProgress { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool WalletAvailable { get; set; }
}
