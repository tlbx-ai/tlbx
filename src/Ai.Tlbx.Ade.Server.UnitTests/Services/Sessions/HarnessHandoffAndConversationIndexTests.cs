using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Services.Sessions;

public sealed class HarnessHandoffAndConversationIndexTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "tlbx-handoff-tests-" + Guid.NewGuid().ToString("N"));

    public HarnessHandoffAndConversationIndexTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup for temp test directory.
        }
    }

    [Fact]
    public void HandoffBuilder_OmitsRoutineToolCallsAndReasoning_KeepsUserAssistantChangedFilesAndErrors()
    {
        var items = new List<AppServerControlHistoryItem>
        {
            new() { Order = 1, Kind = "user", Body = "Fix the login bug in AuthService.cs" },
            new() { Order = 2, Kind = "reasoning", Body = "Let me think through 5000 tokens of internal reasoning..." },
            new()
            {
                Order = 3,
                Kind = "tool",
                Title = "read_file",
                Body = new string('x', 8000),
                ToolPresentation = new AppServerControlToolPresentation
                {
                    Category = "read",
                    Label = "Read AuthService.cs",
                    Outcome = "completed"
                }
            },
            new()
            {
                Order = 4,
                Kind = "tool",
                Title = "edit_file",
                Body = "@@ -1,50 +1,50 @@ huge raw diff body that should not be pasted",
                ToolPresentation = new AppServerControlToolPresentation
                {
                    Category = "edit",
                    Label = "Edited AuthService.cs",
                    Outcome = "completed",
                    Paths = ["src/AuthService.cs"]
                }
            },
            new()
            {
                Order = 5,
                Kind = "tool",
                Title = "dotnet test",
                Body = "Expected 200 but got 401",
                ToolPresentation = new AppServerControlToolPresentation
                {
                    Category = "command",
                    Label = "dotnet test",
                    ExitCode = 1,
                    Outcome = "failed"
                }
            },
            new() { Order = 6, Kind = "assistant", Body = "I updated AuthService.cs, but one unit test still returns 401." }
        };

        var result = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_test1",
            FromProvider: "antigravity",
            FromModel: "gemini-4-neon",
            FromThreadId: "thread-a",
            ToProvider: "codex",
            ToModel: "gpt-6-astra",
            WorkingDirectory: @"Q:\repos\tlbx-1",
            TlbxTopic: "Fix AuthService 401",
            AgentTopic: "Fix the login bug",
            HandoffNote: "Continue debugging the 401 test failure.",
            IsDelta: false,
            AfterOrder: null,
            HistoryItems: items));

        Assert.Equal("full", result.HandoffMode);
        Assert.Equal(2, result.IncludedTurns);
        Assert.Equal(3, result.SkippedToolCalls); // read_file + edit_file + reasoning
        Assert.Equal(6, result.MaxObservedOrder);

        Assert.StartsWith(HarnessHandoffBuilder.MarkerStartPrefix, result.Envelope, StringComparison.Ordinal);
        Assert.EndsWith(HarnessHandoffBuilder.MarkerEnd, result.Envelope, StringComparison.Ordinal);
        Assert.Contains("\"fromProvider\":\"antigravity\"", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("\"toProvider\":\"codex\"", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("Changed files: src/AuthService.cs", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("Continue debugging the 401 test failure.", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("User: Fix the login bug in AuthService.cs", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("Assistant: I updated AuthService.cs, but one unit test still returns 401.", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("Failed tool: dotnet test (exit 1)", result.Envelope, StringComparison.Ordinal);

        // Must NOT include huge read_file output, reasoning, or raw diff body.
        Assert.DoesNotContain(new string('x', 200), result.Envelope, StringComparison.Ordinal);
        Assert.DoesNotContain("internal reasoning", result.Envelope, StringComparison.Ordinal);
        Assert.DoesNotContain("huge raw diff body", result.Envelope, StringComparison.Ordinal);
    }

    [Fact]
    public void HandoffBuilder_DeltaMode_OnlyIncludesItemsAfterOrder_AndStripsNestedHandoff()
    {
        var nestedPrompt =
            "<!-- tlbx:handoff {\"v\":1,\"conv\":\"c1\"} -->\nOld handoff block\n<!-- /tlbx:handoff -->\n\nActual follow-up prompt";
        var items = new List<AppServerControlHistoryItem>
        {
            new() { Order = 1, Kind = "user", Body = "Old turn before handoff" },
            new() { Order = 2, Kind = "assistant", Body = "Old reply before handoff" },
            new() { Order = 3, Kind = "user", Body = nestedPrompt },
            new() { Order = 4, Kind = "assistant", Body = "New reply after handoff" }
        };

        var result = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_delta",
            FromProvider: "codex",
            FromModel: "gpt-6-astra",
            FromThreadId: "thread-b",
            ToProvider: "antigravity",
            ToModel: "gemini-4-neon",
            WorkingDirectory: @"Q:\repos\tlbx-1",
            TlbxTopic: "Delta Test",
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: true,
            AfterOrder: 2,
            HistoryItems: items));

        Assert.Equal("delta", result.HandoffMode);
        Assert.Equal(2, result.IncludedTurns);
        Assert.DoesNotContain("Old turn before handoff", result.Envelope, StringComparison.Ordinal);
        Assert.DoesNotContain("Old handoff block", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("User: Actual follow-up prompt", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("Assistant: New reply after handoff", result.Envelope, StringComparison.Ordinal);
    }

    [Fact]
    public void ConversationIndex_PersistsBothTopics_TracksSegmentsAndFindsPreviousProviderForDelta()
    {
        var indexPath = Path.Combine(_tempDir, "conversation-index.json");
        string convId;

        using (var service = new ConversationIndexService(indexPath))
        {
            convId = service.EnsureConversationForSession(
                sessionId: "sess-1",
                provider: "antigravity",
                nativeThreadId: "agy-thread-1",
                workingDirectory: @"Q:\repos\tlbx-1",
                tlbxTopic: "Initial tlbx topic",
                agentTopic: "Stale agent prompt",
                model: "gemini-4-neon");

            service.UpdateSessionTopic("sess-1", "Updated live tlbx topic");

            var switchedConvId = service.RecordHarnessSwitch(
                sessionId: "sess-1",
                fromProvider: "antigravity",
                fromNativeThreadId: "agy-thread-1",
                fromLastHandedOffOrder: 12,
                toProvider: "codex",
                toNativeThreadId: "codex-thread-2",
                toModel: "gpt-6-astra",
                toEffort: "medium",
                toPermissionMode: "full-access",
                toFastMode: false,
                workingDirectory: @"Q:\repos\tlbx-1",
                tlbxTopic: "Updated live tlbx topic",
                agentTopic: "Stale agent prompt",
                handoffSnapshot: "snapshot");

            Assert.Equal(convId, switchedConvId);

            // Switching back to antigravity must find the exact prior segment + LastHandedOffOrder.
            var prev = service.TryFindPreviousSegmentForProvider("sess-1", "antigravity");
            Assert.NotNull(prev);
            Assert.Equal("agy-thread-1", prev!.NativeThreadId);
            Assert.Equal(12, prev.LastHandedOffOrder);

            service.RecordObservedModels("codex", new AppServerControlQuickSettingsSummary
            {
                ModelOptions =
                [
                    new AppServerControlQuickSettingsOption { Value = "gpt-6-astra", Label = "GPT-6 Astra" },
                    new AppServerControlQuickSettingsOption { Value = "hidden-model", Label = "Hidden", Hidden = true }
                ]
            });

            service.Flush();
        }

        // Reload from disk to verify persistence.
        using (var reloaded = new ConversationIndexService(indexPath))
        {
            var reopenedId = reloaded.EnsureConversationForSession(
                sessionId: "sess-2",
                provider: "codex",
                nativeThreadId: "codex-thread-2",
                workingDirectory: @"Q:\repos\tlbx-1");
            Assert.Equal(convId, reopenedId);

            var prevAfterReload = reloaded.TryFindPreviousSegmentForProvider("sess-2", "antigravity");
            Assert.NotNull(prevAfterReload);
            Assert.Equal("agy-thread-1", prevAfterReload!.NativeThreadId);
            Assert.Equal(12, prevAfterReload.LastHandedOffOrder);
        }
    }

    [Fact]
    public void AntigravityResumeCatalog_ReadsTopLevelConversationsAndSkipsSubagents()
    {
        var fakeHome = Path.Combine(_tempDir, "home");
        var agyDir = Path.Combine(fakeHome, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(agyDir);
        var dbPath = Path.Combine(agyDir, "conversation_summaries.db");

        SqliteNativeLoader.EnsureProvider(_tempDir);
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE conversation_summaries (
                  conversation_id text PRIMARY KEY,
                  title text NOT NULL DEFAULT '',
                  preview text NOT NULL DEFAULT '',
                  last_modified_time datetime NOT NULL,
                  workspace_uris text NOT NULL,
                  parent_conversation_id text NOT NULL DEFAULT '',
                  nesting_depth integer NOT NULL DEFAULT 0,
                  app_data_dir text NOT NULL DEFAULT ''
                );
                INSERT INTO conversation_summaries VALUES
                  ('conv-top-1', 'T3code Checkout', 'T3code Checkout', '2026-12-03 00:27:10+00:00', '["file:///Q:/repos/Jpa"]', '', 0, 'antigravity-cli'),
                  ('conv-sub-1', 'Research Subagent', 'Subagent', '2026-12-03 00:28:00+00:00', '["file:///Q:/repos/Jpa"]', 'conv-top-1', 1, 'antigravity-cli'),
                  ('conv-top-2', 'Older Session', 'Old preview', '2026-12-02 10:00:00+00:00', '["file:///Q:/repos/tlbx-1"]', '', 0, 'antigravity-cli');
                """;
            cmd.ExecuteNonQuery();
        }

        var catalog = new ProviderResumeCatalogService(
            resolveProfileDirectory: _ => fakeHome,
            settingsDirectory: _tempDir);

        var all = catalog.GetCandidates(
            "antigravity",
            workingDirectory: null,
            includeAllDirectories: true,
            ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, all.Count);
        Assert.Equal("conv-top-1", all[0].SessionId);
        Assert.Equal("T3code Checkout", all[0].Title);
        Assert.Equal(@"Q:\repos\Jpa", all[0].WorkingDirectory);
        Assert.Equal("conv-top-2", all[1].SessionId);
    }

    [Fact]
    public void ReadLocalProviderModels_LoadsCodexAndClaudeCaches()
    {
        var fakeHome = Path.Combine(_tempDir, "model-home");
        Directory.CreateDirectory(Path.Combine(fakeHome, ".codex"));
        File.WriteAllText(
            Path.Combine(fakeHome, ".codex", "models_cache.json"),
            """
            {
              "models": [
                { "slug": "gpt-6-sol", "display_name": "GPT-6-Sol", "description": "Older", "visibility": "list", "priority": 2 },
                { "slug": "gpt-hidden", "display_name": "Hidden", "visibility": "hide", "priority": 0 },
                { "slug": "gpt-6.2-astra", "display_name": "GPT-6.2-Astra", "description": "Flagship", "visibility": "list", "priority": 1 }
              ]
            }
            """);

        Directory.CreateDirectory(Path.Combine(fakeHome, ".claude"));
        File.WriteAllText(
            Path.Combine(fakeHome, ".claude", "settings.json"),
            """{ "model": "sonnet" }""");
        File.WriteAllText(
            Path.Combine(fakeHome, ".claude", "stats-cache.json"),
            """{ "modelUsage": { "claude-opus-4-6": {}, "claude-sonnet-4-6": {} } }""");

        var codexModels = ConversationIndexService.ReadLocalProviderModels("codex", fakeHome);
        Assert.Equal(2, codexModels.Count);
        Assert.Equal("gpt-6.2-astra", codexModels[0].Id);
        Assert.Equal("GPT-6.2-Astra", codexModels[0].Label);
        Assert.Equal("gpt-6-sol", codexModels[1].Id);

        var claudeModels = ConversationIndexService.ReadLocalProviderModels("claude", fakeHome);
        Assert.Contains(claudeModels, m => m.Id == "sonnet");
        Assert.Contains(claudeModels, m => m.Id == "claude-opus-4-6");
        Assert.Contains(claudeModels, m => m.Id == "claude-sonnet-4-6");

        Directory.CreateDirectory(Path.Combine(fakeHome, ".grok"));
        File.WriteAllText(
            Path.Combine(fakeHome, ".grok", "models_cache.json"),
            """
            {
              "models": {
                "grok-4.7": { "info": { "id": "grok-4.7", "name": "Grok 4.7", "description": "Frontier", "hidden": false, "supported_in_api": true } },
                "grok-hidden": { "info": { "id": "grok-hidden", "name": "Hidden", "hidden": true, "supported_in_api": true } },
                "grok-disabled": { "info": { "id": "grok-disabled", "name": "Disabled", "hidden": false, "supported_in_api": false } }
              }
            }
            """);

        var grokModels = ConversationIndexService.ReadLocalProviderModels("grok", fakeHome);
        Assert.Single(grokModels);
        Assert.Equal("grok-4.7", grokModels[0].Id);
        Assert.Equal("Grok 4.7", grokModels[0].Label);
    }

    [Fact]
    public void Build_FullHandoff_UnwrapsPriorHandoffTranscriptWithoutNestingMarkers()
    {
        var firstHandoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_multi",
            FromProvider: "antigravity",
            FromModel: "gemini-4-neon",
            FromThreadId: "ag-1",
            ToProvider: "grok",
            ToModel: "grok-4.7",
            WorkingDirectory: @"Q:\repos\Jpa",
            TlbxTopic: "Multi-hop",
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: false,
            AfterOrder: null,
            HistoryItems:
            [
                new AppServerControlHistoryItem { Order = 1, Kind = "user", Body = "Remember ZETA-101." },
                new AppServerControlHistoryItem { Order = 2, Kind = "assistant", Body = "Stored." }
            ]));

        var secondHandoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_multi",
            FromProvider: "grok",
            FromModel: "grok-4.7",
            FromThreadId: "grok-1",
            ToProvider: "codex",
            ToModel: "gpt-6.2-astra",
            WorkingDirectory: @"Q:\repos\Jpa",
            TlbxTopic: "Multi-hop",
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: false,
            AfterOrder: null,
            HistoryItems:
            [
                new AppServerControlHistoryItem
                {
                    Order = 1,
                    Kind = "user",
                    Body = $"{firstHandoff.Envelope}\n\nAlso remember OMEGA-202."
                },
                new AppServerControlHistoryItem { Order = 2, Kind = "assistant", Body = "Acknowledged." }
            ]));

        Assert.Contains("ZETA-101", secondHandoff.Envelope, StringComparison.Ordinal);
        Assert.Contains("OMEGA-202", secondHandoff.Envelope, StringComparison.Ordinal);
        // Must contain exactly one outer handoff start/end marker pair (no nested markers).
        Assert.Equal(1, secondHandoff.Envelope.Split("<!-- tlbx:handoff ", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, secondHandoff.Envelope.Split("<!-- /tlbx:handoff -->", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Build_PreservesOriginalUserRequestAndRecentTurnsUnderTightBudget()
    {
        var items = new List<AppServerControlHistoryItem>
        {
            new() { Order = 1, Kind = "user", Body = "ORIGINAL-GOAL: Build the payment ledger." },
            new() { Order = 2, Kind = "assistant", Body = "Starting ledger design." }
        };
        for (var i = 3; i <= 20; i += 2)
        {
            var turnLabel = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var replyLabel = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            items.Add(new() { Order = i, Kind = "user", Body = $"Middle turn {turnLabel}: " + new string('x', 300) });
            items.Add(new() { Order = i + 1, Kind = "assistant", Body = $"Middle reply {replyLabel}: " + new string('y', 300) });
        }
        items.Add(new() { Order = 21, Kind = "user", Body = "LATEST-USER: Now add CSV export." });
        items.Add(new() { Order = 22, Kind = "assistant", Body = "LATEST-ASSISTANT: CSV export ready." });

        var result = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_anchor",
            FromProvider: "antigravity",
            FromModel: "gemini-4-neon",
            FromThreadId: "ag-1",
            ToProvider: "codex",
            ToModel: "gpt-6.2-sol",
            WorkingDirectory: @"Q:\repos\Jpa",
            TlbxTopic: "Anchor test",
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: false,
            AfterOrder: null,
            HistoryItems: items,
            MaxChars: 2_000));

        Assert.Contains("ORIGINAL-GOAL: Build the payment ledger.", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("LATEST-USER: Now add CSV export.", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("LATEST-ASSISTANT: CSV export ready.", result.Envelope, StringComparison.Ordinal);
        Assert.Contains("earlier messages omitted due to context budget", result.Envelope, StringComparison.Ordinal);
        Assert.Equal(64_000, HarnessHandoffBuilder.DefaultMaxChars);
    }

    [Fact]
    public void MergeHandoffPrefixIntoWindow_PreservesPriorHistoryOnEmptyTargetHostAndOffsetsNewTurns()
    {
        var prefix = new List<AppServerControlHistoryItem>
        {
            new() { EntryId = "handoff:1:0:u1", Order = 0, Kind = "user", Body = "First prompt" },
            new() { EntryId = "handoff:1:1:a1", Order = 1, Kind = "assistant", Body = "First reply" },
            new() { EntryId = "handoff:1:2:div", Order = 2, Kind = "notice", ItemType = "harness_handoff", Title = "antigravity → codex" }
        };

        var emptyTarget = new AppServerControlHistoryWindowResponse
        {
            SessionId = "s1",
            Provider = "codex",
            HistoryCount = 0,
            HistoryWindowStart = 0,
            HistoryWindowEnd = 0,
            History = []
        };

        var mergedInitial = SessionAppServerControlHostRuntimeService.MergeHandoffPrefixIntoWindow(
            prefix, emptyTarget, startIndex: null, count: 80);

        Assert.Equal(3, mergedInitial.HistoryCount);
        Assert.Equal(0, mergedInitial.HistoryWindowStart);
        Assert.Equal(3, mergedInitial.HistoryWindowEnd);
        Assert.False(mergedInitial.HasOlderHistory);
        Assert.False(mergedInitial.HasNewerHistory);
        Assert.Equal(["First prompt", "First reply", ""], mergedInitial.History.Select(item => item.Body), StringComparer.Ordinal);
        Assert.Equal("harness_handoff", mergedInitial.History[2].ItemType);

        var targetWithNewTurn = new AppServerControlHistoryWindowResponse
        {
            SessionId = "s1",
            Provider = "codex",
            HistoryCount = 2,
            HistoryWindowStart = 0,
            HistoryWindowEnd = 2,
            History =
            [
                new AppServerControlHistoryItem { EntryId = "codex-u1", Order = 0, Kind = "user", Body = "Second prompt" },
                new AppServerControlHistoryItem { EntryId = "codex-a1", Order = 1, Kind = "assistant", Body = "Second reply" }
            ]
        };

        var mergedWithNewTurn = SessionAppServerControlHostRuntimeService.MergeHandoffPrefixIntoWindow(
            prefix, targetWithNewTurn, startIndex: null, count: 80);

        Assert.Equal(5, mergedWithNewTurn.HistoryCount);
        Assert.Equal(0, mergedWithNewTurn.HistoryWindowStart);
        Assert.Equal(5, mergedWithNewTurn.HistoryWindowEnd);
        Assert.Equal([0, 1, 2, 3, 4], mergedWithNewTurn.History.Select(item => item.Order));
        Assert.Equal("Second reply", mergedWithNewTurn.History[4].Body);

        var slicedMiddle = SessionAppServerControlHostRuntimeService.MergeHandoffPrefixIntoWindow(
            prefix, targetWithNewTurn, startIndex: 1, count: 3);

        Assert.Equal(5, slicedMiddle.HistoryCount);
        Assert.Equal(1, slicedMiddle.HistoryWindowStart);
        Assert.Equal(4, slicedMiddle.HistoryWindowEnd);
        Assert.True(slicedMiddle.HasOlderHistory);
        Assert.True(slicedMiddle.HasNewerHistory);
        Assert.Equal(["handoff:1:1:a1", "handoff:1:2:div", "codex-u1"], slicedMiddle.History.Select(item => item.EntryId), StringComparer.Ordinal);
    }

    [Fact]
    public void OffsetPatchForHandoffPrefix_OffsetsHistoryCountAndUpsertOrders()
    {
        var patch = new AppServerControlHistoryPatch
        {
            SessionId = "s1",
            HistoryCount = 2,
            HistoryUpserts =
            [
                new AppServerControlHistoryItem { EntryId = "u1", Order = 0, Kind = "user", Body = "Next" },
                new AppServerControlHistoryItem { EntryId = "a1", Order = 1, Kind = "assistant", Body = "Reply" }
            ]
        };

        var offset = SessionAppServerControlHostRuntimeService.OffsetPatchForHandoffPrefix(patch, prefixCount: 5);

        Assert.Equal(7, offset.HistoryCount);
        Assert.Equal([5, 6], offset.HistoryUpserts.Select(item => item.Order));
        Assert.Equal(2, patch.HistoryCount);
        Assert.Equal([0, 1], patch.HistoryUpserts.Select(item => item.Order));
    }

    [Fact]
    public void Build_MultiHopWithMergedHistoryPrefix_DoesNotDuplicatePriorTurns()
    {
        var firstHandoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_multi_prefix",
            FromProvider: "antigravity",
            FromModel: "gemini-4-hydrogen",
            FromThreadId: "ag-1",
            ToProvider: "codex",
            ToModel: "gpt-6-luna",
            WorkingDirectory: @"Q:\repos\Jpa",
            TlbxTopic: "Multi-hop",
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: false,
            AfterOrder: null,
            HistoryItems:
            [
                new AppServerControlHistoryItem { Order = 1, Kind = "user", Body = "Remember CHARLIE-AGY-303." },
                new AppServerControlHistoryItem { Order = 2, Kind = "assistant", Body = "OK CHARLIE-AGY-303" }
            ]));

        // Simulate merged history window on Codex: prefix items (0..2) + Codex's own post-handoff turn (3..4).
        var secondHandoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_multi_prefix",
            FromProvider: "codex",
            FromModel: "gpt-6-luna",
            FromThreadId: "codex-1",
            ToProvider: "claude",
            ToModel: "claude-haiku-5-5",
            WorkingDirectory: @"Q:\repos\Jpa",
            TlbxTopic: "Multi-hop",
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: false,
            AfterOrder: null,
            HistoryItems:
            [
                new AppServerControlHistoryItem { Order = 0, Kind = "user", Body = "Remember CHARLIE-AGY-303." },
                new AppServerControlHistoryItem { Order = 1, Kind = "assistant", Body = "OK CHARLIE-AGY-303" },
                new AppServerControlHistoryItem { Order = 2, Kind = "notice", ItemType = "harness_handoff", Title = "antigravity (gemini-4-hydrogen) → codex (gpt-6-luna)" },
                new AppServerControlHistoryItem { Order = 3, Kind = "user", Body = $"{firstHandoff.Envelope}\n\nWhat was the codeword?" },
                new AppServerControlHistoryItem { Order = 4, Kind = "assistant", Body = "CHARLIE-AGY-303" }
            ]));

        Assert.Equal(4, secondHandoff.IncludedTurns);
        Assert.Equal(1, secondHandoff.Envelope.Split("Remember CHARLIE-AGY-303.", StringSplitOptions.None).Length - 1);
        Assert.Contains("User: What was the codeword?", secondHandoff.Envelope, StringComparison.Ordinal);
    }

    [Fact]
    public void ConversationIndex_IgnoresSessionIdPlaceholder_ClosesOutgoingSegmentAfterTargetAttach_AndExtractsTopicFromItems()
    {
        var indexPath = Path.Combine(_tempDir, "conv-index-fixes.json");
        using var service = new ConversationIndexService(indexPath);

        // 1. Placeholder window where ThreadId == sessionId must be ignored (no phantom segment).
        service.RecordSessionWindowSnapshot(
            sessionId: "15cf2126",
            provider: "codex",
            workingDirectory: @"Q:\repos\tlbx-1",
            tlbxTopic: null,
            window: new AppServerControlHistoryWindowResponse
            {
                SessionId = "15cf2126",
                Provider = "codex",
                Thread = new AppServerControlThreadSummary { ThreadId = "15cf2126" },
                History = []
            });
        Assert.Null(service.GetConversationIdForSession("15cf2126"));

        // 2. Real threadId with empty History but populated Items must populate AgentTopic & PreviewText.
        service.RecordSessionWindowSnapshot(
            sessionId: "15cf2126",
            provider: "codex",
            workingDirectory: @"Q:\repos\tlbx-1",
            tlbxTopic: null,
            window: new AppServerControlHistoryWindowResponse
            {
                SessionId = "15cf2126",
                Provider = "codex",
                Thread = new AppServerControlThreadSummary { ThreadId = "codex-real-uuid-1" },
                QuickSettings = new AppServerControlQuickSettingsSummary { Model = "gpt-6-luna" },
                History = [],
                Items =
                [
                    new AppServerControlItemSummary { ItemId = "u1", ItemType = "user_message", Detail = "Remember ALPHA-101" },
                    new AppServerControlItemSummary { ItemId = "a1", ItemType = "assistant_message", Detail = "OK ALPHA-101" }
                ]
            });

        // 3. Simulate target harness firing HistoryWindowCached BEFORE RecordHarnessSwitch runs.
        service.RecordSessionWindowSnapshot(
            sessionId: "15cf2126",
            provider: "claude",
            workingDirectory: @"Q:\repos\tlbx-1",
            tlbxTopic: null,
            window: new AppServerControlHistoryWindowResponse
            {
                SessionId = "15cf2126",
                Provider = "claude",
                Thread = new AppServerControlThreadSummary { ThreadId = "claude-real-uuid-2" },
                QuickSettings = new AppServerControlQuickSettingsSummary { Model = "claude-haiku-5-5" },
                History = []
            });

        service.RecordHarnessSwitch(
            sessionId: "15cf2126",
            fromProvider: "codex",
            fromNativeThreadId: "codex-real-uuid-1",
            fromLastHandedOffOrder: 5,
            toProvider: "claude",
            toNativeThreadId: "claude-real-uuid-2",
            toModel: "claude-haiku-5-5",
            toEffort: null,
            toPermissionMode: "auto",
            toFastMode: false,
            workingDirectory: @"Q:\repos\tlbx-1",
            tlbxTopic: null,
            agentTopic: null,
            handoffSnapshot: null);

        var prevCodex = service.TryFindPreviousSegmentForProvider("15cf2126", "codex");
        Assert.NotNull(prevCodex);
        Assert.Equal("codex-real-uuid-1", prevCodex!.NativeThreadId);
        Assert.NotNull(prevCodex.EndedAtUtc);
        Assert.Equal(5, prevCodex.LastHandedOffOrder);
    }

    [Fact]
    public void FindLastDepartureOrderForProvider_ReturnsDividerOrderForDeltaReturn()
    {
        var items = new List<AppServerControlHistoryItem>
        {
            new() { Order = 0, Kind = "user", Body = "Turn 1 on Antigravity" },
            new() { Order = 1, Kind = "assistant", Body = "Reply 1 on Antigravity" },
            new() { Order = 2, Kind = "notice", ItemType = "harness_handoff", Title = "antigravity (gemini-4-hydrogen) → codex (gpt-6-luna)" },
            new() { Order = 3, Kind = "user", Body = "Turn 2 on Codex" },
            new() { Order = 4, Kind = "assistant", Body = "Reply 2 on Codex" },
            new() { Order = 5, Kind = "notice", ItemType = "harness_handoff", Title = "codex (gpt-6-luna) → grok (grok-4.7-build-fast)" },
            new() { Order = 6, Kind = "user", Body = "Turn 3 on Grok" },
            new() { Order = 7, Kind = "assistant", Body = "Reply 3 on Grok" }
        };

        var afterOrder = SessionAppServerControlRuntimeService.FindLastDepartureOrderForProvider(items, "antigravity");
        Assert.Equal(2, afterOrder);

        var delta = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: "conv_return",
            FromProvider: "grok",
            FromModel: "grok-4.7-build-fast",
            FromThreadId: "grok-1",
            ToProvider: "antigravity",
            ToModel: "gemini-4-hydrogen",
            WorkingDirectory: @"Q:\repos\tlbx-1",
            TlbxTopic: null,
            AgentTopic: null,
            HandoffNote: null,
            IsDelta: true,
            AfterOrder: afterOrder,
            HistoryItems: items));

        Assert.Equal("delta", delta.HandoffMode);
        Assert.Equal(4, delta.IncludedTurns);
        Assert.DoesNotContain("Turn 1 on Antigravity", delta.Envelope, StringComparison.Ordinal);
        Assert.Contains("Turn 2 on Codex", delta.Envelope, StringComparison.Ordinal);
        Assert.Contains("Turn 3 on Grok", delta.Envelope, StringComparison.Ordinal);
    }
}
