using Ai.Tlbx.MidTerm.Common.Protocol;
using Ai.Tlbx.MidTerm.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.MidTerm.UnitTests.Services.Sessions;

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
}
