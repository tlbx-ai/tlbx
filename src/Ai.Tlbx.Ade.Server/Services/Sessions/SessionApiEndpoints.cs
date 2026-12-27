using System.Runtime.InteropServices;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Common.Shells;

using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
using Ai.Tlbx.Ade.Server.Models.InputHistory;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Tmux;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Services.WebPreview;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Microsoft.AspNetCore.Mvc;
namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public static partial class SessionApiEndpoints
{
    private const int NonBracketedPasteChunkSize = 512;
    private const int NonBracketedPasteChunkDelayMs = 30;

    private static readonly HashSet<string> ClipboardImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".bmp",
        ".webp",
        ".tif",
        ".tiff"
    };

    [LibraryImport("kernel32.dll", EntryPoint = "GetShortPathNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetShortPathName(string lpszLongPath, char[] lpszShortPath, uint cchBuffer);

    private static string ToShortPath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        var buffer = new char[260];
        var length = GetShortPathName(path, buffer, (uint)buffer.Length);
        return length > 0 ? new string(buffer, 0, (int)length) : path;
    }

    public static void MapSessionEndpoints(
        WebApplication app,
        TtyHostSessionManager sessionManager,
        SessionLayoutStateService layoutStateService,
        ManagerBarQueueService managerBarQueueService,
        ClipboardService clipboardService,
        UpdateService updateService,
        WebPreviewService webPreviewService,
        SessionTelemetryService sessionTelemetry,
        SessionAgentFeedService agentFeed,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        SessionCodexHandoffService codexHandoff,
        ProviderResumeCatalogService providerResumeCatalog,
        SessionAgentVibeService agentVibe,
        AiCliProfileService aiCliProfileService,
        WorkerSessionRegistryService workerSessionRegistry,
        TtyHostMuxConnectionManager muxManager,
        InputHistoryService inputHistory,
        TerminalSizeControlService terminalSizeControlService)
    {
        var sessionLaunchCoordinator = app.Services.GetRequiredService<SessionLaunchCoordinator>();
        var sessionCloseCleanup = app.Services.GetRequiredService<SessionCloseCleanupService>();
        MapSessionAutomationEndpoints(app, sessionManager, managerBarQueueService);

        void RecordPromptHistory(string sessionId, AppServerControlTurnRequest turn, string source, string? surface = null)
        {
            var session = sessionManager.GetSession(sessionId);
            if (session is null)
            {
                return;
            }

            inputHistory.RecordPrompt(
                sessionId,
                session.Name,
                session.CurrentDirectory,
                source,
                surface ?? (appServerControlRuntime.IsAttached(sessionId)
                    ? InputHistorySurfaces.AgentControl
                    : InputHistorySurfaces.Terminal),
                turn);
        }

        app.MapGet("/api/state", () =>
        {
            var response = new StateUpdate
            {
                Sessions = GetSessionListDto(sessionManager, sessionSupervisor, appServerControlRuntime, managerBarQueueService),
                Update = updateService.LatestUpdate,
                Layout = layoutStateService.GetSnapshot(sessionManager.GetAllSessions().Select(s => s.Id)),
                ManagerBarQueue = managerBarQueueService.GetSnapshot(sessionManager.GetAllSessions().Select(s => s.Id)).ToList()
            };
            return Results.Json(response, AppJsonContext.Default.StateUpdate);
        });

        async Task<IResult> EnqueueCommandBayQueueItem(ManagerBarQueueEnqueueRequest request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.SessionId))
            {
                return Results.BadRequest("sessionId required");
            }

            if (sessionManager.GetSession(request.SessionId) is null)
            {
                return Results.NotFound();
            }

            if (!TryResolveQueueRunAt(request, DateTimeOffset.UtcNow, out var runAt, out var runAtError))
            {
                return Results.BadRequest(runAtError);
            }

            ManagerBarQueueEntryDto? entry;
            if (request.Action is not null)
            {
                if (runAt is not null)
                {
                    return Results.BadRequest("Delayed queue items are supported for prompt turns only.");
                }

                var (accepted, queuedEntry) = await managerBarQueueService
                    .SubmitActionAsync(request.SessionId, request.Action, ct)
                    .ConfigureAwait(false);
                if (!accepted)
                {
                    return Results.BadRequest("Only queued command-bay items can be enqueued.");
                }

                if (queuedEntry is null)
                {
                    return Results.Ok();
                }

                entry = queuedEntry;
            }
            else if (request.Turn is not null)
            {
                if (runAt is not null)
                {
                    entry = managerBarQueueService.EnqueuePromptAt(
                        request.SessionId,
                        request.Turn,
                        runAt.Value,
                        request.RepeatEveryMs,
                        request.RepeatCount);
                    if (entry is null)
                    {
                        return Results.BadRequest("Only queued command-bay items can be enqueued.");
                    }

                    RecordPromptHistory(request.SessionId, request.Turn, InputHistorySources.CommandBay);
                    return Results.Json(entry, AppJsonContext.Default.ManagerBarQueueEntryDto);
                }
                else
                {
                    bool accepted;
                    try
                    {
                        if (sessionManager.IsAppServerControlOnly(request.SessionId))
                        {
                            var normalizedTurn = ManagerBarQueueService.NormalizeTurn(request.Turn);
                            if (normalizedTurn is null) return Results.BadRequest("Prompt was not accepted.");
                            var response = await appServerControlRuntime.SendComposerTurnAsync(request.SessionId, normalizedTurn, ct).ConfigureAwait(false);
                            RecordPromptHistory(request.SessionId, normalizedTurn, InputHistorySources.CommandBay);
                            return Results.Json(response, AppJsonContext.Default.AppServerControlTurnStartResponse);
                        }
                        accepted = await managerBarQueueService.SubmitPromptAsync(request.SessionId, request.Turn, ct)
                            .ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        return Results.Conflict(ex.Message);
                    }
                    if (!accepted)
                    {
                        return Results.BadRequest("Prompt was not accepted.");
                    }

                    RecordPromptHistory(request.SessionId, request.Turn, InputHistorySources.CommandBay);
                    return Results.Ok();
                }
            }
            else
            {
                return Results.BadRequest("action or turn required");
            }

            if (entry is null)
            {
                return Results.BadRequest("Only queued command-bay items can be enqueued.");
            }

            return Results.Json(entry, AppJsonContext.Default.ManagerBarQueueEntryDto);
        }

        app.MapPost("/api/manager-bar/queue", EnqueueCommandBayQueueItem);
        app.MapPost("/api/command-bay/queue", EnqueueCommandBayQueueItem);
        app.MapGet("/api/command-bay/queue", (string? sessionId) =>
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return Results.BadRequest("sessionId required");
            }

            if (sessionManager.GetSession(sessionId) is null)
            {
                return Results.NotFound();
            }

            var entries = managerBarQueueService.GetSnapshot([sessionId]).ToList();
            return Results.Json(entries, AppJsonContext.Default.ListManagerBarQueueEntryDto);
        });

        IResult RemoveCommandBayQueueItem(string queueId)
        {
            return managerBarQueueService.Remove(queueId)
                ? Results.Ok()
                : Results.NotFound();
        }

        app.MapDelete("/api/manager-bar/queue/{queueId}", RemoveCommandBayQueueItem);
        app.MapDelete("/api/command-bay/queue/{queueId}", RemoveCommandBayQueueItem);

        app.MapGet("/api/sessions", (HttpContext context) =>
        {
            var dto = GetSessionListDto(sessionManager, sessionSupervisor, appServerControlRuntime, managerBarQueueService);
            var localOnly = string.Equals(context.Request.Query["localOnly"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
            if (!localOnly)
            {
                var peerSessions = app.Services.GetService<Services.Connect.ConnectV3PeerSessionService>();
                if (peerSessions is not null)
                {
                    var federated = peerSessions.GetFederatedSessions();
                    if (federated.Count > 0)
                    {
                        dto.Sessions.AddRange(federated);
                    }
                }
            }
            return Results.Json(dto, AppJsonContext.Default.SessionListDto);
        });

        app.MapGet("/api/sessions/process-context", async (HttpContext context, int processId,
            string? codexSessionId, string? codexThreadId, string? codexHome, bool? fresh) =>
        {
            string Diagnostic() => System.FormattableString.Invariant($"\nServer: stage=process-context; version={Startup.CliCommands.GetVersion()}; callerPid={processId}; codexHome={codexHome ?? "<calling user's default>"}.");
            IResult Failure(string status, string detail, int httpStatus = 409) =>
                Results.Text(SessionCliContextService.Error(status, detail) + Diagnostic(), statusCode: httpStatus);
            // PIDs are meaningful only on this machine. Never map a remote caller's PID.
            var remote = context.Connection.RemoteIpAddress;
            if (remote is null || (!System.Net.IPAddress.IsLoopback(remote) &&
                !remote.Equals(context.Connection.LocalIpAddress)))
                return Failure("REMOTE_CALLER", "Reason: process-context requires a request from the server's own machine; a remote PID cannot identify a local terminal.\nNext: Run the generated helper in the owning terminal on the owning server.", 403);
            if (processId <= 0) return Failure("INVALID_PROCESS", "Reason: processId must be a positive native OS PID.\nNext: Use the generated helper from the owning shell; refresh it if it passes an invalid PID.", 400);
            var hosts = app.Services.GetRequiredService<SessionAppServerControlHostRuntimeService>().GetProcessContextRoots().ToDictionary(pair => pair.Key, pair => pair.Value);
            if (codexSessionId is not null || codexThreadId is not null)
            {
                var cliContext = app.Services.GetRequiredService<SessionCliContextService>();
                var root = codexSessionId ?? codexThreadId ?? "";
                var thread = codexThreadId ?? root;
                if (!Guid.TryParseExact(root, "D", out var rootId) || !Guid.TryParseExact(thread, "D", out var threadId))
                    return Failure("INVALID_IDENTITY", "Reason: Codex root or thread is not a complete UUID in canonical D format.\nNext: Use the unchanged CODEX_SESSION_ID and CODEX_THREAD_ID from the actual Codex tool shell.");
                // Structured runtimes have a dedicated host process, unlike a shared TUI daemon.
                var host = SessionProcessContext.Resolve(processId, hosts);
                if (host is not null)
                {
                    var hostedResolution = cliContext.CreateHostLease(host, processId);
                    return Results.Text(hostedResolution, statusCode: SessionCliContextService.IsResolution(hostedResolution) ? 200 : 409);
                }
                try
                {
                    // Codex protects its local daemon socket for the calling Windows user.
                    // A LocalSystem web service must not probe it using its own identity.
                    return await SessionCallerIdentity.RunAsync<IResult>(processId, async () =>
                    {
                        if (!await CodexCliIdentityService.ExistsAsync(rootId.ToString(), codexHome, context.RequestAborted))
                            return Failure("INVALID_IDENTITY", "Reason: the complete Codex root ID was not found in canonical rollout metadata under CODEX_HOME.\nNext: Keep the harness-provided IDs unchanged and verify CODEX_HOME / the owning tlbx server.");
                        if (rootId != threadId && !await CodexCliIdentityService.ExistsAsync(threadId.ToString(), codexHome, context.RequestAborted))
                            return Failure("INVALID_IDENTITY", "Reason: the complete Codex tool thread ID was not found in canonical rollout metadata under CODEX_HOME.\nNext: Keep CODEX_THREAD_ID unchanged; a subagent must preserve its own harness-provided identity.");
                        string? diagnostic = null;
                        var resolution = await cliContext.ResolveAsync(rootId.ToString(), threadId.ToString(), processId, fresh == true,
                            async (proof, ct) =>
                            {
                                var emitted = await CodexCliIdentityService.EmitProofAsync(rootId.ToString(), codexHome, proof, ct);
                                diagnostic = emitted.Diagnostic;
                                return emitted.Submitted;
                            }, context.RequestAborted);
                        if (resolution.Contains("TLBX_CONTEXT_UNBOUND", StringComparison.Ordinal) && diagnostic is not null)
                            resolution = resolution.Replace("No session operation was executed.",
                                "No session operation was executed. Automatic binding: " + diagnostic + ".", StringComparison.Ordinal);
                        if (!SessionCliContextService.IsResolution(resolution)) resolution += Diagnostic();
                        return Results.Text(resolution, statusCode: SessionCliContextService.IsResolution(resolution) ? 200 : 409);
                    });
                }
                catch (SessionCallerIdentityException ex)
                {
                    return Failure(ex.Status, ex.Message);
                }
            }
            var roots = new Dictionary<int, string>();
            foreach (var session in sessionManager.GetAllSessions().Where(session => session.IsRunning))
            {
                if (session.Pid > 0) roots[session.Pid] = session.Id;
            }
            foreach (var root in hosts)
                roots[root.Key] = root.Value;
            var id = SessionProcessContext.Resolve(processId, roots);
            return id is null ? Results.NoContent() : Results.Text(id);
        });

        app.MapGet("/api/sessions/attention", (bool agentOnly = true) =>
        {
            var response = sessionSupervisor.DescribeFleet(GetSessionListDto(sessionManager, sessionSupervisor, appServerControlRuntime).Sessions, agentOnly);
            return Results.Json(response, AppJsonContext.Default.SessionAttentionResponse);
        });

        app.MapPost("/api/sessions", async (HttpRequest httpRequest, CreateSessionRequest? request, CancellationToken ct) =>
        {
            var cols = request?.Cols ?? 120;
            var rows = request?.Rows ?? 30;
            const int maxLaunchCommandLength = 8192;
            var launchCommand = request?.LaunchCommand?.Trim();
            if (launchCommand?.Length > maxLaunchCommandLength)
            {
                return Results.BadRequest($"launchCommand must not exceed {maxLaunchCommandLength} characters.");
            }

            var launchRequestId = request?.LaunchRequestId?.Trim();
            if (!IsValidLaunchRequestId(launchRequestId))
            {
                return Results.BadRequest("launchRequestId must contain 1-128 ASCII letters, digits, dots, underscores, or hyphens.");
            }
            launchRequestId ??= Guid.NewGuid().ToString("N");

            ShellType? shellType = null;
            if (!string.IsNullOrEmpty(request?.Shell) && Enum.TryParse<ShellType>(request.Shell, true, out var parsed))
            {
                shellType = parsed;
            }

            var browserId = BrowserIdentity.TryBuildFromBrowserRequest(httpRequest);
            var browserLabel = BrowserIdentity.GetDeviceLabel(httpRequest);
            var requestFingerprint = BuildSessionLaunchFingerprint(
                cols,
                rows,
                shellType?.ToString(),
                request?.WorkingDirectory,
                request?.WorkspacePath,
                request?.Surface,
                launchCommand,
                request?.Name?.Trim(),
                request?.Topic?.Trim());
            var creation = await sessionLaunchCoordinator.RunAsync(
                launchRequestId,
                requestFingerprint,
                async launchCancellation =>
                {
                    var result = await sessionManager.CreateSessionDetailedAsync(
                        shellType?.ToString(),
                        cols,
                        rows,
                        request?.WorkingDirectory,
                        string.IsNullOrWhiteSpace(launchCommand) ? null : launchCommand,
                        launchCancellation).ConfigureAwait(false);
                    if (!result.Succeeded)
                    {
                        return result;
                    }

                    var launchedSession = result.Session!;
                    ApplySessionWorkspaceMetadata(
                        sessionManager,
                        launchedSession.Id,
                        request?.WorkspacePath,
                        request?.Surface,
                        SessionLaunchOrigins.AdHoc);
                    if (!string.IsNullOrWhiteSpace(request?.Name))
                    {
                        await sessionManager.SetSessionNameAsync(
                            launchedSession.Id,
                            request.Name.Trim(),
                            isManual: true,
                            launchCancellation).ConfigureAwait(false);
                    }
                    if (!string.IsNullOrWhiteSpace(request?.Topic))
                    {
                        sessionManager.SetSessionTopic(launchedSession.Id, request.Topic.Trim());
                    }
                    if (request?.Background == true)
                    {
                        sessionManager.SetBackgroundSession(
                            launchedSession.Id,
                            request.ParentSessionId,
                            request.BackgroundTask);
                    }
                    if (browserId is not null)
                    {
                        terminalSizeControlService.AssignNewSession(
                            launchedSession.Id,
                            browserId,
                            browserLabel);
                    }

                    return result;
                },
                ct);

            if (!creation.Succeeded)
            {
                return CreateSessionLaunchProblem(creation.Failure);
            }

            var sessionInfo = creation.Session!;
            return Results.Json(GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionInfo.Id), AppJsonContext.Default.SessionInfoDto);
        });

        async Task<IResult> BootstrapWorker(WorkerBootstrapRequest request, CancellationToken ct, Action<string>? created = null)
        {
            if (request.AppServerControlOnly)
            {
                var requestedAgentProfile = aiCliProfileService.NormalizeProfile(request.Profile);
                if (!appServerControlRuntime.IsEnabledFor(requestedAgentProfile))
                {
                    return Results.BadRequest(
                        $"Agent Controller profile '{request.Profile ?? string.Empty}' is not supported. Query agent_capabilities to inspect available providers.");
                }
            }

            SessionInfoDto? handoffSource = null;
            if (!string.IsNullOrWhiteSpace(request.HandoffSourceSessionId))
            {
                handoffSource = TryGetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, request.HandoffSourceSessionId);
                if (handoffSource is null) return Results.NotFound();
                if (string.IsNullOrWhiteSpace(handoffSource.CurrentDirectory) || !Directory.Exists(handoffSource.CurrentDirectory))
                    return Results.Conflict("The source working directory is unavailable.");

                request.WorkingDirectory = handoffSource.CurrentDirectory;
                request.WorkspacePath = handoffSource.WorkspacePath;
                request.ResumeThreadId = null;
            }

            var effectiveWorkingDirectory = !string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? request.WorkingDirectory
                : (request.AppServerControlOnly || request.AgentControlled)
                    ? LauncherPathResolver.ResolveAgentStartPath(app.Services.GetRequiredService<Ai.Tlbx.Ade.Server.Settings.SettingsService>().Load())
                    : null;

            var creation = await sessionManager.CreateSessionDetailedAsync(
                request.Shell,
                request.Cols,
                request.Rows,
                effectiveWorkingDirectory,
                applyTerminalEnvironmentVariables: false,
                initialCommand: null,
                ct);

            if (!creation.Succeeded)
            {
                return CreateSessionLaunchProblem(creation.Failure, "Worker session launch failed");
            }

            var sessionInfo = creation.Session!;
            var sessionId = sessionInfo.Id;
            created?.Invoke(sessionId);
            string? handoffFilePath = null;
            if (handoffSource is not null)
            {
                try
                {
                    handoffFilePath = await AppServerControlContextHandoff.SaveAsync(
                        sessionManager, appServerControlRuntime, handoffSource, sessionId, ct).ConfigureAwait(false);
                    app.Services.GetRequiredService<SessionPathAllowlistService>().RegisterPath(sessionId, handoffFilePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or TimeoutException)
                {
                    await sessionManager.CloseSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            }

            ApplySessionWorkspaceMetadata(
                sessionManager,
                sessionId,
                request.WorkspacePath,
                request.Surface,
                SessionLaunchOrigins.AdHoc);

            if (request.AgentControlled)
            {
                sessionManager.SetAgentControlled(sessionId, true);
            }

            var requestedProfile = aiCliProfileService.NormalizeProfile(request.Profile);
            if (requestedProfile != AiCliProfileService.UnknownProfile)
            {
                sessionManager.SetProfileHint(sessionId, requestedProfile);
            }

            if (!string.IsNullOrWhiteSpace(request.ResumeThreadId))
            {
                sessionManager.SetAppServerControlResumeThreadId(sessionId, request.ResumeThreadId);
                await app.Services.GetRequiredService<SessionContextSnapshotService>()
                    .TryRestoreForThreadAsync(
                        sessionId,
                        request.ResumeThreadId,
                        sessionManager,
                        app.Services.GetRequiredService<Git.GitWatcherService>(),
                        app.Services.GetRequiredService<Mcp.McpSessionEnvironmentTracker>(),
                        ct).ConfigureAwait(false);
            }

            if (request.Background == true)
            {
                sessionManager.SetBackgroundSession(sessionId, request.ParentSessionId, request.BackgroundTask);
            }

            if (request.AppServerControlOnly)
            {
                sessionManager.SetAppServerControlOnly(sessionId, true);
            }

            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                await sessionManager.SetSessionNameAsync(sessionId, request.Name, isManual: true, ct);
            }

            if (!string.IsNullOrWhiteSpace(request.Agent) || (request.AdditionalDirectories?.Count > 0))
            {
                app.Services.GetRequiredService<SessionAppServerControlHostRuntimeService>()
                    .SetSessionLaunchExtras(sessionId, request.Agent, request.AdditionalDirectories);
            }

            var workerSession = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId);
            var resolvedProfile = aiCliProfileService.NormalizeProfile(request.Profile, workerSession);

            // Pre-warm the Agent Controller host in the background immediately so tlbx-agent and the
            // native harness start booting while the bootstrap HTTP response is still in flight.
            if (request.AppServerControlOnly && appServerControlRuntime.IsEnabledFor(resolvedProfile))
            {
                var prewarmSession = workerSession;
                var prewarmResumeThreadId = request.ResumeThreadId;
                _ = Task.Run(
                    () => appServerControlRuntime.EnsureAttachedAsync(
                        sessionId,
                        prewarmSession,
                        prewarmResumeThreadId,
                        CancellationToken.None),
                    CancellationToken.None);
            }
            var launchCommand = request.AppServerControlOnly
                ? null
                : string.IsNullOrWhiteSpace(request.LaunchCommand)
                    ? aiCliProfileService.GetDefaultLaunchCommand(resolvedProfile)
                    : request.LaunchCommand.Trim();

            var guidanceInjected = false;
            string? tlbxDir = null;
            var targetDirectory = workerSession.CurrentDirectory ?? request.WorkingDirectory;
            if (request.InjectGuidance &&
                !string.IsNullOrWhiteSpace(targetDirectory) &&
                Directory.Exists(targetDirectory))
            {
                tlbxDir = TlbxDirectory.TryEnsureForCwd(targetDirectory);
                guidanceInjected = tlbxDir is not null;
            }

            if (!string.IsNullOrWhiteSpace(launchCommand))
            {
                await SendInputAndRecordAsync(sessionManager, sessionTelemetry, sessionId, Encoding.UTF8.GetBytes(launchCommand + "\r"), ct);
                if (request.LaunchDelayMs > 0)
                {
                    await Task.Delay(request.LaunchDelayMs, ct);
                }
            }

            var slashCommands = request.AppServerControlOnly
                ? []
                : aiCliProfileService.NormalizeSlashCommands(resolvedProfile, request.SlashCommands);
            workerSessionRegistry.Register(
                sessionId,
                resolvedProfile,
                launchCommand,
                slashCommands,
                request.LaunchDelayMs,
                request.SlashCommandDelayMs);
            agentFeed.NoteWorkerBootstrap(
                sessionId,
                resolvedProfile,
                launchCommand,
                slashCommands,
                guidanceInjected);
            foreach (var slashCommand in slashCommands)
            {
                var currentSession = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId);
                if (!TryBuildPromptExecutionPlan(
                        new SessionPromptRequest
                        {
                            Text = slashCommand,
                            Mode = "auto",
                            Profile = resolvedProfile,
                            SubmitDelayMs = request.SlashCommandDelayMs
                        },
                        currentSession,
                        aiCliProfileService,
                        out var plan,
                        out var error))
                {
                    return Results.BadRequest(error);
                }

                await ExecutePromptPlanAsync(sessionManager, sessionTelemetry, sessionId, plan, ct);
            }

            return Results.Json(new WorkerBootstrapResponse
            {
                Session = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId),
                Profile = resolvedProfile,
                LaunchCommand = launchCommand,
                SlashCommands = slashCommands,
                GuidanceInjected = guidanceInjected,
                TlbxDir = tlbxDir,
                HandoffFilePath = handoffFilePath
            }, AppJsonContext.Default.WorkerBootstrapResponse);
        }
        app.MapPost("/api/workers/bootstrap", (WorkerBootstrapRequest request, CancellationToken ct) => BootstrapWorker(request, ct));
        ConversationHistoryEndpoints.Map(app, BootstrapWorker);
        Bench.BenchEndpoints.Map(app, BootstrapWorker);

        app.MapGet("/api/providers/antigravity/agents", (string? workingDirectory) =>
        {
            var agents = AntigravityAgentDiscovery.Discover(workingDirectory, app.Services.GetRequiredService<Settings.SettingsService>().Load());
            return Results.Json(agents, AppJsonContext.Default.ListAntigravityCustomAgentDto);
        });

        app.MapGet("/api/providers/{provider}/resume-candidates", async Task<IResult> (
            string provider,
            string? workingDirectory,
            string? scope,
            CancellationToken ct) =>
        {
            var normalizedProvider = aiCliProfileService.NormalizeProfile(provider);
            if (normalizedProvider is not AiCliProfileService.CodexProfile and
                not AiCliProfileService.ClaudeProfile and
                not "antigravity")
            {
                return Results.BadRequest("Only Codex, Claude, and Antigravity resume catalogs are supported.");
            }

            var includeAllDirectories = string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);
            var candidates = await providerResumeCatalog.GetCandidatesAsync(
                normalizedProvider,
                workingDirectory,
                includeAllDirectories,
                ct).ConfigureAwait(false);
            return Results.Json(candidates, AppJsonContext.Default.ListProviderResumeCatalogEntryDto);
        });

        app.MapPost("/api/sessions/reorder", (SessionReorderRequest request) =>
        {
            if (request.SessionIds.Count == 0)
            {
                return Results.BadRequest("sessionIds required");
            }

            return sessionManager.ReorderSessions(request.SessionIds)
                ? Results.Ok()
                : Results.BadRequest("Invalid session IDs");
        });

        app.MapDelete("/api/sessions/{id}", async (string id, CancellationToken ct) =>
        {
            var closed = await sessionManager.CloseSessionAsync(id, ct);
            if (!closed && sessionManager.GetSessionList(includeHidden: true).Sessions.Any(session => session.Id == id))
            {
                return Results.Problem("The terminal host could not be closed. The session is still available; retry closing it.", statusCode: StatusCodes.Status409Conflict);
            }
            if (closed)
            {
                workerSessionRegistry.Forget(id);
                agentFeed.Forget(id);
                await sessionCloseCleanup.ReclaimAfterUserTriggeredCloseAsync(id);
            }
            return Results.Ok();
        });

        app.MapPost("/api/sessions/{id}/size-control", async (string id, HttpContext context, CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            var browserId = BrowserIdentity.TryBuildFromBrowserRequest(context.Request);
            if (string.IsNullOrWhiteSpace(browserId))
            {
                return Results.BadRequest("Browser client and tab identity headers are required.");
            }

            var result = await terminalSizeControlService.RequestControlAsync(
                id,
                browserId,
                force: true,
                BrowserIdentity.GetDeviceLabel(context.Request),
                expectedEpoch: null,
                ct);
            return Results.Json(result, AppJsonContext.Default.TerminalSizeControlCommandResult);
        });

        app.MapPost("/api/sessions/{id}/resize", async (string id, ResizeRequest request, HttpContext context, CancellationToken ct) =>
        {
            TerminalSizeLimits.ThrowIfInvalid(request.Cols, request.Rows);
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            var browserId = BrowserIdentity.TryBuildFromBrowserRequest(context.Request);
            bool success;
            if (browserId is not null && request.ExpectedEpoch is { } epoch)
            {
                var result = await terminalSizeControlService.ResizeAsync(id, browserId, epoch,
                    request.Cols, request.Rows,
                    resizeCt => sessionManager.ResizeSessionAsync(id, request.Cols, request.Rows, resizeCt), ct);
                success = result.ResizeApplied;
            }
            else
            {
                success = await terminalSizeControlService.ResizeUnownedAsync(id, request.Cols, request.Rows,
                    resizeCt => sessionManager.ResizeSessionAsync(id, request.Cols, request.Rows, resizeCt), ct);
            }
            if (!success) return Results.Conflict("Terminal size is owned by a browser; current owner and epoch are required.");
            return Results.Json(new ResizeResponse
            {
                Accepted = true,
                Cols = request.Cols,
                Rows = request.Rows
            }, AppJsonContext.Default.ResizeResponse);
        });

        app.MapPost("/api/sessions/{id}/redraw", async (string id, CancellationToken ct) =>
        {
            var success = await sessionManager.RedrawSessionAsync(id, ct);
            return success ? Results.NoContent() : Results.NotFound();
        });

        app.MapGet("/api/sessions/{id}/state", async (string id, bool includeBuffer = true, bool includeBufferBase64 = false, CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            await sessionManager.GetSessionFreshAsync(id, ct).ConfigureAwait(false);

            var response = new SessionStateResponse
            {
                Session = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id),
                Previews = webPreviewService.ListPreviewSessions(id).Previews.ToArray(),
                TerminalTransport = BuildTerminalTransportDiagnostics(sessionManager, muxManager, id)
            };

            if (includeBuffer)
            {
                var snapshot = await sessionManager.GetBufferAsync(id, ct: ct);
                if (snapshot is not null)
                {
                    response.BufferByteLength = snapshot.Data.Length;
                    response.BufferText = Encoding.UTF8.GetString(snapshot.Data);
                    response.BufferBase64 = includeBufferBase64
                        ? Convert.ToBase64String(snapshot.Data)
                        : null;
                }
            }

            return Results.Json(response, AppJsonContext.Default.SessionStateResponse);
        });

        app.MapPost("/api/sessions/{id}/input/text", async (string id, SessionInputRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!TryGetInputBytes(request, out var data, out var error))
            {
                return Results.BadRequest(error);
            }

            var inputBrowser = BrowserIdentity.TryBuildFromBrowserRequest(context.Request);
            if (data.Length > 0 && inputBrowser is not null)
                await terminalSizeControlService.RecordInputAsync(id, inputBrowser, BrowserIdentity.GetDeviceLabel(context.Request), ct);
            await SendInputAndRecordAsync(sessionManager, sessionTelemetry, id, data, ct);
            return Results.Ok();
        });

        app.MapPost("/api/sessions/{id}/input/paste", async (string id, SessionPasteRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (string.Equals(request.HistorySource, InputHistorySources.GitPanelInsert, StringComparison.Ordinal))
            {
                var selected = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id);
                var fresh = await sessionManager.GetSessionFreshAsync(id, ct).ConfigureAwait(false);
                if (selected.AppServerControlOnly || !IsShellForeground(fresh))
                    return Results.Text("Git commands can only be inserted at the session's shell. Use Copy while an application or agent is running.", statusCode: 409);
            }

            if (!TryGetPasteInputBytes(request, out var data, out var error))
            {
                return Results.BadRequest(error);
            }

            var inputBrowser = BrowserIdentity.TryBuildFromBrowserRequest(context.Request);
            if (data.Length > 0 && inputBrowser is not null)
                await terminalSizeControlService.RecordInputAsync(id, inputBrowser, BrowserIdentity.GetDeviceLabel(context.Request), ct);
            await SendPasteInputAndRecordAsync(sessionManager, sessionTelemetry, id, data, request.BracketedPaste, ct);
            if (!string.Equals(request.HistorySource, InputHistorySources.UploadPath, StringComparison.Ordinal))
            {
                _ = TryGetPasteText(request, out var historyText, out _);
                var pasteSession = sessionManager.GetSession(id);
                inputHistory.RecordPaste(
                    id,
                    pasteSession?.Name,
                    pasteSession?.CurrentDirectory,
                    historyText,
                    request.BracketedPaste,
                    request.IsFilePath,
                    request.HistorySource ?? InputHistorySources.TerminalPaste);
            }
            return Results.Ok();
        });

        app.MapPost("/api/sessions/{id}/input/keys", async (string id, SessionKeyInputRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!TryGetKeyInputBytes(request, out var data, out var error))
            {
                return Results.BadRequest(error);
            }

            var inputBrowser = BrowserIdentity.TryBuildFromBrowserRequest(context.Request);
            if (data.Length > 0 && inputBrowser is not null)
                await terminalSizeControlService.RecordInputAsync(id, inputBrowser, BrowserIdentity.GetDeviceLabel(context.Request), ct);
            await SendInputAndRecordAsync(sessionManager, sessionTelemetry, id, data, ct);
            agentFeed.NoteKeyInput(id, request);
            return Results.Ok();
        });

        async Task<IResult> SubmitPrompt(string id, SessionPromptRequest request, HttpContext context, CancellationToken ct, bool recordBrowserInput)
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            var session = await EnsureWorkerReadyForPromptAsync(
                sessionManager,
                sessionTelemetry,
                sessionSupervisor,
                appServerControlRuntime,
                aiCliProfileService,
                workerSessionRegistry,
                id,
                request,
                ct);

            if (session.AppServerControlOnly)
            {
                if (!appServerControlRuntime.IsAttached(id) &&
                    !await appServerControlRuntime.EnsureAttachedAsync(id, session, ct: ct).ConfigureAwait(false))
                {
                    return Results.Conflict(appServerControlRuntime.TryGetRuntimeSummary(id, out var failedRuntime)
                        ? failedRuntime.LastError ?? "Agent Controller runtime is not available for this session."
                        : "Agent Controller runtime is not available for this session.");
                }
            }

            if (await appServerControlRuntime.TrySendPromptAsync(id, request, ct).ConfigureAwait(false))
            {
                var promptProfile = aiCliProfileService.NormalizeProfile(request.Profile, session);
                agentFeed.NotePrompt(id, promptProfile, request);
                var historyText = GetPromptHistoryText(request);
                if (!string.IsNullOrEmpty(historyText))
                {
                    RecordPromptHistory(
                        id,
                        new AppServerControlTurnRequest { Text = historyText },
                        InputHistorySources.SessionPrompt,
                        InputHistorySurfaces.AgentControl);
                }
                return Results.Ok();
            }

            if (session.AppServerControlOnly)
            {
                return Results.Conflict("Agent Controller runtime could not accept the prompt.");
            }

            if (!TryBuildPromptExecutionPlan(
                    request,
                    session,
                    aiCliProfileService,
                    out var plan,
                    out var error))
            {
                return Results.BadRequest(error);
            }

            var inputBrowser = recordBrowserInput ? BrowserIdentity.TryBuildFromBrowserRequest(context.Request) : null;
            if (inputBrowser is not null)
                await terminalSizeControlService.RecordInputAsync(id, inputBrowser, BrowserIdentity.GetDeviceLabel(context.Request), ct);
            await ExecutePromptPlanAsync(sessionManager, sessionTelemetry, id, plan, ct);
            var resolvedProfile = aiCliProfileService.NormalizeProfile(request.Profile, session);
            agentFeed.NotePrompt(id, resolvedProfile, request);
            var terminalHistoryText = GetPromptHistoryText(request);
            if (!string.IsNullOrEmpty(terminalHistoryText))
            {
                RecordPromptHistory(
                    id,
                    new AppServerControlTurnRequest { Text = terminalHistoryText },
                    InputHistorySources.SessionPrompt,
                    InputHistorySurfaces.Terminal);
            }
            return Results.Ok();
        }
        app.MapPost("/api/sessions/{id}/input/prompt", (string id, SessionPromptRequest request, HttpContext context, CancellationToken ct) =>
            SubmitPrompt(id, request, context, ct, true));

        app.MapPost("/api/sessions/{id}/agent-control/resume", async (
            string id, SessionResumeRequest request, CancellationToken ct) =>
        {
            var session = TryGetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id);
            if (session is null) return Results.NotFound();
            var rawDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? session.CurrentDirectory : request.WorkingDirectory.Trim();
            var directory = NormalizeWindowsLeadingSlashPath(rawDirectory);
            if (string.IsNullOrWhiteSpace(request.ResumeThreadId) || string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return Results.BadRequest("A saved conversation and an available working directory are required.");
            try
            {
                if (!await appServerControlRuntime.ResumeAsync(session, request.ResumeThreadId.Trim(), directory, ct).ConfigureAwait(false))
                    return Results.Conflict(appServerControlRuntime.TryGetRuntimeSummary(id, out var runtime)
                        ? runtime.LastError ?? "Unable to resume the selected conversation." : "Unable to resume the selected conversation.");
                await app.Services.GetRequiredService<SessionContextSnapshotService>()
                    .TryRestoreForThreadAsync(
                        id,
                        request.ResumeThreadId.Trim(),
                        sessionManager,
                        app.Services.GetRequiredService<Git.GitWatcherService>(),
                        app.Services.GetRequiredService<Mcp.McpSessionEnvironmentTracker>(),
                        ct).ConfigureAwait(false);
                return Results.Json(GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id), AppJsonContext.Default.SessionInfoDto);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/history", async (
            string id,
            int? startIndex = null,
            int? count = null,
            int? viewportWidth = null,
            bool includeMetadata = true,
            bool? includeCommands = null,
            string? order = null,
            int? beforeIndex = null,
            string? kind = null,
            CancellationToken ct = default) =>
        {
            if (order is not null && !IsValidHistoryOrder(order))
            {
                return Results.BadRequest("order must be 'oldestFirst' or 'newestFirst'.");
            }

            if (beforeIndex is < 0)
            {
                return Results.BadRequest("beforeIndex must be non-negative.");
            }

            var session = TryGetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id);
            if (session is null) return Results.NotFound();

            if (!appServerControlRuntime.IsAttached(id)
                && !await appServerControlRuntime.EnsureAttachedAsync(id, session, ct: ct).ConfigureAwait(false)
                && !appServerControlRuntime.HasHistory(id))
            {
                return Results.Conflict(appServerControlRuntime.TryGetRuntimeSummary(id, out var failedRuntime)
                    ? failedRuntime.LastError ?? "Agent Controller runtime is not available for this session."
                    : "Agent Controller runtime is not available for this session.");
            }

            var newestFirst = string.Equals(order, "newestFirst", StringComparison.OrdinalIgnoreCase);
            var kindFilters = ParseHistoryKindFilter(kind);
            AppServerControlHistoryWindowResponse? history;

            if (kindFilters.Count > 0)
            {
                history = await appServerControlRuntime.GetHistoryWindowAsync(
                    id,
                    startIndex: 0,
                    count: int.MaxValue,
                    viewportWidth: viewportWidth,
                    updateCache: false,
                    ct: ct).ConfigureAwait(false);
                if (history is null) return Results.NotFound();
                history = FilterAndOrderHistoryWindow(history, kindFilters, startIndex, beforeIndex, count, newestFirst);
            }
            else if (beforeIndex is { } cursor)
            {
                var effectiveCount = Math.Max(1, count ?? 20);
                var sliceStart = Math.Max(0, cursor - effectiveCount);
                var fetchCount = cursor - sliceStart;
                if (fetchCount == 0)
                {
                    history = await appServerControlRuntime.GetHistoryWindowAsync(
                        id,
                        startIndex: null,
                        count: 1,
                        viewportWidth: viewportWidth,
                        updateCache: false,
                        ct: ct).ConfigureAwait(false);
                    if (history is null) return Results.NotFound();
                    history = CreateEmptyHistoryWindow(history, hasNewerHistory: history.HistoryCount > 0);
                }
                else
                {
                    history = await appServerControlRuntime.GetHistoryWindowAsync(
                        id,
                        startIndex: sliceStart,
                        count: fetchCount,
                        viewportWidth: viewportWidth,
                        updateCache: false,
                        ct: ct).ConfigureAwait(false);
                    if (history is null) return Results.NotFound();
                    if (sliceStart >= history.HistoryCount)
                    {
                        history = CreateEmptyHistoryWindow(history, hasNewerHistory: false, hasOlderHistory: history.HistoryCount > 0);
                    }
                    else if (newestFirst)
                    {
                        history = ReverseHistoryWindowEntries(history);
                    }
                }
            }
            else
            {
                history = await appServerControlRuntime.GetHistoryWindowAsync(
                    id,
                    startIndex,
                    count,
                    viewportWidth,
                    ct: ct).ConfigureAwait(false);
                if (history is null) return Results.NotFound();
                if (newestFirst)
                {
                    history = ReverseHistoryWindowEntries(history);
                }
            }

            return Results.Json(
                ProjectHistoryWindow(history, includeMetadata, includeCommands ?? includeMetadata),
                AppJsonContext.Default.AppServerControlHistoryWindowResponse);
        });

        app.MapPost("/api/sessions/{id}/agent-control/configure", async (
            string id,
            AppServerControlConfigureRequest request,
            CancellationToken ct) =>
        {
            var session = TryGetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id);
            if (session is null) return Results.NotFound();

            if (!appServerControlRuntime.IsAttached(id)
                && !await appServerControlRuntime.EnsureAttachedAsync(id, session, ct: ct).ConfigureAwait(false))
            {
                return Results.Conflict("Agent Controller runtime is not available for this session.");
            }

            if (string.IsNullOrWhiteSpace(request.ExpectedThreadId))
            {
                var current = await appServerControlRuntime.GetHistoryWindowAsync(
                    id,
                    startIndex: null,
                    count: 1,
                    updateCache: false,
                    ct: ct).ConfigureAwait(false);
                if (current is not null && !string.IsNullOrWhiteSpace(current.Thread.ThreadId))
                {
                    request.ExpectedThreadId = current.Thread.ThreadId;
                    if (request.ExpectedTurnId is null &&
                        current.CurrentTurn.State is "running" or "starting" or "waiting" or "in_progress")
                    {
                        request.ExpectedTurnId = current.CurrentTurn.TurnId;
                    }
                }
            }

            try
            {
                var response = await appServerControlRuntime.ConfigureAsync(id, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlConfigureResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (IOException)
            {
                return Results.Conflict("Agent Controller runtime disconnected while configuring session.");
            }
        });

        app.MapPost("/api/sessions/{id}/agent-control/turn", async (
            string id,
            AppServerControlTurnRequest request,
            int? waitTimeoutMs,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            var session = GetSessionListDto(sessionManager, sessionSupervisor, appServerControlRuntime)
                .Sessions.First(item => item.Id == id);

            if (!appServerControlRuntime.IsAttached(id)
                && !await appServerControlRuntime.EnsureAttachedAsync(id, session, ct: ct).ConfigureAwait(false))
            {
                return Results.Conflict("Agent Controller runtime is not available for this session.");
            }

            AppServerControlTurnStartResponse response;
            try
            {
                response = await appServerControlRuntime.StartTurnAsync(id, request, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (IOException)
            {
                return Results.Conflict("Agent Controller runtime disconnected while starting turn.");
            }
            RecordPromptHistory(id, request, InputHistorySources.SessionPrompt, InputHistorySurfaces.AgentControl);
            if (waitTimeoutMs is > 0)
            {
                var waited = await WaitForAgentTurnAsync(
                    appServerControlRuntime,
                    id,
                    response.TurnId,
                    waitTimeoutMs.Value,
                    response,
                    ct).ConfigureAwait(false);
                return Results.Json(waited, AppJsonContext.Default.AgentTurnWaitResponse);
            }
            return Results.Json(response, AppJsonContext.Default.AppServerControlTurnStartResponse);
        });

        app.MapGet("/api/sessions/{id}/agent-control/wait", async (
            string id,
            string? turnId,
            int? timeoutMs,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!appServerControlRuntime.IsAttached(id))
            {
                return Results.Conflict("Agent Controller runtime is not attached.");
            }

            var waited = await WaitForAgentTurnAsync(
                appServerControlRuntime,
                id,
                string.IsNullOrWhiteSpace(turnId) ? null : turnId.Trim(),
                timeoutMs ?? 30000,
                started: null,
                ct).ConfigureAwait(false);
            return Results.Json(waited, AppJsonContext.Default.AgentTurnWaitResponse);
        });

        app.MapPost("/api/sessions/{id}/agent-control/interrupt", async (
            string id,
            AppServerControlInterruptRequest request,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!appServerControlRuntime.IsAttached(id))
            {
                return Results.Conflict("Agent Controller runtime is not attached.");
            }

            try
            {
                var response = await appServerControlRuntime.InterruptTurnAsync(id, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (IOException)
            {
                return Results.Conflict("Agent Controller runtime disconnected while interrupting turn.");
            }
        });

        app.MapPost("/api/sessions/{id}/agent-control/tools/{toolCallId}/cancel", async (
            string id,
            string toolCallId,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.CancelToolCallAsync(id, toolCallId, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while cancelling tool call."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/terminals/{terminalId}/cancel", async (
            string id,
            string terminalId,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.CancelTerminalAsync(id, terminalId, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while cancelling terminal."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/auth/logout", async (
            string id,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.LogoutAsync(id, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while logging out."); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/sessions", async (
            string id,
            string? cwd = null,
            string? cursor = null,
            string? archived = null,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.ListAgentSessionsAsync(
                    id,
                    new AppServerControlSessionListRequest { Cwd = cwd, Cursor = cursor, Archived = archived },
                    ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlSessionListResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while listing agent sessions."); }
        });

        app.MapDelete("/api/sessions/{id}/agent-control/sessions/{providerSessionId}", async (
            string id,
            string providerSessionId,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.DeleteAgentSessionAsync(id, providerSessionId, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while deleting agent session."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/sessions/fork", async (
            string id,
            AppServerControlSessionForkRequest request,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.ForkAgentSessionAsync(id, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlSessionForkResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while forking agent session."); }
        });

        app.MapPut("/api/sessions/{id}/agent-control/sessions/title", async (
            string id,
            AppServerControlSessionTitleRequest request,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.SetAgentSessionTitleAsync(id, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while setting session title."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/sessions/{providerSessionId}/archive", async (
            string id,
            string providerSessionId,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.ArchiveAgentSessionAsync(id, providerSessionId, unarchive: false, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while archiving session."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/sessions/{providerSessionId}/unarchive", async (
            string id,
            string providerSessionId,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var response = await appServerControlRuntime.ArchiveAgentSessionAsync(id, providerSessionId, unarchive: true, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while unarchiving session."); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/sessions/status", async (
            string id,
            string? providerSessionId,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            var resolvedProviderSessionId = string.IsNullOrWhiteSpace(providerSessionId) ? null : providerSessionId.Trim();
            if (resolvedProviderSessionId is null)
            {
                var current = await appServerControlRuntime.GetHistoryWindowAsync(
                    id,
                    startIndex: null,
                    count: 1,
                    updateCache: false,
                    ct: ct).ConfigureAwait(false);
                resolvedProviderSessionId = string.IsNullOrWhiteSpace(current?.Thread.ThreadId)
                    ? null
                    : current.Thread.ThreadId.Trim();
                if (resolvedProviderSessionId is null)
                {
                    return Results.Conflict("No active provider session ID is available yet; supply providerSessionId explicitly.");
                }
            }
            try
            {
                var payload = await appServerControlRuntime.ExecuteRawAgentCommandAsync(
                    id, "session.status", env => env.SessionTarget = new() { ProviderSessionId = resolvedProviderSessionId }, ct).ConfigureAwait(false);
                return Results.Json(payload, AppJsonContext.Default.JsonElement);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while reading session status."); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/sessions/{providerSessionId}/status", async (
            string id,
            string providerSessionId,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var payload = await appServerControlRuntime.ExecuteRawAgentCommandAsync(
                    id, "session.status", env => env.SessionTarget = new() { ProviderSessionId = providerSessionId }, ct).ConfigureAwait(false);
                return Results.Json(payload, AppJsonContext.Default.JsonElement);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while reading session status."); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/options", async (
            string id,
            string? cwd = null,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var payload = await appServerControlRuntime.ExecuteRawAgentCommandAsync(
                    id, "session.options", env => env.ListSessions = new() { Cwd = cwd }, ct).ConfigureAwait(false);
                return Results.Json(payload, AppJsonContext.Default.JsonElement);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while reading session options."); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/auth/status", async (string id, CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var payload = await appServerControlRuntime.ExecuteRawAgentCommandAsync(id, "auth.status", null, ct).ConfigureAwait(false);
                return Results.Json(payload, AppJsonContext.Default.JsonElement);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while reading auth status."); }
        });

        app.MapGet("/api/sessions/{id}/agent-control/providers", async (string id, CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var payload = await appServerControlRuntime.ExecuteRawAgentCommandAsync(id, "providers.list", null, ct).ConfigureAwait(false);
                return Results.Json(payload, AppJsonContext.Default.JsonElement);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while listing providers."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/steer", async (
            string id,
            AppServerControlSteerRequest request,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!appServerControlRuntime.IsAttached(id))
            {
                return Results.Conflict("Agent Controller runtime is not attached.");
            }

            try
            {
                var response = await appServerControlRuntime.SteerTurnAsync(id, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (IOException)
            {
                return Results.Conflict("Agent Controller runtime disconnected while steering turn.");
            }
        });

        app.MapPost("/api/sessions/{id}/agent-control/requests/{requestId}/decision", async (
            string id,
            string requestId,
            string decision,
            string expectedTurnId,
            string? optionId = null,
            CancellationToken ct = default) =>
        {
            if (decision is not ("accept" or "decline") || string.IsNullOrWhiteSpace(expectedTurnId))
            {
                return Results.BadRequest("An explicit accept/decline decision and expectedTurnId are required.");
            }

            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!appServerControlRuntime.IsAttached(id))
            {
                return Results.Conflict("Agent Controller runtime is not attached.");
            }

            var history = await appServerControlRuntime.GetHistoryWindowAsync(id, count: 1, ct: ct).ConfigureAwait(false);
            if (!IsOpenAgentRequestInTurn(history, requestId, expectedTurnId))
            {
                return Results.Conflict("The request is not open in the expected active turn. Read agent_history before deciding.");
            }

            try
            {
                var response = await appServerControlRuntime.ResolveRequestAsync(
                    id,
                    requestId,
                    new AppServerControlRequestDecisionRequest
                    {
                        Decision = decision,
                        OptionId = string.IsNullOrWhiteSpace(optionId) ? null : optionId.Trim()
                    },
                    ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(ex.Message);
            }
        });

        app.MapPost("/api/sessions/{id}/agent-control/requests/{requestId}/user-input", async (
            string id,
            string requestId,
            AppServerControlUserInputAnswerRequest request,
            string? expectedTurnId = null,
            CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!appServerControlRuntime.IsAttached(id))
            {
                return Results.Conflict("Agent Controller runtime is not attached.");
            }

            if (!string.IsNullOrWhiteSpace(expectedTurnId))
            {
                var history = await appServerControlRuntime.GetHistoryWindowAsync(id, count: 1, updateCache: false, ct: ct).ConfigureAwait(false);
                if (!IsOpenAgentRequestInTurn(history, requestId, expectedTurnId))
                {
                    return Results.Conflict("The user-input request is not open in the expected active turn. Read agent_history before responding.");
                }
            }

            try
            {
                var response = await appServerControlRuntime.ResolveUserInputAsync(id, requestId, request, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(ex.Message);
            }
        });

        var usageHistoryService = app.Services.GetRequiredService<UsageHistoryService>();
        var sideQuestionService = app.Services.GetRequiredService<AgentSideQuestionService>();
        app.Services.GetRequiredService<SessionAppServerControlHostRuntimeService>().UsageObserved +=
            (sessionId, provider, threadId, model, cwd, usage, counterScope) =>
            {
                var topic = sessionManager.GetSession(sessionId)?.Topic;
                usageHistoryService.RecordUsage(sessionId, provider, threadId, model, cwd, topic, usage, counterScope);
            };

        app.MapGet("/api/usage/history", (int? days) =>
        {
            var report = usageHistoryService.GetHistory(days ?? 30);
            return Results.Json(report, AppJsonContext.Default.UsageHistoryResponse);
        });

        app.MapDelete("/api/usage/history", () =>
        {
            usageHistoryService.ClearHistory();
            return Results.Ok();
        });

        app.MapGet("/api/sessions/{id}/agent-control/usage", async (string id, CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");
            try
            {
                var usage = await appServerControlRuntime.ReadUsageAsync(id, ct).ConfigureAwait(false);
                return Results.Json(usage, AppJsonContext.Default.AppServerControlUsageSummary);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while reading usage."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/compact", async (
            string id,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            if (!appServerControlRuntime.IsAttached(id))
            {
                return Results.Conflict("Agent Controller runtime is not attached.");
            }

            string? instructions = null;
            if (httpContext.Request.ContentLength is > 0 ||
                httpContext.Request.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    var body = await JsonSerializer.DeserializeAsync(
                        httpContext.Request.Body,
                        AppJsonContext.Default.AppServerControlCompactRequest,
                        ct).ConfigureAwait(false);
                    instructions = body?.Instructions;
                }
                catch (JsonException)
                {
                    return Results.BadRequest("Invalid compact request payload.");
                }
            }

            try
            {
                var response = await appServerControlRuntime.CompactThreadAsync(id, instructions, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPost("/api/sessions/{id}/agent-control/rewind", async (
            string id,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (sessionManager.GetSession(id) is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");

            AppServerControlRewindRequest? rewindRequest = null;
            if (httpContext.Request.ContentLength is > 0 ||
                httpContext.Request.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    rewindRequest = await JsonSerializer.DeserializeAsync(
                        httpContext.Request.Body,
                        AppJsonContext.Default.AppServerControlRewindRequest,
                        ct).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    return Results.BadRequest("Invalid rewind request payload.");
                }
            }

            try
            {
                var response = await appServerControlRuntime.RewindThreadAsync(id, rewindRequest, ct).ConfigureAwait(false);
                return Results.Json(response, AppJsonContext.Default.AppServerControlCommandAcceptedResponse);
            }
            catch (InvalidOperationException ex) { return Results.BadRequest(ex.Message); }
            catch (IOException) { return Results.Conflict("Agent Controller runtime disconnected while rewinding."); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/btw", async (
            string id,
            AgentSideQuestionRequest request,
            CancellationToken ct) =>
        {
            var session = sessionManager.GetSession(id);
            if (session is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request?.Question))
                return Results.BadRequest("Question is required.");

            try
            {
                var sessionDto = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id);
                var providerHint = aiCliProfileService.NormalizeProfile(sessionDto.ProfileHint, sessionDto);
                var result = await sideQuestionService.AskAsync(
                    id,
                    providerHint,
                    session.CurrentDirectory,
                    request.Question,
                    ct).ConfigureAwait(false);
                return Results.Json(result, AppJsonContext.Default.AgentSideQuestionResponse);
            }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
        });

        app.MapPost("/api/sessions/{id}/agent-control/fork", async (
            string id,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var sourceSession = sessionManager.GetSession(id);
            if (sourceSession is null) return Results.NotFound();
            if (!appServerControlRuntime.IsAttached(id))
                return Results.Conflict("Agent Controller runtime is not attached.");

            AgentForkNewSessionRequest? forkRequest = null;
            if (httpContext.Request.ContentLength is > 0 ||
                httpContext.Request.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    forkRequest = await JsonSerializer.DeserializeAsync(
                        httpContext.Request.Body,
                        AppJsonContext.Default.AgentForkNewSessionRequest,
                        ct).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    return Results.BadRequest("Invalid fork request payload.");
                }
            }

            var cachedWindow = appServerControlRuntime.TryGetCachedHistoryWindow(id);
            var sourceDto = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id);
            var profile = aiCliProfileService.NormalizeProfile(sourceDto.ProfileHint ?? cachedWindow?.Provider, sourceDto);
            var cwd = sourceSession.CurrentDirectory;
            var sourceThreadId = cachedWindow?.Thread?.ThreadId;
            string? forkedNativeThreadId = null;
            var useClaudeForkFlag = false;
            var mode = "native";

            if (string.Equals(profile, AiCliProfileService.ClaudeProfile, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(sourceThreadId))
            {
                forkedNativeThreadId = sourceThreadId;
                useClaudeForkFlag = true;
            }
            else
            {
                try
                {
                    var nativeFork = await appServerControlRuntime.ForkAgentSessionAsync(
                        id,
                        new AppServerControlSessionForkRequest
                        {
                            ProviderSessionId = sourceThreadId,
                            TurnId = forkRequest?.TurnId,
                            CursorId = forkRequest?.CursorId,
                            Title = forkRequest?.Title,
                            Cwd = cwd
                        },
                        ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(nativeFork.SessionId))
                    {
                        forkedNativeThreadId = nativeFork.SessionId;
                    }
                }
                catch (InvalidOperationException)
                {
                    mode = "handoff";
                }
                catch (IOException)
                {
                    mode = "handoff";
                }
            }

            if (string.IsNullOrWhiteSpace(forkedNativeThreadId))
            {
                mode = "handoff";
            }

            var createdSession = await sessionManager.CreateSessionAsync(
                shellType: null,
                cols: 120,
                rows: 36,
                workingDirectory: cwd,
                ct: ct).ConfigureAwait(false);
            var newSessionId = createdSession?.Id;
            if (string.IsNullOrWhiteSpace(newSessionId))
            {
                return Results.Problem("Failed to create forked session.");
            }

            if (profile != AiCliProfileService.UnknownProfile)
                sessionManager.SetProfileHint(newSessionId, profile);
            sessionManager.SetAppServerControlOnly(newSessionId, true);

            var baseName = !string.IsNullOrWhiteSpace(forkRequest?.Title)
                ? forkRequest.Title.Trim()
                : !string.IsNullOrWhiteSpace(sourceSession.Topic)
                    ? $"{sourceSession.Topic.Trim()} (fork)"
                    : $"{sourceSession.Name} (fork)";
            sessionManager.SetSessionTopic(newSessionId, baseName);

            if (mode == "native" && !string.IsNullOrWhiteSpace(forkedNativeThreadId))
            {
                if (useClaudeForkFlag)
                {
                    appServerControlRuntime.MarkPendingForkSession(newSessionId);
                }
                sessionManager.SetAppServerControlResumeThreadId(newSessionId, forkedNativeThreadId);
            }
            else
            {
                var sourceItems = cachedWindow?.History ?? [];
                var handoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
                    ConversationId: $"fork_{Guid.NewGuid():N}"[..16],
                    FromProvider: profile,
                    FromModel: cachedWindow?.QuickSettings?.Model,
                    FromThreadId: sourceThreadId,
                    ToProvider: profile,
                    ToModel: cachedWindow?.QuickSettings?.Model,
                    WorkingDirectory: cwd ?? string.Empty,
                    TlbxTopic: sourceSession.Topic,
                    AgentTopic: null,
                    HandoffNote: "Forked conversation branch from parent session.",
                    IsDelta: false,
                    AfterOrder: null,
                    HistoryItems: sourceItems));
                appServerControlRuntime.StagePendingHandoff(newSessionId, handoff.Envelope, sourceItems);
            }

            var newSessionDto = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, newSessionId);
            var prewarmSession = newSessionDto;
            var prewarmResume = mode == "native" ? forkedNativeThreadId : null;
            _ = Task.Run(
                () => appServerControlRuntime.EnsureAttachedAsync(
                    newSessionId,
                    prewarmSession,
                    prewarmResume,
                    CancellationToken.None),
                CancellationToken.None);

            return Results.Json(
                new AgentForkNewSessionResponse
                {
                    Session = newSessionDto,
                    Mode = mode,
                    NativeThreadId = prewarmResume
                },
                AppJsonContext.Default.AgentForkNewSessionResponse);
        });

        app.MapGet("/api/sessions/{id}/buffer/text", async (string id, bool includeBase64 = false, CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            var snapshot = await sessionManager.GetBufferAsync(id, ct: ct);
            if (snapshot is null)
            {
                return Results.NotFound();
            }

            var response = new SessionBufferTextResponse
            {
                SessionId = id,
                ByteLength = snapshot.Data.Length,
                Text = Encoding.UTF8.GetString(snapshot.Data),
                Base64 = includeBase64 ? Convert.ToBase64String(snapshot.Data) : null
            };

            return Results.Json(response, AppJsonContext.Default.SessionBufferTextResponse);
        });

        app.MapGet("/api/sessions/{id}/buffer/tail", async (string id, int lines = 120, bool stripAnsi = true, CancellationToken ct = default) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            var snapshot = await sessionManager.GetBufferAsync(id, ct: ct);
            if (snapshot is null)
            {
                return Results.NotFound();
            }

            var text = TerminalOutputSanitizer.Decode(snapshot.Data);
            if (stripAnsi)
            {
                text = TerminalOutputSanitizer.StripEscapeSequences(text);
            }

            text = TerminalOutputSanitizer.TailLines(text, lines, out _, out _);
            return Results.Text(text, "text/plain", Encoding.UTF8);
        });

        app.MapGet("/api/sessions/{id}/activity", (string id, int seconds = 120, int bellLimit = 25) =>
        {
            if (sessionManager.GetSession(id) is null)
            {
                return Results.NotFound();
            }

            var response = sessionTelemetry.GetActivity(id, seconds, bellLimit);
            return Results.Json(response, AppJsonContext.Default.SessionActivityResponse);
        });

        app.MapPost("/api/notifications", (TerminalNotificationRequest request) =>
        {
            var sessionId = request.SessionId?.Trim();
            if (string.IsNullOrEmpty(sessionId))
            {
                return Results.BadRequest("sessionId required");
            }

            if (sessionManager.GetSession(sessionId) is null)
            {
                return Results.NotFound();
            }

            return sessionTelemetry.TryPublishAdHocNotification(
                sessionId,
                request.Title,
                request.Body,
                request.Priority)
                ? Results.NoContent()
                : Results.BadRequest("body required");
        });

        app.MapGet("/api/sessions/{id}/agent", async (
            string id,
            int tailLines = 80,
            int activitySeconds = 90,
            int bellLimit = 8,
            CancellationToken ct = default) =>
        {
            var response = await agentVibe.BuildVibeAsync(id, tailLines, activitySeconds, bellLimit, ct);
            return response is null
                ? Results.NotFound()
                : Results.Json(response, AppJsonContext.Default.AgentSessionVibeResponse);
        });

        app.MapGet("/api/sessions/{id}/agent/feed", async (
            string id,
            int tailLines = 80,
            int activitySeconds = 90,
            int bellLimit = 8,
            CancellationToken ct = default) =>
        {
            var vibe = await agentVibe.BuildVibeAsync(id, tailLines, activitySeconds, bellLimit, ct);
            if (vibe is null)
            {
                return Results.NotFound();
            }

            var feed = agentFeed.GetFeed(id, vibe.Source, vibe.Activities, vibe.GeneratedAt);
            return Results.Json(feed, AppJsonContext.Default.AgentSessionFeedResponse);
        });

        app.MapPut("/api/sessions/{id}/name", async (string id, RenameSessionRequest request, bool auto = false, CancellationToken ct = default) =>
        {
            if (!await sessionManager.SetSessionNameAsync(id, request.Name, isManual: !auto, ct))
            {
                return Results.NotFound();
            }
            return Results.Ok();
        });

        app.MapPut("/api/sessions/{id}/bookmark", (string id, SetBookmarkRequest request) =>
        {
            if (!sessionManager.SetBookmarkId(id, request.BookmarkId))
            {
                return Results.NotFound();
            }
            return Results.Ok();
        });

        app.MapPut("/api/sessions/{id}/notes", (string id, SetSessionNotesRequest request) =>
        {
            if (!sessionManager.SetSessionNotes(id, request.Notes))
            {
                return Results.NotFound();
            }
            return Results.Json(GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id), AppJsonContext.Default.SessionInfoDto);
        });

        app.MapPut("/api/sessions/{id}/topic", (string id, SetSessionTopicRequest request) =>
        {
            if (!sessionManager.SetSessionTopic(id, request.Topic))
            {
                return Results.NotFound();
            }
            app.Services.GetRequiredService<ConversationIndexService>().UpdateSessionTopic(id, request.Topic);
            app.Services.GetRequiredService<Mcp.McpSessionEnvironmentTracker>().RecordTopicUpdated(id);
            app.Services.GetRequiredService<SessionContextSnapshotService>()
                .SaveForSession(id, sessionManager, app.Services.GetRequiredService<Git.GitWatcherService>());
            return Results.Json(GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id), AppJsonContext.Default.SessionInfoDto);
        });

        app.MapGet("/api/sessions/background", (string? parentSessionId) =>
        {
            var sessions = sessionManager.GetBackgroundSessions(parentSessionId);
            return Results.Json(
                new BackgroundSessionListResponse { Sessions = sessions },
                AppJsonContext.Default.BackgroundSessionListResponse);
        });

        app.MapPost("/api/sessions/{id}/background/report", async (string id, BackgroundSessionReportRequest request, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Status))
            {
                return Results.BadRequest("status is required (done, needs_input, or failed).");
            }
            var record = sessionManager.UpdateBackgroundSessionReport(
                id,
                request.Status,
                request.Summary ?? string.Empty,
                request.Question);
            if (record is null)
            {
                return Results.NotFound();
            }

            app.Services.GetRequiredService<Mcp.McpSessionEnvironmentTracker>()
                .RecordBackgroundChildUpdate(record.ParentSessionId);

            var closed = false;
            if (request.AutoClose && string.Equals(record.State, "completed", StringComparison.Ordinal))
            {
                await sessionManager.CloseSessionAsync(id, ct).ConfigureAwait(false);
                closed = true;
            }

            return Results.Json(
                new BackgroundSessionReportResponse
                {
                    SessionId = id,
                    ParentSessionId = record.ParentSessionId,
                    State = record.State,
                    Summary = record.Summary ?? string.Empty,
                    Question = record.Question,
                    Closed = closed
                },
                AppJsonContext.Default.BackgroundSessionReportResponse);
        });

        app.MapPut("/api/sessions/{id}/control", (string id, SetSessionControlRequest request) =>
        {
            if (!sessionManager.SetAgentControlled(id, request.AgentControlled))
            {
                return Results.NotFound();
            }

            return Results.Json(GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, id), AppJsonContext.Default.SessionInfoDto);
        });

        app.MapPost("/api/sessions/{id}/upload", async (string id, IFormFile file, string? source, CancellationToken ct) =>
        {
            var session = sessionManager.GetSession(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            if (file is null || file.Length == 0)
            {
                return Results.BadRequest("No file provided");
            }

            var targetPath = await SaveUploadedFileAsync(sessionManager, id, file, ct);

            // To make Johannes happy
            if (!File.Exists(targetPath))
            {
                return Results.Problem("File write succeeded but file not found");
            }

            // Use 8.3 short path on Windows for compatibility with legacy apps
            var responsePath = ToShortPath(targetPath);

            inputHistory.RecordUpload(
                id,
                session.Name,
                session.CurrentDirectory,
                responsePath,
                file.FileName,
                file.ContentType,
                file.Length,
                source ?? InputHistorySources.Upload,
                appServerControlRuntime.IsAttached(id)
                    ? InputHistorySurfaces.AgentControl
                    : InputHistorySurfaces.Terminal);

            return Results.Json(new FileUploadResponse { Path = responsePath }, AppJsonContext.Default.FileUploadResponse);
        }).DisableAntiforgery();

        app.MapPost("/api/sessions/{id}/paste-clipboard-image", async (string id, IFormFile file, HttpContext context, CancellationToken ct) =>
        {
            var session = sessionManager.GetSession(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            if (file is null || file.Length == 0)
            {
                return Results.BadRequest("No file provided");
            }

            var targetPath = await SaveUploadedFileAsync(sessionManager, id, file, ct);

            var success = await TrySetClipboardImageAsync(
                sessionManager,
                clipboardService,
                session,
                id,
                targetPath,
                file.ContentType,
                ct);
            if (!success)
            {
                return Results.Problem("Failed to set clipboard");
            }

            var inputBrowser = BrowserIdentity.TryBuildFromBrowserRequest(context.Request);
            if (inputBrowser is not null)
                await terminalSizeControlService.RecordInputAsync(id, inputBrowser, BrowserIdentity.GetDeviceLabel(context.Request), ct);
            await sessionManager.SendInputAsync(id, new byte[] { 0x1b, 0x76 }, ct);

            inputHistory.RecordUpload(
                id,
                session.Name,
                session.CurrentDirectory,
                ToShortPath(targetPath),
                file.FileName,
                file.ContentType,
                file.Length,
                InputHistorySources.Clipboard,
                appServerControlRuntime.IsAttached(id)
                    ? InputHistorySurfaces.AgentControl
                    : InputHistorySurfaces.Terminal);

            return Results.Ok();
        }).DisableAntiforgery();

        app.MapPost("/api/sessions/{id}/inject-guidance", (string id) =>
        {
            var session = sessionManager.GetSession(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            var cwd = session.CurrentDirectory;
            if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
            {
                return Results.BadRequest("Session has no valid working directory");
            }

            var tlbxDir = TlbxDirectory.Ensure(cwd);

            return Results.Json(new InjectGuidanceResponse
            {
                TlbxDir = tlbxDir,
                TlbxCliShellPath = Path.Combine(tlbxDir, "tlbx_cli.sh"),
                TlbxCliPowerShellPath = Path.Combine(tlbxDir, "tlbx_cli.ps1"),
                ClaudeMdUpdated = false,
                AgentsMdUpdated = false,
            }, AppJsonContext.Default.InjectGuidanceResponse);
        });
    }

    internal static bool TryGetInputBytes(
        SessionInputRequest request,
        out byte[] data,
        out string error)
    {
        data = [];
        error = "";

        var hasText = !string.IsNullOrEmpty(request.Text);
        var hasBase64 = !string.IsNullOrEmpty(request.Base64);

        if (hasText == hasBase64)
        {
            error = "Provide exactly one of text or base64.";
            return false;
        }

        if (hasText)
        {
            var text = request.Text!;
            if (request.AppendNewline)
            {
                text += "\r";
            }

            data = Encoding.UTF8.GetBytes(text);
            return true;
        }

        try
        {
            data = Convert.FromBase64String(request.Base64!);
            if (request.AppendNewline)
            {
                Array.Resize(ref data, data.Length + 1);
                data[^1] = (byte)'\r';
            }
            return true;
        }
        catch (FormatException)
        {
            error = "base64 is invalid.";
            return false;
        }
    }

    internal static bool IsShellForeground(SessionInfo? session)
    {
        if (session is null || !session.IsRunning) return false;
        // A fresh host snapshot leaves child metadata empty when the shell itself owns the PTY.
        if (session.ForegroundPid is null && string.IsNullOrEmpty(session.ForegroundName)) return true;
        if (session.ForegroundPid != session.Pid) return false;
        var name = session.ForegroundName;
        return string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, session.ShellType, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, session.ShellType + ".exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryGetPasteInputBytes(
        SessionPasteRequest request,
        out byte[] data,
        out string error)
    {
        data = [];
        error = "";

        if (!TryGetPasteText(request, out var text, out error))
        {
            return false;
        }

        text = SanitizeTerminalPasteContent(text);
        if (request.IsFilePath)
        {
            text = "\"" + text + "\"";
        }

        text = NormalizeTerminalPasteLineEndings(text);
        if (request.BracketedPaste)
        {
            text = "\u001b[200~" + text + "\u001b[201~";
        }

        data = Encoding.UTF8.GetBytes(text);
        return true;
    }

    internal static async Task<bool> SendHistoryPasteAsync(
        TtyHostSessionManager sessionManager,
        SessionTelemetryService sessionTelemetry,
        string sessionId,
        string text,
        bool bracketedPaste,
        bool isFilePath,
        CancellationToken ct = default)
    {
        if (sessionManager.GetSession(sessionId) is null)
        {
            return false;
        }

        var request = new SessionPasteRequest
        {
            Text = text,
            BracketedPaste = bracketedPaste,
            IsFilePath = isFilePath
        };
        if (!TryGetPasteInputBytes(request, out var data, out _))
        {
            return false;
        }

        await SendPasteInputAndRecordAsync(
            sessionManager,
            sessionTelemetry,
            sessionId,
            data,
            bracketedPaste,
            ct).ConfigureAwait(false);
        return true;
    }

    private static string? GetPromptHistoryText(SessionPromptRequest request)
    {
        if (!string.IsNullOrEmpty(request.Text))
        {
            return request.Text;
        }

        if (string.IsNullOrEmpty(request.Base64))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(request.Base64));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool TryGetPasteText(SessionPasteRequest request, out string text, out string error)
    {
        text = "";
        error = "";

        var hasText = request.Text is not null;
        var hasBase64 = !string.IsNullOrEmpty(request.Base64);

        if (hasText == hasBase64)
        {
            error = "Provide exactly one of text or base64.";
            return false;
        }

        if (hasText)
        {
            text = request.Text!;
            return true;
        }

        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(request.Base64!));
            return true;
        }
        catch (FormatException)
        {
            error = "base64 is invalid.";
            return false;
        }
    }

    internal static string NormalizeTerminalPasteLineEndings(string text)
    {
        return text.Replace("\r\n", "\r", StringComparison.Ordinal)
            .Replace('\n', '\r');
    }

    internal static string SanitizeTerminalPasteContent(string text)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        text = CsiEscapeSequenceRegex().Replace(text, "");
        text = OscEscapeSequenceRegex().Replace(text, "");
        text = StringTerminatedEscapeSequenceRegex().Replace(text, "");
        return SimpleEscapeSequenceRegex().Replace(text, "");
    }

    internal static bool TryGetKeyInputBytes(
        SessionKeyInputRequest request,
        out byte[] data,
        out string error)
    {
        data = [];
        error = "";

        if (request.Keys is null || request.Keys.Count == 0)
        {
            error = "Provide at least one key.";
            return false;
        }

        if (!request.Literal && request.Keys.Any(string.IsNullOrWhiteSpace))
        {
            error = "Keys cannot be empty.";
            return false;
        }

        data = TmuxKeyTranslator.TranslateKeys(request.Keys, request.Literal);
        return true;
    }

    internal static bool TryGetPromptInputSequence(
        SessionPromptRequest request,
        bool interruptFirst,
        out byte[]? interruptData,
        out byte[] promptData,
        out byte[] submitData,
        out int interruptDelayMs,
        out int submitDelayMs,
        out string error)
    {
        interruptData = null;
        promptData = [];
        submitData = [];
        error = "";

        if (request.InterruptDelayMs < 0 || request.SubmitDelayMs < 0 || request.FollowupSubmitDelayMs < 0)
        {
            interruptDelayMs = 0;
            submitDelayMs = 0;
            error = "Delay values cannot be negative.";
            return false;
        }

        interruptDelayMs = request.InterruptDelayMs;
        submitDelayMs = request.SubmitDelayMs;

        if (!TryGetInputBytes(new SessionInputRequest
        {
            Text = request.Text,
            Base64 = request.Base64,
            AppendNewline = false
        },
            out promptData,
            out error))
        {
            return false;
        }

        if (!TryGetKeyInputBytes(new SessionKeyInputRequest
        {
            Keys = request.SubmitKeys,
            Literal = request.LiteralSubmitKeys
        },
            out submitData,
            out error))
        {
            error = error == "Provide at least one key."
                ? "Provide at least one submit key."
                : error;
            return false;
        }

        if (!interruptFirst)
        {
            return true;
        }

        if (!TryGetKeyInputBytes(new SessionKeyInputRequest
        {
            Keys = request.InterruptKeys,
            Literal = request.LiteralInterruptKeys
        },
            out var translatedInterruptData,
            out error))
        {
            error = error == "Provide at least one key."
                ? "Provide at least one interrupt key."
                : error;
            return false;
        }

        interruptData = translatedInterruptData;
        return true;
    }

    internal static bool TryGetPromptInputSequence(
        SessionPromptRequest request,
        out byte[]? interruptData,
        out byte[] promptData,
        out byte[] submitData,
        out int interruptDelayMs,
        out int submitDelayMs,
        out string error)
    {
        return TryGetPromptInputSequence(
            request,
            request.InterruptFirst,
            out interruptData,
            out promptData,
            out submitData,
            out interruptDelayMs,
            out submitDelayMs,
            out error);
    }

    internal static bool TryBuildPromptExecutionPlan(
        SessionPromptRequest request,
        SessionInfoDto session,
        AiCliProfileService aiCliProfileService,
        out SessionPromptExecutionPlan plan,
        out string error)
    {
        plan = new SessionPromptExecutionPlan(null, [], [], 0, 0, 0, 0);
        error = "";

        var mode = NormalizePromptMode(request.Mode);
        if (mode is null)
        {
            error = "Mode must be auto, append, or interrupt-first.";
            return false;
        }

        var supervisor = session.Supervisor ?? new SessionSupervisorInfoDto();
        var profile = aiCliProfileService.NormalizeProfile(request.Profile, session);
        var interruptFirst = mode switch
        {
            "interrupt-first" => true,
            "append" => false,
            _ => supervisor.State == SessionSupervisorService.BusyTurnState
        };

        if (!TryGetPromptInputSequence(
                request,
                interruptFirst,
                out var interruptData,
                out var promptData,
                out var submitData,
                out var interruptDelayMs,
                out var submitDelayMs,
                out error))
        {
            return false;
        }

        var followupSubmitCount = request.FollowupSubmitCount;
        if (followupSubmitCount <= 0 &&
            request.Text?.AsSpan().Contains("\n", StringComparison.Ordinal) == true &&
            aiCliProfileService.IsInteractiveAi(profile))
        {
            followupSubmitCount = 1;
        }

        plan = new SessionPromptExecutionPlan(
            interruptData,
            promptData,
            submitData,
            interruptDelayMs,
            submitDelayMs,
            followupSubmitCount,
            request.FollowupSubmitDelayMs);
        return true;
    }

    private static string? NormalizePromptMode(string? mode)
    {
        return (mode ?? "auto").Trim().ToLowerInvariant() switch
        {
            "auto" => "auto",
            "append" => "append",
            "interrupt-first" or "interruptfirst" => "interrupt-first",
            _ => null
        };
    }

    private static bool TryResolveQueueRunAt(
        ManagerBarQueueEnqueueRequest request,
        DateTimeOffset now,
        out DateTimeOffset? runAt,
        out string error)
    {
        runAt = null;
        error = "";

        var hasDelay = request.DelayMs is not null;
        var hasRunAt = request.RunAt is not null;
        var hasRepeatInterval = request.RepeatEveryMs is not null;
        if (request.RepeatCount is not null && !hasRepeatInterval)
        {
            error = "repeatCount requires repeatEveryMs.";
            return false;
        }

        if (hasRepeatInterval)
        {
            var repeatEveryMs = request.RepeatEveryMs.GetValueOrDefault();
            if (repeatEveryMs < 1000)
            {
                error = "repeatEveryMs must be at least 1000.";
                return false;
            }

            if (request.RepeatCount is <= 1)
            {
                error = "repeatCount must be at least 2 when provided.";
                return false;
            }
        }

        if (!hasDelay && !hasRunAt)
        {
            if (hasRepeatInterval)
            {
                try
                {
                    runAt = now.AddMilliseconds(request.RepeatEveryMs!.Value);
                }
                catch (ArgumentOutOfRangeException)
                {
                    error = "repeatEveryMs is too large.";
                    return false;
                }
            }
            return true;
        }

        if (hasDelay && hasRunAt)
        {
            error = "Provide either delayMs or runAt, not both.";
            return false;
        }

        if (hasDelay)
        {
            var delayMs = request.DelayMs.GetValueOrDefault();
            if (delayMs <= 0)
            {
                error = "delayMs must be positive.";
                return false;
            }

            try
            {
                runAt = now.AddMilliseconds(delayMs);
            }
            catch (ArgumentOutOfRangeException)
            {
                error = "delayMs is too large.";
                return false;
            }

            return true;
        }

        var requestedRunAt = request.RunAt.GetValueOrDefault().ToUniversalTime();
        if (requestedRunAt <= now.ToUniversalTime())
        {
            error = "runAt must be in the future.";
            return false;
        }

        runAt = requestedRunAt;
        return true;
    }

    private static async Task ExecutePromptPlanAsync(
        TtyHostSessionManager sessionManager,
        SessionTelemetryService sessionTelemetry,
        string sessionId,
        SessionPromptExecutionPlan plan,
        CancellationToken ct)
    {
        await SessionPromptPlanExecutor.ExecuteAsync(
            plan,
            (data, cancellationToken) => SendInputAndRecordAsync(sessionManager, sessionTelemetry, sessionId, data, cancellationToken),
            static (delayMs, cancellationToken) => Task.Delay(delayMs, cancellationToken),
            ct).ConfigureAwait(false);
    }

    private static async Task<SessionInfoDto> EnsureWorkerReadyForPromptAsync(
        TtyHostSessionManager sessionManager,
        SessionTelemetryService sessionTelemetry,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        AiCliProfileService aiCliProfileService,
        WorkerSessionRegistryService workerSessionRegistry,
        string sessionId,
        SessionPromptRequest request,
        CancellationToken ct)
    {
        var session = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId);
        if (session.Supervisor?.State != SessionSupervisorService.ShellState)
        {
            return session;
        }

        if (!TryBuildWorkerAutoResumePlan(sessionId, request, session, aiCliProfileService, workerSessionRegistry, out var resumePlan))
        {
            return session;
        }

        await SendInputAndRecordAsync(
            sessionManager,
            sessionTelemetry,
            sessionId,
            Encoding.UTF8.GetBytes(resumePlan.LaunchCommand + "\r"),
            ct);

        if (resumePlan.LaunchDelayMs > 0)
        {
            await Task.Delay(resumePlan.LaunchDelayMs, ct);
        }

        foreach (var slashCommand in resumePlan.SlashCommands)
        {
            var currentSession = GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId);
            if (!TryBuildPromptExecutionPlan(
                    new SessionPromptRequest
                    {
                        Text = slashCommand,
                        Mode = "auto",
                        Profile = resumePlan.Profile,
                        SubmitDelayMs = resumePlan.SlashCommandDelayMs
                    },
                    currentSession,
                    aiCliProfileService,
                    out var slashPlan,
                    out _))
            {
                continue;
            }

            await ExecutePromptPlanAsync(sessionManager, sessionTelemetry, sessionId, slashPlan, ct);
        }

        return GetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId);
    }

    internal static bool TryBuildWorkerAutoResumePlan(
        string sessionId,
        SessionPromptRequest request,
        SessionInfoDto session,
        AiCliProfileService aiCliProfileService,
        WorkerSessionRegistryService workerSessionRegistry,
        out WorkerAutoResumePlan plan)
    {
        plan = new WorkerAutoResumePlan(string.Empty, AiCliProfileService.UnknownProfile, [], 0, 0);

        if (session.Supervisor?.State != SessionSupervisorService.ShellState)
        {
            return false;
        }

        if (session.AppServerControlOnly)
        {
            return false;
        }

        var hasRegistry = workerSessionRegistry.TryGet(sessionId, out var registration);
        var profile = aiCliProfileService.NormalizeProfile(
            request.Profile ?? (hasRegistry ? registration!.Profile : null),
            session);

        if (!aiCliProfileService.IsInteractiveAi(profile))
        {
            return false;
        }

        var launchCommand = hasRegistry
            ? registration!.LaunchCommand
            : aiCliProfileService.GetDefaultLaunchCommand(profile);

        if (string.IsNullOrWhiteSpace(launchCommand))
        {
            return false;
        }

        plan = new WorkerAutoResumePlan(
            launchCommand.Trim(),
            profile,
            hasRegistry ? registration!.SlashCommands : [],
            hasRegistry ? registration!.LaunchDelayMs : 1200,
            hasRegistry ? registration!.SlashCommandDelayMs : 350);
        return true;
    }

    private static async Task SendInputAndRecordAsync(
        TtyHostSessionManager sessionManager,
        SessionTelemetryService sessionTelemetry,
        string sessionId,
        byte[] data,
        CancellationToken ct = default)
    {
        sessionTelemetry.RecordInput(sessionId, data.Length);
        await sessionManager.SendInputAsync(sessionId, data, ct);
    }

    private static async Task SendPasteInputAndRecordAsync(
        TtyHostSessionManager sessionManager,
        SessionTelemetryService sessionTelemetry,
        string sessionId,
        byte[] data,
        bool bracketedPaste,
        CancellationToken ct = default)
    {
        if (bracketedPaste || data.Length <= NonBracketedPasteChunkSize)
        {
            await SendInputAndRecordAsync(sessionManager, sessionTelemetry, sessionId, data, ct);
            return;
        }

        for (var offset = 0; offset < data.Length; offset += NonBracketedPasteChunkSize)
        {
            var length = Math.Min(NonBracketedPasteChunkSize, data.Length - offset);
            var chunk = new byte[length];
            Buffer.BlockCopy(data, offset, chunk, 0, length);
            await SendInputAndRecordAsync(sessionManager, sessionTelemetry, sessionId, chunk, ct);
            if (offset + length < data.Length)
            {
                await Task.Delay(NonBracketedPasteChunkDelayMs, ct);
            }
        }
    }

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.None, 100)]
    private static partial Regex CsiEscapeSequenceRegex();

    [GeneratedRegex(@"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", RegexOptions.None, 100)]
    private static partial Regex OscEscapeSequenceRegex();

    [GeneratedRegex(@"\x1b[PX^_][^\x1b]*\x1b\\", RegexOptions.None, 100)]
    private static partial Regex StringTerminatedEscapeSequenceRegex();

    [GeneratedRegex(@"\x1b[\x20-\x2F]*[\x30-\x7E]", RegexOptions.None, 100)]
    private static partial Regex SimpleEscapeSequenceRegex();

    internal readonly record struct WorkerAutoResumePlan(
        string LaunchCommand,
        string Profile,
        IReadOnlyList<string> SlashCommands,
        int LaunchDelayMs,
        int SlashCommandDelayMs);

    internal static int GetPreferredClipboardProcessId(SessionInfo session)
    {
        return session.HostPid > 0 ? session.HostPid : session.Pid;
    }

    internal static async Task<bool> TrySetClipboardImageAsync(
        Func<CancellationToken, Task<bool>> sessionScopedSetter,
        Func<CancellationToken, Task<bool>> fallbackSetter,
        CancellationToken ct = default)
    {
        if (await sessionScopedSetter(ct).ConfigureAwait(false))
        {
            return true;
        }

        return await fallbackSetter(ct).ConfigureAwait(false);
    }

    private static async Task<string> SaveUploadedFileAsync(
        TtyHostSessionManager sessionManager, string sessionId, IFormFile file, CancellationToken ct = default)
    {
        var fileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = string.Create(CultureInfo.InvariantCulture, $"upload_{DateTime.UtcNow:yyyyMMdd_HHmmss}");
        }

        var uploadDir = GetUploadDirectory(sessionManager, sessionId);

        var targetPath = Path.Combine(uploadDir, fileName);
        var counter = 1;
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        while (File.Exists(targetPath))
        {
            fileName = string.Create(CultureInfo.InvariantCulture, $"{baseName}_{counter}{extension}");
            targetPath = Path.Combine(uploadDir, fileName);
            counter++;
        }

        await using (var stream = File.Create(targetPath))
        {
            await file.CopyToAsync(stream, ct);
        }

        return targetPath;
    }

    private static Task<bool> TrySetClipboardImageAsync(
        TtyHostSessionManager sessionManager,
        ClipboardService clipboardService,
        SessionInfo session,
        string sessionId,
        string targetPath,
        string? mimeType,
        CancellationToken ct = default)
    {
        var preferredProcessId = GetPreferredClipboardProcessId(session);
        return TrySetClipboardImageAsync(
            token => sessionManager.SetClipboardImageAsync(sessionId, targetPath, mimeType, token),
            _ => clipboardService.SetImageAsync(targetPath, mimeType, preferredProcessId),
            ct);
    }

    private static string GetUploadDirectory(TtyHostSessionManager sessionManager, string sessionId)
    {
        var session = sessionManager.GetSession(sessionId);
        var cwd = session?.CurrentDirectory;

        if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
        {
            try
            {
                return TlbxDirectory.EnsureSubdirectory(cwd, "uploads");
            }
            catch
            {
                // Fall through to temp directory if cwd is not writable
            }
        }

        return sessionManager.GetTempDirectory(sessionId);
    }

    internal static bool IsOpenAgentRequestInTurn(
        AppServerControlHistoryWindowResponse? history, string requestId, string expectedTurnId) =>
        history is not null
        && !string.IsNullOrWhiteSpace(requestId)
        && !string.IsNullOrWhiteSpace(expectedTurnId)
        && string.Equals(history.CurrentTurn.TurnId, expectedTurnId, StringComparison.Ordinal)
        && history.Requests.Any(request =>
            string.Equals(request.RequestId, requestId, StringComparison.Ordinal)
            && string.Equals(request.TurnId, expectedTurnId, StringComparison.Ordinal)
            && string.Equals(request.State, "open", StringComparison.Ordinal));

    internal static SessionListDto GetSessionListDto(
        TtyHostSessionManager sessionManager,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        ManagerBarQueueService? queue = null)
    {
        var response = sessionManager.GetSessionList();
        foreach (var session in response.Sessions)
        {
            ApplySessionRuntimeMetadata(session, sessionSupervisor, appServerControlRuntime);
            session.Automation = queue?.GetAutomationStatus(session.Id);
        }

        return response;
    }

    private static void ApplySessionWorkspaceMetadata(
        TtyHostSessionManager sessionManager,
        string sessionId,
        string? workspacePath,
        string? surface,
        string? launchOrigin)
    {
        sessionManager.SetLaunchOrigin(sessionId, launchOrigin);
        sessionManager.SetWorkspacePath(sessionId, workspacePath);
        sessionManager.SetSurface(sessionId, surface);
    }

    private static TerminalTransportDiagnosticsDto BuildTerminalTransportDiagnostics(
        TtyHostSessionManager sessionManager,
        TtyHostMuxConnectionManager muxManager,
        string sessionId)
    {
        var session = sessionManager.GetSession(sessionId);
        var transport = session?.Transport;
        var runtime = sessionManager.GetTransportRuntimeSnapshot(sessionId);
        var recovery = muxManager.GetRecoveryTelemetry(sessionId);

        return new TerminalTransportDiagnosticsDto
        {
            SourceSeq = ((transport?.SourceSeq ?? 0UL) > 0 ? transport!.SourceSeq : runtime.SourceSeq).ToString(),
            MuxReceivedSeq = runtime.MuxReceivedSeq.ToString(),
            MthostIpcQueuedSeq = (transport?.IpcQueuedSeq ?? 0UL).ToString(),
            MthostIpcFlushedSeq = (transport?.IpcFlushedSeq ?? 0UL).ToString(),
            IpcBacklogFrames = transport?.IpcBacklogFrames ?? 0,
            IpcBacklogBytes = transport?.IpcBacklogBytes ?? 0,
            OldestBacklogAgeMs = transport?.OldestBacklogAgeMs ?? 0,
            ScrollbackBytes = transport?.ScrollbackBytes ?? 0,
            LastReplayBytes = Math.Max(transport?.LastReplayBytes ?? 0, runtime.LastReplayBytes),
            LastReplayReason = (runtime.LastReplayReason ?? transport?.LastReplayReason)?.ToString(),
            ReconnectCount = runtime.ReconnectCount,
            DataLossCount = Math.Max(transport?.DataLossCount ?? 0, runtime.DataLossCount),
            LastDataLossReason = (runtime.LastDataLossReason ?? transport?.LastDataLossReason)?.ToString(),
            RecoveryRequested = recovery.Requested,
            RecoveryCoalesced = recovery.Coalesced,
            RecoveryCompleted = recovery.Completed,
            RecoveryResets = recovery.Resets,
            RecoveryReplayBytes = recovery.ReplayBytes,
            RecoveryFailed = recovery.Failed
        };
    }

    private static SessionInfoDto GetSessionDto(
        TtyHostSessionManager sessionManager,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        string sessionId)
    {
        return TryGetSessionDto(sessionManager, sessionSupervisor, appServerControlRuntime, sessionId)
            ?? throw new InvalidOperationException("Session is unavailable.");
    }

    private static SessionInfoDto? TryGetSessionDto(
        TtyHostSessionManager sessionManager,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        string sessionId)
    {
        var session = sessionManager.GetVisibleSessionDto(sessionId);
        if (session is not null) ApplySessionRuntimeMetadata(session, sessionSupervisor, appServerControlRuntime);
        return session;
    }

    private static void ApplySessionRuntimeMetadata(
        SessionInfoDto session,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime)
    {
        session.Supervisor = sessionSupervisor.Describe(session);
        session.HasAppServerControlHistory = appServerControlRuntime.HasHistory(session.Id);
    }

    internal static bool IsValidHistoryOrder(string? order) =>
        string.IsNullOrWhiteSpace(order)
        || string.Equals(order, "oldestFirst", StringComparison.OrdinalIgnoreCase)
        || string.Equals(order, "newestFirst", StringComparison.OrdinalIgnoreCase);

    internal static HashSet<string> ParseHistoryKindFilter(string? kind)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(kind))
        {
            return result;
        }

        foreach (var part in kind.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                result.Add(part);
            }
        }

        return result;
    }

    internal static AppServerControlHistoryWindowResponse ReverseHistoryWindowEntries(
        AppServerControlHistoryWindowResponse history)
    {
        var reversed = new List<AppServerControlHistoryItem>(history.History);
        reversed.Reverse();
        return CloneHistoryWindowMetadata(history, reversed, history.HistoryCount, history.HistoryWindowStart, history.HistoryWindowEnd, history.HasOlderHistory, history.HasNewerHistory);
    }

    internal static AppServerControlHistoryWindowResponse CreateEmptyHistoryWindow(
        AppServerControlHistoryWindowResponse history,
        bool hasNewerHistory,
        bool hasOlderHistory = false) =>
        CloneHistoryWindowMetadata(history, [], history.HistoryCount, 0, 0, hasOlderHistory, hasNewerHistory);

    internal static AppServerControlHistoryWindowResponse FilterAndOrderHistoryWindow(
        AppServerControlHistoryWindowResponse history,
        IReadOnlySet<string> kindFilters,
        int? startIndex,
        int? beforeIndex,
        int? count,
        bool newestFirst)
    {
        var filtered = history.History
            .Where(entry => kindFilters.Contains(entry.Kind))
            .ToList();
        var total = filtered.Count;
        var effectiveCount = Math.Max(1, count ?? 80);

        int sliceStart;
        int sliceEnd;
        if (beforeIndex is { } cursor)
        {
            sliceEnd = Math.Clamp(cursor, 0, total);
            sliceStart = Math.Max(0, sliceEnd - effectiveCount);
        }
        else if (startIndex is { } explicitStart)
        {
            sliceStart = Math.Clamp(explicitStart, 0, total);
            sliceEnd = Math.Min(total, sliceStart + effectiveCount);
        }
        else
        {
            sliceEnd = total;
            sliceStart = Math.Max(0, sliceEnd - effectiveCount);
        }

        var slice = sliceEnd > sliceStart
            ? filtered.GetRange(sliceStart, sliceEnd - sliceStart)
            : [];
        if (newestFirst && slice.Count > 1)
        {
            slice.Reverse();
        }

        return CloneHistoryWindowMetadata(
            history,
            slice,
            total,
            sliceStart,
            sliceEnd,
            hasOlderHistory: sliceStart > 0,
            hasNewerHistory: sliceEnd < total);
    }

    private static AppServerControlHistoryWindowResponse CloneHistoryWindowMetadata(
        AppServerControlHistoryWindowResponse history,
        List<AppServerControlHistoryItem> entries,
        int historyCount,
        int historyWindowStart,
        int historyWindowEnd,
        bool hasOlderHistory,
        bool hasNewerHistory) =>
        new()
        {
            SessionId = history.SessionId,
            Provider = history.Provider,
            GeneratedAt = history.GeneratedAt,
            LatestSequence = history.LatestSequence,
            HistoryCount = historyCount,
            HistoryWindowStart = historyWindowStart,
            HistoryWindowEnd = historyWindowEnd,
            HasOlderHistory = hasOlderHistory,
            HasNewerHistory = hasNewerHistory,
            Session = history.Session,
            Thread = history.Thread,
            CurrentTurn = history.CurrentTurn,
            QuickSettings = history.QuickSettings,
            Streams = history.Streams,
            History = entries,
            Items = history.Items,
            Requests = history.Requests,
            Notices = history.Notices
        };

    internal static AppServerControlHistoryWindowResponse ProjectHistoryWindow(
        AppServerControlHistoryWindowResponse history,
        bool includeMetadata) => ProjectHistoryWindow(history, includeMetadata, includeMetadata);

    internal static AppServerControlHistoryWindowResponse ProjectHistoryWindow(
        AppServerControlHistoryWindowResponse history,
        bool includeMetadata,
        bool includeCommands)
    {
        if (includeMetadata && includeCommands)
        {
            return history;
        }

        if (includeMetadata)
        {
            return new AppServerControlHistoryWindowResponse
            {
                SessionId = history.SessionId,
                Provider = history.Provider,
                GeneratedAt = history.GeneratedAt,
                LatestSequence = history.LatestSequence,
                HistoryCount = history.HistoryCount,
                HistoryWindowStart = history.HistoryWindowStart,
                HistoryWindowEnd = history.HistoryWindowEnd,
                HasOlderHistory = history.HasOlderHistory,
                HasNewerHistory = history.HasNewerHistory,
                Session = new AppServerControlSessionSummary
                {
                    AgentName = history.Session.AgentName,
                    Swarm = history.Session.Swarm,
                    Usage = history.Session.Usage,
                    PromptSuggestion = history.Session.PromptSuggestion,
                    AvailableCommands = [],
                    AvailableCommandsOmitted = true,
                    SupportsSessionList = history.Session.SupportsSessionList,
                    SupportsNativeMidTurnSteer = history.Session.SupportsNativeMidTurnSteer,
                    SupportsSessionResume = history.Session.SupportsSessionResume,
                    State = history.Session.State,
                    StateLabel = history.Session.StateLabel,
                    Reason = history.Session.Reason,
                    LastError = history.Session.LastError,
                    LastEventAt = history.Session.LastEventAt,
                    LastActivityAt = history.Session.LastActivityAt
                },
                Thread = history.Thread,
                CurrentTurn = history.CurrentTurn,
                QuickSettings = history.QuickSettings,
                Streams = history.Streams,
                History = history.History,
                Items = history.Items,
                Requests = history.Requests,
                Notices = history.Notices
            };
        }

        return new AppServerControlHistoryWindowResponse
        {
            SessionId = history.SessionId,
            Provider = history.Provider,
            GeneratedAt = history.GeneratedAt,
            LatestSequence = history.LatestSequence,
            HistoryCount = history.HistoryCount,
            HistoryWindowStart = history.HistoryWindowStart,
            HistoryWindowEnd = history.HistoryWindowEnd,
            HasOlderHistory = history.HasOlderHistory,
            HasNewerHistory = history.HasNewerHistory,
            Session = new AppServerControlSessionSummary
            {
                AgentName = history.Session.AgentName,
                Swarm = history.Session.Swarm,
                Usage = history.Session.Usage,
                PromptSuggestion = history.Session.PromptSuggestion,
                AvailableCommands = includeCommands ? history.Session.AvailableCommands : [],
                AvailableCommandsOmitted = !includeCommands,
                SupportsSessionList = history.Session.SupportsSessionList,
                SupportsNativeMidTurnSteer = history.Session.SupportsNativeMidTurnSteer,
                SupportsSessionResume = history.Session.SupportsSessionResume,
                State = history.Session.State,
                StateLabel = history.Session.StateLabel,
                Reason = history.Session.Reason,
                LastError = history.Session.LastError,
                LastEventAt = history.Session.LastEventAt,
                LastActivityAt = history.Session.LastActivityAt
            },
            Thread = history.Thread,
            CurrentTurn = history.CurrentTurn,
            QuickSettings = new AppServerControlQuickSettingsSummary
            {
                AcknowledgedFields = history.QuickSettings.AcknowledgedFields,
                Model = history.QuickSettings.Model,
                Effort = history.QuickSettings.Effort,
                PlanMode = history.QuickSettings.PlanMode,
                PermissionMode = history.QuickSettings.PermissionMode,
                FastMode = history.QuickSettings.FastMode,
                ModelOptions = [],
                EffortOptions = [],
                ConfigOptions = [],
                OptionsOmitted = true
            },
            Streams = new AppServerControlStreamsSummary { StreamsOmitted = true },
            History = history.History,
            Items = [],
            Requests = history.Requests,
            Notices = []
        };
    }

    private static async Task<AgentTurnWaitResponse> WaitForAgentTurnAsync(
        SessionAppServerControlRuntimeService runtime,
        string sessionId,
        string? expectedTurnId,
        int timeoutMs,
        AppServerControlTurnStartResponse? started,
        CancellationToken ct)
    {
        var clampedTimeoutMs = Math.Clamp(timeoutMs, 100, 120_000);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(clampedTimeoutMs);
        AppServerControlHistoryWindowResponse? latest = null;

        while (true)
        {
            latest = await runtime.GetHistoryWindowAsync(
                sessionId,
                startIndex: null,
                count: 20,
                updateCache: false,
                ct: ct).ConfigureAwait(false);

            if (latest is not null)
            {
                var openRequests = latest.Requests
                    .Where(static r => string.Equals(r.State, "pending", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.State, "open", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (openRequests.Count > 0)
                {
                    return BuildAgentTurnWaitResponse(sessionId, expectedTurnId, started, latest, completed: false, timedOut: false, "needsInput", openRequests);
                }

                var turnState = (latest.CurrentTurn.State ?? string.Empty).Trim().ToLowerInvariant();
                var isActiveTurnState = turnState is "running" or "starting" or "waiting" or "in_progress";
                var isTerminalTurnState = turnState is "completed" or "failed" or "cancelled" or "canceled" or "interrupted" or "error" or "stopped";
                var sessionState = (latest.Session.State ?? string.Empty).Trim().ToLowerInvariant();
                var isTerminalSessionError = sessionState is "error" or "failed" or "disconnected" or "closed";
                var hasExpectedTurn = !string.IsNullOrWhiteSpace(expectedTurnId);
                var turnMatches = !hasExpectedTurn
                    || string.Equals(latest.CurrentTurn.TurnId, expectedTurnId, StringComparison.Ordinal);

                var settled = hasExpectedTurn
                    ? (turnMatches && isTerminalTurnState) || isTerminalSessionError
                    : !isActiveTurnState && !string.Equals(sessionState, "running", StringComparison.Ordinal);
                if (settled)
                {
                    var status = string.IsNullOrWhiteSpace(turnState) ? (latest.Session.State ?? "completed") : turnState;
                    return BuildAgentTurnWaitResponse(sessionId, expectedTurnId, started, latest, completed: true, timedOut: false, status, []);
                }
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return BuildAgentTurnWaitResponse(sessionId, expectedTurnId, started, latest, completed: false, timedOut: true, "timedOut", []);
            }

            var delay = remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static AgentTurnWaitResponse BuildAgentTurnWaitResponse(
        string sessionId,
        string? expectedTurnId,
        AppServerControlTurnStartResponse? started,
        AppServerControlHistoryWindowResponse? latest,
        bool completed,
        bool timedOut,
        string status,
        List<AppServerControlRequestSummary> pendingRequests)
    {
        var effectiveTurnId = expectedTurnId ?? latest?.CurrentTurn.TurnId ?? started?.TurnId;
        string? assistantMessage = null;
        if (latest is not null)
        {
            for (var i = latest.History.Count - 1; i >= 0; i--)
            {
                var item = latest.History[i];
                if (!string.Equals(item.Kind, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(effectiveTurnId)
                    && !string.IsNullOrWhiteSpace(item.TurnId)
                    && !string.Equals(item.TurnId, effectiveTurnId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(item.Body))
                {
                    assistantMessage = item.Body;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(assistantMessage) &&
                !string.IsNullOrWhiteSpace(latest.Streams?.AssistantText))
            {
                assistantMessage = latest.Streams.AssistantText;
            }
        }

        return new AgentTurnWaitResponse
        {
            SessionId = latest?.SessionId ?? started?.SessionId ?? sessionId,
            Provider = latest?.Provider ?? started?.Provider ?? string.Empty,
            ThreadId = latest?.Thread.ThreadId ?? started?.ThreadId ?? string.Empty,
            TurnId = effectiveTurnId,
            Status = status,
            SessionState = latest?.Session.State ?? string.Empty,
            Completed = completed,
            TimedOut = timedOut,
            AssistantMessage = assistantMessage,
            LastError = latest?.Session.LastError,
            PendingRequests = pendingRequests,
            Usage = latest?.Session.Usage,
            QuickSettings = latest?.QuickSettings ?? started?.QuickSettings ?? new()
        };
    }

    internal sealed record SessionPromptExecutionPlan(
        byte[]? InterruptData,
        byte[] PromptData,
        byte[] SubmitData,
        int InterruptDelayMs,
        int SubmitDelayMs,
        int FollowupSubmitCount,
        int FollowupSubmitDelayMs);

    private static IResult CreateSessionLaunchProblem(
        SessionLaunchFailure? failure,
        string title = "Session launch failed")
    {
        var statusCode = failure?.Stage is "limits" or "idempotency"
            ? StatusCodes.Status409Conflict
            : StatusCodes.Status500InternalServerError;
        var problem = new ProblemDetails
        {
            Title = title,
            Status = statusCode,
            Detail = failure?.Message ?? "Failed to create session."
        };

        if (failure is not null)
        {
            problem.Extensions["errorStage"] = failure.Stage;
            if (!string.IsNullOrWhiteSpace(failure.Detail))
            {
                problem.Extensions["errorDetails"] = failure.Detail;
            }
            if (!string.IsNullOrWhiteSpace(failure.ExceptionType))
            {
                problem.Extensions["exceptionType"] = failure.ExceptionType;
            }
            if (failure.NativeErrorCode is not null)
            {
                problem.Extensions["nativeErrorCode"] = failure.NativeErrorCode.Value;
            }
        }

        return Results.Problem(problem);
    }

    private static bool IsValidLaunchRequestId(string? value)
    {
        if (value is null)
        {
            return true;
        }

        return value.Length is > 0 and <= 128 &&
               value.All(static character =>
                   character is >= 'a' and <= 'z' or
                       >= 'A' and <= 'Z' or
                       >= '0' and <= '9' or
                       '.' or '_' or '-');
    }

    private static string? NormalizeWindowsLeadingSlashPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return rawPath;
        var trimmed = rawPath.Trim();
        if (OperatingSystem.IsWindows() &&
            trimmed.Length >= 3 &&
            trimmed[0] == '/' &&
            char.IsAsciiLetter(trimmed[1]) &&
            trimmed[2] == ':' &&
            (trimmed.Length == 3 || trimmed[3] is '/' or '\\'))
        {
            return trimmed[1..].Replace('/', '\\');
        }

        return trimmed;
    }

    private static string BuildSessionLaunchFingerprint(
        int cols,
        int rows,
        string? shell,
        string? workingDirectory,
        string? workspacePath,
        string? surface,
        string? launchCommand,
        string? name = null,
        string? topic = null)
    {
        return string.Join(
            '\u001f',
            cols.ToString(CultureInfo.InvariantCulture),
            rows.ToString(CultureInfo.InvariantCulture),
            shell ?? string.Empty,
            workingDirectory ?? string.Empty,
            workspacePath ?? string.Empty,
            surface ?? string.Empty,
            launchCommand ?? string.Empty,
            name ?? string.Empty,
            topic ?? string.Empty);
    }
}
