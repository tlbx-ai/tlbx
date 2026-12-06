using Ai.Tlbx.Ade.Common.Ipc;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Services.Sessions;

public sealed class AcpWarmPoolTests : IDisposable
{
    private readonly string _tempDir;

    public AcpWarmPoolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-warmpool-test-{Guid.NewGuid():N}");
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

    [Fact]
    public void AgentWarmPoolEnabled_DefaultsTrue_AndRoundTripsPublicSettings()
    {
        var settings = new MidTermSettings();
        Assert.True(settings.AgentWarmPoolEnabled);

        var pub = MidTermSettingsPublic.FromSettings(settings);
        Assert.True(pub.AgentWarmPoolEnabled);

        pub.AgentWarmPoolEnabled = false;
        pub.ApplyTo(settings);
        Assert.False(settings.AgentWarmPoolEnabled);
    }

    [Fact]
    public async Task RecordWarmPoolProfileUsed_PersistsOnlyUsedAcpProfiles_WithMruCap()
    {
        var settingsService = new SettingsService(_tempDir);

        await using (var service = new SessionAppServerControlHostRuntimeService(settingsService))
        {
            Assert.Empty(service.GetWarmPoolUsedProfiles());

            // Non-ACP / shell profiles are ignored.
            service.RecordWarmPoolProfileUsed("shell");
            service.RecordWarmPoolProfileUsed("terminal");
            service.RecordWarmPoolProfileUsed("unknown");
            service.RecordWarmPoolProfileUsed("off");
            Assert.Empty(service.GetWarmPoolUsedProfiles());

            // Real ACP profiles are recorded in MRU order and capped at 4.
            service.RecordWarmPoolProfileUsed("codex");
            service.RecordWarmPoolProfileUsed("claude");
            service.RecordWarmPoolProfileUsed("antigravity");
            service.RecordWarmPoolProfileUsed("grok");
            service.RecordWarmPoolProfileUsed("opencode");
            service.RecordWarmPoolProfileUsed("codex");

            Assert.Equal(["codex", "opencode", "grok", "antigravity"], service.GetWarmPoolUsedProfiles());
        }

        // Reloading a new service instance reads persisted profiles from acp-warm-pool.json.
        await using var reloaded = new SessionAppServerControlHostRuntimeService(settingsService);
        Assert.Equal(["codex", "opencode", "grok", "antigravity"], reloaded.GetWarmPoolUsedProfiles());
    }
}
