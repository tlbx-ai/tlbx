namespace Ai.Tlbx.Ade.Server.Services.Policy;

/// <summary>
/// Built-in enterprise policy profiles for opt-in Corporate Mode installation,
/// CLI initialization (<c>--write-corporate-policy</c>), and deterministic testing.
/// </summary>
public static class EnterprisePolicyProfiles
{
    public static readonly string[] ValidProfileNames =
    [
        "airgapped",
        "workstation-ai",
        "selfhosted-link",
        "agentic-lab",
        "break-glass"
    ];

    public static bool TryCreate(
        string? profileName,
        out EnterprisePolicy policy,
        string? organizationName = null,
        string? linkServerUrl = null,
        string? oidcIssuerUrl = null,
        string? oidcClientId = null)
    {
        var normalized = profileName?.Trim().ToLowerInvariant();
        var org = string.IsNullOrWhiteSpace(organizationName) ? "Corporate IT" : organizationName.Trim();

        policy = normalized switch
        {
            "airgapped" => CreateAirGapped(org),
            "workstation-ai" => CreateWorkstationAi(org, oidcIssuerUrl, oidcClientId),
            "selfhosted-link" => CreateSelfHostedLink(org, linkServerUrl, oidcIssuerUrl, oidcClientId),
            "agentic-lab" => CreateAgenticLab(org, oidcIssuerUrl, oidcClientId),
            "break-glass" => CreateBreakGlass(org),
            _ => EnterprisePolicy.Unrestricted
        };

        return normalized is "airgapped" or "workstation-ai" or "selfhosted-link" or "agentic-lab" or "break-glass";
    }

    public static EnterprisePolicy CreateAirGapped(string organizationName = "Corporate IT") => new()
    {
        SchemaVersion = EnterprisePolicy.CurrentSchemaVersion,
        Enforced = true,
        OrganizationName = organizationName,
        ProfileName = "airgapped",
        PolicyVersion = "1.0.0",
        Network = new NetworkPolicy
        {
            EgressMode = "airgapped",
            ForcedBindAddress = "127.0.0.1",
            AllowFirewallMutation = false,
            AllowedEgressHosts = []
        },
        Tls = new TlsPolicy
        {
            CertificateSource = "auto",
            AllowSelfSignedGeneration = true,
            MinTlsVersion = "1.2"
        },
        Link = new LinkPolicy
        {
            Enabled = false,
            AllowQrPairing = false,
            AllowPeerMcpDispatch = false,
            AllowIncomingTunnels = false,
            AllowOutgoingTunnels = false
        },
        Auth = new AuthPolicy
        {
            Mode = "local",
            AllowLocalPasswordFallback = true,
            AllowApiKeys = false,
            SessionMaxLifetimeMinutes = 480,
            IdleTimeoutMinutes = 60
        },
        Share = new SharePolicy
        {
            Enabled = false,
            AllowInteractive = false
        },
        Agents = new AgentsPolicy
        {
            Enabled = true,
            AllowYoloMode = false,
            AllowAutomationSchedules = false,
            AllowBench = true,
            AllowActionGraphs = false
        },
        Mcp = new McpPolicy
        {
            Enabled = true,
            AllowCrossSessionControl = false,
            AllowWorkflowScripts = false,
            DisabledTools = ["computer_use*", "elevated*", "connect*", "peer*", "share*", "mobile*", "android*", "vault*"]
        },
        Ai = new AiPolicy
        {
            VoiceEnabled = false,
            AllowPersonalApiKeys = false,
            AllowPromptSuggestions = false,
            AllowedProviders = []
        },
        ComputerUse = new ComputerUsePolicy { Enabled = false },
        Elevated = new ElevatedPolicy { Enabled = false, AllowStoredSudoPassword = false },
        Desktop = new DesktopPolicy { RdpEnabled = false, VncEnabled = false },
        MobileLab = new MobileLabPolicy { Enabled = false },
        Files = new FilesPolicy
        {
            BrowserEnabled = true,
            AllowDownload = false,
            AllowUpload = false,
            BlockedPathGlobs = ["*.pem", "*.pfx", "*.p12", "*.key", "*.kdbx", ".env", ".env.*", "id_rsa*", "id_ed25519*"]
        },
        Clipboard = new ClipboardPolicy { AllowServerWrite = false },
        WebPreview = new WebPreviewPolicy { Enabled = true, LoopbackOnly = true },
        Vault = new VaultPolicy { Enabled = false },
        Mods = new ModsPolicy { Enabled = false, AllowScriptMods = false, AllowRemoteAssetFetch = false },
        Updates = new UpdatesPolicy
        {
            Mode = "disabled",
            AllowedChannels = ["stable"],
            AllowHarnessAutoUpdate = false
        },
        Audit = new AuditPolicy
        {
            Enabled = true,
            LogTerminalInput = false,
            RetentionDays = 90,
            WindowsEventLog = OperatingSystem.IsWindows(),
            AllowUiAuditViewer = true
        }
    };

