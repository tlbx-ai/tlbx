using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public static partial class SessionApiEndpoints
{
    private static void MapSessionAutomationEndpoints(
        WebApplication app, TtyHostSessionManager sessions, ManagerBarQueueService queue)
    {
        IResult Handle(HttpContext context, string id, Func<SessionAutomationView?> action)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (sessions.GetSession(id) is null) return Results.NotFound();
            if (!sessions.IsAppServerControlOnly(id))
            {
                return Results.Text("Automation requires an Agent Controller session.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var view = action();
                return view is null ? Results.NotFound() : Results.Json(view, AppJsonContext.Default.SessionAutomationView);
            }
            catch (ArgumentException ex)
            {
                return Results.Text(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Text(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        }

        app.MapGet("/api/sessions/{id}/automation", (HttpContext context, string id) =>
            Handle(context, id, () => queue.GetAutomation(id)));

        app.MapPost("/api/sessions/{id}/automation/preview", (HttpContext context, string id, SessionAutomationConfig config) =>
            Handle(context, id, () => queue.PreviewAutomation(config)));

        app.MapPut("/api/sessions/{id}/automation", (HttpContext context, string id, SessionAutomationConfig config) =>
            Handle(context, id, () =>
            {
                queue.SaveAutomation(id, config);
                return queue.GetAutomation(id);
            }));

        app.MapPost("/api/sessions/{id}/automation/pause", (HttpContext context, string id, bool paused) =>
            Handle(context, id, () => queue.PauseAutomation(id, paused) ? queue.GetAutomation(id) : null));

        app.MapDelete("/api/sessions/{id}/automation", (HttpContext context, string id) =>
            Handle(context, id, () =>
            {
                queue.RemoveAutomation(id);
                return queue.GetAutomation(id);
            }));
    }
}
