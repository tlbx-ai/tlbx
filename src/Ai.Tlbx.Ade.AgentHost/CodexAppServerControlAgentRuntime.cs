using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;

namespace Ai.Tlbx.Ade.AgentHost;

internal sealed partial class CodexAppServerControlAgentRuntime : IAppServerControlAgentRuntime
{
    private const int MaxInlineImageBytes = 10 * 1024 * 1024;
    private const int CodexStderrBlockFlushDelayMs = 175;
    private const string CodexRemoteCompactionDisabledEnvironmentVariable = "MIDTERM_APP_SERVER_CONTROL_CODEX_REMOTE_COMPACTION_V2_DISABLED";
    private const string TlbxRuntimeContextKey = "tlbx.agent-controller.runtime";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> SupportedApprovalDecisions = new(StringComparer.Ordinal)
    {
        "accept",
        "acceptForSession",
        "decline",
        "cancel"
    };

    private readonly Action<AppServerControlProviderEvent> _emit;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _codexWriteGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcReply>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingCodexApproval> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingCodexUserInput> _pendingUserInputs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private ClientWebSocket? _webSocket;
    private Process? _process;
    private StreamReader? _output;
    private StreamReader? _error;
    private StreamWriter? _input;
    private Task? _readerTask;
    private Task? _errorTask;
    private string? _sessionId;
    private string? _workingDirectory;
    private AppServerControlMcpCredentials? _mcpCredentials;
    private readonly AppServerControlMcpToolRegistry _mcpTools = new();
    private bool _mcpBindingMustReload;
    private string? _providerThreadId;
    private string? _activeTurnId;
    private string? _predictionTurnId;
    private volatile bool _predictionUnavailable;
    private string? _remoteEndpoint;
    private AppServerControlQuickSettingsSummary _quickSettings = new();
    private long _sequence;
    private int _nextRequestId;

    public CodexAppServerControlAgentRuntime(Action<AppServerControlProviderEvent> emit,
        Action<IReadOnlyList<AppServerControlProviderEvent>>? publishInitialReplay = null)
    {
        _publishInitialReplay = publishInitialReplay;
        _emit = e =>
        {
            lock (_attachEventLock)
            {
                if (_attachEvents is { } events)
                {
                    events.Add(e);
                }
                else
                {
                    emit(e);
                }
            }
        };
        _publish = emit;
    }

    public string Provider => "codex";

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();

        foreach (var pending in _pendingRequests.Values)
        {
            pending.TrySetException(new InvalidOperationException("Codex App Server Controller runtime is shutting down."));
        }

        _pendingRequests.Clear();

        try
        {
            if (_webSocket is not null)
            {
                try
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                _webSocket.Dispose();
                _webSocket = null;
            }

            if (_process is { HasExited: false } process)
            {
                using var ownedProcess = Interlocked.Exchange(ref _process, null);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try { _input?.Dispose(); } catch { }
        try { _output?.Dispose(); } catch { }
        try { _error?.Dispose(); } catch { }
        try { _process?.Dispose(); } catch { }

        if (_readerTask is not null)
        {
            await Task.WhenAny(_readerTask, Task.Delay(250, CancellationToken.None)).ConfigureAwait(false);
        }

        if (_errorTask is not null)
        {
            await Task.WhenAny(_errorTask, Task.Delay(250, CancellationToken.None)).ConfigureAwait(false);
        }

        _shutdown.Dispose();
        _gate.Dispose();
        _codexWriteGate.Dispose();
        _mcpCredentials?.Dispose();
        _mcpCredentials = null;
    }

    public async Task<HostCommandOutcome> ExecuteAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        if (command.Type == "usage.read") return await ReadUsageAsync(command, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return command.Type switch
            {
                "runtime.attach" => await AttachAsync(command, ct).ConfigureAwait(false),
                "turn.start" => await StartTurnAsync(command, ct).ConfigureAwait(false),
                "runtime.configure" => await ConfigureAsync(command, ct).ConfigureAwait(false),
                "turn.steer" => await SteerTurnAsync(command, ct).ConfigureAwait(false),
                "turn.interrupt" => await InterruptTurnAsync(command, ct).ConfigureAwait(false),
                "thread.compact" => await CompactThreadAsync(command, ct).ConfigureAwait(false),
                "thread.rewind" => await RewindThreadAsync(command, ct).ConfigureAwait(false),
                "session.fork" => await ForkSessionAsync(command, ct).ConfigureAwait(false),
                "thread.goal.set" or "thread.goal.get" or "thread.goal.clear" => await ControlGoalAsync(command, ct).ConfigureAwait(false),
                "request.resolve" => await ResolveRequestAsync(command, ct).ConfigureAwait(false),
                "user-input.resolve" => await ResolveUserInputAsync(command, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unsupported Codex command '{command.Type}'.")
            };
        }
        catch
        {
            if (command.Type == "runtime.attach")
            {
                PublishAttachedHistory([]);
            }

            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HostCommandOutcome> AttachAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        var attach = command.AttachRuntime ?? throw new InvalidOperationException("runtime.attach payload is required.");
        if (!string.Equals(attach.Provider, Provider, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Codex runtime cannot attach provider '{attach.Provider}'.");
        }

        if (string.IsNullOrWhiteSpace(attach.WorkingDirectory) || !Directory.Exists(attach.WorkingDirectory))
        {
            throw new InvalidOperationException("Codex working directory is required.");
        }

        _sessionId = command.SessionId;
        _workingDirectory = attach.WorkingDirectory;
        var attachPoint = attach.AttachPoint;
        if (IsAttachSatisfied(attachPoint, attach.ResumeThreadId))
        {
            if (attach.McpServer is not null) _mcpTools.ConfigureNative(attach.McpServer);
            if (attach.McpServer is not null && _mcpCredentials?.CanRefresh(attach.McpServer) == true)
                _mcpCredentials.Refresh(attach.McpServer);
            if (attach.McpServer is not null &&
                (_mcpCredentials?.CanRefresh(attach.McpServer) != true ||
                !await HasExpectedMcpBindingAsync(_providerThreadId!, ct).ConfigureAwait(false)))
            {
                var previousCredentials = _mcpCredentials;
                _mcpBindingMustReload = previousCredentials is not null && !previousCredentials.CanRefresh(attach.McpServer);
                if (_mcpCredentials?.CanRefresh(attach.McpServer) == true) _mcpCredentials.Refresh(attach.McpServer);
                else _mcpCredentials = new AppServerControlMcpCredentials(attach.McpServer);
                attach.McpServer = _mcpCredentials.Server;
                try
                {
                    var current = await SendCodexRequestAsync("thread/read",
                        id => BuildMcpNativeRequest(id, "thread/read", _providerThreadId!), ct).ConfigureAwait(false);
                    await EnsureMcpBindingAsync(attach, current, _providerThreadId!, _quickSettings.PermissionMode, ct,
                        allowIdleReload: true).ConfigureAwait(false);
                    if (!ReferenceEquals(previousCredentials, _mcpCredentials)) previousCredentials?.Dispose();
                }
                catch
                {
                    if (!ReferenceEquals(previousCredentials, _mcpCredentials)) _mcpCredentials.Dispose();
                    _mcpCredentials = previousCredentials;
                    throw;
                }
            }
            return Accepted(command.CommandId, command.SessionId);
        }

        await DisposeProcessAsync().ConfigureAwait(false);
        if (attach.McpServer is not null)
        {
            if (_mcpCredentials?.CanRefresh(attach.McpServer) == true) _mcpCredentials.Refresh(attach.McpServer);
            else
            {
                var previousCredentials = _mcpCredentials;
                _mcpBindingMustReload = previousCredentials is not null && attachPoint is not null;
                _mcpCredentials = new AppServerControlMcpCredentials(attach.McpServer);
                previousCredentials?.Dispose();
            }
            attach.McpServer = _mcpCredentials.Server;
        }
        else { _mcpCredentials?.Dispose(); _mcpCredentials = null; }
        _mcpTools.Configure(attach.McpServer);

        if (attachPoint is not null)
        {
            await ConnectRemoteAsync(attachPoint, ct).ConfigureAwait(false);
        }
        else
        {
            var binaryPath = string.IsNullOrWhiteSpace(attach.ExecutablePath)
                ? FindExecutableInPath("codex")
                : attach.ExecutablePath;
            if (binaryPath is null)
            {
                throw new InvalidOperationException("Codex CLI was not found on PATH.");
            }

            StartSpawnedProcess(binaryPath, attach.WorkingDirectory, attach.UserProfileDirectory);
        }

        _providerThreadId = null;
        _predictionTurnId = null;
        _predictionUnavailable = false;
        _latestCodexGoal = null;
        _goalNotificationRevision = 0;
        _activeTurnId = null;
        _hasConfiguredThreadDefaults = false;
        _mcpTurnStartPending = false;
        _mcpTurnStartUnconfirmed = false;
        _remoteEndpoint = attachPoint?.Endpoint;
        _quickSettings = CreateDefaultQuickSettings();
        _usage = null;
        _pendingApprovals.Clear();
        _pendingUserInputs.Clear();

        EmitSessionState(
            "session.started",
            "starting",
            "Starting",
            attachPoint is null
                ? "Starting Codex App Server Controller runtime."
                : "Connecting App Server Controller to the running Codex app-server.");
        lock (_attachEventLock)
        {
            _attachEvents = [];
        }

        _readerTask = Task.Run(() => ReadCodexLoopAsync(_shutdown.Token), CancellationToken.None);
        if (_error is not null)
        {
            _errorTask = Task.Run(() => ReadCodexErrorLoopAsync(_shutdown.Token), CancellationToken.None);
        }

        await SendCodexRequestAsync("initialize", BuildCodexInitializeRequest, ct).ConfigureAwait(false);
        await WriteCodexMessageAsync(BuildCodexInitializedNotification(), ct).ConfigureAwait(false);
        // These requests are independent after the initialize handshake. Do not
        // delay thread creation behind model catalogue discovery.
        var modelCatalogTask = TryRefreshModelCatalogAsync(ct);
        var openThreadTask = OpenThreadAsync(attach, _quickSettings, ct);
        await Task.WhenAll(modelCatalogTask, openThreadTask).ConfigureAwait(false);
        var (threadResult, providerThreadId, resumedExistingThread) = await openThreadTask.ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(providerThreadId))
        {
            throw new InvalidOperationException("Codex thread open did not return a thread id.");
        }

        _providerThreadId = providerThreadId;
        _ = TryRefreshMcpToolAddressesAsync(providerThreadId, _shutdown.Token);
        // model/list describes catalog defaults, not this opened thread's config.
        // Adopt the native start/resume readback before publishing ready controls.
        _quickSettings.Model = GetString(threadResult, "model") ?? _quickSettings.Model;
        SyncCodexEffortOptions();
        if (threadResult.TryGetProperty("reasoningEffort", out var openedEffort))
            _quickSettings.Effort = openedEffort.GetString();
        // thread/start and thread/resume both return the effective serviceTier; only resume returns collaborationMode.
        if (threadResult.TryGetProperty("serviceTier", out var openedTier))
            _quickSettings.FastMode = openedTier.ValueKind == JsonValueKind.String && openedTier.GetString() == "fast"
                ? AppServerControlQuickSettings.FastModeOn
                : AppServerControlQuickSettings.FastModeOff;
        if (threadResult.TryGetProperty("collaborationMode", out var openedCollaboration) &&
            openedCollaboration.ValueKind == JsonValueKind.Object)
            _quickSettings.PlanMode = GetString(openedCollaboration, "mode") == "plan"
                ? AppServerControlQuickSettings.PlanModeOn
                : AppServerControlQuickSettings.PlanModeOff;
        ApplyPermissionReadback(threadResult, "sandbox");
        if (threadResult.TryGetProperty("approvalsReviewer", out var openedReviewer) &&
            openedReviewer.ValueKind == JsonValueKind.String)
            _approvalsReviewer = openedReviewer.GetString() ?? _approvalsReviewer;
        SyncCodexNativeConfigOptions();
        if (resumedExistingThread)
        {
            await ReadCodexThreadHistoryAsync(providerThreadId, ct).ConfigureAwait(false);
            await ReadInitialCodexGoalAsync(ct).ConfigureAwait(false);
        }

        var events = new List<AppServerControlProviderEvent>
        {
            CreateEvent("session.ready", null, null, null, "codex.app-server", "thread/start", threadResult, appServerControlEvent =>
            {
                appServerControlEvent.SessionState = new AppServerControlProviderSessionStatePayload
                {
                    State = "ready",
                    StateLabel = "Ready",
                    Reason = resumedExistingThread
                        ? "App Server Controller attached to the running Codex thread."
                        : attachPoint is null
                            ? "Codex App Server Controller runtime ready."
                            : "App Server Controller connected to the running Codex app-server."
                };
            }),
            CreateEvent("thread.started", null, null, null, "codex.app-server", "thread/start", threadResult, appServerControlEvent =>
            {
                appServerControlEvent.ThreadState = new AppServerControlProviderThreadStatePayload
                {
                    State = "active",
                    StateLabel = "Active",
                    ProviderThreadId = providerThreadId
                };
            }),
            CreateQuickSettingsUpdatedEvent(_quickSettings, "midterm.appServerControl", "runtime.attach", attach),
            CreateEvent("agent.metadata.updated", null, null, null, "codex.app-server", "initialize", default,
                e => e.AgentMetadataUpdated = new AppServerControlProviderAgentMetadataPayload { AgentName = "Codex", SupportsSessionResume = true })
        };

        PublishAttachedHistory(events);
        return Accepted(command.CommandId, command.SessionId);
    }

    private async Task<HostCommandOutcome> StartTurnAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        if (!string.IsNullOrWhiteSpace(_activeTurnId))
        {
            throw new InvalidOperationException(
                "Codex already has an active turn. Use turn.steer to append input or interrupt the active turn first.");
        }

        if (_pendingUserInputs.Count > 0)
        {
            throw new InvalidOperationException("Codex is waiting for structured user input. Resolve that request before starting another turn.");
        }

        if (_pendingApprovals.Count > 0)
        {
            throw new InvalidOperationException("Codex is waiting for approval. Resolve the pending request before starting another turn.");
        }

        var request = command.StartTurn ?? throw new InvalidOperationException("turn.start payload is required.");
        var quickSettings = ResolveRequestedQuickSettings(request);
        var input = await CreateCodexTurnInputAsync(request, ct).ConfigureAwait(false);
        if (input.Count == 0)
        {
            throw new InvalidOperationException("App Server Controller turn input must include text or attachments.");
        }

        // Until this start is acknowledged, previous Auto defaults must not answer
        // approvals for a turn that explicitly requested different permissions.
        var startThreadId = _providerThreadId!;
        _mcpTurnStartPending = true;
        _mcpTurnStartUnconfirmed = false;
        JsonElement turnResult;
        try
        {
            turnResult = await SendCodexRequestAsync(
                "turn/start",
                id => PreserveConfiguredDefaults(BuildCodexTurnStartRequest(
                    id,
                    startThreadId,
                    input,
                    quickSettings.Model,
                    quickSettings.Effort,
                    quickSettings.FastMode,
                    quickSettings.PlanMode,
                    quickSettings.PermissionMode), request),
                ct).ConfigureAwait(false);
        }
        catch
        {
            _mcpTurnStartPending = false;
            _mcpTurnStartUnconfirmed = true;
            await ReconcileMcpStartApprovalsAsync(startThreadId, null, ct).ConfigureAwait(false);
            throw;
        }

        _quickSettings = quickSettings;
        SyncCodexEffortOptions();
        var acknowledgedTurnId = GetString(turnResult, "turn", "id");
        _activeTurnId = acknowledgedTurnId;
        _mcpTurnStartPending = false;
        await ReconcileMcpStartApprovalsAsync(startThreadId, acknowledgedTurnId, ct).ConfigureAwait(false);
        await ReleasePendingMcpApprovalsAsync(startThreadId, acknowledgedTurnId).ConfigureAwait(false);
        return new HostCommandOutcome
        {
            Result = new AppServerControlHostCommandResultEnvelope
            {
                CommandId = command.CommandId,
                SessionId = command.SessionId,
                Status = "accepted",
                Accepted = new AppServerControlCommandAcceptedResponse
                {
                    SessionId = command.SessionId,
                    Status = "accepted",
                    TurnId = acknowledgedTurnId
                },
                TurnStarted = new AppServerControlTurnStartResponse
                {
                    SessionId = command.SessionId,
                    Provider = Provider,
                    ThreadId = _providerThreadId!,
                    TurnId = acknowledgedTurnId,
                    Status = "accepted",
                    QuickSettings = new AppServerControlQuickSettingsSummary
                    {
                        Model = _quickSettings.Model,
                        Effort = _quickSettings.Effort,
                        PlanMode = _quickSettings.PlanMode,
                        PermissionMode = _quickSettings.PermissionMode,
                        FastMode = _quickSettings.FastMode,
                        ModelOptions = AppServerControlQuickSettings.CloneOptions(_quickSettings.ModelOptions),
                        EffortOptions = AppServerControlQuickSettings.CloneOptions(_quickSettings.EffortOptions)
                    }
                }
            },
            Events =
            [
                CreateQuickSettingsUpdatedEvent(_quickSettings, "midterm.appServerControl", "turn.start", request)
            ]
        };
    }

    private async Task<HostCommandOutcome> InterruptTurnAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        var turnId = string.IsNullOrWhiteSpace(command.InterruptTurn?.TurnId)
            ? _activeTurnId
            : command.InterruptTurn!.TurnId;
        if (string.IsNullOrWhiteSpace(turnId))
        {
            throw new InvalidOperationException("Codex does not have an active turn to interrupt.");
        }

        await SendCodexRequestAsync(
            "turn/interrupt",
            id => BuildCodexTurnInterruptRequest(id, _providerThreadId!, turnId),
            ct).ConfigureAwait(false);

        return Accepted(
            command.CommandId,
            command.SessionId,
            accepted: new AppServerControlCommandAcceptedResponse
            {
                SessionId = command.SessionId,
                Status = "accepted",
                TurnId = turnId
            });
    }

