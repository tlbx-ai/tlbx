namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Bounded admission gate for incoming Link v3 peer tunnels (both WebRTC and same-machine loopback).
/// Enforces pre-spawn slot reservation, per-peer caps, stale unauthenticated tunnel eviction,
/// and per-peer connection rate limiting so a single buggy or hostile peer cannot exhaust all
/// incoming worker slots on the host.
/// </summary>
internal sealed class ConnectV3IncomingAdmissionGate
{
    public const int DefaultMaximumTotalTunnels = 16;
    public const int DefaultMaximumTunnelsPerPeer = 3;
    public const int DefaultMaximumUnauthenticatedPerPeer = 1;
    public const int DefaultMaximumStartsPerPeerInWindow = 8;
    public static readonly TimeSpan DefaultRateLimitWindow = TimeSpan.FromSeconds(10);

    private readonly int _maxTotalTunnels;
    private readonly int _maxTunnelsPerPeer;
    private readonly int _maxUnauthenticatedPerPeer;
    private readonly int _maxStartsPerPeerInWindow;
    private readonly TimeSpan _rateLimitWindow;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> _startHistoryByPeer = new(StringComparer.Ordinal);

    private sealed class Reservation(string peerNodeId, string connectionId, DateTimeOffset createdAt)
    {
        public string PeerNodeId { get; } = peerNodeId;
        public string ConnectionId { get; } = connectionId;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public bool Authenticated { get; set; }
    }

    public ConnectV3IncomingAdmissionGate(
        int maxTotalTunnels = DefaultMaximumTotalTunnels,
        int maxTunnelsPerPeer = DefaultMaximumTunnelsPerPeer,
        int maxUnauthenticatedPerPeer = DefaultMaximumUnauthenticatedPerPeer,
        int maxStartsPerPeerInWindow = DefaultMaximumStartsPerPeerInWindow,
        TimeSpan? rateLimitWindow = null)
    {
        _maxTotalTunnels = Math.Max(1, maxTotalTunnels);
        _maxTunnelsPerPeer = Math.Max(1, maxTunnelsPerPeer);
        _maxUnauthenticatedPerPeer = Math.Max(1, maxUnauthenticatedPerPeer);
        _maxStartsPerPeerInWindow = Math.Max(1, maxStartsPerPeerInWindow);
        _rateLimitWindow = rateLimitWindow ?? DefaultRateLimitWindow;
    }

    public int ReservedCount
    {
        get
        {
            lock (_gate) return _reservations.Count;
        }
    }

    /// <summary>
    /// Atomically reserves an incoming slot BEFORE any worker process or tunnel is created.
    /// When the same peer already has unauthenticated handshakes in flight, returns their
    /// connection IDs in <paramref name="evictConnectionIds"/> so the caller tears them down.
    /// </summary>
    public bool TryReserve(
        string peerNodeId,
        string connectionId,
        DateTimeOffset now,
        out string[] evictConnectionIds,
        out string? rejectReason)
    {
        evictConnectionIds = [];
        rejectReason = null;

        if (string.IsNullOrEmpty(peerNodeId) || string.IsNullOrEmpty(connectionId))
        {
            rejectReason = "invalid-id";
            return false;
        }

        lock (_gate)
        {
            if (_reservations.ContainsKey(connectionId))
            {
                rejectReason = "duplicate-connection";
                return false;
            }

            if (IsRateLimitedLocked(peerNodeId, now))
            {
                rejectReason = "peer-rate-limited";
                return false;
            }

            var peerUnauthenticated = new List<Reservation>();
            var peerAuthenticatedCount = 0;
            foreach (var r in _reservations.Values)
            {
                if (!string.Equals(r.PeerNodeId, peerNodeId, StringComparison.Ordinal)) continue;
                if (r.Authenticated) peerAuthenticatedCount++;
                else peerUnauthenticated.Add(r);
            }

            // Determine how many stale unauthenticated handshakes from this peer to evict
            // so a reconnecting peer replaces its own stuck handshake instead of leaking slots.
            var keepUnauthenticated = Math.Max(0, _maxUnauthenticatedPerPeer - 1);
            var maxAllowedExistingForPeer = Math.Max(0, _maxTunnelsPerPeer - 1);
            var needToEvictForPeerCap = Math.Max(0, peerAuthenticatedCount + peerUnauthenticated.Count - maxAllowedExistingForPeer);
            var needToEvictForPendingCap = Math.Max(0, peerUnauthenticated.Count - keepUnauthenticated);
            var evictCount = Math.Min(peerUnauthenticated.Count, Math.Max(needToEvictForPeerCap, needToEvictForPendingCap));

            var projectedPeerCount = peerAuthenticatedCount + peerUnauthenticated.Count - evictCount;
            if (projectedPeerCount >= _maxTunnelsPerPeer)
            {
                rejectReason = "peer-limit";
                return false;
            }

            var projectedTotalCount = _reservations.Count - evictCount;
            if (projectedTotalCount >= _maxTotalTunnels)
            {
                // Still no global room even after evicting this peer's own stale pending handshakes.
                // Check if evicting additional unauthenticated handshakes for THIS peer helps.
                var extraNeeded = projectedTotalCount - (_maxTotalTunnels - 1);
                if (evictCount + extraNeeded <= peerUnauthenticated.Count)
                {
                    evictCount += extraNeeded;
                }
                else
                {
                    rejectReason = "global-limit";
                    return false;
                }
            }

            if (evictCount > 0)
            {
                peerUnauthenticated.Sort(static (a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
                evictConnectionIds = new string[evictCount];
                for (var i = 0; i < evictCount; i++)
                {
                    var oldId = peerUnauthenticated[i].ConnectionId;
                    evictConnectionIds[i] = oldId;
                    _reservations.Remove(oldId);
                }
            }

            RecordStartLocked(peerNodeId, now);
            _reservations[connectionId] = new Reservation(peerNodeId, connectionId, now);
            return true;
        }
    }

    public void MarkAuthenticated(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return;
        lock (_gate)
        {
            if (_reservations.TryGetValue(connectionId, out var r))
            {
                r.Authenticated = true;
            }
        }
    }

    public void Release(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return;
        lock (_gate)
        {
            _reservations.Remove(connectionId);
        }
    }

    public string[] GetUnauthenticatedConnectionIds()
    {
        lock (_gate)
        {
            var result = new List<string>();
            foreach (var r in _reservations.Values)
            {
                if (!r.Authenticated) result.Add(r.ConnectionId);
            }
            return result.ToArray();
        }
    }

    private bool IsRateLimitedLocked(string peerNodeId, DateTimeOffset now)
    {
        if (!_startHistoryByPeer.TryGetValue(peerNodeId, out var queue)) return false;
        PruneHistoryLocked(queue, now);
        if (queue.Count == 0)
        {
            _startHistoryByPeer.Remove(peerNodeId);
            return false;
        }
        return queue.Count >= _maxStartsPerPeerInWindow;
    }

    private void RecordStartLocked(string peerNodeId, DateTimeOffset now)
    {
        if (!_startHistoryByPeer.TryGetValue(peerNodeId, out var queue))
        {
            queue = new Queue<DateTimeOffset>();
            _startHistoryByPeer[peerNodeId] = queue;
        }
        PruneHistoryLocked(queue, now);
        queue.Enqueue(now);
    }

    private void PruneHistoryLocked(Queue<DateTimeOffset> queue, DateTimeOffset now)
    {
        var cutoff = now - _rateLimitWindow;
        while (queue.Count > 0 && queue.Peek() <= cutoff)
        {
            queue.Dequeue();
        }
    }
}
