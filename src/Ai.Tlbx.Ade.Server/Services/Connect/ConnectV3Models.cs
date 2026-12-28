using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

internal sealed record ConnectV3ScopeConfiguration(
    string ServerUrl,
    string ScopeId,
    string ScopeName,
    string ScopePub,
    string MetaKey,
    string NodeId,
    string NodePrivD,
    string NodePub,
    string NodeToken,
    string BoxName,
    string PeerMcpPolicy,
    long Epoch,
    string[] RevokedNodeIds);

internal sealed record ConnectV3InviteTokenPayload(
    int V,
    string Origin,
    string ScopeId,
    string ScopePub,
    string InviteId,
    string InvitePriv,
    string MetaKey,
    string Grant,
    string GrantSig,
    string? ScopeName);

internal sealed record ConnectV3RecoveryKeyPayload(
    int V,
    string Origin,
    string ScopeId,
    string AdminPriv,
    string AdminPub,
    string MetaKey,
    string Name);

internal sealed record ConnectV3CreateProof(int V, string Origin, string ScopeId, long IssuedAt);
internal sealed record ConnectV3InviteGrant(int V, string Origin, string ScopeId, string InviteId, string InvitePub, string Kind, long ExpiresAt);
internal sealed record ConnectV3JoinProof(int V, string Origin, string ScopeId, string InviteId, string NodeId, string NodePub, string Kind, long IssuedAt);
internal sealed record ConnectV3RevocationState(int V, string Origin, string ScopeId, long Epoch, string[] RevokedNodeIds, long IssuedAt);

internal sealed record ConnectV3CreateScopeApiRequest(string ScopeId, string ScopePub, string Record, string CreateProof, string CreateSig);
internal sealed record ConnectV3CreateInviteApiRequest(string Grant, string GrantSig);
internal sealed record ConnectV3JoinNodeApiRequest(
    string InviteId,
    string NodeId,
    string NodePub,
    string NodeToken,
    string Kind,
    string Record,
    string Grant,
    string GrantSig,
    string JoinProof,
    string JoinSig);

internal sealed record ConnectV3NodeRecord(string Name, string Kind, string? Os = null, string? Version = null);
internal sealed record ConnectV3ScopeRecord(string Name);

internal sealed record ConnectV3PresenceSession(
    string Id,
    string Name,
    string? Cwd,
    string? State,
    bool NeedsAttention,
    bool AgentControlled);

internal sealed record ConnectV3PresenceSummary(
    ConnectV3PresenceSession[] Sessions,
    string? Version,
    string? Os,
    long UpdatedAt,
    string? PqKem = null,
    int? LocalPort = null);

internal sealed record ConnectV3ResponderTranscript(
    string Kind,
    int Version,
    string ScopeId,
    string ConnectionId,
    string InitiatorNodeId,
    string ResponderNodeId,
    string InitiatorFingerprint,
    string ResponderFingerprint,
    string ResponderEcdhPub,
    string Nonce,
    long ExpiresAt,
    string? ResponderMlKemAlg = null,
    string? ResponderMlKemPub = null);

internal sealed record ConnectV3InitiatorTranscript(
    string InitiatorEcdhPub,
    string Nonce,
    string? MlKemAlg = null,
    string? MlKemCiphertext = null);

public sealed record ConnectV3CreateScopeRequest(string? ServerUrl, string? ScopeName, string? BoxName, string? UnlockToken);
public sealed record ConnectV3CreateScopeResponse(string ScopeId, string ScopeName, string NodeId, string RecoveryKey);
public sealed record ConnectV3JoinScopeRequest(string? InviteToken, string? BoxName, string? UnlockToken);
public sealed record ConnectV3JoinScopeResponse(string ScopeId, string ScopeName, string NodeId, string ServerUrl);
public sealed record ConnectV3PolicyRequest(string? PeerMcpPolicy, string? UnlockToken);
public sealed record ConnectV3PairStartRequest(string? ServerUrl, string? BoxName, string? UnlockToken);
public sealed record ConnectV3PairStartResponse(string Code, string PairUrl, long ExpiresAt, string ServerUrl);
public sealed record ConnectV3PairPollRequest(string? Code, string? BoxName, string? UnlockToken);
public sealed record ConnectV3PairPollResponse(string Status, string? ScopeName = null, string? NodeId = null, string? Message = null);

internal sealed record ConnectV3PairingCreateApiRequest(string WaiterPub, string Mode, string DeviceHint);
internal sealed record ConnectV3PairingCreateApiResponse(string Code, string PollSecret, long ExpiresAt);
internal sealed record ConnectV3PairingPollApiRequest(string PollSecret);
internal sealed record ConnectV3PairingPollApiResponse(string Status, string? ApproverPub, string? Ciphertext, long ExpiresAt);
internal sealed record ConnectV3PairingDecryptedPayload(int V, string? Kind, string? InviteToken, string? ScopeName);

public sealed record SwarmIssue(string Code, string Severity, string Message);

public sealed record SwarmPeerDiagnostic(
    string NodeId,
    string Name,
    string Kind,
    bool Online,
    bool CertVerified,
    bool Revoked,
    string? Os,
    string? Version,
    int SessionCount,
    bool NeedsAttention,
    long? LastSeenAt);

