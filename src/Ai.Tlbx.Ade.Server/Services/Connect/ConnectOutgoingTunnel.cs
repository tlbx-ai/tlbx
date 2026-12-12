using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

internal sealed record ConnectOutgoingHttpResult(
    int Status,
    Dictionary<string, string> Headers,
    byte[] Body);

public readonly record struct ConnectOutgoingWsMessage(byte[] Payload, bool IsBinary);

/// <summary>
/// Initiator-side tunneled WebSocket multiplexed over a Link v3 E2EE WebRTC DataChannel.
/// </summary>
public sealed class ConnectOutgoingWebSocket : IAsyncDisposable
{
    private readonly string _id;
    private readonly Func<string, ReadOnlyMemory<byte>, bool, CancellationToken, Task> _sendData;
    private readonly Func<string, int, string?, Task> _sendClose;
    private readonly TaskCompletionSource<string?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<ConnectOutgoingWsMessage> _incoming;
    private int _closed;

    internal ConnectOutgoingWebSocket(
        string id,
        Func<string, ReadOnlyMemory<byte>, bool, CancellationToken, Task> sendData,
        Func<string, int, string?, Task> sendClose,
        bool boundedStream = false)
    {
        _incoming = boundedStream
            ? Channel.CreateBounded<ConnectOutgoingWsMessage>(new BoundedChannelOptions(8) { SingleReader = true })
            : Channel.CreateUnbounded<ConnectOutgoingWsMessage>(new UnboundedChannelOptions { SingleReader = true });
        _id = id;
        _sendData = sendData;
        _sendClose = sendClose;
    }

    public string? SubProtocol { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public ChannelReader<ConnectOutgoingWsMessage> Incoming => _incoming.Reader;

    internal Task<string?> WaitForOpenedAsync(CancellationToken ct) => _opened.Task.WaitAsync(ct);

    internal void MarkOpened(string? protocol)
    {
        SubProtocol = protocol;
        _opened.TrySetResult(protocol);
    }

    internal void PushMessage(byte[] payload, bool isBinary)
    {
        if (Volatile.Read(ref _closed) == 0)
        {
            // Never block the shared Link reader or drop dependent H.264 frames.
            // Close an overloaded stream so the browser reconnects on a keyframe.
            if (!_incoming.Writer.TryWrite(new ConnectOutgoingWsMessage(payload, isBinary)))
                _incoming.Writer.TryComplete(new IOException("The device stream receiver is too slow."));
        }
    }

    internal void MarkClosed(int code, string? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _opened.TrySetException(new IOException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Remote WebSocket closed before opening (code {code}: {reason ?? "closed"}).")));
        _incoming.Writer.TryComplete();
    }

    public Task SendAsync(ReadOnlyMemory<byte> payload, bool isBinary, CancellationToken ct)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            throw new IOException("Tunneled WebSocket is closed.");
        }
        return _sendData(_id, payload, isBinary, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _opened.TrySetCanceled();
        _incoming.Writer.TryComplete();
        try
        {
            await _sendClose(_id, 1000, "Client closed").ConfigureAwait(false);
        }
        catch
        {
            // Best-effort close notification.
        }
    }
}

/// <summary>
/// Initiator-side Link v3 E2EE HTTP + WebSocket tunnel client speaking the exact ConnectFrames/ConnectEnvelope
/// protocol to a peer box's ConnectTunnel over WebRTC DataChannel.
/// </summary>
internal sealed class ConnectOutgoingTunnel : IAsyncDisposable
{
    private readonly ConnectV3PeerAuthentication _peer;
    private readonly CancellationTokenSource _lifetime;
    private readonly ConnectFrames _frames = new();
    private readonly ConnectFrameSender _sender;
    private readonly ConnectFrameSender _handshakeSender;
    private readonly TaskCompletionSource _authenticated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConnectOutgoingHttpResult>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConnectOutgoingWebSocket> _sockets = new(StringComparer.Ordinal);
    private bool _disposed;

