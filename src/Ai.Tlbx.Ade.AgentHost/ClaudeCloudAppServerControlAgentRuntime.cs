using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Common.Protocol;

namespace Ai.Tlbx.Ade.AgentHost;

/// <summary>
/// Anthropic Claude Cloud runtime backed by the user's Claude coding subscription OAuth session.
/// Starts as an intentional empty thread in tlbx's normal Agent Controller chat; the first
/// submitted user prompt materializes the cloud session via POST /v1/sessions, and subsequent
/// prompts send follow-up turns via POST /v1/sessions/{id}/events while projecting events into
/// canonical tlbx history.
/// </summary>
internal sealed partial class ClaudeCloudAppServerControlAgentRuntime : IAppServerControlAgentRuntime
{
    internal const string ProviderName = "claude-cloud";
    internal const string RuntimeKindName = "claude-cloud";
    internal const string EnvironmentIdEnvVar = "TLBX_CLOUD_ENVIRONMENT_ID";

    private const string AnthropicApiBase = "https://api.anthropic.com";
    private const string OAuthTokenUrl = "https://platform.claude.com/v1/oauth/token";
    private const string ClaudeOAuthClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const string CcrBetaHeader = "ccr-byoc-2025-07-29";
    private const string AnthropicVersionHeader = "2023-06-01";
    private const string DefaultModel = "claude-sonnet-4-6";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan MaxTurnWait = TimeSpan.FromMinutes(30);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"^git@github\.com:(?<repo>[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+?)(?:\.git)?$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex GitHubSshRemoteRegex();

