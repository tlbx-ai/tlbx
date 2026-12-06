namespace Ai.Tlbx.Ade.Server.Models.Sessions;

/// <summary>
/// Request payload for creating a new terminal session.
/// </summary>
public sealed class CreateSessionRequest
{
    public int Cols { get; set; } = 120;
    public int Rows { get; set; } = 30;
    public string? Shell { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? SpaceId { get; set; }
    public string? WorkspacePath { get; set; }
    public string? Surface { get; set; }
    /// <summary>Optional display name applied immediately upon session creation.</summary>
    public string? Name { get; set; }
    /// <summary>Optional sidebar task topic applied immediately upon session creation.</summary>
    public string? Topic { get; set; }
    /// <summary>
    /// Optional command written to the new PTY as part of session creation.
    /// This keeps bookmark launches atomic and independent of browser WebSocket timing.
    /// </summary>
    public string? LaunchCommand { get; set; }

    /// <summary>
    /// Optional client-generated identifier that makes a session launch safe to
    /// repeat after an HTTP timeout or reconnect. Reusing an identifier with a
    /// different payload is rejected.
    /// </summary>
    public string? LaunchRequestId { get; set; }

    /// <summary>Marks this session as a delegated background worker session.</summary>
    public bool? Background { get; set; }

    /// <summary>Optional parent session ID that spawned this background session.</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>Concise task description for a background session.</summary>
    public string? BackgroundTask { get; set; }
}
