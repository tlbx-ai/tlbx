using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Policy;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EnterprisePolicy))]
[JsonSerializable(typeof(EnterprisePolicyPublic))]
[JsonSerializable(typeof(PolicyDeniedResponse))]
[JsonSerializable(typeof(PolicyStatusCliOutput))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
public sealed partial class EnterprisePolicyJsonContext : JsonSerializerContext;
