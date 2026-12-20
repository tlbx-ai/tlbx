using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

// Only pixels supplied by the authenticated RFB server enter the system image
// APIs. No capture of the console, additional macOS permissions or helper app.
[SupportedOSPlatform("macos")]
internal static unsafe partial class MacVncImage
{
    private const string Accelerate = "/System/Library/Frameworks/Accelerate.framework/Accelerate";
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    // vImage scales the four channels independently. Both buffers are RGBX.
    [StructLayout(LayoutKind.Sequential)]
    private struct ImageBuffer(byte* data, int width, int height, int stride)
    {
        public byte* Data = data;
        public nuint Height = (nuint)height;
        public nuint Width = (nuint)width;
        public nuint RowBytes = (nuint)stride;
    }

    internal static bool Scale(ReadOnlySpan<byte> pixels, int width, int height, int stride,
        Span<byte> scaled, int columns, int rows)
    {
        if (width <= 0 || height <= 0 || columns <= 0 || rows <= 0 ||
            stride < width * 4L || pixels.Length < (height - 1L) * stride + width * 4L ||
            scaled.Length < columns * 4L * rows) return false;

        fixed (byte* src = pixels, dst = scaled)
        {
            var input = new ImageBuffer(src, width, height, stride);
            var output = new ImageBuffer(dst, columns, rows, columns * 4);
            return vImageScale_ARGB8888(&input, &output, 0, 0) == 0;
        }
    }

    // ImageIO writes a self-contained baseline JPEG for each changed region.
    // The destination owns its bytes until Finalize. Reuse the managed output
    // on subsequent frames, and keep the original pixels if JPEG is larger.
    internal static int Jpeg(ReadOnlySpan<byte> pixels, int width, int height, double quality, ref byte[] buffer)
    {
        if (width <= 0 || height <= 0 || pixels.Length != width * 4L * height) return 0;
        nint space = 0, provider = 0, image = 0, data = 0, type = 0, destination = 0, options = 0, value = 0;
        fixed (byte* src = pixels)
        {
            try
            {
                space = CGColorSpaceCreateDeviceRGB();
                if (space == 0) return 0;
                const uint SkipLast = 5; // kCGImageAlphaNoneSkipLast
                // ImageIO reads the pinned RGBX bytes directly, without a
                // bitmap-context snapshot. Release every consumer before unpinning.
                provider = CGDataProviderCreateWithData(0, src, (nuint)pixels.Length, 0);
                if (provider == 0) return 0;
                image = CGImageCreate((nuint)width, (nuint)height, 8, 32, (nuint)(width * 4),
                    space, SkipLast, provider, 0, 0, 0);
                data = CFDataCreateMutable(0, 0);
                type = CFStringCreateWithCString(0, "public.jpeg", 0x08000100);
                if (image == 0 || data == 0 || type == 0) return 0;
                destination = CGImageDestinationCreateWithData(data, type, 1, 0);
                if (destination == 0) return 0;

                // Both key and value outlive the non-retaining dictionary.
                var key = QualityKey;
                value = CFNumberCreate(0, 13, &quality); // kCFNumberDoubleType
                if (key != 0 && value != 0)
                    options = CFDictionaryCreate(0, &key, &value, 1, 0, 0);
                CGImageDestinationAddImage(destination, image, options);
                if (CGImageDestinationFinalize(destination) == 0) return 0;
                var size = CFDataGetLength(data);
                if (size <= 0) return 0;
                if (size >= pixels.Length) return -1; // Already tried. Fall back directly to Raw.
                if (buffer.Length < size) buffer = GC.AllocateUninitializedArray<byte>((int)size + 8192);
                new ReadOnlySpan<byte>(CFDataGetBytePtr(data), (int)size).CopyTo(buffer);
                return (int)size;
            }
            finally
            {
                if (destination != 0) CFRelease(destination);
                if (options != 0) CFRelease(options);
                if (value != 0) CFRelease(value);
                if (type != 0) CFRelease(type);
                if (data != 0) CFRelease(data);
                if (image != 0) CFRelease(image);
                if (provider != 0) CFRelease(provider);
                if (space != 0) CFRelease(space);
            }
        }
    }

    private static readonly nint QualityKey =
        NativeLibrary.TryLoad(ImageIO, out var library) &&
        NativeLibrary.TryGetExport(library, "kCGImageDestinationLossyCompressionQuality", out var key)
            ? Marshal.ReadIntPtr(key) : 0;

    [LibraryImport(Accelerate)]
    private static partial nint vImageScale_ARGB8888(ImageBuffer* src, ImageBuffer* dest, nint temp, uint flags);
    [LibraryImport(Graphics)]
    private static partial nint CGColorSpaceCreateDeviceRGB();
    [LibraryImport(Graphics)]
    private static partial nint CGDataProviderCreateWithData(nint info, byte* data, nuint size, nint releaseData);
    [LibraryImport(Graphics)]
    private static partial nint CGImageCreate(nuint width, nuint height, nuint bitsPerComponent, nuint bitsPerPixel,
        nuint stride, nint space, uint info, nint provider, nint decode, byte interpolate, uint intent);
    [LibraryImport(ImageIO)]
    private static partial nint CGImageDestinationCreateWithData(nint data, nint type, nuint count, nint options);
    [LibraryImport(ImageIO)]
    private static partial void CGImageDestinationAddImage(nint destination, nint image, nint options);
    [LibraryImport(ImageIO)]
    private static partial byte CGImageDestinationFinalize(nint destination);
    [LibraryImport(Foundation)]
    private static partial nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count,
        nint keyCallbacks, nint valueCallbacks);
    [LibraryImport(Foundation)]
    private static partial nint CFNumberCreate(nint allocator, nint type, double* value);
    [LibraryImport(Foundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [LibraryImport(Foundation)]
    private static partial nint CFDataCreateMutable(nint allocator, nint capacity);
    [LibraryImport(Foundation)]
    private static partial nint CFDataGetLength(nint data);
    [LibraryImport(Foundation)]
    private static partial byte* CFDataGetBytePtr(nint data);
    [LibraryImport(Foundation)]
    private static partial void CFRelease(nint value);
}
