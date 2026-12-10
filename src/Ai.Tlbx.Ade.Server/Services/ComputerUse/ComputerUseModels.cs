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

    /// <summary>JPEG quality 30-100 (default 82).</summary>
    public int Quality { get; set; } = 82;

    /// <summary>Max width/height in pixels for token-efficient inline image (default 1280; 0 = original).</summary>
    public int MaxDimension { get; set; } = 1280;

    /// <summary>Include native MCP ImageContentBlock alongside filePath/artifactUrl (default true).</summary>
    public bool ReturnImage { get; set; } = true;

    /// <summary>Optionally run Tesseract OCR on the captured area.</summary>
    public bool RunOcr { get; set; }

    public string? OcrLanguage { get; set; }
    public int? OcrPsm { get; set; }
}

public sealed class ComputerCaptureResult
{
    public string FilePath { get; set; } = string.Empty;
    public string ArtifactUrl { get; set; } = string.Empty;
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
    /// mousewheel, text_input, hotkey, activate_window, launch_app, ocr, click_text, capture, wait.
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

    /// <summary>Text to type (text_input) or search via OCR (click_text).</summary>
    public string? Text { get; set; }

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
}

public sealed class ComputerBatchRequest
{
    public string? SessionId { get; set; }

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
    public int Quality { get; set; } = 82;
    public int MaxDimension { get; set; } = 1280;
    public string? Section { get; set; }
    public ComputerGridSpec? Grid { get; set; }
    public ComputerRect? Region { get; set; }
    public int? MonitorIndex { get; set; }
    public bool StopOnError { get; set; } = true;
}

public sealed class ComputerBatchStepResult
{
    public int Index { get; set; }
    public string Action { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string? Detail { get; set; }
    public string? Error { get; set; }
    public long ElapsedMs { get; set; }
    public string? MatchedText { get; set; }
    public int? ClickedX { get; set; }
    public int? ClickedY { get; set; }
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

public sealed class ComputerStatusResponse
{
    public bool GlobalEnabled { get; set; }
    public string ApprovalState { get; set; } = "disabled";
    public bool IsExecuting { get; set; }
    public string? LastAction { get; set; }
    public string Platform { get; set; } = string.Empty;
    public bool OcrAvailable { get; set; }
    public string? TesseractPath { get; set; }
    public List<ComputerMonitorInfo> Monitors { get; set; } = [];
}

public sealed class ComputerApprovalRequest
{
    public bool Approved { get; set; }
}

public sealed class ComputerSessionStateItem
{
    public string SessionId { get; set; } = string.Empty;
    public string ApprovalState { get; set; } = "unapproved";
    public bool IsExecuting { get; set; }
    public string? LastAction { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ComputerSessionStateMessage
{
    public string Type { get; set; } = "computer-use-state";
    public bool GlobalEnabled { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string ApprovalState { get; set; } = "unapproved";
    public bool IsExecuting { get; set; }
    public string? LastAction { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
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
    public string? OutputPngPath { get; set; }
    public ComputerActionStep? Step { get; set; }
    public string? CommandToLaunch { get; set; }
    public string? CommandArguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public int? ScreenX { get; set; }
    public int? ScreenY { get; set; }
    public int? ToScreenX { get; set; }
    public int? ToScreenY { get; set; }
}

public sealed class ComputerHelperResponse
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<ComputerMonitorInfo>? Monitors { get; set; }
    public List<ComputerWindowInfo>? Windows { get; set; }
    public string? FocusedWindowId { get; set; }
    public ComputerRect? CaptureBounds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? WindowId { get; set; }
    public string? WindowTitle { get; set; }
}
