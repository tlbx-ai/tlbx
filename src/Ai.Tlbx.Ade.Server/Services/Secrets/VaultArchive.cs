using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

public sealed record VaultEntry
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.Ordinal);
    public string[] BinaryFields { get; init; } = [];
}

public sealed record VaultInfo(string Name, string Description, string[] Tags, string[] Fields, string[] BinaryFields);

// Permanent compatibility contract: every future version must still import ALL previously
// released JSON exports. Preserve historical field meanings and fixtures, migrating as needed.
public sealed record VaultArchive(int SchemaVersion, VaultEntry[] Entries);
public sealed record VaultImportResult(int Imported, int Skipped, int Renamed);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(VaultEntry))]
[JsonSerializable(typeof(VaultInfo[]))]
[JsonSerializable(typeof(VaultArchive))]
[JsonSerializable(typeof(VaultImportResult))]
public partial class VaultJsonContext : JsonSerializerContext;
