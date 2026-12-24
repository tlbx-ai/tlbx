using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Services.Policy;

namespace Ai.Tlbx.Ade.Server.Services.Security;

public sealed record OidcStartFlowResult(string AuthorizationUrl, string State);

public sealed record OidcAuthenticatedIdentity(
    string Subject,
    string? Email,
    string? DisplayName,
    IReadOnlyList<string> Groups);

public sealed record OidcCallbackResult(
    bool Success,
    OidcAuthenticatedIdentity? Identity,
    string? ErrorCode,
    string? ErrorMessage);

internal sealed record OidcPendingState(
    string CodeVerifier,
    string Nonce,
    string RedirectUri,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Native-AOT compatible OpenID Connect Authorization Code + PKCE client supporting
/// Microsoft Entra ID, Okta, Keycloak, Ping, and Google Workspace.
/// Completely inert when <c>auth.mode != "oidc"</c> (pedestrian mode).
/// </summary>
public sealed class OidcAuthService : IDisposable
{
    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    [SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient", Justification = "Single shared OIDC metadata/token HttpClient for the process.")]
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly EffectivePolicyService _policyService;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, OidcPendingState> _pendingStates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _metadataLock = new(1, 1);

    private OidcDiscoveryDocument? _cachedDiscovery;
    private DateTimeOffset _discoveryExpiresAtUtc;
    private OidcJwksDocument? _cachedJwks;
    private DateTimeOffset _jwksExpiresAtUtc;

    public bool IsEnabled => _policyService.IsOidcEnabled;

    public OidcAuthService(EffectivePolicyService policyService)
        : this(policyService, SharedHttpClient)
    {
    }

    internal OidcAuthService(EffectivePolicyService policyService, HttpClient httpClient)
    {
        _policyService = policyService;
        _httpClient = httpClient;
    }

    public async Task<OidcStartFlowResult> StartAuthorizationAsync(
        string requestScheme,
        string requestHost,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            throw new InvalidOperationException("OIDC SSO is not enabled by organization policy.");
        }

        PruneExpiredStates();
        var oidc = _policyService.Policy.Auth.Oidc;
        var discovery = await GetDiscoveryAsync(ct).ConfigureAwait(false);
        var redirectUri = ResolveRedirectUri(oidc, requestScheme, requestHost);

        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        var nonce = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        var codeVerifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var codeChallenge = ComputePkceS256Challenge(codeVerifier);

        _pendingStates[state] = new OidcPendingState(
            codeVerifier,
            nonce,
            redirectUri,
            DateTimeOffset.UtcNow.Add(StateLifetime));

        var scope = oidc.Scopes.Count > 0
            ? string.Join(' ', oidc.Scopes)
            : "openid profile email";

        var query = new StringBuilder();
        query.Append(discovery.AuthorizationEndpoint);
        query.Append(discovery.AuthorizationEndpoint.Contains('?', StringComparison.Ordinal) ? '&' : '?');
        query.Append("response_type=code");
        query.Append("&client_id=").Append(Uri.EscapeDataString(oidc.ClientId ?? string.Empty));
        query.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
        query.Append("&scope=").Append(Uri.EscapeDataString(scope));
        query.Append("&state=").Append(Uri.EscapeDataString(state));
        query.Append("&nonce=").Append(Uri.EscapeDataString(nonce));
        query.Append("&code_challenge=").Append(Uri.EscapeDataString(codeChallenge));
        query.Append("&code_challenge_method=S256");

        return new OidcStartFlowResult(query.ToString(), state);
    }

    public async Task<OidcCallbackResult> HandleCallbackAsync(
        string? code,
        string? state,
        string? error,
        string? errorDescription,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_DISABLED", "OIDC SSO is not enabled.");
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_IDP_ERROR", errorDescription ?? error);
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_INVALID_CALLBACK", "Missing authorization code or state.");
        }

        if (!_pendingStates.TryRemove(state, out var pending) || pending.ExpiresAtUtc < DateTimeOffset.UtcNow)
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_INVALID_STATE", "Login state expired or invalid. Please retry SSO sign-in.");
        }

        var oidc = _policyService.Policy.Auth.Oidc;
        var discovery = await GetDiscoveryAsync(ct).ConfigureAwait(false);

        var formFields = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", pending.RedirectUri),
            new("client_id", oidc.ClientId ?? string.Empty),
            new("code_verifier", pending.CodeVerifier)
        };

        if (!string.IsNullOrWhiteSpace(oidc.ClientSecretEnvVar))
        {
            var clientSecret = Environment.GetEnvironmentVariable(oidc.ClientSecretEnvVar.Trim());
            if (!string.IsNullOrWhiteSpace(clientSecret))
            {
                formFields.Add(new("client_secret", clientSecret));
            }
        }

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, discovery.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(formFields)
        };

        using var tokenResponse = await _httpClient.SendAsync(tokenRequest, ct).ConfigureAwait(false);
        var tokenBody = await tokenResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            return new OidcCallbackResult(
                false,
                null,
                "TLBX_OIDC_TOKEN_EXCHANGE_FAILED",
                string.Create(CultureInfo.InvariantCulture, $"Identity provider token exchange failed (HTTP {(int)tokenResponse.StatusCode})."));
        }

        var tokenPayload = JsonSerializer.Deserialize(tokenBody, OidcJsonContext.Default.OidcTokenResponse);
        if (tokenPayload is null || string.IsNullOrWhiteSpace(tokenPayload.IdToken))
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_MISSING_ID_TOKEN", "Identity provider response did not include an id_token.");
        }

        var jwks = await GetJwksAsync(discovery.JwksUri, ct).ConfigureAwait(false);
        return ValidateIdToken(tokenPayload.IdToken, oidc, discovery.Issuer, pending.Nonce, jwks, DateTimeOffset.UtcNow);
    }

    internal static string ComputePkceS256Challenge(string codeVerifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    internal static OidcCallbackResult ValidateIdToken(
        string idToken,
        OidcPolicy oidcPolicy,
        string expectedIssuer,
        string expectedNonce,
        OidcJwksDocument jwks,
        DateTimeOffset nowUtc)
    {
        var parts = idToken.Split('.');
        if (parts.Length != 3)
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_MALFORMED_JWT", "Malformed OIDC id_token.");
        }

        OidcJwtHeader? header;
        JsonDocument payloadDoc;
        byte[] signature;
        try
        {
            var headerJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[0]));
            header = JsonSerializer.Deserialize(headerJson, OidcJsonContext.Default.OidcJwtHeader);
            payloadDoc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            signature = Base64UrlDecode(parts[2]);
        }
        catch (Exception ex)
        {
            return new OidcCallbackResult(false, null, "TLBX_OIDC_MALFORMED_JWT", $"Could not decode id_token: {ex.Message}");
        }

        using (payloadDoc)
        {
            if (header is null || string.IsNullOrWhiteSpace(header.Alg))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_INVALID_HEADER", "Missing JWT alg header.");
            }

            if (string.Equals(header.Alg, "none", StringComparison.OrdinalIgnoreCase))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_UNSAFE_ALG", "Unsigned JWT tokens ('alg=none') are rejected.");
            }

            var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            if (!VerifyJwtSignature(header, signingInput, signature, jwks))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_INVALID_SIGNATURE", "OIDC id_token cryptographic signature verification failed.");
            }

            var root = payloadDoc.RootElement;
            var iss = root.TryGetProperty("iss", out var issEl) ? issEl.GetString() : null;
            if (!string.Equals(iss?.TrimEnd('/'), expectedIssuer.TrimEnd('/'), StringComparison.Ordinal))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_ISSUER_MISMATCH", "OIDC token issuer does not match configured IdP.");
            }

            if (!AudienceMatches(root, oidcPolicy.ClientId ?? string.Empty))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_AUDIENCE_MISMATCH", "OIDC token audience does not match configured clientId.");
            }

            var nonce = root.TryGetProperty("nonce", out var nonceEl) ? nonceEl.GetString() : null;
            if (!string.Equals(nonce, expectedNonce, StringComparison.Ordinal))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_NONCE_MISMATCH", "OIDC token nonce mismatch.");
            }

            if (!root.TryGetProperty("exp", out var expEl) || !expEl.TryGetInt64(out var expUnix))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_MISSING_EXP", "OIDC token missing expiration claim.");
            }

            if (DateTimeOffset.FromUnixTimeSeconds(expUnix) < nowUtc.AddSeconds(-60))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_EXPIRED", "OIDC token is expired.");
            }

            var sub = root.TryGetProperty("sub", out var subEl) ? subEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(sub))
            {
                return new OidcCallbackResult(false, null, "TLBX_OIDC_MISSING_SUB", "OIDC token missing subject claim.");
            }

            var email = ReadFirstStringClaim(root, "email", "preferred_username", "upn");
            var displayName = ReadFirstStringClaim(root, "name", "preferred_username", "email") ?? sub;
            var groups = ReadStringListClaim(root, string.IsNullOrWhiteSpace(oidcPolicy.GroupClaimName) ? "groups" : oidcPolicy.GroupClaimName);

            if (oidcPolicy.AllowedGroups.Count > 0 &&
                !groups.Any(g => oidcPolicy.AllowedGroups.Any(allowed => string.Equals(g, allowed, StringComparison.OrdinalIgnoreCase))))
            {
                return new OidcCallbackResult(false, null, "TLBX_POLICY_DENIED", "Your account is not a member of an authorized organization group for tlbx.");
            }

            if (oidcPolicy.AllowedEmails.Count > 0 &&
                (string.IsNullOrWhiteSpace(email) ||
                 !oidcPolicy.AllowedEmails.Any(allowed => string.Equals(email, allowed, StringComparison.OrdinalIgnoreCase))))
            {
                return new OidcCallbackResult(false, null, "TLBX_POLICY_DENIED", "Your account email is not authorized by organization policy.");
            }

            return new OidcCallbackResult(
                true,
                new OidcAuthenticatedIdentity(sub, email, displayName, groups),
                null,
                null);
        }
    }

    internal static bool VerifyJwtSignature(
        OidcJwtHeader header,
        byte[] signingInput,
        byte[] signature,
        OidcJwksDocument jwks)
    {
        if (jwks.Keys is null || jwks.Keys.Count == 0)
        {
            return false;
        }

        var candidates = !string.IsNullOrWhiteSpace(header.Kid)
            ? jwks.Keys.Where(k => string.Equals(k.Kid, header.Kid, StringComparison.Ordinal)).ToList()
            : jwks.Keys;

        foreach (var jwk in candidates)
        {
            if (VerifyWithSingleJwk(header.Alg!, signingInput, signature, jwk))
            {
                return true;
            }
        }

        return false;
    }

    private static bool VerifyWithSingleJwk(string alg, byte[] signingInput, byte[] signature, OidcJwk jwk)
    {
        try
        {
            if (string.Equals(jwk.Kty, "RSA", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(jwk.N) && !string.IsNullOrWhiteSpace(jwk.E))
            {
                var hashAlg = alg switch
                {
                    "RS256" => HashAlgorithmName.SHA256,
                    "RS384" => HashAlgorithmName.SHA384,
                    "RS512" => HashAlgorithmName.SHA512,
                    _ => default
                };
                if (hashAlg == default)
                {
                    return false;
                }

                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Base64UrlDecode(jwk.N),
                    Exponent = Base64UrlDecode(jwk.E)
                });
                return rsa.VerifyData(signingInput, signature, hashAlg, RSASignaturePadding.Pkcs1);
            }

            if (string.Equals(jwk.Kty, "EC", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(jwk.X) && !string.IsNullOrWhiteSpace(jwk.Y))
            {
                var (hashAlg, curve) = alg switch
                {
                    "ES256" => (HashAlgorithmName.SHA256, ECCurve.NamedCurves.nistP256),
                    "ES384" => (HashAlgorithmName.SHA384, ECCurve.NamedCurves.nistP384),
                    "ES512" => (HashAlgorithmName.SHA512, ECCurve.NamedCurves.nistP521),
                    _ => (default(HashAlgorithmName), default(ECCurve))
                };
                if (hashAlg == default)
                {
                    return false;
                }

                using var ecdsa = ECDsa.Create(new ECParameters
                {
                    Curve = curve,
                    Q = new ECPoint
                    {
                        X = Base64UrlDecode(jwk.X),
                        Y = Base64UrlDecode(jwk.Y)
                    }
                });
                return ecdsa.VerifyData(signingInput, signature, hashAlg, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<OidcDiscoveryDocument> GetDiscoveryAsync(CancellationToken ct)
    {
        if (_cachedDiscovery is not null && DateTimeOffset.UtcNow < _discoveryExpiresAtUtc)
        {
            return _cachedDiscovery;
        }

        await _metadataLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedDiscovery is not null && DateTimeOffset.UtcNow < _discoveryExpiresAtUtc)
            {
                return _cachedDiscovery;
            }

            var issuer = _policyService.Policy.Auth.Oidc.IssuerUrl!.Trim().TrimEnd('/');
            var discoveryUrl = $"{issuer}/.well-known/openid-configuration";
            var json = await _httpClient.GetStringAsync(discoveryUrl, ct).ConfigureAwait(false);
            var doc = JsonSerializer.Deserialize(json, OidcJsonContext.Default.OidcDiscoveryDocument)
                ?? throw new InvalidOperationException("Invalid OIDC discovery document.");

            if (string.IsNullOrWhiteSpace(doc.AuthorizationEndpoint) ||
                string.IsNullOrWhiteSpace(doc.TokenEndpoint) ||
                string.IsNullOrWhiteSpace(doc.JwksUri))
            {
                throw new InvalidOperationException("OIDC discovery document missing required endpoints.");
            }

            _cachedDiscovery = doc;
            _discoveryExpiresAtUtc = DateTimeOffset.UtcNow.Add(DiscoveryCacheTtl);
            return doc;
        }
        finally
        {
            _metadataLock.Release();
        }
    }

    private async Task<OidcJwksDocument> GetJwksAsync(string jwksUri, CancellationToken ct)
    {
        if (_cachedJwks is not null && DateTimeOffset.UtcNow < _jwksExpiresAtUtc)
        {
            return _cachedJwks;
        }

        await _metadataLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedJwks is not null && DateTimeOffset.UtcNow < _jwksExpiresAtUtc)
            {
                return _cachedJwks;
            }

            var json = await _httpClient.GetStringAsync(jwksUri, ct).ConfigureAwait(false);
            var doc = JsonSerializer.Deserialize(json, OidcJsonContext.Default.OidcJwksDocument)
                ?? throw new InvalidOperationException("Invalid OIDC JWKS document.");

            _cachedJwks = doc;
            _jwksExpiresAtUtc = DateTimeOffset.UtcNow.Add(DiscoveryCacheTtl);
            return doc;
        }
        finally
        {
            _metadataLock.Release();
        }
    }

    private static string ResolveRedirectUri(OidcPolicy oidc, string scheme, string host)
    {
        if (!string.IsNullOrWhiteSpace(oidc.RedirectUri))
        {
            return oidc.RedirectUri.Trim();
        }
        return $"{scheme}://{host}/api/auth/oidc/callback";
    }

    private void PruneExpiredStates()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _pendingStates)
        {
            if (kv.Value.ExpiresAtUtc < now)
            {
                _pendingStates.TryRemove(kv.Key, out _);
            }
        }
    }

    private static bool AudienceMatches(JsonElement root, string expectedClientId)
    {
        if (!root.TryGetProperty("aud", out var aud))
        {
            return false;
        }
        if (aud.ValueKind == JsonValueKind.String)
        {
            return string.Equals(aud.GetString(), expectedClientId, StringComparison.Ordinal);
        }
        if (aud.ValueKind == JsonValueKind.Array)
        {
            using var enumerator = aud.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var item = enumerator.Current;
                if (item.ValueKind == JsonValueKind.String &&
                    string.Equals(item.GetString(), expectedClientId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string? ReadFirstStringClaim(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var value = el.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }
        return null;
    }

    private static List<string> ReadStringListClaim(JsonElement root, string claimName)
    {
        var result = new List<string>();
        if (!root.TryGetProperty(claimName, out var el))
        {
            return result;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            var val = el.GetString();
            if (!string.IsNullOrWhiteSpace(val)) result.Add(val.Trim());
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            using var enumerator = el.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var item = enumerator.Current;
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    result.Add(item.GetString()!.Trim());
                }
            }
        }
        return result;
    }

    internal static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }

    public void Dispose()
    {
        _metadataLock.Dispose();
    }
}

