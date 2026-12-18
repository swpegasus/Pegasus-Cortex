using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

internal sealed partial class CortexFixedRestoreGeneration
{
    private RestoredPackageCohort? restoredPackages;
    private bool packageCaptureAttempted;

    // No arbitrary callback or success claim: only this exact process owner's
    // successful terminal state can start package capture and comparison.
    internal void CaptureRestoredPackages()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing || owner is null || packageCaptureAttempted)
                throw new InvalidOperationException("The fixed restore cannot capture packages.");
            packageCaptureAttempted = true;
            owner.WithSuccessfulTerminal(this, () => {
                if (directories.Count < 2) throw new IOException("The actual package root is unavailable.");
                reader.RequireOwnedContext(context);
                restoredPackages = RestoredPackageCohort.Capture(context, directories[1], source, reader);
            });
        }
    }

    // This owner never grants Build authority by itself. Restore-generated
    // assets/imports and the runtime profile require independent admission.
    private sealed class RestoredPackageCohort : IDisposable
    {
        private static readonly (string Id, string Version)[] Packages = [
            ("microsoft.data.sqlite", "10.0.10"), ("microsoft.data.sqlite.core", "10.0.10"),
            ("sqlitepclraw.bundle_e_sqlite3", "2.1.11"), ("sqlitepclraw.core", "2.1.11"),
            ("sqlitepclraw.provider.e_sqlite3", "2.1.11"), ("sqlitepclraw.lib.e_sqlite3", "2.1.12"),
            ("microsoft.net.illink.tasks", "10.0.15"),
            ("microsoft.netcore.app.runtime.win-x64", "10.0.15"), ("microsoft.windowsdesktop.app.runtime.win-x64", "10.0.15"),
            ("microsoft.aspnetcore.app.runtime.win-x64", "10.0.15")
        ];
        private const int LockedPackageCount = 7;
        private readonly List<SafeFileHandle> directories;
        private readonly RetainedBuildInputs files;
        private readonly CortexBuildContextIdentity identity;
        private bool disposed;
        private RestoredPackageCohort(List<SafeFileHandle> directories, RetainedBuildInputs files, CortexBuildContextIdentity identity)
        { this.directories = directories; this.files = files; this.identity = identity; }

        internal void WithHeldFiles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<SafeFileHandle>> action)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            files.WithBorrowedObjects((rows, _, handles) => action(rows, handles));
        }

        internal static RestoredPackageCohort Capture(PrivateBuildContext context, SafeFileHandle actualRoot,
            CortexFixedSourceProjection source, CortexNuGetContentHashLoadContext reader)
        {
            string root = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "nuget-packages"), false);
            var lockedHashes = ReadLockedHashes(context, source);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            reader.WithHeldNormalizedHashes(rows => {
                if (rows.Count != Packages.Length) throw new InvalidDataException("Actual normalized archive hashes are incomplete.");
                for (int i = 0; i < rows.Count; i++) {
                    string[] row = rows[i].Split('|');
                    if (row.Length != 3 || row[0] != Packages[i].Id || row[1] != Packages[i].Version)
                        throw new InvalidDataException("Actual normalized archive coordinates differ from the fixed package set.");
                    byte[] decoded = Convert.FromBase64String(row[2]);
                    if (decoded.Length != 64 || Convert.ToBase64String(decoded) != row[2] ||
                        i < LockedPackageCount && (!lockedHashes.TryGetValue(row[0], out var expected) || expected != row[2]) ||
                        !hashes.TryAdd(row[0], row[2]))
                        throw new InvalidDataException("An actual normalized archive hash is invalid or differs from its lock.");
                }
            });
            var dirs = new List<SafeFileHandle>();
            RetainedBuildInputs? files = null;
            CortexBuildContextIdentity? identity = null;
            try {
                var dirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fileNames = new List<string>();
                var pending = new Stack<string>(); pending.Push(root); names.Add(root);
                int count = 1;
                while (pending.TryPop(out string? current)) {
                    string path = RetainedWindowsPath.RequireCanonicalPath(current, false);
                    var handle = RetainedWindowsPath.OpenDirectory(path);
                    try {
                        CortexPublicationAccessPolicy.RequireHeldObject(handle);
                        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
                            CortexBuildContextIdentity.RequireSameFile(actualRoot, handle);
                        dirs.Add(handle); dirNames.Add(path);
                    } catch { handle.Dispose(); throw; }
                    foreach (string child in Directory.EnumerateFileSystemEntries(path)) {
                        string canonical = RetainedWindowsPath.RequireCanonicalPath(child, false);
                        if (!names.Add(canonical) || ++count > 20000) throw new InvalidDataException("Restored package inventory is duplicated or too large.");
                        var attrs = File.GetAttributes(canonical);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Restored packages contain a reparse point.");
                        if ((attrs & FileAttributes.Directory) != 0) pending.Push(canonical); else fileNames.Add(canonical);
                    }
                }
                files = RetainedBuildInputs.Open(fileNames);
                files.RequireHeldFilesUnder(root, CortexPublicationAccessPolicy.RequireHeldObject);
                files.WithBorrowedObjects((rows, _, handles) => {
                    var actual = new Dictionary<string, (RetainedBuildInput Row, SafeFileHandle Handle)>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < rows.Count; i++) if (!actual.TryAdd(rows[i].Path, (rows[i], handles[i])))
                        throw new InvalidDataException("Restored package file names collide.");
                    var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var nuspecs = new HashSet<string>(StringComparer.Ordinal);
                    reader.VisitHeldEntries((id, version, name, nuspec, stream) => {
                        string directory = FixedPackageDirectory(root, id, version);
                        string? target = CortexNuGetGlobalCacheLayout.MapEntry(directory, id, version, name, nuspec);
                        if (target is null) return;
                        if (!expected.Add(target) || !actual.TryGetValue(target, out var output))
                            throw new InvalidDataException("A restored archive target is missing or collides.");
                        if (string.Equals(name, nuspec, StringComparison.Ordinal) && !nuspecs.Add(id))
                            throw new InvalidDataException("A restored package has a duplicate nuspec.");
                        Compare(output.Row, output.Handle, stream, null);
                    });
                    if (nuspecs.Count != Packages.Length) throw new InvalidDataException("Restored package nuspecs are incomplete.");

                    reader.WithHeldArchives((archives, archiveRows) => {
                        if (archives.Count != Packages.Length || archiveRows.Count != Packages.Length)
                            throw new InvalidDataException("Actual archive custody is incomplete.");
                        for (int i = 0; i < Packages.Length; i++) {
                            string[] row = archiveRows[i].Split('|');
                            if (row.Length != 4 || row[0] != Packages[i].Id || row[1] != Packages[i].Version)
                                throw new InvalidDataException("Actual archive coordinates differ from the fixed package set.");
                            string directory = FixedPackageDirectory(root, row[0], row[1]);
                            string nupkg = Path.Combine(directory, row[0] + "." + row[1] + ".nupkg");
                            if (!expected.Add(nupkg) || !actual.TryGetValue(nupkg, out var package))
                                throw new InvalidDataException("A restored package archive is missing or collides.");
                            if (!archives[i].CanRead || !archives[i].CanSeek)
                                throw new IOException("The actual held archive cannot be read from its beginning.");
                            archives[i].Position = 0;
                            using var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                            Compare(package.Row, package.Handle, archives[i], rawHash);
                            string shaFile = nupkg + ".sha512";
                            if (!expected.Add(shaFile) || !actual.TryGetValue(shaFile, out var sha) ||
                                Encoding.UTF8.GetString(ReadSmall(sha.Row, sha.Handle, 128)) != Convert.ToBase64String(rawHash.GetHashAndReset()))
                                throw new InvalidDataException("A restored raw package checksum is invalid.");
                            string metadataPath = Path.Combine(directory, ".nupkg.metadata");
                            if (!expected.Add(metadataPath) || !actual.TryGetValue(metadataPath, out var metadata))
                                throw new InvalidDataException("Restored package metadata is missing or collides.");
                            RequireMetadata(ReadSmall(metadata.Row, metadata.Handle, 65536), hashes[row[0]]);
                        }
                    });
                    if (!expected.SetEquals(actual.Keys)) throw new InvalidDataException("Restored packages contain unexpected or missing files.");
                    var expectedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
                    foreach (string path in expected) {
                        for (string? parent = Path.GetDirectoryName(path); parent is not null &&
                            !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
                            expectedDirs.Add(parent);
                    }
                    if (!expectedDirs.SetEquals(dirNames)) throw new InvalidDataException("Restored package directories differ from the expected file tree.");
                });
                identity = CortexBuildContextIdentity.Capture(context);
                var result = new RestoredPackageCohort(dirs, files, identity);
                dirs = []; files = null; identity = null;
                return result;
            } catch (Exception original) {
                var errors = new List<Exception> { original };
                try { identity?.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { files?.Dispose(); } catch (Exception error) { errors.Add(error); }
                for (int i = dirs.Count - 1; i >= 0; --i) try { dirs[i].Dispose(); } catch (Exception error) { errors.Add(error); }
                if (errors.Count > 1) throw new AggregateException("Restored package capture and cleanup failed.", errors);
                throw;
            }
        }

        private static string FixedPackageDirectory(string root, string id, string version)
        {
            if (!Packages.Any(item => item.Id == id && item.Version == version))
                throw new InvalidDataException("An SDK archive is outside the fixed package set.");
            return RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, id, version), false);
        }

        private static void Compare(RetainedBuildInput target, SafeFileHandle handle, Stream actual, IncrementalHash? hash)
        {
            byte[] source = new byte[65536], destination = new byte[65536]; long offset = 0;
            int count;
            while ((count = actual.Read(source, 0, source.Length)) != 0) {
                if (count > target.Bytes - offset) throw new InvalidDataException("A restored file is shorter than its actual archive entry.");
                int filled = 0;
                while (filled < count) {
                    int read = RandomAccess.Read(handle, destination.AsSpan(filled, count - filled), offset + filled);
                    if (read <= 0) throw new EndOfStreamException("A restored file ended during comparison.");
                    filled += read;
                }
                if (!source.AsSpan(0, count).SequenceEqual(destination.AsSpan(0, count)))
                    throw new InvalidDataException("A restored file differs from its actual archive entry.");
                hash?.AppendData(source, 0, count);
                offset = checked(offset + count);
            }
            if (offset != target.Bytes) throw new InvalidDataException("A restored file is longer than its actual archive entry.");
        }

        private static byte[] ReadSmall(RetainedBuildInput row, SafeFileHandle file, int maximum)
        {
            if (row.Bytes < 0 || row.Bytes > maximum) throw new InvalidDataException("A generated metadata file is outside its bound.");
            byte[] result = new byte[checked((int)row.Bytes)]; int offset = 0;
            while (offset < result.Length) {
                int read = RandomAccess.Read(file, result.AsSpan(offset), offset);
                if (read <= 0) throw new EndOfStreamException("A generated metadata file ended early.");
                offset += read;
            }
            return result;
        }

        internal static Dictionary<string, string> ReadLockedHashes(PrivateBuildContext context, CortexFixedSourceProjection source)
        {
            string path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "source-projection", "src", "PegasusCortex.Setup", "packages.lock.json"), false);
            byte[]? bytes = null;
            source.WithHeldFiles((rows, _, handles) => {
                int index = FindUnique(rows, path);
                bytes = ReadSmall(rows[index], handles[index], 256 * 1024);
            });
            using var doc = JsonDocument.Parse(bytes ?? throw new IOException("The held package lock is unavailable."), new JsonDocumentOptions { MaxDepth = 16 });
            var dependencies = RequireProperty(RequireProperty(doc.RootElement, "dependencies"), "net10.0-windows7.0");
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in Packages.Take(LockedPackageCount)) {
                JsonElement match = default; int count = 0;
                foreach (var property in dependencies.EnumerateObject()) if (string.Equals(property.Name, item.Id, StringComparison.OrdinalIgnoreCase)) { match = property.Value; count++; }
                if (count != 1 || RequireProperty(match, "resolved").GetString() != item.Version)
                    throw new InvalidDataException("The fixed package lock does not match the admitted package set.");
                string hash = RequireProperty(match, "contentHash").GetString() ?? "";
                byte[] decoded = Convert.FromBase64String(hash);
                if (decoded.Length != 64 || Convert.ToBase64String(decoded) != hash || !result.TryAdd(item.Id, hash))
                    throw new InvalidDataException("A fixed normalized package hash is invalid.");
            }
            return result;
        }

        private static void RequireMetadata(byte[] bytes, string contentHash)
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in doc.RootElement.EnumerateObject()) {
                if (!seen.Add(item.Name) || item.Name is not ("version" or "contentHash" or "source"))
                    throw new InvalidDataException("Restored package metadata has unknown or duplicate fields.");
                if (item.Name == "source" && item.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw new InvalidDataException("Restored package metadata source is invalid.");
                if (item.Name == "source" && item.Value.ValueKind == JsonValueKind.String && item.Value.GetString()!.Length > 4096)
                    throw new InvalidDataException("Restored package metadata source is too long.");
            }
            if (RequireProperty(doc.RootElement, "version").GetInt32() != 2 ||
                RequireProperty(doc.RootElement, "contentHash").GetString() != contentHash)
                throw new InvalidDataException("Restored package metadata does not match the held lock.");
        }

        private static JsonElement RequireProperty(JsonElement value, string name)
        {
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A JSON object was required.");
            JsonElement found = default; int count = 0;
            foreach (var item in value.EnumerateObject()) if (item.Name == name) { found = item.Value; count++; }
            return count == 1 ? found : throw new InvalidDataException("A required JSON property is missing or duplicated.");
        }

        public void Dispose()
        {
            if (disposed) return; disposed = true;
            var errors = new List<Exception>();
            try { files.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { identity.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; --i) try { directories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Restored package custody release failed.", errors);
        }
    }
}
