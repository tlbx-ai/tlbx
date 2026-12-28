using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Cloud;

public sealed record CloudDevicesResponse
{
    public bool Enabled { get; init; }
    public List<CloudDeviceDto> Devices { get; init; } = [];
    public DateTimeOffset RefreshedAtUtc { get; init; }
}

public sealed record CloudDeviceDto
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ProviderLabel { get; init; }
    public required string Badge { get; init; }
    public required string CliName { get; init; }
    public bool Online { get; init; }
    public required string AuthMode { get; init; }
    public bool SupportsCreate { get; init; }
    public bool SupportsAttach { get; init; }
    public bool SupportsTeleport { get; init; }
    public bool SupportsBrowse { get; init; }
    public bool SupportsLiveList { get; init; }
    public string? AgentChatProfile { get; init; }
    public string? DiscoveryNote { get; init; }
    public List<CloudEnvironmentDto> Environments { get; init; } = [];
    public List<CloudSessionDto> Sessions { get; init; } = [];
}

public sealed record CloudEnvironmentDto
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public string? RepoFullName { get; init; }
}

public sealed record CloudSessionDto
{
    public required string Id { get; init; }
    public required string ProviderId { get; init; }
    public string? ExternalId { get; init; }
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public required string Status { get; init; }
    public required string Source { get; init; }
    public string? WebUrl { get; init; }
    public string? EnvironmentId { get; init; }
    public string? LocalSessionId { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed class CloudSessionLaunchRequest
{
    public string Action { get; set; } = "create";
    public string? Prompt { get; set; }
    public string? ExternalId { get; set; }
    public string? EnvironmentId { get; set; }
    public string? Title { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? Shell { get; set; }
}

public sealed record CloudSessionLaunchResponse
{
    public required string ProviderId { get; init; }
    public required string Action { get; init; }
    public required string LaunchCommand { get; init; }
    public required string Topic { get; init; }
    public required string Name { get; init; }
    public string? WorkingDirectory { get; init; }
    public required CloudSessionDto Session { get; init; }
}

public sealed class CloudSessionLinkLocalRequest
{
    public string? LocalSessionId { get; set; }
}

public sealed record CloudDeviceErrorResponse
{
    public required string Error { get; init; }
}

internal sealed class CloudDevicesStoreDocument
{
    public int Version { get; set; } = 1;
    public List<TrackedCloudSessionRecord> Sessions { get; set; } = [];
}

internal sealed class TrackedCloudSessionRecord
{
    public string Id { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string? ExternalId { get; set; }
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public string Status { get; set; } = "tracked";
    public string? WebUrl { get; set; }
    public string? EnvironmentId { get; set; }
    public string? LocalSessionId { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(CloudDevicesResponse))]
[JsonSerializable(typeof(CloudDeviceDto))]
[JsonSerializable(typeof(List<CloudDeviceDto>))]
[JsonSerializable(typeof(CloudEnvironmentDto))]
[JsonSerializable(typeof(List<CloudEnvironmentDto>))]
[JsonSerializable(typeof(CloudSessionDto))]
[JsonSerializable(typeof(List<CloudSessionDto>))]
[JsonSerializable(typeof(CloudSessionLaunchRequest))]
[JsonSerializable(typeof(CloudSessionLaunchResponse))]
[JsonSerializable(typeof(CloudSessionLinkLocalRequest))]
[JsonSerializable(typeof(CloudDeviceErrorResponse))]
[JsonSerializable(typeof(CloudDevicesStoreDocument))]
[JsonSerializable(typeof(TrackedCloudSessionRecord))]
[JsonSerializable(typeof(List<TrackedCloudSessionRecord>))]
internal partial class CloudJsonContext : JsonSerializerContext;
