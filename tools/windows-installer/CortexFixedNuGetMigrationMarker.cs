using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// NuGet's migration runner accepts an existing marker. This owner only holds
// that actual file and its protected namespace; it never creates a marker or
// runs migration. Same-user and administrator peers remain trusted.
internal sealed class CortexFixedNuGetMigrationMarker : IDisposable
{
    private readonly object gate = new();
    private readonly List<(string Path, SafeFileHandle Handle)> directories;
    private readonly string markerPath;
    private readonly SafeFileHandle marker;
    private bool disposed;

    private CortexFixedNuGetMigrationMarker(List<(string, SafeFileHandle)> directories, string markerPath, SafeFileHandle marker)
    { this.directories = directories; this.markerPath = markerPath; this.marker = marker; }

    internal static CortexFixedNuGetMigrationMarker OpenFixed()
    {
        string local = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), false);
        string parent = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(local, "NuGet", "Migrations"), false);
        string markerPath = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(parent, "1"), false);
        var directories = new List<(string Path, SafeFileHandle Handle)>();
        SafeFileHandle? marker = null;
        try {
            var chain = new Stack<string>();
            for (string? p = parent; p is not null; p = Path.GetDirectoryName(p)) chain.Push(p);
            while (chain.TryPop(out string? p)) {
                var handle = RetainedWindowsPath.OpenDirectory(p);
                try {
                    if (p.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        CortexPublicationAccessPolicy.RequireHeldObject(handle);
                    else {
                        bool volume = string.Equals(Path.TrimEndingDirectorySeparator(p), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(p)!), StringComparison.OrdinalIgnoreCase);
                        CortexPublicationAccessPolicy.RequireHeldAncestor(handle, volume);
                    }
                    directories.Add((p, handle));
                } catch { handle.Dispose(); throw; }
            }
            marker = RetainedWindowsPath.OpenRetainedEntry(markerPath, 0x80000000);
            RetainedWindowsPath.RequireKind(marker, false);
            CortexPublicationAccessPolicy.RequireHeldObject(marker);
            var result = new CortexFixedNuGetMigrationMarker(directories, markerPath, marker);
            result.RequireCurrent();
            marker = null;
            return result;
        } catch (Exception original) {
            var errors = new List<Exception> { original };
            try { marker?.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; i--) try { directories[i].Handle.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("NuGet migration marker admission and cleanup failed.", errors);
            throw;
        }
    }

    internal void RequireCurrent()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach (var (path, held) in directories) {
                using var fresh = RetainedWindowsPath.OpenDirectory(path);
                CortexBuildContextIdentity.RequireSameFile(held, fresh);
            }
            using var current = RetainedWindowsPath.OpenRetainedEntry(markerPath, 0x80000000);
            RetainedWindowsPath.RequireKind(current, false);
            CortexPublicationAccessPolicy.RequireHeldObject(current);
            CortexBuildContextIdentity.RequireSameFile(marker, current);
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            try { marker.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; i--) try { directories[i].Handle.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("NuGet migration marker custody release failed.", errors);
        }
    }
}
