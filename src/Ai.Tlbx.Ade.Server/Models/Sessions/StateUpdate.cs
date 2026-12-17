using Ai.Tlbx.Ade.Server.Models.Update;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

/// <summary>
/// WebSocket state update message sent to clients.
/// </summary>
public sealed class StateUpdate
{
    public SessionListDto? Sessions { get; init; }
    public long? PeerRevision { get; init; }
    public UpdateInfo? Update { get; init; }
    public SessionLayoutState? Layout { get; init; }
    public List<ManagerBarQueueEntryDto>? ManagerBarQueue { get; init; }
    public List<TerminalSizeControlStatus>? TerminalSizeControls { get; init; }
}
