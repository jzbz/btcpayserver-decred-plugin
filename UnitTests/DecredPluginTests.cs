using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Configuration;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Services;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredPluginTests
{
    static string CreateTempSelfSignedCertPem()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var pem = cert.ExportCertificatePem();
        var path = Path.GetTempFileName();
        File.WriteAllText(path, pem);
        return path;
    }

    static ServiceProvider BuildPluginServices()
    {
        var services = new ServiceCollection();
        new DecredPlugin().Execute(services);
        return services.BuildServiceProvider();
    }

    static void WithEnv(string uri, string user, string pass, string certPath, Action body)
    {
        var oldUri = Environment.GetEnvironmentVariable("BTCPAY_DCR_WALLET_URI");
        var oldUser = Environment.GetEnvironmentVariable("BTCPAY_DCR_RPC_USERNAME");
        var oldPass = Environment.GetEnvironmentVariable("BTCPAY_DCR_RPC_PASSWORD");
        var oldCert = Environment.GetEnvironmentVariable("BTCPAY_DCR_RPC_CERT");
        try
        {
            Environment.SetEnvironmentVariable("BTCPAY_DCR_WALLET_URI", uri);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_USERNAME", user);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_PASSWORD", pass);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_CERT", certPath);
            body();
        }
        finally
        {
            Environment.SetEnvironmentVariable("BTCPAY_DCR_WALLET_URI", oldUri);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_PASSWORD", oldPass);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_CERT", oldCert);
        }
    }

    [UnitTest]
    public static void Configure_CertPinWithHttpUri_ThrowsInvalidOperationException()
    {
        var certPath = CreateTempSelfSignedCertPem();
        try
        {
            WithEnv("http://127.0.0.1:9110", "btcpay", "btcpay", certPath, () =>
            {
                using var sp = BuildPluginServices();
                var ex = Assert.Throws<InvalidOperationException>(() =>
                    sp.GetRequiredService<DecredLikeConfiguration>());
                Assert.Contains("https", ex.Message.ToLowerInvariant());
            });
        }
        finally
        {
            File.Delete(certPath);
        }
    }

    [UnitTest]
    public static void Configure_CertPinWithHttpsUri_Succeeds()
    {
        var certPath = CreateTempSelfSignedCertPem();
        try
        {
            WithEnv("https://127.0.0.1:9110", "btcpay", "btcpay", certPath, () =>
            {
                using var sp = BuildPluginServices();
                var config = sp.GetRequiredService<DecredLikeConfiguration>();
                Assert.True(config.DecredLikeConfigurationItems.ContainsKey("DCR"));
                Assert.NotNull(config.DecredLikeConfigurationItems["DCR"].RpcCertificate);
            });
        }
        finally
        {
            File.Delete(certPath);
        }
    }

    [UnitTest]
    public static void Configure_BasicAuthUsesUtf8ForNonAsciiCredentials()
    {
        const string user = "btcpay";
        const string pass = "pässwörd-€";
        WithEnv("https://127.0.0.1:9110", user, pass, null, () =>
        {
            using var sp = BuildPluginServices();
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var client = factory.CreateClient("DCRclient");
            var header = client.DefaultRequestHeaders.Authorization;
            Assert.NotNull(header);
            Assert.Equal("Basic", header.Scheme);
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter!));
            Assert.Equal($"{user}:{pass}", decoded);
        });
    }

    [UnitTest]
    public static void Configure_EmptyOrWhitespaceWalletUri_ReturnsEmptyConfig()
    {
        foreach (var emptyUri in new[] { "", "   " })
        {
            WithEnv(emptyUri, "btcpay", "btcpay", null, () =>
            {
                using var sp = BuildPluginServices();
                var config = sp.GetRequiredService<DecredLikeConfiguration>();
                Assert.Equal(0, config.DecredLikeConfigurationItems.Count);
            });
        }
    }

    [UnitTest]
    public static void Execute_RegistersDefaultPrettyNameAndNetworkAwareExplorerLink()
    {
        var services = new ServiceCollection();
        new DecredPlugin().Execute(services);
        using var sp = services.BuildServiceProvider();

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("DCR");
        var prettyNames = sp.GetServices<PrettyNameProvider.UntranslatedPrettyName>().ToList();
        Assert.True(prettyNames.Any(p => p.PaymentMethodId == pmi && p.Text == "Decred"),
            "DecredPlugin must register default pretty name 'Decred' for DCR-CHAIN");

        var getLink = typeof(DecredPlugin).GetMethod(
            "GetBlockExplorerLink", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(getLink);
        Assert.Equal("https://dcrdata.decred.org/tx/{0}", (string)getLink.Invoke(null, [ChainName.Mainnet]));
        Assert.Equal("https://dcrdata.decred.org/tx/{0}", (string)getLink.Invoke(null, [null]));
        Assert.Equal("https://testnet.dcrdata.org/tx/{0}", (string)getLink.Invoke(null, [ChainName.Testnet]));
        Assert.Equal("https://testnet.dcrdata.org/tx/{0}", (string)getLink.Invoke(null, [ChainName.Regtest]));

        Assert.True(services.Any(d => d.ServiceType == typeof(DecredSendTracker)),
            "DecredPlugin must register DecredSendTracker singleton");
        Assert.True(services.Any(d => d.ServiceType == typeof(IStartupTask) &&
                d.ImplementationType == typeof(DecredAccountAssignmentBackfillService)),
            "DecredPlugin must register DecredAccountAssignmentBackfillService startup task");
    }

    [UnitTest]
    public static void PluginMetadata_DoesNotBundleStaticManifestAndMatchesCsprojVersion()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Plugins", "Decred", "BTCPayServer.Plugins.Decred.csproj")))
            dir = dir.Parent;
        Assert.NotNull(dir, "Could not locate BTCPayServer.Plugins.Decred.csproj");

        var pluginDir = Path.Combine(dir!.FullName, "Plugins", "Decred");
        var staticManifestPath = Path.Combine(pluginDir, "BTCPayServer.Plugins.Decred.json");
        Assert.False(File.Exists(staticManifestPath),
            "Static BTCPayServer.Plugins.Decred.json must not be bundled inside .btcpay; " +
            "BTCPayServer.PluginPacker generates .btcpay.json from the loaded plugin assembly.");

        var csproj = File.ReadAllText(Path.Combine(pluginDir, "BTCPayServer.Plugins.Decred.csproj"));
        Assert.False(csproj.Contains("BTCPayServer.Plugins.Decred.json", StringComparison.Ordinal),
            "csproj must not reference or copy a static BTCPayServer.Plugins.Decred.json manifest");

        var match = System.Text.RegularExpressions.Regex.Match(csproj, @"<Version>([^<]+)</Version>");
        Assert.True(match.Success, "csproj must define <Version>");
        var parsedCsproj = Version.Parse(match.Groups[1].Value);
        var expectedAssemblyVersion = parsedCsproj.Revision < 0
            ? new Version(parsedCsproj.Major, parsedCsproj.Minor, parsedCsproj.Build, 0)
            : parsedCsproj;

        var plugin = new DecredPlugin();
        Assert.Equal("BTCPayServer.Plugins.Decred", plugin.Identifier);
        Assert.Equal(expectedAssemblyVersion, plugin.Version,
            $"Loaded plugin Version ({plugin.Version}) must match csproj <Version> ({expectedAssemblyVersion})");
        var dependency = plugin.Dependencies.Single(d => d.Identifier == "BTCPayServer");
        Assert.Equal(">=2.5.1", dependency.Condition);
    }
}
