using System.Text.Json;
using Ai.Tlbx.Ade.Server.Models.Mods;
using Microsoft.AspNetCore.Http;

namespace Ai.Tlbx.Ade.Server.Services.Mods;

public static class ModEndpoints
{
    public static void MapModEndpoints(WebApplication app, ModStorageService mods)
    {
        app.MapGet("/api/mods", (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(mods.ListMods(), AppJsonContext.Default.ModListResponse);
        });

        app.MapGet("/api/mods/runtime", (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(mods.GetRuntimeSnapshot(), AppJsonContext.Default.ModRuntimeSnapshot);
        });

        app.MapGet("/api/mods/spec", (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(mods.GetSpec(), AppJsonContext.Default.ModSpecResponse);
        });

        app.MapGet("/api/mods/status", (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(mods.GetClientStatus(), AppJsonContext.Default.ModStatusResponse);
        });

        app.MapPost("/api/mods/status", async (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModStatusReportRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModStatusReportRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            mods.ReportClientStatus(request);
            return Results.NoContent();
        });

        app.MapPatch("/api/mods/config", async (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModGlobalConfigPatchRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModGlobalConfigPatchRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            var snapshot = mods.PatchGlobalConfig(request);
            return Results.Json(snapshot, AppJsonContext.Default.ModRuntimeSnapshot);
        });

        app.MapPut("/api/mods/{id}", async (string id, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModUpsertRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModUpsertRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            return ExecuteModMutation(() => Results.Json(mods.UpsertMod(id, request), AppJsonContext.Default.ModInfoDto));
        });

        app.MapPut("/api/mods/{id}/file", async (string id, string path, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModWriteFileRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModWriteFileRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            return ExecuteModMutation(() => Results.Json(mods.WriteFile(id, path, request), AppJsonContext.Default.ModInfoDto));
        });

        app.MapDelete("/api/mods/{id}/file", (string id, string path, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return ExecuteModMutation(() => Results.Json(mods.DeleteFile(id, path), AppJsonContext.Default.ModInfoDto));
        });

        app.MapPatch("/api/mods/{id}/state", async (string id, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModStatePatchRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModStatePatchRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            return ExecuteModMutation(() => Results.Json(mods.PatchModState(id, request), AppJsonContext.Default.ModInfoDto));
        });

        app.MapPost("/api/mods/{id}/fetch-asset", async Task<IResult> (string id, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModFetchAssetRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModFetchAssetRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            return await ExecuteModMutationAsync(async () =>
            {
                var result = await mods.FetchAssetAsync(id, request, context.RequestAborted);
                return Results.Json(result, AppJsonContext.Default.ModFetchAssetResponse);
            });
        });

        app.MapPost("/api/mods/import", async (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (!context.Request.HasFormContentType)
                return Results.Problem(title: "Invalid upload", detail: "Expected multipart/form-data with a .tlbxmod.zip file.", statusCode: StatusCodes.Status400BadRequest);

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var file = form.Files.Count > 0 ? form.Files[0] : null;
            if (file is null || file.Length == 0)
                return Results.Problem(title: "Missing archive", detail: "No mod archive file provided.", statusCode: StatusCodes.Status400BadRequest);

            bool? enable = null;
            if (form.TryGetValue("enable", out var enableVal) && bool.TryParse(enableVal.ToString(), out var parsedEnable))
            {
                enable = parsedEnable;
            }

            return await ExecuteModMutationAsync(async () =>
            {
                await using var stream = file.OpenReadStream();
                var info = await mods.ImportZipAsync(stream, enable, "imported-zip", context.RequestAborted);
                return Results.Json(info, AppJsonContext.Default.ModInfoDto);
            });
        }).DisableAntiforgery();

        app.MapPost("/api/mods/import-path", async (HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            ModImportPathRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    AppJsonContext.Default.ModImportPathRequest,
                    context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Invalid JSON", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
                return Results.BadRequest();

            return await ExecuteModMutationAsync(async () =>
            {
                var info = await mods.ImportPathAsync(request.Path, request.Enable, context.RequestAborted);
                return Results.Json(info, AppJsonContext.Default.ModInfoDto);
            });
        });

        app.MapGet("/api/mods/{id}/export", (string id, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return ExecuteModMutation(() =>
            {
                var zipBytes = mods.ExportZip(id);
                var safeId = ModStorageService.ValidateModId(id);
                return Results.File(zipBytes, "application/zip", $"{safeId}.tlbxmod.zip");
            });
        });

        app.MapDelete("/api/mods/{id}", (string id, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return ExecuteModMutation(() =>
            {
                var deleted = mods.DeleteMod(id);
                return deleted ? Results.NoContent() : Results.NotFound();
            });
        });

        app.MapGet("/api/mods/assets/{id}/{rev:long}/{*path}", (string id, long rev, string path, HttpContext context) =>
        {
            if (!RequestAccessContext.HasFullUserAccess(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (!mods.TryResolveAssetFile(id, path, out var fullPath, out var contentType))
            {
                return Results.NotFound();
            }

            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(fullPath, contentType);
        });
    }

    private static IResult ExecuteModMutation(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Invalid mod request", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(title: "Mod not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (FileNotFoundException ex)
        {
            return Results.Problem(title: "File not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Mod operation failed", detail: ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    private static async Task<IResult> ExecuteModMutationAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Invalid mod request", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(title: "Mod not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (FileNotFoundException ex)
        {
            return Results.Problem(title: "File not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Mod operation failed", detail: ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }
}
