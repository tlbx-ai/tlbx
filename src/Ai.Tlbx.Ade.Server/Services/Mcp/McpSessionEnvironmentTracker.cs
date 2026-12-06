using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Mcp;

/// <summary>
/// Tracks per-session environment changes (server restarts, conversation resumes, repo watch changes,
/// and background child updates) so MCP responses surface a compact _tlbxNotice only when an agent
/// needs to re-check its integration or handle a child session update.
/// </summary>
public sealed class McpSessionEnvironmentTracker
{
    private sealed class SessionEnvState
    {
        public string? LastAckedEpoch;
        public string? PendingReason;
        public string[] RestoredRepos = [];
        public int ResumeCount;
        public int WatchVersion;
        public int ChildReportVersion;
        public int AckedChildReportVersion;
    }

    private readonly ConcurrentDictionary<string, SessionEnvState> _states = new(StringComparer.Ordinal);

    public string ServerBootId { get; } = Guid.NewGuid().ToString("N")[..8];

    public void RecordServerRestarted(string sessionId, IReadOnlyList<string> restoredRepos)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var state = _states.GetOrAdd(sessionId, static _ => new SessionEnvState());
        lock (state)
        {
            state.PendingReason = "server_restarted";
            state.RestoredRepos = [.. restoredRepos];
            state.LastAckedEpoch = null;
        }
    }

    public void RecordSessionResumed(string sessionId, IReadOnlyList<string> restoredRepos)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var state = _states.GetOrAdd(sessionId, static _ => new SessionEnvState());
        lock (state)
        {
            state.ResumeCount++;
            state.PendingReason = "session_resumed";
            state.RestoredRepos = [.. restoredRepos];
            state.LastAckedEpoch = null;
        }
    }

    public void RecordWatchesChanged(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var state = _states.GetOrAdd(sessionId, static _ => new SessionEnvState());
        lock (state)
        {
            state.WatchVersion++;
        }
    }

    public void RecordBackgroundChildUpdate(string? parentSessionId)
    {
        if (string.IsNullOrWhiteSpace(parentSessionId)) return;
        var state = _states.GetOrAdd(parentSessionId, static _ => new SessionEnvState());
        lock (state)
        {
            state.ChildReportVersion++;
        }
    }

    public void RemoveSession(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _states.TryRemove(sessionId, out _);
        }
    }

    internal JsonObject? BuildNoticeIfRelevant(
        string? selfSessionId,
        string operationName,
        TtyHostSessionManager sessionManager,
        GitWatcherService gitWatcher)
    {
        if (string.IsNullOrWhiteSpace(selfSessionId))
        {
            return null;
        }

        var state = _states.GetOrAdd(selfSessionId, static _ => new SessionEnvState());
        string? pendingReason;
        string[] restoredRepos;
        bool hasUnreadChildUpdate;

        lock (state)
        {
            var epoch = string.Create(CultureInfo.InvariantCulture, $"{ServerBootId}:{state.ResumeCount}:{state.WatchVersion}");
            if (operationName is "context_get" or "repos_list")
            {
                state.LastAckedEpoch = epoch;
                state.PendingReason = null;
            }
            if (operationName is "background_list")
            {
                state.AckedChildReportVersion = state.ChildReportVersion;
            }

            pendingReason = state.LastAckedEpoch != epoch ? state.PendingReason : null;
            restoredRepos = state.RestoredRepos;
            hasUnreadChildUpdate = state.AckedChildReportVersion != state.ChildReportVersion;
        }

        var children = sessionManager.GetBackgroundChildren(selfSessionId);
        var actionableChildren = children
            .Where(c => c.BackgroundState is "needs_input" or "completed" or "failed")
            .ToList();

        if (pendingReason is null && !hasUnreadChildUpdate && actionableChildren.Count == 0)
        {
            return null;
        }

        var notice = new JsonObject();
        if (pendingReason is not null)
        {
            var watchedCount = gitWatcher.GetRepoBindings(selfSessionId).Length;
            notice["environmentChanged"] = true;
            notice["reason"] = pendingReason;
            notice["serverBootId"] = ServerBootId;
            notice["watchedReposCount"] = watchedCount;
            if (restoredRepos.Length > 0)
            {
                var arr = new JsonArray();
                foreach (var repo in restoredRepos) arr.Add(repo);
                notice["restoredRepos"] = arr;
            }
            notice["recheck"] = new JsonArray("context_get", "repos_list");
        }

        if (actionableChildren.Count > 0 || hasUnreadChildUpdate)
        {
            var childArray = new JsonArray();
            foreach (var child in actionableChildren)
            {
                var item = new JsonObject
                {
                    ["sessionId"] = child.Id,
                    ["state"] = child.BackgroundState ?? "running"
                };
                if (!string.IsNullOrWhiteSpace(child.BackgroundTask)) item["task"] = child.BackgroundTask;
                if (!string.IsNullOrWhiteSpace(child.BackgroundSummary)) item["summary"] = child.BackgroundSummary;
                if (!string.IsNullOrWhiteSpace(child.BackgroundQuestion)) item["question"] = child.BackgroundQuestion;
                childArray.Add(item);
            }
            if (childArray.Count > 0)
            {
                notice["backgroundChildren"] = childArray;
            }
        }

        return notice.Count > 0 ? notice : null;
    }
}
