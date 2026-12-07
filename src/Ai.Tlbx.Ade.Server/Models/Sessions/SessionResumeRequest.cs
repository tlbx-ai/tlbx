using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SessionResumeRequest
{
    [JsonRequired]
    public string ResumeThreadId { get; set; } = string.Empty;
    public string? WorkingDirectory { get; set; }
}
