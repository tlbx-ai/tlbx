using System.Buffers.Binary;
using System.Drawing;
using System.Net.WebSockets;
using StbImageWriteSharp;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

/// <summary>Per-viewer RFB pixels. The Mac's display mode never changes.</summary>
internal sealed class VncFramebuffer
{
    internal const int MaximumPixels = 16 * 1024 * 1024;
    private const int Tight = 7;
    private const int Jpeg = 21;
    private const int MaxTightLength = (1 << 22) - 1;
    private readonly byte[] _header = new byte[16];
    private Rectangle[] _regions = [];
    private readonly byte[] _pixels;
    private byte[] _reduced = [];
    private byte[] _jpeg = [];
    private byte[]? _strip;
    internal int Width { get; }
    internal int Height { get; }
    internal VncViewport Viewport { get; }
    private readonly VncViewport _view;

    internal VncFramebuffer(int width, int height, VncViewport viewport)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaximumPixels)
            throw new InvalidDataException("Invalid VNC screen dimensions.");
        Width = width;
        Height = height;
        Viewport = viewport;
        _view = viewport.Fit(width, height);
        _pixels = new byte[width * height * 4];
    }

    internal void WriteSize(Span<byte> size)
    {
        BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)_view.Width);
        BinaryPrimitives.WriteUInt16BigEndian(size[2..], (ushort)_view.Height);
    }

    private int SourceX(int x) => (int)(((long)x * Width + _view.Width - 1) / _view.Width);
    private int SourceY(int y) => (int)(((long)y * Height + _view.Height - 1) / _view.Height);

    internal void WriteRequestArea(Span<byte> target, ReadOnlySpan<byte> area)
    {
        var x = BinaryPrimitives.ReadUInt16BigEndian(area);
        var y = BinaryPrimitives.ReadUInt16BigEndian(area[2..]);
        var w = BinaryPrimitives.ReadUInt16BigEndian(area[4..]);
        var h = BinaryPrimitives.ReadUInt16BigEndian(area[6..]);
        // A resize invalidates the previous region. Refresh the new display.
        if (w == 0 || h == 0 || x + w > _view.Width || y + h > _view.Height)
        {
            target[..4].Clear();
            BinaryPrimitives.WriteUInt16BigEndian(target[4..], (ushort)Width);
            BinaryPrimitives.WriteUInt16BigEndian(target[6..], (ushort)Height);
            return;
        }
        BinaryPrimitives.WriteUInt16BigEndian(target, (ushort)SourceX(x));
        BinaryPrimitives.WriteUInt16BigEndian(target[2..], (ushort)SourceY(y));
        BinaryPrimitives.WriteUInt16BigEndian(target[4..], (ushort)(SourceX(x + w) - SourceX(x)));
        BinaryPrimitives.WriteUInt16BigEndian(target[6..], (ushort)(SourceY(y + h) - SourceY(y)));
    }

    internal void TranslatePointer(Span<byte> position)
    {
        static int Map(int point, int size, int view) =>
            point == 0 ? 0 : point >= view - 1 ? size - 1 : (int)((2L * point + 1) * size / (2 * view));
        var x = Map(BinaryPrimitives.ReadUInt16BigEndian(position), Width, _view.Width);
        var y = Map(BinaryPrimitives.ReadUInt16BigEndian(position[2..]), Height, _view.Height);
        BinaryPrimitives.WriteUInt16BigEndian(position, (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(position[2..], (ushort)y);
    }

    // The FBU message type has already been consumed. Read all damage into the
    // same framebuffer before scaling so neighbouring tiles share edge pixels.
    internal async Task<VncFramebuffer> SendUpdateAsync(Stream source, VncUpdateWriter target,
        VncEncodings encodings, bool busy, CancellationToken ct)
    {
        await source.ReadExactlyAsync(_header.AsMemory(1, 3), ct);
        var count = (int)BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(2));
        if (_regions.Length < count) _regions = new Rectangle[count];
        VncFramebuffer? resized = null;
        var bounds = Rectangle.Empty;
        long changed = 0;
        for (var i = 0; i < count; i++)
        {
            await source.ReadExactlyAsync(_header.AsMemory(0, 12), ct);
            var encoding = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(8));
            if (encoding == -223 && i == count - 1) // DesktopSize must be last.
            {
                resized = new VncFramebuffer(BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(4)),
                    BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(6)), Viewport);
                count--;
                break;
            }
            if (encoding != 0) throw new InvalidDataException("Unexpected local VNC rectangle encoding.");
            var region = await ReadRectangleAsync(source, ct);
            _regions[i] = region;
            bounds = i == 0 ? region : Rectangle.Union(bounds, region);
            changed += region.Width * region.Height;
        }

        // A tiled screen refresh should cost one scale and one JPEG. Keep
        // distant edits (e.g. cursor and clock) separate and small.
        if (count > 1 && bounds.Width * bounds.Height <= changed * 2 &&
            (bounds.Width <= 2048 || encodings.Jpeg || !encodings.TightJpeg))
        {
            _regions[0] = bounds;
            count = 1;
        }

        _header.AsSpan(0, 2).Clear();
        BinaryPrimitives.WriteUInt16BigEndian(_header.AsSpan(2), (ushort)(count + (resized is null ? 0 : 1)));
        await target.WriteAsync(_header.AsMemory(0, 4), ct);
        for (var i = 0; i < count; i++)
            await SendRectangleAsync(_regions[i], target, encodings, busy, ct);
        if (resized is null) return this;

        _header.AsSpan(0, 4).Clear();
        resized.WriteSize(_header.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(_header.AsSpan(8), -223);
        await target.WriteAsync(_header.AsMemory(0, 12), ct);
        return resized;
    }

    private async ValueTask<Rectangle> ReadRectangleAsync(Stream source, CancellationToken ct)
    {
        var x = BinaryPrimitives.ReadUInt16BigEndian(_header);
        var y = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(2));
        var width = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(4));
        var height = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(6));
        if (width == 0 || height == 0 || x + width > Width || y + height > Height)
            throw new InvalidDataException("VNC rectangle outside the desktop.");

        // Preserve unchanged neighbours at the edges of partial updates. A one-pixel
        // change can affect a sample shared with a previous rectangle.
        if (width == Width)
        {
            await source.ReadExactlyAsync(_pixels.AsMemory(y * Width * 4, width * height * 4), ct);
        }
        else if (height == 1)
        {
            await source.ReadExactlyAsync(_pixels.AsMemory((y * Width + x) * 4, width * 4), ct);
        }
        else
        {
            // Read packed rows in blocks rather than issuing a socket read for
            // every scanline of a moving window. A 16-bit width fits in 256 KiB.
            _strip ??= GC.AllocateUninitializedArray<byte>(256 * 1024);
            var stride = width * 4;
            var batch = _strip.Length / stride;
            for (int row = y; row < y + height; row += batch)
            {
                var lines = Math.Min(batch, y + height - row);
                await source.ReadExactlyAsync(_strip.AsMemory(0, lines * stride), ct);
                for (var line = 0; line < lines; line++)
                    _strip.AsSpan(line * stride, stride).CopyTo(_pixels.AsSpan(((row + line) * Width + x) * 4));
            }
        }

        // The inverse of the sample boundaries in Reduce. Even an update to
        // the very last pixel must cover exactly one non-empty output cell.
        static int Cell(int pixel, int size, int view) => (int)((long)pixel * view / size);
        return Rectangle.FromLTRB(Cell(x, Width, _view.Width), Cell(y, Height, _view.Height),
            Cell(x + width - 1, Width, _view.Width) + 1, Cell(y + height - 1, Height, _view.Height) + 1);
    }

    private async ValueTask SendRectangleAsync(Rectangle region, VncUpdateWriter target, VncEncodings encodings,
        bool busy, CancellationToken ct)
    {
        var columns = region.Width;
        var rows = region.Height;
        BinaryPrimitives.WriteUInt16BigEndian(_header, (ushort)region.Left);
        BinaryPrimitives.WriteUInt16BigEndian(_header.AsSpan(2), (ushort)region.Top);
        BinaryPrimitives.WriteUInt16BigEndian(_header.AsSpan(4), (ushort)columns);
        BinaryPrimitives.WriteUInt16BigEndian(_header.AsSpan(6), (ushort)rows);

        var reduced = Reduce(region.Left, region.Top, columns, rows, ct);
        // Tight rectangles are limited to 2048 pixels wide. Larger regions
        // can use the separate JPEG encoding when negotiated by the viewer.
        var tight = encodings.TightJpeg && columns <= 2048;
        if ((tight || encodings.Jpeg) && reduced.Length >= 32 * 1024)
        {
            var quality = busy ? Math.Min(encodings.Quality, 0.6) : encodings.Quality;
            var length = OperatingSystem.IsMacOS() ? MacVncImage.Jpeg(reduced.Span, columns, rows, quality, ref _jpeg) : 0;
            if (length == 0)
            {
                using var jpeg = new MemoryStream();
                new ImageWriter().WriteJpg(reduced.ToArray(), columns, rows, ColorComponents.RedGreenBlueAlpha, jpeg,
                    (int)Math.Round(quality * 100));
                length = (int)jpeg.Length;
                _jpeg = jpeg.GetBuffer();
            }
            if (length > 0 && length < reduced.Length && tight && length <= MaxTightLength)
            {
                BinaryPrimitives.WriteInt32BigEndian(_header.AsSpan(8), Tight);
                _header[12] = 0x90;
                var end = 13;
                var remaining = length;
                while (remaining >= 128 && end < 15)
                {
                    _header[end++] = (byte)((remaining & 127) | 128);
                    remaining >>= 7;
                }
                _header[end++] = (byte)remaining;
                await target.WriteAsync(_header.AsMemory(0, end), ct);
                await target.WriteAsync(_jpeg.AsMemory(0, length), ct);
                return;
            }
            if (length > 0 && length < reduced.Length && encodings.Jpeg)
            {
                BinaryPrimitives.WriteInt32BigEndian(_header.AsSpan(8), Jpeg);
                await target.WriteAsync(_header.AsMemory(0, 12), ct);
                await target.WriteAsync(_jpeg.AsMemory(0, length), ct);
                return;
            }
        }
        _header.AsSpan(8, 4).Clear();
        await target.WriteAsync(_header.AsMemory(0, 12), ct);
        await target.WriteAsync(reduced, ct);
    }

    // Box filtering keeps fine strokes visible when reducing text and handles
    // partial blocks on the right and bottom of odd-sized desktops.
    private ReadOnlyMemory<byte> Reduce(int left, int top, int columns, int rows, CancellationToken ct)
    {
        var length = columns * rows * 4;
        var start = (SourceY(top) * Width + SourceX(left)) * 4;
        var native = Width == _view.Width && Height == _view.Height;
        if (native && (columns == Width || rows == 1)) return _pixels.AsMemory(start, length);
        if (_reduced.Length < length) _reduced = GC.AllocateUninitializedArray<byte>(length);
        var rgba = _reduced.AsSpan(0, length);
        if (native)
        {
            for (var y = 0; y < rows; y++)
                _pixels.AsSpan(start + y * Width * 4, columns * 4).CopyTo(rgba[(y * columns * 4)..]);
            return _reduced.AsMemory(0, length);
        }
        if (length >= 32 * 1024 && OperatingSystem.IsMacOS() &&
            MacVncImage.Scale(_pixels.AsSpan(start), SourceX(left + columns) - SourceX(left),
                SourceY(top + rows) - SourceY(top), Width * 4, rgba, columns, rows))
            return _reduced.AsMemory(0, length);
        var offset = 0;
        for (var y = top; y < top + rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            var bottom = SourceY(y + 1);
            var firstRow = SourceY(y);
            for (var x = left; x < left + columns; x++)
            {
                var right = SourceX(x + 1);
                var firstColumn = SourceX(x);
                long r = 0, g = 0, b = 0;
                for (var srcY = firstRow; srcY < bottom; srcY++)
                {
                    var i = (srcY * Width + firstColumn) * 4;
                    for (var srcX = firstColumn; srcX < right; srcX++, i += 4)
                    {
                        r += _pixels[i];
                        g += _pixels[i + 1];
                        b += _pixels[i + 2];
                    }
                }
                var count = (right - firstColumn) * (bottom - firstRow);
                rgba[offset++] = (byte)((r + count / 2) / count);
                rgba[offset++] = (byte)((g + count / 2) / count);
                rgba[offset++] = (byte)((b + count / 2) / count);
                rgba[offset++] = 255;
            }
        }
        return _reduced.AsMemory(0, length);
    }
}

// A single refresh can contain thousands of tiles. Batch their headers and pixels
// so the Link window covers data instead of a handful of tiny WebSocket messages.
internal sealed class VncUpdateWriter(WebSocket target)
{
    // Leave room for the binary Link envelope so a full write still fits
    // four fragments. Receivers continue to accept older 32 KiB writes.
    private readonly byte[] _buffer = new byte[Connect.ConnectWebSocketRelay.DesktopChunkSize - 128];
    private int _used;

    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            if (_used == 0 && data.Length >= _buffer.Length)
            {
                await target.SendAsync(data[.._buffer.Length], WebSocketMessageType.Binary, true, ct);
                data = data[_buffer.Length..];
                continue;
            }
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
