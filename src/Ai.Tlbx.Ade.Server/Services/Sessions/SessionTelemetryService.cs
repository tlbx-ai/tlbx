using System.Collections.Concurrent;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed class SessionTelemetryService
{
    private readonly TimeProvider _timeProvider;

    public SessionTelemetryService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private const int MaxBucketCount = 900;
    private const int MaxBellEventCount = 200;

    private sealed class OutputBucket
    {
        public long UnixSecond { get; init; }
        public int Bytes { get; set; }
        public int HeatUnits { get; set; }
    }

    private sealed class BellRecord
    {
        public DateTimeOffset Timestamp { get; init; }
        public int Count { get; init; }
    }

    private sealed class SessionTelemetryState
    {
        public Lock SyncRoot { get; } = new();
        public List<OutputBucket> Buckets { get; } = [];
        public List<BellRecord> BellRecords { get; } = [];
        public long TotalOutputBytes { get; set; }
        public long TotalInputBytes { get; set; }
        public int TotalBellCount { get; set; }
        public DateTimeOffset? LastInputAt { get; set; }
        public DateTimeOffset? LastOutputAt { get; set; }
        public DateTimeOffset? LastTextOutputAt { get; set; }
        public DateTimeOffset? LastTextNotificationAt { get; set; }
        public DateTimeOffset? LastBellAt { get; set; }
        public TerminalTextActivityParser TextActivityParser { get; } = new();
        public TerminalNotificationStreamParser NotificationParser { get; } = new();
        public Osc7501StatusParser Osc7501Parser { get; } = new();
        public Osc7501ProgramStatus? ProgramStatus { get; set; }
    }

    private readonly ConcurrentDictionary<string, SessionTelemetryState> _sessions = new(StringComparer.Ordinal);

    public event Action<TerminalNotificationMessage>? TerminalNotificationReceived;
    public event Action<string>? TextActivity;

    public void RecordOutput(string sessionId, ReadOnlySpan<byte> data, int cols = 0, int rows = 0)
    {
        var state = _sessions.GetOrAdd(sessionId, _ => new SessionTelemetryState());
        var now = _timeProvider.GetUtcNow();
        var unixSecond = now.ToUnixTimeSeconds();
        IReadOnlyList<TerminalNotificationMessage> notifications;
        var notifyTextActivity = false;

        lock (state.SyncRoot)
        {
            var heatUnits = state.TextActivityParser.CountTextUnits(data, cols, rows);
            if (heatUnits > 0)
            {
                state.LastTextOutputAt = now;
                if (state.LastTextNotificationAt is not { } previous || now - previous >= TimeSpan.FromMilliseconds(250))
                {
                    state.LastTextNotificationAt = now;
                    notifyTextActivity = true;
                }
            }
            notifications = state.NotificationParser.Parse(sessionId, data);
            if (state.Osc7501Parser.Parse(data, now, out var programStatus, out var cleared))
            {
                state.ProgramStatus = cleared ? null : programStatus;
                notifyTextActivity = true;
            }
            var bellCount = notifications.Count(notification => notification.Protocol == "bel");
            state.TotalOutputBytes += data.Length;
            state.LastOutputAt = now;
            AddBytes(state, unixSecond, data.Length, heatUnits);

            if (bellCount > 0)
            {
                state.TotalBellCount += bellCount;
                state.LastBellAt = now;
                state.BellRecords.Add(new BellRecord
                {
                    Timestamp = now,
                    Count = bellCount
                });
                TrimBells(state);
            }
        }

        if (notifyTextActivity) TextActivity?.Invoke(sessionId);

        foreach (var notification in notifications)
        {
            TerminalNotificationReceived?.Invoke(notification);
        }
    }

    public void RecordInput(string sessionId, int byteCount)
    {
        var state = _sessions.GetOrAdd(sessionId, _ => new SessionTelemetryState());
        var now = _timeProvider.GetUtcNow();

        lock (state.SyncRoot)
        {
            state.TotalInputBytes += byteCount;
            state.LastInputAt = now;
        }
    }

    public bool TryPublishAdHocNotification(
        string sessionId,
        string? title,
        string body,
        NotificationPrioritySetting? priority = null)
    {
        var notification = TerminalNotificationStreamParser.CreateAdHocNotification(
            sessionId,
            title,
            body,
            priority);
        if (notification is null)
        {
            return false;
        }

        TerminalNotificationReceived?.Invoke(notification);
        return true;
    }

    public void ClearSession(string sessionId)
    {
        _sessions.TryRemove(sessionId, out _);
    }

    public SessionActivityResponse GetActivity(string sessionId, int seconds, int bellLimit)
    {
        seconds = Math.Clamp(seconds, 10, MaxBucketCount);
        bellLimit = Math.Clamp(bellLimit, 1, MaxBellEventCount);
        var now = _timeProvider.GetUtcNow();
        var nowSecond = now.ToUnixTimeSeconds();
        var startSecond = nowSecond - seconds + 1;

        var response = new SessionActivityResponse
        {
            SessionId = sessionId,
            WindowSeconds = seconds,
            BellLimit = bellLimit
        };

        if (!_sessions.TryGetValue(sessionId, out var state))
        {
            AppendEmptyHeatmap(response, startSecond, nowSecond);
            return response;
        }

        lock (state.SyncRoot)
        {
            TrimBuckets(state, nowSecond);
            TrimBells(state);

            response.TotalOutputBytes = state.TotalOutputBytes;
            response.TotalBellCount = state.TotalBellCount;
            response.LastOutputAt = state.LastOutputAt;
            response.LastBellAt = state.LastBellAt;

            var bytesBySecond = new Dictionary<long, int>(seconds);
            var heatUnitsBySecond = new Dictionary<long, int>(seconds);
            foreach (var bucket in state.Buckets)
            {
                if (bucket.UnixSecond >= startSecond)
                {
                    bytesBySecond[bucket.UnixSecond] = bucket.Bytes;
                    heatUnitsBySecond[bucket.UnixSecond] = bucket.HeatUnits;
                }
            }

            for (var second = startSecond; second <= nowSecond; second++)
            {
                var bytes = bytesBySecond.TryGetValue(second, out var value) ? value : 0;
                var heatUnits = heatUnitsBySecond.TryGetValue(second, out var heatValue) ? heatValue : 0;
                var heat = CalculateHeat(heatUnits);

                response.Heatmap.Add(new SessionActivityHeatSample
                {
                    Timestamp = DateTimeOffset.FromUnixTimeSeconds(second),
                    Bytes = bytes,
                    Heat = heat
                });
            }

            response.CurrentBytesPerSecond = response.Heatmap.Count > 0
                ? response.Heatmap[^1].Bytes
                : 0;
            response.CurrentHeat = TerminalHeat.FromTextOutput(state.LastTextOutputAt, _timeProvider.GetUtcNow());

            foreach (var bell in state.BellRecords.TakeLast(bellLimit))
            {
                response.BellHistory.Add(new SessionBellEvent
                {
                    Timestamp = bell.Timestamp,
                    Count = bell.Count
                });
            }
        }

        return response;
    }

    public SessionTelemetrySnapshot GetSnapshot(string sessionId, int seconds = 120)
    {
        seconds = Math.Clamp(seconds, 10, MaxBucketCount);
        var now = _timeProvider.GetUtcNow();
        var nowSecond = now.ToUnixTimeSeconds();
        var startSecond = nowSecond - seconds + 1;

        if (!_sessions.TryGetValue(sessionId, out var state))
        {
            return new SessionTelemetrySnapshot();
        }

        lock (state.SyncRoot)
        {
            TrimBuckets(state, nowSecond);
            TrimBells(state);

            var currentBytes = 0;
            foreach (var bucket in state.Buckets)
            {
                if (bucket.UnixSecond < startSecond)
                {
                    continue;
                }

                if (bucket.UnixSecond == nowSecond)
                {
                    currentBytes = bucket.Bytes;
                }
            }

            return new SessionTelemetrySnapshot
            {
                TotalOutputBytes = state.TotalOutputBytes,
                TotalInputBytes = state.TotalInputBytes,
                TotalBellCount = state.TotalBellCount,
                LastInputAt = state.LastInputAt,
                LastOutputAt = state.LastOutputAt,
                LastTextOutputAt = state.LastTextOutputAt,
                LastBellAt = state.LastBellAt,
                CurrentBytesPerSecond = currentBytes,
                CurrentHeat = TerminalHeat.FromTextOutput(state.LastTextOutputAt, now),
                ProgramStatus = state.ProgramStatus
            };
        }
    }

    private static void AddBytes(SessionTelemetryState state, long unixSecond, int bytes, int heatUnits)
    {
        if (state.Buckets.Count > 0 && state.Buckets[^1].UnixSecond == unixSecond)
        {
            state.Buckets[^1].Bytes += bytes;
            state.Buckets[^1].HeatUnits += heatUnits;
            return;
        }

        state.Buckets.Add(new OutputBucket
        {
            UnixSecond = unixSecond,
            Bytes = bytes,
            HeatUnits = heatUnits
        });
        TrimBuckets(state, unixSecond);
    }

    private static void TrimBuckets(SessionTelemetryState state, long currentUnixSecond)
    {
        var minSecond = currentUnixSecond - MaxBucketCount + 1;
        while (state.Buckets.Count > 0 && state.Buckets[0].UnixSecond < minSecond)
        {
            state.Buckets.RemoveAt(0);
        }
    }

    private static void TrimBells(SessionTelemetryState state)
    {
        while (state.BellRecords.Count > MaxBellEventCount)
        {
            state.BellRecords.RemoveAt(0);
        }
    }

    private static double CalculateHeat(int heatUnits)
    {
        // Heat counts Unicode text (letters, numbers, marks and punctuation).
        // Whitespace, graphical symbols and terminal commands do not raise heat.
        return heatUnits > 0 ? 1 : 0;
    }

    private static void AppendEmptyHeatmap(SessionActivityResponse response, long startSecond, long nowSecond)
    {
        for (var second = startSecond; second <= nowSecond; second++)
        {
            response.Heatmap.Add(new SessionActivityHeatSample
            {
                Timestamp = DateTimeOffset.FromUnixTimeSeconds(second),
                Bytes = 0,
                Heat = 0
            });
        }
    }
}
