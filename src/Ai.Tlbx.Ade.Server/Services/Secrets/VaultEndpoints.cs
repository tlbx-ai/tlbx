using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http.Features;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

internal static class VaultEndpoints
{
    internal static void Map(WebApplication app, SettingsService settings, AuthService auth)
    {
        app.MapPost("/api/vault/{action}", async (HttpContext http, string action) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!RequestAccessContext.HasFullUserAccess(http)
                || auth.AuthenticateRequestWithContext(http.Request) is not
                    { Method: RequestAuthMethod.SessionCookie, SessionTokenId: not null })
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);

            var vault = http.RequestServices.GetRequiredService<SecretVault>();
            var json = VaultJsonContext.Default;
            try
            {
                if (action == "list") return Results.Json(vault.List(), json.VaultInfoArray);
                if (action == "import" && http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    size.MaxRequestBodySize = 256L * 1024 * 1024;
                const string rateKey = "vault-reauth";
                if (auth.IsRateLimited(rateKey)) return Results.StatusCode(429);
                var body = await JsonSerializer.DeserializeAsync(http.Request.Body,
                    VaultRequestContext.Default.VaultRequest, http.RequestAborted);
                if (body is null) return Results.BadRequest();
                using (var operation = auth.TryBeginPasswordOperation())
                {
                    if (operation is null) return Results.StatusCode(429);
                    if (body.Password is null || !auth.VerifyPassword(body.Password, settings.Load().PasswordHash))
                    {
                        auth.RecordFailedAttempt(rateKey);
                        return Results.StatusCode(403);
                    }
                    auth.ResetAttempts(rateKey);
                }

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
    }
}

internal sealed record VaultRequest(string? Password, string? Name, VaultEntry? Entry, VaultArchive? Archive, string? Conflict);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(VaultRequest))]
internal partial class VaultRequestContext : JsonSerializerContext;
