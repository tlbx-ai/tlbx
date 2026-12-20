using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed partial class ManagerBarQueueService
{
    // Unlike Command Bay entries these belong to a live controller. Only the update
    // handoff snapshots them; loading manager-bar-queue.json can never re-arm them.
    private readonly Dictionary<string, Automation> _automations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _automationDispatches = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restoredAutomationIds = new(StringComparer.Ordinal);
    private bool _automationUpdateInProgress;

    private sealed class Automation(SessionAutomationSchedule schedule)
    {
        public SessionAutomationSchedule Schedule { get; set; } = schedule;
        public SessionAutomationStatus Status { get; set; } = new();
        public DateTimeOffset? Nominal { get; set; }

        public void SetNext(SessionAutomationSchedule.Slot? next)
        {
            Nominal = next?.Nominal;
            Status = Status with { NextRunAt = next?.Due };
        }
    }

    internal SessionAutomationStatus? GetAutomationStatus(string sessionId)
    {
        lock (_lock) return _automations.GetValueOrDefault(sessionId)?.Status;
    }

    internal SessionAutomationView GetAutomation(string sessionId)
    {
        lock (_lock)
        {
            var entry = _automations.GetValueOrDefault(sessionId);
            return new(_timeProvider.LocalTimeZone.Id, _timeProvider.GetLocalNow(), entry?.Schedule.Config, entry?.Status);
        }
    }

    internal SessionAutomationView PreviewAutomation(SessionAutomationConfig config)
    {
        var schedule = new SessionAutomationSchedule(config, _timeProvider.LocalTimeZone);
        var now = _timeProvider.GetLocalNow();
        var next = RequireNext(schedule, now, preview: true);
        return new(_timeProvider.LocalTimeZone.Id, now, null, new() { NextRunAt = next.Due });
    }

    private static SessionAutomationSchedule.Slot RequireNext(
        SessionAutomationSchedule schedule, DateTimeOffset now, bool preview = false) =>
        schedule.Next(now, preview: preview) ??
        throw new ArgumentException("No scheduled time falls outside the daily pause.");

    internal void SaveAutomation(string sessionId, SessionAutomationConfig config)
    {
        var schedule = new SessionAutomationSchedule(config, _timeProvider.LocalTimeZone);
        if (schedule.Config.Prompt.Length is 0 or > 100_000)
        {
            throw new ArgumentException("The prompt must contain 1–100000 characters.");
        }

        var first = RequireNext(schedule, _timeProvider.GetUtcNow());
        lock (_lock)
        {
            EnsureAutomationWritable();
            var entry = _automations.GetValueOrDefault(sessionId) ?? new Automation(schedule);
            var status = entry.Status;
            if (config.RunLimit is { } limit && limit <= status.Runs)
            {
                throw new ArgumentException("The limit must be greater than the number of turns already started.");
            }

            var queued = Math.Min(status.Queued, config.QueueLimit);
            if (config.RunLimit is { } cap) queued = (int)Math.Min(queued, cap - status.Runs);
            entry.Status = status with { Queued = queued, Dropped = status.Dropped + status.Queued - queued };
            if (!status.Paused && (status.NextRunAt is null || !schedule.SameTiming(entry.Schedule.Config)))
            {
                entry.SetNext(first);
            }

            entry.Schedule = schedule;
            _automations[sessionId] = entry;
        }

        OnChanged?.Invoke();
    }

    internal bool PauseAutomation(string sessionId, bool paused)
    {
        lock (_lock)
        {
            EnsureAutomationWritable();
            if (!_automations.TryGetValue(sessionId, out var entry)) return false;
            if (entry.Status.Paused == paused) return true;
            entry.SetNext(paused ? null : RequireNext(entry.Schedule, _timeProvider.GetUtcNow()));
            entry.Status = entry.Status with { Paused = paused };
        }

        OnChanged?.Invoke();
        return true;
    }

    internal void RemoveAutomation(string sessionId)
    {
        lock (_lock)
        {
            EnsureAutomationWritable();
            if (!_automations.Remove(sessionId)) return;
        }

        OnChanged?.Invoke();
    }

    private void EnsureAutomationWritable()
    {
        if (_automationUpdateInProgress) throw new InvalidOperationException("tlbx is restarting for an update.");
    }

    private bool PruneAutomationsLocked(IReadOnlySet<string> valid)
    {
        if (_automations.Count == 0) return false;
        var removed = false;
        foreach (var id in _automations.Keys)
        {
            if (!valid.Contains(id)) removed |= _automations.Remove(id);
        }

        return removed;
    }

    private bool ProcessAutomationsLocked(HashSet<string> valid, DateTimeOffset now, CancellationToken ct)
    {
        if (_automationUpdateInProgress || _automations.Count == 0) return false;
        var changed = PruneAutomationsLocked(valid);
        foreach (var (id, entry) in _automations)
        {
            var status = entry.Status;
            var due = status.NextRunAt <= now;
            if (status.Paused || (!due && status.Queued == 0) || _restoredAutomationIds.Contains(id)) continue;
            var schedule = entry.Schedule;
            var quiet = schedule.IsQuiet(now);
            if (due)
            {
                var next = schedule.Next(now, entry.Nominal);
                entry.SetNext(next);
                changed = true;
            }

            if (quiet) continue;

            // Reserve at most one start per session. A pending manual submission
            // has priority. The host checks for a busy turn again under its gate.
            var busy = _automationDispatches.ContainsKey(id) || _activeImmediateDispatchSessions.Contains(id) ||
                _activeQueuedDispatchSessions.Contains(id) || !_runtime.IsAutomationIdle(id);
            if (busy)
            {
                if (due) EnqueueTrigger(entry);
                continue;
            }

            var fromQueue = status.Queued > 0;
            if (fromQueue)
            {
                entry.Status = entry.Status with { Queued = status.Queued - 1 };
                if (due) EnqueueTrigger(entry);
                changed = true;
            }

            _activeQueuedDispatchSessions.Add(id);
            _automationDispatches[id] = Task.Run(() => DispatchAutomationAsync(id, entry, schedule, ct), CancellationToken.None);
        }

        return changed;
    }

    private static void EnqueueTrigger(Automation entry)
    {
        var config = entry.Schedule.Config;
        var status = entry.Status;
        entry.Status = status.Queued >= config.QueueLimit || status.Runs + status.Queued >= config.RunLimit
            ? status with { Dropped = status.Dropped + 1 }
            : status with { Queued = status.Queued + 1 };
    }

    private async Task DispatchAutomationAsync(
        string id, Automation entry, SessionAutomationSchedule schedule, CancellationToken ct)
    {
        bool StillDue()
        {
            lock (_lock)
            {
                return _automations.GetValueOrDefault(id) == entry && entry.Schedule == schedule &&
                    !entry.Status.Paused && !_automationUpdateInProgress && !schedule.IsQuiet(_timeProvider.GetUtcNow());
            }
        }

        var started = false;
        var failed = false;
        try
        {
            started = await _runtime.TryStartAutomationTurnAsync(id, schedule.Config.Prompt, StillDue, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The queue is shutting down.
        }
        catch (Exception ex)
        {
            // A transport failure is not an invitation to replay an ambiguous submission.
            failed = true;
            Log.Warn(() => $"Scheduled turn could not start for session {id}: {ex.GetType().Name}");
        }
        finally
        {
            lock (_lock)
            {
                _activeQueuedDispatchSessions.Remove(id);
                _automationDispatches.Remove(id);
                if (_automations.GetValueOrDefault(id) == entry)
                {
                    var status = entry.Status;
                    if (started)
                    {
                        entry.Status = status with { Runs = status.Runs + 1, LastRunAt = _timeProvider.GetLocalNow() };
                        if (entry.Status.Runs >= entry.Schedule.Config.RunLimit) _automations.Remove(id);
                    }
                    else if (failed)
                    {
                        entry.Status = status with { Dropped = status.Dropped + 1 };
                    }
                    else
                    {
                        EnqueueTrigger(entry);
                    }
                }
            }

            OnChanged?.Invoke();
        }
    }

    private Task WaitForAutomationDispatchesAsync(CancellationToken ct)
    {
        lock (_lock) return Task.WhenAll(_automationDispatches.Values).WaitAsync(ct);
    }

    internal async Task CaptureAutomationsForUpdateAsync(List<SessionDecorationState> decorations, CancellationToken ct)
    {
        lock (_lock) _automationUpdateInProgress = true;
        await WaitForAutomationDispatchesAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var decoration in decorations)
            {
                if (decoration.AppServerControlOnly && _automations.TryGetValue(decoration.SessionId, out var entry))
                {
                    decoration.Automation = new(entry.Schedule.Config, entry.Status, entry.Nominal);
                }
            }
        }
    }

    internal bool CancelAutomationUpdate()
    {
        lock (_lock)
        {
            if (!_automationUpdateInProgress) return false;
            _automationUpdateInProgress = false;
            return true;
        }
    }

    internal bool IsRestoringAutomation(string sessionId)
    {
        lock (_lock) return _restoredAutomationIds.Contains(sessionId);
    }

    internal void CompleteControllerRecovery()
    {
        lock (_lock) _restoredAutomationIds.Clear();
    }

    internal void RestoreAutomation(string sessionId, SessionAutomationCheckpoint checkpoint)
    {
        try
        {
            var schedule = new SessionAutomationSchedule(checkpoint.Config, _timeProvider.LocalTimeZone);
            if (string.IsNullOrEmpty(schedule.Config.Prompt) || checkpoint.Status.Runs >= schedule.Config.RunLimit) return;
            var entry = new Automation(schedule) { Status = checkpoint.Status, Nominal = checkpoint.Nominal };
            // Do not catch up an arbitrary number of missed ticks during an update.
            if (!entry.Status.Paused && entry.Status.NextRunAt is null)
            {
                entry.SetNext(RequireNext(schedule, _timeProvider.GetUtcNow()));
            }

            lock (_lock)
            {
                _automations[sessionId] = entry;
                _restoredAutomationIds.Add(sessionId);
            }
        }
        catch (ArgumentException ex)
        {
            Log.Warn(() => $"Skipped invalid session automation after update for {sessionId}: {ex.Message}");
        }
    }
}
