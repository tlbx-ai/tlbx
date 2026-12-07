using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class ManagerBarQueueEnqueueRequest
{
    public string SessionId { get; set; } = string.Empty;
    public ManagerBarButton? Action { get; set; }
    public AppServerControlTurnRequest? Turn { get; set; }
    public int? DelayMs { get; set; }
    public DateTimeOffset? RunAt { get; set; }
    public int? RepeatEveryMs { get; set; }
    public int? RepeatCount { get; set; }
}
