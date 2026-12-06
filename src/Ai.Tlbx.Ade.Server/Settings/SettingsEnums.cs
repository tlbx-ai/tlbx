using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Settings;

public enum CursorStyleSetting
{
    [JsonStringEnumMemberName("bar")] Bar,
    [JsonStringEnumMemberName("block")] Block,
    [JsonStringEnumMemberName("underline")] Underline
}

public enum CursorInactiveStyleSetting
{
    [JsonStringEnumMemberName("outline")] Outline,
    [JsonStringEnumMemberName("block")] Block,
    [JsonStringEnumMemberName("bar")] Bar,
    [JsonStringEnumMemberName("underline")] Underline,
    [JsonStringEnumMemberName("none")] None
}

public enum ThemeSetting
{
    [JsonStringEnumMemberName("dark")] Dark,
    [JsonStringEnumMemberName("light")] Light,
    [JsonStringEnumMemberName("solarizedDark")] SolarizedDark,
    [JsonStringEnumMemberName("solarizedLight")] SolarizedLight
}

public enum BellStyleSetting
{
    [JsonStringEnumMemberName("notification")] Notification,
    [JsonStringEnumMemberName("sound")] Sound,
    [JsonStringEnumMemberName("visual")] Visual,
    [JsonStringEnumMemberName("both")] Both,
    [JsonStringEnumMemberName("off")] Off
}

public enum NotificationPrioritySetting
{
    [JsonStringEnumMemberName("normal")] Normal,
    [JsonStringEnumMemberName("important")] Important
}

public enum ClipboardShortcutsSetting
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("windows")] Windows,
    [JsonStringEnumMemberName("unix")] Unix
}

public enum TerminalEnterModeSetting
{
    [JsonStringEnumMemberName("default")] Default,
    [JsonStringEnumMemberName("shiftEnterLineFeed")] ShiftEnterLineFeed
}

public enum TerminalResumeModeSetting
{
    [JsonStringEnumMemberName("fullReplay")] FullReplay,
    [JsonStringEnumMemberName("quickResume")] QuickResume
}

public enum KeyProtectionMethod
{
    [JsonStringEnumMemberName("osProtected")] OsProtected,
    [JsonStringEnumMemberName("legacyPfx")] LegacyPfx
}

public enum TabTitleModeSetting
{
    [JsonStringEnumMemberName("hostname")] Hostname,
    [JsonStringEnumMemberName("static")] Static,
    [JsonStringEnumMemberName("sessionName")] SessionName,
    [JsonStringEnumMemberName("terminalTitle")] TerminalTitle,
    [JsonStringEnumMemberName("foregroundProcess")] ForegroundProcess
}

public enum ScrollbarStyleSetting
{
    [JsonStringEnumMemberName("off")] Off,
    [JsonStringEnumMemberName("hover")] Hover,
    [JsonStringEnumMemberName("always")] Always
}

public enum TerminalColorSchemeSetting
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("dark")] Dark,
    [JsonStringEnumMemberName("light")] Light,
    [JsonStringEnumMemberName("macTerminalDark")] MacTerminalDark,
    [JsonStringEnumMemberName("macTerminalLight")] MacTerminalLight,
    [JsonStringEnumMemberName("solarizedDark")] SolarizedDark,
    [JsonStringEnumMemberName("solarizedLight")] SolarizedLight,
    [JsonStringEnumMemberName("matrix")] Matrix
}

public enum LanguageSetting
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("en")] English,
    [JsonStringEnumMemberName("zh")] Chinese,
    [JsonStringEnumMemberName("es")] Spanish,
    [JsonStringEnumMemberName("hi")] Hindi,
    [JsonStringEnumMemberName("fr")] French,
    [JsonStringEnumMemberName("bn")] Bengali,
    [JsonStringEnumMemberName("pt")] Portuguese,
    [JsonStringEnumMemberName("ru")] Russian,
    [JsonStringEnumMemberName("ja")] Japanese,
    [JsonStringEnumMemberName("de")] German
}
