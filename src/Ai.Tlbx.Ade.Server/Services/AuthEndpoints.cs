using System.Globalization;
using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.System;
using Ai.Tlbx.Ade.Server.Services.Audit;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services;

public static class AuthEndpoints
{
    private static CookieOptions GetSessionCookieOptions(EffectivePolicyService? policyService = null)
    {
        var maxAge = AuthService.SessionTokenValidity;
        if (policyService is { IsCorporateManaged: true } &&
            policyService.Policy.Auth.SessionMaxLifetimeMinutes is { } maxMinutes &&
            maxMinutes > 0)
        {
            var policyCap = TimeSpan.FromMinutes(maxMinutes);
            if (policyCap < maxAge)
            {
                maxAge = policyCap;
            }
        }

        return new CookieOptions
        {
            HttpOnly = true,
            // Preview access uses a separate route-scoped credential.
            SameSite = SameSiteMode.Lax,
            Secure = true,
            Path = "/",
            MaxAge = maxAge
        };
    }

    public static void MapAuthEndpoints(WebApplication app, SettingsService settingsService, AuthService authService)
    {
        var policyService = app.Services.GetService<EffectivePolicyService>();
        var oidcService = app.Services.GetService<OidcAuthService>();
        var auditLog = app.Services.GetService<AuditLogService>();

        app.MapGet("/api/auth/oidc/config", () =>
        {
            var oidcEnabled = policyService?.IsOidcEnabled ?? false;
            var dto = new OidcLoginStatusDto
            {
                Enabled = oidcEnabled,
                ProviderName = oidcEnabled
                    ? (policyService!.Policy.Auth.Oidc.ProviderName ?? policyService.Policy.OrganizationName ?? "SSO")
                    : null,
                OrganizationName = policyService is { IsCorporateManaged: true } ? policyService.Policy.OrganizationName : null,
                AllowLocalPasswordFallback = !oidcEnabled || policyService!.Policy.Auth.AllowLocalPasswordFallback
            };
            return Results.Json(dto, AppJsonContext.Default.OidcLoginStatusDto);
        });

        app.MapGet("/api/auth/oidc/login", async (HttpContext ctx) =>
        {
            if (oidcService is null || !oidcService.IsEnabled)
            {
                return Results.NotFound();
            }

            try
            {
                var start = await oidcService.StartAuthorizationAsync(
                    ctx.Request.Scheme,
                    ctx.Request.Host.Value ?? "localhost",
                    ctx.RequestAborted);
                auditLog?.RecordHttp(ctx, "auth", "auth.oidc.start", "allow");
                return Results.Redirect(start.AuthorizationUrl);
            }
            catch (Exception ex)
            {
                auditLog?.RecordHttp(ctx, "auth", "auth.oidc.start", "error", detail: ex.Message);
                return Results.Redirect("/login.html?oidc_error=provider_unavailable");
            }
        });

        app.MapGet("/api/auth/oidc/callback", async (HttpContext ctx) =>
        {
            if (oidcService is null || !oidcService.IsEnabled)
            {
                return Results.NotFound();
            }

            var code = ctx.Request.Query["code"].FirstOrDefault();
            var state = ctx.Request.Query["state"].FirstOrDefault();
            var error = ctx.Request.Query["error"].FirstOrDefault();
            var errorDesc = ctx.Request.Query["error_description"].FirstOrDefault();

            var result = await oidcService.HandleCallbackAsync(code, state, error, errorDesc, ctx.RequestAborted);
            if (!result.Success || result.Identity is null)
            {
                auditLog?.RecordHttp(
                    ctx,
                    "auth",
                    "auth.oidc.login",
                    "deny",
                    policyKey: result.ErrorCode == "TLBX_POLICY_DENIED" ? "auth.oidc.allowedGroups" : null,
                    detail: result.ErrorMessage);
                var encodedErr = Uri.EscapeDataString(result.ErrorMessage ?? "SSO authentication failed");
                return Results.Redirect($"/login.html?oidc_error={encodedErr}");
            }

            var token = authService.CreateSessionToken();
            ctx.Response.Cookies.Append(
                AuthService.SessionCookieName,
                token,
                GetSessionCookieOptions(policyService));
            auditLog?.Record(
                "auth",
                "auth.oidc.login",
                "allow",
                actor: result.Identity.Email ?? result.Identity.Subject,
                sourceIp: ctx.Connection.RemoteIpAddress?.ToString(),
                detail: $"subject={result.Identity.Subject}");
            return Results.Redirect("/");
        });

        app.MapPost("/api/auth/login", (LoginRequest request, HttpContext ctx) =>
        {
            if (policyService is { IsOidcEnabled: true } && !policyService.Policy.Auth.AllowLocalPasswordFallback)
            {
                var decision = PolicyDecision.Deny("auth.allowLocalPasswordFallback", "Local password login is disabled; sign in with organization SSO.");
                auditLog?.RecordPolicyDenied(ctx, decision);
                return Results.Json(
                    policyService.CreateDeniedPayload(decision),
                    EnterprisePolicyJsonContext.Default.PolicyDeniedResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            using var passwordOperation = authService.TryBeginPasswordOperation();
            if (passwordOperation is null) return Results.StatusCode(StatusCodes.Status429TooManyRequests);


            if (authService.IsRateLimited(ip))
            {
                var remaining = authService.GetRemainingLockout(ip);
                return Results.Json(
                    new AuthResponse
                    {
                        Success = false,
                        Error = string.Create(CultureInfo.InvariantCulture, $"Too many attempts. Try again in {remaining?.TotalSeconds:0} seconds.")
                    },
                    AppJsonContext.Default.AuthResponse,
                    statusCode: 429);
            }

            if (string.IsNullOrEmpty(request.Password) || request.Password.Length > AuthService.MaximumPasswordLength)
            {
                return Results.Json(
                    new AuthResponse { Success = false, Error = "Password required (maximum 1024 characters)" },
                    AppJsonContext.Default.AuthResponse,
                    statusCode: 400);
            }

            var loginSettings = settingsService.Load();
            if (!authService.VerifyPassword(request.Password, loginSettings.PasswordHash))
            {
                authService.RecordFailedAttempt(ip);
                auditLog?.RecordHttp(ctx, "auth", "auth.login", "deny", detail: "Invalid password");
                return Results.Json(
                    new AuthResponse { Success = false, Error = "Invalid password" },
                    AppJsonContext.Default.AuthResponse,
                    statusCode: 401);
            }

            if (AuthService.NeedsPasswordHashUpgrade(loginSettings.PasswordHash!))
            {
                loginSettings.PasswordHash = authService.HashPassword(request.Password);
                settingsService.Save(loginSettings);
            }
            authService.ResetAttempts(ip);
            var token = authService.CreateSessionToken();
            ctx.Response.Cookies.Append(
                AuthService.SessionCookieName,
                token,
                GetSessionCookieOptions(policyService));
            auditLog?.RecordHttp(ctx, "auth", "auth.login", "allow");

            return Results.Json(new AuthResponse { Success = true }, AppJsonContext.Default.AuthResponse);
        });

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            authService.RevokeSessionToken(ctx.Request.Cookies[AuthService.SessionCookieName]);
            ctx.Response.Cookies.Delete(AuthService.SessionCookieName, GetSessionCookieOptions(policyService));
            auditLog?.RecordHttp(ctx, "auth", "auth.logout", "allow");
            return Results.Ok();
        });

        app.MapPost("/api/auth/refresh", (HttpContext ctx) =>
        {
            var authentication = authService.AuthenticateRequestWithContext(ctx.Request);
            if (authentication.Method == RequestAuthMethod.None)
            {
                AuthService.MarkAuthenticationRequired(ctx.Response);
                return Results.Unauthorized();
            }

            if (authentication.Method == RequestAuthMethod.SessionCookie)
            {
                ctx.Response.Cookies.Append(
                    AuthService.SessionCookieName,
                    authService.RenewSessionToken(authentication.SessionTokenId!),
                    GetSessionCookieOptions(policyService));
            }

            return Results.NoContent();
        });

        app.MapPost("/api/auth/change-password", (ChangePasswordRequest request, HttpContext ctx) =>
        {
            using var passwordOperation = authService.TryBeginPasswordOperation();
            if (passwordOperation is null) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (authService.IsRateLimited(ip)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);

            var passwordError = AuthService.ValidateNewPassword(request.NewPassword);
            if (passwordError is not null)
            {
                return Results.Json(new AuthResponse { Success = false, Error = passwordError },
                    AppJsonContext.Default.AuthResponse, statusCode: 400);
            }

            var pwSettings = settingsService.Load();
            if (string.IsNullOrEmpty(request.CurrentPassword)
                || !authService.VerifyPassword(request.CurrentPassword, pwSettings.PasswordHash))
            {
                authService.RecordFailedAttempt(ip);
                return Results.Json(new AuthResponse { Success = false, Error = "Current password is incorrect" },
                    AppJsonContext.Default.AuthResponse, statusCode: 401);
            }
            authService.ResetAttempts(ip);

            pwSettings.PasswordHash = authService.HashPassword(request.NewPassword);
            pwSettings.AuthenticationEnabled = true;
            settingsService.Save(pwSettings);
            authService.InvalidateAllSessions();

            var token = authService.CreateSessionToken();
            ctx.Response.Cookies.Append(
                AuthService.SessionCookieName,
                token,
                GetSessionCookieOptions(policyService));

            return Results.Json(new AuthResponse { Success = true }, AppJsonContext.Default.AuthResponse);
        });

        app.MapGet("/api/auth/status", () =>
        {
            var statusSettings = settingsService.Load();
            return Results.Json(new AuthStatusResponse
            {
                AuthenticationEnabled = true,
                PasswordSet = !string.IsNullOrEmpty(statusSettings.PasswordHash)
            }, AppJsonContext.Default.AuthStatusResponse);
        });

    }

}
