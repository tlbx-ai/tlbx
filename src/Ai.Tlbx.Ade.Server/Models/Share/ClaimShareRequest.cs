namespace Ai.Tlbx.Ade.Server.Models.Share;

public sealed class ClaimShareRequest
{
    public string GrantId { get; init; } = "";
    public string Secret { get; init; } = "";
}
