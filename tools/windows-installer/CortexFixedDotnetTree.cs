using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Retains the installed dotnet namespace, not an assertion that it is a
// complete build environment. In particular Windows/system DLLs, the host
// process, source, packages and generated private inputs require separate
// admission. The trusted machine-tool owner/admin boundary applies throughout.
internal sealed class CortexFixedDotnetTree : IDisposable
{
    private const int MaximumEntries = 20000;
    private readonly object gate = new();
    private readonly List<SafeFileHandle> directories;
    private readonly RetainedBuildInputs files;
    private bool disposed, borrowing;

    private CortexFixedDotnetTree(List<SafeFileHandle> directories, RetainedBuildInputs files)
    { this.directories = directories; this.files = files; }

    internal static CortexFixedDotnetTree OpenFixed() => OpenRoot(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));

    // The fixed system PowerShell tree is a separate cohort, with exactly the
    // same machinery and machine-writer policy; callers cannot select a root.
    internal static CortexFixedDotnetTree OpenPowerShellFixed() => OpenRoot(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"));

    private static CortexFixedDotnetTree OpenRoot(string fixedRoot)
    {
        string root = RetainedWindowsPath.RequireCanonicalPath(fixedRoot, false);
        var heldDirectories = new List<SafeFileHandle>();
        RetainedBuildInputs? heldFiles = null;
        try {
            // Admit all ancestors first. A retained directory prevents rename;
            // its actual descriptor limits who can change its selected children.
            var ancestors = new Stack<string>();
            for (string? p = Path.GetDirectoryName(root); p is not null; p = Path.GetDirectoryName(p)) ancestors.Push(p);
            while (ancestors.TryPop(out string? p)) {
                var handle = RetainedWindowsPath.OpenDirectory(p);
                try {
                    bool volume = string.Equals(Path.TrimEndingDirectorySeparator(p),
                        Path.TrimEndingDirectorySeparator(Path.GetPathRoot(p)!), StringComparison.OrdinalIgnoreCase);
                    CortexPublicationAccessPolicy.RequireHeldMachineTool(handle, ancestor: true, volumeRoot: volume);
                    heldDirectories.Add(handle);
                } catch { handle.Dispose(); throw; }
            }

            var pending = new Stack<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new List<string>();
            pending.Push(root);
            names.Add(root);
            int count = 1;
            while (pending.TryPop(out string? directory)) {
                string canonical = RetainedWindowsPath.RequireCanonicalPath(directory, false);
                var handle = RetainedWindowsPath.OpenDirectory(canonical);
                try {
                    // Inherit-only ACEs do not apply to this directory. Every
                    // selected descendant is separately checked on its handle.
                    CortexPublicationAccessPolicy.RequireHeldMachineTool(handle, ancestor: true, volumeRoot: false);
                    heldDirectories.Add(handle);
                } catch { handle.Dispose(); throw; }

                foreach (string child in Directory.EnumerateFileSystemEntries(canonical)) {
                    string path = RetainedWindowsPath.RequireCanonicalPath(child, false);
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("The fixed dotnet tree contains a reparse point.");
                    if (!names.Add(path) || ++count > MaximumEntries)
                        throw new InvalidDataException("The fixed dotnet tree has duplicate entries or exceeds its bound.");
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                    else paths.Add(path);
                }
            }

            // Capture uses read-only, no-delete file objects and checks each
            // plain file. Apply the machine policy to those very same objects.
            heldFiles = RetainedBuildInputs.Open(paths);
            heldFiles.RequireHeldFilesUnder(root, handle =>
                CortexPublicationAccessPolicy.RequireHeldMachineTool(handle, ancestor: false, volumeRoot: false));
            var result = new CortexFixedDotnetTree(heldDirectories, heldFiles);
            heldDirectories = []; heldFiles = null;
            return result;
        } catch (Exception original) {
            var errors = new List<Exception> { original };
            try { heldFiles?.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = heldDirectories.Count - 1; i >= 0; --i)
                try { heldDirectories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("Dotnet tree capture and cleanup failed.", errors);
            throw;
        }
    }

    // The owner duplicates the actual objects during this synchronous borrow;
    // paths and hash rows alone do not convey custody or launch authority.
    internal void WithBorrowedHandles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<System.Runtime.InteropServices.SafeHandle>, IReadOnlyList<SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Dotnet tree borrows cannot be nested.");
            borrowing = true;
            try {
                files.WithBorrowedObjects((rows, all, fileHandles) => {
                    var combined = all.Concat(directories).ToArray();
                    if (combined.Any(handle => handle.IsClosed || handle.IsInvalid)) throw new IOException("Dotnet tree custody is unavailable.");
                    action(rows, Array.AsReadOnly(combined), fileHandles);
                });
            } finally { borrowing = false; }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Dotnet tree custody cannot be released inside its callback.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            try { files.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; --i)
                try { directories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Dotnet tree custody release failed.", errors);
        }
    }
}
