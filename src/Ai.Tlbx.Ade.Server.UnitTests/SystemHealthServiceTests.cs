using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class SystemHealthServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tlbx-syshealth-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void InspectCodexMcpWiringDetectsMissingAndVersionedAndStableBinaries()
    {
        var workspace = Path.Combine(_root, "ws");
        var codexDir = Path.Combine(workspace, ".codex");
        var installRoot = Path.Combine(_root, "install");
        var versionDir = Path.Combine(installRoot, "versions", "12.5.19-dev");
        Directory.CreateDirectory(codexDir);
        Directory.CreateDirectory(versionDir);

        var serverExe = Path.Combine(versionDir, OperatingSystem.IsWindows() ? "tlbx-server.exe" : "tlbx-server");
        var launcherExe = Path.Combine(installRoot, OperatingSystem.IsWindows() ? "tlbx.exe" : "tlbx");
        File.WriteAllText(serverExe, "");
        File.WriteAllText(launcherExe, "");

        var configPath = Path.Combine(codexDir, "config.toml");

        // 1. Missing legacy executable (like old MidTerm\mt.exe) -> broken
        File.WriteAllText(configPath, "[mcp_servers.tlbx]\ncommand = \"C:\\\\Program Files\\\\MidTerm\\\\mt.exe\"\n");
        var broken = SystemHealthService.InspectCodexMcpWiring(installed: true, workspace, launcherExe);
        Assert.Equal("broken", broken.Status);
        Assert.True(broken.CanRepair);

        // 2. Versioned binary when stable launcher exists -> outdated
        var escapedServer = serverExe.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(configPath, $"[mcp_servers.tlbx]\ncommand = \"{escapedServer}\"\n");
        var outdated = SystemHealthService.InspectCodexMcpWiring(installed: true, workspace, launcherExe);
        Assert.Equal("outdated", outdated.Status);
        Assert.True(outdated.CanRepair);

        // 3. Stable launcher binary -> ok
        var escapedLauncher = launcherExe.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(configPath, $"[mcp_servers.tlbx]\ncommand = \"{escapedLauncher}\"\n");
        var ok = SystemHealthService.InspectCodexMcpWiring(installed: true, workspace, launcherExe);
        Assert.Equal("ok", ok.Status);
        Assert.False(ok.CanRepair);
    }

    [Fact]
    public void ClaudeTerminalWithoutProjectEntryIsReportedAsNotConfigured()
    {
        Directory.CreateDirectory(_root);
        var launcher = Path.Combine(_root, "tlbx");
        File.WriteAllText(launcher, "");
        HarnessMcpWiringDto Inspect() => SystemHealthService.InspectClaudeMcpWiring(installed: true, _root, launcher);
        var configPath = Path.Combine(_root, ".mcp.json");

        Assert.Equal(("not_configured", true), (Inspect().Status, Inspect().CanRepair));
        File.WriteAllText(configPath, """{"mcpServers":{"other":{"command":"x"}}}""");
        Assert.Equal(("not_configured", true), (Inspect().Status, Inspect().CanRepair));
        File.WriteAllText(configPath, "{ broken");
        Assert.Equal(("broken", false), (Inspect().Status, Inspect().CanRepair));
        File.WriteAllText(configPath, new JsonObject { ["mcpServers"] = new JsonObject { ["tlbx"] = new JsonObject { ["command"] = launcher } } }.ToJsonString());
        Assert.Equal("ok", Inspect().Status);
        Assert.Contains("approve", Inspect().Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ForeignClaudeEntryIsReplacedWithoutTouchingOtherServers()
    {
        Directory.CreateDirectory(_root);
        var configPath = Path.Combine(_root, ".mcp.json");
        File.WriteAllText(configPath, """{"mcpServers":{"other":{"command":"x"},"tlbx":{"command":"old","args":["--credentials-file","mine"]}}}""");

        SystemHealthService.RemoveForeignClaudeTlbxEntry(configPath, "mine");
        Assert.Contains("old", File.ReadAllText(configPath), StringComparison.Ordinal);
        SystemHealthService.RemoveForeignClaudeTlbxEntry(configPath, "different");
        var servers = JsonNode.Parse(File.ReadAllText(configPath))!["mcpServers"]!.AsObject();
        Assert.Equal(["other"], servers.Select(server => server.Key));
    }

    [Fact]
    public void RemoveUnmanagedCodexTlbxTablePreservesOtherSections()
    {
        var toml = """
            model = "gpt-6-astra"

            [mcp_servers.other]
            command = "other-mcp"

            [mcp_servers.tlbx]
            command = "C:\\Program Files\\MidTerm\\mt.exe"
            required = true

            [features]
            fast = true
            """;

        var cleaned = SystemHealthService.RemoveUnmanagedCodexTlbxTable(toml);
        Assert.Contains("[mcp_servers.other]", cleaned, StringComparison.Ordinal);
        Assert.Contains("[features]", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("[mcp_servers.tlbx]", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("MidTerm", cleaned, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.175.0", "0.174.0", true)]
    [InlineData("1.0.0", "1.0.0-rc.1", true)]
    [InlineData("0.174.0", "0.174.0", false)]
    [InlineData("0.173.0", "0.174.0", false)]
    public void IsNewerSemverComparesCorrectly(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, SystemHealthService.IsNewerSemver(candidate, current));
    }

    [Theory]
    [InlineData("codex", null, "npm install -g @openai/codex@latest")]
    [InlineData("claude", @"C:\Users\johan\.local\bin\claude.exe", "claude update")]
    [InlineData("copilot", @"C:\Users\johan\AppData\Local\Microsoft\WinGet\Links\copilot.exe", "copilot update")]
    [InlineData("antigravity", @"C:\Users\johan\AppData\Local\agy\bin\agy.exe", "agy update")]
    [InlineData("grok", @"C:\Users\johan\.grok\bin\grok.exe", "grok update")]
    [InlineData("opencode", @"C:\ProgramData\chocolatey\bin\opencode.exe", "choco upgrade opencode -y")]
    public void ResolveHarnessUpdateSpecMapsAllSupportedHarnesses(string profile, string? exePath, string expectedDisplay)
    {
        var spec = SystemHealthService.ResolveHarnessUpdateSpec(profile, exePath);
        Assert.NotNull(spec);
        Assert.Equal(expectedDisplay, spec!.DisplayCommand);
    }

    [Fact]
    public void DeprecatedGeminiCliHasNoUpdateSpec()
    {
        Assert.Null(SystemHealthService.ResolveHarnessUpdateSpec("gemini", null));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }
}