public sealed class OidcDiscoveryDocument
{
    [JsonPropertyName("issuer")]
    public string Issuer { get; init; } = "";

    [JsonPropertyName("authorization_endpoint")]
    public string AuthorizationEndpoint { get; init; } = "";

    [JsonPropertyName("token_endpoint")]
    public string TokenEndpoint { get; init; } = "";

    [JsonPropertyName("jwks_uri")]
    public string JwksUri { get; init; } = "";
}

public sealed class OidcTokenResponse
{
    [JsonPropertyName("id_token")]
    public string? IdToken { get; init; }

    [JsonPropertyName("access_token")]
    public string? AccessToken { get; init; }
}

public sealed class OidcJwtHeader
{
    [JsonPropertyName("alg")]
    public string? Alg { get; init; }

    [JsonPropertyName("kid")]
    public string? Kid { get; init; }
}

public sealed class OidcJwksDocument
{
    [JsonPropertyName("keys")]
    public List<OidcJwk> Keys { get; init; } = [];
}

public sealed class OidcJwk
{
    [JsonPropertyName("kty")]
    public string? Kty { get; init; }

    [JsonPropertyName("kid")]
    public string? Kid { get; init; }

    [JsonPropertyName("n")]
    public string? N { get; init; }

    [JsonPropertyName("e")]
    public string? E { get; init; }

    [JsonPropertyName("crv")]
    public string? Crv { get; init; }

    [JsonPropertyName("x")]
    public string? X { get; init; }

    [JsonPropertyName("y")]
    public string? Y { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OidcDiscoveryDocument))]
[JsonSerializable(typeof(OidcTokenResponse))]
[JsonSerializable(typeof(OidcJwtHeader))]
[JsonSerializable(typeof(OidcJwksDocument))]
[JsonSerializable(typeof(OidcJwk))]
internal sealed partial class OidcJsonContext : JsonSerializerContext;
