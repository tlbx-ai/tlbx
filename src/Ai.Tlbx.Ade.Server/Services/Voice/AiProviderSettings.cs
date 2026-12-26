using System.Text.Json.Nodes;
using Ai.Tlbx.Inference;
using Ai.Tlbx.Inference.Configuration;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

/// <summary>
/// Provider credentials belong to this installation and are stored inside tlbx's encrypted SecretVault
/// (either via an auto-managed entry or a user-selected existing vault entry/field), never in settings.json
/// or browser storage.
/// </summary>
public sealed class AiProviderSettings(
    SettingsService settings,
    EffectivePolicyService? policy = null,
    SecretVault? vault = null)
{
    private readonly EffectivePolicyService _policy = policy ?? EffectivePolicyService.CreateUnrestricted();
    private readonly SecretVault _vault = vault ?? new SecretVault(settings.SettingsDirectory, settings.SecretStorage);
    private readonly Lock _gate = new();

    internal const string VoiceProviderGoogle = "google";
    internal const string VoiceProviderOpenAi = "openai";
    internal const string GoogleLiveVoiceModelId = "gemini-4-live";
    internal const string LiveVoiceModelId = "gpt-live-1.1";
    internal const string DefaultVaultField = "api_key";
    internal static readonly string[] Providers = ["openai", "google", "anthropic", "xai"];
    internal static readonly string[] VoiceProviders = [VoiceProviderGoogle, VoiceProviderOpenAi];
    internal static readonly string[] GoogleVoices = ["Aoede", "Puck", "Charon", "Kore", "Fenrir", "Zephyr", "Leda", "Orus"];
    internal static readonly string[] OpenAiVoices = ["marin", "cedar", "nuri", "juni", "flitz", "quartz", "ripple", "willow"];
    internal static readonly AiModel[] WorkerModels = [
        AiModel.Gpt61Sol, AiModel.Gpt6Luna,
        AiModel.ClaudeSonnet55, AiModel.ClaudeSonnet46,
        AiModel.Gemini4Neon, AiModel.Gemini38Flash, AiModel.Gemini35Flash,
        AiModel.Grok47, AiModel.Grok41Fast];
    private const string ModelKey = "tlbx.ai.worker_model";
    private const string VoiceProviderKey = "tlbx.ai.voice_provider";
    private const string LegacyPrefix = "tlbx.ai.";
    private const string VaultRefPrefix = "tlbx.ai.vault_ref.";

    internal static string DefaultVaultEntryName(string provider) => "tlbx-ai-" + provider;

    private sealed record VaultRef(string Entry, string Field);

    public string? GetKey(string provider)
    {
        EnsureValidProvider(provider);
        lock (_gate)
        {
            return ResolveKeyLocked(provider, out _);
        }
    }

    public void SetKey(string provider, string? key)
    {
        EnsureValidProvider(provider);
        EnsureCanMutate(provider);
        if (key?.Length > 8192 || key?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("Invalid API key.");
        }

        lock (_gate)
        {
            var existingRef = TryReadVaultRefLocked(provider);
            settings.SecretStorage.DeleteSecret(LegacyPrefix + provider);

            if (string.IsNullOrWhiteSpace(key))
            {
                settings.SecretStorage.DeleteSecret(VaultRefPrefix + provider);
                if (existingRef is not null && IsManagedEntryName(provider, existingRef.Entry))
                {
                    TryDeleteManagedEntryIfSimpleLocked(existingRef.Entry, existingRef.Field);
                }
                return;
            }

            var trimmed = key.Trim();
            if (existingRef is not null && TryUpdateExistingVaultEntryLocked(existingRef, trimmed))
            {
                return;
            }

            var managedName = DefaultVaultEntryName(provider);
            UpsertManagedVaultEntryLocked(provider, managedName, trimmed);
            WriteVaultRefLocked(provider, new VaultRef(managedName, DefaultVaultField));
        }
    }

    public void SetVaultReference(string provider, string entryName, string fieldName)
    {
        EnsureValidProvider(provider);
        EnsureCanMutate(provider);

        var entry = entryName?.Trim() ?? "";
        var field = fieldName?.Trim() ?? "";
        if (entry.Length == 0 || field.Length == 0)
        {
            throw new ArgumentException("Vault entry and field are required.");
        }

        lock (_gate)
        {
            var vaultEntry = _vault.Get(entry);
            if (vaultEntry.BinaryFields.Contains(field, StringComparer.Ordinal))
            {
                throw new ArgumentException("Binary vault fields cannot be used as API keys.");
            }
            if (!vaultEntry.Fields.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("Selected vault field is missing or empty.");
            }
            if (value.Trim().Length > 8192 || value.Any(char.IsControl))
            {
                throw new ArgumentException("Selected vault field contains an invalid API key.");
            }

            var previousRef = TryReadVaultRefLocked(provider);
            WriteVaultRefLocked(provider, new VaultRef(vaultEntry.Name, field));
            settings.SecretStorage.DeleteSecret(LegacyPrefix + provider);

            // Clean up a previously auto-managed entry when switching to a custom user entry.
            if (previousRef is not null &&
                IsManagedEntryName(provider, previousRef.Entry) &&
                !string.Equals(previousRef.Entry, vaultEntry.Name, StringComparison.Ordinal))
            {
                TryDeleteManagedEntryIfSimpleLocked(previousRef.Entry, previousRef.Field);
            }
        }
    }

    public string VoiceProvider
    {
        get
        {
            lock (_gate)
            {
                var raw = settings.SecretStorage.GetSecret(VoiceProviderKey)?.Trim().ToLowerInvariant();
                return raw is VoiceProviderGoogle or VoiceProviderOpenAi ? raw : VoiceProviderGoogle;
            }
        }
        set
        {
            var normalized = value?.Trim().ToLowerInvariant() ?? "";
            if (!VoiceProviders.Contains(normalized))
            {
                throw new ArgumentException("Unsupported voice provider.");
            }
            lock (_gate) settings.SecretStorage.SetSecret(VoiceProviderKey, normalized);
        }
    }

    public AiModel WorkerModel
    {
        get { lock (_gate) return Enum.TryParse<AiModel>(settings.SecretStorage.GetSecret(ModelKey), out var model)
                && WorkerModels.Contains(model) ? model : AiModel.Gpt61Sol; }
        set { if (!WorkerModels.Contains(value)) throw new ArgumentException("Unsupported worker model.");
            lock (_gate) settings.SecretStorage.SetSecret(ModelKey, value.ToString()); }
    }

    internal static string ProviderFor(AiModel model) => model.GetProvider() switch
    {
        ProviderType.OpenAi => "openai", ProviderType.Google => "google",
        ProviderType.Anthropic => "anthropic", ProviderType.Xai => "xai",
        _ => throw new ArgumentException("Unsupported provider.")
    };

    public JsonObject Status()
    {
        lock (_gate)
        {
            var providersJson = new JsonArray(Providers.Select(p => (JsonNode)ProviderStatusLocked(p)).ToArray());
            var vaultEntries = ListSelectableVaultEntriesLocked();
            var activeVoiceProvider = VoiceProvider;
            var activeVoiceModel = activeVoiceProvider == VoiceProviderGoogle
                ? GoogleLiveVoiceModelId
                : LiveVoiceModelId;
            return new JsonObject
            {
                ["providers"] = providersJson,
                ["vaultEntries"] = vaultEntries,
                ["voiceProvider"] = activeVoiceProvider,
                ["voiceModel"] = activeVoiceModel,
                ["voiceProviders"] = new JsonArray(
                    new JsonObject
                    {
                        ["id"] = VoiceProviderGoogle,
                        ["name"] = "Google Gemini 4 Live (Direct ACP Tools)",
                        ["model"] = GoogleLiveVoiceModelId,
                        ["requiresWorker"] = false,
                        ["voices"] = new JsonArray(GoogleVoices.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray())
                    },
                    new JsonObject
                    {
                        ["id"] = VoiceProviderOpenAi,
                        ["name"] = "OpenAI GPT-Live 1.1 (Worker Orchestration)",
                        ["model"] = LiveVoiceModelId,
                        ["requiresWorker"] = true,
                        ["voices"] = new JsonArray(OpenAiVoices.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray())
                    }),
                ["workerModel"] = WorkerModel.ToString(),
                ["workerModels"] = new JsonArray(WorkerModels.Select(m => (JsonNode)new JsonObject
                {
                    ["id"] = m.ToString(),
                    ["name"] = m.ToDisplayName(),
                    ["provider"] = ProviderFor(m)
                }).ToArray())
            };
        }
    }

    private JsonObject ProviderStatusLocked(string provider)
    {
        var key = ResolveKeyLocked(provider, out var activeRef);
        return new JsonObject
        {
            ["id"] = provider,
            ["configured"] = !string.IsNullOrEmpty(key),
            ["forcedEndpoint"] = _policy.GetForcedAiEndpoint(provider),
            ["allowedByPolicy"] = _policy.EvaluateAiProvider(provider, isPersonalKeyMutation: false).Allowed,
            ["vaultEntry"] = activeRef?.Entry,
            ["vaultField"] = activeRef?.Field,
            ["isManagedVaultEntry"] = activeRef is not null && IsManagedEntryName(provider, activeRef.Entry),
            ["keyPreview"] = string.IsNullOrEmpty(key) ? null
                : key.Length <= 12 ? "••••••••"
                : key[..8] + "••••••••" + key[^4..]
        };
    }

    private JsonArray ListSelectableVaultEntriesLocked()
    {
        var array = new JsonArray();
        VaultInfo[] infos;
        try
        {
            infos = _vault.List();
        }
        catch
        {
            return array;
        }

        foreach (var info in infos)
        {
            var binary = new HashSet<string>(info.BinaryFields, StringComparer.Ordinal);
            var textFields = info.Fields.Where(f => !binary.Contains(f)).ToArray();
            if (textFields.Length == 0) continue;
            array.Add(new JsonObject
            {
                ["name"] = info.Name,
                ["description"] = info.Description,
                ["tags"] = new JsonArray(info.Tags.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                ["fields"] = new JsonArray(textFields.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray())
            });
        }
        return array;
    }

    public AiInferenceClient CreateClient(HttpClient http)
    {
        var options = new AiInferenceOptions();
        if (GetKey("openai") is { } openai) options.AddOpenAi(openai);
        if (GetKey("google") is { } google) options.AddGoogle(google);
        if (GetKey("anthropic") is { } anthropic) options.AddAnthropic(anthropic);
        if (GetKey("xai") is { } xai) options.AddXai(xai);
        return new AiInferenceClient(http, options);
    }

    private string? ResolveKeyLocked(string provider, out VaultRef? resolvedRef)
    {
        var vaultRef = TryReadVaultRefLocked(provider);
        if (vaultRef is not null)
        {
            var fromVault = TryGetVaultFieldValueLocked(vaultRef.Entry, vaultRef.Field);
            if (!string.IsNullOrEmpty(fromVault))
            {
                resolvedRef = vaultRef;
                return fromVault;
            }
            resolvedRef = null;
            return null;
        }

        // Seamless one-time migration from legacy ISecretStorage ("tlbx.ai.<provider>") into SecretVault.
        var legacy = settings.SecretStorage.GetSecret(LegacyPrefix + provider);
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            var trimmed = legacy.Trim();
            var managedName = DefaultVaultEntryName(provider);
            try
            {
                UpsertManagedVaultEntryLocked(provider, managedName, trimmed);
                var migrated = new VaultRef(managedName, DefaultVaultField);
                WriteVaultRefLocked(provider, migrated);
                settings.SecretStorage.DeleteSecret(LegacyPrefix + provider);
                resolvedRef = migrated;
                return trimmed;
            }
            catch
            {
                resolvedRef = null;
                return trimmed;
            }
        }

        // Auto-discover managed vault entries after a SecretVault import on a fresh host.
        var defaultName = DefaultVaultEntryName(provider);
        var imported = TryGetVaultFieldValueLocked(defaultName, DefaultVaultField);
        if (!string.IsNullOrEmpty(imported))
        {
            var discovered = new VaultRef(defaultName, DefaultVaultField);
            WriteVaultRefLocked(provider, discovered);
            resolvedRef = discovered;
            return imported;
        }

        resolvedRef = null;
        return null;
    }

    private string? TryGetVaultFieldValueLocked(string entryName, string fieldName)
    {
        try
        {
            var entry = _vault.Get(entryName);
            if (entry.BinaryFields.Contains(fieldName, StringComparer.Ordinal)) return null;
            if (!entry.Fields.TryGetValue(fieldName, out var value) || string.IsNullOrWhiteSpace(value)) return null;
            return value.Trim();
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private bool TryUpdateExistingVaultEntryLocked(VaultRef existingRef, string trimmedKey)
    {
        try
        {
            var current = _vault.Get(existingRef.Entry);
            if (current.BinaryFields.Contains(existingRef.Field, StringComparer.Ordinal)) return false;
            var updatedFields = new Dictionary<string, string>(current.Fields, StringComparer.Ordinal)
            {
                [existingRef.Field] = trimmedKey
            };
            _vault.Set(current with { Fields = updatedFields }, current.Name);
            return true;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    private void UpsertManagedVaultEntryLocked(string provider, string entryName, string trimmedKey)
    {
        try
        {
            var current = _vault.Get(entryName);
            var updatedFields = new Dictionary<string, string>(current.Fields, StringComparer.Ordinal)
            {
                [DefaultVaultField] = trimmedKey
            };
            var updatedBinary = current.BinaryFields
                .Where(f => !string.Equals(f, DefaultVaultField, StringComparison.Ordinal))
                .ToArray();
            _vault.Set(current with { Fields = updatedFields, BinaryFields = updatedBinary }, current.Name);
        }
        catch (KeyNotFoundException)
        {
            var entry = new VaultEntry
            {
                Name = entryName,
                Description = $"tlbx AI & Voice API key ({provider})",
                Tags = ["ai-provider", provider],
                Fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [DefaultVaultField] = trimmedKey
                },
                BinaryFields = []
            };
            _vault.Set(entry, originalName: null);
        }
    }

    private void TryDeleteManagedEntryIfSimpleLocked(string entryName, string fieldName)
    {
        try
        {
            var current = _vault.Get(entryName);
            if (current.Fields.Count == 1 && current.Fields.ContainsKey(fieldName))
            {
                _vault.Delete(entryName);
            }
        }
        catch (KeyNotFoundException)
        {
        }
    }

    private VaultRef? TryReadVaultRefLocked(string provider)
    {
        var raw = settings.SecretStorage.GetSecret(VaultRefPrefix + provider);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var node = JsonNode.Parse(raw) as JsonObject;
            var entry = node?["entry"]?.GetValue<string>();
            var field = node?["field"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(entry) || string.IsNullOrWhiteSpace(field)) return null;
            return new VaultRef(entry, field);
        }
        catch
        {
            return null;
        }
    }

    private void WriteVaultRefLocked(string provider, VaultRef vaultRef)
    {
        var json = new JsonObject
        {
            ["entry"] = vaultRef.Entry,
            ["field"] = vaultRef.Field
        }.ToJsonString();
        settings.SecretStorage.SetSecret(VaultRefPrefix + provider, json);
    }

    private static bool IsManagedEntryName(string provider, string entryName) =>
        string.Equals(entryName, DefaultVaultEntryName(provider), StringComparison.Ordinal);

    private static void EnsureValidProvider(string provider)
    {
        if (!Providers.Contains(provider)) throw new ArgumentException("Unknown AI provider.");
    }

    private void EnsureCanMutate(string provider)
    {
        var decision = _policy.EvaluateAiProvider(provider, isPersonalKeyMutation: true);
        if (!decision.Allowed) throw new UnauthorizedAccessException(decision.Reason);
    }
}
