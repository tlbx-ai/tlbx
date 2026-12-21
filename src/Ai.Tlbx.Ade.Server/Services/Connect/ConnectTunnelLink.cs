namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>One encrypted transport of a tunnel: framing, send lanes and the peer handshake.</summary>
internal sealed class ConnectTunnelLink : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly ConnectFrameSender _sender;
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task>? _sendBulk;
    private readonly Func<bool>? _bulkOpen;
    private readonly HashSet<string> _mainStreams = new(StringComparer.Ordinal);

    public ConnectTunnelLink(
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> send,
        ConnectV3PeerAuthentication peer,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task>? sendBulk,
        Func<bool>? bulkOpen,
        CancellationToken ct)
    {
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Lifetime = _lifetime.Token;
        _sender = new ConnectFrameSender(send, Lifetime);
        _sendBulk = sendBulk;
        _bulkOpen = bulkOpen;
        Peer = peer;
    }

    public CancellationToken Lifetime { get; }
    public ConnectV3PeerAuthentication Peer { get; }
    public ConnectFrames Frames { get; } = new();
    public bool HasBulk => _sendBulk is not null;

    public Task SendAsync(byte[] message, byte version, bool bulk, string streamId, bool endOfStream, CancellationToken ct) =>
        UseBulk(bulk, streamId, endOfStream)
            ? _sender.SendBulkAsync(message, _sendBulk!, ct, version)
            : _sender.SendAsync(message, ct, version);

    // The two DataChannels are not ordered against each other. A response that
    // started on the main channel therefore stays there, even once bulk opens.
    private bool UseBulk(bool bulk, string streamId, bool endOfStream)
    {
        if (!bulk || _sendBulk is null) return false;
        lock (_mainStreams)
        {
            if (_mainStreams.Contains(streamId))
            {
                if (endOfStream) _mainStreams.Remove(streamId);
                return false;
            }
            if (_bulkOpen?.Invoke() == true) return true;
            if (!endOfStream) _mainStreams.Add(streamId);
            return false;
        }
    }

    public void Cancel()
    {
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Cancel();
        _sender.Dispose();
        _lifetime.Dispose();
    }
}
