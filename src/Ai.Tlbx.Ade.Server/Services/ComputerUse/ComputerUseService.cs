using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed class ComputerUseAccessException(string errorCode, string message) : Exception(message)
{
    internal string ErrorCode { get; } = errorCode;
}

public sealed class ComputerUseService : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly SessionPathAllowlistService _pathAllowlist;
    private readonly IComputerUseBackend _backend;
    private readonly ComputerUseOcrService _ocr;
    private readonly TimeSpan _approvalWaitTimeout;
    private readonly string _captureDir;

    private readonly ConcurrentDictionary<string, SessionComputerState> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    internal event Action<ComputerSessionStateMessage>? OnStateChanged;

    public ComputerUseService(
        SettingsService settingsService,
        SessionPathAllowlistService pathAllowlist)
        : this(settingsService, pathAllowlist, CreatePlatformBackend(settingsService), new ComputerUseOcrService(), TimeSpan.FromMinutes(2))
    {
    }

    internal ComputerUseService(
        SettingsService settingsService,
        SessionPathAllowlistService pathAllowlist,
        IComputerUseBackend backend,
        ComputerUseOcrService ocr,
        TimeSpan? approvalWaitTimeout = null)
    {
        _settingsService = settingsService;
        _pathAllowlist = pathAllowlist;
        _backend = backend;
        _ocr = ocr;
        _approvalWaitTimeout = approvalWaitTimeout ?? TimeSpan.FromMinutes(2);
#if WINDOWS
        _captureDir = OperatingSystem.IsWindows() && settingsService.IsRunningAsService
            ? WindowsComputerUseBackend.EnsureHelperIpcDirectory(settingsService, "computer-use-captures")
            : Path.Combine(Path.GetTempPath(), "tlbx-computer-use");
#else
        _captureDir = Path.Combine(Path.GetTempPath(), "tlbx-computer-use");
#endif
        Directory.CreateDirectory(_captureDir);
    }

    private static IComputerUseBackend CreatePlatformBackend(SettingsService settingsService)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            return new WindowsComputerUseBackend(settingsService);
        }
