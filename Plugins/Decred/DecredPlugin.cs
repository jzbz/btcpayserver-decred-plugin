using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Abstractions.Services;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Services;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;
using NBXplorer;

namespace BTCPayServer.Plugins.Decred;

public class DecredPlugin : BaseBTCPayServerPlugin
{
    public override string Identifier => "BTCPayServer.Plugins.Decred";
    public override string Name => "Decred";
    public override string Description => "Enables receiving payments via Decred.";

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies =>
    [
        // Built against BTCPay Server 2.5.1 (uses SpeedPolicy.Normalize and
        // matches BTCPay 2.5+'s 1-confirmation minimum and security fixes).
        new() { Identifier = "BTCPayServer", Condition = ">=2.5.1" }
    ];

    public override void Execute(IServiceCollection services)
    {
        var network = new DecredLikeSpecificBtcPayNetwork
        {
            CryptoCode = "DCR",
            DisplayName = "Decred",
            Divisibility = 8,
            CryptoImagePath = "decred.svg",
            UriScheme = "decred",
            DefaultRateRules =
            [
                "DCR_X = DCR_BTC * BTC_X",
                "DCR_BTC = decred(DCR_BTC)",
                "DCR_USD = decred(DCR_USD)"
            ]
        };

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");
        var chainName = services is PluginServiceCollection pluginServices
            ? pluginServices.BootstrapServices.GetService<NBXplorerNetworkProvider>()?.NetworkType
            : null;
        var blockExplorerLink = GetBlockExplorerLink(chainName);

        services.AddDefaultPrettyName(pmi, network.DisplayName);
        services.AddBTCPayNetwork(network)
            .AddTransactionLinkProvider(pmi, new DefaultTransactionLinkProvider(blockExplorerLink));

        services.AddCurrencyData(new CurrencyData
        {
            Code = "DCR",
            Name = "Decred",
            Divisibility = 8,
            Symbol = null,
            Crypto = true
        });

        ConfigureDecredConfiguration(services);
        ConfigureDecredRates(services);

        services.AddSingleton<DecredRpcProvider>();
        services.AddSingleton<DecredSendTracker>();
        services.AddSingleton<IDecredAccountAssignmentStore, StoreRepositoryDecredAccountAssignmentStore>();
        services.AddStartupTask<DecredAccountAssignmentBackfillService>();
        services.AddHostedService<DecredLikeSummaryUpdaterHostedService>();
        services.AddHostedService<DecredListener>();

        services.AddSingleton<IPaymentMethodHandler>(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider,
                typeof(DecredLikePaymentMethodHandler), network));

        services.AddSingleton<ICheckoutModelExtension>(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider,
                typeof(DecredCheckoutModelExtension), network));

        services.AddSingleton<IPaymentLinkExtension>(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider,
                typeof(DecredPaymentLinkExtension), network));

        services.AddUIExtension("store-wallets-nav", "Decred/StoreWalletsNavDecredExtension");
        services.AddUIExtension("store-invoices-payments", "Decred/ViewDecredLikePaymentData");

        services.AddSingleton<ISyncSummaryProvider, DecredSyncSummaryProvider>();
    }

    internal static string GetBlockExplorerLink(ChainName? chainName) =>
        chainName is not null && chainName != ChainName.Mainnet
            ? "https://testnet.dcrdata.org/tx/{0}"
            : "https://dcrdata.decred.org/tx/{0}";

    static void ConfigureDecredConfiguration(IServiceCollection services)
    {
        services.AddSingleton(provider =>
        {
            var config = new DecredLikeConfiguration();
            var cryptoCode = "DCR";

            var prefix = $"BTCPAY_{cryptoCode}_";
            var walletUri = Environment.GetEnvironmentVariable(prefix + "WALLET_URI");
            var username = Environment.GetEnvironmentVariable(prefix + "RPC_USERNAME");
            var password = Environment.GetEnvironmentVariable(prefix + "RPC_PASSWORD");
            var certPath = Environment.GetEnvironmentVariable(prefix + "RPC_CERT");

            if (string.IsNullOrWhiteSpace(walletUri))
                return config;

            var uri = new Uri(walletUri);
            var rpcCert = LoadRpcCertificate(certPath);

            if (rpcCert != null && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"BTCPAY_{cryptoCode}_RPC_CERT requires an https:// BTCPAY_{cryptoCode}_WALLET_URI (got '{uri.Scheme}://').");

            config.DecredLikeConfigurationItems[cryptoCode] = new DecredLikeConfigurationItem
            {
                WalletRpcUri = uri,
                Username = username,
                Password = password,
                RpcCertificate = rpcCert
            };

            return config;
        });

        services.AddHttpClient("DCRclient")
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var config = provider.GetRequiredService<DecredLikeConfiguration>();
                var handler = new HttpClientHandler();
                handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                {
                    // Pin dcrwallet's rpc.cert when configured (BTCPAY_DCR_RPC_CERT).
                    if (config.DecredLikeConfigurationItems.TryGetValue("DCR", out var item) &&
                        item.RpcCertificate != null)
                    {
                        return cert != null &&
                            cert.RawData.AsSpan().SequenceEqual(item.RpcCertificate.RawData);
                    }

                    // dcrd/dcrwallet use self-signed TLS certs; without a pinned cert
                    // accept any, as the RPC endpoint lives on a private network.
                    return true;
                };
                return handler;
            })
            .ConfigureHttpClient((provider, client) =>
            {
                // Keep RPC calls from stalling the polling loop when the wallet
                // endpoint is unreachable.
                client.Timeout = TimeSpan.FromSeconds(15);

                var config = provider.GetRequiredService<DecredLikeConfiguration>();
                if (config.DecredLikeConfigurationItems.TryGetValue("DCR", out var item) &&
                    !string.IsNullOrEmpty(item.Username))
                {
                    var credentials = Convert.ToBase64String(
                        Encoding.UTF8.GetBytes($"{item.Username}:{item.Password}"));
                    client.DefaultRequestHeaders.Authorization =
                        new AuthenticationHeaderValue("Basic", credentials);
                }
            });
    }

    static void ConfigureDecredRates(IServiceCollection services)
    {
        services.AddHttpClient(DecredRateProvider.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All
            })
            .ConfigureHttpClient(client =>
            {
                // Keep rate fetches bounded so a stalled upstream falls over quickly.
                client.Timeout = TimeSpan.FromSeconds(10);
                var version = typeof(DecredPlugin).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
                client.DefaultRequestHeaders.UserAgent.Add(
                    new ProductInfoHeaderValue("BTCPayServer.Plugins.Decred", version));
            });

        services.AddRateProvider<DecredRateProvider>();
    }

    static X509Certificate2? LoadRpcCertificate(string? certPath)
    {
        if (string.IsNullOrWhiteSpace(certPath))
            return null;

        if (!File.Exists(certPath))
            throw new InvalidOperationException(
                $"BTCPAY_DCR_RPC_CERT points to '{certPath}' but the file does not exist.");

        // Fail closed: if the operator asked for pinning and the cert cannot be
        // loaded, refuse to start rather than silently accepting any certificate.
        return X509Certificate2.CreateFromPem(File.ReadAllText(certPath));
    }
}
