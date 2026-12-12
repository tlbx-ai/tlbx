using Ai.Tlbx.Ade.Server.Models.Mods;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Models;

public sealed class SettingsWsMessage
{
    public string Type { get; init; } = "";
    public MidTermSettingsPublic? Settings { get; init; }
    public UpdateInfo? Update { get; init; }
    public ModRuntimeSnapshot? Mods { get; init; }
}
