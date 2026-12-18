using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// NuGet's proxy initialization independently reads real user settings. This
// owner retains their actual protected namespace; it never creates, parses,
// copies, redirects or changes settings. Same-user/admin peers are trusted.
internal sealed class CortexFixedNuGetUserSettings : IDisposable
{
    private const int MaximumAdditionalFiles = 256;
    private const long MaximumFileBytes = 1024 * 1024;
    private const long MaximumTotalBytes = 16 * 1024 * 1024;
    private readonly object gate = new();
    private readonly string appData, primaryPath, additionalPath;
    private readonly List<(string Path, SafeFileHandle Handle)> directories;
    private readonly Dictionary<string, SafeFileHandle> files;
    private readonly bool hasAdditionalDirectory;
    private bool disposed, borrowing;

    private CortexFixedNuGetUserSettings(string appData, string primaryPath, string additionalPath,
        List<(string, SafeFileHandle)> directories, Dictionary<string, SafeFileHandle> files, bool hasAdditionalDirectory)
    { this.appData = appData; this.primaryPath = primaryPath; this.additionalPath = additionalPath;
      this.directories = directories; this.files = files; this.hasAdditionalDirectory = hasAdditionalDirectory; }

    internal static CortexFixedNuGetUserSettings OpenFixed()
    {
        string appData = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), false);
        string nuget = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(appData, "NuGet"), false);
        string primary = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(nuget, "NuGet.Config"), false);
        string additional = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(nuget, "config"), false);
        var directories = new List<(string Path, SafeFileHandle Handle)>();
        var files = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        try {
            var chain = new Stack<string>();
            for (string? p = nuget; p is not null; p = Path.GetDirectoryName(p)) chain.Push(p);
            while (chain.TryPop(out string? p)) HoldDirectory(p, appData, directories);
            HoldFile(primary, files);
            bool exists = Exists(additional);
            if (exists) {
                HoldDirectory(additional, appData, directories);
                foreach (string child in SelectedAdditionalFiles(additional)) {
                    if (files.Count > MaximumAdditionalFiles) throw new InvalidDataException("Too many NuGet user settings files.");
                    HoldFile(RetainedWindowsPath.RequireCanonicalPath(child, false), files);
                }
            }
            RequireFileSizes(files.Values);
            var result = new CortexFixedNuGetUserSettings(appData, primary, additional, directories, files, exists);
            result.RequireCurrent();
            return result;
        } catch (Exception original) {
            var errors = new List<Exception> { original };
            foreach (var file in files.Values) try { file.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; i--) try { directories[i].Handle.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("NuGet user-settings admission and cleanup failed.", errors);
            throw;
        }
    }

    private static void HoldDirectory(string path, string appData, List<(string Path, SafeFileHandle Handle)> held)
    {
        var handle = RetainedWindowsPath.OpenDirectory(path);
        try {
            if (path.StartsWith(appData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                CortexPublicationAccessPolicy.RequireHeldObject(handle);
            else {
                bool volume = string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!), StringComparison.OrdinalIgnoreCase);
                CortexPublicationAccessPolicy.RequireHeldAncestor(handle, volume);
            }
            held.Add((path, handle));
        } catch { handle.Dispose(); throw; }
    }

    private static void HoldFile(string path, Dictionary<string, SafeFileHandle> held)
    {
        var handle = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
        try {
            RetainedWindowsPath.RequireKind(handle, false);
            CortexPublicationAccessPolicy.RequireHeldObject(handle);
            if (!held.TryAdd(path, handle)) throw new InvalidDataException("NuGet user settings contain a path collision.");
        } catch { handle.Dispose(); throw; }
    }

    internal void RequireCurrent()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach (var (path, held) in directories) {
                using var current = RetainedWindowsPath.OpenDirectory(path);
                CortexBuildContextIdentity.RequireSameFile(held, current);
            }
            if (Exists(additionalPath) != hasAdditionalDirectory) throw new IOException("The NuGet additional-settings namespace changed.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primaryPath };
            if (hasAdditionalDirectory) foreach (string child in SelectedAdditionalFiles(additionalPath)) {
                string path = RetainedWindowsPath.RequireCanonicalPath(child, false);
                if (names.Count > MaximumAdditionalFiles || !files.ContainsKey(path) || !names.Add(path))
                    throw new InvalidDataException("The NuGet additional-settings inventory changed or exceeded its bound.");
            }
            if (!names.SetEquals(files.Keys)) throw new InvalidDataException("The NuGet user-settings inventory changed.");
            foreach (var (path, held) in files) {
                using var current = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
                RetainedWindowsPath.RequireKind(current, false);
                CortexPublicationAccessPolicy.RequireHeldObject(current);
                CortexBuildContextIdentity.RequireSameFile(held, current);
            }
            RequireFileSizes(files.Values);
        }
    }

    private static void RequireFileSizes(IEnumerable<SafeFileHandle> held)
    {
        long total = 0;
        foreach (var file in held) {
            long bytes = RandomAccess.GetLength(file);
            if (bytes < 0 || bytes > MaximumFileBytes || total > MaximumTotalBytes - bytes)
                throw new InvalidDataException("NuGet user settings exceed their fixed size bounds.");
            total += bytes;
        }
    }

    // Match NuGet's Windows top-level *.config selection and exclude the
    // default basename. Other entries are not admitted or modified. Selected
    // paths still must be plain, bounded, privately held files.
    private static IEnumerable<string> SelectedAdditionalFiles(string directory)
    {
        foreach (string path in Directory.EnumerateFiles(directory, "*.config", SearchOption.TopDirectoryOnly))
            if (!string.Equals(Path.GetFileName(path), "NuGet.Config", StringComparison.OrdinalIgnoreCase)) yield return path;
    }

    internal void WithRoot(Action<string> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("NuGet user-settings custody cannot be borrowed recursively.");
            borrowing = true;
            try { action(appData); } finally { borrowing = false; }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("NuGet user-settings custody is borrowed.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            foreach (var file in files.Values) try { file.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; i--) try { directories[i].Handle.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("NuGet user-settings custody release failed.", errors);
        }
    }

    private static bool Exists(string path)
    {
        if (GetFileAttributes(path) != uint.MaxValue) return true;
        int error = Marshal.GetLastWin32Error();
        if (error is 2 or 3) return false;
        throw new Win32Exception(error, "NuGet additional settings cannot be inspected.");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileAttributes(string path);
}
