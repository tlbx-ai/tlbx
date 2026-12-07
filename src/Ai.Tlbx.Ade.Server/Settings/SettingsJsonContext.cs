using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Settings;

[JsonSerializable(typeof(MidTermSettings))]
[JsonSerializable(typeof(HubMachineSecrets))]
[JsonSerializable(typeof(HubMachineSecretSettings))]
[JsonSerializable(typeof(List<HubMachineSecretSettings>))]
[JsonSerializable(typeof(ManagerBarButton))]
[JsonSerializable(typeof(List<ManagerBarButton>))]
[JsonSerializable(typeof(ManagerBarTrigger))]
[JsonSerializable(typeof(ManagerBarScheduleEntry))]
[JsonSerializable(typeof(List<ManagerBarScheduleEntry>))]
[JsonSerializable(typeof(TerminalColorSchemeDefinition))]
[JsonSerializable(typeof(List<TerminalColorSchemeDefinition>))]
[JsonSerializable(typeof(CursorStyleSetting))]
[JsonSerializable(typeof(ThemeSetting))]
[JsonSerializable(typeof(BellStyleSetting))]
[JsonSerializable(typeof(NotificationPrioritySetting))]
[JsonSerializable(typeof(ClipboardShortcutsSetting))]
[JsonSerializable(typeof(ScrollbarStyleSetting))]
[JsonSerializable(typeof(KeyProtectionMethod))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    UseStringEnumConverter = true)]
public partial class SettingsJsonContext : JsonSerializerContext
{
}
