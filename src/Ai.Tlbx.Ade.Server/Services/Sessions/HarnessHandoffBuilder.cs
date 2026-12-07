using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Common.Protocol;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed record HarnessHandoffBuildInput(
    string ConversationId,
    string FromProvider,
    string? FromModel,
    string? FromThreadId,
    string ToProvider,
    string? ToModel,
    string WorkingDirectory,
    string? TlbxTopic,
    string? AgentTopic,
    string? HandoffNote,
    bool IsDelta,
    long? AfterOrder,
    IReadOnlyList<AppServerControlHistoryItem> HistoryItems,
    int MaxChars = HarnessHandoffBuilder.DefaultMaxChars);

public sealed record HarnessHandoffBuildResult(
    string Envelope,
    string HandoffMode,
    int IncludedTurns,
    int SkippedToolCalls,
    long MaxObservedOrder);

public sealed class HarnessHandoffMarkerPayload
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("conv")]
    public string ConversationId { get; set; } = string.Empty;

    [JsonPropertyName("fromProvider")]
    public string FromProvider { get; set; } = string.Empty;

    [JsonPropertyName("fromModel")]
    public string? FromModel { get; set; }

    [JsonPropertyName("fromThreadId")]
    public string? FromThreadId { get; set; }

    [JsonPropertyName("toProvider")]
    public string ToProvider { get; set; } = string.Empty;

    [JsonPropertyName("toModel")]
    public string? ToModel { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "full";

    [JsonPropertyName("turns")]
    public int Turns { get; set; }

    [JsonPropertyName("skippedTools")]
    public int SkippedTools { get; set; }

    [JsonPropertyName("changedFiles")]
    public int ChangedFiles { get; set; }
}

[JsonSerializable(typeof(HarnessHandoffMarkerPayload))]
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
internal sealed partial class HarnessHandoffJsonContext : JsonSerializerContext;

/// <summary>
/// Builds a token-efficient, deterministic handoff envelope directly from the canonical
/// RAM history of an Agent Controller session. Keeps user prompts, assistant responses,
/// compact changed-file paths, and final errors while dropping routine read/search tool
/// calls, reasoning blocks, and raw diffs (~90% token reduction).
/// </summary>
public static class HarnessHandoffBuilder
{
    public const int DefaultMaxChars = 64_000;
    public const string MarkerStartPrefix = "<!-- tlbx:handoff ";
    public const string MarkerStartSuffix = " -->";
    public const string MarkerEnd = "<!-- /tlbx:handoff -->";
    private const int MaxSingleMessageChars = 12_000;
    private const int MaxErrorChars = 1_200;
    private const int MaxChangedFiles = 60;

    private readonly record struct HandoffBlock(string Text, bool IsUser, bool IsAssistant);

