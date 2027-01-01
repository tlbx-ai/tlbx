using System.Text.Json;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Transparently proxies:
/// 1) Explicit peer proxy requests: /api/connect/v3/peer-proxy/{peerId}/{*rest}
/// 2) Session-scoped REST calls whose session ID is a federated remote alias ('r' + 7 hex):
///    - /api/sessions/{aliasId} and /api/sessions/{aliasId}/...
///    - /api/... ?sessionId={aliasId}
/// </summary>
public static class ConnectV3PeerProxyMiddleware
{
    private const string ExplicitPrefix = "/api/connect/v3/peer-proxy/";
    private const string SessionsPrefix = "/api/sessions/";
    private const string ComputerSessionsPrefix = "/api/computer/sessions/";
    private const int MaxProxyBodyBytes = 16 * 1024 * 1024;

    public static IApplicationBuilder UseConnectV3PeerProxy(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var path = context.Request.Path.Value ?? string.Empty;
            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                await next().ConfigureAwait(false);
                return;
            }

            // 1) Explicit peer proxy: /api/connect/v3/peer-proxy/{peerId}/{rest}
            if (path.StartsWith(ExplicitPrefix, StringComparison.Ordinal))
            {
                var remainder = path[ExplicitPrefix.Length..];
                var slash = remainder.IndexOf('/', StringComparison.Ordinal);
                if (slash > 0)
                {
                    var peerSelector = Uri.UnescapeDataString(remainder[..slash]);
                    var targetPath = remainder[slash..] + context.Request.QueryString.Value;
                    await ForwardExplicitPeerRequestAsync(context, peerSelector, targetPath).ConfigureAwait(false);
                    return;
                }
            }

            if (context.Request.Path.StartsWithSegments("/api/android", StringComparison.OrdinalIgnoreCase))
            {
                if (!await TryForwardDeviceAsync(context, automation: false).ConfigureAwait(false))
                    await next().ConfigureAwait(false);
                return;
            }

