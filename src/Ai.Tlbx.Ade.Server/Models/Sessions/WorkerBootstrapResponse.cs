namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class WorkerBootstrapResponse
{
    public required SessionInfoDto Session { get; set; }
    public string Profile { get; set; } = "unknown";
    public string? LaunchCommand { get; set; }
    public List<string> SlashCommands { get; set; } = [];
    public bool GuidanceInjected { get; set; }
    public string? TlbxDir { get; set; }
    public string? HandoffFilePath { get; set; }
}
