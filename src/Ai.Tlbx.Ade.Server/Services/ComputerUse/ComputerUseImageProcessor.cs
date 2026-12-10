using System.Globalization;
using StbImageSharp;
using StbImageWriteSharp;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal static class ComputerUseImageProcessor
{
    internal sealed record EncodedCapture(
        byte[] Bytes,
        string MimeType,
        int Width,
        int Height,
        int OriginalWidth,
        int OriginalHeight,
        double ScaleX,
        double ScaleY,
        ComputerRect EffectiveBounds,
        string? SectionLabel);

    internal static (ComputerRect LocalCrop, string? Label) ResolveSectionCrop(
        int sourceWidth,
        int sourceHeight,
        string? section,
        ComputerGridSpec? grid)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return (new ComputerRect { X = 0, Y = 0, Width = Math.Max(1, sourceWidth), Height = Math.Max(1, sourceHeight) }, null);
        }

        if (grid is not null)
        {
            var cols = Math.Clamp(grid.Cols, 1, 8);
            var rows = Math.Clamp(grid.Rows, 1, 8);
            int colIndex;
            int rowIndex;
            if (grid.Cell is { } cell)
            {
                var clamped = Math.Clamp(cell, 1, cols * rows) - 1;
                rowIndex = clamped / cols;
                colIndex = clamped % cols;
            }
            else
            {
                colIndex = Math.Clamp(grid.Col ?? 1, 1, cols) - 1;
                rowIndex = Math.Clamp(grid.Row ?? 1, 1, rows) - 1;
            }

            var x0 = (int)Math.Round(colIndex * (double)sourceWidth / cols);
            var y0 = (int)Math.Round(rowIndex * (double)sourceHeight / rows);
            var x1 = (int)Math.Round((colIndex + 1) * (double)sourceWidth / cols);
            var y1 = (int)Math.Round((rowIndex + 1) * (double)sourceHeight / rows);
            var rect = ClampRect(x0, y0, x1 - x0, y1 - y0, sourceWidth, sourceHeight);
            var cellNum = (rowIndex * cols) + colIndex + 1;
            return (rect, string.Create(CultureInfo.InvariantCulture, $"grid:{cols}x{rows}#{cellNum}"));
        }

        if (string.IsNullOrWhiteSpace(section))
        {
            return (new ComputerRect { X = 0, Y = 0, Width = sourceWidth, Height = sourceHeight }, null);
        }

        var key = section.Trim().ToLowerInvariant();
        var halfW = sourceWidth / 2;
        var halfH = sourceHeight / 2;
        var quarterW = sourceWidth / 4;
        var quarterH = sourceHeight / 4;

        return key switch
        {
            "full" or "all" => (new ComputerRect { X = 0, Y = 0, Width = sourceWidth, Height = sourceHeight }, "full"),
            "top-left" or "tl" => (ClampRect(0, 0, halfW, halfH, sourceWidth, sourceHeight), "top-left"),
            "top-right" or "tr" => (ClampRect(halfW, 0, sourceWidth - halfW, halfH, sourceWidth, sourceHeight), "top-right"),
            "bottom-left" or "bl" => (ClampRect(0, halfH, halfW, sourceHeight - halfH, sourceWidth, sourceHeight), "bottom-left"),
            "bottom-right" or "br" => (ClampRect(halfW, halfH, sourceWidth - halfW, sourceHeight - halfH, sourceWidth, sourceHeight), "bottom-right"),
            "left" => (ClampRect(0, 0, halfW, sourceHeight, sourceWidth, sourceHeight), "left"),
            "right" => (ClampRect(halfW, 0, sourceWidth - halfW, sourceHeight, sourceWidth, sourceHeight), "right"),
            "top" => (ClampRect(0, 0, sourceWidth, halfH, sourceWidth, sourceHeight), "top"),
            "bottom" => (ClampRect(0, halfH, sourceWidth, sourceHeight - halfH, sourceWidth, sourceHeight), "bottom"),
            "center" => (ClampRect(quarterW, quarterH, sourceWidth - (quarterW * 2), sourceHeight - (quarterH * 2), sourceWidth, sourceHeight), "center"),
            _ => throw new ArgumentException($"Unsupported section '{section}'. Use full, top-left, top-right, bottom-left, bottom-right, left, right, top, bottom, center, or grid.")
        };
    }

    internal static (byte[] Rgba, int Width, int Height) DecodeImageToRgba(byte[] imageBytes)
    {
        var img = ImageResult.FromMemory(imageBytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
        return (img.Data, img.Width, img.Height);
    }

    internal static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream();
        var writer = new ImageWriter();
        writer.WritePng(rgba, width, height, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, ms);
        return ms.ToArray();
    }

    internal static EncodedCapture CropScaleAndEncode(
        byte[] rgba,
        int sourceWidth,
        int sourceHeight,
        ComputerRect sourceScreenBounds,
        string? section,
        ComputerGridSpec? grid,
        int maxDimension,
        string format,
        int quality)
    {
        var (localCrop, label) = ResolveSectionCrop(sourceWidth, sourceHeight, section, grid);
        var croppedRgba = CropRgba(rgba, sourceWidth, sourceHeight, localCrop);
        var origW = localCrop.Width;
        var origH = localCrop.Height;

        var effectiveBounds = new ComputerRect
        {
            X = sourceScreenBounds.X + localCrop.X,
            Y = sourceScreenBounds.Y + localCrop.Y,
            Width = origW,
            Height = origH
        };

        var targetW = origW;
        var targetH = origH;
        var finalRgba = croppedRgba;

        if (maxDimension > 0 && (origW > maxDimension || origH > maxDimension))
        {
            var ratio = Math.Min((double)maxDimension / origW, (double)maxDimension / origH);
            targetW = Math.Max(1, (int)Math.Round(origW * ratio));
            targetH = Math.Max(1, (int)Math.Round(origH * ratio));
            finalRgba = ResizeRgbaBilinear(croppedRgba, origW, origH, targetW, targetH);
        }

        var usePng = string.Equals(format, "png", StringComparison.OrdinalIgnoreCase);
        var clampedQuality = Math.Clamp(quality <= 0 ? 82 : quality, 30, 100);
        using var ms = new MemoryStream();
        var writer = new ImageWriter();
        if (usePng)
        {
            writer.WritePng(finalRgba, targetW, targetH, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, ms);
        }
        else
        {
            writer.WriteJpg(finalRgba, targetW, targetH, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, ms, clampedQuality);
        }

        return new EncodedCapture(
            ms.ToArray(),
            usePng ? "image/png" : "image/jpeg",
            targetW,
            targetH,
            origW,
            origH,
            targetW > 0 ? (double)origW / targetW : 1.0,
            targetH > 0 ? (double)origH / targetH : 1.0,
            effectiveBounds,
            label);
    }

    internal static byte[] CropRgba(byte[] rgba, int srcW, int srcH, ComputerRect crop)
    {
        if (crop.X == 0 && crop.Y == 0 && crop.Width == srcW && crop.Height == srcH)
        {
            return rgba;
        }

        var clamped = ClampRect(crop.X, crop.Y, crop.Width, crop.Height, srcW, srcH);
        var result = new byte[clamped.Width * clamped.Height * 4];
        var rowBytes = clamped.Width * 4;
        for (var y = 0; y < clamped.Height; y++)
        {
            var srcOffset = ((clamped.Y + y) * srcW + clamped.X) * 4;
            var dstOffset = y * rowBytes;
            Buffer.BlockCopy(rgba, srcOffset, result, dstOffset, rowBytes);
        }
        return result;
    }

    private static byte[] ResizeRgbaBilinear(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        var scaleX = (double)srcW / dstW;
        var scaleY = (double)srcH / dstH;

        for (var y = 0; y < dstH; y++)
        {
            var sy = (y + 0.5) * scaleY - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            var y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            var fy = Math.Clamp(sy - y0, 0.0, 1.0);
            var invFy = 1.0 - fy;

            for (var x = 0; x < dstW; x++)
            {
                var sx = (x + 0.5) * scaleX - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                var x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                var fx = Math.Clamp(sx - x0, 0.0, 1.0);
                var invFx = 1.0 - fx;

                var idx00 = (y0 * srcW + x0) * 4;
                var idx10 = (y0 * srcW + x1) * 4;
                var idx01 = (y1 * srcW + x0) * 4;
                var idx11 = (y1 * srcW + x1) * 4;
                var dstIdx = (y * dstW + x) * 4;

                var w00 = invFx * invFy;
                var w10 = fx * invFy;
                var w01 = invFx * fy;
                var w11 = fx * fy;

                dst[dstIdx] = (byte)Math.Clamp((int)Math.Round(src[idx00] * w00 + src[idx10] * w10 + src[idx01] * w01 + src[idx11] * w11), 0, 255);
                dst[dstIdx + 1] = (byte)Math.Clamp((int)Math.Round(src[idx00 + 1] * w00 + src[idx10 + 1] * w10 + src[idx01 + 1] * w01 + src[idx11 + 1] * w11), 0, 255);
                dst[dstIdx + 2] = (byte)Math.Clamp((int)Math.Round(src[idx00 + 2] * w00 + src[idx10 + 2] * w10 + src[idx01 + 2] * w01 + src[idx11 + 2] * w11), 0, 255);
                dst[dstIdx + 3] = 255;
            }
        }

        return dst;
    }

    private static ComputerRect ClampRect(int x, int y, int width, int height, int maxW, int maxH)
    {
        var cx = Math.Clamp(x, 0, Math.Max(0, maxW - 1));
        var cy = Math.Clamp(y, 0, Math.Max(0, maxH - 1));
        var cw = Math.Clamp(width, 1, Math.Max(1, maxW - cx));
        var ch = Math.Clamp(height, 1, Math.Max(1, maxH - cy));
        return new ComputerRect { X = cx, Y = cy, Width = cw, Height = ch };
    }
}
