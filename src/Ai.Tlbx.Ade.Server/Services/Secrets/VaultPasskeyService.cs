using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

public sealed class VaultPasskeyService(string settingsDirectory)
{
    private const int MaxCredentials = 32;
    private const int MaxLabelLength = 80;
    private const int AuthTimeoutMs = 90_000;
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(2);

    private readonly string _storePath = Path.Combine(settingsDirectory, "vault-passkeys.json");
    private readonly Lock _storeLock = new();
    private readonly ConcurrentDictionary<string, PendingChallenge> _challenges = new(StringComparer.Ordinal);

    public static bool TryParseWebAuthnOrigin(string? origin, out string normalizedOrigin, out string rpId)
    {
        normalizedOrigin = string.Empty;
        rpId = string.Empty;
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (!string.IsNullOrEmpty(uri.AbsolutePath) && uri.AbsolutePath != "/")
            return false;

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host)) return false;

        // WebAuthn requires a valid domain RP ID (raw IP addresses are disallowed by the browser API).
        if (IPAddress.TryParse(host, out _)) return false;

        if (scheme == "http" && host != "localhost") return false;
        if (scheme is not ("https" or "http")) return false;

        var defaultPort = scheme == "https" ? 443 : 80;
        normalizedOrigin = uri.Port == defaultPort
            ? $"{scheme}://{host}"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{scheme}://{host}:{uri.Port}");
        rpId = host;
        return true;
    }

    public VaultPasskeyStatusResponse GetStatus(string? origin)
    {
        var all = LoadRecords();
        if (!TryParseWebAuthnOrigin(origin, out var normalizedOrigin, out var rpId))
        {
            return new VaultPasskeyStatusResponse(
                Supported: false,
                Available: false,
                RpId: null,
                Credentials: [],
                AllCredentials: [.. all.Select(ToInfo)]);
        }

        var matching = all
            .Where(c => string.Equals(c.Origin, normalizedOrigin, StringComparison.Ordinal)
                && string.Equals(c.RpId, rpId, StringComparison.Ordinal))
            .Select(ToInfo)
            .ToArray();

        return new VaultPasskeyStatusResponse(
            Supported: true,
            Available: matching.Length > 0,
            RpId: rpId,
            Credentials: matching,
            AllCredentials: [.. all.Select(ToInfo)]);
    }

    public VaultPasskeyRegisterOptions BeginRegistration(string sessionTokenId, string? origin, string? label)
    {
        if (string.IsNullOrWhiteSpace(sessionTokenId))
            throw new ArgumentException("Session token is required.");
        if (!TryParseWebAuthnOrigin(origin, out var normalizedOrigin, out var rpId))
            throw new ArgumentException("Origin does not support WebAuthn passkeys.");

        PruneExpiredChallenges();
        var existing = LoadRecords();
        if (existing.Count >= MaxCredentials)
            throw new InvalidOperationException("Maximum number of vault passkeys reached.");

        var challengeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var challenge = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var userId = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        var cleanLabel = SanitizeLabel(label);

        _challenges[challengeId] = new PendingChallenge(
            Purpose: "register",
            SessionTokenId: sessionTokenId,
            Challenge: challenge,
            Origin: normalizedOrigin,
            RpId: rpId,
            Label: cleanLabel,
            ExpiresAt: DateTimeOffset.UtcNow.Add(ChallengeLifetime));

        var excludeIds = existing
            .Where(c => string.Equals(c.RpId, rpId, StringComparison.Ordinal))
            .Select(c => c.CredentialId)
            .ToArray();

        return new VaultPasskeyRegisterOptions(
            ChallengeId: challengeId,
            Challenge: challenge,
            RpId: rpId,
            RpName: "tlbx Secret Vault",
            UserId: userId,
            UserName: $"tlbx-vault-{challengeId[..8]}",
            UserDisplayName: cleanLabel ?? "tlbx Secret Vault",
            ExcludeCredentialIds: excludeIds,
            TimeoutMs: AuthTimeoutMs);
    }

    public VaultPasskeyInfo CompleteRegistration(string sessionTokenId, VaultPasskeyRegisterVerifyRequest request)
    {
        if (string.IsNullOrWhiteSpace(sessionTokenId))
            throw new ArgumentException("Session token is required.");
        if (string.IsNullOrWhiteSpace(request.ChallengeId)
            || string.IsNullOrWhiteSpace(request.ClientDataJson)
            || string.IsNullOrWhiteSpace(request.AttestationObject))
            throw new ArgumentException("Incomplete passkey registration payload.");

        if (!_challenges.TryRemove(request.ChallengeId, out var pending)
            || pending.ExpiresAt < DateTimeOffset.UtcNow
            || !string.Equals(pending.Purpose, "register", StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(pending.SessionTokenId),
                Encoding.UTF8.GetBytes(sessionTokenId)))
        {
            throw new ArgumentException("Passkey registration challenge is invalid or expired.");
        }

        var clientDataBytes = Base64UrlDecode(request.ClientDataJson);
        ValidateClientData(clientDataBytes, expectedType: "webauthn.create", pending.Challenge, pending.Origin);

        var attestationBytes = Base64UrlDecode(request.AttestationObject);
        var authData = ExtractAuthDataFromAttestationObject(attestationBytes);
        var parsed = ParseAttestedAuthenticatorData(authData, pending.RpId);

        var credentialId = Base64UrlEncode(parsed.CredentialId);
        if (!string.IsNullOrWhiteSpace(request.CredentialId)
            && !string.Equals(request.CredentialId, credentialId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Credential ID mismatch.");
        }

        var label = SanitizeLabel(request.Label) ?? pending.Label ?? $"Passkey ({pending.RpId})";
        var record = new VaultPasskeyRecord(
            Id: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)),
            CredentialId: credentialId,
            RpId: pending.RpId,
            Origin: pending.Origin,
            Algorithm: parsed.Algorithm,
            PublicKeySpki: Convert.ToBase64String(parsed.PublicKeySpki),
            SignCount: parsed.SignCount,
            Label: label,
            CreatedAt: DateTimeOffset.UtcNow,
            LastUsedAt: null);

        lock (_storeLock)
        {
            var records = LoadRecordsUnlocked();
            if (records.Count >= MaxCredentials)
                throw new InvalidOperationException("Maximum number of vault passkeys reached.");
            if (records.Any(r => string.Equals(r.CredentialId, record.CredentialId, StringComparison.Ordinal)))
                throw new InvalidOperationException("Passkey is already registered.");
            records.Add(record);
            SaveRecordsUnlocked(records);
        }

        return ToInfo(record);
    }

    public VaultPasskeyAuthOptions? BeginAuthentication(string sessionTokenId, string? origin)
    {
        if (string.IsNullOrWhiteSpace(sessionTokenId))
            throw new ArgumentException("Session token is required.");
        if (!TryParseWebAuthnOrigin(origin, out var normalizedOrigin, out var rpId))
            return null;

        PruneExpiredChallenges();
        var matching = LoadRecords()
            .Where(c => string.Equals(c.Origin, normalizedOrigin, StringComparison.Ordinal)
                && string.Equals(c.RpId, rpId, StringComparison.Ordinal))
            .Select(c => c.CredentialId)
            .ToArray();

        if (matching.Length == 0) return null;

        var challengeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var challenge = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        _challenges[challengeId] = new PendingChallenge(
            Purpose: "authenticate",
            SessionTokenId: sessionTokenId,
            Challenge: challenge,
            Origin: normalizedOrigin,
            RpId: rpId,
            Label: null,
            ExpiresAt: DateTimeOffset.UtcNow.Add(ChallengeLifetime));

        return new VaultPasskeyAuthOptions(
            ChallengeId: challengeId,
            Challenge: challenge,
            RpId: rpId,
            AllowCredentialIds: matching,
            TimeoutMs: AuthTimeoutMs);
    }

    public bool VerifyAssertion(string sessionTokenId, VaultPasskeyAssertion? assertion)
    {
        if (string.IsNullOrWhiteSpace(sessionTokenId)
            || assertion is null
            || string.IsNullOrWhiteSpace(assertion.ChallengeId)
            || string.IsNullOrWhiteSpace(assertion.CredentialId)
            || string.IsNullOrWhiteSpace(assertion.ClientDataJson)
            || string.IsNullOrWhiteSpace(assertion.AuthenticatorData)
            || string.IsNullOrWhiteSpace(assertion.Signature))
        {
            return false;
        }

        if (!_challenges.TryRemove(assertion.ChallengeId, out var pending)
            || pending.ExpiresAt < DateTimeOffset.UtcNow
            || !string.Equals(pending.Purpose, "authenticate", StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(pending.SessionTokenId),
                Encoding.UTF8.GetBytes(sessionTokenId)))
        {
            return false;
        }

        try
        {
            var clientDataBytes = Base64UrlDecode(assertion.ClientDataJson);
            ValidateClientData(clientDataBytes, expectedType: "webauthn.get", pending.Challenge, pending.Origin);

            var authData = Base64UrlDecode(assertion.AuthenticatorData);
            if (authData.Length < 37) return false;

            var expectedRpHash = SHA256.HashData(Encoding.UTF8.GetBytes(pending.RpId));
            if (!CryptographicOperations.FixedTimeEquals(authData.AsSpan(0, 32), expectedRpHash))
                return false;

            var flags = authData[32];
            const byte FlagUp = 0x01;
            const byte FlagUv = 0x04;
            if ((flags & FlagUp) == 0 || (flags & FlagUv) == 0)
                return false;

            var signCount = BinaryPrimitives.ReadUInt32BigEndian(authData.AsSpan(33, 4));
            var signature = Base64UrlDecode(assertion.Signature);

            var clientDataHash = SHA256.HashData(clientDataBytes);
            var signedData = new byte[authData.Length + clientDataHash.Length];
            Buffer.BlockCopy(authData, 0, signedData, 0, authData.Length);
            Buffer.BlockCopy(clientDataHash, 0, signedData, authData.Length, clientDataHash.Length);

            lock (_storeLock)
            {
                var records = LoadRecordsUnlocked();
                var index = records.FindIndex(r =>
                    string.Equals(r.CredentialId, assertion.CredentialId, StringComparison.Ordinal)
                    && string.Equals(r.Origin, pending.Origin, StringComparison.Ordinal)
                    && string.Equals(r.RpId, pending.RpId, StringComparison.Ordinal));
                if (index < 0) return false;

                var record = records[index];
                if ((record.SignCount > 0 || signCount > 0) && signCount <= record.SignCount)
                    return false;

                var spki = Convert.FromBase64String(record.PublicKeySpki);
                if (!VerifySignature(record.Algorithm, spki, signedData, signature))
                    return false;

                records[index] = record with
                {
                    SignCount = signCount,
                    LastUsedAt = DateTimeOffset.UtcNow
                };
                SaveRecordsUnlocked(records);
                return true;
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or JsonException or CryptographicException)
        {
            return false;
        }
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_storeLock)
        {
            var records = LoadRecordsUnlocked();
            var removed = records.RemoveAll(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (removed == 0) return false;
            SaveRecordsUnlocked(records);
            return true;
        }
    }

    private static bool VerifySignature(int algorithm, byte[] spki, byte[] signedData, byte[] signature)
    {
        switch (algorithm)
        {
            case -7: // ES256 (ECDSA P-256 + SHA-256, ASN.1 DER signature)
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
                return ecdsa.VerifyData(signedData, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }
            case -257: // RS256 (RSASSA-PKCS1-v1_5 + SHA-256)
            {
                using var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(spki, out _);
                return rsa.VerifyData(signedData, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            default:
                return false;
        }
    }

    private static void ValidateClientData(byte[] clientDataBytes, string expectedType, string expectedChallenge, string expectedOrigin)
    {
        using var doc = JsonDocument.Parse(clientDataBytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Invalid clientDataJSON.");

        if (!doc.RootElement.TryGetProperty("type", out var typeProp)
            || typeProp.ValueKind != JsonValueKind.String
            || !string.Equals(typeProp.GetString(), expectedType, StringComparison.Ordinal))
        {
            throw new ArgumentException("Unexpected WebAuthn clientData type.");
        }

        if (!doc.RootElement.TryGetProperty("challenge", out var challengeProp)
            || challengeProp.ValueKind != JsonValueKind.String
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(challengeProp.GetString() ?? string.Empty),
                Encoding.UTF8.GetBytes(expectedChallenge)))
        {
            throw new ArgumentException("WebAuthn challenge mismatch.");
        }

        if (!doc.RootElement.TryGetProperty("origin", out var originProp)
            || originProp.ValueKind != JsonValueKind.String
            || !TryParseWebAuthnOrigin(originProp.GetString(), out var actualOrigin, out _)
            || !string.Equals(actualOrigin, expectedOrigin, StringComparison.Ordinal))
        {
            throw new ArgumentException("WebAuthn origin mismatch.");
        }
    }

    private static byte[] ExtractAuthDataFromAttestationObject(byte[] attestationObject)
    {
        var reader = new MinimalCborReader(attestationObject);
        var mapCount = reader.ReadMapLength();
        byte[]? authData = null;
        for (var i = 0; i < mapCount; i++)
        {
            var key = reader.ReadTextString();
            if (string.Equals(key, "authData", StringComparison.Ordinal))
            {
                authData = reader.ReadByteString();
            }
            else
            {
                reader.SkipValue(0);
            }
        }

        if (authData is null || authData.Length < 55)
            throw new ArgumentException("Attestation object missing valid authData.");
        return authData;
    }

    private static AttestedCredential ParseAttestedAuthenticatorData(byte[] authData, string expectedRpId)
    {
        if (authData.Length < 55)
            throw new ArgumentException("Authenticator data too short.");

        var expectedRpHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedRpId));
        if (!CryptographicOperations.FixedTimeEquals(authData.AsSpan(0, 32), expectedRpHash))
            throw new ArgumentException("RP ID hash mismatch.");

        var flags = authData[32];
        const byte FlagUp = 0x01;
        const byte FlagUv = 0x04;
        const byte FlagAt = 0x40;
        if ((flags & FlagUp) == 0 || (flags & FlagUv) == 0 || (flags & FlagAt) == 0)
            throw new ArgumentException("Passkey must verify user presence, user verification, and attested credential data.");

        var signCount = BinaryPrimitives.ReadUInt32BigEndian(authData.AsSpan(33, 4));
        var credentialIdLength = BinaryPrimitives.ReadUInt16BigEndian(authData.AsSpan(53, 2));
        if (credentialIdLength == 0 || credentialIdLength > 1024 || 55 + credentialIdLength >= authData.Length)
            throw new ArgumentException("Invalid credential ID length.");

        var credentialId = authData.AsSpan(55, credentialIdLength).ToArray();
        var coseBytes = authData.AsSpan(55 + credentialIdLength).ToArray();
        var (algorithm, spki) = ParseCosePublicKey(coseBytes);
        return new AttestedCredential(credentialId, algorithm, spki, signCount);
    }

    private static (int Algorithm, byte[] PublicKeySpki) ParseCosePublicKey(byte[] coseBytes)
    {
        var reader = new MinimalCborReader(coseBytes);
        var mapCount = reader.ReadMapLength();
        long? kty = null;
        long? alg = null;
        long? crv = null;
        byte[]? paramNeg2 = null;
        byte[]? paramNeg3 = null;
        byte[]? paramNeg1Bytes = null;

        for (var i = 0; i < mapCount; i++)
        {
            var key = reader.ReadInt64();
            switch (key)
            {
                case 1:
                    kty = reader.ReadInt64();
                    break;
                case 3:
                    alg = reader.ReadInt64();
                    break;
                case -1:
                    if (reader.PeekMajorType() == 2)
                        paramNeg1Bytes = reader.ReadByteString();
                    else
                        crv = reader.ReadInt64();
                    break;
                case -2:
                    paramNeg2 = reader.ReadByteString();
                    break;
                case -3:
                    paramNeg3 = reader.ReadByteString();
                    break;
                default:
                    reader.SkipValue(0);
                    break;
            }
        }

        if (kty == 2 && alg == -7 && crv == 1 && paramNeg2 is not null && paramNeg3 is not null)
        {
            var x = NormalizeCoordinate(paramNeg2, 32);
            var y = NormalizeCoordinate(paramNeg3, 32);
            var ecParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y }
            };
            using var ecdsa = ECDsa.Create(ecParams);
            return (-7, ecdsa.ExportSubjectPublicKeyInfo());
        }

        if (kty == 3 && alg == -257 && paramNeg1Bytes is { Length: >= 128 } && paramNeg2 is { Length: > 0 })
        {
            var rsaParams = new RSAParameters
            {
                Modulus = paramNeg1Bytes,
                Exponent = paramNeg2
            };
            using var rsa = RSA.Create(rsaParams);
            return (-257, rsa.ExportSubjectPublicKeyInfo());
        }

        throw new ArgumentException("Unsupported COSE public key algorithm. Only ES256 and RS256 are supported.");
    }

    private static byte[] NormalizeCoordinate(byte[] raw, int expectedLength)
    {
        if (raw.Length == expectedLength) return raw;
        if (raw.Length == 0 || raw.Length > expectedLength)
            throw new ArgumentException("Invalid EC coordinate length.");
        var padded = new byte[expectedLength];
        Buffer.BlockCopy(raw, 0, padded, expectedLength - raw.Length, raw.Length);
        return padded;
    }

    private List<VaultPasskeyRecord> LoadRecords()
    {
        lock (_storeLock)
        {
            return LoadRecordsUnlocked();
        }
    }

    private List<VaultPasskeyRecord> LoadRecordsUnlocked()
    {
        if (!File.Exists(_storePath)) return [];
        try
        {
            var json = File.ReadAllText(_storePath);
            var data = JsonSerializer.Deserialize(json, VaultPasskeyJsonContext.Default.VaultPasskeyStore);
            return data?.Credentials is not null ? [.. data.Credentials] : [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveRecordsUnlocked(List<VaultPasskeyRecord> records)
    {
        Directory.CreateDirectory(settingsDirectory);
        var tempPath = _storePath + ".tmp." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var payload = JsonSerializer.Serialize(
            new VaultPasskeyStore(1, [.. records]),
            VaultPasskeyJsonContext.Default.VaultPasskeyStore);
        File.WriteAllText(tempPath, payload, Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Best effort on non-POSIX filesystems.
            }
        }
        File.Move(tempPath, _storePath, overwrite: true);
    }

    private void PruneExpiredChallenges()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _challenges)
        {
            if (pair.Value.ExpiresAt < now)
                _challenges.TryRemove(pair.Key, out _);
        }
    }

    private static string? SanitizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var trimmed = label.Trim();
        if (trimmed.Any(char.IsControl))
            trimmed = new string(trimmed.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length > MaxLabelLength ? trimmed[..MaxLabelLength] : trimmed;
    }

    private static VaultPasskeyInfo ToInfo(VaultPasskeyRecord r) =>
        new(r.Id, r.Label, r.RpId, r.Origin, r.CreatedAt, r.LastUsedAt);

    internal static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 0: break;
            case 2: s += "=="; break;
            case 3: s += "="; break;
            default: throw new FormatException("Invalid base64url string.");
        }
        return Convert.FromBase64String(s);
    }

    private sealed record PendingChallenge(
        string Purpose,
        string SessionTokenId,
        string Challenge,
        string Origin,
        string RpId,
        string? Label,
        DateTimeOffset ExpiresAt);

    private sealed record AttestedCredential(byte[] CredentialId, int Algorithm, byte[] PublicKeySpki, uint SignCount);

    private struct MinimalCborReader(byte[] data)
    {
        private readonly byte[] _data = data;
        private int _offset;

        public int PeekMajorType()
        {
            EnsureAvailable(1);
            return _data[_offset] >> 5;
        }

        public int ReadMapLength()
        {
            var (major, len) = ReadHeader();
            if (major != 5 || len > 1024)
                throw new ArgumentException("Expected definite-length CBOR map.");
            return (int)len;
        }

        public long ReadInt64()
        {
            var (major, val) = ReadHeader();
            return major switch
            {
                0 when val <= long.MaxValue => (long)val,
                1 when val <= long.MaxValue => -1L - (long)val,
                _ => throw new ArgumentException("Expected CBOR integer.")
            };
        }

        public byte[] ReadByteString()
        {
            var (major, len) = ReadHeader();
            if (major != 2 || len > (ulong)(_data.Length - _offset))
                throw new ArgumentException("Expected CBOR byte string.");
            var count = (int)len;
            var result = _data.AsSpan(_offset, count).ToArray();
            _offset += count;
            return result;
        }

        public string ReadTextString()
        {
            var (major, len) = ReadHeader();
            if (major != 3 || len > (ulong)(_data.Length - _offset))
                throw new ArgumentException("Expected CBOR text string.");
            var count = (int)len;
            var result = Encoding.UTF8.GetString(_data, _offset, count);
            _offset += count;
            return result;
        }

        public void SkipValue(int depth)
        {
            if (depth > 16) throw new ArgumentException("CBOR nesting too deep.");
            EnsureAvailable(1);
            var initial = _data[_offset];
            var major = initial >> 5;
            var info = initial & 0x1F;
            if (major == 7)
            {
                _offset++;
                var extra = info switch
                {
                    <= 23 => 0,
                    24 => 1,
                    25 => 2,
                    26 => 4,
                    27 => 8,
                    _ => throw new ArgumentException("Unsupported CBOR simple value.")
                };
                EnsureAvailable(extra);
                _offset += extra;
                return;
            }

            var (_, val) = ReadHeader();
            switch (major)
            {
                case 0:
                case 1:
                    return;
                case 2:
                case 3:
                    if (val > (ulong)(_data.Length - _offset))
                        throw new ArgumentException("Truncated CBOR string.");
                    _offset += (int)val;
                    return;
                case 4:
                    if (val > 4096) throw new ArgumentException("CBOR array too large.");
                    for (ulong i = 0; i < val; i++) SkipValue(depth + 1);
                    return;
                case 5:
                    if (val > 4096) throw new ArgumentException("CBOR map too large.");
                    for (ulong i = 0; i < val; i++)
                    {
                        SkipValue(depth + 1);
                        SkipValue(depth + 1);
                    }
                    return;
                case 6:
                    SkipValue(depth + 1);
                    return;
                default:
                    throw new ArgumentException("Unsupported CBOR major type.");
            }
        }

        private (int Major, ulong Value) ReadHeader()
        {
            EnsureAvailable(1);
            var b = _data[_offset++];
            var major = b >> 5;
            var info = b & 0x1F;
            if (info < 24) return (major, (ulong)info);
            return info switch
            {
                24 => (major, ReadUInt8()),
                25 => (major, ReadUInt16()),
                26 => (major, ReadUInt32()),
                27 => (major, ReadUInt64()),
                _ => throw new ArgumentException("Indefinite-length CBOR is not supported.")
            };
        }

        private byte ReadUInt8()
        {
            EnsureAvailable(1);
            return _data[_offset++];
        }

        private ushort ReadUInt16()
        {
            EnsureAvailable(2);
            var v = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_offset, 2));
            _offset += 2;
            return v;
        }

        private uint ReadUInt32()
        {
            EnsureAvailable(4);
            var v = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_offset, 4));
            _offset += 4;
            return v;
        }

        private ulong ReadUInt64()
        {
            EnsureAvailable(8);
            var v = BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(_offset, 8));
            _offset += 8;
            return v;
        }

        private void EnsureAvailable(int count)
        {
            if (count < 0 || _offset + count > _data.Length)
                throw new ArgumentException("Unexpected end of CBOR payload.");
        }
    }
}

