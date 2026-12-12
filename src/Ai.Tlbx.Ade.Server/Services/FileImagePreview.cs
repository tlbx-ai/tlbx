using StbImageSharp;
using StbImageWriteSharp;
using WriteColorComponents = StbImageWriteSharp.ColorComponents;

namespace Ai.Tlbx.Ade.Server.Services;

internal static class FileImagePreview
{
    internal const int MaxWidth = 1000;
    internal const int MaxHeight = 360;
    private const int MaxCacheBytes = 8 * 1024 * 1024;
    private const long MaxPixels = 64_000_000;
    internal const long MaxEncodedBytes = 64 * 1024 * 1024;
    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<string, Entry> Cache = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly SemaphoreSlim DecodeGate = new(1, 1);
    private static int _cacheBytes;
    private static long _sequence;
    private readonly record struct Entry(long Length, long Stamp, byte[] Bytes, string ContentType, long Sequence);

    internal static async Task<(byte[] Bytes, string ContentType)?> GetAsync(FileInfo file, CancellationToken ct)
    {
        var path = file.FullName;
        // Cache hits must still prove OS read access under the session's identity.
        using var access = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (access.Length > MaxEncodedBytes) return null;
        var stamp = file.LastWriteTimeUtc.Ticks;
        (byte[] Bytes, string ContentType)? Cached()
        {
            lock (CacheLock)
            {
                if (!Cache.TryGetValue(path, out var value) || value.Length != file.Length || value.Stamp != stamp) return null;
                Cache[path] = value with { Sequence = ++_sequence };
                return (value.Bytes, value.ContentType);
            }
        }
        if (Cached() is { } cached) return cached;
        // A burst of images must not allocate a full decoded raster per request.
        await DecodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Cached() is { } queued) return queued;
            ct.ThrowIfCancellationRequested();
            var encoded = Encode(path);
            if (encoded is null) return null;
            lock (CacheLock)
            {
                if (Cache.Remove(path, out var previous)) _cacheBytes -= previous.Bytes.Length;
                Cache[path] = new(file.Length, stamp, encoded.Value.Bytes, encoded.Value.ContentType, ++_sequence);
                _cacheBytes += encoded.Value.Bytes.Length;
                while (Cache.Count > 64 || _cacheBytes > MaxCacheBytes)
                {
                    var oldest = Cache.MinBy(static pair => pair.Value.Sequence);
                    Cache.Remove(oldest.Key);
                    _cacheBytes -= oldest.Value.Bytes.Length;
                }
            }
            return encoded;
        }
        finally { DecodeGate.Release(); }
    }

    private static (byte[] Bytes, string ContentType)? Encode(string path)
    {
        try
        {
            var raw = File.ReadAllBytes(path);
            if (BackgroundImageEncoder.IsWebp(raw))
            {
                return (raw, "image/webp");
            }

            using var infoStream = new MemoryStream(raw, writable: false);
            var info = ImageInfo.FromStream(infoStream);
            if (!info.HasValue || info.Value.Width <= 0 || info.Value.Height <= 0 ||
                (long)info.Value.Width * info.Value.Height > MaxPixels)
            {
                return null;
            }

            var decoded = ImageResult.FromMemory(raw, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            var orientation = BackgroundImageEncoder.IsJpeg(raw)
                ? BackgroundImageEncoder.ReadJpegExifOrientation(raw)
                : 1;
            var (rgba, width, height) = BackgroundImageEncoder.ApplyOrientation(
                decoded.Data, decoded.Width, decoded.Height, orientation);

            var scale = Math.Min(1f, Math.Min((float)MaxWidth / width, (float)MaxHeight / height));
            if (scale < 1f)
            {
                var targetW = Math.Max(1, (int)Math.Round(width * scale));
                var targetH = Math.Max(1, (int)Math.Round(height * scale));
                rgba = BackgroundImageEncoder.ResizeBilinear(rgba, width, height, targetW, targetH);
                width = targetW;
                height = targetH;
            }

            var hasAlpha = false;
            for (var i = 3; i < rgba.Length; i += 4)
            {
                if (rgba[i] < 255) { hasAlpha = true; break; }
            }

            using var output = new MemoryStream();
            var writer = new ImageWriter();
            if (hasAlpha)
            {
                writer.WritePng(rgba, width, height, WriteColorComponents.RedGreenBlueAlpha, output);
                return (output.ToArray(), "image/png");
            }

            var rgb = new byte[width * height * 3];
            for (int s = 0, d = 0; s < rgba.Length; s += 4, d += 3)
            {
                rgb[d] = rgba[s];
                rgb[d + 1] = rgba[s + 1];
                rgb[d + 2] = rgba[s + 2];
            }
            writer.WriteJpg(rgb, width, height, WriteColorComponents.RedGreenBlue, output, 82);
            return (output.ToArray(), "image/jpeg");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
