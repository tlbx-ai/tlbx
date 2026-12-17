namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class WorkerBootstrapRequest
{
    public string? Name { get; set; }
    public string? Shell { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? ResumeThreadId { get; set; }
    public string? HandoffSourceSessionId { get; set; }
    public int Cols { get; set; } = 120;
    public int Rows { get; set; } = 30;
    public bool AgentControlled { get; set; } = true;
    public bool InjectGuidance { get; set; } = true;
    public string? Profile { get; set; }
    public bool AppServerControlOnly { get; set; }
    public string? LaunchCommand { get; set; }
    public string? WorkspacePath { get; set; }
    public string? Surface { get; set; }
    public int LaunchDelayMs { get; set; } = 1200;
    public List<string> SlashCommands { get; set; } = [];
    public int SlashCommandDelayMs { get; set; } = 350;

    /// <summary>Marks this session as a delegated background worker session.</summary>
    public bool? Background { get; set; }

    /// <summary>Optional parent session ID that spawned this background session.</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>Optional custom agent name (e.g. Antigravity 1.6+ '--agent &lt;name&gt;').</summary>
    public string? Agent { get; set; }

    /// <summary>Optional additional workspace directories passed via '--add-dir' (Antigravity 1.6+).</summary>
    public List<string>? AdditionalDirectories { get; set; }

    /// <summary>Concise task description for a background session.</summary>
    public string? BackgroundTask { get; set; }
}
