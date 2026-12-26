using System.Diagnostics;
using System.Globalization;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Process;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Tmux;
using Ai.Tlbx.Ade.Server.Services.Tmux.Commands;
using Ai.Tlbx.Ade.Server.Settings;
using Ai.Tlbx.Ade.Server.Startup;

using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Services.Certificates;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.WebPreview;
using Ai.Tlbx.Ade.Server.Services.Share;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Services.Power;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Audit;
namespace Ai.Tlbx.Ade.Server;

public class Program
{
    private enum DiagLogLevel { Info, Warning, Error }

    private static void WriteEventLog(string message, DiagLogLevel level = DiagLogLevel.Info)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            const string source = "MidTerm";
            const string logName = "Application";

            var eventLogType = level switch
            {
                DiagLogLevel.Warning => EventLogEntryType.Warning,
                DiagLogLevel.Error => EventLogEntryType.Error,
                _ => EventLogEntryType.Information
            };

            try
            {
                if (!EventLog.SourceExists(source))
                {
                    EventLog.CreateEventSource(source, logName);
                }

                EventLog.WriteEntry(source, message, eventLogType);
            }
            catch
            {
                try
                {
                    var isService = LogPaths.DetectWindowsServiceMode();
                    var logDir = LogPaths.GetLogDirectory(isService);
                    Directory.CreateDirectory(logDir);
                    var logPath = Path.Combine(logDir, "startup-debug.log");
                    File.AppendAllText(
                        logPath,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}"));
                }
                catch
                {
                }
            }
        }
