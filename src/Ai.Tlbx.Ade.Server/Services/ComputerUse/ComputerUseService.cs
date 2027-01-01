using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed class ComputerUseAccessException(string errorCode, string message) : Exception(message)
{
    internal string ErrorCode { get; } = errorCode;
}

public sealed partial class ComputerUseService : IDisposable
{
    internal const int MaxActions = 40;
    private static readonly string[] ProtectedWindowTokens =
    [
        "1password", "bitwarden", "keepass", "keepassxc", "dashlane", "lastpass",
        "nordpass", "proton pass", "enpass", "roboform", "keychain access",
        "credential manager", "anmeldeinformationen", "windows security",
        "windows-sicherheit", "user account control", "benutzerkontensteuerung",
        "online-banking", "onlinebanking", "sparkasse", "volksbank",
        "commerzbank", "deutsche bank", "dkb", "ing-diba", "paypal"
    ];

    private readonly SettingsService _settingsService;
    private readonly SecretVault? _secretVault;
#pragma warning disable IDISP008 // Ownership is tracked explicitly via _ownsBackend
    private readonly IComputerUseBackend _backend;
#pragma warning restore IDISP008
    private readonly bool _ownsBackend;
    private readonly ComputerUseOcrService _ocr = new();
    private readonly TimeSpan _approvalWaitTimeout;

    private readonly ConcurrentDictionary<string, SessionComputerState> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    internal event Action<ComputerSessionStateMessage>? OnStateChanged;

    public ComputerUseService(
        SettingsService settingsService,
        SecretVault? secretVault = null)
        : this(settingsService, CreatePlatformBackend(settingsService), TimeSpan.FromMinutes(2), ownsBackend: true, secretVault: secretVault)
    {
    }

    internal ComputerUseService(
        SettingsService settingsService,
        IComputerUseBackend backend,
        TimeSpan? approvalWaitTimeout = null,
        bool ownsBackend = false,
        SecretVault? secretVault = null)
    {
        _settingsService = settingsService;
        _secretVault = secretVault;
        _backend = backend;
        _ownsBackend = ownsBackend;
        _approvalWaitTimeout = approvalWaitTimeout ?? TimeSpan.FromMinutes(2);
        _backend.OnGlobalKillHotkey += HandleGlobalKillHotkey;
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
        _backend.OnGlobalKillHotkey -= HandleGlobalKillHotkey;
        if (_ownsBackend && _backend is IDisposable disposableBackend)
        {
            disposableBackend.Dispose();
        }
        foreach (var state in _sessions.Values)
        {
            IComputerUseBackend? remote = null;
            lock (state.Sync)
            {
                state.ResetVision();
                remote = state.RemoteBackend;
                state.RemoteBackend = null;
                state.RemoteTarget = null;
                state.RemoteBridgeToken = null;
            }
            DisposeRemoteBackend(remote);
        }
        _ocr.Dispose();
        _executionLock.Dispose();
    }

    internal bool IsGlobalEnabled => _settingsService.Load().ComputerUseEnabled;

    internal static bool IsProtectedWindow(string? title, string? processName)
    {
        var t = title ?? string.Empty;
        var p = processName ?? string.Empty;
        foreach (var token in ProtectedWindowTokens)
        {
            if (t.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                p.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void HandleGlobalKillHotkey()
    {
        foreach (var (sessionId, state) in _sessions)
        {
            bool shouldKill;
            lock (state.Sync)
            {
                shouldKill = state.IsExecuting ||
                    string.Equals(state.ApprovalState, "approved", StringComparison.Ordinal) ||
                    string.Equals(state.ApprovalState, "pending", StringComparison.Ordinal);
            }
            if (shouldKill)
            {
                CancelAndRevoke(sessionId, state, broadcast: true, reason: "Killed via Ctrl+Alt+Esc");
            }
        }
    }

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

    internal ComputerSessionSnapshotMessage GetSnapshot(
        IEnumerable<string> validSessionIds,
        Func<string, string?>? labelResolver = null)
    {
        var validSet = validSessionIds.ToHashSet(StringComparer.Ordinal);
        foreach (var key in _sessions.Keys)
        {
            if (!validSet.Contains(key))
            {
                if (_sessions.TryRemove(key, out var removed))
                {
                    IComputerUseBackend? remote = null;
                    lock (removed.Sync)
                    {
                        removed.ResetVision();
                        remote = removed.RemoteBackend;
                        removed.RemoteBackend = null;
                        removed.RemoteTarget = null;
                        removed.RemoteBridgeToken = null;
                    }
                    DisposeRemoteBackend(remote);
                }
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
                    ActionCount = state.ActionCount,
                    RequestText = state.RequestText,
                    PreferredMonitorIndex = state.PreferredMonitorIndex,
                    ProtectSensitiveWindows = state.ProtectSensitiveWindows,
                    RemoteTarget = state.RemoteTarget,
                    RemoteConnected = state.RemoteBackend is not null,
                    PendingSecretRequest = state.PendingSecretRequest,
                    UpdatedAt = state.UpdatedAt,
                    SessionLabel = labelResolver?.Invoke(sessionId)
                });
            }
        }

        SyncKillHotkey();
        return new ComputerSessionSnapshotMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            Items = items
        };
    }

    internal ComputerSessionStateMessage RequestSessionApproval(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("sessionId is required.");
        }

