using Ai.Tlbx.Ade.Server.Services.Mcp;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal static class ComputerUseEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/computer/status", async (HttpContext ctx, string? sessionId, CancellationToken ct) =>
        {
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            var response = await svc.GetStatusAsync(effectiveSessionId, ct).ConfigureAwait(false);
            return Results.Json(response, AppJsonContext.Default.ComputerStatusResponse);
        });

        app.MapPost("/api/computer/sessions/{sessionId}/approve", (HttpContext ctx, string sessionId, ComputerApprovalRequest request) =>
        {
            if (ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem))
            {
                return Results.Json(
                    new ComputerErrorResponse
                    {
                        ErrorCode = "TLBX_COMPUTER_APPROVAL_USER_ONLY",
                        Error = "Computer Use approval must be granted by the user in the tlbx UI."
                    },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
                var msg = svc.SetSessionApproval(
                    sessionId,
                    request.Approved,
                    request.PreferredMonitorIndex,
                    request.ProtectSensitiveWindows);
                return Results.Json(msg, AppJsonContext.Default.ComputerSessionStateMessage);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_INVALID_ARGUMENT", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/sessions/{sessionId}/kill", (HttpContext ctx, string sessionId) =>
        {
            try
            {
                var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
                var msg = svc.KillSession(sessionId);
                return Results.Json(msg, AppJsonContext.Default.ComputerSessionStateMessage);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_INVALID_ARGUMENT", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet("/api/computer/windows", async (
            HttpContext ctx,
            string? sessionId,
            string? titleContains,
            string? processName,
            bool? includeMinimized,
            CancellationToken ct) =>
        {
            var isMcp = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.ListWindowsAsync(
                    effectiveSessionId,
                    titleContains,
                    processName,
                    includeMinimized ?? false,
                    requireApproval: isMcp,
                    ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.ComputerWindowsResponse);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/capture", async (HttpContext ctx, ComputerCaptureRequest request, CancellationToken ct) =>
        {
            var isMcp = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var result = await svc.CaptureAsync(effectiveSessionId, request, requireApproval: isMcp, ct).ConfigureAwait(false);
                return Results.Json(result, AppJsonContext.Default.ComputerCaptureResult);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Computer Use capture was cancelled." },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/ocr", async (HttpContext ctx, ComputerOcrRequest request, CancellationToken ct) =>
        {
            var isMcp = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var result = await svc.OcrAsync(effectiveSessionId, request, requireApproval: isMcp, ct).ConfigureAwait(false);
                return Results.Json(result, AppJsonContext.Default.ComputerOcrResult);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Computer Use OCR was cancelled." },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/batch", async (HttpContext ctx, ComputerBatchRequest request, CancellationToken ct) =>
        {
            var isMcp = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.ExecuteBatchAsync(effectiveSessionId, request, requireApproval: isMcp, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.ComputerBatchResponse);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Computer Use batch was cancelled by kill switch or timeout." },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/ui-tree", async (HttpContext ctx, ComputerUiTreeRequest request, CancellationToken ct) =>
        {
            var isMcp = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.GetUiTreeAsync(effectiveSessionId, request, requireApproval: isMcp, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.ComputerUiTreeResponse);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Computer Use UI tree query was cancelled." },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/clipboard", async (HttpContext ctx, ComputerClipboardRequest request, CancellationToken ct) =>
        {
            var isMcp = ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.ClipboardAsync(effectiveSessionId, request, requireApproval: isMcp, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.ComputerClipboardResponse);
            }
            catch (ComputerUseAccessException ex)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Computer Use clipboard operation was cancelled." },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet("/api/computer/captures/{fileName}", (HttpContext ctx, string fileName) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            var path = svc.ResolveCaptureFilePath(fileName);
            if (path is null)
            {
                return Results.NotFound();
            }

            var mime = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(path, mime);
        });
    }

    private static string? ResolveSessionId(HttpContext ctx, string? explicitSessionId)
    {
        if (!string.IsNullOrWhiteSpace(explicitSessionId))
        {
            return explicitSessionId;
        }
        return ctx.Items.TryGetValue(TlbxMcpEndpoints.SessionItem, out var selfObj) ? selfObj as string : null;
    }
}
