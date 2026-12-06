namespace Ai.Tlbx.Ade.Server.Models.Browser;

public sealed class BrowserCommandResponse
{
    public bool Success { get; init; }
    public string? Result { get; init; }
    public string? Error { get; init; }
    public int? MatchCount { get; init; }
    public BrowserCaptureInfo? Capture { get; init; }
}