#endif
    }

    private static void WriteEventLogWrapper(string message, bool isError)
    {
        WriteEventLog(message, isError ? DiagLogLevel.Error : DiagLogLevel.Info);
    }

    public static async Task Main(string[] args)
    {
        if (args is ["--computer-terminal-client", var token])
        {
            Environment.ExitCode = await Services.ComputerUse.ComputerTerminalClient.RunAsync(token).ConfigureAwait(false);
            return;
        }

        if (args is ["--computer-ocr-worker"])
        {
            Environment.ExitCode = Services.ComputerUse.ComputerOcrWorker.Run();
            return;
        }

        var isPreflightStartup = args.Any(static a => string.Equals(a, "--preflight-startup", StringComparison.OrdinalIgnoreCase));
        var isCliSubcommand = args.Length > 0 && args[0] is "mcp" or "mcp-process-worker" or "connect-worker" or "computer-use-worker";
        var skipEventLog = isPreflightStartup || isCliSubcommand;
        try
        {
            if (!skipEventLog)
            {
                WriteEventLog("Main: Starting");
            }
            await MainCore(args, isPreflightStartup, skipEventLog);
        }
        catch (Exception ex)
        {
            if (isPreflightStartup)
            {
                Console.Error.WriteLine($"PREFLIGHT_FAILED: {ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine(ex.StackTrace);
                Environment.Exit(1);
                return;
            }
            if (!isCliSubcommand)
            {
                WriteEventLog($"Main: FATAL ERROR - {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}", DiagLogLevel.Error);
            }
            throw;
        }
    }

    private static async Task MainCore(string[] args, bool isPreflightStartup = false, bool skipEventLog = false)
    {
        if (!skipEventLog)
        {
            WriteEventLog("MainCore: Checking special commands");
        }

        var runtimeOptions = ArgumentParser.ParseOptions(args);
        runtimeOptions.ApplyProcessEnvironment();

        if (!isPreflightStartup && CliCommands.HandleSpecialCommands(args))
        {
            return;
        }

        EffectivePolicyService policyService;
        try
        {
            policyService = new EffectivePolicyService(EnterprisePolicyLoader.LoadFromOs());
        }
        catch (EnterprisePolicyLoadException ex)
        {
            var errMsg = $"FATAL: Enterprise policy failed validation ({ex.PolicySource}): {ex.Message}. Refusing to start (fail-closed).";
            Console.Error.WriteLine(errMsg);
            if (!skipEventLog)
            {
                WriteEventLog(errMsg, DiagLogLevel.Error);
            }
            Environment.Exit(EnterprisePolicy.FailClosedExitCode);
            return;
        }

        if (policyService.IsCorporateManaged)
        {
            var enforcedBind = !string.IsNullOrWhiteSpace(policyService.Policy.Network.ForcedBindAddress)
                ? policyService.Policy.Network.ForcedBindAddress.Trim()
                : runtimeOptions.BindAddress;
            var enforcedPort = policyService.Policy.Network.ForcedPort ?? runtimeOptions.Port;
            runtimeOptions = runtimeOptions with { BindAddress = enforcedBind, Port = enforcedPort };
            runtimeOptions.ApplyProcessEnvironment();
        }

        if (!isPreflightStartup)
        {
            WriteEventLog("MainCore: Acquiring instance guard");
        }

        var (port, bindAddress) = (runtimeOptions.Port, runtimeOptions.BindAddress);
        var preflightSettings = new SettingsService();
        var instanceIdentity = MidTermInstanceIdentity.Load(preflightSettings.SettingsDirectory, port);
        string? settingsGuardInfo = null;
        using var settingsGuard = isPreflightStartup
            ? null
            : SingleInstanceGuard.TryAcquire(instanceIdentity.SettingsGuardName, out settingsGuardInfo);
        if (!isPreflightStartup && settingsGuard is null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Error: {settingsGuardInfo}");
            Console.ResetColor();
            Console.WriteLine($"Another tlbx instance is already using settings directory '{preflightSettings.SettingsDirectory}'.");
            Console.WriteLine("Stop the other instance first, or launch this one with --settings-dir for isolated state.");
            Environment.Exit(1);
            return;
        }

        string? portGuardInfo = null;
        using var portGuard = isPreflightStartup
            ? null
            : SingleInstanceGuard.TryAcquire(instanceIdentity.PortGuardName, out portGuardInfo);
        if (!isPreflightStartup && portGuard is null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Error: {portGuardInfo}");
            Console.ResetColor();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Another tlbx instance is already running for port {port}."));
            Console.WriteLine("Use a different port or stop the existing instance first.");
            Environment.Exit(1);
            return;
        }

        if (!isPreflightStartup)
        {
            WriteEventLog("MainCore: Parsing args and creating builder");
        }
        Action<string, bool> startupLogger = isPreflightStartup ? static (_, _) => { } : WriteEventLogWrapper;
        var builder = ServerSetup.CreateBuilder(args, startupLogger, policyService);

        if (!isPreflightStartup)
        {
            WriteEventLog("MainCore: Building app");
        }

        var app = builder.Build();
        var version = CliCommands.GetVersion();

        if (!isPreflightStartup)
        {
            WriteEventLog("MainCore: Resolving services");
        }

        var settingsService = app.Services.GetRequiredService<SettingsService>();
        var resolvedInstanceIdentity = app.Services.GetRequiredService<MidTermInstanceIdentity>();
        var updateService = app.Services.GetRequiredService<UpdateService>();
        var authService = app.Services.GetRequiredService<AuthService>();
        var shareGrantService = app.Services.GetRequiredService<ShareGrantService>();
        var tempCleanupService = app.Services.GetRequiredService<TempCleanupService>();
        var certInfoService = app.Services.GetRequiredService<CertificateInfoService>();
        var apiKeyService = app.Services.GetRequiredService<ApiKeyService>();
        var auditLogService = app.Services.GetRequiredService<AuditLogService>();

        auditLogService.Record(
            category: "system",
            action: "server.startup",
            outcome: "allow",
            actor: "system",
            detail: string.Create(
                CultureInfo.InvariantCulture,
                $"version={version} bind={bindAddress}:{port} profile={policyService.Policy.ProfileName ?? "custom"} source={policyService.LoadResult.Source}"));

        if (!isPreflightStartup)
        {
            WriteEventLog($"MainCore: Certificate loaded = {ServerSetup.LoadedCertificate is not null}, IsFallback = {ServerSetup.IsFallbackCertificate}");
        }

        if (ServerSetup.LoadedCertificate is not null)
        {
            certInfoService.SetCertificate(ServerSetup.LoadedCertificate, ServerSetup.IsFallbackCertificate);

            // Source instances must not replace the installed service's trust,
            // including isolated development runs under the service identity.
            if (!isPreflightStartup && !ServerSetup.IsFallbackCertificate && !ServerSetup.IsSourceDevLaunchMode())
            {
                CertificateCleanupService.EnsureCertificateTrust(ServerSetup.LoadedCertificate, WriteEventLogWrapper);
            }
        }

        if (!isPreflightStartup)
        {
            tempCleanupService.CleanupOrphanedFiles();
        }

        var settings = settingsService.Load();
        var logDirectory = LogPaths.GetLogDirectory(settingsService.IsRunningAsService);
        if (!isPreflightStartup)
        {
            Log.Initialize("mt", logDirectory, LogSeverity.Error);
            Log.SetupCrashHandlers();
            if (OperatingSystem.IsWindows() && settingsService.IsRunningAsService && !ServerSetup.IsSourceDevLaunchMode())
            {
                app.Lifetime.ApplicationStarted.Register(() =>
                    WindowsServiceRecovery.EnsureForCurrentProcess(runtimeOptions.ServiceIdentity.WindowsServiceName));
            }
            ConfigureRuntimePriority(settings, resolvedInstanceIdentity);
            _ = MidTermProcessPriority.TryApplyToCurrentProcess(
                "mt",
                message => Log.Info(() => message),
                message => Log.Warn(() => message));
            Log.Info(() => string.Create(CultureInfo.InvariantCulture, $"tlbx server starting (instance={resolvedInstanceIdentity.GetShortInstanceId()}, port={port})"));
        }

        // Validate security state and log any warnings (informational only - does not block)
        var securityStatusService = app.Services.GetRequiredService<SecurityStatusService>();
        var securityStatus = securityStatusService.GetStatus();
        foreach (var warning in securityStatus.Warnings)
        {
            Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"SECURITY: {warning}"));
            WriteEventLog(string.Create(CultureInfo.InvariantCulture, $"Security Warning: {warning}"), DiagLogLevel.Warning);
        }

        WelcomeScreen.LogStartupStatus(settingsService, settings, port, bindAddress,
            ServerSetup.LoadedCertificate, ServerSetup.IsFallbackCertificate);

        var browserPreviewOriginService = app.Services.GetRequiredService<BrowserPreviewOriginService>();
        var browserPreviewRegistry = app.Services.GetRequiredService<BrowserPreviewRegistry>();
        var browserPreviewOwnerService = app.Services.GetRequiredService<BrowserPreviewOwnerService>();
        var webPreviewService = app.Services.GetRequiredService<WebPreviewService>();
        ServerSetup.ConfigureMiddleware(
            app,
            settingsService,
            authService,
            shareGrantService,
            browserPreviewOriginService,
            browserPreviewRegistry);

        TlbxDirectory.Initialize(port, authService, bindAddress,
            ServerSetup.LoadedCertificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256));
        Services.Mcp.TlbxMcpRuntimeConfiguration.Configure(app.Services, port, authService, ServerSetup.LoadedCertificate);

        var sessionManager = app.Services.GetRequiredService<TtyHostSessionManager>();
        var cliContext = app.Services.GetRequiredService<SessionCliContextService>();
        Services.Mcp.TlbxMcpEndpoints.Map(app);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path != "/api/sessions/process-context" &&
                context.Request.Headers.TryGetValue(SessionCliContextService.LeaseHeader, out var lease) &&
                cliContext.ValidateLease(lease.ToString()) is { } error)
            {
                context.Response.StatusCode = 409;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(error, context.RequestAborted);
                return;
            }
            await next(context);
        });
        Services.Connect.ConnectV3PeerProxyMiddleware.UseConnectV3PeerProxy(app);
        var layoutStateService = app.Services.GetRequiredService<SessionLayoutStateService>();
        var muxManager = app.Services.GetRequiredService<TtyHostMuxConnectionManager>();
        var sessionTelemetry = app.Services.GetRequiredService<SessionTelemetryService>();
        var managerBarQueueService = app.Services.GetRequiredService<ManagerBarQueueService>();
        var sessionDraftSyncService = app.Services.GetRequiredService<SessionDraftSyncService>();
        var agentFeed = app.Services.GetRequiredService<SessionAgentFeedService>();
        var sessionSupervisor = app.Services.GetRequiredService<SessionSupervisorService>();
        var aiCliProfileService = app.Services.GetRequiredService<AiCliProfileService>();
        var agentControllerInstallations = app.Services.GetRequiredService<AgentControllerInstallationService>();
        var workerSessionRegistry = app.Services.GetRequiredService<WorkerSessionRegistryService>();
        var historyService = app.Services.GetRequiredService<HistoryService>();
        var inputHistoryService = app.Services.GetRequiredService<InputHistoryService>();
        var controlPlaneService = app.Services.GetRequiredService<ControlPlaneService>();
        var actionGraphService = app.Services.GetRequiredService<ActionGraphService>();
        var sessionPathAllowlistService = app.Services.GetRequiredService<SessionPathAllowlistService>();
        var gitWatcher = app.Services.GetRequiredService<GitWatcherService>();
        gitWatcher.ConfigureSessionValidator(sessionId => sessionManager.GetSession(sessionId) is not null);
        var sessionCloseCleanup = app.Services.GetRequiredService<SessionCloseCleanupService>();
        var sessionUpdateStateService = app.Services.GetRequiredService<SessionUpdateStateService>();
        GitCommandRunner.Configure(settings.RunAsUser, settingsService.IsRunningAsService);
        var commandService = app.Services.GetRequiredService<CommandService>();
        var sleepInhibitorService = app.Services.GetRequiredService<SystemSleepInhibitorService>();
        sleepInhibitorService.UpdateEnabled(settings.KeepSystemAwakeWithActiveSessions);
        var sleepInhibitorStateListenerId = sessionManager.AddStateListener(() =>
            sleepInhibitorService.UpdateSessionCount(sessionManager.GetAllSessions().Count));

        // Tmux compatibility layer (conditional on setting)
        TmuxCommandDispatcher? tmuxDispatcher = null;
        TmuxLayoutBridge? tmuxLayoutBridge = null;

        if (settings.TmuxCompatibility)
        {
            TmuxLog.Initialize(logDirectory);
            TmuxScriptWriter.WriteScript(port);
            sessionManager.ConfigureTmux(port, authService.CreateSessionToken, TmuxScriptWriter.ScriptDirectory);
            var tmuxPaneMapper = new TmuxPaneMapper(sessionManager);
            sessionManager.OnSessionCreated += (sid, idx) => tmuxPaneMapper.RegisterSession(sid, idx);
            sessionManager.OnSessionClosed += sid => tmuxPaneMapper.UnregisterSession(sid);
            var tmuxTargetResolver = new TmuxTargetResolver(tmuxPaneMapper);
            var tmuxFormatter = new TmuxFormatter(tmuxPaneMapper, sessionManager);
            tmuxLayoutBridge = new TmuxLayoutBridge();
            layoutStateService.OnChanged += () =>
            {
                var snapshot = layoutStateService.GetSnapshot(sessionManager.GetAllSessions().Select(s => s.Id));
                tmuxLayoutBridge.UpdateLayout(snapshot.Root);
            };
            var tmuxSessionCommands = new SessionCommands(sessionManager, tmuxPaneMapper, tmuxFormatter);
            var tmuxIoCommands = new IoCommands(sessionManager, tmuxTargetResolver, tmuxFormatter);
            var tmuxPaneCommands = new PaneCommands(sessionManager, tmuxPaneMapper, tmuxTargetResolver, tmuxLayoutBridge, app.Services.GetRequiredService<TerminalSizeControlService>());
            var tmuxWindowCommands = new WindowCommands(sessionManager, tmuxTargetResolver, tmuxLayoutBridge, tmuxPaneCommands);
            var tmuxConfigCommands = new ConfigCommands();
            var tmuxMiscCommands = new MiscCommands(tmuxPaneCommands);
            tmuxDispatcher = new TmuxCommandDispatcher(
                tmuxSessionCommands, tmuxIoCommands, tmuxPaneCommands,
                tmuxWindowCommands, tmuxConfigCommands, tmuxMiscCommands);
            app.Services.GetRequiredService<Services.Mcp.TlbxMcpTmuxRuntime>()
                .Configure(tmuxDispatcher, tmuxPaneMapper, tmuxTargetResolver);
        }

        // Browser control (agent-driven web preview interaction)
        BrowserLog.Initialize(logDirectory);
        var browserCommandService = app.Services.GetRequiredService<BrowserCommandService>();
        var browserUiBridge = app.Services.GetRequiredService<BrowserUiBridge>();
        BrowserScriptWriter.WriteScript(port);

        static void SyncTlbxDirectoryForCwd(string? cwd)
        {
            TlbxDirectory.TryEnsureForCwd(cwd);
        }

        sessionManager.OnSessionCreated += (sessionId, _) =>
        {
            browserPreviewOwnerService.RestoreSession(sessionId);
            webPreviewService.RestoreSession(sessionId);
            var cwd = sessionManager.GetSession(sessionId)?.CurrentDirectory;
            SyncTlbxDirectoryForCwd(cwd);
        };

        sessionManager.OnForegroundChanged += (sessionId, payload) =>
        {
            agentFeed.NoteForeground(sessionId, payload);
            SyncTlbxDirectoryForCwd(payload.Cwd);
            var session = sessionManager.GetSession(sessionId);
            if (session is not null && !string.IsNullOrEmpty(payload.Name) && !string.IsNullOrEmpty(payload.Cwd))
            {
                historyService.RecordEntry(
                    session.ShellType,
                    payload.Name,
                    payload.CommandLine,
                    payload.Cwd,
                    launchOrigin: sessionManager.GetLaunchOrigin(session.Id));
            }
        };

        sessionManager.OnForegroundChanged += (sessionId, payload) =>
        {
            if (!string.IsNullOrEmpty(payload.Cwd))
            {
                _ = gitWatcher.RegisterSessionAsync(sessionId, payload.Cwd);
            }
        };

        sessionManager.OnCwdChanged += (sessionId, cwd) =>
        {
            SyncTlbxDirectoryForCwd(cwd);
            _ = gitWatcher.RegisterSessionAsync(sessionId, cwd);
        };

        sessionManager.OnOutput += (sessionId, _, cols, rows, data) =>
        {
            sessionTelemetry.RecordOutput(sessionId, data.Span, cols, rows);
        };

        sessionManager.OnSessionClosed += sessionId =>
        {
            controlPlaneService.ReleaseSession(sessionId);
            sessionCloseCleanup.ClearSessionState(sessionId);
            shareGrantService.RevokeBySession(sessionId);
            sessionTelemetry.ClearSession(sessionId);
            managerBarQueueService.RemoveSession(sessionId);
            sessionDraftSyncService.RemoveSession(sessionId);
            workerSessionRegistry.Forget(sessionId);
            agentFeed.Forget(sessionId);
            webPreviewService.ClearSession(sessionId);
            browserPreviewRegistry.ClearSession(sessionId);
            browserPreviewOwnerService.ClearSession(sessionId);
        };

        settingsService.AddSettingsListener(newSettings =>
        {
            ConfigureRuntimePriority(newSettings, resolvedInstanceIdentity);
            _ = MidTermProcessPriority.TryApplyToCurrentProcess(
                "mt",
                message => Log.Info(() => message),
                message => Log.Warn(() => message));
            foreach (var session in sessionManager.GetAllSessions())
            {
                _ = MidTermProcessPriority.TryApplyToProcessId(session.HostPid, "mthost",
                    message => Log.Info(() => message), message => Log.Warn(() => message));
            }

            var (isValid, _) = UserValidationService.ValidateRunAsUser(newSettings.RunAsUser);
            if (isValid)
            {
                sessionManager.UpdateRunAsUser(newSettings.RunAsUser, newSettings.RunAsUserSid);
                GitCommandRunner.Configure(newSettings.RunAsUser, settingsService.IsRunningAsService);
            }
            else
            {
                Log.Warn(() => $"Settings: Ignoring invalid RunAsUser from file: {newSettings.RunAsUser}");
            }

            sleepInhibitorService.UpdateEnabled(newSettings.KeepSystemAwakeWithActiveSessions);
        });

