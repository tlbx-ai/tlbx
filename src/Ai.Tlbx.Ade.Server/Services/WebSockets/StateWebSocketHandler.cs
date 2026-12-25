using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.Share;
using Ai.Tlbx.Ade.Server.Services.Tmux;
using Ai.Tlbx.Ade.Server.Settings;

using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

public sealed class StateWebSocketHandler
{
    private readonly TtyHostSessionManager _sessionManager;
    private readonly SessionTelemetryService _telemetry;
    private readonly SessionCloseCleanupService _sessionCloseCleanup;
    private readonly SessionSupervisorService _sessionSupervisor;
    private readonly SessionAppServerControlRuntimeService _appServerControlRuntime;
    private readonly UpdateService _updateService;
    private readonly SettingsService _settingsService;
    private readonly AuthService _authService;
    private readonly ShareGrantService _shareGrantService;
    private readonly ShutdownService _shutdownService;
    private readonly MainBrowserService _mainBrowserService;
    private readonly TerminalSizeControlService _terminalSizeControlService;
    private readonly SessionLayoutStateService _sessionLayoutStateService;
    private readonly ManagerBarQueueService _managerBarQueueService;
    private readonly SessionDraftSyncService _sessionDraftSyncService;
    private readonly Services.ComputerUse.ComputerUseService? _computerUseService;
    private readonly Services.Elevated.ElevatedExecutionService? _elevatedExecutionService;
    private readonly Services.Secrets.SecretPromptService? _secretPromptService;
    private readonly Services.Connect.ConnectV3Service? _connectV3Service;
    private readonly Services.Connect.ConnectV3PeerSessionService? _peerSessionService;
    private readonly TerminalNotificationDeliveryService _terminalNotificationDeliveryService;
    private readonly TmuxLayoutBridge? _tmuxLayoutBridge;
    private readonly BrowserUiBridge? _browserUiBridge;

