using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Bench;

internal static class BenchEndpoints
{
    internal static void Map(WebApplication app,
        Func<WorkerBootstrapRequest, CancellationToken, Action<string>?, Task<IResult>> bootstrap)
    {
        var settings = app.Services.GetRequiredService<SettingsService>();
        var store = app.Services.GetRequiredService<BenchStore>();
        var group = app.MapGroup("/api/bench");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            if (!settings.Load().EnableBench) return Results.NotFound();
            try { return await next(context); }
            catch (KeyNotFoundException ex) { return Results.Text(ex.Message, statusCode: 404); }
            catch (ArgumentException ex) { return Results.Text(ex.Message, statusCode: 400); }
            catch (FormatException) { return Results.Text("Invalid attachment encoding.", statusCode: 400); }
            catch (InvalidOperationException ex) { return Results.Text(ex.Message, statusCode: 409); }
        });
        group.MapPost("/read", (BenchReadRequest request) =>
            Results.Json(store.Read(request), AppJsonContext.Default.BenchReadResponse));
        group.MapPost("/write", IResult (BenchWriteRequest request) =>
            store.Write(request) is { } item ? Results.Json(item, AppJsonContext.Default.BenchItem) : Results.NoContent());
        group.MapGet("/files/{id}/{fileId}", (string id, string fileId) =>
        {
            var (stream, name) = store.Download(id, fileId);
            return Results.File(stream, "application/octet-stream", name);
        });
        group.MapPost("/start", (BenchStartRequest request, CancellationToken ct) =>
            BenchLaunch.StartAsync(request, store, bootstrap, app.Services, ct));
    }
}
