namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed record SessionAutomationConfig
{
    public string Prompt { get; init; } = "";
    public string Schedule { get; init; } = "interval";
    public int IntervalMinutes { get; init; } = 30;
    public string[] DailyTimes { get; init; } = [];
    public string Cron { get; init; } = "";
    public int JitterMinutes { get; init; }
    public string? QuietFrom { get; init; }
    public string? QuietUntil { get; init; }
    public int QueueLimit { get; init; } = 3;
    public int? RunLimit { get; init; }
}

// The session list (including Link peers) only needs counters, never prompt contents.
public sealed record SessionAutomationStatus
{
    public bool Paused { get; init; }
    public DateTimeOffset? NextRunAt { get; init; }
    public DateTimeOffset? LastRunAt { get; init; }
    public long Runs { get; init; }
    public int Queued { get; init; }
    public long Dropped { get; init; }
}

public sealed record SessionAutomationView(
    string TimeZone,
    DateTimeOffset HostTime,
    SessionAutomationConfig? Config,
    SessionAutomationStatus? Status);
