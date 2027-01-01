using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

public sealed class ComputerRect
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class ComputerMonitorInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }
    public ComputerRect Bounds { get; set; } = new();
    public ComputerRect WorkArea { get; set; } = new();
    public double ScaleFactor { get; set; } = 1.0;
}

public sealed class ComputerWindowInfo
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int Pid { get; set; }
    public string? ClassName { get; set; }
    public ComputerRect Bounds { get; set; } = new();
    public bool IsVisible { get; set; }
    public bool IsMinimized { get; set; }
    public bool IsMaximized { get; set; }
    public bool IsFocused { get; set; }
    public int MonitorIndex { get; set; }
    public int ZOrder { get; set; }
    public bool IsProtected { get; set; }
}

public sealed class ComputerUiNode
{
    public int Mark { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ControlType { get; set; } = string.Empty;
    public string? AutomationId { get; set; }
    public string? Value { get; set; }
    public ComputerRect Bounds { get; set; } = new();
    public int CenterX { get; set; }
    public int CenterY { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool CanInvoke { get; set; }
    public bool CanSetValue { get; set; }
}

public sealed class ComputerUiTreeRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public string? WindowId { get; set; }
    public int MaxNodes { get; set; } = 120;
}

public sealed class ComputerUiTreeResponse
{
    public string Platform { get; set; } = string.Empty;
    public string? WindowId { get; set; }
    public string? WindowTitle { get; set; }
    public string? CompactTree { get; set; }
    public List<ComputerUiNode> Nodes { get; set; } = [];
}

public sealed class ComputerClipboardRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    /// <summary>Action: read (default) or write.</summary>
    public string Action { get; set; } = "read";
    public string? Text { get; set; }
}

public sealed class ComputerClipboardResponse
{
    public string Action { get; set; } = "read";
    public string? Text { get; set; }
    public bool Success { get; set; }
}

public sealed class ComputerGridSpec
{
    /// <summary>Number of columns (1-8).</summary>
    public int Cols { get; set; } = 2;

    /// <summary>Number of rows (1-8).</summary>
    public int Rows { get; set; } = 2;

    /// <summary>1-based cell index left-to-right, top-to-bottom (optional if col/row are provided).</summary>
    public int? Cell { get; set; }

    /// <summary>1-based column index (optional if cell is provided).</summary>
    public int? Col { get; set; }

    /// <summary>1-based row index (optional if cell is provided).</summary>
    public int? Row { get; set; }
}

public sealed class ComputerMcpImagePayload
{
    public string Data { get; set; } = string.Empty;
    public string MimeType { get; set; } = "image/jpeg";
}

public sealed class ComputerCaptureRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public int? MonitorIndex { get; set; }
    public string? WindowId { get; set; }
    public bool ActivateWindow { get; set; }
    public ComputerRect? Region { get; set; }

    /// <summary>Named section: full, top-left, top-right, bottom-left, bottom-right, left, right, top, bottom, center.</summary>
    public string? Section { get; set; }

    /// <summary>Arbitrary grid subdivision (cols x rows, 1-based cell or col/row).</summary>
    public ComputerGridSpec? Grid { get; set; }

    /// <summary>Image format: jpeg (default) or png.</summary>
    public string Format { get; set; } = "jpeg";

    /// <summary>JPEG quality 30-100 (default 72).</summary>
    public int Quality { get; set; } = 72;

    /// <summary>Max width/height in pixels for token-efficient inline image (default 1024; 0 = original).</summary>
    public int MaxDimension { get; set; } = 1024;

    /// <summary>Return inline image bytes (default true). Captures are never saved.</summary>
    public bool ReturnImage { get; set; } = true;

    /// <summary>Optionally run Tesseract OCR on the captured area.</summary>
    public bool RunOcr { get; set; }

    /// <summary>Draw a red crosshair at cursorX/cursorY (or current cursor).</summary>
    public bool DrawCursor { get; set; }

    /// <summary>Draw a labeled coordinate/cell grid overlay (uses grid.cols x grid.rows or 3x3).</summary>
    public bool DrawGrid { get; set; }

    /// <summary>Draw numbered Set-of-Marks badges from the UI Automation tree and return marks.</summary>
    public bool DrawMarks { get; set; }

    public string? OcrLanguage { get; set; }
    public int? OcrPsm { get; set; }
}

