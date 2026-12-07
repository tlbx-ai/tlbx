using System.Buffers.Binary;
using StbImageSharp;
using StbImageWriteSharp;
using WriteColorComponents = StbImageWriteSharp.ColorComponents;

namespace Ai.Tlbx.Ade.Server.Services;

internal static class BackgroundImageEncoder
{
    internal const int MaxEdge = 2048;
    internal const int JpegQuality = 85;
    private const long MaxPixels = 64_000_000;

    internal static (byte[] Bytes, string Extension) Encode(byte[] upload)
    {
        if (IsWebp(upload))
        {
            return (upload, ".webp");
        }

        if (!IsPng(upload) && !IsJpeg(upload))
        {
            throw new ArgumentException("Only valid PNG, JPG and WebP images are supported.");
        }

        using var infoStream = new MemoryStream(upload, writable: false);
        var info = ImageInfo.FromStream(infoStream);
        if (!info.HasValue || info.Value.Width <= 0 || info.Value.Height <= 0 ||
            (long)info.Value.Width * info.Value.Height > MaxPixels ||
            info.Value.Width > 32768 || info.Value.Height > 32768)
        {
            throw new ArgumentException("Background image must contain at most 64 megapixels and be no larger than 32768 pixels per side.");
        }

        ImageResult decoded;
        try
        {
            decoded = ImageResult.FromMemory(upload, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Cannot read background image. Use a complete, valid PNG, JPG or WebP image.", ex);
        }

        var orientation = IsJpeg(upload) ? ReadJpegExifOrientation(upload) : 1;
        var (rgba, width, height) = ApplyOrientation(decoded.Data, decoded.Width, decoded.Height, orientation);

        var maxSide = Math.Max(width, height);
        if (maxSide > MaxEdge)
        {
            var scale = (double)MaxEdge / maxSide;
            var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
            rgba = ResizeBilinear(rgba, width, height, targetWidth, targetHeight);
            width = targetWidth;
            height = targetHeight;
        }

        // Flatten alpha onto black backdrop for opaque JPEG background.
        var rgb = new byte[width * height * 3];
        for (int s = 0, d = 0; s < rgba.Length; s += 4, d += 3)
        {
            var a = rgba[s + 3];
            if (a == 255)
            {
                rgb[d] = rgba[s];
                rgb[d + 1] = rgba[s + 1];
                rgb[d + 2] = rgba[s + 2];
            }
            else if (a > 0)
            {
                rgb[d] = (byte)((rgba[s] * a) / 255);
                rgb[d + 1] = (byte)((rgba[s + 1] * a) / 255);
                rgb[d + 2] = (byte)((rgba[s + 2] * a) / 255);
            }
        }

        using var output = new MemoryStream();
        var writer = new ImageWriter();
        writer.WriteJpg(rgb, width, height, WriteColorComponents.RedGreenBlue, output, JpegQuality);
        return (output.ToArray(), ".jpg");
    }

    internal static bool IsWebp(ReadOnlySpan<byte> data) =>
        data.Length >= 12 &&
        data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
        data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P';

    internal static bool IsPng(ReadOnlySpan<byte> data) =>
        data.Length >= 8 &&
        data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
        data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

    internal static bool IsJpeg(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    internal static int ReadJpegExifOrientation(ReadOnlySpan<byte> data)
    {
        if (!IsJpeg(data)) return 1;
        var pos = 2;
        while (pos + 4 <= data.Length && data[pos] == 0xFF)
        {
            var marker = data[pos + 1];
            pos += 2;
            if (marker == 0xDA || marker == 0xD9) break;
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length) break;
            if (marker == 0xE1 && segLen >= 16 &&
                data[pos + 2] == (byte)'E' && data[pos + 3] == (byte)'x' &&
                data[pos + 4] == (byte)'i' && data[pos + 5] == (byte)'f' &&
                data[pos + 6] == 0 && data[pos + 7] == 0)
            {
                var tiff = data.Slice(pos + 8, segLen - 8);
                if (tiff.Length < 8) return 1;
                var littleEndian = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
                if (!littleEndian && !(tiff[0] == (byte)'M' && tiff[1] == (byte)'M')) return 1;
                var ifdOffset = (int)(littleEndian
                    ? BinaryPrimitives.ReadUInt32LittleEndian(tiff.Slice(4, 4))
                    : BinaryPrimitives.ReadUInt32BigEndian(tiff.Slice(4, 4)));
                if (ifdOffset < 8 || ifdOffset + 2 > tiff.Length) return 1;
                var count = littleEndian
                    ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.Slice(ifdOffset, 2))
                    : BinaryPrimitives.ReadUInt16BigEndian(tiff.Slice(ifdOffset, 2));
                var entryPos = ifdOffset + 2;
                for (var i = 0; i < count && entryPos + 12 <= tiff.Length; i++, entryPos += 12)
                {
                    var tag = littleEndian
                        ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.Slice(entryPos, 2))
                        : BinaryPrimitives.ReadUInt16BigEndian(tiff.Slice(entryPos, 2));
                    if (tag == 0x0112)
                    {
                        var val = littleEndian
                            ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.Slice(entryPos + 8, 2))
                            : BinaryPrimitives.ReadUInt16BigEndian(tiff.Slice(entryPos + 8, 2));
                        return val is >= 1 and <= 8 ? val : 1;
                    }
                }
                return 1;
            }
            pos += segLen;
        }
        return 1;
    }

    internal static (byte[] Data, int Width, int Height) ApplyOrientation(byte[] src, int w, int h, int orientation)
    {
        if (orientation <= 1 || orientation > 8) return (src, w, h);
        var swap = orientation is >= 5 and <= 8;
        var outW = swap ? h : w;
        var outH = swap ? w : h;
        var dst = new byte[outW * outH * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var (dx, dy) = orientation switch
                {
                    2 => (w - 1 - x, y),
                    3 => (w - 1 - x, h - 1 - y),
                    4 => (x, h - 1 - y),
                    5 => (y, x),
                    6 => (h - 1 - y, x),
                    7 => (h - 1 - y, w - 1 - x),
                    8 => (y, w - 1 - x),
                    _ => (x, y),
                };
                var si = (y * w + x) * 4;
                var di = (dy * outW + dx) * 4;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = src[si + 3];
            }
        }
        return (dst, outW, outH);
    }

    internal static byte[] ResizeBilinear(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        var xRatio = srcW > 1 ? (double)(srcW - 1) / Math.Max(1, dstW - 1) : 0;
        var yRatio = srcH > 1 ? (double)(srcH - 1) / Math.Max(1, dstH - 1) : 0;
        for (var y = 0; y < dstH; y++)
        {
            var sy = y * yRatio;
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, srcH - 1);
            var fy = sy - y0;
            for (var x = 0; x < dstW; x++)
            {
                var sx = x * xRatio;
                var x0 = (int)sx;
                var x1 = Math.Min(x0 + 1, srcW - 1);
                var fx = sx - x0;

                var i00 = (y0 * srcW + x0) * 4;
                var i10 = (y0 * srcW + x1) * 4;
                var i01 = (y1 * srcW + x0) * 4;
                var i11 = (y1 * srcW + x1) * 4;
                var di = (y * dstW + x) * 4;

                var w00 = (1 - fx) * (1 - fy);
                var w10 = fx * (1 - fy);
                var w01 = (1 - fx) * fy;
                var w11 = fx * fy;

                for (var c = 0; c < 4; c++)
                {
                    dst[di + c] = (byte)Math.Clamp(
                        Math.Round(src[i00 + c] * w00 + src[i10 + c] * w10 + src[i01 + c] * w01 + src[i11 + c] * w11),
                        0, 255);
                }
            }
        }
        return dst;
    }
}
