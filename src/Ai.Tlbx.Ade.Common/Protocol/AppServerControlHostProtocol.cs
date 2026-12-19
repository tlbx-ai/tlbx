using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Common.Protocol;

public static class AppServerControlHostProtocol
{
    public const string CurrentVersion = "app-server-control-host-v3";
}

public sealed class AppServerControlQuickSettingsPayload
{
    public List<string> AcknowledgedFields { get; set; } = [];
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string PlanMode { get; set; } = AppServerControlQuickSettings.PlanModeOff;
    public string PermissionMode { get; set; } = AppServerControlQuickSettings.PermissionModeManual;
    public string FastMode { get; set; } = AppServerControlQuickSettings.FastModeOff;
    public List<AppServerControlQuickSettingsOption> ModelOptions { get; set; } = [];
    public List<AppServerControlQuickSettingsOption> EffortOptions { get; set; } = [];
    public List<JsonElement> ConfigOptions { get; set; } = [];
}

public sealed class AppServerControlQuickSettingsOption
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool Hidden { get; set; }
    public bool IsDefault { get; set; }
    public bool? SupportsFastMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AppServerControlQuickSettingsOption>? EffortOptions { get; set; }
}

public sealed class AppServerControlQuestion
{
    public string Id { get; set; } = string.Empty;
    public string Header { get; set; } = string.Empty;
    public string Question { get; set; } = string.Empty;
    public bool MultiSelect { get; set; }
    public bool AllowCustomAnswer { get; set; }
    public bool IsSecret { get; set; }
    public bool Optional { get; set; }
    public List<AppServerControlQuestionOption> Options { get; set; } = [];
}

