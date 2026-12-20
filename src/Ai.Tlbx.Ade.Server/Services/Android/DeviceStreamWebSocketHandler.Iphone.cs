using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed partial class DeviceStreamWebSocketHandler
{
    private sealed class IphoneStream(AndroidDeviceService owner, IosMacDeviceService.Iphone phone, string session,
        WebSocket ws, SemaphoreSlim sendLock, CancellationTokenSource lifetime) : IAsyncDisposable
    {
        private readonly bool _approvedAtOpen = owner.IsApprovedForSession(session, phone.Serial);
        private readonly IphoneInput _control = owner.PhoneInput(session, phone);
        private Task? _request;
        private volatile bool _offered;
        private volatile bool _ready;
        private int _display;
        private bool Approved => _approvedAtOpen && owner.IsApprovedForSession(session, phone.Serial);

        internal async Task ConnectInputAsync(CancellationToken ct)
        {
            string? message = null;
            if (Approved)
            {
                try
                {
                    await _control.ConnectAsync(ct).ConfigureAwait(false);
                    _ready = Approved;
                }
                catch (Exception ex) when (IphoneTool.IsUnavailable(ex))
                {
                    message = ex is AdbProtocolException ? ex.Message : "iPhone control is unavailable on this Mac.";
                }
            }
            var detail = message is null ? "" : $",\"message\":\"{JsonEncodedText.Encode(message)}\"";
            await SendTextJsonAsync(ws, sendLock,
                $"{{\"type\":\"control\",\"supported\":{(_ready ? "true" : "false")},\"liveTouch\":true{detail}}}", ct).ConfigureAwait(false);
        }

        internal async Task CommandAsync(AndroidBatchStep step, JsonElement root, CancellationToken ct)
        {
            try
            {
                if (!Approved) throw new AndroidApprovalRequiredException(phone.Serial, session);
                if (step.Action == "requestVideoPermission" && _offered)
                {
                    _offered = false;
                    _request = RequestVideoAsync(ct);
                    return;
                }

                var display = Volatile.Read(ref _display);
                if (!_ready || display == 0) throw new ArgumentException("iPhone control is not ready.");
                if (!root.TryGetProperty("width", out var w) || !w.TryGetInt32(out var width) || width != display >> 16 ||
                    !root.TryGetProperty("height", out var h) || !h.TryGetInt32(out var height) || height != (display & 65535))
                    throw new ArgumentException("iPhone display changed. Try again on the current screen.");
                if (step.Action is "touchStart" or "touchMove" or "touchEnd" or "touchCancel")
                {
                    // Bound an abandoned contact even when the browser disappears
                    // without sending a close frame. Socket disposal lifts it.
                    lifetime.CancelAfter(TimeSpan.FromSeconds(10));
                    try { await _control.TouchAsync(step, width, height, ct).ConfigureAwait(false); }
                    finally { if (!_control.TouchActive) lifetime.CancelAfter(Timeout.InfiniteTimeSpan); }
                    return;
                }
                await _control.SendAsync(step, ct, width, height).ConfigureAwait(false);
            }
            catch (Exception ex) when (IphoneTool.IsUnavailable(ex) || _control.TouchActive)
            {
                // A failed send might already have reached the phone. Start a fresh
                // stream, never repeat the command or carry the queue across sockets.
                await lifetime.CancelAsync().ConfigureAwait(false);
            }
        }

        private async Task<bool> UsbAllowedAsync(CancellationToken ct)
        {
            if (!phone.Wired || !Approved) return false;
            string status;
            try { status = await IphoneTool.VideoPermissionAsync(request: false, ct).ConfigureAwait(false); }
            catch (Exception ex) when (IphoneTool.IsUnavailable(ex)) { return false; }
            if (status == "notDetermined" && Approved)
            {
                _offered = true;
                await SendTextJsonAsync(ws, sendLock, """{"type":"videoPermission","requestable":true}""", ct).ConfigureAwait(false);
            }
            return status == "authorized" && Approved;
        }

        // A Mac permission dialog may stay open for a while. Keep video and the
        // command reader running. Re-negotiate on a fresh socket after consent.
        private async Task RequestVideoAsync(CancellationToken ct)
        {
            await SendTextJsonAsync(ws, sendLock, """{"type":"videoPermission","requestable":false}""", ct).ConfigureAwait(false);
            try
            {
                if (Approved && await IphoneTool.VideoPermissionAsync(request: true, ct).ConfigureAwait(false) == "authorized")
                    await lifetime.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (IphoneTool.IsUnavailable(ex))
            {
                await SendTextJsonAsync(ws, sendLock, BuildErrorJson("Could not enable USB video on this Mac."), ct).ConfigureAwait(false);
            }
        }

        internal async Task StreamAsync(bool h264, int fps, CancellationToken ct)
        {
            // Developer capture can run while macOS checks the optional USB source.
            // Never run two CoreDevice screenshot producers for the same viewer.
            var rate = Math.Min(fps, h264 ? 12 : 10);
            using var previewStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var preview = DeveloperStreamAsync(h264, rate, previewStop.Token);
            try
            {
                if (await UsbAllowedAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        await StreamVideoAsync(IphoneTool.Source.Usb, h264, h264 ? fps : rate, StopPreviewAsync, ct).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex) when (IphoneTool.IsUnavailable(ex)) { ct.ThrowIfCancellationRequested(); }
                }

                if (previewStop.IsCancellationRequested)
                    await DeveloperStreamAsync(h264, rate, ct).ConfigureAwait(false);
                else
                    await preview.ConfigureAwait(false);
            }
            finally
            {
                if (!preview.IsCompletedSuccessfully) await StopPreviewAsync().ConfigureAwait(false);
            }

            async Task StopPreviewAsync()
            {
                await previewStop.CancelAsync().ConfigureAwait(false);
                await preview.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private async Task DeveloperStreamAsync(bool h264, int fps, CancellationToken ct)
        {
            if (h264 && phone.Developer && phone.CoreId is not null)
            {
                try
                {
                    var setup = IphoneTool.PrepareVideoAsync(ct);
                    if (!setup.IsCompletedSuccessfully)
                    {
                        // Only the first local Xcode build needs a JPEG preview. End
                        // it before opening the same screenshot service for H.264.
                        using var coldStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var cold = PreviewAsync(Math.Min(fps, 10), coldStop.Token);
                        try { await setup.ConfigureAwait(false); }
                        finally
                        {
                            await coldStop.CancelAsync().ConfigureAwait(false);
                            await cold.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        }
                    }
                    // Reopen an interrupted encoder once. A missing encoder or
                    // a repeated failure goes straight to the image fallback.
                    var started = false;
                    try
                    {
                        await StreamVideoAsync(IphoneTool.Source.DeveloperVideo, true, fps, () =>
                        {
                            started = true;
                            return Task.CompletedTask;
                        }, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (started && IphoneTool.IsUnavailable(ex))
                    {
                        ct.ThrowIfCancellationRequested();
                        Volatile.Write(ref _display, 0);
                        await StreamVideoAsync(IphoneTool.Source.DeveloperVideo, true, fps, null, ct).ConfigureAwait(false);
                    }
                    return;
                }
                catch (Exception ex) when (IphoneTool.IsUnavailable(ex)) { ct.ThrowIfCancellationRequested(); }
            }
            await PreviewAsync(Math.Min(fps, 10), ct).ConfigureAwait(false);
        }

        private async Task StreamVideoAsync(IphoneTool.Source source, bool h264, int rate, Func<Task>? onReady, CancellationToken ct)
        {
            await using var tool = await IphoneTool.OpenVideoAsync(phone, source, rate, h264, ct).ConfigureAwait(false);
            string? previous = null;
            (int Width, int Height) display = default;
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open &&
                   (source != IphoneTool.Source.Usb || Approved))
            {
                var frame = await tool.ReadFrameAsync(source, ct).ConfigureAwait(false);
                if (previous is null)
                {
                    if (frame.Kind != (h264 ? FrameH264Key : FrameJpeg))
                        throw new InvalidDataException("Missing first iPhone video frame.");
                    if (onReady is not null) await onReady().ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                if (frame.Kind != FrameH264Delta)
                {
                    display = source == IphoneTool.Source.Usb && _ready
                        ? IphoneInput.UsbTouchSize(_control.NativeSize, frame.Width, frame.Height)
                        : (frame.Width, frame.Height);
                    var meta = BuildMetaJson(h264 ? "h264" : "frames", "ios", display.Width, display.Height,
                        frame.Codec, rate, scaled: !h264);
                    if (meta != previous)
                    {
                        await SendTextJsonAsync(ws, sendLock, meta, lifetime.Token).ConfigureAwait(false);
                        previous = meta;
                    }
                }
                await PublishAsync(frame with { Width = display.Width, Height = display.Height }).ConfigureAwait(false);
            }
        }

        private static async Task PaceAsync(long started, int fps, CancellationToken ct)
        {
            var remaining = 1000 / fps - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining > 0) await Task.Delay(remaining, ct).ConfigureAwait(false);
        }

        private async Task PreviewAsync(int fps, CancellationToken ct)
        {
            if (phone.Developer && phone.CoreId is not null)
            {
                try
                {
                    await using var tool = await IphoneTool.OpenDeviceAsync(phone.CoreId, control: false, ct).ConfigureAwait(false);
                    await PumpFramesAsync(tool, fps, ct).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (IphoneTool.IsUnavailable(ex)) { ct.ThrowIfCancellationRequested(); }
            }
            await PumpFramesAsync(null, Math.Min(fps, 2), ct).ConfigureAwait(false);
        }

        private async Task PumpFramesAsync(IphoneTool? tool, int fps, CancellationToken ct)
        {
            (int Width, int Height) size = default;
            ulong? hash = null;
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var started = Stopwatch.GetTimestamp();
                IphoneTool.Frame frame;
                if (tool is not null)
                {
                    frame = await tool.ReadFrameAsync(IphoneTool.Source.Jpeg, ct).ConfigureAwait(false);
                }
                else
                {
                    var (png, _) = await owner.Ios.CaptureStandardScreenshotAsync(phone.Serial, preferJpeg: false, ct).ConfigureAwait(false);
                    var dimensions = AdbWireClient.TryReadPngDimensions(png);
                    frame = new IphoneTool.Frame(FramePng, dimensions.Width, dimensions.Height, null, png);
                }
                if (size != (frame.Width, frame.Height))
                {
                    size = (frame.Width, frame.Height);
                    var meta = BuildMetaJson("frames", "ios", size.Width, size.Height, null, fps, scaled: tool is not null);
                    await SendTextJsonAsync(ws, sendLock, meta, lifetime.Token).ConfigureAwait(false);
                }
                var current = ComputeFrameHash(frame.Payload);
                if (current != hash)
                {
                    hash = current;
                    await PublishAsync(frame).ConfigureAwait(false);
                }
                await PaceAsync(started, fps, ct).ConfigureAwait(false);
            }
        }

        // Cancel only the producer during a source change. Cancelling an
        // in-flight WebSocket send also aborts the shared socket.
        private async Task PublishAsync(IphoneTool.Frame frame)
        {
            await SendBinaryFrameAsync(ws, sendLock, frame.Kind, frame.Payload, lifetime.Token).ConfigureAwait(false);
            Volatile.Write(ref _display, frame.Width << 16 | frame.Height);
        }

        public async ValueTask DisposeAsync()
        {
            await _control.DisposeAsync().ConfigureAwait(false);
            if (_request is not null) await _request.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
