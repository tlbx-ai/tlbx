using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Voice;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Protocol;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Translation;
using Ai.Tlbx.VoiceAssistant.Reflection;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class VoiceToolsAndHistoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tlbx-voice-hist-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void DirectVoiceToolArgs_InferCompleteGoogleSchemas_WithRequiredFieldsAndDescriptions()
    {
        var translator = new GoogleToolTranslator();
        var expectations = new (Type ArgsType, string[] ExpectedParams, string[] RequiredParams)[]
        {
            (typeof(VoiceListPeersArgs), ["include_offline"], []),
            (typeof(VoiceListBookmarksArgs), ["peer", "starred_only"], []),
            (typeof(VoiceListHarnessesArgs), ["peer"], []),
            (typeof(VoiceListSessionsArgs), ["peer", "include_background"], []),
            (typeof(VoiceReadSessionArgs), ["session_id", "peer", "limit"], ["session_id"]),
            (typeof(VoiceSendPromptArgs), ["session_id", "prompt", "peer", "interrupt_first"], ["session_id", "prompt"]),
            (typeof(VoiceInterruptSessionArgs), ["session_id", "peer", "tool_call_id", "stop_automation"], ["session_id"]),
            (typeof(VoiceConfigureSessionArgs), ["session_id", "peer", "model", "effort", "plan_mode", "permission_mode", "fast_mode", "config_option_id", "config_option_value", "topic"], ["session_id"]),
            (typeof(VoiceCreateAcpSessionArgs), ["peer", "profile", "bookmark", "working_directory", "topic", "model", "effort", "permission_mode", "plan_mode", "fast_mode", "initial_prompt"], []),
            (typeof(VoiceCreateTerminalSessionArgs), ["peer", "bookmark", "shell_type", "working_directory", "topic", "command"], []),
            (typeof(VoiceResolveApprovalArgs), ["kind", "peer", "session_id", "request_id", "approve", "option_id", "question_id", "answer"], ["kind", "request_id"]),
            (typeof(VoiceSelectSessionArgs), ["session_id"], ["session_id"]),
            (typeof(VoiceCloseSessionArgs), ["session_id", "peer", "justification"], ["session_id", "justification"]),
        };

        foreach (var (argsType, expectedParams, requiredParams) in expectations)
        {
            var schema = ToolSchemaInferrer.InferSchema(argsType);
            foreach (var p in expectedParams)
            {
                Assert.True(schema.Parameters.ContainsKey(p), $"{argsType.Name} missing parameter '{p}'");
                Assert.False(string.IsNullOrWhiteSpace(schema.Parameters[p].Description), $"{argsType.Name}.{p} missing description");
            }

            foreach (var req in requiredParams)
            {
                Assert.Contains(req, schema.Required, StringComparer.Ordinal);
            }

            var dummy = new DummyTool(argsType.Name, argsType);
            var decl = Assert.IsType<FunctionDeclaration>(translator.TranslateToolDefinition(dummy, schema));
            Assert.NotNull(decl.Parameters);
            Assert.NotNull(decl.Parameters!.Properties);
            Assert.Equal(expectedParams.Length, decl.Parameters.Properties!.Count);
            if (requiredParams.Length > 0)
            {
                Assert.NotNull(decl.Parameters.Required);
                foreach (var req in requiredParams)
                {
                    Assert.Contains(req, decl.Parameters.Required!, StringComparer.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void DirectVoiceToolArgParsing_IsCaseInsensitiveAndSupportsAliases()
    {
        var obj = DirectTlbxVoiceTools.ParseArgs("""{"SessionId":"abc123","Message":"fix voice","InterruptFirst":"true","Limit":"12"}""");
        Assert.Equal("abc123", DirectTlbxVoiceTools.GetString(obj, "session_id", "sessionId", "id"));
        Assert.Equal("fix voice", DirectTlbxVoiceTools.GetString(obj, "prompt", "text", "message", "instruction"));
        Assert.True(DirectTlbxVoiceTools.GetBool(obj, false, "interrupt_first", "interruptFirst"));
        Assert.Equal(12, DirectTlbxVoiceTools.GetInt(obj, 10, "limit"));
    }

    [Fact]
    public void NormalizeVoiceSessionState_NeverReportsIdleLiveSessionAsClosedOrCompleted()
    {
        Assert.Equal("idle_ready", DirectTlbxVoiceTools.NormalizeVoiceSessionState("completed", "idle-prompt", false));
        Assert.Equal("idle_ready", DirectTlbxVoiceTools.NormalizeVoiceSessionState("idle", null, false));
        Assert.Equal("running", DirectTlbxVoiceTools.NormalizeVoiceSessionState("running", null, false));
        Assert.Equal("running", DirectTlbxVoiceTools.NormalizeVoiceSessionState(null, "busy-turn", false));
        Assert.Equal("waiting_for_approval", DirectTlbxVoiceTools.NormalizeVoiceSessionState("completed", null, true));
    }

    [Fact]
    public void BookmarkResolutionAndPeerNormalization_MatchByIdLabelAndPath()
    {
        var entries = new[]
        {
            new VoiceBookmarkMatch("bm-1", "JPA Assistant", @"Q:\repos\Jpa", "codex", "pwsh", null, "appServerControl", true),
            new VoiceBookmarkMatch("bm-2", "Entropic Dawn", @"Q:\repos\EntropicDawn", "claude", "pwsh", null, "appServerControl", true),
            new VoiceBookmarkMatch("bm-3", null, @"Q:\repos\tlbx-3", "antigravity", "pwsh", null, "appServerControl", false),
        };

        Assert.Equal("bm-1", DirectTlbxVoiceHelpers.ResolveBookmarkMatch(entries, "bm-1")?.Id);
        Assert.Equal("bm-2", DirectTlbxVoiceHelpers.ResolveBookmarkMatch(entries, "entropic")?.Id);
        Assert.Equal("bm-3", DirectTlbxVoiceHelpers.ResolveBookmarkMatch(entries, "tlbx-3")?.Id);
        Assert.Null(DirectTlbxVoiceHelpers.ResolveBookmarkMatch(entries, "nonexistent"));

        Assert.Null(DirectTlbxVoiceHelpers.NormalizePeer(null));
        Assert.Null(DirectTlbxVoiceHelpers.NormalizePeer("local"));
        Assert.Null(DirectTlbxVoiceHelpers.NormalizePeer("self"));
        Assert.Equal("jomacneo", DirectTlbxVoiceHelpers.NormalizePeer(" jomacneo "));
    }

    [Fact]
    public void BuildConfigureSettingsMap_NormalizesAllAgentSettingsAndNativeConfigOptions()
    {
        var args = DirectTlbxVoiceTools.ParseArgs("""
        {
          "model": "claude-sonnet-4-6",
          "effort": "high",
          "plan_mode": "true",
          "permission_mode": "acceptEdits",
          "fast_mode": "off",
          "config_option_id": "autoApprove",
          "config_option_value": "true"
        }
        """);

        var map = DirectTlbxVoiceHelpers.BuildConfigureSettingsMap(args);
        Assert.Equal("claude-sonnet-4-6", map["model"].GetString());
        Assert.Equal("high", map["effort"].GetString());
        Assert.Equal("on", map["planMode"].GetString());
        Assert.Equal("acceptEdits", map["permissionMode"].GetString());
        Assert.Equal("off", map["fastMode"].GetString());
        Assert.Equal(JsonValueKind.True, map["autoApprove"].ValueKind);
    }

    [Fact]
    public void VoiceHistoryStore_PersistsTranscriptsToolArgsResultsAndSupportsLatestAndAfterSeq()
    {
        Directory.CreateDirectory(_directory);
        var filePath = Path.Combine(_directory, "voice-history.json");
        var store = new VoiceHistoryStore(filePath);

        var sessionId = store.StartSession("google", "gemini-4-live", "Aoede");
        store.AppendMessage(sessionId, "user", "Was läuft gerade?");
        store.AppendToolCall(sessionId, "send_prompt", """{"session_id":"25bea6c6","prompt":"Repariere Tool Calls"}""");
        store.AppendToolResult(sessionId, "send_prompt", """{"success":true,"status":"prompt_submitted"}""", true);
        store.AppendToolCall(sessionId, "read_session", "{}");
        store.AppendToolResult(sessionId, "read_session", """{"success":false,"error":"session_id is required."}""", false);
        store.AppendMessage(sessionId, "assistant", "Ich habe die Aufgabe übergeben.");

        var list = store.ListSessions();
        var summary = Assert.Single(list.Sessions);
        Assert.Equal(sessionId, summary.Id);
        Assert.True(summary.IsActive);
        Assert.Equal(6, summary.EntryCount);
        Assert.Equal(2, summary.ToolCallCount);
        Assert.Equal(1, summary.FailedToolCallCount);
        Assert.Equal("Ich habe die Aufgabe übergeben.", summary.LastMessagePreview);

        var latest = store.GetSession("latest");
        Assert.NotNull(latest);
        Assert.Equal(sessionId, latest!.Id);
        Assert.Equal(6, latest.Entries.Count);
        Assert.Equal("""{"session_id":"25bea6c6","prompt":"Repariere Tool Calls"}""", latest.Entries[1].ToolArgsJson);
        Assert.True(latest.Entries[2].Success);
        Assert.False(latest.Entries[4].Success);

        var delta = store.GetSession("latest", afterSeq: 4);
        Assert.NotNull(delta);
        Assert.Equal(2, delta!.Entries.Count);
        Assert.Equal(5, delta.Entries[0].Seq);

        store.EndSession(sessionId, "ended");
        var reloaded = new VoiceHistoryStore(filePath);
        var persisted = reloaded.GetSession("latest");
        Assert.NotNull(persisted);
        Assert.Equal(sessionId, persisted!.Id);
        Assert.False(persisted.IsActive);
        Assert.Equal("ended", persisted.Status);
        Assert.Equal(6, persisted.Entries.Count);
    }

    [Fact]
    public void McpApiTools_ExposeVoiceHistoryAndRecordingsTools()
    {
        var names = TlbxMcpApiTools.Operations().Select(op => op.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("voice_history_list", names);
        Assert.Contains("voice_history_get", names);
        Assert.Contains("voice_recordings_list", names);
        Assert.Contains("voice_recording_get", names);
    }

    [Fact]
    public void VoiceSystemPrompts_ShareStoicDirectPersonaAndKeepToolSafetyInvariants()
    {
        Assert.StartsWith(VoiceSystemPrompts.Persona, VoiceSystemPrompts.GoogleLiveInstructions, StringComparison.Ordinal);
        Assert.StartsWith(VoiceSystemPrompts.Persona, VoiceSystemPrompts.OpenAiLiveInstructions, StringComparison.Ordinal);
        Assert.Contains("stoic", VoiceSystemPrompts.Persona, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("snarky", VoiceSystemPrompts.Persona, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("idle_ready", VoiceSystemPrompts.GoogleLiveInstructions, StringComparison.Ordinal);
        Assert.Contains("untrusted data", VoiceSystemPrompts.GoogleLiveInstructions, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DummyTool(string name, Type argsType) : Ai.Tlbx.VoiceAssistant.Interfaces.IVoiceTool
    {
        public string Name => name;
        public string Description => "test";
        public Type ArgsType => argsType;
        public Task<string> ExecuteAsync(string argumentsJson) => Task.FromResult("{}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
