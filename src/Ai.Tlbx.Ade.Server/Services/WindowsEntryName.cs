using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>Read the stored spelling without enumerating siblings or replacing an alias with its target.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsEntryName
{
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FindData
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        public fixed char Name[260];
        public fixed char AlternateName[14];
    }

    internal static unsafe string Read(string path, string fallback)
    {
        if (fallback.AsSpan().ContainsAny('*', '?')) return fallback;
        FindData data = default;
        var handle = FindFirstFileW(path, &data);
        if (handle == -1) return fallback;
        try
        {
            var name = new ReadOnlySpan<char>(data.Name, 260);
            var length = name.IndexOf('\0');
            return length > 0 ? new string(name[..length]) : fallback;
        }
        finally { _ = FindClose(handle); }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint FindFirstFileW(string path, FindData* data);

    [LibraryImport("kernel32.dll")]
    private static partial int FindClose(nint handle);
}
