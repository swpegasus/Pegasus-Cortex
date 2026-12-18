using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Three fixed task profiles share the same capture and recheck mechanics. A
// separate partial contains the scoped one-shot cleanup operation; neither
// part grants package/build authority. Historical terminal evidence is separate.
internal sealed partial class CortexFixedR1RecoveryPlan : IDisposable
{
    private readonly CortexFixedSourceInputs source;
    private readonly CortexFixedMachineToolSeed sdk;
    private readonly CortexFixedFailedRestoreInventory? inventory;
    private readonly RetainedBuildInputs references, files;
    private readonly List<SafeFileHandle> directories;
    private readonly SafeFileHandle buildLock;
    private readonly Dictionary<string, SafeFileHandle> heldDirectories;
    private readonly HashSet<string> expectedDirectories, expectedFiles;
    private readonly string work, lockPath;
    private readonly string[] roots;
    private enum RecoveryProfile { Original, FailedRestore, SuccessfulRestore }
    private readonly RecoveryProfile profile;
    private readonly object gate = new();
    private bool disposed;

    private CortexFixedR1RecoveryPlan(CortexFixedSourceInputs source, CortexFixedMachineToolSeed sdk,
        RetainedBuildInputs references, RetainedBuildInputs files, List<SafeFileHandle> directories, SafeFileHandle buildLock,
        Dictionary<string, SafeFileHandle> heldDirectories, HashSet<string> expectedDirectories, HashSet<string> expectedFiles,
        string work, string lockPath, string[] roots, RecoveryProfile profile, CortexFixedFailedRestoreInventory? inventory)
    { this.source = source; this.sdk = sdk; this.references = references; this.files = files; this.directories = directories; this.buildLock = buildLock;
      this.heldDirectories = heldDirectories; this.expectedDirectories = expectedDirectories; this.expectedFiles = expectedFiles;
      this.work = work; this.lockPath = lockPath; this.roots = roots; this.profile = profile; this.inventory = inventory; }

    internal static CortexFixedR1RecoveryPlan OpenFixed(string sourceRoot) => OpenProfile(sourceRoot, RecoveryProfile.Original);

    internal static CortexFixedR1RecoveryPlan OpenFailedRestore(string sourceRoot) => OpenProfile(sourceRoot, RecoveryProfile.FailedRestore);

    internal static CortexFixedR1RecoveryPlan OpenSuccessfulRestore(string sourceRoot) => OpenProfile(sourceRoot, RecoveryProfile.SuccessfulRestore);

