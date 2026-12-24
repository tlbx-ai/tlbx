using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Services.Voice;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Policy;

public sealed class EnterprisePolicyEnforcementTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tlbx-enforce-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AirGappedProfile_BlocksAllRemoteCloudAndHighRiskRoutes()
    {
        var policy = EffectivePolicyService.CreateFromPolicy(EnterprisePolicyProfiles.CreateAirGapped("Acme Airgap"));

        Assert.True(policy.IsCorporateManaged);
        Assert.True(policy.IsAirGapped);
        Assert.False(policy.IsLinkEffectivelyEnabled);
        Assert.False(policy.IsUpdatesEffectivelyEnabled);

        Assert.False(policy.EvaluateRoute("/api/connect/status", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/ws/desktop/rdp", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/ws/desktop/vnc", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/api/share/create", "POST").Allowed);
        Assert.False(policy.EvaluateRoute("/api/computer-use/click", "POST").Allowed);
        Assert.False(policy.EvaluateRoute("/api/elevated/exec", "POST").Allowed);
        Assert.False(policy.EvaluateRoute("/api/vault/items", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/api/mods/list", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/api/voice/providers", "POST").Allowed);
        Assert.False(policy.EvaluateRoute("/api/update/check", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/api/security/firewall", "POST").Allowed);
        Assert.False(policy.EvaluateRoute("/api/security/api-keys", "POST").Allowed);
        Assert.False(policy.EvaluateRoute("/api/files/download", "GET").Allowed);
        Assert.False(policy.EvaluateRoute("/api/files/upload", "POST").Allowed);

        // Local safe endpoints stay allowed
        Assert.True(policy.EvaluateRoute("/api/bootstrap", "GET").Allowed);
        Assert.True(policy.EvaluateRoute("/api/policy", "GET").Allowed);
        Assert.True(policy.EvaluateRoute("/api/audit/recent", "GET").Allowed);
    }

    [Fact]
    public void SelfHostedLinkProfile_PinsLinkServerUrlAndBlocksPublicLnkTlbxAi()
    {
        var policy = EffectivePolicyService.CreateFromPolicy(
            EnterprisePolicyProfiles.CreateSelfHostedLink("Acme Corp", "https://lnk.corp.internal"));

        Assert.True(policy.IsLinkEffectivelyEnabled);
        Assert.True(policy.EvaluateLinkServerUrl("https://lnk.corp.internal").Allowed);
        Assert.False(policy.EvaluateLinkServerUrl("https://lnk.tlbx.ai").Allowed);
        Assert.False(policy.EvaluateLinkServerUrl("https://evil.example.com").Allowed);
        Assert.False(policy.EvaluateRoute("/api/connect/pair/start", "POST").Allowed);
        Assert.False(policy.Policy.Link.AllowPeerMcpDispatch);
    }

    [Fact]
    public void McpPolicy_StripsAndDeniesCrossDomainAndPatternBlockedTools()
    {
        var policy = EffectivePolicyService.CreateFromPolicy(EnterprisePolicyProfiles.CreateAirGapped("Acme"));

        Assert.True(policy.EvaluateMcpTool("context_get").Allowed);
        Assert.True(policy.EvaluateMcpTool("sessions_list").Allowed);

        Assert.False(policy.EvaluateMcpTool("computer_use_screenshot").Allowed);
        Assert.False(policy.EvaluateMcpTool("elevated_exec").Allowed);
        Assert.False(policy.EvaluateMcpTool("vault_get_secret").Allowed);
        Assert.False(policy.EvaluateMcpTool("workflow_run").Allowed);
        Assert.False(policy.EvaluateMcpTool("terminal_send_text").Allowed);
        Assert.False(policy.EvaluateMcpTool("session_create").Allowed);
    }

    [Fact]
    public void WebPreviewLoopbackOnly_BlocksCloudMetadataAndRfc1918Ssrf()
    {
        var policy = EffectivePolicyService.CreateFromPolicy(new EnterprisePolicy
        {
            Enforced = true,
            WebPreview = new WebPreviewPolicy
            {
                Enabled = true,
                LoopbackOnly = true,
                AllowedTargetPorts = [3000, 5173, 8080]
            }
        });

        Assert.True(policy.EvaluateWebPreviewTarget(new Uri("http://127.0.0.1:3000/app")).Allowed);
        Assert.True(policy.EvaluateWebPreviewTarget(new Uri("http://localhost:5173/")).Allowed);
        Assert.True(policy.EvaluateWebPreviewTarget(new Uri("http://[::1]:8080/")).Allowed);

        // Wrong port on loopback -> denied
        Assert.False(policy.EvaluateWebPreviewTarget(new Uri("http://127.0.0.1:9999/")).Allowed);

        // Cloud metadata / RFC1918 / external hosts -> denied!
        Assert.False(policy.EvaluateWebPreviewTarget(new Uri("http://169.254.169.254:3000/latest/meta-data")).Allowed);
        Assert.False(policy.EvaluateWebPreviewTarget(new Uri("http://10.0.0.1:3000/admin")).Allowed);
        Assert.False(policy.EvaluateWebPreviewTarget(new Uri("http://192.168.1.10:3000/")).Allowed);
        Assert.False(policy.EvaluateWebPreviewTarget(new Uri("https://internal.corp:3000/")).Allowed);
    }

    [Fact]
    public void FileDlp_EnforcesAllowedRootsAndBlocksSensitiveSecretGlobs()
    {
        var allowedRoot = Path.Combine(_tempDir, "repos");
        var secretDir = Path.Combine(_tempDir, "secrets");
        Directory.CreateDirectory(allowedRoot);
        Directory.CreateDirectory(secretDir);

        var policy = EffectivePolicyService.CreateFromPolicy(new EnterprisePolicy
        {
            Enforced = true,
            Files = new FilesPolicy
            {
                BrowserEnabled = true,
                AllowDownload = true,
                AllowUpload = false,
                AllowedRoots = [allowedRoot],
                BlockedPathGlobs = ["*.pem", "*.key", ".env", ".env.*", "id_rsa*"]
            }
        });

        Assert.True(policy.EvaluateFilePath(Path.Combine(allowedRoot, "README.md"), FileAccessOperation.Read).Allowed);
        Assert.False(policy.EvaluateFilePath(Path.Combine(allowedRoot, "README.md"), FileAccessOperation.Upload).Allowed);

        // Outside allowed root & traversal attempt
        Assert.False(policy.EvaluateFilePath(Path.Combine(secretDir, "notes.txt"), FileAccessOperation.Read).Allowed);
        Assert.False(policy.EvaluateFilePath(Path.Combine(allowedRoot, "..", "secrets", "notes.txt"), FileAccessOperation.Read).Allowed);

        // Blocked secret globs even inside allowed root
        Assert.False(policy.EvaluateFilePath(Path.Combine(allowedRoot, ".env"), FileAccessOperation.Read).Allowed);
        Assert.False(policy.EvaluateFilePath(Path.Combine(allowedRoot, ".env.production"), FileAccessOperation.Read).Allowed);
        Assert.False(policy.EvaluateFilePath(Path.Combine(allowedRoot, "server.pem"), FileAccessOperation.Read).Allowed);
        Assert.False(policy.EvaluateFilePath(Path.Combine(allowedRoot, "id_rsa"), FileAccessOperation.Read).Allowed);
    }

    [Fact]
    public void SettingsMutationValidation_AndPolicyClamps_BlockLockedChanges()
    {
        var policy = EffectivePolicyService.CreateFromPolicy(EnterprisePolicyProfiles.CreateAirGapped("Acme"));
        var current = new MidTermSettings();

        var yoloAttempt = MidTermSettingsPublic.FromSettings(current);
        yoloAttempt.CodexYoloDefault = true;
        var yoloDecision = policy.ValidateSettingsMutation(current, yoloAttempt);
        Assert.False(yoloDecision.Allowed);
        Assert.Equal("agents.allowYoloMode", yoloDecision.PolicyKey);

        var devChannelAttempt = MidTermSettingsPublic.FromSettings(current);
        devChannelAttempt.UpdateChannel = "dev";
        Assert.False(policy.ValidateSettingsMutation(current, devChannelAttempt).Allowed);

        var computerUseAttempt = MidTermSettingsPublic.FromSettings(current);
        computerUseAttempt.ComputerUseEnabled = true;
        Assert.False(policy.ValidateSettingsMutation(current, computerUseAttempt).Allowed);

        var clamped = policy.ApplyPolicyClamps(new MidTermSettingsPublic
        {
            CodexYoloDefault = true,
            ComputerUseEnabled = true,
            AllowElevatedExecution = true,
            AcpPromptSuggestionsViaAir = true,
            ActionGraphsEnabled = true,
            DevMode = true,
            UpdateChannel = "dev"
        });
        Assert.False(clamped.CodexYoloDefault);
        Assert.False(clamped.ComputerUseEnabled);
        Assert.False(clamped.AllowElevatedExecution);
        Assert.False(clamped.AcpPromptSuggestionsViaAir);
        Assert.False(clamped.ActionGraphsEnabled);
        Assert.False(clamped.DevMode);
        Assert.Equal("stable", clamped.UpdateChannel);
    }

    [Fact]
    public void AiProviderAndAgentAndApiKeyPolicies_AreEnforcedInServices()
    {
        Directory.CreateDirectory(_tempDir);
        var settingsService = new SettingsService(_tempDir);
        var policy = EffectivePolicyService.CreateFromPolicy(new EnterprisePolicy
        {
            Enforced = true,
            Auth = new AuthPolicy { AllowApiKeys = true, ApiKeyMaxTtlDays = 7 },
            Agents = new AgentsPolicy { Enabled = true, AllowYoloMode = false },
            Ai = new AiPolicy
            {
                AllowPersonalApiKeys = false,
                ForcedEndpoints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["openai"] = "https://ai-gw.corp.internal/v1"
                }
            }
        });

        // Personal AI keys blocked, forced endpoint surfaced
        var aiSettings = new AiProviderSettings(settingsService, policy);
        Assert.Throws<UnauthorizedAccessException>(() => aiSettings.SetKey("openai", "sk-personal-1234567890"));
        Assert.Equal("https://ai-gw.corp.internal/v1", policy.GetForcedAiEndpoint("openai"));

        // YOLO agent launch flags blocked
        Assert.False(policy.EvaluateAgentLaunch("codex", "codex --yolo").Allowed);
        Assert.False(policy.EvaluateAgentLaunch("claude", "claude --dangerously-skip-permissions").Allowed);
        Assert.True(policy.EvaluateAgentLaunch("codex", "codex --model gpt-5").Allowed);

        // API key TTL enforced
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var apiKeys = new ApiKeyService(settingsService, clock, policy);
        var created = apiKeys.CreateApiKey("CI Runner");
        Assert.True(apiKeys.TryValidateApiKey(created.Token, out _));

        clock.Advance(TimeSpan.FromDays(8));
        Assert.False(apiKeys.TryValidateApiKey(created.Token, out _));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
