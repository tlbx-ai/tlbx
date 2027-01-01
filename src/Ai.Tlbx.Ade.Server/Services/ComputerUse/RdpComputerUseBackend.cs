using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.WebSockets;
using StbImageSharp;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

public sealed class RdpBridgeServerCommand
{
    public string Type { get; set; } = string.Empty;
    public int RequestId { get; set; }
    public ComputerActionStep? Step { get; set; }
    public int? ScreenX { get; set; }
    public int? ScreenY { get; set; }
    public int? ToScreenX { get; set; }
    public int? ToScreenY { get; set; }
    public string? Text { get; set; }
}

public sealed class RdpBridgeClientMessage
{
    public string Type { get; set; } = string.Empty;
    public int RequestId { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? Text { get; set; }
}

/// <summary>
/// Server-side Computer Use backend bridged over an authenticated WebSocket to a browser-hosted
/// IronRDP WASM session. User credentials stay inside the approving browser and never touch the agent.
/// </summary>
internal sealed class RdpComputerUseBackend : IComputerUseBackend, IDisposable
{
    private const int MaxBridgeMessageBytes = 16 * 1024 * 1024;
    private readonly ComputerRemoteTarget _target;
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RdpBridgeReply>> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<(int Width, int Height)> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _nextRequestId;
    private int _width;
    private int _height;
    private int _cursorX;
    private int _cursorY;
    private string _clipboardText = string.Empty;
    private readonly Lock _stateLock = new();
    private int _disposed;

    private sealed record RdpBridgeReply(bool Ok, string? Error, byte[]? BinaryData, int Width, int Height, string? Text);

    public string PlatformName => "rdp";
    public int Width { get { lock (_stateLock) return _width; } }
    public int Height { get { lock (_stateLock) return _height; } }

    public event Action? OnGlobalKillHotkey
    {
        add { }
        remove { }
    }

    internal event Action<string>? OnDisconnected;

    internal RdpComputerUseBackend(ComputerRemoteTarget target, WebSocket socket)
    {
        _target = target;
        _socket = socket;
        _width = target.Width;
        _height = target.Height;
    }

    internal Task<(int Width, int Height)> WaitReadyAsync(CancellationToken ct)
        => _readyTcs.Task.WaitAsync(ct);

