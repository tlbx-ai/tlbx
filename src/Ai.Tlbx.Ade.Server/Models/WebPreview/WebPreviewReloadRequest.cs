namespace Ai.Tlbx.Ade.Server.Models.WebPreview;

public sealed class WebPreviewReloadRequest
{
    public string? SessionId { get; init; }
    public string? PreviewName { get; init; }
    public string Mode { get; init; } = "soft";
}
