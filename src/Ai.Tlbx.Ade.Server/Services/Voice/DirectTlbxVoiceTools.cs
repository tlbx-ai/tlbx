using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Elevated;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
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
    CancellationToken Cancellation,
    Action<string, string>? OnToolStarted = null,
    Action<string, string, bool>? OnToolCompleted = null,
    ConnectV3Service? ConnectV3 = null,
    HistoryService? HistoryService = null,
    ConversationIndexService? ConversationIndex = null,
    AgentControllerInstallationService? Installations = null,
    SettingsService? SettingsService = null,
    ManagerBarQueueService? QueueService = null,
    AiProviderSettings? AiSettings = null,
    EffectivePolicyService? Policy = null,
    VoiceVisionAnalyzer? VisionAnalyzer = null);

// Top-level Args DTOs rooted in VoiceToolRoots.xml so NativeAOT (PublishAot + IlcTrimMetadata)
// preserves all property metadata, [Required], and [Description] attributes for ToolSchemaInferrer.
internal sealed class VoiceListPeersArgs
{
    [Description("Include offline Link v3 peers if true. Default true.")]
    public bool? IncludeOffline { get; set; }
}

internal sealed class VoiceListBookmarksArgs
{
    [Description("Optional Link v3 scope peer name/nodeId (from list_peers) to list bookmarks on a remote device. Omit for local host.")]
    public string? Peer { get; set; }

    [Description("If true, return only starred bookmarks. Default false (returns starred bookmarks first, then recent launch paths).")]
    public bool? StarredOnly { get; set; }
}

internal sealed class VoiceListHarnessesArgs
{
    [Description("Optional Link v3 scope peer name/nodeId (from list_peers) to inspect installed agent harnesses and models on a remote device. Omit for local host.")]
    public string? Peer { get; set; }
}

internal sealed class VoiceListSessionsArgs
{
    [Description("Optional Link v3 scope peer name/nodeId (from list_peers), or 'all' to list sessions on this host plus all online scope peers. Omit for local host.")]
    public string? Peer { get; set; }

    [Description("Include hidden/background sessions if true. Default false.")]
    public bool? IncludeBackground { get; set; }
}

internal sealed class VoiceReadSessionArgs
{
    [Required]
    [Description("Target session ID from list_sessions.")]
    public string SessionId { get; set; } = "";

    [Description("Optional Link v3 scope peer name/nodeId if this session runs on a remote device.")]
    public string? Peer { get; set; }

    [Description("Maximum recent conversation entries (ACP, default 10, max 25) or tail lines (terminal, default 50, max 150).")]
    public int? Limit { get; set; }
}

internal sealed class VoiceInspectSessionAttachmentArgs
{
    [Required]
    [Description("Target session ID from list_sessions.")]
    public string SessionId { get; set; } = "";

    [Description("Optional Link v3 scope peer name/nodeId if this session runs on a remote device.")]
    public string? Peer { get; set; }

    [Description("Optional file path, file name, or substring from read_session.attachments. Omit both path and index to automatically inspect the newest image or attachment in the session.")]
    public string? Path { get; set; }

    [Description("Optional 1-based attachment index from read_session.attachments (1 = newest).")]
    public int? Index { get; set; }

    [Description("Optional specific question to answer about an image or PDF attachment (e.g. 'Why is there a mirror in the bottom left?').")]
    public string? Question { get; set; }
}

internal sealed class VoiceSendPromptArgs
{
    [Required]
    [Description("Target live session ID from list_sessions. Works on both idle_ready and running ACP sessions as well as terminals.")]
    public string SessionId { get; set; } = "";

    [Required]
    [Description("The prompt, task, or instruction text to send to the target session.")]
    public string Prompt { get; set; } = "";

    [Description("Optional Link v3 scope peer name/nodeId if the target session runs on a remote device.")]
    public string? Peer { get; set; }

    [Description("Set true only if the user explicitly asked to interrupt current work before sending.")]
    public bool? InterruptFirst { get; set; }
}

internal sealed class VoiceInterruptSessionArgs
{
    [Required]
    [Description("Target session ID to interrupt/stop.")]
    public string SessionId { get; set; } = "";

    [Description("Optional Link v3 scope peer name/nodeId if the session runs on a remote device.")]
    public string? Peer { get; set; }

    [Description("Optional specific cancellable ACP toolCallId to cancel without stopping the whole turn.")]
    public string? ToolCallId { get; set; }

    [Description("If true, also cancel any pending Command Bay queued items and pause scheduled session automations for this session.")]
    public bool? StopAutomation { get; set; }
}

internal sealed class VoiceConfigureSessionArgs
{
    [Required]
    [Description("Target live ACP session ID from list_sessions.")]
    public string SessionId { get; set; } = "";

    [Description("Optional Link v3 scope peer name/nodeId if the session runs on a remote device.")]
    public string? Peer { get; set; }

    [Description("Optional model ID to switch to (use list_harnesses or read_session to see valid model IDs).")]
    public string? Model { get; set; }

    [Description("Optional reasoning effort (e.g. low, medium, high, xhigh, max).")]
    public string? Effort { get; set; }

    [Description("Optional plan mode ('on' or 'off').")]
    public string? PlanMode { get; set; }

    [Description("Optional permission mode (e.g. manual, auto, acceptEdits, bypassPermissions, default).")]
    public string? PermissionMode { get; set; }

    [Description("Optional fast mode ('on' or 'off').")]
    public string? FastMode { get; set; }

    [Description("Optional native ACP config option ID (from read_session quickSettings.configOptions).")]
    public string? ConfigOptionId { get; set; }

    [Description("Value for config_option_id (string or 'true'/'false').")]
    public string? ConfigOptionValue { get; set; }

    [Description("Optional new sidebar topic/title for the session.")]
    public string? Topic { get; set; }
}

internal sealed class VoiceCreateAcpSessionArgs
{
    [Description("Optional Link v3 scope peer name/nodeId (from list_peers) to launch the session on a remote device in the scope. Omit for local host.")]
    public string? Peer { get; set; }

    [Description("Agent provider profile: codex, claude, antigravity, grok, opencode, gemini, or copilot. Defaults to bookmark profile or codex.")]
    public string? Profile { get; set; }

    [Description("Optional bookmark ID, label, or path fragment (from list_bookmarks) to automatically resolve working_directory and default profile.")]
    public string? Bookmark { get; set; }

    [Description("Working directory path for the new session (overrides bookmark path if both given).")]
    public string? WorkingDirectory { get; set; }

    [Description("Short descriptive topic/title for the session.")]
    public string? Topic { get; set; }

    [Description("Optional initial model ID to configure immediately after session creation.")]
    public string? Model { get; set; }

    [Description("Optional initial reasoning effort (e.g. low, medium, high, xhigh).")]
    public string? Effort { get; set; }

    [Description("Optional initial permission mode (e.g. manual, auto, bypassPermissions).")]
    public string? PermissionMode { get; set; }

    [Description("Optional initial plan mode ('on' or 'off').")]
    public string? PlanMode { get; set; }

    [Description("Optional initial fast mode ('on' or 'off').")]
    public string? FastMode { get; set; }

    [Description("Optional initial task/prompt to send immediately after starting the ACP session.")]
    public string? InitialPrompt { get; set; }
}

internal sealed class VoiceCreateTerminalSessionArgs
{
    [Description("Optional Link v3 scope peer name/nodeId (from list_peers) to launch the terminal on a remote device. Omit for local host.")]
    public string? Peer { get; set; }

    [Description("Optional bookmark ID, label, or path fragment (from list_bookmarks) to resolve working_directory, shell_type, and command.")]
    public string? Bookmark { get; set; }

    [Description("Optional shell type (e.g. pwsh, bash, zsh).")]
    public string? ShellType { get; set; }

    [Description("Optional working directory path (overrides bookmark path if both given).")]
    public string? WorkingDirectory { get; set; }

    [Description("Optional short topic/title for the terminal session.")]
    public string? Topic { get; set; }

    [Description("Optional initial command to run in the terminal after creation.")]
    public string? Command { get; set; }
}

internal sealed class VoiceResolveApprovalArgs
{
    [Required]
    [Description("Kind of request: 'acp_approval', 'acp_question', or 'elevated'.")]
    public string Kind { get; set; } = "acp_approval";

    [Description("Optional Link v3 scope peer name/nodeId if the request is on a remote device.")]
    public string? Peer { get; set; }

    [Description("Session ID (required for acp_approval and acp_question).")]
    public string? SessionId { get; set; }