    internal async Task RunReceiveLoopAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;
        var buffer = new byte[64 * 1024];
        try
        {
            while (!token.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var (type, payload) = await WebSocketMessageReader.ReadAsync(_socket, buffer, MaxBridgeMessageBytes, token).ConfigureAwait(false);
                if (type == WebSocketMessageType.Close) break;
                if (type == WebSocketMessageType.Text && !payload.IsEmpty)
                {
                    var msg = JsonSerializer.Deserialize(payload.Span, AppJsonContext.Default.RdpBridgeClientMessage);
                    if (msg is null) continue;
                    HandleTextMessage(msg);
                }
                else if (type == WebSocketMessageType.Binary && payload.Length >= 12)
                {
                    // Binary frame format: [int32 LE requestId][int32 LE width][int32 LE height][PNG bytes...]
                    var reqId = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[0..4]);
                    var w = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[4..8]);
                    var h = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[8..12]);
                    var pngBytes = payload.Span[12..].ToArray();
                    if (w > 0 && h > 0)
                    {
                        lock (_stateLock) { _width = w; _height = h; }
                    }
                    if (_pending.TryRemove(reqId, out var tcs))
                    {
                        tcs.TrySetResult(new RdpBridgeReply(true, null, pngBytes, w, h, null));
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            Log.Warn(() => $"RDP Computer Use bridge receive loop ended: {ex.Message}");
            _readyTcs.TrySetException(ex);
        }
        finally
        {
            const string reason = "RDP browser bridge disconnected.";
            _readyTcs.TrySetException(new InvalidOperationException(reason));
            foreach (var kv in _pending)
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new InvalidOperationException(reason));
            }
            OnDisconnected?.Invoke(reason);
        }
    }

    private void HandleTextMessage(RdpBridgeClientMessage msg)
    {
        switch (msg.Type)
        {
            case "ready":
                if (msg.Width > 0 && msg.Height > 0)
                {
                    lock (_stateLock) { _width = msg.Width; _height = msg.Height; }
                }
                _readyTcs.TrySetResult((Width, Height));
                break;

            case "error":
                _readyTcs.TrySetException(new InvalidOperationException(
                    string.IsNullOrWhiteSpace(msg.Error) ? "RDP connection failed." : msg.Error));
                break;

            case "resized":
                if (msg.Width > 0 && msg.Height > 0)
                {
                    lock (_stateLock) { _width = msg.Width; _height = msg.Height; }
                }
                break;

            case "clipboard":
                lock (_stateLock) _clipboardText = msg.Text ?? string.Empty;
                break;

            case "ack":
                if (_pending.TryRemove(msg.RequestId, out var tcs))
                {
                    tcs.TrySetResult(new RdpBridgeReply(msg.Ok, msg.Error, null, msg.Width, msg.Height, msg.Text));
                }
                break;
        }
    }

    private async Task<RdpBridgeReply> SendCommandAsync(RdpBridgeServerCommand cmd, TimeSpan timeout, CancellationToken ct)
    {
        if (_disposed != 0 || _socket.State != WebSocketState.Open)
            throw new InvalidOperationException("RDP Computer Use session is not connected.");

        var id = Interlocked.Increment(ref _nextRequestId);
        cmd.RequestId = id;
        var tcs = new TaskCompletionSource<RdpBridgeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(cmd, AppJsonContext.Default.RdpBridgeServerCommand);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _socket.SendAsync(json, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            cts.CancelAfter(timeout);
            var reply = await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
            if (!reply.Ok)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(reply.Error) ? "RDP action failed." : reply.Error);
            return reply;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
        int w, h;
        lock (_stateLock) { w = _width; h = _height; }
        var rect = new ComputerRect { X = 0, Y = 0, Width = w, Height = h };
        return Task.FromResult<List<ComputerMonitorInfo>>([
            new ComputerMonitorInfo
            {
                Index = 0,
                Name = $"RDP · {_target.DisplayTarget}",
                IsPrimary = true,
                Bounds = rect,
                WorkArea = rect,
                ScaleFactor = 1.0
            }
        ]);
    }

    public Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
        => Task.FromResult(new ComputerWindowsResponse { Platform = PlatformName, Windows = [] });

    public Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
        => throw new InvalidOperationException("Window activation by ID is not available over RDP. Use computer_see/computer_do with visual coordinates or hotkeys.");

    public Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct)
        => throw new InvalidOperationException("Direct OS process launch is not available over RDP. Use hotkeys (e.g. Win+R) via computer_do.");

    public async Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
    {
        var reply = await SendCommandAsync(new RdpBridgeServerCommand { Type = "capture" }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (reply.BinaryData is null || reply.BinaryData.Length == 0)
            throw new InvalidOperationException("RDP bridge returned an empty frame.");

        var decoded = ImageResult.FromMemory(reply.BinaryData, ColorComponents.RedGreenBlueAlpha);
        var w = decoded.Width;
        var h = decoded.Height;
        lock (_stateLock) { _width = w; _height = h; }

        var bounds = new ComputerRect { X = 0, Y = 0, Width = w, Height = h };
        if (region is not null && region.Width > 0 && region.Height > 0)
        {
            var cx = Math.Clamp(region.X, 0, Math.Max(0, w - 1));
            var cy = Math.Clamp(region.Y, 0, Math.Max(0, h - 1));
            var cw = Math.Clamp(region.Width, 1, w - cx);
            var ch = Math.Clamp(region.Height, 1, h - cy);
            var crop = new ComputerRect { X = cx, Y = cy, Width = cw, Height = ch };
            return new RawScreenCapture(ComputerUseImageProcessor.CropRgba(decoded.Data, w, h, crop), cw, ch, crop, null, $"RDP · {_target.DisplayTarget}");
        }

        return new RawScreenCapture(decoded.Data, w, h, bounds, null, $"RDP · {_target.DisplayTarget}");
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        if (toScreenX.HasValue && toScreenY.HasValue)
        {
            _cursorX = toScreenX.Value;
            _cursorY = toScreenY.Value;
        }
        else if (screenX.HasValue && screenY.HasValue)
        {
            _cursorX = screenX.Value;
            _cursorY = screenY.Value;
        }

        await SendCommandAsync(new RdpBridgeServerCommand
        {
            Type = "input",
            Step = step,
            ScreenX = screenX,
            ScreenY = screenY,
            ToScreenX = toScreenX,
            ToScreenY = toScreenY
        }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
    }

    public Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct)
        => Task.FromResult((_cursorX, _cursorY));

    public async Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
    {
        _cursorX = x;
        _cursorY = y;
        await ExecuteInputStepAsync(new ComputerActionStep { Action = "move" }, x, y, null, null, ct).ConfigureAwait(false);
    }

    public Task<string?> GetFocusedWindowIdAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<string> ReadClipboardTextAsync(CancellationToken ct)
    {
        lock (_stateLock) return Task.FromResult(_clipboardText);
    }

    public async Task WriteClipboardTextAsync(string text, CancellationToken ct)
    {
        await SendCommandAsync(new RdpBridgeServerCommand { Type = "clipboard_write", Text = text ?? string.Empty }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        lock (_stateLock) _clipboardText = text ?? string.Empty;
    }

    public Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct)
        => Task.FromResult<List<ComputerUiNode>>([]);

    public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct)
        => Task.FromResult(false);

    public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct)
        => Task.FromResult(false);

    public Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
        => Task.FromResult(false);

    public void ReleaseAllInput()
    {
        if (_disposed != 0 || _socket.State != WebSocketState.Open) return;
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(
                new RdpBridgeServerCommand { Type = "release_all" },
                AppJsonContext.Default.RdpBridgeServerCommand);
            _ = _socket.SendAsync(json, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime.Cancel(); } catch { }
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Remote Computer Use stopped", cts.Token).GetAwaiter().GetResult();
            }
        }
        catch { }
        _sendLock.Dispose();
        _lifetime.Dispose();
    }
}

