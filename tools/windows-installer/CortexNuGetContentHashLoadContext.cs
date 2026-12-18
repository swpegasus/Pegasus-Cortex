using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Read-only, build-tool qualification only. The fixed source-pinned driver
// retains the exact R5 compiled ArchiveInputs + RetainedWindowsPath helper,
// captures that real output, and supplies actual retained cohorts here. This
// does not create a production generation, admit a product, or authorize PKI.
// In particular, no Default-context method in this file references NuGet.
internal sealed class CortexNuGetContentHashLoadContext : AssemblyLoadContext
{
    private const string FacadeName = "Pegasus.Cortex.Build.CortexFixedPackageArchiveFacade";
    private static readonly object OwnerGate = new();
    private static bool attempted;
    private static CortexNuGetContentHashLoadContext? retainedOwner;
    private static readonly string[] ReaderNames = [
        "NuGet.Packaging", "NuGet.Frameworks", "NuGet.Versioning", "NuGet.Common", "NuGet.Configuration", "Newtonsoft.Json"
    ];
    // Fixed roots, NOT the complete Default implementation closure. The fixed
    // factory below derives and retains every actual reference/forwarder from
    // these roots before CLR entry. Runtime inputs never come from a ref pack.
    internal static readonly IReadOnlyList<string> HostImplementationNames = Array.AsReadOnly(new[] {
        "System.Private.CoreLib", "System.Runtime", "System.Collections", "System.Xml.XDocument", "System.Xml.ReaderWriter",
        "System.Linq", "System.Collections.Concurrent", "System.Threading", "System.Diagnostics.Process", "System.Text.Json",
        "System.IO.Compression", "System.Security.Cryptography", "System.Text.RegularExpressions", "System.IO.MemoryMappedFiles",
        "System.Security.Cryptography.Pkcs", "System.Net.Http", "System.Runtime.InteropServices", "System.Runtime.Numerics",
        "System.Collections.Immutable", "System.Text.Encodings.Web", "System.Text.Encoding.Extensions", "System.Memory",
        "System.Threading.Thread", "System.Collections.NonGeneric", "System.Net.Primitives", "System.ObjectModel",
        "System.ComponentModel.TypeConverter", "System.Diagnostics.Tracing", "System.Linq.Parallel",
        "System.Security.Cryptography.ProtectedData", "System.Runtime.Serialization.Formatters", "System.Linq.Expressions",
        "System.Reflection.Emit.Lightweight", "System.Reflection.Emit.ILGeneration", "System.Reflection.Primitives",
        "System.Runtime.Serialization.Primitives", "System.Diagnostics.TraceSource", "System.Data.Common",
        "System.ComponentModel.Primitives", "System.Formats.Asn1", "System.Runtime.Loader", "Microsoft.Win32.Primitives"
    });
    private sealed record ManagedFile(string Path, FileStream Stream, AssemblyName Identity, Guid Mvid, IReadOnlyList<AssemblyName> References);
    private sealed record MetadataRequest(AssemblyName Requested, AssemblyName? Origin);
    private readonly object gate = new();
    private readonly List<IDisposable> held = [];
    private readonly Dictionary<string, ManagedFile> readers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ManagedFile> hostFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Assembly> sharedHost = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Assembly> loadedReader = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> allowedHostRequests = new(StringComparer.Ordinal);
    private readonly List<string> hostMappings = [];
    private readonly CortexFixedMachineToolSeed sdkOwner;
    private readonly RetainedBuildInputs helperOwner, hostOwner;
    private readonly PrivateBuildContext contextOwner;
    private ManagedFile? helper;
    private Assembly? helperAssembly;
    private object? facade;
    private MethodInfo? inspectArchives;
    private MethodInfo? inspectEntries;
    private MethodInfo? inspectNormalized;
    private nint kernel32;
    private bool clrEntered, inspecting;

    private CortexNuGetContentHashLoadContext(CortexFixedMachineToolSeed sdk, RetainedBuildInputs helperOutput,
        RetainedBuildInputs hostImplementations, PrivateBuildContext context) : base(isCollectible: false)
    { sdkOwner = sdk; helperOwner = helperOutput; hostOwner = hostImplementations; contextOwner = context; }

    // Actual same-handle metadata closure, not a directory scan or a list of
    // caller assertions. Per-file cohorts keep every discovered original held
    // until the final single cohort has captured those same stable paths/bytes.
    internal static RetainedBuildInputs CaptureFixedHostImplementations() => CaptureMetadataClosure(sdk: null);

