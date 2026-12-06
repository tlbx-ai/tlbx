namespace Ai.Tlbx.Ade.Server.Services;

public enum RequestAuthMethod
{
    None = 0,
    SessionCookie = 1,
    ApiKey = 2
}

public readonly record struct RequestAuthentication(
    RequestAuthMethod Method,
    string? SessionTokenId = null,
    DateTimeOffset? ExpiresAtUtc = null,
    string? ApiKeyId = null);
