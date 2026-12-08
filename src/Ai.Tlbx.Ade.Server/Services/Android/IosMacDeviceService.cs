using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>
/// macOS-only iOS Simulator (xcrun simctl + optional idb) and physical iPhone (xcrun devicectl)
/// provider that plugs into the unified TLBX Device viewer & MCP surface.
/// Returns empty/unavailable on Windows and Linux without spawning any processes.
/// </summary>
public sealed class IosMacDeviceService
{
    public const string SimulatorPrefix = "ios-sim:";
    public const string PhysicalPrefix = "ios-dev:";

    private readonly Lazy<bool> _hasIdb = new(CheckIdbAvailable);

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
        await AppendSimulatorsAsync(devices, ct).ConfigureAwait(false);
        await AppendPhysicalDevicesAsync(devices, ct).ConfigureAwait(false);
        return devices;
    }

    private async Task AppendSimulatorsAsync(List<AndroidDeviceInfo> target, CancellationToken ct)
    {
        try
        {
            var json = await RunProcessTextAsync("xcrun", ["simctl", "list", "devices", "booted", "-j"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var byRuntime) || byRuntime.ValueKind != JsonValueKind.Object)
                return;

            var canTap = _hasIdb.Value;
            using var runtimeEnum = byRuntime.EnumerateObject();
            foreach (var runtime in runtimeEnum)
            {
                if (runtime.Value.ValueKind != JsonValueKind.Array) continue;
                using var itemEnum = runtime.Value.EnumerateArray();
                foreach (var item in itemEnum)
                {
                    var state = item.TryGetProperty("state", out var s) ? s.GetString() : null;
                    if (!string.Equals(state, "Booted", StringComparison.OrdinalIgnoreCase)) continue;
                    var udid = item.TryGetProperty("udid", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(udid)) continue;
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : "iOS Simulator";
                    target.Add(new AndroidDeviceInfo
                    {
                        Serial = SimulatorPrefix + udid,
                        State = "device",
                        Model = $"{name} (iOS Sim)",
                        Device = name,
                        Product = runtime.Name,
                        Platform = "ios",
                        IsEmulator = true,
                        SupportsTouchControl = canTap
                    });
                }
            }
        }
        catch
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
                var connState = item.TryGetProperty("connectionProperties", out var cp) &&
                                cp.TryGetProperty("tunnelState", out var ts)
                    ? ts.GetString()
                    : null;
                var pairingState = item.TryGetProperty("connectionProperties", out var cp2) &&
                                   cp2.TryGetProperty("pairingState", out var ps)
                    ? ps.GetString()
                    : null;
                if (!string.Equals(pairingState, "paired", StringComparison.OrdinalIgnoreCase)) continue;

                var udid = item.TryGetProperty("hardwareProperties", out var hp) &&
                           hp.TryGetProperty("udid", out var u)
                    ? u.GetString()
                    : item.TryGetProperty("identifier", out var id) ? id.GetString() : null;
                if (string.IsNullOrWhiteSpace(udid)) continue;

                var name = item.TryGetProperty("deviceProperties", out var dp) &&
                           dp.TryGetProperty("name", out var n)
                    ? n.GetString()
                    : "iPhone";
                var state = string.Equals(connState, "connected", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(connState, "unavailable", StringComparison.OrdinalIgnoreCase)
                    ? "device"
                    : (connState ?? "device");

                target.Add(new AndroidDeviceInfo
                {
                    Serial = PhysicalPrefix + udid,
                    State = state,
                    Model = $"{name} (iOS)",
                    Device = name,
                    Platform = "ios",
                    IsEmulator = false,
                    SupportsTouchControl = false
                });
            }
        }
        catch
        {
            // devicectl not available
        }
        finally
        {
            try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { /* ignore */ }
        }
    }

    public async Task<(byte[] Bytes, string ContentType)> CaptureScreenshotBytesAsync(string serial, bool preferJpeg, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new AdbProtocolException("iOS device capture is only supported when tlbx-server runs on macOS.");
        }

        var udid = ExtractUdid(serial);
        if (IsSimulatorSerial(serial))
        {
            var fmt = preferJpeg ? "jpeg" : "png";
            var bytes = await RunProcessBytesAsync("xcrun", ["simctl", "io", udid, "screenshot", $"--type={fmt}", "-"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (bytes.Length < 64)
            {
                throw new AdbProtocolException("iOS Simulator screenshot returned empty output.");
            }
            return (bytes, preferJpeg ? "image/jpeg" : "image/png");
        }

        // Physical iOS device: try pymobiledevice3, then idevicescreenshot.
        var tempPng = Path.Combine(Path.GetTempPath(), $"tlbx-ios-shot-{Guid.NewGuid():N}.png");
        try
        {
            try
            {
                await RunProcessTextAsync("pymobiledevice3", ["developer", "dvt", "screenshot", tempPng, "--udid", udid], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
            catch
            {
                await RunProcessTextAsync("idevicescreenshot", ["-u", udid, tempPng], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
            if (!File.Exists(tempPng))
            {
                throw new AdbProtocolException("Physical iOS screenshot requires 'pymobiledevice3' or 'libimobiledevice' (idevicescreenshot) on macOS.");
            }
            var png = await File.ReadAllBytesAsync(tempPng, ct).ConfigureAwait(false);
            return (png, "image/png");
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { /* ignore */ }
        }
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
        if (!_hasIdb.Value)
        {
            throw new AdbProtocolException("Touch/key injection on iOS Simulator requires 'idb' (install via: brew tap facebook/fb && brew install idb-companion && pip3 install fb-idb).");
        }

        switch (action)
        {
            case "tap":
                if (step.X is null || step.Y is null) throw new ArgumentException("tap requires x and y.");
                await RunProcessTextAsync("idb", ["ui", "tap", "--udid", udid, step.X.Value.ToString(CultureInfo.InvariantCulture), step.Y.Value.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                break;

            case "swipe":
                if (step.X1 is null || step.Y1 is null || step.X2 is null || step.Y2 is null)
                    throw new ArgumentException("swipe requires x1, y1, x2, and y2.");
                var durSec = (Math.Clamp(step.DurationMs ?? 300, 50, 5000) / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);
                await RunProcessTextAsync("idb", [
                    "ui", "swipe", "--udid", udid,
                    step.X1.Value.ToString(CultureInfo.InvariantCulture),
                    step.Y1.Value.ToString(CultureInfo.InvariantCulture),
                    step.X2.Value.ToString(CultureInfo.InvariantCulture),
                    step.Y2.Value.ToString(CultureInfo.InvariantCulture),
                    "--duration", durSec
                ], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                break;

            case "text":
                if (string.IsNullOrEmpty(step.Text)) throw new ArgumentException("text requires non-empty text.");
                await RunProcessTextAsync("idb", ["ui", "text", "--udid", udid, step.Text], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                break;

            case "key":
            {
                var k = (step.Key ?? string.Empty).Trim().ToUpperInvariant();
                if (k is "HOME")
                    await RunProcessTextAsync("idb", ["ui", "button", "--udid", udid, "HOME"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                else if (k is "POWER" or "LOCK")
                    await RunProcessTextAsync("idb", ["ui", "button", "--udid", udid, "LOCK"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                else if (k is "ENTER" or "RETURN")
                    await RunProcessTextAsync("idb", ["ui", "key", "--udid", udid, "40"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                else if (k is "DEL" or "BACKSPACE")
                    await RunProcessTextAsync("idb", ["ui", "key", "--udid", udid, "42"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                else
                    throw new ArgumentException($"Unsupported iOS Simulator key '{step.Key}'. Supported: HOME, LOCK, ENTER, DEL.");
                break;
            }

            default:
                throw new ArgumentException($"Unsupported iOS action '{step.Action}'.");
        }
    }

    private static bool CheckIdbAvailable()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("which", "idb")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return false;
            proc.WaitForExit(1500);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> RunProcessTextAsync(string fileName, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var bytes = await RunProcessBytesAsync(fileName, args, timeout, ct).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> RunProcessBytesAsync(string fileName, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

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
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw;
        }

        if (proc.ExitCode != 0)
        {
            var err = (await stderrTask.ConfigureAwait(false)).Trim();
            throw new AdbProtocolException(string.IsNullOrEmpty(err)
                ? string.Create(CultureInfo.InvariantCulture, $"{fileName} exited with code {proc.ExitCode}.")
                : err);
        }
        return stdout.ToArray();
    }
}
