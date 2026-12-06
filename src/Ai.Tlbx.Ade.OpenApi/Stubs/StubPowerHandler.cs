using Ai.Tlbx.Ade.Api.Handlers;

namespace Ai.Tlbx.Ade.OpenApi.Stubs;

public sealed class StubPowerHandler : IPowerHandler
{
    public IResult Restart() =>
        Results.Ok();

    public IResult Shutdown() =>
        Results.Ok();
}
