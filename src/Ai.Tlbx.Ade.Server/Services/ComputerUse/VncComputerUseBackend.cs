using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Server.Services.Connect;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

/// <summary>
/// Pure managed NativeAOT-safe VNC (RFB 3.3/3.7/3.8/3.889) Computer Use backend.
/// Supports None, VNC DES auth, VeNCrypt (TLS/X509 + None/VNC/Plain), and Apple Remote Desktop (ARD),
/// over either direct TCP or an E2EE tlbx Link v3 peer WebSocket.
/// </summary>
internal sealed class VncComputerUseBackend : IComputerUseBackend, IDisposable
{
    private const int MaxPixels = 16 * 1024 * 1024;
    private const int EncodingRaw = 0;
    private const int EncodingCopyRect = 1;
    private const int EncodingZlib = 6;
    private const int EncodingDesktopSize = -223;
    private const int EncodingExtendedDesktopSize = -308;

    private readonly ComputerRemoteTarget _target;
    private readonly Stream _stream;
    private readonly TcpClient? _tcp;
    private readonly ConnectOutgoingWebSocket? _peerWs;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _fbLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _readerTask;
    private readonly ZlibChunkStream _zlibInput = new();
    private ZLibStream? _zlibDecompressor;

    private byte[] _rgba;
    private int _width;
    private int _height;
    private string _desktopName;
    private bool _hasFirstFrame;
    private long _frameVersion;
    private TaskCompletionSource<long>? _frameWaiter;
    private string _clipboardText = string.Empty;
    private int _cursorX;
    private int _cursorY;
    private byte _buttonMask;
    private readonly HashSet<uint> _heldKeys = [];
    private volatile Exception? _fatalError;
    private int _disposed;

    public string PlatformName => "vnc";
    public string DesktopName => _desktopName;
    public int Width { get { lock (_fbLock) return _width; } }
    public int Height { get { lock (_fbLock) return _height; } }
    public bool IsConnected => _disposed == 0 && _fatalError is null && !_lifetime.IsCancellationRequested;

    public event Action? OnGlobalKillHotkey
    {
        add { }
        remove { }
    }

    internal event Action<string>? OnDisconnected;

    private VncComputerUseBackend(
        ComputerRemoteTarget target,
        Stream stream,
        TcpClient? tcp,
        ConnectOutgoingWebSocket? peerWs,
        int width,
        int height,
        string desktopName)
    {
        _target = target;
        _stream = stream;
        _tcp = tcp;
        _peerWs = peerWs;
        _width = width;
        _height = height;
        _desktopName = desktopName;
        _rgba = new byte[width * height * 4];
        _readerTask = Task.Run(ReadLoopAsync, _lifetime.Token);
    }

