namespace Ai.Tlbx.Ade.Server.Services.Policy;

/// <summary>
/// OS-enforced enterprise policy schema loaded exclusively from administrator-protected
/// OS policy stores (HKLM\SOFTWARE\Policies\tlbx, /Library/Managed Preferences/ai.tlbx.ade.plist,
/// or root-owned /etc/tlbx/policy.json).
/// When no OS policy exists, <see cref="Unrestricted"/> is used and pedestrian tlbx behavior is untouched.
/// </summary>
public sealed class EnterprisePolicy
{
    public const int CurrentSchemaVersion = 1;
    public const int FailClosedExitCode = 78; // EX_CONFIG

    /// <summary>
    /// Frozen unrestricted baseline used when no corporate OS policy is present.
    /// </summary>
    public static EnterprisePolicy Unrestricted { get; } = new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Enforced = false
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public bool Enforced { get; init; } = true;
    public string? OrganizationName { get; init; }
    public string? ProfileName { get; init; }
    public string? PolicyVersion { get; init; }

    public NetworkPolicy Network { get; init; } = new();
    public TlsPolicy Tls { get; init; } = new();
    public LinkPolicy Link { get; init; } = new();
    public AuthPolicy Auth { get; init; } = new();
    public SharePolicy Share { get; init; } = new();
    public AgentsPolicy Agents { get; init; } = new();
    public McpPolicy Mcp { get; init; } = new();
    public AiPolicy Ai { get; init; } = new();
    public ComputerUsePolicy ComputerUse { get; init; } = new();
    public ElevatedPolicy Elevated { get; init; } = new();
    public DesktopPolicy Desktop { get; init; } = new();
    public MobileLabPolicy MobileLab { get; init; } = new();
    public FilesPolicy Files { get; init; } = new();
    public ClipboardPolicy Clipboard { get; init; } = new();
    public WebPreviewPolicy WebPreview { get; init; } = new();
    public VaultPolicy Vault { get; init; } = new();
    public ModsPolicy Mods { get; init; } = new();
    public UpdatesPolicy Updates { get; init; } = new();
    public AuditPolicy Audit { get; init; } = new();
}

public sealed class NetworkPolicy
{
    public string EgressMode { get; init; } = "unrestricted";
    public string? ForcedBindAddress { get; init; }
    public int? ForcedPort { get; init; }
    public bool AllowFirewallMutation { get; init; } = true;
    public List<string> AllowedEgressHosts { get; init; } = [];
    public string? ForcedProxyUrl { get; init; }
}

public sealed class TlsPolicy
{
    public string CertificateSource { get; init; } = "auto";
    public string? CertificateThumbprint { get; init; }
    public string? CertificateFilePath { get; init; }
    public string? CertificateKeyFilePath { get; init; }
    public bool AllowSelfSignedGeneration { get; init; } = true;
    public string MinTlsVersion { get; init; } = "1.2";
}

public sealed class LinkPolicy
{
    public bool Enabled { get; init; } = true;
    public List<string> AllowedServerUrls { get; init; } = [];
    public List<string> AllowedScopeIds { get; init; } = [];
    public bool AllowQrPairing { get; init; } = true;
    public bool AllowPeerMcpDispatch { get; init; } = true;
    public bool AllowIncomingTunnels { get; init; } = true;
    public bool AllowOutgoingTunnels { get; init; } = true;
}

public sealed class AuthPolicy
{
    public string Mode { get; init; } = "local";
    public bool AllowLocalPasswordFallback { get; init; } = true;
    public bool AllowApiKeys { get; init; } = true;
    public int? ApiKeyMaxTtlDays { get; init; }
    public int? SessionMaxLifetimeMinutes { get; init; }
    public int? IdleTimeoutMinutes { get; init; }
    public OidcPolicy Oidc { get; init; } = new();
}

public sealed class OidcPolicy
{
    public string? ProviderName { get; init; }
    public string? IssuerUrl { get; init; }
    public string? ClientId { get; init; }
    public string? ClientSecretEnvVar { get; init; }
    public string? RedirectUri { get; init; }
    public List<string> Scopes { get; init; } = ["openid", "profile", "email"];
    public string GroupClaimName { get; init; } = "groups";
    public List<string> AllowedGroups { get; init; } = [];
    public List<string> AllowedEmails { get; init; } = [];
}

public sealed class SharePolicy
{
    public bool Enabled { get; init; } = true;
    public bool AllowInteractive { get; init; } = true;
    public int? MaxGrantMinutes { get; init; }
}

public sealed class AgentsPolicy
{
    public bool Enabled { get; init; } = true;
    public bool AllowYoloMode { get; init; } = true;
    public bool AllowAutomationSchedules { get; init; } = true;
    public bool AllowBench { get; init; } = true;
    public bool AllowActionGraphs { get; init; } = true;
    public List<string> AllowedProfiles { get; init; } = [];
    public List<string> AllowedWorkingDirectories { get; init; } = [];
}

