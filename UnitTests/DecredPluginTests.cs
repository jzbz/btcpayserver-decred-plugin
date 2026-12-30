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
    static X509Certificate2 CreateSelfSignedCert(string subject = "CN=localhost")
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    static string CreateTempSelfSignedCertPem(string subject = "CN=localhost")
    {
        using var cert = CreateSelfSignedCert(subject);
        var pem = cert.ExportCertificatePem();
        var path = Path.GetTempFileName();
        File.WriteAllText(path, pem);
        return path;
    }

    static HttpClientHandler GetPrimaryHttpClientHandler(ServiceProvider sp, string clientName)
    {
        var handlerFactory = sp.GetRequiredService<IHttpMessageHandlerFactory>();
        var handler = handlerFactory.CreateHandler(clientName);
        HttpMessageHandler current = handler;
        while (current is DelegatingHandler delegating && delegating.InnerHandler != null)
            current = delegating.InnerHandler;
        var primary = current as HttpClientHandler;
        Assert.NotNull(primary, $"Expected primary HttpClientHandler for '{clientName}'");
        return primary!;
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
    public static void Configure_CertPinWithHttpsUri_EnforcesPinAndReloadsRotatedCert()
    {
        var certPath = Path.Combine(Path.GetTempPath(), $"dcr-cert-pin-{Guid.NewGuid():N}.pem");
        using var certA = CreateSelfSignedCert("CN=dcrwallet-a");
        using var certB = CreateSelfSignedCert("CN=dcrwallet-b");
        try
        {
            // Boot-race resilience: missing cert path at startup must not crash plugin load,
            // and must fail closed on TLS handshakes until the file appears.
            WithEnv("https://127.0.0.1:9110", "btcpay", "btcpay", certPath, () =>
            {
                using var sp = BuildPluginServices();
                var config = sp.GetRequiredService<DecredLikeConfiguration>();
                Assert.True(config.DecredLikeConfigurationItems.ContainsKey("DCR"));
                Assert.True(config.DecredLikeConfigurationItems["DCR"].HasCertificatePinning);
                Assert.Null(config.DecredLikeConfigurationItems["DCR"].RpcCertificate);

                using var primary = GetPrimaryHttpClientHandler(sp, "DCRclient");
                var callback = primary.ServerCertificateCustomValidationCallback;
                Assert.NotNull(callback);

                // Missing file -> fails closed for all certificates.
                Assert.False(callback!(null!, certA, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
                Assert.False(callback!(null!, null, null, System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable));

                // Write certA -> accepts certA, rejects certB and null.
                File.WriteAllText(certPath, certA.ExportCertificatePem());
                Assert.True(callback!(null!, certA, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
                Assert.False(callback!(null!, certB, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
                Assert.False(callback!(null!, null, null, System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable));

                // Rotate to certB (bump timestamp to avoid coarse filesystem mtime granularity).
                File.WriteAllText(certPath, certB.ExportCertificatePem());
                File.SetLastWriteTimeUtc(certPath, DateTime.UtcNow.AddSeconds(2));
                Assert.False(callback!(null!, certA, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
                Assert.True(callback!(null!, certB, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
            });

            // Existing cert at startup populates RpcCertificate immediately.
            WithEnv("https://127.0.0.1:9110", "btcpay", "btcpay", certPath, () =>
            {
                using var sp = BuildPluginServices();
                var config = sp.GetRequiredService<DecredLikeConfiguration>();
                Assert.NotNull(config.DecredLikeConfigurationItems["DCR"].RpcCertificate);
            });
        }
        finally
        {
            if (File.Exists(certPath))
                File.Delete(certPath);
        }
    }

    [UnitTest]
    public static void Configure_PartialRpcCredentials_ThrowsInvalidOperationException()
    {
        WithEnv("https://127.0.0.1:9110", "btcpay", "", null, () =>
        {
            using var sp = BuildPluginServices();
            Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<DecredLikeConfiguration>());
        });

        WithEnv("https://127.0.0.1:9110", "", "secret-pass", null, () =>
        {
            using var sp = BuildPluginServices();
            Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<DecredLikeConfiguration>());
        });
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
        var root = TestPaths.FindRepoRoot("Plugins", "Decred", "BTCPayServer.Plugins.Decred.csproj");
        var pluginDir = Path.Combine(root, "Plugins", "Decred");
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
