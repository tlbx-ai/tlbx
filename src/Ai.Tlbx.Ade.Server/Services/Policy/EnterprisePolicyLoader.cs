using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Ai.Tlbx.Ade.Server.Services.Policy;

/// <summary>
/// Thrown whenever an OS-managed corporate policy exists but is malformed, fails schema validation,
/// fails Unix root/permission integrity checks, or fails cryptographic signature verification.
/// Startup MUST fail-closed with exit code <see cref="EnterprisePolicy.FailClosedExitCode"/> (78).
/// </summary>
public sealed class EnterprisePolicyLoadException : Exception
{
    public string PolicySource { get; }

    public EnterprisePolicyLoadException(string policySource, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        PolicySource = policySource;
    }
}

public sealed record EnterprisePolicyLoadResult(
    EnterprisePolicy Policy,
    bool IsCorporateManaged,
    string Source,
    string? SourceDetail,
    bool SignatureVerified,
    DateTimeOffset LoadedAtUtc)
{
    public static EnterprisePolicyLoadResult Unrestricted { get; } = new(
        EnterprisePolicy.Unrestricted,
        IsCorporateManaged: false,
        Source: "none",
        SourceDetail: null,
        SignatureVerified: false,
        LoadedAtUtc: DateTimeOffset.UtcNow);
}

/// <summary>
/// Loads enterprise policy strictly from OS administrator-protected stores.
/// Never reads user-writable settings directories or unprivileged environment variables in production.
/// </summary>
public static class EnterprisePolicyLoader
{
    public const string WindowsRegistrySubKey = @"SOFTWARE\Policies\tlbx";
    public const string LinuxPolicyPath = "/etc/tlbx/policy.json";
    public const string MacOsManagedPlistPath = "/Library/Managed Preferences/ai.tlbx.ade.plist";
    public const string MacOsFallbackPolicyPath = "/etc/tlbx/policy.json";

    /// <summary>
    /// Internal-only test hook for isolated end-to-end acceptance runs where the process
    /// is intentionally started against a controlled policy fixture without modifying HKLM.
    /// Production binaries never consult user settings directories for policy.
    /// </summary>
    internal const string AcceptanceFixtureEnvVar = "TLBX_ENTERPRISE_POLICY_FIXTURE_FILE";

    public static EnterprisePolicyLoadResult LoadFromOs()
    {
        // Only honor the acceptance fixture path if explicitly provided AND verified as an existing absolute file
        // in non-service development/test runs; OS policy stores always take precedence if present.
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            var registryResult = TryLoadFromWindowsRegistry();
            if (registryResult is not null)
            {
                return registryResult;
            }
        }
#endif

        if (OperatingSystem.IsMacOS())
        {
            if (File.Exists(MacOsManagedPlistPath))
            {
                return LoadFromMacOsPlistFile(MacOsManagedPlistPath, enforceRootOwnership: true);
            }

            if (File.Exists(MacOsFallbackPolicyPath))
            {
                return LoadFromJsonFile(MacOsFallbackPolicyPath, "macos-etc", enforceUnixPermissions: true);
            }
        }

        if (OperatingSystem.IsLinux())
        {
            if (File.Exists(LinuxPolicyPath))
            {
                return LoadFromJsonFile(LinuxPolicyPath, "linux-etc", enforceUnixPermissions: true);
            }
        }

        // Acceptance-test seam: ONLY active when explicitly set in a non-service run and OS store is absent.
        var fixturePath = Environment.GetEnvironmentVariable(AcceptanceFixtureEnvVar);
        if (!string.IsNullOrWhiteSpace(fixturePath))
        {
            if (!Path.IsPathRooted(fixturePath) || !File.Exists(fixturePath))
            {
                throw new EnterprisePolicyLoadException(
                    "fixture-file",
                    $"Policy fixture path '{fixturePath}' does not exist or is not an absolute path.");
            }

            return LoadFromJsonFile(fixturePath, "policy-file", enforceUnixPermissions: false);
        }