    public StateWebSocketHandler(
        TtyHostSessionManager sessionManager,
        SessionTelemetryService telemetry,
        SessionCloseCleanupService sessionCloseCleanup,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        UpdateService updateService,
        SettingsService settingsService,
        AuthService authService,
        ShareGrantService shareGrantService,
        ShutdownService shutdownService,
        MainBrowserService mainBrowserService,
        TerminalSizeControlService terminalSizeControlService,
        SessionLayoutStateService sessionLayoutStateService,
        ManagerBarQueueService managerBarQueueService,
        SessionDraftSyncService sessionDraftSyncService,
        TerminalNotificationDeliveryService terminalNotificationDeliveryService,
        TmuxLayoutBridge? tmuxLayoutBridge = null,
        BrowserUiBridge? browserUiBridge = null,
        Services.ComputerUse.ComputerUseService? computerUseService = null,
        Services.Connect.ConnectV3Service? connectV3Service = null,
        Services.Connect.ConnectV3PeerSessionService? peerSessionService = null,
        Services.Elevated.ElevatedExecutionService? elevatedExecutionService = null,
        Services.Secrets.SecretPromptService? secretPromptService = null)
    {
        _sessionManager = sessionManager;
        _telemetry = telemetry;
        _sessionCloseCleanup = sessionCloseCleanup;
        _sessionSupervisor = sessionSupervisor;
        _appServerControlRuntime = appServerControlRuntime;
        _updateService = updateService;
        _settingsService = settingsService;
        _authService = authService;
        _shareGrantService = shareGrantService;
        _shutdownService = shutdownService;
        _mainBrowserService = mainBrowserService;
        _terminalSizeControlService = terminalSizeControlService;
        _sessionLayoutStateService = sessionLayoutStateService;
        _managerBarQueueService = managerBarQueueService;
        _sessionDraftSyncService = sessionDraftSyncService;
        _computerUseService = computerUseService;
        _elevatedExecutionService = elevatedExecutionService;
        _secretPromptService = secretPromptService;
        _connectV3Service = connectV3Service;
        _peerSessionService = peerSessionService;
        _terminalNotificationDeliveryService = terminalNotificationDeliveryService;
        _tmuxLayoutBridge = tmuxLayoutBridge;
        _browserUiBridge = browserUiBridge;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var shareAccess = RequestAccessContext.GetShareAccess(context);
        var isShareConnection = string.Equals(path, "/ws/share/state", StringComparison.Ordinal);
        var authentication = new RequestAuthentication(RequestAuthMethod.None);

        if (isShareConnection)
        {
            if (shareAccess is null || shareAccess.IsExpired(DateTime.UtcNow))
            {
                context.Response.StatusCode = 401;
                return;
            }
        }
        else
        {
            authentication = _authService.AuthenticateRequestWithContext(context.Request);
            if (authentication.Method == RequestAuthMethod.None)
            {
                context.Response.StatusCode = 401;
                return;
            }
        }
        var isSizeControlOnly = shareAccess is null &&
            string.Equals(
                context.Request.Query["sizeControlOnly"].FirstOrDefault(),
                "true",
                StringComparison.OrdinalIgnoreCase);

        using var ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            DangerousEnableCompression = true
        });
        using var authLease = isShareConnection
            ? null
            : _authService.TrackWebSocketAuthentication(authentication, ws);
        var sendLock = new SemaphoreSlim(1, 1);
        Timer? expiryTimer = null;
        Action<string>? revokeHandler = null;
        UpdateInfo? lastUpdate = null;
        var shutdownToken = _shutdownService.Token;
        using var stateSendCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        var stateSendToken = stateSendCts.Token;
        var stateSendGate = new object();
        var stateSendPending = false;
        var stateSendInFlight = false;
        long? lastStateSendAtMs = null;
        Task? stateSendTask = null;
        var stateDeliveryActive = 1;
        byte[]? lastSentStateBytes = null;
        var connectionToken = new object();
        var browserId = BuildBrowserConnectionId(context.Request);
        var browserLabel = BrowserIdentity.GetDeviceLabel(context.Request);

        async Task SendJsonAsync<T>(T payload, JsonTypeInfo<T> typeInfo)
        {
            if (ws.State != WebSocketState.Open) return;
            var acquired = false;
            try
            {
                await sendLock.WaitAsync(stateSendToken);
                acquired = true;
                if (ws.State != WebSocketState.Open) return;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, stateSendToken);
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[StateWS] SendJsonAsync failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (acquired) sendLock.Release();
            }
        }

        async Task SendStateAsync()
        {
            if (Volatile.Read(ref stateDeliveryActive) == 0)
            {
                return;
            }

            var sessionList = GetSessionListDto();
            if (shareAccess is not null)
            {
                sessionList.Sessions = sessionList.Sessions
                    .Where(s => string.Equals(s.Id, shareAccess.SessionId, StringComparison.Ordinal))
                    .ToList();
            }
            var state = new StateUpdate
            {
                Sessions = isSizeControlOnly ? null : sessionList,
                PeerRevision = shareAccess is null && !isSizeControlOnly ? _peerSessionService?.PeerRevision : null,
                Update = shareAccess is null && !isSizeControlOnly ? lastUpdate : null,
                Layout = shareAccess is null && !isSizeControlOnly
                    ? _sessionLayoutStateService.GetSnapshot(sessionList.Sessions.Select(s => s.Id))
                    : null,
                ManagerBarQueue = shareAccess is null && !isSizeControlOnly
                    ? _managerBarQueueService.GetSnapshot(sessionList.Sessions.Select(s => s.Id)).ToList()
                    : [],
                TerminalSizeControls = shareAccess is null
                    ? _terminalSizeControlService.GetStatuses(browserId, sessionList.Sessions)
                    : []
            };
            if (Volatile.Read(ref stateDeliveryActive) == 0)
            {
                return;
            }

            if (ws.State != WebSocketState.Open) return;
            var acquired = false;
            try
            {
                await sendLock.WaitAsync(stateSendToken);
                acquired = true;
                if (ws.State != WebSocketState.Open) return;
                var dedupeBytes = SerializeStateForDeduplication(state);
                if (lastSentStateBytes is not null && lastSentStateBytes.AsSpan().SequenceEqual(dedupeBytes))
                {
                    return;
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(state, AppJsonContext.Default.StateUpdate);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, stateSendToken);
                lastSentStateBytes = dedupeBytes;
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[StateWS] SendStateAsync failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (acquired) sendLock.Release();
            }
        }

        SessionListDto GetSessionListDto()
        {
            var response = _sessionManager.GetSessionList();
            foreach (var session in response.Sessions)
            {
                session.Supervisor = _sessionSupervisor.Describe(session);
                session.HasAppServerControlHistory = _appServerControlRuntime.HasHistory(session.Id);
                if (shareAccess is null && !isSizeControlOnly)
                {
                    session.Automation = _managerBarQueueService.GetAutomationStatus(session.Id);
                }
            }

            if (shareAccess is null && _peerSessionService is not null)
            {
                var federated = _peerSessionService.GetFederatedSessions();
                if (federated.Count > 0)
                {
                    response.Sessions.AddRange(federated);
                }
            }

            _terminalSizeControlService.PruneSessions(response.Sessions.Select(s => s.Id));

            return response;
        }

        async Task SendCommandResponseAsync(string id, bool success, object? data = null, string? error = null)
        {
            var response = new WsCommandResponse
            {
                Type = "response",
                Id = id,
                Success = success,
                Data = data,
                Error = error
            };
            await SendJsonAsync(response, AppJsonContext.Default.WsCommandResponse);
        }

        async Task SendStateWithRetryAsync()
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await SendStateAsync();
                    return;
                }
                catch (WebSocketException) when (attempt < 2)
                {
                    await Task.Delay(100, shutdownToken);
                }
                catch (Exception ex)
                {
                    Log.Verbose(() => $"[StateWS] SendStateWithRetry failed: {ex.GetType().Name}: {ex.Message}");
                    return;
                }
            }
        }

        async Task RunCoalescedStateSendAsync()
        {
            try
            {
                while (!stateSendToken.IsCancellationRequested)
                {
                    // A fast socket can otherwise serialize every notification in a
                    // burst. Bound metadata work to one frame without delaying input
                    // or explicit command replies, which have their own send paths.
                    const int stateFrameIntervalMs = 100;
                    if (lastStateSendAtMs is { } lastSent)
                    {
                        var remaining = stateFrameIntervalMs - (Environment.TickCount64 - lastSent);
                        if (remaining > 0)
                            await Task.Delay((int)remaining, stateSendToken).ConfigureAwait(false);
                    }
                    lock (stateSendGate)
                    {
                        // Notifications received during the wait are included in the
                        // snapshot below; only newer changes require a follow-up.
                        stateSendPending = false;
                    }
                    await SendStateWithRetryAsync().ConfigureAwait(false);
                    lastStateSendAtMs = Environment.TickCount64;

                    lock (stateSendGate)
                    {
                        if (!stateSendPending)
                        {
                            stateSendInFlight = false;
                            stateSendTask = null;
                            return;
                        }

                        stateSendPending = false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[StateWS] Coalesced state send failed: {ex.GetType().Name}: {ex.Message}");
            }

            lock (stateSendGate)
            {
                stateSendInFlight = false;
                stateSendTask = null;
            }
        }

        void RequestCoalescedStateSend()
        {
            if (Volatile.Read(ref stateDeliveryActive) == 0)
            {
                return;
            }

            lock (stateSendGate)
            {
                if (stateSendInFlight)
                {
                    stateSendPending = true;
                    return;
                }

                stateSendPending = false;
                stateSendInFlight = true;
                stateSendTask = Task.Run(RunCoalescedStateSendAsync, CancellationToken.None);
            }
        }

        void SetStateDeliveryActive(bool isActive)
        {
            var wasActive = Interlocked.Exchange(ref stateDeliveryActive, isActive ? 1 : 0) == 1;
            if (isActive && !wasActive)
            {
                RequestCoalescedStateSend();
            }
        }

        void OnStateChange()
        {
            RequestCoalescedStateSend();
        }

        void OnUpdateAvailable(UpdateInfo update)
        {
            lastUpdate = update;
            RequestCoalescedStateSend();
        }

        void OnLayoutChanged()
        {
            RequestCoalescedStateSend();
        }

        void OnManagerBarQueueChanged()
        {
            RequestCoalescedStateSend();
        }

        async Task SendMainBrowserStatusAsync()
        {
            var status = _mainBrowserService.GetStatus(browserId);
            await SendJsonAsync(status, AppJsonContext.Default.MainBrowserStatusMessage);
        }

        void OnMainBrowserChanged()
        {
            _ = SendMainBrowserStatusAsync();
        }

        void OnTerminalSizeControlChanged()
        {
            RequestCoalescedStateSend();
        }

        void OnTerminalNotification(TerminalNotificationMessage notification)
        {
            if (isSizeControlOnly ||
                (shareAccess is not null &&
                 !string.Equals(notification.SessionId, shareAccess.SessionId, StringComparison.Ordinal)))
            {
                return;
            }

            _ = SendJsonAsync(notification, AppJsonContext.Default.TerminalNotificationMessage);
        }

        var textSendGate = new Lock();
        var pendingTextSessions = new HashSet<string>(StringComparer.Ordinal);
        Task? textSendTask = null;
        bool textSending = false;

        async Task DrainTextActivityAsync()
        {
            try
            {
                while (!stateSendToken.IsCancellationRequested)
                {
                    string sessionId;
                    lock (textSendGate)
                    {
                        if (pendingTextSessions.Count == 0)
                        {
                            textSending = false;
                            return;
                        }
                        sessionId = pendingTextSessions.First();
                        pendingTextSessions.Remove(sessionId);
                    }
                    if (Volatile.Read(ref stateDeliveryActive) == 0) continue;
                    var snapshot = _telemetry.GetSnapshot(sessionId);
                    var lastTextOutputAt = snapshot.LastTextOutputAt;
                    var agentHeat = _appServerControlRuntime.GetHeatSnapshot(sessionId);
                    if (agentHeat.IsDedicatedSession) lastTextOutputAt = null;
                    var activityAt = agentHeat.IsBusy ? DateTimeOffset.UtcNow : agentHeat.LastActivityAt;
                    if (activityAt is not null && (lastTextOutputAt is null || activityAt > lastTextOutputAt))
                        lastTextOutputAt = activityAt;
                    await SendJsonAsync(new TerminalTextActivityMessage
                    {
                        SessionId = sessionId,
                        LastTextOutputAt = lastTextOutputAt,
                        TextActivityAgeMs = agentHeat.IsBusy
                            ? 0
                            : lastTextOutputAt is { } at ? Math.Max(0, (DateTimeOffset.UtcNow - at).TotalMilliseconds) : null
                    }, AppJsonContext.Default.TerminalTextActivityMessage);
                }
            }
            catch (OperationCanceledException) { }
        }

        void OnTextActivity(string sessionId)
        {
            if (isSizeControlOnly || Volatile.Read(ref stateDeliveryActive) == 0 || stateSendToken.IsCancellationRequested ||
                (shareAccess is not null && !string.Equals(sessionId, shareAccess.SessionId, StringComparison.Ordinal))) return;
            lock (textSendGate)
            {
                pendingTextSessions.Add(sessionId);
                if (textSending) return;
                textSending = true;
                textSendTask = Task.Run(DrainTextActivityAsync, CancellationToken.None);
            }
        }

        void OnAppServerControlStateChanged(string sessionId)
        {
            if (isSizeControlOnly ||
                (shareAccess is not null && !string.Equals(sessionId, shareAccess.SessionId, StringComparison.Ordinal)))
            {
                return;
            }

            RequestCoalescedStateSend();
        }

        _telemetry.TextActivity += OnTextActivity;
        _appServerControlRuntime.TextActivity += OnTextActivity;
        _appServerControlRuntime.StateChanged += OnAppServerControlStateChanged;
        var sessionListenerId = _sessionManager.AddStateListener(OnStateChange);
        if (shareAccess is null && !isSizeControlOnly && _peerSessionService is not null)
        {
            _peerSessionService.SessionsChanged += OnStateChange;
        }
        var updateListenerId = _updateService.AddUpdateListener(OnUpdateAvailable);
        _sessionLayoutStateService.OnChanged += OnLayoutChanged;
        _managerBarQueueService.OnChanged += OnManagerBarQueueChanged;
        _terminalNotificationDeliveryService.NotificationReady += OnTerminalNotification;
        var browserUiListenerId = Guid.NewGuid().ToString("N");

        void OnPromptDraftChanged(SessionPromptDraftDto draft)
        {
            if (shareAccess is not null || isSizeControlOnly) return;
            var msg = new PromptDraftUpdatedMessage { Draft = draft };
            _ = SendJsonAsync(msg, AppJsonContext.Default.PromptDraftUpdatedMessage);
        }

        void SendMergedComputerUseSnapshot()
        {
            if (shareAccess is not null || isSizeControlOnly || _computerUseService is null) return;
            var allSessions = _sessionManager.GetAllSessions();
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var s in allSessions)
            {
                var lbl = !string.IsNullOrWhiteSpace(s.Topic) ? s.Topic
                    : !string.IsNullOrWhiteSpace(s.Name) ? s.Name
                    : !string.IsNullOrWhiteSpace(s.TerminalTitle) ? s.TerminalTitle
                    : s.Id;
                labels[s.Id] = lbl;
            }
            var cuSnapshot = _computerUseService.GetSnapshot(allSessions.Select(static s => s.Id), id => labels.GetValueOrDefault(id));
            if (_peerSessionService is not null)
            {
                var remoteItems = _peerSessionService.GetRemoteComputerUseItems();
                if (remoteItems.Count > 0)
                {
                    cuSnapshot.Items.AddRange(remoteItems);
                }
            }
            _ = SendJsonAsync(cuSnapshot, AppJsonContext.Default.ComputerSessionSnapshotMessage);
        }

        void OnComputerUseStateChanged(Services.ComputerUse.ComputerSessionStateMessage msg)
        {
            if (shareAccess is not null || isSizeControlOnly) return;
            _ = SendJsonAsync(msg, AppJsonContext.Default.ComputerSessionStateMessage);
        }

        void OnRemoteComputerUseStatesChanged()
        {
            SendMergedComputerUseSnapshot();
        }

        void SendMergedElevatedSnapshot()
        {
            if (shareAccess is not null || isSizeControlOnly || _elevatedExecutionService is null) return;
            var elSnapshot = _elevatedExecutionService.GetSnapshot();
            if (_peerSessionService is not null)
            {
                var remoteItems = _peerSessionService.GetRemoteElevatedItems();
                if (remoteItems.Count > 0)
                {
                    elSnapshot.Items.AddRange(remoteItems);
                }
            }
            _ = SendJsonAsync(elSnapshot, AppJsonContext.Default.ElevatedSnapshotMessage);
        }

        void OnElevatedStateChanged(Services.Elevated.ElevatedStateMessage msg)
        {
            if (shareAccess is not null || isSizeControlOnly) return;
            _ = SendJsonAsync(msg, AppJsonContext.Default.ElevatedStateMessage);
        }

        void OnRemoteElevatedStatesChanged()
        {
            SendMergedElevatedSnapshot();
        }

        void SendSecretPromptSnapshot()
        {
            if (shareAccess is not null || isSizeControlOnly || _secretPromptService is null) return;
            var spSnapshot = _secretPromptService.GetSnapshot();
            _ = SendJsonAsync(spSnapshot, AppJsonContext.Default.SecretPromptSnapshotMessage);
        }

        void OnSecretPromptStateChanged(Services.Secrets.SecretPromptStateMessage msg)
        {
            if (shareAccess is not null || isSizeControlOnly) return;
            _ = SendJsonAsync(msg, AppJsonContext.Default.SecretPromptStateMessage);
        }

        if (shareAccess is null && !isSizeControlOnly)
        {
            _sessionDraftSyncService.OnDraftChanged += OnPromptDraftChanged;
            if (_computerUseService is not null)
            {
                _computerUseService.OnStateChanged += OnComputerUseStateChanged;
            }
            if (_elevatedExecutionService is not null)
            {
                _elevatedExecutionService.OnStateChanged += OnElevatedStateChanged;
            }
            if (_secretPromptService is not null)
            {
                _secretPromptService.OnStateChanged += OnSecretPromptStateChanged;
            }
            if (_peerSessionService is not null)
            {
                _peerSessionService.ComputerUseStatesChanged += OnRemoteComputerUseStatesChanged;
                _peerSessionService.ElevatedStatesChanged += OnRemoteElevatedStatesChanged;
            }
        }

        void OnDockRequested(string newSessionId, string relativeToSessionId, string position)
        {
            var instruction = new TmuxDockInstruction
            {
                NewSessionId = newSessionId,
                RelativeToSessionId = relativeToSessionId,
                Position = position
            };
            _ = SendJsonAsync(instruction, TmuxJsonContext.Default.TmuxDockInstruction);
        }

        void OnFocusRequested(string sessionId)
        {
            var instruction = new TmuxFocusInstruction { SessionId = sessionId };
            _ = SendJsonAsync(instruction, TmuxJsonContext.Default.TmuxFocusInstruction);
        }

        void OnSwapRequested(string sessionIdA, string sessionIdB)
        {
            var instruction = new TmuxSwapInstruction { SessionIdA = sessionIdA, SessionIdB = sessionIdB };
            _ = SendJsonAsync(instruction, TmuxJsonContext.Default.TmuxSwapInstruction);
        }

        if (shareAccess is null && !isSizeControlOnly && _tmuxLayoutBridge is not null)
        {
            _tmuxLayoutBridge.OnDockRequested += OnDockRequested;
            _tmuxLayoutBridge.OnFocusRequested += OnFocusRequested;
            _tmuxLayoutBridge.OnSwapRequested += OnSwapRequested;
        }

        void OnBrowserDetach(string requestId, string? sessionId, string? previewName)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "detach",
                RequestId = requestId,
                SessionId = sessionId,
                PreviewName = previewName
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        void OnBrowserDock(string requestId, string? sessionId, string? previewName)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "dock",
                RequestId = requestId,
                SessionId = sessionId,
                PreviewName = previewName
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        void OnBrowserViewport(string requestId, string? sessionId, string? previewName, int width, int height)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "viewport",
                RequestId = requestId,
                SessionId = sessionId,
                PreviewName = previewName,
                Width = width,
                Height = height
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        void OnBrowserOpen(
            string requestId,
            string? sessionId,
            string? previewName,
            string url,
            bool activateSession,
            long? targetRevision)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "open",
                RequestId = requestId,
                Url = url,
                SessionId = sessionId,
                PreviewName = previewName,
                ActivateSession = activateSession,
                TargetRevision = targetRevision
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        void OnBrowserClose(string requestId, string? sessionId, string? previewName)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "close",
                RequestId = requestId,
                SessionId = sessionId,
                PreviewName = previewName
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        void OnMobileDevice(string requestId, string? sessionId, string? previewName, string action, string? profile, long targetRevision)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "mobile-device",
                RequestId = requestId,
                TargetRevision = targetRevision,
                SessionId = sessionId,
                PreviewName = previewName,
                DeviceAction = action,
                DeviceProfile = profile
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        void OnAgentWheel(string requestId, string sessionId, double deltaY, int steps)
        {
            var instruction = new Models.Browser.BrowserUiInstruction
            {
                Command = "agent-wheel",
                RequestId = requestId,
                SessionId = sessionId,
                DeltaY = deltaY,
                Steps = steps
            };
            _ = SendJsonAsync(instruction, AppJsonContext.Default.BrowserUiInstruction);
        }

        if (shareAccess is null && !isSizeControlOnly)
        {
            _browserUiBridge?.RegisterAcknowledgedListener(
                connectionId: browserUiListenerId,
                browserId: browserId,
                detach: OnBrowserDetach,
                dock: OnBrowserDock,
                viewport: OnBrowserViewport,
                open: OnBrowserOpen,
                mobileDevice: OnMobileDevice,
                agentWheel: OnAgentWheel,
                close: OnBrowserClose);
        }

        try
        {
            if (shareAccess is not null)
            {
                revokeHandler = grantId =>
                {
                    if (string.Equals(grantId, shareAccess.GrantId, StringComparison.Ordinal))
                    {
                        try
                        {
                            ws.Abort();
                        }
                        catch
                        {
                        }
                    }
                };
                _shareGrantService.OnGrantRevoked += revokeHandler;

                var delay = shareAccess.ExpiresAtUtc - DateTime.UtcNow;
                if (delay <= TimeSpan.Zero)
                {
                    ws.Abort();
                    return;
                }

                expiryTimer = new Timer(_ =>
                {
                    try
                    {
                        ws.Abort();
                    }
                    catch
                    {
                    }
                }, null, delay, Timeout.InfiniteTimeSpan);
            }

            lastUpdate = shareAccess is null && !isSizeControlOnly ? _updateService.LatestUpdate : null;
            await SendStateAsync();
            if (shareAccess is null)
            {
                _terminalSizeControlService.OnChanged += OnTerminalSizeControlChanged;
                _terminalSizeControlService.RegisterBrowser(browserId, connectionToken);
                if (!isSizeControlOnly)
                {
                    _mainBrowserService.OnMainBrowserChanged += OnMainBrowserChanged;
                    _mainBrowserService.Register(browserId, connectionToken);
                    await SendMainBrowserStatusAsync();
                    var validIds = _sessionManager.GetAllSessions().Select(static s => s.Id);
                    var draftSnapshot = new PromptDraftSnapshotMessage
                    {
                        Drafts = _sessionDraftSyncService.GetSnapshot(validIds).ToList()
                    };
                    await SendJsonAsync(draftSnapshot, AppJsonContext.Default.PromptDraftSnapshotMessage);
                    if (_computerUseService is not null)
                    {
                        SendMergedComputerUseSnapshot();
                    }
                    if (_elevatedExecutionService is not null)
                    {
                        SendMergedElevatedSnapshot();
                    }
                    if (_secretPromptService is not null)
                    {
                        SendSecretPromptSnapshot();
                    }
                }
            }

            var buffer = new byte[8192];
            using var messageBuffer = new MemoryStream();

            while (ws.State == WebSocketState.Open && !shutdownToken.IsCancellationRequested)
            {
                try
                {
                    var result = await ws.ReceiveAsync(buffer, shutdownToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        messageBuffer.Write(buffer.AsSpan(0, result.Count));

                        if (result.EndOfMessage)
                        {
                            var messageJson = messageBuffer.GetBuffer().AsMemory(0, checked((int)messageBuffer.Length));

                            await HandleCommandAsync(
                                messageJson,
                                SendCommandResponseAsync,
                                SetStateDeliveryActive,
                                browserId,
                                browserLabel,
                                connectionToken,
                                shareAccess,
                                shutdownToken);
                            messageBuffer.SetLength(0);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        }
        finally
        {
            _telemetry.TextActivity -= OnTextActivity;
            _appServerControlRuntime.TextActivity -= OnTextActivity;
            _appServerControlRuntime.StateChanged -= OnAppServerControlStateChanged;
            if (shareAccess is null && !isSizeControlOnly && _peerSessionService is not null)
            {
                _peerSessionService.SessionsChanged -= OnStateChange;
            }
            stateSendCts.Cancel();
            Task? pendingTextTask;
            lock (textSendGate) { pendingTextTask = textSendTask; pendingTextSessions.Clear(); }
            if (pendingTextTask is not null)
            {
                try { await pendingTextTask; } catch (OperationCanceledException) { }
            }
            Task? pendingStateSendTask;
            lock (stateSendGate)
            {
                pendingStateSendTask = stateSendTask;
            }

            if (pendingStateSendTask is not null)
            {
                try
                {
                    await pendingStateSendTask.WaitAsync(TimeSpan.FromSeconds(2), shutdownToken);
                }
                catch
                {
                }
            }

            _sessionManager.RemoveStateListener(sessionListenerId);
            _updateService.RemoveUpdateListener(updateListenerId);
            _sessionLayoutStateService.OnChanged -= OnLayoutChanged;
            _managerBarQueueService.OnChanged -= OnManagerBarQueueChanged;
            if (shareAccess is null && !isSizeControlOnly)
            {
                _sessionDraftSyncService.OnDraftChanged -= OnPromptDraftChanged;
                if (_computerUseService is not null)
                {
                    _computerUseService.OnStateChanged -= OnComputerUseStateChanged;
                }
                if (_elevatedExecutionService is not null)
                {
                    _elevatedExecutionService.OnStateChanged -= OnElevatedStateChanged;
                }
                if (_secretPromptService is not null)
                {
                    _secretPromptService.OnStateChanged -= OnSecretPromptStateChanged;
                }
                if (_peerSessionService is not null)
                {
                    _peerSessionService.ComputerUseStatesChanged -= OnRemoteComputerUseStatesChanged;
                    _peerSessionService.ElevatedStatesChanged -= OnRemoteElevatedStatesChanged;
                }
            }
            _terminalNotificationDeliveryService.NotificationReady -= OnTerminalNotification;
            if (shareAccess is null)
            {
                _terminalSizeControlService.OnChanged -= OnTerminalSizeControlChanged;
                _terminalSizeControlService.UnregisterBrowser(browserId, connectionToken);
                if (!isSizeControlOnly)
                {
                    _mainBrowserService.OnMainBrowserChanged -= OnMainBrowserChanged;
                    _mainBrowserService.Unregister(browserId, connectionToken);
                }
            }

            if (shareAccess is null && !isSizeControlOnly && _tmuxLayoutBridge is not null)
            {
                _tmuxLayoutBridge.OnDockRequested -= OnDockRequested;
                _tmuxLayoutBridge.OnFocusRequested -= OnFocusRequested;
                _tmuxLayoutBridge.OnSwapRequested -= OnSwapRequested;
            }

            if (shareAccess is null && !isSizeControlOnly && _browserUiBridge is not null)
            {
                _browserUiBridge.UnregisterListener(browserUiListenerId);
            }

            if (revokeHandler is not null)
            {
                _shareGrantService.OnGrantRevoked -= revokeHandler;
            }
            expiryTimer?.Dispose();
            sendLock.Dispose();

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var closeCode = shutdownToken.IsCancellationRequested
                        ? (WebSocketCloseStatus)MuxProtocol.CloseServerShutdown
                        : WebSocketCloseStatus.NormalClosure;
                    var closeMessage = shutdownToken.IsCancellationRequested
                        ? "Server shutting down"
                        : null;
                    await ws.CloseAsync(closeCode, closeMessage, cts.Token);
                }
                catch
                {
                }
            }
        }
    }

    private async Task HandleCommandAsync(
        ReadOnlyMemory<byte> json,
        Func<string, bool, object?, string?, Task> sendResponse,
        Action<bool> setStateDeliveryActive,
        string browserId,
        string? browserLabel,
        object connectionToken,
        ShareAccessContext? shareAccess,
        CancellationToken ct)
    {
        WsCommand? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize(json.Span, AppJsonContext.Default.WsCommand);
        }
        catch
        {
            return;
        }

        if (cmd is null || cmd.Type != "command" || string.IsNullOrEmpty(cmd.Id))
        {
            return;
        }

        if (shareAccess is not null)
        {
            await sendResponse(cmd.Id, false, null, "Shared sessions do not allow control commands");
            return;
        }

        try
        {
            switch (cmd.Action)
            {
                case "session.create":
                    await HandleSessionCreateAsync(cmd, sendResponse, browserId, browserLabel, ct);
                    break;

                case "session.close":
                    await HandleSessionCloseAsync(cmd, sendResponse, ct);
                    break;

                case "session.rename":
                    await HandleSessionRenameAsync(cmd, sendResponse, ct);
                    break;

                case "session.reorder":
                    await HandleSessionReorderAsync(cmd, sendResponse);
                    break;

                case "settings.save":
                    await HandleSettingsSaveAsync(cmd, sendResponse);
                    break;

                case "browser.claimMain":
                    _mainBrowserService.Claim(browserId);
                    await sendResponse(cmd.Id, true, null, null);
                    break;

                case "browser.releaseMain":
                    _mainBrowserService.Release(browserId);
                    await sendResponse(cmd.Id, true, null, null);
                    break;

                case "browser.setActivity":
                    // Background delivery is independent of focus and terminal ownership.
                    setStateDeliveryActive(cmd.Payload?.IsVisible != false || _settingsService.Load().StayActiveInBackground);
                    _mainBrowserService.UpdateActivity(
                        browserId,
                        connectionToken,
                        cmd.Payload?.IsActive == true,
                        cmd.Payload?.ActiveSessionId,
                        cmd.Payload?.ActiveSurface);
                    await sendResponse(cmd.Id, true, null, null);
                    break;

                case "terminal.requestSizeControl":
                    await HandleTerminalSizeControlRequestAsync(cmd, sendResponse, browserId, browserLabel, ct);
                    break;

                case "terminal.resize":
                    await HandleTerminalResizeAsync(cmd, sendResponse, browserId, browserLabel, ct);
                    break;

                default:
                    await sendResponse(cmd.Id, false, null, $"Unknown action: {cmd.Action}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error(() => $"Command handler error for {cmd.Action}: {ex.Message}");
            await sendResponse(cmd.Id, false, null, ex.Message);
        }
    }

    private async Task HandleSessionCreateAsync(
        WsCommand cmd,
        Func<string, bool, object?, string?, Task> sendResponse,
        string browserId,
        string? browserLabel,
        CancellationToken ct)
    {
        var payload = cmd.Payload;
        var cols = payload?.Cols ?? 80;
        var rows = payload?.Rows ?? 24;
        var workingDir = payload?.WorkingDirectory;

        var creation = await _sessionManager.CreateSessionDetailedAsync(payload?.Shell, cols, rows, workingDir, ct);

        if (!creation.Succeeded)
        {
            var failure = creation.Failure;
            var error = failure?.Message ?? "Failed to create session";
            if (!string.IsNullOrWhiteSpace(failure?.Detail))
            {
                error += $"\n\n{failure.Detail}";
            }
            await sendResponse(cmd.Id, false, null, error);
            return;
        }

        var session = creation.Session!;
        _sessionManager.SetLaunchOrigin(session.Id, SessionLaunchOrigins.AdHoc);
        _terminalSizeControlService.AssignNewSession(session.Id, browserId, browserLabel);
        var data = new WsSessionCreatedData
        {
            Id = session.Id,
            Pid = session.Pid,
            ShellType = session.ShellType
        };

        await sendResponse(cmd.Id, true, data, null);
    }

    private async Task HandleTerminalSizeControlRequestAsync(
        WsCommand cmd,
        Func<string, bool, object?, string?, Task> sendResponse,
        string browserId,
        string? browserLabel,
        CancellationToken ct)
    {
        var sessionId = cmd.Payload?.SessionId;
        var isRemote = !string.IsNullOrWhiteSpace(sessionId)
            && _peerSessionService is not null
            && _peerSessionService.TryResolveAlias(sessionId, out _);
        if (string.IsNullOrWhiteSpace(sessionId) || (!isRemote && _sessionManager.GetSession(sessionId) is null))
        {
            await sendResponse(cmd.Id, false, null, "Unknown terminal session");
            return;
        }

        var result = await _terminalSizeControlService.RequestControlAsync(
            sessionId,
            browserId,
            cmd.Payload?.Force == true,
            browserLabel,
            cmd.Payload?.ExpectedEpoch,
            ct);
        await sendResponse(cmd.Id, true, result, null);
    }

    private async Task HandleTerminalResizeAsync(
        WsCommand cmd,
        Func<string, bool, object?, string?, Task> sendResponse,
        string browserId,
        string? browserLabel,
        CancellationToken ct)
    {
        var sessionId = cmd.Payload?.SessionId;
        var cols = cmd.Payload?.Cols;
        var rows = cmd.Payload?.Rows;
        var expectedEpoch = cmd.Payload?.ExpectedEpoch;
        if (string.IsNullOrWhiteSpace(sessionId) || cols is null || rows is null || expectedEpoch is null)
        {
            await sendResponse(cmd.Id, false, null, "sessionId, cols, rows, and expectedEpoch are required");
            return;
        }

        Func<CancellationToken, Task<bool>> resizeCallback;
        if (_peerSessionService is not null && _connectV3Service is not null
            && _peerSessionService.TryResolveAlias(sessionId, out var resizeRoute))
        {
            var peerHeaders = BuildRemoteBrowserIdentityHeaders(browserId, browserLabel);
            resizeCallback = async resizeCt =>
            {
                long? remoteEpoch = null;
                var (claimRes, _, _, _) = await _connectV3Service.SendPeerHttpRawAsync(
                    resizeRoute.PeerNodeId,
                    "POST",
                    $"/api/sessions/{resizeRoute.RemoteSessionId}/size-control",
                    "application/json",
                    "{}"u8.ToArray(),
                    resizeCt,
                    peerHeaders).ConfigureAwait(false);
                if (claimRes.Status is >= 200 and < 300 && claimRes.Body.Length > 0)
                {
                    var claimed = JsonSerializer.Deserialize(
                        claimRes.Body,
                        AppJsonContext.Default.TerminalSizeControlCommandResult);
                    if (claimed?.Status.IsOwner == true)
                    {
                        remoteEpoch = claimed.Status.Epoch;
                    }
                }

                var bodyJson = remoteEpoch is { } epoch
                    ? string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{{\"cols\":{cols.Value},\"rows\":{rows.Value},\"expectedEpoch\":{epoch}}}")
                    : string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{{\"cols\":{cols.Value},\"rows\":{rows.Value}}}");
                var body = System.Text.Encoding.UTF8.GetBytes(bodyJson);
                var (res, _, _, _) = await _connectV3Service.SendPeerHttpRawAsync(
                    resizeRoute.PeerNodeId,
                    "POST",
                    $"/api/sessions/{resizeRoute.RemoteSessionId}/resize",
                    "application/json",
                    body,
                    resizeCt,
                    peerHeaders).ConfigureAwait(false);
                return res.Status is >= 200 and < 300;
            };
        }
        else
        {
            resizeCallback = resizeCt => _sessionManager.ResizeSessionAsync(sessionId, cols.Value, rows.Value, resizeCt);
        }

        var result = await _terminalSizeControlService.ResizeAsync(
            sessionId,
            browserId,
            expectedEpoch.Value,
            cols.Value,
            rows.Value,
            resizeCallback,
            ct);
        if (!result.Status.IsOwner || result.Status.Epoch != expectedEpoch.Value)
        {
            await sendResponse(cmd.Id, true, result, null);
            return;
        }

        if (!result.ResizeApplied)
        {
            await sendResponse(cmd.Id, false, result, "Terminal resize failed");
            return;
        }

        await sendResponse(cmd.Id, true, result, null);
    }

    private static Dictionary<string, string> BuildRemoteBrowserIdentityHeaders(string browserId, string? browserLabel)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var separatorIndex = browserId.IndexOf(':', StringComparison.Ordinal);
        var clientPart = separatorIndex >= 0 ? browserId[..separatorIndex] : browserId;
        var tabPart = separatorIndex >= 0 && separatorIndex + 1 < browserId.Length
            ? browserId[(separatorIndex + 1)..]
            : browserId;

        if (Guid.TryParse(clientPart, out var parsedClient))
        {
            headers["X-MidTerm-Client-Id"] = parsedClient.ToString("D");
        }
        if (!string.IsNullOrWhiteSpace(tabPart))
        {
            headers[BrowserIdentity.TabIdHeader] = tabPart;
        }
        if (!string.IsNullOrWhiteSpace(browserLabel))
        {
            headers[BrowserIdentity.DeviceLabelHeader] = Uri.EscapeDataString(browserLabel);
        }

        return headers;
    }

    private async Task HandleSessionCloseAsync(
        WsCommand cmd,
        Func<string, bool, object?, string?, Task> sendResponse,
        CancellationToken ct)
    {
        var sessionId = cmd.Payload?.SessionId;
        if (string.IsNullOrEmpty(sessionId))
        {
            await sendResponse(cmd.Id, false, null, "sessionId required");
            return;
        }

        if (_peerSessionService is not null && _connectV3Service is not null
            && _peerSessionService.TryResolveAlias(sessionId, out var closeRoute))
        {
            var (res, _, _, _) = await _connectV3Service.SendPeerHttpRawAsync(
                closeRoute.PeerNodeId,
                "DELETE",
                $"/api/sessions/{closeRoute.RemoteSessionId}",
                null,
                null,
                ct).ConfigureAwait(false);
            var ok = res.Status is >= 200 and < 300;
            if (ok) _peerSessionService.RemoveRemoteSession(sessionId);
            await sendResponse(cmd.Id, ok, null, ok ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Remote close failed ({res.Status})"));
            return;
        }

        var closed = await _sessionManager.CloseSessionAsync(sessionId, ct);
        if (closed)
        {
            await _sessionCloseCleanup.ReclaimAfterUserTriggeredCloseAsync(sessionId);
        }
        await sendResponse(cmd.Id, closed, null, closed ? null : "Session not found");
    }

    private async Task HandleSessionRenameAsync(
        WsCommand cmd,
        Func<string, bool, object?, string?, Task> sendResponse,
        CancellationToken ct)
    {
        var sessionId = cmd.Payload?.SessionId;
        if (string.IsNullOrEmpty(sessionId))
        {
            await sendResponse(cmd.Id, false, null, "sessionId required");
            return;
        }

        var name = cmd.Payload?.Name;
        var isManual = cmd.Payload?.Auto != true;
        if (_peerSessionService is not null && _connectV3Service is not null
            && _peerSessionService.TryResolveAlias(sessionId, out var renameRoute))
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("name", name ?? string.Empty);
                writer.WriteBoolean("auto", !isManual);
                writer.WriteEndObject();
            }
            var (res, _, _, _) = await _connectV3Service.SendPeerHttpRawAsync(
                renameRoute.PeerNodeId,
                "PUT",
                $"/api/sessions/{renameRoute.RemoteSessionId}/name",
                "application/json",
                ms.ToArray(),
                ct).ConfigureAwait(false);
            var ok = res.Status is >= 200 and < 300;
            if (ok) _peerSessionService.TriggerRefresh();
            await sendResponse(cmd.Id, ok, null, ok ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Remote rename failed ({res.Status})"));
            return;
        }

        var renamed = await _sessionManager.SetSessionNameAsync(sessionId, name, isManual, ct);
        await sendResponse(cmd.Id, renamed, null, renamed ? null : "Session not found");
    }

    private async Task HandleSessionReorderAsync(WsCommand cmd, Func<string, bool, object?, string?, Task> sendResponse)
    {
        var sessionIds = cmd.Payload?.SessionIds;
        if (sessionIds is null || sessionIds.Count == 0)
        {
            await sendResponse(cmd.Id, false, null, "sessionIds required");
            return;
        }

        var reordered = _sessionManager.ReorderSessions(sessionIds);
        await sendResponse(cmd.Id, reordered, null, reordered ? null : "Invalid session IDs");
    }

    private async Task HandleSettingsSaveAsync(WsCommand cmd, Func<string, bool, object?, string?, Task> sendResponse)
    {
        var publicSettings = cmd.Payload?.Settings;
        if (publicSettings is null)
        {
            await sendResponse(cmd.Id, false, null, "settings required");
            return;
        }

        try
        {
            var currentSettings = _settingsService.Load();
            publicSettings.ApplyTo(currentSettings);
            _settingsService.Save(currentSettings);
            await sendResponse(cmd.Id, true, null, null);
        }
        catch (ArgumentException ex)
        {
            await sendResponse(cmd.Id, false, null, ex.Message);
        }
    }

    internal static byte[] SerializeStateForDeduplication(StateUpdate state)
    {
        var sessions = state.Sessions?.Sessions;
        double?[]? savedAges = null;
        if (sessions is { Count: > 0 })
        {
            savedAges = new double?[sessions.Count];
            for (var i = 0; i < sessions.Count; i++)
            {
                var supervisor = sessions[i].Supervisor;
                if (supervisor is not null)
                {
                    savedAges[i] = supervisor.TextActivityAgeMs;
                    supervisor.TextActivityAgeMs = null;
                }
            }
        }

        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(state, AppJsonContext.Default.StateUpdate);
        }
        finally
        {
            if (sessions is not null && savedAges is not null)
            {
                for (var i = 0; i < sessions.Count; i++)
                {
                    var supervisor = sessions[i].Supervisor;
                    if (supervisor is not null)
                    {
                        supervisor.TextActivityAgeMs = savedAges[i];
                    }
                }
            }
        }
    }

    private static string BuildBrowserConnectionId(HttpRequest request)
    {
        return BrowserIdentity.BuildFromRequest(request);
    }
}
