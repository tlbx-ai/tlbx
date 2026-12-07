namespace Ai.Tlbx.Ade.Server.Services.Power;

internal interface ISystemSleepInhibitorBackend : IDisposable
{
    bool Activate();
    void Deactivate();
}
