using System.Globalization;
using System.Text.RegularExpressions;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed partial class AndroidDeviceService
{
    // State IDs and the natural hinge axis differ between Pixel Fold and clamshell profiles.
    // Probe the running AVD. Neither the serial nor a foldable-looking model name is sufficient.
    private const string ProbeEmulator = """
        if [ "$(getprop ro.kernel.qemu)" = 1 ]; then
          getprop ro.boot.qemu.avd_name
          geometry=$(settings get global display_features)
          if [ -z "$geometry" ] || [ "$geometry" = null ]; then
            geometry=$(cmd overlay lookup android android:string/config_display_features 2>/dev/null)
          fi
          if [ -n "$geometry" ]; then
            echo "$geometry"
            cmd device_state print-states
            echo displays=$(dumpsys display | grep -cE 'DisplayDeviceInfo\{.*uniqueId=.local:')
            echo fixed=$(wm fixed-to-user-rotation)
            echo rotation=$(settings get system user_rotation)
          fi
        fi
        """;

    private sealed record AndroidFold(int Closed, int Half, int Flat, bool Vertical, bool Cover, string Name,
        string RotationMode, int Rotation);

    private readonly SemaphoreSlim _androidPoseGate = new(1, 1);
    private readonly Dictionary<(string Serial, string Name), (string Mode, int Rotation)> _initialRotations = [];

    private async Task DescribeAndroidDeviceAsync(AndroidDeviceInfo device, CancellationToken ct)
    {
        if (device.IsEmulator)
        {
            await DescribeEmulatorAsync(device, ct).ConfigureAwait(false);
        }

        if (_formFactors.TryGetValue(device.Serial, out var cached) &&
            string.Equals(cached.TransportId, device.TransportId, StringComparison.Ordinal))
        {
            device.IsWatch = cached.IsWatch;
            device.IsRound = cached.IsRound;
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var chars = await _adb.ShellAsync(device.Serial, "getprop ro.build.characteristics", timeout.Token).ConfigureAwait(false);
            var isWatch = AdbWireClient.IsWatchCharacteristics(chars);
            var isRound = false;
            if (isWatch)
            {
                var displayInfo = await _adb.ShellAsync(device.Serial, "wm size; dumpsys window displays", timeout.Token).ConfigureAwait(false);
                var (w, h) = AdbWireClient.TryParseWmSize(displayInfo);
                isRound = AdbWireClient.IsRoundDisplayOutput(displayInfo, w, h);
            }
            device.IsWatch = isWatch;
            device.IsRound = isRound;
            _formFactors[device.Serial] = (device.TransportId, isWatch, isRound);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is AdbProtocolException or IOException or OperationCanceledException)
        {
            // Keep default phone/tablet form factor if the device is busy or booting.
        }
    }

    private async Task DescribeEmulatorAsync(AndroidDeviceInfo device, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var (name, fold) = await ProbeFoldAsync(device.Serial, timeout.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(name)) device.Model = name;
            if (fold is null) return;
            device.SupportsHinge = true;
            device.HasCoverDisplay = fold.Cover;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is AdbProtocolException or IOException or OperationCanceledException)
        {
            // A booting or older emulator can still be used with the ordinary controls.
        }
    }

    private async Task<(string? Name, AndroidFold? Fold)> ProbeFoldAsync(string serial, CancellationToken ct)
    {
        if (!serial.StartsWith("emulator-", StringComparison.Ordinal)) return (null, null);
        var output = await _adb.ShellAsync(serial, ProbeEmulator, ct).ConfigureAwait(false);
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return (null, null);
        var name = lines[0];
        var feature = HingeBounds().Match(output);
        if (!feature.Success) return (name, null);
        var states = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match state in FoldStates().Matches(output))
        {
            states[state.Groups[2].Value] = Number(state, 1);
        }
        string? Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..];
        var mode = Value("fixed=");
        if (!states.TryGetValue("CLOSED", out var closed) ||
            !states.TryGetValue("HALF_OPENED", out var half) ||
            !states.TryGetValue("OPENED", out var flat) ||
            mode is not ("enabled" or "default" or "disabled" or "enabled_if_no_auto_rotation") ||
            !int.TryParse(Value("rotation="), CultureInfo.InvariantCulture, out var rotation) || rotation is < 0 or > 3 ||
            !int.TryParse(Value("displays="), CultureInfo.InvariantCulture, out var displays)) return (name, null);

        var vertical = Number(feature, 4) - Number(feature, 2) > Number(feature, 3) - Number(feature, 1);
        return (name, new AndroidFold(closed, half, flat, vertical, displays > 1, name, mode, rotation));
    }

    private static readonly string[] Orientations = ["PORTRAIT", "LANDSCAPE_LEFT", "PORTRAIT_UPSIDE_DOWN", "LANDSCAPE_RIGHT"];

    private async Task<SimulatorPose> ExecuteAndroidPoseAsync(string serial, AndroidBatchStep step, CancellationToken ct)
    {
        var preset = step.Preset?.Trim().ToLowerInvariant();
        var orientation = step.Orientation?.Trim().ToUpperInvariant();
        if (step.Angle is not null)
            throw new ArgumentException("Android emulators accept named posture presets, not sensor angles.");
        if (preset is not null && orientation is not null)
            throw new ArgumentException("Use a pose preset or an orientation in each Android step.");
        if (preset is not (null or "flat" or "book" or "laptop" or "closed" or "auto") ||
            (orientation is not null && !Orientations.Contains(orientation, StringComparer.Ordinal)))
            throw new ArgumentException("Unsupported Android posture or rotation.");

        await _androidPoseGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            var fold = (await ProbeFoldAsync(serial, token).ConfigureAwait(false)).Fold
                ?? throw new AdbProtocolException("pose requires a running foldable emulator. Check supportsHinge.");
            if (preset == "closed" && !fold.Cover)
                throw new ArgumentException("This emulator has no cover display.");
            var key = (serial, fold.Name);
            if (preset == "auto")
            {
                var initial = _initialRotations.GetValueOrDefault(key, ("default", fold.Rotation));
                var restore = string.Create(CultureInfo.InvariantCulture,
                    $"cmd device_state state reset; settings put system user_rotation {initial.Item2}; wm fixed-to-user-rotation {initial.Item1}");
                await _adb.ShellAsync(serial, restore, token).ConfigureAwait(false);
                _initialRotations.Remove(key);
            }
            else if (preset is not null || orientation is not null)
            {
                var requested = preset switch
                {
                    "book" or "laptop" => fold.Half,
                    "closed" => fold.Closed,
                    "flat" => fold.Flat,
                    _ => (int?)null
                };
                var rotation = preset switch
                {
                    "book" => fold.Vertical ? 0 : 1,
                    "laptop" => fold.Vertical ? 1 : 0,
                    "flat" or "closed" => 0,
                    _ => Array.IndexOf(Orientations, orientation)
                };
                _initialRotations.TryAdd(key, (fold.RotationMode, fold.Rotation));
                // SystemUI can immediately reverse 'wm user-rotation lock' on posture changes.
                // Fix this emulator's rotation until Auto restores the original settings.
                var change = requested.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"cmd device_state state {requested.Value}; ")
                    : "";
                var command = string.Create(CultureInfo.InvariantCulture,
                    $"{change}wm fixed-to-user-rotation enabled; settings put system user_rotation {rotation}");
                await _adb.ShellAsync(serial, command, token).ConfigureAwait(false);
            }

            var changed = preset is not null || orientation is not null;
            if (changed) await Task.Delay(preset == "closed" ? 850 : 350, token).ConfigureAwait(false);
            if (preset == "closed") await _adb.ShellAsync(serial, "input keyevent KEYCODE_WAKEUP", token).ConfigureAwait(false);
            SimulatorPose? previous = null;
            while (true)
            {
                var pose = await ReadAndroidPoseAsync(serial, fold, token).ConfigureAwait(false);
                if (pose is not null && (!changed || (pose == previous &&
                    (preset is null or "auto" || pose.Preset == preset) &&
                    (orientation is null || pose.Orientation == orientation)))) return pose;
                previous = pose;
                await Task.Delay(180, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("The emulator did not confirm the requested posture. Read pose again before tapping.");
        }
        finally
        {
            _androidPoseGate.Release();
        }
    }

    private async Task<SimulatorPose?> ReadAndroidPoseAsync(string serial, AndroidFold fold, CancellationToken ct)
    {
        const string command = """
            cmd device_state print-state
            dumpsys window displays | grep -E '^ *Display: mDisplayId=|^ *init=|^ *mRotation='
            """;
        var output = await _adb.ShellAsync(serial, command, ct).ConfigureAwait(false);
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !int.TryParse(lines[0], CultureInfo.InvariantCulture, out var state)) return null;
        var index = Array.FindIndex(lines, line => line.StartsWith("Display: mDisplayId=0 ", StringComparison.Ordinal));
        if (index < 0 || index + 2 >= lines.Length) return null;
        var dimensions = DisplaySize().Match(lines[index + 1]);
        var orientation = DisplayRotation().Match(lines[index + 2]);
        if (!dimensions.Success || !orientation.Success) return null;
        var rotation = Number(orientation, 1);
        var vertical = fold.Vertical == (rotation % 2 == 0);
        var preset = state == fold.Closed ? "closed" : state == fold.Flat ? "flat" :
            state == fold.Half ? (vertical ? "book" : "laptop") : null;
        if (preset is null) return null;
        // A state override changes the display and WindowManager folding feature, not the
        // physical hinge sensor. Report the OS posture and the actual oriented viewport.
        return new(null, Orientations[rotation], state == fold.Closed && fold.Cover ? "outer" : "inner",
            Number(dimensions, 1), Number(dimensions, 2), preset);
    }

    private static int Number(Match match, int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?:fold|hinge)-\[(\d{1,6}),(\d{1,6}),(\d{1,6}),(\d{1,6})\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex HingeBounds();

    [GeneratedRegex(@"identifier=(\d{1,6}),\s*name='(CLOSED|HALF_OPENED|OPENED)'", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex FoldStates();

    [GeneratedRegex(@"\bcur=(\d{1,6})x(\d{1,6})", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex DisplaySize();

    [GeneratedRegex(@"^mRotation=([0-3])\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex DisplayRotation();
}
