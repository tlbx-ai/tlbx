using Ai.Tlbx.Ade.Server.Services.Connect;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>
/// High-framerate bidirectional live screen + control WebSocket handler (/ws/device-stream?serial=...&amp;mode=auto|h264|frames).
/// Streams real-time H.264 Annex-B frames (30-60 FPS for WebCodecs) on Android with an instant initial frame
/// and seamless fallback to PNG/JPEG frame streaming for emulators and macOS iOS.
/// Incoming JSON text frames execute low-latency tap/swipe/key/text commands directly on the device without
/// HTTP roundtrip or device re-enumeration overhead.
/// Binary framing: [0x01=H264 Keyframe | 0x02=H264 Delta | 0x03=PNG | 0x04=JPEG] + payload.
/// </summary>
public sealed class DeviceStreamWebSocketHandler(AndroidDeviceService deviceService)
{
    private const byte FrameH264Key = 0x01;
    private const byte FrameH264Delta = 0x02;
    private const byte FramePng = 0x03;
    private const byte FrameJpeg = 0x04;
    internal const int DefaultTargetFps = 10;

    internal static int ClampTargetFps(string? rawFps)
    {
        if (int.TryParse(rawFps, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            return Math.Clamp(parsed, 1, 30);
        }
        return DefaultTargetFps;
    }

    internal static ulong ComputeFrameHash(ReadOnlySpan<byte> data)
    {
        // Fast 64-bit FNV-1a over payload length + sampled/full bytes to skip duplicate static frames.
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis ^ (ulong)data.Length;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= prime;
        }
        return hash;
    }

