using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

/// <summary>
/// Request payload for toggling agent control on a terminal session.
/// </summary>
public sealed class SetSessionControlRequest
{
    [JsonRequired]
    public bool AgentControlled { get; init; }
}
