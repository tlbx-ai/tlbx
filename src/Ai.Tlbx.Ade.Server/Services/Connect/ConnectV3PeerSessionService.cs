using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.ComputerUse;
using Ai.Tlbx.Ade.Server.Services.Elevated;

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
    private readonly ConcurrentDictionary<string, IReadOnlyList<ElevatedRequestItem>> _elevatedByPeer = new(StringComparer.Ordinal);
    // Rotating the ticket invalidates in-flight polls on logout, a local
    // create/close, or a federation toggle. No lock is held during I/O.
    private readonly Lock _snapshotGate = new();
    private readonly Dictionary<string, object> _enabledPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _computerUseBackoffUntilTick = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _elevatedBackoffUntilTick = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _refreshSignal = new(0, 1);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private long _peerRevision;
    private TaskCompletionSource _peerChange = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _lastFingerprint = string.Empty;
    private string _lastComputerUseFingerprint = string.Empty;
    private string _lastElevatedFingerprint = string.Empty;
    private bool _disposed;

    public event Action? SessionsChanged;
    internal long PeerRevision => Volatile.Read(ref _peerRevision);
    internal Task NextPeerChange => Volatile.Read(ref _peerChange).Task;
    public event Action? ComputerUseStatesChanged;
    public event Action? ElevatedStatesChanged;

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

    public IReadOnlyList<ElevatedRequestItem> GetRemoteElevatedItems()
    {
        if (_elevatedByPeer.IsEmpty) return [];
        var list = new List<ElevatedRequestItem>();
        foreach (var items in _elevatedByPeer.Values)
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
        SessionInfoDto rewritten;
        lock (_snapshotGate)
        {
            if (!CanPublish(peerNodeId)) throw new InvalidOperationException("Remote session access changed.");
            _enabledPeers[peerNodeId] = new object();
            rewritten = RegisterRoute(peerNodeId, peerName, peerPlatform, remoteDto);
            var updated = _sessionsByPeer.GetValueOrDefault(peerNodeId, [])
                .Where(s => s.Id != rewritten.Id).ToList();
            updated.Add(rewritten);
            _sessionsByPeer[peerNodeId] = updated;
        }
        NotifySnapshotChanges();
        TriggerRefresh();
        return rewritten;
    }

    public void RemoveRemoteSession(string aliasId)
    {
        lock (_snapshotGate)
        {
            if (!_byAlias.TryGetValue(aliasId, out var route)) return;
            if (_sessionsByPeer.TryGetValue(route.PeerNodeId, out var existing))
            {
                _enabledPeers[route.PeerNodeId] = new object();
                _sessionsByPeer[route.PeerNodeId] = existing.Where(s => s.Id != aliasId).ToArray();
                ForgetUnusedRoutes(route.PeerNodeId);
            }
        }
        NotifySnapshotChanges();
        TriggerRefresh();
    }

    public bool SetPeerFederationEnabled(string peerNameOrId, bool enabled)
    {
        var snapshot = _connectV3.GetScopeBoxPeers();
        var match = snapshot.Peers.FirstOrDefault(p =>
            string.Equals(p.NodeId, peerNameOrId, StringComparison.OrdinalIgnoreCase) ||
            (!ConnectLinkCrypto.IsDeviceId(peerNameOrId) && string.Equals(p.Name, peerNameOrId, StringComparison.OrdinalIgnoreCase)));
        var nodeId = match?.NodeId ?? peerNameOrId;
        if (string.IsNullOrWhiteSpace(nodeId)) return false;

        lock (_snapshotGate)
        {
            if (enabled)
            {
                if (match is null) return false;
                if (!_enabledPeers.TryAdd(nodeId, new object())) return true;
            }
            else
            {
                _enabledPeers.Remove(nodeId);
                _sessionsByPeer.TryRemove(nodeId, out _);
                ForgetUnusedRoutes(nodeId);
            }
        }
        if (enabled) TriggerRefresh();
        else NotifySnapshotChanges();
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

    private bool CanPublish(string nodeId) =>
        _connectV3.GetScopeBoxPeers().Peers.Any(p => p.NodeId == nodeId && p.Online && p.RequiresLogin != true);

    private void OnScopePeersChanged()
    {
        // Absence from the verified membership or an explicit authentication
        // failure withdraws access immediately. Offline alone never means closed.
        lock (_snapshotGate)
        {
            var peers = _connectV3.GetScopeBoxPeers().Peers.ToDictionary(p => p.NodeId, StringComparer.Ordinal);
            foreach (var id in _enabledPeers.Keys.ToArray())
            {
                if (peers.TryGetValue(id, out var peer) && peer.RequiresLogin != true) continue;
                _enabledPeers.Remove(id);
                _sessionsByPeer.TryRemove(id, out _);
                ForgetUnusedRoutes(id);
            }
            foreach (var id in _computerUseByPeer.Keys)
            {
                if (peers.TryGetValue(id, out var peer) && peer.Online && peer.RequiresLogin != true) continue;
                _computerUseByPeer.TryRemove(id, out _);
                ForgetUnusedRoutes(id);
            }
            foreach (var id in _elevatedByPeer.Keys)
            {
                if (peers.TryGetValue(id, out var peer) && peer.Online && peer.RequiresLogin != true) continue;
                _elevatedByPeer.TryRemove(id, out _);
            }
        }
        Interlocked.Increment(ref _peerRevision);
        Interlocked.Exchange(ref _peerChange, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        NotifySnapshotChanges(peersChanged: true);
        TriggerRefresh();
    }

    // Computer control and session federation can each keep an alias alive.
    private void ForgetUnusedRoutes(string nodeId)
    {
        var retained = _sessionsByPeer.GetValueOrDefault(nodeId, []).Select(s => s.Id)
            .Concat(_computerUseByPeer.GetValueOrDefault(nodeId, []).Select(s => s.SessionId))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var route in _byAlias.Values)
        {
            if (route.PeerNodeId != nodeId || retained.Contains(route.AliasId)) continue;
            _byAlias.TryRemove(route.AliasId, out _);
            _aliasByPeerRemote.TryRemove($"{nodeId}:{route.RemoteSessionId}", out _);
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        // Independent, single-flight requests keep one sleeping box from
        // delaying updates on the others, including a peer that just returned.
        var polls = new Dictionary<(string NodeId, bool Computer), Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (var key in polls.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToArray())
                    polls.Remove(key);

                foreach (var peer in _connectV3.GetScopeBoxPeers().Peers)
                {
                    if (!peer.Online || peer.RequiresLogin == true) continue;
                    object? ticket;
                    lock (_snapshotGate) _enabledPeers.TryGetValue(peer.NodeId, out ticket);
                    var id = peer.NodeId;
                    if (ticket is not null && !polls.ContainsKey((id, false)))
                        polls[(id, false)] = PollPeerAsync(peer, ticket, ct);
                    if (!polls.ContainsKey((id, true)) &&
                        (!_computerUseBackoffUntilTick.TryGetValue(id, out var until) || Environment.TickCount64 >= until))
                        polls[(id, true)] = PollPeerAuxSnapshotsAsync(peer, ct);
                }
                await _refreshSignal.WaitAsync(PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(polls.Values).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void NotifySnapshotChanges(bool peersChanged = false)
    {
        bool sessionsChanged;
        bool computerChanged;
        bool elevatedChanged;
        lock (_snapshotGate)
        {
            var fp = BuildFingerprint(GetFederatedSessions());
            var cuFp = BuildComputerUseFingerprint(GetRemoteComputerUseItems());
            var elFp = BuildElevatedFingerprint(GetRemoteElevatedItems());
            sessionsChanged = fp != _lastFingerprint;
            computerChanged = cuFp != _lastComputerUseFingerprint;
            elevatedChanged = elFp != _lastElevatedFingerprint;
            _lastFingerprint = fp;
            _lastComputerUseFingerprint = cuFp;
            _lastElevatedFingerprint = elFp;
        }
        if (peersChanged || sessionsChanged) NotifySessionsChanged();
        if (computerChanged) NotifyComputerUseStatesChanged();
        if (elevatedChanged) NotifyElevatedStatesChanged();
    }

    private async Task PollPeerAuxSnapshotsAsync(ConnectV3PeerInfo peer, CancellationToken ct)
    {
        var cuTask = PollPeerComputerUseAsync(peer, ct);
        if (!_elevatedBackoffUntilTick.TryGetValue(peer.NodeId, out var elUntil) || Environment.TickCount64 >= elUntil)
        {
            await Task.WhenAll(cuTask, PollPeerElevatedAsync(peer, ct)).ConfigureAwait(false);
            return;
        }
        await cuTask.ConfigureAwait(false);
    }

    private async Task PollPeerElevatedAsync(ConnectV3PeerInfo peer, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var (res, peerNodeId, peerName, peerOs) = await _connectV3.SendPeerHttpRawAsync(
                peer.NodeId,
                "GET",
                "/api/elevated/snapshot",
                null,
                null,
                timeoutCts.Token).ConfigureAwait(false);

            if (res.Status < 200 || res.Status >= 300 || res.Body.Length == 0)
            {
                if (res.Status == 404)
                {
                    _elevatedBackoffUntilTick[peer.NodeId] = Environment.TickCount64 + 60_000;
                }
                ClearElevated(peer.NodeId);
                return;
            }

            var snap = JsonSerializer.Deserialize(res.Body, AppJsonContext.Default.ElevatedSnapshotMessage);
            if (snap is null || !snap.GlobalEnabled || snap.Items.Count == 0)
            {
                _elevatedBackoffUntilTick.TryRemove(peerNodeId, out _);
                ClearElevated(peerNodeId);
                return;
            }

            var active = new List<ElevatedRequestItem>();
            foreach (var item in snap.Items)
            {
                if (!string.IsNullOrEmpty(item.OriginPeerNodeId))
                {
                    continue;
                }
                active.Add(new ElevatedRequestItem
                {
                    RequestId = item.RequestId,
                    SessionId = item.SessionId,
                    SessionLabel = item.SessionLabel,
                    Purpose = item.Purpose,
                    State = item.State,
                    RequiresPassword = item.RequiresPassword,
                    HostPrivilegeLabel = item.HostPrivilegeLabel,
                    Platform = item.Platform,
                    Executable = item.Executable,
                    Args = item.Args,
                    WorkingDirectory = item.WorkingDirectory,
                    HasScript = item.HasScript,
                    ScriptFileName = item.ScriptFileName,
                    ScriptSha256 = item.ScriptSha256,
                    ScriptLineCount = item.ScriptLineCount,
                    ScriptByteLength = item.ScriptByteLength,
                    TimeoutSeconds = item.TimeoutSeconds,
                    CreatedAt = item.CreatedAt,
                    StartedAt = item.StartedAt,
                    OriginPeerNodeId = peerNodeId,
                    OriginPeerName = peerName,
                    OriginPeerPlatform = peerOs ?? peer.Os,
                });
            }

            _elevatedBackoffUntilTick.TryRemove(peerNodeId, out _);
            lock (_snapshotGate)
            {
                if (!CanPublish(peerNodeId)) return;
                _elevatedByPeer[peerNodeId] = active;
            }
            NotifySnapshotChanges();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _elevatedBackoffUntilTick[peer.NodeId] = Environment.TickCount64 + 15_000;
        }
    }

    private void ClearElevated(string nodeId)
    {
        lock (_snapshotGate)
        {
            if (!_elevatedByPeer.TryRemove(nodeId, out _)) return;
        }
        NotifySnapshotChanges();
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
                ClearComputerUse(peer.NodeId);
                return;
            }

            var snap = JsonSerializer.Deserialize(res.Body, AppJsonContext.Default.ComputerSessionSnapshotMessage);
            if (snap is null || !snap.GlobalEnabled || snap.Items.Count == 0)
            {
                _computerUseBackoffUntilTick.TryRemove(peerNodeId, out _);
                ClearComputerUse(peerNodeId);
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
                active.Add(new ComputerSessionStateItem
                {
                    SessionId = aliasId,
                    RemoteSessionId = item.SessionId,
                    ApprovalState = item.ApprovalState,
                    IsExecuting = item.IsExecuting,
                    LastAction = item.LastAction,
                    ActionCount = item.ActionCount,
                    RequestText = item.RequestText,
                    PreferredMonitorIndex = item.PreferredMonitorIndex,
                    ProtectSensitiveWindows = item.ProtectSensitiveWindows,
                    RemoteTarget = item.RemoteTarget,
                    RemoteConnected = item.RemoteConnected,
                    PendingSecretRequest = item.PendingSecretRequest,
                    UpdatedAt = item.UpdatedAt,
                    OriginPeerNodeId = peerNodeId,
                    OriginPeerName = peerName,
                    OriginPeerPlatform = peerOs ?? peer.Os,
                    SessionLabel = item.SessionLabel
                });
            }

            _computerUseBackoffUntilTick.TryRemove(peerNodeId, out _);
            lock (_snapshotGate)
            {
                if (!CanPublish(peerNodeId)) return;
                foreach (var item in active)
                {
                    var route = new PeerSessionRoute(item.SessionId, peerNodeId, peerName, peerOs ?? peer.Os, item.RemoteSessionId!);
                    _byAlias[item.SessionId] = route;
                    _aliasByPeerRemote[$"{peerNodeId}:{item.RemoteSessionId}"] = item.SessionId;
                }
                _computerUseByPeer[peerNodeId] = active;
                ForgetUnusedRoutes(peerNodeId);
            }
            NotifySnapshotChanges();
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

    private void ClearComputerUse(string nodeId)
    {
        lock (_snapshotGate)
        {
            if (!_computerUseByPeer.TryRemove(nodeId, out _)) return;
            ForgetUnusedRoutes(nodeId);
        }
        NotifySnapshotChanges();
    }

    private async Task PollPeerAsync(ConnectV3PeerInfo peer, object ticket, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = Environment.TickCount64;
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var (res, peerNodeId, peerName, peerOs) = await _connectV3.SendPeerHttpRawAsync(
                peer.NodeId,
                "GET",
                "/api/sessions?localOnly=true",
                null,
                null,
                timeoutCts.Token).ConfigureAwait(false);

            var sessions = ReadSessionSnapshot(res);
            lock (_snapshotGate)
            {
                if (!_enabledPeers.TryGetValue(peerNodeId, out var current) || current != ticket) return;
                if (res.Status == 401)
                {
                    _sessionsByPeer.TryRemove(peerNodeId, out _);
                }
                else
                {
                    if (sessions is null || !CanPublish(peerNodeId)) return;
                    _sessionsByPeer[peerNodeId] = sessions
                        .Select(s => RegisterRoute(peerNodeId, peerName, peerOs ?? peer.Os, s))
                        .ToArray();
                }
                ForgetUnusedRoutes(peerNodeId);
            }
            NotifySnapshotChanges();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            await _connectV3.RecoverSilentPeerAsync(peer.NodeId, started).ConfigureAwait(false);
            TriggerRefresh();
        }
        catch (Exception ex)
        {
            Log.Verbose(() => $"[ConnectV3PeerSessions] Failed to poll peer '{peer.Name}': {ex.Message}");
        }
    }

    internal static List<SessionInfoDto>? ReadSessionSnapshot(ConnectOutgoingHttpResult response)
    {
        // SessionListDto defaults a missing "sessions" property to []. Only a
        // complete response with an explicit array confirms session removal.
        if (response.Status != 200 || response.Body.Length == 0) return null;
        using var doc = JsonDocument.Parse(response.Body);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("sessions", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;
        var list = doc.RootElement.Deserialize(AppJsonContext.Default.SessionListDto)?.Sessions;
        // The localOnly endpoint must never return nested Link aliases.
        return list is not null && list.All(s => !string.IsNullOrEmpty(s?.Id)
            && string.IsNullOrEmpty(s.OriginPeerNodeId) && !IsPeerAliasId(s.Id)) ? list : null;
    }

    private SessionInfoDto RegisterRoute(string nodeId, string name, string? platform, SessionInfoDto remote)
    {
        var rewritten = RewriteRemoteSession(nodeId, name, platform, remote);
        _byAlias[rewritten.Id] = new PeerSessionRoute(rewritten.Id, nodeId, name, platform, remote.Id);
        _aliasByPeerRemote[$"{nodeId}:{remote.Id}"] = rewritten.Id;
        return rewritten;
    }

    // A late response to an individual GET cannot resurrect a retired alias.
    internal static SessionInfoDto RewriteRemoteSession(
        string peerNodeId,
        string peerName,
        string? peerPlatform,
        SessionInfoDto remote)
    {
        var aliasId = ComputeAliasId(peerNodeId, remote.Id);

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
            Automation = remote.Automation,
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
              .Append(s.Automation?.Paused).Append('|').Append(s.Automation?.NextRunAt?.UtcTicks).Append('|')
              .Append(s.Automation?.Runs).Append('|').Append(s.Automation?.Queued).Append('|').Append(s.Automation?.Dropped).Append('|')
              .Append(s.Supervisor?.State).Append('|').Append(s.Supervisor?.Swarm?.Revision).Append(';');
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
              .Append(item.ActionCount).Append('|').Append(item.RequestText).Append('|')
              .Append(item.PreferredMonitorIndex).Append('|')
              .Append(item.ProtectSensitiveWindows ? '1' : '0').Append('|')
              .Append(item.RemoteTarget?.Protocol).Append('|')
              .Append(item.RemoteTarget?.DisplayTarget).Append('|')
              .Append(item.RemoteConnected ? '1' : '0').Append('|')
              .Append(item.PendingSecretRequest?.SecretName).Append('|')
              .Append(item.PendingSecretRequest?.Field).Append('|')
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

    private static string BuildElevatedFingerprint(IReadOnlyList<ElevatedRequestItem> items)
    {
        if (items.Count == 0) return string.Empty;
        var sb = new StringBuilder(items.Count * 80);
        foreach (var item in items)
        {
            sb.Append(item.OriginPeerNodeId).Append('|')
              .Append(item.RequestId).Append('|')
              .Append(item.State).Append('|')
              .Append(item.RequiresPassword).Append('|')
              .Append(item.Purpose).Append('|')
              .Append(item.ScriptSha256).Append(';');
        }
        return sb.ToString();
    }

    private void NotifyElevatedStatesChanged()
    {
        try
        {
            ElevatedStatesChanged?.Invoke();
        }
        catch
        {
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
