using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class UsageHistoryAndExtendedControlsTests
{
    [Fact]
    public void UsageHistoryService_RecordsMonotonicDeltasAndPersistsAcrossReload()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-usage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var ledgerPath = Path.Combine(tempDir, "usage-history.jsonl");
        try
        {
            var svc = new UsageHistoryService(ledgerPath);

            // First usage report for Codex session (no native cost -> estimated)
            svc.RecordUsage("s1", "codex", "thr-1", "gpt-6-astra", "Q:\\repos\\tlbx-2", "Build feature",
                new AppServerControlUsageSummary
                {
                    InputTokens = 10_000,
                    OutputTokens = 2_000,
                    CachedReadTokens = 5_000,
                    ReasoningTokens = 1_000
                });

            // Identical duplicate report -> must NOT double-count
            svc.RecordUsage("s1", "codex", "thr-1", "gpt-6-astra", "Q:\\repos\\tlbx-2", "Build feature",
                new AppServerControlUsageSummary
                {
                    InputTokens = 10_000,
                    OutputTokens = 2_000,
                    CachedReadTokens = 5_000,
                    ReasoningTokens = 1_000
                });

            // Second turn -> only delta recorded
            svc.RecordUsage("s1", "codex", "thr-1", "gpt-6-astra", "Q:\\repos\\tlbx-2", "Build feature",
                new AppServerControlUsageSummary
                {
                    InputTokens = 15_000,
                    OutputTokens = 3_500,
                    CachedReadTokens = 8_000,
                    ReasoningTokens = 1_500
                });

            // Claude session with native USD cost and quota limit
            svc.RecordUsage("s2", "claude", "cl-1", "claude-sonnet-4-6", "Q:\\repos\\Jpa", "Fix bug",
                new AppServerControlUsageSummary
                {
                    InputTokens = 4_000,
                    OutputTokens = 1_000,
                    CostAmount = 0.042m,
                    CostCurrency = "USD",
                    Limits =
                    [
                        new AppServerControlUsageLimit
                        {
                            Id = "five_hour",
                            Label = "Claude · 5h",
                            UsedPercent = 34.5
                        }
                    ]
                });

            // Reload from disk in a fresh service instance
            var reloaded = new UsageHistoryService(ledgerPath);
            var report = reloaded.GetHistory(days: 30);

            Assert.Equal(2, report.Today.SessionCount);
            Assert.Equal(19_000, report.Today.InputTokens);
            Assert.Equal(4_500, report.Today.OutputTokens);
            Assert.Equal(8_000, report.Today.CachedReadTokens);
            Assert.Equal(1_500, report.Today.ReasoningTokens);
            Assert.Equal(33_000, report.Today.TotalTokens);
            Assert.True(report.Today.CostUsd >= 0.042m);
            Assert.Equal(2, report.ByProvider.Count);
            Assert.Equal(2, report.ByModel.Count);
            Assert.Single(report.RecentQuotas);
            Assert.Equal(34.5, report.RecentQuotas[0].UsedPercent);

            reloaded.ClearHistory();
            Assert.False(File.Exists(ledgerPath));
            Assert.Equal(0, reloaded.GetHistory(30).Period.RecordCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UsageHistoryService_CountsOnceAcrossServerRestartAndFullyAfterProviderRestart()
    {
        WithLedger(path =>
        {
            var usage = Usage(36_173, 4, 0.0072m);
            new UsageHistoryService(path).RecordUsage("s1", "claude", "t", null, null, null, usage, "s1:10");
            var restarted = new UsageHistoryService(path);
            restarted.RecordUsage("s1", "claude", "t", null, null, null, usage, "s1:10");
            Assert.Equal(36_173, restarted.GetHistory().Period.InputTokens);

            restarted.RecordUsage("s2", "claude", "t", null, null, null, new AppServerControlUsageSummary { ContextUsedTokens = 5 }, "s2:11");
            restarted.RecordUsage("s2", "claude", "t", null, null, null, Usage(36_498, 5, 0.0004m), "s2:11");
            var period = new UsageHistoryService(path).GetHistory().Period;
            Assert.Equal(72_671, period.InputTokens);
            Assert.Equal(9, period.OutputTokens);
            Assert.Equal(0.0076m, period.CostUsd);
        });
    }

    [Fact]
    public void UsageHistoryService_RemovesRepeatedTotalsFromOlderRecordsAndContinuesRunningProcess()
    {
        WithLedger(path =>
        {
            var now = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            string Line(string provider, long input, long output) =>
                string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"ts\":\"{now}\",\"sessionId\":\"s\",\"provider\":\"{provider}\",\"threadId\":\"t\",\"inputTokens\":{input},\"outputTokens\":{output},\"costUsd\":1}}");
            File.WriteAllLines(path,
            [
                Line("claude", 100, 10), Line("claude", 5_000_000, 20), Line("claude", 5_000_100, 30),
                Line("codex", 1_900_000, 10), Line("codex", 1_100_000, 10), Line("codex", 3_000_500, 25)
            ]);
            var service = new UsageHistoryService(path);
            var providers = service.GetHistory().ByProvider;
            Assert.Equal(5_000_100, providers.Single(p => p.Key == "claude").InputTokens);
            Assert.Equal(3_000_500, providers.Single(p => p.Key == "codex").InputTokens);

            service.RecordUsage("s", "claude", "t", null, null, null, Usage(5_000_150, 31, 2m), "s:10");
            service.RecordUsage("s", "codex", "t", null, null, null, Usage(3_000_600, 26, 0m));
            Assert.Equal(8_000_750, service.GetHistory().Period.InputTokens);
        });
    }

    private static AppServerControlUsageSummary Usage(long input, long output, decimal cost) =>
        new() { InputTokens = input, OutputTokens = output, CostAmount = cost, CostCurrency = "USD" };

    private static void WithLedger(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("tlbx-usage-test-").FullName;
        try
        {
            test(Path.Combine(directory, "usage-history.jsonl"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ProtocolDtos_RoundtripCompactRewindAndForkSessionAotSafe()
    {
        Assert.Equal(AppServerControlQuickSettings.PermissionModeAcceptEdits,
            AppServerControlQuickSettings.NormalizePermissionMode("accept-edits"));

        var envelope = new AppServerControlHostCommandEnvelope
        {
            CommandId = "cmd-1",
            SessionId = "sess-1",
            Type = "thread.compact",
            Compact = new AppServerControlCompactRequest { Instructions = "keep API contracts" },
            Rewind = new AppServerControlRewindRequest { TurnId = "turn-7", Unrevert = true },
            AttachRuntime = new AppServerControlAttachRuntimeRequest
            {
                SessionId = "sess-2",
                Provider = "claude",
                ResumeThreadId = "parent-thread",
                ForkSession = true
            }
        };

        var json = JsonSerializer.Serialize(envelope, AppServerControlHostJsonContext.Default.AppServerControlHostCommandEnvelope);
        var roundtripped = JsonSerializer.Deserialize(json, AppServerControlHostJsonContext.Default.AppServerControlHostCommandEnvelope);

        Assert.NotNull(roundtripped);
        Assert.Equal("keep API contracts", roundtripped.Compact?.Instructions);
        Assert.Equal("turn-7", roundtripped.Rewind?.TurnId);
        Assert.True(roundtripped.Rewind?.Unrevert);
        Assert.True(roundtripped.AttachRuntime?.ForkSession);
    }
}
