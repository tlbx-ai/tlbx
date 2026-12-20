using System.Globalization;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Cronos;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

internal sealed class SessionAutomationSchedule
{
    private readonly TimeZoneInfo _zone;
    private readonly CronExpression[] _times;
    private readonly TimeOnly _quietFrom;
    private readonly TimeOnly _quietUntil;
    private readonly CronExpression? _wake;

    public SessionAutomationConfig Config { get; }

    public SessionAutomationSchedule(SessionAutomationConfig config, TimeZoneInfo zone)
    {
        _zone = zone;
        if (config.QueueLimit is < 0 or > 100_000 || config.RunLimit is < 1 or > 100_000)
        {
            throw new ArgumentException("Queue size must be 0–100000 and run limit 1–100000 or unlimited.");
        }

        if (config.JitterMinutes is < 0 or > 1440)
        {
            throw new ArgumentException("Random offset must be between 0 and 1440 minutes.");
        }

        if (config.QuietFrom is not null || config.QuietUntil is not null)
        {
            _quietFrom = ParseTime(config.QuietFrom);
            _quietUntil = ParseTime(config.QuietUntil);
            if (_quietFrom == _quietUntil)
            {
                throw new ArgumentException("Choose different start and end times for the daily pause.");
            }

            _wake = Daily(_quietUntil);
        }

        var times = Array.Empty<string>();
        var cron = string.Empty;
        switch (config.Schedule)
        {
            case "interval":
                if (config.IntervalMinutes is < 1 or > 525600 || config.JitterMinutes >= config.IntervalMinutes)
                {
                    throw new ArgumentException("Use an interval of 1–525600 minutes and a smaller random offset.");
                }

                _times = [];
                break;
            case "daily":
                if (config.DailyTimes is not { Length: > 0 and <= 1440 })
                {
                    throw new ArgumentException("Choose at least one time of day.");
                }

                times = config.DailyTimes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                _times = times.Select(ParseTime)
                    .Where(time => _wake is null || !time.IsBetween(_quietFrom, _quietUntil))
                    .Select(Daily).ToArray();
                if (_times.Length == 0)
                {
                    throw new ArgumentException("Choose at least one time outside the daily pause.");
                }

                break;
            case "cron":
                cron = config.Cron?.Trim() ?? "";
                if (cron.Length > 256 || cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5 ||
                    !CronExpression.TryParse(cron, out var expression))
                {
                    throw new ArgumentException("Use a five-field cron expression, for example 0 9 * * MON-FRI.");
                }

                _times = [expression];
                break;
            default:
                throw new ArgumentException("Choose interval, daily or cron.");
        }

        Config = config with
        {
            Prompt = config.Prompt?.Trim() ?? "",
            IntervalMinutes = config.Schedule == "interval" ? config.IntervalMinutes : 0,
            DailyTimes = times,
            Cron = cron
        };
    }

    private static TimeOnly ParseTime(string? value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : throw new ArgumentException("Enter times as HH:mm.");

    private static CronExpression Daily(TimeOnly time) =>
        CronExpression.Parse(string.Create(CultureInfo.InvariantCulture, $"{time.Minute} {time.Hour} * * *"));

    public bool SameTiming(SessionAutomationConfig other) =>
        Config.Schedule == other.Schedule && Config.IntervalMinutes == other.IntervalMinutes &&
        Config.JitterMinutes == other.JitterMinutes && Config.Cron == other.Cron &&
        Config.QuietFrom == other.QuietFrom && Config.QuietUntil == other.QuietUntil &&
        Config.DailyTimes.SequenceEqual(other.DailyTimes, StringComparer.Ordinal);

    public bool IsQuiet(DateTimeOffset now) =>
        _wake is not null && TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime)
            .IsBetween(_quietFrom, _quietUntil);

    public readonly record struct Slot(DateTimeOffset Nominal, DateTimeOffset Due);

    public Slot? Next(DateTimeOffset now, DateTimeOffset? previousNominal = null, bool preview = false)
    {
        var offset = preview || Config.JitterMinutes == 0 ? 0 :
            Random.Shared.Next(-Config.JitterMinutes * 60, Config.JitterMinutes * 60 + 1);
        if (_times.Length == 0)
        {
            var next = now.AddMinutes(Config.IntervalMinutes).AddSeconds(offset);
            if (IsQuiet(next))
            {
                next = _wake!.GetNextOccurrence(next, _zone)!.Value;
            }

            var local = TimeZoneInfo.ConvertTime(next, _zone);
            return new Slot(local, local);
        }

        // An early, randomized start must not schedule its own wall-clock slot a second time.
        var after = previousNominal > now ? previousNominal.Value : now;
        for (var skipped = 0; skipped < 367; skipped++)
        {
            DateTimeOffset? candidate = null;
            foreach (var time in _times)
            {
                var occurrence = time.GetNextOccurrence(after, _zone);
                if (occurrence.HasValue && (!candidate.HasValue || occurrence < candidate)) candidate = occurrence;
            }

            if (candidate is not { } nominal) return null;
            if (IsQuiet(nominal))
            {
                // Jump over an entire quiet window, even for an every-minute cron schedule.
                if (_wake!.GetNextOccurrence(nominal, _zone) is not { } wake) return null;
                after = wake.AddTicks(-1);
                continue;
            }

            var shifted = nominal.AddSeconds(offset);
            var due = shifted > now && !IsQuiet(shifted) ? shifted : nominal;
            return new Slot(nominal, TimeZoneInfo.ConvertTime(due, _zone));
        }

        return null;
    }
}
