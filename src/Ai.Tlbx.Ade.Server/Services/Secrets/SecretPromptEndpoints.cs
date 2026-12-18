using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

internal static class SecretPromptEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/secrets/prompts/snapshot", (HttpContext ctx) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<SecretPromptService>();
            return Results.Json(svc.GetSnapshot(), AppJsonContext.Default.SecretPromptSnapshotMessage);
        });

        app.MapPost("/api/secrets/prompts/{requestId}/submit", (HttpContext ctx, string requestId, SecretPromptSubmitRequest request) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            var svc = ctx.RequestServices.GetRequiredService<SecretPromptService>();
            try
            {
                var result = svc.Submit(requestId, request?.Values);
                return Results.Json(result, AppJsonContext.Default.SecretPromptResult);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(
                    new SecretPromptErrorResponse { ErrorCode = "TLBX_SECRET_PROMPT_NOT_FOUND", Error = ex.Message },
                    AppJsonContext.Default.SecretPromptErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new SecretPromptErrorResponse { ErrorCode = "TLBX_SECRET_PROMPT_INVALID", Error = ex.Message },
                    AppJsonContext.Default.SecretPromptErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new SecretPromptErrorResponse { ErrorCode = "TLBX_SECRET_PROMPT_CONFLICT", Error = ex.Message },
                    AppJsonContext.Default.SecretPromptErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapPost("/api/secrets/prompts/{requestId}/cancel", (HttpContext ctx, string requestId, SecretPromptCancelRequest? request) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            var svc = ctx.RequestServices.GetRequiredService<SecretPromptService>();
            try
            {
                var result = svc.Cancel(requestId, request?.Reason);
                return Results.Json(result, AppJsonContext.Default.SecretPromptResult);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(
                    new SecretPromptErrorResponse { ErrorCode = "TLBX_SECRET_PROMPT_NOT_FOUND", Error = ex.Message },
                    AppJsonContext.Default.SecretPromptErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }
        });
    }

    private static IResult? RejectIfMcpCaller(HttpContext ctx)
    {
        if (ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem)
            || ctx.Request.Headers.ContainsKey("X-MidTerm-Session-Token")
            || ctx.Request.Headers.ContainsKey("X-Tlbx-Session-Token"))
        {
            return Results.Json(
                new SecretPromptErrorResponse
                {
                    ErrorCode = "TLBX_SECRET_PROMPT_UI_ONLY",
                    Error = "Credential prompts can only be submitted or cancelled by a human in the tlbx UI."
                },
                AppJsonContext.Default.SecretPromptErrorResponse,
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }
}
