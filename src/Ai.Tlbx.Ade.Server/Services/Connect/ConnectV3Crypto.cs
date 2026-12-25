using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>Link v3 P-256 ECDSA, P-256 ECDH, optional OS-native ML-KEM-1024, HKDF-SHA-256, and AES-256-GCM cryptography.</summary>
internal static class ConnectV3Crypto
{
    internal const string InvitePrefix = "tlbx-i3-";
    internal const string RecoveryPrefix = "tlbx-s3-";
    internal const int KeySize = 32;
    internal const int UncompressedP256Length = 65;
    internal const int SignatureLength = 64;
    internal const string MlKem1024Alg = "ML-KEM-1024";
    internal const int MlKem1024PublicKeyLength = 1568;
    internal const int MlKem1024CiphertextLength = 1568;
    internal const int MlKem1024SharedSecretLength = 32;

    internal static bool IsMlKem1024Supported => MLKem.IsSupported;

    internal static (byte[] PrivD, byte[] PubUncompressed) GenerateP256KeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(includePrivateParameters: true);
        return (Pad32(p.D!), BuildUncompressed(p.Q.X!, p.Q.Y!));
    }

    internal static ECDsa ImportP256Private(byte[] privD, byte[] pubUncompressed)
    {
        if (privD.Length != 32 || pubUncompressed.Length != UncompressedP256Length || pubUncompressed[0] != 0x04)
            throw new InvalidDataException("Invalid P-256 private key.");
        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privD,
            Q = new ECPoint { X = pubUncompressed[1..33], Y = pubUncompressed[33..65] }
        });
    }

    internal static ECDsa ImportP256PrivateOnly(byte[] privD)
    {
        if (privD.Length != 32) throw new InvalidDataException("Invalid P-256 private scalar.");
        // Derive public point via ECDiffieHellman/ECDsa import from D.
        using var tmp = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = privD });
        var full = tmp.ExportParameters(includePrivateParameters: true);
        return ECDsa.Create(full);
    }

    internal static byte[] ExportUncompressed(ECDsa key)
    {
        var p = key.ExportParameters(includePrivateParameters: false);
        return BuildUncompressed(p.Q.X!, p.Q.Y!);
    }

    internal static byte[] ExportUncompressed(ECDiffieHellman key)
    {
        var p = key.ExportParameters(includePrivateParameters: false);
        return BuildUncompressed(p.Q.X!, p.Q.Y!);
    }

    internal static byte[] SignDomain(ECDsa key, string domainPrefix, ReadOnlySpan<byte> payload)
    {
        var prefix = Encoding.UTF8.GetBytes(domainPrefix);
        var message = new byte[prefix.Length + payload.Length];
        prefix.CopyTo(message, 0);
        payload.CopyTo(message.AsSpan(prefix.Length));
        return key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    internal static bool VerifyDomain(byte[] pubUncompressed, string domainPrefix, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> sigIeeeP1363)
    {
        if (pubUncompressed.Length != UncompressedP256Length || pubUncompressed[0] != 0x04 || sigIeeeP1363.Length != SignatureLength)
            return false;
        try
        {
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = pubUncompressed[1..33], Y = pubUncompressed[33..65] }
            });
            var prefix = Encoding.UTF8.GetBytes(domainPrefix);
            var message = new byte[prefix.Length + payload.Length];
            prefix.CopyTo(message, 0);
            payload.CopyTo(message.AsSpan(prefix.Length));
            return ecdsa.VerifyData(message, sigIeeeP1363, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static byte[] DeriveEcdhSharedSecret(ECDiffieHellman localEphemeral, byte[] peerPubUncompressed)
    {
        if (peerPubUncompressed.Length != UncompressedP256Length || peerPubUncompressed[0] != 0x04)
            throw new InvalidDataException("Invalid peer ECDH public key.");
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = peerPubUncompressed[1..33], Y = peerPubUncompressed[33..65] }
        });
        return localEphemeral.DeriveRawSecretAgreement(peer.PublicKey);
    }

    internal static byte[] DeriveScopePqPsk(ReadOnlySpan<byte> metaKey, string origin, string scopeId)
    {
        var psk = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, metaKey, psk, ReadOnlySpan<byte>.Empty, Encoding.UTF8.GetBytes($"tlbx-link/v3/pq-psk|{origin}|{scopeId}"));
        return psk;
    }

    internal static byte[] ComputePqMac(ReadOnlySpan<byte> scopePqPsk, string domainPrefix, ReadOnlySpan<byte> payload)
    {
        var prefix = Encoding.UTF8.GetBytes(domainPrefix);
        var message = new byte[prefix.Length + payload.Length];
        prefix.CopyTo(message, 0);
        payload.CopyTo(message.AsSpan(prefix.Length));
        return HMACSHA256.HashData(scopePqPsk, message);
    }

    internal static bool VerifyPqMac(ReadOnlySpan<byte> scopePqPsk, string domainPrefix, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> mac)
    {
        if (mac.Length != KeySize) return false;
        var expected = ComputePqMac(scopePqPsk, domainPrefix, payload);
        return CryptographicOperations.FixedTimeEquals(expected, mac);
    }

    internal static (byte[] ClientToHost, byte[] HostToClient, byte[] Bulk) DeriveChannelKeys(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> scopePqPsk,
        ReadOnlySpan<byte> responderTranscript,
        ReadOnlySpan<byte> initiatorTranscript,
        ReadOnlySpan<byte> mlKemSharedSecret = default)
    {
        var ikm = new byte[sharedSecret.Length + mlKemSharedSecret.Length + scopePqPsk.Length];
        sharedSecret.CopyTo(ikm);
        if (!mlKemSharedSecret.IsEmpty)
            mlKemSharedSecret.CopyTo(ikm.AsSpan(sharedSecret.Length));
        scopePqPsk.CopyTo(ikm.AsSpan(sharedSecret.Length + mlKemSharedSecret.Length));
        var saltInput = new byte[responderTranscript.Length + initiatorTranscript.Length];
        responderTranscript.CopyTo(saltInput);
        initiatorTranscript.CopyTo(saltInput.AsSpan(responderTranscript.Length));
        Span<byte> salt = stackalloc byte[32];
        SHA256.HashData(saltInput, salt);
        try
        {
            var c2h = new byte[KeySize];
            var h2c = new byte[KeySize];
            var bulk = new byte[KeySize];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, c2h, salt, "tlbx-link/v3/channel|c2h"u8);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, h2c, salt, "tlbx-link/v3/channel|h2c"u8);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, bulk, salt, "tlbx-link/v3/channel|h2c-bulk"u8);
            return (c2h, h2c, bulk);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    internal static string ComputeScopeId(string origin, byte[] scopePubUncompressed)
    {
        var prefix = Encoding.UTF8.GetBytes($"tlbx-link/v3/scope|{origin}|");
        var input = new byte[prefix.Length + scopePubUncompressed.Length];
        prefix.CopyTo(input, 0);
        scopePubUncompressed.CopyTo(input, prefix.Length);
        return Convert.ToHexStringLower(SHA256.HashData(input))[..32];
    }

    internal static string ComputeNodeId(string origin, string scopeId, byte[] nodePubUncompressed)
    {
        var prefix = Encoding.UTF8.GetBytes($"tlbx-link/v3/node|{origin}|{scopeId}|");
        var input = new byte[prefix.Length + nodePubUncompressed.Length];
        prefix.CopyTo(input, 0);
        nodePubUncompressed.CopyTo(input, prefix.Length);
        return Convert.ToHexStringLower(SHA256.HashData(input))[..32];
    }

    internal static string EncryptOpaque(ReadOnlySpan<byte> metaKey, string aad, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[12 + plaintext.Length + 16];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        using var aes = new AesGcm(metaKey, 16);
        aes.Encrypt(output.AsSpan(0, 12), plaintext, output.AsSpan(12, plaintext.Length), output.AsSpan(12 + plaintext.Length), Encoding.UTF8.GetBytes(aad));
        return ConnectLinkCrypto.Encode(output);
    }

    internal static byte[] DecryptOpaque(ReadOnlySpan<byte> metaKey, string aad, string ciphertextB64)
    {
        var bytes = ConnectLinkCrypto.Decode(ciphertextB64, 16384);
        if (bytes.Length < 12 + 16 + 2) throw new InvalidDataException("Invalid encrypted Link payload.");
        var plaintext = new byte[bytes.Length - 12 - 16];
        using var aes = new AesGcm(metaKey, 16);
        aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(12, plaintext.Length), bytes.AsSpan(bytes.Length - 16, 16), plaintext, Encoding.UTF8.GetBytes(aad));
        return plaintext;
    }

    internal static ConnectV3InviteTokenPayload ParseInviteToken(string? token)
    {
        var trimmed = (token ?? "").Trim();
        if (!trimmed.StartsWith(InvitePrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Paste a Link v3 invite token starting with tlbx-i3-.");
        var bytes = ConnectLinkCrypto.Decode(trimmed[InvitePrefix.Length..], 8192);
        var payload = JsonSerializer.Deserialize(bytes, ConnectV3JsonContext.Default.ConnectV3InviteTokenPayload)
            ?? throw new InvalidDataException("Invalid Link v3 invite token.");
        if (payload.V != 3 || !ConnectLinkCrypto.IsDeviceId(payload.ScopeId) || !ConnectLinkCrypto.IsDeviceId(payload.InviteId))
            throw new InvalidDataException("Invalid Link v3 invite token fields.");
        return payload;
    }

    internal static string FormatRecoveryKey(ConnectV3RecoveryKeyPayload payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, ConnectV3JsonContext.Default.ConnectV3RecoveryKeyPayload);
        return RecoveryPrefix + ConnectLinkCrypto.Encode(json);
    }

    internal static bool VerifyPeerCertificateChain(
        string origin,
        string scopeId,
        byte[] scopePub,
        string peerNodeId,
        string peerKind,
        string peerPubB64,
        string grantB64,
        string grantSigB64,
        string joinProofB64,
        string joinSigB64)
    {
        try
        {
            var peerPub = ConnectLinkCrypto.Decode(peerPubB64, 128);
            if (peerPub.Length != UncompressedP256Length || peerPub[0] != 0x04) return false;
            if (!string.Equals(ComputeNodeId(origin, scopeId, peerPub), peerNodeId, StringComparison.Ordinal)) return false;

            var grantBytes = ConnectLinkCrypto.Decode(grantB64, 8192);
            var grantSig = ConnectLinkCrypto.Decode(grantSigB64, 128);
            if (!VerifyDomain(scopePub, "tlbx-link/v3/invite|", grantBytes, grantSig)) return false;

            var grant = JsonSerializer.Deserialize(grantBytes, ConnectV3JsonContext.Default.ConnectV3InviteGrant);
            if (grant is null || grant.V != 3 || grant.Origin != origin || grant.ScopeId != scopeId) return false;
            if (grant.Kind != "any" && grant.Kind != peerKind) return false;

            var invitePub = ConnectLinkCrypto.Decode(grant.InvitePub, 128);
            var joinBytes = ConnectLinkCrypto.Decode(joinProofB64, 8192);
            var joinSig = ConnectLinkCrypto.Decode(joinSigB64, 128);
            if (!VerifyDomain(invitePub, "tlbx-link/v3/join|", joinBytes, joinSig)) return false;

            var join = JsonSerializer.Deserialize(joinBytes, ConnectV3JsonContext.Default.ConnectV3JoinProof);
            return join is not null
                && join.V == 3
                && join.Origin == origin
                && join.ScopeId == scopeId
                && join.InviteId == grant.InviteId
                && join.NodeId == peerNodeId
                && join.NodePub == peerPubB64
                && join.Kind == peerKind;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or CryptographicException)
        {
            return false;
        }
    }

    internal static ConnectV3RevocationState? VerifyRevocationState(string origin, string scopeId, byte[] scopePub, string stateB64, string sigB64)
    {
        try
        {
            var stateBytes = ConnectLinkCrypto.Decode(stateB64, 65536);
            var sig = ConnectLinkCrypto.Decode(sigB64, 128);
            if (!VerifyDomain(scopePub, "tlbx-link/v3/revocation|", stateBytes, sig)) return null;
            var state = JsonSerializer.Deserialize(stateBytes, ConnectV3JsonContext.Default.ConnectV3RevocationState);
            if (state is null || state.V != 3 || state.Origin != origin || state.ScopeId != scopeId || state.Epoch < 1)
                return null;
            return state;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length == 32) return value;
        var padded = new byte[32];
        value.CopyTo(padded, 32 - value.Length);
        return padded;
    }

    private static byte[] BuildUncompressed(byte[] x, byte[] y)
    {
        var raw = new byte[65];
        raw[0] = 0x04;
        Pad32(x).CopyTo(raw, 1);
        Pad32(y).CopyTo(raw, 33);
        return raw;
    }
}
