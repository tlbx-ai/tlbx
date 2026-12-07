namespace Ai.Tlbx.Ade.Server.Models.Hub;

public sealed class HubUpdateRolloutItem
{
    public string MachineId { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}
