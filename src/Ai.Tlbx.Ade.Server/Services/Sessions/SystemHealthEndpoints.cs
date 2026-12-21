using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public static class SystemHealthEndpoints
{
    public static void MapSystemHealthEndpoints(
        WebApplication app,
        SystemHealthService healthService)
    {
        app.MapGet("/api/system-health", async (string? workspace, bool? refresh, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(
                    await healthService.GetHealthAsync(workspace, refresh ?? false, ct).ConfigureAwait(false),
                    AppJsonContext.Default.SystemHealthReportDto);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
        });

        app.MapPost("/api/system-health/repair-mcp", async (SystemHealthRepairRequestDto request, CancellationToken ct) =>
        {
            var result = await healthService.RepairMcpAsync(request, ct).ConfigureAwait(false);
            return Results.Json(result, AppJsonContext.Default.SystemHealthRepairResponseDto, statusCode: result.Success ? 200 : 400);
        });

        app.MapPost("/api/system-health/update-harness", async (SystemHealthUpdateRequestDto request, CancellationToken ct) =>
        {
            var result = await healthService.UpdateHarnessAsync(request, ct).ConfigureAwait(false);
            return Results.Json(result, AppJsonContext.Default.SystemHealthUpdateResponseDto, statusCode: result.Success ? 200 : 400);
        });
    }
}
