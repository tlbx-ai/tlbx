namespace Ai.Tlbx.Ade.Server.Models.Hub;

public sealed class HubStateResponse
{
    public List<HubMachineState> Machines { get; set; } = [];
}
