namespace Ai.Tlbx.Ade.Server.Models.Update;

/// <summary>
/// Live in-memory progress snapshot for an in-flight update, polled by the UI via
/// <c>GET /api/update/progress</c> before server restart.
/// </summary>
public sealed class UpdateProgress
{
    public bool Active { get; set; }
    public string Phase { get; set; } = "idle";
    public int Percent { get; set; }
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public string? TargetVersion { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Error { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
