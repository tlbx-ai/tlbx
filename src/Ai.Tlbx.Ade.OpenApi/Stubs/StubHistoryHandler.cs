using Ai.Tlbx.Ade.Api.Handlers;
using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http;

using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
namespace Ai.Tlbx.Ade.OpenApi.Stubs;

public class StubHistoryHandler : IHistoryHandler
{
    public IResult GetHistory() =>
        Results.Json(new List<LaunchEntry>());

    public IResult CreateHistoryEntry(CreateHistoryRequest request) =>
        Results.Ok(new { id = "stub" });

    public IResult PatchHistoryEntry(string id, HistoryPatchRequest request) =>
        Results.Ok();

    public IResult ToggleStar(string id) =>
        Results.Ok();

    public IResult DeleteHistoryEntry(string id) =>
        Results.Ok();

    public IResult ReorderHistory(HistoryReorderRequest request) =>
        Results.Ok();
}
