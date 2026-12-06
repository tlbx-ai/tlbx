namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public interface ISessionAppServerControlHeatSource
{
    SessionAppServerControlHeatSnapshot GetHeatSnapshot(string sessionId);
}