public sealed class McpPolicy
{
    public bool Enabled { get; init; } = true;
    public bool AllowCrossSessionControl { get; init; } = true;
    public bool AllowWorkflowScripts { get; init; } = true;
    public List<string> AllowedTools { get; init; } = [];
    public List<string> DisabledTools { get; init; } = [];
}

public sealed class AiPolicy
{
    public bool VoiceEnabled { get; init; } = true;
    public bool AllowPersonalApiKeys { get; init; } = true;
    public bool AllowPromptSuggestions { get; init; } = true;
    public List<string> AllowedProviders { get; init; } = [];
    public Dictionary<string, string> ForcedEndpoints { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ComputerUsePolicy
{
    public bool Enabled { get; init; } = true;
}

public sealed class ElevatedPolicy
{
    public bool Enabled { get; init; } = true;
    public bool AllowStoredSudoPassword { get; init; } = true;
}

public sealed class DesktopPolicy
{
    public bool RdpEnabled { get; init; } = true;
    public bool VncEnabled { get; init; } = true;
}

public sealed class MobileLabPolicy
{
    public bool Enabled { get; init; } = true;
}

public sealed class FilesPolicy
{
    public bool BrowserEnabled { get; init; } = true;
    public bool AllowDownload { get; init; } = true;
    public bool AllowUpload { get; init; } = true;
    public List<string> AllowedRoots { get; init; } = [];
    public List<string> BlockedPathGlobs { get; init; } = [];
}

public sealed class ClipboardPolicy
{
    public bool AllowServerWrite { get; init; } = true;
}

public sealed class WebPreviewPolicy
{
    public bool Enabled { get; init; } = true;
    public bool LoopbackOnly { get; init; }
    public List<int> AllowedTargetPorts { get; init; } = [];
}

public sealed class VaultPolicy
{
    public bool Enabled { get; init; } = true;
}

public sealed class ModsPolicy
{
    public bool Enabled { get; init; } = true;
    public bool AllowScriptMods { get; init; } = true;
    public bool AllowRemoteAssetFetch { get; init; } = true;
    public List<string> AllowedModIds { get; init; } = [];
}

public sealed class UpdatesPolicy
{
    public string Mode { get; init; } = "online";
    public List<string> AllowedChannels { get; init; } = ["stable", "dev"];
    public string? MirrorUrl { get; init; }
    public bool AllowHarnessAutoUpdate { get; init; } = true;
}

public sealed class AuditPolicy
{
    public bool Enabled { get; init; }
    public bool LogTerminalInput { get; init; }
    public string? FileDirectory { get; init; }
    public int RetentionDays { get; init; } = 30;
    public int MaxFileSizeMb { get; init; } = 25;
    public bool WindowsEventLog { get; init; }
    public bool StdoutJson { get; init; }
    public string? SyslogEndpoint { get; init; }
    public bool AllowUiAuditViewer { get; init; } = true;
}

public sealed class EnterprisePolicyPublic
{
    public bool IsCorporateManaged { get; init; }
    public string? OrganizationName { get; init; }
    public string? ProfileName { get; init; }
    public string? PolicyVersion { get; init; }
    public string Source { get; init; } = "none";
    public string? SourceDetail { get; init; }
    public bool SignatureVerified { get; init; }
    public string EgressMode { get; init; } = "unrestricted";
    public bool OidcEnabled { get; init; }
    public string? OidcProviderName { get; init; }
    public bool AllowLocalPasswordFallback { get; init; } = true;
    public bool AuditEnabled { get; init; }
    public bool AuditViewerEnabled { get; init; }
    public List<string> DisabledCapabilities { get; init; } = [];
    public Dictionary<string, string> LockedSettings { get; init; } = new(StringComparer.Ordinal);
    public EnterprisePolicy? EffectivePolicy { get; init; }
}

public sealed class PolicyDeniedResponse
{
    public string ErrorCode { get; init; } = "TLBX_POLICY_DENIED";
    public string PolicyKey { get; init; } = "";
    public string Message { get; init; } = "";
    public string? OrganizationName { get; init; }
}

public sealed class PolicyStatusCliOutput
{
    public bool IsCorporateManaged { get; init; }
    public string Source { get; init; } = "none";
    public string? SourceDetail { get; init; }
    public string? OrganizationName { get; init; }
    public string? ProfileName { get; init; }
    public string? PolicyVersion { get; init; }
    public bool SignatureVerified { get; init; }
    public string EgressMode { get; init; } = "unrestricted";
    public bool AuditEnabled { get; init; }
    public List<string> DisabledCapabilities { get; init; } = [];
    public int LockedSettingCount { get; init; }
}
