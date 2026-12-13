using System.Globalization;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed partial class IosMacDeviceService
{
    // Device discovery replaces this snapshot. Never identify a simulator by its editable name.
    private volatile HashSet<string>? _hingeSimulators;
    private bool SupportsHinge(string serial) => _hingeSimulators?.Contains(serial) == true;
    private sealed record IdbCapabilities(string Path, DateTime Modified, bool SupportsPose);
    private volatile IdbCapabilities? _idbCapabilities;

    // On a cold, closed boot the simulator can leave accessibility and capture
    // attached to the dark inner screen indefinitely. Only cycle the hinge on a
    // boot we initiated, after confirming the mismatch and rechecking the sensor.
    private async Task CheckBootDisplayAsync(string serial, string udid, CancellationToken ct)
    {
        // bootstatus can finish minutes before the first idb connection is
        // available. Retry only observations, never a hinge command.
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ready.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            while (true)
            {
                try
                {
                    if (await ReadAngleAsync(udid, ready.Token).ConfigureAwait(false) != 0) return;
                    var cover = await GetCoverPixelsAsync(udid, ready.Token).ConfigureAwait(false);
                    var frame = await WaitForDisplayAsync(udid, cover, null, ready.Token).ConfigureAwait(false);
                    if (frame.Display != "inner" || await ReadAngleAsync(udid, ready.Token).ConfigureAwait(false) != 0) return;
                    break;
                }
                catch (AdbProtocolException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ready.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("Simulator booted but its display is not ready. Refresh the device before continuing.");
        }
        await ExecutePoseAsync(serial, new AndroidBatchStep { Angle = 180 }, ct).ConfigureAwait(false);
        await ExecutePoseAsync(serial, new AndroidBatchStep { Angle = 0 }, ct, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
    }

    private async Task<bool> SupportsPoseCommandsAsync(string idb, CancellationToken ct)
    {
        var modified = File.GetLastWriteTimeUtc(idb);
        var cached = _idbCapabilities;
        if (cached?.Path == idb && cached.Modified == modified) return cached.SupportsPose;
        try
        {
            var help = await RunProcessTextAsync(idb, ["--help"], IdbTimeout, ct).ConfigureAwait(false);
            var supported = help.Contains("hinge ", StringComparison.Ordinal) && help.Contains("rotation ", StringComparison.Ordinal);
            _idbCapabilities = new(idb, modified, supported);
            return supported;
        }
        catch when (!ct.IsCancellationRequested)
        {
            // A broken or upgrading idb must not hide other simulators from the Device tab.
            return false;
        }
    }

    internal async Task<IosSimulatorPose> ExecutePoseAsync(string serial, AndroidBatchStep step, CancellationToken ct, TimeSpan? settleTimeout = null)
    {
        if (!SupportsHinge(serial))
            throw new AdbProtocolException("pose requires a foldable iOS Simulator with idb hinge and rotation support. Check supportsHinge.");

        var angle = step.Angle;
        var orientation = step.Orientation?.Trim().ToUpperInvariant();
        if (step.Preset is not null)
        {
            if (angle is not null || orientation is not null)
                throw new ArgumentException("Use either a pose preset or angle and/or orientation.");

            // Upright hardware presents a wide inner screen. Turning it left puts the fold across it.
            (angle, orientation) = step.Preset.Trim().ToLowerInvariant() switch
            {
                "closed" => (0, "PORTRAIT"),
                "book" => (110, "PORTRAIT"),
                "laptop" => (110, "LANDSCAPE_LEFT"),
                "flat" => (180, "PORTRAIT"),
                _ => throw new ArgumentException("pose preset must be closed, book, laptop or flat.")
            };
        }

        // Validate the entire step before changing either axis.
        if (angle is double value && (!double.IsFinite(value) || value is < 0 or > 180))
            throw new ArgumentException("pose angle must be between 0 and 180 degrees.");
        if (orientation is not (null or "PORTRAIT" or "PORTRAIT_UPSIDE_DOWN" or "LANDSCAPE_LEFT" or "LANDSCAPE_RIGHT"))
            throw new ArgumentException("pose orientation must be PORTRAIT, PORTRAIT_UPSIDE_DOWN, LANDSCAPE_LEFT or LANDSCAPE_RIGHT.");

        var udid = ExtractUdid(serial);
        var coverPixels = await GetCoverPixelsAsync(udid, ct).ConfigureAwait(false);
        // Intermediate angles can leave either display active depending on
        // the previous posture. Presets must always open onto the inner screen.
        if (step.Preset is not null && angle is > 0 and < 180 &&
            (await ReadDisplayAsync(udid, coverPixels, ct).ConfigureAwait(false)).Display == "outer")
        {
            await RunIdbAsync(["hinge", "--udid", udid, "180"], ct).ConfigureAwait(false);
            await WaitForDisplayAsync(udid, coverPixels, "inner", ct).ConfigureAwait(false);
        }
        // Closing upside down can leave idb attached to a dark inner display.
        // In the near-closed range, let the upright rotation finish first, then
        // restore the caller's orientation after the display handoff. This guard
        // never determines which display is active.
        string? restore = null;
        if (angle is <= 30 && (await ReadDisplayAsync(udid, coverPixels, ct).ConfigureAwait(false)).Display == "inner")
        {
            var previous = await ReadOrientationAsync(udid, ct).ConfigureAwait(false);
            restore = orientation ?? previous;
            orientation = previous == "PORTRAIT" ? null : "PORTRAIT";
        }
        if (orientation is not null)
        {
            await RunIdbAsync(["rotation", "--udid", udid, orientation], ct).ConfigureAwait(false);
            if (restore is not null) await Task.Delay(1500, ct).ConfigureAwait(false);
        }
        if (angle is double degrees)
            await RunIdbAsync(["hinge", "--udid", udid, degrees.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);

        // The sensor moves asynchronously and the simulator can snap to a nearby angle.
        var changed = angle is not null || orientation is not null;
        if (changed) await Task.Delay(restore is not null ? 1200 : 350, ct).ConfigureAwait(false);
        var expected = angle == 0 ? "outer" : angle == 180 || step.Preset is not null ? "inner" : null;
        var active = changed
            ? await WaitForDisplayAsync(udid, coverPixels, expected, ct, settleTimeout).ConfigureAwait(false)
            : await ReadDisplayAsync(udid, coverPixels, ct).ConfigureAwait(false);
        if (restore is not null and not "PORTRAIT")
        {
            await RunIdbAsync(["rotation", "--udid", udid, restore], ct).ConfigureAwait(false);
            await Task.Delay(350, ct).ConfigureAwait(false);
            active = await WaitForDisplayAsync(udid, coverPixels, active.Display, ct).ConfigureAwait(false);
        }
        return new(await ReadAngleAsync(udid, ct).ConfigureAwait(false), await ReadOrientationAsync(udid, ct).ConfigureAwait(false),
            active.Display, active.Width, active.Height);
    }

    private async Task<double> ReadAngleAsync(string udid, CancellationToken ct)
    {
        using var hinge = JsonDocument.Parse(await RunIdbAsync(["hinge", "--udid", udid, "--json"], ct).ConfigureAwait(false));
        return hinge.RootElement.GetProperty("angle").GetDouble();
    }

    private async Task<string> ReadOrientationAsync(string udid, CancellationToken ct)
    {
        using var rotation = JsonDocument.Parse(await RunIdbAsync(["rotation", "--udid", udid, "--json"], ct).ConfigureAwait(false));
        return rotation.RootElement.GetProperty("orientation").GetString() ?? throw new AdbProtocolException("Simulator orientation unavailable.");
    }

    // idb describe returns the fixed cover screen size, even while the inner
    // screen is active. The screenshot metadata follows the live display.
    private async Task<long> GetCoverPixelsAsync(string udid, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await RunIdbAsync(["describe", "--udid", udid, "--json"], ct).ConfigureAwait(false));
        var screen = doc.RootElement.GetProperty("screen_dimensions");
        return screen.GetProperty("width").GetInt64() * screen.GetProperty("height").GetInt64();
    }

    private readonly record struct ActiveDisplay(string Display, int Width, int Height);

    private async Task<ActiveDisplay> ReadDisplayAsync(string udid, long coverPixels, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await RunIdbAsync(
            ["screenshot", "--udid", udid, "--json", "--format", "png", "--max-width", "96", "--max-height", "96", "/dev/null"],
            ct).ConfigureAwait(false));
        var width = doc.RootElement.GetProperty("source_width").GetInt32();
        var height = doc.RootElement.GetProperty("source_height").GetInt32();
        return new((long)width * height == coverPixels ? "outer" : "inner", width, height);
    }

    private async Task<ActiveDisplay> WaitForDisplayAsync(string udid, long coverPixels, string? expected, CancellationToken ct, TimeSpan? settleTimeout = null)
    {
        // A 0° reading can precede the display handoff by several seconds.
        // Do not let a subsequent tap use pixels from the previous screen.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(settleTimeout ?? TimeSpan.FromSeconds(15));
        ActiveDisplay? previous = null;
        try
        {
            while (true)
            {
                var frame = await ReadDisplayAsync(udid, coverPixels, timeout.Token).ConfigureAwait(false);
                if (frame == previous && (expected is null || expected == frame.Display)) return frame;
                previous = frame;
                await Task.Delay(220, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("Simulator display did not settle. Read pose and capture a fresh screenshot before continuing.");
        }
    }
}
