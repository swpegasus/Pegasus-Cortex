using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// One create-only, mechanically pinned projection of the fixed source lease.
// This is not compiler, SDK, product or release authority. The fixed build
// owner must also keep the actual context/lock and all other input leases live.
internal sealed class CortexFixedSourceProjection : IDisposable
{
    private readonly object gate = new();
    private readonly List<SafeFileHandle> directories;
    private readonly RetainedBuildInputs files;
    private readonly CortexBuildContextIdentity identity;
    private bool disposed, borrowing;
    private CortexFixedSourceProjection(List<SafeFileHandle> directories, RetainedBuildInputs files, CortexBuildContextIdentity identity)
    { this.directories = directories; this.files = files; this.identity = identity; }

    internal static CortexFixedSourceProjection Create(CortexFixedSourceInputs source, PrivateBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(context);
        CortexFixedSourceProjection? result = null;
        context.WithIdentityHandles((rootHandle, workHandle) => source.WithHeldFiles((sourceRoot, rows, _, heldFiles) => {
            var dirs = new List<SafeFileHandle>();
            var temporary = new List<FileStream>();
            RetainedBuildInputs? projected = null;
            CortexBuildContextIdentity? identity = null;
            Exception? captureFailure = null;
            try {
                // The original repository selector stays admitted, but this
                // private build substitutes one fixed, independently pinned
                // template so both SDK resolvers select the exact SDK version.
                const string selectorTemplate = "tools\\windows-installer\\fixed-build-global.json";
                const string selectorText = "{\"sdk\":{\"version\":\"10.0.404\",\"rollForward\":\"disable\",\"allowPrerelease\":false}}\n";
                const string selectorSha256 = "dda54844ea19b5ec594cb53f6095c76fd876de8386c69c4bd0859c435988d5a2";
                byte[] selectorBytes = Encoding.UTF8.GetBytes(selectorText);
                if (selectorBytes.Length != 79 || Convert.ToHexStringLower(SHA256.HashData(selectorBytes)) != selectorSha256)
                    throw new InvalidOperationException("The compiled fixed SDK selector contract is inconsistent.");
                int originalIndex = -1, templateIndex = -1;
                for (int i = 0; i < rows.Count; i++) {
                    string name = Path.GetRelativePath(sourceRoot, rows[i].Path);
                    if (string.Equals(name, "global.json", StringComparison.OrdinalIgnoreCase)) {
                        if (originalIndex >= 0) throw new InvalidDataException("Duplicate original SDK selectors are not allowed.");
                        originalIndex = i;
                    }
                    if (string.Equals(name, selectorTemplate, StringComparison.OrdinalIgnoreCase)) {
                        if (templateIndex >= 0) throw new InvalidDataException("Duplicate fixed SDK selectors are not allowed.");
                        templateIndex = i;
                    }
                }
                if (originalIndex < 0 || templateIndex < 0 || rows[templateIndex].Bytes != 79 || rows[templateIndex].Sha256 != selectorSha256)
                    throw new InvalidDataException("The original or fixed SDK selector is missing or differs from its fixed contract.");
                string projection = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "source-projection"), false);
                CreateNewDirectory(projection);
                var baseDir = RetainedWindowsPath.OpenDirectory(projection);
                try { CortexPublicationAccessPolicy.RequireHeldObject(baseDir); dirs.Add(baseDir); }
                catch { baseDir.Dispose(); throw; }
                var knownDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { projection };
                var destinations = new List<string>();
                var expectedIndices = new List<int>();
                for (int i = 0; i < rows.Count; i++) {
                    if (i == originalIndex) continue;
                    string relative = Path.GetRelativePath(sourceRoot, rows[i].Path);
                    if (Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative == "..")
                        throw new InvalidDataException("A retained source escaped its fixed root.");
                    if (i == templateIndex) relative = "global.json";
                    string target = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(projection, relative), false);
                    var parents = new Stack<string>();
                    for (string? p = Path.GetDirectoryName(target); p is not null && !string.Equals(p, projection, StringComparison.OrdinalIgnoreCase); p = Path.GetDirectoryName(p)) parents.Push(p);
                    while (parents.TryPop(out var parent)) {
                        if (!knownDirs.Add(parent)) continue;
                        CreateNewDirectory(parent);
                        var h = RetainedWindowsPath.OpenDirectory(parent);
                        try { CortexPublicationAccessPolicy.RequireHeldObject(h); dirs.Add(h); } catch { h.Dispose(); throw; }
                    }
                    temporary.Add(CortexPinnedBuildCopy.Create(target, heldFiles[i], rows[i].Bytes, rows[i].Sha256));
                    destinations.Add(target);
                    expectedIndices.Add(i);
                }
                projected = RetainedBuildInputs.Open(destinations);
                projected.RequireHeldFilesUnder(projection, CortexPublicationAccessPolicy.RequireHeldObject);
                projected.WithBorrowedObjects((projectedRows, _, projectedFiles) => {
                    if (projectedRows.Count != expectedIndices.Count || expectedIndices.Count != rows.Count - 1)
                        throw new InvalidDataException("Projected source count differs from the fixed lease.");
                    for (int i = 0; i < expectedIndices.Count; i++) {
                        int expected = expectedIndices[i];
                        if (projectedRows[i].Bytes != rows[expected].Bytes || projectedRows[i].Sha256 != rows[expected].Sha256)
                            throw new InvalidDataException("Projected source bytes differ from the fixed lease.");
                        CortexBuildContextIdentity.RequireSameFile(temporary[i].SafeFileHandle, projectedFiles[i]);
                    }
                });
                identity = CortexBuildContextIdentity.CaptureBorrowed(rootHandle, workHandle);
                result = new CortexFixedSourceProjection(dirs, projected, identity);
                dirs = []; projected = null; identity = null;
            } catch (Exception error) { captureFailure = error; }
            finally {
                var errors = new List<Exception>();
                foreach (var item in temporary) try { item.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { identity?.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { projected?.Dispose(); } catch (Exception error) { errors.Add(error); }
                foreach (var h in dirs) try { h.Dispose(); } catch (Exception error) { errors.Add(error); }
                if (captureFailure is not null || errors.Count != 0) {
                    if (captureFailure is not null) errors.Insert(0, captureFailure);
                    try { result?.Dispose(); } catch (Exception error) { errors.Add(error); }
                    result = null;
                    throw new AggregateException("Source projection or cleanup failed.", errors);
                }
            }
        }));
        return result ?? throw new InvalidOperationException("The fixed source projection was not captured.");
    }

    internal void WithHeldFiles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<System.Runtime.InteropServices.SafeHandle>, IReadOnlyList<SafeFileHandle>> action)
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Projection callbacks cannot be nested.");
            borrowing = true;
            try { files.WithBorrowedObjects(action); } finally { borrowing = false; }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Projection cannot be released inside its callback.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            try { files.Dispose(); } catch (Exception e) { errors.Add(e); }
            try { identity.Dispose(); } catch (Exception e) { errors.Add(e); }
            for (int i = directories.Count - 1; i >= 0; --i) try { directories[i].Dispose(); } catch (Exception e) { errors.Add(e); }
            if (errors.Count != 0) throw new AggregateException("Projection custody release failed.", errors);
        }
    }

    private static void CreateNewDirectory(string path)
    {
        if (!CreateDirectory(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Projection directory already exists or could not be created.");
    }
    [DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
}
