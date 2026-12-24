using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Security;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Policy;

public sealed class OidcAuthServiceTests
{
    [Fact]
    public void ComputePkceS256Challenge_MatchesRfc7636Vector()
    {
        // RFC 7636 Appendix B test vector
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string expectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        Assert.Equal(expectedChallenge, OidcAuthService.ComputePkceS256Challenge(verifier));
    }

    [Fact]
    public void ValidateIdToken_Rs256ValidTokenAndGroupEnforcement()
    {
        using var rsa = RSA.Create(2048);
        var rsaParams = rsa.ExportParameters(includePrivateParameters: false);
        var jwks = new OidcJwksDocument
        {
            Keys =
            [
                new OidcJwk
                {
                    Kty = "RSA",
                    Kid = "rsa-key-1",
                    N = OidcAuthService.Base64UrlEncode(rsaParams.Modulus!),
                    E = OidcAuthService.Base64UrlEncode(rsaParams.Exponent!)
                }
            ]
        };

        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var exp = now.AddMinutes(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var policy = new OidcPolicy
        {
            IssuerUrl = "https://idp.corp.internal",
            ClientId = "tlbx-client",
            GroupClaimName = "groups",
            AllowedGroups = ["tlbx-engineers"]
        };

        // 1. Valid signed token with authorized group -> PASS
        var validJwt = SignRs256Jwt(
            rsa,
            "rsa-key-1",
            $$"""{"iss":"https://idp.corp.internal","aud":"tlbx-client","sub":"u-42","email":"dev@corp.internal","name":"Jane Dev","nonce":"nonce-abc","exp":{{exp}},"groups":["staff","tlbx-engineers"]}""");

        var ok = OidcAuthService.ValidateIdToken(validJwt, policy, "https://idp.corp.internal", "nonce-abc", jwks, now);
        Assert.True(ok.Success);
        Assert.NotNull(ok.Identity);
        Assert.Equal("dev@corp.internal", ok.Identity.Email);
        Assert.Contains("tlbx-engineers", ok.Identity.Groups, StringComparer.Ordinal);

        // 2. Unauthorized group -> TLBX_POLICY_DENIED
        var wrongGroupJwt = SignRs256Jwt(
            rsa,
            "rsa-key-1",
            $$"""{"iss":"https://idp.corp.internal","aud":"tlbx-client","sub":"u-99","email":"guest@corp.internal","nonce":"nonce-abc","exp":{{exp}},"groups":["contractors"]}""");

        var denied = OidcAuthService.ValidateIdToken(wrongGroupJwt, policy, "https://idp.corp.internal", "nonce-abc", jwks, now);
        Assert.False(denied.Success);
        Assert.Equal("TLBX_POLICY_DENIED", denied.ErrorCode);

        // 3. Tampered payload -> signature rejected
        var parts = validJwt.Split('.');
        var tamperedPayload = OidcAuthService.Base64UrlEncode(Encoding.UTF8.GetBytes(
            $$"""{"iss":"https://idp.corp.internal","aud":"tlbx-client","sub":"admin","nonce":"nonce-abc","exp":{{exp}},"groups":["tlbx-engineers"]}"""));
        var tamperedJwt = $"{parts[0]}.{tamperedPayload}.{parts[2]}";
        var badSig = OidcAuthService.ValidateIdToken(tamperedJwt, policy, "https://idp.corp.internal", "nonce-abc", jwks, now);
        Assert.False(badSig.Success);
        Assert.Equal("TLBX_OIDC_INVALID_SIGNATURE", badSig.ErrorCode);

        // 4. Expired token -> rejected
        var expiredExp = now.AddMinutes(-10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var expiredJwt = SignRs256Jwt(
            rsa,
            "rsa-key-1",
            $$"""{"iss":"https://idp.corp.internal","aud":"tlbx-client","sub":"u-42","nonce":"nonce-abc","exp":{{expiredExp}},"groups":["tlbx-engineers"]}""");
        var expired = OidcAuthService.ValidateIdToken(expiredJwt, policy, "https://idp.corp.internal", "nonce-abc", jwks, now);
        Assert.False(expired.Success);
        Assert.Equal("TLBX_OIDC_EXPIRED", expired.ErrorCode);

        // 5. alg=none -> rejected
        var noneHeader = OidcAuthService.Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"none","typ":"JWT"}"""));
        var noneJwt = $"{noneHeader}.{parts[1]}.";
        var noneRes = OidcAuthService.ValidateIdToken(noneJwt, policy, "https://idp.corp.internal", "nonce-abc", jwks, now);
        Assert.False(noneRes.Success);
        Assert.Equal("TLBX_OIDC_UNSAFE_ALG", noneRes.ErrorCode);
    }

    [Fact]
    public void ValidateIdToken_Es256ValidSignaturePasses()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecParams = ecdsa.ExportParameters(includePrivateParameters: false);
        var jwks = new OidcJwksDocument
        {
            Keys =
            [
                new OidcJwk
                {
                    Kty = "EC",
                    Kid = "ec-key-1",
                    Crv = "P-256",
                    X = OidcAuthService.Base64UrlEncode(ecParams.Q.X!),
                    Y = OidcAuthService.Base64UrlEncode(ecParams.Q.Y!)
                }
            ]
        };

        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var exp = now.AddMinutes(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var header = OidcAuthService.Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"ES256","kid":"ec-key-1","typ":"JWT"}"""));
        var payload = OidcAuthService.Base64UrlEncode(Encoding.UTF8.GetBytes(
            $$"""{"iss":"https://idp.corp.internal","aud":["tlbx-client"],"sub":"ec-user","email":"ec@corp.internal","nonce":"n1","exp":{{exp}}}"""));
        var sig = ecdsa.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var jwt = $"{header}.{payload}.{OidcAuthService.Base64UrlEncode(sig)}";

        var policy = new OidcPolicy { IssuerUrl = "https://idp.corp.internal", ClientId = "tlbx-client" };
        var res = OidcAuthService.ValidateIdToken(jwt, policy, "https://idp.corp.internal", "n1", jwks, now);
        Assert.True(res.Success);
        Assert.Equal("ec@corp.internal", res.Identity?.Email);
    }

    private static string SignRs256Jwt(RSA rsa, string kid, string payloadJson)
    {
        var header = OidcAuthService.Base64UrlEncode(Encoding.UTF8.GetBytes($$"""{"alg":"RS256","kid":"{{kid}}","typ":"JWT"}"""));
        var payload = OidcAuthService.Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var signingInput = Encoding.ASCII.GetBytes($"{header}.{payload}");
        var sig = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{OidcAuthService.Base64UrlEncode(sig)}";
    }
}