    public bool IsAuthenticated => _authenticated.Task.IsCompletedSuccessfully;

    public ConnectOutgoingTunnel(
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> send,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sendPlaintext,
        ConnectV3PeerAuthentication peer,
        CancellationToken ct)
    {
        _peer = peer;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sender = new ConnectFrameSender(send, _lifetime.Token);
        _handshakeSender = new ConnectFrameSender(sendPlaintext, _lifetime.Token);
    }

    public Task WaitForAuthenticatedAsync(CancellationToken ct) =>
        _authenticated.Task.WaitAsync(ct);

    public async Task ReceiveFrameAsync(ReadOnlyMemory<byte> frame)
    {
        var completed = _frames.ReceiveFrame(frame.Span);
        if (completed is null) return;

        ConnectEnvelope message;
        ReadOnlyMemory<byte>? rawPayload = null;
        if (completed.Value.Version == ConnectFrames.BinaryEnvelopeVersion)
        {
            var (metadataUtf8, payload) = ConnectFrames.UnpackBinaryEnvelope(completed.Value.Payload);
            message = JsonSerializer.Deserialize(metadataUtf8.Span, ConnectJsonContext.Default.ConnectEnvelope)
                ?? throw new InvalidDataException("Empty Connect response.");
            rawPayload = payload;
        }
        else
        {
            message = JsonSerializer.Deserialize(completed.Value.Payload, ConnectJsonContext.Default.ConnectEnvelope)
                ?? throw new InvalidDataException("Empty Connect response.");
        }

        if (message.Type == "authChallenge")
        {
            var proof = _peer.VerifyChallengeAndCreateProof(message);
            // authProof MUST go over the wire unencrypted because the responder derives its
            // channel keys only after verifying this proof. Subsequent frames use _sender (encrypted).
            var proofBytes = JsonSerializer.SerializeToUtf8Bytes(proof, ConnectJsonContext.Default.ConnectEnvelope);
            await _handshakeSender.SendAsync(proofBytes, _lifetime.Token).ConfigureAwait(false);
            return;
        }

        if (message.Type == "authOk")
        {
            _authenticated.TrySetResult();
            return;
        }

        if (message.Type == "http-result" && !string.IsNullOrEmpty(message.Id) && _pending.TryRemove(message.Id, out var tcs))
        {
            var bodyBytes = await ExtractPayloadAsync(rawPayload, message.Body, message.BodyEncoding, _lifetime.Token).ConfigureAwait(false);
            tcs.TrySetResult(new ConnectOutgoingHttpResult(
                message.Status ?? 200,
                message.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                bodyBytes));
            return;
        }

        if (message.Type == "ws-opened" && !string.IsNullOrEmpty(message.Id) && _sockets.TryGetValue(message.Id, out var openedWs))
        {
            openedWs.MarkOpened(message.Protocol);
            return;
        }

        if (message.Type == "ws-data" && !string.IsNullOrEmpty(message.Id) && _sockets.TryGetValue(message.Id, out var dataWs))
        {
            var wsBytes = await ExtractPayloadAsync(rawPayload, message.Data, message.BodyEncoding, _lifetime.Token).ConfigureAwait(false);
            dataWs.PushMessage(wsBytes, message.Binary == true);
            return;
        }

        if (message.Type == "ws-close" && !string.IsNullOrEmpty(message.Id) && _sockets.TryRemove(message.Id, out var closedWs))
        {
            closedWs.MarkClosed(message.Code ?? 1000, message.Reason);
            await closedWs.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ExtractPayloadAsync(
        ReadOnlyMemory<byte>? rawPayload,
        string? base64Fallback,
        string? bodyEncoding,
        CancellationToken ct)
    {
        byte[] bytes;
        if (rawPayload is { } bin)
        {
            bytes = bin.ToArray();
        }
        else if (!string.IsNullOrEmpty(base64Fallback))
        {
            bytes = Convert.FromBase64String(base64Fallback);
        }
        else
        {
            bytes = [];
        }

        if (string.Equals(bodyEncoding, "gzip", StringComparison.OrdinalIgnoreCase) && bytes.Length > 0)
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            await gzip.CopyToAsync(output, ct).ConfigureAwait(false);
            bytes = output.ToArray();
        }

        return bytes;
    }

    public async Task<ConnectOutgoingHttpResult> SendHttpAsync(
        string method,
        string path,
        string? contentType,
        byte[]? body,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await WaitForAuthenticatedAsync(ct).ConfigureAwait(false);

        var id = Guid.NewGuid().ToString("N")[..16];
        var tcs = new TaskCompletionSource<ConnectOutgoingHttpResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, tcs))
        {
            throw new InvalidOperationException("Duplicate outgoing Connect request ID.");
        }

        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                headers["Content-Type"] = contentType;
            }
            headers["Accept"] = "application/json, text/plain, */*";

