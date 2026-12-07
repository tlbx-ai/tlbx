namespace Ai.Tlbx.Ade.Server.Models.WebPreview;

public sealed class WebPreviewCookiesResponse
{
    public string Header { get; set; } = "";
    public List<WebPreviewCookieInfo> Cookies { get; set; } = [];
}