    private static CortexFixedR1RecoveryPlan OpenProfile(string sourceRoot, RecoveryProfile profile)
    {
        bool restoreProfile = profile != RecoveryProfile.Original;
        bool successfulRestore = profile == RecoveryProfile.SuccessfulRestore;
        RequireOriginalProcessAbsent(profile);
        CortexFixedSourceInputs? source = null;
        CortexFixedMachineToolSeed? sdk = null;
        CortexFixedFailedRestoreInventory? inventory = null;
        RetainedBuildInputs? refs = null, files = null;
        SafeFileHandle? buildLock = null;
        var dirs = new List<SafeFileHandle>();
        var heldDirs = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        try {
            source = CortexFixedSourceInputs.OpenFixed(sourceRoot);
            // This profile must never follow a later source-manifest update.
            if (restoreProfile) {
                using var historical = RetainedBuildInputs.Open([Path.Combine(sourceRoot, "tools", "windows-installer", "CortexBuildSourceManifest.json")]);
                historical.Use(rows => {
                    if (rows.Count != 1 || rows[0].Bytes != 15553 || rows[0].Sha256 != "2411605357037d8837731095a9ade392ee245300b10e8d30829b975a4d09f79d")
                        throw new InvalidDataException("The historical restore manifest is unavailable or changed.");
                });
            }
            sdk = CortexFixedMachineToolSeed.OpenFixed();
            refs = CortexNuGetContentHashLoadContext.CaptureFixedCompilationReferences(sdk);
            var referencePaths = new List<string>();
            refs.Use(rows => referencePaths.AddRange(rows.Select(row => row.Path)));
            if (referencePaths.Count is < 1 or > 128 || referencePaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != referencePaths.Count)
                throw new InvalidDataException("The actual compilation reference set is invalid.");
            byte[] refBytes = new UTF8Encoding(false, true).GetBytes(string.Join('\n', referencePaths) + "\n");
            if (refBytes.Length > 65536) throw new InvalidDataException("The actual reference list exceeds its bound.");
            string refHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(refBytes));
            if (restoreProfile && (refBytes.Length != 3557 || refHash != "429f41df51df9ed2d065565dbb4d415198c544b0563696804969a82d164a8e10"))
                throw new InvalidDataException("The recorded restore compilation reference list changed.");

            string local = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), false);
            string work = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(local, "Pegasus", "InstallerBuild", "v1", "work", "cortex-x64"), false);
            if (restoreProfile) inventory = successfulRestore
                ? CortexFixedFailedRestoreInventory.OpenSuccessfulFixed(sourceRoot, work)
                : CortexFixedFailedRestoreInventory.OpenFixed(sourceRoot, work);
            string privateRoot = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(local, "Pegasus", "InstallerBuild", "v1"), false);
            var parents = new Stack<string>();
            for (string? p = work; p is not null; p = Path.GetDirectoryName(p)) parents.Push(p);
            while (parents.TryPop(out string? parent)) {
                var h = RetainedWindowsPath.OpenDirectory(parent);
                try {
                    if (parent.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        CortexPublicationAccessPolicy.RequireHeldObject(h);
                    else {
                        bool volume = string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(parent)!), StringComparison.OrdinalIgnoreCase);
                        CortexPublicationAccessPolicy.RequireHeldAncestor(h, volume);
                    }
                    dirs.Add(h);
                    if (string.Equals(parent, work, StringComparison.OrdinalIgnoreCase)) heldDirs.Add(work, h);
                } catch { h.Dispose(); throw; }
            }
            // A read handle that denies write/delete also blocks the fixed
            // cooperative build lock; it does not create or alter the file.
            string lockPath = Path.Combine(privateRoot, ".build.lock");
            buildLock = RetainedWindowsPath.OpenRetainedEntry(lockPath, 0x80000000);
            RetainedWindowsPath.RequireKind(buildLock, false);
            CortexPublicationAccessPolicy.RequireHeldObject(buildLock);
            using (var freshLock = RetainedWindowsPath.OpenRetainedEntry(lockPath, 0x80000000))
                CortexBuildContextIdentity.RequireSameFile(buildLock, freshLock);

            var expected = new Dictionary<string, (long Bytes, string Sha)>(StringComparer.OrdinalIgnoreCase);
            string projection = Path.Combine(work, "source-projection");
            source.WithHeldFiles((actualRoot, rows, _, _) => {
                int original = 0, selector = 0;
                foreach (var row in rows) {
                    string relative = Path.GetRelativePath(actualRoot, row.Path);
                    if (string.Equals(relative, "global.json", StringComparison.OrdinalIgnoreCase)) { original++; continue; }
                    if (string.Equals(relative, "tools\\windows-installer\\fixed-build-global.json", StringComparison.OrdinalIgnoreCase)) {
                        if (restoreProfile && (row.Bytes != 79 || row.Sha256 != "dda54844ea19b5ec594cb53f6095c76fd876de8386c69c4bd0859c435988d5a2"))
                            throw new InvalidDataException("The historical fixed SDK selector changed.");
                        relative = "global.json"; selector++;
                    }
                    Add(expected, Path.Combine(projection, relative), row.Bytes, row.Sha256);
                }
                if (original != 1 || selector != 1 || expected.Count != 80) throw new InvalidDataException("The R1 source projection plan is incomplete.");
            });
            string inputs = Path.Combine(work, "reader-inputs");
            Add(expected, Path.Combine(inputs, "FixtureGlobalUsings.cs"), 180, "1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398");
            Add(expected, Path.Combine(inputs, "RetainedWindowsPath.cs"), 6383, "20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd");
            if (restoreProfile) {
                Add(expected, Path.Combine(inputs, "ScopedBoundedReadStream.cs"), 4541, "8b2d6a8833a2af2476bbc670042aea8ae3b02c2ca0a8f63e3305dce359cbf016");
                Add(expected, Path.Combine(inputs, "CortexFixedPackageArchiveInputs.cs"), successfulRestore ? 15133 : 12313,
                    successfulRestore ? "24863c6e6ee2f989799e968e9ee08731b7c254489f5935f4fba13c6f743a2ba7" : "ddd9a7ce92d0553d52673a45cfb08aae7a91e536238ec913496d8b728b4decf0");
                Add(expected, Path.Combine(inputs, "Invoke-CortexFixedReaderCompile.ps1"), 5735, "79e7aa62db23fe8772cb11f022e557cd6c06d82de77f973695e6c4573eda5183");
            } else {
                Add(expected, Path.Combine(inputs, "CortexFixedPackageArchiveInputs.cs"), 10038, "86a32dcec72d439d37e05d979715c8d96cb03bd8442a80aac0442665c87c1082");
                Add(expected, Path.Combine(inputs, "Invoke-CortexFixedReaderCompile.ps1"), 5672, "571b411adc3c722b45c87f5bc6fd1d174ebedd1e30211886e4a97290648787e4");
            }
            Add(expected, Path.Combine(inputs, "references-input.txt"), refBytes.Length, refHash);
            Add(expected, Path.Combine(inputs, "references.txt"), refBytes.Length, refHash);
            Add(expected, Path.Combine(work, "reader-production", "CortexNuGetContentHashHelper.dll"),
                successfulRestore ? 29696 : restoreProfile ? 25088 : 19968,
                successfulRestore ? "e4f192bbe7aa5ec5ea0804697ce390da09883450152424398c238cbd170018b2" :
                restoreProfile ? "9187397852f57b8ce718ca4d29fd04a9682bbe520261108f4d63fd96632424c0" : "4258e16b4d08637dcd8bfd42f3c8be1b27a2c4d0808208a1bc0b369d7219cf6d");

            if (successfulRestore) AddSuccessfulRestoreFiles(expected, work);
            else if (restoreProfile) AddFailedRestoreFiles(expected, work);

            var roots = (restoreProfile ? new[] { projection, inputs, Path.Combine(work, "reader-production"), Path.Combine(work, "temp"),
                Path.Combine(work, "offline-feed"), Path.Combine(work, "dotnet-home"), Path.Combine(work, "nuget-packages"),
                Path.Combine(work, "nuget-http-cache"), Path.Combine(work, "nuget-plugins-cache"), Path.Combine(work, "nuget-scratch"), Path.Combine(work, "sdk-artifacts") }
                : new[] { projection, inputs, Path.Combine(work, "reader-production"), Path.Combine(work, "temp") })
                .Select(path => RetainedWindowsPath.RequireCanonicalPath(path, false)).ToArray();
            var expectedDirs = new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
            foreach (string file in expected.Keys) {
                string? parent = Path.GetDirectoryName(file);
                while (parent is not null && !roots.Contains(parent, StringComparer.OrdinalIgnoreCase)) {
                    if (!parent.StartsWith(work + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The fixed plan escaped its workspace.");
                    expectedDirs.Add(parent); parent = Path.GetDirectoryName(parent);
                }
                if (parent is null) throw new InvalidDataException("A fixed plan leaf has no permitted root.");
            }
            if (restoreProfile) {
                if (successfulRestore) {
                    foreach (string child in new[] { "2tubondc.aso", "npdnzntc.alz", "xgrqdyqa.fsg" })
                        expectedDirs.Add(Path.Combine(work, "temp", child));
                } else expectedDirs.Add(Path.Combine(work, "temp", "tko05cnw.znv"));
                expectedDirs.Add(Path.Combine(work, "nuget-scratch", "lock"));
                if (expected.Count != (successfulRestore ? 101 : 97) || expectedDirs.Count != (successfulRestore ? 27 : 25)) throw new InvalidDataException("The recorded restore closed inventory is incomplete.");
                var recorded = inventory ?? throw new InvalidDataException("The fixed diagnostic inventory is unavailable.");
                foreach (var (path, row) in expected)
                    if (!recorded.Files.TryGetValue(path, out var observed) || observed != row)
                        throw new InvalidDataException("A fixed historical row differs from the recorded inventory.");
                if (!expectedDirs.IsSubsetOf(recorded.Directories)) throw new InvalidDataException("A fixed historical directory is absent from the recorded inventory.");
                string packagesPrefix = Path.Combine(work, "nuget-packages") + Path.DirectorySeparatorChar;
                string artifactsPrefix = Path.Combine(work, "sdk-artifacts") + Path.DirectorySeparatorChar;
                bool IsAdditional(string path) => path.StartsWith(packagesPrefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(artifactsPrefix, StringComparison.OrdinalIgnoreCase);
                int additionalPackages = 0, additionalArtifacts = 0;
                foreach (var (path, row) in recorded.Files) if (!expected.ContainsKey(path)) {
                    if (!IsAdditional(path)) throw new InvalidDataException("An extra recorded file lies outside the fixed restore outputs.");
                    if (path.StartsWith(packagesPrefix, StringComparison.OrdinalIgnoreCase)) additionalPackages++;
                    else additionalArtifacts++;
                    expected.Add(path, row);
                }
                foreach (string path in recorded.Directories) if (!expectedDirs.Contains(path)) {
                    if (!IsAdditional(path)) throw new InvalidDataException("An extra recorded directory lies outside the fixed restore outputs.");
                    expectedDirs.Add(path);
                }
                if (expected.Count != (successfulRestore ? 931 : 234) || expectedDirs.Count != (successfulRestore ? 183 : 132) ||
                    successfulRestore && (additionalPackages != 779 || additionalArtifacts != 51))
                    throw new InvalidDataException("The recorded restore output plan is incomplete.");
            }
            var observedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var observedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(roots); int count = 0;
            while (pending.TryPop(out string? path)) {
                if (++count > 256 || !observedDirs.Add(path)) throw new InvalidDataException("The fixed plan contains duplicate or excessive directories.");
                var h = RetainedWindowsPath.OpenDirectory(path);
                try {
                    CortexPublicationAccessPolicy.RequireHeldObject(h);
                    using var fresh = RetainedWindowsPath.OpenDirectory(path);
                    CortexBuildContextIdentity.RequireSameFile(h, fresh);
                    heldDirs.Add(path, h); dirs.Add(h);
                } catch { h.Dispose(); throw; }
                foreach (string child in Directory.EnumerateFileSystemEntries(path)) {
                    string canonical = RetainedWindowsPath.RequireCanonicalPath(child, false);
                    var attributes = File.GetAttributes(canonical);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("An R1 plan entry is redirected.");
                    if ((attributes & FileAttributes.Directory) != 0) {
                        if (!expectedDirs.Contains(canonical)) throw new InvalidDataException("The fixed plan contains an unexpected directory.");
                        pending.Push(canonical);
                    }
                    else if (!observedFiles.Add(canonical) || observedFiles.Count > expected.Count) throw new InvalidDataException("The fixed plan contains duplicate or excessive files.");
                }
            }
            if (!expectedDirs.SetEquals(observedDirs) || !expected.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(observedFiles))
                throw new InvalidDataException("The current R1 leaves differ from the closed plan.");
            files = RetainedBuildInputs.Open(expected.Keys);
            files.RequireHeldFilesUnder(work, CortexPublicationAccessPolicy.RequireHeldObject);
            files.Use(rows => {
                foreach (var row in rows) if (!expected.TryGetValue(row.Path, out var required) || row.Bytes != required.Bytes || row.Sha256 != required.Sha)
                    throw new InvalidDataException("An R1 retained file differs from its exact expected bytes.");
            });
            files.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; i++) {
                    using var fresh = RetainedWindowsPath.OpenRetainedEntry(rows[i].Path, 0x80000000);
                    RetainedWindowsPath.RequireKind(fresh, false);
                    CortexBuildContextIdentity.RequireSameFile(handles[i], fresh);
                }
            });
            RequireOriginalProcessAbsent(profile);
            var result = new CortexFixedR1RecoveryPlan(source, sdk, refs, files, dirs, buildLock, heldDirs,
                expectedDirs, expected.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), work, lockPath, roots, profile, inventory);
            source = null; sdk = null; refs = null; files = null; dirs = []; buildLock = null; inventory = null;
            return result;
        } catch (Exception original) {
            var errors = new List<Exception> { original };
            try { files?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { buildLock?.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = dirs.Count - 1; i >= 0; --i) try { dirs[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            try { refs?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { inventory?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { sdk?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { source?.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("R1 plan capture and cleanup failed.", errors);
            throw;
        }
    }

    private static void Add(Dictionary<string, (long Bytes, string Sha)> expected, string path, long bytes, string sha)
    {
        path = RetainedWindowsPath.RequireCanonicalPath(path, false);
        if (!expected.TryAdd(path, (bytes, sha))) throw new InvalidDataException("The fixed R1 plan contains a path collision.");
    }

    private static void RequireOriginalProcessAbsent(RecoveryProfile profile)
    {
        var originalOwner = profile switch {
            RecoveryProfile.Original => (Pid: 45380, Start: "2026-11-29T18:09:52.4140107Z"),
            RecoveryProfile.FailedRestore => (Pid: 22492, Start: "2026-11-29T21:20:03.5741146Z"),
            RecoveryProfile.SuccessfulRestore => (Pid: 17936, Start: "2026-11-30T04:17:39.2457534Z"),
            _ => throw new InvalidOperationException("The fixed recovery profile is invalid.")
        };
        Process process;
        try { process = Process.GetProcessById(originalOwner.Pid); }
        catch (ArgumentException) { return; }
        using (process) {
            DateTime original = DateTime.ParseExact(originalOwner.Start, "O", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            if (process.StartTime.ToUniversalTime() == original)
                throw new InvalidOperationException("The original R1 host is still present.");
        }
    }

    // Point-in-time recheck only; trusted writers may later add names. This
    // does not authorize deletion or any other change to the retained files.
    internal void Recheck()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cleanupAttempted) throw new InvalidOperationException("The one-shot R1 cleanup was already attempted.");
            RequireOriginalProcessAbsent(profile);
            using (var freshWork = RetainedWindowsPath.OpenDirectory(work))
                CortexBuildContextIdentity.RequireSameFile(heldDirectories[work], freshWork);
            using (var freshLock = RetainedWindowsPath.OpenRetainedEntry(lockPath, 0x80000000))
                CortexBuildContextIdentity.RequireSameFile(buildLock, freshLock);
            var observedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var observedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(roots); int count = 0;
            while (pending.TryPop(out string? path)) {
                if (++count > 256 || !observedDirs.Add(path) || !heldDirectories.TryGetValue(path, out var held))
                    throw new InvalidDataException("The R1 directory plan changed.");
                using (var fresh = RetainedWindowsPath.OpenDirectory(path)) {
                    CortexPublicationAccessPolicy.RequireHeldObject(fresh);
                    CortexBuildContextIdentity.RequireSameFile(held, fresh);
                }
                foreach (string child in Directory.EnumerateFileSystemEntries(path)) {
                    string canonical = RetainedWindowsPath.RequireCanonicalPath(child, false);
                    var attributes = File.GetAttributes(canonical);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("An R1 plan entry is redirected.");
                    if ((attributes & FileAttributes.Directory) != 0) {
                        if (!expectedDirectories.Contains(canonical)) throw new InvalidDataException("The fixed plan contains an unexpected directory.");
                        pending.Push(canonical);
                    }
                    else if (!observedFiles.Add(canonical) || observedFiles.Count > expectedFiles.Count) throw new InvalidDataException("The fixed file plan changed.");
                }
            }
            if (!expectedDirectories.SetEquals(observedDirs) || !expectedFiles.SetEquals(observedFiles))
                throw new InvalidDataException("The current R1 leaves differ from the retained plan.");
            files.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; i++) {
                    using var fresh = RetainedWindowsPath.OpenRetainedEntry(rows[i].Path, 0x80000000);
                    RetainedWindowsPath.RequireKind(fresh, false);
                    CortexPublicationAccessPolicy.RequireHeldObject(fresh);
                    CortexBuildContextIdentity.RequireSameFile(handles[i], fresh);
                }
            });
        }
    }

    public void Dispose()
    {
        lock (gate) {
        if (disposed) return; disposed = true;
        if (cleanupAttempted && !cleanupCompleted) { disposed = false; throw new InvalidOperationException("An uncertain R1 cleanup retains its actual objects until host exit."); }
        var errors = new List<Exception>();
        try { files.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { buildLock.Dispose(); } catch (Exception error) { errors.Add(error); }
        for (int i = directories.Count - 1; i >= 0; --i) try { directories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
        try { references.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { inventory?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { sdk.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { source.Dispose(); } catch (Exception error) { errors.Add(error); }
        if (errors.Count != 0) throw new AggregateException("R1 plan custody release failed.", errors);
        }
    }
}
