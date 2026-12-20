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

    internal static byte[] ResizeRgbaBilinear(byte[] src, int srcW, int srcH, int dstW, int dstH)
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

    internal static ulong ComputeFrameHash(byte[] rgba)
    {
        // Fast FNV-1a sampled across pixels for screen-change detection
        ulong hash = 14695981039346656037UL;
        var stride = Math.Max(4, (rgba.Length / 4096) & ~3);
        for (var i = 0; i + 2 < rgba.Length; i += stride)
        {
            hash ^= rgba[i];
            hash *= 1099511628211UL;
            hash ^= rgba[i + 1];
            hash *= 1099511628211UL;
            hash ^= rgba[i + 2];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    internal static void RedactRects(
        byte[] rgba,
        int width,
        int height,
        ComputerRect captureBounds,
        IReadOnlyList<ComputerRect> protectedScreenRects)
    {
        foreach (var screenRect in protectedScreenRects)
        {
            var x0 = Math.Clamp(screenRect.X - captureBounds.X, 0, width);
            var y0 = Math.Clamp(screenRect.Y - captureBounds.Y, 0, height);
            var x1 = Math.Clamp(screenRect.X + screenRect.Width - captureBounds.X, 0, width);
            var y1 = Math.Clamp(screenRect.Y + screenRect.Height - captureBounds.Y, 0, height);
            if (x1 <= x0 || y1 <= y0) continue;

            FillRect(rgba, width, height, x0, y0, x1 - x0, y1 - y0, 14, 16, 22);
            DrawRectBorder(rgba, width, height, x0, y0, x1 - x0, y1 - y0, 220, 38, 38, 2);
        }
    }

    internal static void DrawCursorCrosshair(byte[] rgba, int width, int height, int localX, int localY)
    {
        if (localX < 0 || localY < 0 || localX >= width || localY >= height) return;
        const int arm = 14;
        for (var dx = -arm; dx <= arm; dx++)
        {
            SetPixel(rgba, width, height, localX + dx, localY, 239, 68, 68);
            SetPixel(rgba, width, height, localX + dx, localY + 1, 239, 68, 68);
        }
        for (var dy = -arm; dy <= arm; dy++)
        {
            SetPixel(rgba, width, height, localX, localY + dy, 239, 68, 68);
            SetPixel(rgba, width, height, localX + 1, localY + dy, 239, 68, 68);
        }
        DrawRectBorder(rgba, width, height, localX - 6, localY - 6, 13, 13, 255, 255, 255, 1);
    }

    internal static void DrawGridOverlay(byte[] rgba, int width, int height, int cols, int rows)
    {
        cols = Math.Clamp(cols, 2, 8);
        rows = Math.Clamp(rows, 2, 8);
        for (var c = 1; c < cols; c++)
        {
            var x = (int)Math.Round(c * (double)width / cols);
            for (var y = 0; y < height; y++) BlendPixel(rgba, width, height, x, y, 56, 189, 248, 0.55);
        }
        for (var r = 1; r < rows; r++)
        {
            var y = (int)Math.Round(r * (double)height / rows);
            for (var x = 0; x < width; x++) BlendPixel(rgba, width, height, x, y, 56, 189, 248, 0.55);
        }

        var cellNum = 1;
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var x = (int)Math.Round(c * (double)width / cols) + 6;
                var y = (int)Math.Round(r * (double)height / rows) + 6;
                DrawNumberBadge(rgba, width, height, x, y, cellNum++, 14, 116, 144);
            }
        }
    }

    internal static void DrawSetOfMarks(
        byte[] rgba,
        int width,
        int height,
        ComputerRect captureBounds,
        IReadOnlyList<ComputerUiNode> nodes)
    {
        foreach (var node in nodes)
        {
            var lx = node.Bounds.X - captureBounds.X;
            var ly = node.Bounds.Y - captureBounds.Y;
            if (lx + node.Bounds.Width <= 0 || ly + node.Bounds.Height <= 0 || lx >= width || ly >= height) continue;
            DrawRectBorder(rgba, width, height, lx, ly, node.Bounds.Width, node.Bounds.Height, 245, 158, 11, 1);
            DrawNumberBadge(rgba, width, height, Math.Clamp(lx, 0, Math.Max(0, width - 24)), Math.Clamp(ly, 0, Math.Max(0, height - 16)), node.Mark, 180, 83, 9);
        }
    }

    internal static (byte[] Rgba, int Width, int Height, double Scale) PreprocessForOcr(byte[] rgba, int width, int height)
    {
        // Sample mean luminance to detect dark-mode UIs
        long lumSum = 0;
        long samples = 0;
        var stride = Math.Max(4, (rgba.Length / 4096) & ~3);
        for (var i = 0; i + 2 < rgba.Length; i += stride)
        {
            lumSum += (rgba[i] * 299 + rgba[i + 1] * 587 + rgba[i + 2] * 114) / 1000;
            samples++;
        }
        var isDark = samples > 0 && (lumSum / samples) < 110;

        var processed = new byte[rgba.Length];
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            var lum = (rgba[i] * 299 + rgba[i + 1] * 587 + rgba[i + 2] * 114) / 1000;
            if (isDark) lum = 255 - lum;
            // Mild contrast stretch for crisper glyph edges
            var stretched = Math.Clamp((int)((lum - 128) * 1.35 + 128), 0, 255);
            var b = (byte)stretched;
            processed[i] = b;
            processed[i + 1] = b;
            processed[i + 2] = b;
            processed[i + 3] = 255;
        }

        // 2x upscale small/medium captures (< 1000px edge) so Tesseract reads UI fonts accurately
        if (width <= 1000 && height <= 1000)
        {
            var upW = width * 2;
            var upH = height * 2;
            return (ResizeRgbaBilinear(processed, width, height, upW, upH), upW, upH, 2.0);
        }

        return (processed, width, height, 1.0);
    }

    private static void DrawNumberBadge(byte[] rgba, int width, int height, int x, int y, int number, byte bgR, byte bgG, byte bgB)
    {
        var text = number.ToString(CultureInfo.InvariantCulture);
        var padX = 3;
        var padY = 2;
        var charW = 6; // 5px glyph + 1px spacing
        var boxW = (text.Length * charW) - 1 + (padX * 2);
        var boxH = 7 + (padY * 2);
        FillRect(rgba, width, height, x, y, boxW, boxH, bgR, bgG, bgB);
        for (var i = 0; i < text.Length; i++)
        {
            DrawDigit5x7(rgba, width, height, x + padX + (i * charW), y + padY, text[i]);
        }
    }

    private static readonly byte[][] Digits5x7 =
    [
        [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E], // 0
        [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E], // 1
        [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F], // 2
        [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E], // 3
        [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02], // 4
        [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E], // 5
        [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E], // 6
        [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08], // 7
        [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E], // 8
        [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C]  // 9
    ];

    private static void DrawDigit5x7(byte[] rgba, int width, int height, int ox, int oy, char ch)
    {
        var idx = ch - '0';
        if (idx < 0 || idx > 9) return;
        var glyph = Digits5x7[idx];
        for (var r = 0; r < 7; r++)
        {
            var bits = glyph[r];
            for (var c = 0; c < 5; c++)
            {
                if ((bits & (1 << (4 - c))) != 0)
                {
                    SetPixel(rgba, width, height, ox + c, oy + r, 255, 255, 255);
                }
            }
        }
    }

    private static void FillRect(byte[] rgba, int width, int height, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        var x0 = Math.Clamp(x, 0, width);
        var y0 = Math.Clamp(y, 0, height);
        var x1 = Math.Clamp(x + w, 0, width);
        var y1 = Math.Clamp(y + h, 0, height);
        for (var py = y0; py < y1; py++)
        {
            for (var px = x0; px < x1; px++)
            {
                var idx = ((py * width) + px) * 4;
                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = 255;
            }
        }
    }

    internal static ComputerRect? ComputeChangedBounds(byte[] beforeRgba, byte[] afterRgba, int width, int height, int padding = 24)
    {
        if (beforeRgba.Length != afterRgba.Length || width <= 0 || height <= 0)
        {
            return null;
        }

        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var idx = rowOffset + (x * 4);
                var dr = Math.Abs(beforeRgba[idx] - afterRgba[idx]);
                var dg = Math.Abs(beforeRgba[idx + 1] - afterRgba[idx + 1]);
                var db = Math.Abs(beforeRgba[idx + 2] - afterRgba[idx + 2]);
                if (dr + dg + db > 24)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return null;
        }

        var x0 = Math.Max(0, minX - padding);
        var y0 = Math.Max(0, minY - padding);
        var x1 = Math.Min(width, maxX + padding + 1);
        var y1 = Math.Min(height, maxY + padding + 1);
        var cw = x1 - x0;
        var ch = y1 - y0;
        if ((long)cw * ch * 100 >= (long)width * height * 78)
        {
            return null;
        }
        return new ComputerRect { X = x0, Y = y0, Width = Math.Max(1, cw), Height = Math.Max(1, ch) };
    }

    internal static string FormatCompactUiTree(IReadOnlyList<ComputerUiNode> nodes)
    {
        if (nodes.Count == 0)
        {
            return "(no interactive UI nodes)";
        }

        var sb = new System.Text.StringBuilder(nodes.Count * 48);
        foreach (var n in nodes)
        {
            sb.Append('#').Append(n.Mark.ToString(CultureInfo.InvariantCulture))
              .Append(' ').Append(n.ControlType);
            if (!string.IsNullOrWhiteSpace(n.Name))
            {
                sb.Append(" \"").Append(n.Name).Append('"');
            }
            if (!string.IsNullOrWhiteSpace(n.AutomationId))
            {
                sb.Append(" id=").Append(n.AutomationId);
            }
            if (!string.IsNullOrWhiteSpace(n.Value))
            {
                sb.Append(" val=\"").Append(n.Value).Append('"');
            }
            sb.Append(" @(").Append(n.CenterX.ToString(CultureInfo.InvariantCulture))
              .Append(',').Append(n.CenterY.ToString(CultureInfo.InvariantCulture)).Append(')');
            if (n.CanInvoke) sb.Append(" [invoke]");
            if (n.CanSetValue) sb.Append(" [setValue]");
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static void DrawRectBorder(byte[] rgba, int width, int height, int x, int y, int w, int h, byte r, byte g, byte b, int thickness)
    {
        for (var t = 0; t < thickness; t++)
        {
            for (var px = x + t; px < x + w - t; px++)
            {
                SetPixel(rgba, width, height, px, y + t, r, g, b);
                SetPixel(rgba, width, height, px, y + h - 1 - t, r, g, b);
            }
            for (var py = y + t; py < y + h - t; py++)
            {
                SetPixel(rgba, width, height, x + t, py, r, g, b);
                SetPixel(rgba, width, height, x + w - 1 - t, py, r, g, b);
            }
        }
    }

    private static void SetPixel(byte[] rgba, int width, int height, int x, int y, byte r, byte g, byte b)
    {
        if (x < 0 || y < 0 || x >= width || y >= height) return;
        var idx = ((y * width) + x) * 4;
        rgba[idx] = r;
        rgba[idx + 1] = g;
        rgba[idx + 2] = b;
        rgba[idx + 3] = 255;
    }

    private static void BlendPixel(byte[] rgba, int width, int height, int x, int y, byte r, byte g, byte b, double alpha)
    {
        if (x < 0 || y < 0 || x >= width || y >= height) return;
        var idx = ((y * width) + x) * 4;
        var inv = 1.0 - alpha;
        rgba[idx] = (byte)Math.Clamp((int)Math.Round(rgba[idx] * inv + r * alpha), 0, 255);
        rgba[idx + 1] = (byte)Math.Clamp((int)Math.Round(rgba[idx + 1] * inv + g * alpha), 0, 255);
        rgba[idx + 2] = (byte)Math.Clamp((int)Math.Round(rgba[idx + 2] * inv + b * alpha), 0, 255);
    }
}
