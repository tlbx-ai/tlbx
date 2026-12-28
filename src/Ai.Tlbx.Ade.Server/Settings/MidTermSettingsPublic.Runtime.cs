using System.Globalization;
using Ai.Tlbx.Ade.Server.Services;

namespace Ai.Tlbx.Ade.Server.Settings;

public sealed partial class MidTermSettingsPublic
{
    private const string NormalFontWeight = "normal";
    private const string BoldFontWeight = "bold";
    private const string DefaultAgentMessageFontFamily = "default";
    private const string DefaultAgentCodeFontFamily = "terminal";
    private const int DefaultToolCallOutputLines = 5;
    private const int MinToolCallOutputLines = 0;
    private const int MaxToolCallOutputLines = 20;
    private static readonly string[] AllowedAgentMessageFontFamilies =
    [
        DefaultAgentMessageFontFamily,
        "sans",
        "serif",
        "Segoe UI",
        "Helvetica Neue",
        "Arial",
        "Verdana",
        "Tahoma",
        "Trebuchet MS",
        "Cascadia Code",
        "Cascadia Code SemiBold",
        "JetBrains Mono",
        "OpenMono",
        "Terminus"
    ];
    private static readonly string[] AllowedAgentCodeFontFamilies =
    [
        DefaultAgentCodeFontFamily,
        "Cascadia Code",
        "Cascadia Code SemiBold",
        "JetBrains Mono",
        "OpenMono",
        "Terminus"
    ];
    private static readonly HashSet<string> BuiltInTerminalColorSchemeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto",
        "dark",
        "dark2",
        "dim",
        "light",
        "campbell",
        "macTerminalDark",
        "macTerminalLight",
        "solarizedDark",
        "solarizedLight",
        "matrix"
    };
    private static readonly HashSet<string> BuiltInBackgroundImagePresets = new(StringComparer.OrdinalIgnoreCase)
    {
        "alpine-dusk",
        "studio-slate",
        "morning-mist"
    };

    public static MidTermSettingsPublic FromSettings(MidTermSettings settings)
    {
        var terminalColorSchemes = NormalizeTerminalColorSchemes(settings.TerminalColorSchemes);
        var terminalColorScheme = NormalizeTerminalColorSchemeName(settings.TerminalColorScheme);
        return new MidTermSettingsPublic
        {
            DefaultShell = settings.DefaultShell,
            DefaultCols = settings.DefaultCols,
            DefaultRows = settings.DefaultRows,
            DefaultWorkingDirectory = settings.DefaultWorkingDirectory,
            DefaultAgentStartDir = settings.DefaultAgentStartDir,
            TerminalEnvironmentVariables = settings.TerminalEnvironmentVariables,
            CodexYoloDefault = settings.CodexYoloDefault,
            CodexDefaultAppServerControlModel = settings.CodexDefaultAppServerControlModel,
            CodexEnvironmentVariables = settings.CodexEnvironmentVariables,
            AgentMessageFontFamily = NormalizeAgentMessageFontFamily(settings.AgentMessageFontFamily),
            AgentCodeFontFamily = NormalizeAgentCodeFontFamily(settings.AgentCodeFontFamily),
            ShowAgentMessageTimestamps = settings.ShowAgentMessageTimestamps,
            ShowAgentTechnicalDetails = settings.ShowAgentTechnicalDetails,
            AcpPromptSuggestionsViaAir = settings.AcpPromptSuggestionsViaAir,
            EnableBench = settings.EnableBench,
            ToolCallOutputLines = NormalizeToolCallOutputLines(settings.ToolCallOutputLines),
            AgentImagePreviewWidth = Math.Clamp(settings.AgentImagePreviewWidth, 120, 1000),
            AgentChatFontScale = Math.Clamp(settings.AgentChatFontScale, 80, 160),
            AgentChatPanelTransparency = ClampAgentChatPanelTransparency(settings.AgentChatPanelTransparency),
            AgentChatColumnWidth = Math.Clamp(settings.AgentChatColumnWidth, 24, 100),
            AgentPromptBoxWidth = Math.Clamp(settings.AgentPromptBoxWidth, 24, 100),
            FontSize = settings.FontSize,
            FontFamily = settings.FontFamily,
            TerminalLigaturesEnabled = settings.TerminalLigaturesEnabled,
            LineHeight = settings.LineHeight,
            LetterSpacing = NormalizeLetterSpacing(settings.LetterSpacing),
            FontWeight = NormalizeFontWeight(settings.FontWeight, NormalFontWeight),
            FontWeightBold = NormalizeFontWeight(settings.FontWeightBold, BoldFontWeight),
            CustomGlyphs = settings.CustomGlyphs,
            BoxDrawingStyle = NormalizeBoxDrawingStyle(settings.BoxDrawingStyle),
            BoxDrawingScale = NormalizeBoxDrawingScale(settings.BoxDrawingScale),
            CursorStyle = settings.CursorStyle,
            CursorBlink = settings.CursorBlink,
            CursorInactiveStyle = settings.CursorInactiveStyle,
            Theme = settings.Theme,
            TerminalColorScheme = IsKnownTerminalColorScheme(terminalColorScheme, terminalColorSchemes)
                ? terminalColorScheme
                : "auto",
            TerminalColorSchemes = terminalColorSchemes,
            BackgroundImageEnabled = settings.BackgroundImageEnabled,
            BackgroundImagePreset = NormalizeBackgroundImagePreset(settings.BackgroundImagePreset),
            HideBackgroundImageOnMobile = settings.HideBackgroundImageOnMobile,
            BackgroundImageFileName = settings.BackgroundImageFileName,
            BackgroundImageRevision = settings.BackgroundImageRevision,
            BackgroundKenBurnsEnabled = settings.BackgroundKenBurnsEnabled,
            BackgroundKenBurnsZoomPercent = settings.BackgroundKenBurnsZoomPercent,
            BackgroundKenBurnsSpeedPxPerSecond = settings.BackgroundKenBurnsSpeedPxPerSecond,
            UiTransparency = settings.UiTransparency,
            TerminalTransparency = settings.TerminalTransparency,
            TerminalCellBackgroundTransparency = settings.TerminalCellBackgroundTransparency,
            OnboardingCompleted = settings.OnboardingCompleted,
            TabTitleMode = settings.TabTitleMode,
            MinimumContrastRatio = settings.MinimumContrastRatio,
            SmoothScrolling = settings.SmoothScrolling,
            ScrollbarStyle = settings.ScrollbarStyle,
            UseWebGL = settings.UseWebGL,
            TerminalThemeLightnessBoost = settings.TerminalThemeLightnessBoost,
            ScrollbackLines = settings.ScrollbackLines,
            ScrollbackBytes = settings.ScrollbackBytes,
            BellStyle = settings.BellStyle,
            NotificationPriority = settings.NotificationPriority,
            CopyOnSelect = settings.CopyOnSelect,
            RightClickPaste = settings.RightClickPaste,
            StayActiveInBackground = settings.StayActiveInBackground,
            ClipboardShortcuts = settings.ClipboardShortcuts,
            TerminalEnterMode = settings.TerminalEnterMode,
            ScrollbackProtection = settings.ScrollbackProtection,
            MobileKineticTerminalScroll = settings.MobileKineticTerminalScroll,
            MobileDenseTerminalMode = settings.MobileDenseTerminalMode,
            MobilePictureInPicture = settings.MobilePictureInPicture,
            KeepSystemAwakeWithActiveSessions = settings.KeepSystemAwakeWithActiveSessions,
            RuntimePriorityClass = settings.RuntimePriorityClass,
            ResumeMode = settings.ResumeMode,
            TryResumeNonAiAgentProcesses = settings.TryResumeNonAiAgentProcesses,
            PreserveTerminalCursorControl = settings.PreserveTerminalCursorControl,
            InputMode = settings.InputMode,
            FileRadar = settings.FileRadar,
            ShowBookmarks = settings.ShowBookmarks,
            AllowAdHocSessionBookmarks = settings.AllowAdHocSessionBookmarks,
            ShowSidebarSessionFilter = settings.ShowSidebarSessionFilter,
            ShowCloudDevices = settings.ShowCloudDevices,
            WorktreeRootDirectory = SettingsService.ResolveEffectiveWorktreeRootDirectory(settings, ensureExists: true),
            TmuxCompatibility = settings.TmuxCompatibility,
            ManagerBarEnabled = settings.ManagerBarEnabled,
            ActionGraphsEnabled = settings.ActionGraphsEnabled,
            ActionGraphsDefaultCwd = settings.ActionGraphsDefaultCwd,
            CommandBayLigaturesEnabled = settings.CommandBayLigaturesEnabled,
            ManagerBarButtons = ManagerBarButton.NormalizeList(settings.ManagerBarButtons),
            DevMode = settings.DevMode,
            TerminalLatencyDiagnosticsEnabled = settings.TerminalLatencyDiagnosticsEnabled,
            TerminalInputCoalescingMs = settings.TerminalInputCoalescingMs,
            CodexLocalEchoEnabled = settings.CodexLocalEchoEnabled,
            ShowChangelogAfterUpdate = settings.ShowChangelogAfterUpdate,
            ShowUpdateNotification = settings.ShowUpdateNotification,
            ComputerUseEnabled = settings.ComputerUseEnabled,
            AllowElevatedExecution = settings.AllowElevatedExecution,
            UpdateChannel = settings.UpdateChannel,
            Language = settings.Language,
            RunAsUser = settings.RunAsUser,
            RunAsUserSid = settings.RunAsUserSid,
            AuthenticationEnabled = true,
            CertificatePath = settings.CertificatePath
        };
    }

    public void ApplyTo(MidTermSettings settings)
    {
        if (DefaultShell.HasValue) settings.DefaultShell = DefaultShell.Value;
        settings.DefaultCols = DefaultCols;
        settings.DefaultRows = DefaultRows;
        settings.DefaultWorkingDirectory = DefaultWorkingDirectory;
        settings.DefaultAgentStartDir = DefaultAgentStartDir?.Trim() ?? string.Empty;
        settings.TerminalEnvironmentVariables = TerminalEnvironmentVariables ?? string.Empty;
        settings.CodexYoloDefault = CodexYoloDefault;
        settings.CodexDefaultAppServerControlModel = CodexDefaultAppServerControlModel?.Trim() ?? string.Empty;
        settings.CodexEnvironmentVariables = CodexEnvironmentVariables ?? string.Empty;
        settings.AgentMessageFontFamily = NormalizeAgentMessageFontFamily(
            AgentMessageFontFamily,
            DefaultAgentMessageFontFamily);
        settings.AgentCodeFontFamily = NormalizeAgentCodeFontFamily(
            AgentCodeFontFamily,
            DefaultAgentCodeFontFamily);
        settings.ShowAgentMessageTimestamps = ShowAgentMessageTimestamps;
        settings.ShowAgentTechnicalDetails = ShowAgentTechnicalDetails;
        settings.AcpPromptSuggestionsViaAir = AcpPromptSuggestionsViaAir;
        settings.EnableBench = EnableBench;
        settings.ToolCallOutputLines = NormalizeToolCallOutputLines(ToolCallOutputLines);
        settings.AgentImagePreviewWidth = Math.Clamp(AgentImagePreviewWidth, 120, 1000);
        settings.AgentChatFontScale = Math.Clamp(AgentChatFontScale, 80, 160);
        settings.AgentChatPanelTransparency = ClampAgentChatPanelTransparency(AgentChatPanelTransparency);
        settings.AgentChatColumnWidth = Math.Clamp(AgentChatColumnWidth, 24, 100);
        settings.AgentPromptBoxWidth = Math.Clamp(AgentPromptBoxWidth, 24, 100);
        settings.FontSize = FontSize;
        settings.FontFamily = FontFamily;
        settings.TerminalLigaturesEnabled = TerminalLigaturesEnabled;
        settings.LineHeight = Math.Clamp(LineHeight, 0.8, 3.0);
        settings.LetterSpacing = NormalizeLetterSpacing(LetterSpacing);
        settings.FontWeight = NormalizeFontWeight(FontWeight, NormalFontWeight);
        settings.FontWeightBold = NormalizeFontWeight(FontWeightBold, BoldFontWeight);
        settings.CustomGlyphs = CustomGlyphs;
        settings.BoxDrawingStyle = NormalizeBoxDrawingStyle(BoxDrawingStyle);
        settings.BoxDrawingScale = NormalizeBoxDrawingScale(BoxDrawingScale);
        settings.CursorStyle = CursorStyle;
        settings.CursorBlink = CursorBlink;
        settings.CursorInactiveStyle = CursorInactiveStyle;
        settings.Theme = Theme;
        var terminalColorSchemes = NormalizeTerminalColorSchemes(TerminalColorSchemes);
        settings.TerminalColorSchemes = terminalColorSchemes;
        var terminalColorScheme = NormalizeTerminalColorSchemeName(TerminalColorScheme);
        settings.TerminalColorScheme = IsKnownTerminalColorScheme(terminalColorScheme, terminalColorSchemes)
            ? terminalColorScheme
            : "auto";
        settings.BackgroundImageEnabled = BackgroundImageEnabled;
        settings.BackgroundImagePreset = NormalizeBackgroundImagePreset(BackgroundImagePreset);
        settings.HideBackgroundImageOnMobile = HideBackgroundImageOnMobile;
        settings.BackgroundKenBurnsEnabled = BackgroundKenBurnsEnabled;
        settings.BackgroundKenBurnsZoomPercent = Math.Clamp(
            BackgroundKenBurnsZoomPercent,
            MidTermSettings.MinBackgroundKenBurnsZoomPercent,
            MidTermSettings.MaxBackgroundKenBurnsZoomPercent);
        settings.BackgroundKenBurnsSpeedPxPerSecond = Math.Clamp(
            BackgroundKenBurnsSpeedPxPerSecond,
            MidTermSettings.MinBackgroundKenBurnsSpeedPxPerSecond,
            MidTermSettings.MaxBackgroundKenBurnsSpeedPxPerSecond);
        settings.UiTransparency = Math.Clamp(UiTransparency, 0, 100);
        if (TerminalTransparency.HasValue)
        {
            settings.TerminalTransparency = Math.Clamp(TerminalTransparency.Value, 0, 100);
        }
        if (TerminalCellBackgroundTransparency.HasValue)
        {
            settings.TerminalCellBackgroundTransparency = Math.Clamp(
                TerminalCellBackgroundTransparency.Value,
                0,
                100);
        }
        settings.OnboardingCompleted = OnboardingCompleted;
        settings.TabTitleMode = TabTitleMode;
        settings.MinimumContrastRatio = MinimumContrastRatio;
        settings.SmoothScrolling = SmoothScrolling;
        settings.ScrollbarStyle = ScrollbarStyle;
        settings.UseWebGL = UseWebGL;
        settings.TerminalThemeLightnessBoost = Math.Clamp(TerminalThemeLightnessBoost, 0, 100);
        settings.ScrollbackLines = Math.Clamp(ScrollbackLines, 0, MidTermSettings.MaxScrollbackLines);
        settings.ScrollbackBytes = Math.Clamp(
            ScrollbackBytes,
            MidTermSettings.MinScrollbackBytes,
            MidTermSettings.MaxScrollbackBytes);
        settings.BellStyle = BellStyle;
        settings.NotificationPriority = NotificationPriority;
        settings.CopyOnSelect = CopyOnSelect;
        settings.RightClickPaste = RightClickPaste;
        settings.StayActiveInBackground = StayActiveInBackground;
        settings.ClipboardShortcuts = ClipboardShortcuts;
        settings.TerminalEnterMode = TerminalEnterMode;
        settings.ScrollbackProtection = ScrollbackProtection;
        settings.MobileKineticTerminalScroll = MobileKineticTerminalScroll;
        settings.MobileDenseTerminalMode = MobileDenseTerminalMode;
        settings.MobilePictureInPicture = MobilePictureInPicture;
        settings.KeepSystemAwakeWithActiveSessions = KeepSystemAwakeWithActiveSessions;
        settings.RuntimePriorityClass = Ai.Tlbx.Ade.Common.Process.MidTermProcessPriority
            .ResolvePriorityClass(RuntimePriorityClass) switch
        {
            System.Diagnostics.ProcessPriorityClass.Idle => "idle",
            System.Diagnostics.ProcessPriorityClass.BelowNormal => "belowNormal",
            System.Diagnostics.ProcessPriorityClass.Normal => "normal",
            System.Diagnostics.ProcessPriorityClass.High => "high",
            System.Diagnostics.ProcessPriorityClass.RealTime => "realTime",
            _ => "aboveNormal"
        };
        settings.ResumeMode = ResumeMode;
        settings.TryResumeNonAiAgentProcesses = TryResumeNonAiAgentProcesses;
        settings.PreserveTerminalCursorControl = PreserveTerminalCursorControl;
        if (InputMode is "keyboard" or "smartinput" or "both")
            settings.InputMode = InputMode;
        settings.FileRadar = FileRadar;
        settings.ShowBookmarks = ShowBookmarks;
        settings.AllowAdHocSessionBookmarks = AllowAdHocSessionBookmarks;
        settings.ShowSidebarSessionFilter = ShowSidebarSessionFilter;
        settings.ShowCloudDevices = ShowCloudDevices;
        settings.WorktreeRootDirectory = NormalizeOptionalDirectorySetting(WorktreeRootDirectory);
        settings.TmuxCompatibility = TmuxCompatibility;
        settings.ManagerBarEnabled = ManagerBarEnabled;
        settings.ActionGraphsEnabled = ActionGraphsEnabled;
        settings.ActionGraphsDefaultCwd = NormalizeOptionalDirectorySetting(ActionGraphsDefaultCwd);
        settings.CommandBayLigaturesEnabled = CommandBayLigaturesEnabled;
        settings.ManagerBarButtons = ManagerBarButton.NormalizeList(ManagerBarButtons);
        settings.DevMode = DevMode;
        settings.TerminalLatencyDiagnosticsEnabled = TerminalLatencyDiagnosticsEnabled;
        settings.TerminalInputCoalescingMs = TerminalInputCoalescingMs;
        settings.CodexLocalEchoEnabled = CodexLocalEchoEnabled;
        settings.ShowChangelogAfterUpdate = ShowChangelogAfterUpdate;
        settings.ShowUpdateNotification = ShowUpdateNotification;
        settings.ComputerUseEnabled = ComputerUseEnabled;
        settings.AllowElevatedExecution = AllowElevatedExecution;
        if (UpdateChannel is "stable" or "dev")
            settings.UpdateChannel = UpdateChannel;
        settings.Language = Language;

        // SECURITY: Validate RunAsUser before applying
        if (!OperatingSystem.IsWindows())
        {
            var (isValid, error) = UserValidationService.ValidateRunAsUser(RunAsUser);
            if (!isValid)
            {
                throw new ArgumentException(error);
            }
        }
        settings.RunAsUser = RunAsUser;
        // RunAsUserSid is derived server-side from RunAsUser (Windows only)
        // AuthenticationEnabled is managed by the auth endpoint
        // CertificatePath is set via install/CLI
        // Background image metadata is managed by the background image endpoints
        // Hub machine configuration is managed by the hub endpoints so credentials are not lost
        // These fields are read-only in the GET response and ignored on PUT.
    }

    private static string NormalizeBackgroundImagePreset(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return BuiltInBackgroundImagePresets.TryGetValue(trimmed, out var canonical)
            ? canonical
            : string.Empty;
    }

    private static string NormalizeOptionalDirectorySetting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()));
        }
        catch
        {
            return value.Trim();
        }
    }

    private static string NormalizeTerminalColorSchemeName(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim();
    }

    private static bool IsKnownTerminalColorScheme(
        string value,
        IReadOnlyCollection<TerminalColorSchemeDefinition> customSchemes)
    {
        if (BuiltInTerminalColorSchemeNames.Contains(value))
        {
            return true;
        }

        return customSchemes.Any(
            scheme => string.Equals(scheme.Name, value, StringComparison.OrdinalIgnoreCase));
    }

    private static List<TerminalColorSchemeDefinition> NormalizeTerminalColorSchemes(
        IEnumerable<TerminalColorSchemeDefinition>? terminalColorSchemes)
    {
        var normalized = new List<TerminalColorSchemeDefinition>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scheme in terminalColorSchemes ?? [])
        {
            var entry = TerminalColorSchemeDefinition.Normalize(scheme);
            if (entry is null)
            {
                continue;
            }

            if (BuiltInTerminalColorSchemeNames.Contains(entry.Name))
            {
                continue;
            }

            if (!seenNames.Add(entry.Name))
            {
                continue;
            }

            normalized.Add(entry);
        }

        return normalized;
    }

    private static double NormalizeLetterSpacing(double value)
    {
        var finiteValue = double.IsFinite(value) ? value : 0;
        return Math.Clamp(finiteValue, -2.0, 10.0);
    }

    private static string NormalizeBoxDrawingStyle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "classic";
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "rounded" => "rounded",
            _ => "classic"
        };
    }

    private static double NormalizeBoxDrawingScale(double value)
    {
        return Math.Clamp(Math.Round(value, 2, MidpointRounding.AwayFromZero), 0.5, 2.0);
    }

    private static string NormalizeFontWeight(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, BoldFontWeight, StringComparison.OrdinalIgnoreCase))
        {
            return BoldFontWeight;
        }

        if (string.Equals(trimmed, NormalFontWeight, StringComparison.OrdinalIgnoreCase))
        {
            return NormalFontWeight;
        }

        if (int.TryParse(trimmed, CultureInfo.InvariantCulture, out var numericWeight))
        {
            if (numericWeight is >= 1 and <= 1000)
            {
                return numericWeight.ToString(CultureInfo.InvariantCulture);
            }
        }

        return fallback;
    }

    private static string NormalizeAgentMessageFontFamily(
        string? value,
        string fallback = DefaultAgentMessageFontFamily)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        foreach (var candidate in AllowedAgentMessageFontFamilies)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return fallback;
    }

    private static string NormalizeAgentCodeFontFamily(
        string? value,
        string fallback = DefaultAgentCodeFontFamily)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        foreach (var candidate in AllowedAgentCodeFontFamilies)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return fallback;
    }

    private static int NormalizeToolCallOutputLines(int value)
    {
        return Math.Clamp(value, MinToolCallOutputLines, MaxToolCallOutputLines);
    }

    private static int? ClampAgentChatPanelTransparency(int? value)
    {
        return value is int percent ? Math.Clamp(percent, 0, 100) : null;
    }
}