            var envelope = new ConnectEnvelope
            {
                Type = "http",
                Id = id,
                Method = method.ToUpperInvariant(),
                Path = path,
                Headers = headers,
                AcceptBodyEncoding = "gzip",
                Body = body is { Length: > 0 } ? Convert.ToBase64String(body) : null
            };

            await SendEnvelopeAsync(envelope, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<ConnectOutgoingWebSocket> OpenWebSocketAsync(
        string path,
        string[]? protocols,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await WaitForAuthenticatedAsync(ct).ConfigureAwait(false);

        var id = Guid.NewGuid().ToString("N")[..16];
        var socket = new ConnectOutgoingWebSocket(
            id,
            SendWsDataAsync,
            SendWsCloseAsync,
            boundedStream: path.StartsWith("/ws/device-stream?", StringComparison.Ordinal));

        if (!_sockets.TryAdd(id, socket))
        {
            throw new InvalidOperationException("Duplicate outgoing Connect WebSocket ID.");
        }

        try
        {
            await SendEnvelopeAsync(new ConnectEnvelope
            {
                Type = "ws-open",
                Id = id,
                Path = path,
                Protocols = protocols is { Length: > 0 } ? protocols : null,
                AcceptBodyEncoding = "gzip"
            }, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.WaitForOpenedAsync(timeoutCts.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            _sockets.TryRemove(id, out _);
            await socket.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private Task SendWsDataAsync(string id, ReadOnlyMemory<byte> payload, bool isBinary, CancellationToken ct)
    {
        return SendEnvelopeAsync(new ConnectEnvelope
        {
            Type = "ws-data",
            Id = id,
            Binary = isBinary,
            Data = Convert.ToBase64String(payload.Span)
        }, ct);
    }

    private Task SendWsCloseAsync(string id, int code, string? reason)
    {
        _sockets.TryRemove(id, out _);
        if (_disposed || _lifetime.IsCancellationRequested) return Task.CompletedTask;
        return SendEnvelopeAsync(new ConnectEnvelope
        {
            Type = "ws-close",
            Id = id,
            Code = code,
            Reason = reason
        }, _lifetime.Token);
    }

    private Task SendEnvelopeAsync(ConnectEnvelope envelope, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(envelope, ConnectJsonContext.Default.ConnectEnvelope);
        return _sender.SendAsync(payload, ct);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _lifetime.Cancel();
        _authenticated.TrySetCanceled(_lifetime.Token);
        foreach (var kv in _pending)
        {
            kv.Value.TrySetCanceled(_lifetime.Token);
        }
        _pending.Clear();
        foreach (var kv in _sockets)
        {
            kv.Value.MarkClosed(1001, "Tunnel closed");
        }
        _sockets.Clear();
        _sender.Dispose();
        _handshakeSender.Dispose();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
