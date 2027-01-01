using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Policy;

public enum FileAccessOperation
{
    Browse,
    Read,
    Write,
    Download,
    Upload
}

public readonly record struct PolicyDecision(bool Allowed, string PolicyKey, string Reason)
{
    public static PolicyDecision Allow { get; } = new(true, string.Empty, string.Empty);

    public static PolicyDecision Deny(string policyKey, string reason) => new(false, policyKey, reason);
}

/// <summary>
/// Central, zero-overhead-when-unmanaged policy evaluation service enforced across
/// startup/DI, HTTP/WebSocket middleware, MCP tools, service layers, and UI metadata.
/// </summary>
public sealed class EffectivePolicyService
{
    private static readonly string[] YoloFlagTokens =
    [
        "--yolo",
        "--dangerously-skip-permissions",
        "--approve-for-me",
        "--full-auto",
        "dangerously-skip-permissions",
        "approval_policy=never"
    ];

    public EnterprisePolicyLoadResult LoadResult { get; }
    public EnterprisePolicy Policy => LoadResult.Policy;
    public bool IsCorporateManaged => LoadResult.IsCorporateManaged;

    public EffectivePolicyService(EnterprisePolicyLoadResult loadResult)
    {
        LoadResult = loadResult ?? EnterprisePolicyLoadResult.Unrestricted;
    }

    public static EffectivePolicyService CreateUnrestricted() =>
        new(EnterprisePolicyLoadResult.Unrestricted);

    public static EffectivePolicyService CreateFromPolicy(
        EnterprisePolicy policy,
        string source = "test-policy",
        string? sourceDetail = null,
        bool signatureVerified = false)
    {
        EnterprisePolicyLoader.ValidatePolicy(policy, source);
        return new EffectivePolicyService(new EnterprisePolicyLoadResult(
            policy,
            IsCorporateManaged: policy.Enforced,
            Source: source,
            SourceDetail: sourceDetail,
            SignatureVerified: signatureVerified,
            LoadedAtUtc: DateTimeOffset.UtcNow));
    }

    public bool IsAirGapped =>
        IsCorporateManaged &&
        string.Equals(Policy.Network.EgressMode, "airgapped", StringComparison.OrdinalIgnoreCase);

    public bool IsOidcEnabled =>
        IsCorporateManaged &&
        string.Equals(Policy.Auth.Mode, "oidc", StringComparison.OrdinalIgnoreCase);

    public bool IsLinkEffectivelyEnabled =>
        !IsCorporateManaged || (Policy.Link.Enabled && !IsAirGapped);

    public bool IsUpdatesEffectivelyEnabled =>
        !IsCorporateManaged || (!IsAirGapped && !string.Equals(Policy.Updates.Mode, "disabled", StringComparison.OrdinalIgnoreCase));

