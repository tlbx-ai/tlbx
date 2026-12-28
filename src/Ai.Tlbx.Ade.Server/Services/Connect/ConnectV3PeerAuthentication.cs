using System.Security.Cryptography;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Link v3 mutual peer handshake (P-256 ECDSA identity + ephemeral P-256 ECDH forward secrecy)
/// bound to both DTLS fingerprints, followed by per-direction AES-256-GCM frame encryption.
/// Supports both Responder (accepting connections) and Initiator (opening peer tunnels).
/// </summary>
internal sealed class ConnectV3PeerAuthentication : IDisposable
{
    private readonly TimeProvider _time;
    private readonly string _scopeId;
    private readonly string _connectionId;
    private readonly string _localNodeId;
    private readonly string _peerNodeId;
    private readonly byte[] _peerNodePub;
    private readonly byte[] _scopePqPsk;
    private readonly ECDsa _localIdentity;
    private readonly bool _isInitiator;
    private readonly bool _allowMlKem;
    private readonly Lock _gate = new();
    private ECDiffieHellman? _ephemeral;
    private MLKem? _mlKem;
    private string? _initiatorFingerprint;
    private string? _responderFingerprint;
    private byte[]? _responderTranscript;
    private long _expiresAt;
    private bool _consumed;
    private volatile ConnectFrameCipher? _receive;
    private volatile ConnectFrameCipher? _send;
    private volatile ConnectFrameCipher? _bulk;

    public ConnectV3PeerAuthentication(
        string scopeId,
        string connectionId,
        string localNodeId,
        string peerNodeId,
        byte[] peerNodePub,
        byte[] scopePqPsk,
        ECDsa localIdentity,
        bool isInitiator,
        TimeProvider? timeProvider = null,
        bool allowMlKem = true)
    {
        _scopeId = scopeId;
        _connectionId = connectionId;
        _localNodeId = localNodeId;
        _peerNodeId = peerNodeId;
        _peerNodePub = peerNodePub;
        _scopePqPsk = (byte[])scopePqPsk.Clone();
        _localIdentity = localIdentity;
        _isInitiator = isInitiator;
        _time = timeProvider ?? TimeProvider.System;
        _allowMlKem = allowMlKem;
    }

    public bool Authenticated => _send is not null;
    public string NegotiatedKem { get; private set; } = "P-256";

    public void SetOffer(string sdp)
    {
        if (_initiatorFingerprint is not null) throw new InvalidDataException("Connect offer cannot be replaced.");
        _initiatorFingerprint = Fingerprint(sdp);
    }

    public void SetAnswer(string sdp)
    {
        if (_responderFingerprint is not null) throw new InvalidDataException("Connect answer cannot be replaced.");
        _responderFingerprint = Fingerprint(sdp);
    }

    /// <summary>Binds the transcript to a verified loopback WebSocket transport (distinct from WebRTC DTLS).</summary>
    public void SetLoopbackTransport()
    {
        if (_initiatorFingerprint is not null || _responderFingerprint is not null)
            throw new InvalidDataException("Connect transport binding cannot be replaced.");
        _initiatorFingerprint = $"loopback:initiator:{_connectionId}";
        _responderFingerprint = $"loopback:responder:{_connectionId}";
    }

