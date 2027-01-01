using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Services.WebSockets;
using System.Net.WebSockets;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal static partial class ComputerUseEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/computer/snapshot", (HttpContext ctx) =>
        {
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            var sessionManager = ctx.RequestServices.GetRequiredService<TtyHostSessionManager>();
            var sessions = sessionManager.GetAllSessions();
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var s in sessions)
            {
                var label = !string.IsNullOrWhiteSpace(s.Topic) ? s.Topic
                    : !string.IsNullOrWhiteSpace(s.Name) ? s.Name
                    : !string.IsNullOrWhiteSpace(s.TerminalTitle) ? s.TerminalTitle
                    : s.Id;
                labels[s.Id] = label;
            }
            var snapshot = svc.GetSnapshot(sessions.Select(static s => s.Id), id => labels.GetValueOrDefault(id));
            return Results.Json(snapshot, AppJsonContext.Default.ComputerSessionSnapshotMessage);
        });

        app.MapGet("/api/computer/status", async (HttpContext ctx, string? sessionId, CancellationToken ct) =>
        {
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            var response = await svc.GetStatusAsync(effectiveSessionId, ct).ConfigureAwait(false);
            return Results.Json(response, AppJsonContext.Default.ComputerStatusResponse);
        });

        app.MapPost("/api/computer/sessions/{sessionId}/request", (HttpContext ctx, string sessionId) =>
        {
            try
            {
                var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
                var msg = svc.RequestSessionApproval(sessionId);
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

        app.MapPost("/api/computer/sessions/{sessionId}/approve", async (HttpContext ctx, string sessionId, ComputerApprovalRequest request, CancellationToken ct) =>
        {
            if (IsAgentCaller(ctx))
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
                var linkService = ctx.RequestServices.GetService<ConnectV3Service>();
                var msg = await svc.SetSessionApprovalAsync(sessionId, request, linkService, ct).ConfigureAwait(false);
                return Results.Json(msg, AppJsonContext.Default.ComputerSessionStateMessage);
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
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Remote connection attempt was cancelled." },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or TimeoutException)
            {
                return Results.Json(
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_REMOTE_ERROR", Error = ex.Message },
                    AppJsonContext.Default.ComputerErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/computer/remote", async (HttpContext ctx, ComputerRemoteRequest request, CancellationToken ct) =>
        {
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            var linkService = ctx.RequestServices.GetService<ConnectV3Service>();
            var policyService = ctx.RequestServices.GetService<EffectivePolicyService>();
            try
            {
                var response = await svc.HandleRemoteAsync(effectiveSessionId, request, linkService, policyService, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.ComputerRemoteResponse);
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
                    new ComputerErrorResponse { ErrorCode = "TLBX_COMPUTER_CANCELLED", Error = "Remote Computer Use request was cancelled." },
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
            string? reason,
            CancellationToken ct) =>
        {
            var requireApproval = RequiresApproval(ctx);
            var effectiveSessionId = ResolveSessionId(ctx, sessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.ListWindowsAsync(
                    effectiveSessionId,
                    titleContains,
                    processName,
                    includeMinimized ?? false,
                    requireApproval: requireApproval,
                    ct, reason).ConfigureAwait(false);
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
            var requireApproval = RequiresApproval(ctx);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var result = await svc.CaptureAsync(effectiveSessionId, request, requireApproval: requireApproval, ct).ConfigureAwait(false);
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
            var requireApproval = RequiresApproval(ctx);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var result = await svc.OcrAsync(effectiveSessionId, request, requireApproval: requireApproval, ct).ConfigureAwait(false);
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

        app.MapPost("/api/computer/batch", (HttpContext ctx, ComputerBatchRequest request, CancellationToken ct) =>
            RunBatchAsync(ctx, request, null, ct));
        app.MapPost("/api/computer/do", (HttpContext ctx, ComputerDoRequest request, CancellationToken ct) =>
            RunBatchAsync(ctx, null, request, ct));

        static async Task<IResult> RunBatchAsync(HttpContext ctx, ComputerBatchRequest? request, ComputerDoRequest? compact, CancellationToken ct)
        {
            var requireApproval = RequiresApproval(ctx);
            var effectiveSessionId = ResolveSessionId(ctx, request?.SessionId ?? compact?.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                request ??= compact!.Expand(OperatingSystem.IsMacOS());
                var response = await svc.ExecuteBatchAsync(effectiveSessionId, request, requireApproval: requireApproval, ct).ConfigureAwait(false);
                return compact is null
                    ? Results.Json(response, AppJsonContext.Default.ComputerBatchResponse)
                    : Results.Json(ComputerDoResponse.From(response), AppJsonContext.Default.ComputerDoResponse);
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
        }

        app.MapPost("/api/computer/ui-tree", async (HttpContext ctx, ComputerUiTreeRequest request, CancellationToken ct) =>
        {
            var requireApproval = RequiresApproval(ctx);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.GetUiTreeAsync(effectiveSessionId, request, requireApproval: requireApproval, ct).ConfigureAwait(false);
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
            var requireApproval = RequiresApproval(ctx);
            var effectiveSessionId = ResolveSessionId(ctx, request.SessionId);
            var svc = ctx.RequestServices.GetRequiredService<ComputerUseService>();
            try
            {
                var response = await svc.ClipboardAsync(effectiveSessionId, request, requireApproval: requireApproval, ct).ConfigureAwait(false);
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

        MapVision(app);
    }

    private static string? ResolveSessionId(HttpContext ctx, string? explicitSessionId)
    {
        if (!string.IsNullOrWhiteSpace(explicitSessionId))
        {
            return explicitSessionId;
        }
        if (ctx.Items.TryGetValue(TlbxMcpEndpoints.SessionItem, out var selfObj) && selfObj is string selfId && !string.IsNullOrWhiteSpace(selfId))
        {
            return selfId;
        }
        if (ctx.Request.Headers.TryGetValue("X-MidTerm-Session-Id", out var hdr) && !string.IsNullOrWhiteSpace(hdr.ToString()))
        {
            return hdr.ToString().Trim();
        }
        return null;
    }

    private static bool RequiresApproval(HttpContext ctx)
    {
        return IsAgentCaller(ctx);
    }

    private static bool IsAgentCaller(HttpContext ctx)
    {
        return ctx.Items.ContainsKey(TlbxMcpEndpoints.SessionItem)
            || ctx.Request.Headers.ContainsKey("X-MidTerm-Session-Id")
            || ctx.Request.Headers.ContainsKey("X-API-Key");
    }

    internal static async Task HandleRdpProxyWebSocketAsync(
        HttpContext context,
        AuthService auth,
        ConnectV3Service? link,
        ConnectV3PeerSessionService? peerSessions)
    {
        var identity = auth.AuthenticateRequestWithContext(context.Request);
        if (identity.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (identity.Method == RequestAuthMethod.ApiKey || IsAgentCaller(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var sessionId = context.Request.Query["sessionId"].ToString();
        var token = context.Request.Query["token"].ToString();
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (peerSessions is not null && peerSessions.TryResolveAlias(sessionId, out var route) && link is not null)
        {
            await RelayPeerComputerWebSocketAsync(
                context, auth, identity, link, route.PeerNodeId,
                $"/ws/computer/rdp-proxy?sessionId={Uri.EscapeDataString(route.RemoteSessionId)}&token={Uri.EscapeDataString(token)}",
                binaryOnly: true).ConfigureAwait(false);
            return;
        }

        var policyService = context.RequestServices.GetService<EffectivePolicyService>();
        if (policyService is not null && (!policyService.Policy.ComputerUse.Enabled || !policyService.Policy.Desktop.RdpEnabled))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var svc = context.RequestServices.GetRequiredService<ComputerUseService>();
        var target = svc.ValidateRdpBridgeToken(sessionId, token);
        if (target is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var lease = auth.TrackWebSocketAuthentication(identity, socket);
        await RemoteRdpProxy.HandleAsync(socket, target, link, context.RequestAborted).ConfigureAwait(false);
    }

    internal static async Task HandleRdpBridgeWebSocketAsync(
        HttpContext context,
        AuthService auth,
        ConnectV3Service? link,
        ConnectV3PeerSessionService? peerSessions)
    {
        var identity = auth.AuthenticateRequestWithContext(context.Request);
        if (identity.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (identity.Method == RequestAuthMethod.ApiKey || IsAgentCaller(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var sessionId = context.Request.Query["sessionId"].ToString();
        var token = context.Request.Query["token"].ToString();
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (peerSessions is not null && peerSessions.TryResolveAlias(sessionId, out var route) && link is not null)
        {
            await RelayPeerComputerWebSocketAsync(
                context, auth, identity, link, route.PeerNodeId,
                $"/ws/computer/rdp-bridge?sessionId={Uri.EscapeDataString(route.RemoteSessionId)}&token={Uri.EscapeDataString(token)}",
                binaryOnly: false).ConfigureAwait(false);
            return;
        }

        var policyService = context.RequestServices.GetService<EffectivePolicyService>();
        if (policyService is not null && (!policyService.Policy.ComputerUse.Enabled || !policyService.Policy.Desktop.RdpEnabled))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var svc = context.RequestServices.GetRequiredService<ComputerUseService>();
        if (svc.ValidateRdpBridgeToken(sessionId, token) is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var lease = auth.TrackWebSocketAuthentication(identity, socket);
        await svc.HandleRdpBridgeWebSocketAsync(sessionId, token, socket, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task RelayPeerComputerWebSocketAsync(
        HttpContext context,
        AuthService auth,
        RequestAuthentication identity,
        ConnectV3Service link,
        string peerNodeId,
        string peerPath,
        bool binaryOnly)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var lease = auth.TrackWebSocketAuthentication(identity, socket);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var ct = lifetime.Token;
        try
        {
            await using var peer = await link.OpenPeerWebSocketAsync(peerNodeId, peerPath, null, ct).ConfigureAwait(false);
            var read = Task.Run(async () =>
            {
                await foreach (var message in peer.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    var msgType = message.IsBinary ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
                    await socket.SendAsync(message.Payload, msgType, true, ct).ConfigureAwait(false);
                    await peer.AcknowledgeAsync(ct).ConfigureAwait(false);
                }
            }, ct);
            var write = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var (type, payload) = await WebSocketMessageReader.ReadAsync(socket, buffer, 16 * 1024 * 1024, ct).ConfigureAwait(false);
                    if (type == WebSocketMessageType.Close) return;
                    if (binaryOnly && type != WebSocketMessageType.Binary) return;
                    if (payload.IsEmpty) continue;
                    await peer.SendAsync(payload, type == WebSocketMessageType.Binary, ct).ConfigureAwait(false);
                }
            }, ct);
            await Task.WhenAny(read, write).ConfigureAwait(false);
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(read, write).ConfigureAwait(false); } catch { }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", timeout.Token).ConfigureAwait(false); }
            catch { }
        }
    }
}
