using System.Globalization;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>A single approved socket or batch, bound to one CoreDevice identifier.</summary>
internal sealed class IphoneInput(IosMacDeviceService.Iphone phone, SemaphoreSlim gate, Func<bool> approved) : IAsyncDisposable
{
    private IphoneTool? _tool;
    internal (int Width, int Height) NativeSize { get; private set; }
    internal bool TouchActive { get; private set; }

    internal async Task ConnectAsync(CancellationToken ct)
    {
        if (!approved()) throw new AdbProtocolException("Approve this iPhone in the session's Device tab.");
        if (!phone.SupportsHid || phone.CoreId is null)
            throw new AdbProtocolException("iPhone control requires Xcode developer services with remote input and Developer Mode.");
        if (_tool is not null) return;

        _tool = await IphoneTool.OpenDeviceAsync(phone.CoreId, control: true, ct).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var hello = (await _tool.ExchangeAsync(null, limit.Token).ConfigureAwait(false)).Split(' ');
            if (hello is not ["ready", var w, var h] ||
                !int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width is < 1 or > 16384 ||
                !int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height is < 1 or > 16384)
                throw new AdbProtocolException("iPhone control is unavailable.");
            NativeSize = (width, height);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("Timed out connecting to iPhone control.");
        }
    }

    // A muxed USB source may be downscaled by AVFoundation. Keep touch in
    // native pixels and reject a cropped or letterboxed feed.
    internal static (int Width, int Height) UsbTouchSize((int Width, int Height) native, int videoWidth, int videoHeight)
    {
        var (w, h) = native;
        if ((w > h) != (videoWidth > videoHeight)) (w, h) = (h, w);
        if (Math.Abs((long)videoWidth * h - (long)videoHeight * w) * 100 > 2L * videoHeight * w)
            throw new InvalidDataException("USB video does not match the iPhone display.");
        return (w, h);
    }

    internal async Task SendAsync(AndroidBatchStep step, CancellationToken ct, int width = 0, int height = 0)
    {
        if (TouchActive) throw new ArgumentException("Finish the current iPhone gesture first.");
        var command = BuildCommand(step, width, height);
        await ConnectAsync(ct).ConfigureAwait(false);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ExchangeAsync(command, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    // The WebSocket has one ordered reader. Keep the device-wide gate from
    // down through up so another viewer or batch cannot split a gesture.
    internal async Task TouchAsync(AndroidBatchStep step, int width, int height, CancellationToken ct)
    {
        var phase = step.Action switch
        {
            "touchStart" => 0, "touchMove" => 1, "touchEnd" => 2, "touchCancel" => 3,
            _ => throw new ArgumentException("Unsupported iPhone touch phase.")
        };
        if (phase != 3 && (step.X is null or < 0 || step.X >= width || step.Y is null or < 0 || step.Y >= height))
            throw new ArgumentException("Invalid iPhone touch coordinates.");
        if (phase == 0)
        {
            if (TouchActive || !await gate.WaitAsync(0, ct).ConfigureAwait(false))
                throw new ArgumentException("iPhone input is busy. Try again.");
            TouchActive = true;
        }
        else if (!TouchActive) return;

        var command = phase == 3 ? "lift" :
            string.Create(CultureInfo.InvariantCulture, $"contact {phase} {width} {height} {step.X} {step.Y}");
        await ExchangeAsync(command, ct).ConfigureAwait(false);
        if (phase >= 2) ReleaseTouch();
    }

    private void ReleaseTouch()
    {
        if (!TouchActive) return;
        TouchActive = false;
        gate.Release();
    }

    private async Task ExchangeAsync(string command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!approved()) throw new AdbProtocolException("iPhone control is no longer approved for this session.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var response = await _tool!.ExchangeAsync(command, limit.Token).ConfigureAwait(false);
            if (response == "stale") throw new ArgumentException("iPhone display changed or coordinates out of bounds. Try again on the current screen.");
            if (response != "ok") throw new AdbProtocolException("iPhone input failed.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("iPhone input timed out. Check the screen before retrying.");
        }
    }

    internal static string BuildCommand(AndroidBatchStep step, int width, int height)
    {
        var action = step.Action?.Trim().ToLowerInvariant();
        switch (action)
        {
            case "tap":
            case "swipe":
                var tap = action == "tap";
                var x = tap ? step.X : step.X1;
                var y = tap ? step.Y : step.Y1;
                var endX = tap ? x : step.X2;
                var endY = tap ? y : step.Y2;
                if (x is null or < 0 || y is null or < 0 || endX is null or < 0 || endY is null or < 0)
                    throw new ArgumentException("iPhone gestures require non-negative screen coordinates.");
                var ms = Math.Clamp(step.DurationMs ?? (tap ? 45 : 300), tap ? 25 : 50, 5000);
                return string.Create(CultureInfo.InvariantCulture, $"touch {width} {height} {x} {y} {endX} {endY} {ms}");
            case "key":
                return step.Key?.Trim().ToUpperInvariant() switch
                {
                    "HOME" => "home",
                    "ENTER" or "RETURN" => "keys 40",
                    "ESCAPE" or "ESC" => "keys 41",
                    "BACKSPACE" or "DEL" => "keys 42",
                    "TAB" => "keys 43",
                    "SPACE" => "keys 44",
                    "FORWARD_DEL" => "keys 76",
                    "RIGHT" => "keys 79",
                    "LEFT" => "keys 80",
                    "DOWN" => "keys 81",
                    "UP" => "keys 82",
                    _ => throw new ArgumentException("Unsupported iPhone key.")
                };
            case "text":
                if (string.IsNullOrEmpty(step.Text) || step.Text.Length > 512)
                    throw new ArgumentException("iPhone text must contain 1–512 characters.");
                return EncodeKeys(step.Text);
            default:
                throw new ArgumentException("Unsupported iPhone input.");
        }
    }

    // USB keyboard usage IDs, with Shift/Option carried in the next two bits.
    // Validate the entire string before sending anything. Never use the Mac clipboard.
    private static string EncodeKeys(string text)
    {
        const int shift = 256, option = 512;
        const string plain = "abcdefghijklmnopqrstuvwxyz1234567890\n\0\0\t -=[]\\\0;'\u0060,./";
        const string shifted = "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()\0\0\0\0\0_+{}|\0:\"~<>?";
        var keys = new List<int>(text.Length);
        foreach (var character in text.ReplaceLineEndings("\n"))
        {
            var c = character;
            if (c is 'ä' or 'ö' or 'ü' or 'Ä' or 'Ö' or 'Ü')
            {
                keys.Add(option | 24);
                c = c switch { 'ä' => 'a', 'ö' => 'o', 'ü' => 'u', 'Ä' => 'A', 'Ö' => 'O', _ => 'U' };
            }
            if (c == 'ß') keys.Add(option | 22);
            else if (c != '\0' && plain.IndexOf(c, StringComparison.Ordinal) is var lower && lower >= 0) keys.Add(lower + 4);
            else if (c != '\0' && shifted.IndexOf(c, StringComparison.Ordinal) is var upper && upper >= 0) keys.Add(shift | (upper + 4));
            else throw new ArgumentException("Unsupported iPhone text. Use a US hardware keyboard layout, ASCII, ä, ö, ü or ß.");
        }
        return "keys " + string.Join(' ', keys);
    }

    public async ValueTask DisposeAsync()
    {
        // EOF lifts any contact on the helper before another stream takes over.
        try { if (_tool is not null) await _tool.DisposeAsync().ConfigureAwait(false); }
        finally { ReleaseTouch(); }
    }
}
