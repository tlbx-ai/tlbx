using System.Security.Cryptography;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>Link v2 peer handshake: an HMAC proof of the per-computer key, bound to both DTLS identities,
/// followed by per-direction AES-256-GCM frame encryption.</summary>
internal sealed class ConnectPeerAuthentication : IDisposable
{
    private readonly TimeProvider _time;
    private readonly string _deviceId;
    private readonly string _connectionId;
    private readonly byte[] _psk;
    private readonly Lock _gate = new();
    private string? _browserFingerprint;
    private string? _hostFingerprint;
    private byte[]? _transcript;
    private long _expiresAt;
    private bool _consumed;
    private volatile ConnectFrameCipher? _receive;
    private volatile ConnectFrameCipher? _send;
    private volatile ConnectFrameCipher? _bulk;

    public ConnectPeerAuthentication(ConnectDeviceConfiguration configuration, string connectionId, TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _deviceId = configuration.DeviceId;
        _connectionId = connectionId;
        _psk = ConnectLinkCrypto.Decode(configuration.Psk, 64);
        if (_psk.Length != ConnectLinkCrypto.KeySize)
        {
            CryptographicOperations.ZeroMemory(_psk);
            throw new InvalidDataException("Invalid Link computer key.");
        }
    }

    public bool Authenticated => _send is not null;

    public void SetOffer(string sdp)
    {
        if (_browserFingerprint is not null) throw new InvalidDataException("Connect offer cannot be replaced.");
        _browserFingerprint = Fingerprint(sdp);
    }

    public void SetAnswer(string sdp)
    {
        if (_hostFingerprint is not null) throw new InvalidDataException("Connect answer cannot be replaced.");
        _hostFingerprint = Fingerprint(sdp);
    }

    public ConnectEnvelope CreateChallenge()
    {
        lock (_gate)
        {
            if (_transcript is not null || _browserFingerprint is null || _hostFingerprint is null)
                throw new InvalidDataException("Connect peer authentication is not ready.");
            _expiresAt = _time.GetUtcNow().AddSeconds(30).ToUnixTimeSeconds();
            _transcript = JsonSerializer.SerializeToUtf8Bytes(new ConnectPeerPayload("tlbx-link-peer", 2, _connectionId,
                _deviceId, ConnectLinkCrypto.Encode(RandomNumberGenerator.GetBytes(ConnectLinkCrypto.NonceSize)), _expiresAt,
                _browserFingerprint, _hostFingerprint), ConnectJsonContext.Default.ConnectPeerPayload);
            return new ConnectEnvelope
            {
                Type = "authChallenge",
                Data = ConnectLinkCrypto.Encode(_transcript),
                Signature = ConnectLinkCrypto.Encode(ConnectLinkCrypto.HostProof(_psk, _transcript))
            };
        }
    }

    /// <summary>Accepts exactly one unexpired proof and derives the channel keys. Any failure must close the peer.</summary>
    public void AcceptProof(ConnectEnvelope envelope)
    {
        lock (_gate)
        {
            if (_consumed || _transcript is null || envelope.Type != "authProof" || envelope.Data is null || envelope.Nonce is null
                || _time.GetUtcNow().ToUnixTimeSeconds() >= _expiresAt)
                throw new InvalidDataException("Connect access proof is missing, expired or already used.");
            _consumed = true;
            var nonce = ConnectLinkCrypto.Decode(envelope.Nonce, 64);
            var proof = ConnectLinkCrypto.Decode(envelope.Data, 64);
            var expected = ConnectLinkCrypto.BrowserProof(_psk, _transcript, nonce);
            if (nonce.Length != ConnectLinkCrypto.NonceSize || !CryptographicOperations.FixedTimeEquals(expected, proof))
                throw new InvalidDataException("Connect access proof was rejected.");
            var (clientToHost, hostToClient, bulk) = ConnectLinkCrypto.ChannelKeys(_psk, _transcript, nonce);
            try
            {
                _receive?.Dispose();
                _receive = new ConnectFrameCipher(clientToHost);
                _bulk?.Dispose();
                _bulk = new ConnectFrameCipher(bulk);
                _send?.Dispose();
                _send = new ConnectFrameCipher(hostToClient);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clientToHost);
                CryptographicOperations.ZeroMemory(hostToClient);
                CryptographicOperations.ZeroMemory(bulk);
                CryptographicOperations.ZeroMemory(_psk);
            }
        }
    }

    /// <summary>Main-channel host→browser frames: plaintext only for the challenge, K_h2c afterwards.
    /// Callers serialize sends so the counter order is the wire order.</summary>
    public ReadOnlyMemory<byte> SealOutgoing(ReadOnlyMemory<byte> frame) =>
        _send is { } send ? send.Seal(frame.Span) : frame;

    public ReadOnlyMemory<byte> SealBulk(ReadOnlyMemory<byte> frame) =>
        (_bulk ?? throw new InvalidOperationException("The Link bulk channel requires authentication.")).Seal(frame.Span);

    /// <summary>Browser→host frames: plaintext until the proof is accepted, K_c2h afterwards.</summary>
    public ReadOnlyMemory<byte> OpenIncoming(ReadOnlyMemory<byte> frame) =>
        _receive is { } receive ? receive.Open(frame.Span) : frame;

    internal static string Fingerprint(string sdp)
    {
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in sdp.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("a=fingerprint:", StringComparison.OrdinalIgnoreCase)) continue;
            const string prefix = "a=fingerprint:sha-256 ";
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Connect requires DTLS SHA-256 fingerprints.");
            var fingerprint = line[prefix.Length..].Replace(":", "", StringComparison.Ordinal).ToLowerInvariant();
            if (fingerprint.Length != 64 || !fingerprint.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Invalid DTLS fingerprint.");
            fingerprints.Add(fingerprint);
        }
        return fingerprints.Count == 1 ? fingerprints.Single() : throw new InvalidDataException("Exactly one DTLS fingerprint is required.");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            CryptographicOperations.ZeroMemory(_psk);
            _receive?.Dispose();
            _send?.Dispose();
            _bulk?.Dispose();
        }
    }
}
