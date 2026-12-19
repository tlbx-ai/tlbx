namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed record RawScreenCapture(
    byte[] Rgba,
    int Width,
    int Height,
    ComputerRect ScreenBounds,
    string? WindowId,
    string? WindowTitle);

internal interface IComputerUseBackend
{
    string PlatformName { get; }
    event Action? OnGlobalKillHotkey;
    void SetKillHotkeyEnabled(bool enabled) { }
    void AddSetupHints(List<string> hints) { }

    Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct);
    Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct);
    Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct);
    Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct);
    Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct);
    Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct);
    Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct);
    Task SetCursorPositionAsync(int x, int y, CancellationToken ct);
    Task<string?> GetFocusedWindowIdAsync(CancellationToken ct);
    Task<string> ReadClipboardTextAsync(CancellationToken ct);
    Task WriteClipboardTextAsync(string text, CancellationToken ct);
    Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct);
    Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct);
    Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct);
    Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct);
    void ReleaseAllInput();
}
