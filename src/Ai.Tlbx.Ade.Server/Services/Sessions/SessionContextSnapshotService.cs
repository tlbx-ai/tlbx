using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed class ThreadSessionContextSnapshot
{
    public string ThreadId { get; set; } = string.Empty;
    public string? Topic { get; set; }
    public string? Notes { get; set; }
    public string? WorkspacePath { get; set; }
    public bool IsBackground { get; set; }
    public string? ParentSessionId { get; set; }
    public string? BackgroundTask { get; set; }
    public List<TtyHostGitRepoMetadata> ExtraGitRepos { get; set; } = [];
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class ThreadSessionContextStore
{
    public Dictionary<string, ThreadSessionContextSnapshot> Threads { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Persists session decorations and extra Git repo watches keyed by Agent Controller thread ID
/// so resuming a conversation automatically restores the previous workspace context.
/// </summary>
public sealed class SessionContextSnapshotService
{
    private const int MaxStoredThreads = 250;
    private readonly string _storePath;
    private readonly Lock _gate = new();
    private Dictionary<string, ThreadSessionContextSnapshot> _snapshots;

    public SessionContextSnapshotService(SettingsService settingsService)
    {
        ArgumentNullException.ThrowIfNull(settingsService);
        _storePath = Path.Combine(settingsService.SettingsDirectory, "session-context-snapshots.json");
        _snapshots = Load(_storePath);
    }

    internal SessionContextSnapshotService(string storePath)
    {
        _storePath = storePath;
        _snapshots = Load(_storePath);
    }

    public void SaveForSession(
        string sessionId,
        TtyHostSessionManager sessionManager,
        GitWatcherService gitWatcher)
    {
        var dto = sessionManager.GetSessionList(includeHidden: true).Sessions
            .FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        var threadId = dto?.AppServerControlResumeThreadId;
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        var extraRepos = SessionUpdateStateService.MergeExtraGitRepos(
            gitWatcher.GetRepoBindings(sessionId),
            sessionManager.GetPersistedSessionExtraGitRepos(sessionId));

        var snapshot = new ThreadSessionContextSnapshot
        {
            ThreadId = threadId,
            Topic = dto?.Topic,
            Notes = dto?.Notes,
            WorkspacePath = dto?.WorkspacePath ?? dto?.CurrentDirectory,
            IsBackground = dto?.IsBackground ?? false,
            ParentSessionId = dto?.ParentSessionId,
            BackgroundTask = dto?.BackgroundTask,
            ExtraGitRepos = extraRepos,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        lock (_gate)
        {
            _snapshots[threadId] = snapshot;
            PruneLocked();
            PersistLocked();
        }
    }

    public ThreadSessionContextSnapshot? GetSnapshot(string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return null;
        }

        lock (_gate)
        {
            return _snapshots.TryGetValue(threadId, out var snapshot) ? snapshot : null;
        }
    }

    public async Task<IReadOnlyList<string>> TryRestoreForThreadAsync(
        string sessionId,
        string? threadId,
        TtyHostSessionManager sessionManager,
        GitWatcherService gitWatcher,
        McpSessionEnvironmentTracker? envTracker,
        CancellationToken ct = default)
    {
        var snapshot = GetSnapshot(threadId);
        if (snapshot is null)
        {
            return [];
        }

        var dto = sessionManager.GetSessionList(includeHidden: true).Sessions
            .FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(snapshot.Topic) && string.IsNullOrWhiteSpace(dto?.Topic))
        {
            sessionManager.SetSessionTopic(sessionId, snapshot.Topic);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Notes) && string.IsNullOrWhiteSpace(dto?.Notes))
        {
            sessionManager.SetSessionNotes(sessionId, snapshot.Notes);
        }

        var validRepos = snapshot.ExtraGitRepos
            .Where(r => !string.IsNullOrWhiteSpace(r.RepoRoot) && Directory.Exists(r.RepoRoot))
            .ToList();
        var restoredRoots = new List<string>(validRepos.Count);
        if (validRepos.Count > 0)
        {
            await gitWatcher.RestoreSessionExtraReposAsync(sessionId, validRepos).ConfigureAwait(false);
            await sessionManager.SetSessionExtraGitReposMetadataAsync(sessionId, validRepos, ct).ConfigureAwait(false);
            foreach (var repo in validRepos)
            {
                restoredRoots.Add(repo.RepoRoot);
            }
        }

        envTracker?.RecordSessionResumed(sessionId, restoredRoots);
        return restoredRoots;
    }

    private void PruneLocked()
    {
        if (_snapshots.Count <= MaxStoredThreads)
        {
            return;
        }

        var toRemove = _snapshots
            .OrderBy(pair => pair.Value.UpdatedAtUtc)
            .Take(_snapshots.Count - MaxStoredThreads)
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in toRemove)
        {
            _snapshots.Remove(key);
        }
    }

    private void PersistLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = new ThreadSessionContextStore { Threads = _snapshots };
            var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.ThreadSessionContextStore);
            var tmpPath = _storePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _storePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(() => $"Failed to persist session context snapshots: {ex.Message}");
        }
    }

    private static Dictionary<string, ThreadSessionContextSnapshot> Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new Dictionary<string, ThreadSessionContextSnapshot>(StringComparer.Ordinal);
            }

            var json = File.ReadAllText(path);
            var store = JsonSerializer.Deserialize(json, AppJsonContext.Default.ThreadSessionContextStore);
            return store?.Threads is not null
                ? new Dictionary<string, ThreadSessionContextSnapshot>(store.Threads, StringComparer.Ordinal)
                : new Dictionary<string, ThreadSessionContextSnapshot>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn(() => $"Failed to load session context snapshots: {ex.Message}");
            return new Dictionary<string, ThreadSessionContextSnapshot>(StringComparer.Ordinal);
        }
    }
}