public sealed class ComputerCaptureResult
{
    public string MimeType { get; set; } = "image/jpeg";
    public int Width { get; set; }
    public int Height { get; set; }
    public int OriginalWidth { get; set; }
    public int OriginalHeight { get; set; }
    public double ScaleX { get; set; } = 1.0;
    public double ScaleY { get; set; } = 1.0;
    public ComputerRect CaptureBounds { get; set; } = new();
    public string? WindowId { get; set; }
    public string? WindowTitle { get; set; }
    public string? SectionLabel { get; set; }
    public ComputerOcrResult? Ocr { get; set; }
    public List<ComputerUiNode>? Marks { get; set; }

    [JsonPropertyName("_mcpImages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ComputerMcpImagePayload>? McpImages { get; set; }
}

public sealed class ComputerOcrWord
{
    public string Text { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public int LineIndex { get; set; }
    public ComputerRect Bounds { get; set; } = new();
    public int CenterX { get; set; }
    public int CenterY { get; set; }
}

public sealed class ComputerOcrLine
{
    public string Text { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public ComputerRect Bounds { get; set; } = new();
    public int CenterX { get; set; }
    public int CenterY { get; set; }
}

public sealed class ComputerOcrRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public int? MonitorIndex { get; set; }
    public string? WindowId { get; set; }
    public bool ActivateWindow { get; set; }
    public ComputerRect? Region { get; set; }
    public string? Section { get; set; }
    public ComputerGridSpec? Grid { get; set; }
    public string? Language { get; set; }
    public int? Psm { get; set; }
}

public sealed class ComputerOcrResult
{
    public bool Available { get; set; }
    public string Engine { get; set; } = "tesseract";
    public string? Language { get; set; }
    public string FullText { get; set; } = string.Empty;
    public ComputerRect CaptureBounds { get; set; } = new();
    public List<ComputerOcrLine> Lines { get; set; } = [];
    public List<ComputerOcrWord> Words { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class ComputerActionStep
{
    /// <summary>
    /// Action type: click, double_click, right_click, middle_click, move, drag,
    /// mousewheel, text_input, secret_input, hotkey, activate_window, launch_app, ocr, click_text,
    /// click_mark, ui_tree, clipboard_read, clipboard_write, wait_for_text, wait_for_screen_change,
    /// capture, wait.
    /// </summary>
    public string Action { get; set; } = string.Empty;

    public int? X { get; set; }
    public int? Y { get; set; }
    public int? FromX { get; set; }
    public int? FromY { get; set; }
    public int? ToX { get; set; }
    public int? ToY { get; set; }

    /// <summary>Mouse button: left (default), right, middle.</summary>
    public string? Button { get; set; }

    /// <summary>Click count (1-3).</summary>
    public int? Clicks { get; set; }

    /// <summary>Optional modifier keys held during click/drag (e.g. ["Ctrl", "Shift"]).</summary>
    public List<string>? Modifiers { get; set; }

    /// <summary>Mouse wheel delta (positive = up/right, negative = down/left, in notches).</summary>
    public int? DeltaY { get; set; }
    public int? DeltaX { get; set; }

    /// <summary>Drag duration in milliseconds (default 220).</summary>
    public int? DurationMs { get; set; }

    /// <summary>Drag interpolation steps (default 12).</summary>
    public int? Steps { get; set; }

    /// <summary>Text to type (text_input), search via OCR (click_text / wait_for_text), or write to clipboard.</summary>
    public string? Text { get; set; }

    /// <summary>Vault secret reference (secret://name/field) for secret_input; resolved server-side without exposing plaintext to the agent.</summary>
    public string? SecretRef { get; set; }

    /// <summary>Input mode for text_input: auto (default; paste when &gt; 40 chars), type, or paste.</summary>
    public string? Mode { get; set; }

    /// <summary>Set-of-Marks 1-based control index for click_mark.</summary>
    public int? Mark { get; set; }

    /// <summary>Try cursor-less UIA Invoke() before falling back to mouse click in click_mark (default true).</summary>
    public bool PreferNoCursor { get; set; } = true;

    /// <summary>Invert condition for wait_for_text (wait until text disappears).</summary>
    public bool Invert { get; set; }

    /// <summary>Press Enter after text_input.</summary>
    public bool PressEnter { get; set; }

    /// <summary>OCR match mode for click_text: contains (default), exact, regex.</summary>
    public string? MatchMode { get; set; }

    /// <summary>1-based match occurrence for click_text (default 1).</summary>
    public int? Occurrence { get; set; }

    /// <summary>Hotkey combo string (e.g. "Ctrl+Shift+P", "Alt+F4", "Win+R", "Enter").</summary>
    public string? Keys { get; set; }

    /// <summary>Optional window ID scoping for activate_window or window-relative coordinates.</summary>
    public string? WindowId { get; set; }

    /// <summary>Optional title substring or pipe-separated alternatives (e.g. "Rechner|Calculator") for activate_window or launch_app wait.</summary>
    public string? TitleContains { get; set; }

    /// <summary>Optional process name substring for activate_window or launch_app wait.</summary>
    public string? ProcessName { get; set; }

    /// <summary>Executable or command to launch for launch_app (e.g. "calc", "notepad", "code").</summary>
    public string? Command { get; set; }

    /// <summary>Optional arguments for launch_app.</summary>
    public string? Arguments { get; set; }

    /// <summary>Optional working directory for launch_app.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Max wait time in ms for launch_app / activate_window to find a matching window (default 5000).</summary>
    public int? WaitTimeoutMs { get; set; }

    public bool Restore { get; set; } = true;
    public bool Maximize { get; set; }
    public ComputerRect? Bounds { get; set; }

    public int? MonitorIndex { get; set; }
    public ComputerRect? Region { get; set; }
    public string? Section { get; set; }
    public ComputerGridSpec? Grid { get; set; }
    public string? OcrLanguage { get; set; }
    public int? OcrPsm { get; set; }

    /// <summary>Wait duration in ms (for wait action) or post-step delay in ms.</summary>
    public int? Ms { get; set; }
    public int? DelayMs { get; set; }

    public bool DrawCursor { get; set; }
    public bool DrawGrid { get; set; }
    public bool DrawMarks { get; set; }

    /// <summary>If true, step failure is recorded as skipped instead of aborting the batch.</summary>
    public bool Optional { get; set; }

    /// <summary>Substring (or pipe-separated alternatives) to match a UIA control name for click_control / fill_control / read_control / scroll_to_control.</summary>
    public string? NameContains { get; set; }

    /// <summary>Exact or substring UIA AutomationId for click_control / fill_control / read_control / scroll_to_control.</summary>
    public string? AutomationId { get; set; }

    /// <summary>Optional UIA ControlType filter (e.g. Button, Edit, Text, CheckBox, MenuItem).</summary>
    public string? ControlType { get; set; }

    /// <summary>Window operation for window_action: close, minimize, maximize, restore, wait_for_window.</summary>
    public string? WindowOp { get; set; }

    /// <summary>Max wheel scroll attempts for scroll_to_text / scroll_to_control (default 8).</summary>
    public int? MaxScrolls { get; set; }

    /// <summary>Automatically click the found target after scroll_to_text / scroll_to_control.</summary>
    public bool ClickAfter { get; set; }

    /// <summary>Ordered polyline coordinates [[x1,y1],[x2,y2],...] for draw_path (smooth single-stroke drawing).</summary>
    public List<int[]>? Points { get; set; }
}

public sealed class ComputerBatchRequest
{
    public string? Frame { get; set; }
    internal bool CaptureOnFailure { get; set; }
    public string? SessionId { get; set; }
    public string? Reason { get; set; }

    /// <summary>Optional default window ID: all step coordinates become relative to this window's top-left unless overridden.</summary>
    public string? WindowId { get; set; }

    /// <summary>Activate the scoped WindowId before running actions.</summary>
    public bool ActivateWindow { get; set; }

    public List<ComputerActionStep> Actions { get; set; } = [];

    /// <summary>Capture a fresh screenshot after the batch completes (default true).</summary>
    public bool CaptureAfter { get; set; } = true;

    /// <summary>Run OCR on the post-batch capture (default false).</summary>
    public bool OcrAfter { get; set; }

    /// <summary>Include native MCP ImageContentBlock for captured images (default true).</summary>
    public bool ReturnImage { get; set; } = true;

    public string Format { get; set; } = "jpeg";
    public int Quality { get; set; } = 72;
    public int MaxDimension { get; set; } = 1024;
    public string? Section { get; set; }
    public ComputerGridSpec? Grid { get; set; }
    public ComputerRect? Region { get; set; }
    public int? MonitorIndex { get; set; }
    public bool StopOnError { get; set; } = true;

    /// <summary>Crop post-batch capture to only the bounding box of pixels that changed during the batch (saves 70-85% vision tokens).</summary>
    public bool OnlyChanged { get; set; }

    /// <summary>Return a compact UI Automation tree after the batch completes (token-cheap alternative to screenshots).</summary>
    public bool UiTreeAfter { get; set; }

    /// <summary>When uiTreeAfter is true, return only newly added or changed UI nodes compared to the previous UI tree.</summary>
    public bool UiTreeDiffOnly { get; set; }

    /// <summary>Restore previous cursor position after batch completes (defaults true when preferredMonitorIndex is set).</summary>
    public bool? RestoreCursor { get; set; }

    /// <summary>Restore previous foreground window after batch completes (default false).</summary>
    public bool RestoreFocus { get; set; }

    /// <summary>Draw red crosshair at last click coordinate on post-batch capture.</summary>
    public bool DrawCursor { get; set; }

    /// <summary>Draw coordinate/cell grid overlay on post-batch capture.</summary>
    public bool DrawGrid { get; set; }

    /// <summary>Draw Set-of-Marks badges from UI tree on post-batch capture.</summary>
    public bool DrawMarks { get; set; }
}

public sealed class ComputerBatchStepResult
{
    public int Index { get; set; }
    public string Action { get; set; } = string.Empty;
    public bool Success { get; set; }
    public bool Skipped { get; set; }
    public string? Detail { get; set; }
    public string? Error { get; set; }
    public long ElapsedMs { get; set; }
    public string? MatchedText { get; set; }
    public int? ClickedX { get; set; }
    public int? ClickedY { get; set; }
    public string? ClipboardText { get; set; }
    public List<ComputerUiNode>? UiNodes { get; set; }
    public ComputerOcrResult? Ocr { get; set; }
    public ComputerCaptureResult? Capture { get; set; }
}

public sealed class ComputerBatchResponse
{
    public string SessionId { get; set; } = string.Empty;
    public bool Success { get; set; }
    public bool StoppedEarly { get; set; }
    public long TotalElapsedMs { get; set; }
    public List<ComputerBatchStepResult> Steps { get; set; } = [];
    public ComputerCaptureResult? Capture { get; set; }
    public ComputerOcrResult? Ocr { get; set; }
    public string? CompactTree { get; set; }
    public List<ComputerUiNode>? UiNodes { get; set; }

    [JsonPropertyName("_mcpImages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ComputerMcpImagePayload>? McpImages { get; set; }
}

public sealed class ComputerWindowsResponse
{
    public string Platform { get; set; } = string.Empty;
    public string? FocusedWindowId { get; set; }
    public List<ComputerWindowInfo> Windows { get; set; } = [];
}

public sealed class ComputerRemoteTarget
{
    /// <summary>Protocol: "vnc" or "rdp".</summary>
    public string Protocol { get; set; } = string.Empty;
    public string? Host { get; set; }
    public int Port { get; set; }
    public string? Peer { get; set; }
    public string? PeerName { get; set; }
    public string? PeerNodeId { get; set; }
    public string? SuggestedUsername { get; set; }
    public string? SuggestedDomain { get; set; }
    public string? SuggestedSecretName { get; set; }
    public string[]? AvailableSecrets { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 800;
    public string DisplayTarget { get; set; } = string.Empty;
}

public sealed class ComputerPendingSecretRequest
{
    public string SecretName { get; set; } = string.Empty;
    public string Field { get; set; } = string.Empty;
    public string? Reason { get; set; }
}

public sealed class ComputerRemoteCredentials
{
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Domain { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
}

public sealed class ComputerRemoteRequest
{
    public string? SessionId { get; set; }
    /// <summary>Action: connect (default), disconnect, or status.</summary>
    public string Action { get; set; } = "connect";
    /// <summary>Remote protocol: vnc or rdp (required for connect).</summary>
    public string? Protocol { get; set; }
    /// <summary>Remote hostname or IP address (mutually exclusive with peer).</summary>
    public string? Host { get; set; }
    /// <summary>Optional TCP port (defaults to 5900 for VNC, 3389 for RDP).</summary>
    public int? Port { get; set; }
    /// <summary>Optional tlbx Link v3 peer name or nodeId (mutually exclusive with host).</summary>
    public string? Peer { get; set; }
    /// <summary>Optional suggested username hint displayed in the user approval form (agent never supplies a password).</summary>
    public string? Username { get; set; }
    /// <summary>Optional suggested RDP domain hint.</summary>
    public string? Domain { get; set; }
    /// <summary>Optional tlbx Secret Vault entry name to pre-select in the user approval bar (e.g. from secrets_list).</summary>
    public string? SecretName { get; set; }
    /// <summary>Optional RDP desktop width (800-2560, default 1280).</summary>
    public int? Width { get; set; }
    /// <summary>Optional RDP desktop height (600-1440, default 800).</summary>
    public int? Height { get; set; }
    /// <summary>Short explanation shown in the sidebar approval bar.</summary>
    public string? Reason { get; set; }
}

public sealed class ComputerRemoteResponse
{
    public bool Connected { get; set; }
    public string ApprovalState { get; set; } = "unapproved";
    public string? Protocol { get; set; }
    public string? Target { get; set; }
    public string? DesktopName { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApprovedSecret { get; set; }
    public string? Message { get; set; }
}

public sealed class ComputerStatusResponse
{
    public bool GlobalEnabled { get; set; }
    public string ApprovalState { get; set; } = "disabled";
    public bool IsExecuting { get; set; }
    public string? LastAction { get; set; }
    public long ActionCount { get; set; }
    public string? RequestText { get; set; }
    public int? PreferredMonitorIndex { get; set; }
    public bool ProtectSensitiveWindows { get; set; } = true;
    public string KillHotkey { get; set; } = "Ctrl+Alt+Esc";
    public string Platform { get; set; } = string.Empty;
    public string[] SetupHints { get; set; } = [];
    public bool OcrAvailable { get; set; }
    public string? TesseractPath { get; set; }
    public List<ComputerMonitorInfo> Monitors { get; set; } = [];
    public ComputerRemoteTarget? RemoteTarget { get; set; }
    public bool RemoteConnected { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComputerPendingSecretRequest? PendingSecretRequest { get; set; }
}

public sealed class ComputerApprovalRequest
{
    public bool Approved { get; set; }
    public int? PreferredMonitorIndex { get; set; }
    public bool? ProtectSensitiveWindows { get; set; }
    public ComputerRemoteCredentials? RemoteCredentials { get; set; }
    public string? SecretName { get; set; }
    public bool SaveToVault { get; set; }
    public string? ApproveSecretName { get; set; }
    public bool RdpBridgePending { get; set; }
}

public sealed class ComputerSessionStateItem
{
    public string SessionId { get; set; } = string.Empty;
    public string ApprovalState { get; set; } = "unapproved";
    public bool IsExecuting { get; set; }
    public string? LastAction { get; set; }
    public long ActionCount { get; set; }
    public string? RequestText { get; set; }
    public int? PreferredMonitorIndex { get; set; }
    public bool ProtectSensitiveWindows { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
    public string? OriginPeerName { get; set; }
    public string? OriginPeerNodeId { get; set; }
    public string? OriginPeerPlatform { get; set; }
    public string? RemoteSessionId { get; set; }
    public string? SessionLabel { get; set; }
    public ComputerRemoteTarget? RemoteTarget { get; set; }
    public bool RemoteConnected { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComputerPendingSecretRequest? PendingSecretRequest { get; set; }
}

public sealed class ComputerSessionStateMessage
{
    public string Type { get; set; } = "computer-use-state";
    public bool GlobalEnabled { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string ApprovalState { get; set; } = "unapproved";
    public bool IsExecuting { get; set; }
    public string? LastAction { get; set; }
    public long ActionCount { get; set; }
    public string? RequestText { get; set; }
    public int? PreferredMonitorIndex { get; set; }
    public bool ProtectSensitiveWindows { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
    public string? OriginPeerName { get; set; }
    public string? OriginPeerNodeId { get; set; }
    public string? OriginPeerPlatform { get; set; }
    public string? RemoteSessionId { get; set; }
    public string? SessionLabel { get; set; }
    public ComputerRemoteTarget? RemoteTarget { get; set; }
    public bool RemoteConnected { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComputerPendingSecretRequest? PendingSecretRequest { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RemoteBridgeToken { get; set; }
}

public sealed class ComputerSessionSnapshotMessage
{
    public string Type { get; set; } = "computer-use-snapshot";
    public bool GlobalEnabled { get; set; }
    public List<ComputerSessionStateItem> Items { get; set; } = [];
}

public sealed class ComputerErrorResponse
{
    public string ErrorCode { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

/// <summary>Internal IPC envelope for Windows Service Mode interactive user-session helper.</summary>
public sealed class ComputerHelperRequest
{
    public string Command { get; set; } = string.Empty;
    public int? MonitorIndex { get; set; }
    public string? WindowId { get; set; }
    public bool ActivateWindow { get; set; }
    public ComputerRect? Region { get; set; }
    public string? TitleContains { get; set; }
    public string? ProcessName { get; set; }
    public bool IncludeMinimized { get; set; }
    public bool Restore { get; set; } = true;
    public bool Maximize { get; set; }
    public ComputerRect? Bounds { get; set; }
    public ComputerActionStep? Step { get; set; }
    public string? CommandToLaunch { get; set; }
    public string? CommandArguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public int? ScreenX { get; set; }
    public int? ScreenY { get; set; }
    public int? ToScreenX { get; set; }
    public int? ToScreenY { get; set; }
    public string? ClipboardText { get; set; }
    public int? MaxNodes { get; set; }
    public int? MarkIndex { get; set; }
    public string? Value { get; set; }
    public string? WindowOp { get; set; }
}

public sealed class ComputerHelperResponse
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    [JsonIgnore]
    public byte[]? CaptureRgba { get; set; }
    public List<ComputerMonitorInfo>? Monitors { get; set; }
    public List<ComputerWindowInfo>? Windows { get; set; }
    public List<ComputerUiNode>? UiNodes { get; set; }
    public string? FocusedWindowId { get; set; }
    public string? ClipboardText { get; set; }
    public int? CursorX { get; set; }
    public int? CursorY { get; set; }
    public bool Invoked { get; set; }
    public bool ValueSet { get; set; }
    public ComputerRect? CaptureBounds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? WindowId { get; set; }
    public string? WindowTitle { get; set; }
}