#pragma warning disable IDISP013 // Update capture intentionally runs during the app lifetime before restart.
        var sessionGitMetadata = app.Services.GetRequiredService<SessionGitMetadataService>();
        var updateAgentHosts = app.Services.GetRequiredService<SessionAppServerControlHostRuntimeService>();
        updateService.AfterFailedUpdateAsync = sessionUpdateStateService.CancelAutomationUpdateAsync;
        updateService.BeforeApplyUpdateAsync = async (updateType, ct) =>
        {
            await sessionGitMetadata.ReconcileAllAsync(requireHosts: true, ct);
            await sessionUpdateStateService.CaptureAsync(
                    sessionManager,
                    gitWatcher,
                    updateType == UpdateType.Full,
                    settingsService.Load().TryResumeNonAiAgentProcesses,
                    resolveProviderResumeState: updateAgentHosts.GetProviderResumeStateForUpdate,
                    ct: ct);
        };
#pragma warning restore IDISP013

        var shutdownService = app.Services.GetRequiredService<ShutdownService>();
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var cleanupStarted = 0;

        _ = EndpointSetup.DetectGitAsync();
        EndpointSetup.DetectCodeSigning();

        Services.Secrets.VaultEndpoints.Map(app, settingsService, authService);
        Services.Secrets.SecretPromptEndpoints.Map(app);
        AuthEndpoints.MapAuthEndpoints(app, settingsService, authService);
        Services.Connect.ConnectEndpoints.MapConnectEndpoints(app);
        Services.Cloud.CloudDeviceEndpoints.MapCloudDeviceEndpoints(app);
        Services.Voice.VoiceEndpoints.MapVoiceEndpoints(app, settingsService);
        SecurityEndpoints.MapSecurityEndpoints(app, securityStatusService, apiKeyService);
        PolicyEndpoints.MapPolicyEndpoints(app);
        EndpointSetup.MapBootstrapEndpoints(app, sessionManager, updateService, settingsService, version);
        EndpointSetup.MapSystemEndpoints(app, sessionManager, updateService, settingsService, version);
        AgentControllerInstallationEndpoints.MapAgentControllerInstallationEndpoints(app, agentControllerInstallations);
        var systemHealthService = app.Services.GetRequiredService<SystemHealthService>();
        systemHealthService.ConfigureRuntime(port, version);
        SystemHealthEndpoints.MapSystemHealthEndpoints(app, systemHealthService);
        SessionDraftEndpoints.MapSessionDraftEndpoints(app, sessionDraftSyncService, sessionManager);
        ShareEndpoints.MapShareEndpoints(app, shareGrantService, sessionManager, settingsService);
        var clipboardService = app.Services.GetRequiredService<ClipboardService>();
        var appServerControlRuntime = app.Services.GetRequiredService<SessionAppServerControlRuntimeService>();
        var codexHandoff = app.Services.GetRequiredService<SessionCodexHandoffService>();
        var providerResumeCatalog = app.Services.GetRequiredService<ProviderResumeCatalogService>();
        var agentVibe = app.Services.GetRequiredService<SessionAgentVibeService>();
        var terminalSizeControlService = app.Services.GetRequiredService<TerminalSizeControlService>();
        SessionApiEndpoints.MapSessionEndpoints(
            app,
            sessionManager,
            layoutStateService,
            managerBarQueueService,
            clipboardService,
            updateService,
            webPreviewService,
            sessionTelemetry,
            agentFeed,
            sessionSupervisor,
            appServerControlRuntime,
            codexHandoff,
            providerResumeCatalog,
            agentVibe,
            aiCliProfileService,
            workerSessionRegistry,
            muxManager,
            inputHistoryService,
            terminalSizeControlService);
        SessionLayoutEndpoints.MapSessionLayoutEndpoints(app, sessionManager, layoutStateService);
        SessionWorkspaceEndpoints.MapSessionWorkspaceEndpoints(app, sessionManager, gitWatcher, settingsService);
        if (tmuxDispatcher is not null && tmuxLayoutBridge is not null)
        {
            TmuxEndpoints.MapTmuxEndpoints(
                app,
                tmuxDispatcher,
                tmuxLayoutBridge,
                sessionManager,
                layoutStateService);
        }
        TmuxEndpoints.MapSessionInputEndpoint(app, sessionManager);
        HistoryEndpoints.MapHistoryEndpoints(app, historyService, sessionManager);
        InputHistoryEndpoints.MapInputHistoryEndpoints(
            app,
            inputHistoryService,
            sessionManager,
            sessionTelemetry,
            managerBarQueueService);
        ControlPlaneEndpoints.MapControlPlaneEndpoints(
            app,
            controlPlaneService,
            sessionManager,
            appServerControlRuntime,
            managerBarQueueService,
            inputHistoryService);
        ActionGraphEndpoints.MapActionGraphEndpoints(app, actionGraphService);
        Services.Mods.ModEndpoints.MapModEndpoints(app, app.Services.GetRequiredService<Services.Mods.ModStorageService>());
        FileEndpoints.MapFileEndpoints(app, sessionManager, sessionPathAllowlistService, settingsService, gitWatcher);
        GitEndpoints.MapGitEndpoints(app, gitWatcher, sessionManager, sessionGitMetadata);
        CommandEndpoints.MapCommandEndpoints(app, commandService, sessionManager);
        WebPreviewEndpoints.MapWebPreviewEndpoints(
            app,
            webPreviewService,
            sessionManager,
            browserCommandService,
            browserPreviewRegistry,
            browserPreviewOwnerService,
            browserUiBridge);
        BrowserEndpoints.MapBrowserEndpoints(
            app,
            browserCommandService,
            browserPreviewRegistry,
            browserPreviewOwnerService,
            browserPreviewOriginService,
            sessionManager,
            webPreviewService,
            browserUiBridge);
        Ai.Tlbx.Ade.Server.Services.Android.AndroidDeviceEndpoints.Map(app);
        Ai.Tlbx.Ade.Server.Services.ComputerUse.ComputerUseEndpoints.Map(app);