#endif
        if (OperatingSystem.IsMacOS())
        {
            return new MacOsComputerUseBackend();
        }
        return new LinuxComputerUseBackend();
    }

    public void Dispose()
    {
        _executionLock.Dispose();
    }

    internal bool IsGlobalEnabled => _settingsService.Load().ComputerUseEnabled;

    internal void NotifyGlobalSettingChanged()
    {
        var enabled = IsGlobalEnabled;
        if (!enabled)
        {
            foreach (var (sessionId, state) in _sessions)
            {
                CancelAndRevoke(sessionId, state, broadcast: true);
            }
            BroadcastState(string.Empty, "disabled", isExecuting: false, lastAction: null);
        }
        else
        {
            BroadcastState(string.Empty, "unapproved", isExecuting: false, lastAction: null);
        }
    }

    internal ComputerSessionSnapshotMessage GetSnapshot(IEnumerable<string> validSessionIds)
    {
        var validSet = validSessionIds.ToHashSet(StringComparer.Ordinal);
        foreach (var key in _sessions.Keys)
        {
            if (!validSet.Contains(key))
            {
                _sessions.TryRemove(key, out _);
            }
        }

        var items = new List<ComputerSessionStateItem>();
        foreach (var (sessionId, state) in _sessions)
        {
            lock (state.Sync)
            {
                items.Add(new ComputerSessionStateItem
                {
                    SessionId = sessionId,
                    ApprovalState = IsGlobalEnabled ? state.ApprovalState : "disabled",
                    IsExecuting = state.IsExecuting,
                    LastAction = state.LastAction,
                    UpdatedAt = state.UpdatedAt
                });
            }
        }

        return new ComputerSessionSnapshotMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            Items = items
        };
    }

    internal ComputerSessionStateMessage SetSessionApproval(string sessionId, bool approved)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("sessionId is required.");
        }

        if (approved && !IsGlobalEnabled)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_DISABLED",
                "Computer Use is disabled globally. Enable it in tlbx Settings → Security & Remote first.");
        }

        var state = _sessions.GetOrAdd(sessionId, static _ => new SessionComputerState());
        string approvalState;
        bool isExecuting;
        string? lastAction;
        TaskCompletionSource<bool>? waiter;
        lock (state.Sync)
        {
            waiter = state.ApprovalWaiter;
            state.ApprovalWaiter = null;
            if (!approved)
            {
                try { state.ActiveCts?.Cancel(); } catch { }
                state.ApprovalState = "unapproved";
                state.IsExecuting = false;
                state.LastAction = "Approval revoked";
            }
            else
            {
                state.ApprovalState = "approved";
                state.LastAction = "Approved by user";
            }
            state.UpdatedAt = DateTimeOffset.UtcNow;
            approvalState = state.ApprovalState;
            isExecuting = state.IsExecuting;
            lastAction = state.LastAction;
        }

        waiter?.TrySetResult(approved);

        if (!approved)
        {
            _backend.ReleaseAllInput();
        }

        return BroadcastState(sessionId, approvalState, isExecuting, lastAction);
    }

    internal ComputerSessionStateMessage KillSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("sessionId is required.");
        }

        var state = _sessions.GetOrAdd(sessionId, static _ => new SessionComputerState());
        return CancelAndRevoke(sessionId, state, broadcast: true);
    }

    internal async Task<ComputerStatusResponse> GetStatusAsync(string? sessionId, CancellationToken ct)
    {
        var globalEnabled = IsGlobalEnabled;
        var approvalState = "disabled";
        var isExecuting = false;
        string? lastAction = null;

        if (globalEnabled)
        {
            approvalState = "unapproved";
            if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var state))
            {
                lock (state.Sync)
                {
                    approvalState = state.ApprovalState;
                    isExecuting = state.IsExecuting;
                    lastAction = state.LastAction;
                }
            }
        }

        List<ComputerMonitorInfo> monitors = [];
        try
        {
            monitors = await _backend.GetMonitorsAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal in status probe
        }

        var tessPath = _ocr.FindTesseractPath();
        return new ComputerStatusResponse
        {
            GlobalEnabled = globalEnabled,
            ApprovalState = approvalState,
            IsExecuting = isExecuting,
            LastAction = lastAction,
            Platform = _backend.PlatformName,
            OcrAvailable = !string.IsNullOrWhiteSpace(tessPath),
            TesseractPath = tessPath,
            Monitors = monitors
        };
    }

    internal async Task<ComputerWindowsResponse> ListWindowsAsync(
        string? sessionId,
        string? titleContains,
        string? processName,
        bool includeMinimized,
        bool requireApproval,
        CancellationToken ct)
    {
        await EnsureAuthorizedAsync(sessionId, requireApproval, ct).ConfigureAwait(false);
        return await _backend.ListWindowsAsync(titleContains, processName, includeMinimized, ct).ConfigureAwait(false);
    }

    internal async Task<ComputerCaptureResult> CaptureAsync(
        string? sessionId,
        ComputerCaptureRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "capture", ct);
        await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            var result = await CaptureInternalAsync(
                sessionId,
                request.MonitorIndex,
                request.WindowId,
                request.ActivateWindow,
                request.Region,
                request.Section,
                request.Grid,
                request.Format,
                request.Quality,
                request.MaxDimension,
                request.ReturnImage,
                request.RunOcr,
                request.OcrLanguage,
                request.OcrPsm,
                exec.Token).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _executionLock.Release();
        }
    }

    internal async Task<ComputerOcrResult> OcrAsync(
        string? sessionId,
        ComputerOcrRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "ocr", ct);
        await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            var raw = await _backend.CaptureAsync(
                request.MonitorIndex,
                request.WindowId,
                request.ActivateWindow,
                request.Region,
                exec.Token).ConfigureAwait(false);

            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, request.Section, request.Grid);
            var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
            var effectiveBounds = new ComputerRect
            {
                X = raw.ScreenBounds.X + localCrop.X,
                Y = raw.ScreenBounds.Y + localCrop.Y,
                Width = localCrop.Width,
                Height = localCrop.Height
            };
            var png = ComputerUseImageProcessor.EncodePng(cropped, localCrop.Width, localCrop.Height);
            return await _ocr.RecognizeAsync(png, effectiveBounds, request.Language, request.Psm, exec.Token).ConfigureAwait(false);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    internal async Task<ComputerBatchResponse> ExecuteBatchAsync(
        string? sessionId,
        ComputerBatchRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, ct).ConfigureAwait(false);
        if (request.Actions.Count > 40)
        {
            throw new ArgumentException("At most 40 chained actions are allowed per computer_batch call.");
        }

        using var exec = BeginExecution(sessionId, state, string.Create(CultureInfo.InvariantCulture, $"batch ({request.Actions.Count} actions)"), ct);
        var totalSw = Stopwatch.StartNew();
        var stepResults = new List<ComputerBatchStepResult>(request.Actions.Count);
        var mcpImages = new List<ComputerMcpImagePayload>();
        var stoppedEarly = false;

        await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            ComputerWindowInfo? scopedWindow = null;
            if (!string.IsNullOrWhiteSpace(request.WindowId))
            {
                if (request.ActivateWindow)
                {
                    scopedWindow = await _backend.ActivateWindowAsync(request.WindowId, restore: true, maximize: false, bounds: null, exec.Token).ConfigureAwait(false);
                }
                else
                {
                    var list = await _backend.ListWindowsAsync(null, null, includeMinimized: true, exec.Token).ConfigureAwait(false);
                    scopedWindow = list.Windows.FirstOrDefault(w => string.Equals(w.Id, request.WindowId.Trim(), StringComparison.OrdinalIgnoreCase));
                }
            }

            for (var i = 0; i < request.Actions.Count; i++)
            {
                exec.Token.ThrowIfCancellationRequested();
                var step = request.Actions[i];
                var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();
                var stepSw = Stopwatch.StartNew();
                var stepResult = new ComputerBatchStepResult { Index = i, Action = action };
                UpdateLastAction(sessionId, state, string.Create(CultureInfo.InvariantCulture, $"step {i + 1}/{request.Actions.Count}: {action}"));

                try
                {
                    var effectiveWindowId = !string.IsNullOrWhiteSpace(step.WindowId) ? step.WindowId : request.WindowId;
                    var offsetX = 0;
                    var offsetY = 0;
                    if (!string.IsNullOrWhiteSpace(effectiveWindowId))
                    {
                        var win = scopedWindow is not null && string.Equals(scopedWindow.Id, effectiveWindowId.Trim(), StringComparison.OrdinalIgnoreCase)
                            ? scopedWindow
                            : (await _backend.ListWindowsAsync(null, null, includeMinimized: true, exec.Token).ConfigureAwait(false))
                                .Windows.FirstOrDefault(w => string.Equals(w.Id, effectiveWindowId.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (win is not null)
                        {
                            offsetX = win.Bounds.X;
                            offsetY = win.Bounds.Y;
                        }
                    }

                    switch (action)
                    {
                        case "wait":
                        {
                            var ms = Math.Clamp(step.Ms ?? step.DelayMs ?? 250, 10, 30000);
                            await Task.Delay(ms, exec.Token).ConfigureAwait(false);
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Waited {ms}ms");
                            break;
                        }

                        case "activate_window":
                        {
                            var targetWinId = effectiveWindowId;
                            if (string.IsNullOrWhiteSpace(targetWinId) &&
                                (!string.IsNullOrWhiteSpace(step.TitleContains) || !string.IsNullOrWhiteSpace(step.ProcessName)))
                            {
                                var found = await WaitForMatchingWindowAsync(
                                    step.TitleContains,
                                    step.ProcessName,
                                    Math.Clamp(step.WaitTimeoutMs ?? 3000, 100, 30000),
                                    exec.Token).ConfigureAwait(false);
                                targetWinId = found?.Id;
                            }
                            if (string.IsNullOrWhiteSpace(targetWinId))
                            {
                                throw new ArgumentException("activate_window requires windowId, titleContains, or processName.");
                            }
                            var activated = await _backend.ActivateWindowAsync(targetWinId, step.Restore, step.Maximize, step.Bounds, exec.Token).ConfigureAwait(false);
                            if (activated is not null)
                            {
                                scopedWindow = activated;
                                stepResult.Detail = $"Activated '{activated.Title}' ({activated.Id})";
                            }
                            else
                            {
                                stepResult.Detail = $"Activated {targetWinId}";
                            }
                            break;
                        }

                        case "launch_app":
                        {
                            if (string.IsNullOrWhiteSpace(step.Command))
                            {
                                throw new ArgumentException("launch_app requires command.");
                            }
                            await _backend.LaunchAppAsync(step.Command, step.Arguments, step.WorkingDirectory, exec.Token).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(step.TitleContains) || !string.IsNullOrWhiteSpace(step.ProcessName))
                            {
                                var found = await WaitForMatchingWindowAsync(
                                    step.TitleContains,
                                    step.ProcessName,
                                    Math.Clamp(step.WaitTimeoutMs ?? 5000, 200, 30000),
                                    exec.Token).ConfigureAwait(false);
                                if (found is not null)
                                {
                                    var activated = await _backend.ActivateWindowAsync(found.Id, restore: true, maximize: step.Maximize, bounds: step.Bounds, exec.Token).ConfigureAwait(false);
                                    scopedWindow = activated ?? found;
                                    stepResult.Detail = $"Launched '{step.Command}' and focused '{scopedWindow.Title}' ({scopedWindow.Id})";
                                }
                                else
                                {
                                    stepResult.Detail = $"Launched '{step.Command}' (matching window not found within timeout)";
                                }
                            }
                            else
                            {
                                stepResult.Detail = $"Launched '{step.Command}'";
                            }
                            break;
                        }

                        case "ocr":
                        {
                            var raw = await _backend.CaptureAsync(
                                step.MonitorIndex ?? request.MonitorIndex,
                                effectiveWindowId,
                                activateFirst: false,
                                step.Region ?? request.Region,
                                exec.Token).ConfigureAwait(false);
                            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, step.Section ?? request.Section, step.Grid ?? request.Grid);
                            var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
                            var bounds = new ComputerRect
                            {
                                X = raw.ScreenBounds.X + localCrop.X,
                                Y = raw.ScreenBounds.Y + localCrop.Y,
                                Width = localCrop.Width,
                                Height = localCrop.Height
                            };
                            var png = ComputerUseImageProcessor.EncodePng(cropped, localCrop.Width, localCrop.Height);
                            var ocrRes = await _ocr.RecognizeAsync(png, bounds, step.OcrLanguage, step.OcrPsm, exec.Token).ConfigureAwait(false);
                            stepResult.Ocr = ocrRes;
                            if (!string.IsNullOrWhiteSpace(ocrRes.Error))
                            {
                                throw new InvalidOperationException(ocrRes.Error);
                            }
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"OCR recognized {ocrRes.Words.Count} words in {ocrRes.Lines.Count} lines");
                            break;
                        }

                        case "click_text":
                        {
                            if (string.IsNullOrWhiteSpace(step.Text))
                            {
                                throw new ArgumentException("click_text requires text.");
                            }
                            var raw = await _backend.CaptureAsync(
                                step.MonitorIndex ?? request.MonitorIndex,
                                effectiveWindowId,
                                activateFirst: false,
                                step.Region ?? request.Region,
                                exec.Token).ConfigureAwait(false);
                            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, step.Section ?? request.Section, step.Grid ?? request.Grid);
                            var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
                            var bounds = new ComputerRect
                            {
                                X = raw.ScreenBounds.X + localCrop.X,
                                Y = raw.ScreenBounds.Y + localCrop.Y,
                                Width = localCrop.Width,
                                Height = localCrop.Height
                            };
                            var png = ComputerUseImageProcessor.EncodePng(cropped, localCrop.Width, localCrop.Height);
                            var ocrRes = await _ocr.RecognizeAsync(png, bounds, step.OcrLanguage, step.OcrPsm, exec.Token).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(ocrRes.Error))
                            {
                                throw new InvalidOperationException(ocrRes.Error);
                            }

                            var match = ComputerUseOcrService.FindTextMatch(ocrRes, step.Text, step.MatchMode, step.Occurrence ?? 1)
                                ?? throw new InvalidOperationException($"OCR text '{step.Text}' was not found on screen.");

                            var clickStep = new ComputerActionStep
                            {
                                Action = "click",
                                Button = step.Button ?? "left",
                                Clicks = step.Clicks ?? 1,
                                Modifiers = step.Modifiers
                            };
                            await _backend.ExecuteInputStepAsync(clickStep, match.CenterX, match.CenterY, null, null, exec.Token).ConfigureAwait(false);
                            stepResult.MatchedText = match.MatchedText;
                            stepResult.ClickedX = match.CenterX;
                            stepResult.ClickedY = match.CenterY;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Clicked '{match.MatchedText}' at ({match.CenterX}, {match.CenterY})");
                            break;
                        }

                        case "capture":
                        {
                            var cap = await CaptureInternalAsync(
                                sessionId,
                                step.MonitorIndex ?? request.MonitorIndex,
                                effectiveWindowId,
                                activateFirst: false,
                                step.Region ?? request.Region,
                                step.Section ?? request.Section,
                                step.Grid ?? request.Grid,
                                request.Format,
                                request.Quality,
                                request.MaxDimension,
                                request.ReturnImage,
                                runOcr: false,
                                step.OcrLanguage,
                                step.OcrPsm,
                                exec.Token).ConfigureAwait(false);
                            if (cap.McpImages is { Count: > 0 })
                            {
                                mcpImages.AddRange(cap.McpImages);
                                cap.McpImages = null;
                            }
                            stepResult.Capture = cap;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Captured {cap.Width}x{cap.Height}");
                            break;
                        }

                        default:
                        {
                            var isDrag = string.Equals(action, "drag", StringComparison.Ordinal);
                            int? sx = isDrag
                                ? (step.FromX.HasValue ? step.FromX.Value + offsetX : null)
                                : (step.X.HasValue ? step.X.Value + offsetX : null);
                            int? sy = isDrag
                                ? (step.FromY.HasValue ? step.FromY.Value + offsetY : null)
                                : (step.Y.HasValue ? step.Y.Value + offsetY : null);
                            int? tx = step.ToX.HasValue ? step.ToX.Value + offsetX : null;
                            int? ty = step.ToY.HasValue ? step.ToY.Value + offsetY : null;

                            await _backend.ExecuteInputStepAsync(step, sx, sy, tx, ty, exec.Token).ConfigureAwait(false);
                            stepResult.ClickedX = sx;
                            stepResult.ClickedY = sy;
                            stepResult.Detail = action switch
                            {
                                "hotkey" => $"Sent hotkey {step.Keys}",
                                "text_input" => string.Create(CultureInfo.InvariantCulture, $"Typed {step.Text?.Length ?? 0} chars"),
                                "drag" => string.Create(CultureInfo.InvariantCulture, $"Dragged ({sx},{sy}) -> ({tx},{ty})"),
                                "mousewheel" => string.Create(CultureInfo.InvariantCulture, $"Scrolled dx={step.DeltaX ?? 0}, dy={step.DeltaY ?? 0}"),
                                _ => sx.HasValue && sy.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{action} at ({sx},{sy})") : action
                            };
                            break;
                        }
                    }

                    stepResult.Success = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stepResult.Success = false;
                    stepResult.Error = ex.Message;
                }
                finally
                {
                    stepSw.Stop();
                    stepResult.ElapsedMs = stepSw.ElapsedMilliseconds;
                    stepResults.Add(stepResult);
                }

                if (!stepResult.Success && request.StopOnError)
                {
                    stoppedEarly = true;
                    break;
                }

                if (step.DelayMs is > 0)
                {
                    await Task.Delay(Math.Clamp(step.DelayMs.Value, 1, 30000), exec.Token).ConfigureAwait(false);
                }
            }

            ComputerCaptureResult? finalCapture = null;
            ComputerOcrResult? finalOcr = null;
            if (request.CaptureAfter)
            {
                finalCapture = await CaptureInternalAsync(
                    sessionId,
                    request.MonitorIndex,
                    request.WindowId ?? scopedWindow?.Id,
                    activateFirst: false,
                    request.Region,
                    request.Section,
                    request.Grid,
                    request.Format,
                    request.Quality,
                    request.MaxDimension,
                    request.ReturnImage,
                    request.OcrAfter,
                    null,
                    null,
                    exec.Token).ConfigureAwait(false);
                finalOcr = finalCapture.Ocr;
                if (finalCapture.McpImages is { Count: > 0 })
                {
                    mcpImages.AddRange(finalCapture.McpImages);
                    finalCapture.McpImages = null;
                }
            }

            totalSw.Stop();
            return new ComputerBatchResponse
            {
                SessionId = sessionId ?? string.Empty,
                Success = stepResults.All(static s => s.Success),
                StoppedEarly = stoppedEarly,
                TotalElapsedMs = totalSw.ElapsedMilliseconds,
                Steps = stepResults,
                Capture = finalCapture,
                Ocr = finalOcr,
                McpImages = mcpImages.Count > 0 ? mcpImages : null
            };
        }
        finally
        {
            _executionLock.Release();
        }
    }

    private async Task<ComputerCaptureResult> CaptureInternalAsync(
        string? sessionId,
        int? monitorIndex,
        string? windowId,
        bool activateFirst,
        ComputerRect? region,
        string? section,
        ComputerGridSpec? grid,
        string format,
        int quality,
        int maxDimension,
        bool returnImage,
        bool runOcr,
        string? ocrLanguage,
        int? ocrPsm,
        CancellationToken ct)
    {
        var raw = await _backend.CaptureAsync(monitorIndex, windowId, activateFirst, region, ct).ConfigureAwait(false);
        var encoded = ComputerUseImageProcessor.CropScaleAndEncode(
            raw.Rgba,
            raw.Width,
            raw.Height,
            raw.ScreenBounds,
            section,
            grid,
            maxDimension,
            format,
            quality);

        var ext = encoded.MimeType == "image/png" ? "png" : "jpg";
        var fileName = string.Create(CultureInfo.InvariantCulture, $"cu-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.{ext}");
        var filePath = Path.Combine(_captureDir, fileName);
        await File.WriteAllBytesAsync(filePath, encoded.Bytes, ct).ConfigureAwait(false);
        PruneOldCaptures();

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _pathAllowlist.RegisterPath(sessionId, filePath);
        }

        ComputerOcrResult? ocrResult = null;
        if (runOcr)
        {
            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, section, grid);
            var croppedRgba = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
            var pngForOcr = ComputerUseImageProcessor.EncodePng(croppedRgba, localCrop.Width, localCrop.Height);
            ocrResult = await _ocr.RecognizeAsync(pngForOcr, encoded.EffectiveBounds, ocrLanguage, ocrPsm, ct).ConfigureAwait(false);
        }

        var artifactUrl = $"/api/computer/captures/{Uri.EscapeDataString(fileName)}";
        return new ComputerCaptureResult
        {
            FilePath = filePath,
            ArtifactUrl = artifactUrl,
            MimeType = encoded.MimeType,
            Width = encoded.Width,
            Height = encoded.Height,
            OriginalWidth = encoded.OriginalWidth,
            OriginalHeight = encoded.OriginalHeight,
            ScaleX = Math.Round(encoded.ScaleX, 4),
            ScaleY = Math.Round(encoded.ScaleY, 4),
            CaptureBounds = encoded.EffectiveBounds,
            WindowId = raw.WindowId,
            WindowTitle = raw.WindowTitle,
            SectionLabel = encoded.SectionLabel,
            Ocr = ocrResult,
            McpImages = returnImage
                ? [new ComputerMcpImagePayload { Data = Convert.ToBase64String(encoded.Bytes), MimeType = encoded.MimeType }]
                : null
        };
    }

    internal string? ResolveCaptureFilePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains('/', StringComparison.Ordinal) ||
            fileName.Contains('\\', StringComparison.Ordinal) ||
            fileName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var full = Path.Combine(_captureDir, fileName);
        return File.Exists(full) ? full : null;
    }

    private async Task<ComputerWindowInfo?> WaitForMatchingWindowAsync(
        string? titleContains,
        string? processName,
        int timeoutMs,
        CancellationToken ct)
    {
        var titleAlts = string.IsNullOrWhiteSpace(titleContains)
            ? []
            : titleContains.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds <= timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var list = await _backend.ListWindowsAsync(null, processName, includeMinimized: true, ct).ConfigureAwait(false);
            foreach (var win in list.Windows)
            {
                if (titleAlts.Length == 0 ||
                    titleAlts.Any(alt => win.Title.Contains(alt, StringComparison.OrdinalIgnoreCase)))
                {
                    return win;
                }
            }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return null;
    }

    private async Task<SessionComputerState> EnsureAuthorizedAsync(string? sessionId, bool requireApproval, CancellationToken ct)
    {
        if (!IsGlobalEnabled)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_DISABLED",
                "Computer Use is disabled globally. Enable it in tlbx Settings → Security & Remote.");
        }

        var effectiveId = string.IsNullOrWhiteSpace(sessionId) ? "__operator__" : sessionId;
        var state = _sessions.GetOrAdd(effectiveId, static _ => new SessionComputerState());

        if (!requireApproval)
        {
            return state;
        }

        TaskCompletionSource<bool> waiter;
        bool needsBroadcast = false;
        lock (state.Sync)
        {
            if (string.Equals(state.ApprovalState, "approved", StringComparison.Ordinal))
            {
                return state;
            }

            if (state.ApprovalWaiter is null || state.ApprovalWaiter.Task.IsCompleted)
            {
                state.ApprovalWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            waiter = state.ApprovalWaiter;

            if (!string.Equals(state.ApprovalState, "pending", StringComparison.Ordinal))
            {
                state.ApprovalState = "pending";
                state.LastAction = "Awaiting user approval";
                state.UpdatedAt = DateTimeOffset.UtcNow;
                needsBroadcast = true;
            }
        }

        if (needsBroadcast && !string.IsNullOrWhiteSpace(sessionId))
        {
            BroadcastState(sessionId, "pending", isExecuting: false, lastAction: "Awaiting user approval");
        }

        if (_approvalWaitTimeout <= TimeSpan.Zero)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_APPROVAL_REQUIRED",
                $"Computer Use requires explicit per-session approval from the user in the tlbx UI banner above the prompt box (session {effectiveId}).");
        }

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(_approvalWaitTimeout);
            var approved = await waiter.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            if (!approved || !IsGlobalEnabled)
            {
                throw new ComputerUseAccessException(
                    "TLBX_COMPUTER_APPROVAL_DENIED",
                    $"Computer Use approval was denied or revoked by the user for session {effectiveId}.");
            }
            return state;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_APPROVAL_REQUIRED",
                $"Timed out waiting for Computer Use approval in the tlbx UI banner above the prompt box (session {effectiveId}).");
        }
    }

    private ExecutionScope BeginExecution(string? sessionId, SessionComputerState state, string actionLabel, CancellationToken callerCt)
    {
        return new ExecutionScope(this, sessionId, state, actionLabel, callerCt);
    }

    private void UpdateLastAction(string? sessionId, SessionComputerState state, string label)
    {
        lock (state.Sync)
        {
            state.LastAction = label;
            state.UpdatedAt = DateTimeOffset.UtcNow;
        }
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            BroadcastState(sessionId, state.ApprovalState, isExecuting: true, lastAction: label);
        }
    }

    private ComputerSessionStateMessage CancelAndRevoke(string sessionId, SessionComputerState state, bool broadcast)
    {
        TaskCompletionSource<bool>? waiter;
        lock (state.Sync)
        {
            waiter = state.ApprovalWaiter;
            state.ApprovalWaiter = null;
            try { state.ActiveCts?.Cancel(); } catch { }
            state.ApprovalState = "unapproved";
            state.IsExecuting = false;
            state.LastAction = "Killed by user";
            state.UpdatedAt = DateTimeOffset.UtcNow;
        }
        waiter?.TrySetResult(false);
        _backend.ReleaseAllInput();
        if (broadcast)
        {
            return BroadcastState(sessionId, IsGlobalEnabled ? "unapproved" : "disabled", isExecuting: false, lastAction: "Killed by user");
        }
        return new ComputerSessionStateMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            SessionId = sessionId,
            ApprovalState = IsGlobalEnabled ? "unapproved" : "disabled",
            IsExecuting = false,
            LastAction = "Killed by user",
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private ComputerSessionStateMessage BroadcastState(string sessionId, string approvalState, bool isExecuting, string? lastAction)
    {
        var msg = new ComputerSessionStateMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            SessionId = sessionId,
            ApprovalState = IsGlobalEnabled ? approvalState : "disabled",
            IsExecuting = isExecuting,
            LastAction = lastAction,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        OnStateChanged?.Invoke(msg);
        return msg;
    }

    private void PruneOldCaptures()
    {
        try
        {
            var files = new DirectoryInfo(_captureDir)
                .GetFiles("cu-*.*")
                .OrderByDescending(static f => f.CreationTimeUtc)
                .Skip(40)
                .ToList();
            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    private sealed class SessionComputerState
    {
        public readonly Lock Sync = new();
        public string ApprovalState = "unapproved";
        public bool IsExecuting;
        public string? LastAction;
        public DateTimeOffset UpdatedAt = DateTimeOffset.UtcNow;
        public CancellationTokenSource? ActiveCts;
        public TaskCompletionSource<bool>? ApprovalWaiter;
    }

    private sealed class ExecutionScope : IDisposable
    {
        private readonly ComputerUseService _owner;
        private readonly string? _sessionId;
        private readonly SessionComputerState _state;
        private readonly CancellationTokenSource _cts;

        public ExecutionScope(
            ComputerUseService owner,
            string? sessionId,
            SessionComputerState state,
            string actionLabel,
            CancellationToken callerCt)
        {
            _owner = owner;
            _sessionId = sessionId;
            _state = state;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
            lock (_state.Sync)
            {
                _state.ActiveCts = _cts;
                _state.IsExecuting = true;
                _state.LastAction = actionLabel;
                _state.UpdatedAt = DateTimeOffset.UtcNow;
            }
            if (!string.IsNullOrWhiteSpace(_sessionId))
            {
                _owner.BroadcastState(_sessionId, _state.ApprovalState, isExecuting: true, lastAction: actionLabel);
            }
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            string approvalState;
            string? lastAction;
            lock (_state.Sync)
            {
                if (ReferenceEquals(_state.ActiveCts, _cts))
                {
                    _state.ActiveCts = null;
                }
                _state.IsExecuting = false;
                _state.UpdatedAt = DateTimeOffset.UtcNow;
                approvalState = _state.ApprovalState;
                lastAction = _state.LastAction;
            }
            _cts.Dispose();
            if (!string.IsNullOrWhiteSpace(_sessionId))
            {
                _owner.BroadcastState(_sessionId, approvalState, isExecuting: false, lastAction: lastAction);
            }
        }
    }
}
