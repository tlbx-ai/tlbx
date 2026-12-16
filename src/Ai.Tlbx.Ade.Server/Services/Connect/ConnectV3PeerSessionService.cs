using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.ComputerUse;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

public sealed record PeerSessionRoute(
    string AliasId,
    string PeerNodeId,
    string PeerName,
    string? PeerPlatform,
    string RemoteSessionId);

/// <summary>
/// Federates sessions from online Link v3 scope peer boxes into the local session list,
/// assigning each remote session a deterministic collision-free 8-character alias ID ('r' + 7 hex)
/// compatible with MuxProtocol, REST endpoints, AppServerControl, and MCP tools.
/// </summary>
public sealed class ConnectV3PeerSessionService : IHostedService, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);

    private readonly ConnectV3Service _connectV3;
    private readonly ConcurrentDictionary<string, PeerSessionRoute> _byAlias = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _aliasByPeerRemote = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<SessionInfoDto>> _sessionsByPeer = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<ComputerSessionStateItem>> _computerUseByPeer = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _enabledPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _peerBackoffUntilTick = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _computerUseBackoffUntilTick = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _refreshSignal = new(0, 1);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private string _lastFingerprint = string.Empty;
    private string _lastComputerUseFingerprint = string.Empty;
    private bool _disposed;

    public event Action? SessionsChanged;
    public event Action? ComputerUseStatesChanged;

    public ConnectV3PeerSessionService(ConnectV3Service connectV3)
    {
        _connectV3 = connectV3;
        _connectV3.ScopePeersChanged += OnScopePeersChanged;
    }

    public static bool IsPeerAliasId(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length != 8 || sessionId[0] != 'r')
            return false;
        for (var i = 1; i < 8; i++)
        {
            var c = sessionId[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }
        return true;
    }

    public static string ComputeAliasId(string peerNodeId, string remoteSessionId)
    {
        var input = Encoding.UTF8.GetBytes($"peer:{peerNodeId}:{remoteSessionId}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        var hex = Convert.ToHexString(hash[..4]).ToLowerInvariant();
        return "r" + hex[..7];
    }

    public bool TryResolveAlias(string? aliasId, out PeerSessionRoute route)
    {
        if (string.IsNullOrEmpty(aliasId))
        {
            route = null!;
            return false;
        }
        return _byAlias.TryGetValue(aliasId, out route!);
    }

    public bool TryGetAlias(string peerNodeId, string remoteSessionId, out string aliasId)
    {
        return _aliasByPeerRemote.TryGetValue($"{peerNodeId}:{remoteSessionId}", out aliasId!);
    }

    public IReadOnlyList<ComputerSessionStateItem> GetRemoteComputerUseItems()
    {
        if (_computerUseByPeer.IsEmpty) return [];
        var list = new List<ComputerSessionStateItem>();
        foreach (var items in _computerUseByPeer.Values)
        {
            list.AddRange(items);
        }
        return list;
    }

    public IReadOnlyList<SessionInfoDto> GetFederatedSessions()
    {
        if (_sessionsByPeer.IsEmpty) return [];
        var list = new List<SessionInfoDto>();
        foreach (var peerSessions in _sessionsByPeer.Values)
        {
            list.AddRange(peerSessions);
        }
        list.Sort(static (a, b) =>
        {
            var peerCmp = StringComparer.OrdinalIgnoreCase.Compare(a.OriginPeerName, b.OriginPeerName);
            if (peerCmp != 0) return peerCmp;
            return a.CreatedAt.CompareTo(b.CreatedAt);
        });
        return list;
    }

    public SessionInfoDto RegisterCreatedRemoteSession(
        string peerNodeId,
        string peerName,
        string? peerPlatform,
        SessionInfoDto remoteDto)
    {
        _enabledPeers[peerNodeId] = true;
        _peerBackoffUntilTick.TryRemove(peerNodeId, out _);
        var rewritten = RewriteRemoteSession(peerNodeId, peerName, peerPlatform, remoteDto);
        _sessionsByPeer.AddOrUpdate(
            peerNodeId,
            _ => [rewritten],
            (_, existing) =>
            {
                var updated = existing.Where(s => !string.Equals(s.Id, rewritten.Id, StringComparison.Ordinal)).ToList();
                updated.Add(rewritten);
                return updated;
            });
        NotifySessionsChanged();
        TriggerRefresh();
        return rewritten;
    }

    public void RemoveRemoteSession(string aliasId)
    {
        if (!_byAlias.TryGetValue(aliasId, out var route)) return;
        if (_sessionsByPeer.TryGetValue(route.PeerNodeId, out var existing))
        {
            var updated = existing.Where(s => !string.Equals(s.Id, aliasId, StringComparison.Ordinal)).ToList();
            _sessionsByPeer[route.PeerNodeId] = updated;
        }
        NotifySessionsChanged();
        TriggerRefresh();
    }

    public bool SetPeerFederationEnabled(string peerNameOrId, bool enabled)
    {
        var snapshot = _connectV3.GetScopeBoxPeers();
        var match = snapshot.Peers.FirstOrDefault(p =>
            string.Equals(p.NodeId, peerNameOrId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Name, peerNameOrId, StringComparison.OrdinalIgnoreCase));
        var nodeId = match?.NodeId ?? peerNameOrId;
        if (string.IsNullOrWhiteSpace(nodeId)) return false;

        if (enabled)
        {
            _enabledPeers[nodeId] = true;
            _peerBackoffUntilTick.TryRemove(nodeId, out _);
            TriggerRefresh();
        }
        else
        {
            _enabledPeers.TryRemove(nodeId, out _);
            if (_sessionsByPeer.TryRemove(nodeId, out _))
            {
                _lastFingerprint = BuildFingerprint(GetFederatedSessions());
                NotifySessionsChanged();
            }
        }
        return true;
    }

    public void TriggerRefresh()
    {
        if (_disposed) return;
        try
        {
            if (_refreshSignal.CurrentCount == 0)
            {
                _refreshSignal.Release();
            }
        }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => PollLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _connectV3.ScopePeersChanged -= OnScopePeersChanged;
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Shutdown timeout.
            }
        }
    }

    private void OnScopePeersChanged() => TriggerRefresh();

    private async Task PollLoopAsync(CancellationToken ct)
    {
        // Brief startup settle delay so Link v3 signaling connects first.
        try { await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[ConnectV3PeerSessions] Poll error: {ex.Message}");
            }

            try
            {
                await _refreshSignal.WaitAsync(PollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var snapshot = _connectV3.GetScopeBoxPeers();
        var nowTick = Environment.TickCount64;
        var allOnlinePeers = snapshot.Enrolled
            ? snapshot.Peers.Where(static p => p.Online).ToArray()
            : [];
        var activePeers = allOnlinePeers
            .Where(p => _enabledPeers.ContainsKey(p.NodeId))
            .ToArray();

        var activeNodeIds = new HashSet<string>(activePeers.Select(static p => p.NodeId), StringComparer.Ordinal);
        foreach (var staleNodeId in _sessionsByPeer.Keys.Where(id => !activeNodeIds.Contains(id)).ToArray())
        {
            _sessionsByPeer.TryRemove(staleNodeId, out _);
        }

        var onlineNodeIds = new HashSet<string>(allOnlinePeers.Select(static p => p.NodeId), StringComparer.Ordinal);
        foreach (var staleNodeId in _computerUseByPeer.Keys.Where(id => !onlineNodeIds.Contains(id)).ToArray())
        {
            _computerUseByPeer.TryRemove(staleNodeId, out _);
        }

        var duePeers = activePeers
            .Where(p => !_peerBackoffUntilTick.TryGetValue(p.NodeId, out var until) || nowTick >= until)
            .ToArray();

        var dueComputerUsePeers = allOnlinePeers
            .Where(p => !_computerUseBackoffUntilTick.TryGetValue(p.NodeId, out var until) || nowTick >= until)
            .ToArray();

        var pollTasks = new List<Task>(duePeers.Length + dueComputerUsePeers.Length);
        foreach (var peer in duePeers)
        {
            pollTasks.Add(PollPeerAsync(peer, ct));
        }
        foreach (var peer in dueComputerUsePeers)
        {
            pollTasks.Add(PollPeerComputerUseAsync(peer, ct));
        }

        if (pollTasks.Count > 0)
        {
            await Task.WhenAll(pollTasks).ConfigureAwait(false);
        }

        var current = GetFederatedSessions();
        var fp = BuildFingerprint(current);
        if (!string.Equals(fp, _lastFingerprint, StringComparison.Ordinal))
        {
            _lastFingerprint = fp;
            NotifySessionsChanged();
        }

        var currentCu = GetRemoteComputerUseItems();
        var cuFp = BuildComputerUseFingerprint(currentCu);
        if (!string.Equals(cuFp, _lastComputerUseFingerprint, StringComparison.Ordinal))
        {
            _lastComputerUseFingerprint = cuFp;
            NotifyComputerUseStatesChanged();
        }
    }

    private async Task PollPeerComputerUseAsync(ConnectV3PeerInfo peer, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var (res, peerNodeId, peerName, peerOs) = await _connectV3.SendPeerHttpRawAsync(
                peer.NodeId,
                "GET",
                "/api/computer/snapshot",
                null,
                null,
                timeoutCts.Token).ConfigureAwait(false);

            if (res.Status < 200 || res.Status >= 300 || res.Body.Length == 0)
            {
                if (res.Status == 404)
                {
                    // Older peer without /api/computer/snapshot; back off quietly.
                    _computerUseBackoffUntilTick[peer.NodeId] = Environment.TickCount64 + 60_000;
                }
                _computerUseByPeer.TryRemove(peer.NodeId, out _);
                return;
            }

            var snap = JsonSerializer.Deserialize(res.Body, AppJsonContext.Default.ComputerSessionSnapshotMessage);
            if (snap is null || !snap.GlobalEnabled || snap.Items.Count == 0)
            {
                _computerUseBackoffUntilTick.TryRemove(peerNodeId, out _);
                _computerUseByPeer.TryRemove(peerNodeId, out _);
                return;
            }

            var active = new List<ComputerSessionStateItem>();
            foreach (var item in snap.Items)
            {
                if (!string.IsNullOrEmpty(item.OriginPeerNodeId) || IsPeerAliasId(item.SessionId))
                {
                    continue;
                }
                if (item.ApprovalState is not ("pending" or "approved"))
                {
                    continue;
                }
                var aliasId = ComputeAliasId(peerNodeId, item.SessionId);
                var route = new PeerSessionRoute(aliasId, peerNodeId, peerName, peerOs ?? peer.Os, item.SessionId);
                _byAlias[aliasId] = route;
                _aliasByPeerRemote[$"{peerNodeId}:{item.SessionId}"] = aliasId;

                active.Add(new ComputerSessionStateItem
                {
                    SessionId = aliasId,
                    RemoteSessionId = item.SessionId,
                    ApprovalState = item.ApprovalState,
                    IsExecuting = item.IsExecuting,
                    LastAction = item.LastAction,
                    PreferredMonitorIndex = item.PreferredMonitorIndex,
                    ProtectSensitiveWindows = item.ProtectSensitiveWindows,
                    UpdatedAt = item.UpdatedAt,
                    OriginPeerNodeId = peerNodeId,
                    OriginPeerName = peerName,
                    OriginPeerPlatform = peerOs ?? peer.Os,
                    SessionLabel = item.SessionLabel
                });
            }

            _computerUseBackoffUntilTick.TryRemove(peerNodeId, out _);
            if (active.Count == 0)
            {
                _computerUseByPeer.TryRemove(peerNodeId, out _);
            }
            else
            {
                _computerUseByPeer[peerNodeId] = active;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _computerUseBackoffUntilTick[peer.NodeId] = Environment.TickCount64 + 15_000;
        }
    }

    private async Task PollPeerAsync(ConnectV3PeerInfo peer, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var (res, peerNodeId, peerName, peerOs) = await _connectV3.SendPeerHttpRawAsync(
                peer.NodeId,
                "GET",
                "/api/sessions?localOnly=true",
                null,
                null,
                timeoutCts.Token).ConfigureAwait(false);

            if (res.Status < 200 || res.Status >= 300 || res.Body.Length == 0)
            {
                if (res.Status == 401) _sessionsByPeer.TryRemove(peerNodeId, out _);
                return;
            }

            var list = JsonSerializer.Deserialize(res.Body, AppJsonContext.Default.SessionListDto);
            if (list?.Sessions is null) return;

            var rewritten = new List<SessionInfoDto>(list.Sessions.Count);
            foreach (var remote in list.Sessions)
            {
                // Loop guard: never re-federate a session that already came from another peer.
                if (!string.IsNullOrEmpty(remote.OriginPeerNodeId) || IsPeerAliasId(remote.Id))
                {
                    continue;
                }
                rewritten.Add(RewriteRemoteSession(peerNodeId, peerName, peerOs ?? peer.Os, remote));
            }

            _peerBackoffUntilTick.TryRemove(peerNodeId, out _);
            _sessionsByPeer[peerNodeId] = rewritten;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _peerBackoffUntilTick[peer.NodeId] = Environment.TickCount64 + 15_000;
            Log.Warn(() => $"[ConnectV3PeerSessions] Failed to poll peer '{peer.Name}': {ex.Message}");
        }
    }

    internal SessionInfoDto RewriteRemoteSession(
        string peerNodeId,
        string peerName,
        string? peerPlatform,
        SessionInfoDto remote)
    {
        var remoteId = remote.Id;
        var aliasId = ComputeAliasId(peerNodeId, remoteId);
        var route = new PeerSessionRoute(aliasId, peerNodeId, peerName, peerPlatform, remoteId);
        _byAlias[aliasId] = route;
        _aliasByPeerRemote[$"{peerNodeId}:{remoteId}"] = aliasId;

        string? parentAlias = null;
        if (!string.IsNullOrEmpty(remote.ParentSessionId))
        {
            parentAlias = ComputeAliasId(peerNodeId, remote.ParentSessionId);
        }

        return new SessionInfoDto
        {
            Id = aliasId,
            Pid = remote.Pid,
            CreatedAt = remote.CreatedAt,
            IsRunning = remote.IsRunning,
            ExitCode = remote.ExitCode,
            Cols = remote.Cols,
            Rows = remote.Rows,
            ShellType = remote.ShellType,
            Name = remote.Name,
            TerminalTitle = remote.TerminalTitle,
            Topic = remote.Topic,
            Notes = remote.Notes,
            ManuallyNamed = remote.ManuallyNamed,
            CurrentDirectory = remote.CurrentDirectory,
            ForegroundPid = remote.ForegroundPid,
            ForegroundName = remote.ForegroundName,
            ForegroundCommandLine = remote.ForegroundCommandLine,
            ForegroundDisplayName = remote.ForegroundDisplayName,
            ForegroundProcessIdentity = remote.ForegroundProcessIdentity,
            AgentAttachPoint = remote.AgentAttachPoint,
            Order = 10_000 + remote.Order,
            ParentSessionId = parentAlias,
            BookmarkId = remote.BookmarkId,
            WorkspacePath = null,
            Surface = remote.Surface,
            IsAdHoc = true,
            AgentControlled = remote.AgentControlled,
            AppServerControlOnly = remote.AppServerControlOnly,
            ProfileHint = remote.ProfileHint,
            AppServerControlResumeThreadId = remote.AppServerControlResumeThreadId,
            HasAppServerControlHistory = remote.HasAppServerControlHistory,
            IsBackground = remote.IsBackground,
            BackgroundTask = remote.BackgroundTask,
            BackgroundState = remote.BackgroundState,
            BackgroundSummary = remote.BackgroundSummary,
            BackgroundQuestion = remote.BackgroundQuestion,
            Supervisor = remote.Supervisor,
            OriginPeerName = peerName,
            OriginPeerNodeId = peerNodeId,
            OriginPeerPlatform = peerPlatform
        };
    }

    private static string BuildFingerprint(IReadOnlyList<SessionInfoDto> sessions)
    {
        if (sessions.Count == 0) return string.Empty;
        var sb = new StringBuilder(sessions.Count * 96);
        foreach (var s in sessions)
        {
            sb.Append(s.Id).Append('|')
              .Append(s.IsRunning ? '1' : '0').Append('|')
              .Append(s.Name).Append('|')
              .Append(s.Topic).Append('|')
              .Append(s.TerminalTitle).Append('|')
              .Append(s.CurrentDirectory).Append('|')
              .Append(s.ForegroundDisplayName).Append('|')
              .Append(s.ForegroundName).Append('|')
              .Append(s.AgentControlled ? '1' : '0').Append('|')
              .Append(s.AppServerControlOnly ? '1' : '0').Append('|')
              .Append(s.Supervisor?.State).Append(';');
        }
        return sb.ToString();
    }

    private static string BuildComputerUseFingerprint(IReadOnlyList<ComputerSessionStateItem> items)
    {
        if (items.Count == 0) return string.Empty;
        var sb = new StringBuilder(items.Count * 80);
        foreach (var item in items)
        {
            sb.Append(item.SessionId).Append('|')
              .Append(item.ApprovalState).Append('|')
              .Append(item.IsExecuting ? '1' : '0').Append('|')
              .Append(item.LastAction).Append('|')
              .Append(item.PreferredMonitorIndex).Append('|')
              .Append(item.ProtectSensitiveWindows ? '1' : '0').Append('|')
              .Append(item.OriginPeerName).Append('|')
              .Append(item.SessionLabel).Append(';');
        }
        return sb.ToString();
    }

    private void NotifyComputerUseStatesChanged()
    {
        try
        {
            ComputerUseStatesChanged?.Invoke();
        }
        catch
        {
            // Keep polling loop resilient.
        }
    }

    private void NotifySessionsChanged()
    {
        try
        {
            SessionsChanged?.Invoke();
        }
        catch
        {
            // Keep polling loop resilient.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connectV3.ScopePeersChanged -= OnScopePeersChanged;
        _cts?.Dispose();
        _refreshSignal.Dispose();
    }
}