    internal static async Task<VncComputerUseBackend> ConnectAsync(
        ComputerRemoteTarget target,
        ComputerRemoteCredentials? credentials,
        ConnectV3Service? linkService,
        CancellationToken ct)
    {
        TcpClient? tcp = null;
        ConnectOutgoingWebSocket? peerWs = null;
        Stream? stream = null;
        VncComputerUseBackend? backend = null;
        try
        {
            using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setupCts.CancelAfter(TimeSpan.FromSeconds(25));
            var setupCt = setupCts.Token;

            if (!string.IsNullOrWhiteSpace(target.Peer))
            {
                if (linkService is null)
                    throw new InvalidOperationException("tlbx Link is not available for peer VNC connections.");
                peerWs = await linkService.OpenPeerWebSocketAsync(target.Peer, "/ws/desktop?protocol=vnc", null, setupCt).ConfigureAwait(false);
#pragma warning disable CA2000 // Ownership is transferred to VncComputerUseBackend or disposed in catch
                stream = new PeerWebSocketStream(peerWs);
#pragma warning restore CA2000
            }
            else
            {
                var host = target.Host?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(host))
                    throw new ArgumentException("Remote VNC host is required.");
                var port = target.Port is >= 1 and <= 65535 ? target.Port : 5900;
#pragma warning disable CA2000 // Ownership is transferred to VncComputerUseBackend or disposed in catch
                tcp = new TcpClient { NoDelay = true };
#pragma warning restore CA2000
                await tcp.ConnectAsync(host, port, setupCt).ConfigureAwait(false);
                stream = tcp.GetStream();
            }

            var (upgradedStream, width, height, desktopName) =
                await PerformHandshakeAsync(stream, target, credentials, setupCt).ConfigureAwait(false);
#pragma warning disable IDISP003 // upgradedStream wraps and owns the underlying transport stream (leaveInnerStreamOpen: false)
            stream = upgradedStream;
#pragma warning restore IDISP003

#pragma warning disable CA2000 // Returned to caller who owns disposal
            backend = new VncComputerUseBackend(target, stream, tcp, peerWs, width, height, desktopName);
#pragma warning restore CA2000
            var ownedByBackend = true;

            try
            {
                // Request the initial full framebuffer immediately.
                await backend.SendFramebufferUpdateRequestAsync(incremental: false, 0, 0, width, height, setupCt).ConfigureAwait(false);
                // Give the server a short moment to push the initial frame before returning.
                try
                {
                    await backend.WaitForNextFrameAsync(0, TimeSpan.FromSeconds(5), setupCt).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Initial frame may still arrive on first CaptureAsync.
                }

                return backend;
            }
            catch
            {
                if (ownedByBackend) backend.Dispose();
                throw;
            }
        }
        catch
        {
            if (backend is null)
            {
                if (stream is not null)
                {
                    try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                tcp?.Dispose();
                if (peerWs is not null)
                {
                    try { await peerWs.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
            throw;
        }
    }

    private static async Task<(Stream Stream, int Width, int Height, string DesktopName)> PerformHandshakeAsync(
        Stream stream,
        ComputerRemoteTarget target,
        ComputerRemoteCredentials? credentials,
        CancellationToken ct)
    {
        var verBuf = new byte[12];
        await stream.ReadExactlyAsync(verBuf, ct).ConfigureAwait(false);
        var serverVer = Encoding.ASCII.GetString(verBuf);
        if (!serverVer.StartsWith("RFB ", StringComparison.Ordinal))
            throw new InvalidDataException("Remote host did not respond with an RFB/VNC banner.");

        // Parse major.minor (e.g. "RFB 003.008\n" or "RFB 003.889\n")
        var minor = 8;
        if (int.TryParse(serverVer.AsSpan(8, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMinor))
        {
            minor = parsedMinor;
        }
        var clientVer = minor switch
        {
            < 7 => "RFB 003.003\n"u8.ToArray(),
            7 => "RFB 003.007\n"u8.ToArray(),
            _ => "RFB 003.008\n"u8.ToArray()
        };
        await stream.WriteAsync(clientVer, ct).ConfigureAwait(false);

        byte chosenType;
        if (minor < 7)
        {
            var secBuf = new byte[4];
            await stream.ReadExactlyAsync(secBuf, ct).ConfigureAwait(false);
            var sec = BinaryPrimitives.ReadUInt32BigEndian(secBuf);
            if (sec == 0)
            {
                var reason = await ReadReasonStringAsync(stream, ct).ConfigureAwait(false);
                throw new InvalidOperationException($"VNC server rejected connection: {reason}");
            }
            chosenType = (byte)sec;
        }
        else
        {
            var countBuf = new byte[1];
            await stream.ReadExactlyAsync(countBuf, ct).ConfigureAwait(false);
            if (countBuf[0] == 0)
            {
                var reason = await ReadReasonStringAsync(stream, ct).ConfigureAwait(false);
                throw new InvalidOperationException($"VNC server rejected connection: {reason}");
            }
            var types = new byte[countBuf[0]];
            await stream.ReadExactlyAsync(types, ct).ConfigureAwait(false);
            chosenType = ChooseSecurityType(types, credentials);
            await stream.WriteAsync(new[] { chosenType }, ct).ConfigureAwait(false);
        }

        switch (chosenType)
        {
            case 1: // None
                if (minor >= 8) await ReadSecurityResultAsync(stream, ct).ConfigureAwait(false);
                break;

            case 2: // VNC Authentication (DES challenge)
                await AuthenticateVncDesAsync(stream, credentials?.Password, ct).ConfigureAwait(false);
                await ReadSecurityResultAsync(stream, ct).ConfigureAwait(false);
                break;

            case 19: // VeNCrypt
                stream = await AuthenticateVeNCryptAsync(stream, target, credentials, ct).ConfigureAwait(false);
                break;

            case 30: // Apple Remote Desktop (macOS Screen Sharing)
                await AuthenticateArdAsync(stream, credentials, ct).ConfigureAwait(false);
                await ReadSecurityResultAsync(stream, ct).ConfigureAwait(false);
                break;

            default:
                throw new InvalidOperationException($"Unsupported VNC security type ({chosenType}).");
        }

        // ClientInit: shared = 1
        await stream.WriteAsync(new byte[] { 1 }, ct).ConfigureAwait(false);

        // ServerInit: width(2), height(2), pixelFormat(16), nameLength(4), name(N)
        var initBuf = new byte[24];
        await stream.ReadExactlyAsync(initBuf, ct).ConfigureAwait(false);
        var width = BinaryPrimitives.ReadUInt16BigEndian(initBuf.AsSpan(0, 2));
        var height = BinaryPrimitives.ReadUInt16BigEndian(initBuf.AsSpan(2, 2));
        var nameLen = BinaryPrimitives.ReadUInt32BigEndian(initBuf.AsSpan(20, 4));
        if (width == 0 || height == 0 || (long)width * height > MaxPixels)
            throw new InvalidDataException($"Invalid VNC desktop dimensions ({width}x{height}).");
        if (nameLen > 16384)
            throw new InvalidDataException("VNC desktop name is too long.");
        var nameBytes = nameLen > 0 ? new byte[nameLen] : [];
        if (nameLen > 0) await stream.ReadExactlyAsync(nameBytes, ct).ConfigureAwait(false);
        var desktopName = Encoding.UTF8.GetString(nameBytes);

        // SetPixelFormat: 32bpp, depth 24, little-endian, true-color, RGBA (rShift=0, gShift=8, bShift=16)
        var setPf = new byte[20];
        setPf[0] = 0; // SetPixelFormat
        setPf[4] = 32; // bits-per-pixel
        setPf[5] = 24; // depth
        setPf[6] = 0; // big-endian = false
        setPf[7] = 1; // true-color = true
        BinaryPrimitives.WriteUInt16BigEndian(setPf.AsSpan(8, 2), 255); // red-max
        BinaryPrimitives.WriteUInt16BigEndian(setPf.AsSpan(10, 2), 255); // green-max
        BinaryPrimitives.WriteUInt16BigEndian(setPf.AsSpan(12, 2), 255); // blue-max
        setPf[14] = 0; // red-shift
        setPf[15] = 8; // green-shift
        setPf[16] = 16; // blue-shift
        await stream.WriteAsync(setPf, ct).ConfigureAwait(false);

        // SetEncodings: Zlib, CopyRect, Raw, DesktopSize, ExtendedDesktopSize
        int[] encodings = [EncodingZlib, EncodingCopyRect, EncodingRaw, EncodingDesktopSize, EncodingExtendedDesktopSize];
        var setEnc = new byte[4 + encodings.Length * 4];
        setEnc[0] = 2; // SetEncodings
        BinaryPrimitives.WriteUInt16BigEndian(setEnc.AsSpan(2, 2), (ushort)encodings.Length);
        for (var i = 0; i < encodings.Length; i++)
            BinaryPrimitives.WriteInt32BigEndian(setEnc.AsSpan(4 + i * 4, 4), encodings[i]);
        await stream.WriteAsync(setEnc, ct).ConfigureAwait(false);

        return (stream, width, height, desktopName);
    }

    private static byte ChooseSecurityType(byte[] offered, ComputerRemoteCredentials? creds)
    {
        var hasUser = !string.IsNullOrWhiteSpace(creds?.Username);
        var hasPass = !string.IsNullOrEmpty(creds?.Password);

        // Prefer VeNCrypt (TLS), then ARD when username+password provided, then VNC auth, then None.
        byte[] preference = hasUser && hasPass
            ? [19, 30, 2, 1]
            : hasPass
                ? [19, 2, 30, 1]
                : [19, 1, 2, 30];

        foreach (var candidate in preference)
        {
            if (Array.IndexOf(offered, candidate) >= 0) return candidate;
        }
        throw new InvalidOperationException(
            $"No supported VNC security type offered by server (offered: {string.Join(", ", offered)}).");
    }

    private static async Task AuthenticateVncDesAsync(Stream stream, string? password, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException("VNC server requires a password.");

        var challenge = new byte[16];
        await stream.ReadExactlyAsync(challenge, ct).ConfigureAwait(false);

        var key = new byte[8];
        var passBytes = Encoding.Latin1.GetBytes(password);
        try
        {
            var len = Math.Min(8, passBytes.Length);
            for (var i = 0; i < len; i++)
            {
                key[i] = ReverseBits(passBytes[i]);
            }

            var response = EncryptDesChallenge(challenge, key);
            await stream.WriteAsync(response, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(passBytes);
        }
    }

    internal static byte ReverseBits(byte value)
    {
        byte result = 0;
        for (var i = 0; i < 8; i++)
        {
            result = (byte)((result << 1) | ((value >> i) & 1));
        }
        return result;
    }

    private static byte[] EncryptDesChallenge(byte[] challenge, byte[] key)
    {
#pragma warning disable CA5351 // RFB VNC Authentication (type 2) mandates 2x 8-byte DES block encryption per RFC 6143 §7.2.2
        using var des = DES.Create();
#pragma warning restore CA5351
        des.Key = key;
        ReadOnlySpan<byte> zeroIv = stackalloc byte[8];
        var output = new byte[16];
        des.EncryptCbc(challenge.AsSpan(0, 8), zeroIv, output.AsSpan(0, 8), PaddingMode.None);
        des.EncryptCbc(challenge.AsSpan(8, 8), zeroIv, output.AsSpan(8, 8), PaddingMode.None);
        return output;
    }

    private static async Task AuthenticateArdAsync(Stream stream, ComputerRemoteCredentials? creds, CancellationToken ct)
    {
        var username = creds?.Username ?? string.Empty;
        var password = creds?.Password ?? string.Empty;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Apple Remote Desktop (macOS VNC) requires both username and password.");

        var hdr = new byte[4];
        await stream.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
        var generator = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(0, 2));
        var keyLen = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(2, 2));
        if (keyLen is 0 or > 4096)
            throw new InvalidDataException($"Invalid ARD Diffie-Hellman key length ({keyLen}).");

        var primeBytes = new byte[keyLen];
        var serverPubBytes = new byte[keyLen];
        await stream.ReadExactlyAsync(primeBytes, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(serverPubBytes, ct).ConfigureAwait(false);

        var prime = new BigInteger(primeBytes, isUnsigned: true, isBigEndian: true);
        var serverPub = new BigInteger(serverPubBytes, isUnsigned: true, isBigEndian: true);
        var privBytes = RandomNumberGenerator.GetBytes(keyLen);
        var plaintext = new byte[128];
        var sharedBytes = new byte[keyLen];
        byte[]? aesKey = null;
        try
        {
            var priv = new BigInteger(privBytes, isUnsigned: true, isBigEndian: true);
            var clientPub = BigInteger.ModPow(generator, priv, prime);
            var shared = BigInteger.ModPow(serverPub, priv, prime);

            WriteBigEndianFixed(shared, sharedBytes);
#pragma warning disable CA5351 // Apple Remote Desktop (RFB type 30) mandates MD5(DH shared secret) as AES-128 key
            aesKey = MD5.HashData(sharedBytes);
#pragma warning restore CA5351

            RandomNumberGenerator.Fill(plaintext);
            var userBytes = Encoding.UTF8.GetBytes(username);
            var passBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                var uLen = Math.Min(63, userBytes.Length);
                userBytes.AsSpan(0, uLen).CopyTo(plaintext.AsSpan(0, uLen));
                plaintext[uLen] = 0;

                var pLen = Math.Min(63, passBytes.Length);
                passBytes.AsSpan(0, pLen).CopyTo(plaintext.AsSpan(64, pLen));
                plaintext[64 + pLen] = 0;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(userBytes);
                CryptographicOperations.ZeroMemory(passBytes);
            }

            using var aes = Aes.Create();
            aes.Key = aesKey;
            ReadOnlySpan<byte> zeroIv = stackalloc byte[16];
            var ciphertext = new byte[128];
            for (var offset = 0; offset < 128; offset += 16)
            {
                aes.EncryptCbc(plaintext.AsSpan(offset, 16), zeroIv, ciphertext.AsSpan(offset, 16), PaddingMode.None);
            }

            var clientPubBytes = new byte[keyLen];
            WriteBigEndianFixed(clientPub, clientPubBytes);
            var payload = new byte[128 + keyLen];
            ciphertext.CopyTo(payload, 0);
            clientPubBytes.CopyTo(payload, 128);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privBytes);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(sharedBytes);
            if (aesKey is not null) CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    private static void WriteBigEndianFixed(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length >= destination.Length)
        {
            raw.AsSpan(raw.Length - destination.Length, destination.Length).CopyTo(destination);
        }
        else
        {
            raw.CopyTo(destination[(destination.Length - raw.Length)..]);
        }
    }

#pragma warning disable IDISP015 // Ownership of upgraded SslStream is transferred to caller (VncComputerUseBackend)
    private static async Task<Stream> AuthenticateVeNCryptAsync(
#pragma warning restore IDISP015
        Stream stream,
        ComputerRemoteTarget target,
        ComputerRemoteCredentials? creds,
        CancellationToken ct)
    {
        var ver = new byte[2];
        await stream.ReadExactlyAsync(ver, ct).ConfigureAwait(false);
        if (ver[0] != 0 || ver[1] < 2)
            throw new InvalidDataException($"Unsupported VeNCrypt version {ver[0]}.{ver[1]}.");
        await stream.WriteAsync(new byte[] { 0, 2 }, ct).ConfigureAwait(false);

        var status = new byte[1];
        await stream.ReadExactlyAsync(status, ct).ConfigureAwait(false);
        if (status[0] != 0)
            throw new InvalidOperationException("VNC server rejected VeNCrypt 0.2 negotiation.");

        var countBuf = new byte[1];
        await stream.ReadExactlyAsync(countBuf, ct).ConfigureAwait(false);
        if (countBuf[0] == 0)
            throw new InvalidOperationException("VNC server offered no VeNCrypt subtypes.");

        var subBytes = new byte[countBuf[0] * 4];
        await stream.ReadExactlyAsync(subBytes, ct).ConfigureAwait(false);
        var subtypes = new uint[countBuf[0]];
        for (var i = 0; i < subtypes.Length; i++)
            subtypes[i] = BinaryPrimitives.ReadUInt32BigEndian(subBytes.AsSpan(i * 4, 4));

        var hasUser = !string.IsNullOrWhiteSpace(creds?.Username);
        var hasPass = !string.IsNullOrEmpty(creds?.Password);
        uint[] order = hasUser && hasPass
            ? [262, 259, 261, 258, 260, 257, 2, 1]
            : hasPass
                ? [261, 258, 262, 259, 260, 257, 2, 1]
                : [260, 257, 1, 261, 258, 2, 262, 259];

        uint chosen = 0;
        foreach (var candidate in order)
        {
            if (Array.IndexOf(subtypes, candidate) >= 0)
            {
                chosen = candidate;
                break;
            }
        }
        if (chosen == 0)
            throw new InvalidOperationException($"No supported VeNCrypt subtype offered ({string.Join(", ", subtypes)}).");

        var pickBuf = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(pickBuf, chosen);
        await stream.WriteAsync(pickBuf, ct).ConfigureAwait(false);

        await stream.ReadExactlyAsync(status, ct).ConfigureAwait(false);
        if (status[0] != 1)
            throw new InvalidOperationException($"VNC server rejected VeNCrypt subtype {chosen}.");

        Stream active = stream;
        if (chosen is 257 or 258 or 259 or 260 or 261 or 262)
        {
            // User explicitly approved this remote target; X509 subtypes (260-262) require a certificate,
            // while anonymous TLS subtypes (257-259) negotiate without a certificate per VeNCrypt spec.
            var allowAnonymous = chosen is 257 or 258 or 259;
#pragma warning disable IDISP001 // Ownership transferred to caller on success, disposed in catch on failure
            var ssl = new SslStream(stream, false, (_, cert, _, _) => allowAnonymous || cert is not null);
#pragma warning restore IDISP001
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = target.Host ?? target.PeerName ?? "vnc"
                }, ct).ConfigureAwait(false);
                active = ssl;
            }
            catch
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        switch (chosen)
        {
            case 1 or 257 or 260: // None
                await ReadSecurityResultAsync(active, ct).ConfigureAwait(false);
                break;
            case 2 or 258 or 261: // VNC DES
                await AuthenticateVncDesAsync(active, creds?.Password, ct).ConfigureAwait(false);
                await ReadSecurityResultAsync(active, ct).ConfigureAwait(false);
                break;
            case 259 or 262: // Plain (username + password over TLS)
            {
                var u = Encoding.UTF8.GetBytes(creds?.Username ?? string.Empty);
                var p = Encoding.UTF8.GetBytes(creds?.Password ?? string.Empty);
                try
                {
                    if (u.Length == 0 || p.Length == 0)
                        throw new InvalidOperationException("VNC server requires both username and password.");
                    var plain = new byte[8 + u.Length + p.Length];
                    BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(0, 4), (uint)u.Length);
                    BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(4, 4), (uint)p.Length);
                    u.CopyTo(plain, 8);
                    p.CopyTo(plain, 8 + u.Length);
                    try
                    {
                        await active.WriteAsync(plain, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plain);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(u);
                    CryptographicOperations.ZeroMemory(p);
                }
                await ReadSecurityResultAsync(active, ct).ConfigureAwait(false);
                break;
            }
        }

        return active;
    }

