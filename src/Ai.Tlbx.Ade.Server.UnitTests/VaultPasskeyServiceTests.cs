using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class VaultPasskeyServiceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tlbx-passkey-test-");

    public void Dispose()
    {
        try { _directory.Delete(recursive: true); } catch { }
    }

    [Theory]
    [InlineData("https://workspace.lnk.tlbx.ai", true, "https://workspace.lnk.tlbx.ai", "workspace.lnk.tlbx.ai")]
    [InlineData("https://workspace.lnk.tlbx.ai:443", true, "https://workspace.lnk.tlbx.ai", "workspace.lnk.tlbx.ai")]
    [InlineData("https://brain.tailnet.ts.net:2000", true, "https://brain.tailnet.ts.net:2000", "brain.tailnet.ts.net")]
    [InlineData("http://localhost:2000", true, "http://localhost:2000", "localhost")]
    [InlineData("https://127.0.0.1:2000", false, "", "")]
    [InlineData("http://192.168.1.10:2000", false, "", "")]
    [InlineData("http://example.com", false, "", "")]
    [InlineData("https://example.com/path", false, "", "")]
    [InlineData("", false, "", "")]
    public void TryParseWebAuthnOrigin_ValidatesOrigins(
        string origin, bool expectedOk, string expectedNormalized, string expectedRpId)
    {
        var ok = VaultPasskeyService.TryParseWebAuthnOrigin(origin, out var normalized, out var rpId);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedNormalized, normalized);
        Assert.Equal(expectedRpId, rpId);
    }

    [Fact]
    public void RegisterAndAuthenticate_Es256_SucceedsAndRejectsReplayOrTampering()
    {
        var service = new VaultPasskeyService(_directory.FullName);
        const string sessionId = "session-token-1";
        const string origin = "https://workspace.lnk.tlbx.ai";

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ec = key.ExportParameters(includePrivateParameters: false);
        var credId = RandomNumberGenerator.GetBytes(32);

        var regOpts = service.BeginRegistration(sessionId, origin, "Windows Hello");
        var regClientData = EncodeClientData("webauthn.create", regOpts.Challenge, origin);
        var coseKey = EncodeCoseEs256(ec.Q.X!, ec.Q.Y!);
        var attestationObject = EncodeAttestationObject(BuildAttestedAuthData(regOpts.RpId, flags: 0x45, signCount: 0, credId, coseKey));

        var info = service.CompleteRegistration(sessionId, new VaultPasskeyRegisterVerifyRequest(
            ChallengeId: regOpts.ChallengeId,
            CredentialId: VaultPasskeyService.Base64UrlEncode(credId),
            ClientDataJson: regClientData,
            AttestationObject: attestationObject,
            Label: "Work Laptop"));

        Assert.Equal("Work Laptop", info.Label);
        Assert.Equal("workspace.lnk.tlbx.ai", info.RpId);

        var status = service.GetStatus(origin);
        Assert.True(status.Supported);
        Assert.True(status.Available);
        Assert.Single(status.Credentials);

        // Authenticate with valid UV + UP signature
        var authOpts = service.BeginAuthentication(sessionId, origin);
        Assert.NotNull(authOpts);
        Assert.Contains(VaultPasskeyService.Base64UrlEncode(credId), authOpts!.AllowCredentialIds, StringComparer.Ordinal);

        var assertion = SignEs256Assertion(key, credId, authOpts, origin, flags: 0x05, signCount: 1);
        Assert.True(service.VerifyAssertion(sessionId, assertion));

        // Replaying the exact same challenge must fail
        Assert.False(service.VerifyAssertion(sessionId, assertion));

        // SignCount rollback (1 -> 1) must fail anti-cloning check
        var authOpts2 = service.BeginAuthentication(sessionId, origin)!;
        var rollbackAssertion = SignEs256Assertion(key, credId, authOpts2, origin, flags: 0x05, signCount: 1);
        Assert.False(service.VerifyAssertion(sessionId, rollbackAssertion));

        // Missing UV flag (UP only = 0x01) must fail
        var authOpts3 = service.BeginAuthentication(sessionId, origin)!;
        var noUvAssertion = SignEs256Assertion(key, credId, authOpts3, origin, flags: 0x01, signCount: 2);
        Assert.False(service.VerifyAssertion(sessionId, noUvAssertion));

        // Wrong session must fail
        var authOpts4 = service.BeginAuthentication(sessionId, origin)!;
        var validForSession1 = SignEs256Assertion(key, credId, authOpts4, origin, flags: 0x05, signCount: 2);
        Assert.False(service.VerifyAssertion("other-session", validForSession1));

        // Monotonic signCount (2) in a fresh service instance (persisted on disk) succeeds
        var reloaded = new VaultPasskeyService(_directory.FullName);
        var authOpts5 = reloaded.BeginAuthentication(sessionId, origin)!;
        var validReloaded = SignEs256Assertion(key, credId, authOpts5, origin, flags: 0x05, signCount: 2);
        Assert.True(reloaded.VerifyAssertion(sessionId, validReloaded));

        // Delete removes passkey
        Assert.True(reloaded.Delete(info.Id));
        Assert.False(reloaded.GetStatus(origin).Available);
    }

    [Fact]
    public void RegisterAndAuthenticate_Rs256_SucceedsWithZeroSignCount()
    {
        var service = new VaultPasskeyService(_directory.FullName);
        const string sessionId = "session-rs256";
        const string origin = "http://localhost:2000";

        using var rsa = RSA.Create(2048);
        var rsaParams = rsa.ExportParameters(includePrivateParameters: false);
        var credId = RandomNumberGenerator.GetBytes(24);

        var regOpts = service.BeginRegistration(sessionId, origin, "TPM Key");
        var regClientData = EncodeClientData("webauthn.create", regOpts.Challenge, origin);
        var coseKey = EncodeCoseRs256(rsaParams.Modulus!, rsaParams.Exponent!);
        var attestationObject = EncodeAttestationObject(BuildAttestedAuthData(regOpts.RpId, flags: 0x45, signCount: 0, credId, coseKey));

        service.CompleteRegistration(sessionId, new VaultPasskeyRegisterVerifyRequest(
            ChallengeId: regOpts.ChallengeId,
            CredentialId: VaultPasskeyService.Base64UrlEncode(credId),
            ClientDataJson: regClientData,
            AttestationObject: attestationObject,
            Label: null));

        // Both stored and incoming signCount == 0 (Windows Hello / Passkey standard behavior) must succeed repeatedly
        for (var i = 0; i < 2; i++)
        {
            var authOpts = service.BeginAuthentication(sessionId, origin)!;
            var clientDataJson = EncodeClientData("webauthn.get", authOpts.Challenge, origin);
            var authData = BuildAssertionAuthData(authOpts.RpId, flags: 0x05, signCount: 0);
            var clientDataHash = SHA256.HashData(VaultPasskeyService.Base64UrlDecode(clientDataJson));
            var signedData = Combine(authData, clientDataHash);
            var sig = rsa.SignData(signedData, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            Assert.True(service.VerifyAssertion(sessionId, new VaultPasskeyAssertion(
                ChallengeId: authOpts.ChallengeId,
                CredentialId: VaultPasskeyService.Base64UrlEncode(credId),
                ClientDataJson: clientDataJson,
                AuthenticatorData: VaultPasskeyService.Base64UrlEncode(authData),
                Signature: VaultPasskeyService.Base64UrlEncode(sig))));
        }
    }

    private static VaultPasskeyAssertion SignEs256Assertion(
        ECDsa key, byte[] credId, VaultPasskeyAuthOptions authOpts, string origin, byte flags, uint signCount)
    {
        var clientDataJson = EncodeClientData("webauthn.get", authOpts.Challenge, origin);
        var authData = BuildAssertionAuthData(authOpts.RpId, flags, signCount);
        var clientDataHash = SHA256.HashData(VaultPasskeyService.Base64UrlDecode(clientDataJson));
        var signedData = Combine(authData, clientDataHash);
        var sig = key.SignData(signedData, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        return new VaultPasskeyAssertion(
            ChallengeId: authOpts.ChallengeId,
            CredentialId: VaultPasskeyService.Base64UrlEncode(credId),
            ClientDataJson: clientDataJson,
            AuthenticatorData: VaultPasskeyService.Base64UrlEncode(authData),
            Signature: VaultPasskeyService.Base64UrlEncode(sig));
    }

    private static string EncodeClientData(string type, string challenge, string origin)
    {
        var json = JsonSerializer.Serialize(new { type, challenge, origin });
        return VaultPasskeyService.Base64UrlEncode(Encoding.UTF8.GetBytes(json));
    }

    private static byte[] BuildAssertionAuthData(string rpId, byte flags, uint signCount)
    {
        var data = new byte[37];
        SHA256.HashData(Encoding.UTF8.GetBytes(rpId), data.AsSpan(0, 32));
        data[32] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(33, 4), signCount);
        return data;
    }

    private static byte[] BuildAttestedAuthData(string rpId, byte flags, uint signCount, byte[] credId, byte[] coseKey)
    {
        var header = new byte[55];
        SHA256.HashData(Encoding.UTF8.GetBytes(rpId), header.AsSpan(0, 32));
        header[32] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(33, 4), signCount);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(53, 2), (ushort)credId.Length);
        return Combine(Combine(header, credId), coseKey);
    }

    private static string EncodeAttestationObject(byte[] authData)
    {
        using var ms = new MemoryStream();
        // CBOR map(3): { "fmt": "none", "attStmt": {}, "authData": bstr }
        WriteCborHeader(ms, 5, 3);
        WriteCborText(ms, "fmt");
        WriteCborText(ms, "none");
        WriteCborText(ms, "attStmt");
        WriteCborHeader(ms, 5, 0);
        WriteCborText(ms, "authData");
        WriteCborBytes(ms, authData);
        return VaultPasskeyService.Base64UrlEncode(ms.ToArray());
    }

    private static byte[] EncodeCoseEs256(byte[] x, byte[] y)
    {
        using var ms = new MemoryStream();
        // { 1: 2, 3: -7, -1: 1, -2: x, -3: y }
        WriteCborHeader(ms, 5, 5);
        WriteCborInt(ms, 1); WriteCborInt(ms, 2);
        WriteCborInt(ms, 3); WriteCborInt(ms, -7);
        WriteCborInt(ms, -1); WriteCborInt(ms, 1);
        WriteCborInt(ms, -2); WriteCborBytes(ms, x);
        WriteCborInt(ms, -3); WriteCborBytes(ms, y);
        return ms.ToArray();
    }

    private static byte[] EncodeCoseRs256(byte[] n, byte[] e)
    {
        using var ms = new MemoryStream();
        // { 1: 3, 3: -257, -1: n, -2: e }
        WriteCborHeader(ms, 5, 4);
        WriteCborInt(ms, 1); WriteCborInt(ms, 3);
        WriteCborInt(ms, 3); WriteCborInt(ms, -257);
        WriteCborInt(ms, -1); WriteCborBytes(ms, n);
        WriteCborInt(ms, -2); WriteCborBytes(ms, e);
        return ms.ToArray();
    }

    private static void WriteCborInt(Stream s, long value)
    {
        if (value >= 0) WriteCborHeader(s, 0, (ulong)value);
        else WriteCborHeader(s, 1, (ulong)(-1L - value));
    }

    private static void WriteCborText(Stream s, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteCborHeader(s, 3, (ulong)bytes.Length);
        s.Write(bytes);
    }

    private static void WriteCborBytes(Stream s, byte[] bytes)
    {
        WriteCborHeader(s, 2, (ulong)bytes.Length);
        s.Write(bytes);
    }

    private static void WriteCborHeader(Stream s, int major, ulong value)
    {
        var prefix = (byte)(major << 5);
        if (value < 24)
        {
            s.WriteByte((byte)(prefix | value));
        }
        else if (value <= byte.MaxValue)
        {
            s.WriteByte((byte)(prefix | 24));
            s.WriteByte((byte)value);
        }
        else if (value <= ushort.MaxValue)
        {
            s.WriteByte((byte)(prefix | 25));
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, (ushort)value);
            s.Write(buf);
        }
        else
        {
            s.WriteByte((byte)(prefix | 26));
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)value);
            s.Write(buf);
        }
    }

    private static byte[] Combine(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }
}