public sealed record SwarmDiagnosticsSnapshot(
    bool Enrolled,
    string? ServerUrl,
    string? ScopeId,
    string? ScopeName,
    string? NodeId,
    string? BoxName,
    string PeerMcpPolicy,
    bool SignalingConnected,
    long? SignalingConnectedAt,
    string? LastError,
    int ReconnectAttempts,
    long Epoch,
    int RevokedCount,
    int ActiveIncomingTunnels,
    int ActiveOutgoingTunnels,
    string MachineName,
    SwarmPeerDiagnostic[] Peers,
    SwarmIssue[] Issues);

internal sealed record ConnectV3WsAuthMessage(string Type, string ScopeId, string NodeId, string NodeToken);
internal sealed record ConnectV3WsPresenceMessage(string Type, string Payload);
internal sealed record ConnectV3WsCloseMessage(string Type, string ConnectionId);
internal sealed record ConnectV3WsConnectPeerMessage(string Type, string RequestId, string TargetNodeId, bool RelayOnly = false);
internal sealed record ConnectV3WsSignalMessage(
    string Type,
    string ConnectionId,
    string? Sdp = null,
    string? Candidate = null,
    string? SdpMid = null,
    int? SdpMLineIndex = null,
    string? State = null);

public sealed record ConnectV3PeerInfo(
    string NodeId,
    string Name,
    string? Os,
    string? Version,
    bool Online,
    int SessionCount,
    bool NeedsAttention,
    bool TunnelConnected,
    string EmbedUrl,
    bool? RequiresLogin = null);

public sealed record ConnectV3PeersResponse(
    bool Enrolled,
    string? ScopeName,
    string? ServerUrl,
    ConnectV3PeerInfo[] Peers,
    string? LocalName = null,
    string? LocalOs = null);

public sealed class ConnectV3PeerProxyRequest
{
    public string Peer { get; set; } = string.Empty;
    public string Method { get; set; } = "GET";
    public string Path { get; set; } = "/api/sessions";
    public string? ContentType { get; set; }
    public string? Body { get; set; }
}

public sealed class ConnectV3PeerProxyResponse
{
    public string PeerNodeId { get; set; } = string.Empty;
    public string PeerName { get; set; } = string.Empty;
    public int Status { get; set; }
    public string? ContentType { get; set; }
    public string Body { get; set; } = string.Empty;
}

internal sealed record ConnectV3PersistedPeerSessions(
    string ScopeId,
    string NodeId,
    Dictionary<string, string> PeerTokens);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConnectV3WsAuthMessage))]
[JsonSerializable(typeof(ConnectV3WsPresenceMessage))]
[JsonSerializable(typeof(ConnectV3WsCloseMessage))]
[JsonSerializable(typeof(ConnectV3WsConnectPeerMessage))]
[JsonSerializable(typeof(ConnectV3WsSignalMessage))]
[JsonSerializable(typeof(ConnectV3PeerInfo))]
[JsonSerializable(typeof(ConnectV3PeersResponse))]
[JsonSerializable(typeof(ConnectV3PeerProxyRequest))]
[JsonSerializable(typeof(ConnectV3PeerProxyResponse))]
[JsonSerializable(typeof(ConnectV3ScopeConfiguration))]
[JsonSerializable(typeof(ConnectV3PersistedPeerSessions))]
[JsonSerializable(typeof(ConnectV3InviteTokenPayload))]
[JsonSerializable(typeof(ConnectV3RecoveryKeyPayload))]
[JsonSerializable(typeof(ConnectV3CreateProof))]
[JsonSerializable(typeof(ConnectV3InviteGrant))]
[JsonSerializable(typeof(ConnectV3JoinProof))]
[JsonSerializable(typeof(ConnectV3RevocationState))]
[JsonSerializable(typeof(ConnectV3CreateScopeApiRequest))]
[JsonSerializable(typeof(ConnectV3CreateInviteApiRequest))]
[JsonSerializable(typeof(ConnectV3JoinNodeApiRequest))]
[JsonSerializable(typeof(ConnectV3NodeRecord))]
[JsonSerializable(typeof(ConnectV3ScopeRecord))]
[JsonSerializable(typeof(ConnectV3PresenceSummary))]
[JsonSerializable(typeof(ConnectV3ResponderTranscript))]
[JsonSerializable(typeof(ConnectV3InitiatorTranscript))]
[JsonSerializable(typeof(ConnectV3CreateScopeRequest))]
[JsonSerializable(typeof(ConnectV3CreateScopeResponse))]
[JsonSerializable(typeof(ConnectV3JoinScopeRequest))]
[JsonSerializable(typeof(ConnectV3JoinScopeResponse))]
[JsonSerializable(typeof(ConnectV3PolicyRequest))]
[JsonSerializable(typeof(ConnectV3PairStartRequest))]
[JsonSerializable(typeof(ConnectV3PairStartResponse))]
[JsonSerializable(typeof(ConnectV3PairPollRequest))]
[JsonSerializable(typeof(ConnectV3PairPollResponse))]
[JsonSerializable(typeof(ConnectV3PairingCreateApiRequest))]
[JsonSerializable(typeof(ConnectV3PairingCreateApiResponse))]
[JsonSerializable(typeof(ConnectV3PairingPollApiRequest))]
[JsonSerializable(typeof(ConnectV3PairingPollApiResponse))]
[JsonSerializable(typeof(ConnectV3PairingDecryptedPayload))]
[JsonSerializable(typeof(SwarmDiagnosticsSnapshot))]
internal sealed partial class ConnectV3JsonContext : JsonSerializerContext;
