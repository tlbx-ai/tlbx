namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class BackgroundSessionReportRequest
{
    /// <summary>Reported status: done, needs_input, or failed.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Concise outcome, blocker, or progress summary for the parent agent.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Optional concrete question when status is needs_input.</summary>
    public string? Question { get; set; }

    /// <summary>
    /// When true and status is done, closes this background session cleanly after recording the report.
    /// Defaults to false so callers opt in explicitly.
    /// </summary>
    public bool AutoClose { get; set; }
}

public sealed class BackgroundSessionReportResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string? ParentSessionId { get; set; }
    public string State { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string? Question { get; set; }
    public bool Closed { get; set; }
}

public sealed class BackgroundSessionListResponse
{
    public List<SessionInfoDto> Sessions { get; set; } = [];
}
