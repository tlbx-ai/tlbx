using System.IO.Compression;
using System.Net.WebSockets;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Ai.Tlbx.Ade.Server.Services.WebSockets;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>Relays one local socket and reports its terminal state exactly once to the browser.</summary>
internal sealed class ConnectWebSocketRelay : IAsyncDisposable
{
    internal const int CompressionThresholdBytes = 256;
    private const int LargeUpdateBytes = 16 * 1024;
    private const int CompressionProbeInterval = 16;
    internal const int DesktopChunkSize = 32 * 1024;
    // The Mac stream also has frame-level flow control. Leave room for
    // several compressed updates without a Link round trip per 128 KiB.
    internal const int DesktopWindow = 4;
    internal const int MacVncWindow = 24;
    private readonly Channel<byte>? _unacknowledged;
    private readonly WebSocket _socket;
    private readonly string _id;
    private readonly Func<ConnectEnvelope, CancellationToken, Task> _send;
    private readonly Func<ConnectEnvelope, ReadOnlyMemory<byte>, CancellationToken, Task>? _sendBinary;
    private readonly int _maximumBody;
    private readonly bool _gzipOutbound;
    private readonly bool _adaptiveGzip;
    private int _closeNotified;
    private int _authenticationExpired;
    private int _disposed;
    public Task ReceiveTask { get; set; } = Task.CompletedTask;

    // This class takes ownership of socket; its caller must not dispose it separately.
    public ConnectWebSocketRelay(WebSocket socket, string id,
        Func<ConnectEnvelope, CancellationToken, Task> send, int maximumBody, bool gzipOutbound = false,
        Func<ConnectEnvelope, ReadOnlyMemory<byte>, CancellationToken, Task>? sendBinary = null,
        int desktopWindow = 0, bool adaptiveGzip = false)
    {
        _socket = socket;
        _id = id;
        _send = send;
        _sendBinary = sendBinary;
        if (desktopWindow > 0) _unacknowledged = Channel.CreateBounded<byte>(desktopWindow);
        _maximumBody = maximumBody;
        _gzipOutbound = gzipOutbound;
        _adaptiveGzip = adaptiveGzip;
    }

    public void ExpireAuthentication()
    {
        Volatile.Write(ref _authenticationExpired, 1);
        Abort();
    }

