using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Models.WebPreview;

public sealed class WebPreviewTargetRequest
{
    public string? SessionId { get; init; }
    public string? PreviewName { get; init; }

    [JsonRequired]
    public string Url { get; init; } = "";
    public bool? ActivateSession { get; init; }
}
