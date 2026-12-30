using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Link v3 Scope runtime: per-box P-256 identity, one-time invite enrollment,
/// live encrypted presence summary, signed revocation enforcement, incoming peer tunnels,
/// and Swarm connectivity diagnostics.
/// </summary>
public sealed class ConnectV3Service : BackgroundService
{
    private const string SecretKey = "connect.scope.v3";
    internal const string PeerSessionsSecretKey = "connect.scope.v3.peer-sessions";
    private const int MaximumIncomingTunnels = ConnectV3IncomingAdmissionGate.DefaultMaximumTotalTunnels;
    private static readonly TimeSpan WebRtcHandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LoopbackHandshakeTimeout = TimeSpan.FromSeconds(10);
    private readonly SettingsService _settings;
    private readonly AuthService _auth;
    private readonly ServerBindingInfo _binding;
    private readonly BrowserPreviewOriginService _previewOrigin;
    private readonly BrowserPreviewRegistry _previewRegistry;
    private readonly EffectivePolicyService _policy;
    private readonly Dictionary<string, ConnectPeerSession> _peerSessions = new(StringComparer.Ordinal);
    private readonly HttpClientHandler _registrationHandler = new() { AllowAutoRedirect = false };
    private readonly HttpClientHandler _loopbackHandler = ConnectTunnel.CreateLoopbackHandler();
    private readonly HttpClient _registrationHttp;
    private readonly HttpClient _loopbackHttp;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly SemaphoreSlim _signalWriter = new(1, 1);
    private volatile ConcurrentDictionary<string, PeerState> _peers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IncomingTunnelOwner> _incoming = new(StringComparer.Ordinal);
    private readonly ConnectV3IncomingAdmissionGate _incomingGate = new(MaximumIncomingTunnels);
    private readonly ConnectResumeRegistry _resumable = new();
    private readonly ConcurrentDictionary<string, OutgoingTunnelOwner> _outgoingByConnId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OutgoingTunnelOwner> _outgoingByPeer = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<OutgoingTunnelOwner>> _pendingOutgoing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _outgoingConnectGates = new(StringComparer.Ordinal);
    private Func<ReadOnlyMemory<byte>, CancellationToken, Task>? _sendActiveSignal;
    private ConnectV3ScopeConfiguration? _config;
    private ActiveHostPairing? _activePairing;
    private Action? _cancelGeneration;
    private bool _signalingConnected;
    private long? _signalingConnectedAt;
    private string? _lastError;
    private int _reconnectAttempts;