Ai.Tlbx.Ade.Server.Services.Elevated.ElevatedExecutionEndpoints.Map(app);
        var mainBrowserService = app.Services.GetRequiredService<MainBrowserService>();
        EndpointSetup.MapWebSocketMiddleware(
            app,
            sessionManager,
            muxManager,
            sessionSupervisor,
            appServerControlRuntime,
            updateService,
            settingsService,
            authService,
            shareGrantService,
            shutdownService,
            mainBrowserService,
            terminalSizeControlService,
            layoutStateService,
            managerBarQueueService,
            gitWatcher,
            browserCommandService,
            browserPreviewRegistry,
            webPreviewService,
            tmuxLayoutBridge,
            browserUiBridge);

        if (isPreflightStartup)
        {
            Console.WriteLine($"PREFLIGHT_OK:{version}");
            await app.DisposeAsync().ConfigureAwait(false);
            return;
        }

        Task controllerRecoveryTask = Task.CompletedTask;
        async Task RecoverAgentControllersAsync()
        {
            try
            {
                // MCP binding validation calls this server's HTTP endpoint. Do
                // not wait for it before Kestrel has begun accepting requests.
                try
                {
                    await appServerControlRuntime.DiscoverExistingSessionsAsync(
                        sessionManager, managerBarQueueService.IsRestoringAutomation, shutdownService.Token);
                }
                finally
                {
                    managerBarQueueService.CompleteControllerRecovery();
                }
                controlPlaneService.ReleaseMissingSessions(sessionId => sessionManager.GetSession(sessionId) is not null);
                await sessionGitMetadata.ReconcileAllAsync(ct: shutdownService.Token);
            }
            catch (OperationCanceledException) when (shutdownService.Token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log.Error(() => $"Agent Controller startup recovery failed: {ex.GetType().Name}");
            }
        }

        lifetime.ApplicationStarted.Register(() =>
        {
            Log.Info(() => string.Create(CultureInfo.InvariantCulture, $"HTTP listener ready on https://{bindAddress}:{port}; recovering Agent Controller runtimes."));
            controllerRecoveryTask = RecoverAgentControllersAsync();
        });

        lifetime.ApplicationStopping.Register(() =>
        {
            Log.Info(() => "Shutdown requested, signaling components...");
            shutdownService.SignalShutdown();
        });

        shutdownService.Token.Register(() =>
        {
            DelayedActionScheduler.Schedule(TimeSpan.FromSeconds(10), () =>
            {
                if (shutdownService.IsShuttingDown)
                {
                    Log.Error(() => "Shutdown timeout exceeded (10s), forcing exit");
                    Environment.Exit(1);
                }
            });
        });

        WelcomeScreen.PrintWelcomeBanner(port, bindAddress, settingsService, version);

        await sessionManager.DiscoverExistingSessionsAsync(shutdownService.Token);
        var appServerControlSessionIds = sessionManager.GetSessionList(includeHidden: true).Sessions
            .Where(static session => session.AppServerControlOnly)
            .Select(static session => session.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var session in sessionManager.GetAllSessions())
        {
            if (session.HostPid > 0)
            {
                _ = MidTermProcessPriority.TryApplyToProcessId(
                    session.HostPid,
                    "mthost",
                    message => Log.Info(() => message),
                    message => Log.Warn(() => message));
            }

            var persistedRepos = appServerControlSessionIds.Contains(session.Id)
                ? []
                : sessionManager.GetPersistedSessionExtraGitRepos(session.Id);
            if (persistedRepos.Length > 0)
            {
                await gitWatcher.RestoreSessionExtraReposAsync(session.Id, persistedRepos);
            }
        }
        await sessionUpdateStateService.RestoreAsync(sessionManager, gitWatcher, layoutStateService, shutdownService.Token);
        app.Services.GetRequiredService<SessionControlStateService>()
            .PrunePreviewsToValidSessions(sessionManager.GetAllSessions().Select(session => session.Id));
        managerBarQueueService.PruneToValidSessions(sessionManager.GetAllSessions().Select(s => s.Id));
        managerBarQueueService.Start();
        var layoutSnapshot = layoutStateService.PruneToValidSessions(sessionManager.GetAllSessions().Select(s => s.Id));
        tmuxLayoutBridge?.UpdateLayout(layoutSnapshot.Root);
        sleepInhibitorService.UpdateSessionCount(sessionManager.GetAllSessions().Count);

        async Task CleanupAsync()
        {
            if (Interlocked.Exchange(ref cleanupStarted, 1) != 0)
            {
                return;
            }

            Log.Info(() => "Disposing managers...");

            try
            {
                sessionManager.RemoveStateListener(sleepInhibitorStateListenerId);
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await controllerRecoveryTask.WaitAsync(cleanupCts.Token);
                await muxManager.DisposeAsync().AsTask().WaitAsync(cleanupCts.Token);
                await sessionManager.DisposeAsync().AsTask().WaitAsync(cleanupCts.Token);
            }
            catch (OperationCanceledException)
            {
                Log.Warn(() => "Cleanup timed out after 8 seconds");
            }
            catch (Exception ex)
            {
                Log.Warn(() => $"Cleanup error: {ex.Message}");
            }
            finally
            {
                sleepInhibitorService.Dispose();
                gitWatcher.Dispose();
                TmuxLog.Shutdown();
                TmuxScriptWriter.Cleanup();
                BrowserLog.Shutdown();
                BrowserScriptWriter.Cleanup();
                tempCleanupService.CleanupAllMidTermFiles();
                auditLogService.Record("system", "server.shutdown", "allow", "system");
                await auditLogService.DisposeAsync().ConfigureAwait(false);
                Log.Shutdown();
                shutdownService.Dispose();
            }
        }

        WriteEventLog(string.Create(CultureInfo.InvariantCulture, $"MainCore: Starting server on https://{bindAddress}:{port}"));

        try
        {
            app.Urls.Add(string.Create(CultureInfo.InvariantCulture, $"https://{bindAddress}:{port}"));
            WelcomeScreen.RunWithPortErrorHandling(app, port, bindAddress, WriteEventLogWrapper);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static void ConfigureRuntimePriority(MidTermSettings settings, MidTermInstanceIdentity identity)
    {
        MidTermProcessPriority.Configure(
            settings.RuntimePriorityClass,
            $"{identity.InstanceId}:{identity.OwnerToken}");
    }
}
