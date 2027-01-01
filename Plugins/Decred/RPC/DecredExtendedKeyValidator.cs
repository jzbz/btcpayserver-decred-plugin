using System;

namespace BTCPayServer.Plugins.Decred.RPC;

/// <summary>
/// Structural validator for Decred BIP-32 extended public keys (<c>dpub</c>, <c>tpub</c>,
/// <c>spub</c>, <c>rpub</c>) prior to calling <c>importxpub</c>.
/// Rejects private extended keys, Bitcoin extended keys, seed phrases, and malformed input
/// before any value is sent over RPC or logged. Network matching, BLAKE-256 checksum, and
/// secp256k1 point validity are additionally enforced by <c>dcrwallet</c>.
/// </summary>
public static class DecredExtendedKeyValidator
{
    // 4 version + 1 depth + 4 parent fp + 4 child num + 32 chain code + 33 key data + 4 checksum.
    const int DecodedExtendedKeyLength = 82;
    const int KeyDataOffset = 45;
    const int MaxBase58Length = 113;

    // Decred HD extended key version bytes (dcrd/chaincfg).
    static readonly uint[] DecredPublicVersions =
    [
        0x02fda926, // mainnet dpub
        0x043587d1, // testnet3 tpub
        0x0420bd3d, // simnet spub
        0xeab4f987  // regnet rpub
    ];

    static readonly uint[] DecredPrivateVersions =
    [
        0x02fda4e8, // mainnet dprv
        0x04358397, // testnet3 tprv
        0x0420b903, // simnet sprv
        0xeab40448  // regnet rprv
    ];

    // Bitcoin extended key version bytes (helpful error when pasted by mistake).
    static readonly uint[] BitcoinPublicVersions =
    [
        0x0488b21e, // xpub
        0x049d7cb2, // ypub
        0x04b24746, // zpub
        0x043587cf, // Bitcoin testnet tpub (distinct from Decred testnet3 0x043587d1)
        0x044a5262, // upub
        0x045f1cf6  // vpub
    ];

    static readonly uint[] BitcoinPrivateVersions =
    [
        0x0488ade4, // xprv
        0x049d7878, // yprv
        0x04b2430c, // zprv
        0x04358394, // Bitcoin testnet tprv
        0x044a4e28, // uprv
        0x045f18bc  // vprv
    ];

    static readonly sbyte[] Base58Map = BuildBase58Map();

    static sbyte[] BuildBase58Map()
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        var map = new sbyte[128];
        Array.Fill(map, (sbyte)-1);
        for (int i = 0; i < alphabet.Length; i++)
            map[alphabet[i]] = (sbyte)i;
        return map;
    }

    public static bool TryValidatePublicKey(string? input, out string? error)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Extended public key (dpub) is required.";
            return false;
        }

        var trimmed = input.Trim();

        // Catch pasted seed phrases or multi-token strings immediately without inspecting words.
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                error = "Extended public key must not contain spaces. Never paste a seed phrase here; paste a Decred extended public key (dpub / tpub).";
                return false;
            }
        }

        if (trimmed.Length > MaxBase58Length || !TryDecodeBase58Exact(trimmed, out var decoded))
        {
            error = "Invalid Decred extended public key format. Paste a Base58-encoded dpub (mainnet), tpub (testnet), spub (simnet), or rpub (regnet) key.";
            return false;
        }

        try
        {
            uint version = ((uint)decoded[0] << 24)
                         | ((uint)decoded[1] << 16)
                         | ((uint)decoded[2] << 8)
                         | decoded[3];

            byte keyPrefix = decoded[KeyDataOffset];

            // Reject any private key — both by version prefix and by the BIP-32 0x00 key-data
            // marker (dcrd/hdkeychain classifies keys by keyData[0] == 0x00 regardless of prefix).
            if (keyPrefix == 0x00 ||
                Contains(DecredPrivateVersions, version) ||
                Contains(BitcoinPrivateVersions, version))
            {
                error = "Private extended keys cannot be imported. Paste a public extended key (dpub / tpub / spub / rpub) instead.";
                return false;
            }

            if (Contains(BitcoinPublicVersions, version))
            {
                error = "That looks like a Bitcoin extended public key. Paste a Decred extended public key (dpub for mainnet, tpub for testnet).";
                return false;
            }

            if (!Contains(DecredPublicVersions, version))
            {
                error = "Unrecognized extended key version. Expected a Decred extended public key (dpub, tpub, spub, or rpub).";
                return false;
            }

            if (keyPrefix is not (0x02 or 0x03))
            {
                error = "Invalid extended public key data (expected a compressed secp256k1 public key).";
                return false;
            }

            error = null;
            return true;
        }
        finally
        {
            Array.Clear(decoded);
        }
    }

    static bool Contains(uint[] values, uint target)
    {
        foreach (var v in values)
        {
            if (v == target)
                return true;
        }
        return false;
    }

    static bool TryDecodeBase58Exact(string input, out byte[] output)
    {
        output = [];
        if (input.Length == 0)
            return false;

        int leadingZeros = 0;
        while (leadingZeros < input.Length && input[leadingZeros] == '1')
            leadingZeros++;

        // Size buffer generously for base58 -> base256 conversion.
        var scratch = new byte[DecodedExtendedKeyLength + 4];
        try
        {
            int length = 0;

            for (int i = leadingZeros; i < input.Length; i++)
            {
                char c = input[i];
                if (c >= 128)
                    return false;
                int digit = Base58Map[c];
                if (digit < 0)
                    return false;

                int carry = digit;
                int j = 0;
                for (int k = scratch.Length - 1; (carry != 0 || j < length) && k >= 0; k--, j++)
                {
                    carry += 58 * scratch[k];
                    scratch[k] = (byte)(carry & 0xFF);
                    carry >>= 8;
                }

                if (carry != 0)
                    return false;

                length = j;
            }

            int firstNonZero = scratch.Length - length;
            while (firstNonZero < scratch.Length && scratch[firstNonZero] == 0)
                firstNonZero++;

            int nonZeroBytes = scratch.Length - firstNonZero;
            if (leadingZeros + nonZeroBytes != DecodedExtendedKeyLength)
                return false;

            output = new byte[DecodedExtendedKeyLength];
            Buffer.BlockCopy(scratch, firstNonZero, output, leadingZeros, nonZeroBytes);
            return true;
        }
        finally
        {
            Array.Clear(scratch);
        }
    }
}