    public static HarnessHandoffBuildResult Build(HarnessHandoffBuildInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var maxChars = Math.Clamp(input.MaxChars, 2_000, 128_000);
        long maxObservedOrder = 0;
        var skippedTools = 0;
        var changedFiles = new List<string>();
        var seenChangedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocks = new List<HandoffBlock>();
        var includedTurns = 0;
        var hasPriorConversationTurns = false;

        foreach (var item in input.HistoryItems)
        {
            if (item.Order > maxObservedOrder)
            {
                maxObservedOrder = item.Order;
            }

            if (input.AfterOrder is long afterOrder && item.Order <= afterOrder)
            {
                continue;
            }

            var kind = (item.Kind ?? string.Empty).Trim().ToLowerInvariant();
            switch (kind)
            {
                case "user":
                {
                    // Only unwrap an embedded prior handoff envelope when earlier turns
                    // are not already present in HistoryItems (e.g. after resuming a
                    // post-handoff native thread without an in-memory prefix). Otherwise
                    // re-extracting duplicates every prior hop exponentially.
                    if (!input.IsDelta && !hasPriorConversationTurns)
                    {
                        foreach (var priorLine in ExtractPriorHandoffTranscriptLines(item.Body))
                        {
                            if (priorLine.StartsWith("(... ", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            var priorIsUser = priorLine.StartsWith("User:", StringComparison.Ordinal);
                            var priorIsAssistant = priorLine.StartsWith("Assistant:", StringComparison.Ordinal);
                            blocks.Add(new HandoffBlock(priorLine, priorIsUser, priorIsAssistant));
                            includedTurns++;
                            if (priorIsUser || priorIsAssistant)
                            {
                                hasPriorConversationTurns = true;
                            }
                        }
                    }

                    var cleaned = StripExistingHandoffEnvelope(item.Body);
                    if (string.IsNullOrWhiteSpace(cleaned))
                    {
                        break;
                    }

                    blocks.Add(new HandoffBlock($"User: {Truncate(cleaned, MaxSingleMessageChars)}", IsUser: true, IsAssistant: false));
                    includedTurns++;
                    hasPriorConversationTurns = true;
                    break;
                }
                case "assistant":
                {
                    var body = NormalizeWhitespace(item.Body);
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        break;
                    }

                    blocks.Add(new HandoffBlock($"Assistant: {Truncate(body, MaxSingleMessageChars)}", IsUser: false, IsAssistant: true));
                    includedTurns++;
                    hasPriorConversationTurns = true;
                    break;
                }
                case "plan":
                {
                    var body = NormalizeWhitespace(item.Body);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        blocks.Add(new HandoffBlock($"Plan: {Truncate(body, MaxSingleMessageChars / 2)}", IsUser: false, IsAssistant: false));
                    }

                    break;
                }
                case "error":
                {
                    var errText = NormalizeWhitespace(string.IsNullOrWhiteSpace(item.Body) ? item.Title : item.Body);
                    if (!string.IsNullOrWhiteSpace(errText))
                    {
                        blocks.Add(new HandoffBlock($"Error: {Truncate(errText, MaxErrorChars)}", IsUser: false, IsAssistant: false));
                    }

                    break;
                }
                case "tool":
                {
                    CollectChangedFiles(item, changedFiles, seenChangedFiles);
                    if (IsFailedToolCall(item))
                    {
                        var label = item.ToolPresentation?.Label ?? item.Title ?? item.CommandText ?? "command";
                        var exitSuffix = item.ToolPresentation?.ExitCode is int exitCode
                            ? $" (exit {exitCode.ToString(CultureInfo.InvariantCulture)})"
                            : string.Empty;
                        var detail = NormalizeWhitespace(item.Body);
                        var line = string.IsNullOrWhiteSpace(detail)
                            ? $"Failed tool: {label}{exitSuffix}"
                            : $"Failed tool: {label}{exitSuffix}: {Truncate(detail, MaxErrorChars)}";
                        blocks.Add(new HandoffBlock(line, IsUser: false, IsAssistant: false));
                    }
                    else
                    {
                        skippedTools++;
                    }

                    break;
                }
                case "reasoning":
                case "notice":
                default:
                {
                    if (string.Equals(kind, "reasoning", StringComparison.Ordinal))
                    {
                        skippedTools++;
                    }

                    break;
                }
            }
        }

        var mode = input.IsDelta ? "delta" : "full";
        if (blocks.Count == 0 && string.IsNullOrWhiteSpace(input.HandoffNote) && changedFiles.Count == 0)
        {
            mode = "none";
        }

        var header = new StringBuilder();
        var fromLabel = FormatHarnessModel(input.FromProvider, input.FromModel);
        var toLabel = FormatHarnessModel(input.ToProvider, input.ToModel);
        header.Append(CultureInfo.InvariantCulture, $"[Context handoff ({mode}): {fromLabel} -> {toLabel}");
        if (!string.IsNullOrWhiteSpace(input.WorkingDirectory))
        {
            header.Append(CultureInfo.InvariantCulture, $" | cwd: {input.WorkingDirectory}");
        }

        var effectiveTopic = !string.IsNullOrWhiteSpace(input.TlbxTopic) ? input.TlbxTopic : input.AgentTopic;
        if (!string.IsNullOrWhiteSpace(effectiveTopic))
        {
            header.Append(CultureInfo.InvariantCulture, $" | topic: {effectiveTopic}");
        }

        header.AppendLine("]");

        if (!string.IsNullOrWhiteSpace(input.HandoffNote))
        {
            header.AppendLine($"Handoff note: {Truncate(NormalizeWhitespace(input.HandoffNote), MaxSingleMessageChars)}");
        }

        if (changedFiles.Count > 0)
        {
            var listed = changedFiles.Take(MaxChangedFiles);
            var extra = changedFiles.Count > MaxChangedFiles
                ? $" (+{(changedFiles.Count - MaxChangedFiles).ToString(CultureInfo.InvariantCulture)} more)"
                : string.Empty;
            header.AppendLine($"Changed files: {string.Join(", ", listed)}{extra}");
        }

        var footer = skippedTools > 0
            ? $"Note: {skippedTools.ToString(CultureInfo.InvariantCulture)} routine tool calls/reasoning steps were omitted to save tokens. Use `agent_history` only if you need raw earlier output."
            : string.Empty;

        // Anchor-first + recency selection within the character budget (t3code-style):
        // always prioritize the latest user message, latest assistant message, and the
        // original user request so the core goal is never lost in long threads, then fill
        // backwards from the newest messages until the budget is reached.
        var markerPlaceholderOverhead = 460;
        var bodyBudget = Math.Max(400, maxChars - header.Length - footer.Length - markerPlaceholderOverhead);
        var selectedIndices = new HashSet<int>();
        var usedChars = 0;

        void TrySelectIndex(int index)
        {
            if (index < 0 || index >= blocks.Count || selectedIndices.Contains(index))
            {
                return;
            }

            var cost = blocks[index].Text.Length + 2;
            if (usedChars + cost > bodyBudget && selectedIndices.Count > 0)
            {
                return;
            }

            selectedIndices.Add(index);
            usedChars += cost;
        }

        var lastUserIndex = blocks.FindLastIndex(static b => b.IsUser);
        var lastAssistantIndex = blocks.FindLastIndex(static b => b.IsAssistant);
        var firstUserIndex = blocks.FindIndex(static b => b.IsUser);
        TrySelectIndex(lastUserIndex);
        TrySelectIndex(lastAssistantIndex);
        TrySelectIndex(firstUserIndex);

        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            TrySelectIndex(i);
        }

