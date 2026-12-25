using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

/// <summary>
/// Lets the service add one user to a directory inside that user's profile. The user controls the
/// surrounding path, so the change is bound to a verified handle and never follows a link.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class DirectoryAccessGrant
{
    private const uint ReadControlAndWriteDac = 0x00060000;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemanticsAndOpenReparsePoint = 0x02200000;

    internal static void Apply(string directory, SecurityIdentifier user)
    {
        directory = Path.GetFullPath(directory);
        using var handle = CreateFile(directory, ReadControlAndWriteDac, ShareAll, IntPtr.Zero, OpenExisting,
            BackupSemanticsAndOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());

        var buffer = new char[32768];
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!string.Equals(new string(buffer, 0, (int)length), @"\\?\" + directory, StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException("The MCP credential path must not contain a link.");
        }

        new HandleSecurity(handle).Grant(handle, user);
    }

    private sealed class HandleSecurity(SafeFileHandle handle)
        : ObjectSecurity<FileSystemRights>(true, ResourceType.FileObject, handle, AccessControlSections.Access)
    {
        internal void Grant(SafeFileHandle target, SecurityIdentifier user)
        {
            AddAccessRule(new AccessRule<FileSystemRights>(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Persist(target);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle handle, Span<char> path, uint length, uint flags);
}