public sealed record VaultPasskeyStore(int SchemaVersion, VaultPasskeyRecord[] Credentials);

public sealed record VaultPasskeyRecord(
    string Id,
    string CredentialId,
    string RpId,
    string Origin,
    int Algorithm,
    string PublicKeySpki,
    uint SignCount,
    string Label,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

public sealed record VaultPasskeyInfo(
    string Id,
    string Label,
    string RpId,
    string Origin,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

public sealed record VaultPasskeyStatusRequest(string? Origin);

public sealed record VaultPasskeyStatusResponse(
    bool Supported,
    bool Available,
    string? RpId,
    VaultPasskeyInfo[] Credentials,
    VaultPasskeyInfo[] AllCredentials);

public sealed record VaultPasskeyRegisterOptionsRequest(string? Password, string? Origin, string? Label);

public sealed record VaultPasskeyRegisterOptions(
    string ChallengeId,
    string Challenge,
    string RpId,
    string RpName,
    string UserId,
    string UserName,
    string UserDisplayName,
    string[] ExcludeCredentialIds,
    int TimeoutMs);

public sealed record VaultPasskeyRegisterVerifyRequest(
    string? ChallengeId,
    string? CredentialId,
    string? ClientDataJson,
    string? AttestationObject,
    string? Label);

public sealed record VaultPasskeyAuthOptionsRequest(string? Origin);

public sealed record VaultPasskeyAuthOptions(
    string ChallengeId,
    string Challenge,
    string RpId,
    string[] AllowCredentialIds,
    int TimeoutMs);

public sealed record VaultPasskeyAssertion(
    string? ChallengeId,
    string? CredentialId,
    string? ClientDataJson,
    string? AuthenticatorData,
    string? Signature);

public sealed record VaultPasskeyDeleteRequest(
    string? Id,
    string? Password,
    VaultPasskeyAssertion? Passkey);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(VaultPasskeyStore))]
[JsonSerializable(typeof(VaultPasskeyRecord))]
[JsonSerializable(typeof(VaultPasskeyInfo))]
[JsonSerializable(typeof(VaultPasskeyStatusRequest))]
[JsonSerializable(typeof(VaultPasskeyStatusResponse))]
[JsonSerializable(typeof(VaultPasskeyRegisterOptionsRequest))]
[JsonSerializable(typeof(VaultPasskeyRegisterOptions))]
[JsonSerializable(typeof(VaultPasskeyRegisterVerifyRequest))]
[JsonSerializable(typeof(VaultPasskeyAuthOptionsRequest))]
[JsonSerializable(typeof(VaultPasskeyAuthOptions))]
[JsonSerializable(typeof(VaultPasskeyAssertion))]
[JsonSerializable(typeof(VaultPasskeyDeleteRequest))]
internal partial class VaultPasskeyJsonContext : JsonSerializerContext;
