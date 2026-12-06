namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>A Link activation failure whose message is safe to show on the local setup page.</summary>
internal sealed class ConnectActivationException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
