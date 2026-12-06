using Microsoft.AspNetCore.Http;

namespace Ai.Tlbx.Ade.Api.Handlers;

public interface IPowerHandler
{
    IResult Restart();
    IResult Shutdown();
}