    [GeneratedRegex(@"^https?://github\.com/(?<repo>[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex GitHubHttpsRemoteRegex();

    private readonly Action<AppServerControlProviderEvent> _emit;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Lock _state = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HttpClient _http;
    private readonly HashSet<string> _seenEventUuids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);

    private AppServerControlAttachRuntimeRequest? _attachment;
    private AppServerControlQuickSettingsSummary _settings = CreateDefaultSettings();
    private string _sessionId = string.Empty;
    private string _userProfileDirectory = string.Empty;
    private string _workingDirectory = string.Empty;
    private string? _environmentId;
    private string? _gitHubRepoUrl;
    private string? _cloudSessionId;
    private string? _turnId;
    private bool _replayingHistory;
    private bool _ready;
    private bool _disposed;
    private long _sequence;
    private CancellationTokenSource? _activePollCts;
    private Task? _activePollTask;

    public ClaudeCloudAppServerControlAgentRuntime(
        Action<AppServerControlProviderEvent> emit,
        HttpMessageHandler? transport = null,
        TimeSpan? pollInterval = null)
    {
        _emit = emit;
        _pollInterval = pollInterval ?? PollInterval;
#pragma warning disable IDISP014
        _http = transport is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(30) }
            : new HttpClient(transport, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
#pragma warning restore IDISP014
    }

    private readonly TimeSpan _pollInterval;

    public string Provider => ProviderName;

    public async Task<HostCommandOutcome> ExecuteAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        await _commands.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (command.Type == "runtime.attach")
            {
                return await AttachAsync(command, ct).ConfigureAwait(false);
            }

            if (!_ready || !string.Equals(command.SessionId, _sessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Claude Cloud is not attached to this session.");
            }

            return command.Type switch
            {
                "runtime.configure" => Configure(command),
                "turn.start" => await StartTurnAsync(
                    command,
                    command.StartTurn ?? throw new InvalidOperationException("turn.start payload is required."),
                    ct).ConfigureAwait(false),
                "turn.interrupt" => await InterruptTurnAsync(command, ct).ConfigureAwait(false),
                "session.list" => await ListSessionsAsync(command, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Claude Cloud does not support '{command.Type}'.")
            };
        }
        finally
        {
            _commands.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        Task? pollTask;
        lock (_state)
        {
            _activePollCts?.Cancel();
            pollTask = _activePollTask;
            _activePollTask = null;
        }
        if (pollTask is not null)
        {
            try { await pollTask.ConfigureAwait(false); } catch { }
        }
        _activePollCts?.Dispose();
        _http.Dispose();
        _shutdown.Dispose();
        _commands.Dispose();
    }

    private async Task<HostCommandOutcome> AttachAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        var attach = command.AttachRuntime ?? throw new InvalidOperationException("runtime.attach payload is required.");
        if (!string.Equals(attach.Provider, Provider, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Claude Cloud runtime cannot attach provider '{attach.Provider}'.");
        }

        if (_attachment is not null)
        {
            if (!string.Equals(_sessionId, command.SessionId, StringComparison.Ordinal) ||
                (!string.IsNullOrWhiteSpace(attach.ResumeThreadId) &&
                 !string.IsNullOrWhiteSpace(_cloudSessionId) &&
                 !string.Equals(_cloudSessionId, attach.ResumeThreadId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Claude Cloud is already attached to another session.");
            }
            return Accepted(command);
        }

        _sessionId = command.SessionId;
        _attachment = attach;
        _workingDirectory = attach.WorkingDirectory ?? string.Empty;
        _userProfileDirectory = !string.IsNullOrWhiteSpace(attach.UserProfileDirectory)
            ? attach.UserProfileDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _settings = CreateDefaultSettings();

        // Verify subscription OAuth credentials upfront (auto-refresh if expired).
        var creds = await EnsureValidCredentialsAsync(ct).ConfigureAwait(false);

        if (attach.EnvironmentVariables.TryGetValue(EnvironmentIdEnvVar, out var envOverride) &&
            !string.IsNullOrWhiteSpace(envOverride))
        {
            _environmentId = envOverride.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(attach.AgentName) &&
                 attach.AgentName.StartsWith("env_", StringComparison.OrdinalIgnoreCase))
        {
            _environmentId = attach.AgentName.Trim();
        }

        if (string.IsNullOrWhiteSpace(_environmentId))
        {
            _environmentId = await ResolveDefaultCloudEnvironmentIdAsync(creds, ct).ConfigureAwait(false);
        }

        _gitHubRepoUrl = TryDetectGitHubRemoteUrl(_workingDirectory);

        var resumeId = AppServerControlQuickSettings.NormalizeOptionalValue(attach.ResumeThreadId);
        if (!string.IsNullOrWhiteSpace(resumeId))
        {
            _cloudSessionId = resumeId;
        }

        lock (_state)
        {
            Publish("agent.metadata.updated", e => e.AgentMetadataUpdated = new()
            {
                AgentName = "Claude Cloud",
                AvailableCommands = [],
                SupportsSessionList = true,
                SupportsSessionResume = true
            });
            PublishSettings();
            Publish("thread.ready", e => e.ThreadState = new()
            {
                State = "ready",
                StateLabel = _cloudSessionId is null ? "Intentional cloud thread" : "Ready",
                ProviderThreadId = _cloudSessionId ?? string.Empty
            });
        }

        var resumeRunning = false;
        if (!string.IsNullOrWhiteSpace(_cloudSessionId))
        {
            resumeRunning = await ReplayExistingSessionAsync(_cloudSessionId, creds, ct).ConfigureAwait(false);
        }

        lock (_state)
        {
            _ready = true;
            if (resumeRunning)
            {
                var resumedTurn = BeginTurn(emitStarted: true);
                StartTurnPollLoop(_cloudSessionId!, resumedTurn);
            }
            else
            {
                PublishSession("ready", "Ready");
            }
        }

        return Accepted(command);
    }

    private HostCommandOutcome Configure(AppServerControlHostCommandEnvelope command)
    {
        var req = command.Configure ?? throw new InvalidOperationException("runtime.configure payload is required.");
        lock (_state)
        {
            if (req.Settings.TryGetValue("model", out var modelEl) &&
                modelEl.ValueKind == JsonValueKind.String)
            {
                var nextModel = modelEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(nextModel))
                {
                    _settings.Model = nextModel;
                }
            }
            PublishSettings();
        }
        return Accepted(command);
    }

    private async Task<HostCommandOutcome> StartTurnAsync(
        AppServerControlHostCommandEnvelope command,
        AppServerControlTurnRequest request,
        CancellationToken ct)
    {
        var promptText = request.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(promptText))
        {
            throw new InvalidOperationException("Claude Cloud requires a text prompt.");
        }

        lock (_state)
        {
            if (_turnId is not null)
            {
                throw new InvalidOperationException("Wait for the active Claude Cloud turn to finish or interrupt it first.");
            }
            if (!string.IsNullOrWhiteSpace(request.Model))
            {
                _settings.Model = request.Model.Trim();
            }
        }

        var creds = await EnsureValidCredentialsAsync(ct).ConfigureAwait(false);
        var userEventUuid = Guid.NewGuid().ToString();
        string turnId;
        var isMaterializing = string.IsNullOrWhiteSpace(_cloudSessionId);

        lock (_state)
        {
            turnId = BeginTurn(emitStarted: true);
            _seenEventUuids.Add(userEventUuid);
            Publish("item.completed", e => e.Item = new()
            {
                ItemType = "user_message",
                Status = "completed",
                Title = "You",
                Detail = promptText
            }, item: userEventUuid, turn: turnId);
        }

        try
        {
            if (isMaterializing)
            {
                if (string.IsNullOrWhiteSpace(_environmentId))
                {
                    _environmentId = await ResolveDefaultCloudEnvironmentIdAsync(creds, ct).ConfigureAwait(false);
                }

                if (string.IsNullOrWhiteSpace(_environmentId))
                {
                    throw new InvalidOperationException(
                        "No active Anthropic Cloud environment was found for this account. Open claude.ai/code once to initialize your default environment.");
                }

                var created = await CreateCloudSessionAsync(creds, promptText, userEventUuid, ct).ConfigureAwait(false);
                _cloudSessionId = created.SessionId;
                lock (_state)
                {
                    Publish("thread.ready", e => e.ThreadState = new()
                    {
                        State = "ready",
                        StateLabel = "Ready",
                        ProviderThreadId = _cloudSessionId
                    });
                    if (!string.IsNullOrWhiteSpace(created.SessionUrl))
                    {
                        Publish("runtime.notice", e => e.RuntimeMessage = new()
                        {
                            Message = $"Claude Cloud session created ({_cloudSessionId})",
                            Detail = created.SessionUrl
                        }, turn: turnId);
                    }
                }
            }
            else
            {
                await SendFollowUpEventAsync(creds, _cloudSessionId!, promptText, userEventUuid, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            lock (_state)
            {
                CompleteTurn("failed", ex.Message);
            }
            throw;
        }

        lock (_state)
        {
            StartTurnPollLoop(_cloudSessionId!, turnId);
        }

        return TurnAccepted(command, turnId);
    }

    private async Task<HostCommandOutcome> InterruptTurnAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        string? cloudSessionId;
        string? turnId;
        CancellationTokenSource? pollCts;
        lock (_state)
        {
            cloudSessionId = _cloudSessionId;
            turnId = _turnId;
            pollCts = _activePollCts;
        }

        if (turnId is null)
        {
            return Accepted(command);
        }

        if (!string.IsNullOrWhiteSpace(cloudSessionId))
        {
            try
            {
                var creds = await EnsureValidCredentialsAsync(ct).ConfigureAwait(false);
                await SendInterruptControlRequestAsync(creds, cloudSessionId, ct).ConfigureAwait(false);
            }
            catch
            {
                // Always settle the local turn even if remote interrupt delivery fails.
            }
        }

        pollCts?.Cancel();
        lock (_state)
        {
            CompleteTurn("interrupted");
        }
        return Accepted(command, turnId);
    }

    private async Task<HostCommandOutcome> ListSessionsAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        var creds = await EnsureValidCredentialsAsync(ct).ConfigureAwait(false);
        using var doc = await SendJsonAsync(HttpMethod.Get, "/v1/sessions?limit=30", creds, null, ct).ConfigureAwait(false);
        var response = new AppServerControlSessionListResponse();
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array)
        {
            using var items = data.EnumerateArray();
            while (items.MoveNext())
            {
                var item = items.Current;
                var id = Text(item, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var status = Text(item, "session_status") ?? Text(item, "status");
                if (string.Equals(status, "archived", StringComparison.OrdinalIgnoreCase)) continue;
                response.Sessions.Add(new AppServerControlSessionListEntry
                {
                    SessionId = id,
                    Cwd = _workingDirectory,
                    Title = Text(item, "title") ?? id,
                    UpdatedAt = Text(item, "updated_at") ?? Text(item, "created_at")
                });
            }
        }

        return new HostCommandOutcome
        {
            Result = new AppServerControlHostCommandResultEnvelope
            {
                CommandId = command.CommandId,
                SessionId = command.SessionId,
                Status = "accepted",
                SessionList = response
            }
        };
    }

    private async Task<bool> ReplayExistingSessionAsync(string cloudSessionId, OAuthCredentials creds, CancellationToken ct)
    {
        var sessionRunning = false;
        try
        {
            using var sessionDoc = await SendJsonAsync(
                HttpMethod.Get,
                "/v1/sessions/" + Uri.EscapeDataString(cloudSessionId),
                creds,
                null,
                ct).ConfigureAwait(false);
            var status = Text(sessionDoc.RootElement, "session_status") ?? Text(sessionDoc.RootElement, "status");
            var bucket = Text(sessionDoc.RootElement, "status_bucket");
            sessionRunning = string.Equals(status, "running", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(bucket, "working", StringComparison.OrdinalIgnoreCase);
            var configuredModel = Text(sessionDoc.RootElement, "configured_model");
            if (!string.IsNullOrWhiteSpace(configuredModel))
            {
                lock (_state)
                {
                    _settings.Model = configuredModel;
                    PublishSettings();
                }
            }
        }
        catch
        {
            // Continue to event fetch; if the session does not exist it will surface cleanly there.
        }

        using var eventsDoc = await SendJsonAsync(
            HttpMethod.Get,
            "/v1/sessions/" + Uri.EscapeDataString(cloudSessionId) + "/events",
            creds,
            null,
            ct).ConfigureAwait(false);

        if (eventsDoc.RootElement.ValueKind != JsonValueKind.Object ||
            !eventsDoc.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            return sessionRunning;
        }

        lock (_state)
        {
            _replayingHistory = true;
            try
            {
                string? replayTurnId = null;
                using var enumerator = data.EnumerateArray();
                while (enumerator.MoveNext())
                {
                    var evt = enumerator.Current;
                    var uuid = Text(evt, "uuid");
                    if (!string.IsNullOrWhiteSpace(uuid) && !_seenEventUuids.Add(uuid))
                    {
                        continue;
                    }

                    var type = Text(evt, "type");
                    if (type == "user" && !IsToolResultOnlyUserEvent(evt))
                    {
                        if (replayTurnId is not null)
                        {
                            Publish("turn.completed", e => e.TurnCompleted = new()
                            {
                                State = "completed",
                                StateLabel = "Restored",
                                StopReason = "history_import"
                            }, turn: replayTurnId);
                        }
                        replayTurnId = "claude-cloud-history:" + (uuid ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
                        Publish("turn.started", e => e.TurnStarted = new() { IsReplay = true, Model = _settings.Model }, turn: replayTurnId);
                        ProjectEvent(evt, replayTurnId, isReplay: true);
                    }
                    else
                    {
                        ProjectEvent(evt, replayTurnId, isReplay: true);
                        if (type == "result" && replayTurnId is not null)
                        {
                            replayTurnId = null;
                        }
                    }
                }

                if (replayTurnId is not null && !sessionRunning)
                {
                    Publish("turn.completed", e => e.TurnCompleted = new()
                    {
                        State = "completed",
                        StateLabel = "Restored",
                        StopReason = "history_import"
                    }, turn: replayTurnId);
                }
            }
            finally
            {
                _replayingHistory = false;
            }
        }

        return sessionRunning;
    }

    private void StartTurnPollLoop(string cloudSessionId, string turnId)
    {
        _activePollCts?.Cancel();
        _activePollCts?.Dispose();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _activePollCts = linked;
        _activePollTask = PollTurnEventsAsync(cloudSessionId, turnId, linked.Token);
    }

    private async Task PollTurnEventsAsync(string cloudSessionId, string turnId, CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var consecutiveErrors = 0;

        try
        {
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow - startedAt < MaxTurnWait)
            {
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                try
                {
                    var creds = await EnsureValidCredentialsAsync(ct).ConfigureAwait(false);
                    using var eventsDoc = await SendJsonAsync(
                        HttpMethod.Get,
                        "/v1/sessions/" + Uri.EscapeDataString(cloudSessionId) + "/events",
                        creds,
                        null,
                        ct).ConfigureAwait(false);

                    consecutiveErrors = 0;
                    var turnFinished = false;
                    string finishState = "completed";
                    string? finishError = null;

                    if (eventsDoc.RootElement.ValueKind == JsonValueKind.Object &&
                        eventsDoc.RootElement.TryGetProperty("data", out var data) &&
                        data.ValueKind == JsonValueKind.Array)
                    {
                        lock (_state)
                        {
                            if (!string.Equals(_turnId, turnId, StringComparison.Ordinal))
                            {
                                return;
                            }

                            using var enumerator = data.EnumerateArray();
                            while (enumerator.MoveNext())
                            {
                                var evt = enumerator.Current;
                                var uuid = Text(evt, "uuid");
                                if (!string.IsNullOrWhiteSpace(uuid) && !_seenEventUuids.Add(uuid))
                                {
                                    continue;
                                }

                                var outcome = ProjectEvent(evt, turnId, isReplay: false);
                                if (outcome.Finished)
                                {
                                    turnFinished = true;
                                    finishState = outcome.State;
                                    finishError = outcome.Error;
                                }
                            }
                        }
                    }

                    if (!turnFinished)
                    {
                        // Also check session status in case the session ended or errored without a trailing result event.
                        var statusCheck = await TryReadSessionStatusAsync(cloudSessionId, creds, ct).ConfigureAwait(false);
                        if (statusCheck is "idle" or "completed" or "archived" or "failed" or "error")
                        {
                            turnFinished = true;
                            finishState = statusCheck is "failed" or "error" ? "failed" : "completed";
                        }
                    }

                    if (turnFinished)
                    {
                        lock (_state)
                        {
                            if (string.Equals(_turnId, turnId, StringComparison.Ordinal))
                            {
                                CompleteTurn(finishState, finishError);
                            }
                        }
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    consecutiveErrors++;
                    if (consecutiveErrors >= 6)
                    {
                        lock (_state)
                        {
                            if (string.Equals(_turnId, turnId, StringComparison.Ordinal))
                            {
                                CompleteTurn("failed", $"Claude Cloud polling failed: {ex.Message}");
                            }
                        }
                        return;
                    }
                }
            }

            if (!ct.IsCancellationRequested)
            {
                lock (_state)
                {
                    if (string.Equals(_turnId, turnId, StringComparison.Ordinal))
                    {
                        CompleteTurn("failed", "Claude Cloud turn timed out waiting for completion.");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled via interrupt or dispose.
        }
    }

    private readonly record struct EventProjectionOutcome(bool Finished, string State = "completed", string? Error = null);

    private EventProjectionOutcome ProjectEvent(JsonElement evt, string? turnId, bool isReplay)
    {
        var type = Text(evt, "type");
        var uuid = Text(evt, "uuid") ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var createdAt = TryParseTimestamp(Text(evt, "created_at")) ?? DateTimeOffset.UtcNow;

        switch (type)
        {
            case "user":
                ProjectUserEvent(evt, uuid, turnId, createdAt);
                return new EventProjectionOutcome(false);

            case "assistant":
                ProjectAssistantEvent(evt, uuid, turnId, createdAt);
                return new EventProjectionOutcome(false);

            case "env_manager_log":
                if (!isReplay)
                {
                    var logMessage = Text(Value(evt, "data"), "content");
                    if (!string.IsNullOrWhiteSpace(logMessage))
                    {
                        Publish("runtime.notice", e => e.RuntimeMessage = new()
                        {
                            Message = logMessage
                        }, turn: turnId, at: createdAt);
                    }
                }
                return new EventProjectionOutcome(false);

            case "result":
            {
                var isError = Value(evt, "is_error").ValueKind == JsonValueKind.True;
                var subtype = Text(evt, "subtype") ?? string.Empty;
                var errorText = isError ? (Text(evt, "result") ?? Text(evt, "error") ?? subtype) : null;
                var state = isError ? "failed"
                    : subtype.Contains("interrupt", StringComparison.OrdinalIgnoreCase) ? "interrupted"
                    : "completed";
                if (isReplay && turnId is not null)
                {
                    Publish("turn.completed", e => e.TurnCompleted = new()
                    {
                        State = state,
                        StateLabel = state == "completed" ? "Completed" : state == "interrupted" ? "Interrupted" : "Failed",
                        ErrorMessage = errorText
                    }, turn: turnId, at: createdAt);
                }
                return new EventProjectionOutcome(true, state, errorText);
            }

            case "control_request":
            {
                var subtype = Text(Value(evt, "request"), "subtype");
                if (string.Equals(subtype, "end_session", StringComparison.OrdinalIgnoreCase))
                {
                    return new EventProjectionOutcome(true, "completed");
                }
                return new EventProjectionOutcome(false);
            }

            default:
                return new EventProjectionOutcome(false);
        }
    }

    private void ProjectUserEvent(JsonElement evt, string uuid, string? turnId, DateTimeOffset createdAt)
    {
        var content = Value(evt, "message", "content");
        if (content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                Publish("item.completed", e => e.Item = new()
                {
                    ItemType = "user_message",
                    Status = "completed",
                    Title = "You",
                    Detail = text
                }, item: uuid, turn: turnId, at: createdAt);
            }
            return;
        }

        if (content.ValueKind != JsonValueKind.Array) return;

        var textParts = new List<string>();
        using var blocks = content.EnumerateArray();
        while (blocks.MoveNext())
        {
            var block = blocks.Current;
            var blockType = Text(block, "type");
            if (blockType == "text")
            {
                var text = Text(block, "text");
                if (!string.IsNullOrWhiteSpace(text)) textParts.Add(text);
            }
            else if (blockType == "tool_result")
            {
                var toolUseId = Text(block, "tool_use_id") ?? uuid;
                var isError = Value(block, "is_error").ValueKind == JsonValueKind.True;
                var output = ExtractToolResultText(Value(block, "content"));
                var toolName = _toolNames.TryGetValue(toolUseId, out var known) ? known : "Tool";
                Publish("item.completed", e => e.Item = new()
                {
                    ItemType = "tool_call",
                    Status = isError ? "failed" : "completed",
                    Title = toolName,
                    Detail = output
                }, item: toolUseId, turn: turnId, at: createdAt);
            }
        }

        if (textParts.Count > 0)
        {
            Publish("item.completed", e => e.Item = new()
            {
                ItemType = "user_message",
                Status = "completed",
                Title = "You",
                Detail = string.Join("\n", textParts)
            }, item: uuid, turn: turnId, at: createdAt);
        }
    }

    private void ProjectAssistantEvent(JsonElement evt, string uuid, string? turnId, DateTimeOffset createdAt)
    {
        var content = Value(evt, "message", "content");
        if (content.ValueKind != JsonValueKind.Array) return;

        var blockIndex = 0;
        using var blocks = content.EnumerateArray();
        while (blocks.MoveNext())
        {
            var block = blocks.Current;
            var blockType = Text(block, "type");
            var itemId = string.Create(CultureInfo.InvariantCulture, $"{uuid}:{blockIndex}");
            blockIndex++;

            if (blockType == "text")
            {
                var text = Text(block, "text");
                if (!string.IsNullOrWhiteSpace(text))
                {
                    Publish("item.completed", e => e.Item = new()
                    {
                        ItemType = "agent_message",
                        Status = "completed",
                        Title = "Claude Cloud",
                        Detail = text
                    }, item: itemId, turn: turnId, at: createdAt);
                }
            }
            else if (blockType == "thinking")
            {
                var thinking = Text(block, "thinking") ?? Text(block, "text");
                if (!string.IsNullOrWhiteSpace(thinking))
                {
                    Publish("item.completed", e => e.Item = new()
                    {
                        ItemType = "reasoning",
                        Status = "completed",
                        Title = "Thinking",
                        Detail = thinking
                    }, item: itemId, turn: turnId, at: createdAt);
                }
            }
            else if (blockType == "tool_use")
            {
                var toolId = Text(block, "id") ?? itemId;
                var toolName = Text(block, "name") ?? "Tool";
                _toolNames[toolId] = toolName;
                var inputEl = Value(block, "input");
                var summary = SummarizeToolInput(toolName, inputEl);
                Publish("item.started", e => e.Item = new()
                {
                    ItemType = "tool_call",
                    Status = "in_progress",
                    Title = toolName,
                    Detail = summary
                }, item: toolId, turn: turnId, at: createdAt);
            }
        }
    }

    private sealed record CreatedCloudSession(string SessionId, string? SessionUrl);

    private async Task<CreatedCloudSession> CreateCloudSessionAsync(
        OAuthCredentials creds,
        string promptText,
        string userEventUuid,
        CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(_settings.Model) ? DefaultModel : _settings.Model;
        var title = promptText.Length <= 80 ? promptText : string.Concat(promptText.AsSpan(0, 79), "…");

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("title", title);
            writer.WriteString("environment_id", _environmentId);
            writer.WritePropertyName("session_context");
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WritePropertyName("sources");
            writer.WriteStartArray();
            if (!string.IsNullOrWhiteSpace(_gitHubRepoUrl))
            {
                writer.WriteStartObject();
                writer.WriteString("type", "git_repository");
                writer.WriteString("url", _gitHubRepoUrl);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("outcomes");
            writer.WriteStartArray();
            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WritePropertyName("events");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("type", "event");
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            writer.WriteString("uuid", userEventUuid);
            writer.WriteString("session_id", string.Empty);
            writer.WriteString("type", "user");
            writer.WriteNull("parent_tool_use_id");
            writer.WritePropertyName("message");
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", promptText);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var payload = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        using var doc = await SendJsonAsync(HttpMethod.Post, "/v1/sessions", creds, payload, ct).ConfigureAwait(false);
        var sessionId = Text(doc.RootElement, "id");
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new InvalidOperationException("Anthropic Cloud did not return a session ID.");
        }

        var sessionUrl = Text(doc.RootElement, "session_url") ?? $"https://claude.ai/code/{sessionId}";
        return new CreatedCloudSession(sessionId, sessionUrl);
    }

    private async Task SendFollowUpEventAsync(
        OAuthCredentials creds,
        string cloudSessionId,
        string promptText,
        string userEventUuid,
        CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("events");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("uuid", userEventUuid);
            writer.WriteString("session_id", cloudSessionId);
            writer.WriteString("type", "user");
            writer.WriteNull("parent_tool_use_id");
            writer.WritePropertyName("message");
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", promptText);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var payload = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        using var _ = await SendJsonAsync(
            HttpMethod.Post,
            "/v1/sessions/" + Uri.EscapeDataString(cloudSessionId) + "/events",
            creds,
            payload,
            ct).ConfigureAwait(false);
    }

    private async Task SendInterruptControlRequestAsync(
        OAuthCredentials creds,
        string cloudSessionId,
        CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("events");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("uuid", Guid.NewGuid().ToString());
            writer.WriteString("session_id", cloudSessionId);
            writer.WriteString("type", "control_request");
            writer.WriteString("request_id", "req_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
            writer.WritePropertyName("request");
            writer.WriteStartObject();
            writer.WriteString("subtype", "interrupt");
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var payload = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        using var _ = await SendJsonAsync(
            HttpMethod.Post,
            "/v1/sessions/" + Uri.EscapeDataString(cloudSessionId) + "/events",
            creds,
            payload,
            ct).ConfigureAwait(false);
    }

    private async Task<string?> TryReadSessionStatusAsync(string cloudSessionId, OAuthCredentials creds, CancellationToken ct)
    {
        try
        {
            using var doc = await SendJsonAsync(
                HttpMethod.Get,
                "/v1/sessions/" + Uri.EscapeDataString(cloudSessionId),
                creds,
                null,
                ct).ConfigureAwait(false);
            return (Text(doc.RootElement, "session_status") ?? Text(doc.RootElement, "status"))?.ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ResolveDefaultCloudEnvironmentIdAsync(OAuthCredentials creds, CancellationToken ct)
    {
        try
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, "/v1/environment_providers", creds, null, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("environments", out var envs) ||
                envs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? fallback = null;
            using var enumerator = envs.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var env = enumerator.Current;
                var envId = Text(env, "environment_id") ?? Text(env, "id");
                if (string.IsNullOrWhiteSpace(envId)) continue;
                var state = Text(env, "state");
                if (!string.IsNullOrWhiteSpace(state) && !string.Equals(state, "active", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                fallback ??= envId;
                if (string.Equals(Text(env, "kind"), "anthropic_cloud", StringComparison.OrdinalIgnoreCase))
                {
                    return envId;
                }
            }

            return fallback;
        }
        catch
        {
            return null;
        }
    }

    private sealed record OAuthCredentials(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAtUtc, string? OrganizationUuid);

    private async Task<OAuthCredentials> EnsureValidCredentialsAsync(CancellationToken ct)
    {
        var creds = ReadCredentialsFromDisk(_userProfileDirectory)
            ?? throw new InvalidOperationException("Claude subscription login not found. Sign in with `claude` to use Anthropic Cloud.");

        var needsRefresh = creds.ExpiresAtUtc is { } exp && exp <= DateTimeOffset.UtcNow.AddMinutes(2);
        if (needsRefresh && !string.IsNullOrWhiteSpace(creds.RefreshToken))
        {
            var refreshed = await TryRefreshOAuthTokenAsync(creds, ct).ConfigureAwait(false);
            if (refreshed is not null)
            {
                return refreshed;
            }
        }

        return creds;
    }

    private async Task<OAuthCredentials?> TryRefreshOAuthTokenAsync(OAuthCredentials current, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(current.RefreshToken))
        {
            return null;
        }

        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("grant_type", "refresh_token");
                writer.WriteString("refresh_token", current.RefreshToken);
                writer.WriteString("client_id", ClaudeOAuthClientId);
                writer.WriteEndObject();
            }

            var json = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
            using var req = new HttpRequestMessage(HttpMethod.Post, OAuthTokenUrl)
            {
                Content = new StringContent(json, Utf8NoBom, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var newAccess = Text(doc.RootElement, "access_token");
            if (string.IsNullOrWhiteSpace(newAccess)) return null;

            var newRefresh = Text(doc.RootElement, "refresh_token") ?? current.RefreshToken;
            var expiresIn = Value(doc.RootElement, "expires_in").ValueKind == JsonValueKind.Number &&
                            Value(doc.RootElement, "expires_in").TryGetInt64(out var secs)
                ? secs
                : 28_800;
            var newExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);

            TryPersistRefreshedCredentials(_userProfileDirectory, newAccess, newRefresh, newExpiresAt);
            return new OAuthCredentials(newAccess, newRefresh, newExpiresAt, current.OrganizationUuid);
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        OAuthCredentials creds,
        string? jsonBody,
        CancellationToken ct)
    {
        var activeCreds = creds;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(method, AnthropicApiBase + relativePath);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + activeCreds.AccessToken);
            req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersionHeader);
            req.Headers.TryAddWithoutValidation("anthropic-beta", CcrBetaHeader);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (!string.IsNullOrWhiteSpace(activeCreds.OrganizationUuid))
            {
                req.Headers.TryAddWithoutValidation("x-organization-uuid", activeCreds.OrganizationUuid);
            }
            if (jsonBody is not null)
            {
                req.Content = new StringContent(jsonBody, Utf8NoBom, "application/json");
            }

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && !string.IsNullOrWhiteSpace(activeCreds.RefreshToken))
            {
                var refreshed = await TryRefreshOAuthTokenAsync(activeCreds, ct).ConfigureAwait(false);
                if (refreshed is not null)
                {
                    activeCreds = refreshed;
                    continue;
                }
            }

            if (!resp.IsSuccessStatusCode)
            {
                var statusCode = (int)resp.StatusCode;
                var message = ExtractAnthropicErrorMessage(body)
                    ?? string.Create(CultureInfo.InvariantCulture, $"HTTP {statusCode}");
                throw new InvalidOperationException($"Anthropic Cloud request failed: {message}");
            }

            return string.IsNullOrWhiteSpace(body) ? JsonDocument.Parse("{}") : JsonDocument.Parse(body);
        }

        throw new InvalidOperationException("Anthropic Cloud authentication failed. Run `claude` to sign in again.");
    }

    private static OAuthCredentials? ReadCredentialsFromDisk(string profileDir)
    {
        if (string.IsNullOrWhiteSpace(profileDir)) return null;
        var path = Path.Combine(profileDir, ".claude", ".credentials.json");
        if (!File.Exists(path)) return null;

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var oauth = Value(doc.RootElement, "claudeAiOauth");
            if (oauth.ValueKind != JsonValueKind.Object) return null;

            var access = Text(oauth, "accessToken");
            if (string.IsNullOrWhiteSpace(access)) return null;
            var refresh = Text(oauth, "refreshToken");
            var orgUuid = Text(oauth, "organizationUuid") ?? ReadOrgUuidFromClaudeConfig(profileDir);
            DateTimeOffset? expiresAt = null;
            var expEl = Value(oauth, "expiresAt");
            if (expEl.ValueKind == JsonValueKind.Number && expEl.TryGetInt64(out var ms) && ms > 0)
            {
                expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            return new OAuthCredentials(access, refresh, expiresAt, orgUuid);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadOrgUuidFromClaudeConfig(string profileDir)
    {
        var path = Path.Combine(profileDir, ".claude.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            return Text(Value(doc.RootElement, "oauthAccount"), "organizationUuid");
        }
        catch
        {
            return null;
        }
    }

    private static void TryPersistRefreshedCredentials(
        string profileDir,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc)
    {
        var path = Path.Combine(profileDir, ".claude", ".credentials.json");
        if (!File.Exists(path)) return;
        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
            var node = JsonNode.Parse(raw) as JsonObject;
            if (node?["claudeAiOauth"] is not JsonObject oauth) return;
            oauth["accessToken"] = accessToken;
            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                oauth["refreshToken"] = refreshToken;
            }
            oauth["expiresAt"] = expiresAtUtc.ToUnixTimeMilliseconds();
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, node.ToJsonString(), Utf8NoBom);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // Best-effort persistence; in-memory token remains valid for this runtime.
        }
    }

    internal static string? NormalizeGitHubRemoteUrl(string? rawRemoteUrl)
    {
        if (string.IsNullOrWhiteSpace(rawRemoteUrl)) return null;
        var trimmed = rawRemoteUrl.Trim();
        var ssh = GitHubSshRemoteRegex().Match(trimmed);
        if (ssh.Success)
        {
            return $"https://github.com/{ssh.Groups["repo"].Value}";
        }
        var https = GitHubHttpsRemoteRegex().Match(trimmed);
        if (https.Success)
        {
            return $"https://github.com/{https.Groups["repo"].Value}";
        }
        return null;
    }

    private static string? TryDetectGitHubRemoteUrl(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }

        var fromConfig = TryReadOriginUrlFromGitConfig(workingDirectory);
        if (!string.IsNullOrWhiteSpace(fromConfig))
        {
            return NormalizeGitHubRemoteUrl(fromConfig);
        }

        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("remote");
            psi.ArgumentList.Add("get-url");
            psi.ArgumentList.Add("origin");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(2000) || proc.ExitCode != 0)
            {
                return null;
            }
            return NormalizeGitHubRemoteUrl(stdout);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadOriginUrlFromGitConfig(string workingDirectory)
    {
        try
        {
            var dir = new DirectoryInfo(workingDirectory);
            while (dir is not null)
            {
                var configPath = Path.Combine(dir.FullName, ".git", "config");
                if (File.Exists(configPath))
                {
                    var inOrigin = false;
                    foreach (var rawLine in File.ReadLines(configPath))
                    {
                        var line = rawLine.Trim();
                        if (line.Length == 0 || line[0] is '#' or ';') continue;
                        if (line[0] == '[')
                        {
                            inOrigin = string.Equals(line, "[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                            continue;
                        }

                        if (inOrigin && line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
                        {
                            var eq = line.IndexOf('=', StringComparison.Ordinal);
                            if (eq > 0)
                            {
                                var url = line[(eq + 1)..].Trim();
                                if (url.Length > 0) return url;
                            }
                        }
                    }

                    return null;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
            // Fall through to git CLI.
        }

        return null;
    }

    private string BeginTurn(bool emitStarted)
    {
        _turnId = "claude-cloud-turn-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        PublishSettings();
        PublishSession("running", "Running");
        if (emitStarted)
        {
            Publish("turn.started", e => e.TurnStarted = new() { Model = _settings.Model });
        }
        return _turnId;
    }

    private void CompleteTurn(string state, string? error = null)
    {
        if (_turnId is null) return;
        var turn = _turnId;
        _turnId = null;
        Publish("turn.completed", e => e.TurnCompleted = new()
        {
            State = state,
            StateLabel = state == "completed" ? "Completed" : state == "interrupted" ? "Interrupted" : "Failed",
            ErrorMessage = error
        }, turn: turn);
        PublishSession("ready", "Ready");
    }

    private void PublishSession(string state, string label) =>
        Publish(state == "ready" ? "session.ready" : "session.state.changed",
            e => e.SessionState = new() { State = state, StateLabel = label });

    private void PublishSettings() =>
        Publish("quick-settings.updated", e => e.QuickSettingsUpdated = AppServerControlQuickSettings.ToPayload(_settings));

    private void Publish(
        string type,
        Action<AppServerControlProviderEvent> configure,
        string? item = null,
        string? turn = null,
        DateTimeOffset? at = null)
    {
        var evt = new AppServerControlProviderEvent
        {
            IsReplay = _replayingHistory,
            Sequence = Interlocked.Increment(ref _sequence),
            EventId = "evt-claude-cloud-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            SessionId = _sessionId,
            Provider = Provider,
            ThreadId = _cloudSessionId ?? string.Empty,
            TurnId = turn ?? _turnId,
            ItemId = item,
            Type = type,
            CreatedAt = at ?? DateTimeOffset.UtcNow,
            Raw = new() { Source = "claude.cloud", Method = type, PayloadOmitted = true }
        };
        configure(evt);
        _emit(evt);
    }

    private static AppServerControlQuickSettingsSummary CreateDefaultSettings() => new()
    {
        Model = DefaultModel,
        ModelOptions =
        [
            new AppServerControlQuickSettingsOption { Value = "claude-sonnet-4-6", Label = "Claude Sonnet 4.6" },
            new AppServerControlQuickSettingsOption { Value = "claude-opus-4-6", Label = "Claude Opus 4.6" },
            new AppServerControlQuickSettingsOption { Value = "claude-haiku-4-5-20251001", Label = "Claude Haiku 4.5" }
        ]
    };

    private static HostCommandOutcome Accepted(AppServerControlHostCommandEnvelope command, string? turn = null) => new()
    {
        Result = new()
        {
            CommandId = command.CommandId,
            SessionId = command.SessionId,
            Status = "accepted",
            Accepted = new() { SessionId = command.SessionId, TurnId = turn }
        }
    };

    private HostCommandOutcome TurnAccepted(AppServerControlHostCommandEnvelope command, string turn)
    {
        var accepted = Accepted(command, turn);
        accepted.Result.TurnStarted = new()
        {
            SessionId = _sessionId,
            Provider = Provider,
            ThreadId = _cloudSessionId ?? string.Empty,
            TurnId = turn,
            QuickSettings = new()
            {
                Model = _settings.Model,
                ModelOptions = AppServerControlQuickSettings.CloneOptions(_settings.ModelOptions)
            }
        };
        return accepted;
    }

    private static bool IsToolResultOnlyUserEvent(JsonElement evt)
    {
        var content = Value(evt, "message", "content");
        if (content.ValueKind != JsonValueKind.Array) return false;
        var hasToolResult = false;
        using var blocks = content.EnumerateArray();
        while (blocks.MoveNext())
        {
            var type = Text(blocks.Current, "type");
            if (type == "tool_result") hasToolResult = true;
            else if (type == "text" && !string.IsNullOrWhiteSpace(Text(blocks.Current, "text"))) return false;
        }
        return hasToolResult;
    }

    private static string ExtractToolResultText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array) return string.Empty;
        var parts = new List<string>();
        using var blocks = content.EnumerateArray();
        while (blocks.MoveNext())
        {
            var text = Text(blocks.Current, "text");
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
        }
        return string.Join("\n", parts);
    }

    private static string SummarizeToolInput(string toolName, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return string.Empty;
        var preferred = Text(input, "command")
            ?? Text(input, "file_path")
            ?? Text(input, "path")
            ?? Text(input, "pattern")
            ?? Text(input, "query")
            ?? Text(input, "description");
        if (!string.IsNullOrWhiteSpace(preferred)) return preferred;
        var raw = input.GetRawText();
        return raw.Length <= 240 ? raw : string.Concat(raw.AsSpan(0, 239), "…");
    }

    private static string? ExtractAnthropicErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return Text(Value(doc.RootElement, "error"), "message") ?? Text(doc.RootElement, "message");
        }
        catch
        {
            return body.Length <= 200 ? body : body[..200];
        }
    }

    private static DateTimeOffset? TryParseTimestamp(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private static string? Text(JsonElement root, string property) =>
        Value(root, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static JsonElement Value(JsonElement root, params string[] path)
    {
        foreach (var key in path)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out root)) return default;
        }
        return root;
    }
}
