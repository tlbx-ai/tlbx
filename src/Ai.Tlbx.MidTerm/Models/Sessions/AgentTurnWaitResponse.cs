using Ai.Tlbx.MidTerm.Common.Protocol;

namespace Ai.Tlbx.MidTerm.Models.Sessions;

/// <summary>
/// Bounded wait result for a structured Agent Controller turn, returned by
/// <c>GET /api/sessions/{id}/agent-control/wait</c> and optionally by
/// <c>POST /api/sessions/{id}/agent-control/turn?waitTimeoutMs=...</c>.
/// </summary>
public sealed class AgentTurnWaitResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string ThreadId { get; set; } = string.Empty;
    public string? TurnId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string SessionState { get; set; } = string.Empty;
    public bool Completed { get; set; }
    public bool TimedOut { get; set; }
    public string? AssistantMessage { get; set; }
    public string? LastError { get; set; }
    public List<AppServerControlRequestSummary> PendingRequests { get; set; } = [];
    public AppServerControlUsageSummary? Usage { get; set; }
    public AppServerControlQuickSettingsSummary QuickSettings { get; set; } = new();
}
