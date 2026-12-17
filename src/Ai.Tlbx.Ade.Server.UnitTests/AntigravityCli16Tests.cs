using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class AntigravityCli16Tests : IDisposable
{
    private readonly string _tempDir;

    public AntigravityCli16Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-agy16-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("1.5.30", true)]
    [InlineData("v1.5.99", true)]
    [InlineData("1.6.0", false)]
    [InlineData("1.6.1", false)]
    [InlineData("2.0.0", false)]
    public void BuildOutdatedVersionWarning_WarnsOnlyBelow160(string rawVersion, bool expectWarning)
    {
        var warning = AntigravityUsageReader.BuildOutdatedVersionWarning(rawVersion);
        if (expectWarning)
        {
            Assert.NotNull(warning);
            Assert.Contains("1.6.0", warning, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(warning);
        }
    }

    [Fact]
    public void BuildAntigravityAcpArguments_AppendsAgentAndDeduplicatedAddDirs()
    {
        var cwd = Path.Combine(_tempDir, "main-repo");
        var extra1 = Path.Combine(_tempDir, "extra-a");
        var extra2 = Path.Combine(_tempDir, "extra-b");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(extra1);
        Directory.CreateDirectory(extra2);

        var args = SessionAppServerControlHostRuntimeService.BuildAntigravityAcpArguments(
            ["acp"],
            "reviewer",
            [cwd, extra1, extra1, extra2, Path.Combine(_tempDir, "missing")],
            cwd);

        Assert.Equal(["acp", "--agent", "reviewer", "--add-dir", extra1, "--add-dir", extra2], args);
    }

    [Fact]
    public void AntigravityAgentDiscovery_DiscoversWorkspaceAgentsWithFrontmatter()
    {
        var agentsDir = Path.Combine(_tempDir, ".agents", "agents");
        Directory.CreateDirectory(agentsDir);
        File.WriteAllText(
            Path.Combine(agentsDir, "code-reviewer.md"),
            "---\nname: code-reviewer\ndescription: \"Reviews PRs\"\n---\nBody");

        var settings = new SettingsService(_tempDir).Load();
        var discovered = AntigravityAgentDiscovery.Discover(_tempDir, settings);

        var match = Assert.Single(discovered, a => a.Name == "code-reviewer");
        Assert.Equal("workspace", match.Scope);
        Assert.Equal("Reviews PRs", match.Description);
    }
}
