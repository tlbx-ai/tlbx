namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class ConversationSegmentDto
{
    public string Provider { get; set; } = string.Empty;
    public string? ProviderName { get; set; }
    public string NativeThreadId { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string? PermissionMode { get; set; }
    public bool? FastMode { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? EndedAtUtc { get; set; }
    public long? LastHandedOffOrder { get; set; }
}

public sealed class ConversationIndexEntryDto
{
    public string ConversationId { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string? TlbxTopic { get; set; }
    public string? AgentTopic { get; set; }
    public string? PreviewText { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string? ActiveSessionId { get; set; }
    public string? HandoffSnapshot { get; set; }
    public List<ConversationSegmentDto> Segments { get; set; } = [];
}

public sealed class GlobalHistoryEntryDto
{
    public string ConversationId { get; set; } = string.Empty;
    public string Source { get; set; } = "tlbx";
    public string WorkingDirectory { get; set; } = string.Empty;
    public string? TlbxTopic { get; set; }
    public string? AgentTopic { get; set; }
    public string? PreviewText { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string ResumeProvider { get; set; } = string.Empty;
    public string ResumeProviderName { get; set; } = string.Empty;
    public string? ResumeModel { get; set; }
    public string? ResumeEffort { get; set; }
    public string? ResumePermissionMode { get; set; }
    public bool? ResumeFastMode { get; set; }
    public string ResumeThreadId { get; set; } = string.Empty;
    public string? ActiveSessionId { get; set; }
    public List<ConversationSegmentDto> Segments { get; set; } = [];
}

public sealed class AgentHarnessModelOptionDto
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public sealed class AgentHarnessCatalogEntryDto
{
    public string Profile { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;
    public bool SupportsResume { get; set; }
    public string? PreferredModel { get; set; }
    public bool ModelsCached { get; set; }
    public List<AgentHarnessModelOptionDto> Models { get; set; } = [];
}

public sealed class AgentHarnessCatalogResponseDto
{
    public List<AgentHarnessCatalogEntryDto> Harnesses { get; set; } = [];
}

public sealed class GlobalHistoryResponseDto
{
    public List<GlobalHistoryEntryDto> Entries { get; set; } = [];
    public List<AgentHarnessCatalogEntryDto> Harnesses { get; set; } = [];
}

public sealed class AgentHarnessHandoffRequest
{
    public string TargetProvider { get; set; } = string.Empty;
    public string? TargetModel { get; set; }
    public string? TargetEffort { get; set; }
    public string? TargetPermissionMode { get; set; }
    public bool? TargetFastMode { get; set; }
    public string? HandoffNote { get; set; }
    public string? Message { get; set; }
}

public sealed class AgentHarnessHandoffResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string FromProvider { get; set; } = string.Empty;
    public string? FromModel { get; set; }
    public string ToProvider { get; set; } = string.Empty;
    public string? ToModel { get; set; }
    public bool ResumedExistingSegment { get; set; }
    public string HandoffMode { get; set; } = "full";
    public int IncludedTurns { get; set; }
    public int SkippedToolCalls { get; set; }
    public int HandoffChars { get; set; }
    public bool PendingInlineDelivery { get; set; }
    public string? ImmediateTurnId { get; set; }
}

public sealed class ResumeGlobalConversationRequest
{
    public string? ConversationId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ResumeThreadId { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string? TlbxTopic { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string? PermissionMode { get; set; }
    public bool? FastMode { get; set; }
}

public sealed class ResumeGlobalConversationResponse
{
    public bool AlreadyOpen { get; set; }
    public SessionInfoDto Session { get; set; } = null!;
    public string? ConversationId { get; set; }
}