    public void Abort()
    {
        _unacknowledged?.Writer.TryComplete();
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _socket.Abort(); } catch (ObjectDisposedException) { }
    }

    public async Task ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[48 * 1024];
        using var compressed = _gzipOutbound ? new MemoryStream() : null;
        var skipCompression = 0;
        var closeCode = 1006;
        var closeReason = "Local connection ended unexpectedly.";
        try
        {
            while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var (type, payload) = await WebSocketMessageReader.ReadAsync(_socket, buffer, _maximumBody, ct);
                if (type == WebSocketMessageType.Close)
                {
                    closeCode = NormalizeCloseCode((int?)_socket.CloseStatus ?? 1000);
                    closeReason = closeCode == 1006 ? "Local connection ended unexpectedly." : "Local connection closed.";
                    return;
                }
                if (_unacknowledged is not null && !_unacknowledged.Writer.TryWrite(0))
                {
                    // This loop is the only writer. Abort also wakes a full window.
                    if (!await _unacknowledged.Writer.WaitToWriteAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct)
                        || !_unacknowledged.Writer.TryWrite(0)) return;
                }
                // JPEG usually fills several large messages. Back off after
                // an unproductive probe, but keep trying smaller updates (e.g.
                // a solid background) and sample large messages regularly.
                var adaptive = _adaptiveGzip && type == WebSocketMessageType.Binary && payload.Length >= LargeUpdateBytes;
                string? encoding = null;
                if (adaptive && skipCompression > 0)
                {
                    skipCompression--;
                }
                else if (compressed is not null && payload.Length >= CompressionThresholdBytes)
                {
                    compressed.SetLength(0);
                    using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                        gzip.Write(payload.Span);

                    // A tiny saving doesn't pay for a second decode at the peer.
                    if (adaptive && compressed.Length >= payload.Length - payload.Length / 64)
                        skipCompression = CompressionProbeInterval - 1;
                    else if (compressed.Length < payload.Length)
                    {
                        encoding = "gzip";
                        payload = compressed.GetBuffer().AsMemory(0, checked((int)compressed.Length));
                    }
                }

                var envelope = new ConnectEnvelope
                {
                    Type = "ws-data", Id = _id, Binary = type == WebSocketMessageType.Binary,
                    BodyEncoding = encoding, Data = _sendBinary is null ? Convert.ToBase64String(payload.Span) : null
                };
                if (_sendBinary is not null) await _sendBinary(envelope, payload, ct);
                else await _send(envelope, ct);

                // Do not pin a one-off large response to a long-lived socket.
                if (compressed is { Capacity: > 2 * DesktopChunkSize })
                {
                    compressed.SetLength(0);
                    compressed.Capacity = 0;
                }
            }
            if (ct.IsCancellationRequested)
            {
                closeCode = 1001;
                closeReason = "Connection closed.";
            }
        }
        catch (InvalidDataException)
        {
            closeCode = 1009;
            closeReason = "Local message exceeded the transport limit.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _authenticationExpired) != 0)
        {
            closeCode = 1001;
            closeReason = "Connection closed.";
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or TimeoutException) { }
        finally
        {
            await NotifyCloseAsync(closeCode, closeReason, ct);
            Abort();
            DisposeSocket();
        }
    }

    public async Task DispatchAsync(ConnectEnvelope message, CancellationToken ct, ReadOnlyMemory<byte>? rawPayload = null)
    {
        // The companion's stdout reader dispatches incoming peer messages serially.
        if (message.Type == "ws-ack")
        {
            _unacknowledged?.Reader.TryRead(out _);
            return;
        }
        if (message.Type == "ws-close")
        {
            // Claim the normal close before Abort wakes the receiver with an I/O error.
            var close = NotifyCloseAsync(1000, "Closed by browser.", ct);
            Abort();
            await close;
            return;
        }
        if (_socket.State != WebSocketState.Open || (rawPayload is null && message.Data is null))
        {
            await NotifyCloseAsync(1006, "Local connection is no longer open.", ct);
            return;
        }
        try
        {
            var data = rawPayload is { } binaryPayload
                ? binaryPayload.ToArray()
                : Convert.FromBase64String(message.Data!);
            if (string.Equals(message.BodyEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
            {
                data = DecompressBoundedGzip(data, _maximumBody);
            }
            if (data.Length > _maximumBody) throw new InvalidDataException("Connect WebSocket payload is too large.");
            await _socket.SendAsync(data, message.Binary == true ? WebSocketMessageType.Binary : WebSocketMessageType.Text,
                endOfMessage: true, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            await NotifyCloseAsync(1009, "Message exceeded the transport limit or was invalid.", ct);
            Abort();
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            await NotifyCloseAsync(1006, "Local connection ended unexpectedly.", ct);
            Abort();
        }
    }

    private async Task NotifyCloseAsync(int code, string reason, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _closeNotified, 1) != 0) return;
        if (Volatile.Read(ref _authenticationExpired) != 0)
        {
            code = 4401;
            reason = "Authentication required.";
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await _send(new ConnectEnvelope { Type = "ws-close", Id = _id, Code = code, Reason = reason }, deadline.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or ObjectDisposedException)
        {
            // A failed overall transport cannot deliver a close; never retry or duplicate it.
        }
    }

    private static byte[] DecompressBoundedGzip(byte[] compressed, int maxBytes)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Min(maxBytes, compressed.Length * 4));
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length > maxBytes - read)
            {
                throw new InvalidDataException("Decompressed Connect WebSocket payload is too large.");
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static int NormalizeCloseCode(int code) => code is 1000 or 1001 or 1002 or 1003 or 1007 or 1008 or 1009 or 1010 or 1011 or 1012 or 1013 or 1014
        || code is >= 3000 and <= 4999 ? code : 1006;

    public async ValueTask DisposeAsync()
    {
        Abort();
        await ReceiveTask;
        DisposeSocket();
    }

    [SuppressMessage("Usage", "IDISP007:Don't dispose injected", Justification = "The constructor explicitly takes ownership of the local WebSocket.")]
    private void DisposeSocket()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _socket.Dispose();
    }
}
