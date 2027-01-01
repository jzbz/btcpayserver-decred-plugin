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

    public sealed record DecredDaemonStateChange(string CryptoCode);

    public DecredRpcProvider(
        DecredLikeConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        ILogger<DecredRpcProvider> logger)
    {
        _logger = logger;
        var walletClients = ImmutableDictionary.CreateBuilder<string, JsonRpcClient>();

        foreach (var (cryptoCode, item) in configuration.DecredLikeConfigurationItems)
        {
            // SchemeAndServer omits any embedded userinfo credentials.
            var endpoint = item.WalletRpcUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped);
            if (!string.Equals(item.WalletRpcUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "{CryptoCode} wallet RPC URI {Endpoint} uses cleartext {Scheme}://; configure https:// with BTCPAY_{CryptoCode}_RPC_CERT.",
                    cryptoCode, endpoint, item.WalletRpcUri.Scheme, cryptoCode);
            }
            else if (!item.HasCertificatePinning)
            {
                _logger.LogWarning(
                    "{CryptoCode} wallet RPC TLS certificate pinning (BTCPAY_{CryptoCode}_RPC_CERT) is not configured; accepting any TLS certificate for {Endpoint}.",
                    cryptoCode, cryptoCode, endpoint);
            }
            else if (item.RpcCertificate == null && !string.IsNullOrWhiteSpace(item.RpcCertificatePath))
            {
                _logger.LogWarning(
                    "{CryptoCode} wallet RPC TLS certificate file '{CertPath}' does not exist yet; connections to {Endpoint} will fail closed until it is created.",
                    cryptoCode, item.RpcCertificatePath, endpoint);
            }

            var walletHttpClient = httpClientFactory.CreateClient($"{cryptoCode}client");
            walletClients.Add(cryptoCode, new JsonRpcClient(item.WalletRpcUri, walletHttpClient));
        }

        _walletClients = walletClients.ToImmutable();
    }

    public DecredLikeSummary? GetSummary(string cryptoCode) =>
        _summaries.TryGetValue(cryptoCode, out var summary) ? summary : null;

    public IEnumerable<string> GetCryptoCodes() => _walletClients.Keys;

    public JsonRpcClient? GetWalletClient(string cryptoCode) =>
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
                    IsWatchingOnly = previous?.IsWatchingOnly ?? false,
                    UpdatedAt = previous?.UpdatedAt ?? default
                };
                return;
            }

            var infoTask = walletClient.GetInfoAsync(cancellationToken);
            var syncTask = FetchSyncStatusAsync(walletClient, cancellationToken);
            var walletInfoTask = FetchWalletInfoAsync(walletClient, cancellationToken);
            await Task.WhenAll(infoTask, syncTask, walletInfoTask);

            var walletInfo = await infoTask
                ?? throw new InvalidOperationException("Wallet getinfo returned null.");
            var (hasSyncStatus, syncStatus) = await syncTask;
            var (hasWalletInfo, detailedWalletInfo) = await walletInfoTask;

            bool synced;
            float? headersFetchProgress = null;
            if (hasSyncStatus)
            {
                if (syncStatus == null)
                    throw new InvalidOperationException("Wallet syncstatus returned null.");
                synced = syncStatus.Synced;
                headersFetchProgress = syncStatus.HeadersFetchProgress;
            }
            else
            {
                // Wallet does not support syncstatus (-32601); fall back to Blocks > 0.
                synced = walletInfo.Blocks > 0;
            }

            bool isWatchingOnly = false;
            if (hasWalletInfo)
            {
                if (detailedWalletInfo == null)
                    throw new InvalidOperationException("Wallet walletinfo returned null.");
                isWatchingOnly = detailedWalletInfo.IsWatchingOnly;
            }

            updated = new DecredLikeSummary
            {
                WalletHeight = walletInfo.Blocks,
                WalletAvailable = true,
                Synced = synced,
                HeadersFetchProgress = headersFetchProgress,
                IsWatchingOnly = isWatchingOnly,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            updated = new DecredLikeSummary
            {
                WalletAvailable = false,
                Synced = false,
                WalletHeight = previous?.WalletHeight ?? 0,
                IsWatchingOnly = previous?.IsWatchingOnly ?? false,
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

    static async Task<(bool Supported, SyncStatusResponse? Status)> FetchSyncStatusAsync(
        JsonRpcClient walletClient, CancellationToken cancellationToken)
    {
        try
        {
            var status = await walletClient.SyncStatusAsync(cancellationToken);
            return (true, status);
        }
        catch (JsonRpcException ex) when (ex.IsRpcError && ex.Code == -32601)
        {
            return (false, null);
        }
    }

    static async Task<(bool Supported, WalletInfoResponse? Info)> FetchWalletInfoAsync(
        JsonRpcClient walletClient, CancellationToken cancellationToken)
    {
        try
        {
            var info = await walletClient.GetWalletInfoAsync(cancellationToken);
            return (true, info);
        }
        catch (JsonRpcException ex) when (ex.IsRpcError && ex.Code == -32601)
        {
            return (false, null);
        }
    }
}

public sealed record DecredLikeSummary
{
    public bool Synced { get; init; }
    public long WalletHeight { get; init; }
    public float? HeadersFetchProgress { get; init; }
    public bool IsWatchingOnly { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public bool WalletAvailable { get; init; }
}
