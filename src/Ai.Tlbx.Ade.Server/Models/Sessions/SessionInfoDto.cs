using Ai.Tlbx.Ade.Common.Protocol;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

/// <summary>
/// Terminal session information returned by the API.
/// </summary>
public sealed class SessionInfoDto
{
    public string Id { get; set; } = string.Empty;
    public int Pid { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsRunning { get; set; }
    public int? ExitCode { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public string ShellType { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? TerminalTitle { get; set; }
    public string? Topic { get; set; }
    public string? Notes { get; set; }
    public bool ManuallyNamed { get; set; }
    public string? CurrentDirectory { get; set; }
    public int? ForegroundPid { get; set; }
    public string? ForegroundName { get; set; }
    public string? ForegroundCommandLine { get; set; }
    public string? ForegroundDisplayName { get; set; }
    public string? ForegroundProcessIdentity { get; set; }
    public SessionAgentAttachPoint? AgentAttachPoint { get; set; }
    public int Order { get; set; }
    public string? ParentSessionId { get; set; }
    public string? BookmarkId { get; set; }
    public string? WorkspacePath { get; set; }
    public string? Surface { get; set; }
    public bool IsAdHoc { get; set; }
    public bool AgentControlled { get; set; }
    public bool AppServerControlOnly { get; set; }
    public SessionAutomationStatus? Automation { get; set; }
    public string? ProfileHint { get; set; }
    public string? AppServerControlResumeThreadId { get; set; }
    public bool HasAppServerControlHistory { get; set; }
    public bool IsBackground { get; set; }
    public string? BackgroundTask { get; set; }
    public string? BackgroundState { get; set; }
    public string? BackgroundSummary { get; set; }
    public string? BackgroundQuestion { get; set; }
    public SessionSupervisorInfoDto? Supervisor { get; set; }
    public string? OriginPeerName { get; set; }
    public string? OriginPeerNodeId { get; set; }
    public string? OriginPeerPlatform { get; set; }
}
