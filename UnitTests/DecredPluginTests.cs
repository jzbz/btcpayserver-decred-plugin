using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BTCPayServer.Plugins.Decred.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
}
