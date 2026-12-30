using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;

namespace BTCPayServer.Plugins.Decred.Configuration;

public class DecredLikeConfiguration
{
    public Dictionary<string, DecredLikeConfigurationItem> DecredLikeConfigurationItems { get; set; } = [];
}

public class DecredLikeConfigurationItem
{
    readonly object _certLock = new();
    byte[]? _cachedCertRawData;
    DateTime _cachedWriteTimeUtc;
    long _cachedLength = -1;

    public required Uri WalletRpcUri { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    // Optional pinned TLS certificate (dcrwallet's rpc.cert). When set directly
    // or via RpcCertificatePath, only that exact certificate is accepted.
    public X509Certificate2? RpcCertificate { get; set; }

    // Optional path to a PEM certificate file (BTCPAY_DCR_RPC_CERT). Reloaded
    // automatically when created after startup or rotated on disk; fails closed
    // whenever the file is missing or unreadable.
    public string? RpcCertificatePath { get; set; }

    public bool HasCertificatePinning =>
        RpcCertificate != null || !string.IsNullOrWhiteSpace(RpcCertificatePath);

    internal bool ValidateServerCertificate(X509Certificate2? serverCertificate)
    {
        if (!HasCertificatePinning)
            return true;

        if (serverCertificate == null)
            return false;

        var expectedRawData = GetExpectedCertificateRawData();
        return expectedRawData != null &&
               serverCertificate.RawData.AsSpan().SequenceEqual(expectedRawData);
    }

    byte[]? GetExpectedCertificateRawData()
    {
        var path = RpcCertificatePath;
        if (string.IsNullOrWhiteSpace(path))
            return RpcCertificate?.RawData;

        lock (_certLock)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    _cachedCertRawData = null;
                    _cachedLength = -1;
                    return null;
                }

                if (_cachedCertRawData != null &&
                    info.LastWriteTimeUtc == _cachedWriteTimeUtc &&
                    info.Length == _cachedLength)
                {
                    return _cachedCertRawData;
                }

                using var loaded = X509Certificate2.CreateFromPem(File.ReadAllText(path));
                _cachedCertRawData = loaded.RawData;
                _cachedWriteTimeUtc = info.LastWriteTimeUtc;
                _cachedLength = info.Length;
                return _cachedCertRawData;
            }
            catch
            {
                // Fail closed if the pinned cert cannot be read or parsed.
                _cachedCertRawData = null;
                _cachedLength = -1;
                return null;
            }
        }
    }
}
