using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Common.Protocol;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SessionSupervisorInfoDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppServerControlSwarm? Swarm { get; set; }

    public string State { get; set; } = "unknown";
    public string Profile { get; set; } = "unknown";
    public bool NeedsAttention { get; set; }
    public string? AttentionReason { get; set; }
    public int AttentionScore { get; set; }
    public DateTimeOffset? LastInputAt { get; set; }
    public DateTimeOffset? LastOutputAt { get; set; }
    public DateTimeOffset? LastBellAt { get; set; }
    public double CurrentHeat { get; set; }
    public DateTimeOffset? LastTextOutputAt { get; set; }
    public double? TextActivityAgeMs { get; set; }
    public string? ProgramState { get; set; }
    public string? ProgramKind { get; set; }
    public string? ProgramApp { get; set; }
    public string? ProgramMessage { get; set; }
    public int? ProgramProgress { get; set; }
}
