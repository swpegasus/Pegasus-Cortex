using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// The fixed local-feed profile accepts no machine NuGet defaults. Protected
// directory handles and their ACLs keep foreign writers out of that namespace;
// trusted machine servicing remains within the build-host trust boundary.
internal sealed class CortexFixedMachineDefaults : IDisposable
{
    private static readonly Guid ProgramFilesId = new("905e63b6-c1bf-494e-b29c-65b732d3d21a");
    private static readonly Guid ProgramFilesX86Id = new("7c5a40ef-a0fb-4bfc-874a-c0f2e0b9fa8e");
    private readonly object gate = new();
    private readonly List<SafeFileHandle> held;
    private readonly string programFiles, programFilesX86;
    private bool disposed, borrowing;

    private CortexFixedMachineDefaults(List<SafeFileHandle> held, string programFiles, string programFilesX86)
    { this.held = held; this.programFiles = programFiles; this.programFilesX86 = programFilesX86; }

    internal static CortexFixedMachineDefaults OpenFixed()
    {
        var held = new List<SafeFileHandle>();
        try {
            string pf = KnownFolder(ProgramFilesId), x86 = KnownFolder(ProgramFilesX86Id);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void HoldChain(string path) {
                var chain = new Stack<string>();
                for (string? p = path; p is not null; p = Path.GetDirectoryName(p)) chain.Push(p);
                while (chain.TryPop(out string? p)) {
                    if (!paths.Add(p)) continue;
                    var h = RetainedWindowsPath.OpenDirectory(p);
                    try {
                        bool volume = string.Equals(Path.TrimEndingDirectorySeparator(p), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(p)!), StringComparison.OrdinalIgnoreCase);
                        CortexPublicationAccessPolicy.RequireHeldMachineTool(h, ancestor: true, volumeRoot: volume);
                        held.Add(h);
                    } catch { h.Dispose(); throw; }
                }
            }
            HoldChain(pf); HoldChain(x86);
            string nuget = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(x86, "NuGet"), false);
            if (Exists(nuget)) {
                HoldChain(nuget);
                string defaults = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(nuget, "NuGetDefaults.config"), false);
                if (Exists(defaults)) throw new InvalidDataException("Machine NuGet defaults exist; this fixed local-feed profile refuses to ignore them.");
            }
            return new CortexFixedMachineDefaults(held, pf, x86);
        } catch (Exception original) {
            var errors = new List<Exception> { original };
            for (int i = held.Count - 1; i >= 0; i--) try { held[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("Machine-defaults admission and cleanup failed.", errors);
            throw;
        }
    }

    internal void WithRoots(Action<string, string> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Machine-defaults custody cannot be borrowed recursively.");
            borrowing = true;
            try { action(programFiles, programFilesX86); } finally { borrowing = false; }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Machine-defaults custody is borrowed.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            for (int i = held.Count - 1; i >= 0; i--) try { held[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Machine-defaults custody release failed.", errors);
        }
    }

    private static string KnownFolder(Guid id)
    {
        int error = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr value);
        try {
            if (error != 0) Marshal.ThrowExceptionForHR(error);
            return RetainedWindowsPath.RequireCanonicalPath(Marshal.PtrToStringUni(value) ?? throw new IOException("Known folder is unavailable."), false);
        }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    private static bool Exists(string path)
    {
        if (GetFileAttributes(path) != uint.MaxValue) return true;
        int error = Marshal.GetLastWin32Error();
        if (error is 2 or 3) return false;
        throw new Win32Exception(error, "Machine NuGet defaults cannot be inspected.");
    }

    [DllImport("shell32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileAttributes(string path);
}
