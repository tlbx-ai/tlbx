using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Models.Share;

public sealed class ShareBootstrapResponse
{
    public string Hostname { get; init; } = "";
    public SessionInfoDto? Session { get; init; }
    public MidTermSettingsPublic Settings { get; init; } = new();
    public ShareAccessMode Mode { get; init; }
    public DateTime ExpiresAtUtc { get; init; }
}
