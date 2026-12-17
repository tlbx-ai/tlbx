using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>
/// macOS iOS Simulator (xcrun simctl + optional idb + native Simulator.app CGEvent fallback)
/// and physical iPhone (xcrun devicectl) provider that plugs into the unified TLBX Device viewer &amp; MCP surface.
/// Returns empty/unavailable on Windows and Linux without spawning any processes.
/// </summary>
public sealed partial class IosMacDeviceService
{
    public const string SimulatorPrefix = "ios-sim:";
    public const string PhysicalPrefix = "ios-dev:";

    // A cold idb invocation starts the companion before it can process the command.
    private static readonly TimeSpan IdbTimeout = TimeSpan.FromSeconds(20);

    public static bool IsIosSerial(string? serial) =>
        !string.IsNullOrWhiteSpace(serial) &&
        (serial.StartsWith(SimulatorPrefix, StringComparison.Ordinal) ||
         serial.StartsWith(PhysicalPrefix, StringComparison.Ordinal));

    public static bool IsSimulatorSerial(string serial) =>
        serial.StartsWith(SimulatorPrefix, StringComparison.Ordinal);

    public static string ExtractUdid(string serial) =>
        serial.StartsWith(SimulatorPrefix, StringComparison.Ordinal)
            ? serial[SimulatorPrefix.Length..]
            : serial.StartsWith(PhysicalPrefix, StringComparison.Ordinal)
                ? serial[PhysicalPrefix.Length..]
                : serial;

