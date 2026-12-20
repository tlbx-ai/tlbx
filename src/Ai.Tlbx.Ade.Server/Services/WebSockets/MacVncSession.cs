using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

internal readonly record struct VncViewport(int Width, int Height)
{
    internal static VncViewport? Parse(IQueryCollection query)
    {
        static int Dimension(string value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size is >= 1 and <= 16384
                ? size : 0;
        var width = Dimension(query["viewWidth"].ToString());
        var height = Dimension(query["viewHeight"].ToString());
        return width > 0 && height > 0 ? new VncViewport(width, height) : null;
    }

    internal string Query => FormattableString.Invariant($"&viewWidth={Width}&viewHeight={Height}");

    // Fit in physical viewer pixels without enlarging the source.
    internal VncViewport Fit(int width, int height)
    {
        var scale = Math.Min(1, Math.Min((double)Width / width, (double)Height / height));
        return new(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}

// Only use extensions advertised by the viewer. Tight's JPEG subencoding
// requires a quality level. Standalone JPEG has its own RFB encoding.
internal sealed record VncEncodings(bool TightJpeg = false, bool Jpeg = false, bool Continuous = false, double Quality = 0.82)
{
    internal static VncEncodings Parse(ReadOnlySpan<byte> encodings)
    {
        var tight = false;
        var jpeg = false;
        var continuous = false;
        var fence = false;
        int? level = null;
        for (var i = 0; i < encodings.Length; i += 4)
        {
            var encoding = BinaryPrimitives.ReadInt32BigEndian(encodings[i..]);
            tight |= encoding == 7;
            jpeg |= encoding == 21;
            continuous |= encoding == -313;
            fence |= encoding == -312;
            if (encoding is >= -32 and <= -23) level = encoding + 32;
        }
        var tightJpeg = tight && level.HasValue;
        return new(tightJpeg, jpeg, continuous && fence && (tightJpeg || jpeg),
            Math.Min(0.95, 0.4 + (level ?? 6) * 0.07));
    }
}

/// <summary>Stream the authenticated Mac desktop as standard RFB updates before the bytes enter Link.</summary>
internal sealed class MacVncSession(Stream server, WebSocket viewer, VncFramebuffer initialScreen) : IDisposable
{
    private const int MaxFramesInFlight = 3;
    private readonly SemaphoreSlim _macWrite = new(1, 1);
    private readonly SemaphoreSlim _viewerWrite = new(1, 1);
    private readonly byte[] _request = [3, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private readonly byte[] _streamArea = new byte[8];
    private readonly byte[] _fence = [248, 0, 0, 0, 128, 0, 0, 1, 4, 0, 0, 0, 0];
    private VncFramebuffer _screen = initialScreen;
    private volatile VncEncodings _encodings = new();
    private bool _offered;
    private volatile bool _streaming;
    private volatile TaskCompletionSource? _resume;
    private bool _pending;
    private bool _refresh;
    private volatile uint _sent;
    private volatile uint _confirmed;

    public void Dispose()
    {
        _macWrite.Dispose();
        _viewerWrite.Dispose();
    }

    // Relay RFB 3.8 initialization unmodified up to the ServerInit dimensions.
    // Unknown servers and authentication methods continue as an opaque byte stream.
    internal static async Task<MacVncSession?> TryStartAsync(
        Stream server, WebSocket viewer, VncViewport viewport, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task FromMacAsync(int count)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await server.ReadExactlyAsync(buffer.AsMemory(0, count), timeout.Token);
            await viewer.SendAsync(buffer.AsMemory(0, count), WebSocketMessageType.Binary, true, timeout.Token);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        async Task ToMacAsync(int count)
        {
            await ReadViewerAsync(viewer, buffer.AsMemory(0, count), ct);
            await server.WriteAsync(buffer.AsMemory(0, count), ct);
        }

        await FromMacAsync(12);
        if (!buffer.AsSpan(0, 12).SequenceEqual("RFB 003.889\n"u8)) return null;
        await ToMacAsync(12);
        if (!buffer.AsSpan(0, 12).SequenceEqual("RFB 003.008\n"u8)) return null;
        await FromMacAsync(1);
        if (buffer[0] == 0) return null;
        await FromMacAsync(buffer[0]);
        await ToMacAsync(1);
        switch (buffer[0])
        {
            case 30: // Apple Remote Desktop. The challenge and encrypted reply stay opaque.
                await FromMacAsync(4);
                var length = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
                if (length is 0 or > 4096) return null;
                await FromMacAsync(length * 2);
                await ToMacAsync(length + 128);
                break;
            case 2: // VNC password
                await FromMacAsync(16);
                await ToMacAsync(16);
                break;
            default:
                return null;
        }
        await FromMacAsync(4);
        if (BinaryPrimitives.ReadUInt32BigEndian(buffer) != 0) return null;
        await ToMacAsync(1); // ClientInit
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await server.ReadExactlyAsync(buffer.AsMemory(0, 24), timeout.Token);
        var width = BinaryPrimitives.ReadUInt16BigEndian(buffer);
        var height = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
        var nameLength = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(20));
        if (width == 0 || height == 0 || (long)width * height > VncFramebuffer.MaximumPixels || nameLength > buffer.Length)
        {
            await viewer.SendAsync(buffer.AsMemory(0, 24), WebSocketMessageType.Binary, true, ct);
            return null;
        }
        var screen = new VncFramebuffer(width, height, viewport);
        screen.WriteSize(buffer);
        await viewer.SendAsync(buffer.AsMemory(0, 24), WebSocketMessageType.Binary, true, ct);
        if (nameLength > 0) await FromMacAsync((int)nameLength);
        return new MacVncSession(server, viewer, screen);
    }

    // WebSocket boundaries need not match RFB messages.
    private static async ValueTask ReadViewerAsync(WebSocket socket, Memory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            var part = await socket.ReceiveAsync(data, ct);
            if (part.MessageType != WebSocketMessageType.Binary) throw new EndOfStreamException();
            data = data[part.Count..];
        }
    }

    internal async Task ToServerAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (true)
        {
            await ReadViewerAsync(viewer, buffer.AsMemory(0, 1), ct);
            var length = buffer[0] switch
            {
                0 => 20, 2 => 4, 3 => 10, 4 => 8, 5 => 6, 6 => 8,
                150 when _offered => 10, 248 when _offered => 9,
                _ => throw new InvalidDataException("Unexpected VNC viewer message.")
            };
            await ReadViewerAsync(viewer, buffer.AsMemory(1, length - 1), ct);
            switch (buffer[0])
            {
                case 0: // noVNC requests RGBX, 8 bits per component
                    if (!buffer.AsSpan(4, 13).SequenceEqual(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 0, 8, 16 }))
                        throw new InvalidDataException("Unexpected VNC pixel format.");
                    break;
                case 2: // Raw rectangles only on loopback. Keep resize notifications.
                    var bytes = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2)) * 4;
                    if (bytes > buffer.Length) throw new InvalidDataException("Too many VNC encodings.");
                    await ReadViewerAsync(viewer, buffer.AsMemory(0, bytes), ct);
                    _encodings = VncEncodings.Parse(buffer.AsSpan(0, bytes));
                    await SendInputAsync(new byte[] { 2, 0, 0, 2, 0, 0, 0, 0, 255, 255, 255, 33 }, ct);
                    // The viewer must explicitly opt in. Old clients keep polling.
                    if (!_offered && _encodings.Continuous)
                    {
                        _offered = true;
                        await SendControlAsync(new byte[] { 150 }, ct);
                    }
                    continue;
                case 3:
                    await RequestAsync(buffer[1] == 0 ? Update.Full : Update.Incremental, ct, buffer.AsMemory(2, 8));
                    continue;
                case 5:
                    Volatile.Read(ref _screen).TranslatePointer(buffer.AsSpan(2));
                    break;
                case 6:
                    var remaining = ClipboardLength(buffer);
                    var clipboard = new byte[length + remaining];
                    buffer.AsSpan(0, length).CopyTo(clipboard);
                    await ReadViewerAsync(viewer, clipboard.AsMemory(length), ct);
                    await SendInputAsync(clipboard, ct);
                    continue;
                case 150: // EnableContinuousUpdates
                    if (buffer[1] != 0) await RequestAsync(Update.Enable, ct, buffer.AsMemory(2, 8));
                    else await SendControlAsync(new byte[] { 150 }, ct, pause: true);
                    continue;
                case 248:
                    await HandleFenceAsync(buffer, ct);
                    continue;
            }
            await SendInputAsync(buffer.AsMemory(0, length), ct);
        }
    }

    private async ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _macWrite.WaitAsync(ct);
        try { await server.WriteAsync(data, ct); }
        finally { _macWrite.Release(); }
    }

    private async Task SendControlAsync(ReadOnlyMemory<byte> data, CancellationToken ct, bool pause = false)
    {
        // Never insert a control message between two chunks of a rectangle.
        await _viewerWrite.WaitAsync(ct);
        try
        {
            if (pause && _streaming)
            {
                // A local incremental request cannot be withdrawn. Hold its
                // reply until the viewer asks for updates again.
                _streaming = false;
                _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            await viewer.SendAsync(data, WebSocketMessageType.Binary, true, ct);
        }
        finally { _viewerWrite.Release(); }
    }

    private enum Update { Full, Incremental, Enable, Continue, FrameSent, Resized }

    // Keep at most one local incremental request pending. The Mac coalesces
    // changes while the viewer is behind. No stale frames have to be queued.
    private async ValueTask RequestAsync(Update reason, CancellationToken ct, ReadOnlyMemory<byte> area = default)
    {
        await _macWrite.WaitAsync(ct);
        try
        {
            if (reason is Update.FrameSent or Update.Resized) _pending = false;
            if (reason == Update.Resized)
            {
                _refresh = true;
                _streamArea.AsSpan().Clear();
            }
            if (reason == Update.Enable)
            {
                area.Span.CopyTo(_streamArea);
                _streaming = true;
            }
            if (reason is (Update.Enable or Update.Full or Update.Incremental) && _resume is { } paused)
            {
                _resume = null;
                paused.TrySetResult();
                if (reason == Update.Incremental && _pending) return;
            }
            if (reason == Update.Incremental && _streaming) return;
            // In polling mode the next request can arrive while the previous
            // WebSocket send is completing. Never discard that explicit poll.
            var automatic = reason is not (Update.Full or Update.Incremental);
            if (automatic && (!_streaming || _pending || unchecked(_sent - _confirmed) >= MaxFramesInFlight)) return;

            var screen = Volatile.Read(ref _screen);
            _request[1] = reason == Update.Full || _refresh ? (byte)0 : (byte)1;
            screen.WriteRequestArea(_request.AsSpan(2), automatic ? _streamArea : area.Span);
            _refresh = false;
            _pending = true;
            await server.WriteAsync(_request, ct);
        }
        finally { _macWrite.Release(); }
    }

    private async Task HandleFenceAsync(byte[] buffer, CancellationToken ct)
    {
        var length = buffer[8];
        if (length > 64) throw new InvalidDataException("Invalid VNC fence.");
        await ReadViewerAsync(viewer, buffer.AsMemory(9, length), ct);
        if ((buffer[4] & 128) != 0) // Client request. Echo its payload and the ordering flags we support.
        {
            buffer.AsSpan(4, 3).Clear();
            buffer[7] &= 3;
            await SendControlAsync(buffer.AsMemory(0, 9 + length), ct);
        }
        else if (length == 4)
        {
            var id = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(9));
            if (unchecked(id - _confirmed) != 1 || _sent == _confirmed) return;
            _confirmed = id;
            await RequestAsync(Update.Continue, ct);
        }
    }

    internal async Task FromServerAsync(CancellationToken ct)
    {
        var header = new byte[8];
        var output = new VncUpdateWriter(viewer);
        while (true)
        {
            await server.ReadExactlyAsync(header.AsMemory(0, 1), ct);
            var frame = header[0] == 0;
            var previous = _screen;
            await _viewerWrite.WaitAsync(ct);
            while (frame && _resume is { } paused)
            {
                _viewerWrite.Release();
                await paused.Task.WaitAsync(ct);
                await _viewerWrite.WaitAsync(ct);
            }
            try
            {
                await RelayMessageAsync(header, output, ct);
                if (frame && _streaming)
                {
                    // A BlockBefore fence is acknowledged after preceding RFB
                    // messages have been processed, not just written to Link.
                    _sent = unchecked(_sent + 1);
                    BinaryPrimitives.WriteUInt32BigEndian(_fence.AsSpan(9), _sent);
                    await output.WriteAsync(_fence, ct);
                }
                await output.FlushAsync(ct);
            }
            finally { _viewerWrite.Release(); }
            if (frame)
            {
                // The incremental request waits for damage on the Mac. A timer
                // here adds a second display clock and stalls background hosts.
                await RequestAsync(previous == _screen ? Update.FrameSent : Update.Resized, ct);
            }
        }
    }

    private async Task RelayMessageAsync(byte[] header, VncUpdateWriter output, CancellationToken ct)
    {
        switch (header[0])
        {
            case 0:
                var busy = _streaming && unchecked(_sent - _confirmed) >= 2;
                var screen = await _screen.SendUpdateAsync(server, output, _encodings, busy, ct);
                Volatile.Write(ref _screen, screen);
                break;
            case 2: // Bell
                await output.WriteAsync(header.AsMemory(0, 1), ct);
                break;
            case 3: // ServerCutText
                await server.ReadExactlyAsync(header.AsMemory(1, 7), ct);
                var remaining = ClipboardLength(header);
                var data = new byte[Math.Min(remaining, 8192)];
                await output.WriteAsync(header.AsMemory(0, 8), ct);
                while (remaining > 0)
                {
                    var part = data.AsMemory(0, Math.Min(remaining, data.Length));
                    await server.ReadExactlyAsync(part, ct);
                    await output.WriteAsync(part, ct);
                    remaining -= part.Length;
                }
                break;
            default:
                throw new InvalidDataException("Unexpected VNC server message.");
        }
    }

    private static int ClipboardLength(byte[] header)
    {
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (length is < 0 or > 4 * 1024 * 1024) throw new InvalidDataException("Invalid VNC clipboard length.");
        return length;
    }
}
