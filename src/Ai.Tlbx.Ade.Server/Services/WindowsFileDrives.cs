using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.Ade.Server.Services;

[SupportedOSPlatform("windows")]
internal static partial class WindowsFileDrives
{
    // The logical drive mask can belong to the service process. Ask the network
    // provider for connections in the impersonated logon without opening shares.
    internal static IEnumerable<DriveInfo> Enumerate()
    {
        var drives = DriveInfo.GetDrives().ToDictionary(drive => char.ToUpperInvariant(drive.Name[0]));
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            if (drives.TryGetValue(letter, out var drive))
                yield return drive;
            else if (IsConnected(letter))
                yield return new DriveInfo($"{letter}:\\");
        }
    }

    private static unsafe bool IsConnected(char letter)
    {
        const int errorMoreData = 234;
        int length = 256;
        char* remote = stackalloc char[length];
        return WNetGetConnection($"{letter}:", remote, ref length) is 0 or errorMoreData;
    }

    [LibraryImport("mpr.dll", EntryPoint = "WNetGetConnectionW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int WNetGetConnection(string localName, char* remoteName, ref int length);
}
