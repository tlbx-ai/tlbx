using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed class AndroidApprovalRequiredException(string serial, string sessionId)
    : InvalidOperationException($"TLBX_ANDROID_APPROVAL_REQUIRED: Device '{serial}' is not approved for session '{sessionId}'. Open the Device tab in this session and select the device.");

/// <summary>
/// Manages cross-platform ADB device control, per-session one-time device approval,
/// chained action batches, screenshot/screenrecord artifacts, and UI hierarchy dumps.
/// </summary>
public sealed partial class AndroidDeviceService : IDisposable
{
    private const int MaxBatchSteps = 40;
    private const int MaxStepDelayMs = 15_000;
    private const int MaxArtifactsRetained = 1000;
    private static readonly TimeSpan MaxArtifactAge = TimeSpan.FromHours(24);

    private readonly AdbWireClient _adb;
    private readonly TtyHostSessionManager? _sessionManager;
    private readonly IosMacDeviceService? _iosService;
    internal IosMacDeviceService Ios => _iosService ?? throw new AdbProtocolException("iOS device provider is not available.");
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _phoneGestures = new(StringComparer.Ordinal);
    private readonly SessionPathAllowlistService? _allowlistService;
    private readonly string _artifactDir;
    private readonly string? _approvedDevicesPath;
    private readonly Lock _approvalFileLock = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string? Session, string Serial), CachedScreenshot> _latestScreenshots = new();
    private readonly ConcurrentDictionary<string, (string? TransportId, bool IsWatch, bool IsRound)> _formFactors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ArtifactEntry> _artifacts = new(StringComparer.Ordinal);
    private long _revisionCounter;
    internal event Action<string, SimulatorPose>? SimulatorPoseChanged;

    private sealed record CachedScreenshot(byte[] PngBytes, AndroidScreenshotInfo Info);
    public sealed record ArtifactEntry(string Id, string FilePath, string ContentType, DateTimeOffset CreatedAt, string? SessionId)
    {
        public string Url => $"/api/android/artifacts/{Id}" +
            (SessionId is null ? string.Empty : QueryString.Create("sessionId", SessionId).ToUriComponent());
    }

    public AndroidDeviceService(
        TtyHostSessionManager? sessionManager = null,
        SessionPathAllowlistService? allowlistService = null,
        IosMacDeviceService? iosService = null,
        AdbWireClient? adb = null,
        string? artifactDir = null,
        SettingsService? settingsService = null,
        string? approvedDevicesPath = null)
    {
        _allowlistService = allowlistService;
        _sessionManager = sessionManager;
        _iosService = iosService;
        _adb = adb ?? new AdbWireClient();
        _artifactDir = artifactDir ?? Path.Combine(Path.GetTempPath(), "tlbx-android-artifacts");
        _approvedDevicesPath = approvedDevicesPath
            ?? (settingsService is not null
                ? Path.Combine(settingsService.SettingsDirectory, "approved-devices.json")
                : null);
        Directory.CreateDirectory(_artifactDir);
        PruneDiskArtifacts();
        LoadPersistedApprovals();
        if (sessionManager is not null)
        {
            sessionManager.OnSessionClosed += ClearSessionApprovals;
        }
    }

    public void Dispose()
    {
        if (_sessionManager is not null) _sessionManager.OnSessionClosed -= ClearSessionApprovals;
        _androidPoseGate.Dispose();
        foreach (var gate in _phoneGestures.Values) gate.Dispose();
    }

    public bool IsApprovedForSession(string? sessionId, string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }
        return _approvals.TryGetValue(sessionId, out var set) && set.ContainsKey(serial);
    }

    public AndroidApprovalResponse SetSessionApproval(string sessionId, string serial, bool approved)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("sessionId is required.");
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("serial is required.");

        if (approved)
        {
            var set = _approvals.GetOrAdd(sessionId, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            set[serial] = 1;
        }
        else if (_approvals.TryGetValue(sessionId, out var existing))
        {
            existing.TryRemove(serial, out _);
        }

        SavePersistedApprovals();

        return new AndroidApprovalResponse
        {
            SessionId = sessionId,
            Serial = serial,
            Approved = approved
        };
    }

    private void LoadPersistedApprovals()
    {
        if (string.IsNullOrWhiteSpace(_approvedDevicesPath) || !File.Exists(_approvedDevicesPath))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_approvedDevicesPath, Encoding.UTF8));
            // The old serial-only array has no trustworthy session association.
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            using var sessions = doc.RootElement.EnumerateObject();
            foreach (var session in sessions)
            {
                if (session.Value.ValueKind != JsonValueKind.Array) continue;
                var set = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
                using var devices = session.Value.EnumerateArray();
                foreach (var device in devices)
                {
                    if (device.ValueKind == JsonValueKind.String && device.GetString() is { Length: > 0 } serial)
                        set[serial] = 1;
                }
                if (!set.IsEmpty) _approvals[session.Name] = set;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"[Android] Failed to load persisted device approvals from '{_approvedDevicesPath}': {ex.Message}");
        }
    }

    private void SavePersistedApprovals()
    {
        if (string.IsNullOrWhiteSpace(_approvedDevicesPath))
        {
            return;
        }

        lock (_approvalFileLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_approvedDevicesPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var (session, devices) in _approvals)
                    {
                        if (devices.IsEmpty) continue;
                        writer.WriteStartArray(session);
                        foreach (var serial in devices.Keys.Order(StringComparer.Ordinal))
                            writer.WriteStringValue(serial);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();
                }

                var tmpPath = _approvedDevicesPath + ".tmp";
                File.WriteAllBytes(tmpPath, ms.ToArray());
                File.Move(tmpPath, _approvedDevicesPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Warn(() => $"[Android] Failed to persist device approvals to '{_approvedDevicesPath}': {ex.Message}");
            }
        }
    }

    public void ClearSessionApprovals(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            if (_approvals.TryRemove(sessionId, out _)) SavePersistedApprovals();
            foreach (var key in _latestScreenshots.Keys)
                if (key.Session == sessionId) _latestScreenshots.TryRemove(key, out _);
        }
    }

    public async Task<AndroidDevicesResponse> ListDevicesAsync(string? sessionId, CancellationToken ct)
    {
        var list = new List<AndroidDeviceInfo>();
        var ios = _iosService?.ListDevicesAsync(ct);
        var adbAvailable = false;
        string? adbError = null;

        try
        {
            var devices = await _adb.ListDevicesAsync(ct).ConfigureAwait(false);
            adbAvailable = true;
            await Task.WhenAll(devices.Where(d => d.State == "device")
                .Select(d => DescribeAndroidDeviceAsync(d, ct))).ConfigureAwait(false);
            foreach (var d in devices)
            {
                d.ApprovedForSession = IsApprovedForSession(sessionId, d.Serial);
                list.Add(d);
            }
        }
        catch (AdbProtocolException ex)
        {
            adbError = ex.Message;
        }

        if (ios is not null)
        {
            var iosDevices = await ios.ConfigureAwait(false);
            foreach (var d in iosDevices)
            {
                d.ApprovedForSession = IsApprovedForSession(sessionId, d.Serial);
                list.Add(d);
            }
        }

        var available = adbAvailable || list.Count > 0;
        return new AndroidDevicesResponse
        {
            Available = available,
            Endpoint = _adb.EndpointDisplay,
            Error = available ? null : adbError,
            Devices = list
        };
    }

    public async Task<string> ResolveAuthorizedSerialAsync(string? sessionId, string? requestedSerial, bool requireSessionApproval, CancellationToken ct, bool allowShutdown = false)
    {
        var exact = requestedSerial?.Trim();
        if (exact is not null && IosMacDeviceService.IsPhone(exact))
        {
            if (requireSessionApproval && !IsApprovedForSession(sessionId, exact))
                throw new AndroidApprovalRequiredException(exact, sessionId ?? "(none)");
            return (await Ios.ResolvePhoneAsync(exact, ct).ConfigureAwait(false)).Serial;
        }

        var devices = new List<AndroidDeviceInfo>();
        string? adbError = null;
        try
        {
            devices.AddRange(await _adb.ListDevicesAsync(ct).ConfigureAwait(false));
        }
        catch (AdbProtocolException ex)
        {
            adbError = ex.Message;
        }

        if (_iosService is not null)
        {
            devices.AddRange(await _iosService.ListDevicesAsync(ct).ConfigureAwait(false));
        }

        if (devices.Count == 0 && adbError is not null && !IosMacDeviceService.IsIosSerial(requestedSerial))
        {
            throw new AdbProtocolException(adbError);
        }

        var online = devices.Where(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase)).ToList();

        string serial;
        if (!string.IsNullOrWhiteSpace(requestedSerial))
        {
            var match = devices.FirstOrDefault(d => string.Equals(d.Serial, requestedSerial.Trim(), StringComparison.Ordinal));
            if (match is null)
            {
                throw new AdbProtocolException($"Device '{requestedSerial}' is not connected.");
            }
            if (!string.Equals(match.State, "device", StringComparison.OrdinalIgnoreCase) &&
                !(allowShutdown && string.Equals(match.State, "shutdown", StringComparison.OrdinalIgnoreCase)))
            {
                throw new AdbProtocolException($"Device '{match.Serial}' is in state '{match.State}' (expected 'device'). Accept USB debugging on the device if unauthorized, or boot the iOS Simulator first.");
            }
            serial = match.Serial;
        }
        else if (online.Count == 1)
        {
            serial = online[0].Serial;
        }
        else if (online.Count == 0)
        {
            throw new AdbProtocolException("No online devices found. Connect an Android device/emulator (adb start-server) or boot an iOS Simulator on macOS.");
        }
        else
        {
            var approvedOnline = online.Where(d => IsApprovedForSession(sessionId, d.Serial)).ToList();
            if (approvedOnline.Count == 1)
            {
                serial = approvedOnline[0].Serial;
            }
            else
            {
                throw new AdbProtocolException($"Multiple online devices found ({string.Join(", ", online.Select(d => d.Serial))}). Specify 'serial' explicitly.");
            }
        }

        if (requireSessionApproval)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || !IsApprovedForSession(sessionId, serial))
            {
                throw new AndroidApprovalRequiredException(serial, sessionId ?? "(none)");
            }
        }

        return serial;
    }

    public async Task<AndroidScreenshotInfo> CaptureScreenshotAsync(string? sessionId, string? requestedSerial, bool requireSessionApproval, CancellationToken ct)
    {
        var serial = await ResolveAuthorizedSerialAsync(sessionId, requestedSerial, requireSessionApproval, ct).ConfigureAwait(false);
        byte[] png;
        if (IosMacDeviceService.IsIosSerial(serial))
        {
            if (_iosService is null)
            {
                throw new AdbProtocolException("iOS device provider is not available.");
            }
            var (iosBytes, _) = await _iosService.CaptureScreenshotBytesAsync(serial, preferJpeg: false, ct).ConfigureAwait(false);
            png = iosBytes;
        }
        else
        {
            png = await CaptureAndroidRawPngAsync(serial, ct).ConfigureAwait(false);
        }

        var (width, height) = AdbWireClient.TryReadPngDimensions(png);
        if (width <= 0 || height <= 0)
        {
            throw new AdbProtocolException("Device returned an invalid PNG from screencap.");
        }

        var artifact = SaveArtifact(png, ".png", "image/png", sessionId);
        var rev = Interlocked.Increment(ref _revisionCounter);
        var info = new AndroidScreenshotInfo
        {
            Serial = serial,
            Width = width,
            Height = height,
            Bytes = png.Length,
            CapturedAt = artifact.CreatedAt,
            ArtifactId = artifact.Id,
            ArtifactUrl = artifact.Url,
            FilePath = artifact.FilePath,
            Revision = rev
        };
        _latestScreenshots[(sessionId, serial)] = new CachedScreenshot(png, info);
        return info;
    }

    public async Task<(int Width, int Height)> TryGetAndroidScreenSizeAsync(string serial, CancellationToken ct)
    {
        try
        {
            var output = await _adb.ShellAsync(serial, "wm size", ct).ConfigureAwait(false);
            return AdbWireClient.TryParseWmSize(output);
        }
        catch
        {
            return (0, 0);
        }
    }

    internal const int StreamBitRateBps = 4_000_000;
    internal const int StreamSegmentSeconds = 60;

    internal static string BuildScreenrecordH264Command(int screenWidth, int screenHeight)
    {
        var sizeArg = BuildScaledScreenrecordSizeArg(screenWidth, screenHeight);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"screenrecord --output-format=h264 {sizeArg}--bit-rate {StreamBitRateBps} --time-limit {StreamSegmentSeconds} -");
    }

    public Task StreamAndroidH264RawAsync(
        string serial,
        int screenWidth,
        int screenHeight,
        Func<ReadOnlyMemory<byte>, ValueTask> onChunk,
        Func<ValueTask> onIdle,
        CancellationToken ct)
    {
        var cmd = BuildScreenrecordH264Command(screenWidth, screenHeight);
        return _adb.StreamExecAsync(serial, cmd, onChunk, ct, onIdle);
    }

    public Task ExecuteDirectStepAsync(string serial, AndroidBatchStep step, CancellationToken ct) =>
        ExecuteSingleStepAsync(serial, step, ct);

    internal IphoneInput PhoneInput(string? sessionId, IosMacDeviceService.Iphone phone) =>
        new(phone, _phoneGestures.GetOrAdd(phone.Serial, static _ => new SemaphoreSlim(1, 1)),
            () => IsApprovedForSession(sessionId, phone.Serial));

    internal static string BuildScaledScreenrecordSizeArg(int width, int height)
    {
        if (width <= 0 || height <= 0) return string.Empty;
        // 540p short-edge keeps UI text crisp for fast 10 FPS navigation while cutting
        // encoder/decoder pixel load by ~44% vs 720p (~3% device CPU on mid-range hardware).
        const int maxShortEdge = 540;
        var shortEdge = Math.Min(width, height);
        if (shortEdge <= maxShortEdge)
        {
            return string.Empty;
        }
        var scale = (double)maxShortEdge / shortEdge;
        // H.264 MediaCodec encoders require dimensions divisible by 16.
        var scaledW = Math.Max(160, ((int)Math.Round(width * scale) / 16) * 16);
        var scaledH = Math.Max(160, ((int)Math.Round(height * scale) / 16) * 16);
        return string.Create(CultureInfo.InvariantCulture, $"--size {scaledW}x{scaledH} ");
    }

    // ADB exec merges stderr into the binary stream. On multi-display devices
    // screencap prints a warning before the PNG when selecting the active display.
    public Task<byte[]> CaptureAndroidRawPngAsync(string serial, CancellationToken ct) =>
        _adb.ExecBytesAsync(serial, "screencap -p 2>/dev/null", ct);

    public Task<(byte[] Bytes, string ContentType)> CaptureIosRawFrameAsync(string serial, bool preferJpeg, CancellationToken ct)
    {
        if (_iosService is null)
        {
            throw new AdbProtocolException("iOS device provider is not available.");
        }
        return _iosService.CaptureScreenshotBytesAsync(serial, preferJpeg, ct);
    }

    public bool TryGetLatestScreenshot(string? sessionId, string serial, out byte[] pngBytes, out AndroidScreenshotInfo info)
    {
        if (_latestScreenshots.TryGetValue((sessionId, serial), out var cached))
        {
            pngBytes = cached.PngBytes;
            info = cached.Info;
            return true;
        }
        pngBytes = [];
        info = new AndroidScreenshotInfo();
        return false;
    }

    public bool TryGetArtifact(string id, out ArtifactEntry entry) => _artifacts.TryGetValue(id, out entry!);

    public async Task BootIosSimulatorAsync(string? sessionId, string serial, bool requireSessionApproval, CancellationToken ct)
    {
        var resolved = await ResolveAuthorizedSerialAsync(sessionId, serial, requireSessionApproval, ct, allowShutdown: true).ConfigureAwait(false);
        if (_iosService is null || !IosMacDeviceService.IsSimulatorSerial(resolved))
        {
            throw new AdbProtocolException("boot is only supported for macOS iOS Simulators.");
        }
        await _iosService.BootSimulatorAsync(resolved, ct).ConfigureAwait(false);
    }

    public async Task ShutdownIosSimulatorAsync(string? sessionId, string serial, bool requireSessionApproval, CancellationToken ct)
    {
        var resolved = await ResolveAuthorizedSerialAsync(sessionId, serial, requireSessionApproval, ct, allowShutdown: true).ConfigureAwait(false);
        if (_iosService is null || !IosMacDeviceService.IsSimulatorSerial(resolved))
        {
            throw new AdbProtocolException("shutdown is only supported for macOS iOS Simulators.");
        }
        await _iosService.ShutdownSimulatorAsync(resolved, ct).ConfigureAwait(false);
    }

    public async Task<AndroidUiTreeResponse> DumpUiTreeAsync(string? sessionId, string? requestedSerial, bool requireSessionApproval, CancellationToken ct)
    {
        var serial = await ResolveAuthorizedSerialAsync(sessionId, requestedSerial, requireSessionApproval, ct).ConfigureAwait(false);
        if (IosMacDeviceService.IsIosSerial(serial))
        {
            if (_iosService is null)
            {
                throw new AdbProtocolException("iOS device provider is not available.");
            }
            var iosNodes = await _iosService.DumpUiTreeAsync(serial, ct).ConfigureAwait(false);
            return new AndroidUiTreeResponse
            {
                Serial = serial,
                NodeCount = iosNodes.Count,
                Nodes = iosNodes
            };
        }
        // Non-PTY ADB shell sessions have no /dev/tty on Android 14+, so dumping to a temp
        // file and streaming it back via cat works reliably across Android versions.
        var remoteXml = $"/data/local/tmp/tlbx_ui_{Guid.NewGuid():N}.xml";
        var xml = await _adb.ShellAsync(
            serial,
            $"uiautomator dump {remoteXml} >/dev/null 2>&1 && cat {remoteXml}; rm -f {remoteXml}",
            ct).ConfigureAwait(false);
        var nodes = AdbWireClient.ParseUiHierarchy(xml);
        return new AndroidUiTreeResponse
        {
            Serial = serial,
            NodeCount = nodes.Count,
            Nodes = [.. nodes]
        };
    }

    public async Task<AndroidBatchResponse> ExecuteBatchAsync(string? sessionId, AndroidBatchRequest request, bool requireSessionApproval, CancellationToken ct)
    {
        var steps = request.Steps ?? [];
        var startsWithBoot = steps.Count > 0 && string.Equals(steps[0].Action?.Trim(), "boot", StringComparison.OrdinalIgnoreCase);
        var serial = await ResolveAuthorizedSerialAsync(sessionId, request.Serial, requireSessionApproval, ct, allowShutdown: startsWithBoot).ConfigureAwait(false);
        if (steps.Count > MaxBatchSteps)
        {
            throw new ArgumentException($"At most {MaxBatchSteps} steps are allowed per android_batch call.");
        }

        var results = new List<AndroidBatchStepResult>(steps.Count);
        var phone = IosMacDeviceService.IsPhone(serial) && steps.Count > 0;
        if (phone && !IsApprovedForSession(sessionId, serial))
            throw new AndroidApprovalRequiredException(serial, sessionId ?? "(none)");
        await using var control = phone ? PhoneInput(sessionId, await Ios.ResolvePhoneAsync(serial, ct).ConfigureAwait(false)) : null;
        var allOk = true;
        string? firstError = null;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var sw = Stopwatch.StartNew();
            try
            {
                if (phone && !IsApprovedForSession(sessionId, serial))
                    throw new AndroidApprovalRequiredException(serial, sessionId ?? "(none)");
                var pose = await ExecuteSingleStepAsync(serial, step, ct, control).ConfigureAwait(false);
                if (step.DelayMs is > 0)
                {
                    var clamped = Math.Min(step.DelayMs.Value, MaxStepDelayMs);
                    await Task.Delay(clamped, ct).ConfigureAwait(false);
                }
                sw.Stop();
                results.Add(new AndroidBatchStepResult
                {
                    Index = i,
                    Action = step.Action,
                    Ok = true,
                    Pose = pose,
                    ElapsedMs = sw.ElapsedMilliseconds
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sw.Stop();
                allOk = false;
                firstError ??= ex.Message;
                results.Add(new AndroidBatchStepResult
                {
                    Index = i,
                    Action = step.Action,
                    Ok = false,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Error = ex.Message
                });
                break;
            }
        }

        AndroidScreenshotInfo? screenshot = null;
        if (request.CaptureScreenshot)
        {
            screenshot = await CaptureScreenshotAsync(sessionId, serial, requireSessionApproval: requireSessionApproval || phone, ct).ConfigureAwait(false);
        }

        List<AndroidUiNode>? uiNodes = null;
        if (request.CaptureUiTree)
        {
            var tree = await DumpUiTreeAsync(sessionId, serial, requireSessionApproval: false, ct).ConfigureAwait(false);
            uiNodes = tree.Nodes;
        }

        return new AndroidBatchResponse
        {
            Serial = serial,
            Ok = allOk,
            StepsExecuted = results.Count,
            Results = results,
            Screenshot = screenshot,
            UiNodes = uiNodes,
            Error = firstError
        };
    }

    private async Task<SimulatorPose?> ExecuteSingleStepAsync(string serial, AndroidBatchStep step, CancellationToken ct, IphoneInput? control = null)
    {
        var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (control is not null && action is "tap" or "swipe" or "key" or "text")
        {
            await control.SendAsync(step, ct).ConfigureAwait(false);
            return null;
        }
        if (action == "pose")
        {
            var pose = IosMacDeviceService.IsIosSerial(serial)
                ? await (_iosService ?? throw new AdbProtocolException("iOS device provider is not available."))
                    .ExecutePoseAsync(serial, step, ct).ConfigureAwait(false)
                : await ExecuteAndroidPoseAsync(serial, step, ct).ConfigureAwait(false);
            if (step.Angle is not null || step.Orientation is not null || step.Preset is not null)
                SimulatorPoseChanged?.Invoke(serial, pose);
            return pose;
        }
        if (IosMacDeviceService.IsIosSerial(serial))
        {
            if (_iosService is null)
            {
                throw new AdbProtocolException("iOS device provider is not available.");
            }
            await _iosService.ExecuteStepAsync(serial, step, ct).ConfigureAwait(false);
            return null;
        }

        switch (action)
        {
            case "tap":
            {
                if (step.X is null || step.Y is null) throw new ArgumentException("tap requires x and y.");
                var cmd = step.DurationMs is >= 250
                    ? string.Create(CultureInfo.InvariantCulture, $"input swipe {step.X.Value} {step.Y.Value} {step.X.Value} {step.Y.Value} {Math.Clamp(step.DurationMs.Value, 250, 5000)}")
                    : string.Create(CultureInfo.InvariantCulture, $"input tap {step.X.Value} {step.Y.Value}");
                await _adb.ShellAsync(serial, cmd, ct).ConfigureAwait(false);
                break;
            }
            case "swipe":
            {
                if (step.X1 is null || step.Y1 is null || step.X2 is null || step.Y2 is null)
                    throw new ArgumentException("swipe requires x1, y1, x2, and y2.");
                var duration = Math.Clamp(step.DurationMs ?? 300, 50, 5000);
                var cmd = string.Create(CultureInfo.InvariantCulture, $"input swipe {step.X1.Value} {step.Y1.Value} {step.X2.Value} {step.Y2.Value} {duration}");
                await _adb.ShellAsync(serial, cmd, ct).ConfigureAwait(false);
                break;
            }
            case "rotary":
            {
                if (step.Delta is null || !double.IsFinite(step.Delta.Value) || step.Delta.Value == 0)
                    throw new ArgumentException("rotary requires a non-zero finite delta.");
                var cmd = AdbWireClient.BuildRotaryScrollCommand(step.Delta.Value);
                await _adb.ShellAsync(serial, cmd, ct).ConfigureAwait(false);
                break;
            }
            case "text":
            {
                if (string.IsNullOrEmpty(step.Text)) throw new ArgumentException("text requires non-empty text.");
                var escaped = AdbWireClient.EscapeAndroidInputText(step.Text);
                await _adb.ShellAsync(serial, "input text " + escaped, ct).ConfigureAwait(false);
                break;
            }
            case "key":
            {
                if (string.IsNullOrWhiteSpace(step.Key)) throw new ArgumentException("key requires a key name or keycode.");
                var resolved = AdbWireClient.ResolveKeyEvent(step.Key);
                var cmd = step.LongPress == true
                    ? "input keyevent --longpress " + resolved
                    : step.DurationMs is >= 250
                        ? string.Create(CultureInfo.InvariantCulture, $"input keyevent --duration {Math.Clamp(step.DurationMs.Value, 250, 5000)} {resolved}")
                        : "input keyevent " + resolved;
                await _adb.ShellAsync(serial, cmd, ct).ConfigureAwait(false);
                break;
            }
            case "wait":
            {
                var ms = Math.Clamp(step.DurationMs ?? step.DelayMs ?? 500, 10, MaxStepDelayMs);
                await Task.Delay(ms, ct).ConfigureAwait(false);
                // Avoid double-delaying if delayMs was used for wait duration.
                step.DelayMs = null;
                break;
            }
            case "launch":
            {
                ValidatePackageName(step.Package);
                if (!string.IsNullOrWhiteSpace(step.Activity))
                {
                    ValidateComponentPart(step.Activity);
                    await _adb.ShellAsync(serial, $"am start -n {step.Package}/{step.Activity}", ct).ConfigureAwait(false);
                }
                else
                {
                    await _adb.ShellAsync(serial, $"monkey -p {step.Package} -c android.intent.category.LAUNCHER 1", ct).ConfigureAwait(false);
                }
                break;
            }
            case "force_stop":
            {
                ValidatePackageName(step.Package);
                await _adb.ShellAsync(serial, $"am force-stop {step.Package}", ct).ConfigureAwait(false);
                break;
            }
            case "open_url":
            {
                if (string.IsNullOrWhiteSpace(step.Url) || !Uri.TryCreate(step.Url.Trim(), UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new ArgumentException("open_url requires a valid http(s) URL.");
                }
                var safeUrl = uri.AbsoluteUri.Replace("'", string.Empty, StringComparison.Ordinal);
                await _adb.ShellAsync(serial, $"am start -a android.intent.action.VIEW -d '{safeUrl}'", ct).ConfigureAwait(false);
                break;
            }
            default:
                throw new ArgumentException($"Unsupported android_batch action '{step.Action}'. Supported: tap, swipe, rotary, text, key, wait, launch, force_stop, open_url.");
        }
        return null;
    }

    public async Task<AndroidScreenrecordResponse> RecordScreenAsync(
        string? sessionId,
        string? requestedSerial,
        int? durationSeconds,
        int? bitRate,
        bool requireSessionApproval,
        CancellationToken ct)
    {
        var serial = await ResolveAuthorizedSerialAsync(sessionId, requestedSerial, requireSessionApproval, ct).ConfigureAwait(false);
        var duration = Math.Clamp(durationSeconds ?? 5, 1, 30);
        if (IosMacDeviceService.IsIosSerial(serial))
        {
            if (_iosService is null)
            {
                throw new AdbProtocolException("iOS device provider is not available.");
            }
            var iosMp4 = await _iosService.RecordScreenBytesAsync(serial, duration, ct).ConfigureAwait(false);
            var iosArtifact = SaveArtifact(iosMp4, ".mp4", "video/mp4", sessionId);
            return new AndroidScreenrecordResponse
            {
                Serial = serial,
                DurationSeconds = duration,
                Bytes = iosMp4.Length,
                ArtifactId = iosArtifact.Id,
                ArtifactUrl = iosArtifact.Url,
                FilePath = iosArtifact.FilePath,
                CapturedAt = iosArtifact.CreatedAt
            };
        }
        var rate = Math.Clamp(bitRate ?? 4_000_000, 500_000, 16_000_000);
        var remotePath = $"/data/local/tmp/tlbx_rec_{Guid.NewGuid():N}.mp4";

        try
        {
            var recCmd = string.Create(CultureInfo.InvariantCulture, $"screenrecord --time-limit {duration} --bit-rate {rate} {remotePath}");
            await _adb.ShellAsync(serial, recCmd, ct).ConfigureAwait(false);
            var mp4 = await _adb.ExecBytesAsync(serial, "cat " + remotePath, ct).ConfigureAwait(false);
            if (mp4.Length < 64)
            {
                throw new AdbProtocolException("Device screenrecord produced an empty or invalid MP4 (some emulators/devices disable screenrecord).");
            }

            var artifact = SaveArtifact(mp4, ".mp4", "video/mp4", sessionId);
            return new AndroidScreenrecordResponse
            {
                Serial = serial,
                DurationSeconds = duration,
                Bytes = mp4.Length,
                ArtifactId = artifact.Id,
                ArtifactUrl = artifact.Url,
                FilePath = artifact.FilePath,
                CapturedAt = artifact.CreatedAt
            };
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _adb.ShellAsync(serial, "rm -f " + remotePath, cleanup.Token).ConfigureAwait(false);
            }
            catch
            {
                // best effort cleanup on device
            }
        }
    }

    public async Task<AndroidLogcatResponse> ReadLogcatAsync(
        string? sessionId,
        string? requestedSerial,
        string? packageName,
        string? tag,
        int? lines,
        bool requireSessionApproval,
        CancellationToken ct)
    {
        var serial = await ResolveAuthorizedSerialAsync(sessionId, requestedSerial, requireSessionApproval, ct).ConfigureAwait(false);
        var maxLines = Math.Clamp(lines ?? 120, 10, 500);
        if (IosMacDeviceService.IsIosSerial(serial))
        {
            if (_iosService is null)
            {
                throw new AdbProtocolException("iOS device provider is not available.");
            }
            var iosLog = await _iosService.ReadSimulatorLogsAsync(serial, packageName, tag, maxLines, ct).ConfigureAwait(false);
            var iosLines = string.IsNullOrEmpty(iosLog) ? 0 : iosLog.Split('\n').Length;
            return new AndroidLogcatResponse
            {
                Serial = serial,
                Lines = iosLines,
                Output = iosLog
            };
        }
        var cmd = string.Create(CultureInfo.InvariantCulture, $"logcat -d -t {maxLines}");

        if (!string.IsNullOrWhiteSpace(packageName))
        {
            ValidatePackageName(packageName);
            var pidRaw = (await _adb.ShellAsync(serial, "pidof -s " + packageName, ct).ConfigureAwait(false)).Trim();
            if (int.TryParse(pidRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                cmd = string.Create(CultureInfo.InvariantCulture, $"logcat -d -t {maxLines} --pid={pid}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(tag))
        {
            ValidateComponentPart(tag);
            cmd = string.Create(CultureInfo.InvariantCulture, $"logcat -d -t {maxLines} -s {tag}:*");
        }

        var output = await _adb.ShellAsync(serial, cmd, ct).ConfigureAwait(false);
        var lineCount = string.IsNullOrEmpty(output) ? 0 : output.Split('\n').Length;
        return new AndroidLogcatResponse
        {
            Serial = serial,
            Lines = lineCount,
            Output = output
        };
    }

    private ArtifactEntry SaveArtifact(byte[] bytes, string extension, string contentType, string? sessionId)
    {
        Directory.CreateDirectory(_artifactDir);
        var id = Guid.NewGuid().ToString("N")[..12] + extension;
        var path = Path.Combine(_artifactDir, id);
        File.WriteAllBytes(path, bytes);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _allowlistService?.RegisterPath(sessionId, path);
        }
        var entry = new ArtifactEntry(id, path, contentType, DateTimeOffset.UtcNow, sessionId);
        _artifacts[id] = entry;
        PruneArtifacts();
        return entry;
    }

    private void PruneArtifacts()
    {
        if (_artifacts.Count > MaxArtifactsRetained)
        {
            var oldest = _artifacts.Values.OrderBy(a => a.CreatedAt).Take(_artifacts.Count - MaxArtifactsRetained).ToList();
            foreach (var item in oldest)
            {
                if (_artifacts.TryRemove(item.Id, out _))
                {
                    try { File.Delete(item.FilePath); } catch { /* ignore */ }
                }
            }
        }
        PruneDiskArtifacts();
    }

    internal void PruneDiskArtifacts(DateTimeOffset? now = null)
    {
        try
        {
            if (!Directory.Exists(_artifactDir)) return;
            var cutoff = (now ?? DateTimeOffset.UtcNow) - MaxArtifactAge;
            var files = new DirectoryInfo(_artifactDir).GetFiles();
            var remaining = new List<FileInfo>(files.Length);
            foreach (var file in files)
            {
                if (file.LastWriteTimeUtc < cutoff.UtcDateTime)
                {
                    try { file.Delete(); _artifacts.TryRemove(file.Name, out _); } catch { /* ignore */ }
                }
                else
                {
                    remaining.Add(file);
                }
            }
            if (remaining.Count > MaxArtifactsRetained)
            {
                foreach (var excess in remaining.OrderBy(f => f.LastWriteTimeUtc).Take(remaining.Count - MaxArtifactsRetained))
                {
                    try { excess.Delete(); _artifacts.TryRemove(excess.Name, out _); } catch { /* ignore */ }
                }
            }
        }
        catch
        {
            // best effort disk cleanup
        }
    }

    private static void ValidatePackageName(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName) || !SafeIdentifierRegex().IsMatch(packageName))
        {
            throw new ArgumentException("Invalid Android package name.");
        }
    }

    private static void ValidateComponentPart(string value)
    {
        if (!SafeIdentifierRegex().IsMatch(value))
        {
            throw new ArgumentException("Invalid Android component or tag identifier.");
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.$:/-]+$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex SafeIdentifierRegex();
}
