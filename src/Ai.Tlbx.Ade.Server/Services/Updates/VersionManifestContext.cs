using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Models.Update;

namespace Ai.Tlbx.Ade.Server.Services.Updates;

[JsonSerializable(typeof(VersionManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class VersionManifestContext : JsonSerializerContext
{
}
