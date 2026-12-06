using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class TerminalNotificationRequest
{
    public string? SessionId { get; init; }
    public string? Title { get; init; }
    public NotificationPrioritySetting? Priority { get; init; }

    [JsonRequired]
    public required string Body { get; init; }
}
