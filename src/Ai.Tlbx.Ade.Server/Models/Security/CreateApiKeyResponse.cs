namespace Ai.Tlbx.Ade.Server.Models.Security;

public sealed class CreateApiKeyResponse
{
    public ApiKeyInfoResponse ApiKey { get; init; } = new();
    public string Token { get; init; } = "";
}
