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
    private const int VncQueueCapacity = 8 * 1024 * 1024 / ConnectWebSocketRelay.DesktopChunkSize;
    private readonly string _id;
    private readonly Func<string, ReadOnlyMemory<byte>, bool, CancellationToken, Task> _sendData;
    private readonly Func<string, int, string?, Task> _sendClose;
    private readonly TaskCompletionSource<string?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<ConnectOutgoingWsMessage> _incoming;
    private readonly Func<string, CancellationToken, Task>? _sendAck;
    private bool _desktopFlowControl;
    private int _closed;

    internal ConnectOutgoingWebSocket(
        string id,
        Func<string, ReadOnlyMemory<byte>, bool, CancellationToken, Task> sendData,
        Func<string, int, string?, Task> sendClose,
        bool boundedStream = false,
        Func<string, CancellationToken, Task>? sendAck = null)
    {
        _sendAck = sendAck;
        // Older desktop relays cannot pace their first screen update. Allow
        // up to 8 MiB of 32 KiB reads while retaining the video frame limit.
        _incoming = boundedStream
            ? Channel.CreateBounded<ConnectOutgoingWsMessage>(new BoundedChannelOptions(sendAck is null ? 8 : VncQueueCapacity) { SingleReader = true })
            : Channel.CreateUnbounded<ConnectOutgoingWsMessage>(new UnboundedChannelOptions { SingleReader = true });
        _id = id;
        _sendData = sendData;
        _sendClose = sendClose;
    }

    public string? SubProtocol { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public ChannelReader<ConnectOutgoingWsMessage> Incoming => _incoming.Reader;

    internal Task<string?> WaitForOpenedAsync(CancellationToken ct) => _opened.Task.WaitAsync(ct);

    internal void MarkOpened(string? protocol, bool desktopFlowControl)
    {
        SubProtocol = protocol;
        _desktopFlowControl = desktopFlowControl && _sendAck is not null;
        _opened.TrySetResult(protocol);
    }

    internal Task AcknowledgeAsync(CancellationToken ct) =>
        _desktopFlowControl && !IsClosed ? _sendAck!(_id, ct) : Task.CompletedTask;

    internal void PushMessage(byte[] payload, bool isBinary)
    {
        if (Volatile.Read(ref _closed) == 0)
        {
            // Neither desktop bytes nor dependent H.264 frames can be dropped.
            if (_sendAck is not null && payload.Length > ConnectWebSocketRelay.DesktopChunkSize)
                _incoming.Writer.TryComplete(new InvalidDataException("VNC message exceeded the desktop chunk limit."));
            else if (!_incoming.Writer.TryWrite(new ConnectOutgoingWsMessage(payload, isBinary)))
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
    private sealed class OutgoingHttpStreamState
    {
        public TaskCompletionSource<(int Status, Dictionary<string, string> Headers)> Head { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<byte[]> Chunks { get; } =
            Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    }

    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConnectOutgoingHttpResult>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OutgoingHttpStreamState> _streams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConnectOutgoingWebSocket> _sockets = new(StringComparer.Ordinal);
    private bool _disposed;

    public bool IsAuthenticated => _authenticated.Task.IsCompletedSuccessfully;
    private long _lastFrameTick = Environment.TickCount64;
    internal long LastFrameTick => Volatile.Read(ref _lastFrameTick);

    // Sidebar display only. Keep the indication on the verified transport so
    // a late response from a replaced tunnel cannot change its successor.
    // Unknown also covers older hosts which did not require a separate login.
    private readonly Action? _onLoginChanged;
    private int _loginState;
    public bool? RequiresLogin
    {
        get => Volatile.Read(ref _loginState) switch { 1 => true, 2 => false, _ => null };
        private set
        {
            var next = value switch { true => 1, false => 2, null => 0 };
            if (Interlocked.Exchange(ref _loginState, next) != next) _onLoginChanged?.Invoke();
        }
    }

    private (int Status, Dictionary<string, string> Headers) ReadResponseHead(ConnectEnvelope response)
    {
        var status = response.Status ?? 200;
        var headers = response.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (IsAuthenticated && headers.TryGetValue(AuthService.AuthRequiredHeaderName, out var required))
        {
            if (status == 401 && required == "true") RequiresLogin = true;
            else if (status is >= 200 and < 300 && bool.TryParse(required, out var value)) RequiresLogin = value;
        }
        return (status, headers);
    }

    public ConnectOutgoingTunnel(
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> send,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sendPlaintext,
        ConnectV3PeerAuthentication peer,
        CancellationToken ct,
        Action? onLoginChanged = null)
    {
        _onLoginChanged = onLoginChanged;
        _peer = peer;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sender = new ConnectFrameSender(send, _lifetime.Token);
        _handshakeSender = new ConnectFrameSender(sendPlaintext, _lifetime.Token);
    }

    public Task WaitForAuthenticatedAsync(CancellationToken ct) =>
        _authenticated.Task.WaitAsync(ct);

    public async Task ReceiveFrameAsync(ReadOnlyMemory<byte> frame)
    {
        Volatile.Write(ref _lastFrameTick, Environment.TickCount64);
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
            proof.BinaryFrames = true;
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

        if (message.Type == "http-head" && !string.IsNullOrEmpty(message.Id) && _streams.TryGetValue(message.Id, out var headStream))
        {
            headStream.Head.TrySetResult(ReadResponseHead(message));
            return;
        }

        if (message.Type == "http-chunk" && !string.IsNullOrEmpty(message.Id) && _streams.TryGetValue(message.Id, out var chunkStream))
        {
            var chunkBytes = await ExtractPayloadAsync(rawPayload, message.Body, message.BodyEncoding, _lifetime.Token).ConfigureAwait(false);
            if (chunkBytes.Length > 0) chunkStream.Chunks.Writer.TryWrite(chunkBytes);
            return;
        }

        if (message.Type == "http-end" && !string.IsNullOrEmpty(message.Id) && _streams.TryRemove(message.Id, out var endStream))
        {
            endStream.Chunks.Writer.TryComplete();
            return;
        }

        if (message.Type == "http-error" && !string.IsNullOrEmpty(message.Id) && _streams.TryRemove(message.Id, out var errStream))
        {
            var ex = new IOException(message.Reason ?? "Remote peer HTTP stream error.");
            errStream.Head.TrySetException(ex);
            errStream.Chunks.Writer.TryComplete(ex);
            return;
        }

        if (message.Type == "http-result" && !string.IsNullOrEmpty(message.Id))
        {
            if (_streams.TryRemove(message.Id, out var singleStream))
            {
                var bodyBytes = await ExtractPayloadAsync(rawPayload, message.Body, message.BodyEncoding, _lifetime.Token).ConfigureAwait(false);
                singleStream.Head.TrySetResult(ReadResponseHead(message));
                if (bodyBytes.Length > 0) singleStream.Chunks.Writer.TryWrite(bodyBytes);
                singleStream.Chunks.Writer.TryComplete();
                return;
            }
            if (_pending.TryRemove(message.Id, out var tcs))
            {
                var bodyBytes = await ExtractPayloadAsync(rawPayload, message.Body, message.BodyEncoding, _lifetime.Token).ConfigureAwait(false);
                var (status, headers) = ReadResponseHead(message);
                tcs.TrySetResult(new ConnectOutgoingHttpResult(status, headers, bodyBytes));
                return;
            }
        }

        if (message.Type == "ws-opened" && !string.IsNullOrEmpty(message.Id) && _sockets.TryGetValue(message.Id, out var openedWs))
        {
            openedWs.MarkOpened(message.Protocol, message.DesktopFlowControl == true);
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
            if (IsAuthenticated && message.Code == 4401) RequiresLogin = true;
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
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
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
            if (extraHeaders is not null)
            {
                foreach (var (name, value) in extraHeaders)
                {
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrEmpty(value))
                    {
                        headers[name] = value;
                    }
                }
            }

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

    public async Task SendHttpStreamAsync(
        string method,
        string path,
        string? contentType,
        byte[]? body,
        string? rangeHeader,
        Func<int, Dictionary<string, string>, Task> onHead,
        Func<ReadOnlyMemory<byte>, Task> onChunk,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await WaitForAuthenticatedAsync(ct).ConfigureAwait(false);

        var id = Guid.NewGuid().ToString("N")[..16];
        var state = new OutgoingHttpStreamState();
        if (!_streams.TryAdd(id, state))
        {
            throw new InvalidOperationException("Duplicate outgoing Connect stream ID.");
        }

        var headReceived = false;
        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(contentType))
                headers["Content-Type"] = contentType;
            if (!string.IsNullOrWhiteSpace(rangeHeader))
                headers["Range"] = rangeHeader;
            headers["Accept"] = "*/*";

            var envelope = new ConnectEnvelope
            {
                Type = "http",
                Id = id,
                Method = method.ToUpperInvariant(),
                Path = path,
                Headers = headers,
                AcceptBodyEncoding = "gzip",
                AcceptStream = true,
                Body = body is { Length: > 0 } ? Convert.ToBase64String(body) : null
            };

            await SendEnvelopeAsync(envelope, ct).ConfigureAwait(false);

            using var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            headTimeout.CancelAfter(TimeSpan.FromSeconds(60));
            var (status, responseHeaders) = await state.Head.Task.WaitAsync(headTimeout.Token).ConfigureAwait(false);
            headReceived = true;
            await onHead(status, responseHeaders).ConfigureAwait(false);

            using var streamLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            await foreach (var chunk in state.Chunks.Reader.ReadAllAsync(streamLinked.Token).ConfigureAwait(false))
            {
                await onChunk(chunk).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            if (headReceived || _streams.ContainsKey(id))
            {
                try
                {
                    await SendEnvelopeAsync(new ConnectEnvelope { Type = "http-cancel", Id = id }, _lifetime.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
            throw;
        }
        finally
        {
            _streams.TryRemove(id, out _);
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
        var vnc = path == "/ws/desktop?protocol=vnc"
            || path.StartsWith("/ws/desktop?protocol=vnc&", StringComparison.Ordinal);
        var socket = new ConnectOutgoingWebSocket(
            id,
            SendWsDataAsync,
            SendWsCloseAsync,
            boundedStream: path.StartsWith("/ws/device-stream?", StringComparison.Ordinal)
                || path.StartsWith("/ws/desktop?", StringComparison.Ordinal),
            sendAck: vnc ? SendWsAckAsync : null);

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
                DesktopFlowControl = vnc ? true : null,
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

    private Task SendWsAckAsync(string id, CancellationToken ct) =>
        SendEnvelopeAsync(new ConnectEnvelope { Type = "ws-ack", Id = id }, ct);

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
        foreach (var kv in _streams)
        {
            kv.Value.Head.TrySetCanceled(_lifetime.Token);
            kv.Value.Chunks.Writer.TryComplete(new IOException("Tunnel closed"));
        }
        _streams.Clear();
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
