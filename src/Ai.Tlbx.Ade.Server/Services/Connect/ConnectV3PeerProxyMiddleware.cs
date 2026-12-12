using System.Text.Json;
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

            var peerSessions = context.RequestServices.GetService<ConnectV3PeerSessionService>();
            if (peerSessions is null)
            {
                await next().ConfigureAwait(false);
                return;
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

            // 2c) JSON body-based session proxy: /api/command-bay/queue and /api/manager-bar/queue
            if (HttpMethods.IsPost(context.Request.Method)
                && (string.Equals(path, "/api/command-bay/queue", StringComparison.Ordinal)
                    || string.Equals(path, "/api/manager-bar/queue", StringComparison.Ordinal))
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

    private static async Task ForwardExplicitPeerRequestAsync(
        HttpContext context,
        string peerSelector,
        string targetPath)
    {
        var connectV3 = context.RequestServices.GetRequiredService<ConnectV3Service>();
        var peerSessions = context.RequestServices.GetRequiredService<ConnectV3PeerSessionService>();

        var bodyBytes = await ReadRequestBodyAsync(context).ConfigureAwait(false);
        try
        {
            var (res, peerNodeId, peerName, peerOs) = await connectV3.SendPeerHttpRawAsync(
                peerSelector,
                context.Request.Method,
                targetPath,
                context.Request.ContentType,
                bodyBytes,
                context.RequestAborted).ConfigureAwait(false);

            var outBody = res.Body;
            var isSessionCreate = HttpMethods.IsPost(context.Request.Method)
                && (string.Equals(targetPath, "/api/sessions", StringComparison.Ordinal)
                    || targetPath.StartsWith("/api/sessions?", StringComparison.Ordinal));
            var isWorkerBootstrap = HttpMethods.IsPost(context.Request.Method)
                && (string.Equals(targetPath, "/api/workers/bootstrap", StringComparison.Ordinal)
                    || targetPath.StartsWith("/api/workers/bootstrap?", StringComparison.Ordinal));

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
                    var rewritten = peerSessions.RewriteRemoteSession(route.PeerNodeId, route.PeerName, route.PeerPlatform, dto);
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

    private static async Task WriteProxyResponseAsync(
        HttpContext context,
        int status,
        Dictionary<string, string> headers,
        byte[] body)
    {
        context.Response.StatusCode = status is >= 100 and < 600 ? status : 502;
        if (headers.TryGetValue("Content-Type", out var contentType) && !string.IsNullOrWhiteSpace(contentType))
        {
            context.Response.ContentType = contentType;
        }
        if (headers.TryGetValue("Cache-Control", out var cacheControl) && !string.IsNullOrWhiteSpace(cacheControl))
        {
            context.Response.Headers.CacheControl = cacheControl;
        }
        if (headers.TryGetValue("Content-Disposition", out var disposition) && !string.IsNullOrWhiteSpace(disposition))
        {
            context.Response.Headers.ContentDisposition = disposition;
        }
        if (body.Length > 0)
        {
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static async Task WriteProblemAsync(HttpContext context, int statusCode, string message)
    {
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
