using System.Reflection;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;
using Xunit;

namespace Ai.Tlbx.Ade.AgentHost.UnitTests;

public sealed class ClaudeContextUsageTests
{
    [Fact]
    public async Task BridgeContext_ReportsWindowBeforeAnyTurnAndKeepsLiveUsageDuringTurn()
    {
        var reported = new List<AppServerControlUsageSummary>();
        await using var runtime = new ClaudeAppServerControlAgentRuntime(e =>
        {
            if (e.AgentMetadataUpdated?.Usage is { } usage) reported.Add(usage);
        });

        Bridge(runtime, """{"type":"bridge.context","context":{}}""");
        Assert.Empty(reported);

        Bridge(runtime, """{"type":"bridge.context","context":{"usedTokens":36000,"windowTokens":1000000}}""");
        Assert.Equal(36_000, reported[^1].ContextUsedTokens);
        Assert.Equal(1_000_000, reported[^1].ContextWindowTokens);

        typeof(ClaudeAppServerControlAgentRuntime).GetField("_activeTurnId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(runtime, "turn");
        Bridge(runtime, """{"type":"bridge.context","context":{"usedTokens":10,"windowTokens":200000}}""");
        Assert.Equal(36_000, reported[^1].ContextUsedTokens);
        Assert.Equal(200_000, reported[^1].ContextWindowTokens);

        Bridge(runtime, """{"type":"result","subtype":"success","is_error":false,"modelUsage":{"m":{"inputTokens":5,"outputTokens":1,"contextWindow":1000000}}}""");
        Bridge(runtime, """{"type":"bridge.context","context":{"usedTokens":36000,"windowTokens":400000}}""");
        Assert.Equal(1_000_000, reported[^1].ContextWindowTokens);
    }

    private static void Bridge(ClaudeAppServerControlAgentRuntime runtime, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var type = root.GetProperty("type").GetString();
        object?[] arguments = type == "result" ? [root, json] : [type, root, json];
        typeof(ClaudeAppServerControlAgentRuntime)
            .GetMethod(type == "result" ? "HandleResult" : "HandleBridgeMessage", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runtime, arguments);
    }
}
