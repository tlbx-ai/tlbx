using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

public sealed class ComputerSeeRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public string? WindowId { get; set; }
    public int? MonitorIndex { get; set; }
    public int[]? Area { get; set; }
    public string? Language { get; set; }
    public string[]? Expect { get; set; }
    public string[]? Fail { get; set; }
    public bool Image { get; set; } = true;
    public int MaxDimension { get; set; } = 960;
    public bool Diff { get; set; }

    internal ComputerRect? Region() => Area switch
    {
        null => null,
        [var x, var y, > 0 and <= 16384, > 0 and <= 16384] when (long)Area[2] * Area[3] <= 32000000 =>
            new ComputerRect { X = x, Y = y, Width = Area[2], Height = Area[3] },
        _ => throw new ArgumentException("Expected area [x,y,width,height] of at most 32 megapixels.")
    };
}

public sealed class ComputerWatchRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public string? WindowId { get; set; }
    public int[]? Area { get; set; }
    public string[]? Until { get; set; }
    public string[]? Fail { get; set; }
    public string? Language { get; set; }
    public int Seconds { get; set; } = 60;
    public string? Action { get; set; }
    public int WaitMs { get; set; }
}

public sealed class ComputerVisionResult
{
    public required string Status { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Frame { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Match { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ocr { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? Bounds { get; init; }
    [JsonPropertyName("_mcpImages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ComputerMcpImagePayload>? McpImages { get; init; }
}

internal static partial class ComputerUseEndpoints
{
    private static void MapVision(WebApplication app)
    {
        app.MapPost("/api/computer/run", (HttpContext ctx, ComputerRunRequest request, CancellationToken ct) =>
            VisionResultAsync(() => ctx.RequestServices.GetRequiredService<ComputerUseService>()
                .RunTerminalAsync(ResolveSessionId(ctx, request.SessionId), request,
                    ctx.RequestServices.GetRequiredService<SessionTelemetryService>(), ct)));
        app.MapPost("/api/computer/see", (HttpContext ctx, ComputerSeeRequest request, CancellationToken ct) =>
            VisionResultAsync(() => ctx.RequestServices.GetRequiredService<ComputerUseService>()
                .SeeAsync(ResolveSessionId(ctx, request.SessionId), request, RequiresApproval(ctx), ct)));
        app.MapPost("/api/computer/watch", (HttpContext ctx, ComputerWatchRequest request, CancellationToken ct) =>
            VisionResultAsync(() => ctx.RequestServices.GetRequiredService<ComputerUseService>()
                .WatchAsync(ResolveSessionId(ctx, request.SessionId), request, RequiresApproval(ctx),
                    ctx.RequestServices.GetRequiredService<SessionTelemetryService>(), ct)));
    }

    private static async Task<IResult> VisionResultAsync(Func<Task<ComputerVisionResult>> run)
    {
        try
        {
            return Results.Json(await run().ConfigureAwait(false), AppJsonContext.Default.ComputerVisionResult);
        }
        catch (Exception ex) when (ex is ComputerUseAccessException or OperationCanceledException or ArgumentException or InvalidOperationException or TimeoutException)
        {
            var code = ex is ComputerUseAccessException access ? access.ErrorCode : "TLBX_COMPUTER_ERROR";
            return Results.Json(new ComputerErrorResponse { ErrorCode = code, Error = ex.Message },
                AppJsonContext.Default.ComputerErrorResponse,
                statusCode: ex is ComputerUseAccessException ? 403 : ex is OperationCanceledException ? 409 : 400);
        }
    }
}
