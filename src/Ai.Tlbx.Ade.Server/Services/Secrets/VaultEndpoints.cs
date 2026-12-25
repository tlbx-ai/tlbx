using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http.Features;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

internal static class VaultEndpoints
{
    private const string RateKey = "vault-reauth";

    internal static void Map(WebApplication app, SettingsService settings, AuthService auth)
    {
        app.MapPost("/api/vault/{action}", async (HttpContext http, string action) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!TryGetSessionTokenId(http, auth, out var sessionTokenId))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);

            var vault = http.RequestServices.GetRequiredService<SecretVault>();
            var passkeys = http.RequestServices.GetRequiredService<VaultPasskeyService>();
            var json = VaultJsonContext.Default;
            try
            {
                if (action == "list") return Results.Json(vault.List(), json.VaultInfoArray);
                if (action == "import" && http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    size.MaxRequestBodySize = 256L * 1024 * 1024;
                if (auth.IsRateLimited(RateKey)) return Results.StatusCode(429);
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    VaultRequestContext.Default.VaultRequest, http.RequestAborted);
                if (body is null) return Results.BadRequest();

                var authResult = VerifyVaultReauth(auth, settings, passkeys, sessionTokenId, body.Password, body.Passkey);
                if (authResult is not null) return authResult;

                switch (action)
                {
                    case "get" when body.Name is not null:
                        return Results.Json(vault.Get(body.Name), json.VaultEntry);
                    case "set" when body.Entry is not null:
                        vault.Set(body.Entry, body.Name);
                        return Results.NoContent();
                    case "delete" when body.Name is not null:
                        vault.Delete(body.Name);
                        return Results.NoContent();
                    case "export":
                        return Results.Json(vault.Export(), json.VaultArchive);
                    case "import" when body.Archive is not null && body.Conflict is "skip" or "overwrite" or "rename":
                        return Results.Json(vault.Import(body.Archive, body.Conflict), json.VaultImportResult);
                    default:
                        return Results.BadRequest();
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
            {
                return Results.BadRequest();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Storage failures must not disclose paths, passwords or database content.
                return Results.StatusCode(503);
            }
        });

        app.MapPost("/api/vault/passkey/status", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!TryGetSessionTokenId(http, auth, out _))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);

            var passkeys = http.RequestServices.GetRequiredService<VaultPasskeyService>();
            var json = VaultPasskeyJsonContext.Default;
            try
            {
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    json.VaultPasskeyStatusRequest, http.RequestAborted);
                var status = passkeys.GetStatus(body?.Origin);
                return Results.Json(status, json.VaultPasskeyStatusResponse);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                return Results.BadRequest();
            }
        });

        app.MapPost("/api/vault/passkey/register/options", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!TryGetSessionTokenId(http, auth, out var sessionTokenId))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
            if (auth.IsRateLimited(RateKey)) return Results.StatusCode(429);

            var passkeys = http.RequestServices.GetRequiredService<VaultPasskeyService>();
            var json = VaultPasskeyJsonContext.Default;
            try
            {
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    json.VaultPasskeyRegisterOptionsRequest, http.RequestAborted);
                if (body is null) return Results.BadRequest();

                var passwordError = VerifyPasswordOnly(auth, settings, body.Password);
                if (passwordError is not null) return passwordError;

                var options = passkeys.BeginRegistration(sessionTokenId, body.Origin, body.Label);
                return Results.Json(options, json.VaultPasskeyRegisterOptions);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                return Results.BadRequest();
            }
            catch (InvalidOperationException)
            {
                return Results.Conflict();
            }
        });

        app.MapPost("/api/vault/passkey/register/verify", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!TryGetSessionTokenId(http, auth, out var sessionTokenId))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);

            var passkeys = http.RequestServices.GetRequiredService<VaultPasskeyService>();
            var json = VaultPasskeyJsonContext.Default;
            try
            {
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    json.VaultPasskeyRegisterVerifyRequest, http.RequestAborted);
                if (body is null) return Results.BadRequest();

                var info = passkeys.CompleteRegistration(sessionTokenId, body);
                return Results.Json(info, json.VaultPasskeyInfo);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
            {
                return Results.BadRequest();
            }
            catch (InvalidOperationException)
            {
                return Results.Conflict();
            }
        });

        app.MapPost("/api/vault/passkey/auth/options", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!TryGetSessionTokenId(http, auth, out var sessionTokenId))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);

            var passkeys = http.RequestServices.GetRequiredService<VaultPasskeyService>();
            var json = VaultPasskeyJsonContext.Default;
            try
            {
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    json.VaultPasskeyAuthOptionsRequest, http.RequestAborted);
                var options = passkeys.BeginAuthentication(sessionTokenId, body?.Origin);
                if (options is null) return Results.NotFound();
                return Results.Json(options, json.VaultPasskeyAuthOptions);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                return Results.BadRequest();
            }
        });

        app.MapPost("/api/vault/passkey/delete", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!TryGetSessionTokenId(http, auth, out var sessionTokenId))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
            if (auth.IsRateLimited(RateKey)) return Results.StatusCode(429);

            var passkeys = http.RequestServices.GetRequiredService<VaultPasskeyService>();
            var json = VaultPasskeyJsonContext.Default;
            try
            {
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    json.VaultPasskeyDeleteRequest, http.RequestAborted);
                if (body is null || string.IsNullOrWhiteSpace(body.Id)) return Results.BadRequest();

                var authResult = VerifyVaultReauth(auth, settings, passkeys, sessionTokenId, body.Password, body.Passkey);
                if (authResult is not null) return authResult;

                return passkeys.Delete(body.Id) ? Results.NoContent() : Results.NotFound();
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
            {
                return Results.BadRequest();
            }
        });
    }

    private static bool TryGetSessionTokenId(HttpContext http, AuthService auth, out string sessionTokenId)
    {
        sessionTokenId = string.Empty;
        if (!RequestAccessContext.HasFullUserAccess(http)) return false;
        if (auth.AuthenticateRequestWithContext(http.Request) is not
            { Method: RequestAuthMethod.SessionCookie, SessionTokenId: { Length: > 0 } tokenId })
        {
            return false;
        }
        sessionTokenId = tokenId;
        return true;
    }

    private static IResult? VerifyPasswordOnly(AuthService auth, SettingsService settings, string? password)
    {
        using var operation = auth.TryBeginPasswordOperation();
        if (operation is null) return Results.StatusCode(429);
        if (password is null || !auth.VerifyPassword(password, settings.Load().PasswordHash))
        {
            auth.RecordFailedAttempt(RateKey);
            return Results.StatusCode(403);
        }
        auth.ResetAttempts(RateKey);
        return null;
    }

    private static IResult? VerifyVaultReauth(
        AuthService auth,
        SettingsService settings,
        VaultPasskeyService passkeys,
        string sessionTokenId,
        string? password,
        VaultPasskeyAssertion? passkey)
    {
        if (passkey is not null)
        {
            if (!passkeys.VerifyAssertion(sessionTokenId, passkey))
            {
                auth.RecordFailedAttempt(RateKey);
                return Results.StatusCode(403);
            }
            auth.ResetAttempts(RateKey);
            return null;
        }

        return VerifyPasswordOnly(auth, settings, password);
    }
}

internal sealed record VaultRequest(
    string? Password,
    VaultPasskeyAssertion? Passkey,
    string? Name,
    VaultEntry? Entry,
    VaultArchive? Archive,
    string? Conflict);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(VaultRequest))]
internal partial class VaultRequestContext : JsonSerializerContext;