        if (!IsGlobalEnabled)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_DISABLED",
                "Computer Use is disabled globally. Enable it in tlbx Settings → Security & Remote first.");
        }

        var state = _sessions.GetOrAdd(sessionId, static _ => new SessionComputerState());
        string approvalState;
        bool isExecuting;
        string? lastAction;
        int? preferredMonitor;
        bool protectSensitive;
        lock (state.Sync)
        {
            if (state.ApprovalState != "approved")
            {
                state.ApprovalState = "pending";
                state.LastAction = "Approval requested";
                state.RequestText ??= "Allow desktop access for this session";
                state.UpdatedAt = DateTimeOffset.UtcNow;
            }
            approvalState = state.ApprovalState;
            isExecuting = state.IsExecuting;
            lastAction = state.LastAction;
            preferredMonitor = state.PreferredMonitorIndex;
            protectSensitive = state.ProtectSensitiveWindows;
        }

        return BroadcastState(
            sessionId,
            approvalState,
            isExecuting,
            lastAction,
            preferredMonitor,
            protectSensitive);
    }

    internal ComputerSessionStateMessage SetSessionApproval(
        string sessionId,
        bool approved,
        int? preferredMonitorIndex = null,
        bool? protectSensitiveWindows = null)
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
        int? effectiveMonitor;
        bool effectiveProtect;
        TaskCompletionSource<bool>? waiter;
        TaskCompletionSource<bool>? secretWaiter = null;
        IComputerUseBackend? disposedRemote = null;
        lock (state.Sync)
        {
            waiter = state.ApprovalWaiter;
            state.RequestText = null;
            state.ApprovalWaiter = null;
            if (!approved)
            {
                secretWaiter = state.SecretApprovalWaiter;
                state.SecretApprovalWaiter = null;
                state.PendingSecretRequest = null;
                state.ApprovedSecrets.Clear();
                state.LastApprovedSecretName = null;
                state.ResetVision();
                disposedRemote = state.RemoteBackend;
                state.RemoteBackend = null;
                state.RemoteTarget = null;
                state.RemoteBridgeToken = null;
                state.ApprovalState = "unapproved";
                state.IsExecuting = false;
                state.LastAction = "Approval revoked";
            }
            else
            {
                state.ApprovalState = "approved";
                state.PreferredMonitorIndex = preferredMonitorIndex;
                state.ProtectSensitiveWindows = protectSensitiveWindows ?? true;
                state.LastAction = preferredMonitorIndex is { } mIdx
                    ? string.Create(CultureInfo.InvariantCulture, $"Approved (Monitor {mIdx})")
                    : "Approved by user";
            }
            state.UpdatedAt = DateTimeOffset.UtcNow;
            approvalState = state.ApprovalState;
            isExecuting = state.IsExecuting;
            lastAction = state.LastAction;
            effectiveMonitor = state.PreferredMonitorIndex;
            effectiveProtect = state.ProtectSensitiveWindows;
        }

        waiter?.TrySetResult(approved);
        secretWaiter?.TrySetResult(false);

        if (!approved)
        {
            if (disposedRemote is not null)
            {
                try { disposedRemote.ReleaseAllInput(); } catch { }
                DisposeRemoteBackend(disposedRemote);
            }
            _backend.ReleaseAllInput();
        }

        return BroadcastState(sessionId, approvalState, isExecuting, lastAction, effectiveMonitor, effectiveProtect);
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
        int? preferredMonitorIndex = null;
        var protectSensitiveWindows = true;

        ComputerRemoteTarget? remoteTarget = null;
        var remoteConnected = false;
        ComputerPendingSecretRequest? pendingSecretRequest = null;
        SessionComputerState? current = null;

        if (globalEnabled)
        {
            approvalState = "unapproved";
            if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var state))
            {
                current = state;
                lock (state.Sync)
                {
                    approvalState = state.ApprovalState;
                    isExecuting = state.IsExecuting;
                    lastAction = state.LastAction;
                    preferredMonitorIndex = state.PreferredMonitorIndex;
                    protectSensitiveWindows = state.ProtectSensitiveWindows;
                    remoteTarget = state.RemoteTarget;
                    remoteConnected = state.RemoteBackend is not null;
                    pendingSecretRequest = state.PendingSecretRequest;
                }
            }
        }

        var activeBackend = ResolveBackend(current);
        List<ComputerMonitorInfo> monitors = [];
        try
        {
            monitors = await activeBackend.GetMonitorsAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal in status probe
        }

        var tessPath = _ocr.FindTesseractPath();
        var hints = new List<string>();
        activeBackend.AddSetupHints(hints);
        if (string.IsNullOrEmpty(tessPath)) hints.Add("Install Tesseract for OCR.");
        return new ComputerStatusResponse
        {
            GlobalEnabled = globalEnabled,
            ApprovalState = approvalState,
            IsExecuting = isExecuting,
            LastAction = lastAction,
            PreferredMonitorIndex = preferredMonitorIndex,
            ProtectSensitiveWindows = protectSensitiveWindows,
            ActionCount = current is null ? 0 : Interlocked.Read(ref current.ActionCount),
            RequestText = current?.RequestText,
            RemoteTarget = remoteTarget,
            RemoteConnected = remoteConnected,
            PendingSecretRequest = pendingSecretRequest,
            KillHotkey = activeBackend.PlatformName switch
            {
                "vnc" or "rdp" => string.Empty,
                "linux-wayland" when activeBackend is LinuxComputerUseBackend linux => linux.KillHotkeyDescription,
                "linux-x11" when activeBackend is LinuxComputerUseBackend { KillHotkeyArmed: false } => string.Empty,
                "macos" when OperatingSystem.IsMacOS() && activeBackend is MacOsComputerUseBackend { KillHotkeyArmed: true } => "Ctrl+Option+Esc",
                "macos" => string.Empty,
                _ => "Ctrl+Alt+Esc"
            },
            Platform = activeBackend.PlatformName,
            SetupHints = hints.ToArray(),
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
        CancellationToken ct,
        string? reason = null)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "List desktop windows", reason, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "windows", ct);
        var backend = ResolveBackend(state);
        var response = await backend.ListWindowsAsync(titleContains, processName, includeMinimized, exec.Token).ConfigureAwait(false);
        foreach (var w in response.Windows)
        {
            w.IsProtected = IsProtectedWindow(w.Title, w.ProcessName);
        }
        return response;
    }

    internal async Task<ComputerUiTreeResponse> GetUiTreeAsync(
        string? sessionId,
        ComputerUiTreeRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Inspect controls and text in a window", request.Reason, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "ui_tree", ct);
        await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            var backend = ResolveBackend(state);
            await EnsureWindowNotProtectedAsync(state, backend, request.WindowId, exec.Token).ConfigureAwait(false);
            var nodes = await backend.GetUiTreeAsync(request.WindowId, request.MaxNodes, exec.Token).ConfigureAwait(false);
            lock (state.Sync)
            {
                state.LastUiNodes = nodes;
            }
            return new ComputerUiTreeResponse
            {
                Platform = backend.PlatformName,
                WindowId = request.WindowId,
                CompactTree = ComputerUseImageProcessor.FormatCompactUiTree(nodes),
                Nodes = nodes
            };
        }
        finally
        {
            _executionLock.Release();
        }
    }

    internal async Task<ComputerClipboardResponse> ClipboardAsync(
        string? sessionId,
        ComputerClipboardRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Access the clipboard", request.Reason, ct).ConfigureAwait(false);
        var action = (request.Action ?? "read").Trim().ToLowerInvariant();
        using var exec = BeginExecution(sessionId, state, $"clipboard_{action}", ct);
        await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            var backend = ResolveBackend(state);
            if (string.Equals(action, "write", StringComparison.Ordinal))
            {
                await backend.WriteClipboardTextAsync(request.Text ?? string.Empty, exec.Token).ConfigureAwait(false);
                return new ComputerClipboardResponse { Action = "write", Text = request.Text ?? string.Empty };
            }

            var text = await backend.ReadClipboardTextAsync(exec.Token).ConfigureAwait(false);
            return new ComputerClipboardResponse { Action = "read", Text = text };
        }
        finally
        {
            _executionLock.Release();
        }
    }

    internal async Task<ComputerCaptureResult> CaptureAsync(
        string? sessionId,
        ComputerCaptureRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Capture the screen", request.Reason, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "capture", ct);
        if (request.ActivateWindow) await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            return await CaptureInternalAsync(
                state,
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
                request.DrawCursor,
                request.DrawGrid,
                request.DrawMarks,
                exec.Token).ConfigureAwait(false);
        }
        finally
        {
            if (request.ActivateWindow) _executionLock.Release();
        }
    }

    internal async Task<ComputerOcrResult> OcrAsync(
        string? sessionId,
        ComputerOcrRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Read text from the screen", request.Reason, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "ocr", ct);
        if (request.ActivateWindow) await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            var backend = ResolveBackend(state);
            await EnsureWindowNotProtectedAsync(state, backend, request.WindowId, exec.Token).ConfigureAwait(false);
            var raw = await backend.CaptureAsync(
                request.MonitorIndex,
                request.WindowId,
                request.ActivateWindow,
                request.Region,
                exec.Token).ConfigureAwait(false);
            await RedactProtectedWindowsIfNeededAsync(state, backend, raw, request.WindowId, exec.Token).ConfigureAwait(false);

            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, request.Section, request.Grid);
            var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
            var effectiveBounds = new ComputerRect
            {
                X = raw.ScreenBounds.X + localCrop.X,
                Y = raw.ScreenBounds.Y + localCrop.Y,
                Width = localCrop.Width,
                Height = localCrop.Height
            };
            return await RunOcrOnRgbaAsync(cropped, localCrop.Width, localCrop.Height, effectiveBounds, request.Language, request.Psm, exec.Token).ConfigureAwait(false);
        }
        finally
        {
            if (request.ActivateWindow) _executionLock.Release();
        }
    }

    internal async Task<ComputerBatchResponse> ExecuteBatchAsync(
        string? sessionId,
        ComputerBatchRequest request,
        bool requireApproval,
        CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Control the desktop", request.Reason, ct).ConfigureAwait(false);
        if (request.Actions.Count > MaxActions)
        {
            throw new ArgumentException("At most 40 chained actions are allowed per computer_batch call.");
        }

        await EnsureBatchSecretsAuthorizedAsync(sessionId, state, request.Actions, request.Reason, requireApproval, ct).ConfigureAwait(false);

        int? preferredMonitorIndex;
        lock (state.Sync)
        {
            preferredMonitorIndex = state.PreferredMonitorIndex;
        }

        using var exec = BeginExecution(sessionId, state, string.Create(CultureInfo.InvariantCulture, $"batch ({request.Actions.Count} actions)"), ct, countAction: request.Actions.Count == 0);
        var totalSw = Stopwatch.StartNew();
        var stepResults = new List<ComputerBatchStepResult>(request.Actions.Count);
        var mcpImages = new List<ComputerMcpImagePayload>();
        var stoppedEarly = false;

        var shouldRestoreCursor = request.RestoreCursor ?? preferredMonitorIndex.HasValue;
        var shouldRestoreFocus = request.RestoreFocus;
        (int X, int Y)? savedCursor = null;
        string? savedFocusWindowId = null;
        var humanTakeoverDetected = false;

        var backend = ResolveBackend(state);
        await _executionLock.WaitAsync(exec.Token).ConfigureAwait(false);
        try
        {
            if (shouldRestoreCursor)
            {
                try { savedCursor = await backend.GetCursorPositionAsync(exec.Token).ConfigureAwait(false); } catch { }
            }
            if (shouldRestoreFocus)
            {
                try { savedFocusWindowId = await backend.GetFocusedWindowIdAsync(exec.Token).ConfigureAwait(false); } catch { }
            }

            ComputerWindowInfo? scopedWindow = null;
            string? scopedTitleQuery = null;
            string? scopedProcessQuery = null;
            if (!string.IsNullOrWhiteSpace(request.WindowId))
            {
                await EnsureWindowNotProtectedAsync(state, backend, request.WindowId, exec.Token).ConfigureAwait(false);
                if (request.ActivateWindow)
                {
                    scopedWindow = await backend.ActivateWindowAsync(request.WindowId, restore: true, maximize: false, bounds: null, exec.Token).ConfigureAwait(false);
                    if (scopedWindow is not null && BatchHasWriteActions(request.Actions))
                    {
                        scopedWindow = await MoveWindowToPreferredMonitorIfNeededAsync(backend, scopedWindow, preferredMonitorIndex, exec.Token).ConfigureAwait(false);
                    }
                }
                else
                {
                    var list = await backend.ListWindowsAsync(null, null, includeMinimized: true, exec.Token).ConfigureAwait(false);
                    scopedWindow = list.Windows.FirstOrDefault(w => string.Equals(w.Id, request.WindowId.Trim(), StringComparison.OrdinalIgnoreCase));
                }
            }

            RawScreenCapture? beforeCaptureRaw = null;
            if (request.OnlyChanged && request.CaptureAfter)
            {
                try
                {
                    beforeCaptureRaw = await backend.CaptureAsync(
                        request.MonitorIndex,
                        request.WindowId ?? scopedWindow?.Id,
                        activateFirst: false,
                        request.Region,
                        exec.Token).ConfigureAwait(false);
                }
                catch { }
            }

            List<ComputerUiNode> previousUiNodes;
            lock (state.Sync)
            {
                previousUiNodes = [.. state.LastUiNodes];
            }

            (int X, int Y)? lastAgentCursor = null;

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
                    if (lastAgentCursor is { } expectedCursor && IsPointerAction(action))
                    {
                        (int X, int Y) currentCursor;
                        try { currentCursor = await backend.GetCursorPositionAsync(exec.Token).ConfigureAwait(false); }
                        catch (NotSupportedException) { currentCursor = expectedCursor; }
                        if (Math.Abs(currentCursor.X - expectedCursor.X) > 80 || Math.Abs(currentCursor.Y - expectedCursor.Y) > 80)
                        {
                            humanTakeoverDetected = true;
                            throw new ComputerUseAccessException(
                                "TLBX_COMPUTER_HUMAN_TAKEOVER",
                                "Computer Use batch aborted because the physical mouse was moved by the user.");
                        }
                    }

                    var effectiveWindowId = !string.IsNullOrWhiteSpace(step.WindowId) ? step.WindowId : (scopedWindow?.Id ?? request.WindowId);
                    var offsetX = 0;
                    var offsetY = 0;
                    if (!string.IsNullOrWhiteSpace(effectiveWindowId))
                    {
                        await EnsureWindowNotProtectedAsync(state, backend, effectiveWindowId, exec.Token).ConfigureAwait(false);
                        var win = scopedWindow is not null && string.Equals(scopedWindow.Id, effectiveWindowId.Trim(), StringComparison.OrdinalIgnoreCase)
                            ? scopedWindow
                            : (await backend.ListWindowsAsync(null, null, includeMinimized: true, exec.Token).ConfigureAwait(false))
                                .Windows.FirstOrDefault(w => string.Equals(w.Id, effectiveWindowId.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (IsPointerAction(action) || action is "scroll_to_text" or "scroll_to_control")
                        {
                            if (win is null)
                                throw new InvalidOperationException("Scoped window unavailable. Refresh computer_windows.");
                            var bounds = win.Bounds;
                            void CheckPoint(int? x, int? y)
                            {
                                if (x < 0 || y < 0 || x >= bounds.Width || y >= bounds.Height)
                                    throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Point ({x},{y}) outside window {bounds.Width}x{bounds.Height}. Use window-relative pixels."));
                            }
                            CheckPoint(step.X, step.Y);
                            if (action == "drag")
                            {
                                CheckPoint(step.FromX, step.FromY);
                                CheckPoint(step.ToX, step.ToY);
                            }
                            if (action == "draw_path" && step.Points is not null)
                                foreach (var point in step.Points)
                                {
                                    if (point is not { Length: >= 2 }) throw new ArgumentException("Expected [x,y].");
                                    CheckPoint(point[0], point[1]);
                                }
                        }
                        if (win is not null)
                        {
                            offsetX = win.Bounds.X;
                            offsetY = win.Bounds.Y;
                        }
                    }

                    if (action is "text_input" or "secret_input" or "hotkey" && !string.IsNullOrWhiteSpace(effectiveWindowId) &&
                        !string.Equals(effectiveWindowId, await backend.GetFocusedWindowIdAsync(exec.Token).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Target lost focus. Refresh computer_windows before typing.");

                    switch (action)
                    {
                        case "click_anchor":
                        {
                            var hit = await ResolveAnchorAsync(state, effectiveWindowId, request.Frame,
                                step.Text ?? throw new ArgumentException("Anchor required."), exec.Token).ConfigureAwait(false);
                            await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "click" },
                                hit.CenterX, hit.CenterY, null, null, exec.Token).ConfigureAwait(false);
                            lastAgentCursor = (hit.CenterX, hit.CenterY);
                            stepResult.ClickedX = hit.CenterX;
                            stepResult.ClickedY = hit.CenterY;
                            break;
                        }
                        case "expect":
                        case "stable":
                            await WaitForObservationAsync(state, effectiveWindowId, step.MonitorIndex ?? request.MonitorIndex,
                                step, step.Region ?? request.Region, exec.Token).ConfigureAwait(false);
                            break;

                        case "wait":
                        {
                            var ms = Math.Clamp(step.Ms ?? step.DelayMs ?? step.DurationMs ?? 250, 10, 30000);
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
                                    backend,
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
                            await EnsureWindowNotProtectedAsync(state, backend, targetWinId, exec.Token).ConfigureAwait(false);
                            var activated = await backend.ActivateWindowAsync(targetWinId, step.Restore, step.Maximize, step.Bounds, exec.Token).ConfigureAwait(false);
                            if (activated is not null)
                            {
                                if (step.Bounds is null)
                                {
                                    activated = await MoveWindowToPreferredMonitorIfNeededAsync(backend, activated, preferredMonitorIndex, exec.Token).ConfigureAwait(false);
                                }
                                scopedWindow = activated;
                                if (!string.IsNullOrWhiteSpace(step.TitleContains)) scopedTitleQuery = step.TitleContains;
                                if (!string.IsNullOrWhiteSpace(step.ProcessName) || !string.IsNullOrWhiteSpace(activated.ProcessName))
                                {
                                    scopedProcessQuery = step.ProcessName ?? activated.ProcessName;
                                }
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
                            await backend.LaunchAppAsync(step.Command, step.Arguments, step.WorkingDirectory, exec.Token).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(step.TitleContains) || !string.IsNullOrWhiteSpace(step.ProcessName))
                            {
                                var found = await WaitForMatchingWindowAsync(
                                    backend,
                                    step.TitleContains,
                                    step.ProcessName,
                                    Math.Clamp(step.WaitTimeoutMs ?? 5000, 200, 30000),
                                    exec.Token).ConfigureAwait(false);
                                if (found is not null)
                                {
                                    await EnsureWindowNotProtectedAsync(state, backend, found.Id, exec.Token).ConfigureAwait(false);
                                    var activated = await backend.ActivateWindowAsync(found.Id, restore: true, maximize: step.Maximize, bounds: step.Bounds, exec.Token).ConfigureAwait(false);
                                    scopedWindow = activated ?? found;
                                    scopedTitleQuery = step.TitleContains;
                                    scopedProcessQuery = step.ProcessName ?? scopedWindow.ProcessName;
                                    if (step.Bounds is null)
                                    {
                                        scopedWindow = await MoveWindowToPreferredMonitorIfNeededAsync(backend, scopedWindow, preferredMonitorIndex, exec.Token).ConfigureAwait(false);
                                    }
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

                        case "ui_tree":
                        {
                            var nodes = await backend.GetUiTreeAsync(effectiveWindowId, 60, exec.Token).ConfigureAwait(false);
                            lock (state.Sync)
                            {
                                state.LastUiNodes = nodes;
                            }
                            stepResult.UiNodes = nodes;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Found {nodes.Count} interactive UI nodes");
                            break;
                        }

                        case "click_mark":
                        {
                            var mark = step.Mark ?? throw new ArgumentException("click_mark requires mark (1-based index from ui_tree or drawMarks capture).");
                            List<ComputerUiNode> nodes;
                            lock (state.Sync)
                            {
                                nodes = [.. state.LastUiNodes];
                            }
                            if (nodes.Count == 0)
                            {
                                nodes = await backend.GetUiTreeAsync(effectiveWindowId, 60, exec.Token).ConfigureAwait(false);
                                lock (state.Sync)
                                {
                                    state.LastUiNodes = nodes;
                                }
                            }
                            var node = nodes.FirstOrDefault(n => n.Mark == mark)
                                ?? throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"UI mark #{mark} not found (available: 1..{nodes.Count})."));

                            if (step.PreferNoCursor && node.CanInvoke)
                            {
                                var invoked = await backend.InvokeUiNodeAsync(effectiveWindowId, node, exec.Token).ConfigureAwait(false);
                                if (invoked)
                                {
                                    stepResult.MatchedText = node.Name;
                                    stepResult.ClickedX = node.CenterX;
                                    stepResult.ClickedY = node.CenterY;
                                    stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Invoked mark #{mark} '{node.Name}' via UI Automation (cursor-less)");
                                    break;
                                }
                            }

                            var clickStep = new ComputerActionStep
                            {
                                Action = "click",
                                Button = step.Button ?? "left",
                                Clicks = step.Clicks ?? 1,
                                Modifiers = step.Modifiers
                            };
                            await backend.ExecuteInputStepAsync(clickStep, node.CenterX, node.CenterY, null, null, exec.Token).ConfigureAwait(false);
                            lastAgentCursor = (node.CenterX, node.CenterY);
                            stepResult.MatchedText = node.Name;
                            stepResult.ClickedX = node.CenterX;
                            stepResult.ClickedY = node.CenterY;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Clicked mark #{mark} '{node.Name}' at ({node.CenterX}, {node.CenterY})");
                            break;
                        }

                        case "clipboard_read":
                        {
                            var text = await backend.ReadClipboardTextAsync(exec.Token).ConfigureAwait(false);
                            stepResult.ClipboardText = text;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Read {text.Length} chars from clipboard");
                            break;
                        }

                        case "clipboard_write":
                        {
                            var text = step.Text ?? string.Empty;
                            await backend.WriteClipboardTextAsync(text, exec.Token).ConfigureAwait(false);
                            stepResult.ClipboardText = text;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Wrote {text.Length} chars to clipboard");
                            break;
                        }

                        case "ocr":
                        {
                            var raw = await backend.CaptureAsync(
                                step.MonitorIndex ?? request.MonitorIndex,
                                effectiveWindowId,
                                activateFirst: false,
                                step.Region ?? request.Region,
                                exec.Token).ConfigureAwait(false);
                            await RedactProtectedWindowsIfNeededAsync(state, backend, raw, effectiveWindowId, exec.Token).ConfigureAwait(false);
                            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, step.Section ?? request.Section, step.Grid ?? request.Grid);
                            var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
                            var bounds = new ComputerRect
                            {
                                X = raw.ScreenBounds.X + localCrop.X,
                                Y = raw.ScreenBounds.Y + localCrop.Y,
                                Width = localCrop.Width,
                                Height = localCrop.Height
                            };
                            var ocrRes = await RunOcrOnRgbaAsync(cropped, localCrop.Width, localCrop.Height, bounds, step.OcrLanguage, step.OcrPsm, exec.Token).ConfigureAwait(false);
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
                            var raw = await backend.CaptureAsync(
                                step.MonitorIndex ?? request.MonitorIndex,
                                effectiveWindowId,
                                activateFirst: false,
                                step.Region ?? request.Region,
                                exec.Token).ConfigureAwait(false);
                            await RedactProtectedWindowsIfNeededAsync(state, backend, raw, effectiveWindowId, exec.Token).ConfigureAwait(false);
                            var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, step.Section ?? request.Section, step.Grid ?? request.Grid);
                            var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
                            var bounds = new ComputerRect
                            {
                                X = raw.ScreenBounds.X + localCrop.X,
                                Y = raw.ScreenBounds.Y + localCrop.Y,
                                Width = localCrop.Width,
                                Height = localCrop.Height
                            };
                            var ocrRes = await RunOcrOnRgbaAsync(cropped, localCrop.Width, localCrop.Height, bounds, step.OcrLanguage, step.OcrPsm, exec.Token).ConfigureAwait(false);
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
                            await backend.ExecuteInputStepAsync(clickStep, match.CenterX, match.CenterY, null, null, exec.Token).ConfigureAwait(false);
                            lastAgentCursor = (match.CenterX, match.CenterY);
                            stepResult.MatchedText = match.MatchedText;
                            stepResult.ClickedX = match.CenterX;
                            stepResult.ClickedY = match.CenterY;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Clicked '{match.MatchedText}' at ({match.CenterX}, {match.CenterY})");
                            break;
                        }

                        case "wait_for_text":
                        {
                            if (string.IsNullOrWhiteSpace(step.Text))
                            {
                                throw new ArgumentException("wait_for_text requires text.");
                            }
                            var timeoutMs = Math.Clamp(step.WaitTimeoutMs ?? 5000, 200, 30000);
                            var waitSw = Stopwatch.StartNew();
                            (int CenterX, int CenterY, string MatchedText)? foundMatch = null;
                            var conditionMet = false;
                            while (waitSw.ElapsedMilliseconds <= timeoutMs)
                            {
                                exec.Token.ThrowIfCancellationRequested();
                                var raw = await backend.CaptureAsync(
                                    step.MonitorIndex ?? request.MonitorIndex,
                                    effectiveWindowId,
                                    activateFirst: false,
                                    step.Region ?? request.Region,
                                    exec.Token).ConfigureAwait(false);
                                await RedactProtectedWindowsIfNeededAsync(state, backend, raw, effectiveWindowId, exec.Token).ConfigureAwait(false);
                                var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, step.Section ?? request.Section, step.Grid ?? request.Grid);
                                var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
                                var bounds = new ComputerRect
                                {
                                    X = raw.ScreenBounds.X + localCrop.X,
                                    Y = raw.ScreenBounds.Y + localCrop.Y,
                                    Width = localCrop.Width,
                                    Height = localCrop.Height
                                };
                                var ocrRes = await RunOcrOnRgbaAsync(cropped, localCrop.Width, localCrop.Height, bounds, step.OcrLanguage, step.OcrPsm, exec.Token).ConfigureAwait(false);
                                foundMatch = ComputerUseOcrService.FindTextMatch(ocrRes, step.Text, step.MatchMode, step.Occurrence ?? 1);
                                conditionMet = step.Invert ? foundMatch is null : foundMatch is not null;
                                if (conditionMet)
                                {
                                    break;
                                }
                                await Task.Delay(250, exec.Token).ConfigureAwait(false);
                            }

                            if (!conditionMet)
                            {
                                throw new InvalidOperationException(step.Invert
                                    ? $"Timed out waiting for text '{step.Text}' to disappear."
                                    : $"Timed out waiting for text '{step.Text}' to appear.");
                            }

                            stepResult.MatchedText = foundMatch?.MatchedText;
                            stepResult.Detail = step.Invert
                                ? string.Create(CultureInfo.InvariantCulture, $"Text '{step.Text}' disappeared after {waitSw.ElapsedMilliseconds}ms")
                                : string.Create(CultureInfo.InvariantCulture, $"Found '{foundMatch?.MatchedText}' after {waitSw.ElapsedMilliseconds}ms");
                            break;
                        }

                        case "wait_for_screen_change":
                        {
                            var timeoutMs = Math.Clamp(step.WaitTimeoutMs ?? 5000, 200, 30000);
                            var waitSw = Stopwatch.StartNew();
                            var initialRaw = await backend.CaptureAsync(
                                step.MonitorIndex ?? request.MonitorIndex,
                                effectiveWindowId,
                                activateFirst: false,
                                step.Region ?? request.Region,
                                exec.Token).ConfigureAwait(false);
                            var initialHash = ComputerUseImageProcessor.ComputeFrameHash(initialRaw.Rgba);
                            var changed = false;

                            while (waitSw.ElapsedMilliseconds <= timeoutMs)
                            {
                                await Task.Delay(200, exec.Token).ConfigureAwait(false);
                                var nextRaw = await backend.CaptureAsync(
                                    step.MonitorIndex ?? request.MonitorIndex,
                                    effectiveWindowId,
                                    activateFirst: false,
                                    step.Region ?? request.Region,
                                    exec.Token).ConfigureAwait(false);
                                if (ComputerUseImageProcessor.ComputeFrameHash(nextRaw.Rgba) != initialHash)
                                {
                                    changed = true;
                                    break;
                                }
                            }

                            if (!changed)
                            {
                                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Screen did not change within {timeoutMs}ms."));
                            }
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Screen changed after {waitSw.ElapsedMilliseconds}ms");
                            break;
                        }

                        case "capture":
                        {
                            var cap = await CaptureInternalAsync(
                                state,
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
                                step.DrawCursor,
                                step.DrawGrid,
                                step.DrawMarks,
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

                        case "text_input":
                        {
                            var text = step.Text ?? string.Empty;
                            var mode = (step.Mode ?? "auto").Trim().ToLowerInvariant();
                            // Windows / VNC / RDP Unicode input avoids racing clipboard restoration in busy editors.
                            // Keep multiline paste to avoid emitting Enter in the target application.
                            var direct = backend.PlatformName is "windows" or "vnc" or "rdp" && text.Length <= 256 && !text.AsSpan().ContainsAny('\n', '\r');
                            if (mode == "paste" || (mode != "type" && text.Length > 40 && !direct))
                            {
                                await PasteTextViaClipboardAsync(backend, text, step.PressEnter, exec.Token).ConfigureAwait(false);
                                stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Sent paste shortcut for {text.Length} chars");
                            }
                            else
                            {
                                await backend.ExecuteInputStepAsync(step, null, null, null, null, exec.Token).ConfigureAwait(false);
                                stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Sent {text.Length} chars");
                            }
                            break;
                        }

                        case "secret_input":
                        {
                            var (entryName, fieldName, secretValue) = ResolveSecretInputValue(step.SecretRef);
                            // Always type secrets directly via keystrokes (never clipboard) so values are never left on the clipboard or echoed.
                            var directStep = new ComputerActionStep
                            {
                                Action = "text_input",
                                Text = secretValue,
                                Mode = "type",
                                PressEnter = step.PressEnter
                            };
                            await backend.ExecuteInputStepAsync(directStep, null, null, null, null, exec.Token).ConfigureAwait(false);
                            stepResult.Detail = step.PressEnter
                                ? $"Typed secret ({entryName}/{fieldName}) + Enter"
                                : $"Typed secret ({entryName}/{fieldName})";
                            break;
                        }

                        case "click_control":
                        {
                            var node = await FindUiControlAsync(
                                backend,
                                effectiveWindowId,
                                step.NameContains ?? step.Text,
                                step.AutomationId,
                                step.ControlType,
                                step.WaitTimeoutMs ?? 0,
                                exec.Token).ConfigureAwait(false)
                                ?? throw new InvalidOperationException($"UI control '{step.NameContains ?? step.AutomationId ?? step.ControlType}' was not found.");

                            if (step.PreferNoCursor && node.CanInvoke)
                            {
                                var invoked = await backend.InvokeUiNodeAsync(effectiveWindowId, node, exec.Token).ConfigureAwait(false);
                                if (invoked)
                                {
                                    stepResult.MatchedText = node.Name;
                                    stepResult.ClickedX = node.CenterX;
                                    stepResult.ClickedY = node.CenterY;
                                    stepResult.Detail = $"Invoked control '{node.Name}' ({node.ControlType}) cursor-less";
                                    break;
                                }
                            }

                            var clickStep = new ComputerActionStep
                            {
                                Action = "click",
                                Button = step.Button ?? "left",
                                Clicks = step.Clicks ?? 1,
                                Modifiers = step.Modifiers
                            };
                            await backend.ExecuteInputStepAsync(clickStep, node.CenterX, node.CenterY, null, null, exec.Token).ConfigureAwait(false);
                            lastAgentCursor = (node.CenterX, node.CenterY);
                            stepResult.MatchedText = node.Name;
                            stepResult.ClickedX = node.CenterX;
                            stepResult.ClickedY = node.CenterY;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Clicked control '{node.Name}' at ({node.CenterX}, {node.CenterY})");
                            break;
                        }

                        case "fill_control":
                        {
                            var node = await FindUiControlAsync(
                                backend,
                                effectiveWindowId,
                                step.NameContains,
                                step.AutomationId,
                                step.ControlType,
                                step.WaitTimeoutMs ?? 0,
                                exec.Token).ConfigureAwait(false)
                                ?? throw new InvalidOperationException($"UI control '{step.NameContains ?? step.AutomationId ?? step.ControlType}' was not found.");

                            var textVal = step.Text ?? string.Empty;
                            var setDirectly = false;
                            if (step.PreferNoCursor && node.CanSetValue)
                            {
                                setDirectly = await backend.SetUiNodeValueAsync(effectiveWindowId, node, textVal, exec.Token).ConfigureAwait(false);
                            }

                            if (!setDirectly)
                            {
                                await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "click" }, node.CenterX, node.CenterY, null, null, exec.Token).ConfigureAwait(false);
                                lastAgentCursor = (node.CenterX, node.CenterY);
                                var selectAll = string.Equals(backend.PlatformName, "macos", StringComparison.Ordinal) ? "Cmd+A" : "Ctrl+A";
                                await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "hotkey", Keys = selectAll }, null, null, null, null, exec.Token).ConfigureAwait(false);
                                await PasteTextViaClipboardAsync(backend, textVal, step.PressEnter, exec.Token).ConfigureAwait(false);
                            }
                            else if (step.PressEnter)
                            {
                                await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "hotkey", Keys = "Enter" }, null, null, null, null, exec.Token).ConfigureAwait(false);
                            }

                            stepResult.MatchedText = node.Name;
                            stepResult.ClickedX = node.CenterX;
                            stepResult.ClickedY = node.CenterY;
                            stepResult.Detail = setDirectly
                                ? $"Set '{node.Name}' value via UIA ValuePattern (cursor-less)"
                                : $"Sent click + paste to '{node.Name}'";
                            break;
                        }

                        case "read_control":
                        {
                            var node = await FindUiControlAsync(
                                backend,
                                effectiveWindowId,
                                step.NameContains,
                                step.AutomationId,
                                step.ControlType,
                                step.WaitTimeoutMs ?? 0,
                                exec.Token).ConfigureAwait(false)
                                ?? throw new InvalidOperationException($"UI control '{step.NameContains ?? step.AutomationId ?? step.ControlType}' was not found.");

                            var val = !string.IsNullOrWhiteSpace(node.Value) ? node.Value : node.Name;
                            stepResult.MatchedText = val;
                            stepResult.Detail = $"Read '{node.AutomationId ?? node.Name}': {val}";
                            break;
                        }

                        case "scroll_to_control":
                        {
                            var maxScrolls = Math.Clamp(step.MaxScrolls ?? 8, 1, 25);
                            var dy = step.DeltaY ?? -5;
                            ComputerUiNode? foundNode = null;
                            for (var attempt = 0; attempt <= maxScrolls; attempt++)
                            {
                                exec.Token.ThrowIfCancellationRequested();
                                foundNode = await FindUiControlAsync(backend, effectiveWindowId, step.NameContains ?? step.Text, step.AutomationId, step.ControlType, 0, exec.Token).ConfigureAwait(false);
                                if (foundNode is not null) break;
                                if (attempt < maxScrolls)
                                {
                                    await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "mousewheel", DeltaY = dy }, step.X.HasValue ? step.X.Value + offsetX : null, step.Y.HasValue ? step.Y.Value + offsetY : null, null, null, exec.Token).ConfigureAwait(false);
                                    await Task.Delay(180, exec.Token).ConfigureAwait(false);
                                }
                            }
                            if (foundNode is null)
                            {
                                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Control '{step.NameContains ?? step.AutomationId}' not found after {maxScrolls} scrolls."));
                            }
                            if (step.ClickAfter)
                            {
                                var invoked = step.PreferNoCursor && foundNode.CanInvoke && await backend.InvokeUiNodeAsync(effectiveWindowId, foundNode, exec.Token).ConfigureAwait(false);
                                if (!invoked)
                                {
                                    await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "click" }, foundNode.CenterX, foundNode.CenterY, null, null, exec.Token).ConfigureAwait(false);
                                    lastAgentCursor = (foundNode.CenterX, foundNode.CenterY);
                                }
                            }
                            stepResult.MatchedText = foundNode.Name;
                            stepResult.ClickedX = foundNode.CenterX;
                            stepResult.ClickedY = foundNode.CenterY;
                            stepResult.Detail = $"Scrolled to control '{foundNode.Name}'" + (step.ClickAfter ? " and clicked" : string.Empty);
                            break;
                        }

                        case "scroll_to_text":
                        {
                            if (string.IsNullOrWhiteSpace(step.Text))
                            {
                                throw new ArgumentException("scroll_to_text requires text.");
                            }
                            var maxScrolls = Math.Clamp(step.MaxScrolls ?? 8, 1, 25);
                            var dy = step.DeltaY ?? -5;
                            (int CenterX, int CenterY, string MatchedText)? foundText = null;
                            for (var attempt = 0; attempt <= maxScrolls; attempt++)
                            {
                                exec.Token.ThrowIfCancellationRequested();
                                var raw = await backend.CaptureAsync(step.MonitorIndex ?? request.MonitorIndex, effectiveWindowId, activateFirst: false, step.Region ?? request.Region, exec.Token).ConfigureAwait(false);
                                await RedactProtectedWindowsIfNeededAsync(state, backend, raw, effectiveWindowId, exec.Token).ConfigureAwait(false);
                                var (localCrop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, step.Section ?? request.Section, step.Grid ?? request.Grid);
                                var cropped = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, localCrop);
                                var bounds = new ComputerRect { X = raw.ScreenBounds.X + localCrop.X, Y = raw.ScreenBounds.Y + localCrop.Y, Width = localCrop.Width, Height = localCrop.Height };
                                var ocrRes = await RunOcrOnRgbaAsync(cropped, localCrop.Width, localCrop.Height, bounds, step.OcrLanguage, step.OcrPsm, exec.Token).ConfigureAwait(false);
                                foundText = ComputerUseOcrService.FindTextMatch(ocrRes, step.Text, step.MatchMode, step.Occurrence ?? 1);
                                if (foundText is not null) break;
                                if (attempt < maxScrolls)
                                {
                                    await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "mousewheel", DeltaY = dy }, step.X.HasValue ? step.X.Value + offsetX : null, step.Y.HasValue ? step.Y.Value + offsetY : null, null, null, exec.Token).ConfigureAwait(false);
                                    await Task.Delay(200, exec.Token).ConfigureAwait(false);
                                }
                            }
                            if (foundText is null)
                            {
                                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Text '{step.Text}' not found after {maxScrolls} scrolls."));
                            }
                            if (step.ClickAfter)
                            {
                                await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "click" }, foundText.Value.CenterX, foundText.Value.CenterY, null, null, exec.Token).ConfigureAwait(false);
                                lastAgentCursor = (foundText.Value.CenterX, foundText.Value.CenterY);
                            }
                            stepResult.MatchedText = foundText.Value.MatchedText;
                            stepResult.ClickedX = foundText.Value.CenterX;
                            stepResult.ClickedY = foundText.Value.CenterY;
                            stepResult.Detail = $"Scrolled to text '{foundText.Value.MatchedText}'" + (step.ClickAfter ? " and clicked" : string.Empty);
                            break;
                        }

                        case "window_action":
                        {
                            var op = (step.WindowOp ?? "wait_for_window").Trim().ToLowerInvariant();
                            if (string.Equals(op, "wait_for_window", StringComparison.Ordinal))
                            {
                                var found = await WaitForMatchingWindowAsync(
                                    backend,
                                    step.TitleContains,
                                    step.ProcessName,
                                    Math.Clamp(step.WaitTimeoutMs ?? 5000, 100, 30000),
                                    exec.Token).ConfigureAwait(false)
                                    ?? throw new InvalidOperationException($"Timed out waiting for window '{step.TitleContains ?? step.ProcessName}'.");
                                await EnsureWindowNotProtectedAsync(state, backend, found.Id, exec.Token).ConfigureAwait(false);
                                scopedWindow = await backend.ActivateWindowAsync(found.Id, restore: true, maximize: step.Maximize, bounds: step.Bounds, exec.Token).ConfigureAwait(false) ?? found;
                                stepResult.Detail = $"Window '{scopedWindow.Title}' ({scopedWindow.Id}) appeared and activated";
                            }
                            else
                            {
                                if (string.IsNullOrWhiteSpace(effectiveWindowId))
                                {
                                    throw new ArgumentException($"window_action '{op}' requires windowId or an active scoped window.");
                                }
                                var ok = await backend.WindowActionAsync(effectiveWindowId, op, exec.Token).ConfigureAwait(false);
                                stepResult.Detail = ok ? $"window_action '{op}' applied to {effectiveWindowId}" : $"window_action '{op}' had no effect on {effectiveWindowId}";
                            }
                            break;
                        }

                        case "draw_path":
                        {
                            if (step.Points is null || step.Points.Count < 2)
                            {
                                throw new ArgumentException("draw_path requires at least 2 points [[x,y],...].");
                            }
                            await backend.ExecuteInputStepAsync(step, offsetX, offsetY, null, null, exec.Token).ConfigureAwait(false);
                            var lastPt = step.Points[^1];
                            lastAgentCursor = (lastPt[0] + offsetX, lastPt[1] + offsetY);
                            stepResult.ClickedX = lastPt[0] + offsetX;
                            stepResult.ClickedY = lastPt[1] + offsetY;
                            stepResult.Detail = string.Create(CultureInfo.InvariantCulture, $"Drew polyline with {step.Points.Count} points");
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

                            await backend.ExecuteInputStepAsync(step, sx, sy, tx, ty, exec.Token).ConfigureAwait(false);
                            if (isDrag && tx.HasValue && ty.HasValue)
                            {
                                lastAgentCursor = (tx.Value, ty.Value);
                            }
                            else if (sx.HasValue && sy.HasValue && IsPointerAction(action))
                            {
                                lastAgentCursor = (sx.Value, sy.Value);
                            }

                            stepResult.ClickedX = sx;
                            stepResult.ClickedY = sy;
                            stepResult.Detail = action switch
                            {
                                "hotkey" => $"Sent hotkey {step.Keys}",
                                "drag" => string.Create(CultureInfo.InvariantCulture, $"Dragged ({sx},{sy}) -> ({tx},{ty})"),
                                "mousewheel" => string.Create(CultureInfo.InvariantCulture, $"Scrolled dx={step.DeltaX ?? 0}, dy={step.DeltaY ?? 0}"),
                                _ => sx.HasValue && sy.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{action} at ({sx},{sy})") : action
                            };
                            break;
                        }
                    }

                    stepResult.Success = true;
                }
                catch (ComputerUseAccessException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (step.Optional)
                    {
                        stepResult.Success = true;
                        stepResult.Skipped = true;
                        stepResult.Detail = $"Optional step skipped: {ex.Message}";
                    }
                    else
                    {
                        stepResult.Success = false;
                        stepResult.Error = ex.Message;
                    }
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

            if (scopedWindow is not null && string.IsNullOrWhiteSpace(request.WindowId) && (request.CaptureAfter || request.UiTreeAfter))
            {
                var currentWins = await backend.ListWindowsAsync(null, null, includeMinimized: true, exec.Token).ConfigureAwait(false);
                var stillExists = currentWins.Windows.Any(w => string.Equals(w.Id, scopedWindow.Id, StringComparison.OrdinalIgnoreCase));
                if (!stillExists && (!string.IsNullOrWhiteSpace(scopedTitleQuery) || !string.IsNullOrWhiteSpace(scopedProcessQuery)))
                {
                    var replacement = await WaitForMatchingWindowAsync(backend, scopedTitleQuery, scopedProcessQuery, 2000, exec.Token).ConfigureAwait(false);
                    if (replacement is not null)
                    {
                        scopedWindow = replacement;
                    }
                }
            }

            ComputerCaptureResult? finalCapture = null;
            ComputerOcrResult? finalOcr = null;
            if (request.CaptureAfter || (request.CaptureOnFailure && stoppedEarly))
            {
                finalCapture = await CaptureInternalAsync(
                    state,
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
                    drawCursor: request.DrawCursor,
                    drawGrid: request.DrawGrid,
                    drawMarks: request.DrawMarks,
                    exec.Token,
                    beforeCaptureRaw).ConfigureAwait(false);
                finalOcr = finalCapture.Ocr;
                if (finalCapture.McpImages is { Count: > 0 })
                {
                    mcpImages.AddRange(finalCapture.McpImages);
                    finalCapture.McpImages = null;
                }
            }

            List<ComputerUiNode>? finalUiNodes = null;
            string? finalCompactTree = null;
            if (request.UiTreeAfter)
            {
                var allNodes = await backend.GetUiTreeAsync(request.WindowId ?? scopedWindow?.Id, 80, exec.Token).ConfigureAwait(false);
                lock (state.Sync)
                {
                    state.LastUiNodes = allNodes;
                }
                if (request.UiTreeDiffOnly && previousUiNodes.Count > 0)
                {
                    var prevKeys = previousUiNodes
                        .Select(static n => $"{n.ControlType}|{n.AutomationId}|{n.Name}|{n.Value}")
                        .ToHashSet(StringComparer.Ordinal);
                    finalUiNodes = allNodes
                        .Where(n => !prevKeys.Contains($"{n.ControlType}|{n.AutomationId}|{n.Name}|{n.Value}"))
                        .ToList();
                }
                else
                {
                    finalUiNodes = allNodes;
                }
                finalCompactTree = ComputerUseImageProcessor.FormatCompactUiTree(finalUiNodes);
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
                CompactTree = finalCompactTree,
                UiNodes = finalUiNodes,
                McpImages = mcpImages.Count > 0 ? mcpImages : null
            };
        }
        finally
        {
            if (!humanTakeoverDetected && !exec.Token.IsCancellationRequested)
            {
                if (savedCursor is { } cur)
                {
                    try { await backend.SetCursorPositionAsync(cur.X, cur.Y, CancellationToken.None).ConfigureAwait(false); } catch { }
                }
                if (!string.IsNullOrWhiteSpace(savedFocusWindowId))
                {
                    try { await backend.ActivateWindowAsync(savedFocusWindowId, restore: false, maximize: false, bounds: null, CancellationToken.None).ConfigureAwait(false); } catch { }
                }
            }
            _executionLock.Release();
        }
    }

    private static bool IsPointerAction(string action) => action is
        "click" or "double_click" or "right_click" or "middle_click" or "move" or "drag" or "draw_path" or "mousewheel" or "click_text" or "click_mark" or "click_anchor";

    private static bool BatchHasWriteActions(List<ComputerActionStep> actions) =>
        actions.Any(static a =>
        {
            var act = (a.Action ?? string.Empty).Trim().ToLowerInvariant();
            return act is not ("capture" or "ocr" or "ui_tree" or "read_control" or "wait" or "wait_for_text" or "wait_for_screen_change" or "clipboard_read");
        });

    private async Task<ComputerUiNode?> FindUiControlAsync(
        IComputerUseBackend backend,
        string? windowId,
        string? nameContains,
        string? automationId,
        string? controlType,
        int waitTimeoutMs,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(nameContains) && string.IsNullOrWhiteSpace(automationId) && string.IsNullOrWhiteSpace(controlType))
        {
            throw new ArgumentException("Control action requires nameContains, automationId, or controlType.");
        }

        var nameAlts = string.IsNullOrWhiteSpace(nameContains)
            ? []
            : nameContains.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var timeout = Math.Clamp(waitTimeoutMs, 0, 30000);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var nodes = await backend.GetUiTreeAsync(windowId, 120, ct).ConfigureAwait(false);
            foreach (var n in nodes)
            {
                if (!string.IsNullOrWhiteSpace(controlType) &&
                    !string.Equals(n.ControlType, controlType.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(automationId) &&
                    (string.IsNullOrWhiteSpace(n.AutomationId) || !n.AutomationId.Contains(automationId.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (nameAlts.Length > 0 &&
                    !nameAlts.Any(alt => n.Name.Contains(alt, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(n.Value) && n.Value.Contains(alt, StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }
                return n;
            }

            if (timeout <= 0 || sw.ElapsedMilliseconds >= timeout)
            {
                return null;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    private async Task PasteTextViaClipboardAsync(IComputerUseBackend backend, string text, bool pressEnter, CancellationToken ct)
    {
        string? previousClip = null;
        try { previousClip = await backend.ReadClipboardTextAsync(ct).ConfigureAwait(false); } catch { }
        try
        {
            await backend.WriteClipboardTextAsync(text, ct).ConfigureAwait(false);
            var pasteKey = string.Equals(backend.PlatformName, "macos", StringComparison.Ordinal) ? "Cmd+V" : "Ctrl+V";
            await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "hotkey", Keys = pasteKey }, null, null, null, null, ct).ConfigureAwait(false);
            await Task.Delay(350, ct).ConfigureAwait(false);
            if (pressEnter)
            {
                await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "hotkey", Keys = "Enter" }, null, null, null, null, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (previousClip is not null)
            {
                try
                {
                    if (await backend.ReadClipboardTextAsync(CancellationToken.None).ConfigureAwait(false) == text)
                        await backend.WriteClipboardTextAsync(previousClip, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task EnsureWindowNotProtectedAsync(SessionComputerState state, IComputerUseBackend backend, string? windowId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(windowId)) return;
        bool protect;
        lock (state.Sync) { protect = state.ProtectSensitiveWindows; }
        if (!protect) return;

        var list = await backend.ListWindowsAsync(null, null, includeMinimized: true, ct).ConfigureAwait(false);
        var target = list.Windows.FirstOrDefault(w => string.Equals(w.Id, windowId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target is null) throw new InvalidOperationException("Window not found. Refresh computer_windows.");
        if (IsProtectedWindow(target.Title, target.ProcessName))
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_WINDOW_PROTECTED",
                $"Target window '{target.Title}' ({target.ProcessName}) is blocked by the sensitive-window filter. Uncheck 'Protect sensitive windows' in the session approval bar to allow access.");
        }
    }

    private async Task RedactProtectedWindowsIfNeededAsync(SessionComputerState state, IComputerUseBackend backend, RawScreenCapture raw, string? windowId, CancellationToken ct)
    {
        if (backend is VncComputerUseBackend or RdpComputerUseBackend) return;
        if (!string.IsNullOrWhiteSpace(windowId) && OperatingSystem.IsWindows()) return;
        bool protect;
        lock (state.Sync) { protect = state.ProtectSensitiveWindows; }
        if (!protect) return;

        try
        {
            var list = await backend.ListWindowsAsync(null, null, includeMinimized: false, ct).ConfigureAwait(false);
            var protectedRects = list.Windows
                .Where(static w => !w.IsMinimized && IsProtectedWindow(w.Title, w.ProcessName))
                .Select(static w => w.Bounds)
                .ToList();
            if (protectedRects.Exists(static r => r.Width <= 0 || r.Height <= 0))
                throw new InvalidOperationException("Protected window geometry unavailable.");
            if (protectedRects.Count > 0)
            {
                ComputerUseImageProcessor.RedactRects(raw.Rgba, raw.Width, raw.Height, raw.ScreenBounds, protectedRects);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ComputerUseAccessException("TLBX_COMPUTER_REDACTION_UNAVAILABLE", "Cannot verify sensitive windows. Capture withheld.");
        }
    }

    private async Task<ComputerWindowInfo> MoveWindowToPreferredMonitorIfNeededAsync(
        IComputerUseBackend backend,
        ComputerWindowInfo win,
        int? preferredMonitorIndex,
        CancellationToken ct)
    {
        if (preferredMonitorIndex is not { } prefIdx || win.MonitorIndex == prefIdx)
        {
            return win;
        }

        try
        {
            var monitors = await backend.GetMonitorsAsync(ct).ConfigureAwait(false);
            var targetMon = monitors.FirstOrDefault(m => m.Index == prefIdx);
            if (targetMon is null)
            {
                return win;
            }

            var work = targetMon.WorkArea.Width > 0 && targetMon.WorkArea.Height > 0
                ? targetMon.WorkArea
                : targetMon.Bounds;
            var width = Math.Clamp(win.Bounds.Width > 100 ? win.Bounds.Width : (int)(work.Width * 0.75), 320, Math.Max(320, work.Width));
            var height = Math.Clamp(win.Bounds.Height > 100 ? win.Bounds.Height : (int)(work.Height * 0.75), 240, Math.Max(240, work.Height));
            var destBounds = new ComputerRect
            {
                X = work.X + Math.Max(0, (work.Width - width) / 2),
                Y = work.Y + Math.Max(0, (work.Height - height) / 2),
                Width = width,
                Height = height
            };

            var moved = await backend.ActivateWindowAsync(win.Id, restore: true, maximize: false, bounds: destBounds, ct).ConfigureAwait(false);
            if (win.IsMaximized)
            {
                moved = await backend.ActivateWindowAsync(win.Id, restore: false, maximize: true, bounds: null, ct).ConfigureAwait(false);
            }
            return moved ?? win;
        }
        catch
        {
            return win;
        }
    }

    private async Task<ComputerOcrResult> RunOcrOnRgbaAsync(
        byte[] rgba,
        int width,
        int height,
        ComputerRect effectiveBounds,
        string? language,
        int? psm,
        CancellationToken ct)
    {
        var (processed, procW, procH, scale) = ComputerUseImageProcessor.PreprocessForOcr(rgba, width, height);
        var ocr = await _ocr.RecognizeRgbaAsync(processed, procW, procH, effectiveBounds, language, psm, ct).ConfigureAwait(false);
        if (scale > 1)
        {
            foreach (var word in ocr.Words)
            {
                RescaleRect(word.Bounds, effectiveBounds, scale);
                word.CenterX = word.Bounds.X + (word.Bounds.Width / 2);
                word.CenterY = word.Bounds.Y + (word.Bounds.Height / 2);
            }
            foreach (var line in ocr.Lines)
            {
                RescaleRect(line.Bounds, effectiveBounds, scale);
                line.CenterX = line.Bounds.X + (line.Bounds.Width / 2);
                line.CenterY = line.Bounds.Y + (line.Bounds.Height / 2);
            }
        }
        return ocr;
    }

    private static void RescaleRect(ComputerRect rect, ComputerRect origin, double scale)
    {
        var relX = (int)Math.Round((rect.X - origin.X) / scale);
        var relY = (int)Math.Round((rect.Y - origin.Y) / scale);
        rect.X = origin.X + relX;
        rect.Y = origin.Y + relY;
        rect.Width = Math.Max(1, (int)Math.Round(rect.Width / scale));
        rect.Height = Math.Max(1, (int)Math.Round(rect.Height / scale));
    }

    private async Task<ComputerCaptureResult> CaptureInternalAsync(
        SessionComputerState state,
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
        bool drawCursor,
        bool drawGrid,
        bool drawMarks,
        CancellationToken ct,
        RawScreenCapture? diffBeforeRaw = null)
    {
        var backend = ResolveBackend(state);
        await EnsureWindowNotProtectedAsync(state, backend, windowId, ct).ConfigureAwait(false);
        var raw = await backend.CaptureAsync(monitorIndex, windowId, activateFirst, region, ct).ConfigureAwait(false);
        await RedactProtectedWindowsIfNeededAsync(state, backend, raw, windowId, ct).ConfigureAwait(false);

        if (diffBeforeRaw is not null &&
            diffBeforeRaw.Width == raw.Width &&
            diffBeforeRaw.Height == raw.Height &&
            string.IsNullOrWhiteSpace(section) &&
            grid is null)
        {
            var diffRect = ComputerUseImageProcessor.ComputeChangedBounds(diffBeforeRaw.Rgba, raw.Rgba, raw.Width, raw.Height);
            if (diffRect is not null)
            {
                var croppedRgba = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, diffRect);
                raw = new RawScreenCapture(
                    croppedRgba,
                    diffRect.Width,
                    diffRect.Height,
                    new ComputerRect
                    {
                        X = raw.ScreenBounds.X + diffRect.X,
                        Y = raw.ScreenBounds.Y + diffRect.Y,
                        Width = diffRect.Width,
                        Height = diffRect.Height
                    },
                    raw.WindowId,
                    raw.WindowTitle);
            }
        }

        Task<ComputerOcrResult>? ocrTask = null;
        if (runOcr)
        {
            var (crop, _) = ComputerUseImageProcessor.ResolveSectionCrop(raw.Width, raw.Height, section, grid);
            var pixels = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, crop);
            var bounds = new ComputerRect { X = raw.ScreenBounds.X + crop.X, Y = raw.ScreenBounds.Y + crop.Y, Width = crop.Width, Height = crop.Height };
            ocrTask = RunOcrOnRgbaAsync(pixels, crop.Width, crop.Height, bounds, ocrLanguage, ocrPsm, ct);
        }

        List<ComputerUiNode>? marks = null;
        if (drawMarks)
        {
            marks = await backend.GetUiTreeAsync(windowId, 60, ct).ConfigureAwait(false);
            lock (state.Sync)
            {
                state.LastUiNodes = marks;
            }
            ComputerUseImageProcessor.DrawSetOfMarks(raw.Rgba, raw.Width, raw.Height, raw.ScreenBounds, marks);
        }

        if (drawGrid)
        {
            ComputerUseImageProcessor.DrawGridOverlay(raw.Rgba, raw.Width, raw.Height, 6, 4);
        }

        if (drawCursor)
        {
            try
            {
                var (cx, cy) = await backend.GetCursorPositionAsync(ct).ConfigureAwait(false);
                ComputerUseImageProcessor.DrawCursorCrosshair(raw.Rgba, raw.Width, raw.Height, cx - raw.ScreenBounds.X, cy - raw.ScreenBounds.Y);
            }
            catch { }
        }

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

        var ocrResult = ocrTask is null ? null : await ocrTask.ConfigureAwait(false);
        return new ComputerCaptureResult
        {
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
            Marks = marks,
            McpImages = returnImage
                ? [new ComputerMcpImagePayload { Data = Convert.ToBase64String(encoded.Bytes), MimeType = encoded.MimeType }]
                : null
        };
    }

    private async Task<ComputerWindowInfo?> WaitForMatchingWindowAsync(
        IComputerUseBackend backend,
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
            var list = await backend.ListWindowsAsync(null, processName, includeMinimized: true, ct).ConfigureAwait(false);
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

    private async Task<SessionComputerState> EnsureAuthorizedAsync(string? sessionId, bool requireApproval, string operation, string? reason, CancellationToken ct)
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
        int? preferredMonitor;
        bool protectSensitive;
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
                var purpose = reason?.Trim();
                state.RequestText = string.IsNullOrEmpty(purpose) ? operation
                    : purpose[..Math.Min(purpose.Length, 320)];
                state.UpdatedAt = DateTimeOffset.UtcNow;
                needsBroadcast = true;
            }
            preferredMonitor = state.PreferredMonitorIndex;
            protectSensitive = state.ProtectSensitiveWindows;
        }

        if (needsBroadcast && !string.IsNullOrWhiteSpace(sessionId))
        {
            BroadcastState(sessionId, "pending", isExecuting: false, lastAction: "Awaiting user approval", preferredMonitor, protectSensitive);
        }

        if (_approvalWaitTimeout <= TimeSpan.Zero)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_APPROVAL_REQUIRED",
                $"Computer Use requires explicit per-session approval from the user in the tlbx sidebar under the requesting session (session {effectiveId}).");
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
                $"Timed out waiting for Computer Use approval in the tlbx sidebar under the requesting session (session {effectiveId}).");
        }
    }

    private ExecutionScope BeginExecution(string? sessionId, SessionComputerState state, string actionLabel, CancellationToken callerCt, bool countAction = true)
    {
        return new ExecutionScope(this, sessionId, state, actionLabel, countAction, callerCt);
    }

    private void UpdateLastAction(string? sessionId, SessionComputerState state, string label)
    {
        int? preferredMonitor;
        bool protectSensitive;
        lock (state.Sync)
        {
            state.ActionCount++;
            state.LastAction = label;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            preferredMonitor = state.PreferredMonitorIndex;
            protectSensitive = state.ProtectSensitiveWindows;
        }
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            BroadcastState(sessionId, state.ApprovalState, isExecuting: true, lastAction: label, preferredMonitor, protectSensitive);
        }
    }

    private ComputerSessionStateMessage CancelAndRevoke(string sessionId, SessionComputerState state, bool broadcast, string reason = "Killed by user")
    {
        TaskCompletionSource<bool>? waiter;
        TaskCompletionSource<bool>? secretWaiter;
        int? preferredMonitor;
        bool protectSensitive;
        IComputerUseBackend? disposedRemote;
        lock (state.Sync)
        {
            waiter = state.ApprovalWaiter;
            secretWaiter = state.SecretApprovalWaiter;
            state.RequestText = null;
            state.ApprovalWaiter = null;
            state.SecretApprovalWaiter = null;
            state.PendingSecretRequest = null;
            state.ApprovedSecrets.Clear();
            state.LastApprovedSecretName = null;
            state.ResetVision();
            disposedRemote = state.RemoteBackend;
            state.RemoteBackend = null;
            state.RemoteTarget = null;
            state.RemoteBridgeToken = null;
            state.ApprovalState = "unapproved";
            state.IsExecuting = false;
            state.LastAction = reason;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            preferredMonitor = state.PreferredMonitorIndex;
            protectSensitive = state.ProtectSensitiveWindows;
        }
        waiter?.TrySetResult(false);
        secretWaiter?.TrySetResult(false);
        if (disposedRemote is not null)
        {
            try { disposedRemote.ReleaseAllInput(); } catch { }
            DisposeRemoteBackend(disposedRemote);
        }
        _backend.ReleaseAllInput();
        if (broadcast)
        {
            return BroadcastState(sessionId, IsGlobalEnabled ? "unapproved" : "disabled", isExecuting: false, lastAction: reason, preferredMonitor, protectSensitive);
        }
        return new ComputerSessionStateMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            SessionId = sessionId,
            ApprovalState = IsGlobalEnabled ? "unapproved" : "disabled",
            IsExecuting = false,
            LastAction = reason,
            PreferredMonitorIndex = preferredMonitor,
            ProtectSensitiveWindows = protectSensitive,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private ComputerSessionStateMessage BroadcastState(
        string sessionId,
        string approvalState,
        bool isExecuting,
        string? lastAction,
        int? preferredMonitorIndex = null,
        bool protectSensitiveWindows = true)
    {
        _sessions.TryGetValue(sessionId, out var current);
        var msg = new ComputerSessionStateMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            SessionId = sessionId,
            ApprovalState = IsGlobalEnabled ? approvalState : "disabled",
            IsExecuting = isExecuting,
            LastAction = lastAction,
            PreferredMonitorIndex = preferredMonitorIndex,
            ProtectSensitiveWindows = protectSensitiveWindows,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        if (current is not null)
        {
            lock (current.Sync)
            {
                msg.ActionCount = current.ActionCount;
                msg.RequestText = current.RequestText;
                msg.RemoteTarget = current.RemoteTarget;
                msg.RemoteConnected = current.RemoteBackend is not null;
                msg.PendingSecretRequest = current.PendingSecretRequest;
            }
        }
        SyncKillHotkey();
        OnStateChanged?.Invoke(msg);
        return msg;
    }

    private void SyncKillHotkey()
    {
        if (!OperatingSystem.IsWindows())
            _backend.SetKillHotkeyEnabled(_sessions.Values.Any(static s => s.ApprovalState is "pending" or "approved"));
    }

    private sealed class SessionComputerState
    {
        public readonly Lock Sync = new();
        public string ApprovalState = "unapproved";
        public bool IsExecuting;
        public string? LastAction;
        public long ActionCount;
        public string? RequestText;
        public int? PreferredMonitorIndex;
        public bool ProtectSensitiveWindows = true;
        public ComputerRemoteTarget? RemoteTarget;
        public IComputerUseBackend? RemoteBackend;
        public string? RemoteBridgeToken;
        public readonly HashSet<string> ApprovedSecrets = new(StringComparer.Ordinal);
        public string? LastApprovedSecretName;
        public ComputerPendingSecretRequest? PendingSecretRequest;
        public TaskCompletionSource<bool>? SecretApprovalWaiter;
        public List<ComputerUiNode> LastUiNodes = [];
        public DateTimeOffset UpdatedAt = DateTimeOffset.UtcNow;
        public readonly HashSet<CancellationTokenSource> Active = [];
        public VisionFrame? Latest;
        public VisionWatch? Watch;
        public readonly Dictionary<string, VisionWatch> Runs = new(StringComparer.OrdinalIgnoreCase);

        public void ResetVision()
        {
            foreach (var cts in Active.ToArray()) cts.Cancel();
            Watch?.Cancel();
            Watch = null;
            foreach (var run in Runs.Values) run.Cancel();
            Runs.Clear();
            Latest = null;
            RequestText = null;
            LastUiNodes = [];
        }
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
            bool countAction,
            CancellationToken callerCt)
        {
            _owner = owner;
            _sessionId = sessionId;
            _state = state;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
            int? preferredMonitor;
            bool protectSensitive;
            lock (_state.Sync)
            {
                if (countAction) _state.ActionCount++;
                _state.Active.Add(_cts);
                _state.IsExecuting = true;
                _state.LastAction = actionLabel;
                _state.UpdatedAt = DateTimeOffset.UtcNow;
                preferredMonitor = _state.PreferredMonitorIndex;
                protectSensitive = _state.ProtectSensitiveWindows;
            }
            if (!string.IsNullOrWhiteSpace(_sessionId))
            {
                _owner.BroadcastState(_sessionId, _state.ApprovalState, isExecuting: true, lastAction: actionLabel, preferredMonitor, protectSensitive);
            }
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            string approvalState;
            string? lastAction;
            int? preferredMonitor;
            bool protectSensitive;
            lock (_state.Sync)
            {
                _state.Active.Remove(_cts);
                _state.IsExecuting = _state.Active.Count != 0;
                _state.UpdatedAt = DateTimeOffset.UtcNow;
                approvalState = _state.ApprovalState;
                lastAction = _state.LastAction;
                preferredMonitor = _state.PreferredMonitorIndex;
                protectSensitive = _state.ProtectSensitiveWindows;
            }
            _cts.Dispose();
            if (!string.IsNullOrWhiteSpace(_sessionId))
            {
                _owner.BroadcastState(_sessionId, approvalState, isExecuting: _state.IsExecuting, lastAction: lastAction, preferredMonitor, protectSensitive);
            }
        }
    }
}
