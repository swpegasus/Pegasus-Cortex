using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Mechanical identity custody only. It cannot admit a package, prove a build,
// mint an output cohort, authorize execution or replace the product verifier.
// The future privately constructed output cohort must own this object together
// with actual retained files and an observed successful owned build generation.
internal sealed class CortexBuildContextIdentity : IDisposable
{
    private readonly object gate = new();
    private readonly SafeFileHandle root, work;
    private bool disposed, borrowing;
    private CortexBuildContextIdentity(SafeFileHandle root, SafeFileHandle work) { this.root = root; this.work = work; }

    internal static CortexBuildContextIdentity Capture(PrivateBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        CortexBuildContextIdentity? result = null;
        context.WithIdentityHandles((root, work) => result = CaptureBorrowed(root, work));
        return result ?? throw new InvalidOperationException("Actual build context identity was not retained.");
    }

    // Only use while the true context owner holds its synchronous borrow.
    internal static CortexBuildContextIdentity CaptureBorrowed(SafeFileHandle root, SafeFileHandle work)
    {
        SafeFileHandle? rootCopy = null, workCopy = null;
        try
        {
            rootCopy = Duplicate(root);
            workCopy = Duplicate(work);
            RequireSame(root, rootCopy);
            RequireSame(work, workCopy);
            var result = new CortexBuildContextIdentity(rootCopy!, workCopy!);
            rootCopy = null; workCopy = null;
            return result;
        }
        catch (Exception original)
        {
            var failures = new List<Exception> { original };
            try { workCopy?.Dispose(); } catch (Exception e) { failures.Add(e); }
            try { rootCopy?.Dispose(); } catch (Exception e) { failures.Add(e); }
            if (failures.Count > 1) throw new AggregateException("Build identity capture and cleanup failed.", failures);
            throw;
        }
    }

    // Other load contexts may supply only live BCL handle wrappers through a
    // synchronous borrow; no CLR cast, path, or caller-provided ID is proof.
    internal void RequireSameObjects(SafeFileHandle currentRoot, SafeFileHandle currentWork)
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            RequireSame(root, currentRoot);
            RequireSame(work, currentWork);
        }
    }

    internal void WithBorrowedHandles(Action<SafeFileHandle, SafeFileHandle> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Build identity borrows cannot be nested.");
            borrowing = true;
            try { action(root, work); } finally { borrowing = false; }
        }
    }

    // A separately loaded Setup assembly may compare BCL handles borrowed from
    // the actual prior cohort; it never accepts a path or caller-supplied ID.
    internal static void RequireSameObjects(SafeFileHandle priorRoot, SafeFileHandle priorWork,
        SafeFileHandle currentRoot, SafeFileHandle currentWork)
    {
        RequireSame(priorRoot, currentRoot);
        RequireSame(priorWork, currentWork);
    }

    internal static void RequireSameFile(SafeFileHandle prior, SafeFileHandle current) => RequireSame(prior, current);

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Build identity cannot be released while borrowed.");
            if (disposed) return;
            disposed = true;
            var failures = new List<Exception>();
            try { work.Dispose(); } catch (Exception e) { failures.Add(e); }
            try { root.Dispose(); } catch (Exception e) { failures.Add(e); }
            if (failures.Count != 0) throw new AggregateException("Build identity release failed.", failures);
        }
    }

    private static SafeFileHandle Duplicate(SafeFileHandle source)
    {
        if (source.IsClosed || source.IsInvalid || !DuplicateHandle(GetCurrentProcess(), source, GetCurrentProcess(), out var copy, 0, false, 2))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The held context object could not be duplicated.");
        return copy;
    }

    private static void RequireSame(SafeFileHandle held, SafeFileHandle current)
    {
        if (held.IsClosed || held.IsInvalid || current.IsClosed || current.IsInvalid ||
            !GetFileInformationByHandleEx(held, 18, out var a, (uint)Marshal.SizeOf<FileIdInfo>()) ||
            !GetFileInformationByHandleEx(current, 18, out var b, (uint)Marshal.SizeOf<FileIdInfo>()))
            throw new IOException("Held build context identity is unavailable.");
        if ((a.IdLow == 0 && a.IdHigh == 0) || a.Volume != b.Volume || a.IdLow != b.IdLow || a.IdHigh != b.IdHigh)
            throw new InvalidDataException("The acquired build context is not the retained native object.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct FileIdInfo { internal ulong Volume, IdLow, IdHigh; }
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr fromProcess, SafeFileHandle from, IntPtr toProcess, out SafeFileHandle result, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileIdInfo value, uint bytes);
}
