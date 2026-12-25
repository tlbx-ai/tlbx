using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

internal sealed class UsageLedgerRecord
{
    public DateTimeOffset Ts { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Topic { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cwd { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedReadTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public decimal CostUsd { get; set; }
    public bool CostEstimated { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CounterScope { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsageCounterTotals? Totals { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UsageLedgerQuotaEntry>? Quotas { get; set; }
}

internal sealed class UsageCounterTotals
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedReadTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public decimal CostUsd { get; set; }

    public void RaiseTo(UsageCounterTotals other)
    {
        InputTokens = Math.Max(InputTokens, other.InputTokens);
        OutputTokens = Math.Max(OutputTokens, other.OutputTokens);
        CachedReadTokens = Math.Max(CachedReadTokens, other.CachedReadTokens);
        ReasoningTokens = Math.Max(ReasoningTokens, other.ReasoningTokens);
        CostUsd = Math.Max(CostUsd, other.CostUsd);
    }
}

internal sealed class UsageLedgerQuotaEntry
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double UsedPercent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResetsAt { get; set; }
}

[JsonSerializable(typeof(UsageLedgerRecord))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class UsageHistoryJsonContext : JsonSerializerContext;

/// <summary>
/// Persists cross-session token, cost, and quota usage deltas to an append-only JSONL ledger
/// under SettingsDirectory, computing monotonic per-session watermarks to prevent double counting.
/// </summary>
public sealed class UsageHistoryService
{
    private const int RetentionDays = 90;
    private const int MaxInMemoryRecords = 50_000;

    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly List<UsageLedgerRecord> _records = [];
    private readonly Dictionary<string, UsageCounterTotals> _watermarks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastQuotaRecordedByProvider = new(StringComparer.OrdinalIgnoreCase);

    public UsageHistoryService(SettingsService settingsService)
        : this(Path.Combine(settingsService.SettingsDirectory, "usage-history.jsonl"))
    {
    }

    internal UsageHistoryService(string filePath)
    {
        _filePath = filePath;
        LoadFromDisk();
    }

    public void RecordUsage(
        string sessionId,
        string provider,
        string? nativeThreadId,
        string? model,
        string? workingDirectory,
        string? topic,
        AppServerControlUsageSummary? usage,
        string? counterScope = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(provider) || usage is null)
            return;

        var normalizedProvider = provider.Trim().ToLowerInvariant();
        var watermarkKey = GetWatermarkKey(normalizedProvider, nativeThreadId, sessionId, null);

        var curInput = Math.Max(0L, usage.InputTokens ?? 0L);
        var curOutput = Math.Max(0L, usage.OutputTokens ?? 0L);
        var curCached = Math.Max(0L, usage.CachedReadTokens ?? 0L);
        var curReasoning = Math.Max(0L, usage.ReasoningTokens ?? 0L);
        var hasNativeCost = usage.CostAmount is > 0 &&
            (string.IsNullOrWhiteSpace(usage.CostCurrency) ||
             usage.CostCurrency.Equals("USD", StringComparison.OrdinalIgnoreCase));
        var curNativeCost = hasNativeCost ? usage.CostAmount!.Value : 0m;

        var now = DateTimeOffset.UtcNow;
        UsageLedgerRecord? toAppend = null;

        lock (_lock)
        {
            var hasCounters = curInput > 0 || curOutput > 0 || curCached > 0 || curReasoning > 0 || curNativeCost > 0m;
            var wm = hasCounters
                ? GetWatermark(watermarkKey, counterScope, curInput, curOutput)
                : new UsageCounterTotals();

            var dInput = curInput > wm.InputTokens ? curInput - wm.InputTokens : 0L;
            var dOutput = curOutput > wm.OutputTokens ? curOutput - wm.OutputTokens : 0L;
            var dCached = curCached > wm.CachedReadTokens ? curCached - wm.CachedReadTokens : 0L;
            var dReasoning = curReasoning > wm.ReasoningTokens ? curReasoning - wm.ReasoningTokens : 0L;
            var dCost = curNativeCost > wm.CostUsd ? curNativeCost - wm.CostUsd : 0m;

            wm.RaiseTo(new UsageCounterTotals
            {
                InputTokens = curInput,
                OutputTokens = curOutput,
                CachedReadTokens = curCached,
                ReasoningTokens = curReasoning,
                CostUsd = curNativeCost
            });

            var hasTokenDelta = dInput > 0 || dOutput > 0 || dCached > 0 || dReasoning > 0 || dCost > 0m;

            List<UsageLedgerQuotaEntry>? quotas = null;
            if (usage.Limits.Count > 0)
            {
                var shouldRecordQuota = !_lastQuotaRecordedByProvider.TryGetValue(normalizedProvider, out var lastQuotaTs)
                    || (now - lastQuotaTs) >= TimeSpan.FromMinutes(10);
                if (shouldRecordQuota)
                {
                    quotas = [];
                    foreach (var limit in usage.Limits)
                    {
                        if (limit.UsedPercent is { } pct && !double.IsNaN(pct))
                        {
                            quotas.Add(new UsageLedgerQuotaEntry
                            {
                                Id = limit.Id,
                                Label = string.IsNullOrWhiteSpace(limit.Label) ? limit.Id : limit.Label,
                                UsedPercent = Math.Clamp(pct, 0, 100),
                                ResetsAt = limit.ResetsAt
                            });
                        }
                    }
                    if (quotas.Count > 0)
                        _lastQuotaRecordedByProvider[normalizedProvider] = now;
                    else
                        quotas = null;
                }
            }

            if (!hasTokenDelta && quotas is null)
                return;

            var costEstimated = false;
            if (dCost <= 0m && hasTokenDelta)
            {
                dCost = EstimateCostUsd(normalizedProvider, model, dInput, dOutput, dCached, dReasoning);
                costEstimated = dCost > 0m;
            }

            toAppend = new UsageLedgerRecord
            {
                Ts = now,
                SessionId = sessionId.Trim(),
                Provider = normalizedProvider,
                ThreadId = string.IsNullOrWhiteSpace(nativeThreadId) ? null : nativeThreadId.Trim(),
                Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
                Topic = string.IsNullOrWhiteSpace(topic) ? null : topic.Trim(),
                Cwd = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory.Trim(),
                InputTokens = dInput,
                OutputTokens = dOutput,
                CachedReadTokens = dCached,
                ReasoningTokens = dReasoning,
                CostUsd = Math.Round(dCost, 6),
                CostEstimated = costEstimated,
                CounterScope = counterScope,
                Totals = hasCounters
                    ? new UsageCounterTotals
                    {
                        InputTokens = wm.InputTokens,
                        OutputTokens = wm.OutputTokens,
                        CachedReadTokens = wm.CachedReadTokens,
                        ReasoningTokens = wm.ReasoningTokens,
                        CostUsd = wm.CostUsd
                    }
                    : null,
                Quotas = quotas
            };

            _records.Add(toAppend);
            if (_records.Count > MaxInMemoryRecords)
            {
                _records.RemoveRange(0, _records.Count - MaxInMemoryRecords);
            }
        }

        AppendRecordToDisk(toAppend);
    }

    public UsageHistoryResponse GetHistory(int days = 30)
    {
        days = Math.Clamp(days, 1, RetentionDays);
        var now = DateTimeOffset.UtcNow;
        var todayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var last7Start = todayStart.AddDays(-6);
        var periodStart = todayStart.AddDays(-(days - 1));

        var response = new UsageHistoryResponse
        {
            Days = days,
            GeneratedAtUtc = now
        };

        var todaySessions = new HashSet<string>(StringComparer.Ordinal);
        var last7Sessions = new HashSet<string>(StringComparer.Ordinal);
        var periodSessions = new HashSet<string>(StringComparer.Ordinal);

        var dailyMap = new Dictionary<string, (UsageHistoryDailyBucketDto Bucket, HashSet<string> Sessions)>(StringComparer.Ordinal);
        for (var i = 0; i < days; i++)
        {
            var dateKey = periodStart.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            dailyMap[dateKey] = (new UsageHistoryDailyBucketDto { Date = dateKey }, new HashSet<string>(StringComparer.Ordinal));
        }

        var byProvider = new Dictionary<string, (UsageHistoryBreakdownDto Item, HashSet<string> Sessions)>(StringComparer.OrdinalIgnoreCase);
        var byModel = new Dictionary<string, (UsageHistoryBreakdownDto Item, HashSet<string> Sessions)>(StringComparer.OrdinalIgnoreCase);
        var bySession = new Dictionary<string, UsageHistorySessionDto>(StringComparer.Ordinal);
        var latestQuotas = new Dictionary<string, UsageHistoryQuotaSnapshotDto>(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            foreach (var r in _records)
            {
                if (r.Ts < periodStart) continue;

                var sessionKey = !string.IsNullOrEmpty(r.ThreadId) ? $"{r.Provider}:{r.ThreadId}" : $"{r.Provider}:{r.SessionId}";
                var hasTokens = r.InputTokens > 0 || r.OutputTokens > 0 || r.CachedReadTokens > 0 || r.ReasoningTokens > 0 || r.CostUsd > 0m;

                if (r.Quotas is { Count: > 0 })
                {
                    foreach (var q in r.Quotas)
                    {
                        var qKey = $"{r.Provider}:{q.Id}";
                        if (!latestQuotas.TryGetValue(qKey, out var existing) || r.Ts > existing.RecordedAtUtc)
                        {
                            latestQuotas[qKey] = new UsageHistoryQuotaSnapshotDto
                            {
                                RecordedAtUtc = r.Ts,
                                Provider = r.Provider,
                                LimitId = q.Id,
                                Label = q.Label,
                                UsedPercent = q.UsedPercent,
                                ResetsAt = q.ResetsAt
                            };
                        }
                    }
                }

                if (!hasTokens) continue;

                Accumulate(response.Period, periodSessions, sessionKey, r);
                if (r.Ts >= last7Start) Accumulate(response.Last7Days, last7Sessions, sessionKey, r);
                if (r.Ts >= todayStart) Accumulate(response.Today, todaySessions, sessionKey, r);

                var dayKey = r.Ts.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (dailyMap.TryGetValue(dayKey, out var dayEntry))
                {
                    dayEntry.Bucket.InputTokens += r.InputTokens;
                    dayEntry.Bucket.OutputTokens += r.OutputTokens;
                    dayEntry.Bucket.CachedReadTokens += r.CachedReadTokens;
                    dayEntry.Bucket.ReasoningTokens += r.ReasoningTokens;
                    dayEntry.Bucket.CostUsd += r.CostUsd;
                    dayEntry.Sessions.Add(sessionKey);
                }

                if (!byProvider.TryGetValue(r.Provider, out var provEntry))
                {
                    provEntry = (new UsageHistoryBreakdownDto
                    {
                        Key = r.Provider,
                        Label = FormatProviderLabel(r.Provider),
                        Provider = r.Provider
                    }, new HashSet<string>(StringComparer.Ordinal));
                    byProvider[r.Provider] = provEntry;
                }
                AccumulateBreakdown(provEntry.Item, provEntry.Sessions, sessionKey, r);

                var modelName = string.IsNullOrWhiteSpace(r.Model) ? "(unknown)" : r.Model;
                var modelKey = $"{r.Provider}:{modelName}";
                if (!byModel.TryGetValue(modelKey, out var modelEntry))
                {
                    modelEntry = (new UsageHistoryBreakdownDto
                    {
                        Key = modelKey,
                        Label = modelName,
                        Provider = r.Provider
                    }, new HashSet<string>(StringComparer.Ordinal));
                    byModel[modelKey] = modelEntry;
                }
                AccumulateBreakdown(modelEntry.Item, modelEntry.Sessions, sessionKey, r);

                if (!bySession.TryGetValue(sessionKey, out var sessEntry))
                {
                    sessEntry = new UsageHistorySessionDto
                    {
                        SessionId = r.SessionId,
                        Provider = r.Provider,
                        Model = r.Model,
                        Topic = r.Topic,
                        WorkingDirectory = r.Cwd,
                        LastActiveUtc = r.Ts
                    };
                    bySession[sessionKey] = sessEntry;
                }
                sessEntry.TotalTokens += r.InputTokens + r.OutputTokens + r.CachedReadTokens + r.ReasoningTokens;
                sessEntry.CostUsd += r.CostUsd;
                if (r.CostEstimated) sessEntry.CostEstimated = true;
                if (r.Ts > sessEntry.LastActiveUtc)
                {
                    sessEntry.LastActiveUtc = r.Ts;
                    if (!string.IsNullOrWhiteSpace(r.Topic)) sessEntry.Topic = r.Topic;
                    if (!string.IsNullOrWhiteSpace(r.Model)) sessEntry.Model = r.Model;
                }
            }
        }

        response.Today.SessionCount = todaySessions.Count;
        response.Last7Days.SessionCount = last7Sessions.Count;
        response.Period.SessionCount = periodSessions.Count;

        foreach (var entry in dailyMap.Values)
        {
            entry.Bucket.SessionCount = entry.Sessions.Count;
            entry.Bucket.CostUsd = Math.Round(entry.Bucket.CostUsd, 4);
            response.Daily.Add(entry.Bucket);
        }

        response.ByProvider = byProvider.Values
            .Select(v => { v.Item.SessionCount = v.Sessions.Count; v.Item.CostUsd = Math.Round(v.Item.CostUsd, 4); return v.Item; })
            .OrderByDescending(static x => x.CostUsd)
            .ThenByDescending(static x => x.TotalTokens)
            .ToList();

        response.ByModel = byModel.Values
            .Select(v => { v.Item.SessionCount = v.Sessions.Count; v.Item.CostUsd = Math.Round(v.Item.CostUsd, 4); return v.Item; })
            .OrderByDescending(static x => x.CostUsd)
            .ThenByDescending(static x => x.TotalTokens)
            .Take(15)
            .ToList();

        response.TopSessions = bySession.Values
            .Select(s => { s.CostUsd = Math.Round(s.CostUsd, 4); return s; })
            .OrderByDescending(static s => s.LastActiveUtc)
            .Take(20)
            .ToList();

        response.RecentQuotas = latestQuotas.Values
            .OrderBy(static q => q.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static q => q.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        response.Today.CostUsd = Math.Round(response.Today.CostUsd, 4);
        response.Last7Days.CostUsd = Math.Round(response.Last7Days.CostUsd, 4);
        response.Period.CostUsd = Math.Round(response.Period.CostUsd, 4);

        return response;
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            _records.Clear();
            _lastQuotaRecordedByProvider.Clear();
        }
        try
        {
            if (File.Exists(_filePath)) File.Delete(_filePath);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"[UsageHistoryService] Failed to delete ledger: {ex.Message}");
        }
    }

    private static void Accumulate(UsageHistoryTotalsDto target, HashSet<string> sessions, string sessionKey, UsageLedgerRecord r)
    {
        target.InputTokens += r.InputTokens;
        target.OutputTokens += r.OutputTokens;
        target.CachedReadTokens += r.CachedReadTokens;
        target.ReasoningTokens += r.ReasoningTokens;
        target.CostUsd += r.CostUsd;
        if (r.CostEstimated) target.HasEstimatedCost = true;
        target.RecordCount++;
        sessions.Add(sessionKey);
    }

    private static void AccumulateBreakdown(UsageHistoryBreakdownDto target, HashSet<string> sessions, string sessionKey, UsageLedgerRecord r)
    {
        target.InputTokens += r.InputTokens;
        target.OutputTokens += r.OutputTokens;
        target.CachedReadTokens += r.CachedReadTokens;
        target.ReasoningTokens += r.ReasoningTokens;
        target.CostUsd += r.CostUsd;
        if (r.CostEstimated) target.HasEstimatedCost = true;
        sessions.Add(sessionKey);
    }

    private static string FormatProviderLabel(string provider) => provider.ToLowerInvariant() switch
    {
        "codex" => "Codex",
        "claude" => "Claude Code",
        "antigravity" => "Antigravity",
        "grok" => "Grok Build",
        "opencode" => "OpenCode",
        "gemini" => "Gemini CLI",
        "copilot" => "GitHub Copilot",
        _ => provider
    };

    /// <summary>Conservative per-1M-token USD estimate when a provider reports tokens without native cost.</summary>
    internal static decimal EstimateCostUsd(
        string provider, string? model, long input, long output, long cachedRead, long reasoning)
    {
        var m = (model ?? string.Empty).ToLowerInvariant();
        // (inputPer1M, outputPer1M, cachedReadPer1M)
        var (inRate, outRate, cacheRate) = m switch
        {
            var s when s.Contains("opus", StringComparison.OrdinalIgnoreCase) => (15.0m, 75.0m, 1.5m),
            var s when s.Contains("sonnet", StringComparison.OrdinalIgnoreCase) => (3.0m, 15.0m, 0.3m),
            var s when s.Contains("haiku", StringComparison.OrdinalIgnoreCase) => (0.8m, 4.0m, 0.08m),
            var s when s.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
                s.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                s.Contains("fast", StringComparison.OrdinalIgnoreCase) => (0.3m, 1.2m, 0.03m),
            var s when s.Contains("gemini", StringComparison.OrdinalIgnoreCase) => (1.25m, 10.0m, 0.31m),
            var s when s.Contains("grok", StringComparison.OrdinalIgnoreCase) => (3.0m, 15.0m, 0.75m),
            _ when provider == "codex" => (2.5m, 10.0m, 0.625m),
            _ when provider == "claude" => (3.0m, 15.0m, 0.3m),
            _ when provider == "antigravity" => (1.25m, 10.0m, 0.31m),
            _ => (2.0m, 8.0m, 0.5m)
        };

        return (input * inRate + (output + reasoning) * outRate + cachedRead * cacheRate) / 1_000_000m;
    }

    private static string GetWatermarkKey(string provider, string? threadId, string sessionId, string? counterScope)
    {
        var key = string.IsNullOrWhiteSpace(threadId)
            ? $"{provider}:session:{sessionId.Trim()}"
            : $"{provider}:{threadId.Trim()}";
        return counterScope is null ? key : $"{key}@{counterScope}";
    }

    private UsageCounterTotals GetWatermark(string key, string? counterScope, long input, long output)
    {
        var scopedKey = counterScope is null ? key : $"{key}@{counterScope}";
        if (_watermarks.TryGetValue(scopedKey, out var watermark)) return watermark;
        // Records written before counter scopes existed still cover a process that has kept running.
        if (counterScope is null || !_watermarks.Remove(key, out watermark) ||
            input < watermark.InputTokens || output < watermark.OutputTokens)
            watermark = new UsageCounterTotals();
        _watermarks[scopedKey] = watermark;
        return watermark;
    }

    private void RestoreWatermark(UsageLedgerRecord record)
    {
        var key = GetWatermarkKey(record.Provider, record.ThreadId, record.SessionId, record.CounterScope);
        if (!_watermarks.TryGetValue(key, out var watermark))
            _watermarks[key] = watermark = new UsageCounterTotals();
        if (record.Totals is { } totals)
        {
            watermark.RaiseTo(totals);
            return;
        }

        RemoveRepeatedTotal(record, watermark);
        watermark.InputTokens += record.InputTokens;
        watermark.OutputTokens += record.OutputTokens;
        watermark.CachedReadTokens += record.CachedReadTokens;
        watermark.ReasoningTokens += record.ReasoningTokens;
        if (!record.CostEstimated) watermark.CostUsd += record.CostUsd;
    }

    // Before records carried totals, each server restart booked the whole conversation again.
    // Codex reports per model call, so an input beyond any context window is such a repeat
    // plus the usage since the previous record.
    private static void RemoveRepeatedTotal(UsageLedgerRecord record, UsageCounterTotals previous)
    {
        const long maxCodexCallInput = 2_000_000;
        if (previous.InputTokens <= 0) return;
        var input = record.InputTokens - previous.InputTokens;
        var output = record.OutputTokens - previous.OutputTokens;
        var cached = record.CachedReadTokens - previous.CachedReadTokens;
        var reasoning = record.ReasoningTokens - previous.ReasoningTokens;
        var isExactRepeat = input == 0 && output == 0 && cached == 0 && reasoning == 0;
        var isCodexRepeat = record.Provider == "codex" && record.InputTokens > maxCodexCallInput &&
            input >= 0 && output >= 0 && cached >= 0 && reasoning >= 0;
        if (!isExactRepeat && !isCodexRepeat) return;

        record.CostUsd = Math.Round(record.CostUsd * input / record.InputTokens, 6);
        record.InputTokens = input;
        record.OutputTokens = output;
        record.CachedReadTokens = cached;
        record.ReasoningTokens = reasoning;
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_filePath)) return;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        var pruned = false;
        try
        {
            var lines = File.ReadAllLines(_filePath);
            lock (_lock)
            {
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var record = JsonSerializer.Deserialize(line, UsageHistoryJsonContext.Default.UsageLedgerRecord);
                        if (record is null) continue;
                        RestoreWatermark(record);
                        if (record.Ts < cutoff)
                        {
                            pruned = true;
                            continue;
                        }
                        _records.Add(record);
                    }
                    catch
                    {
                        pruned = true;
                    }
                }
                if (_records.Count > MaxInMemoryRecords)
                {
                    _records.RemoveRange(0, _records.Count - MaxInMemoryRecords);
                    pruned = true;
                }
            }

            if (pruned)
            {
                RewritePrunedFile();
            }
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"[UsageHistoryService] Failed to load usage ledger: {ex.Message}");
        }
    }

    private void AppendRecordToDisk(UsageLedgerRecord record)
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(record, UsageHistoryJsonContext.Default.UsageLedgerRecord);
            lock (_lock)
            {
                File.AppendAllText(_filePath, json + "\n");
            }
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"[UsageHistoryService] Failed to append usage record: {ex.Message}");
        }
    }

    private void RewritePrunedFile()
    {
        try
        {
            List<string> lines;
            lock (_lock)
            {
                lines = _records
                    .Select(static r => JsonSerializer.Serialize(r, UsageHistoryJsonContext.Default.UsageLedgerRecord))
                    .ToList();
            }
            var tmp = _filePath + ".tmp";
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"[UsageHistoryService] Failed to prune usage ledger: {ex.Message}");
        }
    }
}
