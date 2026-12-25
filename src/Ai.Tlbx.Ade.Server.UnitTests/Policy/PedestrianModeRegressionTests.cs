using Ai.Tlbx.Ade.Server.Services.Audit;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Policy;

public sealed class PedestrianModeRegressionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tlbx-pedestrian-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void UnrestrictedPolicy_KeepsPedestrianModeCompletelyUntouched()
    {
        var policy = EffectivePolicyService.CreateUnrestricted();

        Assert.False(policy.IsCorporateManaged);
        Assert.False(policy.IsAirGapped);
        Assert.False(policy.IsOidcEnabled);
        Assert.True(policy.IsLinkEffectivelyEnabled);
        Assert.True(policy.IsUpdatesEffectivelyEnabled);
        Assert.Empty(policy.GetDisabledCapabilities());
        Assert.Empty(policy.BuildLockedSettingsMap());

        var dto = policy.ToPublicDto(includeEffectivePolicy: true);
        Assert.False(dto.IsCorporateManaged);
        Assert.Equal("none", dto.Source);
        Assert.Null(dto.EffectivePolicy);
        Assert.Empty(dto.LockedSettings);
        Assert.Empty(dto.DisabledCapabilities);
    }

    [Fact]
    public void UnrestrictedPolicy_AllowsAllRoutesMcpToolsAndSettings()
    {
        var policy = EffectivePolicyService.CreateUnrestricted();

        var routes = new[]
        {
            ("/api/connect/status", "GET"),
            ("/ws/desktop/rdp", "GET"),
            ("/ws/desktop/vnc", "GET"),
            ("/api/share/create", "POST"),
            ("/api/computer-use/status", "GET"),
            ("/api/elevated/exec", "POST"),
            ("/api/vault/items", "GET"),
            ("/api/mods/list", "GET"),
            ("/api/voice/providers", "POST"),
            ("/api/update/check", "GET"),
            ("/api/security/firewall", "POST"),
            ("/api/security/api-keys", "POST"),
            ("/api/bench/items", "GET"),
            ("/api/action-graphs", "GET"),
            ("/api/android/devices", "GET"),
            ("/webpreview/abc/index.html", "GET"),
            ("/api/mcp", "POST"),
            ("/api/files/download", "GET"),
            ("/api/clipboard", "POST")
        };

        foreach (var (path, method) in routes)
        {
            Assert.True(policy.EvaluateRoute(path, method).Allowed, $"Expected pedestrian route allowed: {method} {path}");
        }

        foreach (var tool in new[] { "context_get", "computer_use_click", "elevated_run", "vault_get", "workflow_run", "browser_open" })
        {
            Assert.True(policy.EvaluateMcpTool(tool).Allowed, $"Expected pedestrian MCP tool allowed: {tool}");
        }

        Assert.True(policy.EvaluateLinkServerUrl("https://lnk.tlbx.ai").Allowed);
        Assert.True(policy.EvaluateWebPreviewTarget(new Uri("http://192.168.1.50:3000")).Allowed);
        Assert.True(policy.EvaluateFilePath(Path.Combine(_tempDir, ".env"), FileAccessOperation.Download).Allowed);
        Assert.True(policy.EvaluateAgentLaunch("codex", "codex --yolo").Allowed);

        var current = new MidTermSettings();
        var next = MidTermSettingsPublic.FromSettings(current);
        next.CodexYoloDefault = true;
        next.ComputerUseEnabled = true;
        next.AllowElevatedExecution = true;
        next.DevMode = true;
        next.UpdateChannel = "dev";
        Assert.True(policy.ValidateSettingsMutation(current, next).Allowed);
    }

    [Fact]
    public async Task UnrestrictedPolicy_CreatesZeroAuditFiles()
    {
        var policy = EffectivePolicyService.CreateUnrestricted();
        var auditDir = Path.Combine(_tempDir, "audit");
        using var audit = new AuditLogService(policy, auditDir, "12.26.1-dev");

        Assert.False(audit.IsEnabled);
        Assert.False(audit.LogTerminalInput);

        audit.Record("auth", "auth.login", "allow", "local");
        await audit.FlushAsync(TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(auditDir));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
