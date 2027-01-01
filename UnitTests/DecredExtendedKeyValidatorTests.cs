using System;
using System.Text;
using BTCPayServer.Plugins.Decred.RPC;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredExtendedKeyValidatorTests
{
    const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    internal static string MakeExtendedKey(uint version, byte keyPrefix)
    {
        var raw = new byte[82];
        raw[0] = (byte)(version >> 24);
        raw[1] = (byte)(version >> 16);
        raw[2] = (byte)(version >> 8);
        raw[3] = (byte)version;
        raw[4] = 3; // account depth
        for (int i = 5; i < 45; i++)
            raw[i] = (byte)(i + 1);
        raw[45] = keyPrefix;
        for (int i = 46; i < 82; i++)
            raw[i] = (byte)((i * 7) & 0xFF);
        return EncodeBase58(raw);
    }

    static string EncodeBase58(byte[] data)
    {
        int zeros = 0;
        while (zeros < data.Length && data[zeros] == 0)
            zeros++;

        var size = (data.Length - zeros) * 138 / 100 + 1;
        var b58 = new byte[size];
        int length = 0;

        for (int i = zeros; i < data.Length; i++)
        {
            int carry = data[i];
            int j = 0;
            for (int k = size - 1; (carry != 0 || j < length) && k >= 0; k--, j++)
            {
                carry += 256 * b58[k];
                b58[k] = (byte)(carry % 58);
                carry /= 58;
            }
            length = j;
        }

        int idx = size - length;
        while (idx < size && b58[idx] == 0)
            idx++;

        var sb = new StringBuilder(zeros + (size - idx));
        sb.Append('1', zeros);
        while (idx < size)
            sb.Append(Base58Alphabet[b58[idx++]]);
        return sb.ToString();
    }

    [UnitTest]
    public static void Validator_AcceptsAllFourDecredPublicKeyVersions()
    {
        var validKeys = new[]
        {
            MakeExtendedKey(0x02fda926, 0x02), // mainnet dpub (even y)
            MakeExtendedKey(0x02fda926, 0x03), // mainnet dpub (odd y)
            MakeExtendedKey(0x043587d1, 0x02), // testnet3 tpub
            MakeExtendedKey(0x0420bd3d, 0x03), // simnet spub
            MakeExtendedKey(0xeab4f987, 0x02)  // regnet rpub
        };

        foreach (var key in validKeys)
        {
            Assert.True(DecredExtendedKeyValidator.TryValidatePublicKey($"  {key}  ", out var error),
                $"Expected valid Decred public key to pass, got error: {error}");
            Assert.Null(error);
        }
    }

    [UnitTest]
    public static void Validator_RejectsPrivateExtendedKeysIncludingSpoofedPrefix()
    {
        var privateKeys = new[]
        {
            MakeExtendedKey(0x02fda4e8, 0x00), // mainnet dprv
            MakeExtendedKey(0x04358397, 0x00), // testnet3 tprv
            MakeExtendedKey(0x0420b903, 0x00), // simnet sprv
            MakeExtendedKey(0xeab40448, 0x00), // regnet rprv
            MakeExtendedKey(0x0488ade4, 0x00), // Bitcoin xprv
            MakeExtendedKey(0x04358394, 0x00), // Bitcoin testnet tprv
            // Spoofed dpub version prefix carrying 0x00 private key data byte (dcrd/hdkeychain QK-0033).
            MakeExtendedKey(0x02fda926, 0x00),
            // Spoofed dprv version prefix carrying 0x02 key data byte.
            MakeExtendedKey(0x02fda4e8, 0x02)
        };

        foreach (var key in privateKeys)
        {
            Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey(key, out var error),
                "Private extended key must be rejected");
            Assert.Contains("Private extended keys cannot be imported", error);
            Assert.False(error.Contains(key, StringComparison.Ordinal),
                "Validation error must never echo the rejected key");
        }
    }

    [UnitTest]
    public static void Validator_RejectsBitcoinPublicKeysSeedPhrasesAndMalformedInput()
    {
        var btcKeys = new[]
        {
            MakeExtendedKey(0x0488b21e, 0x02), // Bitcoin xpub
            MakeExtendedKey(0x049d7cb2, 0x03), // Bitcoin ypub
            MakeExtendedKey(0x04b24746, 0x02), // Bitcoin zpub
            MakeExtendedKey(0x043587cf, 0x02)  // Bitcoin testnet tpub
        };
        foreach (var key in btcKeys)
        {
            Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey(key, out var btcErr));
            Assert.Contains("Bitcoin extended public key", btcErr);
        }

        // Seed phrase pasted by mistake.
        const string seedPhrase = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
        Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey(seedPhrase, out var seedErr));
        Assert.Contains("seed phrase", seedErr);
        Assert.False(seedErr.Contains("abandon", StringComparison.Ordinal));

        // Empty / whitespace.
        Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey("   ", out var emptyErr));
        Assert.Contains("required", emptyErr);

        // Wrong length / invalid Base58 characters (0, O, I, l).
        Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey("dpubShort", out _));
        Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey("0OIl" + new string('1', 100), out _));

        // Unrecognized version prefix.
        Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey(MakeExtendedKey(0x11223344, 0x02), out var verErr));
        Assert.Contains("Unrecognized extended key version", verErr);

        // Invalid secp256k1 compressed pubkey prefix (0x04 uncompressed).
        Assert.False(DecredExtendedKeyValidator.TryValidatePublicKey(MakeExtendedKey(0x02fda926, 0x04), out var pkErr));
        Assert.Contains("compressed secp256k1 public key", pkErr);
    }
}
