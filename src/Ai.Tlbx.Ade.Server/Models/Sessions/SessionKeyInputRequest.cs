namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SessionKeyInputRequest
{
    public List<string> Keys { get; set; } = [];
    public bool Literal { get; set; }
}
