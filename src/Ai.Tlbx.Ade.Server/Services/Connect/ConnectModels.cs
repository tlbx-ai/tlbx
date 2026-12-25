using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

public sealed record ConnectUnlockRequest(string? Password);
public sealed record ConnectUnlockResponse(string UnlockToken, int ExpiresIn);
public sealed record ConnectGenerateRequest(string? UnlockToken);
public sealed record ConnectGenerateResponse(string Key);
public sealed record ConnectActivateRequest(string? UnlockToken, string? Key, string? ServerUrl = null, string? Name = null);
public sealed record ConnectDisconnectRequest(string? UnlockToken);
public sealed record ConnectStatus(bool Configured, bool Online, string? ServerUrl, string? Name,
    string? DeviceId, string? LastError, int ActiveConnections, string? DefaultName = null);
/// <summary>Stored as connect.keys.v2. The Link key itself is never persisted.</summary>
internal sealed record ConnectDeviceConfiguration(string ServerUrl, string Name, string DeviceId, string HostToken, string Psk);
internal sealed record ConnectDeviceRegistration(string VaultToken, string DeviceId, string HostToken, string Record);
internal sealed record ConnectRecordPayload(string Name);
internal sealed record ConnectPeerPayload(string Kind, int Version, string ConnectionId, string DeviceId,
    string Nonce, long ExpiresAt, string BrowserFingerprint, string HostFingerprint);
internal sealed record ConnectIceServer(string[] Urls, string? Username = null, string? Credential = null);

internal sealed class ConnectSignal
{
    public string Type { get; set; } = "";
    public string? ConnectionId { get; set; }
    public ConnectIceServer[]? IceServers { get; set; }
    public bool? RelayOnly { get; set; }
    public bool? IsInitiator { get; set; }
    public string? Sdp { get; set; }
    public string? Candidate { get; set; }
    public string? SdpMid { get; set; }
    public int? SdpMLineIndex { get; set; }
    public string? State { get; set; }
}

internal sealed class ConnectEnvelope
{
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public string? Method { get; set; }
    public string? Surface { get; set; }
    public string? PreviewRouteKey { get; set; }
    public string? Path { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? Body { get; set; }
    public string? AcceptBodyEncoding { get; set; }
    public bool? AcceptStream { get; set; }
    public string? BodyEncoding { get; set; }
    public bool? BulkHttp { get; set; }
    public bool? BinaryFrames { get; set; }
    public bool? DesktopFlowControl { get; set; }
    public int? Status { get; set; }
    public string[]? Protocols { get; set; }
    public string? Protocol { get; set; }
    public bool? Binary { get; set; }
    public string? Data { get; set; }
    public string? Signature { get; set; }
    public string? Mac { get; set; }
    public string? Nonce { get; set; }
    public int? Code { get; set; }
    public string? Reason { get; set; }
    public string? Resume { get; set; }
    public bool? Resumed { get; set; }
    public long? Seq { get; set; }
    public long? Ack { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConnectUnlockRequest))]
[JsonSerializable(typeof(ConnectUnlockResponse))]
[JsonSerializable(typeof(ConnectGenerateRequest))]
[JsonSerializable(typeof(ConnectDisconnectRequest))]
[JsonSerializable(typeof(ConnectGenerateResponse))]
[JsonSerializable(typeof(ConnectActivateRequest))]
[JsonSerializable(typeof(ConnectDeviceRegistration))]
[JsonSerializable(typeof(ConnectRecordPayload))]
[JsonSerializable(typeof(ConnectPeerPayload))]
[JsonSerializable(typeof(ConnectStatus))]
[JsonSerializable(typeof(ConnectDeviceConfiguration))]
[JsonSerializable(typeof(ConnectWorkerInitialization))]
[JsonSerializable(typeof(ConnectSignal))]
[JsonSerializable(typeof(ConnectEnvelope))]
internal sealed partial class ConnectJsonContext : JsonSerializerContext { }