    internal static string Fingerprint(string sdp)
    {
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in sdp.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase)) continue;
            var hex = line["a=fingerprint:sha-256 ".Length..].Replace(":", "", StringComparison.Ordinal).ToLowerInvariant();
            if (hex.Length == 64 && hex.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
                fingerprints.Add(hex);
        }
        return fingerprints.Count == 1 ? fingerprints.First() : throw new InvalidDataException("SDP must contain exactly one SHA-256 DTLS fingerprint.");
    }

    /// <summary>Responder step 1: emit signed challenge with ephemeral ECDH public key.</summary>
    public ConnectEnvelope CreateChallenge()
    {
        lock (_gate)
        {
            if (_isInitiator || _responderTranscript is not null || _initiatorFingerprint is null || _responderFingerprint is null)
                throw new InvalidDataException("Link v3 responder challenge is not ready.");

            _ephemeral?.Dispose();
            _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            _mlKem?.Dispose();
            _mlKem = null;
            string? mlKemAlg = null;
            string? mlKemPub = null;
            if (_allowMlKem && ConnectV3Crypto.IsMlKem1024Supported)
            {
                _mlKem = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024);
                mlKemAlg = ConnectV3Crypto.MlKem1024Alg;
                mlKemPub = ConnectLinkCrypto.Encode(_mlKem.ExportEncapsulationKey());
            }
            _expiresAt = _time.GetUtcNow().AddSeconds(30).ToUnixTimeSeconds();
            var payload = new ConnectV3ResponderTranscript(
                "tlbx-link-peer",
                3,
                _scopeId,
                _connectionId,
                _peerNodeId,
                _localNodeId,
                _initiatorFingerprint,
                _responderFingerprint,
                ConnectLinkCrypto.Encode(ConnectV3Crypto.ExportUncompressed(_ephemeral)),
                ConnectLinkCrypto.Encode(RandomNumberGenerator.GetBytes(32)),
                _expiresAt,
                mlKemAlg,
                mlKemPub);
            _responderTranscript = JsonSerializer.SerializeToUtf8Bytes(payload, ConnectV3JsonContext.Default.ConnectV3ResponderTranscript);
            var sig = ConnectV3Crypto.SignDomain(_localIdentity, "tlbx-link/v3/responder|", _responderTranscript);
            var mac = ConnectV3Crypto.ComputePqMac(_scopePqPsk, "tlbx-link/v3/pq-responder|", _responderTranscript);
            return new ConnectEnvelope
            {
                Type = "authChallenge",
                Data = ConnectLinkCrypto.Encode(_responderTranscript),
                Signature = ConnectLinkCrypto.Encode(sig),
                Mac = ConnectLinkCrypto.Encode(mac)
            };
        }
    }

    /// <summary>Responder step 2: verify initiator proof and derive channel keys.</summary>
    public void AcceptProof(ConnectEnvelope envelope)
    {
        lock (_gate)
        {
            if (_isInitiator || _consumed || _responderTranscript is null || _ephemeral is null
                || envelope.Type != "authProof" || envelope.Data is null || envelope.Signature is null || envelope.Mac is null
                || _time.GetUtcNow().ToUnixTimeSeconds() >= _expiresAt)
                throw new InvalidDataException("Link v3 peer proof is missing, expired, or already used.");
            _consumed = true;

            var initiatorTranscriptBytes = ConnectLinkCrypto.Decode(envelope.Data, 16384);
            var sig = ConnectLinkCrypto.Decode(envelope.Signature, 128);
            var mac = ConnectLinkCrypto.Decode(envelope.Mac, 64);
            var combined = new byte[_responderTranscript.Length + initiatorTranscriptBytes.Length];
            _responderTranscript.CopyTo(combined, 0);
            initiatorTranscriptBytes.CopyTo(combined, _responderTranscript.Length);

            if (!ConnectV3Crypto.VerifyDomain(_peerNodePub, "tlbx-link/v3/initiator|", combined, sig)
                || !ConnectV3Crypto.VerifyPqMac(_scopePqPsk, "tlbx-link/v3/pq-initiator|", combined, mac))
                throw new InvalidDataException("Link v3 initiator signature or PQ MAC rejected.");

            var ta = JsonSerializer.Deserialize(initiatorTranscriptBytes, ConnectV3JsonContext.Default.ConnectV3InitiatorTranscript)
                ?? throw new InvalidDataException("Invalid initiator transcript.");
            var peerEcdhPub = ConnectLinkCrypto.Decode(ta.InitiatorEcdhPub, 128);
            var shared = ConnectV3Crypto.DeriveEcdhSharedSecret(_ephemeral, peerEcdhPub);

            byte[]? mlKemShared = null;
            if (ta.MlKemAlg is not null || ta.MlKemCiphertext is not null)
            {
                if (!string.Equals(ta.MlKemAlg, ConnectV3Crypto.MlKem1024Alg, StringComparison.Ordinal)
                    || string.IsNullOrEmpty(ta.MlKemCiphertext)
                    || _mlKem is null)
                {
                    CryptographicOperations.ZeroMemory(shared);
                    throw new InvalidDataException("Invalid or unsupported ML-KEM proof.");
                }
                var ct = ConnectLinkCrypto.Decode(ta.MlKemCiphertext, 4096);
                if (ct.Length != ConnectV3Crypto.MlKem1024CiphertextLength)
                {
                    CryptographicOperations.ZeroMemory(shared);
                    throw new InvalidDataException("Invalid ML-KEM-1024 ciphertext length.");
                }
                mlKemShared = _mlKem.Decapsulate(ct);
                NegotiatedKem = "ML-KEM-1024+P-256";
            }
            else
            {
                NegotiatedKem = "P-256";
            }

            InstallKeys(shared, mlKemShared, _responderTranscript, initiatorTranscriptBytes, isInitiator: false);
        }
    }

    /// <summary>Initiator step: verify responder challenge, derive keys, and return signed authProof.</summary>
    public ConnectEnvelope VerifyChallengeAndCreateProof(ConnectEnvelope challenge)
    {
        lock (_gate)
        {
            if (!_isInitiator || _consumed || _initiatorFingerprint is null || _responderFingerprint is null
                || challenge.Type != "authChallenge" || challenge.Data is null || challenge.Signature is null || challenge.Mac is null)
                throw new InvalidDataException("Link v3 responder challenge is invalid.");
            _consumed = true;

            var tbBytes = ConnectLinkCrypto.Decode(challenge.Data, 16384);
            var sig = ConnectLinkCrypto.Decode(challenge.Signature, 128);
            var mac = ConnectLinkCrypto.Decode(challenge.Mac, 64);
            if (!ConnectV3Crypto.VerifyDomain(_peerNodePub, "tlbx-link/v3/responder|", tbBytes, sig)
                || !ConnectV3Crypto.VerifyPqMac(_scopePqPsk, "tlbx-link/v3/pq-responder|", tbBytes, mac))
                throw new InvalidDataException("Link v3 responder signature or PQ MAC rejected.");

            var tb = JsonSerializer.Deserialize(tbBytes, ConnectV3JsonContext.Default.ConnectV3ResponderTranscript)
                ?? throw new InvalidDataException("Invalid responder transcript.");
            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            if (tb.Kind != "tlbx-link-peer" || tb.Version != 3
                || tb.ScopeId != _scopeId || tb.ConnectionId != _connectionId
                || tb.InitiatorNodeId != _localNodeId || tb.ResponderNodeId != _peerNodeId
                || tb.InitiatorFingerprint != _initiatorFingerprint || tb.ResponderFingerprint != _responderFingerprint
                || tb.ExpiresAt <= now || tb.ExpiresAt > now + 120)
                throw new InvalidDataException("Link v3 responder transcript mismatch.");

            _ephemeral?.Dispose();
            _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

            string? mlKemAlg = null;
            string? mlKemCtB64 = null;
            byte[]? mlKemShared = null;
            if (_allowMlKem && ConnectV3Crypto.IsMlKem1024Supported
                && string.Equals(tb.ResponderMlKemAlg, ConnectV3Crypto.MlKem1024Alg, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(tb.ResponderMlKemPub))
            {
                var peerKemPub = ConnectLinkCrypto.Decode(tb.ResponderMlKemPub, 4096);
                if (peerKemPub.Length != ConnectV3Crypto.MlKem1024PublicKeyLength)
                    throw new InvalidDataException("Invalid responder ML-KEM-1024 public key length.");
                using var peerKem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem1024, peerKemPub);
                peerKem.Encapsulate(out byte[] ct, out byte[] kemSecret);
                mlKemAlg = ConnectV3Crypto.MlKem1024Alg;
                mlKemCtB64 = ConnectLinkCrypto.Encode(ct);
                mlKemShared = kemSecret;
                NegotiatedKem = "ML-KEM-1024+P-256";
            }
            else
            {
                NegotiatedKem = "P-256";
            }

            var ta = new ConnectV3InitiatorTranscript(
                ConnectLinkCrypto.Encode(ConnectV3Crypto.ExportUncompressed(_ephemeral)),
                ConnectLinkCrypto.Encode(RandomNumberGenerator.GetBytes(32)),
                mlKemAlg,
                mlKemCtB64);
            var taBytes = JsonSerializer.SerializeToUtf8Bytes(ta, ConnectV3JsonContext.Default.ConnectV3InitiatorTranscript);
            var combined = new byte[tbBytes.Length + taBytes.Length];
            tbBytes.CopyTo(combined, 0);
            taBytes.CopyTo(combined, tbBytes.Length);
            var proofSig = ConnectV3Crypto.SignDomain(_localIdentity, "tlbx-link/v3/initiator|", combined);
            var proofMac = ConnectV3Crypto.ComputePqMac(_scopePqPsk, "tlbx-link/v3/pq-initiator|", combined);

            var peerEcdhPub = ConnectLinkCrypto.Decode(tb.ResponderEcdhPub, 128);
            var shared = ConnectV3Crypto.DeriveEcdhSharedSecret(_ephemeral, peerEcdhPub);
            InstallKeys(shared, mlKemShared, tbBytes, taBytes, isInitiator: true);

            return new ConnectEnvelope
            {
                Type = "authProof",
                Data = ConnectLinkCrypto.Encode(taBytes),
                Signature = ConnectLinkCrypto.Encode(proofSig),
                Mac = ConnectLinkCrypto.Encode(proofMac),
                BinaryFrames = true
            };
        }
    }

    private void InstallKeys(byte[] sharedSecret, byte[]? mlKemShared, byte[] tb, byte[] ta, bool isInitiator)
    {
        var (c2h, h2c, bulk) = ConnectV3Crypto.DeriveChannelKeys(
            sharedSecret, _scopePqPsk, tb, ta, mlKemShared is not null ? mlKemShared : ReadOnlySpan<byte>.Empty);
        try
        {
            _receive?.Dispose();
            _send?.Dispose();
            _bulk?.Dispose();
            if (isInitiator)
            {
                _send = new ConnectFrameCipher(c2h);
                _receive = new ConnectFrameCipher(h2c);
                _bulk = new ConnectFrameCipher(bulk);
            }
            else
            {
                _receive = new ConnectFrameCipher(c2h);
                _send = new ConnectFrameCipher(h2c);
                _bulk = new ConnectFrameCipher(bulk);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
            if (mlKemShared is not null) CryptographicOperations.ZeroMemory(mlKemShared);
            CryptographicOperations.ZeroMemory(c2h);
            CryptographicOperations.ZeroMemory(h2c);
            CryptographicOperations.ZeroMemory(bulk);
            _ephemeral?.Dispose();
            _ephemeral = null;
            _mlKem?.Dispose();
            _mlKem = null;
        }
    }

    public ReadOnlyMemory<byte> SealOutgoing(ReadOnlyMemory<byte> frame) =>
        _send is { } send ? send.Seal(frame.Span) : frame;

    public ReadOnlyMemory<byte> SealBulk(ReadOnlyMemory<byte> frame) =>
        (_bulk ?? throw new InvalidOperationException("Link v3 bulk channel requires authentication.")).Seal(frame.Span);

    public ReadOnlyMemory<byte> OpenIncoming(ReadOnlyMemory<byte> frame) =>
        _receive is { } receive ? receive.Open(frame.Span) : frame;

    public ReadOnlyMemory<byte> OpenBulk(ReadOnlyMemory<byte> frame) =>
        (_bulk ?? throw new InvalidOperationException("Link v3 bulk channel requires authentication.")).Open(frame.Span);

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_scopePqPsk);
        _ephemeral?.Dispose();
        _mlKem?.Dispose();
        _receive?.Dispose();
        _send?.Dispose();
        _bulk?.Dispose();
    }
}
