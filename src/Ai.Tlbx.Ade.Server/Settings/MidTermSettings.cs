using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Common.Shells;

namespace Ai.Tlbx.Ade.Server.Settings;

public sealed class MidTermSettings
{
    public const int DefaultScrollbackLines = 10000;
    public const int MaxScrollbackLines = 10000;
    public const int DefaultScrollbackBytes = 8 * 1024 * 1024;
    public const int MinScrollbackBytes = 64 * 1024;
    public const int MaxScrollbackBytes = 10 * 1024 * 1024;
    public const int MinBackgroundKenBurnsZoomPercent = 150;
    public const int DefaultBackgroundKenBurnsZoomPercent = 150;
    public const int MaxBackgroundKenBurnsZoomPercent = 300;
    public const int MinBackgroundKenBurnsSpeedPxPerSecond = 0;
    public const int DefaultBackgroundKenBurnsSpeedPxPerSecond = 12;
    public const int MaxBackgroundKenBurnsSpeedPxPerSecond = 120;

    // Session Defaults
    public ShellType DefaultShell { get; set; } = GetPlatformDefaultShell();
    public int DefaultCols { get; set; } = 120;
    public int DefaultRows { get; set; } = 30;
    public string DefaultWorkingDirectory { get; set; } = "";
    public string DefaultAgentStartDir { get; set; } = "";
    public string TerminalEnvironmentVariables { get; set; } = "";
    public bool CodexYoloDefault { get; set; } = false;
    public Dictionary<string, Dictionary<string, string?>> AppServerControlProviderPreferences { get; set; } = new(StringComparer.Ordinal);
    public string CodexDefaultAppServerControlModel { get; set; } = "";
    public string CodexEnvironmentVariables { get; set; } = "";
    public string AgentMessageFontFamily { get; set; } = "default";
    public string AgentCodeFontFamily { get; set; } = "terminal";
    public bool ShowAgentMessageTimestamps { get; set; } = false;
    public bool ShowAgentTechnicalDetails { get; set; } = false;
    public bool AcpPromptSuggestionsViaAir { get; set; }
    public bool EnableBench { get; set; }
    public int ToolCallOutputLines { get; set; } = 5;
    public int AgentImagePreviewWidth { get; set; } = 520;
    public int AgentChatFontScale { get; set; } = 100;
    public int? AgentChatPanelTransparency { get; set; } = 30;
    public int AgentChatColumnWidth { get; set; } = 54;
    public int AgentPromptBoxWidth { get; set; } = 54;

    private static ShellType GetPlatformDefaultShell()
    {
        if (OperatingSystem.IsWindows())
        {
            return ShellType.Pwsh;
        }
        if (OperatingSystem.IsMacOS())
        {
            return ShellType.Zsh;
        }
        return ShellType.Bash;
    }

    // Terminal Appearance
    public int FontSize { get; set; } = 14;
    public string FontFamily { get; set; } = "Cascadia Code";
    public bool TerminalLigaturesEnabled { get; set; } = true;
    public double LineHeight { get; set; } = 1;
    public double LetterSpacing { get; set; } = 0;
    public string FontWeight { get; set; } = "normal";
    public string FontWeightBold { get; set; } = "bold";
    public bool CustomGlyphs { get; set; } = true;
    public string BoxDrawingStyle { get; set; } = "classic";
    public double BoxDrawingScale { get; set; } = 1;
    public CursorStyleSetting CursorStyle { get; set; } = CursorStyleSetting.Block;
    public bool CursorBlink { get; set; } = true;
    public CursorInactiveStyleSetting CursorInactiveStyle { get; set; } = CursorInactiveStyleSetting.None;
    public ThemeSetting Theme { get; set; } = ThemeSetting.Dark;
    public string TerminalColorScheme { get; set; } = "auto";
    public List<TerminalColorSchemeDefinition> TerminalColorSchemes { get; set; } = [];
    public bool BackgroundImageEnabled { get; set; } = true;
    public string BackgroundImagePreset { get; set; } = "alpine-dusk";
    public bool HideBackgroundImageOnMobile { get; set; } = false;
    public string? BackgroundImageFileName { get; set; }
    public long BackgroundImageRevision { get; set; } = 0;
    public bool BackgroundKenBurnsEnabled { get; set; } = false;
    public int BackgroundKenBurnsZoomPercent { get; set; } = DefaultBackgroundKenBurnsZoomPercent;
    public int BackgroundKenBurnsSpeedPxPerSecond { get; set; } = DefaultBackgroundKenBurnsSpeedPxPerSecond;
    public int UiTransparency { get; set; } = 65;
    public int TerminalTransparency { get; set; } = 55;
    public int TerminalCellBackgroundTransparency { get; set; } = 25;
    public bool OnboardingCompleted { get; set; } = false;
    public TabTitleModeSetting TabTitleMode { get; set; } = TabTitleModeSetting.Hostname;
    public double MinimumContrastRatio { get; set; } = 1;
    public bool SmoothScrolling { get; set; } = false;
    public ScrollbarStyleSetting ScrollbarStyle { get; set; } = ScrollbarStyleSetting.Off;
    public bool UseWebGL { get; set; } = true;
    public int TerminalThemeLightnessBoost { get; set; } = 0;