/// <summary>
/// RDCleanPath v1 TLS proxy restricted strictly to a user-approved Computer Use remote RDP target.
/// Never honors destination host overrides from the client packet.
/// </summary>
internal static class RemoteRdpProxy
{
    private const int MaxPeerMessageBytes = 4 * 1024 * 1024;

    internal static async Task HandleAsync(
        WebSocket socket,
        ComputerRemoteTarget approvedTarget,
        ConnectV3Service? linkService,
        CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        var status = WebSocketCloseStatus.NormalClosure;
        var closeReason = "RDP disconnected";

        try
        {
            if (!string.IsNullOrWhiteSpace(approvedTarget.Peer))
            {
                if (linkService is null) throw new InvalidOperationException("tlbx Link is not available.");
                await using var peer = await linkService.OpenPeerWebSocketAsync(
                    approvedTarget.Peer, "/ws/desktop?protocol=rdp", null, token).ConfigureAwait(false);
                await DuplexAsync(lifetime, FromPeerAsync(peer, socket, token), ToPeerAsync(socket, peer, token)).ConfigureAwait(false);
            }
            else
            {
                var host = approvedTarget.Host?.Trim() ?? string.Empty;
                var port = approvedTarget.Port is >= 1 and <= 65535 ? approvedTarget.Port : 3389;
                using var tcp = new TcpClient { NoDelay = true };
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
                setup.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    await tcp.ConnectAsync(host, port, setup.Token).ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    await DesktopRdp.TrySendErrorAsync(socket, 1, ex.ErrorCode, setup.Token).ConfigureAwait(false);
                    throw;
                }

                await using var tls = await OpenRemoteRdpAsync(tcp.GetStream(), socket, host, approvedTarget.DisplayTarget, setup.Token).ConfigureAwait(false);
                await DuplexAsync(lifetime, FromStreamAsync(tls, socket, token), ToStreamAsync(socket, tls, token)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (EndOfStreamException) when (socket.State == WebSocketState.CloseReceived) { }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or AuthenticationException
            or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException
            or System.Formats.Asn1.AsnContentException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            status = WebSocketCloseStatus.InternalServerError;
            closeReason = ex switch
            {
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "RDP port refused on remote host",
                SocketException => "Could not reach remote RDP host",
                AuthenticationException => "RDP TLS handshake failed",
                TimeoutException or OperationCanceledException => "Remote RDP handshake timed out",
                InvalidDataException ide when !string.IsNullOrWhiteSpace(ide.Message) && ide.Message.Length <= 110 => ide.Message,
                _ => "Remote RDP disconnected"
            };
            Log.Warn(() => $"Computer Use remote RDP proxy failed ({approvedTarget.DisplayTarget}): {closeReason} ({ex.GetType().Name})");
        }

        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseOutputAsync(status, closeReason, timeout.Token).ConfigureAwait(false); }
            catch { }
        }
    }

    private static async Task<SslStream> OpenRemoteRdpAsync(Stream network, WebSocket socket, string targetHost, string serverAddress, CancellationToken ct)
    {
        var (type, request) = await WebSocketMessageReader.ReadAsync(socket, new byte[32768], 64 * 1024, ct).ConfigureAwait(false);
        if (type != WebSocketMessageType.Binary || request.IsEmpty)
            throw new InvalidDataException("Empty RDCleanPath negotiation request.");

        var negotiation = DesktopRdp.ReadNegotiation(request);
        await network.WriteAsync(negotiation, ct).ConfigureAwait(false);

        var header = new byte[4];
        await network.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (header[0] != 3 || header[1] != 0 || size is < 19 or > 260)
            throw new InvalidDataException("Invalid X.224 Connection Confirm from remote RDP server.");
        var confirm = new byte[size];
        header.CopyTo(confirm, 0);
        await network.ReadExactlyAsync(confirm.AsMemory(4), ct).ConfigureAwait(false);
        if (confirm[5] != 0xd0)
            throw new InvalidDataException("Unexpected X.224 PDU type from remote RDP server.");

        if (confirm[11] == 3)
        {
            var failureCode = BinaryPrimitives.ReadUInt32LittleEndian(confirm.AsSpan(15));
            await DesktopRdp.TrySendErrorAsync(socket, 3, null, ct).ConfigureAwait(false);
            throw new InvalidDataException($"Remote Desktop rejected negotiation (code {failureCode}).");
        }

        var selectedProtocol = BinaryPrimitives.ReadUInt32LittleEndian(confirm.AsSpan(15));
        if (confirm[11] != 2 || selectedProtocol is not (1 or 2 or 8))
        {
            await DesktopRdp.TrySendErrorAsync(socket, 3, null, ct).ConfigureAwait(false);
            throw new InvalidDataException($"Remote Desktop selected unsupported security protocol ({selectedProtocol}).");
        }

        // User explicitly approved this remote RDP host:port; remote Windows/xrdp servers typically use self-signed certs.
        var tls = new SslStream(network, false, static (_, cert, _, _) => cert is not null);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = IPAddress.TryParse(targetHost, out _) ? "rdp" : targetHost
            }, ct).ConfigureAwait(false);
            var reply = DesktopRdp.WriteResponse(confirm, tls.RemoteCertificate!.GetRawCertData(), serverAddress);
            await socket.SendAsync(reply, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            return tls;
        }
        catch (AuthenticationException)
        {
            await DesktopRdp.TrySendErrorAsync(socket, 1, null, ct).ConfigureAwait(false);
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DuplexAsync(CancellationTokenSource lifetime, Task read, Task write)
    {
        await Task.WhenAny(read, write).ConfigureAwait(false);
        await lifetime.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(read, write).ConfigureAwait(false);
    }

    private static async Task FromPeerAsync(ConnectOutgoingWebSocket peer, WebSocket socket, CancellationToken ct)
    {
        await foreach (var message in peer.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await socket.SendAsync(message.Payload, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            await peer.AcknowledgeAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task ToPeerAsync(WebSocket socket, ConnectOutgoingWebSocket peer, CancellationToken ct)
    {
        var buffer = new byte[32768];
        while (true)
        {
            var (type, payload) = await WebSocketMessageReader.ReadAsync(socket, buffer, MaxPeerMessageBytes, ct).ConfigureAwait(false);
            if (type != WebSocketMessageType.Binary || payload.IsEmpty) return;
            await peer.SendAsync(payload, true, ct).ConfigureAwait(false);
        }
    }

    private static async Task FromStreamAsync(Stream stream, WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[ConnectWebSocketRelay.DesktopChunkSize];
        while (await stream.ReadAsync(buffer, ct).ConfigureAwait(false) is var count && count > 0)
            await socket.SendAsync(buffer.AsMemory(0, count), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    private static async Task ToStreamAsync(WebSocket socket, Stream stream, CancellationToken ct)
    {
        var buffer = new byte[32768];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (part.MessageType != WebSocketMessageType.Binary) return;
            await stream.WriteAsync(buffer.AsMemory(0, part.Count), ct).ConfigureAwait(false);
        }
    }
}
