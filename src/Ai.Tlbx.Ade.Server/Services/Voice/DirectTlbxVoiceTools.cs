using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Elevated;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.VoiceAssistant.Interfaces;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

internal sealed record DirectVoiceToolContext(
    TtyHostSessionManager SessionManager,
    SessionSupervisorService Supervisor,
    SessionAppServerControlRuntimeService AcpRuntime,
    AiCliProfileService ProfileService,
    ElevatedExecutionService? Elevated,
    Action<string> NotifySelectSession,
    Func<string, string, string, CancellationToken, Task<bool>> RequestConfirmationAsync,
    CancellationToken Cancellation);

/// <summary>
/// Direct server-side IVoiceTool implementations for Gemini 4 Live so the live model reads and steers
/// ACP and terminal sessions directly without a separate worker model or browser DOM roundtrips.
/// </summary>
internal static class DirectTlbxVoiceTools
{
    internal static List<IVoiceTool> CreateTools(DirectVoiceToolContext ctx) =>
    [
        new ListSessionsTool(ctx),
        new ReadSessionTool(ctx),
        new SendPromptTool(ctx),
        new InterruptSessionTool(ctx),
        new CreateAcpSessionTool(ctx),
        new CreateTerminalSessionTool(ctx),
        new ResolveApprovalTool(ctx),
        new SelectSessionTool(ctx),
        new CloseSessionTool(ctx)
    ];

