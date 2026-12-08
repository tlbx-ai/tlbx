using System.Collections.Concurrent;
using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

/// <summary>
/// Authoritative in-memory store for per-session prompt box drafts (text + uploaded
/// attachment metadata) synchronized across all connected frontends via /ws/state.
/// </summary>
public sealed class SessionDraftSyncService
{
    private const int MaxDraftJsonBytes = 512 * 1024;
    private const int MaxAttachmentsPerDraft = 32;

    private readonly ConcurrentDictionary<string, SessionPromptDraftDto> _drafts = new(StringComparer.Ordinal);
    private long _revisionSequence;

    public event Action<SessionPromptDraftDto>? OnDraftChanged;

    public IReadOnlyList<SessionPromptDraftDto> GetSnapshot(IEnumerable<string>? validSessionIds = null)
    {
        HashSet<string>? valid = validSessionIds is null ? null : new HashSet<string>(validSessionIds, StringComparer.Ordinal);
        var result = new List<SessionPromptDraftDto>();
        foreach (var (sessionId, draft) in _drafts)
        {
            if (valid is not null && !valid.Contains(sessionId)) continue;
            result.Add(Clone(draft));
        }
        return result;
    }

    public SessionPromptDraftDto? GetDraft(string sessionId)
    {
        return _drafts.TryGetValue(sessionId, out var draft) ? Clone(draft) : null;
    }

    public SessionPromptDraftDto Upsert(string sessionId, SessionPromptDraftUpsertRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("sessionId is required.", nameof(sessionId));

        var composerJson = string.IsNullOrWhiteSpace(request.ComposerDraftJson) ? null : request.ComposerDraftJson;
        if (composerJson is not null && composerJson.Length > MaxDraftJsonBytes)
            composerJson = composerJson[..MaxDraftJsonBytes];

        var attachments = (request.Attachments ?? [])
            .Where(static a => !string.IsNullOrWhiteSpace(a.UploadedPath))
            .Take(MaxAttachmentsPerDraft)
            .Select(CloneAttachment)
            .ToList();

        var revision = Interlocked.Increment(ref _revisionSequence);
        var isEmpty = composerJson is null && attachments.Count == 0;
        var dto = new SessionPromptDraftDto
        {
            SessionId = sessionId,
            Revision = revision,
            SourceClientId = request.SourceClientId?.Trim() ?? string.Empty,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ComposerDraftJson = isEmpty ? null : composerJson,
            Attachments = isEmpty ? [] : attachments
        };

        if (isEmpty)
        {
            _drafts.TryRemove(sessionId, out _);
        }
        else
        {
            _drafts[sessionId] = Clone(dto);
        }

        OnDraftChanged?.Invoke(Clone(dto));
        return dto;
    }

    public SessionPromptDraftDto Clear(string sessionId, string? sourceClientId)
    {
        return Upsert(sessionId, new SessionPromptDraftUpsertRequestDto
        {
            SourceClientId = sourceClientId ?? string.Empty,
            ComposerDraftJson = null,
            Attachments = []
        });
    }

    public void RemoveSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _drafts.TryRemove(sessionId, out _);
    }

    private static SessionPromptDraftDto Clone(SessionPromptDraftDto source) => new()
    {
        SessionId = source.SessionId,
        Revision = source.Revision,
        SourceClientId = source.SourceClientId,
        UpdatedAtUtc = source.UpdatedAtUtc,
        ComposerDraftJson = source.ComposerDraftJson,
        Attachments = source.Attachments.Select(CloneAttachment).ToList()
    };

    private static SessionPromptDraftAttachmentDto CloneAttachment(SessionPromptDraftAttachmentDto source) => new()
    {
        Id = source.Id,
        Kind = source.Kind,
        UploadedPath = source.UploadedPath,
        DisplayName = source.DisplayName,
        MimeType = source.MimeType,
        ReferenceCharCount = source.ReferenceCharCount,
        ReferenceKind = source.ReferenceKind,
        ReferenceLabel = source.ReferenceLabel,
        ReferenceLineCount = source.ReferenceLineCount,
        ReferenceOrdinal = source.ReferenceOrdinal,
        SizeBytes = source.SizeBytes
    };
}
