using System.Text.Json.Nodes;
using Ai.Tlbx.Inference;
using Ai.Tlbx.Inference.Configuration;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

/// <summary>Provider credentials belong to this installation, never to bootstrap or browser storage.</summary>
public sealed class AiProviderSettings(SettingsService settings, EffectivePolicyService? policy = null)
{
    private readonly EffectivePolicyService _policy = policy ?? EffectivePolicyService.CreateUnrestricted();
    private readonly Lock _gate = new();
    internal const string LiveVoiceModelId = "gpt-live-1.1";
    internal static readonly string[] Providers = ["openai", "google", "anthropic", "xai"];
    internal static readonly AiModel[] WorkerModels = [
        AiModel.Gpt61Sol, AiModel.Gpt6Luna,
        AiModel.ClaudeSonnet55, AiModel.ClaudeSonnet46,
        AiModel.Gemini4Neon, AiModel.Gemini38Flash, AiModel.Gemini35Flash,
        AiModel.Grok47, AiModel.Grok41Fast];
    private const string ModelKey = "tlbx.ai.worker_model";

    public string? GetKey(string provider)
    {
        if (!Providers.Contains(provider)) throw new ArgumentException("Unknown AI provider.");
        lock (_gate) return settings.SecretStorage.GetSecret("tlbx.ai." + provider);
    }

    public void SetKey(string provider, string? key)
    {
        if (!Providers.Contains(provider)) throw new ArgumentException("Unknown AI provider.");
        var decision = _policy.EvaluateAiProvider(provider, isPersonalKeyMutation: true);
        if (!decision.Allowed) throw new UnauthorizedAccessException(decision.Reason);
        if (key?.Length > 8192 || key?.Any(char.IsControl) == true) throw new ArgumentException("Invalid API key.");
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(key)) settings.SecretStorage.DeleteSecret("tlbx.ai." + provider);
            else settings.SecretStorage.SetSecret("tlbx.ai." + provider, key.Trim());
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

    public JsonObject Status() => new()
    {
        ["providers"] = new JsonArray(Providers.Select(p => (JsonNode)ProviderStatus(p)).ToArray()),
        ["workerModel"] = WorkerModel.ToString(), ["voiceModel"] = LiveVoiceModelId,
        ["workerModels"] = new JsonArray(WorkerModels.Select(m => (JsonNode)new JsonObject {
            ["id"] = m.ToString(), ["name"] = m.ToDisplayName(), ["provider"] = ProviderFor(m) }).ToArray())
    };

    private JsonObject ProviderStatus(string provider)
    {
        var key = GetKey(provider);
        return new JsonObject
        {
            ["id"] = provider,
            ["configured"] = !string.IsNullOrEmpty(key),
            ["forcedEndpoint"] = _policy.GetForcedAiEndpoint(provider),
            ["allowedByPolicy"] = _policy.EvaluateAiProvider(provider, isPersonalKeyMutation: false).Allowed,
            ["keyPreview"] = string.IsNullOrEmpty(key) ? null
                : key.Length <= 12 ? "••••••••"
                : key[..8] + "••••••••" + key[^4..]
        };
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
}
