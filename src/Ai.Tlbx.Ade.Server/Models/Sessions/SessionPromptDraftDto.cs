namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SessionPromptDraftAttachmentDto
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = "file";
    public string UploadedPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? MimeType { get; set; }
    public int? ReferenceCharCount { get; set; }
    public string? ReferenceKind { get; set; }
    public string? ReferenceLabel { get; set; }
    public int? ReferenceLineCount { get; set; }
    public int? ReferenceOrdinal { get; set; }
    public long SizeBytes { get; set; }
}

public sealed class SessionPromptDraftDto
{
    public string SessionId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string SourceClientId { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string? ComposerDraftJson { get; set; }
    public List<SessionPromptDraftAttachmentDto> Attachments { get; set; } = [];
}

public sealed class SessionPromptDraftUpsertRequestDto
{
    public string SourceClientId { get; set; } = string.Empty;
    public string? ComposerDraftJson { get; set; }
    public List<SessionPromptDraftAttachmentDto> Attachments { get; set; } = [];
}

public sealed class PromptDraftSnapshotMessage
{
    public string Type { get; set; } = "prompt-drafts-snapshot";
    public List<SessionPromptDraftDto> Drafts { get; set; } = [];
}

public sealed class PromptDraftUpdatedMessage
{
    public string Type { get; set; } = "prompt-draft-updated";
    public SessionPromptDraftDto Draft { get; set; } = new();
}