    [SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient",
        Justification = "Process singleton; isolates public Link TLS from pinned loopback requests.")]
    public ConnectV3Service(
        SettingsService settings,
        AuthService auth,
        ServerBindingInfo binding,
        BrowserPreviewOriginService previewOrigin,
        BrowserPreviewRegistry previewRegistry,
        EffectivePolicyService? policy = null)
    {
        _settings = settings;
        _auth = auth;
        _binding = binding;
        _previewOrigin = previewOrigin;
        _previewRegistry = previewRegistry;
        _policy = policy ?? EffectivePolicyService.CreateUnrestricted();
        _registrationHttp = new HttpClient(_registrationHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        _loopbackHttp = new HttpClient(_loopbackHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) };
        if (_policy.IsLinkEffectivelyEnabled)
        {
            LoadStoredConfiguration();
        }
    }

    private void LoadStoredConfiguration()
    {
        var raw = _settings.SecretStorage.GetSecret(SecretKey);
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            var cfg = JsonSerializer.Deserialize(raw, ConnectV3JsonContext.Default.ConnectV3ScopeConfiguration);
            if (cfg is null || !ConnectLinkCrypto.IsDeviceId(cfg.ScopeId) || !ConnectLinkCrypto.IsDeviceId(cfg.NodeId)
                || !ConnectLinkCrypto.IsHostToken(cfg.NodeToken))
                throw new InvalidDataException("Corrupt Link v3 configuration.");
            _config = cfg;
            LoadStoredPeerSessionsLocked(cfg);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            _lastError = "Saved Link v3 configuration is invalid. Re-enroll this box with a fresh invite.";
        }
    }

    private void LoadStoredPeerSessionsLocked(ConnectV3ScopeConfiguration cfg)
    {
        var raw = _settings.SecretStorage.GetSecret(PeerSessionsSecretKey);
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            var stored = JsonSerializer.Deserialize(raw, ConnectV3JsonContext.Default.ConnectV3PersistedPeerSessions);
            if (stored is null || stored.ScopeId != cfg.ScopeId || stored.NodeId != cfg.NodeId
                || IsNodeRevoked(cfg.NodeId) || stored.PeerTokens is null)
            {
                _settings.SecretStorage.DeleteSecret(PeerSessionsSecretKey);
                return;
            }

            var pruned = false;
            foreach (var (peerNodeId, token) in stored.PeerTokens)
            {
                if (string.IsNullOrWhiteSpace(peerNodeId) || IsNodeRevoked(peerNodeId)
                    || !_auth.ValidateSessionToken(token))
                {
                    pruned = true;
                    continue;
                }
                _peerSessions[peerNodeId] = new ConnectPeerSession(_auth, token, PersistPeerSessions);
            }

            if (pruned) PersistPeerSessionsLocked();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            _settings.SecretStorage.DeleteSecret(PeerSessionsSecretKey);
        }
    }

    public bool IsPeerMcpAllowed()
    {
        if (_policy.IsCorporateManaged && !_policy.Policy.Link.AllowPeerMcpDispatch)
        {
            return false;
        }
        lock (_gate) return string.Equals(_config?.PeerMcpPolicy, "allow_scope", StringComparison.Ordinal);
    }

    public SwarmDiagnosticsSnapshot GetSwarmDiagnostics()
    {
        ConnectV3ScopeConfiguration? cfg;
        bool connected;
        long? connectedAt;
        string? lastError;
        int reconnects;
        lock (_gate)
        {
            cfg = _config;
            connected = _signalingConnected;
            connectedAt = _signalingConnectedAt;
            lastError = _lastError;
            reconnects = _reconnectAttempts;
        }

        var issues = new List<SwarmIssue>();
        if (cfg is null)
        {
            issues.Add(new SwarmIssue("not_enrolled", "info", "This box is not enrolled in a Link v3 scope."));
        }
        else
        {
            if (!connected)
            {
                issues.Add(new SwarmIssue(
                    "signaling_disconnected",
                    "error",
                    string.IsNullOrWhiteSpace(lastError)
                        ? "Signaling connection to Link server is offline."
                        : lastError));
            }
            if (reconnects >= 3 && !connected)
            {
                issues.Add(new SwarmIssue("reconnect_backoff", "warning", string.Create(CultureInfo.InvariantCulture, $"Retrying Link server connection ({reconnects} attempts).")));
            }
        }

        var peers = _peers.Values
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                if (!p.CertVerified)
                    issues.Add(new SwarmIssue("peer_unverified", "warning", $"Peer {p.NodeId[..8]} failed certificate chain verification."));
                return new SwarmPeerDiagnostic(
                    p.NodeId,
                    p.Name,
                    p.Kind,
                    p.Online,
                    p.CertVerified,
                    p.Revoked,
                    p.Os,
                    p.Version,
                    p.SessionCount,
                    p.NeedsAttention,
                    p.LastSeenAt);
            })
            .ToArray();

        return new SwarmDiagnosticsSnapshot(
            Enrolled: cfg is not null,
            ServerUrl: cfg?.ServerUrl,
            ScopeId: cfg?.ScopeId,
            ScopeName: cfg?.ScopeName,
            NodeId: cfg?.NodeId,
            BoxName: cfg?.BoxName,
            PeerMcpPolicy: cfg?.PeerMcpPolicy ?? "off",
            SignalingConnected: connected,
            SignalingConnectedAt: connectedAt,
            LastError: lastError,
            ReconnectAttempts: reconnects,
            Epoch: cfg?.Epoch ?? 0,
            RevokedCount: cfg?.RevokedNodeIds?.Length ?? 0,
            ActiveIncomingTunnels: _incoming.Count,
            ActiveOutgoingTunnels: _outgoingByConnId.Count,
            MachineName: Environment.MachineName,
            Peers: peers,
            Issues: issues.ToArray());
    }

    /// <summary>Creates a new Link v3 Scope, enrolls this box as its first node, and returns the one-time Recovery Key (admin private key is NOT persisted on the box).</summary>
    public async Task<ConnectV3CreateScopeResponse> CreateScopeAsync(ConnectV3CreateScopeRequest request, CancellationToken ct)
    {
        var origin = ConnectLinkCrypto.Origin(string.IsNullOrWhiteSpace(request.ServerUrl) ? "https://lnk.tlbx.ai" : request.ServerUrl);
        var urlDecision = _policy.EvaluateLinkServerUrl(origin);
        if (!urlDecision.Allowed)
            throw new ConnectActivationException(urlDecision.Reason, StatusCodes.Status403Forbidden);
        var scopeName = string.IsNullOrWhiteSpace(request.ScopeName) ? "Default" : request.ScopeName.Trim();
        var boxName = string.IsNullOrWhiteSpace(request.BoxName) ? Environment.MachineName : request.BoxName.Trim();
        if (scopeName.Length is < 1 or > 64 || scopeName.Any(char.IsControl))
            throw new ArgumentException("Scope name must be 1-64 printable characters.");
        if (boxName.Length is < 1 or > 100 || boxName.Any(char.IsControl))
            throw new ArgumentException("Box name must be 1-100 printable characters.");

        var (adminPrivD, adminPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var metaKey = RandomNumberGenerator.GetBytes(32);
        var scopeId = ConnectV3Crypto.ComputeScopeId(origin, adminPub);
        var adminPubB64 = ConnectLinkCrypto.Encode(adminPub);
        var metaKeyB64 = ConnectLinkCrypto.Encode(metaKey);

        try
        {
            using var adminKey = ConnectV3Crypto.ImportP256Private(adminPrivD, adminPub);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var createProof = JsonSerializer.SerializeToUtf8Bytes(new ConnectV3CreateProof(3, origin, scopeId, now), ConnectV3JsonContext.Default.ConnectV3CreateProof);
            var createSig = ConnectV3Crypto.SignDomain(adminKey, "tlbx-link/v3/create-scope|", createProof);
            var scopeRecordJson = JsonSerializer.SerializeToUtf8Bytes(new ConnectV3ScopeRecord(scopeName), ConnectV3JsonContext.Default.ConnectV3ScopeRecord);
            var scopeRecord = ConnectV3Crypto.EncryptOpaque(metaKey, $"tlbx-link/v3/scope-record|{origin}|{scopeId}", scopeRecordJson);

            using var createResp = await _registrationHttp.PostAsJsonAsync(
                origin + "/api/v3/scopes",
                new ConnectV3CreateScopeApiRequest(scopeId, adminPubB64, scopeRecord, ConnectLinkCrypto.Encode(createProof), ConnectLinkCrypto.Encode(createSig)),
                ConnectV3JsonContext.Default.ConnectV3CreateScopeApiRequest,
                ct);
            if (!createResp.IsSuccessStatusCode)
                throw new ConnectActivationException(string.Create(CultureInfo.InvariantCulture, $"Link server rejected scope creation ({(int)createResp.StatusCode})."), StatusCodes.Status502BadGateway);

            // Generate a one-time self-invite to enroll this box cleanly via the standard 2-step cert chain.
            var (invitePrivD, invitePub) = ConnectV3Crypto.GenerateP256KeyPair();
            var inviteId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var grantBytes = JsonSerializer.SerializeToUtf8Bytes(
                new ConnectV3InviteGrant(3, origin, scopeId, inviteId, ConnectLinkCrypto.Encode(invitePub), "box", now + 300),
                ConnectV3JsonContext.Default.ConnectV3InviteGrant);
            var grantSig = ConnectV3Crypto.SignDomain(adminKey, "tlbx-link/v3/invite|", grantBytes);
            var grantB64 = ConnectLinkCrypto.Encode(grantBytes);
            var grantSigB64 = ConnectLinkCrypto.Encode(grantSig);

            using var invResp = await _registrationHttp.PostAsJsonAsync(
                $"{origin}/api/v3/scopes/{scopeId}/invites",
                new ConnectV3CreateInviteApiRequest(grantB64, grantSigB64),
                ConnectV3JsonContext.Default.ConnectV3CreateInviteApiRequest,
                ct);
            if (!invResp.IsSuccessStatusCode)
                throw new ConnectActivationException(string.Create(CultureInfo.InvariantCulture, $"Link server rejected invite registration ({(int)invResp.StatusCode})."), StatusCodes.Status502BadGateway);

            var inviteToken = ConnectV3Crypto.InvitePrefix + ConnectLinkCrypto.Encode(
                JsonSerializer.SerializeToUtf8Bytes(new ConnectV3InviteTokenPayload(
                    3, origin, scopeId, adminPubB64, inviteId, ConnectLinkCrypto.Encode(invitePrivD), metaKeyB64, grantB64, grantSigB64, scopeName),
                    ConnectV3JsonContext.Default.ConnectV3InviteTokenPayload));
            CryptographicOperations.ZeroMemory(invitePrivD);

            var joined = await JoinScopeInternalAsync(inviteToken, boxName, ct);
            var recoveryKey = ConnectV3Crypto.FormatRecoveryKey(new ConnectV3RecoveryKeyPayload(
                3, origin, scopeId, ConnectLinkCrypto.Encode(adminPrivD), adminPubB64, metaKeyB64, scopeName));

            return new ConnectV3CreateScopeResponse(scopeId, scopeName, joined.NodeId, recoveryKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(adminPrivD);
            CryptographicOperations.ZeroMemory(metaKey);
        }
    }

    /// <summary>Joins an existing Link v3 Scope using a single-use tlbx-i3-... invite token.</summary>
    public Task<ConnectV3JoinScopeResponse> JoinScopeAsync(ConnectV3JoinScopeRequest request, CancellationToken ct)
    {
        var boxName = string.IsNullOrWhiteSpace(request.BoxName) ? Environment.MachineName : request.BoxName.Trim();
        if (boxName.Length is < 1 or > 100 || boxName.Any(char.IsControl))
            throw new ArgumentException("Box name must be 1-100 printable characters.");
        return JoinScopeInternalAsync(request.InviteToken, boxName, ct);
    }

    private async Task<ConnectV3JoinScopeResponse> JoinScopeInternalAsync(string? inviteToken, string boxName, CancellationToken ct)
    {
        var invite = ConnectV3Crypto.ParseInviteToken(inviteToken);
        var origin = ConnectLinkCrypto.Origin(invite.Origin);
        var urlDecision = _policy.EvaluateLinkServerUrl(origin);
        if (!urlDecision.Allowed)
            throw new ConnectActivationException(urlDecision.Reason, StatusCodes.Status403Forbidden);
        var scopeDecision = _policy.EvaluateLinkScope(invite.ScopeId);
        if (!scopeDecision.Allowed)
            throw new ConnectActivationException(scopeDecision.Reason, StatusCodes.Status403Forbidden);
        var scopePub = ConnectLinkCrypto.Decode(invite.ScopePub, 128);
        if (!string.Equals(ConnectV3Crypto.ComputeScopeId(origin, scopePub), invite.ScopeId, StringComparison.Ordinal))
            throw new ConnectActivationException("Invite scopeId does not match scope public key.", StatusCodes.Status400BadRequest);

        var grantBytes = ConnectLinkCrypto.Decode(invite.Grant, 8192);
        var grantSig = ConnectLinkCrypto.Decode(invite.GrantSig, 128);
        if (!ConnectV3Crypto.VerifyDomain(scopePub, "tlbx-link/v3/invite|", grantBytes, grantSig))
            throw new ConnectActivationException("Invite signature verification failed.", StatusCodes.Status400BadRequest);

        var metaKey = ConnectLinkCrypto.Decode(invite.MetaKey, 64);
        var invitePrivD = ConnectLinkCrypto.Decode(invite.InvitePriv, 64);
        var (nodePrivD, nodePub) = ConnectV3Crypto.GenerateP256KeyPair();
        var nodePubB64 = ConnectLinkCrypto.Encode(nodePub);
        var nodeId = ConnectV3Crypto.ComputeNodeId(origin, invite.ScopeId, nodePub);
        var nodeToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        try
        {
            using var inviteKey = ConnectV3Crypto.ImportP256PrivateOnly(invitePrivD);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var joinProofBytes = JsonSerializer.SerializeToUtf8Bytes(
                new ConnectV3JoinProof(3, origin, invite.ScopeId, invite.InviteId, nodeId, nodePubB64, "box", now),
                ConnectV3JsonContext.Default.ConnectV3JoinProof);
            var joinSig = ConnectV3Crypto.SignDomain(inviteKey, "tlbx-link/v3/join|", joinProofBytes);

            var recordJson = JsonSerializer.SerializeToUtf8Bytes(
                new ConnectV3NodeRecord(boxName, "box", OsLabel, GetAppVersion()),
                ConnectV3JsonContext.Default.ConnectV3NodeRecord);
            var record = ConnectV3Crypto.EncryptOpaque(metaKey, $"tlbx-link/v3/record|{origin}|{invite.ScopeId}|{nodeId}", recordJson);

            var joinReq = new ConnectV3JoinNodeApiRequest(
                invite.InviteId,
                nodeId,
                nodePubB64,
                nodeToken,
                "box",
                record,
                invite.Grant,
                invite.GrantSig,
                ConnectLinkCrypto.Encode(joinProofBytes),
                ConnectLinkCrypto.Encode(joinSig));

            using var resp = await _registrationHttp.PostAsJsonAsync(
                $"{origin}/api/v3/scopes/{invite.ScopeId}/nodes/join",
                joinReq,
                ConnectV3JsonContext.Default.ConnectV3JoinNodeApiRequest,
                ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                throw new ConnectActivationException(string.Create(CultureInfo.InvariantCulture, $"Link server rejected enrollment ({(int)resp.StatusCode}): {body}"), StatusCodes.Status400BadRequest);
            }

            var cfg = new ConnectV3ScopeConfiguration(
                origin,
                invite.ScopeId,
                string.IsNullOrWhiteSpace(invite.ScopeName) ? invite.ScopeId[..8] : invite.ScopeName!,
                invite.ScopePub,
                invite.MetaKey,
                nodeId,
                ConnectLinkCrypto.Encode(nodePrivD),
                nodePubB64,
                nodeToken,
                boxName,
                "off",
                0,
                []);

            SaveConfiguration(cfg);
            RestartSignalingLoop();
            return new ConnectV3JoinScopeResponse(cfg.ScopeId, cfg.ScopeName, cfg.NodeId, cfg.ServerUrl);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(invitePrivD);
            CryptographicOperations.ZeroMemory(metaKey);
            CryptographicOperations.ZeroMemory(nodePrivD);
        }
    }

    public void SetPeerMcpPolicy(string? policy)
    {
        if (_policy.IsCorporateManaged && !_policy.Policy.Link.AllowPeerMcpDispatch && string.Equals(policy, "allow_scope", StringComparison.Ordinal))
        {
            throw new ConnectActivationException("Cross-machine Peer MCP Dispatch is disabled by organization policy.", StatusCodes.Status403Forbidden);
        }
        var normalized = policy is "allow_scope" ? "allow_scope" : "off";
        lock (_gate)
        {
            if (_config is null) throw new InvalidOperationException("Enroll this box in a Link v3 scope first.");
            _config = _config with { PeerMcpPolicy = normalized };
            SaveConfigurationLocked(_config);
        }
    }

    public async Task DisconnectScopeAsync(CancellationToken ct)
    {
        ConnectV3ScopeConfiguration? previous;
        lock (_gate)
        {
            previous = _config;
            ClearPeerSessionsLocked();
            _config = null;
            _signalingConnected = false;
            _signalingConnectedAt = null;
            _lastError = null;
            _reconnectAttempts = 0;
            _settings.SecretStorage.DeleteSecret(SecretKey);
            _cancelGeneration?.Invoke();
        }
        _peers.Clear();
        NotifyScopePeersChanged();
        await CloseAllIncomingAsync();
        await CloseAllOutgoingAsync();

        if (previous is not null)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{previous.ServerUrl}/api/v3/scopes/{previous.ScopeId}/nodes/self-revoke");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", previous.NodeToken);
                using var _ = await _registrationHttp.SendAsync(req, ct);
            }
            catch (Exception) { }
        }
    }

    private void SaveConfiguration(ConnectV3ScopeConfiguration cfg)
    {
        lock (_gate)
        {
            _peers.Clear();
            SaveConfigurationLocked(cfg);
        }
        NotifyScopePeersChanged();
    }

    private void SaveConfigurationLocked(ConnectV3ScopeConfiguration cfg)
    {
        if (_config?.NodeId != cfg.NodeId || _config.ScopeId != cfg.ScopeId) ClearPeerSessionsLocked();
        var revokedAny = false;
        foreach (var id in cfg.RevokedNodeIds)
        {
            if (_peerSessions.Remove(id, out var session))
            {
                session.Revoke();
                revokedAny = true;
            }
        }
        _config = cfg;
        var json = JsonSerializer.Serialize(cfg, ConnectV3JsonContext.Default.ConnectV3ScopeConfiguration);
        _settings.SecretStorage.SetSecret(SecretKey, json);
        if (revokedAny || IsNodeRevoked(cfg.NodeId)) PersistPeerSessionsLocked();
    }

    private void ClearPeerSessionsLocked()
    {
        foreach (var session in _peerSessions.Values) session.Revoke();
        _peerSessions.Clear();
        _settings.SecretStorage.DeleteSecret(PeerSessionsSecretKey);
    }

    private void PersistPeerSessions()
    {
        lock (_gate) PersistPeerSessionsLocked();
    }

    private void PersistPeerSessionsLocked()
    {
        if (_config is null || IsNodeRevoked(_config.NodeId))
        {
            _settings.SecretStorage.DeleteSecret(PeerSessionsSecretKey);
            return;
        }

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (peerNodeId, session) in _peerSessions)
        {
            if (IsNodeRevoked(peerNodeId)) continue;
            if (session.ReadValidTokenForPersistence() is { } token) tokens[peerNodeId] = token;
        }

        if (tokens.Count == 0)
        {
            _settings.SecretStorage.DeleteSecret(PeerSessionsSecretKey);
            return;
        }

        var payload = new ConnectV3PersistedPeerSessions(_config.ScopeId, _config.NodeId, tokens);
        var json = JsonSerializer.Serialize(payload, ConnectV3JsonContext.Default.ConnectV3PersistedPeerSessions);
        _settings.SecretStorage.SetSecret(PeerSessionsSecretKey, json);
    }

    internal ConnectPeerSession GetPeerSession(ConnectV3ScopeConfiguration cfg, string peerNodeId)
    {
        lock (_gate)
        {
            if (_config?.ScopeId != cfg.ScopeId || _config.NodeId != cfg.NodeId
                || IsNodeRevoked(peerNodeId) || IsNodeRevoked(cfg.NodeId))
                throw new InvalidOperationException("Link membership changed.");
            // Node IDs are derived from the scope, origin and peer public key.
            if (!_peerSessions.TryGetValue(peerNodeId, out var session))
                _peerSessions.Add(peerNodeId, session = new ConnectPeerSession(_auth, onChanged: PersistPeerSessions));
            return session;
        }
    }

    private void RestartSignalingLoop()
    {
        lock (_gate) _cancelGeneration?.Invoke();
        if (_changed.CurrentCount == 0) _changed.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_policy.IsLinkEffectivelyEnabled)
        {
            Log.Info(() => "Link v3 background service suppressed by enterprise policy (zero outbound connections).");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            ConnectV3ScopeConfiguration? cfg;
            lock (_gate) cfg = _config;
            if (cfg is null)
            {
                try { await _changed.WaitAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }

            if (!_policy.EvaluateLinkServerUrl(cfg.ServerUrl).Allowed || !_policy.EvaluateLinkScope(cfg.ScopeId).Allowed)
            {
                lock (_gate)
                {
                    _signalingConnected = false;
                    _lastError = "Enrolled Link server or scope is blocked by organization policy.";
                }
                try { await _changed.WaitAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }

            using var genCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_gate) _cancelGeneration = () => { try { genCts.Cancel(); } catch (ObjectDisposedException) { } };

            try
            {
                await RunSignalingSessionAsync(cfg, genCts.Token);
            }
            catch (OperationCanceledException) when (genCts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _signalingConnected = false;
                    _lastError = ex.Message;
                    _reconnectAttempts++;
                }
                Log.Warn(() => $"Link v3 signaling ended: {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    _signalingConnected = false;
                }
                // Preserve healthy live P2P WebRTC tunnels across transient signaling WS reconnects;
                // tear down unauthenticated handshakes that can no longer finish signaling, and tear
                // everything down when this scope generation is shutting down or unenrolling.
                if (genCts.IsCancellationRequested)
                {
                    await CloseAllIncomingAsync();
                    await CloseAllOutgoingAsync();
                }
                else
                {
                    await CloseUnauthenticatedIncomingAsync();
                }
            }

            if (!genCts.IsCancellationRequested)
            {
                int attempts;
                lock (_gate) attempts = _reconnectAttempts;
                var delay = TimeSpan.FromMilliseconds(250 * (1 << Math.Clamp(attempts, 0, 4)));
                try { await Task.Delay(delay, genCts.Token); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private async Task RunSignalingSessionAsync(ConnectV3ScopeConfiguration cfg, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        var wsUrl = cfg.ServerUrl.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
            .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase) + "/ws/v3/node";
        // A sleeping adapter can leave TCP apparently open long after the route has gone.
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(new Uri(wsUrl), connect.Token);
        }

        await SendSocketJsonAsync(ws, new ConnectV3WsAuthMessage("auth", cfg.ScopeId, cfg.NodeId, cfg.NodeToken), ConnectV3JsonContext.Default.ConnectV3WsAuthMessage, ct);

        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sendSignal = async (bytes, sendCt) => await SendSocketBytesAsync(ws, bytes, sendCt).ConfigureAwait(false);
        lock (_gate)
        {
            _sendActiveSignal = sendSignal;
            _signalingConnected = true;
            _signalingConnectedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _lastError = null;
            _reconnectAttempts = 0;
        }

        await using var standby = new ConnectResponderStandby(_settings.SettingsDirectory, ct);
        standby.Prepare();
        await using var localLoopback = ConnectV3LocalLoopbackListener.TryStart(
            cfg.ServerUrl,
            (scopeId, peerNodeId, connId, localWs, localCt) => HandleLocalLoopbackConnectionAsync(cfg, scopeId, peerNodeId, connId, localWs, localCt),
            ct);
        var buffer = new byte[64 * 1024];
        try
        {
            await PublishPresenceAsync(ws, cfg, localLoopback?.Port, ct);
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (length >= buffer.Length)
                    {
                        var grown = new byte[Math.Min(256 * 1024, buffer.Length * 2)];
                        buffer.AsSpan(0, length).CopyTo(grown);
                        buffer = grown;
                    }
                    result = await ws.ReceiveAsync(buffer.AsMemory(length, buffer.Length - length), ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    length += result.Count;
                } while (!result.EndOfMessage);

                await HandleSignalingMessageAsync(ws, cfg, buffer.AsMemory(0, length), standby, ct);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_sendActiveSignal, sendSignal)) _sendActiveSignal = null;
            }
        }
    }

    private async Task PublishPresenceAsync(ClientWebSocket ws, ConnectV3ScopeConfiguration cfg, int? localPort, CancellationToken ct)
    {
        // Every scope member can read presence before signing into this host.
        // Session metadata belongs exclusively on the password-protected API.
        var metaKey = ConnectLinkCrypto.Decode(cfg.MetaKey, 64);
        try
        {
            var pqKem = ConnectV3Crypto.IsMlKem1024Supported ? ConnectV3Crypto.MlKem1024Alg : null;
            var summary = new ConnectV3PresenceSummary([], GetAppVersion(), OsLabel, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), pqKem, localPort);
            var json = JsonSerializer.SerializeToUtf8Bytes(summary, ConnectV3JsonContext.Default.ConnectV3PresenceSummary);
            var encrypted = ConnectV3Crypto.EncryptOpaque(metaKey, $"tlbx-link/v3/presence|{cfg.ServerUrl}|{cfg.ScopeId}|{cfg.NodeId}", json);
            await SendSocketJsonAsync(ws, new ConnectV3WsPresenceMessage("presence", encrypted), ConnectV3JsonContext.Default.ConnectV3WsPresenceMessage, ct);
        }
        finally { CryptographicOperations.ZeroMemory(metaKey); }
    }

    private async Task HandleSignalingMessageAsync(ClientWebSocket ws, ConnectV3ScopeConfiguration cfg, ReadOnlyMemory<byte> raw, ConnectResponderStandby standby, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String) return;
        var type = typeProp.GetString();

        switch (type)
        {
            case "error":
                var err = root.TryGetProperty("error", out var ep) ? ep.GetString() : "unknown_error";
                lock (_gate)
                {
                    if (_config?.ScopeId != cfg.ScopeId || _config.NodeId != cfg.NodeId) return;
                    _lastError = err == "unauthorized" ? "This box was revoked or its Link token is invalid." : $"Link error: {err}";
                    if (err == "unauthorized") ClearPeerSessionsLocked();
                }
                if (err == "unauthorized")
                {
                    // A host revoked while offline may be refused a new snapshot.
                    _peers.Clear();
                    NotifyScopePeersChanged();
                    await CloseAllIncomingAsync();
                    await CloseAllOutgoingAsync();
                }
                return;

            case "ready":
                await ApplyReadySnapshotAsync(cfg, root);
                standby.Prepare();
                return;

            case "peer_joined":
                if (root.TryGetProperty("peer", out var peerObj))
                {
                    UpsertVerifiedPeer(cfg, peerObj, _peers);
                    NotifyScopePeersChanged();
                }
                return;

            case "peer_presence":
                ApplyPeerPresence(cfg, root);
                return;

            case "peer_offline":
                if (root.TryGetProperty("nodeId", out var offId) && offId.GetString() is { } offlineNodeId
                    && _peers.TryGetValue(offlineNodeId, out var offlinePeer))
                {
                    offlinePeer.Online = false;
                    NotifyScopePeersChanged();
                }
                return;

            case "revocation":
                await ApplyRevocationBroadcastAsync(cfg, root);
                return;

            case "peer_connect":
                await HandlePeerConnectAsync(ws, cfg, root, standby, ct);
                return;

            case "connect_error":
                HandleConnectError(root);
                return;

            case "offer":
            case "answer":
            case "candidate":
            case "state":
            case "close":
                await RoutePeerSignalAsync(root, type!, ct);
                return;
        }
    }

    private async Task ApplyReadySnapshotAsync(ConnectV3ScopeConfiguration cfg, JsonElement root)
    {
        var scopePub = ConnectLinkCrypto.Decode(cfg.ScopePub, 128);
        if (root.TryGetProperty("revocationState", out var rs) && rs.ValueKind == JsonValueKind.String
            && root.TryGetProperty("revocationSig", out var rsig) && rsig.ValueKind == JsonValueKind.String)
        {
            var verified = ConnectV3Crypto.VerifyRevocationState(cfg.ServerUrl, cfg.ScopeId, scopePub, rs.GetString()!, rsig.GetString()!);
            if (verified is not null) await ApplyRevocationsAsync(cfg, verified);
        }

        // Readers must see either the previous verified membership or its complete
        // replacement. An intermediate empty set looks like mass revocation.
        if (!root.TryGetProperty("peers", out var peersEl) || peersEl.ValueKind != JsonValueKind.Array) return;
        var next = new ConcurrentDictionary<string, PeerState>(StringComparer.Ordinal);
        using var enumerator = peersEl.EnumerateArray();
        while (enumerator.MoveNext()) UpsertVerifiedPeer(cfg, enumerator.Current, next);
        lock (_gate)
        {
            if (_config?.NodeId != cfg.NodeId || _config.ScopeId != cfg.ScopeId || IsNodeRevoked(cfg.NodeId)) return;
            _peers = next;
        }
        NotifyScopePeersChanged();
    }

    private void UpsertVerifiedPeer(ConnectV3ScopeConfiguration cfg, JsonElement p, ConcurrentDictionary<string, PeerState> peers)
    {
        var nodeId = p.TryGetProperty("nodeId", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrEmpty(nodeId) || nodeId == cfg.NodeId) return;

        var kind = p.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? "box" : "box";
        var nodePub = p.TryGetProperty("nodePub", out var pubEl) ? pubEl.GetString() ?? "" : "";
        var grant = p.TryGetProperty("grant", out var gEl) ? gEl.GetString() ?? "" : "";
        var grantSig = p.TryGetProperty("grantSig", out var gsEl) ? gsEl.GetString() ?? "" : "";
        var joinProof = p.TryGetProperty("joinProof", out var jpEl) ? jpEl.GetString() ?? "" : "";
        var joinSig = p.TryGetProperty("joinSig", out var jsEl) ? jsEl.GetString() ?? "" : "";
        var online = p.TryGetProperty("online", out var onEl) && onEl.ValueKind == JsonValueKind.True;

        var scopePub = ConnectLinkCrypto.Decode(cfg.ScopePub, 128);
        var certOk = ConnectV3Crypto.VerifyPeerCertificateChain(cfg.ServerUrl, cfg.ScopeId, scopePub, nodeId, kind, nodePub, grant, grantSig, joinProof, joinSig);
        var revoked = IsNodeRevoked(nodeId);

        var name = nodeId[..8];
        string? os = null;
        string? version = null;
        if (p.TryGetProperty("record", out var recEl) && recEl.ValueKind == JsonValueKind.String)
            TryDecryptNodeRecord(cfg, nodeId, recEl.GetString()!, out name, out os, out version);

        var state = peers.AddOrUpdate(
            nodeId,
            _ => new PeerState(nodeId, kind, nodePub, name, certOk, revoked, online, os, version),
            (_, existing) =>
            {
                existing.Name = name;
                existing.CertVerified = certOk;
                existing.Revoked = revoked;
                existing.Online = online;
                existing.Os = os ?? existing.Os;
                existing.Version = version ?? existing.Version;
                if (online) existing.LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return existing;
            });

        if (p.TryGetProperty("presence", out var presEl) && presEl.ValueKind == JsonValueKind.String)
            TryApplyPresenceCipher(cfg, state, presEl.GetString()!);
    }

    private void ApplyPeerPresence(ConnectV3ScopeConfiguration cfg, JsonElement root)
    {
        var nodeId = root.TryGetProperty("nodeId", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrEmpty(nodeId) || !_peers.TryGetValue(nodeId, out var peer)) return;
        var wasOnline = peer.Online;
        peer.Online = !root.TryGetProperty("online", out var onEl) || onEl.ValueKind == JsonValueKind.True;
        peer.LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (root.TryGetProperty("record", out var recEl) && recEl.ValueKind == JsonValueKind.String)
        {
            if (TryDecryptNodeRecord(cfg, nodeId, recEl.GetString()!, out var name, out var os, out var ver))
            {
                peer.Name = name;
                peer.Os = os ?? peer.Os;
                peer.Version = ver ?? peer.Version;
            }
        }
        if (root.TryGetProperty("payload", out var payEl) && payEl.ValueKind == JsonValueKind.String)
            TryApplyPresenceCipher(cfg, peer, payEl.GetString()!);
        if (wasOnline != peer.Online) NotifyScopePeersChanged();
    }

    private bool TryDecryptNodeRecord(ConnectV3ScopeConfiguration cfg, string nodeId, string recordB64, out string name, out string? os, out string? version)
    {
        name = nodeId[..8];
        os = null;
        version = null;
        var metaKey = ConnectLinkCrypto.Decode(cfg.MetaKey, 64);
        try
        {
            var pt = ConnectV3Crypto.DecryptOpaque(metaKey, $"tlbx-link/v3/record|{cfg.ServerUrl}|{cfg.ScopeId}|{nodeId}", recordB64);
            var rec = JsonSerializer.Deserialize(pt, ConnectV3JsonContext.Default.ConnectV3NodeRecord);
            if (rec is not null && !string.IsNullOrWhiteSpace(rec.Name))
            {
                name = rec.Name;
                os = rec.Os;
                version = rec.Version;
                return true;
            }
            return false;
        }
        catch (Exception) { return false; }
        finally { CryptographicOperations.ZeroMemory(metaKey); }
    }

    private void TryApplyPresenceCipher(ConnectV3ScopeConfiguration cfg, PeerState peer, string payloadB64)
    {
        var metaKey = ConnectLinkCrypto.Decode(cfg.MetaKey, 64);
        try
        {
            var pt = ConnectV3Crypto.DecryptOpaque(metaKey, $"tlbx-link/v3/presence|{cfg.ServerUrl}|{cfg.ScopeId}|{peer.NodeId}", payloadB64);
            var summary = JsonSerializer.Deserialize(pt, ConnectV3JsonContext.Default.ConnectV3PresenceSummary);
            if (summary is not null)
            {
                peer.SessionCount = summary.Sessions?.Length ?? 0;
                peer.NeedsAttention = summary.Sessions?.Any(s => s.NeedsAttention) == true;
                peer.Version = summary.Version ?? peer.Version;
                peer.Os = summary.Os ?? peer.Os;
            }
        }
        catch (Exception) { }
        finally { CryptographicOperations.ZeroMemory(metaKey); }
    }

    private async Task ApplyRevocationBroadcastAsync(ConnectV3ScopeConfiguration cfg, JsonElement root)
    {
        if (!root.TryGetProperty("state", out var stEl) || stEl.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("sig", out var sigEl) || sigEl.ValueKind != JsonValueKind.String)
            return;
        var scopePub = ConnectLinkCrypto.Decode(cfg.ScopePub, 128);
        var verified = ConnectV3Crypto.VerifyRevocationState(cfg.ServerUrl, cfg.ScopeId, scopePub, stEl.GetString()!, sigEl.GetString()!);
        if (verified is not null) await ApplyRevocationsAsync(cfg, verified);
    }

    private async Task ApplyRevocationsAsync(ConnectV3ScopeConfiguration cfg, ConnectV3RevocationState verified)
    {
        lock (_gate)
        {
            if (_config?.ScopeId != cfg.ScopeId || _config.NodeId != cfg.NodeId || verified.Epoch <= _config.Epoch) return;
            SaveConfigurationLocked(_config with { Epoch = verified.Epoch, RevokedNodeIds = verified.RevokedNodeIds });
        }

        var revokedSet = new HashSet<string>(verified.RevokedNodeIds, StringComparer.Ordinal);
        foreach (var id in revokedSet)
        {
            if (_peers.TryGetValue(id, out var p))
            {
                p.Revoked = true;
                p.Online = false;
            }
        }

        // A revocation missed during signaling downtime must also close a
        // surviving WebRTC connection when the signed snapshot arrives.
        if (revokedSet.Contains(cfg.NodeId))
        {
            lock (_gate) ClearPeerSessionsLocked();
            _peers.Clear();
            NotifyScopePeersChanged();
            await CloseAllIncomingAsync();
            await CloseAllOutgoingAsync();
            return;
        }
        NotifyScopePeersChanged();
        foreach (var kv in _outgoingByConnId.ToArray())
        {
            if (revokedSet.Contains(kv.Value.PeerNodeId)) await RemoveOutgoingAsync(kv.Key);
        }
        foreach (var kv in _incoming.ToArray())
        {
            if (revokedSet.Contains(kv.Value.PeerNodeId))
                await RemoveIncomingAsync(kv.Key);
        }
        await _resumable.EndPeersAsync(revokedSet.Contains);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership transfers to IncomingTunnelOwner or is disposed in catch.")]
    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "Ownership transfers to IncomingTunnelOwner or is disposed in catch.")]
    private async Task HandlePeerConnectAsync(ClientWebSocket ws, ConnectV3ScopeConfiguration cfg, JsonElement root, ConnectResponderStandby standby, CancellationToken ct)
    {
        var role = root.TryGetProperty("role", out var rEl) ? rEl.GetString() : null;
        if (role == "initiator")
        {
            await HandleInitiatorPeerConnectAsync(ws, cfg, root, ct);
            return;
        }
        if (role != "responder") return;

        var connId = root.TryGetProperty("connectionId", out var cEl) ? cEl.GetString() : null;
        var peerNodeId = root.TryGetProperty("peerNodeId", out var pEl) ? pEl.GetString() : null;
        if (string.IsNullOrEmpty(connId) || string.IsNullOrEmpty(peerNodeId)) return;

        if (!_peers.TryGetValue(peerNodeId, out var peer)
            || !peer.CertVerified
            || peer.Revoked
            || IsNodeRevoked(peerNodeId) || IsNodeRevoked(cfg.NodeId))
        {
            await SendSocketJsonAsync(ws, new ConnectV3WsCloseMessage("close", connId), ConnectV3JsonContext.Default.ConnectV3WsCloseMessage, ct);
            return;
        }

        if (!_incomingGate.TryReserve(peerNodeId, connId, DateTimeOffset.UtcNow, out var evictIds, out var rejectReason))
        {
            Log.Warn(() => $"[Link] Rejected WebRTC peer {peerNodeId[..Math.Min(8, peerNodeId.Length)]}: {rejectReason}");
            await SendSocketJsonAsync(ws, new ConnectV3WsCloseMessage("close", connId), ConnectV3JsonContext.Default.ConnectV3WsCloseMessage, ct);
            return;
        }

        foreach (var oldId in evictIds)
        {
            await RemoveIncomingAsync(oldId);
        }

        var iceServers = root.TryGetProperty("iceServers", out var iceEl)
            ? JsonSerializer.Deserialize(iceEl.GetRawText(), ConnectJsonContext.Default.ConnectIceServerArray) ?? []
            : [];
        var relayOnly = root.TryGetProperty("relayOnly", out var roEl) && roEl.ValueKind == JsonValueKind.True;

        var nodePrivD = ConnectLinkCrypto.Decode(cfg.NodePrivD, 64);
        var nodePub = ConnectLinkCrypto.Decode(cfg.NodePub, 128);
        var peerPub = ConnectLinkCrypto.Decode(peer.PublicKey, 128);
        var metaKey = ConnectLinkCrypto.Decode(cfg.MetaKey, 64);
        var scopePqPsk = ConnectV3Crypto.DeriveScopePqPsk(metaKey, cfg.ServerUrl, cfg.ScopeId);
        CryptographicOperations.ZeroMemory(metaKey);
        var identity = ConnectV3Crypto.ImportP256Private(nodePrivD, nodePub);
        CryptographicOperations.ZeroMemory(nodePrivD);

        var auth = new ConnectV3PeerAuthentication(cfg.ScopeId, connId, cfg.NodeId, peerNodeId, peerPub, scopePqPsk, identity, isInitiator: false);
        CryptographicOperations.ZeroMemory(scopePqPsk);
        var signalCfg = new ConnectSignal { Type = "connect", ConnectionId = connId, IceServers = iceServers, RelayOnly = relayOnly };

        ConnectWebRtcTransport? transport = null;
        ConnectTunnel? tunnel = null;
        CancellationTokenSource? handshakeDeadline = null;
        var owned = false;
        var excludedHostIps = NetworkInterfaceFilter.GetExcludedVirtualAddresses();
        try
        {
            handshakeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var deadlineToken = handshakeDeadline.Token;
            transport = await ConnectWebRtcTransport.CreateAsync(
                _settings.SettingsDirectory,
                signalCfg,
                onSignal: async sig =>
                {
                    if (sig.Type == "candidate" && NetworkInterfaceFilter.ShouldFilterLocalIceCandidate(sig.Candidate, excludedHostIps))
                    {
                        return;
                    }
                    if (sig.Type == "answer" && !string.IsNullOrEmpty(sig.Sdp)) auth.SetAnswer(sig.Sdp);
                    await SendSocketJsonAsync(ws, new ConnectV3WsSignalMessage(
                        sig.Type,
                        connId,
                        sig.Sdp,
                        sig.Candidate,
                        sig.SdpMid,
                        sig.SdpMLineIndex,
                        sig.State), ConnectV3JsonContext.Default.ConnectV3WsSignalMessage, ct);
                },
                onFrame: async frame =>
                {
                    if (tunnel is null) return;
                    await tunnel.ReceiveFrameAsync(auth.OpenIncoming(frame));
                    if (auth.Authenticated)
                    {
                        _incomingGate.MarkAuthenticated(connId);
                        CancelAuthDeadlineSafely(handshakeDeadline);
                    }
                },
                onOpen: () => tunnel is not null ? tunnel.BeginAuthenticationAsync() : Task.CompletedTask,
                onFailure: () => { _ = RemoveIncomingAsync(connId); },
                ct, peer.Kind == "browser" ? standby : null);

            tunnel = new ConnectTunnel(
                _binding,
                _previewOrigin,
                _previewRegistry,
                GetPeerSession(cfg, peerNodeId),
                _loopbackHttp,
                send: (frame, token) => transport.SendAsync(auth.SealOutgoing(frame), token),
                peer: auth,
                ct: ct,
                sendBulk: (frame, token) => transport.SendBulkAsync(auth.SealBulk(frame), token),
                bulkOpen: () => transport.BulkOpen,
                onSignedIn: peer.Kind == "browser" ? standby.Prepare : null,
                claimResumable: token => _resumable.Claim(peerNodeId, token),
                registerResumable: created => _resumable.Register(peerNodeId, created),
                onDetached: _resumable.Detached,
                onEnded: token => _ = _resumable.EndAsync(token));

            var owner = new IncomingTunnelOwner(peerNodeId, transport, transport, tunnel, auth, identity, handshakeDeadline);
            if (!_incoming.TryAdd(connId, owner))
            {
                await owner.DisposeAsync();
                _incomingGate.Release(connId);
                return;
            }
            owned = true;
            ArmIncomingHandshakeDeadline(connId, auth, WebRtcHandshakeTimeout, deadlineToken);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Link v3 incoming peer {peerNodeId[..8]} failed: {ex.Message}");
            if (!owned)
            {
                _incomingGate.Release(connId);
                CancelAndDisposeCtsSafely(handshakeDeadline);
                if (tunnel is not null) await tunnel.DisposeAsync();
                if (transport is not null) await transport.DisposeAsync();
                auth.Dispose();
                identity.Dispose();
            }
            await SendSocketJsonAsync(ws, new ConnectV3WsCloseMessage("close", connId), ConnectV3JsonContext.Default.ConnectV3WsCloseMessage, ct);
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership transfers to IncomingTunnelOwner or is disposed in finally.")]
    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "Ownership transfers to IncomingTunnelOwner or is disposed in finally.")]
    private async Task HandleLocalLoopbackConnectionAsync(
        ConnectV3ScopeConfiguration cfg,
        string scopeId,
        string peerNodeId,
        string connId,
        WebSocket socket,
        CancellationToken ct)
    {
        if (!string.Equals(scopeId, cfg.ScopeId, StringComparison.Ordinal)
            || !_peers.TryGetValue(peerNodeId, out var peer)
            || !peer.CertVerified
            || peer.Revoked
            || IsNodeRevoked(peerNodeId) || IsNodeRevoked(cfg.NodeId))
        {
            return;
        }

        if (!_incomingGate.TryReserve(peerNodeId, connId, DateTimeOffset.UtcNow, out var evictIds, out _))
        {
            return;
        }

        foreach (var oldId in evictIds)
        {
            await RemoveIncomingAsync(oldId);
        }

        var nodePrivD = ConnectLinkCrypto.Decode(cfg.NodePrivD, 64);
        var nodePub = ConnectLinkCrypto.Decode(cfg.NodePub, 128);
        var peerPub = ConnectLinkCrypto.Decode(peer.PublicKey, 128);
        var metaKey = ConnectLinkCrypto.Decode(cfg.MetaKey, 64);
        var scopePqPsk = ConnectV3Crypto.DeriveScopePqPsk(metaKey, cfg.ServerUrl, cfg.ScopeId);
        CryptographicOperations.ZeroMemory(metaKey);
        var identity = ConnectV3Crypto.ImportP256Private(nodePrivD, nodePub);
        CryptographicOperations.ZeroMemory(nodePrivD);

        var auth = new ConnectV3PeerAuthentication(cfg.ScopeId, connId, cfg.NodeId, peerNodeId, peerPub, scopePqPsk, identity, isInitiator: false);
        CryptographicOperations.ZeroMemory(scopePqPsk);
        auth.SetLoopbackTransport();

        var transport = new ConnectLoopbackTransport(socket);
        ConnectTunnel? tunnel = null;
        var authDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadlineToken = authDeadline.Token;
        var registered = false;
        try
        {
            tunnel = new ConnectTunnel(
                _binding,
                _previewOrigin,
                _previewRegistry,
                GetPeerSession(cfg, peerNodeId),
                _loopbackHttp,
                send: (frame, token) => transport.SendAsync(auth.SealOutgoing(frame), token),
                peer: auth,
                ct: ct,
                claimResumable: token => _resumable.Claim(peerNodeId, token),
                registerResumable: created => _resumable.Register(peerNodeId, created),
                onDetached: _resumable.Detached,
                onEnded: token => _ = _resumable.EndAsync(token));

            var owner = new IncomingTunnelOwner(peerNodeId, transport, webRtcTransport: null, tunnel, auth, identity, authDeadline);
            if (!_incoming.TryAdd(connId, owner))
            {
                await owner.DisposeAsync();
                _incomingGate.Release(connId);
                return;
            }
            registered = true;

            await tunnel.BeginAuthenticationAsync();
            ArmIncomingHandshakeDeadline(connId, auth, LoopbackHandshakeTimeout, deadlineToken);

            await transport.ReceiveLoopAsync(
                async frame =>
                {
                    await tunnel.ReceiveFrameAsync(auth.OpenIncoming(frame));
                    if (auth.Authenticated)
                    {
                        _incomingGate.MarkAuthenticated(connId);
                        CancelAuthDeadlineSafely(authDeadline);
                    }
                },
                ct);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
        {
            Log.Info(() => $"[Link] Loopback peer {peerNodeId[..8]} closed: {ex.Message}");
        }
        finally
        {
            if (registered)
            {
                await RemoveIncomingAsync(connId);
            }
            else
            {
                _incomingGate.Release(connId);
                CancelAndDisposeCtsSafely(authDeadline);
                if (tunnel is not null) await tunnel.DisposeAsync();
                await transport.DisposeAsync();
                auth.Dispose();
                identity.Dispose();
            }
        }
    }

    private void ArmIncomingHandshakeDeadline(string connId, ConnectV3PeerAuthentication auth, TimeSpan timeout, CancellationToken deadlineToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeout, deadlineToken).ConfigureAwait(false);
                if (!auth.Authenticated)
                {
                    Log.Info(() => string.Create(CultureInfo.InvariantCulture, $"[Link] Evicting unauthenticated incoming tunnel {connId[..Math.Min(8, connId.Length)]} after {timeout.TotalSeconds:0}s handshake timeout."));
                    await RemoveIncomingAsync(connId).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Expected once authenticated or disposed.
            }
        }, CancellationToken.None);
    }

    private static void CancelAuthDeadlineSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected", Justification = "Helper disposes caller-owned handshake deadline CTS.")]
    private static void CancelAndDisposeCtsSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private async Task RoutePeerSignalAsync(JsonElement root, string type, CancellationToken ct)
    {
        var connId = root.TryGetProperty("connectionId", out var cEl) ? cEl.GetString() : null;
        if (string.IsNullOrEmpty(connId)) return;

        if (type == "state")
        {
            var st = root.TryGetProperty("state", out var stEl) ? stEl.GetString() : null;
            if (st is "failed" or "closed" or "authentication-timeout")
            {
                if (_outgoingByConnId.ContainsKey(connId)) await RemoveOutgoingAsync(connId);
                else if (_incoming.ContainsKey(connId)) await RemoveIncomingAsync(connId);
            }
            return;
        }

        if (_outgoingByConnId.TryGetValue(connId, out var outOwner))
        {
            if (type == "close")
            {
                await RemoveOutgoingAsync(connId);
                return;
            }
            var outSignal = ParseSignal(root, type, connId);
            if (type == "answer" && !string.IsNullOrEmpty(outSignal.Sdp))
                outOwner.Auth.SetAnswer(outSignal.Sdp);
            await outOwner.Transport.ApplySignalAsync(outSignal, ct);
            return;
        }

        if (!_incoming.TryGetValue(connId, out var owner)) return;

        if (type == "close")
        {
            await RemoveIncomingAsync(connId);
            return;
        }

        var signal = ParseSignal(root, type, connId);
        if (type == "offer" && !string.IsNullOrEmpty(signal.Sdp))
            owner.Auth.SetOffer(signal.Sdp);

        if (owner.WebRtcTransport is null) return;
        await owner.WebRtcTransport.ApplySignalAsync(signal, ct);
    }

    private static ConnectSignal ParseSignal(JsonElement root, string type, string connId) => new()
    {
        Type = type,
        ConnectionId = connId,
        Sdp = root.TryGetProperty("sdp", out var sdpEl) ? sdpEl.GetString() : null,
        Candidate = root.TryGetProperty("candidate", out var candEl) ? candEl.GetString() : null,
        SdpMid = root.TryGetProperty("sdpMid", out var midEl) ? midEl.GetString() : null,
        SdpMLineIndex = root.TryGetProperty("sdpMLineIndex", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number ? idxEl.GetInt32() : null,
        State = root.TryGetProperty("state", out var stEl) ? stEl.GetString() : null
    };

    public event Action? ScopePeersChanged;

    private void NotifyScopePeersChanged()
    {
        try
        {
            ScopePeersChanged?.Invoke();
        }
        catch
        {
            // Never let subscriber exceptions break signaling loop.
        }
    }

    public ConnectV3PeersResponse GetScopeBoxPeers()
    {
        ConnectV3ScopeConfiguration? cfg;
        lock (_gate) cfg = _config;
        if (cfg is null || IsNodeRevoked(cfg.NodeId))
        {
            return new ConnectV3PeersResponse(false, null, null, [], LocalOs: OsLabel);
        }

        var serverBase = cfg.ServerUrl.TrimEnd('/');
        var peers = _peers.Values
            .Where(static p => string.Equals(p.Kind, "box", StringComparison.Ordinal) && p.CertVerified && !p.Revoked)
            .OrderByDescending(static p => p.Online)
            .ThenBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ConnectV3PeerInfo(
                p.NodeId,
                p.Name,
                p.Os,
                p.Version,
                p.Online,
                p.SessionCount,
                p.NeedsAttention,
                _outgoingByPeer.TryGetValue(p.NodeId, out var t) && t.Tunnel.IsAuthenticated,
                $"{serverBase}/{Uri.EscapeDataString(p.Name)}", t?.Tunnel.RequiresLogin))
            .ToArray();

        return new ConnectV3PeersResponse(true, cfg.ScopeName, cfg.ServerUrl, peers, cfg.BoxName, OsLabel);
    }

    public async Task<ConnectV3PeerProxyResponse> SendPeerHttpAsync(
        string peerNameOrId,
        string method,
        string path,
        string? contentType,
        string? body,
        CancellationToken ct)
    {
        var bodyBytes = string.IsNullOrEmpty(body) ? null : Encoding.UTF8.GetBytes(body);
        var (res, peerNodeId, peerName, _) = await SendPeerHttpRawAsync(
            peerNameOrId, method, path, contentType, bodyBytes, ct).ConfigureAwait(false);
        res.Headers.TryGetValue("Content-Type", out var resCt);
        return new ConnectV3PeerProxyResponse
        {
            PeerNodeId = peerNodeId,
            PeerName = peerName,
            Status = res.Status,
            ContentType = resCt,
            Body = Encoding.UTF8.GetString(res.Body)
        };
    }

    internal async Task<(ConnectOutgoingHttpResult Result, string PeerNodeId, string PeerName, string? PeerOs)> SendPeerHttpRawAsync(
        string peerNameOrId,
        string method,
        string path,
        string? contentType,
        byte[]? bodyBytes,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        if (string.IsNullOrWhiteSpace(peerNameOrId))
            throw new ArgumentException("peer is required (box name such as 'jomacneo' or 32-hex nodeId).");
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal))
            throw new ArgumentException("path must start with '/' (e.g. '/api/sessions').");

        var peer = ResolveBoxPeer(peerNameOrId);
        var effectiveContentType = !string.IsNullOrWhiteSpace(contentType)
            ? contentType
            : (bodyBytes is { Length: > 0 } ? "application/json" : null);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var owner = await GetOrConnectOutgoingAsync(peer, ct).ConfigureAwait(false);
            try
            {
                var res = await owner.Tunnel.SendHttpAsync(method, path, effectiveContentType, bodyBytes, ct, extraHeaders).ConfigureAwait(false);
                return (res, peer.NodeId, peer.Name, peer.Os);
            }
            // Delivery of a write may already have succeeded before its response
            // was lost. Never silently duplicate an input, prompt or login.
            catch (Exception) when (attempt == 0 && method is "GET" or "HEAD" && !ct.IsCancellationRequested)
            {
                await RemoveOutgoingAsync(owner.ConnectionId).ConfigureAwait(false);
            }
        }

        throw new IOException($"Failed to send tunneled HTTP request to peer '{peer.Name}'.");
    }

    internal async Task StreamPeerHttpAsync(
        string peerNameOrId,
        string method,
        string path,
        string? contentType,
        byte[]? bodyBytes,
        string? rangeHeader,
        Func<int, Dictionary<string, string>, Task> onHead,
        Func<ReadOnlyMemory<byte>, Task> onChunk,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(peerNameOrId))
            throw new ArgumentException("peer is required (box name such as 'jomacneo' or 32-hex nodeId).");
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal))
            throw new ArgumentException("path must start with '/' (e.g. '/api/sessions').");

        var peer = ResolveBoxPeer(peerNameOrId);
        var effectiveContentType = !string.IsNullOrWhiteSpace(contentType)
            ? contentType
            : (bodyBytes is { Length: > 0 } ? "application/json" : null);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var owner = await GetOrConnectOutgoingAsync(peer, ct).ConfigureAwait(false);
            var headStarted = false;
            try
            {
                await owner.Tunnel.SendHttpStreamAsync(
                    method,
                    path,
                    effectiveContentType,
                    bodyBytes,
                    rangeHeader,
                    async (status, headers) =>
                    {
                        headStarted = true;
                        await onHead(status, headers).ConfigureAwait(false);
                    },
                    onChunk,
                    ct).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (attempt == 0 && method is "GET" or "HEAD" && !headStarted && !ct.IsCancellationRequested)
            {
                await RemoveOutgoingAsync(owner.ConnectionId).ConfigureAwait(false);
            }
        }

        throw new IOException($"Failed to stream tunneled HTTP request to peer '{peer.Name}'.");
    }

    public async Task<ConnectOutgoingWebSocket> OpenPeerWebSocketAsync(
        string peerNameOrId,
        string path,
        string[]? protocols,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(peerNameOrId))
            throw new ArgumentException("peer is required.");
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal))
            throw new ArgumentException("path must start with '/'.");

        var peer = ResolveBoxPeer(peerNameOrId);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var owner = await GetOrConnectOutgoingAsync(peer, ct).ConfigureAwait(false);
            try
            {
                return await owner.Tunnel.OpenWebSocketAsync(path, protocols, ct).ConfigureAwait(false);
            }
            catch (Exception) when (attempt == 0 && owner.Tunnel.RequiresLogin != true && !ct.IsCancellationRequested)
            {
                await RemoveOutgoingAsync(owner.ConnectionId).ConfigureAwait(false);
            }
        }

        throw new IOException($"Failed to open tunneled WebSocket '{path}' to peer '{peer.Name}'.");
    }

    private PeerState ResolveBoxPeer(string peerNameOrId)
    {
        var query = peerNameOrId.Trim();
        // An explicit ID (in particular the target of a login) can never
        // fall back to a different machine with a matching display name.
        var id = query.ToLowerInvariant();
        var match = ConnectLinkCrypto.IsDeviceId(id)
            ? _peers.GetValueOrDefault(id)
            : _peers.Values.FirstOrDefault(p => p.Kind == "box"
                && string.Equals(p.Name, query, StringComparison.OrdinalIgnoreCase));

        if (match is null || match.Kind != "box")
            throw new ArgumentException($"Peer box '{peerNameOrId}' was not found in the current Link v3 scope.");
        if (!match.CertVerified || match.Revoked || IsNodeRevoked(match.NodeId))
            throw new InvalidOperationException($"Peer box '{match.Name}' is not certificate-verified or has been revoked.");
        if (!match.Online)
            throw new InvalidOperationException($"Peer box '{match.Name}' is currently offline.");
        return match;
    }

    private async Task<OutgoingTunnelOwner> GetOrConnectOutgoingAsync(PeerState peer, CancellationToken ct)
    {
        if (_outgoingByPeer.TryGetValue(peer.NodeId, out var existing))
        {
            return existing;
        }

        var connectGate = _outgoingConnectGates.GetOrAdd(peer.NodeId, static _ => new SemaphoreSlim(1, 1));
        await connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_outgoingByPeer.TryGetValue(peer.NodeId, out existing))
            {
                return existing;
            }

            Func<ReadOnlyMemory<byte>, CancellationToken, Task>? sendSignal;
            lock (_gate) sendSignal = _sendActiveSignal;
            if (sendSignal is null)
            {
                throw new InvalidOperationException("Link v3 signaling is not connected.");
            }

            var reqId = Guid.NewGuid().ToString("N")[..16];
            var tcs = new TaskCompletionSource<OutgoingTunnelOwner>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingOutgoing[reqId] = tcs;
            try
            {
                var msgBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new ConnectV3WsConnectPeerMessage("connect_peer", reqId, peer.NodeId),
                    ConnectV3JsonContext.Default.ConnectV3WsConnectPeerMessage);
                await sendSignal(msgBytes, ct).ConfigureAwait(false);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
                var owner = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                await owner.Tunnel.WaitForAuthenticatedAsync(timeoutCts.Token).ConfigureAwait(false);
                return owner;
            }
            finally
            {
                _pendingOutgoing.TryRemove(reqId, out _);
            }
        }
        finally
        {
            connectGate.Release();
        }
    }

    private void HandleConnectError(JsonElement root)
    {
        var reqId = root.TryGetProperty("requestId", out var rEl) ? rEl.GetString() : null;
        var err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() : "connect_error";
        if (!string.IsNullOrEmpty(reqId) && _pendingOutgoing.TryRemove(reqId, out var tcs))
        {
            tcs.TrySetException(new InvalidOperationException($"Link v3 peer connection failed: {err}"));
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership transfers to OutgoingTunnelOwner or is disposed in catch.")]
    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "Ownership transfers to OutgoingTunnelOwner or is disposed in catch.")]
    private async Task HandleInitiatorPeerConnectAsync(ClientWebSocket ws, ConnectV3ScopeConfiguration cfg, JsonElement root, CancellationToken ct)
    {
        var reqId = root.TryGetProperty("requestId", out var rEl) ? rEl.GetString() : null;
        var connId = root.TryGetProperty("connectionId", out var cEl) ? cEl.GetString() : null;
        var peerNodeId = root.TryGetProperty("peerNodeId", out var pEl) ? pEl.GetString() : null;
        if (string.IsNullOrEmpty(connId) || string.IsNullOrEmpty(peerNodeId)) return;

        if (!_peers.TryGetValue(peerNodeId, out var peer) || !peer.CertVerified || peer.Revoked || IsNodeRevoked(peerNodeId))
        {
            if (!string.IsNullOrEmpty(reqId) && _pendingOutgoing.TryRemove(reqId, out var rej))
                rej.TrySetException(new InvalidOperationException("Peer is unverified or revoked."));
            await SendSocketJsonAsync(ws, new ConnectV3WsCloseMessage("close", connId), ConnectV3JsonContext.Default.ConnectV3WsCloseMessage, ct);
            return;
        }

        var iceServers = root.TryGetProperty("iceServers", out var iceEl)
            ? JsonSerializer.Deserialize(iceEl.GetRawText(), ConnectJsonContext.Default.ConnectIceServerArray) ?? []
            : [];
        var relayOnly = root.TryGetProperty("relayOnly", out var roEl) && roEl.ValueKind == JsonValueKind.True;

        var nodePrivD = ConnectLinkCrypto.Decode(cfg.NodePrivD, 64);
        var nodePub = ConnectLinkCrypto.Decode(cfg.NodePub, 128);
        var peerPub = ConnectLinkCrypto.Decode(peer.PublicKey, 128);
        var metaKey = ConnectLinkCrypto.Decode(cfg.MetaKey, 64);
        var scopePqPsk = ConnectV3Crypto.DeriveScopePqPsk(metaKey, cfg.ServerUrl, cfg.ScopeId);
        CryptographicOperations.ZeroMemory(metaKey);
        var identity = ConnectV3Crypto.ImportP256Private(nodePrivD, nodePub);
        CryptographicOperations.ZeroMemory(nodePrivD);

        var auth = new ConnectV3PeerAuthentication(cfg.ScopeId, connId, cfg.NodeId, peerNodeId, peerPub, scopePqPsk, identity, isInitiator: true);
        CryptographicOperations.ZeroMemory(scopePqPsk);
        var signalCfg = new ConnectSignal { Type = "connect", ConnectionId = connId, IceServers = iceServers, RelayOnly = relayOnly, IsInitiator = true };

        ConnectWebRtcTransport? transport = null;
        ConnectOutgoingTunnel? tunnel = null;
        try
        {
            transport = await ConnectWebRtcTransport.CreateAsync(
                _settings.SettingsDirectory,
                signalCfg,
                onSignal: async sig =>
                {
                    if (sig.Type == "offer" && !string.IsNullOrEmpty(sig.Sdp)) auth.SetOffer(sig.Sdp);
                    await SendSocketJsonAsync(ws, new ConnectV3WsSignalMessage(
                        sig.Type,
                        connId,
                        sig.Sdp,
                        sig.Candidate,
                        sig.SdpMid,
                        sig.SdpMLineIndex,
                        sig.State), ConnectV3JsonContext.Default.ConnectV3WsSignalMessage, ct);
                },
                onFrame: frame => tunnel is not null ? tunnel.ReceiveFrameAsync(auth.OpenIncoming(frame)) : Task.CompletedTask,
                onOpen: () =>
                {
                    if (tunnel is not null) _ = WatchAuthenticationAsync(connId, tunnel, ct);
                    return Task.CompletedTask;
                },
                onFailure: () => { _ = RemoveOutgoingAsync(connId); },
                ct);

            tunnel = new ConnectOutgoingTunnel(
                send: (frame, token) => transport.SendAsync(auth.SealOutgoing(frame), token),
                sendPlaintext: (frame, token) => transport.SendAsync(frame, token),
                peer: auth,
                ct: ct,
                onLoginChanged: NotifyScopePeersChanged);

            var owner = new OutgoingTunnelOwner(connId, peerNodeId, transport, tunnel, auth, identity);
            _outgoingByConnId[connId] = owner;
            // Do not let a late response to an expired attempt replace a new transport.
            if (string.IsNullOrEmpty(reqId) || !_pendingOutgoing.TryRemove(reqId, out var tcs))
            {
                await RemoveOutgoingAsync(connId);
                return;
            }
            if (!_outgoingByPeer.TryAdd(peerNodeId, owner))
            {
                tcs.TrySetException(new IOException("Peer connection superseded."));
                await RemoveOutgoingAsync(connId);
                return;
            }
            tcs.TrySetResult(owner);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Link v3 outgoing peer {peerNodeId[..8]} failed: {ex.Message}");
            if (tunnel is not null) await tunnel.DisposeAsync();
            if (transport is not null) await transport.DisposeAsync();
            auth.Dispose();
            identity.Dispose();
            if (!string.IsNullOrEmpty(reqId) && _pendingOutgoing.TryRemove(reqId, out var tcs))
                tcs.TrySetException(ex);
            await SendSocketJsonAsync(ws, new ConnectV3WsCloseMessage("close", connId), ConnectV3JsonContext.Default.ConnectV3WsCloseMessage, ct);
        }
    }

    private async Task WatchAuthenticationAsync(string connectionId, ConnectOutgoingTunnel tunnel, CancellationToken ct)
    {
        // Start after ICE/TURN has opened the channel. A lost challenge can
        // otherwise strand all callers behind an unauthenticated transport.
        try
        {
            await tunnel.WaitForAuthenticatedAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            if (!tunnel.IsAuthenticated) await RemoveOutgoingAsync(connectionId).ConfigureAwait(false);
        }
    }

    // A caller timeout alone says nothing about a multiplexed connection.
    // Retire only a tunnel silent for the entire failed session-list probe.
    internal Task RecoverSilentPeerAsync(string nodeId, long probeStarted)
    {
        if (!_outgoingByPeer.TryGetValue(nodeId, out var owner) || owner.Tunnel.LastFrameTick > probeStarted)
            return Task.CompletedTask;
        return RemoveOutgoingAsync(owner.ConnectionId);
    }

    private async Task RemoveOutgoingAsync(string connId)
    {
        if (_outgoingByConnId.TryRemove(connId, out var owner))
        {
            if (_outgoingByPeer.TryRemove(new KeyValuePair<string, OutgoingTunnelOwner>(owner.PeerNodeId, owner)))
                NotifyScopePeersChanged();
            Func<ReadOnlyMemory<byte>, CancellationToken, Task>? sendSignal;
            lock (_gate) sendSignal = _sendActiveSignal;
            if (sendSignal is not null)
            {
                try
                {
                    var closeBytes = JsonSerializer.SerializeToUtf8Bytes(
                        new ConnectV3WsCloseMessage("close", connId),
                        ConnectV3JsonContext.Default.ConnectV3WsCloseMessage);
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await sendSignal(closeBytes, closeCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort broker slot release.
                }
            }
            await owner.DisposeAsync();
        }
    }

    private async Task CloseAllOutgoingAsync()
    {
        foreach (var kv in _pendingOutgoing)
        {
            kv.Value.TrySetCanceled();
        }
        _pendingOutgoing.Clear();
        foreach (var key in _outgoingByConnId.Keys.ToArray())
        {
            await RemoveOutgoingAsync(key);
        }
    }

    private async Task RemoveIncomingAsync(string connId)
    {
        _incomingGate.Release(connId);
        if (_incoming.TryRemove(connId, out var owner))
            await owner.DisposeAsync();
    }

    private async Task CloseUnauthenticatedIncomingAsync()
    {
        foreach (var key in _incomingGate.GetUnauthenticatedConnectionIds())
            await RemoveIncomingAsync(key);
        foreach (var kv in _incoming.ToArray())
        {
            if (!kv.Value.Auth.Authenticated)
                await RemoveIncomingAsync(kv.Key);
        }
    }

    private async Task CloseAllIncomingAsync()
    {
        foreach (var key in _incoming.Keys.ToArray())
            await RemoveIncomingAsync(key);
        await _resumable.EndPeersAsync(static _ => true);
    }

    private bool IsNodeRevoked(string nodeId)
    {
        lock (_gate) return _config?.RevokedNodeIds?.Contains(nodeId, StringComparer.Ordinal) == true;
    }

    private async Task SendSocketJsonAsync<T>(ClientWebSocket ws, T payload, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
        await SendSocketBytesAsync(ws, bytes, ct);
    }

    private async Task SendSocketBytesAsync(ClientWebSocket ws, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await _signalWriter.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _signalWriter.Release();
        }
    }

    private static readonly string OsLabel = GetOsLabel();

    private static string GetOsLabel()
    {
        var version = Environment.OSVersion.Version;
        if (OperatingSystem.IsMacOS())
            return string.Create(CultureInfo.InvariantCulture, $"macOS {version.Major}.{version.Minor}");
        if (OperatingSystem.IsWindows())
        {
            // Windows 10 and 11 both report NT 10.0. Server editions can share those builds.
            try
            {
                const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
                if (Microsoft.Win32.Registry.GetValue(key, "InstallationType", null) is string type)
                {
                    if (type.StartsWith("Server", StringComparison.OrdinalIgnoreCase))
                        return string.Create(CultureInfo.InvariantCulture, $"Win Server {version.Build}");
                    if (type == "Client" && version.Major == 10)
                        return version.Build >= 22000 ? "Win11" : "Win10";
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // A restricted service account may not be able to read the edition.
            }
            return "Windows";
        }
        return RuntimeInformation.OSDescription;
    }

    private static string GetAppVersion() =>
        typeof(ConnectV3Service).Assembly.GetName().Version?.ToString() ?? "dev";

    private sealed class PeerState(string nodeId, string kind, string publicKey, string name, bool certVerified, bool revoked, bool online, string? os, string? version)
    {
        public string NodeId { get; } = nodeId;
        public string Kind { get; } = kind;
        public string PublicKey { get; } = publicKey;
        public string Name { get; set; } = name;
        public bool CertVerified { get; set; } = certVerified;
        public bool Revoked { get; set; } = revoked;
        public bool Online { get; set; } = online;
        public string? Os { get; set; } = os;
        public string? Version { get; set; } = version;
        public int SessionCount { get; set; }
        public bool NeedsAttention { get; set; }
        public long? LastSeenAt { get; set; } = online ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null;
    }

    public async Task<ConnectV3PairStartResponse> StartHostPairingAsync(ConnectV3PairStartRequest request, CancellationToken ct)
    {
        var rawOrigin = string.IsNullOrWhiteSpace(request.ServerUrl) ? "https://lnk.tlbx.ai" : request.ServerUrl.Trim();
        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback))
            throw new ConnectActivationException("Link server URL must be a valid HTTPS origin.", 400);
        var origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var boxName = string.IsNullOrWhiteSpace(request.BoxName) ? Environment.MachineName : request.BoxName.Trim();
        var osLabel = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ecParams = ecdh.ExportParameters(includePrivateParameters: true);
        var privD = (byte[])ecParams.D!.Clone();
        var waiterPubRaw = ConnectV3Crypto.ExportUncompressed(ecdh);
        var waiterPubB64 = ConnectLinkCrypto.Encode(waiterPubRaw);
        var pubHash = ConnectLinkCrypto.Encode(SHA256.HashData(waiterPubRaw).AsSpan(0, 12));

        try
        {
            using var content = JsonContent.Create(
                new ConnectV3PairingCreateApiRequest(waiterPubB64, "computer", $"{boxName} · {osLabel}"),
                ConnectV3JsonContext.Default.ConnectV3PairingCreateApiRequest);
            using var response = await _registrationHttp.PostAsync($"{origin}/api/v3/pairing", content, ct);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
                throw new ConnectActivationException($"Could not start pairing on {origin} ({statusCode}).", 502);
            }

            var created = await response.Content.ReadFromJsonAsync(ConnectV3JsonContext.Default.ConnectV3PairingCreateApiResponse, ct)
                ?? throw new ConnectActivationException("Invalid pairing response from Link server.", 502);

            ActiveHostPairing? previous;
            lock (_gate)
            {
                previous = _activePairing;
                _activePairing = new ActiveHostPairing(origin, created.Code, created.PollSecret, created.ExpiresAt, boxName, privD, waiterPubRaw);
            }
            previous?.ClearSecret();

            var pairUrl = $"{origin}/p/{Uri.EscapeDataString(created.Code)}#{pubHash}";
            return new ConnectV3PairStartResponse(created.Code, pairUrl, created.ExpiresAt, origin);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(privD);
            throw;
        }
    }

    public async Task<ConnectV3PairPollResponse> PollHostPairingAsync(ConnectV3PairPollRequest request, CancellationToken ct)
    {
        ActiveHostPairing? pairing;
        lock (_gate)
        {
            pairing = _activePairing;
        }
        if (pairing is null || (!string.IsNullOrWhiteSpace(request.Code) && !string.Equals(pairing.Code, request.Code.Trim(), StringComparison.OrdinalIgnoreCase)))
            return new ConnectV3PairPollResponse("expired", Message: "No active pairing session.");

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= pairing.ExpiresAt)
        {
            ClearActivePairing(pairing);
            return new ConnectV3PairPollResponse("expired", Message: "Pairing code expired.");
        }

        using var content = JsonContent.Create(
            new ConnectV3PairingPollApiRequest(pairing.PollSecret),
            ConnectV3JsonContext.Default.ConnectV3PairingPollApiRequest);
        using var response = await _registrationHttp.PostAsync($"{pairing.Origin}/api/v3/pairing/{Uri.EscapeDataString(pairing.Code)}/poll", content, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            ClearActivePairing(pairing);
            return new ConnectV3PairPollResponse("expired", Message: "Pairing code expired.");
        }
        if (!response.IsSuccessStatusCode)
            return new ConnectV3PairPollResponse("pending");

        var polled = await response.Content.ReadFromJsonAsync(ConnectV3JsonContext.Default.ConnectV3PairingPollApiResponse, ct);
        if (polled is null || polled.Status == "pending")
            return new ConnectV3PairPollResponse("pending");

        if (polled.Status == "rejected")
        {
            ClearActivePairing(pairing);
            return new ConnectV3PairPollResponse("rejected", Message: "Pairing request was rejected.");
        }

        if (polled.Status == "approved" && !string.IsNullOrWhiteSpace(polled.ApproverPub) && !string.IsNullOrWhiteSpace(polled.Ciphertext))
        {
            var approverPubRaw = ConnectLinkCrypto.Decode(polled.ApproverPub, 128);
            using var localEcdh = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = pairing.PrivD,
                Q = new ECPoint { X = pairing.WaiterPubRaw[1..33], Y = pairing.WaiterPubRaw[33..65] }
            });
            var shared = ConnectV3Crypto.DeriveEcdhSharedSecret(localEcdh, approverPubRaw);
            var aesKey = new byte[ConnectV3Crypto.KeySize];
            try
            {
                HKDF.DeriveKey(
                    HashAlgorithmName.SHA256,
                    shared,
                    aesKey,
                    ReadOnlySpan<byte>.Empty,
                    Encoding.UTF8.GetBytes($"tlbx-link/v3/pair-key|{pairing.Origin}|{pairing.Code}"));
                var plaintext = ConnectV3Crypto.DecryptOpaque(aesKey, $"tlbx-link/v3/pair|{pairing.Origin}|{pairing.Code}", polled.Ciphertext);
                var payload = JsonSerializer.Deserialize(plaintext, ConnectV3JsonContext.Default.ConnectV3PairingDecryptedPayload);
                if (payload is null || string.IsNullOrWhiteSpace(payload.InviteToken))
                    throw new ConnectActivationException("Decrypted pairing payload was missing an invite token.", 400);

                var boxName = string.IsNullOrWhiteSpace(request.BoxName) ? pairing.BoxName : request.BoxName.Trim();
                ClearActivePairing(pairing);
                var joined = await JoinScopeAsync(new ConnectV3JoinScopeRequest(payload.InviteToken, boxName, request.UnlockToken), ct);
                return new ConnectV3PairPollResponse("connected", joined.ScopeName, joined.NodeId);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(shared);
                CryptographicOperations.ZeroMemory(aesKey);
            }
        }

        return new ConnectV3PairPollResponse("pending");
    }

    private void ClearActivePairing(ActiveHostPairing target)
    {
        ActiveHostPairing? toClear = null;
        lock (_gate)
        {
            if (ReferenceEquals(_activePairing, target))
            {
                toClear = _activePairing;
                _activePairing = null;
            }
        }
        toClear?.ClearSecret();
    }

    private sealed class ActiveHostPairing(string origin, string code, string pollSecret, long expiresAt, string boxName, byte[] privD, byte[] waiterPubRaw)
    {
        public string Origin { get; } = origin;
        public string Code { get; } = code;
        public string PollSecret { get; } = pollSecret;
        public long ExpiresAt { get; } = expiresAt;
        public string BoxName { get; } = boxName;
        public byte[] PrivD { get; } = privD;
        public byte[] WaiterPubRaw { get; } = waiterPubRaw;
        public void ClearSecret() => CryptographicOperations.ZeroMemory(PrivD);
    }

    public override void Dispose()
    {
        base.Dispose();
        ActiveHostPairing? pairingToClear;
        lock (_gate)
        {
            _peerSessions.Clear();
            pairingToClear = _activePairing;
            _activePairing = null;
        }
        pairingToClear?.ClearSecret();
        _registrationHttp.Dispose();
        _loopbackHttp.Dispose();
        _registrationHandler.Dispose();
        _loopbackHandler.Dispose();
        _changed.Dispose();
        _signalWriter.Dispose();
        foreach (var gate in _outgoingConnectGates.Values) gate.Dispose();
    }

    private sealed class OutgoingTunnelOwner(
        string connectionId,
        string peerNodeId,
        ConnectWebRtcTransport transport,
        ConnectOutgoingTunnel tunnel,
        ConnectV3PeerAuthentication auth,
        ECDsa identity) : IAsyncDisposable
    {
        public string ConnectionId { get; } = connectionId;
        public string PeerNodeId { get; } = peerNodeId;
        public ConnectWebRtcTransport Transport { get; } = transport;
        public ConnectOutgoingTunnel Tunnel { get; } = tunnel;
        public ConnectV3PeerAuthentication Auth { get; } = auth;

        [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected", Justification = "OutgoingTunnelOwner explicitly takes ownership of per-connection resources.")]
        public async ValueTask DisposeAsync()
        {
            await Tunnel.DisposeAsync();
            await Transport.DisposeAsync();
            Auth.Dispose();
            identity.Dispose();
        }
    }

    private sealed class IncomingTunnelOwner(
        string peerNodeId,
        IAsyncDisposable transport,
        ConnectWebRtcTransport? webRtcTransport,
        ConnectTunnel tunnel,
        ConnectV3PeerAuthentication auth,
        ECDsa identity,
        CancellationTokenSource? handshakeDeadline = null) : IAsyncDisposable
    {
        public string PeerNodeId { get; } = peerNodeId;
        public ConnectWebRtcTransport? WebRtcTransport { get; } = webRtcTransport;
        public ConnectV3PeerAuthentication Auth { get; } = auth;

        [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected", Justification = "IncomingTunnelOwner explicitly takes ownership of per-connection resources.")]
        public async ValueTask DisposeAsync()
        {
            CancelAndDisposeCtsSafely(handshakeDeadline);
            await tunnel.CloseLinkAsync();
            await transport.DisposeAsync();
            Auth.Dispose();
            identity.Dispose();
        }
    }
}
