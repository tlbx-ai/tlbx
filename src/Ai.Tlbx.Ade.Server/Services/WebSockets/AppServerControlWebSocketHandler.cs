using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

public sealed class AppServerControlWebSocketHandler
{
    private readonly TtyHostSessionManager _sessionManager;
    private readonly SessionSupervisorService _sessionSupervisor;
    private readonly SessionAppServerControlRuntimeService _appServerControlRuntime;
    private readonly SessionCodexHandoffService _codexHandoff;
    private readonly AiCliProfileService _aiCliProfileService;
    private readonly AuthService _authService;
    private readonly ShutdownService _shutdownService;
    private readonly Services.Connect.ConnectV3Service? _connectV3;
    private readonly Services.Connect.ConnectV3PeerSessionService? _peerSessions;

    public AppServerControlWebSocketHandler(
        TtyHostSessionManager sessionManager,
        SessionSupervisorService sessionSupervisor,
        SessionAppServerControlRuntimeService appServerControlRuntime,
        SessionCodexHandoffService codexHandoff,
        AiCliProfileService aiCliProfileService,
        AuthService authService,
        ShutdownService shutdownService,
        Services.Connect.ConnectV3Service? connectV3 = null,
        Services.Connect.ConnectV3PeerSessionService? peerSessions = null)
    {
        _sessionManager = sessionManager;
        _sessionSupervisor = sessionSupervisor;
        _appServerControlRuntime = appServerControlRuntime;
        _codexHandoff = codexHandoff;
        _aiCliProfileService = aiCliProfileService;
        _authService = authService;
        _shutdownService = shutdownService;
        _connectV3 = connectV3;
        _peerSessions = peerSessions;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var authentication = _authService.AuthenticateRequestWithContext(context.Request);
        if (authentication.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = 401;
            return;
        }

        const string binaryProtocol = "tlbx-history-ach1";
        var nativeHistory = context.WebSockets.WebSocketRequestedProtocols.Contains(binaryProtocol, StringComparer.Ordinal);
        using var ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            SubProtocol = nativeHistory ? binaryProtocol : null,
            DangerousEnableCompression = true
        });
        using var authLease = _authService.TrackWebSocketAuthentication(authentication, ws);
        var sendLock = new SemaphoreSlim(1, 1);
        var subscriptions = new ConcurrentDictionary<string, AppServerControlSocketSubscription>(StringComparer.Ordinal);
        var remotePeerSockets = new ConcurrentDictionary<string, ConnectOutgoingWebSocket>(StringComparer.Ordinal);
        var remoteSubscribedAliases = new ConcurrentDictionary<string, ConnectOutgoingWebSocket>(StringComparer.Ordinal);
        var remotePeerGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        var remoteReaderTasks = new List<Task>();
        var shutdownToken = _shutdownService.Token;
        using var remoteLifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, context.RequestAborted);
        var remoteToken = remoteLifetime.Token;
        var pendingRequests = new List<Task>();

        async Task SendRawTextAsync(byte[] utf8Bytes)
        {
            if (ws.State != WebSocketState.Open) return;
            await sendLock.WaitAsync(shutdownToken).ConfigureAwait(false);
            try
            {
                if (ws.State != WebSocketState.Open) return;
                await ws.SendAsync(utf8Bytes, WebSocketMessageType.Text, true, shutdownToken).ConfigureAwait(false);
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                sendLock.Release();
            }
        }

        async Task<ConnectOutgoingWebSocket> GetOrOpenRemotePeerSocketAsync(string peerNodeId)
        {
            var remotePeerGate = remotePeerGates.GetOrAdd(peerNodeId, static _ => new SemaphoreSlim(1, 1));
            await remotePeerGate.WaitAsync(remoteToken).ConfigureAwait(false);
            try
            {
                if (remotePeerSockets.TryGetValue(peerNodeId, out var existing) && !existing.IsClosed)
                {
                    return existing;
                }

                var opened = await _connectV3!.OpenPeerWebSocketAsync(
                    peerNodeId,
                    "/ws/app-server-control",
                    null,
                    remoteToken).ConfigureAwait(false);
                remotePeerSockets[peerNodeId] = opened;

                var readerTask = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var msg in opened.Incoming.ReadAllAsync(remoteToken).ConfigureAwait(false))
                        {
                            if (msg.IsBinary || msg.Payload.Length == 0) continue;
                            var text = System.Text.Encoding.UTF8.GetString(msg.Payload);
                            var rewritten = RewriteRemoteInboundAppControlJson(peerNodeId, text);
                            if (rewritten is null) continue;
                            await SendRawTextAsync(System.Text.Encoding.UTF8.GetBytes(rewritten)).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Log.Verbose(() => $"[AppServerControlWS] Remote relay ended for peer {peerNodeId}: {ex.Message}");
                    }
                    finally
                    {
                        remotePeerSockets.TryRemove(new KeyValuePair<string, ConnectOutgoingWebSocket>(peerNodeId, opened));
                        await opened.DisposeAsync().ConfigureAwait(false);

                        // A replacement may already be subscribed. Only retire
                        // subscriptions that still belong to this exact socket.
                        foreach (var entry in remoteSubscribedAliases)
                        {
                            if (remoteToken.IsCancellationRequested || !ReferenceEquals(entry.Value, opened)
                                || !remoteSubscribedAliases.TryRemove(entry)) continue;
                            try
                            {
                                await SendErrorAsync(null, "subscribe", entry.Key, "Remote peer stream closed; resubscribe required.").ConfigureAwait(false);
                            }
                            catch
                            {
                                // Browser socket may already be closing.
                            }
                        }
                    }
                }, CancellationToken.None);
                lock (remoteReaderTasks)
                {
                    remoteReaderTasks.RemoveAll(static task => task.IsCompletedSuccessfully);
                    remoteReaderTasks.Add(readerTask);
                }
                return opened;
            }
            finally
            {
                remotePeerGate.Release();
            }
        }

        async Task SendJsonAsync<T>(T payload, JsonTypeInfo<T> typeInfo)
        {
            if (ws.State != WebSocketState.Open)
            {
                return;
            }

            await sendLock.WaitAsync(shutdownToken).ConfigureAwait(false);
            try
            {
                if (ws.State != WebSocketState.Open)
                {
                    return;
                }

                var binary = nativeHistory && payload is AppServerControlWsHistoryWindowMessage or AppServerControlWsHistoryPatchMessage;
                var bytes = binary ? NativeHistoryCodec.Encode(payload, typeInfo) : JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
                await ws.SendAsync(bytes, binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, shutdownToken).ConfigureAwait(false);
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[AppServerControlWS] SendJsonAsync failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                sendLock.Release();
            }
        }

        async Task SendErrorAsync(string? id, string? action, string? sessionId, string message)
        {
            await SendJsonAsync(
                new AppServerControlWsErrorMessage
                {
                    Id = id,
                    Action = action,
                    SessionId = sessionId,
                    Message = message
                },
                AppJsonContext.Default.AppServerControlWsErrorMessage).ConfigureAwait(false);
        }

        async Task RemoveSubscriptionAsync(string sessionId)
        {
            if (subscriptions.TryRemove(sessionId, out var existing))
            {
                existing.Dispose();
            }

            await SendJsonAsync(
                new AppServerControlWsAckMessage
                {
                    Id = $"unsubscribe:{sessionId}",
                    Action = "unsubscribe",
                    SessionId = sessionId
                },
                AppJsonContext.Default.AppServerControlWsAckMessage).ConfigureAwait(false);
        }

        async Task ReplaceSubscriptionAsync(
            string sessionId,
            long afterSequence,
            AppServerControlHistoryWindowRequest? historyWindow)
        {
            if (subscriptions.TryRemove(sessionId, out var existing))
            {
                existing.Dispose();
            }

            var requestedWindow = historyWindow is null
                ? null
                : new AppServerControlHistoryWindowRequest
                {
                    StartIndex = historyWindow.StartIndex,
                    Count = historyWindow.Count,
                    ViewportWidth = historyWindow.ViewportWidth,
                    WindowRevision = historyWindow.WindowRevision
                };

            // Subscribe first so a turn arriving during the snapshot read
            // cannot fall between history and live delivery. Drain only after
            // the initial window is on the wire.
            AppServerControlSocketSubscription state;
            AppServerControlHistoryWindowResponse? currentHistoryWindow;
            try
            {
                state = AppServerControlSocketSubscription.Create(_appServerControlRuntime, sessionId, shutdownToken);
                subscriptions[sessionId] = state;
                currentHistoryWindow = await _appServerControlRuntime.GetHistoryWindowAsync(
                    sessionId,
                    requestedWindow?.StartIndex,
                    requestedWindow?.Count,
                    requestedWindow?.ViewportWidth,
                    ct: shutdownToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                if (subscriptions.TryRemove(sessionId, out var failed)) failed.Dispose();
                Log.Verbose(() => $"[AppServerControlWS] Subscription refused for {sessionId}: {ex.Message}");
                await SendErrorAsync(null, "subscribe", sessionId, ex.Message).ConfigureAwait(false);
                return;
            }

            var snapshotSequence = currentHistoryWindow?.LatestSequence ?? 0;
            if (currentHistoryWindow is not null && (afterSequence == 0 || snapshotSequence > afterSequence))
            {
                await SendJsonAsync(
                    new AppServerControlWsHistoryWindowMessage
                    {
                        SessionId = sessionId,
                        WindowRevision = requestedWindow?.WindowRevision,
                        HistoryWindow = currentHistoryWindow
                    },
                    AppJsonContext.Default.AppServerControlWsHistoryWindowMessage).ConfigureAwait(false);
            }

            var cancellation = state.Cancellation;
            var subscription = state.Subscription;
            state.ReaderTask = Task.Run(async () =>
            {
                const int coalesceWindowMs = 32;
                try
                {
                    var reader = subscription.Reader;
                    while (await reader.WaitToReadAsync(cancellation.Token).ConfigureAwait(false))
                    {
                        if (!reader.TryRead(out var merged) || (snapshotSequence > 0 && merged.LatestSequence <= snapshotSequence))
                        {
                            continue;
                        }

                        // Coalesce burst streaming token deltas into a single 32ms frame.
                        if (merged.HistoryTextDeltas.Count > 0 &&
                            merged.HistoryUpserts.Count == 0 &&
                            merged.RequestUpserts.Count == 0 &&
                            merged.ItemUpserts.Count == 0)
                        {
                            var deadline = Environment.TickCount64 + coalesceWindowMs;
                            while (true)
                            {
                                while (reader.TryRead(out var next))
                                {
                                    merged = MergePatches(merged, next);
                                }

                                var remaining = deadline - Environment.TickCount64;
                                if (remaining <= 0 || merged.RequestUpserts.Count > 0)
                                {
                                    break;
                                }

                                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                                delayCts.CancelAfter((int)remaining);
                                try
                                {
                                    if (!await reader.WaitToReadAsync(delayCts.Token).ConfigureAwait(false))
                                    {
                                        break;
                                    }
                                }
                                catch (OperationCanceledException) when (!cancellation.Token.IsCancellationRequested)
                                {
                                    break;
                                }
                            }
                        }
                        else
                        {
                            while (reader.TryRead(out var next))
                            {
                                merged = MergePatches(merged, next);
                            }
                        }

                        await SendJsonAsync(
                            new AppServerControlWsHistoryPatchMessage
                            {
                                SessionId = sessionId,
                                Patch = merged
                            },
                            AppJsonContext.Default.AppServerControlWsHistoryPatchMessage).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log.Verbose(() => $"[AppServerControlWS] Stream subscription failed for {sessionId}: {ex.Message}");
                }
                finally
                {
                    if (!cancellation.Token.IsCancellationRequested &&
                        !shutdownToken.IsCancellationRequested &&
                        ws.State == WebSocketState.Open &&
                        subscriptions.TryRemove(new KeyValuePair<string, AppServerControlSocketSubscription>(sessionId, state)))
                    {
                        state.Dispose();

                        try
                        {
                            await SendErrorAsync(
                                null,
                                "subscribe",
                                sessionId,
                                "AppServerControl live stream ended; resubscribe required.").ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                }
            }, CancellationToken.None);

            await SendJsonAsync(
                new AppServerControlWsAckMessage
                {
                    Id = $"subscribe:{sessionId}",
                    Action = "subscribe",
                    SessionId = sessionId
                },
                AppJsonContext.Default.AppServerControlWsAckMessage).ConfigureAwait(false);
        }

        try
        {
            var buffer = new byte[8192];
            using var messageBuffer = new MemoryStream();

            while (ws.State == WebSocketState.Open && !shutdownToken.IsCancellationRequested)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await ws.ReceiveAsync(buffer, shutdownToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    continue;
                }

                messageBuffer.Write(buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage)
                {
                    continue;
                }

                try
                {
                    var rawLength = checked((int)messageBuffer.Length);
                    using var document = JsonDocument.Parse(messageBuffer.GetBuffer().AsMemory(0, rawLength));
                    var root = document.RootElement;
                    var type = root.TryGetProperty("type", out var typeProperty)
                        ? typeProperty.GetString()
                        : null;

                    if (_connectV3 is not null && _peerSessions is not null
                        && root.TryGetProperty("sessionId", out var sidProp)
                        && sidProp.ValueKind == JsonValueKind.String
                        && _peerSessions.TryResolveAlias(sidProp.GetString(), out var remoteRoute))
                    {
                        var outboundJson = System.Text.Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, rawLength)
                            .Replace($"\"{remoteRoute.AliasId}\"", $"\"{remoteRoute.RemoteSessionId}\"", StringComparison.Ordinal);
                        var outboundBytes = System.Text.Encoding.UTF8.GetBytes(outboundJson);
                        var reqId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
                        var reqAction = root.TryGetProperty("action", out var actProp) && actProp.ValueKind == JsonValueKind.String ? actProp.GetString() : type;
                        async Task ForwardRemoteAsync()
                        {
                            try
                            {
                                var remoteWs = await GetOrOpenRemotePeerSocketAsync(remoteRoute.PeerNodeId).ConfigureAwait(false);
                                if (type == "subscribe") remoteSubscribedAliases[remoteRoute.AliasId] = remoteWs;
                                else if (type == "unsubscribe") remoteSubscribedAliases.TryRemove(remoteRoute.AliasId, out _);
                                await remoteWs.SendAsync(outboundBytes, isBinary: false, remoteToken).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                if (!remoteToken.IsCancellationRequested)
                                    await SendErrorAsync(reqId, reqAction, remoteRoute.AliasId, ex.Message).ConfigureAwait(false);
                            }
                        }
                        pendingRequests.RemoveAll(static task => task.IsCompletedSuccessfully);
                        pendingRequests.Add(ForwardRemoteAsync());
                        continue;
                    }

                    switch (type)
                    {
                        case "subscribe":
                        {
                            var message = JsonSerializer.Deserialize(root, AppJsonContext.Default.AppServerControlWsSubscriptionMessage);
                            if (message is null || string.IsNullOrWhiteSpace(message.SessionId))
                            {
                                continue;
                            }

                            await ReplaceSubscriptionAsync(
                                message.SessionId,
                                Math.Max(0, message.AfterSequence),
                                message.HistoryWindow).ConfigureAwait(false);
                            continue;
                        }
                        case "unsubscribe":
                        {
                            var message = JsonSerializer.Deserialize(root, AppJsonContext.Default.AppServerControlWsSubscriptionMessage);
                            if (message is null || string.IsNullOrWhiteSpace(message.SessionId))
                            {
                                continue;
                            }

                            await RemoveSubscriptionAsync(message.SessionId).ConfigureAwait(false);
                            continue;
                        }
                        case "request":
                        {
                            var request = JsonSerializer.Deserialize(root, AppJsonContext.Default.AppServerControlWsRequestMessage);
                            if (request is null)
                            {
                                continue;
                            }

                            pendingRequests.RemoveAll(static task => task.IsCompletedSuccessfully);
                            if (pendingRequests.Count >= 32)
                            {
                                await SendErrorAsync(request.Id, request.Action, request.SessionId,
                                    "Too many concurrent Agent Controller requests.").ConfigureAwait(false);
                                continue;
                            }
                            pendingRequests.Add(HandleRequestAsync(
                                request,
                                SendJsonAsync,
                                SendJsonAsync,
                                SendJsonAsync,
                                SendJsonAsync,
                                SendErrorAsync));
                            continue;
                        }
                    }
                }
                catch (JsonException ex)
                {
                    Log.Verbose(() => $"[AppServerControlWS] Failed to parse client message: {ex.Message}");
                }
                finally
                {
                    // The document borrows this buffer until its command is done.
                    messageBuffer.SetLength(0);
                }
            }
        }
        finally
        {
            foreach (var entry in subscriptions)
            {
                if (subscriptions.TryRemove(entry)) entry.Value.Dispose();
            }

            // Stop new opens before draining readers. A request still connecting
            // during browser sleep must not start a relay after the client left.
            await remoteLifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pendingRequests).ConfigureAwait(false);
            await Task.WhenAll(remoteReaderTasks).ConfigureAwait(false);
            foreach (var gate in remotePeerGates.Values) gate.Dispose();
            sendLock.Dispose();

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var closeCode = shutdownToken.IsCancellationRequested
                        ? (WebSocketCloseStatus)MuxProtocol.CloseServerShutdown
                        : WebSocketCloseStatus.NormalClosure;
                    await ws.CloseAsync(closeCode, shutdownToken.IsCancellationRequested ? "Server shutting down" : null, cts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    private async Task HandleRequestAsync(
        AppServerControlWsRequestMessage request,
        Func<AppServerControlWsAckMessage, JsonTypeInfo<AppServerControlWsAckMessage>, Task> sendAck,
        Func<AppServerControlWsHistoryWindowMessage, JsonTypeInfo<AppServerControlWsHistoryWindowMessage>, Task> sendHistoryWindow,
        Func<AppServerControlWsTurnStartedMessage, JsonTypeInfo<AppServerControlWsTurnStartedMessage>, Task> sendTurnStarted,
        Func<AppServerControlWsCommandAcceptedMessage, JsonTypeInfo<AppServerControlWsCommandAcceptedMessage>, Task> sendCommandAccepted,
        Func<string?, string?, string?, string, Task> sendError)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId) || _sessionManager.GetSession(request.SessionId) is null)
        {
            await sendError(request.Id, request.Action, request.SessionId, "App Server Controller session was not found.").ConfigureAwait(false);
            return;
        }

        try
        {
            switch (request.Action)
            {
                case "attach":
                    await EnsureAppServerControlAttachedAsync(request.SessionId, CancellationToken.None).ConfigureAwait(false);
                    await sendAck(
                        new AppServerControlWsAckMessage
                        {
                            Id = request.Id,
                            Action = request.Action,
                            SessionId = request.SessionId
                        },
                        AppJsonContext.Default.AppServerControlWsAckMessage).ConfigureAwait(false);
                    break;

                case "detach":
                    await DetachAppServerControlAsync(request.SessionId, CancellationToken.None).ConfigureAwait(false);
                    await sendAck(
                        new AppServerControlWsAckMessage
                        {
                            Id = request.Id,
                            Action = request.Action,
                            SessionId = request.SessionId
                        },
                        AppJsonContext.Default.AppServerControlWsAckMessage).ConfigureAwait(false);
                    break;

                case "history.window.get":
                {
                    var historyWindow = await _appServerControlRuntime.GetHistoryWindowAsync(
                        request.SessionId,
                        request.HistoryWindow?.StartIndex,
                        request.HistoryWindow?.Count,
                        request.HistoryWindow?.ViewportWidth,
                        ct: CancellationToken.None).ConfigureAwait(false);
                    if (historyWindow is null)
                    {
                        await sendError(request.Id, request.Action, request.SessionId, "App Server Controller history window is not available.").ConfigureAwait(false);
                        return;
                    }

                    await sendHistoryWindow(
                        new AppServerControlWsHistoryWindowMessage
                        {
                            Id = request.Id,
                            SessionId = request.SessionId,
                            WindowRevision = request.HistoryWindow?.WindowRevision,
                            HistoryWindow = historyWindow
                        },
                        AppJsonContext.Default.AppServerControlWsHistoryWindowMessage).ConfigureAwait(false);
                    break;
                }

                case "turn.submit":
                {
                    var session = await EnsureAppServerControlAttachedAsync(request.SessionId, CancellationToken.None).ConfigureAwait(false);
                    var response = await _appServerControlRuntime.StartTurnAsync(
                        request.SessionId,
                        request.Turn ?? new AppServerControlTurnRequest(),
                        CancellationToken.None).ConfigureAwait(false);
                    await sendTurnStarted(
                        new AppServerControlWsTurnStartedMessage
                        {
                            Id = request.Id,
                            SessionId = session.Id,
                            Response = response
                        },
                        AppJsonContext.Default.AppServerControlWsTurnStartedMessage).ConfigureAwait(false);
                    break;
                }

                case "runtime.configure":
                {
                    var response = await _appServerControlRuntime.ConfigureAsync(
                        request.SessionId,
                        request.Configure ?? throw new InvalidOperationException("Configure payload is required."),
                        CancellationToken.None).ConfigureAwait(false);
                    await sendCommandAccepted(new AppServerControlWsCommandAcceptedMessage
                    {
                        Id = request.Id, SessionId = request.SessionId,
                        Response = new AppServerControlCommandAcceptedResponse
                        {
                            SessionId = request.SessionId, Status = response.Status,
                            TurnId = response.TurnId, Configuration = response
                        }
                    }, AppJsonContext.Default.AppServerControlWsCommandAcceptedMessage).ConfigureAwait(false);
                    break;
                }

                case "turn.interrupt":
                {
                    var response = await _appServerControlRuntime.InterruptTurnAsync(
                        request.SessionId,
                        request.Interrupt ?? new AppServerControlInterruptRequest(),
                        CancellationToken.None).ConfigureAwait(false);
                    await sendCommandAccepted(
                        new AppServerControlWsCommandAcceptedMessage
                        {
                            Id = request.Id,
                            SessionId = request.SessionId,
                            Response = response
                        },
                        AppJsonContext.Default.AppServerControlWsCommandAcceptedMessage).ConfigureAwait(false);
                    break;
                }

                case "thread.goal.set":
                case "thread.goal.get":
                case "thread.goal.clear":
                case "runtime.recover":
                {
                    var goalRequest = request.GoalSet ?? new AppServerControlGoalSetRequest();
                    goalRequest.Operation = request.Action == "runtime.recover" ? "recover" : request.Action["thread.goal.".Length..];
                    var response = await _appServerControlRuntime.SetGoalAsync(
                        request.SessionId,
                        goalRequest,
                        CancellationToken.None).ConfigureAwait(false);
                    await sendCommandAccepted(
                        new AppServerControlWsCommandAcceptedMessage
                        {
                            Id = request.Id,
                            SessionId = request.SessionId,
                            Response = response
                        },
                        AppJsonContext.Default.AppServerControlWsCommandAcceptedMessage).ConfigureAwait(false);
                    break;
                }

                case "request.approve":
                {
                    var response = await _appServerControlRuntime.ResolveRequestAsync(
                        request.SessionId,
                        request.RequestId ?? string.Empty,
                        new AppServerControlRequestDecisionRequest { Decision = "accept" },
                        CancellationToken.None).ConfigureAwait(false);
                    await sendCommandAccepted(
                        new AppServerControlWsCommandAcceptedMessage
                        {
                            Id = request.Id,
                            SessionId = request.SessionId,
                            Response = response
                        },
                        AppJsonContext.Default.AppServerControlWsCommandAcceptedMessage).ConfigureAwait(false);
                    break;
                }

                case "request.decline":
                case "request.resolve":
                {
                    var decision = request.RequestDecision ?? new AppServerControlRequestDecisionRequest
                    {
                        Decision = request.Action == "request.decline" ? "decline" : "accept"
                    };
                    if (request.Action == "request.decline" && string.IsNullOrWhiteSpace(decision.Decision))
                    {
                        decision.Decision = "decline";
                    }

                    var response = await _appServerControlRuntime.ResolveRequestAsync(
                        request.SessionId,
                        request.RequestId ?? string.Empty,
                        decision,
                        CancellationToken.None).ConfigureAwait(false);
                    await sendCommandAccepted(
                        new AppServerControlWsCommandAcceptedMessage
                        {
                            Id = request.Id,
                            SessionId = request.SessionId,
                            Response = response
                        },
                        AppJsonContext.Default.AppServerControlWsCommandAcceptedMessage).ConfigureAwait(false);
                    break;
                }

                case "userInput.resolve":
                {
                    var response = await _appServerControlRuntime.ResolveUserInputAsync(
                        request.SessionId,
                        request.RequestId ?? string.Empty,
                        request.UserInputAnswer ?? new AppServerControlUserInputAnswerRequest(),
                        CancellationToken.None).ConfigureAwait(false);
                    await sendCommandAccepted(
                        new AppServerControlWsCommandAcceptedMessage
                        {
                            Id = request.Id,
                            SessionId = request.SessionId,
                            Response = response
                        },
                        AppJsonContext.Default.AppServerControlWsCommandAcceptedMessage).ConfigureAwait(false);
                    break;
                }

                default:
                    await sendError(request.Id, request.Action, request.SessionId, $"Unknown App Server Controller action '{request.Action}'.").ConfigureAwait(false);
                    break;
            }
        }
        catch (InvalidOperationException ex)
        {
            await sendError(request.Id, request.Action, request.SessionId, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"App Server Controller WebSocket request '{request.Action}' failed for {request.SessionId}: {ex.Message}");
            await sendError(request.Id, request.Action, request.SessionId, ex.Message).ConfigureAwait(false);
        }
    }

    private static AppServerControlHistoryPatch MergePatches(
        AppServerControlHistoryPatch previous,
        AppServerControlHistoryPatch next)
    {
        var mergedSession = next.Session;
        if (next.Thread.ThreadId == previous.Thread.ThreadId) mergedSession.Swarm ??= previous.Session.Swarm;
        if (mergedSession.AvailableCommandsOmitted && !previous.Session.AvailableCommandsOmitted)
        {
            mergedSession.AvailableCommands = previous.Session.AvailableCommands;
            mergedSession.AvailableCommandsOmitted = false;
        }

        var mergedQuickSettings = next.QuickSettings;
        if (mergedQuickSettings.OptionsOmitted && !previous.QuickSettings.OptionsOmitted)
        {
            mergedQuickSettings.ModelOptions = previous.QuickSettings.ModelOptions;
            mergedQuickSettings.EffortOptions = previous.QuickSettings.EffortOptions;
            mergedQuickSettings.ConfigOptions = previous.QuickSettings.ConfigOptions;
            mergedQuickSettings.OptionsOmitted = false;
        }

        var mergedStreams = next.Streams.StreamsOmitted && !previous.Streams.StreamsOmitted
            ? previous.Streams
            : next.Streams;

        var historyRemovals = previous.HistoryRemovals.ToHashSet(StringComparer.Ordinal);
        foreach (var removed in next.HistoryRemovals) historyRemovals.Add(removed);

        var historyUpserts = new Dictionary<string, AppServerControlHistoryItem>(StringComparer.Ordinal);
        foreach (var entry in previous.HistoryUpserts)
        {
            if (!historyRemovals.Contains(entry.EntryId)) historyUpserts[entry.EntryId] = entry;
        }
        foreach (var entry in next.HistoryUpserts)
        {
            historyRemovals.Remove(entry.EntryId);
            historyUpserts[entry.EntryId] = entry;
        }

        var textDeltas = new Dictionary<string, AppServerControlHistoryTextDelta>(StringComparer.Ordinal);
        foreach (var td in previous.HistoryTextDeltas)
        {
            if (!historyRemovals.Contains(td.EntryId) && !historyUpserts.ContainsKey(td.EntryId))
            {
                textDeltas[td.EntryId] = td;
            }
        }
        foreach (var td in next.HistoryTextDeltas)
        {
            if (historyRemovals.Contains(td.EntryId)) continue;
            if (historyUpserts.TryGetValue(td.EntryId, out var upserted))
            {
                if (upserted.Body.Length == td.ExpectedBaseLength)
                {
                    upserted.Body += td.AppendBody;
                    upserted.Status = td.Status;
                    upserted.Streaming = td.Streaming;
                    upserted.UpdatedAt = td.UpdatedAt;
                }
                continue;
            }

            if (textDeltas.TryGetValue(td.EntryId, out var existingDelta) &&
                existingDelta.ExpectedBaseLength + existingDelta.AppendBody.Length == td.ExpectedBaseLength)
            {
                existingDelta.AppendBody += td.AppendBody;
                existingDelta.Status = td.Status;
                existingDelta.Streaming = td.Streaming;
                existingDelta.UpdatedAt = td.UpdatedAt;
                if (!string.IsNullOrWhiteSpace(td.Title)) existingDelta.Title = td.Title;
                if (!string.IsNullOrWhiteSpace(td.ItemType)) existingDelta.ItemType = td.ItemType;
            }
            else
            {
                textDeltas[td.EntryId] = td;
            }
        }

        var itemRemovals = previous.ItemRemovals.ToHashSet(StringComparer.Ordinal);
        foreach (var id in next.ItemRemovals) itemRemovals.Add(id);
        var itemUpserts = new Dictionary<string, AppServerControlItemSummary>(StringComparer.Ordinal);
        foreach (var item in previous.ItemUpserts) { if (!itemRemovals.Contains(item.ItemId)) itemUpserts[item.ItemId] = item; }
        foreach (var item in next.ItemUpserts) { itemRemovals.Remove(item.ItemId); itemUpserts[item.ItemId] = item; }

        var requestRemovals = previous.RequestRemovals.ToHashSet(StringComparer.Ordinal);
        foreach (var id in next.RequestRemovals) requestRemovals.Add(id);
        var requestUpserts = new Dictionary<string, AppServerControlRequestSummary>(StringComparer.Ordinal);
        foreach (var req in previous.RequestUpserts) { if (!requestRemovals.Contains(req.RequestId)) requestUpserts[req.RequestId] = req; }
        foreach (var req in next.RequestUpserts) { requestRemovals.Remove(req.RequestId); requestUpserts[req.RequestId] = req; }

        var noticeUpserts = new Dictionary<string, AppServerControlRuntimeNotice>(StringComparer.Ordinal);
        foreach (var notice in previous.NoticeUpserts) noticeUpserts[notice.EventId] = notice;
        foreach (var notice in next.NoticeUpserts) noticeUpserts[notice.EventId] = notice;

        return new AppServerControlHistoryPatch
        {
            SessionId = next.SessionId,
            Provider = next.Provider,
            GeneratedAt = next.GeneratedAt,
            LatestSequence = Math.Max(previous.LatestSequence, next.LatestSequence),
            HistoryCount = next.HistoryCount,
            Session = mergedSession,
            Thread = next.Thread,
            CurrentTurn = next.CurrentTurn,
            QuickSettings = mergedQuickSettings,
            Streams = mergedStreams,
            HistoryUpserts = historyUpserts.Values.OrderBy(static e => e.Order).ToList(),
            HistoryTextDeltas = textDeltas.Values.OrderBy(static d => d.Order).ToList(),
            HistoryRemovals = [.. historyRemovals],
            ItemUpserts = itemUpserts.Values.OrderByDescending(static i => i.UpdatedAt).ToList(),
            ItemRemovals = [.. itemRemovals],
            RequestUpserts = requestUpserts.Values.OrderByDescending(static r => r.UpdatedAt).ToList(),
            RequestRemovals = [.. requestRemovals],
            NoticeUpserts = noticeUpserts.Values.OrderByDescending(static n => n.CreatedAt).ToList()
        };
    }

    private async Task<SessionInfoDto> EnsureAppServerControlAttachedAsync(string sessionId, CancellationToken ct)
    {
        var session = GetSessionDto(sessionId);
        var resumeThreadId = session.AppServerControlResumeThreadId;
        if (!session.AppServerControlOnly &&
            _aiCliProfileService.NormalizeProfile(null, session) == AiCliProfileService.CodexProfile)
        {
            resumeThreadId = await _codexHandoff.PrepareForAppServerControlAsync(session, ct).ConfigureAwait(false);
        }

        var attached = await _appServerControlRuntime.EnsureAttachedAsync(sessionId, session, resumeThreadId, ct).ConfigureAwait(false);
        if (!attached && !_appServerControlRuntime.HasHistory(sessionId))
        {
            var detail = _appServerControlRuntime.TryGetRuntimeSummary(sessionId, out var runtime)
                ? runtime.LastError : null;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                ? "App Server Controller native runtime is not available for this session."
                : detail);
        }

        return session;
    }

    private async Task DetachAppServerControlAsync(string sessionId, CancellationToken ct)
    {
        var session = GetSessionDto(sessionId);
        if (session.AppServerControlOnly ||
            _aiCliProfileService.NormalizeProfile(null, session) != AiCliProfileService.CodexProfile)
        {
            await _appServerControlRuntime.DetachAsync(sessionId, ct).ConfigureAwait(false);
            return;
        }

        await _codexHandoff.RestoreTerminalAsync(session, ct).ConfigureAwait(false);
    }

    private string? RewriteRemoteInboundAppControlJson(string peerNodeId, string json)
    {
        if (_peerSessions is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("sessionId", out var sidProp) && sidProp.ValueKind == JsonValueKind.String)
            {
                var remoteSid = sidProp.GetString();
                if (!string.IsNullOrEmpty(remoteSid)
                    && _peerSessions.TryGetAlias(peerNodeId, remoteSid, out var aliasId))
                {
                    return json.Replace($"\"{remoteSid}\"", $"\"{aliasId}\"", StringComparison.Ordinal);
                }
                // A late frame after logout or closure cannot be delivered
                // under its raw id, which may name a different local session.
                return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return json;
    }

    private SessionInfoDto GetSessionDto(string sessionId)
    {
        var session = _sessionManager.GetSessionList().Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal))
                      ?? throw new InvalidOperationException("App Server Controller session was not found.");
        session.Supervisor = _sessionSupervisor.Describe(session);
        session.HasAppServerControlHistory = _appServerControlRuntime.HasHistory(session.Id);
        return session;
    }

    private sealed class AppServerControlSocketSubscription : IDisposable
    {
        private AppServerControlSocketSubscription(AppServerControlHistoryPatchSubscription subscription, CancellationTokenSource cancellation)
        {
            Subscription = subscription;
            Cancellation = cancellation;
        }

        public static AppServerControlSocketSubscription Create(
            SessionAppServerControlRuntimeService appServerControlRuntime,
            string sessionId,
            CancellationToken shutdownToken)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            try
            {
                var subscription = appServerControlRuntime.SubscribeHistoryPatches(sessionId, cancellation.Token);
                return new AppServerControlSocketSubscription(subscription, cancellation);
            }
            catch
            {
                cancellation.Dispose();
                throw;
            }
        }

        public AppServerControlHistoryPatchSubscription Subscription { get; }
        public CancellationTokenSource Cancellation { get; }
        public Task? ReaderTask { get; set; }

        public void Dispose()
        {
            Cancellation.Cancel();
            Subscription.Dispose();
            Cancellation.Dispose();
        }
    }
}
