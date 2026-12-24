using System.Text.RegularExpressions;

namespace Ai.Tlbx.Ade.Server.Services.Audit;

/// <summary>
/// Scrubs credentials, API tokens, bearer headers, private key blocks, and sensitive
/// query/form secrets from audit event fields before any sink writes them.
/// </summary>
public static partial class AuditSecretRedactor
{
    private const string RedactedPlaceholder = "[REDACTED]";

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\b(?:mtk_[a-f0-9]{12}_[a-f0-9]{16,}|sk-(?:proj-|ant-|live-)?[A-Za-z0-9\-_]{16,}|ghp_[A-Za-z0-9]{20,}|gho_[A-Za-z0-9]{20,}|xai-[A-Za-z0-9\-_]{16,}|AIza[0-9A-Za-z\-_]{25,})\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex(@"(?i)((?:password|passwd|secret|token|api[_-]?key|client[_-]?secret|authorization)\s*[=:]\s*)([^\s&;,""'`]{4,})", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PrivateKeyBlockRegex();

    public static string? Redact(string? value, IEnumerable<string>? dynamicSecrets = null)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var result = PrivateKeyBlockRegex().Replace(value, RedactedPlaceholder);
        result = BearerTokenRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = ApiKeyRegex().Replace(result, RedactedPlaceholder);
        result = KeyValueSecretRegex().Replace(result, $"$1{RedactedPlaceholder}");

        if (dynamicSecrets is not null)
        {
            foreach (var secret in dynamicSecrets)
            {
                if (!string.IsNullOrEmpty(secret) && secret.Length >= 6 &&
                    result.Contains(secret, StringComparison.Ordinal))
                {
                    result = result.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
                }
            }
        }

        return result;
    }
}