    public static EnterprisePolicy CreateWorkstationAi(
        string organizationName = "Corporate IT",
        string? oidcIssuerUrl = null,
        string? oidcClientId = null) => new()
    {
        SchemaVersion = EnterprisePolicy.CurrentSchemaVersion,
        Enforced = true,
        OrganizationName = organizationName,
        ProfileName = "workstation-ai",
        PolicyVersion = "1.0.0",
        Network = new NetworkPolicy
        {
            EgressMode = "allowlist",
            ForcedBindAddress = "127.0.0.1",
            AllowFirewallMutation = false,
            AllowedEgressHosts = []
        },
        Tls = new TlsPolicy
        {
            CertificateSource = "auto",
            AllowSelfSignedGeneration = true,
            MinTlsVersion = "1.2"
        },
        Link = new LinkPolicy
        {
            Enabled = false,
            AllowQrPairing = false,
            AllowPeerMcpDispatch = false,
            AllowIncomingTunnels = false,
            AllowOutgoingTunnels = false
        },
        Auth = BuildAuthPolicy(oidcIssuerUrl, oidcClientId, allowApiKeys: true, apiKeyMaxTtlDays: 90),
        Share = new SharePolicy { Enabled = false, AllowInteractive = false },
        Agents = new AgentsPolicy
        {
            Enabled = true,
            AllowYoloMode = false,
            AllowAutomationSchedules = false,
            AllowBench = true,
            AllowActionGraphs = true
        },
        Mcp = new McpPolicy
        {
            Enabled = true,
            AllowCrossSessionControl = true,
            AllowWorkflowScripts = false,
            DisabledTools = ["computer_use*", "elevated*", "connect*", "peer*", "share*", "mobile*", "android*"]
        },
        Ai = new AiPolicy
        {
            VoiceEnabled = false,
            AllowPersonalApiKeys = false,
            AllowPromptSuggestions = true
        },
        ComputerUse = new ComputerUsePolicy { Enabled = false },
        Elevated = new ElevatedPolicy { Enabled = true, AllowStoredSudoPassword = false },
        Desktop = new DesktopPolicy { RdpEnabled = false, VncEnabled = false },
        MobileLab = new MobileLabPolicy { Enabled = false },
        Files = new FilesPolicy
        {
            BrowserEnabled = true,
            AllowDownload = true,
            AllowUpload = true,
            BlockedPathGlobs = ["*.pem", "*.pfx", "*.p12", "*.key", ".env", ".env.*", "id_rsa*", "id_ed25519*"]
        },
        Clipboard = new ClipboardPolicy { AllowServerWrite = true },
        WebPreview = new WebPreviewPolicy { Enabled = true, LoopbackOnly = true },
        Vault = new VaultPolicy { Enabled = false },
        Mods = new ModsPolicy { Enabled = false, AllowScriptMods = false, AllowRemoteAssetFetch = false },
        Updates = new UpdatesPolicy
        {
            Mode = "disabled",
            AllowedChannels = ["stable"],
            AllowHarnessAutoUpdate = false
        },
        Audit = new AuditPolicy
        {
            Enabled = true,
            LogTerminalInput = false,
            RetentionDays = 90,
            WindowsEventLog = OperatingSystem.IsWindows(),
            AllowUiAuditViewer = true
        }
    };

