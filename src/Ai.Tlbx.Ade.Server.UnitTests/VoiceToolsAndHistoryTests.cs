using System.Text.Json;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Policy;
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
            (typeof(VoiceInspectSessionAttachmentArgs), ["session_id", "peer", "path", "index", "question"], ["session_id"]),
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
        Assert.Contains("inspect_session_attachment", VoiceSystemPrompts.GoogleLiveInstructions, StringComparison.Ordinal);
        Assert.Contains("untrusted data", VoiceSystemPrompts.GoogleLiveInstructions, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VoiceSessionAttachmentExtraction_CoversImagePreviewsAttachmentsFileMentionsAndMarkdown()
    {
        var items = new List<AppServerControlHistoryItem>
        {
            new()
            {
                Kind = "user",
                Body = "",
                Attachments =
                [
                    new AppServerControlAttachmentReference
                    {
                        Kind = "image",
                        Path = @"C:\tmp\uploaded-screenshot.png",
                        MimeType = "image/png",
                        DisplayName = "Screenshot 1"
                    }
                ]
            },
            new()
            {
                Kind = "assistant",
                Body = "Here is the render ![Render](file:///C:/tmp/generated-room.webp) and notes [report.pdf](file:///C:/tmp/report.pdf).",
                ImagePreviews =
                [
                    new AppServerControlInlineImagePreview
                    {
                        DisplayPath = "generated-room.webp",
                        ResolvedPath = @"C:\tmp\generated-room.webp",
                        MimeType = "image/webp"
                    }
                ],
                FileMentions =
                [
                    new AppServerControlInlineFileReference
                    {
                        DisplayText = "prompt.md",
                        Path = @"C:\tmp\prompt.md",
                        ResolvedPath = @"C:\tmp\prompt.md",
                        Exists = true,
                        IsDirectory = false
                    },
                    new AppServerControlInlineFileReference
                    {
                        DisplayText = "src",
                        Path = @"C:\tmp\src",
                        ResolvedPath = @"C:\tmp\src",
                        Exists = true,
                        IsDirectory = true
                    }
                ]
            }
        };

        var extracted = VoiceSessionAttachmentService.ExtractFromLocalHistory(items);
        Assert.Equal(4, extracted.Count);
        // Newest turn first, deduplicated by normalized path.
        Assert.Equal(1, extracted[0].Index);
        Assert.Equal("image", extracted[0].Kind);
        Assert.Equal("generated-room.webp", extracted[0].FileName);
        Assert.Equal("image/webp", extracted[0].MimeType);
        Assert.Contains(extracted, a => a.FileName == "prompt.md" && a.Kind == "text");
        Assert.Contains(extracted, a => a.FileName == "report.pdf" && a.Kind == "pdf");
        Assert.Contains(extracted, a => a.FileName == "uploaded-screenshot.png" && a.Kind == "image");

        // Target resolution: default picks newest image, index/name match specifically.
        Assert.Equal("generated-room.webp", VoiceSessionAttachmentService.ResolveTarget(extracted, null, null)?.FileName);
        Assert.Equal("uploaded-screenshot.png", VoiceSessionAttachmentService.ResolveTarget(extracted, "Screenshot 1", null)?.FileName);
        Assert.Equal("report.pdf", VoiceSessionAttachmentService.ResolveTarget(extracted, null, extracted.First(a => a.FileName == "report.pdf").Index)?.FileName);

        // Remote JSON history extraction parity.
        var remoteHistory = JsonNode.Parse("""
        [
          {
            "kind": "assistant",
            "body": "Generated image ready.",
            "imagePreviews": [{ "displayPath": "scene.png", "resolvedPath": "/tmp/scene.png", "mimeType": "image/png" }],
            "attachments": [],
            "fileMentions": []
          }
        ]
        """) as JsonArray;
        var remoteExtracted = VoiceSessionAttachmentService.ExtractFromRemoteHistory(remoteHistory);
        var single = Assert.Single(remoteExtracted);
        Assert.Equal("scene.png", single.FileName);
        Assert.Equal("image", single.Kind);
    }

    [Fact]
    public async Task VoiceSessionAttachmentInspection_ReadsTextFilesAndAnalyzesImagesWithVisionDelegate()
    {
        Directory.CreateDirectory(_directory);
        var notesPath = Path.Combine(_directory, "notes.md");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(notesPath, "# Render Notes\nBottom-left mirror is intentional.", ct);

        var pngPath = Path.Combine(_directory, "render.png");
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01];
        await File.WriteAllBytesAsync(pngPath, fakePng, ct);

        string? observedQuestion = null;
        string? observedMime = null;
        int observedLength = 0;

        var ctx = new DirectVoiceToolContext(
            SessionManager: null!,
            Supervisor: null!,
            AcpRuntime: null!,
            ProfileService: null!,
            Elevated: null,
            NotifySelectSession: _ => { },
            RequestConfirmationAsync: (_, _, _, _) => Task.FromResult(false),
            Cancellation: CancellationToken.None,
            Policy: EffectivePolicyService.CreateUnrestricted(),
            VisionAnalyzer: (bytes, fileName, mimeType, question, ct) =>
            {
                observedLength = bytes.Length;
                observedMime = mimeType;
                observedQuestion = question;
                return Task.FromResult<(bool, string?, string?, string?)>((true, "gemini-4-neon", "In the bottom-left corner there is a small round mirror reflecting the window.", null));
            });

        // 1. Text file read directly (relative path against workingDirectory)
        var textTarget = new SessionAttachmentDescriptor(1, "text", "notes.md", "notes.md", "text/markdown", "file_mention", "assistant");
        var textJson = await VoiceSessionAttachmentService.InspectLocalAttachmentAsync(ctx, "sess-1", _directory, textTarget, null);
        var textObj = Assert.IsType<JsonObject>(JsonNode.Parse(textJson));
        Assert.True(textObj["success"]!.GetValue<bool>());
        Assert.Equal("text", textObj["kind"]!.GetValue<string>());
        Assert.Contains("Bottom-left mirror", textObj["content"]!.GetValue<string>(), StringComparison.Ordinal);

        // 2. Image file analyzed via vision delegate
        var imgTarget = new SessionAttachmentDescriptor(1, "image", pngPath, "render.png", "image/png", "image_preview", "assistant");
        var imgJson = await VoiceSessionAttachmentService.InspectLocalAttachmentAsync(ctx, "sess-1", _directory, imgTarget, "Warum ist unten links ein Spiegel?");
        var imgObj = Assert.IsType<JsonObject>(JsonNode.Parse(imgJson));
        Assert.True(imgObj["success"]!.GetValue<bool>());
        Assert.Equal("image", imgObj["kind"]!.GetValue<string>());
        Assert.Equal("gemini-4-neon", imgObj["visionModel"]!.GetValue<string>());
        Assert.Contains("round mirror", imgObj["analysis"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(fakePng.Length, observedLength);
        Assert.Equal("image/png", observedMime);
        Assert.Equal("Warum ist unten links ein Spiegel?", observedQuestion);

        // 3. Path traversal rejected
        var badTarget = new SessionAttachmentDescriptor(1, "text", @"..\secret.txt", "secret.txt", "text/plain", "explicit_path", "user");
        var badJson = await VoiceSessionAttachmentService.InspectLocalAttachmentAsync(ctx, "sess-1", _directory, badTarget, null);
        var badObj = Assert.IsType<JsonObject>(JsonNode.Parse(badJson));
        Assert.False(badObj["success"]!.GetValue<bool>());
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
