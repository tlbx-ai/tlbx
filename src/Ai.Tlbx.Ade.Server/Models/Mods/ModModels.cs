using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Models.Mods;

public sealed class ModManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string? Description { get; set; }
    public string? Author { get; set; }
    public List<string>? Tags { get; set; }
    public int Order { get; set; } = 100;
    public string? MinTlbxVersion { get; set; }
    public List<string>? Capabilities { get; set; }
    public List<string>? Styles { get; set; }
    public List<string>? Scripts { get; set; }
    public Dictionary<string, string>? TerminalTheme { get; set; }
    public List<ModSlotDefinition>? Slots { get; set; }
    public List<ModSettingDefinition>? Settings { get; set; }
}

public sealed class ModSlotDefinition
{
    public string Slot { get; set; } = "";
    public string Html { get; set; } = "";
    public bool Shadow { get; set; }
    public string? HtmlContent { get; set; }
}

public sealed class ModSettingDefinition
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Description { get; set; }
    public string Type { get; set; } = "string";
    public JsonElement? Default { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? Step { get; set; }
    public List<string>? Options { get; set; }
}

public sealed class ModRegistryEntry
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Order { get; set; } = 100;
    public long Revision { get; set; } = 1;
    public string InstalledAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string Source { get; set; } = "local-prompt";
    public Dictionary<string, JsonElement>? Settings { get; set; }
}

public sealed class ModRegistryState
{
    public long Revision { get; set; } = 1;
    public bool AllowScriptMods { get; set; } = true;
    public Dictionary<string, ModRegistryEntry> Mods { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ModFileInput
{
    public string? Content { get; set; }
    public string? ContentBase64 { get; set; }
}

public sealed class ModUpsertRequest
{
    public ModManifest? Manifest { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Description { get; set; }
    public string? Author { get; set; }
    public int? Order { get; set; }
    public Dictionary<string, ModFileInput>? Files { get; set; }
    public bool? Enable { get; set; }
    public bool? ReplaceFiles { get; set; }
    public string? Source { get; set; }
}

public sealed class ModWriteFileRequest
{
    public string? Content { get; set; }
    public string? ContentBase64 { get; set; }
}

public sealed class ModStatePatchRequest
{
    public bool? Enabled { get; set; }
    public int? Order { get; set; }
    public Dictionary<string, JsonElement>? Settings { get; set; }
}

public sealed class ModGlobalConfigPatchRequest
{
    public bool? AllowScriptMods { get; set; }
}

public sealed class ModImportPathRequest
{
    public string Path { get; set; } = "";
    public bool? Enable { get; set; }
}

public sealed class ModFetchAssetRequest
{
    public string Url { get; set; } = "";
    public string TargetPath { get; set; } = "";
}

public sealed class ModClientReportInput
{
    public string ModId { get; set; } = "";
    public long Revision { get; set; }
    public string Status { get; set; } = "loaded";
    public string? Error { get; set; }
    public string? Stack { get; set; }
}

public sealed class ModStatusReportRequest
{
    public string ClientId { get; set; } = "";
    public List<ModClientReportInput> Entries { get; set; } = [];
}

public sealed class ModClientReport
{
    public string ClientId { get; set; } = "";
    public string ModId { get; set; } = "";
    public long Revision { get; set; }
    public string Status { get; set; } = "loaded";
    public string? Error { get; set; }
    public string? Stack { get; set; }
    public string ReportedAt { get; set; } = "";
}

public sealed class ModInfoDto
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; }
    public int Order { get; set; }
    public long Revision { get; set; }
    public string InstalledAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string Source { get; set; } = "";
    public ModManifest Manifest { get; set; } = new();
    public List<string> Files { get; set; } = [];
    public Dictionary<string, JsonElement> Settings { get; set; } = new(StringComparer.Ordinal);
    public List<ModClientReport> ClientReports { get; set; } = [];
}

public sealed class ModListResponse
{
    public long Revision { get; set; }
    public bool AllowScriptMods { get; set; }
    public List<ModInfoDto> Mods { get; set; } = [];
}

public sealed class ModRuntimeItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public long Revision { get; set; }
    public int Order { get; set; }
    public List<string> Capabilities { get; set; } = [];
    public List<string> Styles { get; set; } = [];
    public List<string> Scripts { get; set; } = [];
    public List<ModSlotDefinition> Slots { get; set; } = [];
    public Dictionary<string, string>? TerminalTheme { get; set; }
    public Dictionary<string, JsonElement> Settings { get; set; } = new(StringComparer.Ordinal);
    public List<ModSettingDefinition> SettingDefinitions { get; set; } = [];
}

public sealed class ModRuntimeSnapshot
{
    public long Revision { get; set; }
    public bool AllowScriptMods { get; set; }
    public List<ModRuntimeItem> ActiveMods { get; set; } = [];
}

public sealed class ModStatusResponse
{
    public long Revision { get; set; }
    public List<ModClientReport> Reports { get; set; } = [];
}

public sealed class ModFetchAssetResponse
{
    public string ModId { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string AssetUrl { get; set; } = "";
    public long Bytes { get; set; }
    public long Revision { get; set; }
}

public sealed class ModSlotSpec
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class ModSpecResponse
{
    public int SchemaVersion { get; set; } = 1;
    public string ApiBase { get; set; } = "/api/mods";
    public string AssetUrlTemplate { get; set; } = "/api/mods/assets/{id}/{revision}/{path}";
    public bool AllowScriptMods { get; set; } = true;
    public List<string> AllowedExtensions { get; set; } = [];
    public List<string> Capabilities { get; set; } = [];
    public List<ModSlotSpec> Slots { get; set; } = [];
    public List<string> Regions { get; set; } = [];
    public List<string> CssVariables { get; set; } = [];
    public List<string> TerminalThemeKeys { get; set; } = [];
    public List<string> SettingTypes { get; set; } = [];
    public List<string> JsContextMembers { get; set; } = [];
    public List<string> JsEvents { get; set; } = [];
    public List<string> ActiveModIds { get; set; } = [];
}