    public PolicyDecision EvaluateRoute(string? path, string method)
    {
        if (!IsCorporateManaged || string.IsNullOrEmpty(path))
        {
            return PolicyDecision.Allow;
        }

        // Link & remote tunnels
        if (MatchesPrefix(path, "/api/connect") || MatchesPrefix(path, "/ws/connect"))
        {
            if (IsAirGapped)
            {
                return PolicyDecision.Deny("network.egressMode", "tlbx Link is disabled by air-gapped organization policy.");
            }
            if (!Policy.Link.Enabled)
            {
                return PolicyDecision.Deny("link.enabled", "tlbx Link is disabled by organization policy.");
            }
            if (!Policy.Link.AllowQrPairing && MatchesPrefix(path, "/api/connect/pair"))
            {
                return PolicyDecision.Deny("link.allowQrPairing", "QR device pairing is disabled by organization policy.");
            }
            return PolicyDecision.Allow;
        }

        // Desktop RDP / VNC
        if (MatchesPrefix(path, "/ws/desktop/rdp") || MatchesPrefix(path, "/api/desktop/rdp"))
        {
            return Policy.Desktop.RdpEnabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("desktop.rdpEnabled", "RDP sessions are disabled by organization policy.");
        }
        if (MatchesPrefix(path, "/ws/desktop/vnc") || MatchesPrefix(path, "/api/desktop/vnc"))
        {
            return Policy.Desktop.VncEnabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("desktop.vncEnabled", "VNC sessions are disabled by organization policy.");
        }

        // Session share links
        if (MatchesPrefix(path, "/api/share") || MatchesPrefix(path, "/ws/share") || path == "/shared" || MatchesPrefix(path, "/shared/"))
        {
            return Policy.Share.Enabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("share.enabled", "Session sharing is disabled by organization policy.");
        }

        // Computer use (screen capture + OS input synthesis + remote VNC/RDP)
        if (MatchesPrefix(path, "/api/computer-use") || MatchesPrefix(path, "/ws/computer-use")
            || MatchesPrefix(path, "/api/computer") || MatchesPrefix(path, "/ws/computer"))
        {
            if (!Policy.ComputerUse.Enabled)
            {
                return PolicyDecision.Deny("computerUse.enabled", "Computer Use is disabled by organization policy.");
            }
            if ((MatchesPrefix(path, "/ws/computer/rdp-proxy") || MatchesPrefix(path, "/ws/computer/rdp-bridge"))
                && !Policy.Desktop.RdpEnabled)
            {
                return PolicyDecision.Deny("desktop.rdpEnabled", "RDP sessions are disabled by organization policy.");
            }
            return PolicyDecision.Allow;
        }

        // Elevated / sudo execution
        if (MatchesPrefix(path, "/api/elevated"))
        {
            return Policy.Elevated.Enabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("elevated.enabled", "Elevated command execution is disabled by organization policy.");
        }

        // Secret vault
        if (MatchesPrefix(path, "/api/vault") || MatchesPrefix(path, "/api/secrets"))
        {
            return Policy.Vault.Enabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("vault.enabled", "Secret Vault is disabled by organization policy.");
        }

        // UI Mods
        if (MatchesPrefix(path, "/api/mods") || MatchesPrefix(path, "/mods/"))
        {
            if (!Policy.Mods.Enabled)
            {
                return PolicyDecision.Deny("mods.enabled", "UI Mods are disabled by organization policy.");
            }
            if (!Policy.Mods.AllowRemoteAssetFetch && MatchesPrefix(path, "/api/mods/fetch-asset"))
            {
                return PolicyDecision.Deny("mods.allowRemoteAssetFetch", "Fetching remote mod assets is disabled by organization policy.");
            }
            return PolicyDecision.Allow;
        }

        // Cloud device endpoints (subscription CLI cloud sessions)
        if (MatchesPrefix(path, "/api/cloud"))
        {
            if (IsAirGapped)
            {
                return PolicyDecision.Deny("network.egressMode", "Cloud devices are disabled by air-gapped organization policy.");
            }
            return PolicyDecision.Allow;
        }

        // Voice / AI provider endpoints
        if (MatchesPrefix(path, "/api/voice") || MatchesPrefix(path, "/ws/voice"))
        {
            if (IsAirGapped)
            {
                return PolicyDecision.Deny("network.egressMode", "Voice and cloud AI endpoints are disabled by air-gapped organization policy.");
            }
            if (!Policy.Ai.VoiceEnabled && (MatchesPrefix(path, "/api/voice/session") || MatchesPrefix(path, "/ws/voice")))
            {
                return PolicyDecision.Deny("ai.voiceEnabled", "Voice assistant is disabled by organization policy.");
            }
            if (!Policy.Ai.AllowPersonalApiKeys &&
                MatchesPrefix(path, "/api/voice/providers") &&
                (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method)))
            {
                return PolicyDecision.Deny("ai.allowPersonalApiKeys", "Configuring personal AI API keys is disabled by organization policy.");
            }
            return PolicyDecision.Allow;
        }

        // Mobile device lab (Android/iOS streaming)
        if (MatchesPrefix(path, "/api/android") || MatchesPrefix(path, "/api/ios") || MatchesPrefix(path, "/api/mobile") || MatchesPrefix(path, "/ws/device"))
        {
            return Policy.MobileLab.Enabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("mobileLab.enabled", "Mobile Device Lab is disabled by organization policy.");
        }

        // Updates & harness updaters
        if (MatchesPrefix(path, "/api/update") || MatchesPrefix(path, "/api/updates"))
        {
            if (!IsUpdatesEffectivelyEnabled && (HttpMethods.IsPost(method) || MatchesPrefix(path, "/api/update/check") || MatchesPrefix(path, "/api/update/apply")))
            {
                return PolicyDecision.Deny("updates.mode", "Self-updates are disabled by organization policy.");
            }
            return PolicyDecision.Allow;
        }
        if (MatchesPrefix(path, "/api/system-health/update") && !Policy.Updates.AllowHarnessAutoUpdate)
        {
            return PolicyDecision.Deny("updates.allowHarnessAutoUpdate", "Automatic CLI/harness updates are disabled by organization policy.");
        }

        // Firewall mutation
        if (MatchesPrefix(path, "/api/security/firewall") && !HttpMethods.IsGet(method) && !Policy.Network.AllowFirewallMutation)
        {
            return PolicyDecision.Deny("network.allowFirewallMutation", "Modifying firewall rules is disabled by organization policy.");
        }

        // API keys
        if (MatchesPrefix(path, "/api/security/api-keys") && !Policy.Auth.AllowApiKeys && !HttpMethods.IsGet(method))
        {
            return PolicyDecision.Deny("auth.allowApiKeys", "Creating or managing API keys is disabled by organization policy.");
        }

        // Bench & Action Graphs
        if (MatchesPrefix(path, "/api/bench") && !Policy.Agents.AllowBench)
        {
            return PolicyDecision.Deny("agents.allowBench", "Bench workflows are disabled by organization policy.");
        }
        if (MatchesPrefix(path, "/api/action-graphs") && !Policy.Agents.AllowActionGraphs)
        {
            return PolicyDecision.Deny("agents.allowActionGraphs", "Action Graphs are disabled by organization policy.");
        }

