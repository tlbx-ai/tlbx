using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>Ask the built-in Windows JPEG decoder for a reduced raster, before allocating full-size pixels.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsJpegPreview
{
    // Windows SDK wincodec.h: IWICBitmapDecoder and IWICBitmapSourceTransform.
    private static readonly Guid JpegDecoder = new("9456a480-e88b-43ea-9e73-0b2d9b71b1ca");
    private static readonly Guid DecoderInterface = new("9edde9e7-8dee-47ea-99df-e6faf2ed44bf");
    private static readonly Guid TransformInterface = new("3b16811b-6a43-4ec9-b713-3d5a0c13b940");
    private static readonly Guid Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);
    [DllImport("shlwapi.dll")]
    private static extern nint SHCreateMemStream(byte* data, uint length);

    private static nint* Methods(nint instance) => *(nint**)instance;

    internal static (byte[] Data, int Width, int Height)? Decode(byte[] jpeg, int width, int height)
    {
        if (CoInitializeEx(0, 0) < 0) return null;
        nint stream = 0, decoder = 0, frame = 0, transform = 0;
        try
        {
            fixed (byte* bytes = jpeg) stream = SHCreateMemStream(bytes, (uint)jpeg.Length);
            if (stream == 0 || CoCreateInstance(JpegDecoder, 0, 1, DecoderInterface, out decoder) < 0) return null;
            var initialize = (delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Methods(decoder)[4];
            var getFrame = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Methods(decoder)[13];
            if (initialize(decoder, stream, 0) < 0 || getFrame(decoder, 0, &frame) < 0 ||
                Marshal.QueryInterface(frame, in TransformInterface, out transform) < 0) return null;

            var closestSize = (delegate* unmanaged[Stdcall]<nint, int*, int*, int>)Methods(transform)[4];
            var closestFormat = (delegate* unmanaged[Stdcall]<nint, Guid*, int>)Methods(transform)[5];
            var copyPixels = (delegate* unmanaged[Stdcall]<nint, nint, int, int, Guid*, uint, int, int, byte*, int>)Methods(transform)[3];
            var format = Bgr24;
            if (closestSize(transform, &width, &height) < 0 || width <= 0 || height <= 0 ||
                (long)width * height > 2_000_000 ||
                closestFormat(transform, &format) < 0 || format != Bgr24) return null;
            var bgr = new byte[width * height * 3];
            fixed (byte* output = bgr)
            {
                if (copyPixels(transform, 0, width, height, &format, 0, width * 3, bgr.Length, output) < 0) return null;
            }
            var rgba = new byte[width * height * 4];
            for (int i = 0, j = 0; i < bgr.Length; i += 3, j += 4)
            {
                rgba[j] = bgr[i + 2];
                rgba[j + 1] = bgr[i + 1];
                rgba[j + 2] = bgr[i];
                rgba[j + 3] = 255;
            }
            return (rgba, width, height);
        }
        finally
        {
            if (transform != 0) Marshal.Release(transform);
            if (frame != 0) Marshal.Release(frame);
            if (decoder != 0) Marshal.Release(decoder);
            if (stream != 0) Marshal.Release(stream);
            CoUninitialize();
        }
    }
}
