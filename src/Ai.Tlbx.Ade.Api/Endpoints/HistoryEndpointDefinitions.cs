using Ai.Tlbx.Ade.Api.Handlers;
using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
namespace Ai.Tlbx.Ade.Api.Endpoints;

public static class HistoryEndpointDefinitions
{
    public static IEndpointRouteBuilder MapHistoryApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/history", (IHistoryHandler handler) =>
            handler.GetHistory())
            .Produces<List<LaunchEntry>>(StatusCodes.Status200OK, "application/json");

        app.MapPost("/api/history", (CreateHistoryRequest request, IHistoryHandler handler) =>
            handler.CreateHistoryEntry(request))
            .Produces<LaunchEntry>(StatusCodes.Status200OK, "application/json");

        app.MapPatch("/api/history/{id}", (string id, HistoryPatchRequest request, IHistoryHandler handler) =>
            handler.PatchHistoryEntry(id, request))
            .Produces<LaunchEntry>(StatusCodes.Status200OK, "application/json");

        app.MapPut("/api/history/{id}/star", (string id, IHistoryHandler handler) =>
            handler.ToggleStar(id))
            .Produces<LaunchEntry>(StatusCodes.Status200OK, "application/json");

        app.MapDelete("/api/history/{id}", (string id, IHistoryHandler handler) =>
            handler.DeleteHistoryEntry(id))
            .Produces(StatusCodes.Status200OK);

        app.MapPost("/api/history/reorder", (HistoryReorderRequest request, IHistoryHandler handler) =>
            handler.ReorderHistory(request))
            .Produces(StatusCodes.Status200OK);

        return app;
    }
}