        var omittedBlocks = blocks.Count - selectedIndices.Count;
        var orderedSelectedIndices = selectedIndices.OrderBy(static idx => idx).ToList();

        if (omittedBlocks > 0 && string.IsNullOrEmpty(footer))
        {
            footer = "Note: Earlier messages were omitted due to the handoff context budget. Use `agent_history` if you need omitted earlier turns.";
        }

        var markerPayload = new HarnessHandoffMarkerPayload
        {
            Version = 1,
            ConversationId = input.ConversationId,
            FromProvider = input.FromProvider,
            FromModel = string.IsNullOrWhiteSpace(input.FromModel) ? null : input.FromModel.Trim(),
            FromThreadId = string.IsNullOrWhiteSpace(input.FromThreadId) ? null : input.FromThreadId.Trim(),
            ToProvider = input.ToProvider,
            ToModel = string.IsNullOrWhiteSpace(input.ToModel) ? null : input.ToModel.Trim(),
            Mode = mode,
            Turns = includedTurns,
            SkippedTools = skippedTools,
            ChangedFiles = changedFiles.Count
        };
        var markerJson = JsonSerializer.Serialize(markerPayload, HarnessHandoffJsonContext.Default.HarnessHandoffMarkerPayload);

        var result = new StringBuilder();
        result.Append(MarkerStartPrefix).Append(markerJson).AppendLine(MarkerStartSuffix);
        result.Append(header);

        if (orderedSelectedIndices.Count > 0)
        {
            result.AppendLine("---");
            var prevIndex = -1;
            foreach (var idx in orderedSelectedIndices)
            {
                var gap = idx - prevIndex - 1;
                if (gap > 0)
                {
                    result.AppendLine(CultureInfo.InvariantCulture, $"(... {gap} earlier messages omitted due to context budget ...)");
                }

                result.AppendLine(blocks[idx].Text);
                prevIndex = idx;
            }

            var trailingGap = blocks.Count - 1 - prevIndex;
            if (trailingGap > 0)
            {
                result.AppendLine(CultureInfo.InvariantCulture, $"(... {trailingGap} messages omitted due to context budget ...)");
            }

            result.AppendLine("---");
        }

