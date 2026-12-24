using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Audit;

namespace Ai.Tlbx.Ade.Server.Services.Policy;

/// <summary>
/// Central Layer-2 HTTP &amp; WebSocket policy enforcement middleware.
/// Zero-allocation fast-path when <see cref="EffectivePolicyService.IsCorporateManaged"/> is false.
/// When a policy denies a route, returns HTTP 403 with <c>{ errorCode: "TLBX_POLICY_DENIED", policyKey }</c>
/// and emits a structured audit log event.
/// </summary>
public sealed class PolicyEnforcementMiddleware
{
    private readonly RequestDelegate _next;
    private readonly EffectivePolicyService _policyService;
    private readonly AuditLogService _auditLog;

    public PolicyEnforcementMiddleware(
        RequestDelegate next,
        EffectivePolicyService policyService,
        AuditLogService auditLog)
    {
        _next = next;
        _policyService = policyService;
        _auditLog = auditLog;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_policyService.IsCorporateManaged)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var decision = _policyService.EvaluateRoute(path, context.Request.Method);
        if (!decision.Allowed)
        {
            _auditLog.RecordPolicyDenied(context, decision);
            await WriteDeniedResponseAsync(context, _policyService, decision).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    internal static async Task WriteDeniedResponseAsync(
        HttpContext context,
        EffectivePolicyService policyService,
        PolicyDecision decision)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.Headers["X-Tlbx-Policy-Denied"] = decision.PolicyKey;
        context.Response.ContentType = "application/json; charset=utf-8";
        var json = JsonSerializer.Serialize(
            policyService.CreateDeniedPayload(decision),
            EnterprisePolicyJsonContext.Default.PolicyDeniedResponse);
        await context.Response.WriteAsync(json, context.RequestAborted).ConfigureAwait(false);
    }
}
