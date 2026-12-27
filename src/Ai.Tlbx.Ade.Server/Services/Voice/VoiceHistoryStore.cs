using System.Text.Json;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

public sealed record VoiceHistoryEntry(
    int Seq,
    DateTimeOffset TimestampUtc,
    string Role,
    string Kind,
    string Content,
    string? ToolName = null,
    string? ToolCallId = null,
    string? ToolArgsJson = null,
    bool? Success = null);

public sealed class VoiceHistorySession
{
    public string Id { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Voice { get; set; } = "";
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? EndedAtUtc { get; set; }
    public string Status { get; set; } = "active";
    public string? Error { get; set; }
    public List<VoiceHistoryEntry> Entries { get; set; } = [];
}

public sealed record VoiceHistorySessionSummary(
    string Id,
    string Provider,
    string Model,
    string Voice,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    string Status,
    string? Error,
    bool IsActive,
    int EntryCount,
    int ToolCallCount,
    int FailedToolCallCount,
    string? LastMessagePreview);

public sealed record VoiceHistoryListResponse(List<VoiceHistorySessionSummary> Sessions);

public sealed record VoiceHistoryDetailResponse(
    string Id,
    string Provider,
    string Model,
    string Voice,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    string Status,
    string? Error,
    bool IsActive,
    int TotalEntries,
    List<VoiceHistoryEntry> Entries);

/// <summary>
/// Persists recent Voice Assistant conversations (transcripts, tool calls + arguments + results, and errors)
/// so agents (via tlbx MCP/REST) and browsers can inspect active and past voice sessions.
/// </summary>
public sealed class VoiceHistoryStore
{
    public const int MaxSessions = 25;
    public const int MaxEntriesPerSession = 300;
    public const int MaxContentChars = 12000;
    public const int MaxArgsChars = 4000;

    private readonly string _filePath;
    private readonly Lock _gate = new();
    private List<VoiceHistorySession>? _sessions;
    private readonly HashSet<string> _activeSessionIds = new(StringComparer.Ordinal);

    public VoiceHistoryStore(SettingsService settings)
        : this(Path.Combine(settings.SettingsDirectory, "voice-history.json"))
    {
    }

    public VoiceHistoryStore(string filePath)
    {
        _filePath = filePath;
    }

    private List<VoiceHistorySession> LoadUnlocked()
    {
        if (_sessions is not null) return _sessions;
        if (!File.Exists(_filePath))
        {
            _sessions = [];
            return _sessions;
        }
        try
        {
            var loaded = JsonSerializer.Deserialize(
                File.ReadAllBytes(_filePath),
                AppJsonContext.Default.ListVoiceHistorySession);
            _sessions = loaded ?? [];
            // Any session left marked active from a previous server process is now closed.
            foreach (var session in _sessions)
            {
                if (string.Equals(session.Status, "active", StringComparison.OrdinalIgnoreCase))
                {
                    session.Status = "ended";
                    session.EndedAtUtc ??= session.Entries.LastOrDefault()?.TimestampUtc ?? session.StartedAtUtc;
                }
            }
        }
        catch
        {
            _sessions = [];
        }
        return _sessions;
    }