    private async Task<HostCommandOutcome> SteerTurnAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        var request = command.SteerTurn ?? throw new InvalidOperationException("turn.steer payload is required.");
        var turnId = string.IsNullOrWhiteSpace(request.ExpectedTurnId) ? _activeTurnId : request.ExpectedTurnId;
        if (string.IsNullOrWhiteSpace(turnId))
        {
            throw new InvalidOperationException("Codex does not have an active turn to steer.");
        }

        var input = await CreateCodexTurnInputAsync(
            new AppServerControlTurnRequest
            {
                Text = request.Text,
                Attachments = request.Attachments
            },
            ct).ConfigureAwait(false);
        if (input.Count == 0)
        {
            throw new InvalidOperationException("Agent Controller steer input must include text or attachments.");
        }

        var result = await SendCodexRequestAsync(
            "turn/steer",
            id => BuildCodexTurnSteerRequest(id, _providerThreadId!, turnId, input),
            ct).ConfigureAwait(false);
        var acceptedTurnId = GetString(result, "turnId") ?? turnId;
        return Accepted(
            command.CommandId,
            command.SessionId,
            accepted: new AppServerControlCommandAcceptedResponse
            {
                SessionId = command.SessionId,
                Status = "accepted",
                TurnId = acceptedTurnId
            });
    }

    private async Task<HostCommandOutcome> CompactThreadAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        await SendCodexRequestAsync(
            "thread/compact/start",
            id => BuildCodexThreadCompactRequest(id, _providerThreadId!),
            ct).ConfigureAwait(false);
        return Accepted(command.CommandId, command.SessionId);
    }

    private async Task<HostCommandOutcome> ForkSessionAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        var request = command.ForkSession ?? new AppServerControlSessionForkRequest();
        var sourceThreadId = string.IsNullOrWhiteSpace(request.ProviderSessionId)
            ? _providerThreadId!
            : request.ProviderSessionId.Trim();
        var result = await SendCodexRequestAsync(
            "thread/fork",
            id => BuildJsonString(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("id", id);
                writer.WriteString("method", "thread/fork");
                writer.WriteStartObject("params");
                writer.WriteString("threadId", sourceThreadId);
                writer.WriteBoolean("excludeTurns", true);
                if (!string.IsNullOrWhiteSpace(request.Cwd))
                    writer.WriteString("cwd", request.Cwd.Trim());
                if (!string.IsNullOrWhiteSpace(request.TurnId))
                    writer.WriteString("lastTurnId", request.TurnId.Trim());
                writer.WriteEndObject();
                writer.WriteEndObject();
            }),
            ct).ConfigureAwait(false);
        var forkedId = GetString(result, "thread", "id") ?? GetString(result, "threadId");
        if (string.IsNullOrWhiteSpace(forkedId))
            throw new InvalidOperationException("Codex thread/fork did not return a forked thread ID.");
        return new HostCommandOutcome
        {
            Result = new AppServerControlHostCommandResultEnvelope
            {
                CommandId = command.CommandId,
                SessionId = command.SessionId,
                Status = "accepted",
                ForkedSession = new AppServerControlSessionForkResponse { SessionId = forkedId }
            }
        };
    }

    private async Task<HostCommandOutcome> RewindThreadAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        if (!string.IsNullOrWhiteSpace(_activeTurnId))
            throw new InvalidOperationException("Wait for the active Codex turn to finish before rewinding.");
        var beforeTurnId = !string.IsNullOrWhiteSpace(command.Rewind?.TurnId)
            ? command.Rewind.TurnId.Trim()
            : _lastCompletedTurnId;
        if (string.IsNullOrWhiteSpace(beforeTurnId))
            throw new InvalidOperationException("No completed Codex turn is available to rewind.");
        await SendCodexRequestAsync(
            "thread/revert",
            id => BuildJsonString(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("id", id);
                writer.WriteString("method", "thread/revert");
                writer.WriteStartObject("params");
                writer.WriteString("threadId", _providerThreadId!);
                writer.WriteString("beforeTurnId", beforeTurnId);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }),
            ct).ConfigureAwait(false);
        await ReadCodexThreadHistoryAsync(_providerThreadId!, ct).ConfigureAwait(false);
        return Accepted(command.CommandId, command.SessionId);
    }

    private async Task<HostCommandOutcome> ResolveRequestAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        var resolution = command.ResolveRequest ?? throw new InvalidOperationException("request.resolve payload is required.");
        var requestId = resolution.RequestId;
        if (!_pendingApprovals.TryGetValue(requestId, out var pending))
        {
            throw new InvalidOperationException($"Unknown pending approval request: {requestId}");
        }

        var decision = NormalizeApprovalDecision(resolution.Decision);
        if (pending.RequestType == McpToolApprovalType)
            return await ResolveMcpToolApprovalAsync(command, pending, decision, ct).ConfigureAwait(false);
        await WriteCodexMessageAsync(BuildCodexApprovalResponse(pending, decision), ct).ConfigureAwait(false);
        _pendingApprovals.TryRemove(requestId, out _);

        return Accepted(
            command.CommandId,
            command.SessionId,
            accepted: new AppServerControlCommandAcceptedResponse
            {
                SessionId = command.SessionId,
                Status = "accepted",
                RequestId = requestId
            },
            events:
            [
                CreateEvent("request.resolved", pending.TurnId, pending.ItemId, requestId, "midterm.appServerControl", "item/requestApproval/decision", default, appServerControlEvent =>
                {
                    appServerControlEvent.RequestResolved = new AppServerControlProviderRequestResolvedPayload
                    {
                        RequestType = pending.RequestType,
                        Decision = decision
                    };
                })
            ]);
    }

    private async Task<HostCommandOutcome> ResolveUserInputAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        var resolution = command.ResolveUserInput ?? throw new InvalidOperationException("user-input.resolve payload is required.");
        if (!_pendingUserInputs.TryGetValue(resolution.RequestId, out var pending))
        {
            throw new InvalidOperationException($"Unknown pending user-input request: {resolution.RequestId}");
        }

        var answers = ToCodexQuestionAnswers(pending, resolution.Answers);
        await WriteCodexMessageAsync(BuildCodexUserInputResponse(pending.JsonRpcId, answers), ct).ConfigureAwait(false);
        _pendingUserInputs.TryRemove(resolution.RequestId, out _);

        return Accepted(
            command.CommandId,
            command.SessionId,
            accepted: new AppServerControlCommandAcceptedResponse
            {
                SessionId = command.SessionId,
                Status = "accepted",
                RequestId = resolution.RequestId
            },
            events:
            [
                CreateEvent("user-input.resolved", pending.TurnId, pending.ItemId, resolution.RequestId, "midterm.appServerControl", "item/tool/requestUserInput/answered", default, appServerControlEvent =>
                {
                    appServerControlEvent.UserInputResolved = new AppServerControlProviderUserInputResolvedPayload
                    {
                        Answers = answers.Select(pair => new AppServerControlAnsweredQuestion
                        {
                            QuestionId = pair.Key,
                            Answers = pending.Questions.Any(question => question.Id == pair.Key && question.IsSecret) ? ["[redacted]"] : [.. pair.Value.Answers]
                        }).ToList()
                    };
                })
            ]);
    }

    private async Task ReadCodexLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && HasActiveTransport())
            {
                string? line;
                if (_webSocket is not null)
                {
                    line = await ReadWebSocketMessageAsync(_webSocket, ct).ConfigureAwait(false);
                }
                else
                {
                    if (_process is not { HasExited: false } || _output is null)
                    {
                        break;
                    }

                    line = await _output.ReadLineAsync(ct).ConfigureAwait(false);
                }

                if (line is null)
                {
                    break;
                }

                try
                {
                    HandleCodexLine(line);
                }
                catch (Exception ex)
                {
                    // Provider schemas can add nullable or differently typed fields between
                    // Codex releases. One presentation failure must not stop the JSON-RPC
                    // reader and strand an otherwise healthy turn in the running state.
                    try
                    {
                        EmitRuntimeMessage(
                            "runtime.warning",
                            "A Codex App Server message could not be projected; the stream remains active.",
                            ex.Message);
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            EmitRuntimeMessage("runtime.error", "Codex App Server Controller stream failed.", ex.Message);
        }
    }

    private async Task ReadCodexErrorLoopAsync(CancellationToken ct)
    {
        try
        {
            var stderrBlockLines = new List<string>();
            var pendingBlankLine = false;
            while (!ct.IsCancellationRequested && _process is { HasExited: false })
            {
                var readTask = _error!.ReadLineAsync(ct).AsTask();
                if (stderrBlockLines.Count > 0)
                {
                    var completed = await Task.WhenAny(
                        readTask,
                        Task.Delay(CodexStderrBlockFlushDelayMs, ct)).ConfigureAwait(false);
                    if (!ReferenceEquals(completed, readTask))
                    {
                        FlushCodexErrorBlock(stderrBlockLines);
                        pendingBlankLine = false;
                        continue;
                    }
                }

                var line = await readTask.ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                var trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    if (stderrBlockLines.Count > 0)
                    {
                        pendingBlankLine = true;
                    }

                    continue;
                }

                if (stderrBlockLines.Count == 0)
                {
                    if (IsCodexStderrSeverityHeader(trimmed))
                    {
                        stderrBlockLines.Add(trimmed);
                        pendingBlankLine = false;
                        continue;
                    }

                    EmitRuntimeMessage("runtime.warning", trimmed, trimmed);
                    continue;
                }

                if (pendingBlankLine)
                {
                    if (IsCodexStderrSeverityHeader(trimmed))
                    {
                        FlushCodexErrorBlock(stderrBlockLines);
                        stderrBlockLines.Add(trimmed);
                        pendingBlankLine = false;
                        continue;
                    }

                    stderrBlockLines.Add(string.Empty);
                    pendingBlankLine = false;
                }

                stderrBlockLines.Add(trimmed);
            }

            FlushCodexErrorBlock(stderrBlockLines);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void HandleCodexLine(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        if (root.TryGetProperty("id", out var idElement) &&
            (root.TryGetProperty("result", out var resultElement) || root.TryGetProperty("error", out _)))
        {
            var id = idElement.ToString();
            if (_pendingRequests.TryRemove(id, out var pending))
            {
                if (root.TryGetProperty("error", out var errorElement))
                {
                    pending.TrySetResult(new JsonRpcReply
                    {
                        IsError = true,
                        MethodNotFound = errorElement.ValueKind == JsonValueKind.Object &&
                            errorElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                            code.TryGetInt32(out var errorCode) && errorCode == -32601,
                        ErrorMessage = GetString(errorElement, "message") ?? errorElement.ToString()
                    });
                }
                else
                {
                    if (string.Equals(id, _historyReadRequestId, StringComparison.Ordinal))
                    {
                        HandleCodexHistoryReply(resultElement);
                        _historyReadRequestId = null;
                    }

                    pending.TrySetResult(new JsonRpcReply
                    {
                        Payload = resultElement.Clone()
                    });
                }
            }

            return;
        }

        if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var method = methodElement.GetString() ?? string.Empty;
        var payload = root.TryGetProperty("params", out var paramsElement)
            ? paramsElement.Clone()
            : default;

        if (root.TryGetProperty("id", out var requestIdElement))
        {
            HandleCodexServerRequest(method, requestIdElement, payload);
            return;
        }

        HandleCodexNotification(method, payload);
    }

    private void HandleCodexServerRequest(string method, JsonElement jsonRpcId, JsonElement payload)
    {
        if (TryHandleMcpToolApproval(method, jsonRpcId, payload)) return;
        if (method == "item/tool/requestUserInput")
        {
            var turnId = ResolveTurnId(payload);
            var itemId = ResolveItemId(payload);
            var requestId = "ui-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var questions = ReadCodexQuestions(payload);
            var questionIds = ReadCodexQuestionIds(payload);
            var summary = ReadCodexQuestionSummary(payload);
            _pendingUserInputs[requestId] = new PendingCodexUserInput
            {
                RequestId = requestId,
                JsonRpcId = jsonRpcId.Clone(),
                TurnId = turnId,
                ItemId = itemId,
                QuestionIds = questionIds,
                Questions = questions,
                Summary = summary,
                CreatedAt = DateTimeOffset.UtcNow
            };

            _emit(CreateEvent("user-input.requested", turnId, itemId, requestId, "codex.app-server.request", method, payload, appServerControlEvent =>
            {
                appServerControlEvent.UserInputRequested = new AppServerControlProviderUserInputRequestedPayload
                {
                    Questions = questions
                };
            }));
            return;
        }

        if (TryResolveCodexApprovalRequestType(method, out var requestType))
        {
            var turnId = ResolveTurnId(payload);
            var itemId = ResolveItemId(payload);
            var requestId = "approval-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var requestTypeLabel = HumanizeRequestType(requestType);
            var detail = BuildCodexApprovalDetail(method, payload);
            _pendingApprovals[requestId] = new PendingCodexApproval
            {
                RequestId = requestId,
                JsonRpcId = jsonRpcId.Clone(),
                RequestType = requestType,
                RequestTypeLabel = requestTypeLabel,
                TurnId = turnId,
                ItemId = itemId,
                Detail = detail,
                Payload = payload.Clone()
            };

            _emit(CreateEvent("request.opened", turnId, itemId, requestId, "codex.app-server.request", method, payload, appServerControlEvent =>
            {
                appServerControlEvent.RequestOpened = new AppServerControlProviderRequestOpenedPayload
                {
                    RequestType = requestType,
                    RequestTypeLabel = requestTypeLabel,
                    Detail = detail,
                    ApprovalPurpose = GetString(payload, "reason")?.Trim()
                };
            }));
            return;
        }

        _emit(CreateEvent("server.request.unsupported", ResolveTurnId(payload), ResolveItemId(payload), "unsupported-" + jsonRpcId, "codex.app-server.request", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
            {
                Message = $"Unsupported Codex server request: {method}",
                Detail = BuildCompactJsonDetail(payload)
            };
        }));
        _ = WriteCodexMessageAsync(BuildCodexUnsupportedRequestResponse(jsonRpcId, method), CancellationToken.None);
    }

    private void HandleCodexNotification(string method, JsonElement payload)
    {
        // Shared app-server WebSockets broadcast thread notifications to sibling clients.
        // Only the correlated start/resume response may choose this runtime's thread.
        var threadId = GetString(payload, "threadId");
        var nestedThreadId = GetString(payload, "thread", "id");
        var threadScoped = threadId is not null || nestedThreadId is not null ||
            method.StartsWith("thread/", StringComparison.Ordinal) ||
            method.StartsWith("turn/", StringComparison.Ordinal) || method.StartsWith("item/", StringComparison.Ordinal);
        if (threadScoped && (string.IsNullOrWhiteSpace(_providerThreadId) ||
            threadId is not null && !string.Equals(threadId, _providerThreadId, StringComparison.Ordinal) ||
            nestedThreadId is not null && !string.Equals(nestedThreadId, _providerThreadId, StringComparison.Ordinal)))
            return;

        switch (method)
        {
            case "thread/started":
            {
                var providerThreadId = GetString(payload, "thread", "id") ?? GetString(payload, "threadId");
                _emit(CreateEvent("thread.started", null, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.ThreadState = new AppServerControlProviderThreadStatePayload
                    {
                        State = "active",
                        StateLabel = "Active",
                        ProviderThreadId = providerThreadId
                    };
                }));
                break;
            }

            case "thread/status/changed":
            case "thread/archived":
            case "thread/unarchived":
            case "thread/closed":
            case "thread/compacted":
            {
                var providerThreadId = GetString(payload, "thread", "id") ?? GetString(payload, "threadId") ?? _providerThreadId;
                var threadState = ResolveCodexThreadState(method, payload);
                _emit(CreateEvent("thread.state.changed", null, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.ThreadState = new AppServerControlProviderThreadStatePayload
                    {
                        State = threadState.State,
                        StateLabel = threadState.StateLabel,
                        ProviderThreadId = providerThreadId
                    };
                    if (!string.IsNullOrWhiteSpace(threadState.Detail))
                    {
                        appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                        {
                            Message = threadState.Message,
                            Detail = threadState.Detail
                        };
                    }
                }));
                break;
            }

            case "thread/name/updated":
            {
                var threadName = GetString(payload, "threadName") ?? GetString(payload, "thread", "name");
                _emit(CreateEvent("thread.metadata.updated", null, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex thread metadata updated.",
                        Detail = string.IsNullOrWhiteSpace(threadName) ? "The thread metadata changed." : $"Renamed to {threadName.Trim()}."
                    };
                }));
                break;
            }

            case "thread/readState/changed":
            case "turn/moderationMetadata":
                _emit(CreateEvent("agent.state", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload,
                    e => e.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex session metadata updated.",
                        Detail = BuildCompactJsonDetail(payload)
                    }));
                break;

            case "thread/settings/updated":
            {
                if (string.Equals(threadId, _providerThreadId, StringComparison.Ordinal) &&
                    payload.TryGetProperty("threadSettings", out var actual))
                {
                    ApplyConfirmedThreadSettings(actual);
                    _settingsUpdated?.TrySetResult(actual.Clone());
                    _emit(CreateQuickSettingsUpdatedEvent(_quickSettings,
                        "codex.app-server.notification", method, payload));
                }
                break;
            }

            case "thread/tokenUsage/updated":
            {
                UpdateCodexTokenUsage(payload);
                var detail = BuildCodexTokenUsageDetail(payload);
                _emit(CreateEvent("thread.token-usage.updated", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.AgentMetadataUpdated = new AppServerControlProviderAgentMetadataPayload { Usage = _usage?.Clone() };
                    appServerControlEvent.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex context window updated.",
                        Detail = detail
                    };
                }));
                break;
            }

            case "thread/goal/updated":
                if (!string.Equals(GetString(payload, "threadId"), _providerThreadId, StringComparison.Ordinal)) break;
                PublishCodexGoal(payload.GetProperty("goal"), method, payload, notification: true);
                break;
            case "thread/goal/cleared":
                if (!string.Equals(GetString(payload, "threadId"), _providerThreadId, StringComparison.Ordinal)) break;
                PublishCodexGoal(null, method, payload, notification: true);
                break;

            case "thread/prediction/updated":
            {
                var sourceTurn = GetString(payload, "sourceTurnId");
                if (threadId is null || _activeTurnId is not null || sourceTurn is null || sourceTurn != _predictionTurnId) break;
                _predictionTurnId = null;
                var text = GetString(payload, "result", "type") == "completed" ? GetString(payload, "result", "text")?.Trim() : null;
                _emit(CreateEvent("agent.metadata.updated", sourceTurn, null, null, "codex.app-server.notification", method, payload,
                    e => e.AgentMetadataUpdated = new AppServerControlProviderAgentMetadataPayload { PromptSuggestion = text ?? string.Empty }));
                break;
            }

            case "turn/started":
            {
                _predictionTurnId = null;
                var turnId = ResolveTurnId(payload);
                _activeTurnId = turnId;
                _emit(CreateEvent("session.state.changed", turnId, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.SessionState = new AppServerControlProviderSessionStatePayload
                    {
                        State = "running",
                        StateLabel = "Running",
                        Reason = "Codex turn started."
                    };
                }));
                _emit(CreateEvent("turn.started", turnId, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.TurnStarted = new AppServerControlProviderTurnStartedPayload
                    {
                        Model = GetString(payload, "turn", "model"),
                        Effort = GetString(payload, "turn", "effort")
                    };
                }));
                break;
            }

            case "turn/completed":
            {
                var turnState = GetString(payload, "turn", "status") ?? "completed";
                var errorMessage = GetString(payload, "turn", "error", "message");
                var turnId = ResolveTurnId(payload);
                if (!string.IsNullOrWhiteSpace(turnId))
                {
                    _lastCompletedTurnId = turnId;
                }
                DiscardCodexPendingRequests(turnId);
                if (string.IsNullOrWhiteSpace(turnId) || string.Equals(_activeTurnId, turnId, StringComparison.Ordinal))
                {
                    _activeTurnId = null;
                }

                _emit(CreateEvent("turn.completed", turnId, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.TurnCompleted = new AppServerControlProviderTurnCompletedPayload
                    {
                        State = turnState,
                        StateLabel = HumanizeTurnState(turnState),
                        ErrorMessage = errorMessage
                    };
                }));
                _emit(CreateEvent("session.state.changed", turnId, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.SessionState = new AppServerControlProviderSessionStatePayload
                    {
                        State = string.Equals(turnState, "failed", StringComparison.OrdinalIgnoreCase) ? "error" : "ready",
                        StateLabel = string.Equals(turnState, "failed", StringComparison.OrdinalIgnoreCase) ? "Error" : "Ready",
                        Reason = errorMessage ?? $"Codex turn {turnState}."
                    };
                }));
                if (turnState == "completed" && turnId is not null && _activeTurnId is null && threadId is not null)
                {
                    _predictionTurnId = turnId;
                    if (!_predictionUnavailable) _ = RequestPredictionAsync(threadId, turnId);
                }
                if (_providerThreadId is { } goalThreadId) _ = RefreshCodexGoalAfterTurnAsync(goalThreadId);
                break;
            }

            case "turn/aborted":
            {
                var turnId = ResolveTurnId(payload);
                if (!string.IsNullOrWhiteSpace(turnId))
                {
                    _lastCompletedTurnId = turnId;
                }
                DiscardCodexPendingRequests(turnId);
                if (string.IsNullOrWhiteSpace(turnId) || string.Equals(_activeTurnId, turnId, StringComparison.Ordinal))
                {
                    _activeTurnId = null;
                }

                _emit(CreateEvent("turn.aborted", turnId, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.TurnCompleted = new AppServerControlProviderTurnCompletedPayload
                    {
                        State = "interrupted",
                        StateLabel = "Interrupted",
                        StopReason = GetString(payload, "reason") ?? GetString(payload, "message")
                    };
                }));
                _emit(CreateEvent("session.state.changed", turnId, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.SessionState = new AppServerControlProviderSessionStatePayload
                    {
                        State = "ready",
                        StateLabel = "Ready",
                        Reason = "Codex turn aborted."
                    };
                }));
                break;
            }

            case "turn/plan/updated":
            {
                var planText = BuildCodexPlanMarkdown(payload);
                if (!string.IsNullOrWhiteSpace(planText))
                {
                    _emit(CreateEvent("plan.completed", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                    {
                        appServerControlEvent.PlanCompleted = new AppServerControlProviderPlanCompletedPayload
                        {
                            PlanMarkdown = planText
                        };
                    }));
                }
                break;
            }

            case "turn/diff/updated":
            {
                var diff = GetString(payload, "unifiedDiff") ?? GetString(payload, "diff") ?? GetString(payload, "patch") ?? string.Empty;
                _emit(CreateEvent("diff.updated", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.DiffUpdated = new AppServerControlProviderDiffUpdatedPayload
                    {
                        UnifiedDiff = diff
                    };
                }));
                break;
            }

            case "item/fileChange/patchUpdated":
            {
                var diff = BuildCodexPatchUpdatedDiff(payload);
                if (!string.IsNullOrWhiteSpace(diff))
                {
                    _emit(CreateEvent("diff.updated", ResolveTurnId(payload), ResolveItemId(payload), null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                    {
                        appServerControlEvent.DiffUpdated = new AppServerControlProviderDiffUpdatedPayload
                        {
                            UnifiedDiff = diff
                        };
                    }));
                }

                _emit(CreateEvent("item.updated", ResolveTurnId(payload), ResolveItemId(payload), null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.Item = BuildCodexToolItemPayload(
                        "file_change",
                        "in_progress",
                        "File change updated",
                        payload);
                }));
                break;
            }

            case "serverRequest/resolved":
            {
                if (!TryEmitCodexServerRequestResolved(payload, method))
                {
                    _emit(CreateEvent("server.request.resolved", ResolveTurnId(payload), null, GetString(payload, "requestId"), "codex.app-server.notification", method, payload, appServerControlEvent =>
                    {
                        appServerControlEvent.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload
                        {
                            Message = "Codex resolved a server request.",
                            Detail = BuildCompactJsonDetail(payload)
                        };
                    }));
                }

                break;
            }

            case "item/agentMessage/delta":
                EmitContentDelta(method, payload, "assistant_text");
                break;

            case "item/reasoning/textDelta":
                EmitContentDelta(method, payload, "reasoning_text");
                break;

            case "item/reasoning/summaryTextDelta":
                EmitContentDelta(method, payload, "reasoning_summary_text");
                break;

            case "item/commandExecution/outputDelta":
                EmitContentDelta(method, payload, "command_output");
                break;

            case "item/fileChange/outputDelta":
                EmitContentDelta(method, payload, "file_change_output");
                break;

            case "command/exec/outputDelta":
            {
                EmitEncodedOutputDelta(method, payload, "command_output");
                break;
            }

            case "process/outputDelta":
            {
                EmitEncodedOutputDelta(method, payload, "process_output");
                break;
            }

            case "process/exited":
            {
                var processHandle = GetString(payload, "processHandle") ?? "process";
                var exitCode = GetLong(payload, "exitCode");
                _emit(CreateEvent("process.exited", ResolveTurnId(payload), processHandle, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.Item = BuildCodexToolItemPayload(
                        "command_execution",
                        exitCode is 0 or null ? "completed" : "failed",
                        exitCode is null ? "Process exited" : $"Process exited with code {exitCode.Value.ToString(CultureInfo.InvariantCulture)}",
                        payload);
                }));
                break;
            }

            case "item/plan/delta":
            {
                var delta = GetString(payload, "delta") ?? GetString(payload, "text") ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(delta))
                {
                    _emit(CreateEvent("plan.delta", ResolveTurnId(payload), ResolveItemId(payload), null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                    {
                        appServerControlEvent.PlanDelta = new AppServerControlProviderPlanDeltaPayload
                        {
                            Delta = delta
                        };
                    }));
                }
                break;
            }

            case "item/started":
            {
                var turnId = ResolveTurnId(payload);
                var itemId = ResolveItemId(payload);
                var itemType = NormalizeCodexItemType(GetString(payload, "item", "type") ?? GetString(payload, "type"));
                _emit(CreateEvent("item.started", turnId, itemId, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.Item = BuildCodexToolItemPayload(
                        itemType,
                        "in_progress",
                        $"{PrettifyToolKind(itemType)} started",
                        payload);
                }));
                break;
            }

            case "item/reasoning/summaryPartAdded":
            case "item/commandExecution/terminalInteraction":
            {
                var turnId = ResolveTurnId(payload);
                var itemId = ResolveItemId(payload);
                var itemType = method == "item/commandExecution/terminalInteraction"
                    ? "command_execution"
                    : NormalizeCodexItemType(GetString(payload, "item", "type") ?? GetString(payload, "type"));
                var detail = method == "item/commandExecution/terminalInteraction"
                    ? GetString(payload, "stdin") ?? BuildCodexItemDetail(payload)
                    : BuildCodexItemDetail(payload);
                _emit(CreateEvent("item.updated", turnId, itemId, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.Item = BuildCodexToolItemPayload(
                        itemType,
                        "in_progress",
                        method == "item/commandExecution/terminalInteraction"
                            ? "Command running"
                            : PrettifyToolKind(itemType),
                        payload,
                        detail);
                }));
                break;
            }

            case "item/mcpToolCall/progress":
            {
                var turnId = ResolveTurnId(payload);
                var itemId = ResolveItemId(payload) ?? GetString(payload, "toolUseId");
                if (string.IsNullOrWhiteSpace(itemId))
                {
                    break;
                }

                var itemType = NormalizeCodexItemType(
                    GetString(payload, "item", "type") ??
                    GetString(payload, "type") ??
                    "mcpToolCall");
                if (itemType == "user_message")
                {
                    break;
                }

                var title = GetString(payload, "toolName") ?? "MCP tool";
                var detail = GetString(payload, "summary") ?? BuildCodexItemDetail(payload);
                _emit(CreateEvent("item.updated", turnId, itemId, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.Item = BuildCodexToolItemPayload(
                        itemType,
                        "in_progress",
                        title,
                        payload,
                        detail);
                }));
                break;
            }

            case "codex/event/task_started":
            {
                var turnId = ResolveTurnId(payload);
                var taskId = ResolveCodexTaskId(payload) ?? turnId;
                if (string.IsNullOrWhiteSpace(taskId))
                {
                    break;
                }

                var taskType = GetString(payload, "msg", "collaboration_mode_kind");
                var detail = GetString(payload, "msg", "text")
                             ?? GetString(payload, "msg", "summary")
                             ?? GetString(payload, "msg", "last_agent_message")
                             ?? "Codex started a task.";
                EmitCodexTaskStarted(turnId, taskId, taskType, detail, method, payload);
                break;
            }

            case "codex/event/agent_reasoning":
            {
                var turnId = ResolveTurnId(payload);
                var taskId = ResolveCodexTaskId(payload) ?? turnId;
                var detail = GetString(payload, "msg", "text");
                if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(detail))
                {
                    break;
                }

                EmitCodexTaskProgress(
                    turnId,
                    taskId,
                    taskType: null,
                    description: detail,
                    summary: detail,
                    status: "in_progress",
                    method,
                    payload);
                break;
            }

            case "codex/event/background_terminal_wait":
            {
                var turnId = ResolveTurnId(payload);
                var taskId = ResolveCodexTaskId(payload) ?? turnId;
                var detail = GetString(payload, "msg", "text")
                             ?? GetString(payload, "msg", "summary")
                             ?? BuildCodexItemDetail(payload);
                if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(detail))
                {
                    break;
                }

                EmitCodexTaskProgress(
                    turnId,
                    taskId,
                    taskType: null,
                    description: detail,
                    summary: detail,
                    status: "waiting",
                    method,
                    payload,
                    lastToolName: ExtractBackgroundTerminalCommand(detail));
                break;
            }

            case "codex/event/task_complete":
            {
                var turnId = ResolveTurnId(payload);
                var taskId = ResolveCodexTaskId(payload) ?? turnId;
                var taskType = GetString(payload, "msg", "collaboration_mode_kind");
                var summary = GetString(payload, "msg", "last_agent_message")
                              ?? GetString(payload, "msg", "text")
                              ?? "Codex completed a task.";
                var status = NormalizeTaskCompletedStatus(
                    GetString(payload, "msg", "status") ??
                    GetString(payload, "status"));
                if (!string.IsNullOrWhiteSpace(taskId))
                {
                    EmitCodexTaskCompleted(turnId, taskId, taskType, status, summary, method, payload);
                }

                var proposedPlan = ExtractProposedPlanMarkdown(summary);
                if (!string.IsNullOrWhiteSpace(proposedPlan))
                {
                    _emit(CreateEvent("plan.completed", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
                    {
                        appServerControlEvent.PlanCompleted = new AppServerControlProviderPlanCompletedPayload
                        {
                            PlanMarkdown = proposedPlan,
                            IsProposal = true
                        };
                    }));
                }

                break;
            }

            case "codex/event/reasoning_content_delta":
            {
                var delta = GetString(payload, "msg", "delta");
                if (string.IsNullOrWhiteSpace(delta))
                {
                    break;
                }

                var streamKind = Traverse(payload, "msg", "summary_index") is JsonElement { ValueKind: JsonValueKind.Number }
                    ? "reasoning_summary_text"
                    : "reasoning_text";
                _emit(CreateEvent("content.delta", ResolveTurnId(payload), ResolveItemId(payload), null, "codex.eventmsg", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.ContentDelta = new AppServerControlProviderContentDeltaPayload
                    {
                        StreamKind = streamKind,
                        Delta = delta
                    };
                }));
                break;
            }

            case "item/completed":
            case "rawResponseItem/completed":
            {
                var turnId = ResolveTurnId(payload);
                var itemId = ResolveItemId(payload);
                var itemType = NormalizeCodexItemType(GetString(payload, "item", "type") ?? GetString(payload, "type"));
                if (itemType == "user_message")
                {
                        _emit(CreateEvent("item.completed", turnId, itemId, null, "codex.app-server.notification", method, payload,
                            e => e.Item = BuildCodexToolItemPayload(itemType, "completed", "User message", payload)));
                    break;
                }

                if (itemType == "plan")
                {
                    var detail = BuildCodexItemDetail(payload);
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        _emit(CreateEvent("plan.completed", turnId, itemId, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                        {
                            appServerControlEvent.PlanCompleted = new AppServerControlProviderPlanCompletedPayload
                            {
                                PlanMarkdown = detail,
                                IsProposal = true
                            };
                        }));
                    }

                    break;
                }

                var title = itemType is "assistant_message" or "agent_message"
                    ? "Assistant message"
                    : $"{PrettifyToolKind(itemType)} completed";
                _emit(CreateEvent("item.completed", turnId, itemId, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.Item = itemType is "assistant_message" or "agent_message"
                        ? new AppServerControlProviderItemPayload
                        {
                            ItemType = "assistant_message",
                            Status = "completed",
                            Title = title,
                            Detail = BuildCodexItemDetail(payload)
                        }
                        : BuildCodexToolItemPayload(itemType, "completed", title, payload);
                }));
                break;
            }

            case "model/rerouted":
            {
                var fromModel = GetString(payload, "fromModel") ?? "unknown";
                var toModel = GetString(payload, "toModel") ?? "unknown";
                var reason = GetString(payload, "reason");
                _emit(CreateEvent("model.rerouted", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = $"Codex rerouted the model from {fromModel} to {toModel}.",
                        Detail = reason
                    };
                }));
                break;
            }

            case "remoteControl/status/changed":
            {
                var status = GetString(payload, "status") ?? "unknown";
                var environmentId = GetString(payload, "environmentId");
                _emit(CreateEvent("remote-control.status.changed", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = $"Codex remote-control status: {status}.",
                        Detail = string.IsNullOrWhiteSpace(environmentId) ? null : $"Environment: {environmentId}"
                    };
                }));
                break;
            }

            case "warning":
            case "guardianWarning":
            {
                var message = GetString(payload, "message") ?? (method == "guardianWarning" ? "Codex guardian warning." : "Codex warning.");
                _emit(CreateEvent(method == "guardianWarning" ? "guardian.warning" : "runtime.warning", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = message,
                        Detail = GetString(payload, "detail")
                    };
                }));
                break;
            }

            case "model/verification":
            {
                _emit(CreateEvent("model.verification", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex model verification updated.",
                        Detail = BuildCompactJsonDetail(payload)
                    };
                }));
                break;
            }

            case "app/list/updated":
            {
                _emit(CreateEvent("app.list.updated", null, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex app list updated.",
                        Detail = BuildCompactJsonDetail(payload)
                    };
                }));
                break;
            }

            case "deprecationNotice":
            {
                _emit(CreateEvent("deprecation.notice", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = GetString(payload, "summary") ?? "Codex reported a deprecation notice.",
                        Detail = GetString(payload, "details")
                    };
                }));
                break;
            }

            case "configWarning":
            {
                _emit(CreateEvent("config.warning", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = GetString(payload, "summary") ?? "Codex reported a configuration warning.",
                        Detail = JoinNonEmpty(
                            GetString(payload, "details"),
                            GetString(payload, "path"))
                    };
                }));
                break;
            }

            case "account/updated":
            {
                _emit(CreateEvent("account.updated", null, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex account details updated.",
                        Detail = BuildCompactJsonDetail(payload)
                    };
                }));
                break;
            }

            case "account/rateLimits/updated":
            {
                UpdateCodexRateLimits(payload);
                _emit(CreateEvent("account.rate-limits.updated", null, null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.AgentMetadataUpdated = new AppServerControlProviderAgentMetadataPayload { Usage = _usage?.Clone() };
                    appServerControlEvent.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = "Codex rate limits updated.",
                        Detail = BuildCompactJsonDetail(payload)
                    };
                }));
                break;
            }

            case "mcpServer/oauthLogin/completed":
            {
                var success = GetBoolean(payload, "success");
                var name = GetString(payload, "name");
                var error = GetString(payload, "error");
                _emit(CreateEvent("mcp.oauth.completed", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = success ? "MCP sign-in completed." : "MCP sign-in failed.",
                        Detail = JoinNonEmpty(name, error)
                    };
                }));
                break;
            }

            case "mcpServer/startupStatus/updated":
            {
                var serverName = GetString(payload, "name") ?? "MCP server";
                var status = GetString(payload, "status");
                var error = GetScalarString(payload, "error")
                            ?? GetString(payload, "error", "message");
                var hasError = !string.IsNullOrWhiteSpace(error);
                _emit(CreateEvent(
                    hasError ? "agent.error" : "agent.state",
                    ResolveTurnId(payload),
                    null,
                    null,
                    "codex.app-server.notification",
                    method,
                    payload,
                    appServerControlEvent =>
                    {
                        var startupMessage = new AppServerControlProviderRuntimeMessagePayload
                        {
                            Message = BuildCodexMcpStartupStatusMessage(serverName, status, error),
                            Detail = hasError ? error : null
                        };
                        if (hasError)
                        {
                            appServerControlEvent.RuntimeMessage = startupMessage;
                        }
                        else
                        {
                            appServerControlEvent.RuntimeNoticeOnly = startupMessage;
                        }
                    }));
                break;
            }

            case "thread/realtime/started":
            case "thread/realtime/itemAdded":
            case "thread/realtime/transcript/delta":
            case "thread/realtime/transcript/done":
            case "thread/realtime/outputAudio/delta":
            case "thread/realtime/sdp":
            case "thread/realtime/error":
            case "thread/realtime/closed":
            {
                _emit(CreateEvent(MapRealtimeEventType(method), ResolveTurnId(payload), ResolveItemId(payload), null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = HumanizeRealtimeEvent(method),
                        Detail = BuildCompactJsonDetail(payload)
                    };
                }));
                break;
            }

            case "skills/changed":
                _emit(CreateEvent("agent.state", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload,
                    e => e.RuntimeNoticeOnly = new AppServerControlProviderRuntimeMessagePayload { Message = "Codex skills changed." }));
                break;

            case "account/login/completed":
            case "externalAgentConfig/import/completed":
            case "fs/changed":
            case "windows/worldWritableWarning":
            case "windowsSandbox/setupCompleted":
            case "hook/started":
            case "hook/completed":
            case "fuzzyFileSearch/sessionUpdated":
            case "fuzzyFileSearch/sessionCompleted":
            {
                _emit(CreateEvent(MapCodexRuntimeNoticeEventType(method), ResolveTurnId(payload), ResolveItemId(payload), null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = HumanizeCodexRuntimeNotice(method),
                        Detail = BuildCompactJsonDetail(payload)
                    };
                }));
                break;
            }

            case "error":
            {
                var message = GetString(payload, "error", "message") ?? "Codex runtime error";
                var willRetry = GetBoolean(payload, "willRetry");
                _emit(CreateEvent(willRetry ? "runtime.warning" : "runtime.error", ResolveTurnId(payload), null, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
                {
                    appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
                    {
                        Message = message,
                        Detail = willRetry ? "Codex reported that it will retry." : message
                    };
                }));
                break;
            }

            default:
                EmitUnknownCodexNotificationFallback(method, payload);
                break;
        }
    }

    private void EmitContentDelta(string method, JsonElement payload, string streamKind)
    {
        var delta = GetString(payload, "delta") ?? GetString(payload, "text") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(delta))
        {
            return;
        }

        _emit(CreateEvent("content.delta", ResolveTurnId(payload), ResolveItemId(payload), null, "codex.app-server.notification", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.ContentDelta = new AppServerControlProviderContentDeltaPayload
            {
                StreamKind = streamKind,
                Delta = delta
            };
        }));
    }

    private void EmitEncodedOutputDelta(string method, JsonElement payload, string streamKind)
    {
        var delta = DecodeBase64Utf8(GetString(payload, "deltaBase64"));
        if (string.IsNullOrWhiteSpace(delta))
        {
            return;
        }

        var processId = GetString(payload, "processId") ?? GetString(payload, "processHandle");
        _emit(CreateEvent("content.delta", ResolveTurnId(payload), processId, null, "codex.app-server.notification", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.ContentDelta = new AppServerControlProviderContentDeltaPayload
            {
                StreamKind = streamKind,
                Delta = delta
            };
        }));
    }

    private void EmitUnknownCodexNotificationFallback(string method, JsonElement payload)
    {
        _emit(CreateEvent(
            "item.updated",
            ResolveUnknownCodexTurnId(payload),
            null,
            null,
            method.StartsWith("codex/event/", StringComparison.Ordinal)
                ? "codex.eventmsg"
                : "codex.app-server.notification",
            method,
            payload,
            appServerControlEvent =>
            {
                appServerControlEvent.Item = new AppServerControlProviderItemPayload
                {
                    ItemType = "unknown_agent_message",
                    Status = "completed",
                    Title = "Unknown agent message",
                    Detail = BuildUnknownCodexFallbackDetail(method, payload)
                };
            }));
    }

    private string? ResolveUnknownCodexTurnId(JsonElement payload)
    {
        return ResolveTurnId(payload)
               ?? GetString(payload, "msg", "turn_id")
               ?? GetString(payload, "msg", "turnId");
    }

    private static string BuildUnknownCodexFallbackDetail(string method, JsonElement payload)
    {
        var rawPayload = BuildCompactJsonDetail(payload);
        return string.IsNullOrWhiteSpace(rawPayload)
            ? $"Method: {method}"
            : $"Method: {method}\n{rawPayload}";
    }

    private string? ResolveTurnId(JsonElement payload, string? fallbackTurnId = null)
    {
        return GetString(payload, "turnId")
               ?? GetString(payload, "turn", "id")
               ?? GetString(payload, "item", "turnId")
               ?? GetString(payload, "item", "turn", "id")
               ?? fallbackTurnId
               ?? _activeTurnId;
    }

    private static string? ResolveItemId(JsonElement payload)
    {
        return GetString(payload, "itemId")
               ?? GetString(payload, "item", "id");
    }

    private void EmitSessionState(string eventType, string state, string stateLabel, string? reason)
    {
        _emit(CreateEvent(eventType, null, null, null, "mtagenthost.codex", eventType, default, appServerControlEvent =>
        {
            appServerControlEvent.SessionState = new AppServerControlProviderSessionStatePayload
            {
                State = state,
                StateLabel = stateLabel,
                Reason = reason
            };
        }));
    }

    private void EmitRuntimeMessage(string eventType, string message, string? detail)
    {
        _emit(CreateEvent(eventType, _activeTurnId, null, null, "mtagenthost.codex", eventType, default, appServerControlEvent =>
        {
            appServerControlEvent.RuntimeMessage = new AppServerControlProviderRuntimeMessagePayload
            {
                Message = message,
                Detail = detail
            };
        }));
    }

    private void FlushCodexErrorBlock(List<string> blockLines)
    {
        if (blockLines.Count == 0)
        {
            return;
        }

        var eventType = ClassifyCodexStderrEventType(blockLines);
        var message = BuildCodexStderrBlockMessage(blockLines);
        blockLines.Clear();
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        EmitRuntimeMessage(eventType, message, null);
    }

    private static bool IsCodexStderrSeverityHeader(string line)
    {
        return line.Trim() switch
        {
            "ERROR" or "WARNING" or "WARN" or "INFO" => true,
            _ => false
        };
    }

    private static string ClassifyCodexStderrEventType(IReadOnlyList<string> blockLines)
    {
        foreach (var line in blockLines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            return trimmed switch
            {
                "ERROR" => "agent.error",
                "WARN" or "WARNING" => "runtime.warning",
                _ when trimmed.Contains("error", StringComparison.OrdinalIgnoreCase) => "agent.error",
                _ => "runtime.warning"
            };
        }

        return "runtime.warning";
    }

    private static string BuildCodexStderrBlockMessage(IReadOnlyList<string> blockLines)
    {
        var normalized = blockLines.ToList();
        while (normalized.Count > 0 && string.IsNullOrWhiteSpace(normalized[0]))
        {
            normalized.RemoveAt(0);
        }

        while (normalized.Count > 0 && string.IsNullOrWhiteSpace(normalized[^1]))
        {
            normalized.RemoveAt(normalized.Count - 1);
        }

        if (normalized.Count > 0 && IsCodexStderrSeverityHeader(normalized[0]))
        {
            normalized.RemoveAt(0);
            while (normalized.Count > 0 && string.IsNullOrWhiteSpace(normalized[0]))
            {
                normalized.RemoveAt(0);
            }
        }

        if (normalized.Count == 0)
        {
            normalized = blockLines
                .Where(static line => !string.IsNullOrWhiteSpace(line))
                .ToList();
        }

        return string.Join("\n", normalized);
    }

    private static string BuildCodexMcpStartupStatusMessage(
        string serverName,
        string? status,
        string? error)
    {
        var name = string.IsNullOrWhiteSpace(serverName) ? "MCP server" : serverName.Trim();
        if (!string.IsNullOrWhiteSpace(error))
        {
            return string.IsNullOrWhiteSpace(status)
                ? string.Create(CultureInfo.InvariantCulture, $"{name} reported a startup error.")
                : string.Create(CultureInfo.InvariantCulture, $"{name} {status.Trim()}.");
        }

        if (string.IsNullOrWhiteSpace(status))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{name} updated its startup status.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{name} {status.Trim()}.");
    }

    private AppServerControlProviderEvent CreateEvent(
        string type,
        string? turnId,
        string? itemId,
        string? requestId,
        string rawSource,
        string? rawMethod,
        JsonElement payload,
        Action<AppServerControlProviderEvent> configure)
    {
        var nextSequence = Interlocked.Increment(ref _sequence);
        var appServerControlEvent = new AppServerControlProviderEvent
        {
            Sequence = nextSequence,
            EventId = "appServerControl-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            SessionId = _sessionId ?? string.Empty,
            Provider = Provider,
            ThreadId = _providerThreadId ?? _sessionId ?? string.Empty,
            TurnId = turnId,
            ItemId = itemId,
            RequestId = requestId,
            CreatedAt = DateTimeOffset.UtcNow,
            Type = type,
            Raw = new AppServerControlProviderEventRaw
            {
                Source = rawSource,
                Method = rawMethod,
                PayloadOmitted = payload.ValueKind != JsonValueKind.Undefined
            }
        };

        configure(appServerControlEvent);
        return appServerControlEvent;
    }

    private void EnsureAttached()
    {
        if (!HasActiveTransport() || string.IsNullOrWhiteSpace(_providerThreadId))
        {
            throw new InvalidOperationException("Codex App Server Controller runtime is not attached.");
        }
    }

    private async Task RequestPredictionAsync(string threadId, string turnId)
    {
        try
        {
            // Optional experimental RPC. The result arrives separately on the notification reader.
            await SendCodexRequestAsync("thread/prediction/request", id => BuildJsonString(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("id", id);
                writer.WriteString("method", "thread/prediction/request");
                writer.WriteStartObject("params");
                writer.WriteString("threadId", threadId);
                writer.WriteString("sourceTurnId", turnId);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }), _shutdown.Token, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or WebSocketException)
        {
            // A missing method or disconnected runtime must never fail a completed turn.
        }
    }

    private async Task<JsonElement> SendCodexRequestAsync(
        string method,
        Func<string, string> messageFactory,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextRequestId).ToString(CultureInfo.InvariantCulture);
        var pending = new TaskCompletionSource<JsonRpcReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = pending;

        await WriteCodexMessageAsync(messageFactory(id), ct).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        await using var timeoutRegistration = timeoutCts.Token.Register(() => pending.TrySetCanceled(timeoutCts.Token));
        try
        {
            var reply = await pending.Task.ConfigureAwait(false);
            if (reply.IsError)
            {
                if (reply.MethodNotFound && method == "thread/prediction/request") _predictionUnavailable = true;
                throw new InvalidOperationException(reply.ErrorMessage ?? $"{method} failed.");
            }

            return reply.Payload;
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    private async Task WriteCodexMessageAsync(string payload, CancellationToken ct)
    {
        await _codexWriteGate.WaitAsync(ct).ConfigureAwait(false);
        try { await WriteCodexMessageCoreAsync(payload, ct).ConfigureAwait(false); }
        finally { _codexWriteGate.Release(); }
    }

    private async Task WriteCodexMessageCoreAsync(string payload, CancellationToken ct)
    {
        EnsureAttachedOrStarting();
        if (_webSocket is not null)
        {
            var bytes = Utf8NoBom.GetBytes(payload);
            await _webSocket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            return;
        }

        await _input!.WriteLineAsync(payload.AsMemory(), ct).ConfigureAwait(false);
        await _input.FlushAsync(ct).ConfigureAwait(false);
    }

    private void EnsureAttachedOrStarting()
    {
        if (!HasActiveTransport())
        {
            throw new InvalidOperationException("Codex App Server Controller runtime is not attached.");
        }
    }

    private async Task DisposeProcessAsync()
    {
        try
        {
            if (_webSocket is not null)
            {
                try
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "detach", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                _webSocket.Dispose();
            }

            if (_process is { HasExited: false } process)
            {
                // Transfer ownership before killing: prepared replacement already revoked this backend.
                using var ownedProcess = Interlocked.Exchange(ref _process, null);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }

        DisposeOwnedProcessHandles();
        DisposeOwnedWebSocket();
        _readerTask = null;
        _errorTask = null;
        _remoteEndpoint = null;
    }

    private bool HasActiveTransport()
    {
        return _webSocket is { State: WebSocketState.Open } ||
               (_process is { HasExited: false } && _input is not null);
    }

    private void AttachOwnedWebSocket(ClientWebSocket webSocket)
    {
        try { _webSocket?.Dispose(); } catch { }
        _webSocket = null;
        _webSocket = webSocket;
    }

    private void DisposeOwnedWebSocket()
    {
        try { _webSocket?.Dispose(); } catch { }
        _webSocket = null;
    }

    private void AttachOwnedProcess(Process process)
    {
        try { _input?.Dispose(); } catch { }
        try { _output?.Dispose(); } catch { }
        try { _error?.Dispose(); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
        _input = null;
        _output = null;
        _error = null;
        _process = process;
        _output = process.StandardOutput;
        _error = process.StandardError;
        _input = process.StandardInput;
    }

    private void DisposeOwnedProcessHandles()
    {
        try { _input?.Dispose(); } catch { }
        try { _output?.Dispose(); } catch { }
        try { _error?.Dispose(); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
        _input = null;
        _output = null;
        _error = null;
    }

    private bool IsAttachSatisfied(SessionAgentAttachPoint? attachPoint, string? resumeThreadId)
    {
        if (!string.IsNullOrEmpty(resumeThreadId) && !string.Equals(resumeThreadId, _providerThreadId, StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(_providerThreadId))
        {
            return false;
        }

        if (attachPoint is not null)
        {
            return _webSocket is { State: WebSocketState.Open } &&
                   string.Equals(_remoteEndpoint, attachPoint.Endpoint, StringComparison.OrdinalIgnoreCase);
        }

        return _process is { HasExited: false } && _input is not null;
    }

    private async Task ConnectRemoteAsync(SessionAgentAttachPoint attachPoint, CancellationToken ct)
    {
        if (!string.Equals(attachPoint.Provider, Provider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Codex runtime cannot attach provider '{attachPoint.Provider}'.");
        }

        if (!string.Equals(attachPoint.TransportKind, SessionAgentAttachPoint.CodexAppServerWebSocketTransport, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported Codex attach transport '{attachPoint.TransportKind}'.");
        }

        if (!Uri.TryCreate(attachPoint.Endpoint, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeWs && endpoint.Scheme != Uri.UriSchemeWss))
        {
            throw new InvalidOperationException("Codex websocket attach endpoint is invalid.");
        }

        var webSocket = new ClientWebSocket();
        await webSocket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
        AttachOwnedWebSocket(webSocket);
    }

    private void StartSpawnedProcess(string binaryPath, string workingDirectory, string? userProfileDirectory)
    {
        var process = new Process
        {
            StartInfo = CreateCodexAppServerStartInfo(binaryPath, workingDirectory, userProfileDirectory),
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("Codex app-server could not be started.");
        }

        AttachOwnedProcess(process);
        process.Exited += (_, _) =>
        {
            if (!ReferenceEquals(_process, process)) return;
            EmitRuntimeMessage(
                "session.exited",
                "Codex App Server Controller runtime exited.",
                $"Exit code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
        };
    }

    private async Task<(JsonElement ThreadResult, string? ProviderThreadId, bool ResumedExistingThread)> OpenThreadAsync(
        AppServerControlAttachRuntimeRequest attach,
        AppServerControlQuickSettingsSummary quickSettings,
        CancellationToken ct)
    {
        var resumeThreadId = attach.ResumeThreadId;
        if (string.IsNullOrWhiteSpace(resumeThreadId) && attach.AttachPoint?.SharedRuntime == true)
        {
            resumeThreadId = await TryResolvePreferredLoadedThreadIdAsync(ct).ConfigureAwait(false);
        }

        JsonElement threadResult;
        bool resumedExistingThread;
        if (!string.IsNullOrWhiteSpace(resumeThreadId))
        {
            threadResult = await SendCodexRequestAsync(
                "thread/resume",
                id => BuildCodexThreadResumeRequest(id, resumeThreadId, attach.WorkingDirectory, quickSettings.PermissionMode, attach.McpServer),
                ct).ConfigureAwait(false);
            resumedExistingThread = true;
        }
        else
        {
            threadResult = await SendCodexRequestAsync(
                "thread/start",
                id => BuildCodexThreadStartRequest(id, attach.WorkingDirectory, quickSettings.PermissionMode, attach.McpServer),
                ct).ConfigureAwait(false);
            resumedExistingThread = false;
        }

        var providerThreadId = GetString(threadResult, "thread", "id") ?? GetString(threadResult, "threadId");
        if (!string.IsNullOrEmpty(providerThreadId))
            threadResult = await EnsureMcpBindingAsync(attach, threadResult, providerThreadId, quickSettings.PermissionMode, ct).ConfigureAwait(false);
        return (threadResult, providerThreadId, resumedExistingThread);
    }

    private async Task TryRefreshModelCatalogAsync(CancellationToken ct)
    {
        try
        {
            var pageCount = 0;
            var modelOptions = new List<AppServerControlQuickSettingsOption>();
            var seenModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var result = await SendCodexRequestAsync(
                    "model/list",
                    id => BuildCodexModelListRequest(id, cursor),
                    ct,
                    TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                pageCount++;
                foreach (var option in ReadCodexModelOptions(result))
                {
                    if (seenModels.Add(option.Value))
                    {
                        modelOptions.Add(option);
                    }
                }

                cursor = AppServerControlQuickSettings.NormalizeOptionalValue(GetString(result, "nextCursor"));
            }
            while (cursor is not null && seenCursors.Add(cursor) && pageCount < 100);

            if (modelOptions.Count == 0)
            {
                return;
            }

            _quickSettings.ModelOptions = modelOptions;
            var defaultModel = modelOptions.FirstOrDefault(static option => option.IsDefault)?.Value;
            _quickSettings.Model ??= defaultModel;
            SyncCodexEffortOptions();
        }
        catch
        {
            // Codex may run older app-server builds. Keep the current model usable without
            // presenting a stale hard-coded catalog as provider truth.
        }
    }

    private void SyncCodexEffortOptions()
    {
        var selected = _quickSettings.ModelOptions.FirstOrDefault(option =>
            string.Equals(option.Value, _quickSettings.Model, StringComparison.OrdinalIgnoreCase));
        _quickSettings.EffortOptions = AppServerControlQuickSettings.CloneOptions(selected?.EffortOptions);
    }

    private static List<AppServerControlQuickSettingsOption> ReadCodexModelOptions(JsonElement result)
    {
        if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var options = new List<AppServerControlQuickSettingsOption>();
        using (var models = data.EnumerateArray())
        {
            while (models.MoveNext())
            {
                var model = models.Current;
                var value = GetString(model, "id") ?? GetString(model, "model");
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                if (GetBoolean(model, "hidden") == true)
                {
                    continue;
                }

                var canonicalValue = value.Trim().ToLowerInvariant();
                var label = GetString(model, "displayName") ?? GetString(model, "name") ?? canonicalValue;
                var description = GetString(model, "description") ?? GetString(model, "shortDescription");
                if (options.Any(existing => string.Equals(existing.Value, canonicalValue, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                options.Add(new AppServerControlQuickSettingsOption
                {
                    Value = canonicalValue,
                    Label = string.IsNullOrWhiteSpace(label) ? canonicalValue : label.Trim(),
                    Description = AppServerControlQuickSettings.NormalizeOptionalValue(description),
                    Hidden = false,
                    IsDefault = GetBoolean(model, "isDefault") == true,
                    EffortOptions = ReadCodexEffortOptions(model)
                });
            }
        }

        return options;
    }

    private static List<AppServerControlQuickSettingsOption> ReadCodexEffortOptions(JsonElement model)
    {
        if (!model.TryGetProperty("supportedReasoningEfforts", out var efforts) ||
            efforts.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var options = new List<AppServerControlQuickSettingsOption>();
        using (var effortItems = efforts.EnumerateArray())
        {
            while (effortItems.MoveNext())
            {
                var effort = effortItems.Current;
                var value = GetString(effort, "reasoningEffort") ?? GetString(effort, "value");
                if (string.IsNullOrWhiteSpace(value) ||
                    options.Any(existing => string.Equals(existing.Value, value, StringComparison.Ordinal)))
                {
                    continue;
                }

                options.Add(new AppServerControlQuickSettingsOption
                {
                    Value = value.Trim(),
                    Label = HumanizeReasoningEffort(value),
                    Description = AppServerControlQuickSettings.NormalizeOptionalValue(GetString(effort, "description"))
                });
            }
        }

        return options;
    }

    private async Task<string?> TryResolvePreferredLoadedThreadIdAsync(CancellationToken ct)
    {
        var result = await SendCodexRequestAsync(
            "thread/loaded/list",
            BuildCodexThreadLoadedListRequest,
            ct).ConfigureAwait(false);
        if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var threadIds = new List<string>(capacity: 2);
        using (var threadItems = data.EnumerateArray())
        {
            while (threadItems.MoveNext() && threadIds.Count < 2)
            {
                var element = threadItems.Current;
                if (element.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    threadIds.Add(value);
                }
            }
        }

        if (threadIds.Count > 1)
        {
            EmitRuntimeMessage(
                "runtime.warning",
                "Multiple loaded Codex threads were found on the attached app-server.",
                "App Server Controller is resuming the first loaded thread because the terminal session did not expose a specific thread id.");
        }

        return threadIds.FirstOrDefault();
    }

    private static async Task<string?> ReadWebSocketMessageAsync(ClientWebSocket webSocket, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await webSocket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (result.Count > 0)
                {
                    await message.WriteAsync(buffer.AsMemory(0, result.Count), ct).ConfigureAwait(false);
                }

                if (result.EndOfMessage)
                {
                    break;
                }
            }

            return Utf8NoBom.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static HostCommandOutcome Accepted(
        string commandId,
        string sessionId,
        AppServerControlCommandAcceptedResponse? accepted = null,
        IReadOnlyList<AppServerControlProviderEvent>? events = null)
    {
        return new HostCommandOutcome
        {
            Result = new AppServerControlHostCommandResultEnvelope
            {
                CommandId = commandId,
                SessionId = sessionId,
                Status = "accepted",
                Accepted = accepted ?? new AppServerControlCommandAcceptedResponse
                {
                    SessionId = sessionId,
                    Status = "accepted"
                }
            },
            Events = events ?? []
        };
    }

    internal static ProcessStartInfo CreateCodexAppServerStartInfo(
        string binaryPath, string workingDirectory, string? userProfileDirectory)
    {
        var startInfo = CreateProcessStartInfo(binaryPath, BuildCodexAppServerArguments(), workingDirectory);
        AppServerControlProviderRuntimeConfiguration.ApplyUserProfileEnvironment(startInfo, userProfileDirectory);
        AppServerControlProviderRuntimeConfiguration.ApplyEnvironmentVariables(startInfo, "codex");
        return startInfo;
    }

    internal static string BuildCodexInitializeRequest(string id)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "initialize");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WritePropertyName("clientInfo");
            writer.WriteStartObject();
            writer.WriteString("name", "midterm");
            writer.WriteString("title", "tlbx App Server Controller");
            writer.WriteString("version", "dev");
            writer.WriteEndObject();
            writer.WritePropertyName("capabilities");
            writer.WriteStartObject();
            writer.WriteBoolean("experimentalApi", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    internal static string BuildCodexInitializedNotification()
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", "initialized");
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexModelListRequest(string id, string? cursor = null)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "model/list");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteBoolean("includeHidden", false);
            if (!string.IsNullOrWhiteSpace(cursor))
            {
                writer.WriteString("cursor", cursor);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexThreadStartRequest(string id, string cwd, string permissionMode, AppServerControlMcpServer? mcpServer = null)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "thread/start");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("cwd", cwd);
            writer.WriteString("approvalPolicy", ResolveCodexApprovalPolicy(permissionMode));
            writer.WriteString("sandbox", ResolveCodexSandbox(permissionMode));
            writer.WriteBoolean("experimentalRawEvents", false);
            writer.WriteBoolean("persistExtendedHistory", false);
            AppServerControlMcpConfiguration.WriteCodex(writer, mcpServer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexThreadResumeRequest(
        string id,
        string threadId,
        string cwd,
        string permissionMode,
        AppServerControlMcpServer? mcpServer = null)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "thread/resume");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("threadId", threadId);
            writer.WriteString("cwd", cwd);
            writer.WriteString("approvalPolicy", ResolveCodexApprovalPolicy(permissionMode));
            writer.WriteString("sandbox", ResolveCodexSandbox(permissionMode));
            writer.WriteBoolean("persistExtendedHistory", false);
            writer.WriteBoolean("excludeTurns", true);
            AppServerControlMcpConfiguration.WriteCodex(writer, mcpServer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexThreadLoadedListRequest(string id)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "thread/loaded/list");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteNumber("limit", 8);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexTurnStartRequest(
        string id,
        string threadId,
        IReadOnlyList<CodexTurnInputEntry> input,
        string? model = null,
        string? effort = null,
        string? fastMode = null,
        string? planMode = null,
        string? permissionMode = null)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "turn/start");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("threadId", threadId);
            if (permissionMode is not null)
            {
                // Native turn overrides preserve loaded MCP connections and also
                // work before Codex has persisted the first conversation rollout.
                writer.WriteString("approvalPolicy", ResolveCodexApprovalPolicy(permissionMode));
                writer.WriteStartObject("sandboxPolicy");
                writer.WriteString("type", AppServerControlQuickSettings.NormalizePermissionMode(permissionMode)
                    == AppServerControlQuickSettings.PermissionModeAuto ? "dangerFullAccess" : "workspaceWrite");
                writer.WriteEndObject();
            }
            writer.WritePropertyName("input");
            writer.WriteStartArray();
            foreach (var entry in input)
            {
                writer.WriteStartObject();
                writer.WriteString("type", entry.Type);
                if (string.Equals(entry.Type, "image", StringComparison.Ordinal))
                {
                    writer.WriteString("url", entry.Url);
                }
                else
                {
                    writer.WriteString("text", entry.Text);
                    writer.WritePropertyName("text_elements");
                    writer.WriteStartArray();
                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (!string.IsNullOrWhiteSpace(model))
            {
                writer.WriteString("model", model);
            }

            if (!string.IsNullOrWhiteSpace(effort))
            {
                writer.WriteString("effort", effort);
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                writer.WriteStartObject("collaborationMode");
                writer.WriteString("mode", AppServerControlQuickSettings.NormalizePlanMode(planMode) == AppServerControlQuickSettings.PlanModeOn
                    ? "plan" : "default");
                writer.WriteStartObject("settings");
                writer.WriteString("model", model);
                writer.WriteString("reasoning_effort", effort);
                writer.WriteNull("developer_instructions");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            else if (AppServerControlQuickSettings.NormalizePlanMode(planMode) == AppServerControlQuickSettings.PlanModeOn)
            {
                throw new InvalidOperationException("Select a Codex model before enabling native plan mode.");
            }

            if (string.Equals(
                    AppServerControlQuickSettings.NormalizeFastMode(fastMode),
                    AppServerControlQuickSettings.FastModeOn,
                    StringComparison.Ordinal))
            {
                writer.WriteString("serviceTier", "fast");
            }
            else
            {
                writer.WriteNull("serviceTier");
            }

            WriteCodexRuntimeContext(writer, model, effort);

            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static void WriteCodexRuntimeContext(Utf8JsonWriter writer, string? model, string? effort)
    {
        var selectedModel = AppServerControlQuickSettings.NormalizeOptionalValue(model);
        var selectedEffort = AppServerControlQuickSettings.NormalizeOptionalValue(effort);
        if (selectedModel is null && selectedEffort is null)
        {
            return;
        }

        writer.WritePropertyName("additionalContext");
        writer.WriteStartObject();
        writer.WritePropertyName(TlbxRuntimeContextKey);
        writer.WriteStartObject();
        writer.WriteString("kind", "application");
        writer.WriteString(
            "value",
            BuildCodexRuntimeContextValue(selectedModel, selectedEffort));
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string BuildCodexRuntimeContextValue(string? model, string? effort)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("source", "tlbx-agent-controller");
            writer.WriteString("authority", "current-turn-selection");
            if (model is not null)
            {
                writer.WriteString("selectedModel", model);
            }

            if (effort is not null)
            {
                writer.WriteString("selectedReasoningEffort", effort);
            }

            writer.WriteString(
                "guidance",
                "When asked about the active model or effort, use this turn selection instead of process arguments, environment defaults, or global tlbx settings.");
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexTurnInterruptRequest(string id, string threadId, string turnId)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "turn/interrupt");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("threadId", threadId);
            writer.WriteString("turnId", turnId);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexTurnSteerRequest(
        string id,
        string threadId,
        string expectedTurnId,
        IReadOnlyList<CodexTurnInputEntry> input)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "turn/steer");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("threadId", threadId);
            writer.WriteString("expectedTurnId", expectedTurnId);
            writer.WritePropertyName("input");
            writer.WriteStartArray();
            foreach (var entry in input)
            {
                writer.WriteStartObject();
                writer.WriteString("type", entry.Type);
                if (string.Equals(entry.Type, "image", StringComparison.Ordinal))
                {
                    writer.WriteString("url", entry.Url);
                }
                else
                {
                    writer.WriteString("text", entry.Text);
                    writer.WritePropertyName("text_elements");
                    writer.WriteStartArray();
                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexThreadCompactRequest(string id, string threadId)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            writer.WriteString("method", "thread/compact/start");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("threadId", threadId);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexUserInputResponse(
        JsonElement jsonRpcId,
        IReadOnlyDictionary<string, CodexQuestionAnswer> answers)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            jsonRpcId.WriteTo(writer);
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            writer.WritePropertyName("answers");
            writer.WriteStartObject();
            foreach (var pair in answers)
            {
                writer.WritePropertyName(pair.Key);
                writer.WriteStartObject();
                writer.WritePropertyName("answers");
                writer.WriteStartArray();
                foreach (var answer in pair.Value.Answers)
                {
                    writer.WriteStringValue(answer);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexApprovalResponse(PendingCodexApproval pending, string decision)
    {
        return string.Equals(pending.RequestType, "permissions_approval", StringComparison.Ordinal)
            ? BuildCodexPermissionApprovalResponse(pending.JsonRpcId, decision, pending.Payload)
            : BuildCodexReviewDecisionResponse(pending.JsonRpcId, decision);
    }

    private static string BuildCodexReviewDecisionResponse(JsonElement jsonRpcId, string decision)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            jsonRpcId.WriteTo(writer);
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            writer.WriteString("decision", decision);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexPermissionApprovalResponse(JsonElement jsonRpcId, string decision, JsonElement payload)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            jsonRpcId.WriteTo(writer);
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            writer.WritePropertyName("permissions");
            if (decision is "accept" or "acceptForSession" &&
                payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("permissions", out var permissions) &&
                permissions.ValueKind == JsonValueKind.Object)
            {
                permissions.WriteTo(writer);
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }

            writer.WriteString("scope", decision == "acceptForSession" ? "session" : "turn");
            writer.WriteBoolean("strictAutoReview", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string BuildCodexUnsupportedRequestResponse(JsonElement jsonRpcId, string method)
    {
        return BuildJsonString(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            jsonRpcId.WriteTo(writer);
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", -32601);
            writer.WriteString("message", $"Unsupported Codex server request: {method}");
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static async Task<List<CodexTurnInputEntry>> CreateCodexTurnInputAsync(
        AppServerControlTurnRequest request,
        CancellationToken ct)
    {
        var fileReferences = new List<string>();
        var imageEntries = new List<CodexTurnInputEntry>();

        foreach (var attachment in request.Attachments)
        {
            if (string.IsNullOrWhiteSpace(attachment.Path))
            {
                continue;
            }

            if (!File.Exists(attachment.Path))
            {
                throw new InvalidOperationException($"App Server Controller attachment does not exist: {attachment.Path}");
            }

            if (string.Equals(attachment.Kind, "image", StringComparison.OrdinalIgnoreCase))
            {
                var fileInfo = new FileInfo(attachment.Path);
                if (fileInfo.Length > MaxInlineImageBytes)
                {
                    throw new InvalidOperationException($"App Server Controller image attachment exceeds {MaxInlineImageBytes.ToString(CultureInfo.InvariantCulture)} bytes: {attachment.Path}");
                }

                var bytes = await File.ReadAllBytesAsync(attachment.Path, ct).ConfigureAwait(false);
                imageEntries.Add(new CodexTurnInputEntry
                {
                    Type = "image",
                    Url = $"data:{ResolveAttachmentMimeType(attachment)};base64,{Convert.ToBase64String(bytes)}"
                });
                continue;
            }

            fileReferences.Add(attachment.Path);
        }

        var input = CreateCodexTurnInput(request.Text, fileReferences);
        input.AddRange(imageEntries);
        return input;
    }

    private static List<CodexTurnInputEntry> CreateCodexTurnInput(
        string? text,
        IReadOnlyList<string> fileReferences)
    {
        var effectiveText = text ?? string.Empty;
        if (fileReferences.Count > 0)
        {
            var fileReferenceBlock = new StringBuilder();
            fileReferenceBlock.AppendLine(fileReferences.Count == 1 ? "Attached file:" : $"Attached files ({fileReferences.Count.ToString(CultureInfo.InvariantCulture)}):");
            foreach (var fileReference in fileReferences)
            {
                fileReferenceBlock.Append("- ");
                fileReferenceBlock.AppendLine(fileReference);
            }

            effectiveText = string.IsNullOrWhiteSpace(effectiveText)
                ? fileReferenceBlock.ToString().Trim()
                : effectiveText + Environment.NewLine + Environment.NewLine + fileReferenceBlock.ToString().Trim();
        }

        var input = new List<CodexTurnInputEntry>();
        if (!string.IsNullOrWhiteSpace(effectiveText))
        {
            input.Add(new CodexTurnInputEntry
            {
                Type = "text",
                Text = effectiveText.Trim()
            });
        }

        return input;
    }

    private AppServerControlQuickSettingsSummary CreateDefaultQuickSettings()
    {
        var defaultPermissionMode = AppServerControlProviderRuntimeConfiguration.GetCodexYoloDefault()
            ? AppServerControlQuickSettings.PermissionModeAuto
            : AppServerControlQuickSettings.PermissionModeManual;
        return AppServerControlQuickSettings.CreateSummary(
            AppServerControlProviderRuntimeConfiguration.GetCodexDefaultModel(),
            "medium",
            AppServerControlQuickSettings.PlanModeOff,
            defaultPermissionMode,
            defaultPermissionMode,
            AppServerControlQuickSettings.FastModeOff);
    }

    private AppServerControlQuickSettingsSummary ResolveRequestedQuickSettings(AppServerControlTurnRequest request)
    {
        var defaultPermissionMode = AppServerControlProviderRuntimeConfiguration.GetCodexYoloDefault()
            ? AppServerControlQuickSettings.PermissionModeAuto
            : AppServerControlQuickSettings.PermissionModeManual;
        var quickSettings = AppServerControlQuickSettings.CreateSummary(
            AppServerControlQuickSettings.NormalizeOptionalValue(request.Model) ??
            _quickSettings.Model ??
            AppServerControlProviderRuntimeConfiguration.GetCodexDefaultModel(),
            AppServerControlQuickSettings.NormalizeOptionalValue(request.Effort) ??
            _quickSettings.Effort ??
            (_hasConfiguredThreadDefaults ? null : "medium"),
            request.PlanMode ?? _quickSettings.PlanMode,
            request.PermissionMode ?? _quickSettings.PermissionMode,
            defaultPermissionMode,
            request.FastMode ?? _quickSettings.FastMode);
        quickSettings.ModelOptions = AppServerControlQuickSettings.CloneOptions(_quickSettings.ModelOptions);
        quickSettings.EffortOptions = AppServerControlQuickSettings.CloneOptions(_quickSettings.EffortOptions);
        return quickSettings;
    }

    private AppServerControlProviderEvent CreateQuickSettingsUpdatedEvent(
        AppServerControlQuickSettingsSummary quickSettings,
        string source,
        string? method,
        object? payload)
    {
        return CreateEvent("quick-settings.updated", null, null, null, source, method, default, appServerControlEvent =>
        {
            appServerControlEvent.QuickSettingsUpdated = AppServerControlQuickSettings.ToPayload(quickSettings);
            appServerControlEvent.Raw!.PayloadOmitted = payload is not null;
        });
    }

    private static string ResolveCodexApprovalPolicy(string permissionMode)
    {
        return string.Equals(
            AppServerControlQuickSettings.NormalizePermissionMode(permissionMode),
            AppServerControlQuickSettings.PermissionModeAuto,
            StringComparison.Ordinal)
            ? "never"
            : "on-request";
    }

    private static string ResolveCodexSandbox(string permissionMode)
    {
        return string.Equals(
            AppServerControlQuickSettings.NormalizePermissionMode(permissionMode),
            AppServerControlQuickSettings.PermissionModeAuto,
            StringComparison.Ordinal)
            ? "danger-full-access"
            : "workspace-write";
    }

    private static string ResolveAttachmentMimeType(AppServerControlAttachmentReference attachment)
    {
        if (!string.IsNullOrWhiteSpace(attachment.MimeType))
        {
            return attachment.MimeType;
        }

        return Path.GetExtension(attachment.Path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".tif" or ".tiff" => "image/tiff",
            ".heic" => "image/heic",
            ".heif" => "image/heif",
            ".avif" => "image/avif",
            _ => "application/octet-stream"
        };
    }

    private static IReadOnlyDictionary<string, CodexQuestionAnswer> ToCodexQuestionAnswers(
        PendingCodexUserInput pending,
        IReadOnlyList<AppServerControlAnsweredQuestion> answers)
    {
        var answerMap = answers
            .Where(static answer => !string.IsNullOrWhiteSpace(answer.QuestionId))
            .ToDictionary(
                static answer => answer.QuestionId,
                answer => new CodexQuestionAnswer
                {
                    Answers = answer.Answers.Where(static value => !string.IsNullOrWhiteSpace(value)).ToList()
                },
                StringComparer.Ordinal);

        if (pending.QuestionIds.Count == 0)
        {
            if (answerMap.Count == 0)
            {
                throw new InvalidOperationException("App Server Controller user-input response must include at least one answer.");
            }

            return answerMap;
        }

        var resolvedAnswers = new Dictionary<string, CodexQuestionAnswer>(StringComparer.Ordinal);
        foreach (var questionId in pending.QuestionIds)
        {
            if (!answerMap.TryGetValue(questionId, out var answer) || answer.Answers.Count == 0)
            {
                throw new InvalidOperationException($"Missing answer for App Server Controller question '{questionId}'.");
            }

            var question = pending.Questions.FirstOrDefault(item => item.Id == questionId);
            if (question is not null && ((!question.MultiSelect && answer.Answers.Count != 1) ||
                (question.Options.Count > 0 && !question.AllowCustomAnswer && answer.Answers.Any(value => !question.Options.Any(option => option.Label == value)))))
                throw new InvalidOperationException($"Answer does not match native Codex question '{questionId}'.");
            resolvedAnswers[questionId] = answer;
        }

        return resolvedAnswers;
    }

    private static string NormalizeApprovalDecision(string? decision)
    {
        var normalized = (decision ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            throw new InvalidOperationException("App Server Controller approval decision is required.");
        }

        if (!SupportedApprovalDecisions.Contains(normalized))
        {
            throw new InvalidOperationException($"Unsupported App Server Controller approval decision '{normalized}'.");
        }

        return normalized;
    }

    internal static string BuildJsonString(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        write(writer);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string? FindExecutableInPath(string commandName, string? searchPath = null)
    {
        if (Path.IsPathRooted(commandName) && File.Exists(commandName))
        {
            return commandName;
        }

        var pathVar = searchPath ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar))
        {
            return null;
        }

        var candidateNames = OperatingSystem.IsWindows()
            ? GetWindowsExecutableNames(commandName)
            : [commandName];

        foreach (var rawDirectory in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = rawDirectory.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            foreach (var candidateName in candidateNames)
            {
                var fullPath = Path.Combine(directory, candidateName);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return null;
    }

    private static string[] GetWindowsExecutableNames(string commandName)
    {
        if (!string.IsNullOrWhiteSpace(Path.GetExtension(commandName)))
        {
            return [commandName];
        }

        var pathext = Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = new List<string> { ".exe", ".cmd", ".bat", ".ps1" };
        if (!string.IsNullOrWhiteSpace(pathext))
        {
            extensions.AddRange(pathext.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return extensions
            .Select(ext => commandName + ext.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ResolveNativeCodexBinary(string binaryPath)
    {
        if (string.IsNullOrWhiteSpace(binaryPath))
        {
            return binaryPath;
        }

        // Unwrap npm shim wrappers (codex.cmd / codex.ps1 / codex JS wrapper) directly to the
        // bundled native Rust codex binary to avoid ~650 ms of cmd.exe + node.exe cold-boot overhead.
        var ext = Path.GetExtension(binaryPath);
        if (OperatingSystem.IsWindows() && ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return binaryPath;
        }

        var shimDir = Path.GetDirectoryName(binaryPath);
        if (string.IsNullOrWhiteSpace(shimDir))
        {
            return binaryPath;
        }

        var (pkgName, triple, exeName) = OperatingSystem.IsWindows()
            ? (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                ? ("codex-win32-arm64", "aarch64-pc-windows-msvc", "codex.exe")
                : ("codex-win32-x64", "x86_64-pc-windows-msvc", "codex.exe"))
            : OperatingSystem.IsMacOS()
                ? (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                    ? ("codex-darwin-arm64", "aarch64-apple-darwin", "codex")
                    : ("codex-darwin-x64", "x86_64-apple-darwin", "codex"))
                : (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                    ? ("codex-linux-arm64", "aarch64-unknown-linux-musl", "codex")
                    : ("codex-linux-x64", "x86_64-unknown-linux-musl", "codex"));

        var candidates = new[]
        {
            // Global npm on Windows: <APPDATA>\npm\node_modules\@openai\codex\node_modules\@openai\codex-*\vendor\...
            Path.Combine(shimDir, "node_modules", "@openai", "codex", "node_modules", "@openai", pkgName, "vendor", triple, "codex", exeName),
            // Hoisted npm layout
            Path.Combine(shimDir, "node_modules", "@openai", pkgName, "vendor", triple, "codex", exeName),
            // Unix global npm: <prefix>/bin/codex -> <prefix>/lib/node_modules/@openai/codex/...
            Path.Combine(shimDir, "..", "lib", "node_modules", "@openai", "codex", "node_modules", "@openai", pkgName, "vendor", triple, "codex", exeName),
            Path.Combine(shimDir, "..", "lib", "node_modules", "@openai", pkgName, "vendor", triple, "codex", exeName),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return binaryPath;
    }

    private static ProcessStartInfo CreateProcessStartInfo(string binaryPath, string arguments, string workingDirectory)
    {
        binaryPath = ResolveNativeCodexBinary(binaryPath);
        if (OperatingSystem.IsWindows())
        {
            var extension = Path.GetExtension(binaryPath);
            if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                var comspec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                return new ProcessStartInfo
                {
                    FileName = comspec,
                    Arguments = $"/d /c \"\"{binaryPath}\" {arguments}\"",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Utf8NoBom,
                    StandardErrorEncoding = Utf8NoBom,
                    StandardInputEncoding = Utf8NoBom
                };
            }

            if (extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "pwsh",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Utf8NoBom,
                    StandardErrorEncoding = Utf8NoBom,
                    StandardInputEncoding = Utf8NoBom
                };
                startInfo.ArgumentList.Add("-NoLogo");
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-ExecutionPolicy");
                startInfo.ArgumentList.Add("Bypass");
                startInfo.ArgumentList.Add("-File");
                startInfo.ArgumentList.Add(binaryPath);
                foreach (var argument in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    startInfo.ArgumentList.Add(argument);
                }

                return startInfo;
            }
        }

        return new ProcessStartInfo
        {
            FileName = binaryPath,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            StandardInputEncoding = Utf8NoBom
        };
    }

    private static string BuildCodexAppServerArguments() =>
        IsEnvironmentFlagEnabled(CodexRemoteCompactionDisabledEnvironmentVariable)
            ? "--enable default_mode_request_user_input app-server"
            : "--enable remote_compaction_v2 --enable default_mode_request_user_input app-server";

    private static bool IsEnvironmentFlagEnabled(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return value is not null &&
               (string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryResolveCodexApprovalRequestType(string method, out string requestType)
    {
        if (method.Contains("commandExecution", StringComparison.OrdinalIgnoreCase) ||
            method.Equals("execCommandApproval", StringComparison.OrdinalIgnoreCase))
        {
            requestType = "command_execution_approval";
            return true;
        }

        if (method.Contains("fileRead", StringComparison.OrdinalIgnoreCase))
        {
            requestType = "file_read_approval";
            return true;
        }

        if (method.Contains("fileChange", StringComparison.OrdinalIgnoreCase) ||
            method.Equals("applyPatchApproval", StringComparison.OrdinalIgnoreCase))
        {
            requestType = "file_change_approval";
            return true;
        }

        if (method.Contains("permissions", StringComparison.OrdinalIgnoreCase) &&
            method.Contains("requestApproval", StringComparison.OrdinalIgnoreCase))
        {
            requestType = "permissions_approval";
            return true;
        }

        requestType = string.Empty;
        return false;
    }

    private static string BuildCodexApprovalDetail(string method, JsonElement payload)
    {
        var primary = BuildCodexItemDetail(payload);
        var reason = GetString(payload, "reason");
        var cwd = GetString(payload, "cwd");
        var command = ReadCodexCommandText(payload);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(primary))
        {
            parts.Add(primary);
        }

        if (!string.IsNullOrWhiteSpace(command) &&
            !parts.Any(part => string.Equals(part, command, StringComparison.Ordinal)))
        {
            parts.Add(command);
        }

        if (!string.IsNullOrWhiteSpace(reason))
        {
            parts.Add("Reason: " + reason.Trim());
        }

        if (!string.IsNullOrWhiteSpace(cwd))
        {
            parts.Add("cwd: " + cwd.Trim());
        }

        if (method.Contains("permissions", StringComparison.OrdinalIgnoreCase))
        {
            var permissions = GetObject(payload, "permissions");
            if (permissions is not null)
            {
                parts.Add("Permissions: " + permissions.Value.GetRawText());
            }
        }

        return parts.Count == 0 ? BuildCompactJsonDetail(payload) ?? string.Empty : string.Join("\n", parts);
    }

    private void DiscardCodexPendingRequests(string? turnId)
    {
        foreach (var pending in _pendingApprovals.Values)
        {
            if ((turnId is null || string.Equals(pending.TurnId, turnId, StringComparison.Ordinal)) &&
                _pendingApprovals.TryRemove(pending.RequestId, out _) && pending.RequestType == McpToolApprovalType &&
                string.Equals(pending.ThreadId, _providerThreadId, StringComparison.Ordinal))
                _emit(CreateEvent("request.resolved", pending.TurnId, null, pending.RequestId, "mtagenthost.codex", "turn/ended", default,
                    e => e.RequestResolved = new() { RequestType = McpToolApprovalType, Decision = "cancel" }));
        }
        foreach (var pending in _pendingUserInputs.Values)
        {
            if (turnId is null || string.Equals(pending.TurnId, turnId, StringComparison.Ordinal))
                _pendingUserInputs.TryRemove(pending.RequestId, out _);
        }
    }

    private bool TryEmitCodexServerRequestResolved(JsonElement payload, string method)
    {
        var jsonRpcId = Traverse(payload, "requestId");
        if (jsonRpcId is not { ValueKind: JsonValueKind.String or JsonValueKind.Number } nativeId)
        {
            return false;
        }

        var approval = _pendingApprovals.Values.FirstOrDefault(pending => JsonElement.DeepEquals(pending.JsonRpcId, nativeId) &&
            (pending.RequestType != McpToolApprovalType || string.Equals(pending.ThreadId, GetString(payload, "threadId"), StringComparison.Ordinal)));
        if (approval is not null && _pendingApprovals.TryRemove(approval.RequestId, out approval))
        {
            _emit(CreateEvent("request.resolved", approval.TurnId, approval.ItemId, approval.RequestId, "codex.app-server.notification", method, payload, appServerControlEvent =>
            {
                appServerControlEvent.RequestResolved = new AppServerControlProviderRequestResolvedPayload
                {
                    RequestType = approval.RequestType,
                    Decision = "resolved"
                };
            }));
            return true;
        }

        var userInput = _pendingUserInputs.Values.FirstOrDefault(pending => JsonElement.DeepEquals(pending.JsonRpcId, nativeId));
        if (userInput is not null && _pendingUserInputs.TryRemove(userInput.RequestId, out userInput))
        {
            _emit(CreateEvent("user-input.resolved", userInput.TurnId, userInput.ItemId, userInput.RequestId, "codex.app-server.notification", method, payload, appServerControlEvent =>
            {
                appServerControlEvent.UserInputResolved = new AppServerControlProviderUserInputResolvedPayload
                {
                    Answers = []
                };
            }));
            return true;
        }

        return false;
    }

    private static string BuildCodexPatchUpdatedDiff(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("changes", out var changes) ||
            changes.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var diffs = new List<string>();
        using var changeItems = changes.EnumerateArray();
        while (changeItems.MoveNext())
        {
            var diff = GetString(changeItems.Current, "diff");
            if (!string.IsNullOrWhiteSpace(diff))
            {
                diffs.Add(diff.TrimEnd());
            }
        }

        return diffs.Count == 0 ? string.Empty : string.Join("\n\n", diffs);
    }

    private static string BuildCodexItemDetail(JsonElement payload)
    {
        var item = GetObject(payload, "item") ?? payload;
        return GetString(item, "detail")
               ?? GetString(item, "title")
               ?? GetString(item, "text")
               ?? ReadCodexContentText(item)
               ?? GetString(item, "command")
               ?? ReadCodexCommandText(item)
               ?? GetString(item, "summary")
               ?? GetString(item, "kind")
               ?? string.Empty;
    }

    private AppServerControlProviderItemPayload BuildCodexToolItemPayload(
        string itemType,
        string status,
        string? title,
        JsonElement payload,
        string? subjectFallback = null)
    {
        if (itemType == "user_message")
            return new AppServerControlProviderItemPayload { ItemType = itemType, Status = status, Title = "User message", Detail = BuildCodexItemDetail(payload) };
        var presentation = AppServerControlToolPresentationProjector.FromCodex(
            itemType,
            status,
            title,
            payload,
            _mcpTools.Resolve);
        if (string.IsNullOrWhiteSpace(presentation.Subject) && !string.IsNullOrWhiteSpace(subjectFallback))
        {
            presentation.Subject = subjectFallback.Length <= 2_048
                ? subjectFallback
                : string.Concat(subjectFallback.AsSpan(0, 2_047), "…");
        }

        return new AppServerControlProviderItemPayload
        {
            ItemType = itemType,
            Status = status,
            Title = presentation.Label,
            Detail = presentation.Subject,
            ToolPresentation = presentation
        };
    }

    private static string? ReadCodexContentText(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var chunks = new List<string>();
        using var contentItems = content.EnumerateArray();
        while (contentItems.MoveNext())
        {
            var part = contentItems.Current;
            var text = GetString(part, "text");
            if (!string.IsNullOrWhiteSpace(text))
            {
                chunks.Add(text.Trim());
            }
        }

        return chunks.Count == 0 ? null : string.Join("\n\n", chunks);
    }

    private static string? ReadCodexCommandText(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("command", out var command))
        {
            return null;
        }

        if (command.ValueKind == JsonValueKind.String)
        {
            return command.GetString();
        }

        return GetString(command, "command")
               ?? GetString(command, "text")
               ?? GetString(command, "summary");
    }

    private static string BuildCodexPlanMarkdown(JsonElement payload)
    {
        var builder = new StringBuilder();
        var explanation = GetString(payload, "explanation");
        if (!string.IsNullOrWhiteSpace(explanation))
        {
            builder.AppendLine(explanation.Trim());
        }

        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("plan", out var planElement) &&
            planElement.ValueKind == JsonValueKind.Array)
        {
            using var planItems = planElement.EnumerateArray();
            while (planItems.MoveNext())
            {
                var step = planItems.Current;
                var stepText = GetString(step, "step");
                if (string.IsNullOrWhiteSpace(stepText))
                {
                    continue;
                }

                var status = GetString(step, "status");
                if (builder.Length > 0)
                {
                    builder.AppendLine();
                }

                builder.Append("- ");
                builder.Append(stepText.Trim());
                if (!string.IsNullOrWhiteSpace(status))
                {
                    builder.Append(" [");
                    builder.Append(status.Trim());
                    builder.Append(']');
                }
            }
        }

        return builder.ToString().Trim();
    }

    private static string? ExtractProposedPlanMarkdown(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        const string startTag = "<proposed_plan>";
        const string endTag = "</proposed_plan>";
        var startIndex = value.IndexOf(startTag, StringComparison.OrdinalIgnoreCase);
        if (startIndex < 0)
        {
            return null;
        }

        startIndex += startTag.Length;
        var endIndex = value.IndexOf(endTag, startIndex, StringComparison.OrdinalIgnoreCase);
        if (endIndex < 0)
        {
            return null;
        }

        var extracted = value[startIndex..endIndex].Trim();
        return extracted.Length == 0 ? null : extracted;
    }

    private void EmitCodexTaskStarted(
        string? turnId,
        string taskId,
        string? taskType,
        string description,
        string method,
        JsonElement payload)
    {
        var itemType = ResolveCodexTaskItemType(taskType);
        var title = itemType == "plan" ? "Planning" : "Reasoning";

        _emit(CreateEvent("task.started", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.Task = new AppServerControlProviderTaskPayload
            {
                TaskId = taskId,
                Status = "started",
                TaskType = taskType,
                Description = description
            };
        }));

        _emit(CreateEvent("item.started", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.Item = new AppServerControlProviderItemPayload
            {
                ItemType = itemType,
                Status = "in_progress",
                Title = title,
                Detail = description
            };
        }));
    }

    private void EmitCodexTaskProgress(
        string? turnId,
        string taskId,
        string? taskType,
        string description,
        string? summary,
        string status,
        string method,
        JsonElement payload,
        string? lastToolName = null)
    {
        var itemType = ResolveCodexTaskItemType(taskType);
        var normalizedStatus = string.Equals(status, "waiting", StringComparison.OrdinalIgnoreCase)
            ? "waiting"
            : "in_progress";
        var title = normalizedStatus == "waiting"
            ? "Waiting for background terminal"
            : itemType == "plan"
                ? "Planning"
                : "Reasoning";

        _emit(CreateEvent("task.progress", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.Task = new AppServerControlProviderTaskPayload
            {
                TaskId = taskId,
                Status = normalizedStatus,
                TaskType = taskType,
                Description = description,
                Summary = summary,
                LastToolName = lastToolName
            };
        }));

        _emit(CreateEvent("item.updated", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.Item = new AppServerControlProviderItemPayload
            {
                ItemType = itemType,
                Status = "in_progress",
                Title = title,
                Detail = description
            };
        }));
    }

    private void EmitCodexTaskCompleted(
        string? turnId,
        string taskId,
        string? taskType,
        string status,
        string summary,
        string method,
        JsonElement payload)
    {
        var normalizedStatus = NormalizeTaskCompletedStatus(status);
        var itemType = ResolveCodexTaskItemType(taskType);
        var itemStatus = normalizedStatus switch
        {
            "failed" => "failed",
            "stopped" => "stopped",
            _ => "completed"
        };
        var title = itemType == "plan"
            ? normalizedStatus switch
            {
                "failed" => "Plan failed",
                "stopped" => "Plan stopped",
                _ => "Plan completed"
            }
            : normalizedStatus switch
            {
                "failed" => "Reasoning failed",
                "stopped" => "Reasoning stopped",
                _ => "Reasoning completed"
            };

        _emit(CreateEvent("task.completed", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.Task = new AppServerControlProviderTaskPayload
            {
                TaskId = taskId,
                Status = normalizedStatus,
                TaskType = taskType,
                Summary = summary
            };
        }));

        _emit(CreateEvent("item.completed", turnId, taskId, null, "codex.eventmsg", method, payload, appServerControlEvent =>
        {
            appServerControlEvent.Item = new AppServerControlProviderItemPayload
            {
                ItemType = itemType,
                Status = itemStatus,
                Title = title,
                Detail = summary
            };
        }));
    }

    private static string? ResolveCodexTaskId(JsonElement payload)
    {
        return GetString(payload, "id") ??
               GetString(payload, "msg", "task_id") ??
               GetString(payload, "msg", "taskId") ??
               GetString(payload, "msg", "turn_id") ??
               GetString(payload, "msg", "turnId");
    }

    private static string NormalizeTaskCompletedStatus(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            "failed" => "failed",
            "stopped" => "stopped",
            "cancelled" => "stopped",
            _ => "completed"
        };
    }

    private static string? ExtractBackgroundTerminalCommand(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        const string marker = "background terminal";
        var markerIndex = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return null;
        }

        var command = message[(markerIndex + marker.Length)..].Trim();
        return string.IsNullOrWhiteSpace(command) ? null : command;
    }

    private static string ResolveCodexTaskItemType(string? taskType)
    {
        return string.Equals(taskType, "plan", StringComparison.OrdinalIgnoreCase)
            ? "plan"
            : "reasoning";
    }

    private static (string State, string StateLabel, string Message, string? Detail) ResolveCodexThreadState(string method, JsonElement payload)
    {
        var state = method switch
        {
            "thread/archived" => "archived",
            "thread/unarchived" => "active",
            "thread/closed" => "closed",
            "thread/compacted" => "compacted",
            _ => GetString(payload, "thread", "state") ?? GetString(payload, "state") ?? "active"
        };

        return state switch
        {
            "idle" => ("idle", "Idle", "Codex thread is idle.", null),
            "archived" => ("archived", "Archived", "Codex thread archived.", null),
            "closed" => ("closed", "Closed", "Codex thread closed.", null),
            "compacted" => ("compacted", "Compacted", "Codex compacted the thread context.", null),
            "error" => ("error", "Error", "Codex thread entered an error state.", BuildCompactJsonDetail(payload)),
            _ => ("active", "Active", "Codex thread is active.", null)
        };
    }

    private static string BuildCodexTokenUsageDetail(JsonElement payload)
    {
        var usage = GetObject(payload, "tokenUsage") ?? payload;
        var total = GetLong(usage, "last", "totalTokens") ?? GetLong(usage, "last", "total_tokens");
        var input = GetLong(usage, "last", "input_tokens") ?? GetLong(usage, "last", "inputTokens");
        var output = GetLong(usage, "last", "output_tokens") ?? GetLong(usage, "last", "outputTokens");
        var max = GetLong(usage, "model_context_window") ?? GetLong(usage, "modelContextWindow");

        var parts = new List<string>();
        if (total.HasValue)
        {
            parts.Add($"Used {total.Value.ToString(CultureInfo.InvariantCulture)} tokens");
        }

        if (max.HasValue)
        {
            parts.Add($"window {max.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (input.HasValue || output.HasValue)
        {
            parts.Add($"last turn in/out {input.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)}/{output.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)}");
        }

        return parts.Count == 0 ? BuildCompactJsonDetail(payload) ?? "Token usage changed." : string.Join(", ", parts);
    }

    private static string? BuildCompactJsonDetail(JsonElement payload)
    {
        var raw = payload.ValueKind == JsonValueKind.Undefined ? null : payload.GetRawText();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    private static string? DecodeBase64Utf8(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? JoinNonEmpty(params string?[] values)
    {
        var filtered = values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            .ToList();
        return filtered.Count == 0 ? null : string.Join(" | ", filtered);
    }

    private static string MapRealtimeEventType(string method)
    {
        return method switch
        {
            "thread/realtime/started" => "thread.realtime.started",
            "thread/realtime/itemAdded" => "thread.realtime.item-added",
            "thread/realtime/transcript/delta" => "thread.realtime.transcript.delta",
            "thread/realtime/transcript/done" => "thread.realtime.transcript.done",
            "thread/realtime/outputAudio/delta" => "thread.realtime.audio.delta",
            "thread/realtime/sdp" => "thread.realtime.sdp",
            "thread/realtime/error" => "thread.realtime.error",
            "thread/realtime/closed" => "thread.realtime.closed",
            _ => "runtime.warning"
        };
    }

    private static string HumanizeRealtimeEvent(string method)
    {
        return method switch
        {
            "thread/realtime/started" => "Codex realtime session started.",
            "thread/realtime/itemAdded" => "Codex realtime item added.",
            "thread/realtime/transcript/delta" => "Codex realtime transcript updated.",
            "thread/realtime/transcript/done" => "Codex realtime transcript completed.",
            "thread/realtime/outputAudio/delta" => "Codex realtime audio updated.",
            "thread/realtime/sdp" => "Codex realtime session description updated.",
            "thread/realtime/error" => "Codex realtime session reported an error.",
            "thread/realtime/closed" => "Codex realtime session closed.",
            _ => "Codex realtime update."
        };
    }

    private static string MapCodexRuntimeNoticeEventType(string method)
    {
        return method switch
        {
            "windows/worldWritableWarning" => "runtime.warning",
            "thread/realtime/error" => "runtime.warning",
            _ => "runtime.message"
        };
    }

    private static string HumanizeCodexRuntimeNotice(string method)
    {
        return method switch
        {
            "account/login/completed" => "Codex account login completed.",
            "externalAgentConfig/import/completed" => "Codex imported external agent configuration.",
            "fs/changed" => "Codex observed file-system changes.",
            "skills/changed" => "Codex skills changed.",
            "windows/worldWritableWarning" => "Codex reported a world-writable Windows path warning.",
            "windowsSandbox/setupCompleted" => "Codex Windows sandbox setup completed.",
            "hook/started" => "Codex hook started.",
            "hook/completed" => "Codex hook completed.",
            "fuzzyFileSearch/sessionUpdated" => "Codex file-search session updated.",
            "fuzzyFileSearch/sessionCompleted" => "Codex file-search session completed.",
            _ => "Codex runtime notice."
        };
    }

    private static string NormalizeCodexItemType(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "usermessage" => "user_message",
            "user_message" => "user_message",
            "assistantmessage" => "assistant_message",
            "agentmessage" => "assistant_message",
            "agent_message" => "assistant_message",
            "assistant_message" => "assistant_message",
            "commandexecution" => "command_execution",
            "command_execution" => "command_execution",
            "filechange" => "file_change",
            "file_change" => "file_change",
            "websearch" => "web_search",
            "web_search" => "web_search",
            "mcptoolcall" => "mcp_tool_call",
            "mcp_tool_call" => "mcp_tool_call",
            "dynamictoolcall" => "dynamic_tool_call",
            "dynamic_tool_call" => "dynamic_tool_call",
            _ => normalized
        };
    }

    private static string PrettifyToolKind(string itemType)
    {
        return itemType switch
        {
            "command_execution" => "Command",
            "file_change" => "File change",
            "web_search" => "Web search",
            "mcp_tool_call" => "MCP tool",
            "dynamic_tool_call" => "Tool",
            _ => "Tool"
        };
    }

    private static string ReadCodexQuestionSummary(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("questions", out var questions) ||
            questions.ValueKind != JsonValueKind.Array)
        {
            return "Codex is waiting for user input.";
        }

        using (var questionItems = questions.EnumerateArray())
        {
            while (questionItems.MoveNext())
            {
                var question = questionItems.Current;
                var prompt = GetString(question, "question");
                if (!string.IsNullOrWhiteSpace(prompt))
                {
                    return prompt;
                }
            }
        }

        return "Codex is waiting for user input.";
    }

    private static List<string> ReadCodexQuestionIds(JsonElement payload)
    {
        var ids = new List<string>();
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("questions", out var questions) ||
            questions.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        using var questionIdItems = questions.EnumerateArray();
        while (questionIdItems.MoveNext())
        {
            var question = questionIdItems.Current;
            var id = GetString(question, "id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static List<AppServerControlQuestion> ReadCodexQuestions(JsonElement payload)
    {
        var questions = new List<AppServerControlQuestion>();
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("questions", out var questionArray) ||
            questionArray.ValueKind != JsonValueKind.Array)
        {
            return questions;
        }

        using var questionItems = questionArray.EnumerateArray();
        while (questionItems.MoveNext())
        {
            var question = questionItems.Current;
            var item = new AppServerControlQuestion
            {
                Id = GetString(question, "id") ?? string.Empty,
                Header = GetString(question, "header") ?? string.Empty,
                Question = GetString(question, "question") ?? string.Empty,
                MultiSelect = GetBoolean(question, "multiSelect"),
                AllowCustomAnswer = true,
                IsSecret = GetBoolean(question, "isSecret")
            };

            if (question.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
            {
                using var optionItems = options.EnumerateArray();
                while (optionItems.MoveNext())
                {
                    var option = optionItems.Current;
                    item.Options.Add(new AppServerControlQuestionOption
                    {
                        Label = GetString(option, "label") ?? string.Empty,
                        Description = GetString(option, "description") ?? string.Empty
                    });
                }
            }

            questions.Add(item);
        }

        return questions;
    }

    private static string HumanizeTurnState(string turnState)
    {
        return turnState switch
        {
            "failed" => "Failed",
            "cancelled" => "Cancelled",
            "interrupted" => "Interrupted",
            _ => "Completed"
        };
    }

    private static string HumanizeReasoningEffort(string effort)
    {
        return effort.Trim().ToLowerInvariant() switch
        {
            "none" => "None",
            "minimal" => "Minimal",
            "low" => "Low",
            "medium" => "Medium",
            "high" => "High",
            "xhigh" => "Extra high",
            _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(effort.Replace('_', ' ').Trim())
        };
    }

    private static string HumanizeRequestType(string requestType)
    {
        return requestType switch
        {
            "command_execution_approval" => "Command approval",
            "file_read_approval" => "File read approval",
            "file_change_approval" => "File change approval",
            "permissions_approval" => "Permissions approval",
            McpToolApprovalType => "Tool approval",
            "interview" => "Interview",
            _ => requestType
        };
    }

    private static string? GetString(JsonElement element, params string[] path)
    {
        var current = Traverse(element, path);
        return current is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;
    }

    private static string? GetScalarString(JsonElement element, params string[] path)
    {
        var current = Traverse(element, path);
        if (current is not JsonElement value)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null
        };
    }

    private static bool GetBoolean(JsonElement element, params string[] path)
    {
        var current = Traverse(element, path);
        return current is { ValueKind: JsonValueKind.True } || current is { ValueKind: JsonValueKind.False } value && value.GetBoolean();
    }

    private static long? GetLong(JsonElement element, params string[] path)
    {
        var current = Traverse(element, path);
        if (current is not JsonElement value)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static JsonElement? GetObject(JsonElement element, params string[] path)
    {
        var current = Traverse(element, path);
        return current is { ValueKind: JsonValueKind.Object } value ? value : null;
    }

    private static JsonElement? Traverse(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current;
    }

    private sealed class JsonRpcReply
    {
        public bool IsError { get; set; }
        public bool MethodNotFound { get; set; }
        public string? ErrorMessage { get; set; }
        public JsonElement Payload { get; set; }
    }

    private sealed class CodexTurnInputEntry
    {
        public string Type { get; set; } = string.Empty;
        public string? Text { get; set; }
        public string? Url { get; set; }
    }

    private sealed class CodexQuestionAnswer
    {
        public List<string> Answers { get; set; } = [];
    }

    private sealed class PendingCodexUserInput
    {
        public string RequestId { get; set; } = string.Empty;
        public JsonElement JsonRpcId { get; set; }
        public string? TurnId { get; set; }
        public string? ItemId { get; set; }
        public List<string> QuestionIds { get; set; } = [];
        public List<AppServerControlQuestion> Questions { get; set; } = [];
        public string Summary { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class PendingCodexApproval
    {
        public string RequestId { get; set; } = string.Empty;
        public JsonElement JsonRpcId { get; set; }
        public string RequestType { get; set; } = string.Empty;
        public string RequestTypeLabel { get; set; } = string.Empty;
        public string? TurnId { get; set; }
        public string? ItemId { get; set; }
        public string? Detail { get; set; }
        public JsonElement Payload { get; set; }
        public string? ThreadId { get; set; }
        public int McpResolutionState;
        public bool McpAwaitingStartAck;
    }
}
