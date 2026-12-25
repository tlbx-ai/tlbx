using Ai.Tlbx.Ade.Server.Services.Audit;

namespace Ai.Tlbx.Ade.Server.Services.Policy;

public static class PolicyEndpoints
{
    public static void MapPolicyEndpoints(WebApplication app)
    {
        app.MapGet("/api/policy", (EffectivePolicyService policyService) =>
        {
            var dto = policyService.ToPublicDto(includeEffectivePolicy: policyService.IsCorporateManaged);
            return Results.Json(dto, EnterprisePolicyJsonContext.Default.EnterprisePolicyPublic);
        });

        app.MapGet("/api/audit/recent", (
            EffectivePolicyService policyService,
            AuditLogService auditLog,
            int? limit) =>
        {
            if (!policyService.IsCorporateManaged || !policyService.Policy.Audit.Enabled || !policyService.Policy.Audit.AllowUiAuditViewer)
            {
                var decision = PolicyDecision.Deny("audit.allowUiAuditViewer", "Audit log viewer is not enabled by organization policy.");
                return Results.Json(
                    policyService.CreateDeniedPayload(decision),
                    EnterprisePolicyJsonContext.Default.PolicyDeniedResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var response = auditLog.GetRecentEvents(limit ?? 100);
            return Results.Json(response, AuditJsonContext.Default.AuditRecentResponse);
        });
    }
}
