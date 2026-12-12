using Ai.Tlbx.Ade.Server.Services.Mcp;

namespace Ai.Tlbx.Ade.Server.Services.Android;

internal static class AndroidDeviceEndpoints
{
    internal static void Map(WebApplication app)
    {
        MapTools(app.MapGroup("/api/android"));
        var automation = app.MapGroup("/api/android/automation").ExcludeFromDescription();
        automation.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var session = context.Request.Query["sessionId"].ToString();
            if (string.IsNullOrWhiteSpace(session)) return Results.BadRequest();
            context.Items[TlbxMcpEndpoints.SessionItem] = session;
            return await next(invocation).ConfigureAwait(false);
        });
        MapTools(automation);

        app.MapPost("/api/android/sessions/{sessionId}/approve", (HttpContext ctx, string sessionId, AndroidApprovalRequest request) =>
        {
            if (ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem))
            {
                return Results.Json(
                    new AndroidErrorResponse { Error = "TLBX_ANDROID_APPROVAL_USER_ONLY: Device approval must be granted by the user in the TLBX UI Device tab." },
                    AppJsonContext.Default.AndroidErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            try
            {
                var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
                var response = svc.SetSessionApproval(sessionId, request.Serial, request.Approved);
                return Results.Json(response, AppJsonContext.Default.AndroidApprovalResponse);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new AndroidErrorResponse { Error = ex.Message });
            }
        });

        app.MapGet("/api/android/devices/{serial}/screenshot-info", (HttpContext ctx, string serial, string? sessionId) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            if (!svc.TryGetLatestScreenshot(ResolveSessionId(ctx, sessionId), serial, out _, out var info))
            {
                return Results.NotFound();
            }
            return Results.Json(info, AppJsonContext.Default.AndroidScreenshotInfo);
        });

        app.MapGet("/api/android/devices/{serial}/screenshot.png", async (HttpContext ctx, string serial, string? sessionId, bool? fresh, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                if (fresh != true && svc.TryGetLatestScreenshot(effectiveSessionId, serial, out var cachedPng, out _))
                {
                    ctx.Response.Headers.CacheControl = "no-store";
                    return Results.File(cachedPng, "image/png");
                }

                await svc.CaptureScreenshotAsync(effectiveSessionId, serial, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                if (svc.TryGetLatestScreenshot(effectiveSessionId, serial, out var freshPng, out _))
                {
                    ctx.Response.Headers.CacheControl = "no-store";
                    return Results.File(freshPng, "image/png");
                }
                return Results.NotFound();
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (AdbProtocolException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/android/devices/{serial}/boot", async (HttpContext ctx, string serial, string? sessionId, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                await svc.BootIosSimulatorAsync(effectiveSessionId, serial, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Ok();
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex) when (ex is AdbProtocolException or ArgumentException)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/android/devices/{serial}/shutdown", async (HttpContext ctx, string serial, string? sessionId, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                await svc.ShutdownIosSimulatorAsync(effectiveSessionId, serial, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Ok();
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex) when (ex is AdbProtocolException or ArgumentException)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet("/api/android/artifacts/{id}", (HttpContext ctx, string id, string? sessionId) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            if (!svc.TryGetArtifact(id, out var entry) || entry.SessionId != ResolveSessionId(ctx, sessionId) || !File.Exists(entry.FilePath))
            {
                return Results.NotFound();
            }
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(entry.FilePath, entry.ContentType);
        });
    }

    // Only the six read/action tools can cross Link as automation. Approval stays UI-only.
    private static void MapTools(RouteGroupBuilder app)
    {
        app.MapGet("/devices", async (HttpContext ctx, string? sessionId, CancellationToken ct) =>
        {
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            var response = await svc.ListDevicesAsync(effectiveSessionId, ct).ConfigureAwait(false);
            return Results.Json(response, AppJsonContext.Default.AndroidDevicesResponse);
        });

        app.MapPost("/batch", async (HttpContext ctx, AndroidBatchRequest request, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                var response = await svc.ExecuteBatchAsync(effectiveSessionId, request, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AndroidBatchResponse);
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex) when (ex is AdbProtocolException or ArgumentException)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/screenshot", async (HttpContext ctx, string? sessionId, string? serial, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                var info = await svc.CaptureScreenshotAsync(effectiveSessionId, serial, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Json(info, AppJsonContext.Default.AndroidScreenshotInfo);
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (AdbProtocolException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet("/ui-tree", async (HttpContext ctx, string? sessionId, string? serial, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                var tree = await svc.DumpUiTreeAsync(effectiveSessionId, serial, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Json(tree, AppJsonContext.Default.AndroidUiTreeResponse);
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (AdbProtocolException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/screenrecord", async (HttpContext ctx, AndroidScreenrecordRequest request, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                var response = await svc.RecordScreenAsync(effectiveSessionId, request.Serial, request.DurationSeconds, request.BitRate, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AndroidScreenrecordResponse);
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (AdbProtocolException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet("/logcat", async (HttpContext ctx, string? sessionId, string? serial, string? package, string? tag, int? lines, CancellationToken ct) =>
        {
            var isMcpCall = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<AndroidDeviceService>();
            try
            {
                var response = await svc.ReadLogcatAsync(effectiveSessionId, serial, package, tag, lines, requireSessionApproval: isMcpCall, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AndroidLogcatResponse);
            }
            catch (AndroidApprovalRequiredException ex)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex) when (ex is AdbProtocolException or ArgumentException)
            {
                return Results.Json(new AndroidErrorResponse { Error = ex.Message }, AppJsonContext.Default.AndroidErrorResponse, statusCode: StatusCodes.Status400BadRequest);
            }
        });
    }

    private static string? ResolveSessionId(HttpContext ctx, string? explicitSessionId)
    {
        if (ctx.Items.TryGetValue(TlbxMcpEndpoints.SessionItem, out var mcpSelf) && mcpSelf is string selfId && !string.IsNullOrWhiteSpace(selfId))
        {
            return selfId;
        }
        return explicitSessionId;
    }
}
