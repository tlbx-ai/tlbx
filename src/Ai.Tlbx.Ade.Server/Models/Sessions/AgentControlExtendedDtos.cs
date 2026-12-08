using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class AgentSideQuestionRequest
{
    public string Question { get; set; } = string.Empty;
}

public sealed class AgentSideQuestionResponse
{
    public string Answer { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? InputTokens { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OutputTokens { get; set; }
}

public sealed class AgentForkNewSessionRequest
{
    public string? Title { get; set; }
    public string? TurnId { get; set; }
    public string? CursorId { get; set; }
}

public sealed class AgentForkNewSessionResponse
{
    public SessionInfoDto Session { get; set; } = new();
    public string Mode { get; set; } = "native"; // "native" | "handoff"
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeThreadId { get; set; }
}

public sealed class UsageHistoryResponse
{
    public int Days { get; set; } = 30;
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public UsageHistoryTotalsDto Today { get; set; } = new();
    public UsageHistoryTotalsDto Last7Days { get; set; } = new();
    public UsageHistoryTotalsDto Period { get; set; } = new();
    public List<UsageHistoryDailyBucketDto> Daily { get; set; } = [];
    public List<UsageHistoryBreakdownDto> ByProvider { get; set; } = [];
    public List<UsageHistoryBreakdownDto> ByModel { get; set; } = [];
    public List<UsageHistorySessionDto> TopSessions { get; set; } = [];
    public List<UsageHistoryQuotaSnapshotDto> RecentQuotas { get; set; } = [];
}

public sealed class UsageHistoryTotalsDto
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedReadTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long TotalTokens => InputTokens + OutputTokens + CachedReadTokens + ReasoningTokens;
    public decimal CostUsd { get; set; }
    public bool HasEstimatedCost { get; set; }
    public int SessionCount { get; set; }
    public int RecordCount { get; set; }
}

public sealed class UsageHistoryDailyBucketDto
{
    public string Date { get; set; } = string.Empty; // yyyy-MM-dd (UTC)
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedReadTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long TotalTokens => InputTokens + OutputTokens + CachedReadTokens + ReasoningTokens;
    public decimal CostUsd { get; set; }
    public int SessionCount { get; set; }
}

public sealed class UsageHistoryBreakdownDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedReadTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long TotalTokens => InputTokens + OutputTokens + CachedReadTokens + ReasoningTokens;
    public decimal CostUsd { get; set; }
    public bool HasEstimatedCost { get; set; }
    public int SessionCount { get; set; }
}

public sealed class UsageHistorySessionDto
{
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Topic { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkingDirectory { get; set; }
    public DateTimeOffset LastActiveUtc { get; set; }
    public long TotalTokens { get; set; }
    public decimal CostUsd { get; set; }
    public bool CostEstimated { get; set; }
}

public sealed class UsageHistoryQuotaSnapshotDto
{
    public DateTimeOffset RecordedAtUtc { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string LimitId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double UsedPercent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResetsAt { get; set; }
}