    [Required]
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

internal sealed class VoiceSelectSessionArgs
{
    [Required]
    [Description("Local session ID to bring to focus in the user's UI.")]
    public string SessionId { get; set; } = "";
}

internal sealed class VoiceCloseSessionArgs
{
    [Required]
    [Description("Session ID to close.")]
    public string SessionId { get; set; } = "";

    [Description("Optional Link v3 scope peer name/nodeId if the session runs on a remote device.")]
    public string? Peer { get; set; }

    [Required]
    [Description("Short reason why the user asked to close this session.")]
    public string Justification { get; set; } = "";
}

/// <summary>
/// Direct server-side IVoiceTool implementations for Gemini 4 Live so the live model inspects, launches,
/// configures, interrupts, and steers local and Link v3 cross-device ACP and terminal sessions directly.
/// </summary>
internal static class DirectTlbxVoiceTools
{
    internal static List<IVoiceTool> CreateTools(DirectVoiceToolContext ctx) =>
    [
        new ListPeersTool(ctx),
        new ListBookmarksTool(ctx),
        new ListHarnessesTool(ctx),
        new ListSessionsTool(ctx),
        new ReadSessionTool(ctx),
        new InspectSessionAttachmentTool(ctx),
        new SendPromptTool(ctx),
        new InterruptSessionTool(ctx),
        new ConfigureSessionTool(ctx),
        new CreateAcpSessionTool(ctx),
        new CreateTerminalSessionTool(ctx),
        new ResolveApprovalTool(ctx),
        new SelectSessionTool(ctx),
        new CloseSessionTool(ctx)
    ];

