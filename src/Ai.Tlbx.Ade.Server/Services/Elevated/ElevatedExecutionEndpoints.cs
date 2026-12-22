using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Elevated;

internal static class ElevatedExecutionEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/elevated/snapshot", (HttpContext ctx) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            return Results.Json(svc.GetSnapshot(), AppJsonContext.Default.ElevatedSnapshotMessage);
        });

        app.MapGet("/api/elevated/status", async (HttpContext ctx, string? peer, CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(peer))
            {
                return await ForwardStatusToPeerAsync(ctx, peer.Trim(), ct).ConfigureAwait(false);
            }

            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            return Results.Json(svc.GetStatus(), AppJsonContext.Default.ElevatedStatusResponse);
        });

        app.MapPost("/api/elevated/run", async (HttpContext ctx, ElevatedRunRequest request, CancellationToken ct) =>
        {
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            if (!string.IsNullOrWhiteSpace(request.Peer))
            {
                return await ForwardRunToPeerAsync(ctx, request, effectiveSessionId, ct).ConfigureAwait(false);
            }

            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            var sessionLabel = ResolveSessionLabel(ctx, effectiveSessionId);
            try
            {
                var response = await svc.RequestAndExecuteAsync(request, effectiveSessionId, sessionLabel, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.ElevatedRunResponse);
            }
            catch (ElevatedAccessException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_INVALID_ARGUMENT", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapGet("/api/elevated/{requestId}/script", (HttpContext ctx, string requestId) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            var script = svc.GetScriptSnapshot(requestId);
            if (script is null)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_SCRIPT_NOT_FOUND", Error = "Script snapshot not found or request already finished." },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }

            return Results.Json(script, AppJsonContext.Default.ElevatedScriptResponse);
        });

        app.MapPost("/api/elevated/{requestId}/approve", async (HttpContext ctx, string requestId, ElevatedApprovalRequest? request, CancellationToken ct) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            try
            {
                var item = await svc.ApproveAsync(requestId, request, ct).ConfigureAwait(false);
                return Results.Json(item, AppJsonContext.Default.ElevatedRequestItem);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_INVALID_ARGUMENT", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (ElevatedAccessException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = ex.ErrorCode, Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_NOT_FOUND", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_INVALID_STATE", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapPost("/api/elevated/sudo-password", async (HttpContext ctx, ElevatedApprovalRequest request, CancellationToken ct) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            try
            {
                await svc.StoreSudoPasswordAsync(request.SudoPassword, ct).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (Exception ex) when (ex is ElevatedAccessException or ArgumentException or InvalidOperationException)
            {
                return Results.Json(
                    new ElevatedErrorResponse
                    {
                        ErrorCode = (ex as ElevatedAccessException)?.ErrorCode ?? "TLBX_ELEVATED_INVALID_ARGUMENT",
                        Error = ex.Message,
                    },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: ex is ElevatedAccessException ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest);
            }
        });

        app.MapDelete("/api/elevated/sudo-password", (HttpContext ctx) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            ctx.RequestServices.GetRequiredService<ElevatedExecutionService>().DeleteSudoPassword();
            return Results.NoContent();
        });

        app.MapPost("/api/elevated/{requestId}/deny", (HttpContext ctx, string requestId, ElevatedDecisionRequest? request) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            try
            {
                var item = svc.Deny(requestId, request?.Reason);
                return Results.Json(item, AppJsonContext.Default.ElevatedRequestItem);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_NOT_FOUND", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }
        });

        app.MapPost("/api/elevated/{requestId}/kill", (HttpContext ctx, string requestId) =>
        {
            if (RejectIfMcpCaller(ctx) is { } forbidden) return forbidden;
            var svc = ctx.RequestServices.GetRequiredService<ElevatedExecutionService>();
            try
            {
                var item = svc.Kill(requestId);
                return Results.Json(item, AppJsonContext.Default.ElevatedRequestItem);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(
                    new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_NOT_FOUND", Error = ex.Message },
                    AppJsonContext.Default.ElevatedErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }
        });
    }

    private static IResult? RejectIfMcpCaller(HttpContext ctx)
    {
        if (ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem))
        {
            return Results.Json(
                new ElevatedErrorResponse
                {
                    ErrorCode = "TLBX_ELEVATED_APPROVAL_USER_ONLY",
                    Error = "Elevated execution approval, denial, and kill actions can only be performed by the human user in the tlbx UI.",
                },
                AppJsonContext.Default.ElevatedErrorResponse,
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }

    private static async Task<IResult> ForwardStatusToPeerAsync(HttpContext ctx, string peerQuery, CancellationToken ct)
    {
        var connectV3 = ctx.RequestServices.GetService<ConnectV3Service>();
        var peer = ResolveOnlinePeer(connectV3, peerQuery);
        if (connectV3 is null || peer is null)
        {
            return Results.Json(
                new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_PEER_NOT_FOUND", Error = $"Online Link peer '{peerQuery}' not found." },
                AppJsonContext.Default.ElevatedErrorResponse,
                statusCode: StatusCodes.Status404NotFound);
        }

        var (res, _, _, _) = await connectV3.SendPeerHttpRawAsync(peer.NodeId, "GET", "/api/elevated/status", null, null, ct).ConfigureAwait(false);
        return Results.Text(System.Text.Encoding.UTF8.GetString(res.Body), "application/json", statusCode: res.Status);
    }

    private static async Task<IResult> ForwardRunToPeerAsync(HttpContext ctx, ElevatedRunRequest request, string sessionId, CancellationToken ct)
    {
        var connectV3 = ctx.RequestServices.GetService<ConnectV3Service>();
        var peerQuery = request.Peer!.Trim();
        var peer = ResolveOnlinePeer(connectV3, peerQuery);
        if (connectV3 is null || peer is null)
        {
            return Results.Json(
                new ElevatedErrorResponse { ErrorCode = "TLBX_ELEVATED_PEER_NOT_FOUND", Error = $"Online Link peer '{peerQuery}' not found." },
                AppJsonContext.Default.ElevatedErrorResponse,
                statusCode: StatusCodes.Status404NotFound);
        }

        var forwarded = new ElevatedRunRequest
        {
            SessionId = sessionId,
            Purpose = request.Purpose,
            Executable = request.Executable,
            Args = request.Args,
            ScriptPath = request.ScriptPath,
            ScriptContent = request.ScriptContent,
            Interpreter = request.Interpreter,
            WorkingDirectory = request.WorkingDirectory,
            TimeoutSeconds = request.TimeoutSeconds,
            ApprovalTimeoutSeconds = request.ApprovalTimeoutSeconds,
            Peer = null,
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(forwarded, AppJsonContext.Default.ElevatedRunRequest);
        var (res, _, _, _) = await connectV3.SendPeerHttpRawAsync(peer.NodeId, "POST", "/api/elevated/run", "application/json", payload, ct).ConfigureAwait(false);
        return Results.Text(System.Text.Encoding.UTF8.GetString(res.Body), "application/json", statusCode: res.Status);
    }

    private static ConnectV3PeerInfo? ResolveOnlinePeer(ConnectV3Service? connectV3, string peerQuery)
    {
        if (connectV3 is null) return null;
        var peers = connectV3.GetScopeBoxPeers().Peers;
        foreach (var p in peers)
        {
            if (p.Online &&
                (string.Equals(p.NodeId, peerQuery, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(p.Name, peerQuery, StringComparison.OrdinalIgnoreCase)))
            {
                return p;
            }
        }
        return null;
    }

    private static string ResolveSessionId(HttpContext ctx, string? explicitSessionId)
    {
        if (ctx.Items.TryGetValue(TlbxMcpEndpoints.SessionItem, out var mcpObj) &&
            mcpObj is string mcpSession &&
            !string.IsNullOrWhiteSpace(mcpSession))
        {
            return mcpSession;
        }

        if (!string.IsNullOrWhiteSpace(explicitSessionId))
        {
            return explicitSessionId.Trim();
        }

        if (ctx.Request.Headers.TryGetValue("X-MidTerm-Session-Id", out var headerVal) &&
            !string.IsNullOrWhiteSpace(headerVal.ToString()))
        {
            return headerVal.ToString().Trim();
        }

        return "ad-hoc";
    }

    private static string ResolveSessionLabel(HttpContext ctx, string sessionId)
    {
        var sessionManager = ctx.RequestServices.GetService<TtyHostSessionManager>();
        var session = sessionManager?.GetSession(sessionId);
        if (session is null) return sessionId;
        if (!string.IsNullOrWhiteSpace(session.Topic)) return session.Topic;
        if (!string.IsNullOrWhiteSpace(session.Name)) return session.Name;
        if (!string.IsNullOrWhiteSpace(session.TerminalTitle)) return session.TerminalTitle;
        return sessionId;
    }
}