        // MCP endpoint
        if (MatchesPrefix(path, "/api/mcp") || path == "/mcp")
        {
            return Policy.Mcp.Enabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("mcp.enabled", "MCP server access is disabled by organization policy.");
        }

        // Web preview
        if (MatchesPrefix(path, "/webpreview") || MatchesPrefix(path, "/api/webpreview") || MatchesPrefix(path, "/api/browser"))
        {
            return Policy.WebPreview.Enabled
                ? PolicyDecision.Allow
                : PolicyDecision.Deny("webPreview.enabled", "Web Preview is disabled by organization policy.");
        }

        // File browser
        if (MatchesPrefix(path, "/api/files"))
        {
            if (!Policy.Files.BrowserEnabled)
            {
                return PolicyDecision.Deny("files.browserEnabled", "File browser is disabled by organization policy.");
            }
            if (!Policy.Files.AllowDownload && MatchesPrefix(path, "/api/files/download"))
            {
                return PolicyDecision.Deny("files.allowDownload", "File downloads are disabled by organization policy.");
            }
            if (!Policy.Files.AllowUpload && MatchesPrefix(path, "/api/files/upload"))
            {
                return PolicyDecision.Deny("files.allowUpload", "File uploads are disabled by organization policy.");
            }
            return PolicyDecision.Allow;
        }

        // Clipboard server write
        if (MatchesPrefix(path, "/api/clipboard") && !HttpMethods.IsGet(method) && !Policy.Clipboard.AllowServerWrite)
        {
            return PolicyDecision.Deny("clipboard.allowServerWrite", "Writing to host clipboard is disabled by organization policy.");
        }

        // Audit viewer endpoint
        if (MatchesPrefix(path, "/api/audit") && (!Policy.Audit.Enabled || !Policy.Audit.AllowUiAuditViewer))
        {
            return PolicyDecision.Deny("audit.allowUiAuditViewer", "Audit log viewer is disabled by organization policy.");
        }

