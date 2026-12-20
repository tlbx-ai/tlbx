using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

public static class ConnectEndpoints
{
    public static void MapConnectEndpoints(WebApplication app)
    {
        app.MapGet("/connect.html", () => Results.Redirect("/?connect-setup=1"));
        app.MapGet("/connect-licenses.txt", () =>
        {
            var notices = ConnectNativeLoader.ReadNotices();
            if (notices is null) return Results.NotFound();
            return (IResult)Results.Content(notices, "text/plain; charset=utf-8");
        });
        app.MapPost("/api/connect/unlock", async (HttpContext context, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectJsonContext.Default.ConnectUnlockRequest);
                var status = gate.Unlock(context, request.Password, out var response);
                return status == 200 ? Results.Json(response, ConnectJsonContext.Default.ConnectUnlockResponse)
                    : Results.Problem(status == 429 ? "Too many attempts. Try again shortly." : "Confirm your current installation password.", statusCode: status);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return Results.BadRequest(); }
        });

        // Link v3 Scope & Swarm Diagnostics endpoints
        app.MapGet("/api/connect/v3/diagnostics", (ConnectV3Service v3) =>
            Results.Json(v3.GetSwarmDiagnostics(), ConnectV3JsonContext.Default.SwarmDiagnosticsSnapshot));

        app.MapGet("/api/connect/v3/peers", (ConnectV3Service v3) =>
            Results.Json(v3.GetScopeBoxPeers(), ConnectV3JsonContext.Default.ConnectV3PeersResponse));

        app.MapPost("/api/connect/v3/peers/{peer}/federate", (HttpContext context, string peer, ConnectV3PeerSessionService peerSessions) =>
        {
            var enabled = !string.Equals(context.Request.Query["enabled"].FirstOrDefault(), "false", StringComparison.OrdinalIgnoreCase);
            peerSessions.SetPeerFederationEnabled(peer, enabled);
            return Results.NoContent();
        });

        app.MapGet("/api/connect/v3/peers/{peer}/sessions", async (HttpContext context, string peer, ConnectV3Service v3) =>
        {
            try
            {
                var res = await v3.SendPeerHttpAsync(peer, "GET", "/api/sessions", null, null, context.RequestAborted);
                return Results.Json(res, ConnectV3JsonContext.Default.ConnectV3PeerProxyResponse, statusCode: res.Status is >= 200 and < 600 ? res.Status : 200);
            }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
            catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 409); }
            catch (Exception ex) when (ex is IOException or TimeoutException) { return Results.Problem(ex.Message, statusCode: 502); }
        });

        app.MapPost("/api/connect/v3/peers/request", async (HttpContext context, ConnectV3Service v3) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectV3JsonContext.Default.ConnectV3PeerProxyRequest, maxBytes: 262_144);
                var res = await v3.SendPeerHttpAsync(
                    request.Peer,
                    string.IsNullOrWhiteSpace(request.Method) ? "GET" : request.Method,
                    request.Path,
                    request.ContentType,
                    request.Body,
                    context.RequestAborted);
                return Results.Json(res, ConnectV3JsonContext.Default.ConnectV3PeerProxyResponse);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
            catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 409); }
            catch (Exception ex) when (ex is IOException or TimeoutException) { return Results.Problem(ex.Message, statusCode: 502); }
        });

        app.MapPost("/api/connect/v3/create-scope", async (HttpContext context, ConnectV3Service v3, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectV3JsonContext.Default.ConnectV3CreateScopeRequest);
                if (!gate.IsUnlocked(context, request.UnlockToken)) return Results.Problem("Unlock Link configuration with your local tlbx password first.", statusCode: 403);
                var result = await v3.CreateScopeAsync(request, context.RequestAborted);
                return Results.Json(result, ConnectV3JsonContext.Default.ConnectV3CreateScopeResponse);
            }
            catch (ConnectActivationException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });

        app.MapPost("/api/connect/v3/join", async (HttpContext context, ConnectV3Service v3, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectV3JsonContext.Default.ConnectV3JoinScopeRequest);
                if (!gate.IsUnlocked(context, request.UnlockToken)) return Results.Problem("Unlock Link configuration with your local tlbx password first.", statusCode: 403);
                var result = await v3.JoinScopeAsync(request, context.RequestAborted);
                return Results.Json(result, ConnectV3JsonContext.Default.ConnectV3JoinScopeResponse);
            }
            catch (ConnectActivationException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });

        app.MapPost("/api/connect/v3/pair-start", async (HttpContext context, ConnectV3Service v3, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectV3JsonContext.Default.ConnectV3PairStartRequest);
                if (!gate.IsUnlocked(context, request.UnlockToken)) return Results.Problem("Unlock Link configuration with your local tlbx password first.", statusCode: 403);
                var result = await v3.StartHostPairingAsync(request, context.RequestAborted);
                return Results.Json(result, ConnectV3JsonContext.Default.ConnectV3PairStartResponse);
            }
            catch (ConnectActivationException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });

        app.MapPost("/api/connect/v3/pair-poll", async (HttpContext context, ConnectV3Service v3, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectV3JsonContext.Default.ConnectV3PairPollRequest);
                if (!gate.IsUnlocked(context, request.UnlockToken)) return Results.Problem("Unlock Link configuration with your local tlbx password first.", statusCode: 403);
                var result = await v3.PollHostPairingAsync(request, context.RequestAborted);
                return Results.Json(result, ConnectV3JsonContext.Default.ConnectV3PairPollResponse);
            }
            catch (ConnectActivationException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });

        app.MapPost("/api/connect/v3/policy", async (HttpContext context, ConnectV3Service v3, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectV3JsonContext.Default.ConnectV3PolicyRequest);
                if (!gate.IsUnlocked(context, request.UnlockToken)) return Results.Problem("Unlock Link configuration with your local tlbx password first.", statusCode: 403);
                v3.SetPeerMcpPolicy(request.PeerMcpPolicy);
                return Results.Json(v3.GetSwarmDiagnostics(), ConnectV3JsonContext.Default.SwarmDiagnosticsSnapshot);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });

        app.MapPost("/api/connect/v3/disconnect", async (HttpContext context, ConnectV3Service v3, ConnectProvisioningGate gate) =>
        {
            try
            {
                var request = await ReadAsync(context, ConnectJsonContext.Default.ConnectDisconnectRequest);
                if (!gate.IsUnlocked(context, request.UnlockToken)) return Results.Problem("Unlock Link configuration with your local tlbx password first.", statusCode: 403);
                await v3.DisconnectScopeAsync(context.RequestAborted);
                return Results.NoContent();
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return Results.BadRequest(); }
        });
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, JsonTypeInfo<T> typeInfo, int maxBytes = 4096)
    {
        if (context.Request.ContentLength > maxBytes) throw new InvalidDataException();
        var bytes = new byte[maxBytes + 1];
        var length = 0;
        int read;
        while ((read = await context.Request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted)) > 0)
        {
            length += read;
            if (length > maxBytes) throw new InvalidDataException();
        }
        return JsonSerializer.Deserialize(bytes.AsSpan(0, length), typeInfo) ?? throw new InvalidDataException();
    }
}
