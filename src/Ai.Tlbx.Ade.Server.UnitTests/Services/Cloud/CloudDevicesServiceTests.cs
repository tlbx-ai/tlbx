using Ai.Tlbx.Ade.Common.Shells;
using Ai.Tlbx.Ade.Server.Services.Cloud;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Services.Cloud;

public sealed class CloudDevicesServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _profileDir;
    private readonly string _storePath;

    public CloudDevicesServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-cloud-tests-{Guid.NewGuid():N}");
        _profileDir = Path.Combine(_tempDir, "profile");
        _storePath = Path.Combine(_tempDir, "settings", "cloud-devices.json");
        Directory.CreateDirectory(_profileDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races on Windows.
        }
    }

    [Fact]
    public async Task GetDevicesAsync_RejectsApiKeyOnlyOpenAiAndDetectsSubscriptionProviders()
    {
        // OpenAI configured with API key only -> MUST NOT appear as subscription cloud device.
        var codexDir = Path.Combine(_profileDir, ".codex");
        Directory.CreateDirectory(codexDir);
        File.WriteAllText(
            Path.Combine(codexDir, "auth.json"),
            """{"auth_mode":"api","OPENAI_API_KEY":"sk-test"}""");

        // Anthropic configured with Claude subscription OAuth -> MUST appear.
        var claudeDir = Path.Combine(_profileDir, ".claude");
        Directory.CreateDirectory(claudeDir);
        File.WriteAllText(
            Path.Combine(claudeDir, ".credentials.json"),
            """{"claudeAiOauth":{"accessToken":"tok-abc"}}""");

        // GitHub configured with hosts.yml + live agent tasks -> MUST appear with live tasks.
        var ghDir = Path.Combine(_profileDir, ".config", "gh");
        Directory.CreateDirectory(ghDir);
        File.WriteAllText(
            Path.Combine(ghDir, "hosts.yml"),
            "github.com:\n    user: octocat\n    git_protocol: https\n");

        using var service = CreateService(
            findExecutable: (cli, _) => cli is "codex" or "claude" or "gh" ? $"/usr/bin/{cli}" : null,
            runCommand: (_, _, _, _) => Task.FromResult(new CloudDevicesService.CliCommandOutput(
                0,
                "Fix sidebar layout\t#42\ttlbx-ai/tlbx\trunning\t2026-12-26T14:00:00Z\n",
                string.Empty)));

        var result = await service.GetDevicesAsync(forceRefresh: true, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Enabled);
        Assert.DoesNotContain(result.Devices, d => d.Id == CloudDevicesService.OpenAiProviderId);

        var anthropic = Assert.Single(result.Devices, d => d.Id == CloudDevicesService.AnthropicProviderId);
        Assert.True(anthropic.Online);
        Assert.True(anthropic.SupportsTeleport);
        Assert.Equal("CLOUD", anthropic.Badge);

        var github = Assert.Single(result.Devices, d => d.Id == CloudDevicesService.GitHubProviderId);
        Assert.True(github.Online);
        var task = Assert.Single(github.Sessions);
        Assert.Equal("Fix sidebar layout", task.Title);
        Assert.Equal("tlbx-ai/tlbx", task.Subtitle);
        Assert.Equal("42", task.ExternalId);
        Assert.Equal("running", task.Status);
        Assert.Equal("https://github.com/tlbx-ai/tlbx/pull/42", task.WebUrl);
    }

    [Fact]
    public async Task GetDevicesAsync_RespectsAirGappedPolicyAndSettingToggle()
    {
        var claudeDir = Path.Combine(_profileDir, ".claude");
        Directory.CreateDirectory(claudeDir);
        File.WriteAllText(
            Path.Combine(claudeDir, ".credentials.json"),
            """{"claudeAiOauth":{"accessToken":"tok-abc"}}""");

        using var airGapped = CreateService(
            isAirGapped: true,
            findExecutable: (cli, _) => cli == "claude" ? "/usr/bin/claude" : null);
        var airGappedResult = await airGapped.GetDevicesAsync(ct: TestContext.Current.CancellationToken);
        Assert.False(airGappedResult.Enabled);
        Assert.Empty(airGappedResult.Devices);

        using var disabledBySetting = CreateService(
            settings: new MidTermSettings { ShowCloudDevices = false },
            findExecutable: (cli, _) => cli == "claude" ? "/usr/bin/claude" : null);
        var disabledResult = await disabledBySetting.GetDevicesAsync(ct: TestContext.Current.CancellationToken);
        Assert.False(disabledResult.Enabled);
        Assert.Empty(disabledResult.Devices);
    }

    [Fact]
    public async Task PrepareLaunch_PersistsTrackedSessionLinksLocalAndRemovesCleanly()
    {
        var codexDir = Path.Combine(_profileDir, ".codex");
        Directory.CreateDirectory(codexDir);
        File.WriteAllText(
            Path.Combine(codexDir, "auth.json"),
            """{"auth_mode":"chatgpt","tokens":{"access_token":"sub-token"}}""");

        using var service = CreateService(
            settings: new MidTermSettings { DefaultShell = ShellType.Pwsh },
            findExecutable: (cli, _) => cli == "codex" ? @"C:\tools\codex.cmd" : null);

        var launch = service.PrepareLaunch(CloudDevicesService.OpenAiProviderId, new CloudSessionLaunchRequest
        {
            Action = "create",
            Prompt = "Fix unit tests & check 'edge cases'",
            EnvironmentId = "env_prod_1"
        });

        Assert.Equal(
            "codex --cloud --env env_prod_1 'Fix unit tests & check ''edge cases'''",
            launch.LaunchCommand);
        Assert.Equal("OpenAI", launch.Name.Split(':')[0]);

        Assert.True(service.LinkLocalSession(launch.Session.Id, "local-sess-99"));

        var listed = await service.GetDevicesAsync(ct: TestContext.Current.CancellationToken);
        var openAi = Assert.Single(listed.Devices, d => d.Id == CloudDevicesService.OpenAiProviderId);
        var tracked = Assert.Single(openAi.Sessions);
        Assert.Equal("local-sess-99", tracked.LocalSessionId);
        Assert.Equal("env_prod_1", tracked.EnvironmentId);

        Assert.True(service.RemoveTrackedSession(launch.Session.Id));
        var afterRemove = await service.GetDevicesAsync(ct: TestContext.Current.CancellationToken);
        var openAiAfter = Assert.Single(afterRemove.Devices, d => d.Id == CloudDevicesService.OpenAiProviderId);
        Assert.Empty(openAiAfter.Sessions);
    }

    [Fact]
    public void BuildLaunchCommand_CoversProvidersAndRejectsControlCharacters()
    {
        Assert.Equal(
            "claude --cloud https://claude.ai/code/session_abc",
            CloudDevicesService.BuildLaunchCommand(
                CloudDevicesService.AnthropicProviderId,
                "attach",
                ShellType.Bash,
                prompt: null,
                externalId: "https://claude.ai/code/session_abc",
                environmentId: null));

        Assert.Equal(
            "claude --teleport session_abc",
            CloudDevicesService.BuildLaunchCommand(
                CloudDevicesService.AnthropicProviderId,
                "teleport",
                ShellType.Bash,
                prompt: null,
                externalId: "session_abc",
                environmentId: null));

        Assert.Equal(
            "gh agent-task view 42 --repo tlbx-ai/tlbx --log --follow",
            CloudDevicesService.BuildLaunchCommand(
                CloudDevicesService.GitHubProviderId,
                "attach",
                ShellType.Bash,
                prompt: null,
                externalId: "42",
                environmentId: "tlbx-ai/tlbx"));

        Assert.Equal(
            "agy --remote-agent --project my-proj --conversation conv-123",
            CloudDevicesService.BuildLaunchCommand(
                CloudDevicesService.GoogleProviderId,
                "attach",
                ShellType.Bash,
                prompt: null,
                externalId: "conv-123",
                environmentId: "my-proj"));

        var claudeDir = Path.Combine(_profileDir, ".claude");
        Directory.CreateDirectory(claudeDir);
        File.WriteAllText(
            Path.Combine(claudeDir, ".credentials.json"),
            """{"claudeAiOauth":{"accessToken":"tok-abc"}}""");

        using var service = CreateService(
            findExecutable: (cli, _) => cli == "claude" ? "/usr/bin/claude" : null);

        Assert.Throws<ArgumentException>(() => service.PrepareLaunch(
            CloudDevicesService.AnthropicProviderId,
            new CloudSessionLaunchRequest
            {
                Action = "create",
                Prompt = "line1\nrm -rf /"
            }));
    }

    private CloudDevicesService CreateService(
        MidTermSettings? settings = null,
        bool isAirGapped = false,
        Func<string, string?, string?>? findExecutable = null,
        CloudDevicesService.CliCommandRunner? runCommand = null)
    {
        var effectiveSettings = settings ?? new MidTermSettings();
        return new CloudDevicesService(
            loadSettings: () => effectiveSettings,
            isAirGapped: () => isAirGapped,
            resolveProfileDirectory: (_, _) => _profileDir,
            resolveConfiguredCodexHome: _ => null,
            findExecutable: findExecutable ?? ((_, _) => null),
            runCommand: runCommand ?? ((_, _, _, _) => Task.FromResult(new CloudDevicesService.CliCommandOutput(0, string.Empty, string.Empty))),
            storeFilePath: _storePath);
    }
}