    public async Task<IReadOnlyList<AndroidDeviceInfo>> ListDevicesAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return [];
        }

        var devices = new List<AndroidDeviceInfo>();
        var physical = new List<AndroidDeviceInfo>();
        await Task.WhenAll(AppendSimulatorsAsync(devices, ct), AppendPhysicalDevicesAsync(physical, ct)).ConfigureAwait(false);
        devices.AddRange(physical);
        return devices;
    }

    private static async Task<bool> HasSimulatorAppAsync(CancellationToken ct)
    {
        // Resolve the selected toolchain, including renamed or beta Xcode installations.
        var developer = await RunProcessTextAsync("xcode-select", ["-p"], TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        return Directory.Exists(Path.Combine(developer.Trim(), "Applications", "Simulator.app"));
    }

    internal static List<AndroidDeviceInfo> ParseSimctlDevicesJson(string json)
    {
        var booted = new List<AndroidDeviceInfo>();
        var shutdown = new List<AndroidDeviceInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return booted;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("devices", out var byRuntime) || byRuntime.ValueKind != JsonValueKind.Object)
        {
            return booted;
        }

        using var runtimeEnum = byRuntime.EnumerateObject();
        foreach (var runtime in runtimeEnum)
        {
            if (runtime.Value.ValueKind != JsonValueKind.Array) continue;
            const string runtimePrefix = "com.apple.CoreSimulator.SimRuntime.iOS-";
            if (!runtime.Name.StartsWith(runtimePrefix, StringComparison.Ordinal)) continue;

            // Some runtimes include a hardware suffix, e.g. iOS-27-2-iPhone19-4.
            var version = string.Join(".", runtime.Name[runtimePrefix.Length..].Split('-')
                .TakeWhile(part => part.All(char.IsAsciiDigit)));

            using var itemEnum = runtime.Value.EnumerateArray();
            foreach (var item in itemEnum)
            {
                if (item.TryGetProperty("isAvailable", out var avail) && avail.ValueKind == JsonValueKind.False)
                {
                    continue;
                }

                var udid = item.TryGetProperty("udid", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(udid)) continue;

                var stateRaw = item.TryGetProperty("state", out var s) ? s.GetString() : null;
                var isBooted = string.Equals(stateRaw, "Booted", StringComparison.OrdinalIgnoreCase);
                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "iOS Simulator" : "iOS Simulator";
                var info = new AndroidDeviceInfo
                {
                    Serial = SimulatorPrefix + udid,
                    State = isBooted ? "device" : stateRaw?.ToLowerInvariant() ?? "unknown",
                    Model = $"{name} · iOS {version}",
                    Device = name,
                    Product = runtime.Name,
                    Platform = "ios",
                    IsEmulator = true,
                    SupportsHinge = item.TryGetProperty("deviceTypeIdentifier", out var type) && type.ValueKind == JsonValueKind.String &&
                        type.ValueEquals("com.apple.CoreSimulator.SimDeviceType.iPhone-Duo"),
                    SupportsTouchControl = true
                };

                if (isBooted)
                {
                    booted.Add(info);
                }
                else
                {
                    shutdown.Add(info);
                }
            }
        }

        booted.AddRange(shutdown);
        return booted;
    }

    private async Task AppendSimulatorsAsync(List<AndroidDeviceInfo> target, CancellationToken ct)
    {
        try
        {
            var json = await RunProcessTextAsync("xcrun", ["simctl", "list", "devices", "available", "-j"], TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            var simulators = ParseSimctlDevicesJson(json);
            var idb = FindIdb();
            var supportsInput = idb is not null || await HasSimulatorAppAsync(ct).ConfigureAwait(false);
            var canFold = idb is not null && simulators.Exists(s => s.SupportsHinge) &&
                await SupportsPoseCommandsAsync(idb, ct).ConfigureAwait(false);
            foreach (var simulator in simulators)
            {
                simulator.SupportsTouchControl = supportsInput;
                simulator.SupportsHinge &= canFold;
                target.Add(simulator);
            }
            _hingeSimulators = simulators.Where(s => s.SupportsHinge).Select(s => s.Serial).ToHashSet(StringComparer.Ordinal);
        }
        catch when (!ct.IsCancellationRequested)
        {
            // Xcode / simctl not installed or unavailable
        }
    }

    private static async Task AppendPhysicalDevicesAsync(List<AndroidDeviceInfo> target, CancellationToken ct)
    {
        var tempJson = Path.Combine(Path.GetTempPath(), $"tlbx-devicectl-{Guid.NewGuid():N}.json");
        try
        {
            await RunProcessTextAsync("xcrun", ["devicectl", "list", "devices", "--json-output", tempJson], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            if (!File.Exists(tempJson)) return;
            var json = await File.ReadAllTextAsync(tempJson, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("devices", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return;

            using var listEnum = list.EnumerateArray();
            foreach (var item in listEnum)
            {
                // Recent devicectl versions also report booted simulators as paired devices.
                if (!item.TryGetProperty("hardwareProperties", out var hp) ||
                    !hp.TryGetProperty("deviceType", out var type) || type.GetString() != "iPhone" ||
                    (hp.TryGetProperty("reality", out var reality) && reality.GetString() == "simulated") ||
                    !item.TryGetProperty("connectionProperties", out var cp) ||
                    !cp.TryGetProperty("pairingState", out var pairing) || pairing.GetString() != "paired" ||
                    (cp.TryGetProperty("transportType", out var transport) && transport.GetString() == "sameMachine"))
                    continue;

                var connected = cp.TryGetProperty("tunnelState", out var tunnel) && tunnel.GetString() == "connected";
                var udid = hp.TryGetProperty("udid", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(udid)) continue;

                var name = item.TryGetProperty("deviceProperties", out var dp) &&
                           dp.TryGetProperty("name", out var n)
                    ? n.GetString()
                    : "iPhone";
                target.Add(new AndroidDeviceInfo
                {
                    Serial = PhysicalPrefix + udid,
                    State = connected ? "device" : "offline",
                    Model = name ?? "iPhone",
                    Device = name,
                    Platform = "ios",
                    IsEmulator = false,
                    SupportsTouchControl = false
                });
            }
        }
        catch when (!ct.IsCancellationRequested)
        {
            // devicectl not available
        }
        finally
        {
            try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { /* ignore */ }
        }
    }

    public async Task BootSimulatorAsync(string serial, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS Simulator boot is only supported when tlbx-server runs on macOS.");
        }
        if (!IsSimulatorSerial(serial))
        {
            throw new AdbProtocolException("boot is only supported for iOS Simulators (ios-sim:<udid>).");
        }

        var udid = ExtractUdid(serial);
        var started = false;
        try
        {
            await RunProcessTextAsync("xcrun", ["simctl", "boot", udid], TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            started = true;
        }
        catch (AdbProtocolException ex) when (ex.Message.Contains("current state: Booted", StringComparison.OrdinalIgnoreCase))
        {
            // Already booted
        }

        if (FindIdb() is null && await HasSimulatorAppAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await RunProcessTextAsync("open", ["-a", "Simulator", "--args", "-CurrentDeviceUDID", udid], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
            catch when (!ct.IsCancellationRequested)
            {
                // Screen capture also works headlessly.
            }
        }

        await RunProcessTextAsync("xcrun", ["simctl", "bootstatus", udid, "-b"], TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (started && SupportsHinge(serial))
            await CheckBootDisplayAsync(serial, udid, ct).ConfigureAwait(false);
    }

    public async Task ShutdownSimulatorAsync(string serial, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS Simulator shutdown is only supported when tlbx-server runs on macOS.");
        }
        if (!IsSimulatorSerial(serial))
        {
            throw new AdbProtocolException("shutdown is only supported for iOS Simulators (ios-sim:<udid>).");
        }

        var udid = ExtractUdid(serial);
        await RunProcessTextAsync("xcrun", ["simctl", "shutdown", udid], TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
    }

    public async Task<(byte[] Bytes, string ContentType)> CaptureScreenshotBytesAsync(string serial, bool preferJpeg, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS device capture is only supported when tlbx-server runs on macOS.");
        }

        var udid = ExtractUdid(serial);
        var simulator = IsSimulatorSerial(serial);
        // A live stream may reconnect before the Device tab requests its first list.
        // Discover the display type once before choosing a screenshot provider.
        if (simulator && _hingeSimulators is null)
            await AppendSimulatorsAsync([], ct).ConfigureAwait(false);
        var jpeg = simulator && preferJpeg;
        var format = jpeg ? "jpeg" : "png";
        // Xcode 27 may treat "-" as a literal filename, even with redirected stdout.
        var path = Path.Combine(Path.GetTempPath(), $"tlbx-ios-{Guid.NewGuid():N}.{format}");
        try
        {
            if (simulator && SupportsHinge(serial))
            {
                // simctl cannot disambiguate the two powered displays, even with --display=internal.
                // idb captures the current UI in the same orientation as its gesture coordinates.
                await RunIdbAsync(["screenshot", "--udid", udid, "--format", format, path], ct).ConfigureAwait(false);
            }
            else if (simulator)
            {
                await RunProcessTextAsync("xcrun", ["simctl", "io", udid, "screenshot", $"--type={format}", path],
                    TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            else
            {
                await CapturePhoneAsync(udid, path, ct).ConfigureAwait(false);
            }

            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (bytes.Length < 64 || (jpeg ? bytes[0] != 0xff || bytes[1] != 0xd8 : bytes[0] != 0x89 || !bytes.AsSpan(1).StartsWith("PNG"u8)))
            {
                throw new AdbProtocolException("Invalid iOS screenshot. Check device connection and Developer Mode.");
            }
            return (bytes, jpeg ? "image/jpeg" : "image/png");
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { /* Best effort during cancellation. */ }
        }
    }

    private static async Task CapturePhoneAsync(string udid, string path, CancellationToken ct)
    {
        try
        {
            await RunProcessTextAsync("xcrun", ["devicectl", "device", "capture", "screenshot", "--device", udid,
                "--destination", path], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (AdbProtocolException ex) when (ex.Message.Contains("Unknown subcommand", StringComparison.OrdinalIgnoreCase) ||
                                             ex.Message.Contains("Unexpected argument", StringComparison.OrdinalIgnoreCase))
        {
            // Older Xcode versions require a third-party capture tool.
            try
            {
                await RunProcessTextAsync("pymobiledevice3", ["developer", "dvt", "screenshot", path, "--udid", udid],
                    TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is AdbProtocolException or System.ComponentModel.Win32Exception)
            {
                await RunProcessTextAsync("idevicescreenshot", ["-u", udid, path], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<List<AndroidUiNode>> DumpUiTreeAsync(string serial, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS UI tree inspection is only supported when tlbx-server runs on macOS.");
        }
        if (!IsSimulatorSerial(serial))
        {
            throw new AdbProtocolException("UI tree inspection is currently only supported on iOS Simulators.");
        }

        var udid = ExtractUdid(serial);
        if (FindIdb() is not null)
        {
            try
            {
                string[] format = SupportsHinge(serial) ? ["--format", "complete"] : [];
                var json = await RunIdbAsync(["ui", "describe-all", "--udid", udid, "--json", .. format], ct).ConfigureAwait(false);
                var density = format.Length == 0 ? await GetIdbDensityAsync(udid, ct).ConfigureAwait(false) : 1;
                return ParseIdbUiTreeJson(json, density);
            }
            catch
            {
                // Fall through to native Simulator.app Accessibility tree
            }
        }

        const string jxa = """
            const se = Application('System Events');
            const sim = se.processes.byName('Simulator');
            if (!sim.exists() || sim.windows.length === 0) { '[]'; } else {
              const win = sim.windows[0];
              const items = win.entireContents();
              const out = [];
              for (let i = 0; i < items.length && out.length < 100; i++) {
                try {
                  const el = items[i];
                  const role = String(el.role() || '');
                  const title = String(el.title() || el.description() || el.value() || '').trim();
                  if (!title) continue;
                  const pos = el.position();
                  const sz = el.size();
                  if (!pos || !sz || sz[0] < 4 || sz[1] < 4) continue;
                  out.push({
                    index: out.length,
                    text: title.slice(0, 140),
                    className: role,
                    clickable: /Button|Link|Cell|CheckBox|TextField|Tab/i.test(role),
                    enabled: true,
                    focused: false,
                    left: Math.round(pos[0]),
                    top: Math.round(pos[1]),
                    right: Math.round(pos[0] + sz[0]),
                    bottom: Math.round(pos[1] + sz[1]),
                    centerX: Math.round(pos[0] + sz[0] / 2),
                    centerY: Math.round(pos[1] + sz[1] / 2)
                  });
                } catch (e) {}
              }
              JSON.stringify(out);
            }
            """;
        var rawJson = await RunProcessTextAsync("osascript", ["-l", "JavaScript", "-e", jxa], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(rawJson.Trim(), AppJsonContext.Default.ListAndroidUiNode) ?? [];
    }

    private static IEnumerable<JsonElement> EnumerateIdbElements(JsonElement elements)
    {
        using var entries = elements.EnumerateArray();
        foreach (var element in entries)
        {
            yield return element;
            if (element.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                foreach (var child in EnumerateIdbElements(children)) yield return child;
        }
    }

    internal static List<AndroidUiNode> ParseIdbUiTreeJson(string json, double density = 1)
    {
        var nodes = new List<AndroidUiNode>();
        if (string.IsNullOrWhiteSpace(json)) return nodes;

        using var doc = JsonDocument.Parse(json);
        var elements = doc.RootElement;
        var rotation = 0;
        var width = 0;
        var height = 0;
        var complete = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("elements", out elements);
        if (elements.ValueKind != JsonValueKind.Array) return nodes;
        if (complete)
        {
            var screen = doc.RootElement.GetProperty("screen");
            var display = screen.GetProperty("display");
            density = display.GetProperty("scale").GetDouble();
            // Only SpringBoard reports its icons and context menus in the display's
            // unrotated coordinate space. Apps already return oriented frames.
            if (EnumerateIdbElements(elements).Any(element =>
            {
                if (!element.TryGetProperty("traits", out var traits) || traits.ValueKind != JsonValueKind.Array) return false;
                using var values = traits.EnumerateArray();
                return values.Any(trait => trait.ValueEquals("LaunchIcon"));
            }))
            {
                rotation = display.GetProperty("rotation").GetInt32();
                width = (int)Math.Round(screen.GetProperty("width").GetDouble() * density);
                height = (int)Math.Round(screen.GetProperty("height").GetDouble() * density);
            }
        }

        var idx = 0;
        foreach (var el in EnumerateIdbElements(elements))
        {
            if (!el.TryGetProperty("frame", out var frame) || frame.ValueKind != JsonValueKind.Object) continue;
            var x = frame.TryGetProperty("x", out var fx) ? (int)Math.Round(fx.GetDouble() * density) : 0;
            var y = frame.TryGetProperty("y", out var fy) ? (int)Math.Round(fy.GetDouble() * density) : 0;
            var w = frame.TryGetProperty("width", out var fw) ? (int)Math.Round(fw.GetDouble() * density) : 0;
            var h = frame.TryGetProperty("height", out var fh) ? (int)Math.Round(fh.GetDouble() * density) : 0;
            if (w <= 0 || h <= 0) continue;

            (x, y, w, h) = rotation switch
            {
                90 => (width - y - h, x, h, w),
                180 => (width - x - w, height - y - h, w, h),
                270 or -90 => (y, height - x - w, h, w),
                _ => (x, y, w, h)
            };
            var label = el.TryGetProperty(complete ? "label" : "AXLabel", out var lbl) ? lbl.GetString() : null;
            var title = el.TryGetProperty("title", out var ttl) ? ttl.GetString() : null;
            var val = el.TryGetProperty(complete ? "value" : "AXValue", out var av) && av.ValueKind == JsonValueKind.String ? av.GetString() : null;
            var type = el.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            var text = !string.IsNullOrWhiteSpace(label) ? label : (!string.IsNullOrWhiteSpace(title) ? title : val);
            if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(type)) continue;

            nodes.Add(new AndroidUiNode
            {
                Index = idx++,
                Text = text,
                ClassName = type,
                Clickable = type is "Button" or "Link" or "Cell" or "CheckBox" or "TextField" or "Tab",
                Enabled = !el.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False,
                Focused = false,
                Left = x,
                Top = y,
                Right = x + w,
                Bottom = y + h,
                CenterX = x + (w / 2),
                CenterY = y + (h / 2)
            });
        }
        return nodes;
    }

    public async Task<byte[]> RecordScreenBytesAsync(string serial, int durationSeconds, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS Simulator screen recording is only supported when tlbx-server runs on macOS.");
        }
        if (!IsSimulatorSerial(serial))
        {
            throw new AdbProtocolException("Screen recording is currently only supported on iOS Simulators.");
        }

        var udid = ExtractUdid(serial);
        var duration = Math.Clamp(durationSeconds, 1, 30);
        var tempMp4 = Path.Combine(Path.GetTempPath(), $"tlbx-ios-rec-{Guid.NewGuid():N}.mp4");
        try
        {
            // Both displays remain powered. Select the live surface before starting
            // simctl so the recording includes its native resolution and rotation.
            string[] displayArgs = [];
            if (SupportsHinge(serial))
            {
                var coverPixels = await GetCoverPixelsAsync(udid, ct).ConfigureAwait(false);
                var screen = await ReadDisplayAsync(udid, coverPixels, ct).ConfigureAwait(false);
                displayArgs = [screen.Display == "inner" ? "--display=primary-1" : "--display=primary"];
            }
            var psi = CreateProcessInfo("xcrun", ["simctl", "io", udid, "recordVideo", .. displayArgs, "--codec=h264", "--force", tempMp4]);

            using var proc = Process.Start(psi) ?? throw new AdbProtocolException("Failed to start iOS Simulator recording.");
            try
            {
                // simctl accepts SIGINT only after the first frame. Even if the caller
                // disconnects during startup, wait for that handshake before stopping it.
                await WaitForRecordingAsync(proc).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(duration), ct).ConfigureAwait(false);
            }
            finally
            {
                // simctl flushes the MP4 on SIGINT.
                try
                {
                    if (!proc.HasExited)
                        await RunProcessTextAsync("kill", ["-INT", proc.Id.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try { await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
                catch { try { proc.Kill(entireProcessTree: true); } catch { } }
            }

            if (!File.Exists(tempMp4))
            {
                throw new AdbProtocolException("iOS Simulator recordVideo did not produce an MP4 file.");
            }
            var bytes = await File.ReadAllBytesAsync(tempMp4, ct).ConfigureAwait(false);
            if (bytes.Length < 64)
            {
                throw new AdbProtocolException("iOS Simulator recordVideo produced an empty MP4 file.");
            }
            return bytes;
        }
        finally
        {
            try { if (File.Exists(tempMp4)) File.Delete(tempMp4); } catch { }
        }
    }

    private static async Task WaitForRecordingAsync(Process recorder)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? failure = null;
        try
        {
            while (await recorder.StandardError.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Contains("Recording started", StringComparison.OrdinalIgnoreCase)) return;
                if (!string.IsNullOrWhiteSpace(line)) failure ??= line;
            }
        }
        catch (OperationCanceledException)
        {
            throw new AdbProtocolException("Timed out waiting for the first iOS Simulator video frame.");
        }
        throw new AdbProtocolException(failure ?? "iOS Simulator recording stopped before the first frame.");
    }

    public async Task<string> ReadSimulatorLogsAsync(string serial, string? packageName, string? tag, int maxLines, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS Simulator logs are only supported when tlbx-server runs on macOS.");
        }
        if (!IsSimulatorSerial(serial))
        {
            throw new AdbProtocolException("Simulator log reading is currently only supported on iOS Simulators.");
        }

        var udid = ExtractUdid(serial);
        var args = new List<string> { "simctl", "spawn", udid, "log", "show", "--last", "2m", "--style", "compact" };
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            var safePkg = packageName.Trim().Replace("\"", string.Empty, StringComparison.Ordinal);
            args.Add("--predicate");
            args.Add($"processImagePath CONTAINS[c] \"{safePkg}\" OR subsystem CONTAINS[c] \"{safePkg}\"");
        }
        else if (!string.IsNullOrWhiteSpace(tag))
        {
            var safeTag = tag.Trim().Replace("\"", string.Empty, StringComparison.Ordinal);
            args.Add("--predicate");
            args.Add($"category CONTAINS[c] \"{safeTag}\" OR eventMessage CONTAINS[c] \"{safeTag}\"");
        }

        var output = await RunProcessTextAsync("xcrun", [.. args], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var lines = output.Split('\n');
        if (lines.Length > maxLines)
        {
            return string.Join('\n', lines[^maxLines..]);
        }
        return output;
    }

    public async Task ExecuteStepAsync(string serial, AndroidBatchStep step, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS device control is only supported when tlbx-server runs on macOS.");
        }

        var udid = ExtractUdid(serial);
        var isSim = IsSimulatorSerial(serial);
        var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();

        switch (action)
        {
            case "wait":
                var ms = Math.Clamp(step.DurationMs ?? step.DelayMs ?? 500, 10, 15_000);
                await Task.Delay(ms, ct).ConfigureAwait(false);
                step.DelayMs = null;
                return;

            case "boot":
                await BootSimulatorAsync(serial, ct).ConfigureAwait(false);
                return;

            case "shutdown":
                await ShutdownSimulatorAsync(serial, ct).ConfigureAwait(false);
                return;

            case "portrait":
            case "landscape":
                if (!isSim) throw new AdbProtocolException("Rotation requires an iOS Simulator.");
                await RunIdbAsync(["ui", "rotate", "--udid", udid, action == "portrait" ? "PORTRAIT" : "LANDSCAPE_LEFT"], ct).ConfigureAwait(false);
                return;

            case "open_url":
                if (string.IsNullOrWhiteSpace(step.Url)) throw new ArgumentException("open_url requires url.");
                if (!isSim) throw new AdbProtocolException("open_url is currently supported on iOS Simulators.");
                await RunProcessTextAsync("xcrun", ["simctl", "openurl", udid, step.Url.Trim()], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                return;

            case "launch":
                if (string.IsNullOrWhiteSpace(step.Package)) throw new ArgumentException("launch requires package (bundleId).");
                if (isSim)
                {
                    await RunProcessTextAsync("xcrun", ["simctl", "launch", udid, step.Package.Trim()], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
                else
                {
                    await RunProcessTextAsync("xcrun", ["devicectl", "device", "process", "launch", "--device", udid, step.Package.Trim()], TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                }
                return;

            case "force_stop":
                if (string.IsNullOrWhiteSpace(step.Package)) throw new ArgumentException("force_stop requires package (bundleId).");
                if (!isSim) throw new AdbProtocolException("force_stop is only supported on iOS Simulators.");
                await RunProcessTextAsync("xcrun", ["simctl", "terminate", udid, step.Package.Trim()], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                return;
        }

        if (!isSim)
        {
            throw new AdbProtocolException("Apple iOS security does not allow raw touch/key injection on physical iPhones without an XCTest runner. Live viewing, screenshots, and app launch are supported.");
        }

        if (FindIdb() is not null)
        {
            await ExecuteIdbStepAsync(udid, action, step, ct).ConfigureAwait(false);
            return;
        }

        if (!await HasSimulatorAppAsync(ct).ConfigureAwait(false))
        {
            throw new AdbProtocolException("Simulator input requires idb on this version of Xcode.");
        }

        await ExecuteNativeSimulatorStepAsync(udid, serial, action, step, ct).ConfigureAwait(false);
    }

    // The Device API uses screenshot pixels. idb consumes and reports logical points.
    private async Task<double> GetIdbDensityAsync(string udid, CancellationToken ct)
    {
        var json = await RunIdbAsync(["describe", "--udid", udid, "--json"], ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("screen_dimensions", out var screen) &&
            screen.ValueKind == JsonValueKind.Object &&
            screen.TryGetProperty("density", out var scale) && scale.TryGetDouble(out var density) &&
            double.IsFinite(density) && density > 0)
        {
            return density;
        }
        throw new AdbProtocolException("idb did not report the simulator display density.");
    }

    private static async Task CopySimulatorTextAsync(string udid, string text, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("xcrun")
        {
            ArgumentList = { "simctl", "pbcopy", udid },
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new AdbProtocolException("Failed to start xcrun simctl pbcopy.");
        await proc.StandardInput.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0) throw new AdbProtocolException("Failed to copy text to the simulator.");
    }

    private async Task TypeIdbTextAsync(string udid, string text, CancellationToken ct)
    {
        // idb translates text using a US HID map. Compose German characters on
        // the simulator itself, including on Xcode versions with broken pbcopy.
        text = text.ReplaceLineEndings("\n");
        if (text.Any(c => c != '\n' && (c < ' ' || c > '~') && !"äöüÄÖÜß".Contains(c, StringComparison.Ordinal)))
        {
            await CopySimulatorTextAsync(udid, text, ct).ConfigureAwait(false);
            await RunIdbAsync(["ui", "key", "--udid", udid, "--command", "25"], ct).ConfigureAwait(false);
            return;
        }

        var plain = new StringBuilder();
        async Task FlushAsync()
        {
            if (plain.Length == 0) return;
            await RunIdbAsync(["ui", "text", "--udid", udid, "--", plain.ToString()], ct).ConfigureAwait(false);
            plain.Clear();
        }

        foreach (var c in text)
        {
            if (c <= '~')
            {
                plain.Append(c);
                continue;
            }
            await FlushAsync().ConfigureAwait(false);
            // Option-S produces sharp s. Option-U followed by a vowel adds a diaeresis.
            await RunIdbAsync(["ui", "key", "--udid", udid, "--option", c == 'ß' ? "22" : "24"], ct).ConfigureAwait(false);
            if (c != 'ß') plain.Append("aouAOU"["äöüÄÖÜ".IndexOf(c, StringComparison.Ordinal)]);
        }
        await FlushAsync().ConfigureAwait(false);
    }

    private async Task ExecuteIdbStepAsync(string udid, string action, AndroidBatchStep step, CancellationToken ct)
    {
        var density = action is "tap" or "swipe" ? await GetIdbDensityAsync(udid, ct).ConfigureAwait(false) : 1;
        string Point(int pixel) => Math.Floor(pixel / density).ToString(CultureInfo.InvariantCulture);

        switch (action)
        {
            case "tap":
                if (step.X is null || step.Y is null) throw new ArgumentException("tap requires x and y.");
                string[] duration = step.DurationMs is > 0
                    ? ["--duration", (Math.Min(step.DurationMs.Value, 5000) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)]
                    : [];
                await RunIdbAsync(["ui", "tap", "--udid", udid, .. duration, Point(step.X.Value), Point(step.Y.Value)], ct).ConfigureAwait(false);
                break;

            case "swipe":
                if (step.X1 is null || step.Y1 is null || step.X2 is null || step.Y2 is null)
                    throw new ArgumentException("swipe requires x1, y1, x2, and y2.");
                var durSec = (Math.Clamp(step.DurationMs ?? 300, 50, 5000) / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);
                await RunIdbAsync([
                    "ui", "swipe", "--udid", udid,
                    Point(step.X1.Value),
                    Point(step.Y1.Value),
                    Point(step.X2.Value),
                    Point(step.Y2.Value),
                    "--duration", durSec
                ], ct).ConfigureAwait(false);
                break;

            case "text":
                if (string.IsNullOrEmpty(step.Text)) throw new ArgumentException("text requires non-empty text.");
                await TypeIdbTextAsync(udid, step.Text, ct).ConfigureAwait(false);
                break;

            case "key":
            {
                var k = (step.Key ?? string.Empty).Trim().ToUpperInvariant();
                if (k is "HOME")
                    await RunIdbAsync(["ui", "button", "--udid", udid, "HOME"], ct).ConfigureAwait(false);
                else if (k is "POWER" or "LOCK")
                    await RunIdbAsync(["ui", "button", "--udid", udid, "LOCK"], ct).ConfigureAwait(false);
                else
                {
                    var code = k switch
                    {
                        "ENTER" or "RETURN" => "40",
                        "ESC" or "ESCAPE" => "41",
                        "DEL" or "BACKSPACE" => "42",
                        "TAB" => "43",
                        "SPACE" => "44",
                        "FORWARD_DEL" => "76",
                        "RIGHT" => "79",
                        "LEFT" => "80",
                        "DOWN" => "81",
                        "UP" => "82",
                        _ => throw new ArgumentException($"Unsupported iOS Simulator key '{step.Key}'.")
                    };
                    await RunIdbAsync(["ui", "key", "--udid", udid, code], ct).ConfigureAwait(false);
                }
                break;
            }

            default:
                throw new ArgumentException($"Unsupported iOS action '{step.Action}'.");
        }
    }

    private async Task ExecuteNativeSimulatorStepAsync(string udid, string serial, string action, AndroidBatchStep step, CancellationToken ct)
    {
        switch (action)
        {
            case "text":
            {
                if (string.IsNullOrEmpty(step.Text)) throw new ArgumentException("text requires non-empty text.");
                // Copy directly into the Simulator pasteboard via simctl pbcopy, then send Cmd+V
                await CopySimulatorTextAsync(udid, step.Text, ct).ConfigureAwait(false);
                const string pasteJxa = """
                    const se = Application('System Events');
                    const sim = Application('Simulator');
                    sim.activate();
                    delay(0.08);
                    se.keystroke('v', { using: ['command down'] });
                    """;
                await RunProcessTextAsync("osascript", ["-l", "JavaScript", "-e", pasteJxa], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return;
            }

            case "key":
            {
                var k = (step.Key ?? string.Empty).Trim().ToUpperInvariant();
                var keyJxa = k switch
                {
                    "HOME" => "se.keystroke('h', { using: ['command down', 'shift down'] });",
                    "POWER" or "LOCK" => "se.keystroke('l', { using: ['command down'] });",
                    "ENTER" or "RETURN" => "se.keyCode(36);",
                    "DEL" or "BACKSPACE" => "se.keyCode(51);",
                    "ESC" or "ESCAPE" => "se.keyCode(53);",
                    "TAB" => "se.keyCode(48);",
                    "SPACE" => "se.keyCode(49);",
                    "FORWARD_DEL" => "se.keyCode(117);",
                    "RIGHT" => "se.keyCode(124);",
                    "LEFT" => "se.keyCode(123);",
                    "DOWN" => "se.keyCode(125);",
                    "UP" => "se.keyCode(126);",
                    "SHAKE" => "se.keystroke('z', { using: ['control down', 'command down'] });",
                    _ => throw new ArgumentException($"Unsupported iOS Simulator key '{step.Key}'.")
                };
                var script = $"Application('Simulator').activate(); delay(0.06); const se = Application('System Events'); {keyJxa}";
                await RunProcessTextAsync("osascript", ["-l", "JavaScript", "-e", script], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return;
            }

            case "tap":
            case "swipe":
            {
                // Map device screenshot pixel coordinates to Simulator.app window coordinates
                var (shotBytes, _) = await CaptureScreenshotBytesAsync(serial, preferJpeg: false, ct).ConfigureAwait(false);
                var (devW, devH) = ReadPngDimensions(shotBytes);
                if (devW <= 0 || devH <= 0)
                {
                    devW = 1179;
                    devH = 2556;
                }

                if (action == "tap")
                {
                    if (step.X is null || step.Y is null) throw new ArgumentException("tap requires x and y.");
                    var rx = Math.Clamp((double)step.X.Value / devW, 0.0, 1.0).ToString("0.####", CultureInfo.InvariantCulture);
                    var ry = Math.Clamp((double)step.Y.Value / devH, 0.0, 1.0).ToString("0.####", CultureInfo.InvariantCulture);
                    var jxa = $$"""
                        ObjC.import('CoreGraphics');
                        Application('Simulator').activate();
                        delay(0.06);
                        const se = Application('System Events');
                        const win = se.processes.byName('Simulator').windows[0];
                        const pos = win.position();
                        const sz = win.size();
                        const titleBar = 28;
                        const px = pos[0] + sz[0] * {{rx}};
                        const py = pos[1] + titleBar + (sz[1] - titleBar) * {{ry}};
                        const pt = $.CGPointMake(px, py);
                        $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventMouseMoved, pt, $.kCGMouseButtonLeft));
                        delay(0.015);
                        $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventLeftMouseDown, pt, $.kCGMouseButtonLeft));
                        delay(0.03);
                        $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventLeftMouseUp, pt, $.kCGMouseButtonLeft));
                        """;
                    await RunProcessTextAsync("osascript", ["-l", "JavaScript", "-e", jxa], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                    return;
                }

                if (step.X1 is null || step.Y1 is null || step.X2 is null || step.Y2 is null)
                    throw new ArgumentException("swipe requires x1, y1, x2, and y2.");
                var rx1 = Math.Clamp((double)step.X1.Value / devW, 0.0, 1.0).ToString("0.####", CultureInfo.InvariantCulture);
                var ry1 = Math.Clamp((double)step.Y1.Value / devH, 0.0, 1.0).ToString("0.####", CultureInfo.InvariantCulture);
                var rx2 = Math.Clamp((double)step.X2.Value / devW, 0.0, 1.0).ToString("0.####", CultureInfo.InvariantCulture);
                var ry2 = Math.Clamp((double)step.Y2.Value / devH, 0.0, 1.0).ToString("0.####", CultureInfo.InvariantCulture);
                var durSec = (Math.Clamp(step.DurationMs ?? 300, 50, 5000) / 1000.0 / 10.0).ToString("0.###", CultureInfo.InvariantCulture);
                var swipeJxa = $$"""
                    ObjC.import('CoreGraphics');
                    Application('Simulator').activate();
                    delay(0.06);
                    const se = Application('System Events');
                    const win = se.processes.byName('Simulator').windows[0];
                    const pos = win.position();
                    const sz = win.size();
                    const titleBar = 28;
                    const x1 = pos[0] + sz[0] * {{rx1}}, y1 = pos[1] + titleBar + (sz[1] - titleBar) * {{ry1}};
                    const x2 = pos[0] + sz[0] * {{rx2}}, y2 = pos[1] + titleBar + (sz[1] - titleBar) * {{ry2}};
                    const p0 = $.CGPointMake(x1, y1);
                    $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventMouseMoved, p0, $.kCGMouseButtonLeft));
                    delay(0.02);
                    $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventLeftMouseDown, p0, $.kCGMouseButtonLeft));
                    for (let i = 1; i <= 10; i++) {
                      const t = i / 10;
                      $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventLeftMouseDragged, $.CGPointMake(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t), $.kCGMouseButtonLeft));
                      delay({{durSec}});
                    }
                    $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventLeftMouseUp, $.CGPointMake(x2, y2), $.kCGMouseButtonLeft));
                    """;
                await RunProcessTextAsync("osascript", ["-l", "JavaScript", "-e", swipeJxa], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                return;
            }

            default:
                throw new ArgumentException($"Unsupported iOS action '{step.Action}'.");
        }
    }

    private static (int Width, int Height) ReadPngDimensions(byte[] png)
    {
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
        {
            return (0, 0);
        }
        var w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return (w, h);
    }

    // A simulator can already be visible when idb is installed. Recheck on
    // refresh and dispatch, including Homebrew paths missing from launchd.
    private static string? FindIdb()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator).Concat(["/opt/homebrew/bin", "/usr/local/bin"]))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            var candidate = Path.Combine(dir, "idb");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string RequireIdb() => FindIdb() ?? throw new AdbProtocolException("Simulator control requires idb on the Mac.");

    private static async Task<string> RunProcessTextAsync(string fileName, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var bytes = await RunProcessBytesAsync(fileName, args, timeout, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static ProcessStartInfo CreateProcessInfo(string fileName, string[] args)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (Path.GetFileName(fileName) == "idb")
        {
            // The CLI also launches idb_companion by name.
            psi.Environment["PATH"] = Path.GetDirectoryName(fileName) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return psi;
    }

    private static async Task<byte[]> RunProcessBytesAsync(string fileName, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = CreateProcessInfo(fileName, args);
        using var proc = Process.Start(psi) ?? throw new AdbProtocolException($"Failed to start '{fileName}'.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        using var stdout = new MemoryStream();
        var stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(stdout, linked.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            if (!ct.IsCancellationRequested)
            {
                throw new AdbProtocolException($"Timed out waiting for {fileName}.");
            }
            throw;
        }

        if (proc.ExitCode != 0)
        {
            var err = stderrTask.Result.Trim();
            throw new AdbProtocolException(string.IsNullOrWhiteSpace(err) ? string.Create(CultureInfo.InvariantCulture, $"'{fileName}' exited with code {proc.ExitCode}.") : err);
        }

        return stdout.ToArray();
    }
}