        return PolicyDecision.Allow;
    }

    public PolicyDecision EvaluateMcpTool(string? toolName)
    {
        if (!IsCorporateManaged || string.IsNullOrWhiteSpace(toolName))
        {
            return PolicyDecision.Allow;
        }

        if (!Policy.Mcp.Enabled)
        {
            return PolicyDecision.Deny("mcp.enabled", "MCP server is disabled by organization policy.");
        }

        var normalized = toolName.Trim();

        // Cross-domain capability enforcement on MCP tools
        if (!Policy.ComputerUse.Enabled && normalized.StartsWith("computer_use", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyDecision.Deny("computerUse.enabled", $"MCP tool '{normalized}' is blocked because Computer Use is disabled by policy.");
        }

        if (!Policy.Elevated.Enabled && normalized.StartsWith("elevated", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyDecision.Deny("elevated.enabled", $"MCP tool '{normalized}' is blocked because elevated execution is disabled by policy.");
        }

        if (!Policy.WebPreview.Enabled && normalized.StartsWith("browser_", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyDecision.Deny("webPreview.enabled", $"MCP tool '{normalized}' is blocked because Web Preview is disabled by policy.");
        }

        if (!Policy.MobileLab.Enabled &&
            (normalized.StartsWith("mobile_", StringComparison.OrdinalIgnoreCase) ||
             normalized.StartsWith("android_", StringComparison.OrdinalIgnoreCase) ||
             normalized.StartsWith("ios_", StringComparison.OrdinalIgnoreCase)))
        {
            return PolicyDecision.Deny("mobileLab.enabled", $"MCP tool '{normalized}' is blocked because Mobile Device Lab is disabled by policy.");
        }

        if (!Policy.Vault.Enabled && normalized.StartsWith("vault_", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyDecision.Deny("vault.enabled", $"MCP tool '{normalized}' is blocked because Secret Vault is disabled by policy.");
        }

        if (!IsLinkEffectivelyEnabled &&
            (normalized.StartsWith("connect_", StringComparison.OrdinalIgnoreCase) ||
             normalized.StartsWith("peer_", StringComparison.OrdinalIgnoreCase)))
        {
            return PolicyDecision.Deny("link.enabled", $"MCP tool '{normalized}' is blocked because tlbx Link is disabled by policy.");
        }

        if (!Policy.Mcp.AllowWorkflowScripts &&
            string.Equals(normalized, "workflow_run", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyDecision.Deny("mcp.allowWorkflowScripts", "MCP tool 'workflow_run' is disabled by organization policy.");
        }

        if (!Policy.Mcp.AllowCrossSessionControl &&
            (normalized.StartsWith("agent_", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalized, "session_create", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalized, "terminal_send_text", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalized, "terminal_prompt", StringComparison.OrdinalIgnoreCase)))
        {
            return PolicyDecision.Deny("mcp.allowCrossSessionControl", $"Cross-session MCP tool '{normalized}' is disabled by organization policy.");
        }

        foreach (var pattern in Policy.Mcp.DisabledTools)
        {
            if (MatchesWildcard(normalized, pattern))
            {
                return PolicyDecision.Deny("mcp.disabledTools", $"MCP tool '{normalized}' is blocked by organization policy pattern '{pattern}'.");
            }
        }

        if (Policy.Mcp.AllowedTools.Count > 0 &&
            !Policy.Mcp.AllowedTools.Any(pattern => MatchesWildcard(normalized, pattern)))
        {
            return PolicyDecision.Deny("mcp.allowedTools", $"MCP tool '{normalized}' is not on the organization's MCP tool allowlist.");
        }

        return PolicyDecision.Allow;
    }

    public PolicyDecision EvaluateLinkServerUrl(string? serverUrl)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (IsAirGapped)
        {
            return PolicyDecision.Deny("network.egressMode", "Outbound tlbx Link connections are blocked in air-gapped mode.");
        }

        if (!Policy.Link.Enabled)
        {
            return PolicyDecision.Deny("link.enabled", "tlbx Link is disabled by organization policy.");
        }

        if (Policy.Link.AllowedServerUrls.Count == 0)
        {
            return PolicyDecision.Allow;
        }

        if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var candidate))
        {
            return PolicyDecision.Deny("link.allowedServerUrls", "Invalid tlbx Link server URL.");
        }

        var normalizedCandidate = NormalizeOrigin(candidate);
        foreach (var allowed in Policy.Link.AllowedServerUrls)
        {
            if (Uri.TryCreate(allowed.Trim(), UriKind.Absolute, out var allowedUri) &&
                string.Equals(normalizedCandidate, NormalizeOrigin(allowedUri), StringComparison.OrdinalIgnoreCase))
            {
                return PolicyDecision.Allow;
            }
        }

        return PolicyDecision.Deny(
            "link.allowedServerUrls",
            $"Link server '{normalizedCandidate}' is not permitted by organization policy.");
    }

    public PolicyDecision EvaluateLinkScope(string? scopeId)
    {
        if (!IsCorporateManaged || Policy.Link.AllowedScopeIds.Count == 0)
        {
            return PolicyDecision.Allow;
        }

        if (string.IsNullOrWhiteSpace(scopeId))
        {
            return PolicyDecision.Deny("link.allowedScopeIds", "A policy-approved Link scope ID is required.");
        }

        return Policy.Link.AllowedScopeIds.Any(s => string.Equals(s.Trim(), scopeId.Trim(), StringComparison.OrdinalIgnoreCase))
            ? PolicyDecision.Allow
            : PolicyDecision.Deny("link.allowedScopeIds", $"Link scope '{scopeId}' is not permitted by organization policy.");
    }

    public PolicyDecision EvaluateWebPreviewTarget(Uri? targetUri)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (!Policy.WebPreview.Enabled)
        {
            return PolicyDecision.Deny("webPreview.enabled", "Web Preview is disabled by organization policy.");
        }

        if (targetUri is null || !targetUri.IsAbsoluteUri)
        {
            return PolicyDecision.Deny("webPreview.loopbackOnly", "Invalid Web Preview target URL.");
        }

        if (Policy.WebPreview.AllowedTargetPorts.Count > 0 &&
            !Policy.WebPreview.AllowedTargetPorts.Contains(targetUri.Port))
        {
            return PolicyDecision.Deny(
                "webPreview.allowedTargetPorts",
                string.Create(CultureInfo.InvariantCulture, $"Web Preview target port {targetUri.Port} is not permitted by organization policy."));
        }

        if (Policy.WebPreview.LoopbackOnly && !IsLoopbackHost(targetUri.Host))
        {
            return PolicyDecision.Deny(
                "webPreview.loopbackOnly",
                $"Web Preview target host '{targetUri.Host}' is blocked: organization policy restricts previews to loopback targets only.");
        }

        return PolicyDecision.Allow;
    }

    public PolicyDecision EvaluateFilePath(string? path, FileAccessOperation operation)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (!Policy.Files.BrowserEnabled)
        {
            return PolicyDecision.Deny("files.browserEnabled", "File browser is disabled by organization policy.");
        }

        if (operation == FileAccessOperation.Download && !Policy.Files.AllowDownload)
        {
            return PolicyDecision.Deny("files.allowDownload", "File downloads are disabled by organization policy.");
        }

        if (operation == FileAccessOperation.Upload && !Policy.Files.AllowUpload)
        {
            return PolicyDecision.Deny("files.allowUpload", "File uploads are disabled by organization policy.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return PolicyDecision.Allow;
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(path);
        }
        catch
        {
            return PolicyDecision.Deny("files.allowedRoots", "Invalid file path.");
        }

        if (Policy.Files.AllowedRoots.Count > 0)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var insideAllowedRoot = Policy.Files.AllowedRoots.Any(root =>
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    return false;
                }
                var canonicalRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return canonical.Equals(canonicalRoot, comparison) ||
                       canonical.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, comparison);
            });

            if (!insideAllowedRoot)
            {
                return PolicyDecision.Deny("files.allowedRoots", "Access outside policy-approved directories is blocked.");
            }
        }

        var fileName = Path.GetFileName(canonical);
        var normalizedSlashes = canonical.Replace('\\', '/');
        foreach (var glob in Policy.Files.BlockedPathGlobs)
        {
            if (string.IsNullOrWhiteSpace(glob))
            {
                continue;
            }
            if (MatchesWildcard(fileName, glob) || MatchesWildcard(normalizedSlashes, glob))
            {
                return PolicyDecision.Deny(
                    "files.blockedPathGlobs",
                    $"Access to '{fileName}' is blocked by organization DLP policy ('{glob}').");
            }
        }

        return PolicyDecision.Allow;
    }

    public PolicyDecision EvaluateWorkingDirectory(string? cwd)
    {
        if (!IsCorporateManaged || Policy.Agents.AllowedWorkingDirectories.Count == 0 || string.IsNullOrWhiteSpace(cwd))
        {
            return PolicyDecision.Allow;
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(cwd);
        }
        catch
        {
            return PolicyDecision.Deny("agents.allowedWorkingDirectories", "Invalid working directory.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var allowed = Policy.Agents.AllowedWorkingDirectories.Any(root =>
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return false;
            }
            var canonicalRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return canonical.Equals(canonicalRoot, comparison) ||
                   canonical.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, comparison);
        });

        return allowed
            ? PolicyDecision.Allow
            : PolicyDecision.Deny("agents.allowedWorkingDirectories", "Session working directory is outside policy-approved roots.");
    }

    public PolicyDecision EvaluateAgentLaunch(string? profileName, string? commandLine)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (!Policy.Agents.Enabled)
        {
            return PolicyDecision.Deny("agents.enabled", "AI agent launches are disabled by organization policy.");
        }

        if (Policy.Agents.AllowedProfiles.Count > 0 && !string.IsNullOrWhiteSpace(profileName))
        {
            var permitted = Policy.Agents.AllowedProfiles.Any(p =>
                string.Equals(p.Trim(), profileName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!permitted)
            {
                return PolicyDecision.Deny("agents.allowedProfiles", $"Agent profile '{profileName}' is not permitted by organization policy.");
            }
        }

        if (!Policy.Agents.AllowYoloMode && ContainsYoloFlag(commandLine))
        {
            return PolicyDecision.Deny("agents.allowYoloMode", "Unattended / YOLO agent execution flags are blocked by organization policy.");
        }

        return PolicyDecision.Allow;
    }

    public static bool ContainsYoloFlag(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        return YoloFlagTokens.Any(token =>
            commandLine.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    public PolicyDecision EvaluateAiProvider(string? providerName, bool isPersonalKeyMutation = false)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (IsAirGapped)
        {
            return PolicyDecision.Deny("network.egressMode", "Cloud AI providers are disabled in air-gapped mode.");
        }

        if (isPersonalKeyMutation && !Policy.Ai.AllowPersonalApiKeys)
        {
            return PolicyDecision.Deny("ai.allowPersonalApiKeys", "Storing personal AI API keys is disabled by organization policy.");
        }

        if (Policy.Ai.AllowedProviders.Count > 0 && !string.IsNullOrWhiteSpace(providerName))
        {
            var permitted = Policy.Ai.AllowedProviders.Any(p =>
                string.Equals(p.Trim(), providerName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!permitted)
            {
                return PolicyDecision.Deny("ai.allowedProviders", $"AI provider '{providerName}' is not approved by organization policy.");
            }
        }

        return PolicyDecision.Allow;
    }

    public string? GetForcedAiEndpoint(string? providerName)
    {
        if (!IsCorporateManaged || string.IsNullOrWhiteSpace(providerName))
        {
            return null;
        }

        return Policy.Ai.ForcedEndpoints.TryGetValue(providerName.Trim(), out var endpoint) && !string.IsNullOrWhiteSpace(endpoint)
            ? endpoint.Trim().TrimEnd('/')
            : null;
    }

    public PolicyDecision EvaluateUpdateChannel(string? channel)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (!IsUpdatesEffectivelyEnabled)
        {
            return PolicyDecision.Deny("updates.mode", "Updates are disabled by organization policy.");
        }

        var normalized = string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();
        if (Policy.Updates.AllowedChannels.Count > 0 &&
            !Policy.Updates.AllowedChannels.Any(c => string.Equals(c.Trim(), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return PolicyDecision.Deny("updates.allowedChannels", $"Update channel '{normalized}' is blocked by organization policy.");
        }

        return PolicyDecision.Allow;
    }

    public PolicyDecision EvaluateEgressHost(string? host)
    {
        if (!IsCorporateManaged || string.IsNullOrWhiteSpace(host))
        {
            return PolicyDecision.Allow;
        }

        if (IsLoopbackHost(host))
        {
            return PolicyDecision.Allow;
        }

        if (IsAirGapped)
        {
            return PolicyDecision.Deny("network.egressMode", $"Outbound network access to '{host}' is blocked by air-gapped policy.");
        }

        if (string.Equals(Policy.Network.EgressMode, "allowlist", StringComparison.OrdinalIgnoreCase))
        {
            var matched = Policy.Network.AllowedEgressHosts.Any(pattern => MatchesHostPattern(host, pattern));
            if (!matched)
            {
                return PolicyDecision.Deny("network.allowedEgressHosts", $"Outbound network host '{host}' is not on the organization egress allowlist.");
            }
        }

        return PolicyDecision.Allow;
    }

    public PolicyDecision ValidateSettingsMutation(MidTermSettings current, MidTermSettingsPublic incoming)
    {
        if (!IsCorporateManaged)
        {
            return PolicyDecision.Allow;
        }

        if (incoming.DevMode && !current.DevMode && !IsChannelAllowed("dev"))
        {
            return PolicyDecision.Deny("updates.allowedChannels", "Dev update channel is disabled by organization policy.");
        }

        if (!string.IsNullOrWhiteSpace(incoming.UpdateChannel) &&
            !string.Equals(incoming.UpdateChannel, current.UpdateChannel, StringComparison.OrdinalIgnoreCase))
        {
            var channelDecision = EvaluateUpdateChannel(incoming.UpdateChannel);
            if (!channelDecision.Allowed)
            {
                return channelDecision;
            }
        }

        if (!Policy.Agents.AllowYoloMode && incoming.CodexYoloDefault && !current.CodexYoloDefault)
        {
            return PolicyDecision.Deny("agents.allowYoloMode", "Codex YOLO / unattended mode is disabled by organization policy.");
        }

        if (!Policy.Ai.AllowPromptSuggestions && incoming.AcpPromptSuggestionsViaAir && !current.AcpPromptSuggestionsViaAir)
        {
            return PolicyDecision.Deny("ai.allowPromptSuggestions", "AI prompt suggestions via AIR are disabled by organization policy.");
        }

        if (!Policy.Agents.AllowBench && incoming.EnableBench && !current.EnableBench)
        {
            return PolicyDecision.Deny("agents.allowBench", "Bench is disabled by organization policy.");
        }

        if (!Policy.Agents.AllowActionGraphs && incoming.ActionGraphsEnabled && !current.ActionGraphsEnabled)
        {
            return PolicyDecision.Deny("agents.allowActionGraphs", "Action Graphs are disabled by organization policy.");
        }

        if (!Policy.ComputerUse.Enabled && incoming.ComputerUseEnabled && !current.ComputerUseEnabled)
        {
            return PolicyDecision.Deny("computerUse.enabled", "Computer Use is disabled by organization policy.");
        }

        if (!Policy.Elevated.Enabled && incoming.AllowElevatedExecution && !current.AllowElevatedExecution)
        {
            return PolicyDecision.Deny("elevated.enabled", "Elevated command execution is disabled by organization policy.");
        }

        if (!string.IsNullOrWhiteSpace(incoming.DefaultWorkingDirectory) &&
            !string.Equals(incoming.DefaultWorkingDirectory, current.DefaultWorkingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            var cwdDecision = EvaluateWorkingDirectory(incoming.DefaultWorkingDirectory);
            if (!cwdDecision.Allowed)
            {
                return cwdDecision;
            }
        }

        if (!string.IsNullOrWhiteSpace(incoming.DefaultAgentStartDir) &&
            !string.Equals(incoming.DefaultAgentStartDir, current.DefaultAgentStartDir, StringComparison.OrdinalIgnoreCase))
        {
            var agentCwdDecision = EvaluateWorkingDirectory(incoming.DefaultAgentStartDir);
            if (!agentCwdDecision.Allowed)
            {
                return agentCwdDecision;
            }
        }

        return PolicyDecision.Allow;
    }

    public MidTermSettingsPublic ApplyPolicyClamps(MidTermSettingsPublic settings)
    {
        if (!IsCorporateManaged)
        {
            return settings;
        }

        if (!IsChannelAllowed("dev"))
        {
            settings.DevMode = false;
            if (string.Equals(settings.UpdateChannel, "dev", StringComparison.OrdinalIgnoreCase))
            {
                settings.UpdateChannel = "stable";
            }
        }

        if (!IsUpdatesEffectivelyEnabled)
        {
            settings.ShowUpdateNotification = false;
        }

        if (!Policy.Agents.AllowYoloMode)
        {
            settings.CodexYoloDefault = false;
        }

        if (!Policy.Ai.AllowPromptSuggestions)
        {
            settings.AcpPromptSuggestionsViaAir = false;
        }

        if (!Policy.Agents.AllowBench)
        {
            settings.EnableBench = false;
        }

        if (!Policy.Agents.AllowActionGraphs)
        {
            settings.ActionGraphsEnabled = false;
        }

        if (!Policy.ComputerUse.Enabled)
        {
            settings.ComputerUseEnabled = false;
        }

        if (!Policy.Elevated.Enabled)
        {
            settings.AllowElevatedExecution = false;
        }

        return settings;
    }

    public List<string> GetDisabledCapabilities()
    {
        if (!IsCorporateManaged)
        {
            return [];
        }

        var disabled = new List<string>();
        if (IsAirGapped) disabled.Add("network.airgapped");
        if (!IsLinkEffectivelyEnabled) disabled.Add("link");
        if (!Policy.Link.AllowPeerMcpDispatch) disabled.Add("link.peerMcpDispatch");
        if (!Policy.Link.AllowQrPairing) disabled.Add("link.qrPairing");
        if (!Policy.Desktop.RdpEnabled) disabled.Add("desktop.rdp");
        if (!Policy.Desktop.VncEnabled) disabled.Add("desktop.vnc");
        if (!Policy.Share.Enabled) disabled.Add("share");
        if (!Policy.ComputerUse.Enabled) disabled.Add("computerUse");
        if (!Policy.Elevated.Enabled) disabled.Add("elevated");
        if (!Policy.Elevated.AllowStoredSudoPassword) disabled.Add("elevated.storedSudo");
        if (!Policy.MobileLab.Enabled) disabled.Add("mobileLab");
        if (!Policy.Vault.Enabled) disabled.Add("vault");
        if (!Policy.Mods.Enabled) disabled.Add("mods");
        if (!Policy.Mods.AllowScriptMods) disabled.Add("mods.scripts");
        if (!Policy.Mods.AllowRemoteAssetFetch) disabled.Add("mods.remoteAssets");
        if (!Policy.Ai.VoiceEnabled || IsAirGapped) disabled.Add("ai.voice");
        if (!Policy.Ai.AllowPersonalApiKeys || IsAirGapped) disabled.Add("ai.personalKeys");
        if (!Policy.Ai.AllowPromptSuggestions) disabled.Add("ai.promptSuggestions");
        if (!Policy.Agents.Enabled) disabled.Add("agents");
        if (!Policy.Agents.AllowYoloMode) disabled.Add("agents.yolo");
        if (!Policy.Agents.AllowAutomationSchedules) disabled.Add("agents.automation");
        if (!Policy.Agents.AllowBench) disabled.Add("agents.bench");
        if (!Policy.Agents.AllowActionGraphs) disabled.Add("agents.actionGraphs");
        if (!Policy.Mcp.Enabled) disabled.Add("mcp");
        if (!Policy.Files.BrowserEnabled) disabled.Add("files.browser");
        if (!Policy.Files.AllowDownload) disabled.Add("files.download");
        if (!Policy.Files.AllowUpload) disabled.Add("files.upload");
        if (!Policy.WebPreview.Enabled) disabled.Add("webPreview");
        if (Policy.WebPreview.LoopbackOnly) disabled.Add("webPreview.nonLoopback");
        if (!IsUpdatesEffectivelyEnabled) disabled.Add("updates");
        if (!Policy.Updates.AllowHarnessAutoUpdate) disabled.Add("updates.harness");
        if (!Policy.Network.AllowFirewallMutation) disabled.Add("network.firewallMutation");
        if (!Policy.Auth.AllowApiKeys) disabled.Add("auth.apiKeys");
        return disabled;
    }

    public Dictionary<string, string> BuildLockedSettingsMap()
    {
        var locked = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!IsCorporateManaged)
        {
            return locked;
        }

        if (!IsLinkEffectivelyEnabled)
        {
            locked["connectEnabled"] = "Disabled by organization policy";
            locked["connectServerUrl"] = "Disabled by organization policy";
        }
        else if (Policy.Link.AllowedServerUrls.Count > 0)
        {
            locked["connectServerUrl"] = "Restricted to organization-approved Link servers";
        }

        if (!Policy.Link.AllowPeerMcpDispatch)
        {
            locked["connectPeerMcpDispatchMode"] = "Disabled by organization policy";
        }

        if (!Policy.Desktop.RdpEnabled)
        {
            locked["rdpSettings"] = "RDP is disabled by organization policy";
        }

        if (!Policy.Ai.VoiceEnabled || IsAirGapped)
        {
            locked["voiceAssistant"] = "Voice assistant is disabled by organization policy";
        }

        if (!Policy.Ai.AllowPersonalApiKeys || IsAirGapped)
        {
            locked["aiProviderKeys"] = "Personal AI API keys are disabled by organization policy";
        }

        if (!Policy.Ai.AllowPromptSuggestions)
        {
            locked["acpPromptSuggestionsViaAir"] = "AI prompt suggestions are disabled by organization policy";
        }

        if (!Policy.Mods.Enabled)
        {
            locked["mods"] = "UI Mods are disabled by organization policy";
        }

        if (!Policy.Vault.Enabled)
        {
            locked["vault"] = "Secret Vault is disabled by organization policy";
        }

        if (!IsUpdatesEffectivelyEnabled)
        {
            locked["updates"] = "Self-updates are disabled by organization policy";
            locked["showUpdateNotification"] = "Self-updates are disabled by organization policy";
        }

        if (!IsChannelAllowed("dev"))
        {
            locked["devMode"] = "Dev update channel is disabled by organization policy";
            locked["updateChannel"] = "Dev update channel is disabled by organization policy";
        }

        if (!Policy.Network.AllowFirewallMutation)
        {
            locked["firewall"] = "Firewall changes are disabled by organization policy";
        }

        if (!Policy.Auth.AllowApiKeys)
        {
            locked["apiKeys"] = "API keys are disabled by organization policy";
        }

        if (!Policy.Agents.AllowYoloMode)
        {
            locked["codexYoloDefault"] = "Unattended YOLO mode is disabled by organization policy";
        }

        if (!Policy.Agents.AllowBench)
        {
            locked["enableBench"] = "Bench is disabled by organization policy";
        }

        if (!Policy.Agents.AllowActionGraphs)
        {
            locked["actionGraphsEnabled"] = "Action Graphs are disabled by organization policy";
        }

        if (!Policy.Share.Enabled)
        {
            locked["share"] = "Session sharing is disabled by organization policy";
        }

        if (!Policy.ComputerUse.Enabled)
        {
            locked["computerUseEnabled"] = "Computer Use is disabled by organization policy";
        }

        if (!Policy.Elevated.Enabled)
        {
            locked["allowElevatedExecution"] = "Elevated execution is disabled by organization policy";
        }

        return locked;
    }

    public EnterprisePolicyPublic ToPublicDto(bool includeEffectivePolicy = false)
    {
        if (!IsCorporateManaged)
        {
            return new EnterprisePolicyPublic
            {
                IsCorporateManaged = false,
                Source = "none",
                EgressMode = "unrestricted",
                AllowLocalPasswordFallback = true
            };
        }

        return new EnterprisePolicyPublic
        {
            IsCorporateManaged = true,
            OrganizationName = Policy.OrganizationName ?? "Organization",
            ProfileName = Policy.ProfileName,
            PolicyVersion = Policy.PolicyVersion,
            Source = LoadResult.Source,
            SourceDetail = LoadResult.SourceDetail,
            SignatureVerified = LoadResult.SignatureVerified,
            EgressMode = Policy.Network.EgressMode,
            OidcEnabled = IsOidcEnabled,
            OidcProviderName = IsOidcEnabled ? (Policy.Auth.Oidc.ProviderName ?? Policy.OrganizationName ?? "SSO") : null,
            AllowLocalPasswordFallback = Policy.Auth.AllowLocalPasswordFallback,
            AuditEnabled = Policy.Audit.Enabled,
            AuditViewerEnabled = Policy.Audit.Enabled && Policy.Audit.AllowUiAuditViewer,
            DisabledCapabilities = GetDisabledCapabilities(),
            LockedSettings = BuildLockedSettingsMap(),
            EffectivePolicy = includeEffectivePolicy ? Policy : null
        };
    }

    public PolicyStatusCliOutput ToCliStatusOutput() => new()
    {
        IsCorporateManaged = IsCorporateManaged,
        Source = LoadResult.Source,
        SourceDetail = LoadResult.SourceDetail,
        OrganizationName = Policy.OrganizationName,
        ProfileName = Policy.ProfileName,
        PolicyVersion = Policy.PolicyVersion,
        SignatureVerified = LoadResult.SignatureVerified,
        EgressMode = Policy.Network.EgressMode,
        AuditEnabled = Policy.Audit.Enabled,
        DisabledCapabilities = GetDisabledCapabilities(),
        LockedSettingCount = BuildLockedSettingsMap().Count
    };

    public PolicyDeniedResponse CreateDeniedPayload(PolicyDecision decision) => new()
    {
        ErrorCode = "TLBX_POLICY_DENIED",
        PolicyKey = decision.PolicyKey,
        Message = decision.Reason,
        OrganizationName = Policy.OrganizationName
    };

    private bool IsChannelAllowed(string channel) =>
        Policy.Updates.AllowedChannels.Count == 0 ||
        Policy.Updates.AllowedChannels.Any(c => string.Equals(c.Trim(), channel, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesPrefix(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(prefix.EndsWith("/", StringComparison.Ordinal) ? prefix : prefix + "/", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeOrigin(Uri uri) =>
        string.Create(CultureInfo.InvariantCulture, $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}");

    internal static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim().Trim('[', ']');
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out var ip) && IPAddress.IsLoopback(ip);
    }

    internal static bool MatchesHostPattern(string host, string pattern)
    {
        var normalizedHost = host.Trim().ToLowerInvariant();
        var normalizedPattern = pattern.Trim().ToLowerInvariant();
        if (normalizedPattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = normalizedPattern[1..]; // ".corp.internal"
            return normalizedHost.EndsWith(suffix, StringComparison.Ordinal);
        }
        return string.Equals(normalizedHost, normalizedPattern, StringComparison.Ordinal);
    }

    internal static bool MatchesWildcard(string input, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        var escaped = Regex.Escape(pattern)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace(@"\?", ".", StringComparison.Ordinal);

        var regexPattern = pattern.Contains('/', StringComparison.Ordinal) || pattern.Contains("**", StringComparison.Ordinal)
            ? $"^{escaped}$"
            : $"^{escaped}$";

        return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
