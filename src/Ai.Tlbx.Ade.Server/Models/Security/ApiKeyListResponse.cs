namespace Ai.Tlbx.Ade.Server.Models.Security;

public sealed class ApiKeyListResponse
{
    public List<ApiKeyInfoResponse> ApiKeys { get; init; } = [];
}
