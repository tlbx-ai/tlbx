using System.Diagnostics;
using System.Text;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Voice;
using Ai.Tlbx.Inference;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

/// <summary>
/// Answers ephemeral /btw side-questions using the session's cached canonical history
/// without acquiring the provider turn lock or mutating the main conversation context.
/// </summary>
public sealed class AgentSideQuestionService(
    AiProviderSettings aiProviderSettings,
    SessionAppServerControlHostRuntimeService hostRuntime)
{
    private const int MaxQuestionChars = 4000;
    private const int MaxContextChars = 24000;
    private const int MaxHistoryItems = 30;
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(60) };

    public async Task<AgentSideQuestionResponse> AskAsync(
        string sessionId,
        string? providerHint,
        string? workingDirectory,
        string question,
        CancellationToken ct = default)
    {
        var trimmedQuestion = (question ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmedQuestion))
            throw new ArgumentException("Question is required.");
        if (trimmedQuestion.Length > MaxQuestionChars)
            trimmedQuestion = trimmedQuestion[..MaxQuestionChars];

        var model = ResolveConfiguredModel(providerHint);
        if (model is null)
        {
            throw new InvalidOperationException(
                "No AI provider API key is configured for /btw. Add an OpenAI, Anthropic, Google, or xAI key in Settings -> AI Providers.");
        }

        var contextText = BuildCompactContext(sessionId, workingDirectory);
        var promptBuilder = new StringBuilder();
        if (!string.IsNullOrEmpty(contextText))
        {
            promptBuilder.AppendLine("Current session context (read-only snapshot):");
            promptBuilder.AppendLine(contextText);
            promptBuilder.AppendLine();
        }
        promptBuilder.AppendLine("Side question from the user:");
        promptBuilder.Append(trimmedQuestion);

        var sw = Stopwatch.StartNew();
        var client = aiProviderSettings.CreateClient(SharedHttp);
        var selectedModel = model.Value;
        var completion = await client.CompleteAsync(new CompletionRequest
        {
            Model = selectedModel,
            ReasoningEffort = selectedModel.SupportsThinking() ? "low" : null,
            ServiceTier = "default",
            MaxTokens = 1200,
            SystemMessage =
                "You are answering a quick ephemeral /btw side-question alongside an active coding-agent session. " +
                "Be concise, direct, and grounded in the provided session context. You have no tools and cannot edit files or run commands; " +
                "answer in the user's language and keep code snippets short.",
            Messages = [new ChatMessage { Role = ChatRole.User, Content = promptBuilder.ToString() }]
        }, ct).ConfigureAwait(false);
        sw.Stop();

        return new AgentSideQuestionResponse
        {
            Answer = (completion.Content ?? string.Empty).Trim(),
            Model = selectedModel.ToDisplayName(),
            Provider = AiProviderSettings.ProviderFor(selectedModel),
            DurationMs = sw.ElapsedMilliseconds,
            InputTokens = completion.Usage.InputTokens > 0 ? completion.Usage.InputTokens : null,
            OutputTokens = completion.Usage.OutputTokens > 0 ? completion.Usage.OutputTokens : null
        };
    }

    private AiModel? ResolveConfiguredModel(string? providerHint)
    {
        // Prefer the user's configured worker model if its provider key is present.
        var preferred = aiProviderSettings.WorkerModel;
        if (!string.IsNullOrEmpty(aiProviderSettings.GetKey(AiProviderSettings.ProviderFor(preferred))))
        {
            return preferred;
        }

        // Next prefer a model matching the active harness provider if configured.
        var normalizedHint = (providerHint ?? string.Empty).Trim().ToLowerInvariant();
        var mappedProvider = normalizedHint switch
        {
            "codex" => "openai",
            "claude" => "anthropic",
            "antigravity" or "gemini" => "google",
            "grok" => "xai",
            _ => null
        };
        if (mappedProvider is not null && !string.IsNullOrEmpty(aiProviderSettings.GetKey(mappedProvider)))
        {
            foreach (var candidate in AiProviderSettings.WorkerModels)
            {
                if (AiProviderSettings.ProviderFor(candidate) == mappedProvider)
                    return candidate;
            }
        }

        // Otherwise pick the first configured provider in WorkerModels order.
        foreach (var candidate in AiProviderSettings.WorkerModels)
        {
            if (!string.IsNullOrEmpty(aiProviderSettings.GetKey(AiProviderSettings.ProviderFor(candidate))))
                return candidate;
        }

        return null;
    }

    private string BuildCompactContext(string sessionId, string? workingDirectory)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            sb.Append("Workspace: ").AppendLine(workingDirectory.Trim());
        }

        var snapshot = hostRuntime.TryGetCachedHistoryWindow(sessionId);
        if (snapshot is null || snapshot.History.Count == 0)
        {
            return sb.ToString().Trim();
        }

        var recent = snapshot.History
            .Where(static item => !string.IsNullOrWhiteSpace(item.Body) &&
                item.Kind is "user_message" or "assistant_message" or "command" or "tool_call" or "file_change")
            .TakeLast(MaxHistoryItems)
            .ToList();

        foreach (var item in recent)
        {
            var role = item.Kind switch
            {
                "user_message" => "User",
                "assistant_message" => "Assistant",
                "command" => $"Command ({item.Title})",
                "file_change" => $"File change ({item.Title})",
                _ => $"Tool ({item.Title})"
            };
            var body = item.Body.Trim();
            var limit = item.Kind is "user_message" or "assistant_message" ? 2000 : 500;
            if (body.Length > limit)
                body = body[..limit] + "…";
            var line = $"[{role}]: {body}";
            if (sb.Length + line.Length + 2 > MaxContextChars)
                break;
            sb.AppendLine(line);
        }

        return sb.ToString().Trim();
    }
}