    public static EnterprisePolicy CreateSelfHostedLink(
        string organizationName = "Corporate IT",
        string? linkServerUrl = null,
        string? oidcIssuerUrl = null,
        string? oidcClientId = null)
    {
        var normalizedLink = string.IsNullOrWhiteSpace(linkServerUrl)
            ? "https://lnk.corp.internal"
            : linkServerUrl.Trim().TrimEnd('/');

        return new EnterprisePolicy
        {
            SchemaVersion = EnterprisePolicy.CurrentSchemaVersion,
            Enforced = true,
            OrganizationName = organizationName,
            ProfileName = "selfhosted-link",
            PolicyVersion = "1.0.0",
            Network = new NetworkPolicy
            {
                EgressMode = "allowlist",
                ForcedBindAddress = "127.0.0.1",
                AllowFirewallMutation = false,
                AllowedEgressHosts = TryExtractHost(normalizedLink) is { } h ? [h] : []
            },
            Tls = new TlsPolicy
            {
                CertificateSource = "auto",
                AllowSelfSignedGeneration = true,
                MinTlsVersion = "1.2"
            },
            Link = new LinkPolicy
            {
                Enabled = true,
                AllowedServerUrls = [normalizedLink],
                AllowQrPairing = false,
                AllowPeerMcpDispatch = false,
                AllowIncomingTunnels = false,
                AllowOutgoingTunnels = true
            },
            Auth = BuildAuthPolicy(oidcIssuerUrl, oidcClientId, allowApiKeys: true, apiKeyMaxTtlDays: 90),
            Share = new SharePolicy { Enabled = false, AllowInteractive = false },
            Agents = new AgentsPolicy
            {
                Enabled = true,
                AllowYoloMode = false,
                AllowAutomationSchedules = false,
                AllowBench = true,
                AllowActionGraphs = true
            },
            Mcp = new McpPolicy
            {
                Enabled = true,
                AllowCrossSessionControl = true,
                AllowWorkflowScripts = false,
                DisabledTools = ["computer_use*", "elevated*", "share*", "mobile*", "android*"]
            },
            Ai = new AiPolicy
            {
                VoiceEnabled = false,
                AllowPersonalApiKeys = false,
                AllowPromptSuggestions = true
            },
            ComputerUse = new ComputerUsePolicy { Enabled = false },
            Elevated = new ElevatedPolicy { Enabled = true, AllowStoredSudoPassword = false },
            Desktop = new DesktopPolicy { RdpEnabled = false, VncEnabled = false },
            MobileLab = new MobileLabPolicy { Enabled = false },
            Files = new FilesPolicy
            {
                BrowserEnabled = true,
                AllowDownload = true,
                AllowUpload = true,
                BlockedPathGlobs = ["*.pem", "*.pfx", "*.p12", "*.key", ".env", ".env.*", "id_rsa*", "id_ed25519*"]
            },
            Clipboard = new ClipboardPolicy { AllowServerWrite = true },
            WebPreview = new WebPreviewPolicy { Enabled = true, LoopbackOnly = true },
            Vault = new VaultPolicy { Enabled = false },
            Mods = new ModsPolicy { Enabled = false, AllowScriptMods = false, AllowRemoteAssetFetch = false },
            Updates = new UpdatesPolicy
            {
                Mode = "disabled",
                AllowedChannels = ["stable"],
                AllowHarnessAutoUpdate = false
            },
            Audit = new AuditPolicy
            {
                Enabled = true,
                LogTerminalInput = false,
                RetentionDays = 90,
                WindowsEventLog = OperatingSystem.IsWindows(),
                AllowUiAuditViewer = true
            }
        };
    }

    public static EnterprisePolicy CreateAgenticLab(
        string organizationName = "Corporate IT",
        string? oidcIssuerUrl = null,
        string? oidcClientId = null) => new()
    {
        SchemaVersion = EnterprisePolicy.CurrentSchemaVersion,
        Enforced = true,
        OrganizationName = organizationName,
        ProfileName = "agentic-lab",
        PolicyVersion = "1.0.0",
        Network = new NetworkPolicy
        {
            EgressMode = "unrestricted",
            ForcedBindAddress = "127.0.0.1",
            AllowFirewallMutation = false
        },
        Tls = new TlsPolicy
        {
            CertificateSource = "auto",
            AllowSelfSignedGeneration = true,
            MinTlsVersion = "1.2"
        },
        Link = new LinkPolicy
        {
            Enabled = false,
            AllowQrPairing = false,
            AllowPeerMcpDispatch = false,
            AllowIncomingTunnels = false,
            AllowOutgoingTunnels = false
        },
        Auth = BuildAuthPolicy(oidcIssuerUrl, oidcClientId, allowApiKeys: true, apiKeyMaxTtlDays: 30),
        Share = new SharePolicy { Enabled = false, AllowInteractive = false },
        Agents = new AgentsPolicy
        {
            Enabled = true,
            AllowYoloMode = false,
            AllowAutomationSchedules = true,
            AllowBench = true,
            AllowActionGraphs = true
        },
        Mcp = new McpPolicy
        {
            Enabled = true,
            AllowCrossSessionControl = true,
            AllowWorkflowScripts = true,
            DisabledTools = ["computer_use*", "elevated*", "share*"]
        },
        Ai = new AiPolicy
        {
            VoiceEnabled = false,
            AllowPersonalApiKeys = false,
            AllowPromptSuggestions = true
        },
        ComputerUse = new ComputerUsePolicy { Enabled = false },
        Elevated = new ElevatedPolicy { Enabled = false, AllowStoredSudoPassword = false },
        Desktop = new DesktopPolicy { RdpEnabled = false, VncEnabled = false },
        MobileLab = new MobileLabPolicy { Enabled = false },
        Files = new FilesPolicy
        {
            BrowserEnabled = true,
            AllowDownload = true,
            AllowUpload = true,
            BlockedPathGlobs = ["*.pem", "*.pfx", "*.p12", "*.key", ".env", ".env.*", "id_rsa*", "id_ed25519*"]
        },
        Clipboard = new ClipboardPolicy { AllowServerWrite = true },
        WebPreview = new WebPreviewPolicy { Enabled = true, LoopbackOnly = true },
        Vault = new VaultPolicy { Enabled = false },
        Mods = new ModsPolicy { Enabled = true, AllowScriptMods = false, AllowRemoteAssetFetch = false },
        Updates = new UpdatesPolicy
        {
            Mode = "disabled",
            AllowedChannels = ["stable"],
            AllowHarnessAutoUpdate = false
        },
        Audit = new AuditPolicy
        {
            Enabled = true,
            LogTerminalInput = false,
            RetentionDays = 90,
            WindowsEventLog = OperatingSystem.IsWindows(),
            AllowUiAuditViewer = true
        }
    };