    private void SaveUnlocked(List<VoiceHistorySession> sessions)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var temp = _filePath + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, sessions, AppJsonContext.Default.ListVoiceHistorySession);
            stream.Flush(true);
        }
        File.Move(temp, _filePath, overwrite: true);
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= maxChars ? value : string.Concat(value.AsSpan(0, maxChars - 1), "…");
    }

    public string StartSession(string provider, string model, string voice)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var now = DateTimeOffset.UtcNow;
        var session = new VoiceHistorySession
        {
            Id = id,
            Provider = provider,
            Model = model,
            Voice = voice,
            StartedAtUtc = now,
            Status = "active",
            Entries = []
        };

        lock (_gate)
        {
            var sessions = LoadUnlocked();
            sessions.Insert(0, session);
            _activeSessionIds.Add(id);
            while (sessions.Count > MaxSessions)
            {
                var removed = sessions[^1];
                sessions.RemoveAt(sessions.Count - 1);
                _activeSessionIds.Remove(removed.Id);
            }
            SaveUnlocked(sessions);
        }
        return id;
    }

    public void AppendMessage(string sessionId, string role, string content)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(content)) return;
        AppendEntry(sessionId, role, "message", Truncate(content.Trim(), MaxContentChars));
    }

    public void AppendToolCall(string sessionId, string toolName, string argsJson, string? toolCallId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(toolName)) return;
        var trimmedArgs = Truncate(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson.Trim(), MaxArgsChars);
        AppendEntry(
            sessionId,
            role: "assistant",
            kind: "tool_call",
            content: $"Calling tool: {toolName}",
            toolName: toolName,
            toolCallId: toolCallId,
            toolArgsJson: trimmedArgs);
    }

    public void AppendToolResult(string sessionId, string toolName, string resultJson, bool success, string? toolCallId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(toolName)) return;
        AppendEntry(
            sessionId,
            role: "tool",
            kind: "tool_result",
            content: Truncate(resultJson, MaxContentChars),
            toolName: toolName,
            toolCallId: toolCallId,
            success: success);
    }

    public void AppendError(string sessionId, string message)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(message)) return;
        AppendEntry(sessionId, role: "error", kind: "error", content: Truncate(message.Trim(), MaxContentChars), success: false);
    }

    public void EndSession(string sessionId, string status = "ended", string? error = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_gate)
        {
            var sessions = LoadUnlocked();
            _activeSessionIds.Remove(sessionId);
            var session = sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (session is null) return;
            session.Status = string.IsNullOrWhiteSpace(status) ? "ended" : status;
            session.EndedAtUtc = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(error)) session.Error = Truncate(error.Trim(), 1000);
            SaveUnlocked(sessions);
        }
    }

    public VoiceHistoryListResponse ListSessions(int limit = 20)
    {
        var bounded = Math.Clamp(limit, 1, MaxSessions);
        lock (_gate)
        {
            var sessions = LoadUnlocked();
            var summaries = sessions.Take(bounded).Select(s =>
            {
                var toolCalls = 0;
                var failedTools = 0;
                string? preview = null;
                foreach (var entry in s.Entries)
                {
                    if (entry.Kind == "tool_call") toolCalls++;
                    else if (entry.Kind == "tool_result" && entry.Success == false) failedTools++;
                    if (entry.Kind == "message" && !string.IsNullOrWhiteSpace(entry.Content))
                    {
                        preview = Truncate(entry.Content, 160);
                    }
                }

                return new VoiceHistorySessionSummary(
                    s.Id,
                    s.Provider,
                    s.Model,
                    s.Voice,
                    s.StartedAtUtc,
                    s.EndedAtUtc,
                    s.Status,
                    s.Error,
                    _activeSessionIds.Contains(s.Id),
                    s.Entries.Count,
                    toolCalls,
                    failedTools,
                    preview);
            }).ToList();

            return new VoiceHistoryListResponse(summaries);
        }
    }

    public VoiceHistoryDetailResponse? GetSession(string sessionIdOrLatest, int limit = 150, int afterSeq = 0)
    {
        if (string.IsNullOrWhiteSpace(sessionIdOrLatest)) return null;
        var bounded = Math.Clamp(limit, 1, MaxEntriesPerSession);
        var target = sessionIdOrLatest.Trim();

        lock (_gate)
        {
            var sessions = LoadUnlocked();
            VoiceHistorySession? session = string.Equals(target, "latest", StringComparison.OrdinalIgnoreCase)
                ? sessions.FirstOrDefault(s => _activeSessionIds.Contains(s.Id)) ?? sessions.FirstOrDefault()
                : sessions.FirstOrDefault(s => string.Equals(s.Id, target, StringComparison.OrdinalIgnoreCase));

            if (session is null) return null;

            IEnumerable<VoiceHistoryEntry> filtered = afterSeq > 0
                ? session.Entries.Where(e => e.Seq > afterSeq)
                : session.Entries;
            var entries = filtered.TakeLast(bounded).ToList();

            return new VoiceHistoryDetailResponse(
                session.Id,
                session.Provider,
                session.Model,
                session.Voice,
                session.StartedAtUtc,
                session.EndedAtUtc,
                session.Status,
                session.Error,
                _activeSessionIds.Contains(session.Id),
                session.Entries.Count,
                entries);
        }
    }

    private void AppendEntry(
        string sessionId,
        string role,
        string kind,
        string content,
        string? toolName = null,
        string? toolCallId = null,
        string? toolArgsJson = null,
        bool? success = null)
    {
        lock (_gate)
        {
            var sessions = LoadUnlocked();
            var session = sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (session is null) return;

            var nextSeq = session.Entries.Count > 0 ? session.Entries[^1].Seq + 1 : 1;
            session.Entries.Add(new VoiceHistoryEntry(
                nextSeq,
                DateTimeOffset.UtcNow,
                role,
                kind,
                content,
                toolName,
                toolCallId,
                toolArgsJson,
                success));

            if (session.Entries.Count > MaxEntriesPerSession)
            {
                session.Entries.RemoveRange(0, session.Entries.Count - MaxEntriesPerSession);
            }
            SaveUnlocked(sessions);
        }
    }
}