        if (!string.IsNullOrEmpty(footer))
        {
            result.AppendLine(footer);
        }

        result.Append(MarkerEnd);

        return new HarnessHandoffBuildResult(
            Envelope: result.ToString(),
            HandoffMode: mode,
            IncludedTurns: includedTurns,
            SkippedToolCalls: skippedTools,
            MaxObservedOrder: maxObservedOrder);
    }

    private static IEnumerable<string> ExtractPriorHandoffTranscriptLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var markerStart = text.IndexOf(MarkerStartPrefix, StringComparison.Ordinal);
        if (markerStart < 0)
        {
            yield break;
        }

        var markerEnd = text.IndexOf(MarkerEnd, markerStart, StringComparison.Ordinal);
        if (markerEnd < 0)
        {
            yield break;
        }

        var envelope = text.Substring(markerStart, markerEnd - markerStart);
        var firstDivider = envelope.IndexOf("\n---\n", StringComparison.Ordinal);
        if (firstDivider < 0)
        {
            firstDivider = envelope.IndexOf("\r\n---\r\n", StringComparison.Ordinal);
        }

        if (firstDivider < 0)
        {
            yield break;
        }

        var contentStart = envelope.IndexOf("\n", firstDivider + 4, StringComparison.Ordinal);
        if (contentStart < 0)
        {
            yield break;
        }

        var secondDivider = envelope.IndexOf("\n---", contentStart, StringComparison.Ordinal);
        if (secondDivider <= contentStart)
        {
            yield break;
        }

        var transcript = envelope.Substring(contentStart + 1, secondDivider - contentStart - 1);
        foreach (var rawLine in transcript.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length > 0)
            {
                yield return line;
            }
        }
    }

    public static string StripExistingHandoffEnvelope(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var working = text;
        while (true)
        {
            var start = working.IndexOf(MarkerStartPrefix, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            var end = working.IndexOf(MarkerEnd, start, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            working = string.Concat(
                working.AsSpan(0, start),
                working.AsSpan(end + MarkerEnd.Length));
        }

        return NormalizeWhitespace(working);
    }

    private static void CollectChangedFiles(
        AppServerControlHistoryItem item,
        List<string> target,
        HashSet<string> seen)
    {
        var category = (item.ToolPresentation?.Category ?? string.Empty).Trim().ToLowerInvariant();
        var itemType = (item.ItemType ?? string.Empty).Trim().ToLowerInvariant();
        var isEdit = category is "edit" or "write" or "file_change" or "filechange" or "patch" or "delete"
            || itemType.Contains("filechange", StringComparison.Ordinal)
            || itemType.Contains("file_change", StringComparison.Ordinal)
            || itemType.Contains("patch", StringComparison.Ordinal);
        if (!isEdit)
        {
            return;
        }

        if (item.ToolPresentation?.Paths is { Count: > 0 } paths)
        {
            foreach (var path in paths)
            {
                AddPath(path, target, seen);
            }
        }
        else if (!string.IsNullOrWhiteSpace(item.ToolPresentation?.Subject))
        {
            AddPath(item.ToolPresentation.Subject, target, seen);
        }
    }

    private static void AddPath(string? rawPath, List<string> target, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        var trimmed = rawPath.Trim();
        if (seen.Add(trimmed))
        {
            target.Add(trimmed);
        }
    }

    private static bool IsFailedToolCall(AppServerControlHistoryItem item)
    {
        if (item.ToolPresentation?.ExitCode is int exitCode && exitCode != 0)
        {
            return true;
        }

        var outcome = (item.ToolPresentation?.Outcome ?? item.Status ?? string.Empty).Trim().ToLowerInvariant();
        return outcome is "failed" or "error";
    }

    private static string FormatHarnessModel(string provider, string? model)
    {
        return string.IsNullOrWhiteSpace(model)
            ? provider
            : $"{provider} ({model.Trim()})";
    }

    private static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    }

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, Math.Max(0, maxChars - 16)).TrimEnd(), " ... [truncated]");
    }
}