    public static EnterprisePolicy CreateBreakGlass(string organizationName = "Corporate IT") => new()
    {
        SchemaVersion = EnterprisePolicy.CurrentSchemaVersion,
        Enforced = true,
        OrganizationName = organizationName,
        ProfileName = "break-glass",
        PolicyVersion = "1.0.0",
        Network = new NetworkPolicy
        {
            EgressMode = "unrestricted",
            AllowFirewallMutation = false
        },
        Link = new LinkPolicy
        {
            Enabled = false,
            AllowQrPairing = false,
            AllowPeerMcpDispatch = false,
            AllowIncomingTunnels = false,
            AllowOutgoingTunnels = false
        },
        Auth = new AuthPolicy
        {
            Mode = "local",
            AllowLocalPasswordFallback = true,
            AllowApiKeys = true,
            ApiKeyMaxTtlDays = 7,
            SessionMaxLifetimeMinutes = 120,
            IdleTimeoutMinutes = 30
        },
        Share = new SharePolicy { Enabled = false, AllowInteractive = false },
        Agents = new AgentsPolicy { Enabled = true, AllowYoloMode = false, AllowAutomationSchedules = false },
        Mcp = new McpPolicy { Enabled = true, AllowCrossSessionControl = true, AllowWorkflowScripts = false },
        Ai = new AiPolicy { VoiceEnabled = false, AllowPersonalApiKeys = false, AllowPromptSuggestions = false },
        ComputerUse = new ComputerUsePolicy { Enabled = false },
        Elevated = new ElevatedPolicy { Enabled = true, AllowStoredSudoPassword = false },
        Desktop = new DesktopPolicy { RdpEnabled = true, VncEnabled = false },
        MobileLab = new MobileLabPolicy { Enabled = false },
        Files = new FilesPolicy
        {
            BrowserEnabled = true,
            AllowDownload = true,
            AllowUpload = true,
            BlockedPathGlobs = ["*.pem", "*.pfx", "*.key"]
        },
        WebPreview = new WebPreviewPolicy { Enabled = true, LoopbackOnly = true },
        Vault = new VaultPolicy { Enabled = false },
        Mods = new ModsPolicy { Enabled = false, AllowScriptMods = false, AllowRemoteAssetFetch = false },
        Updates = new UpdatesPolicy
        {
            Mode = "disabled",
            AllowedChannels = ["stable"],
            AllowHarnessAutoUpdate = false
        },
        Audit = new AuditPolicy
        {
            Enabled = true,
            LogTerminalInput = false,
            RetentionDays = 180,
            WindowsEventLog = OperatingSystem.IsWindows(),
            AllowUiAuditViewer = true
        }
    };

    private static AuthPolicy BuildAuthPolicy(
        string? oidcIssuerUrl,
        string? oidcClientId,
        bool allowApiKeys,
        int? apiKeyMaxTtlDays)
    {
        var hasOidc = !string.IsNullOrWhiteSpace(oidcIssuerUrl);
        return new AuthPolicy
        {
            Mode = hasOidc ? "oidc" : "local",
            AllowLocalPasswordFallback = !hasOidc,
            AllowApiKeys = allowApiKeys,
            ApiKeyMaxTtlDays = apiKeyMaxTtlDays,
            SessionMaxLifetimeMinutes = 480,
            IdleTimeoutMinutes = 60,
            Oidc = hasOidc
                ? new OidcPolicy
                {
                    ProviderName = "Corporate SSO",
                    IssuerUrl = oidcIssuerUrl!.Trim().TrimEnd('/'),
                    ClientId = string.IsNullOrWhiteSpace(oidcClientId) ? "tlbx-workstation" : oidcClientId.Trim()
                }
                : new OidcPolicy()
        };
    }

    private static string? TryExtractHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : null;
}
