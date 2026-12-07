using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>
/// High-framerate live screen WebSocket handler (/ws/device-stream?serial=...&amp;mode=auto|h264|frames).
/// Streams real-time H.264 Annex-B frames (30-60 FPS for WebCodecs) on Android with seamless fallback
/// to memory-only PNG/JPEG frame streaming (zero disk writes) for emulators and macOS iOS Simulators.
/// Binary framing: [0x01=H264 Keyframe | 0x02=H264 Delta | 0x03=PNG | 0x04=JPEG] + payload.
/// </summary>
public sealed class DeviceStreamWebSocketHandler(AndroidDeviceService deviceService)
{
    private const byte FrameH264Key = 0x01;
    private const byte FrameH264Delta = 0x02;
    private const byte FramePng = 0x03;
    private const byte FrameJpeg = 0x04;

    public async Task HandleAsync(HttpContext context)
    {
        var serial = context.Request.Query["serial"].ToString().Trim();
        var mode = context.Request.Query["mode"].ToString().Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(serial))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

        // Drain incoming client close frames in background so abrupt closes cancel the stream immediately.
        var drainTask = DrainClientAsync(ws, cts);

        try
        {
            if (IosMacDeviceService.IsIosSerial(serial))
            {
                await StreamIosFramesAsync(ws, serial, cts.Token).ConfigureAwait(false);
            }
            else if (mode == "frames")
            {
                await StreamAndroidPngFramesAsync(ws, serial, cts.Token).ConfigureAwait(false);
            }
            else
            {
                var h264Worked = await TryStreamAndroidH264Async(ws, serial, cts.Token).ConfigureAwait(false);
                if (!h264Worked && !cts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await StreamAndroidPngFramesAsync(ws, serial, cts.Token).ConfigureAwait(false);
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
                await SendTextJsonAsync(ws, $"{{\"type\":\"error\",\"message\":{JsonSerializer.Serialize(ex.Message)}}}", CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            try { await drainTask.ConfigureAwait(false); } catch { /* ignore */ }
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

    private async Task<bool> TryStreamAndroidH264Async(WebSocket ws, string serial, CancellationToken ct)
    {
        var emittedAnyKeyframe = false;
        string? lastCodec = null;
        var (width, height) = await deviceService.TryGetAndroidScreenSizeAsync(serial, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var parser = new AnnexBNalParser();
            var gotFrameThisSegment = false;
            using var segmentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var firstFrameWatchdog = !emittedAnyKeyframe
                ? new CancellationTokenSource(TimeSpan.FromSeconds(3))
                : null;
            using var linked = firstFrameWatchdog is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(segmentCts.Token, firstFrameWatchdog.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(segmentCts.Token);

            try
            {
                await deviceService.StreamAndroidH264RawAsync(serial, async chunk =>
                {
                    var packets = parser.Push(chunk.Span);
                    if (parser.CodecString is not null && parser.CodecString != lastCodec)
                    {
                        lastCodec = parser.CodecString;
                        await SendMetaAsync(ws, "h264", "android", width, height, lastCodec, ct).ConfigureAwait(false);
                    }
                    foreach (var pkt in packets)
                    {
                        if (pkt.IsKeyFrame)
                        {
                            emittedAnyKeyframe = true;
                            gotFrameThisSegment = true;
                            firstFrameWatchdog?.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                        await SendBinaryFrameAsync(ws, pkt.IsKeyFrame ? FrameH264Key : FrameH264Delta, pkt.Payload, ct).ConfigureAwait(false);
                    }
                }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !emittedAnyKeyframe)
            {
                return false;
            }
            catch (AdbProtocolException) when (!emittedAnyKeyframe)
            {
                return false;
            }

            if (!gotFrameThisSegment && !emittedAnyKeyframe)
            {
                return false;
            }
        }

        return emittedAnyKeyframe;
    }

    private async Task StreamAndroidPngFramesAsync(WebSocket ws, string serial, CancellationToken ct)
    {
        var sentMeta = false;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var png = await deviceService.CaptureAndroidRawPngAsync(serial, ct).ConfigureAwait(false);
            if (png.Length > 24)
            {
                if (!sentMeta)
                {
                    var (w, h) = AdbWireClient.TryReadPngDimensions(png);
                    await SendMetaAsync(ws, "frames", "android", w, h, null, ct).ConfigureAwait(false);
                    sentMeta = true;
                }
                await SendBinaryFrameAsync(ws, FramePng, png, ct).ConfigureAwait(false);
            }
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
    }

    private async Task StreamIosFramesAsync(WebSocket ws, string serial, CancellationToken ct)
    {
        var sentMeta = false;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var (bytes, contentType) = await deviceService.CaptureIosRawFrameAsync(serial, preferJpeg: true, ct).ConfigureAwait(false);
            if (!sentMeta)
            {
                await SendMetaAsync(ws, "frames", "ios", 0, 0, null, ct).ConfigureAwait(false);
                sentMeta = true;
            }
            var kind = contentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? FrameJpeg : FramePng;
            await SendBinaryFrameAsync(ws, kind, bytes, ct).ConfigureAwait(false);
            await Task.Delay(35, ct).ConfigureAwait(false);
        }
    }

    private static Task SendMetaAsync(WebSocket ws, string mode, string platform, int width, int height, string? codec, CancellationToken ct)
    {
        var codecPart = codec is null ? "null" : JsonSerializer.Serialize(codec);
        var json = string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"type\":\"meta\",\"mode\":\"{mode}\",\"platform\":\"{platform}\",\"width\":{width},\"height\":{height},\"codec\":{codecPart}}}");
        return SendTextJsonAsync(ws, json, ct);
    }

    private static async Task SendBinaryFrameAsync(WebSocket ws, byte frameType, byte[] payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var packet = new byte[1 + payload.Length];
        packet[0] = frameType;
        Buffer.BlockCopy(payload, 0, packet, 1, payload.Length);
        await ws.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static async Task SendTextJsonAsync(WebSocket ws, string json, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static async Task DrainClientAsync(WebSocket ws, CancellationTokenSource cts)
    {
        var buf = new byte[256];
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
            }
        }
        catch
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
    }
}
