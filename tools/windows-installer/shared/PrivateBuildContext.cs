using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.InstallerBuild.Shared;

internal enum PrivateBuildSlot { CortexX64, CerebralX64, WorkerX86 }

// Build-only mechanical directory custody. The product adapter supplies its
// fixed same-handle access policy and real package authority separately. The
// exclusive lock coordinates cooperative builders, not hostile same-user code.
internal sealed class PrivateBuildContext : IDisposable
{
    private readonly List<SafeFileHandle> directories;
    private readonly SafeFileHandle buildLock;
    private readonly SafeFileHandle rootHandle, workHandle;
    private readonly object gate = new();
    private bool disposed, borrowing;
    internal string Root { get; }
    internal string NsisCache { get; }
    internal string Work { get; }

    private PrivateBuildContext(string root, string cache, string work, List<SafeFileHandle> directories, SafeFileHandle buildLock,
        SafeFileHandle rootHandle, SafeFileHandle workHandle)
    { Root = root; NsisCache = cache; Work = work; this.directories = directories; this.buildLock = buildLock; this.rootHandle = rootHandle; this.workHandle = workHandle; }

    internal static PrivateBuildContext Open(PrivateBuildSlot slot, Action<SafeHandle, bool> requireHeldAncestor, Action<SafeHandle> requireHeldAccess)
    {
        ArgumentNullException.ThrowIfNull(requireHeldAncestor);
        ArgumentNullException.ThrowIfNull(requireHeldAccess);
        string slotName = slot switch {
            PrivateBuildSlot.CortexX64 => "cortex-x64", PrivateBuildSlot.CerebralX64 => "cerebral-x64",
            PrivateBuildSlot.WorkerX86 => "worker-x86", _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };
        var local = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), false);
        var retained = new List<SafeFileHandle>();
        SafeFileHandle? buildLock = null;
        try
        {
            var ancestors = new Stack<string>();
            for (string? p = local; p is not null; p = Path.GetDirectoryName(p)) ancestors.Push(p);
            while (ancestors.TryPop(out var p)) {
                var handle = RetainedWindowsPath.OpenDirectory(p);
                bool volumeRoot = string.Equals(Path.TrimEndingDirectorySeparator(p),
                    Path.TrimEndingDirectorySeparator(Path.GetPathRoot(p)!), StringComparison.OrdinalIgnoreCase);
                try { requireHeldAncestor(handle, volumeRoot); retained.Add(handle); }
                catch { handle.Dispose(); throw; }
            }
            string Child(string parent, string name)
            {
                string path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(parent, name), false);
                CreatePrivateDirectoryIfMissing(path);
                var handle = RetainedWindowsPath.OpenDirectory(path);
                try { requireHeldAccess(handle); retained.Add(handle); }
                catch { handle.Dispose(); throw; }
                return path;
            }
            var pegasus = Child(local, "Pegasus");
            var installer = Child(pegasus, "InstallerBuild");
            var root = Child(installer, "v1");
            var rootHandle = retained[^1];
            // OPEN_ALWAYS with no sharing serializes cooperative builds. The
            // parent is already pinned and admitted; reject a redirected leaf.
            buildLock = OpenPrivateLock(Path.Combine(root, ".build.lock"));
            if (buildLock.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Private build context is already in use or unavailable.");
            RetainedWindowsPath.RequireKind(buildLock, false);
            requireHeldAccess(buildLock);
            var cache = Child(root, "cache");
            // The archive extractor owns first materialization of this leaf;
            // an empty pre-created leaf would be mistaken for a complete cache.
            var nsis = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(cache, "nsis-3.12"), false);
            var workRoot = Child(root, "work");
            var work = Child(workRoot, slotName);
            var workHandle = retained[^1];
            var result = new PrivateBuildContext(root, nsis, work, retained, buildLock, rootHandle, workHandle);
            buildLock = null; retained = [];
            return result;
        }
        catch (Exception original)
        {
            var failures = new List<Exception> { original };
            try { buildLock?.Dispose(); } catch (Exception error) { failures.Add(error); }
            for (int i = retained.Count - 1; i >= 0; i--)
                try { retained[i].Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 1) throw new AggregateException("Private build admission and cleanup failed.", failures);
            throw;
        }
    }

    // Synchronous borrow only: a recipient may inspect or duplicate these
    // actual held objects while the lifecycle gate is held, but must never
    // dispose the borrowed handles or retain their wrappers after the callback.
    internal void WithIdentityHandles(Action<SafeFileHandle, SafeFileHandle> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Context identity borrows cannot be nested.");
            if (rootHandle.IsClosed || rootHandle.IsInvalid || workHandle.IsClosed || workHandle.IsInvalid)
                throw new IOException("Actual build context identity handles are unavailable.");
            borrowing = true;
            try { action(rootHandle, workHandle); }
            finally { borrowing = false; }
        }
    }

    // A live child or uncertain process result must keep the context reachable;
    // the owning product adapter, not this directory primitive, enforces that.
    public void Dispose()
    {
        lock (gate)
        {
        if (borrowing) throw new InvalidOperationException("Build context cannot be released inside an identity borrow.");
        if (disposed) return;
        disposed = true;
        var failures = new List<Exception>();
        try { buildLock.Dispose(); } catch (Exception error) { failures.Add(error); }
        for (int i = directories.Count - 1; i >= 0; i--)
            try { directories[i].Dispose(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0) throw new AggregateException("Private build context release failed.", failures);
        }
    }

    private static void CreatePrivateDirectoryIfMissing(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("The build user is unavailable.");
        var sddl = $"O:{sid}D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;{sid})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Private build security descriptor is unavailable.");
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            if (!CreateDirectory(path, ref attributes))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 183) throw new Win32Exception(error, "Private build directory could not be created.");
            }
        }
        finally { _ = LocalFree(descriptor); }
    }

    private static SafeFileHandle OpenPrivateLock(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("The build user is unavailable.");
        var sddl = $"O:{sid}D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;{sid})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Private lock security descriptor is unavailable.");
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            return CreateFile(path, 0xc0000000, 0, ref attributes, 4, 0x00200080, IntPtr.Zero);
        }
        finally { _ = LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes security);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, ref SecurityAttributes security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