    internal static JsonObject ParseArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static JsonNode? FindPropertyCaseInsensitive(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj.TryGetPropertyValue(key, out var exact) && exact is not null) return exact;
        }
        foreach (var kv in obj)
        {
            if (kv.Value is null) continue;
            foreach (var key in keys)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
        }
        return null;
    }

    internal static string? GetString(JsonObject obj, params string[] keys)
    {
        var node = FindPropertyCaseInsensitive(obj, keys);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
            if (v.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        }
        return null;
    }

    internal static bool GetBool(JsonObject obj, bool defaultValue, params string[] keys)
    {
        var node = FindPropertyCaseInsensitive(obj, keys);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s.Trim(), out var parsed)) return parsed;
        }
        return defaultValue;
    }

    internal static int GetInt(JsonObject obj, int defaultValue, params string[] keys)
    {
        var node = FindPropertyCaseInsensitive(obj, keys);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return defaultValue;
    }

    private static string ErrorJson(string message) =>
        new JsonObject { ["success"] = false, ["error"] = message }.ToJsonString();

    private static bool IsAcpSession(SessionInfoDto dto, SessionAppServerControlRuntimeService acp) =>
        dto.AppServerControlOnly || dto.HasAppServerControlHistory || acp.HasHistory(dto.Id);

    internal static string NormalizeVoiceSessionState(string? turnState, string? supervisorState, bool hasPendingRequests)
    {
        if (hasPendingRequests) return "waiting_for_approval";
        var raw = (turnState ?? supervisorState ?? "").Trim().ToLowerInvariant();
        return raw switch
        {
            "running" or "in_progress" or "started" or "submitted" or "busy" or "busy-turn" or "working" => "running",
            "waiting_for_approval" or "waiting_for_input" or "needs_approval" or "needs_input" => "waiting_for_approval",
            "completed" or "idle" or "idle-prompt" or "ready" or "done" or "stopped" or "cancelled" or "canceled" or "interrupted" or "failed" or "error" => "idle_ready",
            "" => "idle_ready",
            _ => raw
        };
    }

    private static bool CheckResultSuccess(string resultJson)
    {
        try
        {
            if (JsonNode.Parse(resultJson) is JsonObject obj && obj["success"] is JsonValue v && v.TryGetValue<bool>(out var ok))
            {
                return ok;
            }
        }
        catch
        {
            // Fall through
        }
        return true;
    }

    private static async Task<string> RunLoggedAsync(
        DirectVoiceToolContext ctx,
        string toolName,
        string argumentsJson,
        Func<Task<string>> executeAsync)
    {
        var normalizedArgs = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson.Trim();
        ctx.OnToolStarted?.Invoke(toolName, normalizedArgs);
        try
        {
            var result = await executeAsync().ConfigureAwait(false);
            ctx.OnToolCompleted?.Invoke(toolName, result, CheckResultSuccess(result));
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var err = ErrorJson($"{toolName} failed: {ex.Message}");
            ctx.OnToolCompleted?.Invoke(toolName, err, false);
            return err;
        }
    }

    private static async Task<VoiceBookmarkMatch?> ResolveBookmarkAsync(DirectVoiceToolContext ctx, string? peer, string? bookmarkQuery)
    {
        if (string.IsNullOrWhiteSpace(bookmarkQuery)) return null;
        if (peer is null)
        {
            if (ctx.HistoryService is null) return null;
            return DirectTlbxVoiceHelpers.ResolveBookmarkMatch(
                DirectTlbxVoiceHelpers.FromLocalHistory(ctx.HistoryService.GetEntries()),
                bookmarkQuery);
        }

        var remote = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "GET", "/api/history", null, ctx.Cancellation).ConfigureAwait(false);
        if (!remote.Ok) return null;
        return DirectTlbxVoiceHelpers.ResolveBookmarkMatch(
            DirectTlbxVoiceHelpers.FromRemoteHistoryJson(remote.Json),
            bookmarkQuery);
    }

    private static async Task<AppServerControlConfigureResponse?> ApplyLocalConfigureAsync(
        DirectVoiceToolContext ctx,
        string sessionId,
        Dictionary<string, System.Text.Json.JsonElement> settings)
    {
        var current = await ctx.AcpRuntime.GetHistoryWindowAsync(sessionId, count: 1, updateCache: false, ct: ctx.Cancellation).ConfigureAwait(false);
        var req = new AppServerControlConfigureRequest { Settings = settings };
        if (current is not null && !string.IsNullOrWhiteSpace(current.Thread.ThreadId))
        {
            req.ExpectedThreadId = current.Thread.ThreadId;
            if (current.CurrentTurn.State is "running" or "starting" or "waiting" or "in_progress")
            {
                req.ExpectedTurnId = current.CurrentTurn.TurnId;
            }
        }
        return await ctx.AcpRuntime.ConfigureAsync(sessionId, req, ctx.Cancellation).ConfigureAwait(false);
    }

    // ---- 1. list_peers ----
    private sealed class ListPeersTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "list_peers";
        public string Description => "List all verified Link v3 scope box peers (other PCs/Macs/servers in the user's tlbx scope) with online status, OS, version, and session count. Pass any online peer's name as the 'peer' parameter to other tools to inspect or launch sessions on that device.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceListPeersArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, () =>
        {
            var args = ParseArgs(argumentsJson);
            var includeOffline = GetBool(args, true, "include_offline", "includeOffline");
            if (ctx.ConnectV3 is null)
            {
                return Task.FromResult(new JsonObject
                {
                    ["success"] = true,
                    ["enrolled"] = false,
                    ["localName"] = Environment.MachineName,
                    ["peers"] = new JsonArray()
                }.ToJsonString());
            }

            var res = ctx.ConnectV3.GetScopeBoxPeers();
            var peersArr = new JsonArray();
            foreach (var p in res.Peers)
            {
                if (!includeOffline && !p.Online) continue;
                peersArr.Add((JsonNode)new JsonObject
                {
                    ["name"] = p.Name,
                    ["nodeId"] = p.NodeId,
                    ["online"] = p.Online,
                    ["os"] = p.Os,
                    ["version"] = p.Version,
                    ["sessionCount"] = p.SessionCount,
                    ["needsAttention"] = p.NeedsAttention,
                    ["tunnelConnected"] = p.TunnelConnected
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["success"] = true,
                ["enrolled"] = res.Enrolled,
                ["scopeName"] = res.ScopeName,
                ["localName"] = res.LocalName ?? Environment.MachineName,
                ["localOs"] = res.LocalOs,
                ["peerCount"] = peersArr.Count,
                ["peers"] = peersArr
            }.ToJsonString());
        });
    }

    // ---- 2. list_bookmarks ----
    private sealed class ListBookmarksTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "list_bookmarks";
        public string Description => "List saved/starred bookmarks and recent launch directories (with labels, paths, default profile, shell, and command) on this host or on a remote Link v3 scope peer. Use before creating sessions for a named project or bookmark.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceListBookmarksArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var starredOnly = GetBool(args, false, "starred_only", "starredOnly");

            List<VoiceBookmarkMatch> matches;
            string? resolvedPeer = null;
            if (peer is null)
            {
                if (ctx.HistoryService is null) return ErrorJson("Bookmark/history service unavailable.");
                matches = DirectTlbxVoiceHelpers.FromLocalHistory(ctx.HistoryService.GetEntries());
            }
            else
            {
                var remote = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "GET", "/api/history", null, ctx.Cancellation).ConfigureAwait(false);
                if (!remote.Ok) return ErrorJson(remote.Error ?? "Failed to read remote bookmarks.");
                resolvedPeer = remote.PeerName ?? peer;
                matches = DirectTlbxVoiceHelpers.FromRemoteHistoryJson(remote.Json);
            }

            var arr = new JsonArray();
            foreach (var b in matches)
            {
                if (starredOnly && !b.IsStarred) continue;
                if (arr.Count >= 40) break;
                arr.Add((JsonNode)new JsonObject
                {
                    ["id"] = b.Id,
                    ["label"] = b.Label,
                    ["workingDirectory"] = b.WorkingDirectory,
                    ["profile"] = b.Profile,
                    ["launchMode"] = b.LaunchMode,
                    ["shellType"] = b.ShellType,
                    ["commandLine"] = b.CommandLine,
                    ["starred"] = b.IsStarred
                });
            }

            return new JsonObject
            {
                ["success"] = true,
                ["peer"] = resolvedPeer,
                ["count"] = arr.Count,
                ["bookmarks"] = arr
            }.ToJsonString();
        });
    }

    // ---- 3. list_harnesses ----
    private sealed class ListHarnessesTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "list_harnesses";
        public string Description => "List installed Agent Controller harnesses/providers (codex, claude, antigravity, opencode, etc.) and their discovered model IDs on this host or a remote scope peer. Use before creating or reconfiguring an agent session when choosing a profile or model.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceListHarnessesArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));

            if (peer is not null)
            {
                var remote = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "GET", "/api/agent-controller/harnesses", null, ctx.Cancellation).ConfigureAwait(false);
                if (!remote.Ok) return ErrorJson(remote.Error ?? "Failed to read remote harnesses.");
                var remoteHarnesses = new JsonArray();
                if (remote.Json?["harnesses"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item is not JsonObject h) continue;
                        var modelsArr = new JsonArray();
                        if (h["models"] is JsonArray ms)
                        {
                            foreach (var m in ms.Take(20))
                            {
                                var id = m?["value"]?.GetValue<string>() ?? m?["id"]?.GetValue<string>();
                                if (!string.IsNullOrWhiteSpace(id)) modelsArr.Add((JsonNode)JsonValue.Create(id)!);
                            }
                        }
                        remoteHarnesses.Add((JsonNode)new JsonObject
                        {
                            ["profile"] = h["profile"]?.GetValue<string>(),
                            ["name"] = h["name"]?.GetValue<string>(),
                            ["preferredModel"] = h["preferredModel"]?.GetValue<string>(),
                            ["models"] = modelsArr
                        });
                    }
                }
                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = remote.PeerName ?? peer,
                    ["harnesses"] = remoteHarnesses
                }.ToJsonString();
            }

            if (ctx.ConversationIndex is null || ctx.Installations is null || ctx.SettingsService is null)
            {
                return ErrorJson("Harness catalog service unavailable.");
            }

            var catalog = ctx.ConversationIndex.GetHarnessCatalog(ctx.Installations, ctx.SettingsService);
            var localArr = new JsonArray();
            foreach (var h in catalog)
            {
                var modelsArr = new JsonArray();
                foreach (var m in h.Models.Take(20))
                {
                    modelsArr.Add((JsonNode)JsonValue.Create(m.Id)!);
                }
                localArr.Add((JsonNode)new JsonObject
                {
                    ["profile"] = h.Profile,
                    ["name"] = h.Name,
                    ["preferredModel"] = h.PreferredModel,
                    ["models"] = modelsArr
                });
            }

            return new JsonObject
            {
                ["success"] = true,
                ["peer"] = null,
                ["harnesses"] = localArr
            }.ToJsonString();
        });
    }

    // ---- 4. list_sessions ----
    private sealed class ListSessionsTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "list_sessions";
        public string Description => "List all LIVE tlbx ACP agent sessions and terminal sessions with IDs, titles, state ('running', 'idle_ready', or 'waiting_for_approval'), working directory, and pending approvals. Supports optional peer name or peer='all' for scope-wide listing. All returned sessions are live and accept send_prompt.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceListSessionsArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var rawPeer = GetString(args, "peer", "device", "host")?.Trim();
            var includeBg = GetBool(args, false, "include_background", "includeBackground");
            var allPeers = string.Equals(rawPeer, "all", StringComparison.OrdinalIgnoreCase);
            var specificPeer = allPeers ? null : DirectTlbxVoiceHelpers.NormalizePeer(rawPeer);

            if (specificPeer is not null)
            {
                var remote = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, specificPeer, "GET", "/api/sessions?localOnly=true", null, ctx.Cancellation).ConfigureAwait(false);
                if (!remote.Ok) return ErrorJson(remote.Error ?? "Failed to list remote sessions.");
                var peerLabel = remote.PeerName ?? specificPeer;
                var remoteSessions = DirectTlbxVoiceHelpers.FormatRemoteSessionsArray(remote.Json, peerLabel, includeBg);
                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = peerLabel,
                    ["sessionCount"] = remoteSessions.Count,
                    ["sessions"] = remoteSessions
                }.ToJsonString();
            }

            var list = ctx.SessionManager.GetSessionList(includeHidden: includeBg);
            var sessionsArr = new JsonArray();
            var queueBySession = ctx.QueueService is not null
                ? ctx.QueueService.GetSnapshot().GroupBy(q => q.SessionId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal)
                : new Dictionary<string, int>(StringComparer.Ordinal);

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
                            pendingRequests.Add((JsonNode)FormatAcpRequest(req));
                        }
                    }
                }

                var normalizedState = NormalizeVoiceSessionState(currentTurnState, session.Supervisor?.State, pendingRequests.Count > 0);
                var autoStatus = ctx.QueueService?.GetAutomationStatus(session.Id);
                sessionsArr.Add((JsonNode)new JsonObject
                {
                    ["id"] = session.Id,
                    ["peer"] = null,
                    ["title"] = !string.IsNullOrWhiteSpace(session.Topic) ? session.Topic : !string.IsNullOrWhiteSpace(session.Name) ? session.Name : session.Id,
                    ["surface"] = isAcp ? "acp" : "terminal",
                    ["profile"] = session.ProfileHint ?? session.Supervisor?.Profile ?? session.ShellType,
                    ["sessionStatus"] = "live",
                    ["canSendPrompt"] = true,
                    ["state"] = normalizedState,
                    ["lastTurnState"] = currentTurnState ?? session.Supervisor?.State ?? "idle",
                    ["needsAttention"] = session.Supervisor?.NeedsAttention == true || pendingRequests.Count > 0,
                    ["attentionReason"] = session.Supervisor?.AttentionReason,
                    ["workingDirectory"] = session.CurrentDirectory,
                    ["queuedCount"] = queueBySession.GetValueOrDefault(session.Id),
                    ["automationActive"] = autoStatus is not null && !autoStatus.Paused,
                    ["pendingRequests"] = pendingRequests
                });
            }

            if (allPeers && ctx.ConnectV3 is not null)
            {
                var peers = ctx.ConnectV3.GetScopeBoxPeers().Peers.Where(p => p.Online).ToList();
                foreach (var p in peers)
                {
                    var remote = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, p.Name, "GET", "/api/sessions?localOnly=true", null, ctx.Cancellation).ConfigureAwait(false);
                    if (!remote.Ok) continue;
                    foreach (var node in DirectTlbxVoiceHelpers.FormatRemoteSessionsArray(remote.Json, p.Name, includeBg))
                    {
                        if (node is not null) sessionsArr.Add(node.DeepClone());
                    }
                }
            }

            var elevatedArr = new JsonArray();
            if (ctx.Elevated is not null)
            {
                var snap = ctx.Elevated.GetSnapshot();
                foreach (var item in snap.Items.Where(i => string.Equals(i.State, "pending", StringComparison.OrdinalIgnoreCase)))
                {
                    elevatedArr.Add((JsonNode)new JsonObject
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
        });
    }

    // ---- 5. read_session ----
    private sealed class ReadSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "read_session";
        public string Description => "Read the live conversation turns, attached images/files (with index and path), streaming assistant output, current agent settings (model/effort/planMode/permissionMode/fastMode), and pending approvals/questions of an ACP session, or clean recent terminal output of a shell session. Supports local and remote Link v3 peer sessions.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceReadSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required (pass the id from list_sessions).");

            if (peer is not null)
            {
                var escapedId = DirectTlbxVoiceHelpers.EscapeSegment(sessionId);
                var count = Math.Clamp(GetInt(args, 10, "limit", "count"), 1, 25);
                var fetchCount = Math.Max(count * 2, 24);
                var acpRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "GET",
                    $"/api/sessions/{escapedId}/agent-control/history?count={DirectTlbxVoiceHelpers.FormatInt(fetchCount)}&order=newestFirst&includeCommands=false",
                    null,
                    ctx.Cancellation).ConfigureAwait(false);

                if (acpRes.Ok && acpRes.Json is JsonObject win)
                {
                    var turns = new JsonArray();
                    var hist = win["history"] as JsonArray;
                    var allAttachments = VoiceSessionAttachmentService.ExtractFromRemoteHistory(hist);
                    if (hist is not null)
                    {
                        foreach (var h in hist.Reverse().TakeLast(count * 2))
                        {
                            if (turns.Count >= count) break;
                            if (h is not JsonObject item) continue;
                            var kind = (item["kind"]?.GetValue<string>() ?? "").ToLowerInvariant();
                            var body = DirectTlbxVoiceHelpers.Truncate(item["body"]?.GetValue<string>() ?? item["commandText"]?.GetValue<string>(), 1200);
                            var turnAttachments = VoiceSessionAttachmentService.ExtractForRemoteTurn(item);
                            if (body.Length == 0 && string.IsNullOrWhiteSpace(item["title"]?.GetValue<string>()) && turnAttachments.Count == 0) continue;
                            var turnObj = new JsonObject
                            {
                                ["role"] = kind,
                                ["title"] = item["title"]?.GetValue<string>(),
                                ["text"] = body,
                                ["status"] = item["status"]?.GetValue<string>()
                            };
                            if (turnAttachments.Count > 0)
                            {
                                turnObj["attachments"] = VoiceSessionAttachmentService.ToJsonArray(turnAttachments);
                            }
                            turns.Add((JsonNode)turnObj);
                        }
                    }

                    var turnState = win["currentTurn"]?["state"]?.GetValue<string>();
                    return new JsonObject
                    {
                        ["success"] = true,
                        ["peer"] = acpRes.PeerName ?? peer,
                        ["sessionId"] = sessionId,
                        ["surface"] = "acp",
                        ["sessionStatus"] = "live",
                        ["canSendPrompt"] = true,
                        ["state"] = NormalizeVoiceSessionState(turnState, null, false),
                        ["provider"] = win["provider"]?.GetValue<string>(),
                        ["turnState"] = turnState,
                        ["quickSettings"] = win["quickSettings"]?.DeepClone(),
                        ["streamingText"] = DirectTlbxVoiceHelpers.Truncate(win["streams"]?["assistantText"]?.GetValue<string>(), 1800),
                        ["pendingRequests"] = win["requests"]?.DeepClone(),
                        ["attachmentCount"] = allAttachments.Count,
                        ["imageCount"] = allAttachments.Count(a => a.Kind == "image"),
                        ["attachments"] = VoiceSessionAttachmentService.ToJsonArray(allAttachments),
                        ["recentTurns"] = turns
                    }.ToJsonString();
                }

                var linesRemote = Math.Clamp(GetInt(args, 50, "limit", "lines"), 5, 150);
                var termRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "GET",
                    $"/api/sessions/{escapedId}/buffer/tail?lines={DirectTlbxVoiceHelpers.FormatInt(linesRemote)}&stripAnsi=true",
                    null,
                    ctx.Cancellation).ConfigureAwait(false);
                if (!termRes.Ok) return ErrorJson(termRes.Error ?? $"Failed to read session '{sessionId}' on peer '{peer}'.");

                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = termRes.PeerName ?? peer,
                    ["sessionId"] = sessionId,
                    ["surface"] = "terminal",
                    ["sessionStatus"] = "live",
                    ["canSendPrompt"] = true,
                    ["tail"] = DirectTlbxVoiceHelpers.Truncate(termRes.Json?["text"]?.GetValue<string>() ?? termRes.Json?.ToJsonString(), 6000)
                }.ToJsonString();
            }

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");
            dto.Supervisor = ctx.Supervisor.Describe(dto);
            dto.HasAppServerControlHistory = ctx.AcpRuntime.HasHistory(sessionId);

            var isAcp = IsAcpSession(dto, ctx.AcpRuntime);
            if (isAcp)
            {
                var count = Math.Clamp(GetInt(args, 10, "limit", "count"), 1, 25);
                var fetchCount = Math.Max(count * 2, 24);
                var win = await ctx.AcpRuntime.GetHistoryWindowAsync(sessionId, count: fetchCount, ct: ctx.Cancellation).ConfigureAwait(false);
                if (win is null) return ErrorJson($"ACP history unavailable for session '{sessionId}'.");

                var allAttachments = VoiceSessionAttachmentService.ExtractFromLocalHistory(win.History);
                var turns = new JsonArray();
                foreach (var item in win.History.TakeLast(count * 2))
                {
                    if (turns.Count >= count) break;
                    var kind = item.Kind.ToLowerInvariant();
                    var turnAttachments = VoiceSessionAttachmentService.ExtractForLocalTurn(item);
                    if (kind is "user" or "assistant")
                    {
                        var body = DirectTlbxVoiceHelpers.Truncate(item.Body, 1400);
                        if (body.Length == 0 && turnAttachments.Count == 0) continue;
                        var turnObj = new JsonObject
                        {
                            ["role"] = kind,
                            ["text"] = body,
                            ["status"] = item.Status
                        };
                        if (turnAttachments.Count > 0)
                        {
                            turnObj["attachments"] = VoiceSessionAttachmentService.ToJsonArray(turnAttachments);
                        }
                        turns.Add((JsonNode)turnObj);
                    }
                    else if (kind == "error" || !string.IsNullOrWhiteSpace(item.Title) || turnAttachments.Count > 0)
                    {
                        var detail = DirectTlbxVoiceHelpers.Truncate(string.IsNullOrWhiteSpace(item.Body) ? item.CommandText : item.Body, 400);
                        var turnObj = new JsonObject
                        {
                            ["role"] = kind,
                            ["title"] = item.Title,
                            ["status"] = item.Status,
                            ["detail"] = detail
                        };
                        if (turnAttachments.Count > 0)
                        {
                            turnObj["attachments"] = VoiceSessionAttachmentService.ToJsonArray(turnAttachments);
                        }
                        turns.Add((JsonNode)turnObj);
                    }
                }

                var pending = new JsonArray();
                foreach (var req in win.Requests.Where(r => string.Equals(r.State, "pending", StringComparison.OrdinalIgnoreCase)))
                {
                    pending.Add((JsonNode)FormatAcpRequest(req));
                }

                var normalizedState = NormalizeVoiceSessionState(win.CurrentTurn.State, dto.Supervisor?.State, pending.Count > 0);
                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = null,
                    ["sessionId"] = sessionId,
                    ["title"] = !string.IsNullOrWhiteSpace(dto.Topic) ? dto.Topic : dto.Name,
                    ["surface"] = "acp",
                    ["sessionStatus"] = "live",
                    ["canSendPrompt"] = true,
                    ["state"] = normalizedState,
                    ["provider"] = win.Provider,
                    ["turnState"] = win.CurrentTurn.State,
                    ["turnLabel"] = win.CurrentTurn.StateLabel,
                    ["model"] = win.CurrentTurn.Model ?? win.QuickSettings.Model,
                    ["quickSettings"] = DirectTlbxVoiceHelpers.FormatQuickSettings(win.QuickSettings),
                    ["streamingText"] = DirectTlbxVoiceHelpers.Truncate(win.Streams.AssistantText, 1800),
                    ["pendingRequests"] = pending,
                    ["attachmentCount"] = allAttachments.Count,
                    ["imageCount"] = allAttachments.Count(a => a.Kind == "image"),
                    ["attachments"] = VoiceSessionAttachmentService.ToJsonArray(allAttachments),
                    ["recentTurns"] = turns
                }.ToJsonString();
            }

            var lines = Math.Clamp(GetInt(args, 50, "limit", "lines"), 5, 150);
            var snapshot = await ctx.SessionManager.GetBufferAsync(sessionId, ct: ctx.Cancellation).ConfigureAwait(false);
            var decoded = snapshot is null ? "" : TerminalOutputSanitizer.StripEscapeSequences(TerminalOutputSanitizer.Decode(snapshot.Data));
            var tail = TerminalOutputSanitizer.TailLines(decoded, lines, out _, out _);

            return new JsonObject
            {
                ["success"] = true,
                ["peer"] = null,
                ["sessionId"] = sessionId,
                ["title"] = !string.IsNullOrWhiteSpace(dto.Topic) ? dto.Topic : dto.Name,
                ["surface"] = "terminal",
                ["sessionStatus"] = "live",
                ["canSendPrompt"] = true,
                ["state"] = NormalizeVoiceSessionState(null, dto.Supervisor?.State, false),
                ["workingDirectory"] = dto.CurrentDirectory,
                ["tail"] = DirectTlbxVoiceHelpers.Truncate(tail, 6000)
            }.ToJsonString();
        });
    }

    // ---- 5b. inspect_session_attachment ----
    private sealed class InspectSessionAttachmentTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "inspect_session_attachment";
        public string Description => "Inspect an image, screenshot, PDF, or text/code file attached to or referenced in a live local or remote ACP session. Omit path and index to automatically inspect the newest image or attachment in that session. Pass a specific question for targeted visual analysis.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceInspectSessionAttachmentArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var requestedPath = GetString(args, "path", "file", "file_path", "filePath", "attachment")?.Trim();
            var requestedIndex = GetInt(args, 0, "index", "attachment_index", "attachmentIndex");
            var question = GetString(args, "question", "prompt", "query")?.Trim();

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return ErrorJson("session_id is required (pass the id from list_sessions).");
            }

            if (peer is not null)
            {
                var escapedId = DirectTlbxVoiceHelpers.EscapeSegment(sessionId);
                var acpRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "GET",
                    $"/api/sessions/{escapedId}/agent-control/history?count=40&order=newestFirst&includeCommands=false",
                    null,
                    ctx.Cancellation).ConfigureAwait(false);

                var remoteAttachments = acpRes.Ok && acpRes.Json is JsonObject win
                    ? VoiceSessionAttachmentService.ExtractFromRemoteHistory(win["history"] as JsonArray)
                    : [];

                var targetRemote = VoiceSessionAttachmentService.ResolveTarget(
                    remoteAttachments,
                    requestedPath,
                    requestedIndex > 0 ? requestedIndex : null);

                if (targetRemote is null)
                {
                    return ErrorJson($"No images or file attachments found in remote session '{sessionId}' on peer '{peer}'.");
                }

                return await VoiceSessionAttachmentService.InspectRemoteAttachmentAsync(
                    ctx,
                    peer,
                    sessionId,
                    targetRemote,
                    question).ConfigureAwait(false);
            }

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");

            List<SessionAttachmentDescriptor> localAttachments = [];
            if (IsAcpSession(dto, ctx.AcpRuntime))
            {
                var win = await ctx.AcpRuntime.GetHistoryWindowAsync(sessionId, count: 40, ct: ctx.Cancellation).ConfigureAwait(false);
                if (win is not null)
                {
                    localAttachments = VoiceSessionAttachmentService.ExtractFromLocalHistory(win.History);
                }
            }

            var targetLocal = VoiceSessionAttachmentService.ResolveTarget(
                localAttachments,
                requestedPath,
                requestedIndex > 0 ? requestedIndex : null);

            if (targetLocal is null)
            {
                return ErrorJson($"No images or file attachments found in session '{sessionId}'.");
            }

            return await VoiceSessionAttachmentService.InspectLocalAttachmentAsync(
                ctx,
                sessionId,
                dto.CurrentDirectory,
                targetLocal,
                question).ConfigureAwait(false);
        });
    }

    // ---- 6. send_prompt ----
    private sealed class SendPromptTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "send_prompt";
        public string Description => "Send a prompt or task directly to any live ACP agent session (both idle_ready and running sessions) or terminal session, locally or on a remote Link v3 scope peer. Requires session_id and prompt.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceSendPromptArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var prompt = GetString(args, "prompt", "text", "message", "instruction")?.Trim();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var interruptFirst = GetBool(args, false, "interrupt_first", "interruptFirst");

            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required (pass the id from list_sessions).");
            if (string.IsNullOrWhiteSpace(prompt)) return ErrorJson("prompt is required (pass the task/instruction text in the 'prompt' parameter).");

            if (peer is not null)
            {
                var escapedId = DirectTlbxVoiceHelpers.EscapeSegment(sessionId);
                if (interruptFirst)
                {
                    await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "POST", $"/api/sessions/{escapedId}/agent-control/interrupt", new JsonObject(), ctx.Cancellation).ConfigureAwait(false);
                }

                // Prefer ACP turn endpoint; fall back to atomic prompt endpoint for terminal sessions.
                var turnRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "POST",
                    $"/api/sessions/{escapedId}/agent-control/turn",
                    new JsonObject { ["text"] = prompt },
                    ctx.Cancellation).ConfigureAwait(false);

                if (turnRes.Ok)
                {
                    return new JsonObject
                    {
                        ["success"] = true,
                        ["peer"] = turnRes.PeerName ?? peer,
                        ["sessionId"] = sessionId,
                        ["surface"] = "acp",
                        ["turnId"] = turnRes.Json?["turnId"]?.GetValue<string>(),
                        ["status"] = "prompt_submitted"
                    }.ToJsonString();
                }

                var termRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "POST",
                    $"/api/sessions/{escapedId}/input/prompt",
                    new JsonObject { ["text"] = prompt, ["interruptFirst"] = interruptFirst },
                    ctx.Cancellation).ConfigureAwait(false);

                if (!termRes.Ok) return ErrorJson(termRes.Error ?? turnRes.Error ?? "Failed to send prompt to remote session.");
                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = termRes.PeerName ?? peer,
                    ["sessionId"] = sessionId,
                    ["surface"] = "terminal",
                    ["status"] = "input_sent"
                }.ToJsonString();
            }

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");
            dto.Supervisor = ctx.Supervisor.Describe(dto);
            dto.HasAppServerControlHistory = ctx.AcpRuntime.HasHistory(sessionId);
            var isAcp = IsAcpSession(dto, ctx.AcpRuntime);

            if (isAcp)
            {
                var attached = await ctx.AcpRuntime.EnsureAttachedAsync(sessionId, dto, null, ctx.Cancellation).ConfigureAwait(false);
                if (!attached)
                {
                    return ErrorJson($"ACP runtime for session '{sessionId}' could not be attached.");
                }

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

                var turn = await ctx.AcpRuntime.SendComposerTurnAsync(
                    sessionId,
                    new AppServerControlTurnRequest { Text = prompt, Attachments = [] },
                    ctx.Cancellation).ConfigureAwait(false);

                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = null,
                    ["sessionId"] = sessionId,
                    ["surface"] = "acp",
                    ["provider"] = turn.Provider,
                    ["turnId"] = turn.TurnId,
                    ["status"] = "prompt_submitted"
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
                ["peer"] = null,
                ["sessionId"] = sessionId,
                ["surface"] = "terminal",
                ["status"] = "input_sent"
            }.ToJsonString();
        });
    }

    // ---- 7. interrupt_session ----
    private sealed class InterruptSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "interrupt_session";
        public string Description => "Stop/interrupt a currently running ACP agent turn, cancel a single ACP tool call (tool_call_id), send Ctrl+C to a terminal session, and optionally cancel queued tasks and pause scheduled automations (stop_automation=true). Works locally and on remote Link v3 scope peers.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceInterruptSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var toolCallId = GetString(args, "tool_call_id", "toolCallId")?.Trim();
            var stopAutomation = GetBool(args, false, "stop_automation", "stopAutomation", "cancel_queue", "cancelQueue");

            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required (pass the id from list_sessions).");

            if (peer is not null)
            {
                var escapedId = DirectTlbxVoiceHelpers.EscapeSegment(sessionId);
                if (!string.IsNullOrWhiteSpace(toolCallId))
                {
                    var cancelRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "POST",
                        $"/api/sessions/{escapedId}/agent-control/tools/{DirectTlbxVoiceHelpers.EscapeSegment(toolCallId)}/cancel",
                        new JsonObject(),
                        ctx.Cancellation).ConfigureAwait(false);
                    if (!cancelRes.Ok) return ErrorJson(cancelRes.Error ?? "Failed to cancel remote tool call.");
                    return new JsonObject
                    {
                        ["success"] = true,
                        ["peer"] = cancelRes.PeerName ?? peer,
                        ["sessionId"] = sessionId,
                        ["toolCallId"] = toolCallId,
                        ["status"] = "tool_cancelled"
                    }.ToJsonString();
                }

                var interrupted = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "POST",
                    $"/api/sessions/{escapedId}/agent-control/interrupt",
                    new JsonObject(),
                    ctx.Cancellation).ConfigureAwait(false);

                string surface = "acp";
                string status = "interrupted";
                if (!interrupted.Ok)
                {
                    var ctrlC = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "POST",
                        $"/api/sessions/{escapedId}/input/keys",
                        new JsonObject { ["keys"] = new JsonArray((JsonNode)JsonValue.Create("C-c")!) },
                        ctx.Cancellation).ConfigureAwait(false);
                    if (!ctrlC.Ok) return ErrorJson(ctrlC.Error ?? interrupted.Error ?? "Failed to interrupt remote session.");
                    surface = "terminal";
                    status = "ctrl_c_sent";
                }

                var automationPaused = false;
                if (stopAutomation)
                {
                    var pauseRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "POST",
                        $"/api/sessions/{escapedId}/automation/pause?paused=true",
                        null,
                        ctx.Cancellation).ConfigureAwait(false);
                    automationPaused = pauseRes.Ok;
                }

                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = interrupted.PeerName ?? peer,
                    ["sessionId"] = sessionId,
                    ["surface"] = surface,
                    ["status"] = status,
                    ["automationPaused"] = automationPaused
                }.ToJsonString();
            }

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");

            var cancelledQueueCount = 0;
            var pausedAuto = false;
            if (stopAutomation && ctx.QueueService is not null)
            {
                var queued = ctx.QueueService.GetSnapshot([sessionId]);
                foreach (var item in queued)
                {
                    if (ctx.QueueService.Remove(item.QueueId)) cancelledQueueCount++;
                }
                pausedAuto = ctx.QueueService.PauseAutomation(sessionId, true);
            }

            if (IsAcpSession(dto, ctx.AcpRuntime))
            {
                if (!string.IsNullOrWhiteSpace(toolCallId))
                {
                    var cancelRes = await ctx.AcpRuntime.CancelToolCallAsync(sessionId, toolCallId, ctx.Cancellation).ConfigureAwait(false);
                    return new JsonObject
                    {
                        ["success"] = true,
                        ["peer"] = null,
                        ["sessionId"] = sessionId,
                        ["surface"] = "acp",
                        ["toolCallId"] = toolCallId,
                        ["status"] = cancelRes.Status,
                        ["cancelledQueueItems"] = cancelledQueueCount,
                        ["automationPaused"] = pausedAuto
                    }.ToJsonString();
                }

                var res = await ctx.AcpRuntime.InterruptTurnAsync(sessionId, new AppServerControlInterruptRequest(), ctx.Cancellation).ConfigureAwait(false);
                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = null,
                    ["sessionId"] = sessionId,
                    ["surface"] = "acp",
                    ["status"] = res.Status,
                    ["cancelledQueueItems"] = cancelledQueueCount,
                    ["automationPaused"] = pausedAuto
                }.ToJsonString();
            }

            await ctx.SessionManager.SendInputAsync(sessionId, "\x03"u8.ToArray(), userInput: true, ctx.Cancellation).ConfigureAwait(false);
            return new JsonObject
            {
                ["success"] = true,
                ["peer"] = null,
                ["sessionId"] = sessionId,
                ["surface"] = "terminal",
                ["status"] = "ctrl_c_sent",
                ["cancelledQueueItems"] = cancelledQueueCount,
                ["automationPaused"] = pausedAuto
            }.ToJsonString();
        });
    }

    // ---- 8. configure_session ----
    private sealed class ConfigureSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "configure_session";
        public string Description => "Change live settings of an ACP agent session (model, effort, plan_mode, permission_mode, fast_mode, or native config_option_id/config_option_value) and/or update its topic. Works locally and on remote Link v3 scope peers.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceConfigureSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var topic = GetString(args, "topic", "title")?.Trim();
            var settingsMap = DirectTlbxVoiceHelpers.BuildConfigureSettingsMap(args);

            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required (pass the id from list_sessions).");
            if (settingsMap.Count == 0 && string.IsNullOrWhiteSpace(topic))
            {
                return ErrorJson("Specify at least one setting to change (model, effort, plan_mode, permission_mode, fast_mode, config_option_id+config_option_value, or topic).");
            }

            if (peer is not null)
            {
                var escapedId = DirectTlbxVoiceHelpers.EscapeSegment(sessionId);
                JsonNode? configResult = null;
                string? resolvedPeer = peer;

                if (settingsMap.Count > 0)
                {
                    var cfgRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "POST",
                        $"/api/sessions/{escapedId}/agent-control/configure",
                        DirectTlbxVoiceHelpers.BuildRemoteConfigurePayload(settingsMap),
                        ctx.Cancellation).ConfigureAwait(false);
                    if (!cfgRes.Ok) return ErrorJson(cfgRes.Error ?? "Failed to configure remote session.");
                    resolvedPeer = cfgRes.PeerName ?? peer;
                    configResult = cfgRes.Json;
                }

                if (!string.IsNullOrWhiteSpace(topic))
                {
                    var topicRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "PUT",
                        $"/api/sessions/{escapedId}/topic",
                        new JsonObject { ["topic"] = topic },
                        ctx.Cancellation).ConfigureAwait(false);
                    if (!topicRes.Ok) return ErrorJson(topicRes.Error ?? "Failed to update remote session topic.");
                    resolvedPeer = topicRes.PeerName ?? resolvedPeer;
                }

                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = resolvedPeer,
                    ["sessionId"] = sessionId,
                    ["topic"] = topic,
                    ["status"] = configResult?["status"]?.GetValue<string>() ?? "applied",
                    ["effectiveSettings"] = configResult?["effectiveSettings"]?.DeepClone(),
                    ["fieldErrors"] = configResult?["fieldErrors"]?.DeepClone()
                }.ToJsonString();
            }

            var dto = ctx.SessionManager.GetVisibleSessionDto(sessionId);
            if (dto is null) return ErrorJson($"Session '{sessionId}' not found.");

            if (!string.IsNullOrWhiteSpace(topic))
            {
                ctx.SessionManager.SetSessionTopic(sessionId, topic);
            }

            AppServerControlConfigureResponse? response = null;
            if (settingsMap.Count > 0)
            {
                dto.Supervisor = ctx.Supervisor.Describe(dto);
                dto.HasAppServerControlHistory = ctx.AcpRuntime.HasHistory(sessionId);
                if (!IsAcpSession(dto, ctx.AcpRuntime))
                {
                    return ErrorJson($"Session '{sessionId}' is a terminal session, not an ACP agent session.");
                }
                var attached = await ctx.AcpRuntime.EnsureAttachedAsync(sessionId, dto, null, ctx.Cancellation).ConfigureAwait(false);
                if (!attached) return ErrorJson($"ACP runtime for session '{sessionId}' could not be attached.");

                response = await ApplyLocalConfigureAsync(ctx, sessionId, settingsMap).ConfigureAwait(false);
            }

            var effectiveObj = new JsonObject();
            if (response?.EffectiveSettings is not null)
            {
                foreach (var (k, v) in response.EffectiveSettings)
                {
                    effectiveObj[k] = JsonNode.Parse(v.GetRawText());
                }
            }

            var errorsObj = new JsonObject();
            if (response?.FieldErrors is not null)
            {
                foreach (var (k, v) in response.FieldErrors)
                {
                    errorsObj[k] = v;
                }
            }

            return new JsonObject
            {
                ["success"] = response is null || response.FieldErrors.Count == 0,
                ["peer"] = null,
                ["sessionId"] = sessionId,
                ["topic"] = topic,
                ["status"] = response?.Status ?? "applied",
                ["effectiveSettings"] = effectiveObj,
                ["fieldErrors"] = errorsObj,
                ["detail"] = response?.Detail
            }.ToJsonString();
        });
    }

    // ---- 9. create_acp_session ----
    private sealed class CreateAcpSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "create_acp_session";
        public string Description => "Create a new native ACP Agent Controller session (codex, claude, antigravity, opencode, etc.) on this host or on a remote Link v3 scope peer, using an explicit working_directory and/or a bookmark (resolved via list_bookmarks), with optional model/effort/permission_mode/plan_mode/fast_mode, topic, and initial_prompt.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceCreateAcpSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var bookmarkQuery = GetString(args, "bookmark", "bookmark_id", "bookmarkId", "bookmark_name", "bookmarkName")?.Trim();
            var matchedBookmark = await ResolveBookmarkAsync(ctx, peer, bookmarkQuery).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(bookmarkQuery) && matchedBookmark is null)
            {
                return ErrorJson($"Bookmark '{bookmarkQuery}' not found{(peer is not null ? $" on peer '{peer}'" : "")}. Call list_bookmarks first to inspect available bookmarks.");
            }

            var explicitCwd = GetString(args, "working_directory", "workingDirectory", "cwd", "path")?.Trim();
            var cwd = !string.IsNullOrWhiteSpace(explicitCwd) ? explicitCwd : matchedBookmark?.WorkingDirectory;
            var requestedProfile = GetString(args, "profile", "harness", "agent")
                ?? (!string.IsNullOrWhiteSpace(matchedBookmark?.Profile) ? matchedBookmark.Profile : "codex");
            var topic = GetString(args, "topic", "title")?.Trim();
            var initialPrompt = GetString(args, "initial_prompt", "initialPrompt", "prompt")?.Trim();
            var settingsMap = DirectTlbxVoiceHelpers.BuildConfigureSettingsMap(args);

            if (peer is not null)
            {
                var bootstrapBody = new JsonObject
                {
                    ["appServerControlOnly"] = true,
                    ["agentControlled"] = true,
                    ["injectGuidance"] = true,
                    ["profile"] = requestedProfile
                };
                if (!string.IsNullOrWhiteSpace(cwd)) bootstrapBody["workingDirectory"] = cwd;
                if (!string.IsNullOrWhiteSpace(topic)) bootstrapBody["name"] = topic;

                var bootRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "POST",
                    "/api/workers/bootstrap",
                    bootstrapBody,
                    ctx.Cancellation).ConfigureAwait(false);
                if (!bootRes.Ok) return ErrorJson(bootRes.Error ?? "Failed to create ACP session on remote peer.");

                var remoteSessionId = bootRes.Json?["session"]?["id"]?.GetValue<string>()
                    ?? bootRes.Json?["sessionId"]?.GetValue<string>()
                    ?? bootRes.Json?["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(remoteSessionId))
                {
                    return ErrorJson("Remote peer created session without returning a session ID.");
                }

                var escapedId = DirectTlbxVoiceHelpers.EscapeSegment(remoteSessionId);
                if (!string.IsNullOrWhiteSpace(topic))
                {
                    await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "PUT", $"/api/sessions/{escapedId}/topic", new JsonObject { ["topic"] = topic }, ctx.Cancellation).ConfigureAwait(false);
                }

                var configured = false;
                if (settingsMap.Count > 0)
                {
                    var cfgRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "POST",
                        $"/api/sessions/{escapedId}/agent-control/configure",
                        DirectTlbxVoiceHelpers.BuildRemoteConfigurePayload(settingsMap),
                        ctx.Cancellation).ConfigureAwait(false);
                    configured = cfgRes.Ok;
                }

                var promptSentRemote = false;
                if (!string.IsNullOrWhiteSpace(initialPrompt))
                {
                    var turnRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                        ctx.ConnectV3,
                        peer,
                        "POST",
                        $"/api/sessions/{escapedId}/agent-control/turn",
                        new JsonObject { ["text"] = initialPrompt },
                        ctx.Cancellation).ConfigureAwait(false);
                    promptSentRemote = turnRes.Ok;
                }

                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = bootRes.PeerName ?? peer,
                    ["sessionId"] = remoteSessionId,
                    ["profile"] = requestedProfile,
                    ["bookmark"] = matchedBookmark?.Label ?? matchedBookmark?.Id,
                    ["workingDirectory"] = cwd ?? bootRes.Json?["session"]?["currentDirectory"]?.GetValue<string>(),
                    ["topic"] = topic,
                    ["settingsConfigured"] = configured,
                    ["promptSent"] = promptSentRemote
                }.ToJsonString();
            }

            var profile = ctx.ProfileService.NormalizeProfile(requestedProfile);
            if (profile == AiCliProfileService.UnknownProfile || !ctx.AcpRuntime.IsEnabledFor(profile))
            {
                return ErrorJson($"ACP profile '{requestedProfile}' is not available on this host. Call list_harnesses to see installed profiles.");
            }

            if (!string.IsNullOrWhiteSpace(cwd) && !Directory.Exists(cwd))
            {
                return ErrorJson($"Working directory '{cwd}' does not exist.");
            }

            var effectiveCwd = !string.IsNullOrWhiteSpace(cwd)
                ? cwd
                : ctx.SettingsService is not null
                    ? LauncherPathResolver.ResolveAgentStartPath(ctx.SettingsService.Load())
                    : null;

            var created = await ctx.SessionManager.CreateSessionAsync(
                shellType: null,
                cols: 120,
                rows: 36,
                workingDirectory: string.IsNullOrWhiteSpace(effectiveCwd) ? null : effectiveCwd,
                ct: ctx.Cancellation).ConfigureAwait(false);

            if (created is null) return ErrorJson("Failed to create session.");

            var sessionId = created.Id;
            ctx.SessionManager.SetProfileHint(sessionId, profile);
            ctx.SessionManager.SetAppServerControlOnly(sessionId, true);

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

            var configuredLocal = false;
            if (settingsMap.Count > 0)
            {
                var cfgRes = await ApplyLocalConfigureAsync(ctx, sessionId, settingsMap).ConfigureAwait(false);
                configuredLocal = cfgRes is not null && cfgRes.FieldErrors.Count == 0;
            }

            var promptSent = false;
            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                await ctx.AcpRuntime.SendComposerTurnAsync(
                    sessionId,
                    new AppServerControlTurnRequest { Text = initialPrompt, Attachments = [] },
                    ctx.Cancellation).ConfigureAwait(false);
                promptSent = true;
            }

            ctx.NotifySelectSession(sessionId);

            return new JsonObject
            {
                ["success"] = true,
                ["peer"] = null,
                ["sessionId"] = sessionId,
                ["profile"] = profile,
                ["bookmark"] = matchedBookmark?.Label ?? matchedBookmark?.Id,
                ["topic"] = topic,
                ["workingDirectory"] = created.CurrentDirectory,
                ["settingsConfigured"] = configuredLocal,
                ["promptSent"] = promptSent
            }.ToJsonString();
        });
    }

    // ---- 10. create_terminal_session ----
    private sealed class CreateTerminalSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "create_terminal_session";
        public string Description => "Create a standard shell terminal session on this host or a remote Link v3 scope peer, optionally resolved from a bookmark or explicit working_directory, shell_type, topic, and initial command.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceCreateTerminalSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var bookmarkQuery = GetString(args, "bookmark", "bookmark_id", "bookmarkId", "bookmark_name", "bookmarkName")?.Trim();
            var matchedBookmark = await ResolveBookmarkAsync(ctx, peer, bookmarkQuery).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(bookmarkQuery) && matchedBookmark is null)
            {
                return ErrorJson($"Bookmark '{bookmarkQuery}' not found{(peer is not null ? $" on peer '{peer}'" : "")}. Call list_bookmarks first.");
            }

            var shell = GetString(args, "shell_type", "shellType", "shell")?.Trim();
            if (string.IsNullOrWhiteSpace(shell)) shell = matchedBookmark?.ShellType;
            var cwd = GetString(args, "working_directory", "workingDirectory", "cwd", "path")?.Trim();
            if (string.IsNullOrWhiteSpace(cwd)) cwd = matchedBookmark?.WorkingDirectory;
            var topic = GetString(args, "topic", "title")?.Trim();
            var command = GetString(args, "command", "launch_command", "launchCommand")?.Trim();
            if (string.IsNullOrWhiteSpace(command) && string.Equals(matchedBookmark?.LaunchMode, "terminal", StringComparison.OrdinalIgnoreCase))
            {
                command = matchedBookmark?.CommandLine;
            }

            if (peer is not null)
            {
                var body = new JsonObject();
                if (!string.IsNullOrWhiteSpace(shell)) body["shellType"] = shell;
                if (!string.IsNullOrWhiteSpace(cwd)) body["workingDirectory"] = cwd;
                if (!string.IsNullOrWhiteSpace(topic)) body["topic"] = topic;
                if (!string.IsNullOrWhiteSpace(command)) body["launchCommand"] = command;

                var createRes = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "POST", "/api/sessions", body, ctx.Cancellation).ConfigureAwait(false);
                if (!createRes.Ok) return ErrorJson(createRes.Error ?? "Failed to create terminal session on remote peer.");

                return new JsonObject
                {
                    ["success"] = true,
                    ["peer"] = createRes.PeerName ?? peer,
                    ["sessionId"] = createRes.Json?["id"]?.GetValue<string>(),
                    ["shell"] = createRes.Json?["shellType"]?.GetValue<string>() ?? shell,
                    ["bookmark"] = matchedBookmark?.Label ?? matchedBookmark?.Id,
                    ["topic"] = topic,
                    ["workingDirectory"] = createRes.Json?["currentDirectory"]?.GetValue<string>() ?? cwd
                }.ToJsonString();
            }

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

            if (!string.IsNullOrWhiteSpace(topic))
            {
                ctx.SessionManager.SetSessionTopic(created.Id, topic);
            }

            if (!string.IsNullOrWhiteSpace(command))
            {
                await ctx.SessionManager.SendInputAsync(created.Id, Encoding.UTF8.GetBytes(command + "\r"), userInput: true, ctx.Cancellation).ConfigureAwait(false);
            }

            ctx.NotifySelectSession(created.Id);
            return new JsonObject
            {
                ["success"] = true,
                ["peer"] = null,
                ["sessionId"] = created.Id,
                ["shell"] = created.ShellType,
                ["bookmark"] = matchedBookmark?.Label ?? matchedBookmark?.Id,
                ["topic"] = topic,
                ["workingDirectory"] = created.CurrentDirectory,
                ["commandSent"] = !string.IsNullOrWhiteSpace(command)
            }.ToJsonString();
        });
    }

    // ---- 11. resolve_approval ----
    private sealed class ResolveApprovalTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "resolve_approval";
        public string Description => "Approve or deny a pending ACP tool approval, answer an ACP user question, or approve/deny a passwordless elevated command request after explicit user instruction. Supports local and remote Link v3 scope peers.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceResolveApprovalArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var kind = (GetString(args, "kind") ?? "acp_approval").Trim().ToLowerInvariant();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var requestId = GetString(args, "request_id", "requestId")?.Trim();
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var approve = GetBool(args, true, "approve");

            if (string.IsNullOrWhiteSpace(requestId)) return ErrorJson("request_id is required.");

            if (peer is not null)
            {
                var escapedReq = DirectTlbxVoiceHelpers.EscapeSegment(requestId);
                if (kind == "elevated")
                {
                    var path = approve ? $"/api/elevated/requests/{escapedReq}/approve" : $"/api/elevated/requests/{escapedReq}/deny";
                    var elevRes = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "POST", path, new JsonObject(), ctx.Cancellation).ConfigureAwait(false);
                    if (!elevRes.Ok) return ErrorJson(elevRes.Error ?? "Failed to resolve remote elevated approval.");
                    return new JsonObject { ["success"] = true, ["peer"] = elevRes.PeerName ?? peer, ["kind"] = kind, ["requestId"] = requestId }.ToJsonString();
                }

                if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required for ACP requests.");
                var escapedSid = DirectTlbxVoiceHelpers.EscapeSegment(sessionId);
                if (kind == "acp_question")
                {
                    var qId = GetString(args, "question_id", "questionId")?.Trim();
                    var ans = GetString(args, "answer")?.Trim();
                    if (string.IsNullOrWhiteSpace(qId) || string.IsNullOrWhiteSpace(ans))
                    {
                        return ErrorJson("question_id and answer are required for acp_question.");
                    }
                    var payload = new JsonObject
                    {
                        ["answers"] = new JsonArray((JsonNode)new JsonObject
                        {
                            ["questionId"] = qId,
                            ["answers"] = new JsonArray((JsonNode)JsonValue.Create(ans)!)
                        })
                    };
                    var qRes = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "POST", $"/api/sessions/{escapedSid}/agent-control/requests/{escapedReq}/user-input", payload, ctx.Cancellation).ConfigureAwait(false);
                    if (!qRes.Ok) return ErrorJson(qRes.Error ?? "Failed to answer remote ACP question.");
                    return new JsonObject { ["success"] = true, ["peer"] = qRes.PeerName ?? peer, ["kind"] = kind, ["requestId"] = requestId }.ToJsonString();
                }

                var optId = GetString(args, "option_id", "optionId")?.Trim();
                var decPayload = new JsonObject { ["decision"] = approve ? "accept" : "decline" };
                if (!string.IsNullOrWhiteSpace(optId)) decPayload["optionId"] = optId;
                var dRes = await DirectTlbxVoiceHelpers.CallPeerAsync(ctx.ConnectV3, peer, "POST", $"/api/sessions/{escapedSid}/agent-control/requests/{escapedReq}/decision", decPayload, ctx.Cancellation).ConfigureAwait(false);
                if (!dRes.Ok) return ErrorJson(dRes.Error ?? "Failed to resolve remote ACP approval.");
                return new JsonObject { ["success"] = true, ["peer"] = dRes.PeerName ?? peer, ["kind"] = "acp_approval", ["requestId"] = requestId, ["decision"] = approve ? "accept" : "decline" }.ToJsonString();
            }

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
        });
    }

    // ---- 12. select_session ----
    private sealed class SelectSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "select_session";
        public string Description => "Focus/show a specific local session in the user's tlbx UI. Requires session_id.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceSelectSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            if (string.IsNullOrWhiteSpace(sessionId)) return Task.FromResult(ErrorJson("session_id is required (pass the id from list_sessions)."));
            if (ctx.SessionManager.GetSession(sessionId) is null) return Task.FromResult(ErrorJson($"Session '{sessionId}' not found."));

            ctx.NotifySelectSession(sessionId);
            return Task.FromResult(new JsonObject { ["success"] = true, ["sessionId"] = sessionId }.ToJsonString());
        });
    }

    // ---- 13. close_session ----
    private sealed class CloseSessionTool(DirectVoiceToolContext ctx) : IVoiceTool
    {
        public string Name => "close_session";
        public string Description => "Close a local or remote Link v3 peer session when explicitly requested by the user. Triggers UI/watch confirmation before closing. Requires session_id and justification.";

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type ArgsType => typeof(VoiceCloseSessionArgs);

        public Task<string> ExecuteAsync(string argumentsJson) => RunLoggedAsync(ctx, Name, argumentsJson, async () =>
        {
            var args = ParseArgs(argumentsJson);
            var sessionId = GetString(args, "session_id", "sessionId", "id")?.Trim();
            var peer = DirectTlbxVoiceHelpers.NormalizePeer(GetString(args, "peer", "device", "host"));
            var justification = GetString(args, "justification", "reason")?.Trim() ?? "Close session";
            if (string.IsNullOrWhiteSpace(sessionId)) return ErrorJson("session_id is required (pass the id from list_sessions).");

            if (peer is not null)
            {
                var remoteSummary = string.Create(CultureInfo.InvariantCulture, $"Close '{sessionId}' on {peer} ({justification})");
                var remoteConfirmed = await ctx.RequestConfirmationAsync(Name, remoteSummary, sessionId, ctx.Cancellation).ConfigureAwait(false);
                if (!remoteConfirmed)
                {
                    return new JsonObject { ["success"] = false, ["declined"] = true, ["peer"] = peer, ["sessionId"] = sessionId }.ToJsonString();
                }

                var delRes = await DirectTlbxVoiceHelpers.CallPeerAsync(
                    ctx.ConnectV3,
                    peer,
                    "DELETE",
                    $"/api/sessions/{DirectTlbxVoiceHelpers.EscapeSegment(sessionId)}",
                    null,
                    ctx.Cancellation).ConfigureAwait(false);
                if (!delRes.Ok) return ErrorJson(delRes.Error ?? "Failed to close remote session.");
                return new JsonObject { ["success"] = true, ["peer"] = delRes.PeerName ?? peer, ["sessionId"] = sessionId }.ToJsonString();
            }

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
        });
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
                opts.Add((JsonNode)new JsonObject { ["optionId"] = opt.OptionId, ["name"] = opt.Name });
            }
            obj["options"] = opts;
        }

        if (req.Questions.Count > 0)
        {
            var qs = new JsonArray();
            foreach (var q in req.Questions)
            {
                qs.Add((JsonNode)new JsonObject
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