    // Resolve a single unambiguous target before accepting a socket. Only an
    // absent session ID (legacy client) or a local ID can select this host.
    private static int? ResolveStreamTarget(HttpContext context, out string serial, out PeerSessionRoute? route)
    {
        route = null;
        var query = context.Request.Query;
        var serials = query["serial"];
        var sessions = query["sessionId"];
        serial = serials.ToString().Trim();
        if (serials.Count != 1 || serial.Length == 0 || sessions.Count > 1)
            return StatusCodes.Status400BadRequest;
        if (sessions.Count == 0) return null;

        var session = sessions.ToString();
        if (ConnectV3PeerSessionService.IsPeerAliasId(session))
        {
            var peers = context.RequestServices.GetRequiredService<ConnectV3PeerSessionService>();
            return peers.TryResolveAlias(session, out route) ? null : StatusCodes.Status404NotFound;
        }

        return session.Length == 8 && session.All(char.IsAsciiHexDigit) ? null : StatusCodes.Status400BadRequest;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var auth = context.RequestServices.GetRequiredService<AuthService>();
        var identity = auth.AuthenticateRequestWithContext(context.Request);
        if (identity.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var error = ResolveStreamTarget(context, out var serial, out var route);
        if (error is not null)
        {
            context.Response.StatusCode = error.Value;
            return;
        }

        var mode = context.Request.Query["mode"].ToString().Trim().ToLowerInvariant();
        var targetFps = ClampTargetFps(context.Request.Query["fps"].ToString());
        // Local serial validation belongs on the machine that owns the device.
        if (route is null && IosMacDeviceService.IsSimulatorSerial(serial))
        {
            if (!Guid.TryParseExact(IosMacDeviceService.ExtractUdid(serial), "D", out _))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }
        else if (route is null && IosMacDeviceService.IsIosSerial(serial))
        {
            try
            {
                await deviceService.ResolveAuthorizedSerialAsync(null, serial, false, context.RequestAborted).ConfigureAwait(false);
            }
            catch (AdbProtocolException)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var lease = auth.TrackWebSocketAuthentication(identity, ws);
        if (route is not null)
        {
            await RelayPeerAsync(context, route, ws).ConfigureAwait(false);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        using var sendLock = new SemaphoreSlim(1, 1);

        // Continue reading close frames while the current gesture or text command
        // runs. Switching sessions must cancel queued input on the old socket.
        var commands = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true
        });
        var receiveTask = ReceiveClientCommandsAsync(ws, commands.Writer, cts);
        var controlTask = RunCommandsAsync(ws, serial, sendLock, commands.Reader, cts.Token);

        try
        {
            if (IosMacDeviceService.IsIosSerial(serial))
            {
                await StreamIosFramesAsync(ws, serial, targetFps, sendLock, cts.Token).ConfigureAwait(false);
            }
            else if (mode == "frames")
            {
                await StreamAndroidPngFramesAsync(ws, serial, targetFps, sendLock, cts.Token).ConfigureAwait(false);
            }
            else
            {
                var h264Worked = await TryStreamAndroidH264Async(ws, serial, targetFps, sendLock, cts.Token).ConfigureAwait(false);
                if (!h264Worked && !cts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await StreamAndroidPngFramesAsync(ws, serial, targetFps, sendLock, cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected
        }
        catch (WebSocketException)
        {
            // Client closed socket
        }
        catch (Exception ex)
        {
            if (ws.State == WebSocketState.Open)
            {
                await SendTextJsonAsync(ws, sendLock, BuildErrorJson(ex.Message), CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(receiveTask, controlTask).ConfigureAwait(false); } catch { /* ignore */ }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
                }
                catch { /* ignore */ }
            }
        }
    }

    private static async Task RelayPeerAsync(HttpContext context, PeerSessionRoute route, WebSocket browser)
    {
        var link = context.RequestServices.GetRequiredService<ConnectV3Service>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var path = "/ws/device-stream" + ConnectV3PeerProxyMiddleware.DeviceQuery(context.Request, route);
        try
        {
            await using var peer = await link.OpenPeerWebSocketAsync(route.PeerNodeId, path, null, lifetime.Token).ConfigureAwait(false);
            var frames = RelayFramesAsync(peer, browser, lifetime.Token);
            var controls = RelayControlsAsync(browser, peer, lifetime.Token);
            await Task.WhenAny(frames, controls).ConfigureAwait(false);
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(frames, controls).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or WebSocketException or ArgumentException or
                                   InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            if (browser.State == WebSocketState.Open)
            {
                var error = Encoding.UTF8.GetBytes(BuildErrorJson($"Device stream on {route.PeerName} unavailable: {ex.Message}"));
                await browser.SendAsync(error, WebSocketMessageType.Text, true, context.RequestAborted).ConfigureAwait(false);
            }
        }
        finally
        {
            if (browser.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Link stream ended", context.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    private static async Task RelayFramesAsync(ConnectOutgoingWebSocket peer, WebSocket browser, CancellationToken ct)
    {
        await foreach (var message in peer.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
        {
            var type = message.IsBinary ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
            await browser.SendAsync(message.Payload, type, true, ct).ConfigureAwait(false);
        }
    }

    private static async Task RelayControlsAsync(WebSocket browser, ConnectOutgoingWebSocket peer, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var length = 0;
        while (true)
        {
            var part = await browser.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (part.MessageType != WebSocketMessageType.Text) return;
            length += part.Count;
            if (part.EndOfMessage)
            {
                await peer.SendAsync(buffer.AsMemory(0, length), false, ct).ConfigureAwait(false);
                length = 0;
            }
            else if (length == buffer.Length)
            {
                throw new InvalidDataException("Device control message too large.");
            }
        }
    }

    private async Task<bool> TryStreamAndroidH264Async(WebSocket ws, string serial, int targetFps, SemaphoreSlim sendLock, CancellationToken ct)
    {
        var (touchW, touchH) = await deviceService.TryGetAndroidScreenSizeAsync(serial, ct).ConfigureAwait(false);

        // Immediately send one initial PNG frame so even a completely static screen appears in <200ms
        // while damage-driven H.264 screenrecord warms up.
        try
        {
            var initialPng = await deviceService.CaptureAndroidRawPngAsync(serial, ct).ConfigureAwait(false);
            if (initialPng.Length > 24)
            {
                var (pw, ph) = AdbWireClient.TryReadPngDimensions(initialPng);
                if (touchW <= 0 || touchH <= 0)
                {
                    touchW = pw;
                    touchH = ph;
                }
                await SendMetaAsync(ws, sendLock, "h264", "android", touchW, touchH, null, targetFps, ct).ConfigureAwait(false);
                await SendBinaryFrameAsync(ws, sendLock, FramePng, initialPng, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Non-fatal: continue to H.264 stream
        }

        var emittedAnyKeyframe = false;
        string? lastCodec = null;
        var consecutiveEmptySegments = 0;

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var parser = new AnnexBNalParser();
            var receivedAnyBytes = false;
            var gotFrameThisSegment = false;

            async ValueTask EmitPacketsAsync(IReadOnlyList<AnnexBNalParser.FramePacket> packets)
            {
                if (parser.CodecString is not null && parser.CodecString != lastCodec)
                {
                    lastCodec = parser.CodecString;
                    await SendMetaAsync(ws, sendLock, "h264", "android", touchW, touchH, lastCodec, targetFps, ct).ConfigureAwait(false);
                }
                foreach (var pkt in packets)
                {
                    if (pkt.IsKeyFrame)
                    {
                        emittedAnyKeyframe = true;
                        gotFrameThisSegment = true;
                    }
                    await SendBinaryFrameAsync(ws, sendLock, pkt.IsKeyFrame ? FrameH264Key : FrameH264Delta, pkt.Payload, ct).ConfigureAwait(false);
                }
            }

            try
            {
                await deviceService.StreamAndroidH264RawAsync(
                    serial,
                    touchW,
                    touchH,
                    async chunk =>
                    {
                        receivedAnyBytes = true;
                        await EmitPacketsAsync(parser.Push(chunk.Span)).ConfigureAwait(false);
                    },
                    async () =>
                    {
                        await EmitPacketsAsync(parser.Flush()).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
            }
            catch (AdbProtocolException) when (!emittedAnyKeyframe)
            {
                return false;
            }

            if (!gotFrameThisSegment && !receivedAnyBytes)
            {
                consecutiveEmptySegments++;
                if (!emittedAnyKeyframe || consecutiveEmptySegments >= 2)
                {
                    return false;
                }
            }
            else
            {
                consecutiveEmptySegments = 0;
            }
        }

        return emittedAnyKeyframe;
    }

    private async Task StreamAndroidPngFramesAsync(WebSocket ws, string serial, int targetFps, SemaphoreSlim sendLock, CancellationToken ct)
    {
        var frameIntervalMs = Math.Max(33, 1000 / Math.Max(1, targetFps));
        var sentMeta = false;
        ulong? lastHash = null;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var startedAt = Stopwatch.GetTimestamp();
            var png = await deviceService.CaptureAndroidRawPngAsync(serial, ct).ConfigureAwait(false);
            if (png.Length > 24)
            {
                if (!sentMeta)
                {
                    var (w, h) = AdbWireClient.TryReadPngDimensions(png);
                    await SendMetaAsync(ws, sendLock, "frames", "android", w, h, null, targetFps, ct).ConfigureAwait(false);
                    sentMeta = true;
                }
                var hash = ComputeFrameHash(png);
                if (hash != lastHash)
                {
                    lastHash = hash;
                    await SendBinaryFrameAsync(ws, sendLock, FramePng, png, ct).ConfigureAwait(false);
                }
            }
            var elapsedMs = (int)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            var remainingMs = frameIntervalMs - elapsedMs;
            if (remainingMs > 0)
            {
                await Task.Delay(remainingMs, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task StreamIosFramesAsync(WebSocket ws, string serial, int targetFps, SemaphoreSlim sendLock, CancellationToken ct)
    {
        // A capture starts an Xcode process and may transfer a full PNG over USB.
        var simulator = IosMacDeviceService.IsSimulatorSerial(serial);
        targetFps = Math.Min(targetFps, simulator ? 6 : 2);
        var frameIntervalMs = Math.Max(33, 1000 / Math.Max(1, targetFps));
        var sentMeta = false;
        ulong? lastHash = null;
        // A hinge change can leave every pixel unchanged. Forward the latest
        // measured result to viewers of this simulator without polling idb.
        IosSimulatorPose? pendingPose = null;
        void QueuePose(string source, IosSimulatorPose pose)
        {
            if (source == serial) Interlocked.Exchange(ref pendingPose, pose);
        }

        if (simulator) deviceService.SimulatorPoseChanged += QueuePose;
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var startedAt = Stopwatch.GetTimestamp();
                var (bytes, contentType) = await deviceService.CaptureIosRawFrameAsync(serial, preferJpeg: true, ct).ConfigureAwait(false);
                var pose = Interlocked.Exchange(ref pendingPose, null);
                if (!sentMeta || pose is not null)
                {
                    var meta = BuildMetaJson("frames", "ios", 0, 0, null, targetFps, pose);
                    await SendTextJsonAsync(ws, sendLock, meta, ct).ConfigureAwait(false);
                    sentMeta = true;
                }
                var hash = ComputeFrameHash(bytes);
                if (hash != lastHash)
                {
                    lastHash = hash;
                    var kind = contentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? FrameJpeg : FramePng;
                    await SendBinaryFrameAsync(ws, sendLock, kind, bytes, ct).ConfigureAwait(false);
                }
                var elapsedMs = (int)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                var remainingMs = frameIntervalMs - elapsedMs;
                if (remainingMs > 0)
                {
                    await Task.Delay(remainingMs, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (simulator) deviceService.SimulatorPoseChanged -= QueuePose;
        }
    }

    private async Task RunCommandsAsync(WebSocket ws, string serial, SemaphoreSlim sendLock, ChannelReader<string> reader, CancellationToken ct)
    {
        await foreach (var json in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await ExecuteControlCommandAsync(ws, serial, json, sendLock, ct).ConfigureAwait(false);
        }
    }

    private static async Task ReceiveClientCommandsAsync(WebSocket ws, ChannelWriter<string> writer, CancellationTokenSource cts)
    {
        var buf = new byte[4096];
        using var msgBuf = new MemoryStream();
        try
        {
            while (!cts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(buf, cts.Token).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    await cts.CancelAsync().ConfigureAwait(false);
                    return;
                }
                if (res.MessageType != WebSocketMessageType.Text)
                {
                    continue;
                }

                if (msgBuf.Length + res.Count > 64 * 1024)
                    throw new InvalidDataException("Device control message too large.");
                msgBuf.Write(buf, 0, res.Count);
                if (!res.EndOfMessage) continue;

                var json = Encoding.UTF8.GetString(msgBuf.ToArray());
                msgBuf.SetLength(0);
                await writer.WriteAsync(json, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task ExecuteControlCommandAsync(WebSocket ws, string serial, string json, SemaphoreSlim sendLock, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(type)) return;

            var step = new AndroidBatchStep { Action = type };
            if (root.TryGetProperty("x", out var x) && x.TryGetInt32(out var xv)) step.X = xv;
            if (root.TryGetProperty("y", out var y) && y.TryGetInt32(out var yv)) step.Y = yv;
            if (root.TryGetProperty("x1", out var x1) && x1.TryGetInt32(out var x1v)) step.X1 = x1v;
            if (root.TryGetProperty("y1", out var y1) && y1.TryGetInt32(out var y1v)) step.Y1 = y1v;
            if (root.TryGetProperty("x2", out var x2) && x2.TryGetInt32(out var x2v)) step.X2 = x2v;
            if (root.TryGetProperty("y2", out var y2) && y2.TryGetInt32(out var y2v)) step.Y2 = y2v;
            if (root.TryGetProperty("durationMs", out var dur) && dur.TryGetInt32(out var durv)) step.DurationMs = durv;
            if (root.TryGetProperty("key", out var key)) step.Key = key.GetString();
            if (root.TryGetProperty("text", out var text)) step.Text = text.GetString();

            await deviceService.ExecuteDirectStepAsync(serial, step, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ws.State == WebSocketState.Open)
            {
                await SendTextJsonAsync(ws, sendLock, BuildErrorJson(ex.Message), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    internal static string BuildMetaJson(string mode, string platform, int width, int height, string? codec, int targetFps,
        IosSimulatorPose? pose = null)
    {
        var codecPart = codec is null ? "null" : $"\"{JsonEncodedText.Encode(codec)}\"";
        var posePart = pose is null ? "" : $",\"pose\":{JsonSerializer.Serialize(pose, AppJsonContext.Default.IosSimulatorPose)}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"type\":\"meta\",\"mode\":\"{JsonEncodedText.Encode(mode)}\",\"platform\":\"{JsonEncodedText.Encode(platform)}\",\"width\":{width},\"height\":{height},\"codec\":{codecPart},\"targetFps\":{targetFps}{posePart}}}");
    }

    internal static string BuildErrorJson(string? message)
    {
        var encoded = JsonEncodedText.Encode(message ?? "Unknown error");
        return $"{{\"type\":\"error\",\"message\":\"{encoded}\"}}";
    }

    private static Task SendMetaAsync(WebSocket ws, SemaphoreSlim sendLock, string mode, string platform, int width, int height, string? codec, int targetFps, CancellationToken ct)
    {
        return SendTextJsonAsync(ws, sendLock, BuildMetaJson(mode, platform, width, height, codec, targetFps), ct);
    }

    private static async Task SendBinaryFrameAsync(WebSocket ws, SemaphoreSlim sendLock, byte frameType, byte[] payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var packetLength = 1 + payload.Length;
        var packet = ArrayPool<byte>.Shared.Rent(packetLength);
        try
        {
            packet[0] = frameType;
            Buffer.BlockCopy(payload, 0, packet, 1, payload.Length);
            await sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(packet.AsMemory(0, packetLength), WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    private static async Task SendTextJsonAsync(WebSocket ws, SemaphoreSlim sendLock, string json, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(json);
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            sendLock.Release();
        }
    }
}
