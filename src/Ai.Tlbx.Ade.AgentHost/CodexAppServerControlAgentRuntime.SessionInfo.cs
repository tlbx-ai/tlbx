using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;

namespace Ai.Tlbx.Ade.AgentHost;

internal sealed partial class CodexAppServerControlAgentRuntime
{
    private async Task<JsonElement?> TryReadUsageDataAsync(string method, CancellationToken ct)
    {
        try
        {
            return await SendCodexRequestAsync(method, id => BuildJsonString(writer =>
            {
                writer.WriteStartObject(); writer.WriteString("id", id); writer.WriteString("method", method);
                writer.WritePropertyName("params"); writer.WriteStartObject();
                if (method == "account/read") writer.WriteBoolean("refreshToken", false);
                writer.WriteEndObject(); writer.WriteEndObject();
            }), ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private async Task<HostCommandOutcome> ReadUsageAsync(AppServerControlHostCommandEnvelope command, CancellationToken ct)
    {
        EnsureAttached();
        var threadId = _providerThreadId;
        var accountRead = TryReadUsageDataAsync("account/read", ct);
        var limitsRead = TryReadUsageDataAsync("account/rateLimits/read", ct);
        var activityRead = TryReadUsageDataAsync("account/usage/read", ct);
        await Task.WhenAll(accountRead, limitsRead, activityRead).ConfigureAwait(false);
        if (!string.Equals(threadId, _providerThreadId, StringComparison.Ordinal))
            throw new InvalidOperationException("Session changed while reading usage.");
        var account = await accountRead.ConfigureAwait(false);
        var limits = await limitsRead.ConfigureAwait(false);
        AppServerControlUsageSummary usage;
        lock (_usageSync)
        {
            usage = _usage?.Clone() ?? new();
            usage.AccountLabel = account is { } a ? GetString(a, "account", "email") ?? GetString(a, "account", "type") : null;
            usage.AccountPlan = account is { } plan ? GetString(plan, "account", "planType") : null;
            usage.LimitsStatus = limits is null ? "unavailable" : "reported";
            usage.LimitsCheckedAt = DateTimeOffset.UtcNow;
            usage.Limits.Clear();
            usage.CreditBalance = null;
            usage.UnlimitedCredits = null;
            if (limits is { } result) ApplyCodexLimits(usage, GetObject(result, "rateLimits") ?? result);
            _usage = usage;
        }
        _emit(CreateEvent("agent.metadata.updated", null, null, null, "codex.app-server", "usage.read", default,
            e => e.AgentMetadataUpdated = new() { Usage = usage.Clone() }));
        // Keep the year of daily buckets out of recurring metadata events and history.
        var response = usage.Clone();
        if (await activityRead.ConfigureAwait(false) is { } activity)
            response.Activity = ReadActivity(activity);
        return new() { Result = new() { CommandId = command.CommandId, SessionId = command.SessionId, Usage = response } };
    }

    private static AccountTokenActivity? ReadActivity(JsonElement result)
    {
        if (GetObject(result, "summary") is not { } summary) return null;
        var activity = new AccountTokenActivity
        {
            LifetimeTokens = GetLong(summary, "lifetimeTokens"),
            PeakDailyTokens = GetLong(summary, "peakDailyTokens"),
            LongestRunningTurnSec = GetLong(summary, "longestRunningTurnSec"),
            CurrentStreakDays = GetLong(summary, "currentStreakDays"),
            LongestStreakDays = GetLong(summary, "longestStreakDays")
        };
        if (result.TryGetProperty("dailyUsageBuckets", out var days) && days.ValueKind == JsonValueKind.Array)
        {
            using var entries = days.EnumerateArray();
            while (entries.MoveNext())
            {
                var day = entries.Current;
                if (day.ValueKind == JsonValueKind.Object && GetString(day, "startDate") is { } date &&
                    DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                    GetLong(day, "tokens") is long tokens && tokens >= 0)
                    activity.Daily[date] = tokens;
            }
        }
        return activity;
    }

    private static void ApplyCodexLimits(AppServerControlUsageSummary usage, JsonElement native)
    {
        if (GetObject(native, "credits") is { } credits)
        {
            usage.UnlimitedCredits = credits.TryGetProperty("unlimited", out var flag) && flag.ValueKind == JsonValueKind.True;
            usage.CreditBalance = decimal.TryParse(GetString(credits, "balance"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var balance) ? balance : null;
        }
        foreach (var name in new[] { "primary", "secondary" })
        {
            var limit = ProviderUsageLimits.Read(native, name, name, "usedPercent");
            if (limit is null) continue;
            usage.Limits.RemoveAll(existing => existing.Id == name);
            usage.Limits.Add(limit);
        }
    }
}
