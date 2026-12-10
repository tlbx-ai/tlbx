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
    Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct);
    Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct);
    Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct);
    Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct);
    Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct);
    Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct);
    void ReleaseAllInput();
}
