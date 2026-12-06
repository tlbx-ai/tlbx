namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SessionBellEvent
{
    public DateTimeOffset Timestamp { get; set; }
    public int Count { get; set; }
}
