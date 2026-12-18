using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.InstallerBuild;

// The manifest is a Root-pinned description of this exact local build cohort.
// Its contents never authorize a tool, source tree, signer, or release by themselves.
internal sealed class CortexUnifiedProductInputs : IBuildAdmissionLifetime, IDisposable
{
    private static readonly string[] SourceTrees = ["src", "tools", "assets", "integrations", "licenses", "docs", "deploy", "third_party", "dependencies/packages"];
    private static readonly string[] RootFiles = ["VERSION.json", "Directory.Version.props", "Directory.Build.props", "Directory.Build.targets", "NuGet.Config", "global.json", "LICENSE", "README.md"];
    internal static readonly string[] Roles = ["process-host", "ui-host", "launcher", "app", "tray", "service", "pao", "setup"];
    private readonly object gate = new();
    private readonly RetainedBuildInputs files;
    private readonly HashSet<string> sourceNames;
    private readonly HashSet<string> toolNames;
    private sealed record ConsoleHostPin(string Path, string Identity, uint Links, long Bytes, string Sha);
    private readonly ConsoleHostPin consoleHost;
    private readonly List<SafeFileHandle> directories = [];
    private readonly HashSet<string> directoryNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Root, RetainedBuildInputs Files, string[] Names)> outputs = [];
    private RetainedBuildInputs? restoreFiles;
    private string? restoreRole;
    private HashSet<string>? restoreNames;
    private bool restoreUncertain;
    private readonly List<(string Path, SafeFileHandle Handle, long Bytes, string Sha, string Identity)> copied = new(16000);
    private readonly HashSet<string> copiedNames = new(16000, StringComparer.OrdinalIgnoreCase);
    private sealed record ProductCopyPlan(string Source, string Destination, string Parent, string[] ParentSegments,
        RetainedBuildInputs Selected, int SourceIndex, long Bytes, string Sha);
    private sealed class SigningTransition {
        internal required string Path, Identity, BeforeSha;
        internal required long BeforeBytes;
        internal required bool Signable;
        internal required SafeFileHandle Handle;
        internal SigningContent? Content;
        internal bool Strict;
        internal string? AfterSha;
        internal long AfterBytes;
    }
    private sealed record SigningContent(bool Pe, long BodyBytes, string BodySha, long ChecksumAt,
        long SecurityAt, int Encoding, bool EndsLine, bool PreviouslySigned);
    private readonly List<SigningTransition> signing = new(20000);
    private HashSet<string>? signingNames;
    private bool signingAttempted, signingSettled, signingCloseUncertain;
    private SafeFileHandle? uncertainSigningBridge, uncertainSigningStrict;
    private FileStream? uncertainCopyWriter;
    private SafeFileHandle? uncertainCopyBridge, uncertainCopyStrict;
    private bool copyUncertain;
    private object? owner;
    private bool disposed;
    internal string Root { get; }
    internal string Work { get; }
    internal string Product { get; }
    internal string DotNet { get; }
    internal string NsisArchive { get; }
    internal string Release { get; }
    internal string SdkVersion { get; }
    internal string RuntimeVersion { get; }
    internal string PackVersion { get; }

    private CortexUnifiedProductInputs(string root, string work, string product, string dotnet, string archive,
        string release, string sdkVersion, string runtimeVersion, string packVersion, RetainedBuildInputs files, HashSet<string> sourceNames,
        HashSet<string> toolNames, ConsoleHostPin consoleHost)
    { Root = root; Work = work; Product = product; DotNet = dotnet; NsisArchive = archive; Release = release; SdkVersion = sdkVersion;
      RuntimeVersion = runtimeVersion; PackVersion = packVersion; this.files = files; this.sourceNames = sourceNames; this.toolNames = toolNames;
      this.consoleHost = consoleHost; }

    internal static CortexUnifiedProductInputs Open(string root, string work, string product, string manifestPath,
        string expectedManifestSha256, string release)
    {
        root = RetainedWindowsPath.RequireCanonicalPath(root, false);
        work = RetainedWindowsPath.RequireCanonicalPath(work, false);
        product = RetainedWindowsPath.RequireCanonicalPath(product, false);
        manifestPath = RetainedWindowsPath.RequireCanonicalPath(manifestPath, false);
        if (!work.StartsWith(Path.Combine(root, "artifacts", "build") + '\\', StringComparison.OrdinalIgnoreCase) ||
            !product.StartsWith(Path.Combine(root, "artifacts", "release") + '\\', StringComparison.OrdinalIgnoreCase) ||
            work.StartsWith(product + '\\', StringComparison.OrdinalIgnoreCase) || product.StartsWith(work + '\\', StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(release, @"^[12]\.\d{4}\.\d{2}\.\d{2}\.\d{2}\.\d{2}\.[A-D]$") ||
            !IsDigest(expectedManifestSha256)) throw new InvalidDataException("The full-eight build requires fixed canonical work, output, release, and external manifest pin.");
        byte[] manifestBytes;
        using (var source = RetainedWindowsPath.OpenRetainedEntry(manifestPath, 0x80000000)) {
            RetainedWindowsPath.RequireKind(source, false);
            long n = RandomAccess.GetLength(source);
            if (n is < 1 or > 4 * 1024 * 1024) throw new InvalidDataException("The closed input manifest exceeds its bound.");
            manifestBytes = ReadExact(source, checked((int)n));
            if (Convert.ToHexStringLower(SHA256.HashData(manifestBytes)) != expectedManifestSha256)
                throw new InvalidDataException("The Root-pinned input manifest changed.");
        }
        using var document = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions { MaxDepth = 12, AllowTrailingCommas = false });
        var body = document.RootElement;
        Keys(body, "schema", "releaseVersion", "sdkVersion", "runtimeVersion", "packVersion", "source", "tools", "nsisArchive");
        if (body.GetProperty("schema").GetString() != "pegasus.cortex.full-eight-inputs/1" ||
            body.GetProperty("releaseVersion").GetString() != release) throw new InvalidDataException("The selected input cohort has the wrong release identity.");
        string sdk = body.GetProperty("sdkVersion").GetString() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(sdk, @"^10\.0\.4\d\d$") || int.Parse(sdk[5..]) < 400)
            throw new InvalidDataException("The selected SDK is outside global.json latestPatch feature band.");
        string runtime = body.GetProperty("runtimeVersion").GetString() ?? "";
        string pack = body.GetProperty("packVersion").GetString() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(runtime, @"^10\.0\.\d{1,3}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(pack, @"^10\.0\.\d{1,3}$"))
            throw new InvalidDataException("The selected runtime and pack roots require exact .NET 10 versions.");
        string dotnet = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"), false);
        string dotnetRoot = Path.GetDirectoryName(dotnet)!;
        var expectedSource = SelectedSourceFiles(root);
        var declaredSource = Rows(body.GetProperty("source"), root, relative: true);
        if (!expectedSource.SetEquals(declaredSource.Keys)) throw new InvalidDataException("The manifest does not describe the entire fixed source/content cohort.");
        var expectedTools = SelectedToolFiles(dotnetRoot, sdk, runtime, pack);
        var declaredTools = Rows(body.GetProperty("tools"), root, relative: false, allowEmptyTool: true);
        if (!expectedTools.SetEquals(declaredTools.Keys)) throw new InvalidDataException("The manifest does not describe the exact selected SDK and platform files.");
        string consoleHost = RequiredConsoleHostPath(Environment.Is64BitProcess, Environment.SystemDirectory);
        if (!declaredTools.TryGetValue(consoleHost, out var consoleHostRow) || consoleHostRow.Bytes <= 0)
            throw new InvalidDataException("The exact system console host requires positive pinned bytes.");
        var archiveRow = body.GetProperty("nsisArchive");
        Keys(archiveRow, "path", "bytes", "sha256");
        string archive = RetainedWindowsPath.RequireCanonicalPath(archiveRow.GetProperty("path").GetString() ?? "", false);
        if (!archive.StartsWith(Path.Combine(root, "artifacts", "dependencies") + '\\', StringComparison.OrdinalIgnoreCase) ||
            archiveRow.GetProperty("bytes").GetInt64() <= 0 || !IsDigest(archiveRow.GetProperty("sha256").GetString()))
            throw new InvalidDataException("The NSIS archive is not an exact preexisting pinned dependency.");
        if (declaredSource.ContainsKey(archive) || declaredTools.ContainsKey(archive)) throw new InvalidDataException("The archive must have one role.");
        var expected = new Dictionary<string, (long Bytes, string Sha)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in declaredSource.Concat(declaredTools)) expected.Add(row.Key, row.Value);
        expected.Add(archive, (archiveRow.GetProperty("bytes").GetInt64(), archiveRow.GetProperty("sha256").GetString()!));
        expected.Add(manifestPath, (manifestBytes.Length, expectedManifestSha256));
        if (!expected.ContainsKey(dotnet)) throw new InvalidDataException("The selected dotnet host is absent from the SDK cohort.");
        RetainedBuildInputs? retained = null; CortexUnifiedProductInputs? result = null;
        ConsoleHostPin? consolePin = null;
        try {
            retained = RetainedBuildInputs.Open(expected.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            retained.WithBorrowedObjects((rows, _, handles) => {
                if (rows.Count != expected.Count) throw new InvalidDataException("Retained input count changed.");
                for (int i = 0; i < rows.Count; ++i) {
                    var row = rows[i]; var exact = expected[row.Path];
                    if (row.Bytes != exact.Bytes || row.Sha256 != exact.Sha ||
                        RandomAccess.GetLength(handles[i]) != exact.Bytes)
                        throw new InvalidDataException("An actual retained source/tool object differs from the reviewed cohort.");
                    if (string.Equals(row.Path, consoleHost, StringComparison.OrdinalIgnoreCase))
                        consolePin = CaptureConsoleHost(handles[i], consoleHost, row.Path, declaredTools.ContainsKey(row.Path), row.Bytes, row.Sha256);
                    else FileIdentity(handles[i]);
                }
            });
            if (consolePin is null) throw new InvalidDataException("The retained console host has no native identity pin.");
            result = new(root, work, product, dotnet, archive, release, sdk, runtime, pack, retained, expectedSource, expectedTools, consolePin);
            result.RetainParent(work); result.RetainParent(product);
            result.CreateDirectory(work); result.CreateDirectory(product);
            result.RequireHeld();
            return result;
        } catch (Exception primary) {
            var errors = new List<Exception>(2);
            if (result is not null) Attempt(result.Dispose, errors);
            else if (retained is not null) Attempt(retained.Dispose, errors);
            Throw(primary, errors); throw;
        }
    }

    internal void Attach(object selected) { lock (gate) { RequireHeld(); if (owner is not null) throw new InvalidOperationException("Build input owner already attached."); owner = selected; } }
    internal void Detach(object selected) { lock (gate) { if (!ReferenceEquals(owner, selected)) throw new InvalidOperationException("Wrong original owner."); owner = null; } }
    internal void CreateWorkChild(string relative) => CreateChild(Work, relative);
    internal void CreateProductChild(string relative) => CreateChild(Product, relative);
    internal void CaptureRestore(string role)
    {
        if (!Roles.Contains(role, StringComparer.Ordinal)) throw new InvalidDataException("Unknown restore role.");
        lock (gate) {
            RequireHeld();
            if (restoreFiles is not null || restoreUncertain) throw new InvalidOperationException("A previous restore input cohort is still retained.");
            var assets = EnumerateFiles(Path.Combine(Work, "artifacts"), false)
                .Where(path => Path.GetFileName(path) == "project.assets.json" ||
                    path.EndsWith(".nuget.g.props", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".nuget.g.targets", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".nuget.cache", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".packagespec.json", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!assets.Any(path => Path.GetFileName(path) == "project.assets.json"))
                throw new InvalidDataException("A successful locked restore has no retained project assets.");
            var packages = EnumerateFiles(Path.Combine(Work, "packages"), false).ToArray();
            if (packages.Length == 0 || assets.Length + packages.Length > 18000)
                throw new InvalidDataException("The exact restore assets and package cache are absent or exceed the fixed bound.");
            var selected = RetainedBuildInputs.Open(assets.Concat(packages).OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
            restoreFiles = selected;
            restoreRole = role;
            restoreNames = assets.Concat(packages).ToHashSet(StringComparer.OrdinalIgnoreCase);
            RequireHeld();
        }
    }
    internal void ReleaseRestoreAfterPublish(string role)
    {
        lock (gate) {
            if (restoreFiles is null || restoreRole != role || restoreUncertain)
                throw new InvalidOperationException("The matching original restore cohort is not held through publish.");
            RequireHeld();
            try { restoreFiles.Dispose(); restoreFiles = null; restoreRole = null; restoreNames = null; }
            catch { restoreUncertain = true; throw; }
        }
    }
    // Job facts are observations of the same original generation. A complete
    // lifetime count is required before any image is admitted as a build input.
    internal void RequireObservedImages(OwnedBuildImages? images)
    {
        lock (gate) {
            RequireHeld();
            if (images is null || !images.Enabled || !images.Complete || images.ActiveProcesses != 0 ||
                images.TotalProcesses == 0 || images.TotalProcesses != images.Facts.Count || images.Facts.Count > 4096)
                throw new InvalidDataException("The original job has incomplete executable-image coverage.");
            var admitted = new Dictionary<string, (string Identity, long Bytes, string Sha, ConsoleHostPin? Console)>(StringComparer.OrdinalIgnoreCase);
            files.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; ++i) if (toolNames.Contains(rows[i].Path)) {
                    var pin = string.Equals(rows[i].Path, consoleHost.Path, StringComparison.OrdinalIgnoreCase) ? consoleHost : null;
                    string identity;
                    if (pin is null) identity = FileIdentity(handles[i]);
                    else { RequireConsoleHostCurrent(handles[i], rows[i].Path, pin, true); identity = pin.Identity; }
                    admitted.Add(rows[i].Path, (identity, rows[i].Bytes, rows[i].Sha256, pin));
                }
            });
            foreach (var output in outputs) output.Files.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; ++i)
                    admitted.TryAdd(rows[i].Path, (FileIdentity(handles[i]), rows[i].Bytes, rows[i].Sha256, null));
            });
            foreach (var copy in copied)
                admitted.TryAdd(copy.Path, (copy.Identity, copy.Bytes, copy.Sha, null));
            foreach (var entry in signing) if (entry.Strict)
                admitted.TryAdd(entry.Path, (entry.Identity, entry.Signable ? entry.AfterBytes : entry.BeforeBytes,
                    entry.Signable ? entry.AfterSha! : entry.BeforeSha, null));
            var generations = new HashSet<(uint Pid, long Birth)>();
            foreach (var fact in images.Facts) {
                string path = RetainedWindowsPath.RequireCanonicalPath(fact.Path, false);
                if (fact.Pid == 0 || fact.Birth <= 0 || !generations.Add((fact.Pid, fact.Birth)) ||
                    !admitted.TryGetValue(path, out var exact))
                    throw new InvalidDataException("A job generation selected an unadmitted executable image.");
                using var current = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
                string currentIdentity;
                if (exact.Console is null) currentIdentity = FileIdentity(current);
                else { RequireConsoleHostCurrent(current, path, exact.Console, toolNames.Contains(path)); currentIdentity = exact.Console.Identity; }
                if (currentIdentity != exact.Identity || RandomAccess.GetLength(current) != exact.Bytes ||
                    Hash(current, exact.Bytes) != exact.Sha)
                    throw new IOException("A job image path no longer names the exact retained executable bytes.");
            }
            RequireHeld();
        }
    }
    internal void RequireSdkPreflight(byte[] stdout, byte[] stderr)
    {
        lock (gate) {
            RequireHeld();
            if (stderr.Length != 0 || stdout.Length is < 32 or > 1024 * 1024)
                throw new InvalidDataException("The normal SDK resolver preflight has unbounded or unexpected diagnostics.");
            string report = new UTF8Encoding(false, true).GetString(stdout);
            var basePaths = System.Text.RegularExpressions.Regex.Matches(report,
                @"(?m)^[ \t]*Base Path:[ \t]*(.+?)[ \t]*\r?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));
            if (basePaths.Count != 1) throw new InvalidDataException("The original SDK preflight has no unique effective SDK base path.");
            string actualBase = RetainedWindowsPath.RequireCanonicalPath(basePaths[0].Groups[1].Value.TrimEnd('\\', '/'), false);
            string selectedBase = Path.Combine(Path.GetDirectoryName(DotNet)!, "sdk", SdkVersion);
            if (!string.Equals(actualBase, selectedBase, StringComparison.OrdinalIgnoreCase) ||
                !toolNames.Contains(Path.Combine(selectedBase, "dotnet.dll")) ||
                !toolNames.Contains(Path.Combine(selectedBase, "dotnet.runtimeconfig.json")))
                throw new InvalidDataException("The actual normal SDK selection differs from the retained selected SDK files.");
            var host = System.Text.RegularExpressions.Regex.Match(report,
                @"(?m)^Host:[ \t]*\r?\n[ \t]*Version:[ \t]*(\d+\.\d+\.\d+)[ \t]*\r?$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!host.Success) throw new InvalidDataException("The normal hostfxr version is absent from the original SDK preflight.");
            var fxr = VersionRoots(Path.Combine(Path.GetDirectoryName(DotNet)!, "host", "fxr"),
                name => Version.TryParse(name, out _), requireEveryDirectory: true);
            Version highest = fxr.Select(x => Version.Parse(Path.GetFileName(x))).Max()!;
            if (!Version.Parse(host.Groups[1].Value).Equals(highest) ||
                !toolNames.Contains(Path.Combine(Path.GetDirectoryName(DotNet)!, "host", "fxr", highest.ToString(), "hostfxr.dll")))
                throw new InvalidDataException("The actual normal hostfxr choice differs from the retained resolver frontier.");
            RequireHeld();
        }
    }
    internal void CopyProductFile(string source, string destination) =>
        CopyProductFiles([source], [destination]);

    // The complete fixed merge is admitted before its first product write.
    // Source owners and their namespace ancestors remain held through one
    // synchronous batch; no caller-provided success receipt can seal it.
    internal void CopyProductFiles(IReadOnlyList<string> sources, IReadOnlyList<string> destinations)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(destinations);
        if (sources.Count is < 1 or > 16000 || sources.Count != destinations.Count)
            throw new InvalidDataException("The product copy plan is empty, mismatched or exceeds its fixed bound.");
        lock (gate) {
            RequireHeld();
            var expectedProductNames = EnumerateFiles(Product, false).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var plan = new List<ProductCopyPlan>(sources.Count);
            var plannedDestinations = new Dictionary<string, (long Bytes, string Sha)>(StringComparer.OrdinalIgnoreCase);
            var requestedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new (string Source, string Destination, string Parent, string[] ParentSegments)[sources.Count];
            for (int index = 0; index < sources.Count; ++index) {
                string source = RetainedWindowsPath.RequireCanonicalPath(sources[index], false);
                string destination = RetainedWindowsPath.RequireCanonicalPath(destinations[index], false);
                if (!source.StartsWith(Root + '\\', StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A product copy source escaped the held product root.");
                if (!destination.StartsWith(Product + '\\', StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A product copy destination escaped the owned output.");
                string parent = Path.GetDirectoryName(destination)!;
                string[] parentSegments = directoryNames.Contains(parent) ? [] :
                    ChildSegments(Path.GetRelativePath(Product, parent).Replace('\\', '/'));
                paths[index] = (source, destination, parent, parentSegments);
                requestedSources.Add(source);
            }
            var sourcePins = new Dictionary<string, (RetainedBuildInputs Selected, int Index, long Bytes, string Sha)>(
                requestedSources.Count, StringComparer.OrdinalIgnoreCase);
            void CollectRequested(RetainedBuildInputs cohort) {
                cohort.Use(rows => {
                    for (int i = 0; i < rows.Count; ++i)
                        if (requestedSources.Contains(rows[i].Path))
                            sourcePins.TryAdd(rows[i].Path, (cohort, i, rows[i].Bytes, rows[i].Sha256));
                });
            }
            // Completed role outputs take precedence over the original Source
            // cohort, matching the original single-file owner selection.
            foreach (var output in outputs) CollectRequested(output.Files);
            CollectRequested(files);
            foreach (var path in paths) {
                string source = path.Source, destination = path.Destination;
                if (!sourcePins.TryGetValue(source, out var pin))
                    throw new InvalidDataException("A product copy source is not a retained file object.");
                RetainedBuildInputs? expectedOwner = null;
                foreach (var output in outputs)
                    if (source.StartsWith(output.Root + '\\', StringComparison.OrdinalIgnoreCase)) {
                        expectedOwner = output.Files; break;
                    }
                expectedOwner ??= files;
                if (!ReferenceEquals(pin.Selected, expectedOwner))
                    throw new InvalidDataException("A product copy source is not in its original selected held cohort.");
                long expectedBytes = pin.Bytes; string expectedSha = pin.Sha;
                if (plannedDestinations.TryGetValue(destination, out var priorPlan)) {
                    if (priorPlan.Bytes != expectedBytes || priorPlan.Sha != expectedSha)
                        throw new InvalidDataException("Two product roles disagree on a shared copied file.");
                } else plannedDestinations.Add(destination, (expectedBytes, expectedSha));
                if (copiedNames.Contains(destination)) {
                    var priorCopy = copied.First(x => string.Equals(x.Path, destination, StringComparison.OrdinalIgnoreCase));
                    if (priorCopy.Bytes != expectedBytes || priorCopy.Sha != expectedSha)
                        throw new InvalidDataException("Two product roles disagree on a shared copied file.");
                } else if (File.Exists(destination) || Directory.Exists(destination))
                    throw new IOException("A product copy destination already exists outside the owned copied cohort.");
                plan.Add(new(source, destination, path.Parent, path.ParentSegments,
                    pin.Selected, pin.Index, expectedBytes, expectedSha));
            }
            int newDestinations = plannedDestinations.Keys.Count(path => !copiedNames.Contains(path));
            if (copied.Count + newDestinations > 16000)
                throw new InvalidDataException("The exact copied-file cohort exceeds its fixed bound.");
            RequireNoPlannedFileParents(Product, plannedDestinations.Keys);
            // Resolve every not-yet-held parent before the first file write.
            // A competing birth later still fails the exclusive directory create.
            var checkedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in plan) {
                string parent = Product;
                foreach (var segment in item.ParentSegments) {
                    parent = Path.Combine(parent, segment);
                    if (directoryNames.Contains(parent) || !checkedParents.Add(parent)) continue;
                    try { File.GetAttributes(parent); }
                    catch (FileNotFoundException) { continue; }
                    catch (DirectoryNotFoundException) { continue; }
                    throw new IOException("A product copy parent already exists outside the held directory cohort.");
                }
            }
            foreach (var destination in plannedDestinations.Keys) expectedProductNames.Add(destination);
            copied.EnsureCapacity(copied.Count + newDestinations);
            copiedNames.EnsureCapacity(copiedNames.Count + newDestinations);
            foreach (var item in plan) {
                if (!directoryNames.Contains(item.Parent))
                    CreateChildUnderHeld(Product, item.ParentSegments);
                CopyOneProductFileUnderHeld(item);
            }
            // The batch cannot succeed until the same held source, tools,
            // restore cohort, outputs and every copied native leaf are current.
            if (!EnumerateFiles(Product, false).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expectedProductNames))
                throw new IOException("The product copy batch gained or lost an unadmitted file.");
            RequireHeld();
        }
    }

    private static void RequireNoPlannedFileParents(string productRoot, IReadOnlyCollection<string> destinations)
    {
        var files = destinations.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var destination in files) {
            if (!destination.StartsWith(productRoot + '\\', StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A planned product copy destination escaped its root.");
            int depth = 0;
            for (string? parent = Path.GetDirectoryName(destination);
                 parent is not null && !string.Equals(parent, productRoot, StringComparison.OrdinalIgnoreCase);
                 parent = Path.GetDirectoryName(parent)) {
                if (++depth > 12 || files.Contains(parent))
                    throw new InvalidDataException("A product copy file is a planned parent of another file.");
            }
        }
    }

    private void CopyOneProductFileUnderHeld(ProductCopyPlan item)
    {
        item.Selected.WithBorrowedObjects((rows, _, handles) => {
            int at = item.SourceIndex;
            if (at < 0 || at >= rows.Count || !string.Equals(rows[at].Path, item.Source, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A product copy source is not the planned retained file object.");
            var expected = rows[at]; var held = handles[at];
            if (expected.Bytes != item.Bytes || expected.Sha256 != item.Sha)
                throw new IOException("A planned held copy source changed before its one write.");
            FileIdentity(held);
            if (RandomAccess.GetLength(held) != expected.Bytes || Hash(held, expected.Bytes) != expected.Sha256)
                throw new IOException("A product copy source changed before its one write.");
            if (copiedNames.Contains(item.Destination)) {
                var prior = copied.First(x => string.Equals(x.Path, item.Destination, StringComparison.OrdinalIgnoreCase));
                if (prior.Bytes != expected.Bytes || prior.Sha != expected.Sha256)
                    throw new InvalidDataException("Two product roles disagree on a shared copied file.");
                return;
            }
            FileStream? writer = null; SafeFileHandle? bridge = null; SafeFileHandle? strict = null;
            Exception? bodyFailure = null; var closeFailures = new List<Exception>(3);
            bool writerAttempted = false;
            try {
                writer = new FileStream(item.Destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                byte[] block = new byte[65536]; long offset = 0;
                while (offset < expected.Bytes) {
                    int n = RandomAccess.Read(held, block.AsSpan(0, (int)Math.Min(block.Length, expected.Bytes - offset)), offset);
                    if (n == 0) throw new EndOfStreamException();
                    writer.Write(block, 0, n); offset += n;
                }
                writer.Flush(true);
                if (writer.Length != expected.Bytes) throw new IOException("Product copy length differs from its retained source.");
                string writerId = FileIdentity(writer.SafeFileHandle);
                bridge = OpenMetadataBridge(item.Destination);
                RetainedWindowsPath.RequireKind(bridge, false);
                if (FileIdentity(bridge) != writerId) throw new IOException("Product copy metadata bridge differs from its original writer.");
                writerAttempted = true;
                try { writer.Dispose(); writer = null; }
                catch { uncertainCopyWriter = writer; copyUncertain = true; throw; }
                strict = RetainedWindowsPath.OpenRetainedEntry(item.Destination, 0x80000000);
                RetainedWindowsPath.RequireKind(strict, false);
                if (FileIdentity(strict) != writerId || RandomAccess.GetLength(strict) != expected.Bytes ||
                    Hash(strict, expected.Bytes) != expected.Sha256)
                    throw new IOException("Product copy strict reader is not the original source-derived file.");
                copied.Add((item.Destination, strict, expected.Bytes, expected.Sha256, writerId));
                strict = null;
                copiedNames.Add(item.Destination);
            } catch (Exception failure) {
                bodyFailure = failure;
                if (copied.Count != 0 && string.Equals(copied[^1].Path, item.Destination, StringComparison.OrdinalIgnoreCase) &&
                    !copiedNames.Contains(item.Destination)) copyUncertain = true;
            }
            finally {
                if (strict is not null) {
                    uncertainCopyStrict = strict;
                    try { strict.Dispose(); uncertainCopyStrict = null; }
                    catch (Exception failure) { copyUncertain = true; closeFailures.Add(failure); }
                }
                if (bridge is not null) {
                    uncertainCopyBridge = bridge;
                    try { bridge.Dispose(); uncertainCopyBridge = null; }
                    catch (Exception failure) { copyUncertain = true; closeFailures.Add(failure); }
                }
                if (writer is not null && !writerAttempted) {
                    uncertainCopyWriter = writer;
                    try { writer.Dispose(); uncertainCopyWriter = null; }
                    catch (Exception failure) { copyUncertain = true; closeFailures.Add(failure); }
                }
            }
            Throw(bodyFailure, closeFailures);
        });
    }
    internal string[] ListHeldFilesUnder(string root)
    {
        root = RetainedWindowsPath.RequireCanonicalPath(root, false);
        lock (gate) {
            RequireHeld();
            if (!root.StartsWith(Root + '\\', StringComparison.OrdinalIgnoreCase) &&
                !outputs.Any(x => root == x.Root || root.StartsWith(x.Root + '\\', StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A merge source is outside the exact admitted source and role outputs.");
            string[] names = EnumerateFiles(root, false).ToArray();
            var admitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            files.Use(rows => { foreach (var row in rows) admitted.Add(row.Path); });
            foreach (var output in outputs) output.Files.Use(rows => { foreach (var row in rows) admitted.Add(row.Path); });
            if (names.Length > 16000 || names.Any(name => !admitted.Contains(name)))
                throw new InvalidDataException("A merge source gained an unadmitted file.");
            return names;
        }
    }
    private static bool IsSignable(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".exe" or ".dll" or ".ps1" or ".psm1" or ".psd1";
    internal string[] PrepareSigningTransition()
    {
        lock (gate) {
            RequireHeld();
            if (signingAttempted || signing.Count != 0) throw new InvalidOperationException("The exact product has already entered signing.");
            string[] names = EnumerateFiles(Product, false).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length < 8 || names.Length > 16000 || copiedNames.Any(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("The complete product-to-sign inventory is missing a retained copy or exceeds its bound.");
            signingNames = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
            signing.EnsureCapacity(names.Length);
            string[] signableNames = names.Where(IsSignable).Select(x => Path.GetRelativePath(Product, x).Replace('\\', '/')).ToArray();
            foreach (var path in names) {
                SafeFileHandle? strict = null; SafeFileHandle? bridge = null;
                Exception? primary = null; var closeFailures = new List<Exception>(2);
                try {
                    strict = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
                    RetainedWindowsPath.RequireKind(strict, false);
                    string identity = FileIdentity(strict);
                    long bytes = RandomAccess.GetLength(strict);
                    string sha = Hash(strict, bytes);
                    bool signable = IsSignable(path);
                    SigningContent? content = signable ? DescribeSignable(path, strict) : null;
                    if (signable) {
                        bridge = OpenMetadataBridge(path);
                        if (FileIdentity(bridge) != identity) throw new IOException("A signer bridge did not retain the original product file.");
                    }
                    var entry = new SigningTransition { Path = path, Identity = identity, BeforeSha = sha,
                        BeforeBytes = bytes, Signable = signable, Handle = signable ? bridge! : strict!,
                        Content = content, Strict = !signable };
                    signing.Add(entry);
                    if (signable) {
                        bridge = null;
                        var original = strict; strict = null;
                        uncertainSigningStrict = original;
                        try { original!.Dispose(); uncertainSigningStrict = null; }
                        catch { signingCloseUncertain = true; throw; }
                    }
                    else strict = null;
                } catch (Exception failure) { primary = failure; }
                finally {
                    if (bridge is not null) {
                        uncertainSigningBridge = bridge;
                        try { bridge.Dispose(); uncertainSigningBridge = null; }
                        catch (Exception failure) { signingCloseUncertain = true; closeFailures.Add(failure); }
                    }
                    if (strict is not null) {
                        uncertainSigningStrict = strict;
                        try { strict.Dispose(); uncertainSigningStrict = null; }
                        catch (Exception failure) { signingCloseUncertain = true; closeFailures.Add(failure); }
                    }
                }
                Throw(primary, closeFailures);
            }
            // Every writable signer target now has a metadata holder with the
            // original native identity. Nonsignable members retain strict readers.
            var errors = new List<Exception>(copied.Count + 1);
            for (int i = copied.Count - 1; i >= 0; --i) Attempt(copied[i].Handle.Dispose, errors);
            if (errors.Count != 0) { signingCloseUncertain = true; throw new AggregateException(errors); }
            copied.Clear(); copiedNames.Clear();
            string nsis = Path.Combine(Product, "tools", "nsis", "3.12");
            int at = outputs.FindIndex(x => string.Equals(x.Root, nsis, StringComparison.OrdinalIgnoreCase));
            if (at < 0) throw new InvalidOperationException("The pinned NSIS distribution was not retained through signer transition.");
            try { outputs[at].Files.Dispose(); outputs.RemoveAt(at); }
            catch { signingCloseUncertain = true; throw; }
            if (!signingNames.SetEquals(EnumerateFiles(Product, false)))
                throw new IOException("The product membership changed before its one signing action.");
            RequireHeld();
            signingAttempted = true;
            return signableNames;
        }
    }
    internal void SealSigningTransition()
    {
        lock (gate) {
            if (!signingAttempted || signingSettled || signingCloseUncertain || signingNames is null)
                throw new InvalidOperationException("The one original signing transition is not active.");
            var now = EnumerateFiles(Product, false).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!signingNames.SetEquals(now)) throw new IOException("The signer added or removed an unadmitted product file.");
            foreach (var entry in signing) {
                if (!entry.Signable) {
                    if (FileIdentity(entry.Handle) != entry.Identity || RandomAccess.GetLength(entry.Handle) != entry.BeforeBytes ||
                        Hash(entry.Handle, entry.BeforeBytes) != entry.BeforeSha)
                        throw new IOException("Nonsignable product bytes changed during the one signer action.");
                    continue;
                }
                var strict = RetainedWindowsPath.OpenRetainedEntry(entry.Path, 0x80000000);
                uncertainSigningStrict = strict;
                if (FileIdentity(strict) != entry.Identity || FileIdentity(entry.Handle) != entry.Identity)
                    throw new IOException("A signed file is not the same original native object.");
                RequireSignatureOnlyDerivation(entry.Content!, strict);
                long bytes = RandomAccess.GetLength(strict);
                string sha = Hash(strict, bytes);
                if (sha == entry.BeforeSha) throw new IOException("An expected signed file did not change from its pre-sign bytes.");
                entry.Handle.Dispose();
                entry.Handle = strict; entry.Strict = true;
                entry.AfterBytes = bytes; entry.AfterSha = sha;
                uncertainSigningStrict = null;
            }
            RequireHeld();
            signingSettled = true;
        }
    }
    private void CreateChild(string basePath, string relative)
    {
        var segments = ChildSegments(relative);
        lock (gate) {
            RequireHeld();
            CreateChildUnderHeld(basePath, segments);
        }
    }
    private static string[] ChildSegments(string relative)
    {
        var segments = relative.Split('/');
        if (relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Length is < 1 or > 12 ||
            segments.Any(s => !System.Text.RegularExpressions.Regex.IsMatch(s, "^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$")))
            throw new InvalidDataException("Only a bounded product-owned child directory may be created.");
        return segments;
    }
    // A copy batch already owns the gate and a full entry check. Preserve the
    // same exclusive directory births without rehashing every input per child.
    private void CreateChildUnderHeld(string basePath, IReadOnlyList<string> segments)
    {
        string path = basePath;
        foreach (var segment in segments) {
            path = Path.Combine(path, segment);
            if (!directoryNames.Contains(path)) CreateDirectory(path);
        }
    }
    private void RetainParent(string child)
    {
        var pending = new Stack<string>();
        for (string? p = Path.GetDirectoryName(child); p is not null; p = Path.GetDirectoryName(p)) pending.Push(p);
        while (pending.TryPop(out var p)) if (!directoryNames.Contains(p)) AddDirectory(RetainedWindowsPath.OpenDirectory(p), p);
    }
    private void AddDirectory(SafeFileHandle acquired, string name)
    {
        try { directories.Add(acquired); directoryNames.Add(name); }
        catch (Exception primary) { try { acquired.Dispose(); } catch (Exception later) { throw new AggregateException(primary, later); } throw; }
    }
    private void CreateDirectory(string path)
    {
        RetainParent(path);
        if (!CreateDirectoryW(path, 0)) throw new IOException("Exclusive output directory birth failed; an existing or competing object is never adopted.", new Win32Exception(Marshal.GetLastWin32Error()));
        AddDirectory(RetainedWindowsPath.OpenDirectory(path), path);
    }
    internal void CapturePublished(string role)
    {
        if (!Roles.Contains(role, StringComparer.Ordinal)) throw new InvalidDataException("Unknown full-eight role.");
        lock (gate) {
            RequireHeld();
            string path = Path.Combine(Work, "publishes", role);
            string[] names = EnumerateFiles(path, skipBuildOutputs: false).ToArray();
            if (names.Length == 0) throw new InvalidDataException("A successful publish has no output files.");
            var captured = RetainedBuildInputs.Open(names);
            try { outputs.Add((path, captured, names)); } catch (Exception primary) { try { captured.Dispose(); } catch (Exception later) { throw new AggregateException(primary, later); } throw; }
        }
    }
    internal void CaptureNsisDistribution()
    {
        lock (gate) {
            RequireHeld();
            string root = Path.Combine(Product, "tools", "nsis", "3.12");
            string[] names = EnumerateFiles(root, false).ToArray();
            if (names.Length < 2 || !names.Contains(Path.Combine(root, "Bin", "makensis.exe"), StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("The fixed extracted NSIS compiler is absent.");
            var held = RetainedBuildInputs.Open(names);
            try { outputs.Add((root, held, names)); }
            catch (Exception primary) {
                try { held.Dispose(); } catch (Exception later) { throw new AggregateException(primary, later); }
                throw;
            }
        }
    }
    internal void CaptureFinalProduct()
    {
        lock (gate) {
            RequireHeld();
            string[] names = EnumerateFiles(Product, false).ToArray();
            if (names.Length < 8 || names.Length > 16000) throw new InvalidDataException("The final product file inventory is outside the fixed bound.");
            var captured = RetainedBuildInputs.Open(names);
            try { outputs.Add((Product, captured, names)); }
            catch (Exception primary) {
                try { captured.Dispose(); } catch (Exception later) { throw new AggregateException(primary, later); }
                throw;
            }
            RequireHeld();
        }
    }
    public void RequireHeld()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (copyUncertain) throw new IOException("An original copy resource has an uncertain close and must remain held in this foreground host.");
            if (restoreUncertain) throw new IOException("An original restore input close is uncertain and must remain held.");
            if (signingCloseUncertain) throw new IOException("A signing transition close is uncertain and must remain held.");
            if (!SelectedSourceFiles(Root).SetEquals(sourceNames) ||
                !SelectedToolFiles(Path.GetDirectoryName(DotNet)!, SdkVersion, RuntimeVersion, PackVersion).SetEquals(toolNames))
                throw new IOException("The selected source or SDK namespace changed after admission.");
            files.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; ++i)
                    if (RandomAccess.GetLength(handles[i]) != rows[i].Bytes || Hash(handles[i], rows[i].Bytes) != rows[i].Sha256)
                        throw new IOException("A source or tool object is no longer current.");
                for (int i = 0; i < rows.Count; ++i) {
                    if (string.Equals(rows[i].Path, consoleHost.Path, StringComparison.OrdinalIgnoreCase))
                        RequireConsoleHostCurrent(handles[i], rows[i].Path, consoleHost, toolNames.Contains(rows[i].Path));
                    else FileIdentity(handles[i]);
                }
            });
            // Keep the exact System32 name joined to the retained two-link OS object.
            // Ordinary sources, SDK files, restore files and outputs still require one link.
            using (var namedConsole = RetainedWindowsPath.OpenRetainedEntry(consoleHost.Path, 0x80000000))
                RequireConsoleHostCurrent(namedConsole, consoleHost.Path, consoleHost, toolNames.Contains(consoleHost.Path));
            restoreFiles?.WithBorrowedObjects((rows, _, handles) => {
                for (int i = 0; i < rows.Count; ++i) {
                    if (RandomAccess.GetLength(handles[i]) != rows[i].Bytes || Hash(handles[i], rows[i].Bytes) != rows[i].Sha256)
                        throw new IOException("A retained restore asset or private package cache file changed before publish settled.");
                    FileIdentity(handles[i]);
                }
            });
            if (restoreNames is not null) {
                var actualAssets = EnumerateFiles(Path.Combine(Work, "artifacts"), false)
                    .Where(path => Path.GetFileName(path) == "project.assets.json" ||
                        path.EndsWith(".nuget.g.props", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".nuget.g.targets", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".nuget.cache", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".packagespec.json", StringComparison.OrdinalIgnoreCase));
                var actual = actualAssets.Concat(EnumerateFiles(Path.Combine(Work, "packages"), false))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!restoreNames.SetEquals(actual)) throw new IOException("The locked restore assets or private package-cache membership changed before publish settled.");
            }
            foreach (var h in directories) RetainedWindowsPath.RequireKind(h, true);
            foreach (var copy in copied) {
                if (FileIdentity(copy.Handle) != copy.Identity || RandomAccess.GetLength(copy.Handle) != copy.Bytes ||
                    Hash(copy.Handle, copy.Bytes) != copy.Sha) throw new IOException("A retained product copy changed.");
                using var current = RetainedWindowsPath.OpenRetainedEntry(copy.Path, 0x80000000);
                if (FileIdentity(current) != copy.Identity) throw new IOException("A product copy name no longer selects its retained native file.");
            }
            if (signingAttempted && !signingSettled && signingNames is not null &&
                !signingNames.SetEquals(EnumerateFiles(Product, false)))
                throw new IOException("The one-attempt signer changed the selected product membership.");
            foreach (var entry in signing) {
                if (FileIdentity(entry.Handle) != entry.Identity) throw new IOException("A signer transition lost its original native object.");
                if (entry.Strict && (RandomAccess.GetLength(entry.Handle) != (entry.Signable ? entry.AfterBytes : entry.BeforeBytes) ||
                    Hash(entry.Handle, entry.Signable ? entry.AfterBytes : entry.BeforeBytes) !=
                    (entry.Signable ? entry.AfterSha : entry.BeforeSha)))
                    throw new IOException("A strict signer transition changed its retained bytes.");
            }
            foreach (var output in outputs) {
                if (!EnumerateFiles(output.Root, false).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(output.Names)) throw new IOException("A captured publish directory gained or lost a file.");
                output.Files.WithBorrowedObjects((rows, _, handles) => {
                    for (int i = 0; i < rows.Count; ++i)
                        if (RandomAccess.GetLength(handles[i]) != rows[i].Bytes || Hash(handles[i], rows[i].Bytes) != rows[i].Sha256)
                            throw new IOException("A captured publish file changed.");
                    for (int i = 0; i < rows.Count; ++i) FileIdentity(handles[i]);
                });
            }
        }
    }
    public void Dispose()
    {
        lock (gate) {
            if (disposed) return;
            if (copyUncertain) throw new IOException("Uncertain original copy resources cannot be released or retried.");
            if (restoreUncertain) throw new IOException("Uncertain original restore resources cannot be released or retried.");
            if (signingCloseUncertain || signingAttempted && !signingSettled)
                throw new IOException("An uncertain original signing attempt cannot release native custody.");
            if (owner is not null) throw new InvalidOperationException("The original build owner still owns the inputs.");
            var errors = new List<Exception>(outputs.Count + directories.Count + copied.Count + signing.Count + 2);
            disposed = true;
            for (int i = outputs.Count - 1; i >= 0; --i) Attempt(outputs[i].Files.Dispose, errors);
            for (int i = signing.Count - 1; i >= 0; --i) Attempt(signing[i].Handle.Dispose, errors);
            if (restoreFiles is not null) Attempt(restoreFiles.Dispose, errors);
            for (int i = copied.Count - 1; i >= 0; --i) Attempt(copied[i].Handle.Dispose, errors);
            Attempt(files.Dispose, errors);
            for (int i = directories.Count - 1; i >= 0; --i) Attempt(directories[i].Dispose, errors);
            Throw(null, errors);
        }
    }
    private static Dictionary<string, (long Bytes, string Sha)> Rows(JsonElement array, string root, bool relative, bool allowEmptyTool = false)
    {
        if (array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Input rows must be an array.");
        var result = new Dictionary<string, (long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array.EnumerateArray()) {
            if (result.Count >= 20000) throw new InvalidDataException("Input rows exceed the fixed bound.");
            Keys(item, "path", "bytes", "sha256");
            string name = item.GetProperty("path").GetString() ?? "";
            if (relative && (name.Contains('\\') || name.StartsWith('/') || name.Split('/').Any(x => x is "" or "." or ".."))) throw new InvalidDataException("Source path is not a fixed relative name.");
            string path = RetainedWindowsPath.RequireCanonicalPath(relative ? Path.Combine(root, name.Replace('/', '\\')) : name, false);
            long bytes = item.GetProperty("bytes").GetInt64(); string sha = item.GetProperty("sha256").GetString() ?? "";
            if (bytes < 0 || (bytes == 0 && (!allowEmptyTool || sha != "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")) ||
                !IsDigest(sha) || !result.TryAdd(path, (bytes, sha)))
                throw new InvalidDataException("Input row is empty, duplicate or unpinned.");
        }
        return result;
    }
    private static HashSet<string> SelectedSourceFiles(string root)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in RootFiles) set.Add(Path.Combine(root, file));
        foreach (var tree in SourceTrees) foreach (var file in EnumerateFiles(Path.Combine(root, tree.Replace('/', '\\')), false, sourceTree: tree)) {
            if (!set.Add(file)) throw new InvalidDataException("Selected source path duplicated.");
            if (set.Count > 16000) throw new InvalidDataException("Source cohort exceeds the fixed file bound.");
        }
        foreach (var role in new[] { "PegasusCortex.Launcher", "PegasusCortex.App", "Pegasus.AgentOps.Tray", "Pegasus.AgentOps.Service", "Pegasus.AgentOps.ProcessHost", "Pegasus.AgentOps.UiHost", "pao", "PegasusCortex.Setup" })
            if (!set.Contains(Path.Combine(root, "src", role, role + ".csproj"))) throw new InvalidDataException("One of the exact eight projects is absent.");
        return set;
    }
    private static HashSet<string> SelectedToolFiles(string dotnetRoot, string sdk, string runtime, string pack)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            Path.Combine(dotnetRoot, "dotnet.exe"),
            RequiredConsoleHostPath(Environment.Is64BitProcess, Environment.SystemDirectory)
        };
        var sdkRoots = VersionRoots(Path.Combine(dotnetRoot, "sdk"), name =>
            System.Text.RegularExpressions.Regex.IsMatch(name, @"^10\.0\.4\d\d$") && int.Parse(name[5..]) >= 400);
        if (!sdkRoots.Any(path => string.Equals(Path.GetFileName(path), sdk, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The selected global.json SDK patch is absent from the closed normal resolver frontier.");
        var fxrRoots = VersionRoots(Path.Combine(dotnetRoot, "host", "fxr"),
            name => Version.TryParse(name, out _), requireEveryDirectory: true);
        var roots = new List<string>(sdkRoots.Count + fxrRoots.Count + 16);
        roots.AddRange(sdkRoots); roots.AddRange(fxrRoots);
        foreach (var family in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App", "Microsoft.WindowsDesktop.App" }) {
            var choices = VersionRoots(Path.Combine(dotnetRoot, "shared", family), name =>
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^10\.0\.\d{1,3}$"));
            if (!choices.Any(path => string.Equals(Path.GetFileName(path), runtime, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The selected normal framework patch is absent from its resolver frontier.");
            roots.AddRange(choices);
        }
        foreach (var family in new[] { "Microsoft.NETCore.App.Ref", "Microsoft.AspNetCore.App.Ref", "Microsoft.WindowsDesktop.App.Ref",
            "Microsoft.NETCore.App.Host.win-x64", "Microsoft.NETCore.App.Runtime.win-x64",
            "Microsoft.AspNetCore.App.Runtime.win-x64", "Microsoft.WindowsDesktop.App.Runtime.win-x64" }) {
            string packRoot = Path.Combine(dotnetRoot, "packs", family);
            bool optionalRuntime = IsOptionalRuntimePackFamily(family);
            if (optionalRuntime && OptionalRuntimePackAbsent(packRoot)) continue;
            var choices = VersionRoots(packRoot, name =>
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^10\.0\.\d{1,3}$"));
            if (!optionalRuntime && !choices.Any(path => string.Equals(Path.GetFileName(path), pack, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The selected reference or apphost pack patch is absent from its resolver frontier.");
            roots.AddRange(choices);
        }
        foreach (var root in roots) foreach (var file in EnumerateFiles(root, false)) {
            if (!set.Add(file) || set.Count > 16000)
                throw new InvalidDataException("The complete eligible SDK, host, framework and pack frontier is duplicate or exceeds its bound.");
        }
        return set;
    }
    // The normal 64-bit process's System32 console host is one fixed platform
    // input, never a wildcard over the OS directory or a product output.
    private static string RequiredConsoleHostPath(bool is64BitProcess, string systemDirectory)
    {
        if (!is64BitProcess) throw new InvalidDataException("A 64-bit system console host is required.");
        string systemRoot = RetainedWindowsPath.RequireCanonicalPath(systemDirectory, false);
        if (!string.Equals(Path.GetFileName(systemRoot), "System32", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The system console host must resolve through System32.");
        return RetainedWindowsPath.RequireCanonicalPath(Path.Combine(systemRoot, "conhost.exe"), false);
    }
    private static bool IsOptionalRuntimePackFamily(string family) => family is
        "Microsoft.NETCore.App.Runtime.win-x64" or "Microsoft.AspNetCore.App.Runtime.win-x64" or
        "Microsoft.WindowsDesktop.App.Runtime.win-x64";
    private static bool OptionalRuntimePackAbsent(string root)
    {
        SafeFileHandle held;
        try { held = RetainedWindowsPath.OpenDirectory(root); }
        catch (IOException failure) when (failure.InnerException is Win32Exception win &&
            (win.NativeErrorCode is 2 or 3)) {
            // A missing installed runtime pack is supplied, if required, only by a later successful
            // locked restore whose exact owned assets and package cache stay held through publish.
            return true;
        }
        using (held) return false;
    }
    private static List<string> VersionRoots(string root, Func<string, bool> eligible, bool requireEveryDirectory = false)
    {
        root = RetainedWindowsPath.RequireCanonicalPath(root, false);
        var directory = new DirectoryInfo(root);
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("A normal SDK resolver root is absent or redirected.");
        var result = new List<string>(32); int inspected = 0;
        foreach (var member in directory.EnumerateFileSystemInfos()) {
            if (++inspected > 128 || member.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("A normal SDK resolver namespace is too large or redirected.");
            if (member is DirectoryInfo) {
                if (!eligible(member.Name)) {
                    if (requireEveryDirectory) throw new InvalidDataException("An installed hostfxr version has an unsupported resolver name.");
                    continue;
                }
                if (result.Count >= 32) throw new InvalidDataException("A normal SDK resolver family exceeds its fixed version bound.");
                result.Add(RetainedWindowsPath.RequireCanonicalPath(member.FullName, false));
            }
        }
        if (result.Count == 0) throw new InvalidDataException("A required normal SDK resolver family has no eligible installed version.");
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }
    private static bool SkipSourceDirectory(string tree, string relativeParent, string name)
    {
        if ((tree is "src" or "tools" or "integrations") &&
            (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase))) return true;
        return tree == "integrations" &&
            string.Equals(relativeParent, "file-cortex-v2/reference-instance", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(name, ".cortex", StringComparison.OrdinalIgnoreCase);
    }
    private static IEnumerable<string> EnumerateFiles(string root, bool skipBuildOutputs, string? sourceTree = null)
    {
        var pending = new Stack<string>(); pending.Push(RetainedWindowsPath.RequireCanonicalPath(root, false)); int seen = 0;
        while (pending.Count != 0) {
            var directory = pending.Pop(); var info = new DirectoryInfo(directory);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("A selected input directory is missing or redirected.");
            string? sourceParent = sourceTree is null ? null : Path.GetRelativePath(root, directory).Replace('\\', '/');
            foreach (var item in info.EnumerateFileSystemInfos()) {
                if (++seen > 20000) throw new InvalidDataException("Selected tree enumeration exceeds its bound.");
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Selected input tree contains a reparse point.");
                if (item is DirectoryInfo) {
                    if ((skipBuildOutputs && (item.Name is "bin" or "obj")) ||
                        (sourceParent is not null && SkipSourceDirectory(sourceTree!, sourceParent, item.Name))) continue;
                    if (pending.Count >= 20000) throw new InvalidDataException("Selected directory queue exceeds its bound.");
                    pending.Push(item.FullName);
                } else if (item is FileInfo) yield return RetainedWindowsPath.RequireCanonicalPath(item.FullName, false);
                else throw new InvalidDataException("Selected tree contains an unsupported object.");
            }
        }
    }
    private readonly record struct PeSignatureLayout(long Bytes, long BodyBytes, long ChecksumAt, long SecurityAt,
        uint CertificateAt, uint CertificateBytes);
    private static SigningContent DescribeSignable(string path, SafeFileHandle handle)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll") {
            var layout = ReadPeSignatureLayout(handle);
            return new(true, layout.BodyBytes, HashPeBody(handle, layout.BodyBytes, layout.ChecksumAt, layout.SecurityAt),
                layout.ChecksumAt, layout.SecurityAt, 0, false, layout.CertificateBytes != 0);
        }
        byte[] bytes = ReadScriptBytes(handle);
        return ParseScriptSignature(bytes);
    }
    private static void RequireSignatureOnlyDerivation(SigningContent before, SafeFileHandle signed)
    {
        if (before.Pe) {
            var after = ReadPeSignatureLayout(signed);
            long certificateAt = checked((before.BodyBytes + 7) & ~7L);
            if (after.CertificateBytes == 0 || after.CertificateAt != certificateAt ||
                after.ChecksumAt != before.ChecksumAt || after.SecurityAt != before.SecurityAt ||
                after.BodyBytes != certificateAt ||
                HashPeBody(signed, before.BodyBytes, after.ChecksumAt, after.SecurityAt) != before.BodySha)
                throw new InvalidDataException("PE signing changed an original nonsignature byte or certificate layout.");
            for (long p = before.BodyBytes; p < certificateAt; ++p)
                if (ReadAt(signed, p, 1)[0] != 0) throw new InvalidDataException("PE certificate alignment contains changed data.");
            return;
        }
        byte[] bytes = ReadScriptBytes(signed);
        var afterScript = ParseScriptSignature(bytes);
        if (!afterScript.PreviouslySigned || afterScript.Encoding != before.Encoding ||
            afterScript.BodyBytes < before.BodyBytes || afterScript.BodyBytes > before.BodyBytes + 4 ||
            Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, checked((int)before.BodyBytes)))) != before.BodySha)
            throw new InvalidDataException("PowerShell signing changed the original encoded script body.");
        int insertion = checked((int)(afterScript.BodyBytes - before.BodyBytes));
        if (insertion == 0) return;
        if (before.EndsLine) throw new InvalidDataException("A signed script inserted an unneeded line break.");
        var encoding = ScriptEncoding(before.Encoding);
        byte[] lf = encoding.GetBytes("\n"), crlf = encoding.GetBytes("\r\n");
        var inserted = bytes.AsSpan(checked((int)before.BodyBytes), insertion);
        if (!inserted.SequenceEqual(lf) && !inserted.SequenceEqual(crlf))
            throw new InvalidDataException("A signed script inserted bytes other than one line break.");
    }
    private static PeSignatureLayout ReadPeSignatureLayout(SafeFileHandle handle)
    {
        long length = RandomAccess.GetLength(handle);
        if (length is < 128 or > 1024L * 1024 * 1024) throw new InvalidDataException("A PE signer input exceeds its fixed byte bound.");
        var dos = ReadAt(handle, 0, 64);
        if (BinaryPrimitives.ReadUInt16LittleEndian(dos) != 0x5a4d) throw new InvalidDataException("A signable image has no DOS header.");
        long pe = BinaryPrimitives.ReadUInt32LittleEndian(dos.AsSpan(60));
        if (pe < 64 || pe > length - 24) throw new InvalidDataException("A signable image has an invalid PE offset.");
        var coff = ReadAt(handle, pe, 24);
        if (BinaryPrimitives.ReadUInt32LittleEndian(coff) != 0x00004550) throw new InvalidDataException("A signable image has no PE header.");
        int sections = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(6));
        int optionalBytes = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(20));
        if (sections is < 1 or > 96 || optionalBytes is < 144 or > 512)
            throw new InvalidDataException("A signable image has invalid section or optional-header counts.");
        long optionalAt = checked(pe + 24), sectionAt = checked(optionalAt + optionalBytes);
        if (sectionAt > length - sections * 40L) throw new InvalidDataException("A PE section table is truncated.");
        var optional = ReadAt(handle, optionalAt, optionalBytes);
        int directory = BinaryPrimitives.ReadUInt16LittleEndian(optional) switch {
            0x10b => 96, 0x20b => 112, _ => throw new InvalidDataException("Unsupported PE signing layout.") };
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directory - 4));
        if (count is < 5 or > 16 || checked(directory + count * 8) > optionalBytes)
            throw new InvalidDataException("A PE security directory is outside the optional header.");
        long checksumAt = checked(optionalAt + 64), securityAt = checked(optionalAt + directory + 32);
        uint certificateAt = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directory + 32));
        uint certificateBytes = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directory + 36));
        long body = certificateBytes == 0 ? length : certificateAt;
        uint headers = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(60));
        if (headers < checked(sectionAt + sections * 40L) || headers > body ||
            checksumAt + 4 > body || securityAt + 8 > body || checksumAt + 4 > securityAt)
            throw new InvalidDataException("A PE signing field or header escaped the original body.");
        var rawRanges = new List<(long At, long End)>(sections);
        for (int i = 0; i < sections; ++i) {
            var section = ReadAt(handle, checked(sectionAt + i * 40L), 40);
            long rawAt = BinaryPrimitives.ReadUInt32LittleEndian(section.AsSpan(20));
            long rawBytes = BinaryPrimitives.ReadUInt32LittleEndian(section.AsSpan(16));
            if (rawBytes != 0) {
                long end = checked(rawAt + rawBytes);
                if (rawAt < headers || end > body || rawRanges.Any(x => rawAt < x.End && x.At < end))
                    throw new InvalidDataException("A PE section overlaps another section or the certificate tail.");
                rawRanges.Add((rawAt, end));
            }
        }
        if (certificateBytes == 0) {
            if (certificateAt != 0) throw new InvalidDataException("A PE certificate has an incomplete directory entry.");
        } else {
            if (certificateAt < headers || (certificateAt & 7) != 0 || certificateBytes is < 8 or > 16 * 1024 * 1024 ||
                (certificateBytes & 7) != 0 || checked((long)certificateAt + certificateBytes) != length)
                throw new InvalidDataException("A PE certificate is not one bounded aligned EOF tail.");
            long cursor = certificateAt; int entries = 0;
            while (cursor < length) {
                if (++entries > 32 || cursor > length - 8)
                    throw new InvalidDataException("A PE certificate table has too many or truncated entries.");
                var header = ReadAt(handle, cursor, 8);
                uint declared = BinaryPrimitives.ReadUInt32LittleEndian(header);
                long next = checked(cursor + ((declared + 7L) & ~7L));
                if (declared < 8 || next > length ||
                    BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != 0x200 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6)) != 2)
                    throw new InvalidDataException("A PE WIN_CERTIFICATE entry is unsupported.");
                for (long p = checked(cursor + declared); p < next; ++p)
                    if (ReadAt(handle, p, 1)[0] != 0) throw new InvalidDataException("PE certificate padding is nonzero.");
                cursor = next;
            }
            if (cursor != length) throw new InvalidDataException("A PE certificate table has an incomplete EOF tail.");
        }
        return new(length, body, checksumAt, securityAt, certificateAt, certificateBytes);
    }
    private static string HashPeBody(SafeFileHandle handle, long bytes, long checksumAt, long securityAt)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        for (long at = 0; at < bytes;) {
            int n = (int)Math.Min(buffer.Length, bytes - at), read = 0;
            while (read < n) { int got = RandomAccess.Read(handle, buffer.AsSpan(read, n - read), at + read); if (got == 0) throw new EndOfStreamException(); read += got; }
            int cursor = 0;
            foreach (var hole in new[] { (At: checksumAt, Size: 4), (At: securityAt, Size: 8) }) {
                int start = (int)Math.Clamp(hole.At - at, 0, n);
                int end = (int)Math.Clamp(hole.At + hole.Size - at, 0, n);
                if (start > cursor) hash.AppendData(buffer.AsSpan(cursor, start - cursor));
                if (end > cursor) cursor = end;
            }
            if (cursor < n) hash.AppendData(buffer.AsSpan(cursor, n - cursor));
            at += n;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    private static byte[] ReadScriptBytes(SafeFileHandle handle)
    {
        long n = RandomAccess.GetLength(handle);
        if (n is < 1 or > 16 * 1024 * 1024) throw new InvalidDataException("A PowerShell signing input exceeds its fixed byte bound.");
        return ReadAt(handle, 0, checked((int)n));
    }
    private static Encoding ScriptEncoding(int kind) => kind switch {
        0 or 1 => new UTF8Encoding(false, true),
        2 => new UnicodeEncoding(false, true, true),
        3 => new UnicodeEncoding(true, true, true),
        _ => throw new InvalidDataException("Unsupported script encoding.") };
    private static SigningContent ParseScriptSignature(byte[] bytes)
    {
        int kind = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 1 :
            bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }) ? 2 :
            bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff }) ? 3 : 0;
        int bom = kind == 1 ? 3 : kind is 2 or 3 ? 2 : 0;
        var encoding = ScriptEncoding(kind);
        string text = encoding.GetString(bytes, bom, bytes.Length - bom);
        if (!encoding.GetBytes(text).AsSpan().SequenceEqual(bytes.AsSpan(bom)))
            throw new InvalidDataException("A signed script encoding is not byte-stable.");
        const string begin = "# SIG # Begin signature block", end = "# SIG # End signature block";
        int marker = text.IndexOf(begin, StringComparison.Ordinal);
        if (marker < 0) {
            if (text.Contains(end, StringComparison.Ordinal)) throw new InvalidDataException("A script has an orphan signature marker.");
            return new(false, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), 0, 0, kind,
                text.EndsWith('\n') || text.EndsWith('\r'), false);
        }
        if (marker != 0 && text[marker - 1] != '\n' || text.IndexOf(begin, marker + begin.Length, StringComparison.Ordinal) >= 0 ||
            text.IndexOf(end, StringComparison.Ordinal) != text.LastIndexOf(end, StringComparison.Ordinal))
            throw new InvalidDataException("A script signature block is ambiguous.");
        string suffix = text[marker..];
        if (suffix.Length > 1024 * 1024 || !System.Text.RegularExpressions.Regex.IsMatch(suffix,
            @"\A# SIG # Begin signature block\r?\n(?:# [A-Za-z0-9+/= ]{1,120}\r?\n){1,8192}# SIG # End signature block(?:\r?\n)?\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new InvalidDataException("A script signature is not one bounded EOF comment block.");
        int bodyBytes = checked(bom + encoding.GetByteCount(text.AsSpan(0, marker)));
        return new(false, bodyBytes, Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, bodyBytes))),
            0, 0, kind, marker != 0 && (text[marker - 1] == '\n' || text[marker - 1] == '\r'), true);
    }
    private static byte[] ReadAt(SafeFileHandle handle, long offset, int n)
    {
        byte[] bytes = new byte[n]; int at = 0;
        while (at < n) { int read = RandomAccess.Read(handle, bytes.AsSpan(at), checked(offset + at)); if (read == 0) throw new EndOfStreamException(); at += read; }
        return bytes;
    }
    private static byte[] ReadExact(SafeFileHandle handle, int n) => ReadAt(handle, 0, n);
    private static string Hash(SafeFileHandle handle, long length) { using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[65536]; long at = 0; while (at < length) { int read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length-at)), at); if (read == 0) throw new EndOfStreamException(); sha.AppendData(buffer,0,read); at += read; } return Convert.ToHexStringLower(sha.GetHashAndReset()); }
    private static bool IsDigest(string? value) => value is not null && value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Keys(JsonElement value, params string[] keys) { if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Input object expected."); var actual = value.EnumerateObject().Select(p => p.Name).ToArray(); if (actual.Length != keys.Length || !actual.ToHashSet(StringComparer.Ordinal).SetEquals(keys)) throw new InvalidDataException("Input object has missing, extra or duplicate fields."); }
    private static void Attempt(Action action, List<Exception> errors) { try { action(); } catch (Exception error) { errors.Add(error); } }
    private static void Throw(Exception? primary, List<Exception> errors) { if (primary is not null && errors.Count != 0) throw new AggregateException(new[] { primary }.Concat(errors)); if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw(); if (errors.Count != 0) throw new AggregateException(errors); }
    [StructLayout(LayoutKind.Sequential)] private struct ByHandle { internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [StructLayout(LayoutKind.Sequential)] private struct FileId { internal ulong Volume, Low, High; }
    private static (string Identity, uint Links, uint Attributes) ReadNativeFileIdentity(SafeFileHandle h)
    {
        if (h.IsClosed || h.IsInvalid || !GetFileInformationByHandle(h, out var info) ||
            !GetFileInformationByHandleEx(h, 18, out var id, 24))
            throw new IOException("Held product file native identity is unavailable.");
        return ($"{id.Volume:x16}:{id.Low:x16}{id.High:x16}", info.Links, info.Attributes);
    }
    private static bool OrdinarySingleLink(uint links, uint attributes) => links == 1 &&
        (attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) == 0;
    private static string FileIdentity(SafeFileHandle h)
    {
        var native = ReadNativeFileIdentity(h);
        if (!OrdinarySingleLink(native.Links, native.Attributes))
            throw new IOException("Held product file identity is not plain and single-link.");
        return native.Identity;
    }
    // This is a fixed platform tool role, not an alias-based exception for other files.
    // The held OS object and exact System32 name must remain joined while the owner lives.
    private static bool ConsoleHostPolicyMatches(string requiredPath, string actualPath, bool toolRole,
        uint links, uint attributes, string actualIdentity, string expectedIdentity) =>
        toolRole && string.Equals(requiredPath, actualPath, StringComparison.OrdinalIgnoreCase) && links == 2 &&
        (attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) == 0 &&
        !string.IsNullOrEmpty(actualIdentity) && string.Equals(actualIdentity, expectedIdentity, StringComparison.Ordinal);
    private static ConsoleHostPin CaptureConsoleHost(SafeFileHandle h, string requiredPath, string actualPath,
        bool toolRole, long bytes, string sha)
    {
        var native = ReadNativeFileIdentity(h);
        if (bytes <= 0 || !IsDigest(sha) ||
            !ConsoleHostPolicyMatches(requiredPath, actualPath, toolRole, native.Links, native.Attributes,
                native.Identity, native.Identity))
            throw new IOException("The exact system console host is not the pinned plain two-link tool.");
        var pin = new ConsoleHostPin(requiredPath, native.Identity, native.Links, bytes, sha);
        RequireConsoleHostCurrent(h, actualPath, pin, toolRole);
        return pin;
    }
    private static void RequireConsoleHostCurrent(SafeFileHandle h, string actualPath, ConsoleHostPin pin, bool toolRole)
    {
        var native = ReadNativeFileIdentity(h);
        if (pin.Links != 2 || !ConsoleHostPolicyMatches(pin.Path, actualPath, toolRole, native.Links,
                native.Attributes, native.Identity, pin.Identity) || RandomAccess.GetLength(h) != pin.Bytes ||
            Hash(h, pin.Bytes) != pin.Sha)
            throw new IOException("The exact retained System32 console host identity or bytes changed.");
    }
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandle info);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, out FileId info, uint bytes);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectoryW(string path, nint security);
    private static SafeFileHandle OpenMetadataBridge(string path) {
        var handle = CreateFileW(path, 0x00020080, 3, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid) { int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException("Product copy metadata bridge could not retain the original writer.", new Win32Exception(error)); }
        return handle;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        nint security, uint disposition, uint flags, nint template);
}