    private static async Task ReadSecurityResultAsync(Stream stream, CancellationToken ct)
    {
        var res = new byte[4];
        await stream.ReadExactlyAsync(res, ct).ConfigureAwait(false);
        var code = BinaryPrimitives.ReadUInt32BigEndian(res);
        if (code == 0) return;

        string? detail = null;
        try
        {
            using var reasonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reasonCts.CancelAfter(TimeSpan.FromSeconds(2));
            detail = await ReadReasonStringAsync(stream, reasonCts.Token).ConfigureAwait(false);
        }
        catch { }

        throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
            ? "VNC authentication failed (wrong username or password)."
            : $"VNC authentication failed: {detail}");
    }

    private static async Task<string> ReadReasonStringAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        await stream.ReadExactlyAsync(lenBuf, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len == 0 || len > 4096) return "Connection rejected";
        var bytes = new byte[len];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes).Trim();
    }

    private async Task ReadLoopAsync()
    {
        var ct = _lifetime.Token;
        var msgType = new byte[1];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(msgType, ct).ConfigureAwait(false);
                switch (msgType[0])
                {
                    case 0: // FramebufferUpdate
                        await HandleFramebufferUpdateAsync(ct).ConfigureAwait(false);
                        break;
                    case 1: // SetColourMapEntries
                    {
                        var hdr = new byte[5];
                        await _stream.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
                        var count = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(3, 2));
                        if (count > 0) await SkipExactAsync(count * 6, ct).ConfigureAwait(false);
                        break;
                    }
                    case 2: // Bell
                        break;
                    case 3: // ServerCutText
                    {
                        var hdr = new byte[7];
                        await _stream.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
                        var len = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(3, 4));
                        if (len > 2 * 1024 * 1024)
                        {
                            await SkipExactAsync((int)Math.Min(len, int.MaxValue), ct).ConfigureAwait(false);
                        }
                        else if (len > 0)
                        {
                            var textBytes = new byte[len];
                            await _stream.ReadExactlyAsync(textBytes, ct).ConfigureAwait(false);
                            lock (_fbLock) _clipboardText = Encoding.Latin1.GetString(textBytes);
                        }
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Unexpected VNC server message type {msgType[0]}.");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _fatalError = ex;
            TaskCompletionSource<long>? waiter;
            lock (_fbLock)
            {
                waiter = _frameWaiter;
                _frameWaiter = null;
            }
            waiter?.TrySetException(ex);
            OnDisconnected?.Invoke(ex.Message);
        }
    }

    private async Task HandleFramebufferUpdateAsync(CancellationToken ct)
    {
        var hdr = new byte[3];
        await _stream.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
        var rectCount = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(1, 2));
        var rectHdr = new byte[12];
        var receivedPixels = false;

        for (var i = 0; i < rectCount; i++)
        {
            await _stream.ReadExactlyAsync(rectHdr, ct).ConfigureAwait(false);
            var x = BinaryPrimitives.ReadUInt16BigEndian(rectHdr.AsSpan(0, 2));
            var y = BinaryPrimitives.ReadUInt16BigEndian(rectHdr.AsSpan(2, 2));
            var w = BinaryPrimitives.ReadUInt16BigEndian(rectHdr.AsSpan(4, 2));
            var h = BinaryPrimitives.ReadUInt16BigEndian(rectHdr.AsSpan(6, 2));
            var encoding = BinaryPrimitives.ReadInt32BigEndian(rectHdr.AsSpan(8, 4));

            switch (encoding)
            {
                case EncodingDesktopSize:
                    ResizeFramebuffer(w, h);
                    receivedPixels = false;
                    break;

                case EncodingExtendedDesktopSize:
                {
                    var extHdr = new byte[4];
                    await _stream.ReadExactlyAsync(extHdr, ct).ConfigureAwait(false);
                    var numScreens = extHdr[0];
                    if (numScreens > 0) await SkipExactAsync(numScreens * 16, ct).ConfigureAwait(false);
                    ResizeFramebuffer(w, h);
                    receivedPixels = false;
                    break;
                }

                case EncodingRaw:
                {
                    var byteLen = w * h * 4;
                    var raw = new byte[byteLen];
                    await _stream.ReadExactlyAsync(raw, ct).ConfigureAwait(false);
                    BlitRgba(x, y, w, h, raw);
                    receivedPixels = true;
                    break;
                }

                case EncodingCopyRect:
                {
                    var srcPos = new byte[4];
                    await _stream.ReadExactlyAsync(srcPos, ct).ConfigureAwait(false);
                    var srcX = BinaryPrimitives.ReadUInt16BigEndian(srcPos.AsSpan(0, 2));
                    var srcY = BinaryPrimitives.ReadUInt16BigEndian(srcPos.AsSpan(2, 2));
                    CopyRect(srcX, srcY, x, y, w, h);
                    receivedPixels = true;
                    break;
                }

                case EncodingZlib:
                {
                    var lenBuf = new byte[4];
                    await _stream.ReadExactlyAsync(lenBuf, ct).ConfigureAwait(false);
                    var compLen = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
                    if (compLen > 32 * 1024 * 1024)
                        throw new InvalidDataException("VNC Zlib rectangle exceeded 32 MiB.");
                    var compressed = new byte[compLen];
                    await _stream.ReadExactlyAsync(compressed, ct).ConfigureAwait(false);
                    var raw = DecompressZlibRectangle(compressed, w * h * 4);
                    BlitRgba(x, y, w, h, raw);
                    receivedPixels = true;
                    break;
                }

                default:
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Unsupported VNC rectangle encoding ({encoding})."));
            }
        }

        TaskCompletionSource<long>? waiter = null;
        long version = 0;
        lock (_fbLock)
        {
            if (receivedPixels)
            {
                _hasFirstFrame = true;
                version = ++_frameVersion;
                waiter = _frameWaiter;
                _frameWaiter = null;
            }
        }
        waiter?.TrySetResult(version);
    }

    private byte[] DecompressZlibRectangle(byte[] compressed, int expectedLength)
    {
        _zlibInput.Append(compressed);
        _zlibDecompressor ??= new ZLibStream(_zlibInput, CompressionMode.Decompress, leaveOpen: true);
        var raw = new byte[expectedLength];
        var offset = 0;
        var retriedFreshStream = false;
        while (offset < expectedLength)
        {
            var read = _zlibDecompressor.Read(raw, offset, expectedLength - offset);
            if (read <= 0)
            {
                if (!retriedFreshStream && offset == 0)
                {
                    retriedFreshStream = true;
                    _zlibDecompressor.Dispose();
                    _zlibDecompressor = new ZLibStream(_zlibInput, CompressionMode.Decompress, leaveOpen: true);
                    continue;
                }
                throw new InvalidDataException("Unexpected end of VNC Zlib rectangle stream.");
            }
            offset += read;
        }
        return raw;
    }

    private void ResizeFramebuffer(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Invalid VNC resize dimensions ({width}x{height})."));
        lock (_fbLock)
        {
            _width = width;
            _height = height;
            _rgba = new byte[width * height * 4];
            _hasFirstFrame = false;
        }
    }

    private void BlitRgba(int x, int y, int w, int h, byte[] raw)
    {
        lock (_fbLock)
        {
            if (x + w > _width || y + h > _height) return;
            var stride = _width * 4;
            var rowBytes = w * 4;
            for (var row = 0; row < h; row++)
            {
                var srcOffset = row * rowBytes;
                var dstOffset = (y + row) * stride + x * 4;
                raw.AsSpan(srcOffset, rowBytes).CopyTo(_rgba.AsSpan(dstOffset, rowBytes));
                // VNC 32bpp pads the 4th byte as unused (often 0); force opaque alpha=255.
                for (var p = dstOffset + 3; p < dstOffset + rowBytes; p += 4)
                    _rgba[p] = 255;
            }
        }
    }

    private void CopyRect(int srcX, int srcY, int dstX, int dstY, int w, int h)
    {
        lock (_fbLock)
        {
            if (srcX + w > _width || srcY + h > _height || dstX + w > _width || dstY + h > _height) return;
            var stride = _width * 4;
            var rowBytes = w * 4;
            var temp = new byte[rowBytes * h];
            for (var row = 0; row < h; row++)
                _rgba.AsSpan((srcY + row) * stride + srcX * 4, rowBytes).CopyTo(temp.AsSpan(row * rowBytes, rowBytes));
            for (var row = 0; row < h; row++)
                temp.AsSpan(row * rowBytes, rowBytes).CopyTo(_rgba.AsSpan((dstY + row) * stride + dstX * 4, rowBytes));
        }
    }

    private async Task SkipExactAsync(int count, CancellationToken ct)
    {
        var scratch = new byte[Math.Min(count, 8192)];
        var remaining = count;
        while (remaining > 0)
        {
            var chunk = Math.Min(remaining, scratch.Length);
            await _stream.ReadExactlyAsync(scratch.AsMemory(0, chunk), ct).ConfigureAwait(false);
            remaining -= chunk;
        }
    }

    private async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        EnsureAlive();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private Task SendFramebufferUpdateRequestAsync(bool incremental, int x, int y, int w, int h, CancellationToken ct)
    {
        var msg = new byte[10];
        msg[0] = 3; // FramebufferUpdateRequest
        msg[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)Math.Clamp(x, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), (ushort)Math.Clamp(y, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(6, 2), (ushort)Math.Clamp(w, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), (ushort)Math.Clamp(h, 0, ushort.MaxValue));
        return SendAsync(msg, ct);
    }

    private async Task WaitForNextFrameAsync(long afterVersion, TimeSpan timeout, CancellationToken ct)
    {
        Task<long> waitTask;
        lock (_fbLock)
        {
            if (_fatalError is not null) throw new InvalidOperationException($"VNC connection closed: {_fatalError.Message}", _fatalError);
            if (_frameVersion > afterVersion) return;
            _frameWaiter ??= new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _frameWaiter.Task;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        cts.CancelAfter(timeout);
        try
        {
            await waitTask.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for VNC framebuffer update.");
        }
    }

    private void EnsureAlive()
    {
        if (_disposed != 0)
            throw new InvalidOperationException("VNC Computer Use session has been closed.");
        if (_fatalError is not null)
            throw new InvalidOperationException($"VNC connection lost: {_fatalError.Message}", _fatalError);
    }

    public Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
        int w, h;
        lock (_fbLock) { w = _width; h = _height; }
        var rect = new ComputerRect { X = 0, Y = 0, Width = w, Height = h };
        return Task.FromResult<List<ComputerMonitorInfo>>([
            new ComputerMonitorInfo
            {
                Index = 0,
                Name = $"VNC · {_target.DisplayTarget}",
                IsPrimary = true,
                Bounds = rect,
                WorkArea = rect,
                ScaleFactor = 1.0
            }
        ]);
    }

    public Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        return Task.FromResult(new ComputerWindowsResponse { Platform = PlatformName, Windows = [] });
    }

    public Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
        => throw new InvalidOperationException("Window activation by ID is not available over VNC. Use computer_see/computer_do with visual coordinates or hotkeys.");

    public Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct)
        => throw new InvalidOperationException("Direct OS process launch is not available over VNC. Use hotkeys (e.g. Win+R or desktop launcher) via computer_do.");

    public async Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
    {
        EnsureAlive();
        int w, h;
        bool hasFirst;
        long beforeVersion;
        lock (_fbLock)
        {
            w = _width;
            h = _height;
            hasFirst = _hasFirstFrame;
            beforeVersion = _frameVersion;
        }

        await SendFramebufferUpdateRequestAsync(incremental: hasFirst, 0, 0, w, h, ct).ConfigureAwait(false);
        try
        {
            await WaitForNextFrameAsync(beforeVersion, hasFirst ? TimeSpan.FromMilliseconds(450) : TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException) when (hasFirst)
        {
            // No pixels changed on the remote desktop since the last frame; return current framebuffer.
        }

        byte[] copy;
        lock (_fbLock)
        {
            w = _width;
            h = _height;
            copy = new byte[_rgba.Length];
            Buffer.BlockCopy(_rgba, 0, copy, 0, _rgba.Length);
        }

        var bounds = new ComputerRect { X = 0, Y = 0, Width = w, Height = h };
        if (region is not null && region.Width > 0 && region.Height > 0)
        {
            var cx = Math.Clamp(region.X, 0, Math.Max(0, w - 1));
            var cy = Math.Clamp(region.Y, 0, Math.Max(0, h - 1));
            var cw = Math.Clamp(region.Width, 1, w - cx);
            var ch = Math.Clamp(region.Height, 1, h - cy);
            var crop = new ComputerRect { X = cx, Y = cy, Width = cw, Height = ch };
            return new RawScreenCapture(ComputerUseImageProcessor.CropRgba(copy, w, h, crop), cw, ch, crop, null, _desktopName);
        }

        return new RawScreenCapture(copy, w, h, bounds, null, _desktopName);
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        EnsureAlive();
        var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "move":
                await SendPointerAsync(_buttonMask, screenX ?? _cursorX, screenY ?? _cursorY, ct).ConfigureAwait(false);
                break;

            case "click":
            case "double_click":
            case "right_click":
            case "middle_click":
            {
                var x = screenX ?? _cursorX;
                var y = screenY ?? _cursorY;
                var btn = action switch
                {
                    "right_click" => (byte)4,
                    "middle_click" => (byte)2,
                    _ => ResolveMouseButtonMask(step.Button)
                };
                var clicks = action == "double_click" ? 2 : Math.Clamp(step.Clicks ?? 1, 1, 3);
                var modSyms = ResolveModifierKeySyms(step.Modifiers);
                await HoldKeysAsync(modSyms, true, ct).ConfigureAwait(false);
                try
                {
                    await SendPointerAsync(0, x, y, ct).ConfigureAwait(false);
                    for (var c = 0; c < clicks; c++)
                    {
                        await SendPointerAsync(btn, x, y, ct).ConfigureAwait(false);
                        await Task.Delay(25, ct).ConfigureAwait(false);
                        await SendPointerAsync(0, x, y, ct).ConfigureAwait(false);
                        if (c + 1 < clicks) await Task.Delay(45, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await HoldKeysAsync(modSyms, false, ct).ConfigureAwait(false);
                }
                break;
            }

            case "drag":
            {
                var fx = screenX ?? _cursorX;
                var fy = screenY ?? _cursorY;
                var tx = toScreenX ?? fx;
                var ty = toScreenY ?? fy;
                var btn = ResolveMouseButtonMask(step.Button);
                var steps = Math.Clamp(step.Steps ?? 12, 2, 60);
                var stepDelay = Math.Max(4, Math.Clamp(step.DurationMs ?? 220, 40, 3000) / steps);
                var modSyms = ResolveModifierKeySyms(step.Modifiers);
                await HoldKeysAsync(modSyms, true, ct).ConfigureAwait(false);
                try
                {
                    await SendPointerAsync(0, fx, fy, ct).ConfigureAwait(false);
                    await SendPointerAsync(btn, fx, fy, ct).ConfigureAwait(false);
                    for (var i = 1; i <= steps; i++)
                    {
                        var px = fx + (tx - fx) * i / steps;
                        var py = fy + (ty - fy) * i / steps;
                        await Task.Delay(stepDelay, ct).ConfigureAwait(false);
                        await SendPointerAsync(btn, px, py, ct).ConfigureAwait(false);
                    }
                    await SendPointerAsync(0, tx, ty, ct).ConfigureAwait(false);
                }
                finally
                {
                    await HoldKeysAsync(modSyms, false, ct).ConfigureAwait(false);
                }
                break;
            }

            case "draw_path":
            {
                if (step.Points is null || step.Points.Count < 2) return;
                var offX = screenX ?? 0;
                var offY = screenY ?? 0;
                var btn = ResolveMouseButtonMask(step.Button);
                var first = step.Points[0];
                await SendPointerAsync(0, first[0] + offX, first[1] + offY, ct).ConfigureAwait(false);
                await SendPointerAsync(btn, first[0] + offX, first[1] + offY, ct).ConfigureAwait(false);
                for (var i = 1; i < step.Points.Count; i++)
                {
                    var pt = step.Points[i];
                    await Task.Delay(12, ct).ConfigureAwait(false);
                    await SendPointerAsync(btn, pt[0] + offX, pt[1] + offY, ct).ConfigureAwait(false);
                }
                var last = step.Points[^1];
                await SendPointerAsync(0, last[0] + offX, last[1] + offY, ct).ConfigureAwait(false);
                break;
            }

            case "mousewheel":
            {
                var x = screenX ?? _cursorX;
                var y = screenY ?? _cursorY;
                await SendPointerAsync(0, x, y, ct).ConfigureAwait(false);
                var dy = step.DeltaY ?? 0;
                var dx = step.DeltaX ?? 0;
                if (dy != 0)
                {
                    byte mask = dy > 0 ? (byte)8 : (byte)16;
                    var count = Math.Clamp(Math.Abs(dy), 1, 20);
                    for (var i = 0; i < count; i++)
                    {
                        await SendPointerAsync(mask, x, y, ct).ConfigureAwait(false);
                        await SendPointerAsync(0, x, y, ct).ConfigureAwait(false);
                    }
                }
                if (dx != 0)
                {
                    byte mask = dx < 0 ? (byte)32 : (byte)64;
                    var count = Math.Clamp(Math.Abs(dx), 1, 20);
                    for (var i = 0; i < count; i++)
                    {
                        await SendPointerAsync(mask, x, y, ct).ConfigureAwait(false);
                        await SendPointerAsync(0, x, y, ct).ConfigureAwait(false);
                    }
                }
                break;
            }

            case "text_input":
            {
                var text = step.Text ?? string.Empty;
                var idx = 0;
                while (idx < text.Length)
                {
                    var status = Rune.DecodeFromUtf16(text.AsSpan(idx), out var rune, out var consumed);
                    idx += Math.Max(1, consumed);
                    if (status != System.Buffers.OperationStatus.Done) continue;
                    var keysym = RuneToX11KeySym(rune);
                    await SendKeyAsync(keysym, true, ct).ConfigureAwait(false);
                    await SendKeyAsync(keysym, false, ct).ConfigureAwait(false);
                }
                if (step.PressEnter)
                {
                    await SendKeyAsync(0xFF0D, true, ct).ConfigureAwait(false);
                    await SendKeyAsync(0xFF0D, false, ct).ConfigureAwait(false);
                }
                break;
            }

            case "hotkey":
            {
                var keys = ParseHotkeyKeySyms(step.Keys ?? string.Empty);
                if (keys.Count == 0) throw new ArgumentException("hotkey requires keys.");
                await HoldKeysAsync(keys, true, ct).ConfigureAwait(false);
                try
                {
                    await Task.Delay(25, ct).ConfigureAwait(false);
                }
                finally
                {
                    await HoldKeysAsync(keys, false, ct).ConfigureAwait(false);
                }
                break;
            }

            default:
                throw new ArgumentException($"Unsupported VNC input action '{action}'.");
        }
    }

    private static byte ResolveMouseButtonMask(string? button) => (button ?? "left").Trim().ToLowerInvariant() switch
    {
        "right" => 4,
        "middle" => 2,
        _ => 1
    };

    private async Task SendPointerAsync(byte buttonMask, int x, int y, CancellationToken ct)
    {
        int w, h;
        lock (_fbLock) { w = _width; h = _height; }
        var cx = Math.Clamp(x, 0, Math.Max(0, w - 1));
        var cy = Math.Clamp(y, 0, Math.Max(0, h - 1));
        _cursorX = cx;
        _cursorY = cy;
        _buttonMask = buttonMask;
        var msg = new byte[6];
        msg[0] = 5; // PointerEvent
        msg[1] = buttonMask;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)cx);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), (ushort)cy);
        await SendAsync(msg, ct).ConfigureAwait(false);
    }

    private async Task SendKeyAsync(uint keysym, bool down, CancellationToken ct)
    {
        if (down) _heldKeys.Add(keysym); else _heldKeys.Remove(keysym);
        var msg = new byte[8];
        msg[0] = 4; // KeyEvent
        msg[1] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), keysym);
        await SendAsync(msg, ct).ConfigureAwait(false);
    }

    private async Task HoldKeysAsync(IReadOnlyList<uint> keysyms, bool down, CancellationToken ct)
    {
        if (down)
        {
            for (var i = 0; i < keysyms.Count; i++)
                await SendKeyAsync(keysyms[i], true, ct).ConfigureAwait(false);
        }
        else
        {
            for (var i = keysyms.Count - 1; i >= 0; i--)
                await SendKeyAsync(keysyms[i], false, ct).ConfigureAwait(false);
        }
    }

    internal static uint RuneToX11KeySym(Rune rune) => rune.Value switch
    {
        '\n' or '\r' => 0xFF0D,
        '\t' => 0xFF09,
        '\b' => 0xFF08,
        >= 0x20 and <= 0x7E => (uint)rune.Value,
        _ => 0x01000000u | (uint)rune.Value
    };

    private static List<uint> ResolveModifierKeySyms(List<string>? modifiers)
    {
        var list = new List<uint>();
        if (modifiers is null) return list;
        foreach (var mod in modifiers)
        {
            var sym = KeyNameToX11KeySym(mod);
            if (sym != 0) list.Add(sym);
        }
        return list;
    }

    internal static List<uint> ParseHotkeyKeySyms(string combo)
    {
        var tokens = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hasShift = tokens.Any(static t => t.Equals("shift", StringComparison.OrdinalIgnoreCase)
            || t.Equals("lshift", StringComparison.OrdinalIgnoreCase)
            || t.Equals("rshift", StringComparison.OrdinalIgnoreCase));
        var list = new List<uint>();
        foreach (var token in tokens)
        {
            uint sym;
            if (token.Length == 1)
            {
                var ch = !hasShift && char.IsAsciiLetterUpper(token[0])
                    ? char.ToLowerInvariant(token[0])
                    : token[0];
                sym = RuneToX11KeySym(new Rune(ch));
            }
            else
            {
                sym = KeyNameToX11KeySym(token);
            }
            if (sym != 0) list.Add(sym);
        }
        return list;
    }

    internal static uint KeyNameToX11KeySym(string key) => key.Trim().ToLowerInvariant() switch
    {
        "ctrl" or "control" or "lctrl" => 0xFFE3,
        "rctrl" => 0xFFE4,
        "shift" or "lshift" => 0xFFE1,
        "rshift" => 0xFFE2,
        "alt" or "option" or "lalt" => 0xFFE9,
        "ralt" or "altgr" => 0xFFEA,
        "win" or "meta" or "cmd" or "command" or "super" => 0xFFEB,
        "enter" or "return" => 0xFF0D,
        "tab" => 0xFF09,
        "esc" or "escape" => 0xFF1B,
        "backspace" or "back" => 0xFF08,
        "delete" or "del" => 0xFFFF,
        "insert" or "ins" => 0xFF63,
        "space" => 0x0020,
        "up" or "arrowup" => 0xFF52,
        "down" or "arrowdown" => 0xFF54,
        "left" or "arrowleft" => 0xFF51,
        "right" or "arrowright" => 0xFF53,
        "home" => 0xFF50,
        "end" => 0xFF57,
        "pageup" or "pgup" => 0xFF55,
        "pagedown" or "pgdn" => 0xFF56,
        "capslock" => 0xFFE5,
        "printscreen" or "prtsc" => 0xFF61,
        "f1" => 0xFFBE,
        "f2" => 0xFFBF,
        "f3" => 0xFFC0,
        "f4" => 0xFFC1,
        "f5" => 0xFFC2,
        "f6" => 0xFFC3,
        "f7" => 0xFFC4,
        "f8" => 0xFFC5,
        "f9" => 0xFFC6,
        "f10" => 0xFFC7,
        "f11" => 0xFFC8,
        "f12" => 0xFFC9,
        _ when key.Trim().Length == 1 => RuneToX11KeySym(new Rune(key.Trim()[0])),
        _ => 0
    };

    public Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct)
        => Task.FromResult((_cursorX, _cursorY));

    public Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
        => SendPointerAsync(_buttonMask, x, y, ct);

    public Task<string?> GetFocusedWindowIdAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<string> ReadClipboardTextAsync(CancellationToken ct)
    {
        lock (_fbLock) return Task.FromResult(_clipboardText);
    }

    public async Task WriteClipboardTextAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.Latin1.GetBytes(text ?? string.Empty);
        var msg = new byte[8 + bytes.Length];
        msg[0] = 6; // ClientCutText
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), (uint)bytes.Length);
        bytes.CopyTo(msg, 8);
        await SendAsync(msg, ct).ConfigureAwait(false);
        lock (_fbLock) _clipboardText = text ?? string.Empty;
    }

    public Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct)
        => Task.FromResult<List<ComputerUiNode>>([]);

    public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct)
        => Task.FromResult(false);

    public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct)
        => Task.FromResult(false);

    public Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
        => Task.FromResult(false);

    public void ReleaseAllInput()
    {
        if (_disposed != 0) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            if (_buttonMask != 0)
                SendPointerAsync(0, _cursorX, _cursorY, cts.Token).GetAwaiter().GetResult();
            foreach (var key in _heldKeys.ToArray())
                SendKeyAsync(key, false, cts.Token).GetAwaiter().GetResult();
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime.Cancel(); } catch { }
        try { _zlibDecompressor?.Dispose(); } catch { }
        try { _zlibInput.Dispose(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        try { _peerWs?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        _writeLock.Dispose();
        _lifetime.Dispose();
    }

    /// <summary>Feed-on-demand buffer stream backing a single persistent VNC ZLibStream.</summary>
    private sealed class ZlibChunkStream : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private byte[]? _current;
        private int _offset;

        public void Append(byte[] chunk)
        {
            if (chunk.Length > 0) _chunks.Enqueue(chunk);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var total = 0;
            while (total < count)
            {
                if (_current is null || _offset >= _current.Length)
                {
                    if (!_chunks.TryDequeue(out _current)) break;
                    _offset = 0;
                }
                var take = Math.Min(count - total, _current.Length - _offset);
                Buffer.BlockCopy(_current, _offset, buffer, offset + total, take);
                _offset += take;
                total += take;
            }
            return total;
        }
    }

    /// <summary>Adapts a binary ConnectOutgoingWebSocket into a continuous byte Stream for RFB over Link v3.</summary>
    private sealed class PeerWebSocketStream(ConnectOutgoingWebSocket peer) : Stream
    {
        private ReadOnlyMemory<byte> _pending;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _pending.Length)
            {
                if (!await peer.Incoming.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (!peer.Incoming.TryRead(out var msg)) continue;
                await peer.AcknowledgeAsync(cancellationToken).ConfigureAwait(false);
                if (msg.Payload.Length == 0) continue;
                _pending = msg.Payload;
                _offset = 0;
            }
            var take = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.Slice(_offset, take).CopyTo(buffer);
            _offset += take;
            return take;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => new(peer.SendAsync(buffer, true, cancellationToken));
    }
}
