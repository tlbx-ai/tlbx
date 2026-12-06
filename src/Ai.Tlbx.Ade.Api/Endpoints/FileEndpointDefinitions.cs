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

public static class FileEndpointDefinitions
{
    public static IEndpointRouteBuilder MapFileApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/files/register", (FileRegisterRequest request, IFileHandler handler) =>
            handler.RegisterPaths(request))
            .Produces(StatusCodes.Status200OK);

        app.MapPost("/api/files/check", async (FileCheckRequest request, IFileHandler handler, string? sessionId) =>
            await handler.CheckPathsAsync(request, sessionId))
            .Produces<FileCheckResponse>(StatusCodes.Status200OK, "application/json");

        app.MapGet("/api/files/list", (string path, IFileHandler handler, string? sessionId, bool showHidden = false, bool showIgnored = true) =>
            handler.ListDirectory(path, sessionId, showHidden, showIgnored))
            .Produces<DirectoryListResponse>(StatusCodes.Status200OK, "application/json");

        app.MapGet("/api/files/navigation", async (string path, IFileHandler handler, string? sessionId, bool includeDetectedRoots = true) =>
            await handler.GetNavigationAsync(path, sessionId, includeDetectedRoots))
            .Produces<FileNavigationResponse>(StatusCodes.Status200OK, "application/json")
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status403Forbidden);

        app.MapGet("/api/files/view", (string path, IFileHandler handler, string? sessionId) =>
            handler.ViewFile(path, sessionId))
            .Produces(StatusCodes.Status200OK);

        app.MapGet("/api/files/download", (string path, IFileHandler handler, string? sessionId) =>
            handler.DownloadFile(path, sessionId))
            .Produces(StatusCodes.Status200OK);

        app.MapGet("/api/files/resolve", async (string sessionId, string path, IFileHandler handler, bool deep = false) =>
            await handler.ResolvePathAsync(sessionId, path, deep))
            .Produces<FileResolveResponse>(StatusCodes.Status200OK, "application/json");

        app.MapPut("/api/files/save", async (FileSaveRequest request, IFileHandler handler, string? sessionId) =>
            await handler.SaveFileAsync(request, sessionId))
            .Produces<FileSaveResponse>(StatusCodes.Status200OK, "application/json")
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status428PreconditionRequired);

        app.MapGet("/api/files/document", async (string path, IFileHandler handler, string? sessionId, bool full = false, long offset = 0) =>
            await handler.ReadDocumentAsync(path, sessionId, full, offset))
            .Produces<FileDocumentResponse>(StatusCodes.Status200OK, "application/json")
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status422UnprocessableEntity);

        app.MapPost("/api/files/operations", async (FileOperationRequest request, string sessionId, IFileHandler handler) =>
            await handler.ExecuteOperationAsync(request, sessionId))
            .Produces<FileOperationResponse>(StatusCodes.Status200OK, "application/json")
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status409Conflict);
        app.MapGet("/api/files/operations/{id}", (string id, string sessionId, IFileHandler handler) => handler.GetOperation(id, sessionId))
            .Produces<FileOperationResponse>(StatusCodes.Status200OK, "application/json");
        app.MapGet("/api/files/recovery", (string directory, string sessionId, IFileHandler handler, string? cursor) => handler.GetRecovery(directory, sessionId, cursor))
            .Produces<FileRecoveryResponse>(StatusCodes.Status200OK, "application/json");
        app.MapPost("/api/files/restore", async (FileRestoreRequest request, string sessionId, IFileHandler handler) => await handler.RestoreAsync(request, sessionId))
            .Produces<FileOperationItem>(StatusCodes.Status200OK, "application/json")
            .Produces<FileDocumentErrorResponse>(StatusCodes.Status409Conflict);
        return app;
    }
}
