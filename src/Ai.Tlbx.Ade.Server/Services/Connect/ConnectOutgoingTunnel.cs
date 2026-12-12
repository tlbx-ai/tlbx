using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

internal sealed record ConnectOutgoingHttpResult(
    int Status,
    Dictionary<string, string> Headers,
    byte[] Body);

/// <summary>
/// Initiator-side Link v3 E2EE HTTP tunnel client speaking the exact ConnectFrames/ConnectEnvelope protocol
/// to a peer box's ConnectTunnel over WebRTC DataChannel.
/// </summary>
internal sealed class ConnectOutgoingTunnel : IAsyncDisposable
{
    private readonly ConnectV3PeerAuthentication _peer;
    private readonly CancellationTokenSource _lifetime;
    private readonly ConnectFrames _frames = new();
    private readonly ConnectFrameSender _sender;
    private readonly TaskCompletionSource _authenticated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConnectOutgoingHttpResult>> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    public bool IsAuthenticated => _authenticated.Task.IsCompletedSuccessfully;

    public ConnectOutgoingTunnel(
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> send,
        ConnectV3PeerAuthentication peer,
        CancellationToken ct)
    {
        _peer = peer;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sender = new ConnectFrameSender(send, _lifetime.Token);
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
            await SendEnvelopeAsync(proof, _lifetime.Token).ConfigureAwait(false);
            return;
        }

        if (message.Type == "authOk")
        {
            _authenticated.TrySetResult();
            return;
        }

        if (message.Type == "http-result" && !string.IsNullOrEmpty(message.Id) && _pending.TryRemove(message.Id, out var tcs))
        {
            byte[] bodyBytes;
            if (rawPayload is { } bin)
            {
                bodyBytes = bin.ToArray();
            }
            else if (!string.IsNullOrEmpty(message.Body))
            {
                bodyBytes = Convert.FromBase64String(message.Body);
            }
            else
            {
                bodyBytes = [];
            }

            if (string.Equals(message.BodyEncoding, "gzip", StringComparison.OrdinalIgnoreCase) && bodyBytes.Length > 0)
            {
                using var input = new MemoryStream(bodyBytes);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                await gzip.CopyToAsync(output, _lifetime.Token).ConfigureAwait(false);
                bodyBytes = output.ToArray();
            }

            tcs.TrySetResult(new ConnectOutgoingHttpResult(
                message.Status ?? 200,
                message.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                bodyBytes));
        }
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
        _sender.Dispose();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
