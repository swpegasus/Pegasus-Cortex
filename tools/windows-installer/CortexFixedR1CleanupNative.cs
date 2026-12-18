using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Narrow same-object operations for the fixed R1 scratch plan. These methods
// carry no authority to select paths; the one-shot plan owns that decision.
internal static class CortexFixedR1CleanupNative
{
    internal static SafeFileHandle Open(string path, bool directory, bool deleteAccess)
    {
        path = RetainedWindowsPath.RequireCanonicalPath(path, false);
        uint access = directory ? 0x00020081u : 0x80000000u;
        if (deleteAccess) access = 0x00030080u | (directory ? 1u : 0u);
        // Files remain protected against byte writes through the transition.
        // Directories keep the reviewed read/write/delete sharing profile.
        uint share = directory ? 7u : 5u;
        var handle = CreateFile(path, access, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) {
            int error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("The fixed scratch entry cannot be opened for its requested access.", new Win32Exception(error));
        }
        try {
            RetainedWindowsPath.RequireKind(handle, directory);
            var buffer = new StringBuilder(RetainedWindowsPath.MaximumWindowsPathCharacters + 8);
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            string final = buffer.ToString();
            if (length == 0 || length >= buffer.Capacity || !final.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(final[4..]), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The fixed scratch entry escaped its canonical path.");
            return handle;
        } catch { handle.Dispose(); throw; }
    }

    internal static void MarkForDeletion(SafeFileHandle handle)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The fixed scratch entry could not be marked for deletion.");
    }

    internal static void RequireAbsent(string path)
    {
        uint attributes = GetFileAttributes(path);
        if (attributes != uint.MaxValue || Marshal.GetLastWin32Error() != 2)
            throw new IOException("The fixed scratch entry's absence is not confirmed.");
    }

    [DllImport("kernel32.dll", EntryPoint="CreateFileW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint="GetFinalPathNameByHandleW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte data, uint size);
    [DllImport("kernel32.dll", EntryPoint="GetFileAttributesW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetFileAttributes(string path);
}
