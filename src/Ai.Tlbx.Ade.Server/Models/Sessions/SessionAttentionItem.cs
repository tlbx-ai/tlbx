namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SessionAttentionItem
{
    public required SessionInfoDto Session { get; set; }
    public int AttentionScore { get; set; }
}
