using Ai.Tlbx.Ade.Server.Models;

using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
namespace Ai.Tlbx.Ade.Server.Services;

public static class CommandEndpoints
{
    public static void MapCommandEndpoints(WebApplication app, CommandService commandService, TtyHostSessionManager sessionManager)
    {
        app.MapGet("/api/commands", async (string sessionId, CancellationToken ct) =>
        {
            var session = await sessionManager.GetSessionFreshAsync(sessionId, ct);
            if (session is null)
            {
                return Results.BadRequest("Invalid session");
            }

            var cwd = session.CurrentDirectory;
            if (string.IsNullOrEmpty(cwd))
            {
                return Results.BadRequest("Session has no working directory");
            }

            var result = commandService.ListScripts(cwd);
            return Results.Json(result, AppJsonContext.Default.ScriptListResponse);
        });

        app.MapPost("/api/commands", async (CreateScriptRequest request, CancellationToken ct) =>
        {
            var session = await sessionManager.GetSessionFreshAsync(request.SessionId, ct);
            if (session is null)
            {
                return Results.BadRequest("Invalid session");
            }

            var cwd = session.CurrentDirectory;
            if (string.IsNullOrEmpty(cwd))
            {
                return Results.BadRequest("Session has no working directory");
            }

            var script = commandService.CreateScript(cwd, request.Name, request.Extension, request.Content);
            return Results.Json(script, AppJsonContext.Default.ScriptDefinition);
        });

        app.MapPut("/api/commands/{filename}", async (string filename, UpdateScriptRequest request, CancellationToken ct) =>
        {
            var session = await sessionManager.GetSessionFreshAsync(request.SessionId, ct);
            if (session is null)
            {
                return Results.BadRequest("Invalid session");
            }

            var cwd = session.CurrentDirectory;
            if (string.IsNullOrEmpty(cwd))
            {
                return Results.BadRequest("Session has no working directory");
            }

            var script = commandService.UpdateScript(cwd, filename, request.Content);
            return script is null ? Results.NotFound() : Results.Json(script, AppJsonContext.Default.ScriptDefinition);
        });

        app.MapDelete("/api/commands/{filename}", async (string filename, string sessionId, CancellationToken ct) =>
        {
            var session = await sessionManager.GetSessionFreshAsync(sessionId, ct);
            if (session is null)
            {
                return Results.BadRequest("Invalid session");
            }

            var cwd = session.CurrentDirectory;
            if (string.IsNullOrEmpty(cwd))
            {
                return Results.BadRequest("Session has no working directory");
            }

            return commandService.DeleteScript(cwd, filename) ? Results.Ok() : Results.NotFound();
        });

        app.MapPost("/api/commands/run", async (RunScriptRequest request, CancellationToken ct) =>
        {
            var session = await sessionManager.GetSessionFreshAsync(request.SessionId, ct);
            if (session is null)
            {
                return Results.BadRequest("Invalid session");
            }

            var cwd = session.CurrentDirectory;
            if (string.IsNullOrEmpty(cwd))
            {
                return Results.BadRequest("Session has no working directory");
            }

            try
            {
                var result = await commandService.RunScriptAsync(cwd, request.Filename, sessionManager, ct);
                return Results.Json(result, AppJsonContext.Default.RunScriptResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPost("/api/commands/stop", async (StopScriptRequest request, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(request.HiddenSessionId))
            {
                return Results.BadRequest("Missing hiddenSessionId");
            }

            await sessionManager.CloseSessionAsync(request.HiddenSessionId, ct);
            return Results.Ok();
        });
    }
}