    internal static RetainedBuildInputs CaptureFixedCompilationReferences(CortexFixedMachineToolSeed sdk)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var actual = new Dictionary<string, (AssemblyName Identity, string Path)>(StringComparer.Ordinal);
        sdk.WithBorrowedHandles((rows, handles, files) => {
            foreach (var handle in handles) RequireObjectPolicy(handle, privateRoot: null);
            if (rows.Count != files.Count) throw new IOException("The actual SDK metadata coordinates differ.");
            for (int i = 0; i < rows.Count; ++i) {
                var row = rows[i];
                if (row.AssemblyIdentity is null) continue;
                using var stream = OpenFileCopy(files[i], row.Path, row.Bytes, row.Sha256);
                var metadata = ReadManaged(row.Path, stream);
                string simple = RequireSimpleName(metadata.Identity);
                if (metadata.Identity.FullName != row.AssemblyIdentity || !ReaderNames.Contains(simple, StringComparer.Ordinal) ||
                    !actual.TryAdd(simple, (metadata.Identity, row.Path)))
                    throw new InvalidDataException("The compiler SDK references differ from their actual fixed seed.");
            }
        });
        if (!ReaderNames.ToHashSet(StringComparer.Ordinal).SetEquals(actual.Keys)) throw new InvalidDataException("The actual compiler SDK set is incomplete.");
        return CaptureMetadataClosure(actual);
    }

    internal static void RequireCompilerWarnings(CortexFixedMachineToolSeed sdk, RetainedBuildInputs compilation,
        RetainedBuildInputs runtime, IReadOnlyList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(sdk); ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(runtime); ArgumentNullException.ThrowIfNull(warnings);
        if (warnings.Count > 128) throw new InvalidDataException("Compiler warnings exceed their fixed count bound.");
        var edges = new List<(string Requested, string Origin, string Actual, string Target)>();
        var targets = new HashSet<string>(StringComparer.Ordinal);
        int characters = 0;
        foreach (string warning in warnings) {
            if (warning is null || warning.Length > 2048 || (characters = checked(characters + warning.Length)) > 65536)
                throw new InvalidDataException("Compiler warnings exceed their fixed text bound.");
            // Exact invariant Diagnostic.ToString grammar for this one code;
            // no source-context lines, localization or unknown diagnostic is
            // interpreted as permission to enter the SDK reader.
            string[] parts = warning.Split('\'');
            if (parts.Length != 9 || parts[0] != "warning CS1701: Assuming assembly reference " ||
                parts[2] != " used by " || parts[4] != " matches identity " || parts[6] != " of " ||
                parts[8] != ", you may need to supply runtime policy" || !HostImplementationNames.Contains(parts[7], StringComparer.Ordinal))
                throw new InvalidDataException("An unrecognized compiler warning cannot qualify the reader helper.");
            edges.Add((parts[1], parts[3], parts[5], parts[7]));
            targets.Add(parts[7]);
        }
        if (edges.Count == 0) return;
        var readers = new Dictionary<string, ManagedFile>(StringComparer.Ordinal);
        sdk.WithBorrowedHandles((rows, handles, files) => {
            foreach (var handle in handles) RequireObjectPolicy(handle, privateRoot: null);
            if (rows.Count != files.Count) throw new IOException("Compiler warning SDK coordinates differ.");
            for (int i = 0; i < rows.Count; ++i) {
                var row = rows[i];
                if (row.AssemblyIdentity is null) continue;
                using var stream = OpenFileCopy(files[i], row.Path, row.Bytes, row.Sha256);
                var metadata = ReadManaged(row.Path, stream);
                string name = RequireSimpleName(metadata.Identity);
                if (metadata.Identity.FullName != row.AssemblyIdentity || !ReaderNames.Contains(name, StringComparer.Ordinal) || !readers.TryAdd(name, metadata))
                    throw new InvalidDataException("Compiler warning SDK metadata differs from its actual seed.");
            }
        });
        if (!ReaderNames.ToHashSet(StringComparer.Ordinal).SetEquals(readers.Keys)) throw new InvalidDataException("Compiler warning SDK metadata is incomplete.");
        var compilerTargets = ReadCompilerWarningTargets(compilation, targets, runtime: false);
        var runtimeTargets = ReadCompilerWarningTargets(runtime, targets, runtime: true);
        foreach (var edge in edges) {
            if (!readers.TryGetValue(edge.Origin, out var reader)) throw new InvalidDataException("Compiler warning origin is not an actual retained SDK reader.");
            var reference = reader.References.SingleOrDefault(value => value.FullName == edge.Requested);
            if (reference is null || reference.Name != edge.Target ||
                !compilerTargets.TryGetValue(edge.Target, out var compiler) || compiler.FullName != edge.Actual ||
                !runtimeTargets.TryGetValue(edge.Target, out var host) || !SameIdentity(compiler, host) ||
                SameIdentity(host, reference) || !CompatibleRootHost(host, reference))
                throw new InvalidDataException($"Compiler CS1701 does not match an actual admitted edge: {edge.Origin} -> {edge.Requested} -> {edge.Actual}.");
        }
    }

    private static Dictionary<string, AssemblyName> ReadCompilerWarningTargets(RetainedBuildInputs inputs,
        HashSet<string> targets, bool runtime)
    {
        string home = RequireFixedHost();
        var result = new Dictionary<string, AssemblyName>(StringComparer.Ordinal);
        inputs.WithBorrowedObjects((rows, handles, files) => {
            foreach (var handle in handles) RequireObjectPolicy(handle, privateRoot: null);
            if (rows.Count != files.Count) throw new IOException("Compiler warning target coordinates differ.");
            for (int i = 0; i < rows.Count; ++i) {
                var row = rows[i];
                string simple = Path.GetFileNameWithoutExtension(row.Path);
                if (!targets.Contains(simple)) continue;
                string expected = runtime || simple is "System.Security.Cryptography.Pkcs" or "System.Security.Cryptography.ProtectedData"
                    ? Path.Combine(home, simple + ".dll") : Path.Combine(home, "ref", simple + ".dll");
                if (!SamePath(row.Path, expected)) throw new InvalidDataException("A compiler warning target is outside its fixed held profile.");
                using var stream = OpenFileCopy(files[i], row.Path, row.Bytes, row.Sha256);
                var metadata = ReadManaged(row.Path, stream);
                if (RequireSimpleName(metadata.Identity) != simple || !result.TryAdd(simple, metadata.Identity))
                    throw new InvalidDataException("A compiler warning target has conflicting actual metadata.");
            }
        });
        if (!targets.SetEquals(result.Keys)) throw new InvalidDataException("A compiler warning target is absent from the held profile.");
        return result;
    }

    private static RetainedBuildInputs CaptureMetadataClosure(Dictionary<string, (AssemblyName Identity, string Path)>? sdk)
    {
        string home = RequireFixedHost();
        bool compilation = sdk is not null;
        var partial = new List<RetainedBuildInputs>();
        RetainedBuildInputs? complete = null;
        var captured = new Dictionary<string, (ManagedFile Metadata, RetainedBuildInput Row)>(StringComparer.Ordinal);
        var pending = new Queue<MetadataRequest>(HostImplementationNames.Where(name => !compilation || name != "System.Private.CoreLib")
            .Select(name => new MetadataRequest(RootHostIdentity(name), null)));
        if (sdk is not null) foreach (var row in sdk.Values) pending.Enqueue(new(row.Identity, null));
        int discoveredEdges = 0;
        try {
            while (pending.TryDequeue(out var edge)) {
                var request = edge.Requested;
                string simple = RequireSimpleName(request);
                if (captured.TryGetValue(simple, out var prior)) {
                    if (!MatchesMetadataRequest(prior.Metadata.Identity, edge, compilation)) throw new InvalidDataException(
                        $"The {(compilation ? "compilation" : "runtime")} metadata graph requests conflicting identities: origin {edge.Origin?.FullName ?? "<fixed-root>"}; requested {request.FullName}; held {prior.Metadata.Identity.FullName}.");
                    continue;
                }
                if (captured.Count >= 128) throw new InvalidDataException("The host metadata closure exceeds its bound.");
                string path = !compilation ? Path.Combine(home, simple + ".dll") :
                    sdk!.TryGetValue(simple, out var sdkFile) ? sdkFile.Path :
                    simple is "System.Security.Cryptography.Pkcs" or "System.Security.Cryptography.ProtectedData"
                        ? Path.Combine(home, simple + ".dll") : Path.Combine(home, "ref", simple + ".dll");
                var input = RetainedBuildInputs.Open([path]);
                partial.Add(input);
                ManagedFile? metadata = null;
                RetainedBuildInput? row = null;
                input.WithBorrowedHandles((rows, handles) => {
                    foreach (var handle in handles) RequireObjectPolicy(handle, privateRoot: null);
                    var files = handles.Where(IsFile).ToArray();
                    if (rows.Count != 1 || files.Length != 1) throw new IOException("A host discovery cohort is not one actual file.");
                    row = rows[0];
                    using var stream = OpenFileCopy(files[0], row.Path, row.Bytes, row.Sha256);
                    metadata = ReadManaged(row.Path, stream);
                });
                if (metadata is null || row is null || !MatchesMetadataRequest(metadata.Identity, edge, compilation))
                    throw new InvalidDataException(
                        $"The {(compilation ? "compilation" : "runtime")} metadata request differs from its held file: origin {edge.Origin?.FullName ?? "<fixed-root>"}; requested {request.FullName}; held {metadata?.Identity.FullName ?? "<unavailable>"}.");
                captured.Add(simple, (metadata, row));
                foreach (var reference in metadata.References) {
                    if (++discoveredEdges > 4096) throw new InvalidDataException("The host metadata graph exceeds its edge bound.");
                    pending.Enqueue(new(reference, metadata.Identity));
                }
            }
            complete = RetainedBuildInputs.Open(captured.Values.Select(value => value.Row.Path));
            complete.Use(rows => {
                if (rows.Count != captured.Count) throw new IOException("The final host cohort lost a discovered object.");
                foreach (var row in rows) {
                    if (!captured.TryGetValue(Path.GetFileNameWithoutExtension(row.Path), out var expected) ||
                        !SamePath(row.Path, expected.Row.Path) || row.Bytes != expected.Row.Bytes || row.Sha256 != expected.Row.Sha256)
                        throw new IOException("The final host cohort differs from its continuously retained discovery.");
                }
            });
            var releaseErrors = new List<Exception>();
            for (int i = partial.Count - 1; i >= 0; --i) try { partial[i].Dispose(); } catch (Exception error) { releaseErrors.Add(error); }
            partial.Clear();
            if (releaseErrors.Count != 0) throw new AggregateException("Host discovery custody release failed.", releaseErrors);
            var result = complete; complete = null;
            return result;
        }
        catch (Exception original) {
            var errors = new List<Exception> { original };
            try { complete?.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = partial.Count - 1; i >= 0; --i) try { partial[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("Host closure admission and cleanup failed.", errors);
            throw;
        }
    }

    // Internal to the source-pinned qualification assembly. A row, a hash, a
    // caller path, or a success flag cannot substitute for these live cohorts.
    // Root's driver must retain its source scope and actual context once this
    // method begins CLR entry; this class additionally roots all its owners.
#if CORTEX_NUGET_HASH_QUALIFIER
    internal static CortexNuGetContentHashLoadContext Open(CortexFixedMachineToolSeed sdk,
        RetainedBuildInputs helperOutput, RetainedBuildInputs hostImplementations, PrivateBuildContext context)
        => OpenCore(sdk, helperOutput, hostImplementations, context, null);
#endif

#if !CORTEX_NUGET_HASH_QUALIFIER
    // Production requires the actual fixed child owner; its metadata and held
    // output are not caller-supplied admission assertions.
    internal static CortexNuGetContentHashLoadContext OpenProduction(CortexFixedHelperGeneration generation,
        CortexFixedMachineToolSeed sdk, RetainedBuildInputs helperOutput,
        RetainedBuildInputs hostImplementations, PrivateBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(generation);
        generation.RequireProductionObjects(sdk, helperOutput, hostImplementations, context);
        return OpenCore(sdk, helperOutput, hostImplementations, context, generation);
    }
#endif

    private static CortexNuGetContentHashLoadContext OpenCore(CortexFixedMachineToolSeed sdk,
        RetainedBuildInputs helperOutput, RetainedBuildInputs hostImplementations, PrivateBuildContext context,
        object? generation)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(helperOutput);
        ArgumentNullException.ThrowIfNull(hostImplementations);
        ArgumentNullException.ThrowIfNull(context);
        lock (OwnerGate) {
            if (attempted || retainedOwner is not null) throw new InvalidOperationException("This host already attempted its fixed NuGet qualification.");
            attempted = true;
        }
        var loader = new CortexNuGetContentHashLoadContext(sdk, helperOutput, hostImplementations, context);
        try {
            string home = RequireFixedHost();
            string fixedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pegasus", "InstallerBuild", "v1");
            if (!SamePath(context.Root, fixedRoot) || !SamePath(context.Work, Path.Combine(fixedRoot, "work", "cortex-x64")))
                throw new InvalidDataException("The reader qualifier requires the actual fixed Cortex private context.");
            context.WithIdentityHandles((root, work) => { loader.held.Add(Duplicate(root)); loader.held.Add(Duplicate(work)); });
            sdk.WithBorrowedHandles((rows, all, files) => {
                if (rows.Count != 7 || files.Count != rows.Count) throw new InvalidDataException("SDK seed is not the fixed reader cohort.");
                loader.DuplicateAll(all, privateRoot: null);
                for (int i = 0; i < rows.Count; ++i) {
                    var row = rows[i];
                    var retained = OpenFileCopy(files[i], row.Path, row.Bytes, row.Sha256);
                    loader.held.Add(retained);
                    if (row.Role == "dotnet-host") continue;
                    var metadata = ReadManaged(row.Path, retained);
                    string simple = metadata.Identity.Name ?? throw new InvalidDataException("SDK identity has no name.");
                    string expectedRole = simple switch {
                        "NuGet.Packaging" => "sdk-nuget-packaging", "NuGet.Frameworks" => "sdk-nuget-frameworks",
                        "NuGet.Versioning" => "sdk-nuget-versioning", "NuGet.Common" => "sdk-nuget-common",
                        "NuGet.Configuration" => "sdk-nuget-configuration", "Newtonsoft.Json" => "sdk-newtonsoft",
                        _ => throw new InvalidDataException("The SDK seed contains an unlisted reader.")
                    };
                    string token = simple == "Newtonsoft.Json" ? "30ad4fe6b2a6aeed" : "31bf3856ad364e35";
                    var expectedVersion = simple == "Newtonsoft.Json" ? new Version(13, 0, 0, 0) : new Version(7, 9, 0, 0);
                    if (row.Role != expectedRole || metadata.Identity.Version != expectedVersion || Token(metadata.Identity) != token ||
                        !string.IsNullOrEmpty(metadata.Identity.CultureName) || row.AssemblyIdentity != metadata.Identity.FullName ||
                        !loader.readers.TryAdd(simple, metadata))
                        throw new InvalidDataException("The retained SDK reader identity differs from its fixed role.");
                }
            });
            if (!ReaderNames.ToHashSet(StringComparer.Ordinal).SetEquals(loader.readers.Keys))
                throw new InvalidDataException("The SDK reader closure is incomplete.");

            loader.CaptureFiles(hostImplementations, privateRoot: null, (row, stream) => {
                var metadata = ReadManaged(row.Path, stream);
                string simple = metadata.Identity.Name ?? throw new InvalidDataException("Host identity has no name.");
                if (loader.hostFiles.Count >= 128 || !SamePath(row.Path, Path.Combine(home, RequireSimpleName(metadata.Identity) + ".dll")) ||
                    !string.IsNullOrEmpty(metadata.Identity.CultureName) || !loader.hostFiles.TryAdd(simple, metadata))
                    throw new InvalidDataException("Host implementations differ from their fixed protected-home mapping.");
            });
            loader.RequireClosedHostGraph();

            string output = Path.Combine(context.Work, generation is null ? "nuget-content-hash" : "reader-production", "CortexNuGetContentHashHelper.dll");
            loader.CaptureFiles(helperOutput, privateRoot: context.Work, (row, stream) => {
                if (loader.helper is not null || !SamePath(row.Path, output) ||
                    generation is null && (row.Bytes != 19968 || row.Sha256 != "491e16ca2d0a566bc3ad0301ef85e79e71d2ed88643c24aa3b5b9b75f20e27d8"))
                    throw new InvalidDataException("The helper cohort differs from the one preserved R5 private output.");
                CortexPublicationAccessPolicy.RequireHeldObject(stream.SafeFileHandle);
                loader.helper = ReadManaged(row.Path, stream);
            });
            var helperFile = loader.helper ?? throw new InvalidDataException("The private helper identity is unavailable.");
            if (string.IsNullOrEmpty(helperFile.Identity.Name) || helperFile.Identity.Version != new Version(0, 0, 0, 0) ||
                !string.IsNullOrEmpty(helperFile.Identity.CultureName) || Token(helperFile.Identity).Length != 0 || helperFile.Mvid == Guid.Empty ||
                generation is null && (helperFile.Identity.Name != "mrrgddpl.juu" || helperFile.Mvid != new Guid("8270fb9f-69d3-48fd-b94b-00512b5e7241")))
                throw new InvalidDataException("The private helper metadata differs from the preserved R5 generation.");
            var entries = Directory.GetFileSystemEntries(Path.GetDirectoryName(output)!);
            if (entries.Length != 1 || !SamePath(entries[0], output))
                throw new InvalidDataException("The helper output directory is not closed.");
            foreach (var file in loader.readers.Values.Append(helperFile)) loader.RequireReferences(file);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
                string? simple = assembly.GetName().Name;
                if (simple is not null && simple.StartsWith("NuGet.", StringComparison.Ordinal) ||
                    assembly.GetType(FacadeName, false) is not null ||
                    simple == helperFile.Identity.Name)
                    throw new InvalidOperationException("A competing NuGet or archive facade identity is already loaded.");
            }
            // Root before ANY framework preload, helper load or SDK entry.
            // An exception cannot prove that CLR references were released.
            lock (OwnerGate) { retainedOwner = loader; loader.clrEntered = true; }
            loader.PreloadHost();
            loader.BindKernel32();
            loader.helperAssembly = loader.LoadHeld(helperFile);
            NativeLibrary.SetDllImportResolver(loader.helperAssembly, loader.ResolveHelperNative);
            var facadeType = loader.helperAssembly.GetType(FacadeName, true) ?? throw new InvalidOperationException("Helper facade is missing.");
            var factory = facadeType.GetMethod(generation is null ? "OpenFixed" : "OpenProduction", BindingFlags.Public | BindingFlags.Static, binder: null,
                types: Type.EmptyTypes, modifiers: null) ??
                throw new InvalidOperationException("Helper fixed factory is missing.");
            loader.facade = Invoke(factory, null, null) ?? throw new InvalidOperationException("Helper factory returned no archive lease.");
            loader.inspectArchives = facadeType.GetMethod("WithHeldArchives", BindingFlags.Public | BindingFlags.Instance, binder: null,
                types: [typeof(Action<IReadOnlyList<Stream>, IReadOnlyList<string>>)], modifiers: null) ??
                throw new InvalidOperationException("The BCL archive borrow boundary is missing.");
            if (generation is not null) {
                loader.inspectEntries = facadeType.GetMethod("VisitHeldEntries", BindingFlags.Public | BindingFlags.Instance, binder: null,
                    types: [typeof(Action<string, string, string, string, Stream>)], modifiers: null) ??
                    throw new InvalidOperationException("The BCL entry-stream boundary is missing.");
                loader.inspectNormalized = facadeType.GetMethod("WithHeldNormalizedHashes", BindingFlags.Public | BindingFlags.Instance, binder: null,
                    types: [typeof(Action<IReadOnlyList<string>>)], modifiers: null) ??
                    throw new InvalidOperationException("The BCL normalized-hash boundary is missing.");
            }
            return loader;
        }
        catch (Exception original) {
            if (loader.clrEntered) throw;
            var errors = new List<Exception> { original };
            for (int i = loader.held.Count - 1; i >= 0; --i) try { loader.held[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("Reader cohort capture and cleanup failed.", errors);
            throw;
        }
    }

    // A feed may be built only in the exact context retained by this entered
    // reader. The feed separately borrows that context's live native handles.
    internal void RequireOwnedContext(PrivateBuildContext candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (gate) {
            if (!clrEntered || facade is null || inspectArchives is null || !ReferenceEquals(contextOwner, candidate))
                throw new InvalidOperationException("The actual entered reader does not own this build context.");
        }
    }

    internal void WithHeldArchives(Action<IReadOnlyList<Stream>, IReadOnlyList<string>> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        lock (gate) {
            if (inspecting) throw new InvalidOperationException("Reader inspection cannot be nested.");
            if (!clrEntered || facade is null || inspectArchives is null) throw new InvalidOperationException("The actual archive facade is unavailable.");
            inspecting = true;
            try { _ = Invoke(inspectArchives, facade, [inspect]); }
            finally { inspecting = false; }
        }
    }

    internal void VisitHeldEntries(Action<string, string, string, string, Stream> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        lock (gate) {
            if (inspecting) throw new InvalidOperationException("Reader inspection cannot be nested.");
            if (!clrEntered || facade is null || inspectEntries is null) throw new InvalidOperationException("The actual archive entry boundary is unavailable.");
            inspecting = true;
            try { _ = Invoke(inspectEntries, facade, [inspect]); }
            finally { inspecting = false; }
        }
    }

    internal void WithHeldNormalizedHashes(Action<IReadOnlyList<string>> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        lock (gate) {
            if (inspecting) throw new InvalidOperationException("Reader inspection cannot be nested.");
            if (!clrEntered || facade is null || inspectNormalized is null) throw new InvalidOperationException("The actual normalized-hash boundary is unavailable.");
            inspecting = true;
            try { _ = Invoke(inspectNormalized, facade, [inspect]); }
            finally { inspecting = false; }
        }
    }

    private void RequireReferences(ManagedFile file)
    {
        foreach (var reference in file.References) {
            if (reference.Name is not null && readers.TryGetValue(reference.Name, out var sdk)) {
                if (!SameIdentity(sdk.Identity, reference)) throw new InvalidDataException("A reader reference differs from the captured SDK identity.");
            } else {
                if (reference.Name is null || !hostFiles.TryGetValue(reference.Name, out var host) ||
                    !HostImplementationNames.Contains(reference.Name, StringComparer.Ordinal) || !CompatibleRootHost(host.Identity, reference))
                    throw new InvalidDataException($"Reader or helper {file.Identity.Name} references an unlisted implementation: {reference.FullName}.");
                allowedHostRequests[IdentityKey(reference)] = IdentityKey(host.Identity);
                hostMappings.Add(file.Identity.FullName + " -> " + reference.FullName + " -> " + host.Identity.FullName + "|" + host.Mvid);
            }
        }
    }

    private void RequireClosedHostGraph()
    {
        var pending = new Queue<MetadataRequest>(HostImplementationNames.Select(name => new MetadataRequest(RootHostIdentity(name), null)));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        int edges = 0;
        while (pending.TryDequeue(out var edge)) {
            var request = edge.Requested;
            string simple = RequireSimpleName(request);
            if (!hostFiles.TryGetValue(simple, out var file) || !MatchesMetadataRequest(file.Identity, edge, compilation: false))
                throw new InvalidDataException($"The held host reference/forwarder closure is incomplete or mismatched: origin {edge.Origin?.FullName ?? "<fixed-root>"}; requested {request.FullName}; held {file?.Identity.FullName ?? "<unavailable>"}.");
            hostMappings.Add((edge.Origin?.FullName ?? "<fixed-root>") + " -> " + request.FullName + " -> " + file.Identity.FullName + "|" + file.Mvid);
            if (!visited.Add(simple)) continue;
            foreach (var reference in file.References) {
                if (++edges > 4096) throw new InvalidDataException("The host reference graph exceeds its edge bound.");
                pending.Enqueue(new(reference, file.Identity));
            }
        }
        if (!visited.SetEquals(hostFiles.Keys)) throw new InvalidDataException("The host cohort includes objects outside its actual dependency graph.");
    }

    private void PreloadHost()
    {
        foreach (string simple in hostFiles.Keys.OrderBy(name => name, StringComparer.Ordinal)) {
            var file = hostFiles[simple];
            var matches = Default.Assemblies.Where(a => a.GetName().Name == simple).ToArray();
            if (matches.Length > 1) throw new InvalidOperationException("The Default host contains competing implementation identities.");
            var actual = matches.Length == 1 ? matches[0] : Default.LoadFromAssemblyPath(file.Path);
            // MVID binds the loaded CLR generation to held PE metadata even
            // after same-path/same-version servicing; not image attestation.
            if (!SameIdentity(actual.GetName(), file.Identity) || actual.ManifestModule.ModuleVersionId != file.Mvid ||
                string.IsNullOrWhiteSpace(actual.Location) || !SamePath(actual.Location, file.Path))
                throw new InvalidOperationException("Default implementation is not the exact held host mapping.");
            sharedHost.Add(simple, actual);
        }
    }

    protected override Assembly? Load(AssemblyName name)
    {
        lock (gate) {
            if (name.Name is not null && readers.TryGetValue(name.Name, out var sdk)) {
                if (!SameIdentity(sdk.Identity, name)) throw new InvalidOperationException("SDK reference identity mismatch.");
                if (!loadedReader.TryGetValue(name.Name, out var actual)) { actual = LoadHeld(sdk); loadedReader.Add(name.Name, actual); }
                return actual;
            }
            if (name.Name is not null && sharedHost.TryGetValue(name.Name, out var host) &&
                allowedHostRequests.TryGetValue(IdentityKey(name), out var mapped) && mapped == IdentityKey(host.GetName())) return host;
            // Null/FileNotFoundException would permit unknown fallback.
            throw new InvalidOperationException("The SDK reader requested an unadmitted assembly.");
        }
    }

    private Assembly LoadHeld(ManagedFile file)
    {
        file.Stream.Position = 0;
        try {
            var actual = LoadFromStream(file.Stream);
            if (!SameIdentity(actual.GetName(), file.Identity) || actual.ManifestModule.ModuleVersionId != file.Mvid || !ReferenceEquals(GetLoadContext(actual), this))
                throw new InvalidOperationException("A managed input escaped the dedicated reader context.");
            return actual;
        } finally { file.Stream.Position = 0; }
    }

    // Scope the one existing OS-TCB exception to the ACTUAL helper assembly.
    // NuGet assemblies and all unknown native requests remain denied below.
    private nint ResolveHelperNative(string name, Assembly assembly, DllImportSearchPath? search)
    {
        if (name != "kernel32.dll" || !ReferenceEquals(assembly, helperAssembly) || kernel32 == 0)
            throw new InvalidOperationException("The helper requested an unqualified native library.");
        return kernel32;
    }
    protected override nint LoadUnmanagedDll(string name) => throw new InvalidOperationException("SDK native-library resolution is not admitted.");

    private void BindKernel32()
    {
        if (!GetModuleHandleEx(0, "kernel32.dll", out kernel32) || kernel32 == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The existing OS custody module is unavailable.");
        var path = new StringBuilder(512);
        uint length = GetModuleFileName(kernel32, path, (uint)path.Capacity);
        if (length == 0 || length >= path.Capacity || !SamePath(path.ToString(), Path.Combine(Environment.SystemDirectory, "kernel32.dll")))
            throw new InvalidOperationException("The retained OS custody module has an unexpected path.");
        // No FreeLibrary: the module reference and all cohorts remain rooted
        // after CLR entry, including refusal, until this owned host exits.
    }

    private void CaptureFiles(RetainedBuildInputs source, string? privateRoot, Action<RetainedBuildInput, FileStream> capture)
    {
        source.WithBorrowedHandles((rows, all) => {
            DuplicateAll(all, privateRoot);
            var files = all.Where(IsFile).ToArray();
            if (files.Length != rows.Count) throw new IOException("The real retained file/row coordinates differ.");
            for (int i = 0; i < rows.Count; ++i) {
                var row = rows[i];
                var stream = OpenFileCopy(files[i], row.Path, row.Bytes, row.Sha256);
                held.Add(stream);
                capture(row, stream);
            }
        });
    }

    private void DuplicateAll(IReadOnlyList<SafeHandle> handles, string? privateRoot)
    {
        foreach (var handle in handles) {
            var copy = Duplicate(handle);
            try {
                RequireObjectPolicy(copy, privateRoot);
                held.Add(copy);
            } catch { copy.Dispose(); throw; }
        }
    }

    private static void RequireObjectPolicy(SafeHandle handle, string? privateRoot)
    {
        string path = FinalPath(handle);
        bool directory = !IsFile(handle);
        bool volumeRoot = SamePath(path, Path.GetPathRoot(path)!);
        if (privateRoot is null) CortexPublicationAccessPolicy.RequireHeldMachineTool(handle, ancestor: directory, volumeRoot);
        else if (SamePath(path, privateRoot) || path.StartsWith(privateRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            CortexPublicationAccessPolicy.RequireHeldObject(handle);
        else if (directory) CortexPublicationAccessPolicy.RequireHeldAncestor(handle, volumeRoot);
        else throw new InvalidDataException("A helper file is outside its fixed private subtree.");
    }

    private static FileStream OpenFileCopy(SafeHandle original, string path, long bytes, string sha)
    {
        var copy = Duplicate(original);
        FileStream? stream = null;
        try {
            RetainedWindowsPath.RequireKind(copy, false);
            RequireFinalPath(copy, path);
            stream = new FileStream(copy, FileAccess.Read);
            if (stream.Length != bytes || bytes is < 1 or > 128 * 1024 * 1024) throw new InvalidDataException("A held reader input changed size.");
            stream.Position = 0;
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) != sha) throw new InvalidDataException("A held reader input differs from its capture.");
            stream.Position = 0;
            return stream;
        } catch (Exception originalError) {
            try { if (stream is null) copy.Dispose(); else stream.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException("Reader input duplication and cleanup failed.", originalError, cleanup); }
            throw;
        }
    }

    private static ManagedFile ReadManaged(string path, FileStream stream)
    {
        stream.Position = 0;
        try {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly) throw new InvalidDataException("A managed implementation is not an assembly.");
            var definition = metadata.GetAssemblyDefinition();
            var name = new AssemblyName { Name = metadata.GetString(definition.Name), Version = definition.Version,
                CultureName = metadata.GetString(definition.Culture) };
            var key = metadata.GetBlobBytes(definition.PublicKey);
            if (key.Length != 0) name.SetPublicKey(key);
            var references = new List<AssemblyName>();
            foreach (var handle in metadata.AssemblyReferences) {
                var row = metadata.GetAssemblyReference(handle);
                var reference = new AssemblyName { Name = metadata.GetString(row.Name), Version = row.Version, CultureName = metadata.GetString(row.Culture) };
                var publicKey = metadata.GetBlobBytes(row.PublicKeyOrToken);
                if ((row.Flags & AssemblyFlags.PublicKey) != 0) reference.SetPublicKey(publicKey); else reference.SetPublicKeyToken(publicKey);
                references.Add(reference);
            }
            // Exported type forwarders are an explicit part of this closure,
            // including nested forwarders. Multimodule/file targets refuse.
            foreach (var handle in metadata.ExportedTypes) {
                var target = metadata.GetExportedType(handle).Implementation;
                var seen = new HashSet<ExportedTypeHandle>();
                while (target.Kind == HandleKind.ExportedType) {
                    var nested = (ExportedTypeHandle)target;
                    if (!seen.Add(nested) || seen.Count > 64) throw new InvalidDataException("Host type forwarding is cyclic or oversized.");
                    target = metadata.GetExportedType(nested).Implementation;
                }
                if (target.Kind != HandleKind.AssemblyReference) throw new InvalidDataException("Multimodule implementation forwarding is not admitted.");
                var row = metadata.GetAssemblyReference((AssemblyReferenceHandle)target);
                var forward = new AssemblyName { Name = metadata.GetString(row.Name), Version = row.Version, CultureName = metadata.GetString(row.Culture) };
                var token = metadata.GetBlobBytes(row.PublicKeyOrToken);
                if ((row.Flags & AssemblyFlags.PublicKey) != 0) forward.SetPublicKey(token); else forward.SetPublicKeyToken(token);
                references.Add(forward);
            }
            var mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
            if (mvid == Guid.Empty) throw new InvalidDataException("A managed input has no module generation identity.");
            return new(path, stream, name, mvid, Array.AsReadOnly(references.DistinctBy(IdentityKey).ToArray()));
        } finally { stream.Position = 0; }
    }

    private static bool MatchesMetadataRequest(AssemblyName actual, MetadataRequest edge, bool compilation) =>
        SameIdentity(actual, edge.Requested) ||
        (compilation && HostImplementationNames.Contains(edge.Requested.Name, StringComparer.Ordinal) && CompatibleRootHost(actual, edge.Requested)) ||
        (!compilation && CompatibleFixedHostEdge(edge.Origin, actual, edge.Requested));

    private static bool CompatibleFixedHostEdge(AssemblyName? origin, AssemblyName actual, AssemblyName requested)
    {
        // Only these five observed edges in the fixed runtime implementation
        // metadata use net9 references. This is not a general net9 roll-forward
        // and does not admit a root, SDK/helper or compilation-reference edge.
        if (origin?.Name != "System.Text.Encodings.Web" || origin.Version != new Version(10, 0, 0, 0) ||
            !string.IsNullOrEmpty(origin.CultureName) || Token(origin) != "cc7b13ffcd2ddd51" ||
            actual.Name != requested.Name || actual.Version != new Version(10, 0, 0, 0) || requested.Version != new Version(9, 0, 0, 0) ||
            !string.IsNullOrEmpty(actual.CultureName) || !string.IsNullOrEmpty(requested.CultureName) || Token(actual) != Token(requested)) return false;
        return requested.Name switch {
            "System.Runtime" or "System.Runtime.InteropServices" or "System.Threading" or "System.Numerics.Vectors" => Token(requested) == "b03f5f7f11d50a3a",
            "System.Memory" => Token(requested) == "cc7b13ffcd2ddd51",
            _ => false
        };
    }

    private static bool CompatibleRootHost(AssemblyName actual, AssemblyName requested)
    {
        if (actual.Name != requested.Name || !string.IsNullOrEmpty(requested.CultureName) || Token(actual) != Token(requested)) return false;
        // This fixed PowerShell host ships Formatters 8.1, including its
        // compilation reference. Only the actual SDK Newtonsoft request 6.0
        // maps upward to it; a 10.0 request must never resolve to 8.1.
        if (actual.Name == "System.Runtime.Serialization.Formatters")
            return actual.Version == new Version(8, 1, 0, 0) &&
                (requested.Version == new Version(6, 0, 0, 0) || requested.Version == new Version(8, 1, 0, 0));
        return actual.Version == new Version(10, 0, 0, 0) && requested.Version is { } version &&
            (version == new Version(6, 0, 0, 0) || version == new Version(8, 0, 0, 0) || version == new Version(10, 0, 0, 0));
    }
    private static bool SameIdentity(AssemblyName a, AssemblyName b) => a.Name == b.Name && a.Version == b.Version &&
        string.Equals(a.CultureName ?? "", b.CultureName ?? "", StringComparison.Ordinal) && Token(a) == Token(b);
    private static string Token(AssemblyName name) => Convert.ToHexStringLower(name.GetPublicKeyToken() ?? []);
    private static string IdentityKey(AssemblyName name) => (name.Name ?? "") + "|" + name.Version + "|" + (name.CultureName ?? "") + "|" + Token(name);
    private static AssemblyName RootHostIdentity(string name)
    {
        var identity = new AssemblyName { Name = name,
            Version = name == "System.Runtime.Serialization.Formatters" ? new Version(8, 1, 0, 0) : new Version(10, 0, 0, 0), CultureName = "" };
        identity.SetPublicKeyToken(Convert.FromHexString(HostToken(name)));
        return identity;
    }
    private static string RequireSimpleName(AssemblyName name)
    {
        string simple = name.Name ?? throw new InvalidDataException("A host reference has no name.");
        if (simple.Length is < 1 or > 128 || simple.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) ||
            !string.IsNullOrEmpty(name.CultureName) || Token(name).Length != 16)
            throw new InvalidDataException("A host reference is not a bounded neutral strong-named identity.");
        return simple;
    }
    private static string HostToken(string name) => name switch {
        "System.Private.CoreLib" => "7cec85d7bea7798e",
        "System.Text.Json" or "System.Text.Encodings.Web" or "System.Memory" or "System.Formats.Asn1" => "cc7b13ffcd2ddd51",
        "System.IO.Compression" => "b77a5c561934e089",
        _ => "b03f5f7f11d50a3a"
    };
    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static string RequireFixedHost()
    {
        string home = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"), false);
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            RuntimeInformation.FrameworkDescription != ".NET 10.0.15" || Environment.ProcessPath is not { } image ||
            !SamePath(image, Path.Combine(home, "pwsh.exe")) || !SamePath(RuntimeEnvironment.GetRuntimeDirectory(), home))
            throw new PlatformNotSupportedException("The fixed Program Files x64 PowerShell/net10.0.15 host is required.");
        return home;
    }

    private static object? Invoke(MethodInfo method, object? target, object?[]? arguments)
    {
        try { return method.Invoke(target, arguments); }
        catch (TargetInvocationException error) when (error.InnerException is not null) {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
    private static bool IsFile(SafeHandle handle) => (Information(handle).Attributes & 0x10) == 0;
    private static SafeFileHandle Duplicate(SafeHandle original)
    {
        if (original.IsInvalid || original.IsClosed) throw new IOException("Actual reader custody is already closed.");
        if (!DuplicateHandle(GetCurrentProcess(), original, GetCurrentProcess(), out var copy, 0, false, 2)) {
            int error = Marshal.GetLastWin32Error();
            copy?.Dispose();
            throw new Win32Exception(error, "Cannot duplicate actual reader custody.");
        }
        try {
            var a = Information(original); var b = Information(copy);
            if (a.Volume != b.Volume || a.IndexHigh != b.IndexHigh || a.IndexLow != b.IndexLow || a.Attributes != b.Attributes)
                throw new IOException("A duplicate is not the same retained native file object.");
            return copy;
        } catch { copy.Dispose(); throw; }
    }
    private static NativeInfo Information(SafeHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed || !GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x400) != 0)
            throw new IOException("Actual reader custody is unavailable or redirected.");
        return info;
    }
    private static void RequireFinalPath(SafeHandle handle, string expected)
    {
        if (!SamePath(FinalPath(handle), expected)) throw new IOException("A duplicated reader file escaped its held coordinate.");
    }
    private static string FinalPath(SafeHandle handle)
    {
        var text = new StringBuilder(512);
        uint count = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
        if (count == 0 || count >= text.Capacity || !text.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new IOException("A duplicated reader object has no canonical native coordinate.");
        return RetainedWindowsPath.RequireCanonicalPath(text.ToString()[4..], allowVolumeRoot: true);
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInfo {
        internal uint Attributes; internal NativeTime Creation, Access, Write; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DuplicateHandle(nint sourceProcess, SafeHandle source, nint targetProcess,
        out SafeFileHandle duplicate, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeHandle handle, out NativeInfo info);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetFinalPathNameByHandle(SafeHandle handle, StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, string name, out nint module);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetModuleFileName(nint module, StringBuilder path, uint capacity);
}
