using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Ai.Tlbx.Ade.Common.Ipc;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.AgentHost;

internal sealed class AppServerControlAgentHostServer : IAsyncDisposable
{
    private readonly string? _syntheticProvider;
    private readonly string? _ownerInstanceId;
    private readonly string? _ownerToken;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TtyHostSessionManager _historySessions = new();
    private readonly SessionAppServerControlHistoryService _history;
    private readonly Lock _clientLock = new();
    private readonly Lock _gitMetadataLock = new();
    private TtyHostGitRepoMetadata[] _gitRepos = [];
    private ConnectionState? _currentClient;
    private IAppServerControlAgentRuntime? _runtime;
    private readonly AppServerControlMcpRuntimeScope _mcpScope = new();
    private readonly List<Task> _connectionTasks = [];

    public AppServerControlAgentHostServer(string? syntheticProvider, string? ownerInstanceId = null, string? ownerToken = null)
    {
        _syntheticProvider = string.IsNullOrWhiteSpace(syntheticProvider)
            ? null
            : syntheticProvider.Trim().ToLowerInvariant();
        _ownerInstanceId = string.IsNullOrWhiteSpace(ownerInstanceId) ? null : ownerInstanceId;
        _ownerToken = string.IsNullOrWhiteSpace(ownerToken) ? null : ownerToken;
        _history = new SessionAppServerControlHistoryService(sessionManager: _historySessions);
    }

    public async Task RunStdioAsync()
    {
        using var connection = ConnectionState.CreateStdioOwned(_shutdown.Token);

        PromoteCurrentClient(connection);
        await ProcessConnectionAsync(connection, requireOwnership: false, promoteOnAttach: false).ConfigureAwait(false);
    }

