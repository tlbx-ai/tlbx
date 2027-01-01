using System.Buffers.Binary;
using Ai.Tlbx.Inference;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Services.Voice;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class AiProviderSettingsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tlbx-ai-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void KeysPersistOutsideSettingsAndPublicStatus_AndCanBeRemoved()
    {
        Directory.CreateDirectory(_directory);
        var store = new SettingsService(_directory);
        var settings = new AiProviderSettings(store);
        foreach (var provider in AiProviderSettings.Providers) settings.SetKey(provider, "secret-" + provider);
        settings.WorkerModel = AiModel.ClaudeSonnet46;
        store.Save(store.Load());
        var reloaded = new AiProviderSettings(new SettingsService(_directory));
        Assert.Equal(AiModel.ClaudeSonnet46, reloaded.WorkerModel);
        var publicStatus = reloaded.Status().ToJsonString();
        var publicSettings = File.ReadAllText(Path.Combine(_directory, "settings.json"));
        foreach (var provider in AiProviderSettings.Providers)
        {
            Assert.Equal("secret-" + provider, reloaded.GetKey(provider));
            Assert.DoesNotContain("secret-" + provider, publicStatus, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-" + provider, publicSettings, StringComparison.Ordinal);
            reloaded.SetKey(provider, null);
            Assert.Null(reloaded.GetKey(provider));
        }
        Assert.Throws<ArgumentException>(() => settings.SetKey("unknown", "secret"));
        Assert.Throws<ArgumentException>(() => settings.SetKey("openai", "invalid\nkey"));
        Assert.Throws<ArgumentException>(() => settings.WorkerModel = (AiModel)int.MaxValue);
    }

    [Fact]
    public void PublicPreviewsIdentifySavedKeysWithoutReturningTheirHiddenContents()
    {
        Directory.CreateDirectory(_directory);
        var settings = new AiProviderSettings(new SettingsService(_directory));
        foreach (var provider in AiProviderSettings.Providers)
        {
            var key = "sk-test-" + provider + "-hidden-middle-1234";
            settings.SetKey(provider, key);
            var status = settings.Status();
            var entry = status["providers"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == provider)!;
            Assert.True(entry["configured"]!.GetValue<bool>());
            Assert.Equal("sk-test-••••••••1234", entry["keyPreview"]!.GetValue<string>());
            Assert.DoesNotContain(key, status.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("hidden-middle", status.ToJsonString(), StringComparison.Ordinal);
            settings.SetKey(provider, null);
            entry = settings.Status()["providers"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == provider)!;
            Assert.False(entry["configured"]!.GetValue<bool>());
            Assert.Null(entry["keyPreview"]);
        }
        foreach (var key in new[] { "x", "short-key", "123456789012" })
        {
            settings.SetKey("openai", key);
            Assert.Equal("••••••••", settings.Status()["providers"]![0]!["keyPreview"]!.GetValue<string>());
        }
    }

    [Fact]
    public void DictationWaveHeaderMatchesBrowserPcmFormat()
    {
        var wav = VoiceEndpoints.Wave([0, 1, 2, 3]);
        Assert.Equal(48, wav.Length);
        Assert.Equal(24000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, wav[44..]);
    }

    [Fact]
    public void DictationWaveOwnsOnlyTheSelectedPcmSlice()
    {
        byte[] input = [99, 0, 1, 2, 3, 88];
        var wav = VoiceEndpoints.Wave(input.AsSpan(1, 4));
        input[1] = 42;
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, wav[44..]);
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
    }

    [Fact]
    public void LiveVoiceModelDefaultsToGemini4Live_AndCanSwitchBackToOpenAiGptLive11()
    {
        Directory.CreateDirectory(_directory);
        var store = new SettingsService(_directory);
        var settings = new AiProviderSettings(store);
        var status = settings.Status();
        Assert.Equal("google", status["voiceProvider"]!.GetValue<string>());
        Assert.Equal("gemini-4-live", status["voiceModel"]!.GetValue<string>());

        foreach (var validGoogleVoice in AiProviderSettings.GoogleVoices)
        {
            var parsed = GoogleVoiceSession.ParseGoogleVoice(validGoogleVoice);
            Assert.Equal(validGoogleVoice, parsed.ToString(), ignoreCase: true);
        }
        Assert.Equal("Aoede", GoogleVoiceSession.ParseGoogleVoice("nonexistent").ToString());

        settings.VoiceProvider = "openai";
        var reloaded = new AiProviderSettings(new SettingsService(_directory));
        Assert.Equal("openai", reloaded.VoiceProvider);
        Assert.Equal("gpt-live-1.1", reloaded.Status()["voiceModel"]!.GetValue<string>());

        foreach (var validVoice in new[] { "marin", "Cedar", "nuri", "juni", "flitz", "quartz", "ripple", "willow" })
        {
            Assert.True(VoiceOrchestrationSession.TryParseLiveVoice(validVoice, out var parsed), validVoice);
            Assert.NotEqual(default, parsed);
        }

        Assert.False(VoiceOrchestrationSession.TryParseLiveVoice("nonexistent-voice", out _));
        Assert.False(VoiceOrchestrationSession.TryParseLiveVoice("", out _));
        Assert.Throws<ArgumentException>(() => settings.VoiceProvider = "unknown");
    }

    [Fact]
    public void GoogleResamplerConverts24kHzTo16kHzCleanly()
    {
        // 4800 bytes = 2400 samples @ 24 kHz (100 ms) -> 1600 samples = 3200 bytes @ 16 kHz
        var pcm24k = new byte[4800];
        for (var i = 0; i < 2400; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm24k.AsSpan(i * 2, 2), 12000);
        }

        var pcm16k = GoogleVoiceSession.Resample24kTo16k(pcm24k);
        Assert.Equal(3200, pcm16k.Length);
        for (var i = 0; i < 1600; i++)
        {
            Assert.Equal(12000, BinaryPrimitives.ReadInt16LittleEndian(pcm16k.AsSpan(i * 2, 2)));
        }

        Assert.Empty(GoogleVoiceSession.Resample24kTo16k([]));
    }

    [Fact]
    public void DirectTlbxVoiceToolsProduceValidGoogleToolSchemas()
    {
        var translator = new Ai.Tlbx.VoiceAssistant.Provider.Google.Translation.GoogleToolTranslator();
        var ctx = new DirectVoiceToolContext(
            SessionManager: null!,
            Supervisor: null!,
            AcpRuntime: null!,
            ProfileService: null!,
            Elevated: null,
            NotifySelectSession: _ => { },
            RequestConfirmationAsync: (_, _, _, _) => Task.FromResult(false),
            Cancellation: CancellationToken.None);

        var tools = DirectTlbxVoiceTools.CreateTools(ctx);
        Assert.Equal(14, tools.Count);
        Assert.Contains(tools, t => t.Name == "inspect_session_attachment");
        foreach (var tool in tools)
        {
            var schema = Ai.Tlbx.VoiceAssistant.Reflection.ToolSchemaInferrer.InferSchema(tool.ArgsType);
            var decl = translator.TranslateToolDefinition(tool, schema);
            Assert.NotNull(decl);
            Assert.False(string.IsNullOrWhiteSpace(tool.Name));
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        }
    }

    [Fact]
    public void MergeTranscriptFragmentsCombinesConsecutiveSameRoleFragments()
    {
        var input = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["role"] = "user", ["text"] = "Hallo ", ["start_ms"] = 100, ["end_ms"] = 200 },
            new System.Text.Json.Nodes.JsonObject { ["role"] = "user", ["text"] = "Welt", ["start_ms"] = 200, ["end_ms"] = 350 },
            new System.Text.Json.Nodes.JsonObject { ["role"] = "assistant", ["text"] = "Hi!", ["start_ms"] = 400, ["end_ms"] = 500 });

        var merged = VoiceOrchestrationSession.MergeTranscriptFragments(input);
        Assert.Equal(2, merged.Count);
        Assert.Equal("user", merged[0]!["role"]!.GetValue<string>());
        Assert.Equal("Hallo Welt", merged[0]!["text"]!.GetValue<string>());
        Assert.Equal(350, merged[0]!["end_ms"]!.GetValue<int>());
        Assert.Equal("assistant", merged[1]!["role"]!.GetValue<string>());
        Assert.Equal("Hi!", merged[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void DirectSavedKeysLiveInSecretVault_AndCustomVaultEntriesCanBeLinkedAndUnlinkedSafely()
    {
        Directory.CreateDirectory(_directory);
        var store = new SettingsService(_directory);
        var vault = new SecretVault(_directory, store.SecretStorage);
        var settings = new AiProviderSettings(store, vault: vault);

        // Saving directly stores the key in SecretVault under the managed entry name.
        settings.SetKey("openai", "sk-direct-vault-1234567890");
        var managed = vault.Get(AiProviderSettings.DefaultVaultEntryName("openai"));
        Assert.Equal("sk-direct-vault-1234567890", managed.Fields[AiProviderSettings.DefaultVaultField]);
        Assert.Contains("ai-provider", managed.Tags, StringComparer.Ordinal);

        // Create a user-owned Vault secret with multiple fields and link it to OpenAI.
        vault.Set(
            new VaultEntry
            {
                Name = "My OpenAI Account",
                Description = "Shared API credentials",
                Tags = ["work"],
                Fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["api_key"] = "sk-custom-vault-9876543210",
                    ["org_id"] = "org-abc"
                },
                BinaryFields = []
            },
            originalName: null);

        settings.SetVaultReference("openai", "My OpenAI Account", "api_key");
        Assert.Equal("sk-custom-vault-9876543210", settings.GetKey("openai"));
        // Previous auto-managed entry is cleaned up when switching to a custom entry.
        Assert.Throws<KeyNotFoundException>(() => vault.Get(AiProviderSettings.DefaultVaultEntryName("openai")));

        var status = settings.Status();
        var openaiStatus = status["providers"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "openai")!;
        Assert.Equal("My OpenAI Account", openaiStatus["vaultEntry"]!.GetValue<string>());
        Assert.Equal("api_key", openaiStatus["vaultField"]!.GetValue<string>());
        Assert.False(openaiStatus["isManagedVaultEntry"]!.GetValue<bool>());
        Assert.DoesNotContain("sk-custom-vault-9876543210", status.ToJsonString(), StringComparison.Ordinal);

        // Unlinking a custom vault entry must NOT delete the user's secret from SecretVault.
        settings.SetKey("openai", null);
        Assert.Null(settings.GetKey("openai"));
        var preserved = vault.Get("My OpenAI Account");
        Assert.Equal("sk-custom-vault-9876543210", preserved.Fields["api_key"]);
        Assert.Equal("org-abc", preserved.Fields["org_id"]);
    }

    [Fact]
    public void LegacySecretStorageKeysMigrateAutomaticallyIntoSecretVault()
    {
        Directory.CreateDirectory(_directory);
        var store = new SettingsService(_directory);
        store.SecretStorage.SetSecret("tlbx.ai.openai", "sk-legacy-migrated-12345678");

        var vault = new SecretVault(_directory, store.SecretStorage);
        var settings = new AiProviderSettings(store, vault: vault);

        Assert.Equal("sk-legacy-migrated-12345678", settings.GetKey("openai"));
        Assert.Null(store.SecretStorage.GetSecret("tlbx.ai.openai"));
        var migrated = vault.Get(AiProviderSettings.DefaultVaultEntryName("openai"));
        Assert.Equal("sk-legacy-migrated-12345678", migrated.Fields[AiProviderSettings.DefaultVaultField]);
    }

    [Fact]
    public void ImportedManagedVaultEntriesAreAutoDiscovered()
    {
        Directory.CreateDirectory(_directory);
        var store = new SettingsService(_directory);
        var vault = new SecretVault(_directory, store.SecretStorage);
        vault.Set(
            new VaultEntry
            {
                Name = AiProviderSettings.DefaultVaultEntryName("google"),
                Description = "Imported key",
                Tags = ["ai-provider"],
                Fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [AiProviderSettings.DefaultVaultField] = "AIza-imported-vault-key-9999"
                },
                BinaryFields = []
            },
            originalName: null);

        var settings = new AiProviderSettings(store, vault: vault);
        Assert.Equal("AIza-imported-vault-key-9999", settings.GetKey("google"));
    }

    [Fact]
    public void PolicyBlocksVaultReferenceMutationWhenPersonalKeysDisabled()
    {
        Directory.CreateDirectory(_directory);
        var store = new SettingsService(_directory);
        var vault = new SecretVault(_directory, store.SecretStorage);
        vault.Set(
            new VaultEntry
            {
                Name = "CorpKey",
                Fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["api_key"] = "sk-1234567890" }
            },
            originalName: null);
        var policy = EffectivePolicyService.CreateFromPolicy(new EnterprisePolicy
        {
            Enforced = true,
            Ai = new AiPolicy { AllowPersonalApiKeys = false }
        });
        var settings = new AiProviderSettings(store, policy, vault);
        Assert.Throws<UnauthorizedAccessException>(() => settings.SetVaultReference("openai", "CorpKey", "api_key"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
