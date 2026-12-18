using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// A private feed derived only from the actual admitted reader. The reader and
// the returned feed both remain owned by the fixed build session through the
// restore and every uncertain child lifetime.
internal sealed class CortexFixedPackageFeed : IDisposable
{
    private static readonly (string Id, string Version)[] Packages = [
        ("microsoft.data.sqlite", "10.0.10"), ("microsoft.data.sqlite.core", "10.0.10"),
        ("sqlitepclraw.bundle_e_sqlite3", "2.1.11"), ("sqlitepclraw.core", "2.1.11"),
        ("sqlitepclraw.provider.e_sqlite3", "2.1.11"), ("sqlitepclraw.lib.e_sqlite3", "2.1.12"),
        ("microsoft.net.illink.tasks", "10.0.15"),
        ("microsoft.netcore.app.runtime.win-x64", "10.0.15"), ("microsoft.windowsdesktop.app.runtime.win-x64", "10.0.15"),
        ("microsoft.aspnetcore.app.runtime.win-x64", "10.0.15")
    ];
    private readonly object gate = new();
    private readonly SafeFileHandle directory;
    private readonly RetainedBuildInputs files;
    private readonly CortexBuildContextIdentity identity;
    private bool disposed, borrowing;
    private CortexFixedPackageFeed(SafeFileHandle directory, RetainedBuildInputs files, CortexBuildContextIdentity identity)
    { this.directory = directory; this.files = files; this.identity = identity; }

    internal static CortexFixedPackageFeed Create(CortexNuGetContentHashLoadContext reader, PrivateBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(context);
        reader.RequireOwnedContext(context);
        CortexFixedPackageFeed? result = null;
        context.WithIdentityHandles((rootHandle, workHandle) => reader.WithHeldArchives((streams, rows) => {
            SafeFileHandle? directory = null;
            RetainedBuildInputs? retained = null;
            CortexBuildContextIdentity? identity = null;
            var pins = new List<FileStream>();
            Exception? failure = null;
            try {
                if (streams.Count != Packages.Length || rows.Count != Packages.Length)
                    throw new InvalidDataException("The admitted package set differs from the fixed feed contract.");
                string root = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "offline-feed"), false);
                if (!CreateDirectory(root, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error(), "The private feed exists or could not be created.");
                directory = RetainedWindowsPath.OpenDirectory(root);
                CortexPublicationAccessPolicy.RequireHeldObject(directory);
                var destinations = new List<string>();
                for (int i = 0; i < Packages.Length; i++) {
                    string[] parts = rows[i].Split('|');
                    if (parts.Length != 4 || !string.Equals(parts[0], Packages[i].Id, StringComparison.Ordinal) ||
                        !string.Equals(parts[1], Packages[i].Version, StringComparison.Ordinal) ||
                        !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) ||
                        bytes is < 1 or > 128 * 1024 * 1024 || parts[3].Length != 64 ||
                        parts[3].Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) ||
                        streams[i] is not FileStream input || input.SafeFileHandle.IsClosed || input.SafeFileHandle.IsInvalid || input.Length != bytes)
                        throw new InvalidDataException("An admitted package coordinate or held object is inconsistent.");
                    string target = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, Packages[i].Id + "." + Packages[i].Version + ".nupkg"), false);
                    pins.Add(CortexPinnedBuildCopy.Create(target, input.SafeFileHandle, bytes, parts[3]));
                    destinations.Add(target);
                }
                retained = RetainedBuildInputs.Open(destinations);
                retained.RequireHeldFilesUnder(root, CortexPublicationAccessPolicy.RequireHeldObject);
                retained.WithBorrowedObjects((copied, _, handles) => {
                    if (copied.Count != Packages.Length) throw new InvalidDataException("The private package set is incomplete.");
                    for (int i = 0; i < copied.Count; i++) {
                        string[] parts = rows[i].Split('|');
                        if (copied[i].Bytes.ToString(CultureInfo.InvariantCulture) != parts[2] || copied[i].Sha256 != parts[3])
                            throw new InvalidDataException("A retained private package differs from the admitted archive.");
                        CortexBuildContextIdentity.RequireSameFile(pins[i].SafeFileHandle, handles[i]);
                    }
                });
                identity = CortexBuildContextIdentity.CaptureBorrowed(rootHandle, workHandle);
                result = new(directory, retained, identity);
                directory = null; retained = null; identity = null;
            } catch (Exception error) { failure = error; }
            finally {
                var errors = new List<Exception>();
                foreach (var pin in pins) try { pin.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { identity?.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { retained?.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { directory?.Dispose(); } catch (Exception error) { errors.Add(error); }
                if (failure is not null || errors.Count != 0) {
                    if (failure is not null) errors.Insert(0, failure);
                    try { result?.Dispose(); } catch (Exception error) { errors.Add(error); }
                    result = null;
                    throw new AggregateException("Private feed capture or cleanup failed.", errors);
                }
            }
        }));
        return result ?? throw new InvalidOperationException("The private package feed was not captured.");
    }

    internal void WithBorrowedHandles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<System.Runtime.InteropServices.SafeHandle>> action)
        => WithBorrowedObjects((rows, handles, _) => action(rows, handles));

    internal void WithBorrowedObjects(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<System.Runtime.InteropServices.SafeHandle>, IReadOnlyList<SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Package feed borrows cannot be nested.");
            borrowing = true;
            try { files.WithBorrowedObjects((rows, handles, fileHandles) => action(rows, Array.AsReadOnly(handles.Append(directory).ToArray()), fileHandles)); }
            finally { borrowing = false; }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Package feed custody cannot be released inside its callback.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            try { files.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { identity.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { directory.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Package feed custody release failed.", errors);
        }
    }

    [DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
}
