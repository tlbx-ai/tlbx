using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public static class SessionLayoutEndpoints
{
    public static void MapSessionLayoutEndpoints(
        WebApplication app,
        TtyHostSessionManager sessionManager,
        SessionLayoutStateService layoutStateService)
    {
        app.MapGet("/api/layout", () =>
        {
            var snapshot = layoutStateService.GetSnapshot(sessionManager.GetAllSessions().Select(s => s.Id));
            return Results.Json(snapshot, AppJsonContext.Default.SessionLayoutState);
        });

        app.MapPut("/api/layout", (SessionLayoutState request) =>
        {
            var result = layoutStateService.TryUpdateLayout(
                request.Root,
                request.FocusedSessionId,
                request.Revision,
                sessionManager.GetAllSessions().Select(s => s.Id));

            return Results.Json(
                result.Snapshot,
                AppJsonContext.Default.SessionLayoutState,
                statusCode: result.Conflict ? StatusCodes.Status409Conflict : StatusCodes.Status200OK);
        });
    }
}
