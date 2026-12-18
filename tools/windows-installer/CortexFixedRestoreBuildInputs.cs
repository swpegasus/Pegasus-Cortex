using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Build-only generated-input admission is owned by the actual restore. This
// partial does not authorize a build or an independent capture.
internal sealed partial class CortexFixedRestoreGeneration
{
    private FixedGeneratedBuildInputs? fixedBuildInputs;
    private CortexBootstrapGeneration? boundBuild;
    private bool fixedBuildInputAttempted;

    // The one actual successful restore owner and its actual admitted package
    // cohort are required. This capture grants no Build dispatch authority.
    internal void CaptureFixedBuildInputs()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing || owner is null || restoredPackages is null || fixedBuildInputAttempted)
                throw new InvalidOperationException("The fixed restore cannot capture generated build inputs.");
            fixedBuildInputAttempted = true;
            owner.WithSuccessfulTerminal(this, () => {
                if (directories.Count < 6) throw new IOException("The actual restore artifact root is unavailable.");
                reader.RequireOwnedContext(context);
                fixedBuildInputs = FixedGeneratedBuildInputs.Capture(context, directories[5], source, dotnet, restoredPackages);
            });
        }
    }

    // Synchronous mechanical borrow of only this restore's actual captured
    // files. The fixed build adapter remains the sole dispatch owner.
    internal void BindFixedBuild(CortexBootstrapGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing || owner is null || restoredPackages is null || fixedBuildInputs is null || boundBuild is not null)
                throw new InvalidOperationException("The actual restore cannot bind another fixed build.");
            owner.WithSuccessfulTerminal(this, () => { fixedBuildInputs.RequireCurrent(); boundBuild = generation; });
        }
    }

    internal void WithQualifiedBuildInputs(CortexBootstrapGeneration generation, Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing || owner is null || restoredPackages is null || fixedBuildInputs is null || !ReferenceEquals(boundBuild, generation))
                throw new InvalidOperationException("The actual restore build inputs are unavailable.");
            owner.WithSuccessfulTerminal(this, () => {
                reader.RequireOwnedContext(context);
                fixedBuildInputs.RequireCurrent();
                RequireFixedProjectUserFilesAbsent();
                fixedBuildInputs.WithHeldFiles(action);
            });
        }
    }

    private sealed class FixedGeneratedBuildInputs : IDisposable
    {
        private readonly List<SafeFileHandle> directories;
        private readonly RetainedBuildInputs files;
        private readonly string productDirectory, setupDirectory;
        private bool disposed;
        private FixedGeneratedBuildInputs(List<SafeFileHandle> directories, RetainedBuildInputs files, string productDirectory, string setupDirectory)
        { this.directories = directories; this.files = files; this.productDirectory = productDirectory; this.setupDirectory = setupDirectory; }

        internal static FixedGeneratedBuildInputs Capture(PrivateBuildContext context, SafeFileHandle artifactRoot,
            CortexFixedSourceProjection source, CortexFixedDotnetTree dotnet, RestoredPackageCohort packages)
        {
            string work = RetainedWindowsPath.RequireCanonicalPath(context.Work, false);
            string root = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(work, "sdk-artifacts"), false);
            string obj = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, "obj"), false);
            string product = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(obj, "PegasusCortex.Product"), false);
            string setup = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(obj, "PegasusCortex.Setup"), false);
            var dirs = new List<SafeFileHandle>();
            var preheld = new List<SafeFileHandle>();
            RetainedBuildInputs? files = null;
            try {
                foreach (string path in new[] { root, obj, product, setup }) {
                    var handle = RetainedWindowsPath.OpenDirectory(path);
                    try {
                        CortexPublicationAccessPolicy.RequireHeldObject(handle);
                        if (path == root) CortexBuildContextIdentity.RequireSameFile(artifactRoot, handle);
                        dirs.Add(handle);
                    } catch { handle.Dispose(); throw; }
                }
                RequireWildcardNamespace(product, "PegasusCortex.Product");
                RequireWildcardNamespace(setup, "PegasusCortex.Setup");
                string[] selected = [
                    Path.Combine(product, "project.assets.json"), Path.Combine(product, "PegasusCortex.Product.csproj.nuget.g.props"), Path.Combine(product, "PegasusCortex.Product.csproj.nuget.g.targets"),
                    Path.Combine(setup, "project.assets.json"), Path.Combine(setup, "PegasusCortex.Setup.csproj.nuget.g.props"), Path.Combine(setup, "PegasusCortex.Setup.csproj.nuget.g.targets")
                ];
                for (int i = 0; i < selected.Length; i++) {
                    var handle = RetainedWindowsPath.OpenRetainedEntry(selected[i], 0x80000000);
                    preheld.Add(handle);
                    RetainedWindowsPath.RequireKind(handle, false);
                    CortexPublicationAccessPolicy.RequireHeldObject(handle);
                    long bytes = RandomAccess.GetLength(handle);
                    int maximum = i is 0 or 3 ? 1024 * 1024 : 65536;
                    if (bytes < 1 || bytes > maximum) throw new InvalidDataException("A generated build input is outside its fixed byte bound.");
                }
                files = RetainedBuildInputs.Open(selected);
                files.RequireHeldFilesUnder(root, CortexPublicationAccessPolicy.RequireHeldObject);
                string packageRoot = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(work, "nuget-packages"), false);
                files.WithBorrowedObjects((rows, _, handles) => {
                    if (rows.Count != selected.Length || handles.Count != selected.Length)
                        throw new IOException("The generated build input cohort is incomplete.");
                    for (int i = 0; i < selected.Length; i++)
                        CortexBuildContextIdentity.RequireSameFile(preheld[i], handles[FindUnique(rows, selected[i])]);
                    byte[] Read(string path, int maximum) {
                        int index = FindUnique(rows, path); long length = rows[index].Bytes;
                        if (length < 1 || length > maximum || RandomAccess.GetLength(handles[index]) != length)
                            throw new InvalidDataException("A generated build input is outside its fixed byte bound.");
                        byte[] bytes = new byte[checked((int)length)]; int offset = 0;
                        while (offset < bytes.Length) {
                            int read = RandomAccess.Read(handles[index], bytes.AsSpan(offset), offset);
                            if (read <= 0) throw new EndOfStreamException("A generated build input ended early.");
                            offset += read;
                        }
                        return bytes;
                    }
                    var productAssets = ParseFixedAssets(Read(selected[0], 1024 * 1024), false, packageRoot);
                    var setupAssets = ParseFixedAssets(Read(selected[3], 1024 * 1024), true, packageRoot);
                    RequireFixedGeneratedXml(Read(selected[1], 65536), false, true, packageRoot);
                    RequireFixedGeneratedXml(Read(selected[2], 65536), false, false, packageRoot);
                    RequireFixedGeneratedXml(Read(selected[4], 65536), true, true, packageRoot);
                    RequireFixedGeneratedXml(Read(selected[5], 65536), true, false, packageRoot);
                    var locked = RestoredPackageCohort.ReadLockedHashes(context, source);
                    foreach (var (coordinate, hash) in setupAssets.PackageHashes) {
                        string id = coordinate[..coordinate.IndexOf('/')].ToLowerInvariant();
                        if (!locked.TryGetValue(id, out string? expected) || expected != hash) throw new InvalidDataException("An assets package hash differs from the held lock.");
                    }
                    packages.WithHeldFiles((packageRows, packageHandles) => {
                        var actualLibraryFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string coordinate in setupAssets.PackageHashes.Keys) {
                            string[] parts = coordinate.Split('/');
                            string id = parts[0].ToLowerInvariant(), version = parts[1];
                            string packageDirectory = Path.Combine(packageRoot, id, version);
                            string rawArchive = Path.Combine(packageDirectory, id + "." + version + ".nupkg");
                            foreach (var packageRow in packageRows)
                                if (packageRow.Path.StartsWith(packageDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(packageRow.Path, rawArchive, StringComparison.OrdinalIgnoreCase)) actualLibraryFiles.Add(packageRow.Path);
                        }
                        if (!actualLibraryFiles.SetEquals(setupAssets.PackageFiles)) throw new InvalidDataException("Assets library file lists differ from the actual package cohort.");
                        foreach (string path in setupAssets.PackageFiles) JoinFile(path, packageRows, packageHandles);
                        foreach (string relative in new[] {
                            "microsoft.net.illink.tasks\\10.0.15\\build\\Microsoft.NET.ILLink.Tasks.props",
                            "microsoft.net.illink.tasks\\10.0.15\\build\\Microsoft.NET.ILLink.targets",
                            "microsoft.net.illink.tasks\\10.0.15\\build\\Microsoft.NET.ILLink.Analyzers.props",
                            "microsoft.net.illink.tasks\\10.0.15\\tools\\net\\ILLink.Tasks.dll",
                            "sqlitepclraw.lib.e_sqlite3\\2.1.12\\buildTransitive\\net9.0\\SQLitePCLRaw.lib.e_sqlite3.targets" })
                            JoinFile(Path.Combine(packageRoot, relative), packageRows, packageHandles);
                    });
                    source.WithHeldFiles((sourceRows, _, sourceHandles) => {
                        foreach (string relative in new[] { "offline-nuget.config", "src\\PegasusCortex.Product\\PegasusCortex.Product.csproj", "src\\PegasusCortex.Setup\\PegasusCortex.Setup.csproj" })
                            JoinFile(Path.Combine(work, "source-projection", relative), sourceRows, sourceHandles);
                    });
                    string graph = RetainedWindowsPath.RequireCanonicalPath(setupAssets.RuntimeGraph.Replace('/', '\\'), false);
                    string productGraph = RetainedWindowsPath.RequireCanonicalPath(productAssets.RuntimeGraph.Replace('/', '\\'), false);
                    string expectedGraph = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "sdk", "10.0.404", "PortableRuntimeIdentifierGraph.json"), false);
                    if (graph != expectedGraph || productGraph != expectedGraph) throw new InvalidDataException("The fixed SDK runtime graph changed.");
                    dotnet.WithBorrowedHandles((toolRows, _, toolHandles) => JoinFile(graph, toolRows, toolHandles));
                });
                RequireWildcardNamespace(product, "PegasusCortex.Product");
                RequireWildcardNamespace(setup, "PegasusCortex.Setup");
                var result = new FixedGeneratedBuildInputs(dirs, files, product, setup);
                result.RequireCurrent();
                var releaseErrors = new List<Exception>();
                foreach (var handle in preheld) try { handle.Dispose(); } catch (Exception error) { releaseErrors.Add(error); }
                if (releaseErrors.Count != 0) throw new AggregateException("Generated build input preliminary custody release failed.", releaseErrors);
                preheld.Clear();
                dirs = []; files = null;
                return result;
            } catch (Exception original) {
                var errors = new List<Exception> { original };
                foreach (var handle in preheld) try { handle.Dispose(); } catch (Exception error) { errors.Add(error); }
                try { files?.Dispose(); } catch (Exception error) { errors.Add(error); }
                for (int i = dirs.Count - 1; i >= 0; i--) try { dirs[i].Dispose(); } catch (Exception error) { errors.Add(error); }
                if (errors.Count > 1) throw new AggregateException("Generated build input capture and cleanup failed.", errors);
                throw;
            }
        }

        private static void JoinFile(string path, IReadOnlyList<RetainedBuildInput> rows, IReadOnlyList<SafeFileHandle> handles)
        {
            path = RetainedWindowsPath.RequireCanonicalPath(path, false);
            int index = FindUnique(rows, path);
            using var current = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
            RetainedWindowsPath.RequireKind(current, false);
            CortexBuildContextIdentity.RequireSameFile(handles[index], current);
        }

        private static void RequireWildcardNamespace(string directory, string project)
        {
            foreach (string extension in new[] { "props", "targets" }) {
                RequireFixedWildcardNames(project, extension,
                    Directory.EnumerateFiles(directory, project + ".csproj.*." + extension, SearchOption.TopDirectoryOnly).Select(Path.GetFileName));
            }
        }

        internal void WithHeldFiles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<SafeFileHandle>> action)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            files.WithBorrowedObjects((rows, _, handles) => action(rows, handles));
        }

        internal void RequireCurrent()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using (var product = RetainedWindowsPath.OpenDirectory(productDirectory))
                CortexBuildContextIdentity.RequireSameFile(directories[2], product);
            using (var setup = RetainedWindowsPath.OpenDirectory(setupDirectory))
                CortexBuildContextIdentity.RequireSameFile(directories[3], setup);
            RequireWildcardNamespace(productDirectory, "PegasusCortex.Product");
            RequireWildcardNamespace(setupDirectory, "PegasusCortex.Setup");
            files.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; i++) JoinFile(rows[i].Path, rows, handles);
            });
        }

        public void Dispose()
        {
            if (disposed) return; disposed = true;
            var errors = new List<Exception>();
            try { files.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; i--) try { directories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Generated build-input custody release failed.", errors);
        }
    }

    // Pure fixed-name classification only; callers still need the actual held
    // directory and file objects before any generated input can be admitted.
    internal static void RequireFixedWildcardNames(string project, string extension, IEnumerable<string?> names)
    {
        if (project is not ("PegasusCortex.Product" or "PegasusCortex.Setup") || extension is not ("props" or "targets"))
            throw new InvalidDataException("The fixed project import profile is unknown.");
        ArgumentNullException.ThrowIfNull(names);
        string expected = project + ".csproj.nuget.g." + extension;
        int count = 0;
        foreach (string? name in names)
            if (++count > 1 || !string.Equals(name, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A generated project import wildcard contains an unexpected file.");
        if (count != 1) throw new InvalidDataException("A generated project import is missing.");
    }

    // This is only parsed data. The later actual-owner capture must join every
    // returned coordinate to its retained package, source or SDK object.
    internal sealed record FixedAssetCoordinates(IReadOnlySet<string> PackageFiles, string RuntimeGraph, IReadOnlyDictionary<string, string> PackageHashes);

    internal static FixedAssetCoordinates ParseFixedAssets(byte[] bytes, bool setup, string packageRoot)
    {
        if (bytes.Length is < 1 or > 1024 * 1024) throw new InvalidDataException("The assets file is outside its bound.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        CheckJsonTree(document.RootElement, 0);
        var root = document.RootElement;
        RequireJsonFields(root, "version", "targets", "libraries", "projectFileDependencyGroups", "packageFolders", "project");
        if (root.GetProperty("version").GetInt32() != 4) throw new InvalidDataException("The assets format is unsupported.");
        string framework = setup ? "net10.0-windows" : "net10.0";
        var targets = root.GetProperty("targets");
        RequireJsonFields(targets, framework, framework + "/win-x64");
        var libraries = root.GetProperty("libraries");
        string[] coordinates = setup ? [
            "Microsoft.Data.Sqlite/10.0.10", "Microsoft.Data.Sqlite.Core/10.0.10", "Microsoft.NET.ILLink.Tasks/10.0.15",
            "SQLitePCLRaw.bundle_e_sqlite3/2.1.11", "SQLitePCLRaw.core/2.1.11", "SQLitePCLRaw.lib.e_sqlite3/2.1.12",
            "SQLitePCLRaw.provider.e_sqlite3/2.1.11", "Pegasus.Cortex.Product/2.20261128.2254-a"
        ] : [];
        RequireJsonFields(libraries, coordinates);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var libraryFiles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string coordinate in coordinates) {
            var library = libraries.GetProperty(coordinate);
            bool project = coordinate.StartsWith("Pegasus.Cortex.Product/", StringComparison.Ordinal);
            if (project) {
                RequireJsonFields(library, "type", "path", "msbuildProject");
                const string productRelative = "../PegasusCortex.Product/PegasusCortex.Product.csproj";
                if (library.GetProperty("type").GetString() != "project" || library.GetProperty("path").GetString() != productRelative ||
                    library.GetProperty("msbuildProject").GetString() != productRelative) throw new InvalidDataException("The Product library reference changed.");
                continue;
            }
            bool tools = coordinate.StartsWith("Microsoft.NET.ILLink.Tasks/", StringComparison.Ordinal);
            RequireJsonFields(library, tools ? ["sha512", "type", "path", "hasTools", "files"] : ["sha512", "type", "path", "files"]);
            if (library.GetProperty("type").GetString() != "package") throw new InvalidDataException("A package library type changed.");
            string hash = library.GetProperty("sha512").GetString() ?? "";
            byte[] decoded = Convert.FromBase64String(hash);
            if (decoded.Length != 64 || Convert.ToBase64String(decoded) != hash || !hashes.TryAdd(coordinate, hash))
                throw new InvalidDataException("A package library hash is invalid.");
            if (tools && library.GetProperty("hasTools").GetBoolean() != true) throw new InvalidDataException("The ILLink tools marker changed.");
            string relativeRoot = coordinate.ToLowerInvariant();
            if (library.GetProperty("path").GetString() != relativeRoot) throw new InvalidDataException("A package library root changed.");
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = library.GetProperty("files");
            if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 10000) throw new InvalidDataException("A package file list is invalid.");
            foreach (var file in files.EnumerateArray()) {
                string relative = RequireRelativeAsset(file.GetString());
                if (!set.Add(relative)) throw new InvalidDataException("A package file path collides.");
                paths.Add(RetainedWindowsPath.RequireCanonicalPath(Path.Combine(packageRoot, relativeRoot.Replace('/', Path.DirectorySeparatorChar), relative.Replace('/', Path.DirectorySeparatorChar)), false));
            }
            libraryFiles.Add(coordinate, set);
        }
        foreach (string targetName in new[] { framework, framework + "/win-x64" }) {
            var target = targets.GetProperty(targetName);
            RequireJsonFields(target, coordinates);
            foreach (string coordinate in coordinates) {
                var entry = target.GetProperty(coordinate);
                bool project = coordinate.StartsWith("Pegasus.Cortex.Product/", StringComparison.Ordinal);
                string[] fields = coordinate switch {
                    "Microsoft.Data.Sqlite/10.0.10" or "Microsoft.Data.Sqlite.Core/10.0.10" or "SQLitePCLRaw.bundle_e_sqlite3/2.1.11" or "SQLitePCLRaw.provider.e_sqlite3/2.1.11" => ["type", "dependencies", "compile", "runtime"],
                    "Microsoft.NET.ILLink.Tasks/10.0.15" => ["type", "build"],
                    "SQLitePCLRaw.core/2.1.11" => ["type", "compile", "runtime"],
                    "SQLitePCLRaw.lib.e_sqlite3/2.1.12" when targetName.EndsWith("/win-x64", StringComparison.Ordinal) => ["type", "compile", "runtime", "native", "build"],
                    "SQLitePCLRaw.lib.e_sqlite3/2.1.12" => ["type", "compile", "runtime", "build", "runtimeTargets"],
                    "Pegasus.Cortex.Product/2.20261128.2254-a" => ["type", "framework", "compile", "runtime"],
                    _ => throw new InvalidDataException("An assets target coordinate is unsupported.")
                };
                RequireJsonFields(entry, fields);
                if (entry.ValueKind != JsonValueKind.Object || entry.GetProperty("type").GetString() != (project ? "project" : "package"))
                    throw new InvalidDataException("An assets target library type changed.");
                if (project && entry.GetProperty("framework").GetString() != ".NETCoreApp,Version=v10.0")
                    throw new InvalidDataException("The Product target framework changed.");
                if (entry.TryGetProperty("dependencies", out var dependencies)) {
                    string[] expectedDependencies = coordinate switch {
                        "Microsoft.Data.Sqlite/10.0.10" => ["Microsoft.Data.Sqlite.Core", "SQLitePCLRaw.bundle_e_sqlite3", "SQLitePCLRaw.core"],
                        "Microsoft.Data.Sqlite.Core/10.0.10" or "SQLitePCLRaw.provider.e_sqlite3/2.1.11" => ["SQLitePCLRaw.core"],
                        "SQLitePCLRaw.bundle_e_sqlite3/2.1.11" => ["SQLitePCLRaw.lib.e_sqlite3", "SQLitePCLRaw.provider.e_sqlite3"],
                        _ => throw new InvalidDataException("Unexpected package dependencies.")
                    };
                    RequireJsonFields(dependencies, expectedDependencies);
                    foreach (string dependency in expectedDependencies)
                        if (dependencies.GetProperty(dependency).GetString() != (dependency == "Microsoft.Data.Sqlite.Core" ? "10.0.10" : "2.1.11"))
                            throw new InvalidDataException("A package dependency version changed.");
                }
                foreach (var member in entry.EnumerateObject()) {
                    if (member.Name is "type" or "framework" or "dependencies") continue;
                    if (member.Name is not ("compile" or "runtime" or "build" or "native" or "runtimeTargets") || member.Value.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("An assets target member is unsupported.");
                    RequireJsonFields(member.Value, FixedTargetAssets(coordinate, member.Name));
                    foreach (var asset in member.Value.EnumerateObject()) {
                        string relative = RequireRelativeAsset(asset.Name);
                        if (project) {
                            if (member.Name is not ("compile" or "runtime") || relative != "bin/placeholder/Pegasus.Cortex.Product.dll")
                                throw new InvalidDataException("The Product placeholder differs from the fixed graph.");
                        } else if (!libraryFiles[coordinate].Contains(relative)) {
                            throw new InvalidDataException("An assets target does not name a held package file.");
                        }
                        if (asset.Value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("An assets target metadata object is invalid.");
                        if (member.Name == "runtimeTargets") {
                            RequireJsonFields(asset.Value, "assetType", "rid");
                            if (asset.Value.GetProperty("assetType").GetString() != "native" ||
                                asset.Value.GetProperty("rid").GetString() != relative.Split('/')[1])
                                throw new InvalidDataException("Runtime target metadata is unsupported.");
                        } else if (coordinate == "Microsoft.Data.Sqlite.Core/10.0.10" && member.Name is ("compile" or "runtime")) {
                            RequireJsonFields(asset.Value, "related");
                            if (asset.Value.GetProperty("related").GetString() != ".xml") throw new InvalidDataException("Related asset metadata changed.");
                        } else RequireJsonFields(asset.Value);
                    }
                }
            }
        }
        var projectData = root.GetProperty("project");
        RequireJsonFields(projectData, "version", "restore", "frameworks", "runtimes");
        if (projectData.GetProperty("version").GetString() != "2.20261128.2254-a") throw new InvalidDataException("The project version changed.");
        string work = Path.GetDirectoryName(packageRoot) ?? throw new InvalidDataException("The private work directory is unavailable.");
        string projectName = setup ? "PegasusCortex.Setup" : "PegasusCortex.Product";
        string projectPath = Path.Combine(work, "source-projection", "src", projectName, projectName + ".csproj");
        string productPath = Path.Combine(work, "source-projection", "src", "PegasusCortex.Product", "PegasusCortex.Product.csproj");
        string outputPath = Path.Combine(work, "sdk-artifacts", "obj", projectName) + Path.DirectorySeparatorChar;
        string configPath = Path.Combine(work, "source-projection", "offline-nuget.config");
        string feedPath = Path.Combine(work, "offline-feed");
        var packageFolders = root.GetProperty("packageFolders");
        RequireJsonFields(packageFolders, packageRoot);
        RequireJsonFields(packageFolders.GetProperty(packageRoot));
        var restore = projectData.GetProperty("restore");
        RequireJsonFields(restore, "projectUniqueName", "projectName", "projectPath", "packagesPath", "outputPath", "projectStyle", "configFilePaths",
            "originalTargetFrameworks", "sources", "frameworks", "warningProperties", "restoreLockProperties", "restoreAuditProperties", "SdkAnalysisLevel");
        if (restore.GetProperty("projectUniqueName").GetString() != projectPath || restore.GetProperty("projectPath").GetString() != projectPath ||
            restore.GetProperty("projectName").GetString() != (setup ? "PegasusCortex.Setup" : "Pegasus.Cortex.Product") ||
            restore.GetProperty("packagesPath").GetString() != packageRoot || restore.GetProperty("outputPath").GetString() != outputPath ||
            restore.GetProperty("projectStyle").GetString() != "PackageReference" || restore.GetProperty("SdkAnalysisLevel").GetString() != "10.0.400")
            throw new InvalidDataException("The fixed restore coordinates changed.");
        RequireStrings(restore.GetProperty("configFilePaths"), configPath);
        RequireStrings(restore.GetProperty("originalTargetFrameworks"), framework);
        var sources = restore.GetProperty("sources");
        RequireJsonFields(sources, feedPath);
        RequireJsonFields(sources.GetProperty(feedPath));
        var warning = restore.GetProperty("warningProperties");
        RequireJsonFields(warning, "allWarningsAsErrors", "warnAsError");
        if (!warning.GetProperty("allWarningsAsErrors").GetBoolean()) throw new InvalidDataException("The restore warning profile changed.");
        RequireStrings(warning.GetProperty("warnAsError"), "NU1605");
        var lockProperties = restore.GetProperty("restoreLockProperties");
        RequireJsonFields(lockProperties, setup ? ["restorePackagesWithLockFile", "restoreLockedMode"] : ["restoreLockedMode"]);
        if (!lockProperties.GetProperty("restoreLockedMode").GetBoolean() ||
            setup && lockProperties.GetProperty("restorePackagesWithLockFile").GetString() != "true") throw new InvalidDataException("The restore lock profile changed.");
        var audit = restore.GetProperty("restoreAuditProperties");
        RequireJsonFields(audit, "enableAudit", "auditLevel", "auditMode");
        if (audit.GetProperty("enableAudit").GetString() != "false" || audit.GetProperty("auditLevel").GetString() != "low" ||
            audit.GetProperty("auditMode").GetString() != "all") throw new InvalidDataException("The fixed restore audit profile changed.");
        var restoreFrameworks = restore.GetProperty("frameworks");
        RequireJsonFields(restoreFrameworks, framework);
        var restoreFramework = restoreFrameworks.GetProperty(framework);
        RequireJsonFields(restoreFramework, "framework", "targetAlias", "projectReferences");
        if (restoreFramework.GetProperty("framework").GetString() != (setup ? "net10.0-windows7.0" : "net10.0") ||
            restoreFramework.GetProperty("targetAlias").GetString() != framework) throw new InvalidDataException("The restore framework changed.");
        var references = restoreFramework.GetProperty("projectReferences");
        RequireJsonFields(references, setup ? [productPath] : []);
        if (setup) {
            var reference = references.GetProperty(productPath);
            RequireJsonFields(reference, "projectPath");
            if (reference.GetProperty("projectPath").GetString() != productPath) throw new InvalidDataException("The Product project reference changed.");
        }
        var groups = root.GetProperty("projectFileDependencyGroups");
        RequireJsonFields(groups, framework);
        if (setup) RequireStrings(groups.GetProperty(framework), "Microsoft.Data.Sqlite >= 10.0.10", "Microsoft.NET.ILLink.Tasks >= 10.0.15",
            "Pegasus.Cortex.Product >= 2.20261128.2254-a", "SQLitePCLRaw.lib.e_sqlite3 >= 2.1.12");
        else RequireStrings(groups.GetProperty(framework));
        var runtimes = projectData.GetProperty("runtimes");
        RequireJsonFields(runtimes, "win-x64");
        RequireJsonFields(runtimes.GetProperty("win-x64"), "#import");
        RequireStrings(runtimes.GetProperty("win-x64").GetProperty("#import"));
        var frameworks = projectData.GetProperty("frameworks");
        RequireJsonFields(frameworks, framework);
        var frameworkData = frameworks.GetProperty(framework);
        RequireJsonFields(frameworkData, setup ? ["framework", "targetAlias", "dependencies", "imports", "assetTargetFallback", "warn", "downloadDependencies", "frameworkReferences", "runtimeIdentifierGraphPath", "packagesToPrune"] :
            ["framework", "targetAlias", "imports", "assetTargetFallback", "warn", "frameworkReferences", "runtimeIdentifierGraphPath", "packagesToPrune"]);
        if (frameworkData.GetProperty("framework").GetString() != (setup ? "net10.0-windows7.0" : "net10.0") ||
            frameworkData.GetProperty("targetAlias").GetString() != framework || !frameworkData.GetProperty("assetTargetFallback").GetBoolean() ||
            !frameworkData.GetProperty("warn").GetBoolean()) throw new InvalidDataException("The fixed framework profile changed.");
        RequireStrings(frameworkData.GetProperty("imports"), "net461", "net462", "net47", "net471", "net472", "net48", "net481");
        var frameworkRefs = frameworkData.GetProperty("frameworkReferences");
        RequireJsonFields(frameworkRefs, setup ? ["Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App.WindowsForms"] : ["Microsoft.NETCore.App"]);
        RequireJsonFields(frameworkRefs.GetProperty("Microsoft.NETCore.App"), "privateAssets");
        if (frameworkRefs.GetProperty("Microsoft.NETCore.App").GetProperty("privateAssets").GetString() != "all") throw new InvalidDataException("The core framework profile changed.");
        if (setup) {
            var packageDependencies = frameworkData.GetProperty("dependencies");
            RequireJsonFields(packageDependencies, "Microsoft.Data.Sqlite", "Microsoft.NET.ILLink.Tasks", "SQLitePCLRaw.lib.e_sqlite3");
            foreach (var (name, version, auto) in new[] {
                ("Microsoft.Data.Sqlite", "[10.0.10, )", false), ("Microsoft.NET.ILLink.Tasks", "[10.0.15, )", true),
                ("SQLitePCLRaw.lib.e_sqlite3", "[2.1.12, )", false) }) {
                var dependency = packageDependencies.GetProperty(name);
                RequireJsonFields(dependency, auto ? ["suppressParent", "target", "version", "autoReferenced"] : ["target", "version"]);
                if (dependency.GetProperty("target").GetString() != "Package" || dependency.GetProperty("version").GetString() != version ||
                    auto && (dependency.GetProperty("suppressParent").GetString() != "All" || !dependency.GetProperty("autoReferenced").GetBoolean()))
                    throw new InvalidDataException("A fixed package dependency changed.");
            }
            RequireJsonFields(frameworkRefs.GetProperty("Microsoft.WindowsDesktop.App.WindowsForms"), "privateAssets");
            if (frameworkRefs.GetProperty("Microsoft.WindowsDesktop.App.WindowsForms").GetProperty("privateAssets").GetString() != "none") throw new InvalidDataException("The desktop framework profile changed.");
            var downloads = frameworkData.GetProperty("downloadDependencies");
            if (downloads.ValueKind != JsonValueKind.Array || downloads.GetArrayLength() != 3) throw new InvalidDataException("The runtime download profile changed.");
            var downloadNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in downloads.EnumerateArray()) {
                RequireJsonFields(item, "name", "version");
                string name = item.GetProperty("name").GetString() ?? "";
                if (item.GetProperty("version").GetString() != "[10.0.15, 10.0.15]" || !downloadNames.Add(name)) throw new InvalidDataException("A runtime download coordinate changed.");
            }
            if (!downloadNames.SetEquals(["Microsoft.AspNetCore.App.Runtime.win-x64", "Microsoft.NETCore.App.Runtime.win-x64", "Microsoft.WindowsDesktop.App.Runtime.win-x64"]))
                throw new InvalidDataException("The runtime download identities changed.");
        }
        string graph = frameworkData.GetProperty("runtimeIdentifierGraphPath").GetString() ?? throw new InvalidDataException("The runtime graph coordinate is missing.");
        var prune = frameworkData.GetProperty("packagesToPrune");
        if (prune.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The prune map is invalid.");
        var pruneIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in prune.EnumerateObject())
            if (pruneIds.Count >= 10000 || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 256 || !pruneIds.Add(item.Name) ||
                item.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.Value.GetString()))
                throw new InvalidDataException("The prune map contains an invalid entry.");
        return new FixedAssetCoordinates(paths, graph, hashes);
    }

    private static string[] FixedTargetAssets(string coordinate, string kind)
    {
        if (kind == "runtimeTargets" && coordinate == "SQLitePCLRaw.lib.e_sqlite3/2.1.12") return [
            "runtimes/browser-wasm/nativeassets/net9.0/e_sqlite3.a", "runtimes/linux-arm/native/libe_sqlite3.so", "runtimes/linux-arm64/native/libe_sqlite3.so",
            "runtimes/linux-armel/native/libe_sqlite3.so", "runtimes/linux-mips64/native/libe_sqlite3.so", "runtimes/linux-musl-arm/native/libe_sqlite3.so",
            "runtimes/linux-musl-arm64/native/libe_sqlite3.so", "runtimes/linux-musl-riscv64/native/libe_sqlite3.so", "runtimes/linux-musl-s390x/native/libe_sqlite3.so",
            "runtimes/linux-musl-x64/native/libe_sqlite3.so", "runtimes/linux-ppc64le/native/libe_sqlite3.so", "runtimes/linux-riscv64/native/libe_sqlite3.so",
            "runtimes/linux-s390x/native/libe_sqlite3.so", "runtimes/linux-x64/native/libe_sqlite3.so", "runtimes/linux-x86/native/libe_sqlite3.so",
            "runtimes/maccatalyst-arm64/native/libe_sqlite3.dylib", "runtimes/maccatalyst-x64/native/libe_sqlite3.dylib", "runtimes/osx-arm64/native/libe_sqlite3.dylib",
            "runtimes/osx-x64/native/libe_sqlite3.dylib", "runtimes/win-arm64/native/e_sqlite3.dll", "runtimes/win-x64/native/e_sqlite3.dll", "runtimes/win-x86/native/e_sqlite3.dll"
        ];
        string path = (coordinate, kind) switch {
            ("Microsoft.Data.Sqlite/10.0.10", "compile" or "runtime") => "lib/netstandard2.0/_._",
            ("Microsoft.Data.Sqlite.Core/10.0.10", "compile" or "runtime") => "lib/net8.0/Microsoft.Data.Sqlite.dll",
            ("Microsoft.NET.ILLink.Tasks/10.0.15", "build") => "build/Microsoft.NET.ILLink.Tasks.props",
            ("SQLitePCLRaw.bundle_e_sqlite3/2.1.11", "compile" or "runtime") => "lib/netstandard2.0/SQLitePCLRaw.batteries_v2.dll",
            ("SQLitePCLRaw.core/2.1.11", "compile" or "runtime") => "lib/netstandard2.0/SQLitePCLRaw.core.dll",
            ("SQLitePCLRaw.lib.e_sqlite3/2.1.12", "compile" or "runtime") => "lib/netstandard2.0/_._",
            ("SQLitePCLRaw.lib.e_sqlite3/2.1.12", "build") => "buildTransitive/net9.0/SQLitePCLRaw.lib.e_sqlite3.targets",
            ("SQLitePCLRaw.lib.e_sqlite3/2.1.12", "native") => "runtimes/win-x64/native/e_sqlite3.dll",
            ("SQLitePCLRaw.provider.e_sqlite3/2.1.11", "compile" or "runtime") => "lib/net6.0-windows7.0/SQLitePCLRaw.provider.e_sqlite3.dll",
            ("Pegasus.Cortex.Product/2.20261128.2254-a", "compile" or "runtime") => "bin/placeholder/Pegasus.Cortex.Product.dll",
            _ => throw new InvalidDataException("An assets target category is unsupported.")
        };
        return [path];
    }

    private static void RequireStrings(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != expected.Length)
            throw new InvalidDataException("A fixed assets string list differs.");
        int index = 0;
        foreach (var item in value.EnumerateArray()) if (item.ValueKind != JsonValueKind.String || item.GetString() != expected[index++])
            throw new InvalidDataException("A fixed assets string list differs.");
    }

    private static string RequireRelativeAsset(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 200 || path.Contains('\\') || path.Contains(':') || path.Contains('%') ||
            Path.IsPathRooted(path) || path.StartsWith('/') ||
            path.Split('/').Any(part => part is "" or "." or "..")) throw new InvalidDataException("An assets file coordinate is unsafe.");
        const string boundary = "C:\\PegasusAssetBoundary";
        string candidate = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(boundary, path.Replace('/', Path.DirectorySeparatorChar)), false);
        if (!candidate.StartsWith(boundary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An assets file coordinate escapes its boundary.");
        return path;
    }

    private static void RequireJsonFields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("An assets object is required.");
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in value.EnumerateObject()) if (!actual.Add(member.Name) || !names.Contains(member.Name, StringComparer.Ordinal))
            throw new InvalidDataException("An assets member is unknown or duplicated.");
        if (actual.Count != names.Length) throw new InvalidDataException("An assets object is incomplete.");
    }

    private static void CheckJsonTree(JsonElement value, int depth)
    {
        if (depth > 32) throw new InvalidDataException("The assets document is too deep.");
        if (value.ValueKind == JsonValueKind.Object) {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in value.EnumerateObject()) {
                if (item.Name.Length > 4096 || !seen.Add(item.Name)) throw new InvalidDataException("An assets object has duplicated or oversized names.");
                CheckJsonTree(item.Value, depth + 1);
            }
        } else if (value.ValueKind == JsonValueKind.Array) {
            if (value.GetArrayLength() > 20000) throw new InvalidDataException("An assets array is too large.");
            foreach (var item in value.EnumerateArray()) CheckJsonTree(item, depth + 1);
        } else if (value.ValueKind == JsonValueKind.String && (value.GetString()?.Length ?? 0) > 4096)
            throw new InvalidDataException("An assets value is too long.");
    }
    internal static void RequireFixedGeneratedXml(byte[] bytes, bool setup, bool props, string packageRoot)
    {
        if (bytes.Length is < 4 or > 65536 || bytes[0] != 0xef || bytes[1] != 0xbb || bytes[2] != 0xbf)
            throw new InvalidDataException("The generated NuGet XML is outside its fixed UTF-8 profile.");
        _ = new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
        var settings = new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            IgnoreWhitespace = true, MaxCharactersInDocument = 65536
        };
        using var input = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(input, settings);
        var actual = XDocument.Load(reader, LoadOptions.None);
        if (actual.Declaration is null || actual.Declaration.Version != "1.0" ||
            !string.Equals(actual.Declaration.Encoding, "utf-8", StringComparison.OrdinalIgnoreCase) || actual.Declaration.Standalone != "no" ||
            actual.Root is null || actual.Nodes().Count() != 1)
            throw new InvalidDataException("The generated NuGet XML declaration or document shape differs.");

        XNamespace ns = "http://schemas.microsoft.com/developer/msbuild/2003";
        const string groupCondition = " '$(ExcludeRestorePackageImports)' != 'true' ";
        XElement Property(string name, string value) => new(ns + name,
            new XAttribute("Condition", $" '$({name})' == '' "), value);
        XElement Import(string relative) {
            string expression = "$(NuGetPackageRoot)\\" + relative;
            return new XElement(ns + "ImportGroup", new XAttribute("Condition", groupCondition),
                new XElement(ns + "Import", new XAttribute("Project", expression),
                    new XAttribute("Condition", $"Exists('{expression}')")));
        }
        var expected = new XElement(ns + "Project", new XAttribute("ToolsVersion", "14.0"), new XAttribute("xmlns", ns.NamespaceName));
        if (props) {
            expected.Add(new XElement(ns + "PropertyGroup", new XAttribute("Condition", groupCondition),
                Property("RestoreSuccess", "True"), Property("RestoreTool", "NuGet"),
                Property("ProjectAssetsFile", "$(MSBuildThisFileDirectory)project.assets.json"),
                Property("NuGetPackageRoot", packageRoot), Property("NuGetPackageFolders", packageRoot),
                Property("NuGetProjectStyle", "PackageReference"), Property("NuGetToolVersion", "7.0.0")));
            expected.Add(new XElement(ns + "ItemGroup", new XAttribute("Condition", groupCondition),
                new XElement(ns + "SourceRoot", new XAttribute("Include", packageRoot + "\\"))));
            if (setup) {
                expected.Add(Import("microsoft.net.illink.tasks\\10.0.15\\build\\Microsoft.NET.ILLink.Tasks.props"));
                expected.Add(new XElement(ns + "PropertyGroup", new XAttribute("Condition", groupCondition),
                    Property("PkgMicrosoft_NET_ILLink_Tasks", Path.Combine(packageRoot, "microsoft.net.illink.tasks", "10.0.15"))));
            }
        } else if (setup) {
            expected.Add(Import("sqlitepclraw.lib.e_sqlite3\\2.1.12\\buildTransitive\\net9.0\\SQLitePCLRaw.lib.e_sqlite3.targets"));
        }
        if (!XNode.DeepEquals(actual.Root, expected)) throw new InvalidDataException("The generated NuGet XML differs from its fixed wrapper grammar.");
    }
}