    private static JsonObject ParseArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
    }

    private static string? GetString(JsonObject obj, string snakeKey, string? camelKey = null)
    {
        if (obj[snakeKey] is JsonValue sv && sv.TryGetValue<string>(out var s)) return s;
        if (camelKey is not null && obj[camelKey] is JsonValue cv && cv.TryGetValue<string>(out var c)) return c;
        return null;
    }

    private static bool GetBool(JsonObject obj, string snakeKey, string? camelKey = null, bool defaultValue = false)
    {
        if (obj[snakeKey] is JsonValue sv && sv.TryGetValue<bool>(out var b)) return b;
        if (camelKey is not null && obj[camelKey] is JsonValue cv && cv.TryGetValue<bool>(out var cb)) return cb;
        return defaultValue;
    }

    private static int GetInt(JsonObject obj, string snakeKey, string? camelKey = null, int defaultValue = 0)
    {
        if (obj[snakeKey] is JsonValue sv && sv.TryGetValue<int>(out var i)) return i;
        if (camelKey is not null && obj[camelKey] is JsonValue cv && cv.TryGetValue<int>(out var ci)) return ci;
        return defaultValue;
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var trimmed = value.Trim();
        return trimmed.Length <= maxChars ? trimmed : string.Concat(trimmed.AsSpan(0, maxChars - 1), "…");
    }

    private static string ErrorJson(string message) =>
        new JsonObject { ["success"] = false, ["error"] = message }.ToJsonString();

    private static bool IsAcpSession(SessionInfoDto dto, SessionAppServerControlRuntimeService acp) =>
        dto.AppServerControlOnly || dto.HasAppServerControlHistory || acp.HasHistory(dto.Id);

    // ---- 1. list_sessions ----
    private sealed class ListSessionsTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Include hidden/background sessions if true. Default false.")]
            public bool? IncludeBackground { get; set; }
        }

        public string Name => "list_sessions";
        public string Description => "List all live tlbx ACP agent sessions and terminal sessions with IDs, titles, status, attention state, working directory, and any pending approvals.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var includeBg = GetBool(args, "include_background", "includeBackground", false);
            var list = ctx.SessionManager.GetSessionList(includeHidden: includeBg);
            var sessionsArr = new JsonArray();

            foreach (var session in list.Sessions)
            {
                if (!includeBg && session.IsBackground) continue;
                session.Supervisor = ctx.Supervisor.Describe(session);
                session.HasAppServerControlHistory = ctx.AcpRuntime.HasHistory(session.Id);
                var isAcp = IsAcpSession(session, ctx.AcpRuntime);

                var pendingRequests = new JsonArray();
                string? currentTurnState = null;
                if (isAcp)
                {
                    var win = await ctx.AcpRuntime.GetHistoryWindowAsync(session.Id, count: 4, ct: ctx.Cancellation).ConfigureAwait(false);
                    if (win is not null)
                    {
                        currentTurnState = win.CurrentTurn.State;
                        foreach (var req in win.Requests.Where(r => string.Equals(r.State, "pending", StringComparison.OrdinalIgnoreCase)))
                        {
                            pendingRequests.Add(FormatAcpRequest(req));
                        }
                    }
                }

                sessionsArr.Add(new JsonObject
                {
                    ["id"] = session.Id,
                    ["title"] = !string.IsNullOrWhiteSpace(session.Topic) ? session.Topic : !string.IsNullOrWhiteSpace(session.Name) ? session.Name : session.Id,
                    ["surface"] = isAcp ? "acp" : "terminal",
                    ["profile"] = session.ProfileHint ?? session.Supervisor?.Profile ?? session.ShellType,
                    ["state"] = currentTurnState ?? session.Supervisor?.State ?? "unknown",
                    ["needsAttention"] = session.Supervisor?.NeedsAttention == true || pendingRequests.Count > 0,
                    ["attentionReason"] = session.Supervisor?.AttentionReason,
                    ["workingDirectory"] = session.CurrentDirectory,
                    ["pendingRequests"] = pendingRequests
                });
            }

            var elevatedArr = new JsonArray();
            if (ctx.Elevated is not null)
            {
                var snap = ctx.Elevated.GetSnapshot();
                foreach (var item in snap.Items.Where(i => string.Equals(i.State, "pending", StringComparison.OrdinalIgnoreCase)))
                {
                    elevatedArr.Add(new JsonObject
                    {
                        ["requestId"] = item.RequestId,
                        ["sessionId"] = item.SessionId,
                        ["sessionLabel"] = item.SessionLabel,
                        ["purpose"] = item.Purpose,
                        ["command"] = string.Join(' ', new[] { item.Executable }.Concat(item.Args).Where(s => !string.IsNullOrWhiteSpace(s))),
                        ["requiresPassword"] = item.RequiresPassword
                    });
                }
            }

            return new JsonObject
            {
                ["success"] = true,
                ["sessionCount"] = sessionsArr.Count,
                ["sessions"] = sessionsArr,
                ["pendingElevatedApprovals"] = elevatedArr
            }.ToJsonString();
        }
    }

    // ---- 2. read_session ----
    private sealed class ReadSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Target session ID from list_sessions.")]
            public string SessionId { get; set; } = "";

            [Description("Maximum recent conversation entries (ACP, default 10, max 25) or tail lines (terminal, default 50, max 150).")]
            public int? Limit { get; set; }
        }

        public string Name => "read_session";
        public string Description => "Read the live conversation turns, streaming assistant output, and pending approvals/questions of an ACP session, or clean recent terminal output of a shell session.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId")?.Trim();
            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required.");

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");
            dto.Supervisor = ctx.Supervisor.Describe(dto);
            dto.HasAppServerControlHistory = ctx.AcpRuntime.HasHistory(sessionId);

            var isAcp = IsAcpSession(dto, ctx.AcpRuntime);
            if (isAcp)
            {
                var count = Math.Clamp(GetInt(args, "limit", defaultValue: 10), 1, 25);
                var win = await ctx.AcpRuntime.GetHistoryWindowAsync(sessionId, count: count * 2, ct: ctx.Cancellation).ConfigureAwait(false);
                if (win is null) return ErrorJson($"ACP history unavailable for session '{sessionId}'.");

                var turns = new JsonArray();
                foreach (var item in win.History.TakeLast(count * 2))
                {
                    if (turns.Count >= count) break;
                    var kind = item.Kind.ToLowerInvariant();
                    if (kind is "user" or "assistant")
                    {
                        var body = Truncate(item.Body, 1400);
                        if (body.Length == 0) continue;
                        turns.Add(new JsonObject
                        {
                            ["role"] = kind,
                            ["text"] = body,
                            ["status"] = item.Status
                        });
                    }
                    else if (kind == "error" || !string.IsNullOrWhiteSpace(item.Title))
                    {
                        var detail = Truncate(string.IsNullOrWhiteSpace(item.Body) ? item.CommandText : item.Body, 400);
                        turns.Add(new JsonObject
                        {
                            ["role"] = kind,
                            ["title"] = item.Title,
                            ["status"] = item.Status,
                            ["detail"] = detail
                        });
                    }
                }

                var pending = new JsonArray();
                foreach (var req in win.Requests.Where(r => string.Equals(r.State, "pending", StringComparison.OrdinalIgnoreCase)))
                {
                    pending.Add(FormatAcpRequest(req));
                }

                return new JsonObject
                {
                    ["success"] = true,
                    ["sessionId"] = sessionId,
                    ["title"] = !string.IsNullOrWhiteSpace(dto.Topic) ? dto.Topic : dto.Name,
                    ["surface"] = "acp",
                    ["provider"] = win.Provider,
                    ["turnState"] = win.CurrentTurn.State,
                    ["turnLabel"] = win.CurrentTurn.StateLabel,
                    ["model"] = win.CurrentTurn.Model ?? win.QuickSettings.Model,
                    ["streamingText"] = Truncate(win.Streams.AssistantText, 1800),
                    ["pendingRequests"] = pending,
                    ["recentTurns"] = turns
                }.ToJsonString();
            }

            var lines = Math.Clamp(GetInt(args, "limit", defaultValue: 50), 5, 150);
            var snapshot = await ctx.SessionManager.GetBufferAsync(sessionId, ct: ctx.Cancellation).ConfigureAwait(false);
            var decoded = snapshot is null ? "" : TerminalOutputSanitizer.StripEscapeSequences(TerminalOutputSanitizer.Decode(snapshot.Data));
            var tail = TerminalOutputSanitizer.TailLines(decoded, lines, out _, out _);

            return new JsonObject
            {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["title"] = !string.IsNullOrWhiteSpace(dto.Topic) ? dto.Topic : dto.Name,
                ["surface"] = "terminal",
                ["state"] = dto.Supervisor?.State ?? "unknown",
                ["workingDirectory"] = dto.CurrentDirectory,
                ["tail"] = Truncate(tail, 6000)
            }.ToJsonString();
        }
    }

    // ---- 3. send_prompt ----
    private sealed class SendPromptTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Target session ID from list_sessions.")]
            public string SessionId { get; set; } = "";

            [Description("The prompt or instruction to send to the agent or terminal.")]
            public string Prompt { get; set; } = "";

            [Description("Set true only if the user explicitly asked to interrupt current work before sending.")]
            public bool? InterruptFirst { get; set; }
        }

        public string Name => "send_prompt";
        public string Description => "Send a prompt/task directly to an existing ACP agent session (preferred) or terminal session.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId")?.Trim();
            var prompt = GetString(args, "prompt", "text")?.Trim();
            var interruptFirst = GetBool(args, "interrupt_first", "interruptFirst", false);

            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required.");
            if (string.IsNullOrWhiteSpace(prompt)) return ErrorJson("prompt is required.");

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");
            var isAcp = IsAcpSession(dto, ctx.AcpRuntime);

            if (isAcp)
            {
                if (interruptFirst)
                {
                    try
                    {
                        await ctx.AcpRuntime.InterruptTurnAsync(sessionId, new AppServerControlInterruptRequest(), ctx.Cancellation).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort interrupt before sending prompt
                    }
                }

                var accepted = await ctx.AcpRuntime.TrySendPromptAsync(
                    sessionId,
                    new SessionPromptRequest { Text = prompt, InterruptFirst = false },
                    ctx.Cancellation).ConfigureAwait(false);

                return new JsonObject
                {
                    ["success"] = accepted,
                    ["sessionId"] = sessionId,
                    ["surface"] = "acp",
                    ["status"] = accepted ? "prompt_submitted" : "acp_runtime_unavailable"
                }.ToJsonString();
            }

            if (interruptFirst)
            {
                await ctx.SessionManager.SendInputAsync(sessionId, "\x03"u8.ToArray(), userInput: true, ctx.Cancellation).ConfigureAwait(false);
                await Task.Delay(150, ctx.Cancellation).ConfigureAwait(false);
            }
            var bytes = Encoding.UTF8.GetBytes(prompt + "\r");
            await ctx.SessionManager.SendInputAsync(sessionId, bytes, userInput: true, ctx.Cancellation).ConfigureAwait(false);

            return new JsonObject
            {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["surface"] = "terminal",
                ["status"] = "input_sent"
            }.ToJsonString();
        }
    }

    // ---- 4. interrupt_session ----
    private sealed class InterruptSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Target session ID to interrupt/stop.")]
            public string SessionId { get; set; } = "";
        }

        public string Name => "interrupt_session";
        public string Description => "Interrupt a currently running ACP agent turn or send Ctrl+C to a terminal session.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId")?.Trim();
            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required.");

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");

            if (IsAcpSession(dto, ctx.AcpRuntime))
            {
                var res = await ctx.AcpRuntime.InterruptTurnAsync(sessionId, new AppServerControlInterruptRequest(), ctx.Cancellation).ConfigureAwait(false);
                return new JsonObject
                {
                    ["success"] = true,
                    ["sessionId"] = sessionId,
                    ["surface"] = "acp",
                    ["status"] = res.Status
                }.ToJsonString();
            }

            await ctx.SessionManager.SendInputAsync(sessionId, "\x03"u8.ToArray(), userInput: true, ctx.Cancellation).ConfigureAwait(false);
            return new JsonObject
            {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["surface"] = "terminal",
                ["status"] = "ctrl_c_sent"
            }.ToJsonString();
        }
    }

    // ---- 5. create_acp_session ----
    private sealed class CreateAcpSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Agent provider profile: codex, claude, antigravity, or opencode. Defaults to codex.")]
            public string? Profile { get; set; }

            [Description("Working directory path for the new session.")]
            public string? WorkingDirectory { get; set; }

            [Description("Short descriptive topic/title for the session.")]
            public string? Topic { get; set; }

            [Description("Optional initial task/prompt to send immediately after starting the ACP session.")]
            public string? InitialPrompt { get; set; }
        }

        public string Name => "create_acp_session";
        public string Description => "Create a new native ACP Agent Controller session (codex, claude, antigravity, or opencode) with optional working directory, topic, and initial prompt.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var requestedProfile = GetString(args, "profile") ?? "codex";
            var profile = ctx.ProfileService.NormalizeProfile(requestedProfile);
            if (profile == AiCliProfileService.UnknownProfile || !ctx.AcpRuntime.IsEnabledFor(profile))
            {
                return ErrorJson($"ACP profile '{requestedProfile}' is not available on this host.");
            }

            var cwd = GetString(args, "working_directory", "workingDirectory")?.Trim();
            if (!string.IsNullOrWhiteSpace(cwd) && !Directory.Exists(cwd))
            {
                return ErrorJson($"Working directory '{cwd}' does not exist.");
            }

            var created = await ctx.SessionManager.CreateSessionAsync(
                shellType: null,
                cols: 120,
                rows: 36,
                workingDirectory: string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                ct: ctx.Cancellation).ConfigureAwait(false);

            if (created is null) return ErrorJson("Failed to create session.");

            var sessionId = created.Id;
            ctx.SessionManager.SetProfileHint(sessionId, profile);
            ctx.SessionManager.SetAppServerControlOnly(sessionId, true);

            var topic = GetString(args, "topic")?.Trim();
            if (!string.IsNullOrWhiteSpace(topic))
            {
                ctx.SessionManager.SetSessionTopic(sessionId, topic);
            }

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is not null)
            {
                dto.Supervisor = ctx.Supervisor.Describe(dto);
                await ctx.AcpRuntime.EnsureAttachedAsync(sessionId, dto, null, ctx.Cancellation).ConfigureAwait(false);
            }

            var initialPrompt = GetString(args, "initial_prompt", "initialPrompt")?.Trim();
            var promptSent = false;
            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                promptSent = await ctx.AcpRuntime.TrySendPromptAsync(
                    sessionId,
                    new SessionPromptRequest { Text = initialPrompt },
                    ctx.Cancellation).ConfigureAwait(false);
            }

            ctx.NotifySelectSession(sessionId);

            return new JsonObject
            {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["profile"] = profile,
                ["topic"] = topic,
                ["workingDirectory"] = created.CurrentDirectory,
                ["promptSent"] = promptSent
            }.ToJsonString();
        }
    }

    // ---- 6. create_terminal_session ----
    private sealed class CreateTerminalSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Optional shell type (e.g. pwsh, bash, zsh).")]
            public string? ShellType { get; set; }

            [Description("Optional working directory path.")]
            public string? WorkingDirectory { get; set; }
        }

        public string Name => "create_terminal_session";
        public string Description => "Create a standard shell terminal session.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var shell = GetString(args, "shell_type", "shellType")?.Trim();
            var cwd = GetString(args, "working_directory", "workingDirectory")?.Trim();
            if (!string.IsNullOrWhiteSpace(cwd) && !Directory.Exists(cwd))
            {
                return ErrorJson($"Working directory '{cwd}' does not exist.");
            }

            var created = await ctx.SessionManager.CreateSessionAsync(
                shellType: string.IsNullOrWhiteSpace(shell) ? null : shell,
                cols: 120,
                rows: 36,
                workingDirectory: string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                ct: ctx.Cancellation).ConfigureAwait(false);

            if (created is null) return ErrorJson("Failed to create terminal session.");

            ctx.NotifySelectSession(created.Id);
            return new JsonObject
            {
                ["success"] = true,
                ["sessionId"] = created.Id,
                ["shell"] = created.ShellType,
                ["workingDirectory"] = created.CurrentDirectory
            }.ToJsonString();
        }
    }

    // ---- 7. resolve_approval ----
    private sealed class ResolveApprovalTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Kind of request: 'acp_approval', 'acp_question', or 'elevated'.")]
            public string Kind { get; set; } = "acp_approval";

            [Description("Session ID (required for acp_approval and acp_question).")]
            public string? SessionId { get; set; }

            [Description("Pending request ID from list_sessions or read_session.")]
            public string RequestId { get; set; } = "";

            [Description("True to approve/accept, false to deny/decline (for acp_approval and elevated).")]
            public bool? Approve { get; set; }

            [Description("Optional option ID for ACP permission requests.")]
            public string? OptionId { get; set; }

            [Description("Question ID when answering an acp_question request.")]
            public string? QuestionId { get; set; }

            [Description("Answer text when answering an acp_question request.")]
            public string? Answer { get; set; }
        }

        public string Name => "resolve_approval";
        public string Description => "Approve or deny a pending ACP tool approval, answer an ACP user question, or approve/deny a passwordless elevated command request after explicit user instruction.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var kind = (GetString(args, "kind") ?? "acp_approval").Trim().ToLowerInvariant();
            var requestId = GetString(args, "request_id", "requestId")?.Trim();
            var sessionId = GetString(args, "session_id", "sessionId")?.Trim();
            var approve = GetBool(args, "approve", defaultValue: true);

            if (string.IsNullOrWhiteSpace(requestId)) return ErrorJson("request_id is required.");

            if (kind == "elevated")
            {
                if (ctx.Elevated is null) return ErrorJson("Elevated execution service unavailable.");
                if (approve)
                {
                    var item = await ctx.Elevated.ApproveAsync(requestId, new ElevatedApprovalRequest(), ctx.Cancellation).ConfigureAwait(false);
                    return new JsonObject { ["success"] = true, ["kind"] = kind, ["requestId"] = requestId, ["state"] = item.State }.ToJsonString();
                }
                var denied = ctx.Elevated.Deny(requestId, "Denied via Voice");
                return new JsonObject { ["success"] = true, ["kind"] = kind, ["requestId"] = requestId, ["state"] = denied.State }.ToJsonString();
            }

            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required for ACP requests.");

            if (kind == "acp_question")
            {
                var questionId = GetString(args, "question_id", "questionId")?.Trim();
                var answer = GetString(args, "answer")?.Trim();
                if (string.IsNullOrWhiteSpace(questionId) || string.IsNullOrWhiteSpace(answer))
                {
                    return ErrorJson("question_id and answer are required for acp_question.");
                }
                var res = await ctx.AcpRuntime.ResolveUserInputAsync(
                    sessionId,
                    requestId,
                    new AppServerControlUserInputAnswerRequest
                    {
                        Answers = [new AppServerControlAnsweredQuestion { QuestionId = questionId, Answers = [answer] }]
                    },
                    ctx.Cancellation).ConfigureAwait(false);
                return new JsonObject { ["success"] = true, ["kind"] = kind, ["requestId"] = requestId, ["status"] = res.Status }.ToJsonString();
            }

            var optionId = GetString(args, "option_id", "optionId")?.Trim();
            var decisionRes = await ctx.AcpRuntime.ResolveRequestAsync(
                sessionId,
                requestId,
                new AppServerControlRequestDecisionRequest
                {
                    Decision = approve ? "accept" : "decline",
                    OptionId = string.IsNullOrWhiteSpace(optionId) ? null : optionId
                },
                ctx.Cancellation).ConfigureAwait(false);

            return new JsonObject
            {
                ["success"] = true,
                ["kind"] = "acp_approval",
                ["requestId"] = requestId,
                ["decision"] = decisionRes.Decision ?? (approve ? "accept" : "decline"),
                ["status"] = decisionRes.Status
            }.ToJsonString();
        }
    }

    // ---- 8. select_session ----
    private sealed class SelectSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Session ID to bring to focus in the user's UI.")]
            public string SessionId { get; set; } = "";
        }

        public string Name => "select_session";
        public string Description => "Focus/show a specific session in the user's tlbx UI.";
        public Type ArgsType => typeof(Args);

        public Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId")?.Trim();
            if (string.IsNullOrWhiteSpace(sessionId)) return Task.FromResult(ErrorJson("session_id is required."));
            if (ctx.SessionManager.GetSession(sessionId) is null) return Task.FromResult(ErrorJson($"Session '{sessionId}' not found."));

            ctx.NotifySelectSession(sessionId);
            return Task.FromResult(new JsonObject { ["success"] = true, ["sessionId"] = sessionId }.ToJsonString());
        }
    }

    // ---- 9. close_session ----
    private sealed class CloseSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public sealed class Args
        {
            [Description("Session ID to close.")]
            public string SessionId { get; set; } = "";

            [Description("Short reason why the user asked to close this session.")]
            public string Justification { get; set; } = "";
        }

        public string Name => "close_session";
        public string Description => "Close a session when explicitly requested by the user. Triggers UI/watch confirmation before closing.";
        public Type ArgsType => typeof(Args);

        public async Task<string> ExecuteAsync(string argumentsJson)
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId")?.Trim();
            var justification = GetString(args, "justification")?.Trim() ?? "Close session";
            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required.");

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");

            var label = !string.IsNullOrWhiteSpace(dto.Topic) ? dto.Topic : dto.Name;
            var summary = string.Create(CultureInfo.InvariantCulture, $"Close '{label}' ({justification})");
            var confirmed = await ctx.RequestConfirmationAsync(Name, summary, sessionId, ctx.Cancellation).ConfigureAwait(false);
            if (!confirmed)
            {
                return new JsonObject { ["success"] = false, ["declined"] = true, ["sessionId"] = sessionId }.ToJsonString();
            }

            var closed = await ctx.SessionManager.CloseSessionAsync(sessionId, ctx.Cancellation).ConfigureAwait(false);
            return new JsonObject { ["success"] = closed, ["sessionId"] = sessionId }.ToJsonString();
        }
    }

    private static JsonObject FormatAcpRequest(AppServerControlRequestSummary req)
    {
        var obj = new JsonObject
        {
            ["requestId"] = req.RequestId,
            ["kind"] = req.Kind,
            ["tool"] = req.ApprovalTool,
            ["purpose"] = req.ApprovalPurpose ?? req.Detail
        };

        if (req.PermissionOptions is { Count: > 0 })
        {
            var opts = new JsonArray();
            foreach (var opt in req.PermissionOptions)
            {
                opts.Add(new JsonObject { ["optionId"] = opt.OptionId, ["name"] = opt.Name });
            }
            obj["options"] = opts;
        }

        if (req.Questions.Count > 0)
        {
            var qs = new JsonArray();
            foreach (var q in req.Questions)
            {
                qs.Add(new JsonObject
                {
                    ["questionId"] = q.Id,
                    ["header"] = q.Header,
                    ["question"] = q.Question
                });
            }
            obj["questions"] = qs;
        }

        return obj;
    }
}
