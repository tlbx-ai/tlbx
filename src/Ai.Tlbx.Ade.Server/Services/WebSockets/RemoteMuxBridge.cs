using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Connect;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

/// <summary>
/// A browser mux can outlive many Link connections. Each peer owns one reader
/// and reopens its passive output stream independently of keyboard activity.
/// </summary>
internal sealed class RemoteMuxBridge(
    ConnectV3Service connect,
    ConnectV3PeerSessionService sessions,
    MuxClient client,
    IReadOnlyDictionary<string, ulong> initialCursors,
    CancellationToken shutdownToken) : IAsyncDisposable
{
    private sealed class Relay(Task<ConnectOutgoingWebSocket> opening)
    {
        public Task<ConnectOutgoingWebSocket> Opening = opening;
        public Task Reader = Task.CompletedTask;
        public readonly Dictionary<string, ulong> Cursors = new(StringComparer.Ordinal);
    }

    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Relay> _relays = new(StringComparer.Ordinal);

    public async Task ForwardFrameAsync(PeerSessionRoute route, byte[] frame, CancellationToken ct)
    {
        if (frame.Length < MuxProtocol.HeaderSize || route.RemoteSessionId.Length != 8) return;
        try
        {
            // Bind each send to this specific socket attempt. Only the reader
            // can reconnect. A failed write is never queued for its successor.
            var opening = GetOrStart(route);
            var socket = await opening.WaitAsync(ct).ConfigureAwait(false);
            Encoding.ASCII.GetBytes(route.RemoteSessionId, frame.AsSpan(1, 8));
            await socket.SendAsync(frame, isBinary: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Verbose(() => $"[MuxHandler] Remote forward to '{route.PeerName}' failed: {ex.Message}");
        }
    }

    public void ResumeActiveSession()
    {
        if (sessions.TryResolveAlias(client.ActiveSessionId, out var route)) _ = GetOrStart(route);
    }

    private Task<ConnectOutgoingWebSocket> GetOrStart(PeerSessionRoute route)
    {
        lock (_gate)
        {
            if (!_relays.TryGetValue(route.PeerNodeId, out var relay) || relay.Reader.IsCompleted)
            {
                relay = new Relay(OpenAsync(route.PeerNodeId, initialCursors));
                _relays[route.PeerNodeId] = relay;
                relay.Reader = ReadAsync(route.PeerNodeId, relay, _stop.Token);
            }
            return relay.Opening;
        }
    }

    private Task<ConnectOutgoingWebSocket> OpenAsync(string peer, IReadOnlyDictionary<string, ulong> cursors)
    {
        var resume = new List<string>();
        var visible = new List<string>();
        foreach (var session in sessions.GetFederatedSessions())
        {
            if (session.OriginPeerNodeId != peer || !client.ShouldDeliverSession(session.Id)
                || !sessions.TryResolveAlias(session.Id, out var route)) continue;
            var id = route.RemoteSessionId;
            visible.Add(id);
            if (cursors.TryGetValue(session.Id, out var cursor))
                resume.Add(string.Create(CultureInfo.InvariantCulture, $"{id}:{cursor}"));
        }
        var path = "/ws/mux?visibleSessionIds=" + Uri.EscapeDataString(string.Join(',', visible));
        if (resume.Count > 0) path += "&resumeCursors=" + Uri.EscapeDataString(string.Join(',', resume));
        return connect.OpenPeerWebSocketAsync(peer, path, null, _stop.Token);
    }

    private async Task ReadAsync(string peer, Relay relay, CancellationToken ct)
    {
        var delay = 250;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var opened = await relay.Opening.ConfigureAwait(false);
                delay = 250;
                await foreach (var msg in opened.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (!msg.IsBinary || !MuxProtocol.TryParseFrame(msg.Payload, out var type, out var id, out _)
                        || type is 0xFF or MuxProtocol.TypeSyncComplete or MuxProtocol.TypeResync
                        || !sessions.TryGetAlias(peer, id, out var alias) || !client.ShouldDeliverSession(alias))
                        continue;

                    Encoding.ASCII.GetBytes(alias, msg.Payload.AsSpan(1, 8));
                    if (!await client.TrySendAsync(msg.Payload).ConfigureAwait(false)) return;
                    RememberCursor(relay.Cursors, alias, type, msg.Payload);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[MuxHandler] Remote mux for peer {peer} interrupted: {ex.Message}");
            }

            // Do not open an idle tunnel after a tab switch, logout or confirmed close.
            // Wake immediately on presence changes. WaitAsync detaches its
            // continuation even if the peer stays offline for hours.
            await sessions.NextPeerChange.WaitAsync(TimeSpan.FromMilliseconds(delay), ct)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ct.IsCancellationRequested || !sessions.GetFederatedSessions()
                .Any(s => s.OriginPeerNodeId == peer && client.ShouldDeliverSession(s.Id))) return;
            delay = Math.Min(4000, delay * 2);
            lock (_gate) relay.Opening = OpenAsync(peer, relay.Cursors);
        }
    }

    private static void RememberCursor(Dictionary<string, ulong> cursors, string alias, byte type, byte[] frame)
    {
        var payload = frame.AsSpan(MuxProtocol.HeaderSize);
        if (type == MuxProtocol.TypeRecoveryEnd && payload.Length >= 16)
            cursors[alias] = MuxProtocol.ParseRecoveryEndPayload(payload).SourceSequenceEndExclusive;
        else if (type is MuxProtocol.TypeTerminalOutput or MuxProtocol.TypeCompressedOutput && payload.Length >= 8)
            cursors[alias] = BinaryPrimitives.ReadUInt64LittleEndian(payload);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        Task[] readers;
        lock (_gate) readers = _relays.Values.Select(r => r.Reader).ToArray();
        await Task.WhenAll(readers).ConfigureAwait(false);
        _stop.Dispose();
    }
}
