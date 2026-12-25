using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class MidTermSettingsPublicTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ShowUnknownAgentMessages\":true}")]
    [InlineData("{\"ShowUnknownAgentMessages\":false}")]
    public void AgentTechnicalDetails_MissingNewPreferenceUsesQuietDefault(string json)
    {
        var settings = JsonSerializer.Deserialize<MidTermSettings>(json)!;
        Assert.False(settings.ShowAgentTechnicalDetails);
        Assert.False(MidTermSettingsPublic.FromSettings(settings).ShowAgentTechnicalDetails);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AgentTechnicalDetails_ExplicitPreferenceSurvivesPatchAndJsonRoundTrip(bool enabled)
    {
        var settings = new MidTermSettings();
        using var patch = JsonDocument.Parse(JsonSerializer.Serialize(new { showAgentTechnicalDetails = enabled }));
        MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(settings), patch.RootElement).ApplyTo(settings);
        var saved = JsonSerializer.Deserialize<MidTermSettings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(enabled, MidTermSettingsPublic.FromSettings(saved).ShowAgentTechnicalDetails);
        using var unrelatedPatch = JsonDocument.Parse("""{"showAgentMessageTimestamps":true}""");
        MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(saved), unrelatedPatch.RootElement).ApplyTo(saved);
        Assert.Equal(enabled, saved.ShowAgentTechnicalDetails);
    }

    [Fact]
    public void MobilePictureInPicture_IsOffForExistingInstallationsUntilEnabled()
    {
        var directory = Directory.CreateTempSubdirectory("tlbx-pip-settings-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), """{"mobileDenseTerminalMode":true}""");
            var service = new SettingsService(directory.FullName);
            var settings = service.Load();
            Assert.True(settings.MobileDenseTerminalMode);
            Assert.False(MidTermSettingsPublic.FromSettings(settings).MobilePictureInPicture);

            using var enable = JsonDocument.Parse("""{"mobilePictureInPicture":true}""");
            MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(settings), enable.RootElement).ApplyTo(settings);
            service.Save(settings);
            var saved = new SettingsService(directory.FullName).Load();
            Assert.True(MidTermSettingsPublic.FromSettings(saved).MobilePictureInPicture);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void AcpPromptSuggestionsViaAir_SettingsControlOnlyEligibleAdapters()
    {
        var directory = Directory.CreateTempSubdirectory("tlbx-acp-settings-");
        try
        {
            var service = new SettingsService(directory.FullName);
            var catalog = new AcpAgentCatalogService(service);
            Assert.True(catalog.TryGetDefinition("codex-air", out var builtIn));
            Assert.Equal("codex-acp", builtIn.CommandName);

            var executable = Path.Combine(directory.FullName, "codex-acp.cmd");
            var wrapper = Path.Combine(directory.FullName, "adapter");
            File.WriteAllText(executable, string.Empty);
            File.WriteAllText(wrapper, string.Empty);
            File.WriteAllText(catalog.ManifestPath, JsonSerializer.Serialize(new
            {
                agents = new object[]
                {
                    new { profile = "custom-codex", name = "Custom Codex", command = executable },
                    new { profile = "compatible", name = "Compatible", command = wrapper, jetBrainsAir = true },
                    new { profile = "plain", name = "Plain", command = wrapper }
                }
            }));
            Assert.False(catalog.ContainsProfile("codex-air"));

            var settings = service.Load();
            Assert.False(MidTermSettingsPublic.FromSettings(settings).AcpPromptSuggestionsViaAir);
            Assert.False(AirEnabled("custom-codex"));
            using var enable = JsonDocument.Parse("""{"acpPromptSuggestionsViaAir":true}""");
            MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(settings), enable.RootElement).ApplyTo(settings);
            service.Save(settings);
            var saved = new SettingsService(directory.FullName).Load();
            Assert.True(MidTermSettingsPublic.FromSettings(saved).AcpPromptSuggestionsViaAir);
            Assert.True(AirEnabled("custom-codex"));
            Assert.True(AirEnabled("compatible"));
            Assert.False(AirEnabled("plain"));

            using var disable = JsonDocument.Parse("""{"acpPromptSuggestionsViaAir":false}""");
            MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(settings), disable.RootElement).ApplyTo(settings);
            Assert.False(AirEnabled("custom-codex"));
            Assert.False(AirEnabled("compatible"));

            bool AirEnabled(string profile)
            {
                Assert.True(catalog.TryResolve(profile, null, out var agent));
                return agent.JetBrainsAir;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("belowNormal")]
    [InlineData("normal")]
    [InlineData("aboveNormal")]
    [InlineData("high")]
    [InlineData("realTime")]
    public void SettingsPatch_ProcessPriorityRoundTripsEveryClass(string priority)
    {
        var settings = new MidTermSettings();
        var current = MidTermSettingsPublic.FromSettings(settings);
        using var patch = JsonDocument.Parse(JsonSerializer.Serialize(new { runtimePriorityClass = priority }));
        MidTermSettingsPatch.Merge(current, patch.RootElement).ApplyTo(settings);
        Assert.Equal(priority, settings.RuntimePriorityClass);
        var roundTrip = MidTermSettingsPublic.FromSettings(settings);
        Assert.Equal(priority, roundTrip.RuntimePriorityClass);
        roundTrip.RuntimePriorityClass = "unsupported";
        roundTrip.ApplyTo(settings);
        Assert.Equal("aboveNormal", settings.RuntimePriorityClass);
    }

    [Fact]
    public void SettingsFile_ObsoleteBoostFlagDoesNotOverrideSelectedPriority()
    {
        var settings = JsonSerializer.Deserialize<MidTermSettings>(
            """{"RuntimePriorityBoostEnabled":false,"RuntimePriorityClass":"belowNormal"}""")!;
        Assert.Equal("belowNormal", settings.RuntimePriorityClass);
        Assert.DoesNotContain("RuntimePriorityBoostEnabled", JsonSerializer.Serialize(settings), StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsReplacement_RejectsPartialDocument()
    {
        var current = MidTermSettingsPublic.FromSettings(new MidTermSettings { UpdateChannel = "stable" });
        using var document = JsonDocument.Parse("""{"updateChannel":"dev"}""");

        var exception = Assert.Throws<ArgumentException>(
            () => MidTermSettingsPatch.Replace(current, document.RootElement));

        Assert.Contains("requires a complete settings document", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Use PATCH /api/settings", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPatch_RejectsUnknownProperty()
    {
        var current = MidTermSettingsPublic.FromSettings(new MidTermSettings());
        using var document = JsonDocument.Parse("""{"updateChanel":"dev"}""");

        var exception = Assert.Throws<ArgumentException>(
            () => MidTermSettingsPatch.Merge(current, document.RootElement));

        Assert.Contains("unknown settings: updateChanel", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPatch_ChangesOnlyExplicitProperties()
    {
        var settings = new MidTermSettings
        {
            Language = LanguageSetting.English,
            BackgroundImageEnabled = true,
            BackgroundImageFileName = "app-background.png",
            UiTransparency = 50,
            TerminalColorSchemes =
            [
                new TerminalColorSchemeDefinition { Name = "Personal", Background = "#101010" }
            ],
            UpdateChannel = "stable"
        };
        var current = MidTermSettingsPublic.FromSettings(settings);
        using var document = JsonDocument.Parse("""{"updateChannel":"dev"}""");

        var merged = MidTermSettingsPatch.Merge(current, document.RootElement);
        merged.ApplyTo(settings);

        Assert.Equal("dev", settings.UpdateChannel);
        Assert.Equal(LanguageSetting.English, settings.Language);
        Assert.True(settings.BackgroundImageEnabled);
        Assert.Equal("app-background.png", settings.BackgroundImageFileName);
        Assert.Equal(50, settings.UiTransparency);
        Assert.Collection(
            settings.TerminalColorSchemes,
            scheme => Assert.Equal("Personal", scheme.Name));
    }

    [Fact]
    public void FreshInstall_GetsCuratedWallpaperTransparencyAndOnboardingDefaults()
    {
        var directory = Directory.CreateTempSubdirectory("tlbx-fresh-defaults-");
        try
        {
            var service = new SettingsService(directory.FullName);
            var settings = service.Load();

            Assert.Equal(SettingsLoadStatus.Default, service.LoadStatus);
            Assert.False(settings.OnboardingCompleted);
            Assert.True(settings.BackgroundImageEnabled);
            Assert.Equal("alpine-dusk", settings.BackgroundImagePreset);
            Assert.False(settings.HideBackgroundImageOnMobile);
            Assert.Equal(65, settings.UiTransparency);
            Assert.Equal(55, settings.TerminalTransparency);
            Assert.Equal(25, settings.TerminalCellBackgroundTransparency);
            Assert.Equal(30, settings.AgentChatPanelTransparency);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExistingInstall_WithoutNewKeys_PreservesOpaqueStateAndSkipsOnboarding()
    {
        var directory = Directory.CreateTempSubdirectory("tlbx-existing-defaults-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), """{"theme":"dark"}""");
            var service = new SettingsService(directory.FullName);
            var settings = service.Load();

            Assert.Equal(SettingsLoadStatus.LoadedFromFile, service.LoadStatus);
            Assert.True(settings.OnboardingCompleted);
            Assert.False(settings.BackgroundImageEnabled);
            Assert.Equal(string.Empty, settings.BackgroundImagePreset);
            Assert.Equal(0, settings.UiTransparency);
            Assert.Equal(0, settings.TerminalTransparency);
            Assert.Null(settings.AgentChatPanelTransparency);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void DimThemeAndBackgroundPreset_RoundTripAndValidateAllowlist()
    {
        var settings = new MidTermSettings();
        using var patch = JsonDocument.Parse(
            """{"theme":"dim","backgroundImagePreset":"studio-slate","onboardingCompleted":true}""");
        MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(settings), patch.RootElement)
            .ApplyTo(settings);

        Assert.Equal(ThemeSetting.Dim, settings.Theme);
        Assert.Equal("studio-slate", settings.BackgroundImagePreset);
        Assert.True(settings.OnboardingCompleted);

        using var invalidPreset = JsonDocument.Parse("""{"backgroundImagePreset":"../evil.webp"}""");
        MidTermSettingsPatch.Merge(MidTermSettingsPublic.FromSettings(settings), invalidPreset.RootElement)
            .ApplyTo(settings);

        Assert.Equal(string.Empty, settings.BackgroundImagePreset);
    }

    [Fact]
    public void EmbeddedWebRootFileProvider_MapsWebpBackgroundAssets()
    {
        var webPath = Ai.Tlbx.Ade.Server.Services.StaticFiles.EmbeddedWebRootFileProvider
            .ConvertResourceNameToPath("img.backgrounds.alpine-dusk.webp");

        Assert.Equal("img/backgrounds/alpine-dusk.webp", webPath);
    }

}
