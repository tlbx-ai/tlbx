namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Numbers application envelopes so one logical Link session survives replacement of its
/// encrypted transport. Unacknowledged envelopes are replayed in order; the receiver drops
/// every number it has already accepted, so a request is never executed twice.
/// </summary>
internal sealed class ConnectResumableStream(CancellationToken lifetime)
{
    internal const int MaximumPendingBytes = 4 * 1024 * 1024;
    internal const int AcknowledgeMessages = 32;
    internal const int AcknowledgeBytes = 64 * 1024;
    private const int MaximumAhead = 65_536;
    private readonly Lock _gate = new();
    private readonly Queue<Entry> _pending = new();
    private readonly HashSet<long> _ahead = [];
    private TaskCompletionSource _space = NewSignal();
    private ConnectTunnelLink? _link;
    private bool _live;
    private long _pendingBytes;
    private long _sent;
    private long _received;
    private int _unreportedMessages;
    private long _unreportedBytes;

    internal sealed record Entry(long Sequence, byte[] Message, byte Version, bool Bulk, string StreamId, bool EndOfStream);

    public long Received { get { lock (_gate) return _received; } }

    public async Task SendAsync(Func<long, byte[]> encode, int size, byte version, bool bulk, string streamId, bool endOfStream, CancellationToken ct)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        // Keep room for terminal traffic while a large transfer waits for acknowledgements.
        var limit = size <= ConnectFrameSender.InteractiveMessageSize ? 2 * MaximumPendingBytes : MaximumPendingBytes;
        Entry entry;
        ConnectTunnelLink? link;
        while (true)
        {
            Task space;
            lock (_gate)
            {
                waiting.Token.ThrowIfCancellationRequested();
                if (_pendingBytes == 0 || _pendingBytes + size <= limit)
                {
                    var sequence = ++_sent;
                    entry = new Entry(sequence, encode(sequence), version, bulk, streamId, endOfStream);
                    _pending.Enqueue(entry);
                    _pendingBytes += entry.Message.Length;
                    link = _live ? _link : null;
                    break;
                }
                space = _space.Task;
            }
            await space.WaitAsync(waiting.Token).ConfigureAwait(false);
        }
        // A numbered envelope must always arrive. Caller cancellation can no longer withdraw it,
        // and a failed transport leaves it queued for the replacement.
        if (link is not null) await TrySendAsync(link, entry).ConfigureAwait(false);
    }

    /// <summary>Returns false for an envelope which was already accepted over an earlier transport.</summary>
    public bool Accept(long sequence, int size, out long? acknowledge)
    {
        acknowledge = null;
        lock (_gate)
        {
            if (sequence <= 0) throw new InvalidDataException("Invalid Connect sequence number.");
            if (sequence <= _received || !_ahead.Add(sequence)) return false;
            if (_ahead.Count > MaximumAhead) throw new InvalidDataException("Connect sequence window exceeded.");
            while (_ahead.Remove(_received + 1)) _received++;
            _unreportedMessages++;
            _unreportedBytes += size;
            if (_unreportedMessages >= AcknowledgeMessages || _unreportedBytes >= AcknowledgeBytes)
            {
                _unreportedMessages = 0;
                _unreportedBytes = 0;
                acknowledge = _received;
            }
            return true;
        }
    }

    public void Acknowledge(long sequence)
    {
        lock (_gate)
        {
            if (sequence < 0 || sequence > _sent) throw new InvalidDataException("Invalid Connect acknowledgement.");
            var released = false;
            while (_pending.TryPeek(out var entry) && entry.Sequence <= sequence)
            {
                _pendingBytes -= _pending.Dequeue().Message.Length;
                released = true;
            }
            if (!released) return;
            _space.TrySetResult();
            _space = NewSignal();
        }
    }

    /// <summary>Makes a transport current. Its owner must then call <see cref="ReplayAsync"/>.</summary>
    public ConnectTunnelLink? Attach(ConnectTunnelLink link)
    {
        lock (_gate)
        {
            var previous = _link;
            _link = link;
            _live = false;
            return previous;
        }
    }

    public bool Detach(ConnectTunnelLink link)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_link, link)) return false;
            _link = null;
            _live = false;
            return true;
        }
    }

    public async Task ReplayAsync(ConnectTunnelLink link)
    {
        var cursor = 0L;
        while (true)
        {
            Entry[] batch;
            lock (_gate)
            {
                if (!ReferenceEquals(_link, link)) return;
                batch = _pending.Where(entry => entry.Sequence > cursor).ToArray();
                if (batch.Length == 0)
                {
                    _live = true;
                    return;
                }
            }
            foreach (var entry in batch)
            {
                if (!await TrySendAsync(link, entry).ConfigureAwait(false)) return;
                cursor = entry.Sequence;
            }
        }
    }

    private static async Task<bool> TrySendAsync(ConnectTunnelLink link, Entry entry)
    {
        try
        {
            await link.SendAsync(entry.Message, entry.Version, entry.Bulk, entry.StreamId, entry.EndOfStream, link.Lifetime).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
