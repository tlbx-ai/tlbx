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

public static class LogEndpointDefinitions
{
    public static IEndpointRouteBuilder MapLogApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/logs/files", (ILogHandler handler) =>
            handler.GetLogFiles())
            .Produces<LogFilesResponse>(StatusCodes.Status200OK, "application/json");

        app.MapGet("/api/logs/read", (string file, ILogHandler handler, int? lines, bool? fromEnd) =>
            handler.ReadLogFile(file, lines, fromEnd))
            .Produces<LogReadResponse>(StatusCodes.Status200OK, "application/json");

        app.MapGet("/api/logs/tail", (string file, ILogHandler handler, long? position) =>
            handler.TailLogFile(file, position))
            .Produces<LogReadResponse>(StatusCodes.Status200OK, "application/json");

        return app;
    }
}
