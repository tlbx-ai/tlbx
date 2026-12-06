namespace Ai.Tlbx.Ade.Server.Models.Browser;

public sealed class BrowserCommandRequest
{
    public string Command { get; init; } = "";
    public string? Selector { get; init; }
    public string? Frame { get; init; }
    public string? Value { get; init; }
    public int? MaxDepth { get; init; }
    public bool TextOnly { get; init; }
    public int? Timeout { get; init; }
    public string? SessionId { get; init; }
    public string? PreviewName { get; init; }
    public string? PreviewId { get; init; }
    public double? DeltaX { get; init; }
    public double? DeltaY { get; init; }
    public int? Steps { get; init; }
    public bool FullPage { get; init; }
    public bool WaitForNavigation { get; init; }
}