    // Terminal Behavior
    public int ScrollbackLines { get; set; } = DefaultScrollbackLines;
    public int ScrollbackBytes { get; set; } = DefaultScrollbackBytes;
    public BellStyleSetting BellStyle { get; set; } = BellStyleSetting.Notification;
    public NotificationPrioritySetting NotificationPriority { get; set; } = NotificationPrioritySetting.Normal;
    public bool CopyOnSelect { get; set; } = false;
    public bool RightClickPaste { get; set; } = true;
    public bool StayActiveInBackground { get; set; }
    public ClipboardShortcutsSetting ClipboardShortcuts { get; set; } = ClipboardShortcutsSetting.Auto;
    public TerminalEnterModeSetting TerminalEnterMode { get; set; } = TerminalEnterModeSetting.ShiftEnterLineFeed;
    public bool ScrollbackProtection { get; set; } = false;
    public bool MobileKineticTerminalScroll { get; set; } = true;
    public bool MobileDenseTerminalMode { get; set; } = false;
    public bool MobilePictureInPicture { get; set; } = false;
    public string StickyMainBrowserId { get; set; } = "";
    public bool KeepSystemAwakeWithActiveSessions { get; set; } = false;
    public TerminalResumeModeSetting ResumeMode { get; set; } = TerminalResumeModeSetting.QuickResume;
    public bool TryResumeNonAiAgentProcesses { get; set; } = false;
    public bool PreserveTerminalCursorControl { get; set; } = true;

    // Input mode: "keyboard" (default) or "smartinput" (floating text box, no keyboard focus on terminal)
    public string InputMode { get; set; } = "keyboard";

    // File Radar - Detects file paths in terminal output and makes them clickable
    public bool FileRadar { get; set; } = true;

    // Controls whether the bookmarks UI is visible in the sidebar
    public bool ShowBookmarks { get; set; } = true;

    // Restores bookmark pinning for local ad-hoc sessions only
    public bool AllowAdHocSessionBookmarks { get; set; } = true;

    // Sidebar session filter - Shows the sidebar filter input for narrowing visible sessions
    public bool ShowSidebarSessionFilter { get; set; } = false;

    // Cloud devices - Shows subscription-authenticated vendor cloud CLI devices in the sidebar
    public bool ShowCloudDevices { get; set; } = true;

    // Linked worktree root - when empty, MidTerm falls back to an OS-specific managed default directory
    public string WorktreeRootDirectory { get; set; } = "";

    // Action Graphs - agent-curated canvas boards; sidebar entry off by default
    public bool ActionGraphsEnabled { get; set; } = false;

    // Default working directory for node actions that carry no cwd of their own
    public string ActionGraphsDefaultCwd { get; set; } = "";

    // Middle Manager Bar - Quick-action buttons below terminal area
    public bool ManagerBarEnabled { get; set; } = true;
    public bool CommandBayLigaturesEnabled { get; set; } = true;
    public List<ManagerBarButton> ManagerBarButtons { get; set; } =
    [
        new()
        {
            Id = "1",
            Label = "commit and push pls",
            Text = "commit and push pls",
            ActionType = "single",
            Prompts = ["commit and push pls"],
            Trigger = new ManagerBarTrigger { Kind = "fireAndForget" }
        }
    ];

    // Tmux Compatibility - Injects tmux shim into spawned terminals for AI tool integration
    public bool TmuxCompatibility { get; set; } = true;

    // Developer mode - enables dev features (voice sync, faster update checks, etc.)
    public bool DevMode { get; set; } = false;

    // Keeps MidTerm's UI/PTY/agent host scheduler priority above build/compiler work.
    public string RuntimePriorityClass { get; set; } = "aboveNormal";

    // Terminal input latency tracing - dev mode enables this automatically; in normal mode it is opt-in.
    public bool TerminalLatencyDiagnosticsEnabled { get; set; } = false;

    // Printable input coalescing window in milliseconds. 0 disables coalescing.
    public int TerminalInputCoalescingMs { get; set; } = 0;

    // Opt-in, visual-only preview for printable input in Codex terminal sessions.
    public bool CodexLocalEchoEnabled { get; set; } = false;

    // Show changelog automatically after a successful update
    public bool ShowChangelogAfterUpdate { get; set; } = true;

    // Show prominent update notification in sidebar (false = subtle footer hint only)
    public bool ShowUpdateNotification { get; set; } = true;

    // UI Language
    public LanguageSetting Language { get; set; } = LanguageSetting.Auto;

    // Security - User to spawn terminals as (when running as service)
    public string? RunAsUser { get; set; }
    public string? RunAsUserSid { get; set; }  // Windows: User SID for token lookup

    // Authentication
    public bool AuthenticationEnabled { get; set; } = true;

    [JsonIgnore]
    public string? PasswordHash { get; set; }

    [JsonIgnore]
    public string? SessionSecret { get; set; }

    // HTTPS (always enabled - no HTTP endpoint)
    public string? CertificatePath { get; set; }

    [JsonIgnore]
    public string? CertificatePassword { get; set; }  // Deprecated: for legacy PFX migration only

    public KeyProtectionMethod KeyProtection { get; set; } = KeyProtectionMethod.OsProtected;

    // Certificate thumbprint - saved after generation for verification
    // Used to detect if cert was silently regenerated during update failures
    public string? CertificateThumbprint { get; set; }

    // Service mode flag - persisted to ensure DPAPI scope is consistent between
    // installer (which runs elevated) and runtime (which runs as service user).
    // Without this, runtime detection of IsSystem can fail for non-LocalSystem services.
    public bool IsServiceInstall { get; set; } = false;

    // Computer Use MCP framework (global opt-in, default false; still requires per-session approval)
    public bool ComputerUseEnabled { get; set; } = false;
    public bool AllowElevatedExecution { get; set; } = false;

    // Update channel: "stable" (default) or "dev" (prereleases)
    public string UpdateChannel { get; set; } = "stable";

}
