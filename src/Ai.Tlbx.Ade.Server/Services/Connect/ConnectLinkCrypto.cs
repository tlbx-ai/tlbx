using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>tlbx Link v2 key hierarchy and record/handshake cryptography (connect.tlbx.ai docs/PROTOCOL.md).</summary>
internal static class ConnectLinkCrypto
{
    internal const string KeyPrefix = "tlbx-k2-";
    internal const int KeySize = 32;
    internal const int NonceSize = 32;
    internal const int RecordIvSize = 12;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int EncodedKeyBytes = KeySize + 2;

    internal static string Encode(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);

    /// <summary>Strict base64url without padding; non-canonical encodings are rejected.</summary>
    internal static byte[] Decode(string? value, int maximum = 16384)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maximum || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("Invalid Link encoding.");
        byte[] bytes;
        try { bytes = Base64Url.DecodeFromChars(value); }
        catch (FormatException) { throw new InvalidDataException("Invalid Link encoding."); }
        if (Base64Url.EncodeToString(bytes) != value) throw new InvalidDataException("Invalid Link encoding.");
        return bytes;
    }

    internal static bool IsDeviceId(string? value) => value is { Length: 32 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
    internal static bool IsHostToken(string? value) => value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>The Link origin O: lowercase scheme and host, default port omitted, no trailing slash.</summary>
    internal static string Origin(string? serverUrl) => ConnectRequestPolicy.NormalizeServerUrl(serverUrl).GetLeftPart(UriPartial.Authority);

    internal static string FormatRootKey(ReadOnlySpan<byte> root)
    {
        if (root.Length != KeySize) throw new ArgumentException("A Link key has 32 bytes.", nameof(root));
        Span<byte> bytes = stackalloc byte[EncodedKeyBytes];
        try
        {
            root.CopyTo(bytes);
            Checksum(root, bytes[KeySize..]);
            var body = Base32(bytes);
            var text = new StringBuilder(KeyPrefix, KeyPrefix.Length + body.Length + body.Length / 5);
            for (var offset = 0; offset < body.Length; offset += 5)
            {
                if (offset > 0) text.Append('-');
                text.Append(body, offset, Math.Min(5, body.Length - offset));
            }
            return text.ToString();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Parses a pasted Link key. Whitespace, dashes and letter case are ignored after the prefix.</summary>
    internal static byte[] ParseRootKey(string? text)
    {
        var value = (text ?? "").Trim();
        if (!value.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Paste a Link key in the format tlbx-k2-….");
        var body = new StringBuilder(64);
        foreach (var character in value.AsSpan(KeyPrefix.Length))
        {
            if (char.IsWhiteSpace(character) || character == '-') continue;
            if (body.Length >= 64) throw new InvalidDataException("The Link key does not have the expected length.");
            body.Append(char.ToUpperInvariant(character));
        }
        var bytes = FromBase32(body.ToString());
        try
        {
            if (bytes.Length != EncodedKeyBytes) throw new InvalidDataException("The Link key does not have the expected length.");
            Span<byte> expected = stackalloc byte[2];
            Checksum(bytes.AsSpan(0, KeySize), expected);
            if (!CryptographicOperations.FixedTimeEquals(expected, bytes.AsSpan(KeySize)))
                throw new InvalidDataException("The Link key checksum does not match. Check the input.");
            return bytes[..KeySize];
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string VaultToken(ReadOnlySpan<byte> root, string origin)
    {
        var bytes = Derive(root, "tlbx-link/v2/vault|" + origin);
        try { return Encode(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static byte[] TunnelKey(ReadOnlySpan<byte> root, string origin, string deviceId) =>
        Derive(root, $"tlbx-link/v2/tunnel|{origin}|{CheckDevice(deviceId)}");

    internal static byte[] RecordKey(ReadOnlySpan<byte> root, string origin, string deviceId) =>
        Derive(root, $"tlbx-link/v2/record|{origin}|{CheckDevice(deviceId)}");

    /// <summary>record = b64u(iv ‖ AES-256-GCM(recordKey, iv, aad, UTF-8(JSON {"name"}))).</summary>
    internal static string EncryptRecord(ReadOnlySpan<byte> recordKey, string origin, string deviceId, string name, ReadOnlySpan<byte> iv = default)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new ConnectRecordPayload(name), ConnectJsonContext.Default.ConnectRecordPayload);
        var sealedRecord = new byte[RecordIvSize + plaintext.Length + AesGcm.TagByteSizes.MaxSize];
        if (iv.IsEmpty) RandomNumberGenerator.Fill(sealedRecord.AsSpan(0, RecordIvSize));
        else if (iv.Length == RecordIvSize) iv.CopyTo(sealedRecord);
        else throw new ArgumentException("A record IV has 12 bytes.", nameof(iv));
        using var aes = new AesGcm(recordKey, AesGcm.TagByteSizes.MaxSize);
        aes.Encrypt(sealedRecord.AsSpan(0, RecordIvSize), plaintext, sealedRecord.AsSpan(RecordIvSize, plaintext.Length),
            sealedRecord.AsSpan(RecordIvSize + plaintext.Length), Encoding.UTF8.GetBytes($"tlbx-link/v2/record|{origin}|{CheckDevice(deviceId)}"));
        return Encode(sealedRecord);
    }

    internal static byte[] HostProof(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> transcript) =>
        HMACSHA256.HashData(psk, [.. "tlbx-link/v2/host|"u8, .. transcript]);

    internal static byte[] BrowserProof(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> transcript, ReadOnlySpan<byte> browserNonce) =>
        HMACSHA256.HashData(psk, [.. "tlbx-link/v2/browser|"u8, .. transcript, .. browserNonce]);

    /// <summary>K_c2h, K_h2c and K_bulk with salt = SHA-256(T ‖ Nb). The caller zeroes the returned keys.</summary>
    internal static (byte[] ClientToHost, byte[] HostToClient, byte[] Bulk) ChannelKeys(ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> transcript, ReadOnlySpan<byte> browserNonce)
    {
        var salt = SHA256.HashData([.. transcript, .. browserNonce]);
        return (Derive(psk, "tlbx-link/v2/channel|c2h", salt), Derive(psk, "tlbx-link/v2/channel|h2c", salt),
            Derive(psk, "tlbx-link/v2/channel|h2c-bulk", salt));
    }

    private static byte[] Derive(ReadOnlySpan<byte> key, string info, ReadOnlySpan<byte> salt = default)
    {
        var output = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, output, salt, Encoding.UTF8.GetBytes(info));
        return output;
    }

    private static string CheckDevice(string deviceId) =>
        IsDeviceId(deviceId) ? deviceId : throw new ArgumentException("Invalid Link computer identifier.", nameof(deviceId));

    private static void Checksum(ReadOnlySpan<byte> root, Span<byte> destination)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData([.. "tlbx-link-key-v2"u8, .. root], hash);
        hash[..2].CopyTo(destination);
    }

    private static string Base32(ReadOnlySpan<byte> bytes)
    {
        var output = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int bits = 0, value = 0;
        foreach (var current in bytes)
        {
            value = ((value << 8) | current) & 0xffff;
            bits += 8;
            while (bits >= 5) { output.Append(Alphabet[(value >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) output.Append(Alphabet[(value << (5 - bits)) & 31]);
        return output.ToString();
    }

    private static byte[] FromBase32(string text)
    {
        var output = new byte[text.Length * 5 / 8];
        int bits = 0, value = 0, count = 0;
        foreach (var character in text)
        {
            var index = Alphabet.IndexOf(character, StringComparison.Ordinal);
            if (index < 0) throw new InvalidDataException("The Link key contains invalid characters.");
            value = ((value << 5) | index) & 0xffff;
            bits += 5;
            if (bits >= 8) { output[count++] = (byte)(value >> (bits - 8)); bits -= 8; }
        }
        if (bits > 0 && (value & ((1 << bits) - 1)) != 0) throw new InvalidDataException("The Link key is incomplete.");
        return output;
    }
}

/// <summary>AES-256-GCM for one DataChannel direction with an implicit 64-bit message counter.</summary>
internal sealed class ConnectFrameCipher : IDisposable
{
    internal const int TagSize = 16;
    private readonly AesGcm _aes;
    private readonly Lock _gate = new();
    private ulong _counter;

    public ConnectFrameCipher(ReadOnlySpan<byte> key) => _aes = new AesGcm(key, TagSize);

    public byte[] Seal(ReadOnlySpan<byte> frame)
    {
        var output = new byte[frame.Length + TagSize];
        lock (_gate)
        {
            Span<byte> iv = stackalloc byte[12];
            NextIv(iv);
            _aes.Encrypt(iv, frame, output.AsSpan(0, frame.Length), output.AsSpan(frame.Length));
        }
        return output;
    }

    public byte[] Open(ReadOnlySpan<byte> message)
    {
        if (message.Length <= TagSize) throw new InvalidDataException("Link frame is too short.");
        var output = new byte[message.Length - TagSize];
        lock (_gate)
        {
            Span<byte> iv = stackalloc byte[12];
            NextIv(iv);
            try { _aes.Decrypt(iv, message[..output.Length], message[output.Length..], output); }
            catch (CryptographicException) { throw new InvalidDataException("A Link frame could not be authenticated."); }
        }
        return output;
    }

    private void NextIv(Span<byte> iv)
    {
        if (_counter == ulong.MaxValue) throw new InvalidDataException("The Link channel reached its message limit.");
        iv[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(iv[4..], _counter++);
    }

    public void Dispose() => _aes.Dispose();
}
