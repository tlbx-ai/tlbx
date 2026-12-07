using System.Globalization;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public static class ConversationHistoryEndpoints
{
    public static void Map(
        WebApplication app,
        Func<WorkerBootstrapRequest, CancellationToken, Action<string>?, Task<IResult>> bootstrap)
    {
        var conversationIndex = app.Services.GetRequiredService<ConversationIndexService>();
        var resumeCatalog = app.Services.GetRequiredService<ProviderResumeCatalogService>();
        var installations = app.Services.GetRequiredService<AgentControllerInstallationService>();
        var settingsService = app.Services.GetRequiredService<SettingsService>();
        var sessionManager = app.Services.GetRequiredService<TtyHostSessionManager>();
        var sessionControlState = app.Services.GetRequiredService<SessionControlStateService>();
        var appServerControlRuntime = app.Services.GetRequiredService<SessionAppServerControlRuntimeService>();

        app.MapGet("/api/agent-controller/harnesses", () =>
        {
            var harnesses = conversationIndex.GetHarnessCatalog(installations, settingsService);
            return Results.Json(
                new AgentHarnessCatalogResponseDto { Harnesses = harnesses },
                AppJsonContext.Default.AgentHarnessCatalogResponseDto);
        });

        app.MapGet("/api/conversations", async Task<IResult> (HttpContext httpContext, CancellationToken ct) =>
        {
            var query = httpContext.Request.Query["q"].FirstOrDefault();
            var provider = httpContext.Request.Query["provider"].FirstOrDefault();
            var includeExternalRaw = httpContext.Request.Query["includeExternal"].FirstOrDefault();
            var includeExternal = !string.Equals(includeExternalRaw, "false", StringComparison.OrdinalIgnoreCase);
            var limitRaw = httpContext.Request.Query["limit"].FirstOrDefault();
            var limit = int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 100;

            var response = await conversationIndex.GetGlobalHistoryAsync(
                resumeCatalog,
                installations,
                settingsService,
                sessionManager,
                query,
                provider,
                includeExternal,
                limit,
                ct).ConfigureAwait(false);

            return Results.Json(response, AppJsonContext.Default.GlobalHistoryResponseDto);
        });

        app.MapPost("/api/conversations/resume", async Task<IResult> (
            ResumeGlobalConversationRequest request,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Provider) ||
                string.IsNullOrWhiteSpace(request.ResumeThreadId) ||
                string.IsNullOrWhiteSpace(request.WorkingDirectory))
            {
                return Results.Problem(
                    "provider, resumeThreadId, and workingDirectory are required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (!Directory.Exists(request.WorkingDirectory))
            {
                return Results.Problem(
                    $"Working directory '{request.WorkingDirectory}' does not exist.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // If this conversation is already open as a live session, jump straight to it.
            var liveSessions = sessionManager.GetSessionList(includeHidden: false).Sessions;
            if (!string.IsNullOrWhiteSpace(request.ConversationId))
            {
                var existing = liveSessions.FirstOrDefault(s =>
                    string.Equals(
                        conversationIndex.GetConversationIdForSession(s.Id),
                        request.ConversationId,
                        StringComparison.Ordinal));
                if (existing is not null)
                {
                    return Results.Json(
                        new ResumeGlobalConversationResponse
                        {
                            AlreadyOpen = true,
                            Session = existing,
                            ConversationId = request.ConversationId
                        },
                        AppJsonContext.Default.ResumeGlobalConversationResponse);
                }
            }

            var normalizedProvider = request.Provider.Trim().ToLowerInvariant();
            var resumePermission = BuildResumePermissionSnapshot(request);
            string? createdSessionId = null;

            var bootstrapResult = await bootstrap(
                new WorkerBootstrapRequest
                {
                    WorkingDirectory = request.WorkingDirectory,
                    Profile = normalizedProvider,
                    ResumeThreadId = request.ResumeThreadId.Trim(),
                    AppServerControlOnly = true,
                    Surface = "agent-control"
                },
                ct,
                sessionId =>
                {
                    createdSessionId = sessionId;
                    if (!string.IsNullOrWhiteSpace(request.TlbxTopic))
                    {
                        sessionManager.SetSessionTopic(sessionId, request.TlbxTopic);
                    }

                    if (resumePermission is not null)
                    {
                        sessionControlState.SetAppServerControlResumePermission(sessionId, resumePermission);
                    }
                }).ConfigureAwait(false);

            if (bootstrapResult is not JsonHttpResult<WorkerBootstrapResponse> { Value: { } worker })
            {
                return bootstrapResult;
            }

            var sessionId = createdSessionId ?? worker.Session.Id;
            if (!string.IsNullOrWhiteSpace(request.TlbxTopic))
            {
                sessionManager.SetSessionTopic(sessionId, request.TlbxTopic);
                worker.Session.Topic = request.TlbxTopic;
            }

            var explicitConvId = !string.IsNullOrWhiteSpace(request.ConversationId) &&
                                 !request.ConversationId.StartsWith("external:", StringComparison.Ordinal)
                ? request.ConversationId
                : null;
            var convId = conversationIndex.EnsureConversationForSession(
                sessionId: sessionId,
                provider: normalizedProvider,
                nativeThreadId: request.ResumeThreadId.Trim(),
                workingDirectory: request.WorkingDirectory,
                tlbxTopic: request.TlbxTopic,
                model: request.Model,
                effort: request.Effort,
                permissionMode: request.PermissionMode,
                fastMode: request.FastMode,
                existingConversationId: explicitConvId);

            return Results.Json(
                new ResumeGlobalConversationResponse
                {
                    AlreadyOpen = false,
                    Session = worker.Session,
                    ConversationId = convId
                },
                AppJsonContext.Default.ResumeGlobalConversationResponse);
        });

        app.MapPost("/api/sessions/{id}/agent-control/handoff", async Task<IResult> (
            string id,
            AgentHarnessHandoffRequest request,
            CancellationToken ct) =>
        {
            var session = sessionManager.GetSessionList(includeHidden: true).Sessions
                .FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
            if (session is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.TargetProvider))
            {
                return Results.Problem("targetProvider is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var response = await appServerControlRuntime.SwitchHarnessAsync(session, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AgentHarnessHandoffResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        });
    }

    private static AppServerControlResumePermission? BuildResumePermissionSnapshot(ResumeGlobalConversationRequest request)
    {
        var hasAny = !string.IsNullOrWhiteSpace(request.Model)
                     || !string.IsNullOrWhiteSpace(request.Effort)
                     || !string.IsNullOrWhiteSpace(request.PermissionMode)
                     || request.FastMode.HasValue;
        if (!hasAny)
        {
            return null;
        }

        return new AppServerControlResumePermission(
            ThreadId: request.ResumeThreadId.Trim(),
            Mode: string.IsNullOrWhiteSpace(request.PermissionMode) ? null : request.PermissionMode.Trim(),
            Model: string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            Effort: string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim(),
            FastMode: request.FastMode is bool fm
                ? (fm ? AppServerControlQuickSettings.FastModeOn : AppServerControlQuickSettings.FastModeOff)
                : null);
    }
}