    public async Task RunIpcAsync(string endpoint)
    {
        using var server = IpcServerFactory.Create(endpoint);

        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
#pragma warning disable IDISP004
                var task = ProcessAcceptedConnectionAsync(await server.AcceptAsync(_shutdown.Token).ConfigureAwait(false));
#pragma warning restore IDISP004
                lock (_connectionTasks)
                {
                    _connectionTasks.Add(task);
                }

                _ = task.ContinueWith(
                    completed =>
                    {
                        lock (_connectionTasks)
                        {
                            _connectionTasks.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(100, _shutdown.Token).ConfigureAwait(false);
            }
        }

        Task[] remaining;
        lock (_connectionTasks)
        {
            remaining = _connectionTasks.ToArray();
        }

        if (remaining.Length > 0)
        {
            await Task.WhenAll(remaining).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();

        lock (_clientLock)
        {
            _currentClient?.Dispose();
            _currentClient = null;
        }

        if (_runtime is not null)
        {
            await _runtime.DisposeAsync().ConfigureAwait(false);
        }

        Task[] remaining;
        lock (_connectionTasks)
        {
            remaining = _connectionTasks.ToArray();
        }

        if (remaining.Length > 0)
        {
            await Task.WhenAll(remaining).ConfigureAwait(false);
        }

        _shutdown.Dispose();
    }

    private async Task ProcessAcceptedConnectionAsync(IIpcClientConnection client)
    {
        using var connection = ConnectionState.CreateOwned(client.Stream, _shutdown.Token);
        await ProcessConnectionAsync(connection, requireOwnership: true, promoteOnAttach: true).ConfigureAwait(false);
    }

    private async Task ProcessConnectionAsync(ConnectionState connection, bool requireOwnership, bool promoteOnAttach)
    {
        try
        {
            await EnqueueHelloAsync(connection).ConfigureAwait(false);
            await ProcessIncomingAsync(connection, requireOwnership, promoteOnAttach).ConfigureAwait(false);
        }
        finally
        {
            ClearCurrentClient(connection);
        }
    }

    private void ClearCurrentClient(ConnectionState connection)
    {
        lock (_clientLock)
        {
            if (ReferenceEquals(_currentClient, connection))
            {
                Interlocked.CompareExchange(ref _currentClient, null, connection);
            }
        }
    }

    private async Task ProcessIncomingAsync(ConnectionState connection, bool requireOwnership, bool promoteOnAttach)
    {
        while (!connection.Token.IsCancellationRequested &&
               await connection.Reader.ReadLineAsync(connection.Token).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            AppServerControlHostCommandEnvelope? command;
            try
            {
                command = JsonSerializer.Deserialize(line, AppServerControlHostJsonContext.Default.AppServerControlHostCommandEnvelope);
            }
            catch (JsonException ex)
            {
                await EnqueueAsync(
                    connection,
                    new AppServerControlHostCommandResultEnvelope
                    {
                        CommandId = "invalid-json",
                        SessionId = string.Empty,
                        Status = "rejected",
                        Message = ex.Message
                    },
                    AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope).ConfigureAwait(false);
                continue;
            }

            if (command is null)
            {
                continue;
            }

            // A one-shot authenticated read connection never claims the provider's
            // control connection and never queues behind a slow provider command.
            var historyRead = !connection.OwnerValidated && command.Type is "history.window.get" or "history.window.binary.get" or "usage.read";
            connection.BinaryResponses = historyRead && command.Type == "history.window.binary.get";
            if (!connection.OwnerValidated)
            {
                if (!historyRead && !string.Equals(command.Type, "runtime.attach", StringComparison.Ordinal))
                {
                    await EnqueueRejectedAsync(connection, command, "runtime.attach must be the first command sent to mtagenthost.").ConfigureAwait(false);
                    await connection.DrainOutboundAsync().ConfigureAwait(false);
                    break;
                }

                if (requireOwnership && !ValidateOwnership(command.AttachRuntime))
                {
                    await EnqueueRejectedAsync(connection, command, "mtagenthost ownership mismatch").ConfigureAwait(false);
                    await connection.DrainOutboundAsync().ConfigureAwait(false);
                    break;
                }

                connection.OwnerValidated = true;
                if (promoteOnAttach && !historyRead)
                {
                    PromoteCurrentClient(connection);
                }
            }

            if (!connection.TryBindSession(command.SessionId))
            {
                await EnqueueRejectedAsync(connection, command, "mtagenthost only serves one App Server Controller session per connection.").ConfigureAwait(false);
                break;
            }

            if (historyRead && command.Type == "usage.read")
            {
                AppServerControlHostCommandResultEnvelope usageResult;
                try
                {
                    ValidateCommand(command);
                    var runtime = _runtime ?? throw new InvalidOperationException("Provider is not attached.");
                    usageResult = (await runtime.ExecuteAsync(command, _shutdown.Token).ConfigureAwait(false)).Result;
                }
                catch (Exception ex)
                {
                    usageResult = new() { CommandId = command.CommandId, SessionId = command.SessionId,
                        Status = "rejected", Message = ex.Message };
                }
                await EnqueueAsync(connection, usageResult,
                    AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope).ConfigureAwait(false);
                await connection.DrainOutboundAsync().ConfigureAwait(false);
                break;
            }

            if (historyRead)
            {
                var response = new AppServerControlHostCommandResultEnvelope
                {
                    CommandId = command.CommandId,
                    SessionId = command.SessionId,
                    Status = "accepted",
                    HistoryWindow = GetHistoryWindow(command.SessionId, command.HistoryWindow?.StartIndex,
                        command.HistoryWindow?.Count, command.HistoryWindow?.ViewportWidth)
                };
                await EnqueueAsync(connection, response,
                    AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope).ConfigureAwait(false);
                await connection.DrainOutboundAsync().ConfigureAwait(false);
                break; // This transport cannot issue provider mutations or subscribe to patches.
            }

            EnsureHistoryPatchForwarder(connection, command.SessionId);

            HostCommandOutcome outcome;
            try
            {
                outcome = await ExecuteCommandAsync(command).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (command.Type == "runtime.attach") _mcpScope.Invalidate();
                outcome = new HostCommandOutcome
                {
                    Result = new AppServerControlHostCommandResultEnvelope
                    {
                        CommandId = command.CommandId,
                        SessionId = command.SessionId,
                        Status = "rejected",
                        Message = ex.Message
                    }
                };
            }

            foreach (var appServerControlEvent in outcome.Events)
            {
                StoreRuntimeEvent(appServerControlEvent);
            }
            outcome.Result.McpScopeIdentity = _mcpScope.Identity;
            outcome.Result.McpProviderThreadId = _mcpScope.ThreadId;
            await EnqueueAsync(connection, outcome.Result, AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope).ConfigureAwait(false);
        }
    }

    private async Task<HostCommandOutcome> ExecuteCommandAsync(AppServerControlHostCommandEnvelope command)
    {
        ValidateCommand(command);

        if (command.Type == "runtime.attach" && command.AttachRuntime is { } attach)
        {
            if (attach.McpPrepareOnly)
            {
                // A replacement Web client has no cached provider thread. The
                // surviving owned runtime does; implicit reattach must retain it.
                var threadId = attach.ResumeThreadId ?? attach.AttachPoint?.PreferredThreadId;
                if (string.IsNullOrEmpty(threadId) && string.Equals(_runtime?.Provider, attach.Provider, StringComparison.Ordinal))
                    threadId = _mcpScope.ThreadId;
                _mcpScope.Prepare(threadId,
                    string.IsNullOrEmpty(threadId) && attach.AttachPoint is null,
                    string.Join('\n', attach.Provider, attach.RuntimeKind, attach.AttachPoint?.Endpoint, attach.ExecutablePath));
                return new HostCommandOutcome
                {
                    Result = new AppServerControlHostCommandResultEnvelope
                    {
                        CommandId = command.CommandId, SessionId = command.SessionId, Status = "accepted",
                        McpScopeIdentity = _mcpScope.Identity
                    }
                };
            }
            if (attach.McpServer is { } mcp && !string.Equals(mcp.ScopeIdentity, _mcpScope.Identity, StringComparison.Ordinal))
                throw new InvalidOperationException("TLBX_MCP_SCOPE_CHANGED: The host runtime scope changed before MCP registration; prepare fresh credentials.");
        }

        if (string.Equals(command.Type, "history.window.get", StringComparison.Ordinal))
        {
            return new HostCommandOutcome
            {
                Result = new AppServerControlHostCommandResultEnvelope
                {
                    CommandId = command.CommandId,
                    SessionId = command.SessionId,
                    Status = "accepted",
                    HistoryWindow = GetHistoryWindow(
                        command.SessionId,
                        command.HistoryWindow?.StartIndex,
                        command.HistoryWindow?.Count,
                        command.HistoryWindow?.ViewportWidth)
                }
            };
        }

        if (string.Equals(command.Type, "session.git-metadata.get", StringComparison.Ordinal))
        {
            return AcceptedGitMetadata(command, GetGitRepos());
        }

        if (string.Equals(command.Type, "session.git-metadata.set", StringComparison.Ordinal))
        {
            var repos = command.GitMetadata?.Repos
                ?? throw new InvalidOperationException("Git metadata payload is required.");
            lock (_gitMetadataLock)
            {
                _gitRepos = CloneGitRepos(repos);
            }
            return AcceptedGitMetadata(command, GetGitRepos());
        }

        if (command.AttachRuntime is not null)
        {
            _historySessions.SetWorkingDirectory(command.SessionId, command.AttachRuntime.WorkingDirectory);
        }

        var recoveryWindow = command.Type == "runtime.recover" ? _history.GetSnapshotWindow(command.SessionId, 0, 1) : null;
        var runtime = await GetRuntimeAsync(command).ConfigureAwait(false);
        if (command.ResolveRequest?.OptionId is not null && runtime is not AcpAppServerControlAgentRuntime)
            throw new InvalidOperationException("ACP permission options require an ACP runtime.");
        HostCommandOutcome outcome;
        try { outcome = await runtime.ExecuteAsync(command, _shutdown.Token).ConfigureAwait(false); }
        catch
        {
            if (recoveryWindow is not null && _history.GetSnapshotWindow(command.SessionId, 0, 1)?.Thread.Goal?.Detail == "recoveryFailed")
                CancelRecoveredRequests(command, recoveryWindow, runtime.Provider);
            throw;
        }
        if (recoveryWindow is not null && outcome.Result.Accepted?.Goal?.Status == "pending")
            CancelRecoveredRequests(command, recoveryWindow, runtime.Provider);
        return MaybeAppendSubmittedUserMessage(command, outcome, runtime.Provider);
    }

    private void CancelRecoveredRequests(AppServerControlHostCommandEnvelope command, AppServerControlHistoryWindowResponse window, string provider)
    {
        if (!string.Equals(window.Thread.ThreadId, command.SetGoal?.ExpectedThreadId, StringComparison.Ordinal)) return;
        foreach (var request in window.Requests.Where(request => request.State == "open"))
            StoreRuntimeEvent(new() { SessionId = command.SessionId, Provider = provider,
                ThreadId = window.Thread.ThreadId, TurnId = request.TurnId, RequestId = request.RequestId,
                EventId = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.UtcNow, Type = "request.resolved",
                RequestResolved = new() { RequestType = request.Kind, Decision = "cancel" } });
    }

    private AppServerControlHistoryWindowResponse? GetHistoryWindow(
        string sessionId,
        int? startIndex,
        int? count,
        int? viewportWidth)
    {
        return _history.GetSnapshotWindow(sessionId, startIndex, count, viewportWidth);
    }

    private HostCommandOutcome MaybeAppendSubmittedUserMessage(
        AppServerControlHostCommandEnvelope command,
        HostCommandOutcome outcome,
        string provider)
    {
        var compactAsTurn = command.Type == "thread.compact" && outcome.Result.TurnStarted is not null;
        if (!string.Equals(command.Type, "turn.start", StringComparison.Ordinal) &&
            !string.Equals(command.Type, "turn.steer", StringComparison.Ordinal) && !compactAsTurn)
        {
            return outcome;
        }

        var compactText = string.IsNullOrWhiteSpace(command.Compact?.Instructions)
            ? "/compact"
            : $"/compact {command.Compact.Instructions.Trim()}";
        var request = command.StartTurn ?? (command.SteerTurn is { } steer
            ? new AppServerControlTurnRequest { Text = steer.Text, Attachments = steer.Attachments }
            : compactAsTurn ? new AppServerControlTurnRequest { Text = compactText } : null);
        var turnStarted = outcome.Result.TurnStarted;
        var activeSteer = string.Equals(command.Type, "turn.steer", StringComparison.Ordinal) && turnStarted is null;
        var turnId = turnStarted?.TurnId ?? outcome.Result.Accepted?.TurnId;
        if (request is null ||
            string.IsNullOrWhiteSpace(turnId) ||
            !string.Equals(outcome.Result.Status, "accepted", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(request.Text) && request.Attachments.Count == 0))
        {
            return outcome;
        }

        var events = outcome.Events.ToList();
        events.Insert(0, new AppServerControlProviderEvent
        {
            EventId = $"evt-user-{Guid.NewGuid():N}",
            SessionId = command.SessionId,
            Provider = turnStarted?.Provider ?? provider,
            ThreadId = turnStarted?.ThreadId ?? _history.GetSnapshot(command.SessionId)?.Thread.ThreadId ?? string.Empty,
            TurnId = turnId,
            ItemId = activeSteer ? $"local-steer:{command.CommandId}" : $"local-user:{turnId}",
            CreatedAt = DateTimeOffset.UtcNow,
            Type = "item.completed",
            Item = new AppServerControlProviderItemPayload
            {
                ItemType = "user_message",
                Status = "completed",
                Title = "User message",
                Detail = request.Text,
                Attachments = CloneAttachments(request.Attachments)
            }
        });

        return new HostCommandOutcome
        {
            Result = outcome.Result,
            Events = events
        };
    }

    private void PromoteCurrentClient(ConnectionState nextClient)
    {
        lock (_clientLock)
        {
            if (ReferenceEquals(_currentClient, nextClient))
            {
                return;
            }

            var previous = _currentClient;
            _currentClient = nextClient;
            previous?.Dispose();
        }
    }

    private bool ValidateOwnership(AppServerControlAttachRuntimeRequest? attach)
    {
        if (attach is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_ownerInstanceId) || string.IsNullOrWhiteSpace(_ownerToken))
        {
            return true;
        }

        return string.Equals(attach.InstanceId, _ownerInstanceId, StringComparison.Ordinal) &&
               string.Equals(attach.OwnerToken, _ownerToken, StringComparison.Ordinal);
    }

    private async Task EnqueueHelloAsync(ConnectionState connection)
    {
        await EnqueueAsync(
            connection,
            new AppServerControlHostHello
            {
                HostKind = "mtagenthost",
                HostVersion = Program.GetClientVersion(),
                McpScopeIdentity = _mcpScope.Identity,
                Providers = _syntheticProvider is null
                    ? ["codex", "claude-agent-sdk", "claude-cloud", "opencode-http", "acp-v1"]
                    : [_syntheticProvider],
                Capabilities =
                [
                    "attach",
                    "mcp.scope.prepare",
                    "turn.start",
                    "turn.steer",
                    "runtime.configure",
                    "usage.read",
                    "turn.interrupt",
                    "tool.cancel",
                    "terminal.cancel",
                    "auth.logout",
                    "session.list",
                    "session.close",
                    "session.delete",
                    "session.fork",
                    "session.set_title",
                    "session.archive",
                    "session.unarchive",
                    "session.status",
                    "session.options",
                    "auth.status",
                    "providers.list",
                    "providers.set",
                    "providers.disable",
                    "mcp.message",
                    "thread.compact",
                    "thread.rewind",
                    "thread.goal.set",
                    "thread.goal.get",
                    "thread.goal.clear",
                    "request.resolve",
                    "user-input.resolve",
                    "history.window.get",
                    "history.window.read",
                    "history.window.binary.read",
                    "session.git-metadata.get",
                    "session.git-metadata.set",
                    "history.patch"
                ]
            },
            AppServerControlHostJsonContext.Default.AppServerControlHostHello).ConfigureAwait(false);
    }

    private TtyHostGitRepoMetadata[] GetGitRepos()
    {
        lock (_gitMetadataLock)
        {
            return CloneGitRepos(_gitRepos);
        }
    }

    private static HostCommandOutcome AcceptedGitMetadata(
        AppServerControlHostCommandEnvelope command,
        IEnumerable<TtyHostGitRepoMetadata> repos)
    {
        return new HostCommandOutcome
        {
            Result = new AppServerControlHostCommandResultEnvelope
            {
                CommandId = command.CommandId,
                SessionId = command.SessionId,
                Status = "accepted",
                GitMetadata = new AppServerControlHostGitMetadata { Repos = CloneGitRepos(repos).ToList() }
            }
        };
    }

    private static TtyHostGitRepoMetadata[] CloneGitRepos(IEnumerable<TtyHostGitRepoMetadata> repos)
    {
        return repos
            .Where(static repo => !string.IsNullOrWhiteSpace(repo.RepoRoot))
            .Select(static repo => new TtyHostGitRepoMetadata
            {
                RepoRoot = repo.RepoRoot,
                Label = repo.Label,
                Role = repo.Role,
                Source = repo.Source
            })
            .ToArray();
    }

    private async Task EnqueueRejectedAsync(ConnectionState connection, AppServerControlHostCommandEnvelope command, string message)
    {
        await EnqueueAsync(
            connection,
            new AppServerControlHostCommandResultEnvelope
            {
                CommandId = command.CommandId,
                SessionId = command.SessionId,
                Status = "rejected",
                Message = message
            },
            AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope).ConfigureAwait(false);
    }

    private async Task<IAppServerControlAgentRuntime> GetRuntimeAsync(AppServerControlHostCommandEnvelope command)
    {
        if (_runtime is not null)
        {
            return _runtime;
        }

        if (!string.Equals(command.Type, "runtime.attach", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("runtime.attach must be the first command sent to mtagenthost.");
        }

        var provider = _syntheticProvider ?? command.AttachRuntime?.Provider?.Trim().ToLowerInvariant();
        if (_syntheticProvider is not null)
        {
            _runtime = new SyntheticAppServerControlAgentRuntime(provider!, EmitRuntimeEvent);
            return _runtime;
        }

        if (string.Equals(provider, "codex", StringComparison.Ordinal))
        {
            _runtime = new CodexAppServerControlAgentRuntime(EmitRuntimeEvent, events =>
            {
                foreach (var value in events) _mcpScope.Observe(value);
                _history.AppendInitialReplay(events);
            });
            return _runtime;
        }

        if (string.Equals(provider, "claude", StringComparison.Ordinal) &&
            string.Equals(command.AttachRuntime?.RuntimeKind, "claude-agent-sdk", StringComparison.Ordinal))
        {
            _runtime = new ClaudeAppServerControlAgentRuntime(EmitRuntimeEvent,
                sessionId => _history.GetSnapshot(sessionId)?.History.Any(entry => entry.Kind is "user" or "assistant" or "tool") == true);
            return _runtime;
        }

        if (string.Equals(provider, ClaudeCloudAppServerControlAgentRuntime.ProviderName, StringComparison.Ordinal) &&
            string.Equals(command.AttachRuntime?.RuntimeKind, ClaudeCloudAppServerControlAgentRuntime.RuntimeKindName, StringComparison.Ordinal))
        {
            _runtime = new ClaudeCloudAppServerControlAgentRuntime(EmitRuntimeEvent);
            return _runtime;
        }

        var attach = command.AttachRuntime
                     ?? throw new InvalidOperationException("runtime.attach payload is required.");
        if (string.Equals(provider, "opencode", StringComparison.Ordinal) &&
            string.Equals(attach.RuntimeKind, "opencode-http", StringComparison.Ordinal))
        {
            _runtime = new OpenCodeAppServerControlAgentRuntime(EmitRuntimeEvent);
            return _runtime;
        }

        if (string.Equals(attach.RuntimeKind, "acp-v1", StringComparison.Ordinal))
        {
            _runtime = new AcpAppServerControlAgentRuntime(
                provider ?? throw new InvalidOperationException("ACP provider is required."),
                attach.AgentName,
                attach.ExecutableArguments,
                EmitRuntimeEvent);
            return _runtime;
        }

        throw new InvalidOperationException($"mtagenthost does not support provider '{provider ?? "(null)"}'.");
    }

    private static void ValidateCommand(AppServerControlHostCommandEnvelope command)
    {
        if (!string.Equals(command.ProtocolVersion, AppServerControlHostProtocol.CurrentVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported protocol version '{command.ProtocolVersion}'.");
        }

        if (string.IsNullOrWhiteSpace(command.CommandId))
        {
            throw new InvalidOperationException("Command id is required.");
        }

        if (string.IsNullOrWhiteSpace(command.SessionId))
        {
            throw new InvalidOperationException("Session id is required.");
        }
    }

    private void EmitRuntimeEvent(AppServerControlProviderEvent appServerControlEvent)
    {
        StoreRuntimeEvent(appServerControlEvent);
    }

    private void StoreRuntimeEvent(AppServerControlProviderEvent appServerControlEvent)
    {
        ArgumentNullException.ThrowIfNull(appServerControlEvent);
        _mcpScope.Observe(appServerControlEvent);
        _history.Append(CloneEvent(appServerControlEvent));
    }

    private void EnsureHistoryPatchForwarder(ConnectionState connection, string sessionId)
    {
        if (connection.HistoryPatchForwarderStarted)
        {
            return;
        }

        connection.HistoryPatchForwarderStarted = true;
        // Start inline so subscription precedes the command's initial runtime events.
        connection.HistoryPatchForwarder = ForwardAsync();

        async Task ForwardAsync()
        {
            using var subscription = _history.SubscribeHistoryPatches(sessionId, connection.Token);
            try
            {
                await foreach (var delta in subscription.Reader.ReadAllAsync(connection.Token).ConfigureAwait(false))
                {
                    connection.Outbound.Writer.TryWrite(new OutboundMessage(
                        JsonSerializer.Serialize(
                            new AppServerControlHostHistoryPatchEnvelope
                            {
                                SessionId = sessionId,
                                McpScopeIdentity = _mcpScope.Identity,
                                Patch = delta
                            },
                            AppServerControlHostJsonContext.Default.AppServerControlHostHistoryPatchEnvelope), null));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }
    }

    private static AppServerControlProviderEvent CloneEvent(AppServerControlProviderEvent appServerControlEvent)
    {
        return new AppServerControlProviderEvent
        {
            IsReplay = appServerControlEvent.IsReplay,
            Sequence = appServerControlEvent.Sequence,
            EventId = appServerControlEvent.EventId,
            SessionId = appServerControlEvent.SessionId,
            Provider = appServerControlEvent.Provider,
            ThreadId = appServerControlEvent.ThreadId,
            TurnId = appServerControlEvent.TurnId,
            ItemId = appServerControlEvent.ItemId,
            RequestId = appServerControlEvent.RequestId,
            CreatedAt = appServerControlEvent.CreatedAt,
            Type = appServerControlEvent.Type,
            Raw = appServerControlEvent.Raw is null ? null : new AppServerControlProviderEventRaw
            {
                Source = appServerControlEvent.Raw.Source,
                Method = appServerControlEvent.Raw.Method,
                PayloadOmitted = appServerControlEvent.Raw.PayloadOmitted
            },
            AgentMetadataUpdated = appServerControlEvent.AgentMetadataUpdated is null ? null : new AppServerControlProviderAgentMetadataPayload
            {
                AgentName = appServerControlEvent.AgentMetadataUpdated.AgentName,
                SwarmChange = appServerControlEvent.AgentMetadataUpdated.SwarmChange,
                Usage = appServerControlEvent.AgentMetadataUpdated.Usage?.Clone(),
                PromptSuggestion = appServerControlEvent.AgentMetadataUpdated.PromptSuggestion,
                AvailableCommands = appServerControlEvent.AgentMetadataUpdated.AvailableCommands is null ? null : AppServerControlCommand.CloneMany(appServerControlEvent.AgentMetadataUpdated.AvailableCommands),
                SupportsSessionList = appServerControlEvent.AgentMetadataUpdated.SupportsSessionList,
                SupportsNativeMidTurnSteer = appServerControlEvent.AgentMetadataUpdated.SupportsNativeMidTurnSteer,
                SupportsSessionResume = appServerControlEvent.AgentMetadataUpdated.SupportsSessionResume
            },
            SessionState = appServerControlEvent.SessionState is null ? null : new AppServerControlProviderSessionStatePayload
            {
                State = appServerControlEvent.SessionState.State,
                StateLabel = appServerControlEvent.SessionState.StateLabel,
                Reason = appServerControlEvent.SessionState.Reason
            },
            ThreadState = appServerControlEvent.ThreadState is null ? null : new AppServerControlProviderThreadStatePayload
            {
                State = appServerControlEvent.ThreadState.State,
                StateLabel = appServerControlEvent.ThreadState.StateLabel,
                ProviderThreadId = appServerControlEvent.ThreadState.ProviderThreadId
            },
            TurnStarted = appServerControlEvent.TurnStarted is null ? null : new AppServerControlProviderTurnStartedPayload
            {
                IsReplay = appServerControlEvent.TurnStarted.IsReplay,
                Model = appServerControlEvent.TurnStarted.Model,
                Effort = appServerControlEvent.TurnStarted.Effort
            },
            TurnCompleted = appServerControlEvent.TurnCompleted is null ? null : new AppServerControlProviderTurnCompletedPayload
            {
                State = appServerControlEvent.TurnCompleted.State,
                StateLabel = appServerControlEvent.TurnCompleted.StateLabel,
                StopReason = appServerControlEvent.TurnCompleted.StopReason,
                ErrorMessage = appServerControlEvent.TurnCompleted.ErrorMessage
            },
            ContentDelta = appServerControlEvent.ContentDelta is null ? null : new AppServerControlProviderContentDeltaPayload
            {
                StreamKind = appServerControlEvent.ContentDelta.StreamKind,
                Replace = appServerControlEvent.ContentDelta.Replace,
                Delta = appServerControlEvent.ContentDelta.Delta
            },
            PlanDelta = appServerControlEvent.PlanDelta is null ? null : new AppServerControlProviderPlanDeltaPayload
            {
                Delta = appServerControlEvent.PlanDelta.Delta
            },
            PlanCompleted = appServerControlEvent.PlanCompleted is null ? null : new AppServerControlProviderPlanCompletedPayload
            {
                IsProposal = appServerControlEvent.PlanCompleted.IsProposal,
                PlanMarkdown = appServerControlEvent.PlanCompleted.PlanMarkdown
            },
            DiffUpdated = appServerControlEvent.DiffUpdated is null ? null : new AppServerControlProviderDiffUpdatedPayload
            {
                UnifiedDiff = appServerControlEvent.DiffUpdated.UnifiedDiff
            },
            Item = appServerControlEvent.Item is null ? null : new AppServerControlProviderItemPayload
            {
                Replace = appServerControlEvent.Item.Replace,
                ItemType = appServerControlEvent.Item.ItemType,
                Status = appServerControlEvent.Item.Status,
                Title = appServerControlEvent.Item.Title,
                Detail = appServerControlEvent.Item.Detail,
                ToolPresentation = AppServerControlToolPresentationProtocol.Clone(appServerControlEvent.Item.ToolPresentation),
                Attachments = CloneAttachments(appServerControlEvent.Item.Attachments)
            },
            QuickSettingsUpdated = appServerControlEvent.QuickSettingsUpdated is null ? null : new AppServerControlQuickSettingsPayload
            {
                Model = appServerControlEvent.QuickSettingsUpdated.Model,
                Effort = appServerControlEvent.QuickSettingsUpdated.Effort,
                PlanMode = AppServerControlQuickSettings.NormalizePlanMode(appServerControlEvent.QuickSettingsUpdated.PlanMode),
                PermissionMode = AppServerControlQuickSettings.NormalizePermissionMode(appServerControlEvent.QuickSettingsUpdated.PermissionMode),
                FastMode = AppServerControlQuickSettings.NormalizeFastMode(appServerControlEvent.QuickSettingsUpdated.FastMode),
                ModelOptions = AppServerControlQuickSettings.CloneOptions(appServerControlEvent.QuickSettingsUpdated.ModelOptions),
                EffortOptions = AppServerControlQuickSettings.CloneOptions(appServerControlEvent.QuickSettingsUpdated.EffortOptions),
                AcknowledgedFields = [.. appServerControlEvent.QuickSettingsUpdated.AcknowledgedFields],
                ConfigOptions = AppServerControlQuickSettings.CloneConfigOptions(appServerControlEvent.QuickSettingsUpdated.ConfigOptions)
            },
            RequestOpened = appServerControlEvent.RequestOpened is null ? null : new AppServerControlProviderRequestOpenedPayload
            {
                RequestType = appServerControlEvent.RequestOpened.RequestType,
                RequestTypeLabel = appServerControlEvent.RequestOpened.RequestTypeLabel,
                Detail = appServerControlEvent.RequestOpened.Detail,
                ApprovalPurpose = appServerControlEvent.RequestOpened.ApprovalPurpose,
                ApprovalTool = appServerControlEvent.RequestOpened.ApprovalTool,
                PermissionOptions = appServerControlEvent.RequestOpened.PermissionOptions
            },
            RequestResolved = appServerControlEvent.RequestResolved is null ? null : new AppServerControlProviderRequestResolvedPayload
            {
                RequestType = appServerControlEvent.RequestResolved.RequestType,
                Decision = appServerControlEvent.RequestResolved.Decision
            },
            UserInputRequested = appServerControlEvent.UserInputRequested is null ? null : new AppServerControlProviderUserInputRequestedPayload
            {
                Questions = appServerControlEvent.UserInputRequested.Questions.Select(CloneQuestion).ToList()
            },
            UserInputResolved = appServerControlEvent.UserInputResolved is null ? null : new AppServerControlProviderUserInputResolvedPayload
            {
                Answers = appServerControlEvent.UserInputResolved.Answers.Select(CloneAnsweredQuestion).ToList()
            },
            RuntimeMessage = appServerControlEvent.RuntimeMessage is null ? null : new AppServerControlProviderRuntimeMessagePayload
            {
                Message = appServerControlEvent.RuntimeMessage.Message,
                Detail = appServerControlEvent.RuntimeMessage.Detail
            },
            GoalUpdated = appServerControlEvent.GoalUpdated?.Clone(),
            RuntimeNoticeOnly = appServerControlEvent.RuntimeNoticeOnly is null ? null : new AppServerControlProviderRuntimeMessagePayload
            {
                Message = appServerControlEvent.RuntimeNoticeOnly.Message,
                Detail = appServerControlEvent.RuntimeNoticeOnly.Detail
            }
        };
    }

    private static List<AppServerControlAttachmentReference> CloneAttachments(IReadOnlyList<AppServerControlAttachmentReference>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return [];
        }

        return attachments.Select(static attachment => new AppServerControlAttachmentReference
        {
            Kind = attachment.Kind,
            Path = attachment.Path,
            MimeType = attachment.MimeType,
            DisplayName = string.IsNullOrWhiteSpace(attachment.DisplayName)
                ? Path.GetFileName(attachment.Path)
                : attachment.DisplayName
        }).ToList();
    }

    private static AppServerControlQuestion CloneQuestion(AppServerControlQuestion source)
    {
        return new AppServerControlQuestion
        {
            Id = source.Id,
            Header = source.Header,
            Question = source.Question,
            MultiSelect = source.MultiSelect,
            AllowCustomAnswer = source.AllowCustomAnswer,
            IsSecret = source.IsSecret,
            Options = source.Options.Select(static option => new AppServerControlQuestionOption
            {
                Label = option.Label,
                Value = option.Value,
                Description = option.Description
            }).ToList()
        };
    }

    private static AppServerControlAnsweredQuestion CloneAnsweredQuestion(AppServerControlAnsweredQuestion source)
    {
        return new AppServerControlAnsweredQuestion
        {
            QuestionId = source.QuestionId,
            Answers = [.. source.Answers]
        };
    }

    private static async Task EnqueueAsync<T>(
        ConnectionState connection,
        T payload,
        JsonTypeInfo<T> typeInfo)
    {
        await connection.Outbound.Writer.WriteAsync(connection.BinaryResponses
            ? new OutboundMessage(null, NativeHistoryCodec.Encode(payload, typeInfo))
            : new OutboundMessage(JsonSerializer.Serialize(payload, typeInfo), null), connection.Token).ConfigureAwait(false);
    }

    private sealed record OutboundMessage(string? Json, byte[]? Binary);

    private sealed class ConnectionState : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private bool _disposed;

        public static ConnectionState CreateStdioOwned(CancellationToken shutdownToken)
        {
            return new ConnectionState(Console.OpenStandardInput(), Console.OpenStandardOutput(), shutdownToken);
        }

        public static ConnectionState CreateOwned(
            Stream stream,
            CancellationToken shutdownToken)
        {
            return new ConnectionState(stream, stream, shutdownToken);
        }

        private ConnectionState(Stream inputStream, Stream outputStream, CancellationToken shutdownToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            Reader = new StreamReader(inputStream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: false);
            Writer = new StreamWriter(outputStream, System.Text.Encoding.UTF8, bufferSize: 1024, leaveOpen: false) { AutoFlush = true };
            Outbound = Channel.CreateUnbounded<OutboundMessage>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            WriterTask = Task.Run(() => WriteLoopAsync(this), CancellationToken.None);
        }

        public StreamReader Reader { get; }
        public StreamWriter Writer { get; }
        public Channel<OutboundMessage> Outbound { get; }
        public Task WriterTask { get; }
        public CancellationToken Token => _cts.Token;
        public bool OwnerValidated { get; set; }
        public bool BinaryResponses { get; set; }
        public string? SessionId { get; private set; }
        public bool HistoryPatchForwarderStarted { get; set; }
        public Task? HistoryPatchForwarder { get; set; }

        // Rejected handshakes close immediately. Drain their queued response before
        // Dispose cancels the writer; enqueueing alone does not flush the IPC stream.
        public async Task DrainOutboundAsync()
        {
            Outbound.Writer.TryComplete();
            try { await WriterTask.WaitAsync(TimeSpan.FromSeconds(1), Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
        }

        public bool TryBindSession(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(SessionId))
            {
                SessionId = sessionId;
                return true;
            }

            return string.Equals(SessionId, sessionId, StringComparison.Ordinal);
        }

        private static async Task WriteLoopAsync(ConnectionState state)
        {
            try
            {
                while (await state.Outbound.Reader.WaitToReadAsync(state.Token).ConfigureAwait(false))
                {
                    while (state.Outbound.Reader.TryRead(out var line))
                    {
                        if (line.Binary is { } binary)
                        {
                            var header = new byte[4];
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, binary.Length);
                            await state.Writer.BaseStream.WriteAsync(header, state.Token).ConfigureAwait(false);
                            await state.Writer.BaseStream.WriteAsync(binary, state.Token).ConfigureAwait(false);
                            await state.Writer.BaseStream.FlushAsync(state.Token).ConfigureAwait(false);
                        }
                        else if (line.Json is { } json)
                            await state.Writer.WriteLineAsync(json.AsMemory(), state.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _cts.Cancel();
            Outbound.Writer.TryComplete();
            try { Writer.Dispose(); } catch { }
            try { Reader.Dispose(); } catch { }
            try { HistoryPatchForwarder?.WaitAsync(TimeSpan.FromMilliseconds(250), CancellationToken.None).GetAwaiter().GetResult(); } catch { }
            try { WriterTask.WaitAsync(TimeSpan.FromMilliseconds(250), CancellationToken.None).GetAwaiter().GetResult(); } catch { }
            _cts.Dispose();
        }
    }
}


