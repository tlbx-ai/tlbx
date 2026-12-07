namespace Ai.Tlbx.Ade.Server.Services.Connect;

internal sealed class ConnectLocalAccessException : Exception
{
    public ConnectLocalAccessException() : base("Connect configuration requires direct localhost access.") { }
}