public sealed class AppServerControlQuestionOption
{
    public string? Value { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class AppServerControlAnsweredQuestion
{
    public string QuestionId { get; set; } = string.Empty;
    public List<string> Answers { get; set; } = [];
}

public sealed class AppServerControlHistoryWindowResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public DateTimeOffset GeneratedAt { get; set; }
    public long LatestSequence { get; set; }
    public int HistoryCount { get; set; }
    public int HistoryWindowStart { get; set; }
    public int HistoryWindowEnd { get; set; }
    public bool HasOlderHistory { get; set; }
    public bool HasNewerHistory { get; set; }
    public AppServerControlSessionSummary Session { get; set; } = new();
    public AppServerControlThreadSummary Thread { get; set; } = new();
    public AppServerControlTurnSummary CurrentTurn { get; set; } = new();
    public AppServerControlQuickSettingsSummary QuickSettings { get; set; } = new();
    public AppServerControlStreamsSummary Streams { get; set; } = new();
    public List<AppServerControlHistoryItem> History { get; set; } = [];
    public List<AppServerControlItemSummary> Items { get; set; } = [];
    public List<AppServerControlRequestSummary> Requests { get; set; } = [];
    public List<AppServerControlRuntimeNotice> Notices { get; set; } = [];
}

public sealed class AppServerControlHistoryPatch
{
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public DateTimeOffset GeneratedAt { get; set; }
    public long LatestSequence { get; set; }
    public int HistoryCount { get; set; }
    public AppServerControlSessionSummary Session { get; set; } = new();
    public AppServerControlThreadSummary Thread { get; set; } = new();
    public AppServerControlTurnSummary CurrentTurn { get; set; } = new();
    public AppServerControlQuickSettingsSummary QuickSettings { get; set; } = new();
    public AppServerControlStreamsSummary Streams { get; set; } = new();
    public List<AppServerControlHistoryItem> HistoryUpserts { get; set; } = [];
    public List<AppServerControlHistoryTextDelta> HistoryTextDeltas { get; set; } = [];
    public List<string> HistoryRemovals { get; set; } = [];
    public List<AppServerControlItemSummary> ItemUpserts { get; set; } = [];
    public List<string> ItemRemovals { get; set; } = [];
    public List<AppServerControlRequestSummary> RequestUpserts { get; set; } = [];
    public List<string> RequestRemovals { get; set; } = [];
    public List<AppServerControlRuntimeNotice> NoticeUpserts { get; set; } = [];
}

public sealed class AppServerControlHistoryTextDelta
{
    public string EntryId { get; set; } = string.Empty;
    public long Order { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? TurnId { get; set; }
    public string? ItemId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? ItemType { get; set; }
    public string? Title { get; set; }
    public int ExpectedBaseLength { get; set; }
    public string AppendBody { get; set; } = string.Empty;
    public bool Streaming { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record AppServerControlSwarmWorker(string Name, string Brief, string State);

public sealed record AppServerControlSwarm(string Id, string Revision, string Title,
    IReadOnlyList<AppServerControlSwarmWorker> Workers);

public sealed class AppServerControlSessionSummary
{
    // Null on ordinary deltas means no change within the current provider thread.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppServerControlSwarm? Swarm { get; set; }

    public string? AgentName { get; set; }
    public AppServerControlUsageSummary? Usage { get; set; }
    public List<AppServerControlCommand> AvailableCommands { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PromptSuggestion { get; set; }
    public bool AvailableCommandsOmitted { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsSessionList { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsNativeMidTurnSteer { get; set; }
    public bool? SupportsSessionResume { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsSessionFork { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsRewind { get; set; }
    public string State { get; set; } = string.Empty;
    public string StateLabel { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastEventAt { get; set; }
    public DateTimeOffset? LastActivityAt { get; set; }
}

public sealed class AppServerControlUsageSummary
{
    public long? ContextUsedTokens { get; set; }
    public long? ContextWindowTokens { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedReadTokens { get; set; }
    public long? CachedWriteTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public decimal? CostAmount { get; set; }
    public string? CostCurrency { get; set; }
    public double? PrimaryRateLimitUsedPercent { get; set; }
    public double? SecondaryRateLimitUsedPercent { get; set; }

    public string? AccountLabel { get; set; }
    public decimal? CreditBalance { get; set; }
    public bool? UnlimitedCredits { get; set; }
    public AccountTokenActivity? Activity { get; set; }
    public string? AccountPlan { get; set; }
    public string? LimitsStatus { get; set; }
    public DateTimeOffset? LimitsCheckedAt { get; set; }
    public List<AppServerControlUsageLimit> Limits { get; set; } = [];

    public AppServerControlUsageSummary Clone()
    {
        var copy = (AppServerControlUsageSummary)MemberwiseClone();
        copy.Limits = Limits.Select(static limit => limit.Clone()).ToList();
        return copy;
    }
}

public sealed class AccountTokenActivity
{
    public long? LifetimeTokens { get; init; }
    public long? PeakDailyTokens { get; init; }
    public long? LongestRunningTurnSec { get; init; }
    public long? CurrentStreakDays { get; init; }
    public long? LongestStreakDays { get; init; }
    public Dictionary<string, long> Daily { get; init; } = new(StringComparer.Ordinal);
}

public sealed class AppServerControlUsageLimit
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double? UsedPercent { get; set; }
    public int? WindowMinutes { get; set; }
    public DateTimeOffset? ResetsAt { get; set; }
    public AppServerControlUsageLimit Clone() => (AppServerControlUsageLimit)MemberwiseClone();
}

public sealed class AppServerControlCommand
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? InputHint { get; set; }
    public JsonElement? Input { get; set; }

    public static List<AppServerControlCommand> CloneMany(IEnumerable<AppServerControlCommand>? commands) =>
        commands?.Select(static command => new AppServerControlCommand
        {
            Name = command.Name, Description = command.Description, InputHint = command.InputHint, Input = command.Input?.Clone()
        }).ToList() ?? [];
}

public sealed class AppServerControlThreadSummary
{
    public AppServerControlGoalState? Goal { get; set; }
    public string ThreadId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string StateLabel { get; set; } = string.Empty;
}

public sealed class AppServerControlTurnSummary
{
    public string? TurnId { get; set; }
    public string State { get; set; } = string.Empty;
    public string StateLabel { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public static class AppServerControlQuickSettings
{
    public const string PlanModeOff = "off";
    public const string PlanModeOn = "on";
    public const string PermissionModeManual = "manual";
    public const string PermissionModeAcceptEdits = "accept-edits";
    public const string PermissionModeAuto = "auto";
    public const string PermissionModeFullAccess = "full-access";
    public const string FastModeOff = "off";
    public const string FastModeOn = "on";

    public static string NormalizePlanMode(string? value)
    {
        return string.Equals(value?.Trim(), PlanModeOn, StringComparison.OrdinalIgnoreCase)
            ? PlanModeOn
            : PlanModeOff;
    }

    public static string NormalizePermissionMode(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            PermissionModeAcceptEdits => PermissionModeAcceptEdits,
            PermissionModeAuto => PermissionModeAuto,
            PermissionModeFullAccess => PermissionModeFullAccess,
            _ => PermissionModeManual
        };
    }

    public static string NormalizeFastMode(string? value)
    {
        return string.Equals(value?.Trim(), FastModeOn, StringComparison.OrdinalIgnoreCase)
            ? FastModeOn
            : FastModeOff;
    }

    public static string? NormalizeOptionalValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public static AppServerControlQuickSettingsSummary CreateSummary(
        string? model,
        string? effort,
        string? planMode,
        string? permissionMode,
        string? defaultPermissionMode = null,
        string? fastMode = null)
    {
        return new AppServerControlQuickSettingsSummary
        {
            Model = NormalizeOptionalValue(model),
            Effort = NormalizeOptionalValue(effort),
            PlanMode = NormalizePlanMode(planMode),
            PermissionMode = NormalizePermissionMode(
                string.IsNullOrWhiteSpace(permissionMode) ? defaultPermissionMode : permissionMode),
            FastMode = NormalizeFastMode(fastMode)
        };
    }

    public static List<AppServerControlQuickSettingsOption> CloneOptions(IEnumerable<AppServerControlQuickSettingsOption>? options)
    {
        if (options is null)
        {
            return [];
        }

        return options
            .Where(static option => !string.IsNullOrWhiteSpace(option.Value))
            .Select(static option => new AppServerControlQuickSettingsOption
            {
                Value = option.Value.Trim(),
                Label = string.IsNullOrWhiteSpace(option.Label) ? option.Value.Trim() : option.Label.Trim(),
                Description = NormalizeOptionalValue(option.Description),
                Hidden = option.Hidden,
                IsDefault = option.IsDefault,
                SupportsFastMode = option.SupportsFastMode,
                EffortOptions = option.EffortOptions is null ? null : CloneOptions(option.EffortOptions)
            })
            .ToList();
    }

    public static AppServerControlQuickSettingsPayload ToPayload(AppServerControlQuickSettingsSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        return new AppServerControlQuickSettingsPayload
        {
            Model = NormalizeOptionalValue(summary.Model),
            Effort = NormalizeOptionalValue(summary.Effort),
            PlanMode = NormalizePlanMode(summary.PlanMode),
            PermissionMode = NormalizePermissionMode(summary.PermissionMode),
            FastMode = NormalizeFastMode(summary.FastMode),
            ModelOptions = CloneOptions(summary.ModelOptions),
            EffortOptions = CloneOptions(summary.EffortOptions),
            AcknowledgedFields = [.. summary.AcknowledgedFields],
            ConfigOptions = CloneConfigOptions(summary.ConfigOptions)
        };
    }

    public static List<JsonElement> CloneConfigOptions(IEnumerable<JsonElement>? options) =>
        options?.Select(static option => option.Clone()).ToList() ?? [];

    public static Dictionary<string, JsonElement> CloneConfigValues(IReadOnlyDictionary<string, JsonElement>? values) =>
        values?.ToDictionary(static entry => entry.Key, static entry => entry.Value.Clone(), StringComparer.Ordinal) ?? new(StringComparer.Ordinal);

    public static string ApplyPlanModePrompt(string? text, string? planMode)
    {
        var prompt = NormalizeOptionalValue(text);
        if (!string.Equals(NormalizePlanMode(planMode), PlanModeOn, StringComparison.Ordinal))
        {
            return prompt ?? string.Empty;
        }

        const string planInstruction =
            "tlbx plan mode is enabled for this turn. Start with a concise step-by-step plan, keep it updated while you work, and use native planning capabilities when available.";

        return string.IsNullOrWhiteSpace(prompt)
            ? planInstruction
            : planInstruction + Environment.NewLine + Environment.NewLine + prompt;
    }
}

public sealed class AppServerControlQuickSettingsSummary
{
    public List<string> AcknowledgedFields { get; set; } = [];
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string PlanMode { get; set; } = AppServerControlQuickSettings.PlanModeOff;
    public string PermissionMode { get; set; } = AppServerControlQuickSettings.PermissionModeManual;
    public string FastMode { get; set; } = AppServerControlQuickSettings.FastModeOff;
    public List<AppServerControlQuickSettingsOption> ModelOptions { get; set; } = [];
    public List<AppServerControlQuickSettingsOption> EffortOptions { get; set; } = [];
    public List<JsonElement> ConfigOptions { get; set; } = [];
    public bool OptionsOmitted { get; set; }
}

public sealed class AppServerControlStreamsSummary
{
    public string AssistantText { get; set; } = string.Empty;
    public string ReasoningText { get; set; } = string.Empty;
    public string ReasoningSummaryText { get; set; } = string.Empty;
    public string PlanText { get; set; } = string.Empty;
    public string CommandOutput { get; set; } = string.Empty;
    public string FileChangeOutput { get; set; } = string.Empty;
    public string UnifiedDiff { get; set; } = string.Empty;
    public bool StreamsOmitted { get; set; }
}

public sealed class AppServerControlToolPresentation
{
    public string Category { get; set; } = "other";
    public string Label { get; set; } = "Used tool";
    public string? ToolName { get; set; }
    public AppServerControlMcpToolPresentation? Mcp { get; set; }
    public string? Subject { get; set; }
    public string? Outcome { get; set; }
    public string? Evidence { get; set; }
    public string? EvidenceKind { get; set; }
    public int? ExitCode { get; set; }
    public int? ResultCount { get; set; }
    public int TotalLineCount { get; set; }
    public int OmittedLineCount { get; set; }
    public List<string> Paths { get; set; } = [];
}

public sealed class AppServerControlMcpToolPresentation
{
    public string? ServerName { get; set; }
    public string? ServerAddress { get; set; }
    public string? Parameters { get; set; }
    public bool ParametersTruncated { get; set; }
}

public static class AppServerControlToolPresentationProtocol
{
    private const int MaxCategoryChars = 32;
    private const int MaxLabelChars = 160;
    private const int MaxToolNameChars = 160;
    private const int MaxSubjectChars = 2_048;
    private const int MaxOutcomeChars = 320;
    private const int MaxEvidenceChars = 4_096;
    private const int MaxEvidenceKindChars = 32;
    private const int MaxPaths = 12;
    private const int MaxPathChars = 1_024;

    public static AppServerControlToolPresentation? Clone(AppServerControlToolPresentation? source)
    {
        if (source is null)
        {
            return null;
        }

        var clone = new AppServerControlToolPresentation
        {
            Category = Bound(source.Category, MaxCategoryChars) ?? "other",
            Label = Bound(source.Label, MaxLabelChars) ?? "Used tool",
            ToolName = Bound(source.ToolName, MaxToolNameChars),
            Mcp = CloneMcp(source.Mcp),
            Subject = Bound(source.Subject, MaxSubjectChars),
            Outcome = Bound(source.Outcome, MaxOutcomeChars),
            Evidence = Bound(source.Evidence, MaxEvidenceChars),
            EvidenceKind = Bound(source.EvidenceKind, MaxEvidenceKindChars),
            ExitCode = source.ExitCode,
            ResultCount = source.ResultCount,
            TotalLineCount = Math.Max(0, source.TotalLineCount),
            OmittedLineCount = Math.Max(0, source.OmittedLineCount)
        };
        foreach (var path in (source.Paths ?? []).Take(MaxPaths))
        {
            var boundedPath = Bound(path, MaxPathChars);
            if (!string.IsNullOrWhiteSpace(boundedPath))
            {
                clone.Paths.Add(boundedPath);
            }
        }
        return clone;
    }

    public static AppServerControlMcpToolPresentation? CloneMcp(AppServerControlMcpToolPresentation? source) =>
        source is null ? null : new()
        {
            ServerName = Bound(source.ServerName, 160),
            ServerAddress = Bound(source.ServerAddress, 2_048),
            Parameters = Bound(source.Parameters, 32_768),
            ParametersTruncated = source.ParametersTruncated || source.Parameters?.Length > 32_768
        };

    private static string? Bound(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return value.Length <= maxChars
            ? value
            : string.Concat(value.AsSpan(0, maxChars - 1), "…");
    }
}

public sealed class AppServerControlHistoryItem
{
    public string EntryId { get; set; } = string.Empty;
    public long Order { get; set; }
    public int EstimatedHeightPx { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? TurnId { get; set; }
    public string? ItemId { get; set; }
    public string? RequestId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? ItemType { get; set; }
    public string? Title { get; set; }
    public string? CommandText { get; set; }
    public AppServerControlToolPresentation? ToolPresentation { get; set; }
    public string Body { get; set; } = string.Empty;
    public List<AppServerControlAttachmentReference> Attachments { get; set; } = [];
    public List<AppServerControlInlineFileReference> FileMentions { get; set; } = [];
    public List<AppServerControlInlineImagePreview> ImagePreviews { get; set; } = [];
    public List<AppServerControlQuestion> Questions { get; set; } = [];
    public List<AppServerControlAnsweredQuestion> Answers { get; set; } = [];
    public bool Streaming { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonIgnore]
    public string? EnrichmentSourceSignature { get; set; }
}

public sealed class AppServerControlInlineFileReference
{
    public string Field { get; set; } = "body";
    public string DisplayText { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string PathKind { get; set; } = "relative";
    public string? ResolvedPath { get; set; }
    public bool Exists { get; set; }
    public bool IsDirectory { get; set; }
    public string? MimeType { get; set; }
    public int? Line { get; set; }
    public int? Column { get; set; }
}

public sealed class AppServerControlInlineImagePreview
{
    public string DisplayPath { get; set; } = string.Empty;
    public string ResolvedPath { get; set; } = string.Empty;
    public string? MimeType { get; set; }
}

public sealed class AppServerControlItemSummary
{
    public string ItemId { get; set; } = string.Empty;
    public List<string> AliasItemIds { get; set; } = [];
    public string? TurnId { get; set; }
    public string ItemType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Detail { get; set; }
    public List<AppServerControlAttachmentReference> Attachments { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AppServerControlPermissionOption
{
    public string OptionId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Kind { get; set; }
}

public sealed class AppServerControlRequestSummary
{
    public string RequestId { get; set; } = string.Empty;
    public string? TurnId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string KindLabel { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public string? ApprovalPurpose { get; set; }
    public string? ApprovalTool { get; set; }
    public List<AppServerControlPermissionOption>? PermissionOptions { get; set; }
    public string? Decision { get; set; }
    public List<AppServerControlQuestion> Questions { get; set; } = [];
    public List<AppServerControlAnsweredQuestion> Answers { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AppServerControlRuntimeNotice
{
    public string EventId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AppServerControlTurnRequest
{
    public string? Text { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string? PlanMode { get; set; }
    public string? PermissionMode { get; set; }
    public string? FastMode { get; set; }
    public Dictionary<string, JsonElement> ConfigValues { get; set; } = new(StringComparer.Ordinal);
    public List<AppServerControlAttachmentReference> Attachments { get; set; } = [];
    public List<AppServerControlTerminalReplayStep> TerminalReplay { get; set; } = [];
}

public sealed class AppServerControlGoalSetRequest
{
    public string Operation { get; set; } = "set";
    public string ExpectedThreadId { get; set; } = string.Empty;
    public string? ExpectedTurnId { get; set; }
    public string? Objective { get; set; }
    public string? Status { get; set; }
    // Missing budget preserves it; an explicit JSON null clears it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement TokenBudget { get; set; }
    public bool InterruptActiveTurn { get; set; }
}

public sealed class AppServerControlAttachmentReference
{
    public string Kind { get; set; } = "file";
    public string Path { get; set; } = string.Empty;
    public string? MimeType { get; set; }
    public string? DisplayName { get; set; }
}

public sealed class AppServerControlTerminalReplayStep
{
    public string Kind { get; set; } = "text";
    public string? Text { get; set; }
    public string? Path { get; set; }
    public string? MimeType { get; set; }
    public bool UseBracketedPaste { get; set; }
}

public sealed class AppServerControlTurnStartResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string ThreadId { get; set; } = string.Empty;
    public string? TurnId { get; set; }
    public string Status { get; set; } = "accepted";
    public AppServerControlQuickSettingsSummary QuickSettings { get; set; } = new();
}

public sealed class AppServerControlInterruptRequest
{
    public string? TurnId { get; set; }
}

/// <summary>Patch keys are presence-sensitive: omitted and explicit JSON null remain distinct.</summary>
public sealed class AppServerControlConfigureRequest
{
    public string ExpectedThreadId { get; set; } = string.Empty;
    // Null explicitly guards an idle runtime; a non-null value must match the active turn exactly.
    public string? ExpectedTurnId { get; set; }
    public Dictionary<string, JsonElement> Settings { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AppServerControlConfigureResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string ThreadId { get; set; } = string.Empty;
    public string? TurnId { get; set; }
    public string Status { get; set; } = "applied";
    public string ThreadStatus { get; set; } = "notRequested";
    public string ThreadScope { get; set; } = "subsequentTurns";
    public string TurnStatus { get; set; } = "notRequested";
    public string TurnScope { get; set; } = "subsequentCaptures";
    // Provider readback, never a copy of the browser draft.
    public Dictionary<string, JsonElement> EffectiveSettings { get; set; } = new(StringComparer.Ordinal);
    // A control acknowledgement need not provide actual readback (notably Claude effort clamping).
    public Dictionary<string, JsonElement> ConfirmedSettings { get; set; } = new(StringComparer.Ordinal);
    public List<string> DeferredFields { get; set; } = [];
    public List<string> UnconfirmedFields { get; set; } = [];
    public Dictionary<string, string> FieldErrors { get; set; } = new(StringComparer.Ordinal);
    public string? Detail { get; set; }
}

public sealed class AppServerControlSteerRequest
{
    public string? Text { get; set; }
    public string? ExpectedTurnId { get; set; }
    public List<AppServerControlAttachmentReference> Attachments { get; set; } = [];
}

public sealed class AppServerControlRequestDecisionRequest
{
    public string Decision { get; set; } = "accept";
    public string? OptionId { get; set; }
}

public sealed class AppServerControlUserInputAnswerRequest
{
    public List<AppServerControlAnsweredQuestion> Answers { get; set; } = [];
}

public sealed class AppServerControlCommandAcceptedResponse
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Decision { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AppServerControlAnsweredQuestion>? Answers { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string Status { get; set; } = "accepted";
    public string? RequestId { get; set; }
    public string? TurnId { get; set; }
    public AppServerControlConfigureResponse? Configuration { get; set; }
    public AppServerControlGoalResponse? Goal { get; set; }
}

public sealed class AppServerControlHistoryWindowRequest
{
    public int? StartIndex { get; set; }
    public int? Count { get; set; }
    public int? ViewportWidth { get; set; }
    public string? WindowRevision { get; set; }
}

public sealed class AppServerControlWsRequestMessage
{
    public string Type { get; set; } = "request";
    public string Id { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public long? AfterSequence { get; set; }
    public string? RequestId { get; set; }
    public AppServerControlHistoryWindowRequest? HistoryWindow { get; set; }
    public AppServerControlTurnRequest? Turn { get; set; }
    public AppServerControlInterruptRequest? Interrupt { get; set; }
    public AppServerControlRequestDecisionRequest? RequestDecision { get; set; }
    public AppServerControlUserInputAnswerRequest? UserInputAnswer { get; set; }
    public AppServerControlGoalSetRequest? GoalSet { get; set; }
    public AppServerControlConfigureRequest? Configure { get; set; }
}

public sealed class AppServerControlWsSubscriptionMessage
{
    public string Type { get; set; } = "subscribe";
    public string SessionId { get; set; } = string.Empty;
    public long AfterSequence { get; set; }
    public AppServerControlHistoryWindowRequest? HistoryWindow { get; set; }
}

public sealed class AppServerControlWsAckMessage
{
    public string Type { get; set; } = "ack";
    public string Id { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
}

public sealed class AppServerControlWsErrorMessage
{
    public string Type { get; set; } = "error";
    public string? Id { get; set; }
    public string? Action { get; set; }
    public string? SessionId { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class AppServerControlWsHistoryWindowMessage
{
    public string Type { get; set; } = "history.window";
    public string? Id { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string? WindowRevision { get; set; }
    public AppServerControlHistoryWindowResponse HistoryWindow { get; set; } = new();
}

public sealed class AppServerControlWsHistoryPatchMessage
{
    public string Type { get; set; } = "history.patch";
    public string SessionId { get; set; } = string.Empty;
    public AppServerControlHistoryPatch Patch { get; set; } = new();
}

public sealed class AppServerControlWsTurnStartedMessage
{
    public string Type { get; set; } = "turnStarted";
    public string Id { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public AppServerControlTurnStartResponse Response { get; set; } = new();
}

public sealed class AppServerControlWsCommandAcceptedMessage
{
    public string Type { get; set; } = "commandAccepted";
    public string Id { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public AppServerControlCommandAcceptedResponse Response { get; set; } = new();
}

public sealed class AppServerControlHostHello
{
    public string ProtocolVersion { get; set; } = AppServerControlHostProtocol.CurrentVersion;
    public string HostKind { get; set; } = "mtagenthost";
    public string HostVersion { get; set; } = "dev";
    public string? McpScopeIdentity { get; set; }
    public List<string> Providers { get; set; } = [];
    public List<string> Capabilities { get; set; } = [];
}

public sealed class AppServerControlAttachRuntimeRequest
{
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string? RuntimeKind { get; set; }
    public string WorkingDirectory { get; set; } = string.Empty;
    public string? InstanceId { get; set; }
    public string? OwnerToken { get; set; }
    public SessionAgentAttachPoint? AttachPoint { get; set; }
    public string? ExecutablePath { get; set; }
    public string? AgentName { get; set; }
    public List<string> ExecutableArguments { get; set; } = [];
    public Dictionary<string, string?> EnvironmentVariables { get; set; } = new(StringComparer.Ordinal);
    public string? AuthenticationMethodId { get; set; }
    public bool JetBrainsAir { get; set; }
    public string? UserProfileDirectory { get; set; }
    public string? ResumeThreadId { get; set; }
    public bool ForkSession { get; set; }
    public List<string> AdditionalDirectories { get; set; } = [];
    public string? SystemPromptMode { get; set; }
    public string? SystemPromptText { get; set; }
    public List<AppServerControlHttpMcpServer> AdditionalMcpHttpServers { get; set; } = [];
    /// <summary>Trusted per-runtime MCP configuration, carried only over the owned host IPC.</summary>
    public AppServerControlMcpServer? McpServer { get; set; }
    public bool McpPrepareOnly { get; set; }
}

public sealed class AppServerControlHttpMcpServer
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AppServerControlSessionListRequest
{
    public string? Cwd { get; set; }
    public string? Cursor { get; set; }
    public string? Archived { get; set; }
}

public sealed class AppServerControlSessionListEntry
{
    public string SessionId { get; set; } = string.Empty;
    public string Cwd { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? UpdatedAt { get; set; }
    public bool Archived { get; set; }
    public List<string> AdditionalDirectories { get; set; } = [];
}

public sealed class AppServerControlSessionListResponse
{
    public List<AppServerControlSessionListEntry> Sessions { get; set; } = [];
    public string? NextCursor { get; set; }
}

public sealed class AppServerControlSessionTargetRequest
{
    public string ProviderSessionId { get; set; } = string.Empty;
}

public sealed class AppServerControlSessionForkRequest
{
    public string? ProviderSessionId { get; set; }
    public string? CursorId { get; set; }
    public string? TurnId { get; set; }
    public string? Title { get; set; }
    public string? Cwd { get; set; }
    public List<string> AdditionalDirectories { get; set; } = [];
    public string? SystemPromptMode { get; set; }
    public string? SystemPromptText { get; set; }
    public Dictionary<string, JsonElement> ConfigOptions { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AppServerControlCompactRequest
{
    public string? Instructions { get; set; }
}

public sealed class AppServerControlRewindRequest
{
    public string? TurnId { get; set; }
    public string? MessageId { get; set; }
    public bool Unrevert { get; set; }
}

public sealed class AppServerControlSessionForkResponse
{
    public string SessionId { get; set; } = string.Empty;
    public List<JsonElement> ConfigOptions { get; set; } = [];
    public List<AppServerControlCommand> AvailableCommands { get; set; } = [];
}

public sealed class AppServerControlSessionTitleRequest
{
    public string? ProviderSessionId { get; set; }
    public string Title { get; set; } = string.Empty;
}

public sealed class AppServerControlProviderConfigRequest
{
    public string ProviderId { get; set; } = string.Empty;
    public string? ApiType { get; set; }
    public string? BaseUrl { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AppServerControlMcpMessageRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public JsonElement? Params { get; set; }
    public string? ProviderSessionId { get; set; }
    public string? ToolCallId { get; set; }
}

public sealed class AppServerControlMcpServer
{
    public string? ScopeIdentity { get; set; }
    public string? DisplayAddress { get; set; }
    public string Command { get; set; } = string.Empty;
    public List<string> Arguments { get; set; } = [];
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AppServerControlHostHistoryWindowRequest
{
    public int? StartIndex { get; set; }
    public int? Count { get; set; }
    public int? ViewportWidth { get; set; }
}

public sealed class AppServerControlHostGitMetadata
{
    public List<TtyHostGitRepoMetadata> Repos { get; set; } = [];
}

public sealed class AppServerControlHostCommandEnvelope
{
    public string ProtocolVersion { get; set; } = AppServerControlHostProtocol.CurrentVersion;
    public string CommandId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public AppServerControlAttachRuntimeRequest? AttachRuntime { get; set; }
    public AppServerControlTurnRequest? StartTurn { get; set; }
    public AppServerControlSteerRequest? SteerTurn { get; set; }
    public AppServerControlInterruptRequest? InterruptTurn { get; set; }
    public AppServerControlRequestResolutionCommand? ResolveRequest { get; set; }
    public AppServerControlUserInputResolutionCommand? ResolveUserInput { get; set; }
    public AppServerControlGoalSetRequest? SetGoal { get; set; }
    public AppServerControlConfigureRequest? Configure { get; set; }
    public AppServerControlHostHistoryWindowRequest? HistoryWindow { get; set; }
    public AppServerControlHostGitMetadata? GitMetadata { get; set; }
    public AppServerControlCancelTargetRequest? CancelTarget { get; set; }
    public AppServerControlSessionListRequest? ListSessions { get; set; }
    public AppServerControlSessionTargetRequest? SessionTarget { get; set; }
    public AppServerControlSessionForkRequest? ForkSession { get; set; }
    public AppServerControlCompactRequest? Compact { get; set; }
    public AppServerControlRewindRequest? Rewind { get; set; }
    public AppServerControlSessionTitleRequest? SessionTitle { get; set; }
    public AppServerControlProviderConfigRequest? ProviderConfig { get; set; }
    public AppServerControlMcpMessageRequest? McpMessage { get; set; }
}

public sealed class AppServerControlCancelTargetRequest
{
    public string TargetId { get; set; } = string.Empty;
}

public sealed class AppServerControlRequestResolutionCommand
{
    public string RequestId { get; set; } = string.Empty;
    public string Decision { get; set; } = "accept";
    public string? OptionId { get; set; }
}

public sealed class AppServerControlUserInputResolutionCommand
{
    public string RequestId { get; set; } = string.Empty;
    public List<AppServerControlAnsweredQuestion> Answers { get; set; } = [];
}

public sealed class AppServerControlHostCommandResultEnvelope
{
    public string? McpScopeIdentity { get; set; }
    public string? McpProviderThreadId { get; set; }
    public string ProtocolVersion { get; set; } = AppServerControlHostProtocol.CurrentVersion;
    public string CommandId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string Status { get; set; } = "accepted";
    public string? Message { get; set; }
    public AppServerControlTurnStartResponse? TurnStarted { get; set; }
    public AppServerControlCommandAcceptedResponse? Accepted { get; set; }
    public AppServerControlConfigureResponse? Configured { get; set; }
    public AppServerControlUsageSummary? Usage { get; set; }
    public AppServerControlHistoryWindowResponse? HistoryWindow { get; set; }
    public AppServerControlHostGitMetadata? GitMetadata { get; set; }
    public AppServerControlSessionListResponse? SessionList { get; set; }
    public AppServerControlSessionForkResponse? ForkedSession { get; set; }
    public JsonElement? RawPayload { get; set; }
}

public sealed class AppServerControlHostHistoryPatchEnvelope
{
    public string? McpScopeIdentity { get; set; }
    public string ProtocolVersion { get; set; } = AppServerControlHostProtocol.CurrentVersion;
    public string SessionId { get; set; } = string.Empty;
    public AppServerControlHistoryPatch Patch { get; set; } = new();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppServerControlHostHello))]
[JsonSerializable(typeof(AppServerControlHostCommandEnvelope))]
[JsonSerializable(typeof(AppServerControlHostCommandResultEnvelope))]
[JsonSerializable(typeof(AppServerControlAttachRuntimeRequest))]
[JsonSerializable(typeof(AppServerControlHostHistoryWindowRequest))]
[JsonSerializable(typeof(AppServerControlHostGitMetadata))]
[JsonSerializable(typeof(List<TtyHostGitRepoMetadata>))]
[JsonSerializable(typeof(SessionAgentAttachPoint))]
[JsonSerializable(typeof(AppServerControlRequestResolutionCommand))]
[JsonSerializable(typeof(AppServerControlUserInputResolutionCommand))]
[JsonSerializable(typeof(AppServerControlTurnRequest))]
[JsonSerializable(typeof(AppServerControlSteerRequest))]
[JsonSerializable(typeof(AppServerControlConfigureRequest))]
[JsonSerializable(typeof(AppServerControlConfigureResponse))]
[JsonSerializable(typeof(AppServerControlGoalSetRequest))]
[JsonSerializable(typeof(AppServerControlGoalState))]
[JsonSerializable(typeof(AppServerControlGoalSummary))]
[JsonSerializable(typeof(AppServerControlGoalResponse))]
[JsonSerializable(typeof(AppServerControlAttachmentReference))]
[JsonSerializable(typeof(AppServerControlTurnStartResponse))]
[JsonSerializable(typeof(AppServerControlInterruptRequest))]
[JsonSerializable(typeof(AppServerControlRequestDecisionRequest))]
[JsonSerializable(typeof(AppServerControlUserInputAnswerRequest))]
[JsonSerializable(typeof(AppServerControlCommandAcceptedResponse))]
[JsonSerializable(typeof(AppServerControlHistoryWindowRequest))]
[JsonSerializable(typeof(AppServerControlWsRequestMessage))]
[JsonSerializable(typeof(AppServerControlWsSubscriptionMessage))]
[JsonSerializable(typeof(AppServerControlWsAckMessage))]
[JsonSerializable(typeof(AppServerControlWsErrorMessage))]
[JsonSerializable(typeof(AppServerControlWsHistoryWindowMessage))]
[JsonSerializable(typeof(AppServerControlWsHistoryPatchMessage))]
[JsonSerializable(typeof(AppServerControlWsTurnStartedMessage))]
[JsonSerializable(typeof(AppServerControlWsCommandAcceptedMessage))]
[JsonSerializable(typeof(AppServerControlQuickSettingsPayload))]
[JsonSerializable(typeof(AppServerControlQuickSettingsSummary))]
[JsonSerializable(typeof(AppServerControlQuickSettingsOption))]
[JsonSerializable(typeof(AppServerControlQuestion))]
[JsonSerializable(typeof(List<AppServerControlQuestion>))]
[JsonSerializable(typeof(AppServerControlQuestionOption))]
[JsonSerializable(typeof(List<AppServerControlQuestionOption>))]
[JsonSerializable(typeof(AppServerControlAnsweredQuestion))]
[JsonSerializable(typeof(List<AppServerControlAnsweredQuestion>))]
[JsonSerializable(typeof(AppServerControlHistoryWindowResponse))]
[JsonSerializable(typeof(AppServerControlHistoryPatch))]
[JsonSerializable(typeof(AppServerControlSessionSummary))]
[JsonSerializable(typeof(AppServerControlThreadSummary))]
[JsonSerializable(typeof(AppServerControlTurnSummary))]
[JsonSerializable(typeof(AppServerControlStreamsSummary))]
[JsonSerializable(typeof(AppServerControlHistoryItem))]
[JsonSerializable(typeof(List<AppServerControlHistoryItem>))]
[JsonSerializable(typeof(AppServerControlInlineFileReference))]
[JsonSerializable(typeof(List<AppServerControlInlineFileReference>))]
[JsonSerializable(typeof(AppServerControlInlineImagePreview))]
[JsonSerializable(typeof(List<AppServerControlInlineImagePreview>))]
[JsonSerializable(typeof(AppServerControlItemSummary))]
[JsonSerializable(typeof(List<AppServerControlItemSummary>))]
[JsonSerializable(typeof(AppServerControlRequestSummary))]
[JsonSerializable(typeof(List<AppServerControlRequestSummary>))]
[JsonSerializable(typeof(AppServerControlRuntimeNotice))]
[JsonSerializable(typeof(List<AppServerControlRuntimeNotice>))]
[JsonSerializable(typeof(AppServerControlHostHistoryPatchEnvelope))]
[JsonSerializable(typeof(AppServerControlCancelTargetRequest))]
[JsonSerializable(typeof(AppServerControlHttpMcpServer))]
[JsonSerializable(typeof(AppServerControlSessionListRequest))]
[JsonSerializable(typeof(AppServerControlSessionListEntry))]
[JsonSerializable(typeof(AppServerControlSessionListResponse))]
[JsonSerializable(typeof(AppServerControlSessionTargetRequest))]
[JsonSerializable(typeof(AppServerControlSessionForkRequest))]
[JsonSerializable(typeof(AppServerControlSessionForkResponse))]
[JsonSerializable(typeof(AppServerControlCompactRequest))]
[JsonSerializable(typeof(AppServerControlRewindRequest))]
[JsonSerializable(typeof(AppServerControlSessionTitleRequest))]
[JsonSerializable(typeof(AppServerControlProviderConfigRequest))]
[JsonSerializable(typeof(AppServerControlMcpMessageRequest))]
public partial class AppServerControlHostJsonContext : JsonSerializerContext
{
}