            var peerSessions = context.RequestServices.GetService<ConnectV3PeerSessionService>();
            if (peerSessions is null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            // 2a-computer) Path-based Computer Use session proxy: /api/computer/sessions/{aliasId}/(approve|kill|request)
            if (path.StartsWith(ComputerSessionsPrefix, StringComparison.Ordinal))
            {
                var afterComp = path[ComputerSessionsPrefix.Length..];
                var slashIdx = afterComp.IndexOf('/', StringComparison.Ordinal);
                var candidateId = slashIdx >= 0 ? afterComp[..slashIdx] : afterComp;
                if (ConnectV3PeerSessionService.IsPeerAliasId(candidateId)
                    && peerSessions.TryResolveAlias(candidateId, out var compRoute))
                {
                    var suffix = slashIdx >= 0 ? afterComp[slashIdx..] : string.Empty;
                    var targetPath = $"{ComputerSessionsPrefix}{compRoute.RemoteSessionId}{suffix}{context.Request.QueryString.Value}";
                    await ForwardComputerSessionActionAsync(context, peerSessions, compRoute, targetPath).ConfigureAwait(false);
                    return;
                }
            }

            // 2a) Path-based session proxy: /api/sessions/{aliasId}(/.*)?
            if (path.StartsWith(SessionsPrefix, StringComparison.Ordinal))
            {
                var afterSessions = path[SessionsPrefix.Length..];
                var slashIdx = afterSessions.IndexOf('/', StringComparison.Ordinal);
                var candidateId = slashIdx >= 0 ? afterSessions[..slashIdx] : afterSessions;
                if (ConnectV3PeerSessionService.IsPeerAliasId(candidateId)
                    && peerSessions.TryResolveAlias(candidateId, out var route))
                {
                    var suffix = slashIdx >= 0 ? afterSessions[slashIdx..] : string.Empty;
                    var rewrittenQuery = RewriteQuerySessionId(context.Request.QueryString.Value, candidateId, route.RemoteSessionId);
                    var targetPath = $"{SessionsPrefix}{route.RemoteSessionId}{suffix}{rewrittenQuery}";
                    var isExactSessionGet = string.IsNullOrEmpty(suffix)
                        && HttpMethods.IsGet(context.Request.Method);
                    var isExactSessionDelete = string.IsNullOrEmpty(suffix)
                        && HttpMethods.IsDelete(context.Request.Method);

                    await ForwardSessionScopedRequestAsync(
                        context,
                        peerSessions,
                        route,
                        targetPath,
                        isExactSessionGet,
                        isExactSessionDelete).ConfigureAwait(false);
                    return;
                }
            }

            // 2b) Query-based session proxy: /api/... ?sessionId={aliasId}
            if (context.Request.Query.TryGetValue("sessionId", out var qSid))
            {
                var candidateId = qSid.FirstOrDefault();
                if (ConnectV3PeerSessionService.IsPeerAliasId(candidateId)
                    && peerSessions.TryResolveAlias(candidateId, out var route))
                {
                    var rewrittenQuery = RewriteQuerySessionId(context.Request.QueryString.Value, candidateId!, route.RemoteSessionId);
                    var targetPath = path + rewrittenQuery;
                    await ForwardSessionScopedRequestAsync(
                        context,
                        peerSessions,
                        route,
                        targetPath,
                        isExactSessionGet: false,
                        isExactSessionDelete: false).ConfigureAwait(false);
                    return;
                }
            }

            // 2c) JSON body-based session proxy: /api/command-bay/queue, /api/manager-bar/queue, and /api/computer/*
            if (HttpMethods.IsPost(context.Request.Method)
                && (string.Equals(path, "/api/command-bay/queue", StringComparison.Ordinal)
                    || string.Equals(path, "/api/manager-bar/queue", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/capture", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/ocr", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/batch", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/do", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/see", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/watch", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/ui-tree", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/clipboard", StringComparison.Ordinal)
                    || string.Equals(path, "/api/computer/remote", StringComparison.Ordinal))
                && context.Request.HasJsonContentType())
            {
                context.Request.EnableBuffering();
                var rawBody = await ReadRequestBodyAsync(context).ConfigureAwait(false);
                if (rawBody is { Length: > 0 } && TryExtractJsonSessionId(rawBody, out var bodySid)
                    && ConnectV3PeerSessionService.IsPeerAliasId(bodySid)
                    && peerSessions.TryResolveAlias(bodySid, out var bodyRoute))
                {
                    var rewrittenJson = System.Text.Encoding.UTF8.GetString(rawBody)
                        .Replace($"\"{bodyRoute.AliasId}\"", $"\"{bodyRoute.RemoteSessionId}\"", StringComparison.Ordinal);
                    var rewrittenBytes = System.Text.Encoding.UTF8.GetBytes(rewrittenJson);
                    var targetPath = path + context.Request.QueryString.Value;
                    await ForwardBodySessionScopedRequestAsync(
                        context,
                        bodyRoute,
                        targetPath,
                        rewrittenBytes).ConfigureAwait(false);
                    return;
                }
                context.Request.Body.Position = 0;
            }

            await next().ConfigureAwait(false);
        });
    }

    internal static string DeviceQuery(HttpRequest request, PeerSessionRoute route)
    {
        var query = QueryString.Create(request.Query.Where(pair =>
            !pair.Key.Equals("sessionId", StringComparison.OrdinalIgnoreCase)));
        return query.Add("sessionId", route.RemoteSessionId).ToUriComponent();
    }

    // MCP invokes endpoint delegates directly, so both dispatch paths enter here.
    internal static async Task<bool> TryForwardDeviceAsync(HttpContext context, bool automation)
    {
        var request = context.Request;
        var path = request.Path.Value!;
        const string approvals = "/api/android/sessions/";
        var approval = path.StartsWith(approvals, StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("/approve", StringComparison.OrdinalIgnoreCase);
        var query = request.Query["sessionId"];
        var session = query.FirstOrDefault();
        var pathSession = approval ? path[approvals.Length..].Split('/')[0] : null;
        JsonObject? body = null;
        string? bodySession = null;
        if ((path.Equals("/api/android/batch", StringComparison.OrdinalIgnoreCase) || path.Equals("/api/android/screenrecord", StringComparison.OrdinalIgnoreCase))
            && request.HasJsonContentType())
        {
            request.EnableBuffering();
            var bytes = await ReadRequestBodyAsync(context).ConfigureAwait(false);
            request.Body.Position = 0;
            if (bytes is { Length: > 0 })
            {
                try
                {
                    body = JsonNode.Parse(bytes, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject;
                    if (body?["sessionId"] is JsonValue value) value.TryGetValue(out bodySession);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    await WriteProblemAsync(context, 400, "Invalid device request body.").ConfigureAwait(false);
                    return true;
                }
            }
        }

        session ??= pathSession ?? bodySession;
        if (query.Count > 1 || (pathSession is not null && pathSession != session)
            || (bodySession is not null && bodySession != session))
        {
            await WriteProblemAsync(context, 400, "Conflicting device session identifiers.").ConfigureAwait(false);
            return true;
        }
        if (!ConnectV3PeerSessionService.IsPeerAliasId(session)) return false;

        var peers = context.RequestServices.GetRequiredService<ConnectV3PeerSessionService>();
        if (!peers.TryResolveAlias(session, out var route))
        {
            await WriteProblemAsync(context, 404, "The Link device session is unavailable.").ConfigureAwait(false);
            return true;
        }

        if (approval) path = approvals + Uri.EscapeDataString(route.RemoteSessionId) + "/approve";
        // An older target must reject remote tool calls instead of running them as UI requests.
        if (automation) path = "/api/android/automation" + path["/api/android".Length..];
        byte[]? payload;
        if (body is not null)
        {
            body["sessionId"] = route.RemoteSessionId;
            payload = JsonSerializer.SerializeToUtf8Bytes(body, Mcp.McpJsonContext.Default.JsonObject);
        }
        else
        {
            payload = await ReadRequestBodyAsync(context).ConfigureAwait(false);
        }

        var link = context.RequestServices.GetRequiredService<ConnectV3Service>();
        try
        {
            var (response, _, _, _) = await link.SendPeerHttpRawAsync(route.PeerNodeId, request.Method,
                path + DeviceQuery(request, route), request.ContentType, payload, context.RequestAborted).ConfigureAwait(false);
            var result = response.Body;
            if (response.Status is >= 200 and < 300 && result.Length > 0 &&
                (approval || path.EndsWith("/batch", StringComparison.Ordinal) ||
                 path.EndsWith("/screenshot", StringComparison.Ordinal) || path.EndsWith("/screenrecord", StringComparison.Ordinal))
                && JsonNode.Parse(result) is JsonObject data)
            {
                if (approval) data["sessionId"] = route.AliasId;
                ScopeArtifact(data, route.AliasId);
                if (data["screenshot"] is JsonObject screenshot) ScopeArtifact(screenshot, route.AliasId);
                result = JsonSerializer.SerializeToUtf8Bytes(data, Mcp.McpJsonContext.Default.JsonObject);
            }
            await WriteProxyResponseAsync(context, response.Status, response.Headers, result).ConfigureAwait(false);
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested &&
            ex is ArgumentException or InvalidOperationException or IOException or TimeoutException or OperationCanceledException or JsonException)
        {
            await WriteProblemAsync(context, 502, ex.Message).ConfigureAwait(false);
        }
        return true;
    }

    private static void ScopeArtifact(JsonObject data, string alias)
    {
        if (data["artifactUrl"]?.GetValue<string>() is { } url && url.StartsWith("/api/android/artifacts/", StringComparison.Ordinal))
            data["artifactUrl"] = url.Split('?')[0] + QueryString.Create("sessionId", alias).ToUriComponent();
    }

    private static async Task ForwardExplicitPeerRequestAsync(
        HttpContext context,
        string peerSelector,
        string targetPath)
    {
        var connectV3 = context.RequestServices.GetRequiredService<ConnectV3Service>();
        var peerSessions = context.RequestServices.GetRequiredService<ConnectV3PeerSessionService>();

        var isSessionCreate = HttpMethods.IsPost(context.Request.Method)
            && (string.Equals(targetPath, "/api/sessions", StringComparison.Ordinal)
                || targetPath.StartsWith("/api/sessions?", StringComparison.Ordinal));
        var isWorkerBootstrap = HttpMethods.IsPost(context.Request.Method)
            && (string.Equals(targetPath, "/api/workers/bootstrap", StringComparison.Ordinal)
                || targetPath.StartsWith("/api/workers/bootstrap?", StringComparison.Ordinal));

        var bodyBytes = await ReadRequestBodyAsync(context).ConfigureAwait(false);
        try
        {
            if (!isSessionCreate && !isWorkerBootstrap)
            {
                await StreamProxyResponseAsync(connectV3, peerSelector, context, targetPath, bodyBytes).ConfigureAwait(false);
                return;
            }

            var (res, peerNodeId, peerName, peerOs) = await connectV3.SendPeerHttpRawAsync(
                peerSelector,
                context.Request.Method,
                targetPath,
                context.Request.ContentType,
                bodyBytes,
                context.RequestAborted).ConfigureAwait(false);

            var outBody = res.Body;

            if (isSessionCreate && res.Status is >= 200 and < 300 && outBody.Length > 0)
            {
                var created = JsonSerializer.Deserialize(outBody, AppJsonContext.Default.SessionInfoDto);
                if (created is not null && !string.IsNullOrEmpty(created.Id))
                {
                    var rewritten = peerSessions.RegisterCreatedRemoteSession(peerNodeId, peerName, peerOs, created);
                    outBody = JsonSerializer.SerializeToUtf8Bytes(rewritten, AppJsonContext.Default.SessionInfoDto);
                }
            }
            else if (isWorkerBootstrap && res.Status is >= 200 and < 300 && outBody.Length > 0)
            {
                var bootstrap = JsonSerializer.Deserialize(outBody, AppJsonContext.Default.WorkerBootstrapResponse);
                if (bootstrap?.Session is not null && !string.IsNullOrEmpty(bootstrap.Session.Id))
                {
                    bootstrap.Session = peerSessions.RegisterCreatedRemoteSession(peerNodeId, peerName, peerOs, bootstrap.Session);
                    outBody = JsonSerializer.SerializeToUtf8Bytes(bootstrap, AppJsonContext.Default.WorkerBootstrapResponse);
                }
            }

            await WriteProxyResponseAsync(context, res.Status, res.Headers, outBody).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteProblemAsync(context, 400, ex.Message).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await WriteProblemAsync(context, 409, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            await WriteProblemAsync(context, 502, ex.Message).ConfigureAwait(false);
        }
    }

    private static async Task ForwardSessionScopedRequestAsync(
        HttpContext context,
        ConnectV3PeerSessionService peerSessions,
        PeerSessionRoute route,
        string targetPath,
        bool isExactSessionGet,
        bool isExactSessionDelete)
    {
        var connectV3 = context.RequestServices.GetRequiredService<ConnectV3Service>();
        var bodyBytes = await ReadRequestBodyAsync(context).ConfigureAwait(false);
        try
        {
            if (!isExactSessionGet && !isExactSessionDelete)
            {
                await StreamProxyResponseAsync(connectV3, route.PeerNodeId, context, targetPath, bodyBytes).ConfigureAwait(false);
                return;
            }

            var (res, _, _, _) = await connectV3.SendPeerHttpRawAsync(
                route.PeerNodeId,
                context.Request.Method,
                targetPath,
                context.Request.ContentType,
                bodyBytes,
                context.RequestAborted).ConfigureAwait(false);

            var outBody = res.Body;
            if (isExactSessionDelete && res.Status is >= 200 and < 300)
            {
                peerSessions.RemoveRemoteSession(route.AliasId);
            }
            else if (isExactSessionGet && res.Status is >= 200 and < 300 && outBody.Length > 0)
            {
                var dto = JsonSerializer.Deserialize(outBody, AppJsonContext.Default.SessionInfoDto);
                if (dto is not null && !string.IsNullOrEmpty(dto.Id))
                {
                    var rewritten = ConnectV3PeerSessionService.RewriteRemoteSession(route.PeerNodeId, route.PeerName, route.PeerPlatform, dto);
                    outBody = JsonSerializer.SerializeToUtf8Bytes(rewritten, AppJsonContext.Default.SessionInfoDto);
                }
            }

            await WriteProxyResponseAsync(context, res.Status, res.Headers, outBody).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteProblemAsync(context, 400, ex.Message).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await WriteProblemAsync(context, 409, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            await WriteProblemAsync(context, 502, ex.Message).ConfigureAwait(false);
        }
    }

    private static bool TryExtractJsonSessionId(byte[] utf8Json, out string? sessionId)
    {
        sessionId = null;
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("sessionId", out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                sessionId = prop.GetString();
                return !string.IsNullOrEmpty(sessionId);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON; local endpoint will validate.
        }
        return false;
    }

    private static async Task ForwardBodySessionScopedRequestAsync(
        HttpContext context,
        PeerSessionRoute route,
        string targetPath,
        byte[] rewrittenBody)
    {
        var connectV3 = context.RequestServices.GetRequiredService<ConnectV3Service>();
        try
        {
            var (res, _, _, _) = await connectV3.SendPeerHttpRawAsync(
                route.PeerNodeId,
                context.Request.Method,
                targetPath,
                context.Request.ContentType ?? "application/json",
                rewrittenBody,
                context.RequestAborted).ConfigureAwait(false);

            var outBody = res.Body;
            if (outBody.Length > 0)
            {
                var text = System.Text.Encoding.UTF8.GetString(outBody);
                if (text.Contains(route.RemoteSessionId, StringComparison.Ordinal))
                {
                    outBody = System.Text.Encoding.UTF8.GetBytes(
                        text.Replace($"\"{route.RemoteSessionId}\"", $"\"{route.AliasId}\"", StringComparison.Ordinal));
                }
            }

            await WriteProxyResponseAsync(context, res.Status, res.Headers, outBody).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteProblemAsync(context, 400, ex.Message).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await WriteProblemAsync(context, 409, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            await WriteProblemAsync(context, 502, ex.Message).ConfigureAwait(false);
        }
    }

    private static string RewriteQuerySessionId(string? queryString, string aliasId, string remoteSessionId)
    {
        if (string.IsNullOrEmpty(queryString)) return string.Empty;
        return queryString.Replace(aliasId, remoteSessionId, StringComparison.Ordinal);
    }

    private static async Task<byte[]?> ReadRequestBodyAsync(HttpContext context)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            return null;
        if (context.Request.ContentLength is 0)
            return null;

        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxProxyBodyBytes)
                throw new InvalidDataException("Peer proxy request body exceeds limit.");
            ms.Write(buffer, 0, read);
        }
        return total > 0 ? ms.ToArray() : null;
    }

    private static Task StreamProxyResponseAsync(
        ConnectV3Service connectV3,
        string peerSelector,
        HttpContext context,
        string targetPath,
        byte[]? bodyBytes)
    {
        var rangeHeader = context.Request.Headers.Range.FirstOrDefault();
        return connectV3.StreamPeerHttpAsync(
            peerSelector,
            context.Request.Method,
            targetPath,
            context.Request.ContentType,
            bodyBytes,
            rangeHeader,
            (status, headers) =>
            {
                ApplyProxyHeaders(context, status, headers, includeLength: true);
                return Task.CompletedTask;
            },
            chunk => context.Response.Body.WriteAsync(chunk, context.RequestAborted).AsTask(),
            context.RequestAborted);
    }

    private static void ApplyProxyHeaders(
        HttpContext context,
        int status,
        Dictionary<string, string> headers,
        bool includeLength)
    {
        context.Response.StatusCode = status is >= 100 and < 600 ? status : 502;
        if (headers.TryGetValue("Content-Type", out var contentType) && !string.IsNullOrWhiteSpace(contentType))
            context.Response.ContentType = contentType;
        if (headers.TryGetValue("Cache-Control", out var cacheControl) && !string.IsNullOrWhiteSpace(cacheControl))
            context.Response.Headers.CacheControl = cacheControl;
        if (headers.TryGetValue("Content-Disposition", out var disposition) && !string.IsNullOrWhiteSpace(disposition))
            context.Response.Headers.ContentDisposition = disposition;
        if (headers.TryGetValue("Accept-Ranges", out var acceptRanges) && !string.IsNullOrWhiteSpace(acceptRanges))
            context.Response.Headers.AcceptRanges = acceptRanges;
        if (headers.TryGetValue("Content-Range", out var contentRange) && !string.IsNullOrWhiteSpace(contentRange))
            context.Response.Headers.ContentRange = contentRange;
        if (includeLength && headers.TryGetValue("Content-Length", out var contentLength)
            && long.TryParse(contentLength, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedLength))
            context.Response.ContentLength = parsedLength;
    }

    private static async Task ForwardComputerSessionActionAsync(
        HttpContext context,
        ConnectV3PeerSessionService peerSessions,
        PeerSessionRoute route,
        string targetPath)
    {
        var connectV3 = context.RequestServices.GetService<ConnectV3Service>();
        if (connectV3 is null)
        {
            await WriteProblemAsync(context, 503, "Connect v3 service is unavailable.").ConfigureAwait(false);
            return;
        }

        var body = await ReadRequestBodyAsync(context).ConfigureAwait(false);
        var contentType = context.Request.ContentType;
        try
        {
            var (res, _, _, _) = await connectV3.SendPeerHttpRawAsync(
                route.PeerNodeId,
                context.Request.Method,
                targetPath,
                contentType,
                body,
                context.RequestAborted).ConfigureAwait(false);

            var outBody = res.Body;
            if (res.Status is >= 200 and < 300 && res.Body.Length > 0)
            {
                try
                {
                    var msg = JsonSerializer.Deserialize(res.Body, AppJsonContext.Default.ComputerSessionStateMessage);
                    if (msg is not null)
                    {
                        msg.SessionId = route.AliasId;
                        msg.RemoteSessionId = route.RemoteSessionId;
                        msg.OriginPeerNodeId = route.PeerNodeId;
                        msg.OriginPeerName = route.PeerName;
                        msg.OriginPeerPlatform = route.PeerPlatform;
                        outBody = JsonSerializer.SerializeToUtf8Bytes(msg, AppJsonContext.Default.ComputerSessionStateMessage);
                    }
                }
                catch
                {
                    // Return raw peer body if deserialization fails.
                }
                peerSessions.TriggerRefresh();
            }

            await WriteProxyResponseAsync(context, res.Status, res.Headers, outBody).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await WriteProblemAsync(context, 502, $"Peer computer-use action failed: {ex.Message}").ConfigureAwait(false);
        }
    }

    private static async Task WriteProxyResponseAsync(
        HttpContext context,
        int status,
        Dictionary<string, string> headers,
        byte[] body)
    {
        ApplyProxyHeaders(context, status, headers, includeLength: false);
        if (body.Length > 0)
        {
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static async Task WriteProblemAsync(HttpContext context, int statusCode, string message)
    {
        if (context.Response.HasStarted) return;
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json; charset=utf-8";
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("title", "Peer Proxy Error");
                writer.WriteNumber("status", statusCode);
                writer.WriteString("detail", message);
                writer.WriteEndObject();
            }
            payload = ms.ToArray();
        }
        await context.Response.Body.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }
}
