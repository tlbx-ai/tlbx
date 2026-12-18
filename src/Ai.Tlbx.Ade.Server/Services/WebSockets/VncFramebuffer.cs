using System.Buffers.Binary;
using System.Net.WebSockets;
using StbImageWriteSharp;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

/// <summary>A private, per-viewer downsampled RFB desktop. The Mac's display mode never changes.</summary>
internal sealed class VncFramebuffer
{
    internal const int MaximumPixels = 16 * 1024 * 1024;
    private const int Tight = 7;
    private const int MaxTightLength = (1 << 22) - 1;
    private readonly byte[] _pixels;
    private byte[] _reduced = [];
    internal int Width { get; }
    internal int Height { get; }
    internal int Scale { get; }
    internal int ViewWidth => DivideUp(Width);
    internal int ViewHeight => DivideUp(Height);

    internal VncFramebuffer(int width, int height, int scale)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaximumPixels || scale is < 2 or > 4)
            throw new InvalidDataException("Invalid VNC screen dimensions.");
        Width = width;
        Height = height;
        Scale = scale;
        _pixels = new byte[width * height * 4];
    }

    private int DivideUp(int size) => (size + Scale - 1) / Scale;

    internal void WriteSize(Span<byte> size)
    {
        BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)ViewWidth);
        BinaryPrimitives.WriteUInt16BigEndian(size[2..], (ushort)ViewHeight);
    }

    internal void TranslatePointer(Span<byte> position)
    {
        int Map(int point, int size) =>
            point == 0 ? 0 : point >= DivideUp(size) - 1 ? size - 1 : point * Scale + Scale / 2;
        var x = Map(BinaryPrimitives.ReadUInt16BigEndian(position), Width);
        var y = Map(BinaryPrimitives.ReadUInt16BigEndian(position[2..]), Height);
        BinaryPrimitives.WriteUInt16BigEndian(position, (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(position[2..], (ushort)y);
    }

    internal async Task SendRectangleAsync(Stream source, byte[] header, VncUpdateWriter target, bool tight, CancellationToken ct)
    {
        var x = BinaryPrimitives.ReadUInt16BigEndian(header);
        var y = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        var width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
        var height = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
        if (width == 0 || height == 0 || x + width > Width || y + height > Height)
            throw new InvalidDataException("VNC rectangle outside the desktop.");

        // Preserve unchanged neighbours at the edges of partial updates. A one-pixel
        // change can affect a sample shared with a previous rectangle.
        if (width == Width)
        {
            await source.ReadExactlyAsync(_pixels.AsMemory(y * Width * 4, width * height * 4), ct);
        }
        else
        {
            for (var row = y; row < y + height; row++)
                await source.ReadExactlyAsync(_pixels.AsMemory((row * Width + x) * 4, width * 4), ct);
        }

        var left = x / Scale;
        var top = y / Scale;
        var columns = DivideUp(x + width) - left;
        var rows = DivideUp(y + height) - top;
        BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)left);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)top);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)columns);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), (ushort)rows);

        var reduced = Reduce(left, top, columns, rows, ct);
        // Keep small updates lossless. For larger regions noVNC already supports
        // a JPEG inside the standard Tight encoding, including its compact length.
        if (tight && reduced.Length >= 32 * 1024)
        {
            using var jpeg = new MemoryStream();
            new ImageWriter().WriteJpg(reduced, columns, rows, ColorComponents.RedGreenBlueAlpha, jpeg, 85);
            var length = (int)jpeg.Length;
            if (length <= MaxTightLength && length < reduced.Length)
            {
                var prefix = new byte[16];
                header.CopyTo(prefix, 0);
                BinaryPrimitives.WriteInt32BigEndian(prefix.AsSpan(8), Tight);
                prefix[12] = 0x90;
                var end = 13;
                var remaining = length;
                while (remaining >= 128 && end < 15)
                {
                    prefix[end++] = (byte)((remaining & 127) | 128);
                    remaining >>= 7;
                }
                prefix[end++] = (byte)remaining;
                await target.WriteAsync(prefix.AsMemory(0, end), ct);
                await target.WriteAsync(jpeg.GetBuffer().AsMemory(0, length), ct);
                return;
            }
        }
        await target.WriteAsync(header, ct);
        await target.WriteAsync(reduced, ct);
    }

    // Box filtering keeps fine strokes visible when reducing text and handles
    // partial blocks on the right and bottom of odd-sized desktops.
    private byte[] Reduce(int left, int top, int columns, int rows, CancellationToken ct)
    {
        var length = columns * rows * 4;
        if (_reduced.Length != length) _reduced = new byte[length];
        var rgba = _reduced;
        var offset = 0;
        for (var y = top; y < top + rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            var bottom = Math.Min(Height, (y + 1) * Scale);
            for (var x = left; x < left + columns; x++)
            {
                var right = Math.Min(Width, (x + 1) * Scale);
                int r = 0, g = 0, b = 0;
                for (var srcY = y * Scale; srcY < bottom; srcY++)
                {
                    var i = (srcY * Width + x * Scale) * 4;
                    for (var srcX = x * Scale; srcX < right; srcX++, i += 4)
                    {
                        r += _pixels[i];
                        g += _pixels[i + 1];
                        b += _pixels[i + 2];
                    }
                }
                var count = (right - x * Scale) * (bottom - y * Scale);
                rgba[offset++] = (byte)((r + count / 2) / count);
                rgba[offset++] = (byte)((g + count / 2) / count);
                rgba[offset++] = (byte)((b + count / 2) / count);
                rgba[offset++] = 255;
            }
        }
        return rgba;
    }
}

// A single refresh can contain thousands of tiles. Batch their headers and pixels
// so the Link window covers data instead of a handful of tiny WebSocket messages.
internal sealed class VncUpdateWriter(WebSocket target)
{
    private readonly byte[] _buffer = new byte[Connect.ConnectWebSocketRelay.DesktopChunkSize];
    private int _used;

    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            var count = Math.Min(_buffer.Length - _used, data.Length);
            data[..count].CopyTo(_buffer.AsMemory(_used));
            _used += count;
            if (_used == _buffer.Length) await FlushAsync(ct);
            data = data[count..];
        }
    }

    internal async ValueTask FlushAsync(CancellationToken ct)
    {
        if (_used == 0) return;
        await target.SendAsync(_buffer.AsMemory(0, _used), WebSocketMessageType.Binary, true, ct);
        _used = 0;
    }
}
