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

    // Retain at least one source sample per physical viewer pixel.
    internal int ScaleFor(int width, int height) =>
        (long)width * height > VncFramebuffer.MaximumPixels ? 1 :
        Math.Clamp(Math.Max(width / Width, height / Height), 1, 4);
}

/// <summary>Scale Apple Screen Sharing on the Mac before the desktop bytes enter Link.</summary>
internal sealed class MacVncSession(Stream server, WebSocket viewer, VncFramebuffer initialScreen)
{
    private VncFramebuffer _screen = initialScreen;
    private volatile bool _tight;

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
        var scale = viewport.ScaleFor(width, height);
        if (scale == 1 || nameLength > buffer.Length)
        {
            await viewer.SendAsync(buffer.AsMemory(0, 24), WebSocketMessageType.Binary, true, ct);
            return null;
        }
        var screen = new VncFramebuffer(width, height, scale);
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
                _ => throw new InvalidDataException("Unexpected VNC viewer message.")
            };
            await ReadViewerAsync(viewer, buffer.AsMemory(1, length - 1), ct);
            var screen = Volatile.Read(ref _screen);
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
                    var tight = false;
                    for (var i = 0; i < bytes; i += 4)
                        tight |= BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(i)) == 7;
                    _tight = tight;
                    await server.WriteAsync(new byte[] { 2, 0, 0, 2, 0, 0, 0, 0, 255, 255, 255, 33 }, ct);
                    continue;
                case 3: // Preserve the incremental flag, request the full native bounds.
                    buffer.AsSpan(2, 4).Clear();
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(6), (ushort)screen.Width);
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(8), (ushort)screen.Height);
                    break;
                case 5:
                    screen.TranslatePointer(buffer.AsSpan(2));
                    break;
                case 6:
                    var remaining = ClipboardLength(buffer);
                    await server.WriteAsync(buffer.AsMemory(0, length), ct);
                    while (remaining > 0)
                    {
                        var count = Math.Min(remaining, buffer.Length);
                        await ReadViewerAsync(viewer, buffer.AsMemory(0, count), ct);
                        await server.WriteAsync(buffer.AsMemory(0, count), ct);
                        remaining -= count;
                    }
                    continue;
            }
            await server.WriteAsync(buffer.AsMemory(0, length), ct);
        }
    }

    internal async Task FromServerAsync(CancellationToken ct)
    {
        var header = new byte[12];
        var output = new VncUpdateWriter(viewer);
        while (true)
        {
            await server.ReadExactlyAsync(header.AsMemory(0, 1), ct);
            switch (header[0])
            {
                case 0:
                    await server.ReadExactlyAsync(header.AsMemory(1, 3), ct);
                    var count = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                    await output.WriteAsync(header.AsMemory(0, 4), ct);
                    for (var i = 0; i < count; i++)
                    {
                        await server.ReadExactlyAsync(header, ct);
                        var encoding = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
                        if (encoding == 0)
                            await _screen.SendRectangleAsync(server, header, output, _tight, ct);
                        else if (encoding == -223) // DesktopSize
                        {
                            var resized = new VncFramebuffer(
                                BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)),
                                BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6)), _screen.Scale);
                            Volatile.Write(ref _screen, resized);
                            resized.WriteSize(header.AsSpan(4));
                            await output.WriteAsync(header, ct);
                        }
                        else throw new InvalidDataException("Unexpected local VNC rectangle encoding.");
                    }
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
            await output.FlushAsync(ct);
        }
    }

    private static int ClipboardLength(byte[] header)
    {
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (length is < 0 or > 4 * 1024 * 1024) throw new InvalidDataException("Invalid VNC clipboard length.");
        return length;
    }
}
