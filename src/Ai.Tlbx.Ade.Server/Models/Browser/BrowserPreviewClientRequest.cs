namespace Ai.Tlbx.Ade.Server.Models.Browser;

public sealed class BrowserPreviewClientRequest
{
    public string? SessionId { get; init; }
    public string? PreviewName { get; init; }
    public string? TabId { get; init; }
}