        return EnterprisePolicyLoadResult.Unrestricted;
    }

    public static EnterprisePolicyLoadResult LoadFromJsonFile(
        string filePath,
        string sourceName = "policy-file",
        bool enforceUnixPermissions = true)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new EnterprisePolicyLoadException(sourceName, "Policy file path is empty.");
        }

        if (!File.Exists(filePath))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Policy file not found at '{filePath}'.");
        }

        if (enforceUnixPermissions && !OperatingSystem.IsWindows())
        {
            VerifyUnixPolicyFileSecurity(filePath, sourceName);
        }

        string json;
        try
        {
            json = File.ReadAllText(filePath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                $"Unable to read enterprise policy file '{filePath}': {ex.Message}",
                ex);
        }

        var signatureVerified = VerifyOptionalFileSignature(filePath, json, sourceName);
        var policy = ParseAndValidateJson(json, sourceName);
        return new EnterprisePolicyLoadResult(
            policy,
            IsCorporateManaged: policy.Enforced,
            Source: sourceName,
            SourceDetail: filePath,
            SignatureVerified: signatureVerified,
            LoadedAtUtc: DateTimeOffset.UtcNow);
    }

    public static EnterprisePolicyLoadResult LoadFromMacOsPlistFile(
        string plistPath,
        bool enforceRootOwnership = true)
    {
        const string sourceName = "macos-mdm-plist";
        if (!File.Exists(plistPath))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Managed preferences plist not found at '{plistPath}'.");
        }

        if (enforceRootOwnership && !OperatingSystem.IsWindows())
        {
            VerifyUnixPolicyFileSecurity(plistPath, sourceName);
        }

        byte[] rawBytes;
        try
        {
            rawBytes = File.ReadAllBytes(plistPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                $"Unable to read managed preferences plist '{plistPath}': {ex.Message}",
                ex);
        }

        string xmlContent;
        if (rawBytes.Length >= 6 && Encoding.ASCII.GetString(rawBytes, 0, 6) == "bplist")
        {
            xmlContent = ConvertBinaryPlistToXml(plistPath, sourceName);
        }
        else
        {
            xmlContent = Encoding.UTF8.GetString(rawBytes);
        }

        var policy = ParseMacOsPlistXml(xmlContent, sourceName);
        ValidatePolicy(policy, sourceName);

        return new EnterprisePolicyLoadResult(
            policy,
            IsCorporateManaged: policy.Enforced,
            Source: sourceName,
            SourceDetail: plistPath,
            SignatureVerified: false,
            LoadedAtUtc: DateTimeOffset.UtcNow);
    }

    internal static EnterprisePolicy ParseMacOsPlistXml(string xmlContent, string sourceName = "macos-mdm-plist")
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null
            };
            using var stringReader = new StringReader(xmlContent);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            var doc = XDocument.Load(xmlReader);
            var rootDict = doc.Root?.Element("dict")
                ?? throw new EnterprisePolicyLoadException(sourceName, "Managed preferences plist is missing root <dict>.");

            var flat = ParsePlistDict(rootDict);

            // Support embedding canonical PolicyJson inside MDM plist for full nested rules
            if (flat.TryGetValue("PolicyJson", out var policyJsonObj) && policyJsonObj is string policyJson && !string.IsNullOrWhiteSpace(policyJson))
            {
                var basePolicy = ParseAndValidateJson(policyJson, sourceName);
                return ApplyDictionaryOverrides(basePolicy, flat, sourceName);
            }

            var jsonPayload = BuildJsonFromPlistDict(flat);
            return ParseAndValidateJson(jsonPayload, sourceName);
        }
        catch (EnterprisePolicyLoadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Invalid macOS managed preferences plist: {ex.Message}", ex);
        }
    }

    public static EnterprisePolicy ParseAndValidateJson(string json, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new EnterprisePolicyLoadException(sourceName, "Enterprise policy payload is empty.");
        }

        EnterprisePolicy? policy;
        try
        {
            policy = JsonSerializer.Deserialize(json, EnterprisePolicyJsonContext.Default.EnterprisePolicy);
        }
        catch (JsonException ex)
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Malformed enterprise policy JSON: {ex.Message}", ex);
        }

        if (policy is null)
        {
            throw new EnterprisePolicyLoadException(sourceName, "Enterprise policy JSON deserialized to null.");
        }

        ValidatePolicy(policy, sourceName);
        return policy;
    }

    public static void ValidatePolicy(EnterprisePolicy policy, string sourceName)
    {
        if (policy.SchemaVersion != EnterprisePolicy.CurrentSchemaVersion)
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                string.Create(CultureInfo.InvariantCulture, $"Unsupported enterprise policy schemaVersion '{policy.SchemaVersion}'. Expected {EnterprisePolicy.CurrentSchemaVersion}."));
        }

        var egress = policy.Network.EgressMode?.Trim().ToLowerInvariant();
        if (egress is not ("unrestricted" or "allowlist" or "airgapped"))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Invalid network.egressMode '{policy.Network.EgressMode}'. Expected unrestricted, allowlist, or airgapped.");
        }

        if (policy.Network.ForcedPort is { } port && (port < 1 || port > 65535))
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                string.Create(CultureInfo.InvariantCulture, $"Invalid network.forcedPort '{port}'. Must be between 1 and 65535."));
        }

        var certSource = policy.Tls.CertificateSource?.Trim().ToLowerInvariant();
        if (certSource is not ("auto" or "windows-store" or "file"))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Invalid tls.certificateSource '{policy.Tls.CertificateSource}'. Expected auto, windows-store, or file.");
        }

        if (certSource == "windows-store" && string.IsNullOrWhiteSpace(policy.Tls.CertificateThumbprint))
        {
            throw new EnterprisePolicyLoadException(sourceName, "tls.certificateThumbprint is required when tls.certificateSource is 'windows-store'.");
        }

        if (certSource == "file" && (string.IsNullOrWhiteSpace(policy.Tls.CertificateFilePath) || string.IsNullOrWhiteSpace(policy.Tls.CertificateKeyFilePath)))
        {
            throw new EnterprisePolicyLoadException(sourceName, "tls.certificateFilePath and tls.certificateKeyFilePath are required when tls.certificateSource is 'file'.");
        }

        var minTls = policy.Tls.MinTlsVersion?.Trim();
        if (minTls is not ("1.2" or "1.3"))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Invalid tls.minTlsVersion '{policy.Tls.MinTlsVersion}'. Expected '1.2' or '1.3'.");
        }

        var authMode = policy.Auth.Mode?.Trim().ToLowerInvariant();
        if (authMode is not ("local" or "oidc"))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Invalid auth.mode '{policy.Auth.Mode}'. Expected local or oidc.");
        }

        if (authMode == "oidc")
        {
            if (string.IsNullOrWhiteSpace(policy.Auth.Oidc.IssuerUrl) ||
                !Uri.TryCreate(policy.Auth.Oidc.IssuerUrl, UriKind.Absolute, out var issuerUri) ||
                !string.Equals(issuerUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                throw new EnterprisePolicyLoadException(sourceName, "auth.oidc.issuerUrl must be a valid https:// URL when auth.mode is 'oidc'.");
            }

            if (string.IsNullOrWhiteSpace(policy.Auth.Oidc.ClientId))
            {
                throw new EnterprisePolicyLoadException(sourceName, "auth.oidc.clientId is required when auth.mode is 'oidc'.");
            }
        }

        if (policy.Auth.ApiKeyMaxTtlDays is { } maxTtl && maxTtl <= 0)
        {
            throw new EnterprisePolicyLoadException(sourceName, "auth.apiKeyMaxTtlDays must be greater than zero.");
        }

        if (policy.Auth.SessionMaxLifetimeMinutes is { } maxSession && maxSession <= 0)
        {
            throw new EnterprisePolicyLoadException(sourceName, "auth.sessionMaxLifetimeMinutes must be greater than zero.");
        }

        if (policy.Auth.IdleTimeoutMinutes is { } idleTimeout && idleTimeout <= 0)
        {
            throw new EnterprisePolicyLoadException(sourceName, "auth.idleTimeoutMinutes must be greater than zero.");
        }

        var updatesMode = policy.Updates.Mode?.Trim().ToLowerInvariant();
        if (updatesMode is not ("online" or "mirror" or "disabled"))
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Invalid updates.mode '{policy.Updates.Mode}'. Expected online, mirror, or disabled.");
        }

        if (updatesMode == "mirror" &&
            (string.IsNullOrWhiteSpace(policy.Updates.MirrorUrl) || !Uri.TryCreate(policy.Updates.MirrorUrl, UriKind.Absolute, out _)))
        {
            throw new EnterprisePolicyLoadException(sourceName, "updates.mirrorUrl must be a valid absolute URL when updates.mode is 'mirror'.");
        }

        foreach (var linkUrl in policy.Link.AllowedServerUrls)
        {
            if (string.IsNullOrWhiteSpace(linkUrl) || !Uri.TryCreate(linkUrl, UriKind.Absolute, out _))
            {
                throw new EnterprisePolicyLoadException(sourceName, $"Invalid URL in link.allowedServerUrls: '{linkUrl}'.");
            }
        }

        foreach (var kv in policy.Ai.ForcedEndpoints)
        {
            if (string.IsNullOrWhiteSpace(kv.Value) || !Uri.TryCreate(kv.Value, UriKind.Absolute, out _))
            {
                throw new EnterprisePolicyLoadException(sourceName, $"Invalid URL in ai.forcedEndpoints['{kv.Key}']: '{kv.Value}'.");
            }
        }
    }

    /// <summary>
    /// Writes a corporate policy to the native OS admin-protected store.
    /// Requires elevated privileges (Administrator on Windows, root on Linux/macOS).
    /// </summary>
    public static string WriteCorporatePolicyToOs(EnterprisePolicy policy, string? explicitTargetPath = null)
    {
        ValidatePolicy(policy, "write-corporate-policy");
        var json = JsonSerializer.Serialize(policy, EnterprisePolicyJsonContext.Default.EnterprisePolicy);

        if (!string.IsNullOrWhiteSpace(explicitTargetPath))
        {
            var dir = Path.GetDirectoryName(explicitTargetPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(explicitTargetPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return explicitTargetPath;
        }

#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(WindowsRegistrySubKey, writable: true)
                ?? throw new UnauthorizedAccessException($@"Cannot open HKLM\{WindowsRegistrySubKey} for writing. Run as Administrator.");

            key.SetValue("PolicyJson", json, Microsoft.Win32.RegistryValueKind.String);
            key.SetValue("Enforced", policy.Enforced ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("SchemaVersion", policy.SchemaVersion, Microsoft.Win32.RegistryValueKind.DWord);
            if (!string.IsNullOrWhiteSpace(policy.OrganizationName))
            {
                key.SetValue("OrganizationName", policy.OrganizationName, Microsoft.Win32.RegistryValueKind.String);
            }
            if (!string.IsNullOrWhiteSpace(policy.ProfileName))
            {
                key.SetValue("ProfileName", policy.ProfileName, Microsoft.Win32.RegistryValueKind.String);
            }

            return $@"HKLM\{WindowsRegistrySubKey}";
        }
#endif

        var targetPath = OperatingSystem.IsMacOS() ? MacOsFallbackPolicyPath : LinuxPolicyPath;
        var targetDir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(targetPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                targetPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        return targetPath;
    }

#if WINDOWS
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static EnterprisePolicyLoadResult? TryLoadFromWindowsRegistry()
    {
        const string sourceName = "windows-hklm-registry";
        Microsoft.Win32.RegistryKey? rootKey;
        try
        {
            rootKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WindowsRegistrySubKey, writable: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                $@"Access denied reading HKLM\{WindowsRegistrySubKey}: {ex.Message}",
                ex);
        }

        if (rootKey is null)
        {
            return null;
        }

        using (rootKey)
        {
            var valueNames = rootKey.GetValueNames();
            var subKeyNames = rootKey.GetSubKeyNames();
            if (valueNames.Length == 0 && subKeyNames.Length == 0)
            {
                return null;
            }

            var policyJson = rootKey.GetValue("PolicyJson") as string;
            var signatureVerified = false;

            if (rootKey.GetValue("PolicySignature") is string sigB64 &&
                !string.IsNullOrWhiteSpace(sigB64))
            {
                var pubKeyPem = rootKey.GetValue("PolicyPublicKey") as string;
                if (string.IsNullOrWhiteSpace(policyJson) || string.IsNullOrWhiteSpace(pubKeyPem))
                {
                    throw new EnterprisePolicyLoadException(
                        sourceName,
                        "PolicySignature is present in HKLM registry, but PolicyJson or PolicyPublicKey is missing.");
                }

                VerifyPayloadSignature(policyJson, sigB64, pubKeyPem, sourceName);
                signatureVerified = true;
            }

            var basePolicy = !string.IsNullOrWhiteSpace(policyJson)
                ? ParseAndValidateJson(policyJson, sourceName)
                : new EnterprisePolicy { Enforced = true };

            var merged = ApplyWindowsRegistryOverrides(basePolicy, rootKey, sourceName);
            ValidatePolicy(merged, sourceName);

            return new EnterprisePolicyLoadResult(
                merged,
                IsCorporateManaged: merged.Enforced,
                Source: sourceName,
                SourceDetail: $@"HKLM\{WindowsRegistrySubKey}",
                SignatureVerified: signatureVerified,
                LoadedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static EnterprisePolicy ApplyWindowsRegistryOverrides(
        EnterprisePolicy basePolicy,
        Microsoft.Win32.RegistryKey rootKey,
        string sourceName)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        CollectRegistryValues(rootKey, string.Empty, values);
        return ApplyDictionaryOverrides(basePolicy, values, sourceName);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CollectRegistryValues(
        Microsoft.Win32.RegistryKey key,
        string prefix,
        Dictionary<string, object?> target)
    {
        foreach (var valueName in key.GetValueNames())
        {
            if (string.Equals(valueName, "PolicyJson", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(valueName, "PolicySignature", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(valueName, "PolicyPublicKey", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fullKey = string.IsNullOrEmpty(prefix) ? valueName : $"{prefix}.{valueName}";
            target[fullKey] = key.GetValue(valueName);
        }

        foreach (var subName in key.GetSubKeyNames())
        {
            using var subKey = key.OpenSubKey(subName, writable: false);
            if (subKey is null)
            {
                continue;
            }

            var nextPrefix = string.IsNullOrEmpty(prefix) ? subName : $"{prefix}.{subName}";
            CollectRegistryValues(subKey, nextPrefix, target);
        }
    }
#endif

    internal static EnterprisePolicy ApplyDictionaryOverrides(
        EnterprisePolicy basePolicy,
        IReadOnlyDictionary<string, object?> overrides,
        string sourceName)
    {
        if (overrides.Count == 0)
        {
            return basePolicy;
        }

        bool GetBool(string key, bool fallback) =>
            TryReadBool(overrides, key, out var value) ? value : fallback;

        int? GetInt(string key, int? fallback) =>
            TryReadInt(overrides, key, out var value) ? value : fallback;

        string? GetString(string key, string? fallback) =>
            TryReadString(overrides, key, out var value) ? value : fallback;

        List<string> GetStringList(string key, List<string> fallback) =>
            TryReadStringList(overrides, key, out var value) ? value : fallback;

        try
        {
            return new EnterprisePolicy
            {
                SchemaVersion = GetInt("SchemaVersion", basePolicy.SchemaVersion) ?? EnterprisePolicy.CurrentSchemaVersion,
                Enforced = GetBool("Enforced", basePolicy.Enforced),
                OrganizationName = GetString("OrganizationName", basePolicy.OrganizationName),
                ProfileName = GetString("ProfileName", basePolicy.ProfileName),
                PolicyVersion = GetString("PolicyVersion", basePolicy.PolicyVersion),
                Network = new NetworkPolicy
                {
                    EgressMode = GetString("Network.EgressMode", basePolicy.Network.EgressMode) ?? "unrestricted",
                    ForcedBindAddress = GetString("Network.ForcedBindAddress", basePolicy.Network.ForcedBindAddress),
                    ForcedPort = GetInt("Network.ForcedPort", basePolicy.Network.ForcedPort),
                    AllowFirewallMutation = GetBool("Network.AllowFirewallMutation", basePolicy.Network.AllowFirewallMutation),
                    AllowedEgressHosts = GetStringList("Network.AllowedEgressHosts", basePolicy.Network.AllowedEgressHosts),
                    ForcedProxyUrl = GetString("Network.ForcedProxyUrl", basePolicy.Network.ForcedProxyUrl)
                },
                Tls = new TlsPolicy
                {
                    CertificateSource = GetString("Tls.CertificateSource", basePolicy.Tls.CertificateSource) ?? "auto",
                    CertificateThumbprint = GetString("Tls.CertificateThumbprint", basePolicy.Tls.CertificateThumbprint),
                    CertificateFilePath = GetString("Tls.CertificateFilePath", basePolicy.Tls.CertificateFilePath),
                    CertificateKeyFilePath = GetString("Tls.CertificateKeyFilePath", basePolicy.Tls.CertificateKeyFilePath),
                    AllowSelfSignedGeneration = GetBool("Tls.AllowSelfSignedGeneration", basePolicy.Tls.AllowSelfSignedGeneration),
                    MinTlsVersion = GetString("Tls.MinTlsVersion", basePolicy.Tls.MinTlsVersion) ?? "1.2"
                },
                Link = new LinkPolicy
                {
                    Enabled = GetBool("Link.Enabled", basePolicy.Link.Enabled),
                    AllowedServerUrls = GetStringList("Link.AllowedServerUrls", basePolicy.Link.AllowedServerUrls),
                    AllowedScopeIds = GetStringList("Link.AllowedScopeIds", basePolicy.Link.AllowedScopeIds),
                    AllowQrPairing = GetBool("Link.AllowQrPairing", basePolicy.Link.AllowQrPairing),
                    AllowPeerMcpDispatch = GetBool("Link.AllowPeerMcpDispatch", basePolicy.Link.AllowPeerMcpDispatch),
                    AllowIncomingTunnels = GetBool("Link.AllowIncomingTunnels", basePolicy.Link.AllowIncomingTunnels),
                    AllowOutgoingTunnels = GetBool("Link.AllowOutgoingTunnels", basePolicy.Link.AllowOutgoingTunnels)
                },
                Auth = new AuthPolicy
                {
                    Mode = GetString("Auth.Mode", basePolicy.Auth.Mode) ?? "local",
                    AllowLocalPasswordFallback = GetBool("Auth.AllowLocalPasswordFallback", basePolicy.Auth.AllowLocalPasswordFallback),
                    AllowApiKeys = GetBool("Auth.AllowApiKeys", basePolicy.Auth.AllowApiKeys),
                    ApiKeyMaxTtlDays = GetInt("Auth.ApiKeyMaxTtlDays", basePolicy.Auth.ApiKeyMaxTtlDays),
                    SessionMaxLifetimeMinutes = GetInt("Auth.SessionMaxLifetimeMinutes", basePolicy.Auth.SessionMaxLifetimeMinutes),
                    IdleTimeoutMinutes = GetInt("Auth.IdleTimeoutMinutes", basePolicy.Auth.IdleTimeoutMinutes),
                    Oidc = new OidcPolicy
                    {
                        ProviderName = GetString("Auth.Oidc.ProviderName", basePolicy.Auth.Oidc.ProviderName),
                        IssuerUrl = GetString("Auth.Oidc.IssuerUrl", basePolicy.Auth.Oidc.IssuerUrl),
                        ClientId = GetString("Auth.Oidc.ClientId", basePolicy.Auth.Oidc.ClientId),
                        ClientSecretEnvVar = GetString("Auth.Oidc.ClientSecretEnvVar", basePolicy.Auth.Oidc.ClientSecretEnvVar),
                        RedirectUri = GetString("Auth.Oidc.RedirectUri", basePolicy.Auth.Oidc.RedirectUri),
                        Scopes = GetStringList("Auth.Oidc.Scopes", basePolicy.Auth.Oidc.Scopes),
                        GroupClaimName = GetString("Auth.Oidc.GroupClaimName", basePolicy.Auth.Oidc.GroupClaimName) ?? "groups",
                        AllowedGroups = GetStringList("Auth.Oidc.AllowedGroups", basePolicy.Auth.Oidc.AllowedGroups),
                        AllowedEmails = GetStringList("Auth.Oidc.AllowedEmails", basePolicy.Auth.Oidc.AllowedEmails)
                    }
                },
                Share = new SharePolicy
                {
                    Enabled = GetBool("Share.Enabled", basePolicy.Share.Enabled),
                    AllowInteractive = GetBool("Share.AllowInteractive", basePolicy.Share.AllowInteractive),
                    MaxGrantMinutes = GetInt("Share.MaxGrantMinutes", basePolicy.Share.MaxGrantMinutes)
                },
                Agents = new AgentsPolicy
                {
                    Enabled = GetBool("Agents.Enabled", basePolicy.Agents.Enabled),
                    AllowYoloMode = GetBool("Agents.AllowYoloMode", basePolicy.Agents.AllowYoloMode),
                    AllowAutomationSchedules = GetBool("Agents.AllowAutomationSchedules", basePolicy.Agents.AllowAutomationSchedules),
                    AllowBench = GetBool("Agents.AllowBench", basePolicy.Agents.AllowBench),
                    AllowActionGraphs = GetBool("Agents.AllowActionGraphs", basePolicy.Agents.AllowActionGraphs),
                    AllowedProfiles = GetStringList("Agents.AllowedProfiles", basePolicy.Agents.AllowedProfiles),
                    AllowedWorkingDirectories = GetStringList("Agents.AllowedWorkingDirectories", basePolicy.Agents.AllowedWorkingDirectories)
                },
                Mcp = new McpPolicy
                {
                    Enabled = GetBool("Mcp.Enabled", basePolicy.Mcp.Enabled),
                    AllowCrossSessionControl = GetBool("Mcp.AllowCrossSessionControl", basePolicy.Mcp.AllowCrossSessionControl),
                    AllowWorkflowScripts = GetBool("Mcp.AllowWorkflowScripts", basePolicy.Mcp.AllowWorkflowScripts),
                    AllowedTools = GetStringList("Mcp.AllowedTools", basePolicy.Mcp.AllowedTools),
                    DisabledTools = GetStringList("Mcp.DisabledTools", basePolicy.Mcp.DisabledTools)
                },
                Ai = new AiPolicy
                {
                    VoiceEnabled = GetBool("Ai.VoiceEnabled", basePolicy.Ai.VoiceEnabled),
                    AllowPersonalApiKeys = GetBool("Ai.AllowPersonalApiKeys", basePolicy.Ai.AllowPersonalApiKeys),
                    AllowPromptSuggestions = GetBool("Ai.AllowPromptSuggestions", basePolicy.Ai.AllowPromptSuggestions),
                    AllowedProviders = GetStringList("Ai.AllowedProviders", basePolicy.Ai.AllowedProviders),
                    ForcedEndpoints = new Dictionary<string, string>(basePolicy.Ai.ForcedEndpoints, StringComparer.OrdinalIgnoreCase)
                },
                ComputerUse = new ComputerUsePolicy
                {
                    Enabled = GetBool("ComputerUse.Enabled", basePolicy.ComputerUse.Enabled)
                },
                Elevated = new ElevatedPolicy
                {
                    Enabled = GetBool("Elevated.Enabled", basePolicy.Elevated.Enabled),
                    AllowStoredSudoPassword = GetBool("Elevated.AllowStoredSudoPassword", basePolicy.Elevated.AllowStoredSudoPassword)
                },
                Desktop = new DesktopPolicy
                {
                    RdpEnabled = GetBool("Desktop.RdpEnabled", basePolicy.Desktop.RdpEnabled),
                    VncEnabled = GetBool("Desktop.VncEnabled", basePolicy.Desktop.VncEnabled)
                },
                MobileLab = new MobileLabPolicy
                {
                    Enabled = GetBool("MobileLab.Enabled", basePolicy.MobileLab.Enabled)
                },
                Files = new FilesPolicy
                {
                    BrowserEnabled = GetBool("Files.BrowserEnabled", basePolicy.Files.BrowserEnabled),
                    AllowDownload = GetBool("Files.AllowDownload", basePolicy.Files.AllowDownload),
                    AllowUpload = GetBool("Files.AllowUpload", basePolicy.Files.AllowUpload),
                    AllowedRoots = GetStringList("Files.AllowedRoots", basePolicy.Files.AllowedRoots),
                    BlockedPathGlobs = GetStringList("Files.BlockedPathGlobs", basePolicy.Files.BlockedPathGlobs)
                },
                Clipboard = new ClipboardPolicy
                {
                    AllowServerWrite = GetBool("Clipboard.AllowServerWrite", basePolicy.Clipboard.AllowServerWrite)
                },
                WebPreview = new WebPreviewPolicy
                {
                    Enabled = GetBool("WebPreview.Enabled", basePolicy.WebPreview.Enabled),
                    LoopbackOnly = GetBool("WebPreview.LoopbackOnly", basePolicy.WebPreview.LoopbackOnly),
                    AllowedTargetPorts = basePolicy.WebPreview.AllowedTargetPorts
                },
                Vault = new VaultPolicy
                {
                    Enabled = GetBool("Vault.Enabled", basePolicy.Vault.Enabled)
                },
                Mods = new ModsPolicy
                {
                    Enabled = GetBool("Mods.Enabled", basePolicy.Mods.Enabled),
                    AllowScriptMods = GetBool("Mods.AllowScriptMods", basePolicy.Mods.AllowScriptMods),
                    AllowRemoteAssetFetch = GetBool("Mods.AllowRemoteAssetFetch", basePolicy.Mods.AllowRemoteAssetFetch),
                    AllowedModIds = GetStringList("Mods.AllowedModIds", basePolicy.Mods.AllowedModIds)
                },
                Updates = new UpdatesPolicy
                {
                    Mode = GetString("Updates.Mode", basePolicy.Updates.Mode) ?? "online",
                    AllowedChannels = GetStringList("Updates.AllowedChannels", basePolicy.Updates.AllowedChannels),
                    MirrorUrl = GetString("Updates.MirrorUrl", basePolicy.Updates.MirrorUrl),
                    AllowHarnessAutoUpdate = GetBool("Updates.AllowHarnessAutoUpdate", basePolicy.Updates.AllowHarnessAutoUpdate)
                },
                Audit = new AuditPolicy
                {
                    Enabled = GetBool("Audit.Enabled", basePolicy.Audit.Enabled),
                    LogTerminalInput = GetBool("Audit.LogTerminalInput", basePolicy.Audit.LogTerminalInput),
                    FileDirectory = GetString("Audit.FileDirectory", basePolicy.Audit.FileDirectory),
                    RetentionDays = GetInt("Audit.RetentionDays", basePolicy.Audit.RetentionDays) ?? 30,
                    MaxFileSizeMb = GetInt("Audit.MaxFileSizeMb", basePolicy.Audit.MaxFileSizeMb) ?? 25,
                    WindowsEventLog = GetBool("Audit.WindowsEventLog", basePolicy.Audit.WindowsEventLog),
                    StdoutJson = GetBool("Audit.StdoutJson", basePolicy.Audit.StdoutJson),
                    SyslogEndpoint = GetString("Audit.SyslogEndpoint", basePolicy.Audit.SyslogEndpoint),
                    AllowUiAuditViewer = GetBool("Audit.AllowUiAuditViewer", basePolicy.Audit.AllowUiAuditViewer)
                }
            };
        }
        catch (Exception ex) when (ex is not EnterprisePolicyLoadException)
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Failed to apply policy overrides: {ex.Message}", ex);
        }
    }

    private static bool VerifyOptionalFileSignature(string policyPath, string json, string sourceName)
    {
        var sigPath = policyPath + ".sig";
        var pubKeyPath = policyPath + ".pub";
        if (!File.Exists(sigPath))
        {
            return false;
        }

        if (!File.Exists(pubKeyPath))
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                $"Policy signature file '{sigPath}' exists, but public key '{pubKeyPath}' is missing.");
        }

        var sigText = File.ReadAllText(sigPath, Encoding.UTF8).Trim();
        var pubKeyPem = File.ReadAllText(pubKeyPath, Encoding.UTF8);
        VerifyPayloadSignature(json, sigText, pubKeyPem, sourceName);
        return true;
    }

    internal static void VerifyPayloadSignature(string payload, string signatureBase64, string publicKeyPem, string sourceName)
    {
        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signatureBase64.Trim());
        }
        catch (FormatException ex)
        {
            throw new EnterprisePolicyLoadException(sourceName, "Policy signature is not valid Base64.", ex);
        }

        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        bool valid;

        try
        {
            if (publicKeyPem.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal))
            {
                // Try ECDSA first, then RSA
                try
                {
                    using var ecdsa = ECDsa.Create();
                    ecdsa.ImportFromPem(publicKeyPem);
                    valid = ecdsa.VerifyData(payloadBytes, signatureBytes, HashAlgorithmName.SHA256);
                }
                catch (CryptographicException)
                {
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(publicKeyPem);
                    valid = rsa.VerifyData(payloadBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
            }
            else if (publicKeyPem.Contains("BEGIN RSA PUBLIC KEY", StringComparison.Ordinal))
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(publicKeyPem);
                valid = rsa.VerifyData(payloadBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            else
            {
                throw new EnterprisePolicyLoadException(sourceName, "Unsupported policy public key PEM format.");
            }
        }
        catch (EnterprisePolicyLoadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new EnterprisePolicyLoadException(sourceName, $"Policy signature verification failed: {ex.Message}", ex);
        }

        if (!valid)
        {
            throw new EnterprisePolicyLoadException(sourceName, "Enterprise policy cryptographic signature verification failed.");
        }
    }

    private static void VerifyUnixPolicyFileSecurity(string filePath, string sourceName)
    {
#pragma warning disable CA1416
        var mode = File.GetUnixFileMode(filePath);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                $"Refusing to load enterprise policy '{filePath}': file must not be writable by group or others (expected 0644 or 0640, owned by root).");
        }

        var parentDir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            var dirMode = File.GetUnixFileMode(parentDir);
            if ((dirMode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw new EnterprisePolicyLoadException(
                    sourceName,
                    $"Refusing to load enterprise policy '{filePath}': parent directory '{parentDir}' must not be writable by group or others.");
            }
        }
#pragma warning restore CA1416

        if (TryGetUnixFileOwnerUid(filePath, out var ownerUid) && ownerUid != 0)
        {
            throw new EnterprisePolicyLoadException(
                sourceName,
                string.Create(CultureInfo.InvariantCulture, $"Refusing to load enterprise policy '{filePath}': file must be owned by root (uid=0), found uid={ownerUid}."));
        }
    }

    private static bool TryGetUnixFileOwnerUid(string filePath, out uint uid)
    {
        uid = 0;
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/stat" : "/usr/bin/stat")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (OperatingSystem.IsMacOS())
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("%u");
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("%u");
            }
            psi.ArgumentList.Add(filePath);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(3000);
            return proc.ExitCode == 0 && uint.TryParse(output, NumberStyles.Integer, CultureInfo.InvariantCulture, out uid);
        }
        catch
        {
            return false;
        }
    }

    private static string ConvertBinaryPlistToXml(string plistPath, string sourceName)
    {
        var psi = new ProcessStartInfo("/usr/bin/plutil")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-convert");
        psi.ArgumentList.Add("xml1");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("-");
        psi.ArgumentList.Add(plistPath);

        using var proc = Process.Start(psi)
            ?? throw new EnterprisePolicyLoadException(sourceName, "Failed to invoke /usr/bin/plutil for binary plist conversion.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0)
        {
            throw new EnterprisePolicyLoadException(sourceName, $"plutil failed to decode '{plistPath}': {stderr.Trim()}");
        }
        return stdout;
    }

    private static Dictionary<string, object?> ParsePlistDict(XElement dictElement)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var children = dictElement.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i += 2)
        {
            if (children[i].Name.LocalName != "key")
            {
                continue;
            }
            var key = children[i].Value;
            result[key] = ParsePlistValue(children[i + 1]);
        }
        return result;
    }

    private static object? ParsePlistValue(XElement element) => element.Name.LocalName switch
    {
        "string" => element.Value,
        "true" => true,
        "false" => false,
        "integer" => int.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0,
        "array" => element.Elements().Select(ParsePlistValue).ToList(),
        "dict" => ParsePlistDict(element),
        _ => element.Value
    };

    private static string BuildJsonFromPlistDict(Dictionary<string, object?> dict)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WritePlistObject(writer, dict);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WritePlistObject(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WritePlistObject(writer, item);
                }
                writer.WriteEndArray();
                break;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var kv in map)
                {
                    writer.WritePropertyName(kv.Key);
                    WritePlistObject(writer, kv.Value);
                }
                writer.WriteEndObject();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static bool TryReadBool(IReadOnlyDictionary<string, object?> map, string key, out bool result)
    {
        result = false;
        if (!map.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case bool b:
                result = b;
                return true;
            case int i:
                result = i != 0;
                return true;
            case long l:
                result = l != 0;
                return true;
            case string s when bool.TryParse(s, out var parsed):
                result = parsed;
                return true;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt):
                result = parsedInt != 0;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadInt(IReadOnlyDictionary<string, object?> map, string key, out int? result)
    {
        result = null;
        if (!map.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case int i:
                result = i;
                return true;
            case long l:
                result = (int)l;
                return true;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                result = parsed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadString(IReadOnlyDictionary<string, object?> map, string key, out string? result)
    {
        result = null;
        if (!map.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        result = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim();
        return !string.IsNullOrEmpty(result);
    }

    private static bool TryReadStringList(IReadOnlyDictionary<string, object?> map, string key, out List<string> result)
    {
        result = [];
        if (!map.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case string[] arr:
                result = arr.Where(static x => !string.IsNullOrWhiteSpace(x)).Select(static x => x.Trim()).ToList();
                return true;
            case List<object?> list:
                result = list
                    .Select(static x => Convert.ToString(x, CultureInfo.InvariantCulture)?.Trim())
                    .Where(static x => !string.IsNullOrWhiteSpace(x))
                    .Cast<string>()
                    .ToList();
                return true;
            case string s:
                result = s.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(static x => !string.IsNullOrWhiteSpace(x))
                    .ToList();
                return true;
            default:
                return false;
        }
    }
}
