using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public static class SessionDraftEndpoints
{
    public static void MapSessionDraftEndpoints(
        WebApplication app,
        SessionDraftSyncService draftSyncService,
        TtyHostSessionManager sessionManager)
    {
        app.MapGet("/api/sessions/drafts", () =>
        {
            var validIds = sessionManager.GetAllSessions().Select(static s => s.Id);
            return Results.Json(
                draftSyncService.GetSnapshot(validIds).ToList(),
                AppJsonContext.Default.ListSessionPromptDraftDto);
        });

        app.MapPut("/api/sessions/{sessionId}/draft", (string sessionId, SessionPromptDraftUpsertRequestDto request) =>
        {
            var saved = draftSyncService.Upsert(sessionId, request);
            return Results.Json(saved, AppJsonContext.Default.SessionPromptDraftDto);
        });

        app.MapDelete("/api/sessions/{sessionId}/draft", (string sessionId, string? sourceClientId) =>
        {
            var cleared = draftSyncService.Clear(sessionId, sourceClientId);
            return Results.Json(cleared, AppJsonContext.Default.SessionPromptDraftDto);
        });
    }
}
