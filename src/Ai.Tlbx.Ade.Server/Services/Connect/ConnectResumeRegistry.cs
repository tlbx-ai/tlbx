using System.Security.Cryptography;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Keeps logical tunnels briefly after transport loss. A session can only be resumed by the
/// same verified scope peer, over a transport which has completed the full Link v3 handshake.
/// </summary>
internal sealed class ConnectResumeRegistry(TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan Retention = TimeSpan.FromSeconds(90);
    internal const int MaximumDetached = 16;
    internal const int MaximumDetachedPerPeer = 4;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _sessions = new(StringComparer.Ordinal);

    private sealed class Registration(string peerNodeId, ConnectTunnel tunnel)
    {
        public string PeerNodeId { get; } = peerNodeId;
        public ConnectTunnel Tunnel { get; } = tunnel;
        public DateTimeOffset? DetachedAt { get; set; }
        public ITimer? Expiry { get; set; }
    }

    public string Register(string peerNodeId, ConnectTunnel tunnel)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (_gate) _sessions.Add(token, new Registration(peerNodeId, tunnel));
        return token;
    }

    public ConnectTunnel? Claim(string peerNodeId, string token)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var session) || session.PeerNodeId != peerNodeId) return null;
            session.Expiry?.Dispose();
            session.Expiry = null;
            session.DetachedAt = null;
            return session.Tunnel;
        }
    }

    public void Detached(string token)
    {
        var evicted = new List<string>();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var session)) return;
            session.DetachedAt = _time.GetUtcNow();
            session.Expiry?.Dispose();
            session.Expiry = _time.CreateTimer(_ => _ = ExpireAsync(token), null, Retention, Timeout.InfiniteTimeSpan);
            var detached = _sessions.Where(pair => pair.Value.DetachedAt is not null).OrderBy(pair => pair.Value.DetachedAt).ToList();
            var samePeer = detached.Where(pair => pair.Value.PeerNodeId == session.PeerNodeId).ToList();
            evicted.AddRange(samePeer.Take(samePeer.Count - MaximumDetachedPerPeer).Select(pair => pair.Key));
            evicted.AddRange(detached.Take(detached.Count - MaximumDetached).Select(pair => pair.Key));
        }
        foreach (var old in evicted) _ = EndAsync(old);
    }

    public async Task EndAsync(string token)
    {
        ConnectTunnel tunnel;
        lock (_gate)
        {
            if (!_sessions.Remove(token, out var session)) return;
            session.Expiry?.Dispose();
            tunnel = session.Tunnel;
        }
        await tunnel.DisposeAsync().ConfigureAwait(false);
    }

    public async Task EndPeersAsync(Func<string, bool> matches)
    {
        string[] tokens;
        lock (_gate) tokens = _sessions.Where(pair => matches(pair.Value.PeerNodeId)).Select(pair => pair.Key).ToArray();
        foreach (var token in tokens) await EndAsync(token).ConfigureAwait(false);
    }

    private Task ExpireAsync(string token)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var session) || session.DetachedAt is null) return Task.CompletedTask;
        }
        return EndAsync(token);
    }
}
