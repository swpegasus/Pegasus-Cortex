using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.Cortex.Build;

// Build-only managed resolver over a privately captured real generation. This
// is NOT native-resolution or product-admission proof. The unqualified native
// and WindowsDesktop closures deliberately fail closed.
internal sealed class CortexBuildLoadContext : AssemblyLoadContext
{
    // Pure classification of the fixed profile. Null denotes an omitted
    // request field; it is intentionally distinct from an explicit empty field.
    internal sealed record ReferenceIdentity(string Name, Version? Version, string? Culture, string? Token);
    internal enum ReferenceDisposition { Unqualified, PrivateExact, BatteriesPartial, Framework }
    internal enum ReferenceRole { PrivateOutput, PowerShellFramework }
    // A closed metadata profile, not a TPA list or a runtime loading policy.
    // Every candidate is joined again to its actual held implementation.
    private static readonly Dictionary<string, ReferenceIdentity> FixedFrameworkCandidates = CreateFixedFrameworkCandidates();
    private static Dictionary<string, ReferenceIdentity> CreateFixedFrameworkCandidates()
    {
        var result = new Dictionary<string, ReferenceIdentity>(StringComparer.Ordinal);
        void Add(string version, string token, string names) {
            foreach (string name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                result.Add(name, new ReferenceIdentity(name, Version.Parse(version), "", token));
        }
        Add("10.0.0.0", "b03f5f7f11d50a3a", "Microsoft.Win32.Primitives Microsoft.Win32.Registry System.Collections System.Collections.Concurrent System.Collections.Immutable System.Collections.NonGeneric System.Collections.Specialized System.ComponentModel System.ComponentModel.EventBasedAsync System.ComponentModel.Primitives System.ComponentModel.TypeConverter System.Console System.Data.Common System.Diagnostics.Contracts System.Diagnostics.FileVersionInfo System.Diagnostics.Process System.Diagnostics.StackTrace System.Diagnostics.TextWriterTraceListener System.Diagnostics.TraceSource System.Diagnostics.Tracing System.Drawing.Primitives System.IO.FileSystem.AccessControl System.IO.FileSystem.DriveInfo System.IO.FileSystem.Watcher System.IO.IsolatedStorage System.IO.MemoryMappedFiles System.IO.Pipes System.Linq System.Linq.Expressions System.Linq.Parallel System.Linq.Queryable System.Net.Http System.Net.NameResolution System.Net.NetworkInformation System.Net.Ping System.Net.Primitives System.Net.Quic System.Net.Requests System.Net.Security System.Net.Sockets System.Net.WebHeaderCollection System.Net.WebSockets System.Net.WebSockets.Client System.Numerics.Vectors System.ObjectModel System.Private.DataContractSerialization System.Private.Uri System.Reflection.DispatchProxy System.Reflection.Emit System.Reflection.Emit.ILGeneration System.Reflection.Emit.Lightweight System.Reflection.Metadata System.Reflection.Primitives System.Resources.Writer System.Runtime System.Runtime.CompilerServices.VisualC System.Runtime.InteropServices System.Runtime.InteropServices.RuntimeInformation System.Runtime.Loader System.Runtime.Numerics System.Runtime.Serialization.Json System.Runtime.Serialization.Primitives System.Runtime.Serialization.Xml System.Security.AccessControl System.Security.Claims System.Security.Cryptography System.Security.Cryptography.Pkcs System.Security.Principal.Windows System.Text.Encoding.Extensions System.Text.RegularExpressions System.Threading System.Threading.Overlapped System.Threading.Tasks.Parallel System.Threading.Thread System.Threading.ThreadPool System.Xml.ReaderWriter System.Xml.XDocument System.Xml.XmlSerializer System.Xml.XPath System.Xml.XPath.XDocument");
        Add("10.0.0.0", "cc7b13ffcd2ddd51", "System.Diagnostics.DiagnosticSource System.Formats.Asn1 System.IO.Pipelines System.Memory System.Net.HttpListener System.Net.Mail System.Net.WebClient System.Net.WebProxy System.Private.Xml System.Private.Xml.Linq System.Runtime.Intrinsics System.Text.Encodings.Web System.Text.Json System.Threading.Channels System.Transactions.Local System.Web.HttpUtility");
        Add("10.0.0.0", "b77a5c561934e089", "System.IO.Compression System.IO.Compression.Brotli System.IO.Compression.ZipFile");
        Add("10.0.0.0", "7cec85d7bea7798e", "System.Private.CoreLib");
        Add("2.1.0.0", "cc7b13ffcd2ddd51", "netstandard");
        Add("8.1.0.0", "b03f5f7f11d50a3a", "System.Runtime.Serialization.Formatters");
        return result;
    }
    private static readonly Dictionary<string, string[]> FixedFrameworkRequests = new(StringComparer.Ordinal) {
        ["Microsoft.Win32.Primitives"] = ["10.0.0.0"], ["Microsoft.Win32.Registry"] = ["10.0.0.0"],
        ["netstandard"] = ["2.0.0.0"], ["System.Private.CoreLib"] = ["10.0.0.0"], ["System.Collections"] = ["8.0.0.0", "10.0.0.0"],
        ["System.Collections.Concurrent"] = ["10.0.0.0"], ["System.Collections.NonGeneric"] = ["10.0.0.0"],
        ["System.ComponentModel.Primitives"] = ["8.0.0.0", "10.0.0.0"], ["System.Console"] = ["10.0.0.0"],
        ["System.Data.Common"] = ["8.0.0.0", "10.0.0.0"], ["System.Diagnostics.FileVersionInfo"] = ["10.0.0.0"],
        ["System.Diagnostics.Process"] = ["10.0.0.0"], ["System.IO.FileSystem.AccessControl"] = ["10.0.0.0"],
        ["System.IO.FileSystem.DriveInfo"] = ["10.0.0.0"], ["System.IO.Pipes"] = ["10.0.0.0"],
        ["System.Linq"] = ["8.0.0.0", "10.0.0.0"], ["System.Memory"] = ["4.0.1.1", "8.0.0.0", "10.0.0.0"],
        ["System.Runtime"] = ["6.0.0.0", "8.0.0.0", "10.0.0.0"], ["System.Runtime.InteropServices"] = ["6.0.0.0", "10.0.0.0"],
        ["System.Runtime.InteropServices.RuntimeInformation"] = ["6.0.0.0"], ["System.Security.AccessControl"] = ["10.0.0.0"],
        ["System.Security.Cryptography"] = ["10.0.0.0"], ["System.Security.Cryptography.Pkcs"] = ["10.0.0.0"],
        ["System.Security.Principal.Windows"] = ["10.0.0.0"], ["System.Text.Encoding.Extensions"] = ["10.0.0.0"],
        ["System.Text.Encodings.Web"] = ["10.0.0.0"], ["System.Text.Json"] = ["10.0.0.0"],
        ["System.Text.RegularExpressions"] = ["10.0.0.0"], ["System.Threading"] = ["8.0.0.0", "10.0.0.0"],
        ["System.Threading.Tasks.Parallel"] = ["10.0.0.0"], ["System.Threading.Thread"] = ["8.0.0.0", "10.0.0.0"],
        ["System.Threading.ThreadPool"] = ["10.0.0.0"]
    };

    internal static ReferenceDisposition ClassifyReference(ReferenceIdentity requested, ReferenceIdentity actual, ReferenceRole role)
    {
        ArgumentNullException.ThrowIfNull(requested); ArgumentNullException.ThrowIfNull(actual);
        if (requested.Name != actual.Name || actual.Version is null || actual.Culture is null || actual.Token is null)
            return ReferenceDisposition.Unqualified;
        if (role == ReferenceRole.PrivateOutput) {
            if (!PrivateNames.Contains(actual.Name)) return ReferenceDisposition.Unqualified;
            if (requested.Version == actual.Version && requested.Culture == actual.Culture && requested.Token == actual.Token)
                return ReferenceDisposition.PrivateExact;
            return requested.Name == "SQLitePCLRaw.batteries_v2" && requested.Version is null && requested.Culture is null && requested.Token is null
                ? ReferenceDisposition.BatteriesPartial : ReferenceDisposition.Unqualified;
        }
        if (role != ReferenceRole.PowerShellFramework || !FixedFrameworkCandidates.TryGetValue(actual.Name, out var expected) ||
            actual != expected || requested.Version is null || requested.Culture != "" || requested.Token != expected.Token)
            return ReferenceDisposition.Unqualified;
        if (requested.Version == expected.Version) return ReferenceDisposition.Framework;
        return FixedFrameworkRequests.TryGetValue(requested.Name, out string[]? versions) &&
            versions.Contains(requested.Version.ToString(), StringComparer.Ordinal)
                ? ReferenceDisposition.Framework : ReferenceDisposition.Unqualified;
    }

    internal static ReferenceDisposition ClassifyEdge(ReferenceIdentity origin, ReferenceIdentity requested, ReferenceIdentity actual, ReferenceRole role)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var ordinary = ClassifyReference(requested, actual, role);
        if (ordinary != ReferenceDisposition.Unqualified) return ordinary;
        var fixedOrigin = new ReferenceIdentity("System.Text.Encodings.Web", new Version(10, 0, 0, 0), "", "cc7b13ffcd2ddd51");
        if (origin != fixedOrigin || role != ReferenceRole.PowerShellFramework || requested.Version != new Version(9, 0, 0, 0) ||
            requested.Culture != "" || requested.Name != actual.Name ||
            !FixedFrameworkCandidates.TryGetValue(actual.Name, out var expected) || actual != expected || actual.Version != new Version(10, 0, 0, 0))
            return ReferenceDisposition.Unqualified;
        string? token = requested.Name switch {
            "System.Runtime" or "System.Runtime.InteropServices" or "System.Threading" or "System.Numerics.Vectors" => "b03f5f7f11d50a3a",
            "System.Memory" => "cc7b13ffcd2ddd51", _ => null
        };
        return token is not null && requested.Token == token && actual.Token == token ? ReferenceDisposition.Framework : ReferenceDisposition.Unqualified;
    }

    internal static ReferenceDisposition RegisterPlanTarget(Dictionary<(string Origin, string Request), string> targets,
        ReferenceIdentity origin, ReferenceIdentity requested, ReferenceIdentity actual, ReferenceRole role)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var result = ClassifyEdge(origin, requested, actual, role);
        if (result == ReferenceDisposition.Unqualified) return result;
        var key = (CortexBuildOutputMetadata.IdentityKey(origin), CortexBuildOutputMetadata.IdentityKey(requested));
        string actualKey = CortexBuildOutputMetadata.IdentityKey(actual);
        if (targets.TryGetValue(key, out string? previous) && previous != actualKey)
            throw new InvalidDataException("An assembly request has competing implementations.");
        targets[key] = actualKey;
        return result;
    }

    internal static bool TryPlanTarget(IReadOnlyDictionary<(string Origin, string Request), string> targets,
        string origin, string request, out string? actual) => targets.TryGetValue((origin, request), out actual);

    // This is an observation tied to the real generation, not a loader or a
    // promise that every runtime dependency has been admitted.
    internal sealed class ManagedPlan
    {
        private readonly CortexBuildOutputCohort output;
        private readonly CortexFixedDotnetTree host, dotnet;
        internal int ImageCount { get; }
        internal int CompletedTypes { get; }
        internal int UnqualifiedTypes { get; }
        internal int UnqualifiedReferences { get; }
        internal int DefaultCollisions { get; }
        internal IReadOnlyList<PlanEdge> Edges { get; }
        internal IReadOnlyList<PlanType> Types { get; }
        internal IReadOnlyList<PlanImage> Images { get; }
        internal string Status {
            get {
                GC.KeepAlive(output); GC.KeepAlive(host); GC.KeepAlive(dotnet);
                return $"Metadata plan: {ImageCount} retained images, {CompletedTypes} terminal used types, {UnqualifiedTypes} unresolved used types, {UnqualifiedReferences} unqualified dependency edges, {DefaultCollisions} Default collisions. WinRT, native loading and Default object custody remain unqualified; no code was loaded.";
            }
        }
        internal ManagedPlan(CortexBuildOutputCohort output, CortexFixedDotnetTree host, CortexFixedDotnetTree dotnet,
            int images, int complete, int unresolved, int references, int collisions, IReadOnlyList<PlanEdge> edges, IReadOnlyList<PlanType> types, IReadOnlyList<PlanImage> selected)
        { this.output = output; this.host = host; this.dotnet = dotnet; ImageCount = images; CompletedTypes = complete;
          UnqualifiedTypes = unresolved; UnqualifiedReferences = references; DefaultCollisions = collisions; Edges = edges; Types = types; Images = selected; }
    }
    internal sealed record PlanEdge(string Origin, ReferenceIdentity Requested, ReferenceIdentity? Actual, ReferenceDisposition Disposition);
    internal sealed record PlanImage(ReferenceIdentity Identity, Guid Mvid, ReferenceRole Role, string Path);
    internal sealed record PlanType(string Origin, ReferenceIdentity Requested, CortexBuildOutputMetadata.TypeCoordinate Type,
        IReadOnlyList<CortexBuildOutputMetadata.TypeGraphRow>? Hops, string? Refusal);

    internal static ManagedPlan PrepareManagedPlan(CortexBuildOutputCohort output, CortexBuildOutputMetadata metadata,
        CortexFixedDotnetTree host, CortexFixedDotnetTree dotnet)
    {
        ArgumentNullException.ThrowIfNull(output); ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(host); ArgumentNullException.ThrowIfNull(dotnet);
        metadata.RequireOwner(output);
        ManagedPlan? result = null;
        output.WithBorrowedFiles((outputRows, outputHandles) => host.WithBorrowedHandles((hostRows, _, hostHandles) =>
            dotnet.WithBorrowedHandles((_, _, _) => {
                if (outputRows.Count != outputHandles.Count || hostRows.Count != hostHandles.Count)
                    throw new InvalidDataException("The retained managed image handles are not aligned.");
                var images = new Dictionary<string, (CortexBuildOutputMetadata.ManagedImage Image, ReferenceRole Role, string Path)>(StringComparer.Ordinal);
                long total = 0;
                byte[] Read(SafeFileHandle handle, long length) {
                    if (length is < 1 or > 64 * 1024 * 1024 || (total = checked(total + length)) > 512L * 1024 * 1024 || RandomAccess.GetLength(handle) != length)
                        throw new InvalidDataException("A retained managed image exceeds its fixed bound.");
                    var bytes = new byte[checked((int)length)]; int offset = 0;
                    while (offset < bytes.Length) { int read = RandomAccess.Read(handle, bytes.AsSpan(offset), offset); if (read <= 0) throw new EndOfStreamException(); offset += read; }
                    if (RandomAccess.GetLength(handle) != length) throw new IOException("A retained managed image changed length.");
                    return bytes;
                }
                void Add(string name, string path, long length, SafeFileHandle handle, ReferenceRole role) {
                    var image = CortexBuildOutputMetadata.InspectManagedImage(Read(handle, length));
                    if (image.Identity.Name != name ||
                        (role == ReferenceRole.PowerShellFramework && ClassifyReference(image.Identity, image.Identity, role) != ReferenceDisposition.Framework) ||
                        !images.TryAdd(name, (image, role, path)))
                        throw new InvalidDataException("A fixed managed image identity is missing or duplicated.");
                }
                for (int i = 0; i < outputRows.Count; i++) {
                    string name = Path.GetFileNameWithoutExtension(outputRows[i].Path);
                    if (Path.GetExtension(outputRows[i].Path).Equals(".dll", StringComparison.OrdinalIgnoreCase) && PrivateNames.Contains(name))
                        Add(name, outputRows[i].Path, outputRows[i].Bytes, outputHandles[i], ReferenceRole.PrivateOutput);
                }
                if (!PrivateNames.SetEquals(images.Keys)) throw new InvalidDataException("The private image closure is incomplete.");
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");
                foreach (string name in FixedFrameworkCandidates.Keys) {
                    string path = Path.Combine(root, name + ".dll");
                    int index = -1;
                    for (int i = 0; i < hostRows.Count; i++) if (string.Equals(hostRows[i].Path, path, StringComparison.OrdinalIgnoreCase)) {
                        if (index >= 0) throw new InvalidDataException("A host image is duplicated."); index = i;
                    }
                    if (index < 0) throw new InvalidDataException("A fixed host image is missing.");
                    Add(name, hostRows[index].Path, hostRows[index].Bytes, hostHandles[index], ReferenceRole.PowerShellFramework);
                }
                var edges = new List<PlanEdge>();
                var targets = new Dictionary<(string Origin, string Request), string>();
                foreach (var image in images.Values) foreach (var request in image.Image.References) {
                    ReferenceDisposition disposition = ReferenceDisposition.Unqualified; ReferenceIdentity? actual = null;
                    if (images.TryGetValue(request.Name, out var target)) {
                        actual = target.Image.Identity;
                        disposition = RegisterPlanTarget(targets, image.Image.Identity, request, actual, target.Role);
                    }
                    if (edges.Count >= 131072) throw new InvalidDataException("Managed dependency edges exceed their bound.");
                    edges.Add(new(CortexBuildOutputMetadata.IdentityKey(image.Image.Identity), request, actual, disposition));
                }
                var partial = new ReferenceIdentity("SQLitePCLRaw.batteries_v2", null, null, null);
                var batteries = images[partial.Name];
                edges.Add(new("Microsoft.Data.Sqlite.SqliteConnection..cctor:Type.GetType", partial, batteries.Image.Identity,
                    ClassifyReference(partial, batteries.Image.Identity, batteries.Role)));
                var graph = new List<CortexBuildOutputMetadata.TypeGraphRow>();
                foreach (var image in images.Values) foreach (var row in image.Image.Types) {
                    string? forward = row.ForwardAssembly;
                    if (forward is not null) {
                        if (!TryPlanTarget(targets, row.Assembly, forward, out string? actual)) {
                            // Retain the coordinate: dropping it could hide a
                            // duplicate beside an otherwise admissible row.
                            graph.Add(row with { ForwardAssembly = null, MultiModule = true });
                            if (graph.Count > 131072) throw new InvalidDataException("Managed type graph exceeds its bound.");
                            continue;
                        }
                        forward = actual;
                    }
                    graph.Add(row with { ForwardAssembly = forward });
                    if (graph.Count > 131072) throw new InvalidDataException("Managed type graph exceeds its bound.");
                }
                var types = new List<PlanType>(); int completed = 0, unresolved = 0;
                foreach (var image in images.Values.Where(value => value.Role == ReferenceRole.PrivateOutput)) foreach (var use in image.Image.Uses) {
                    string request = CortexBuildOutputMetadata.IdentityKey(use.Requested);
                    string origin = CortexBuildOutputMetadata.IdentityKey(image.Image.Identity);
                    string? actual = request == origin ? origin : TryPlanTarget(targets, origin, request, out string? selected) ? selected : null;
                    IReadOnlyList<CortexBuildOutputMetadata.TypeGraphRow>? hops; string? refusal = null;
                    try {
                        if (actual is null) throw new InvalidDataException("The used type's assembly edge is unqualified.");
                        hops = CortexBuildOutputMetadata.WalkTypeForwarders(graph, actual, use.Type); completed++;
                    }
                    catch (InvalidDataException error) { hops = null; refusal = error.Message; unresolved++; }
                    types.Add(new(origin, use.Requested, use.Type, hops, refusal));
                    if (types.Count > 131072) throw new InvalidDataException("Used managed types exceed their bound.");
                }
                int collisions = 0;
                foreach (var loaded in Default.Assemblies) {
                    var name = loaded.GetName();
                    if (name.Name is null || !images.TryGetValue(name.Name, out var selected)) continue;
                    if (selected.Role == ReferenceRole.PrivateOutput || name.Version != selected.Image.Identity.Version ||
                        !string.Equals(name.CultureName ?? "", selected.Image.Identity.Culture, StringComparison.Ordinal) ||
                        Convert.ToHexStringLower(name.GetPublicKeyToken() ?? []) != selected.Image.Identity.Token ||
                        loaded.ManifestModule.ModuleVersionId != selected.Image.Mvid || string.IsNullOrEmpty(loaded.Location) ||
                        !string.Equals(Path.GetFullPath(loaded.Location), selected.Path, StringComparison.OrdinalIgnoreCase)) collisions++;
                }
                var selectedImages = images.Values.Select(value => new PlanImage(value.Image.Identity, value.Image.Mvid, value.Role, value.Path)).ToArray();
                result = new ManagedPlan(output, host, dotnet, images.Count, completed, unresolved,
                    edges.Count(edge => edge.Disposition == ReferenceDisposition.Unqualified), collisions, edges.AsReadOnly(), types.AsReadOnly(), Array.AsReadOnly(selectedImages));
            })));
        return result ?? throw new InvalidOperationException("The actual managed metadata plan was not captured.");
    }
    private static readonly object OwnersGate = new();
    private static CortexBuildLoadContext? retainedOwner;
    private static bool attempted;
    private static readonly HashSet<string> PrivateNames = new(StringComparer.Ordinal) {
        "PegasusCortex.Setup", "PegasusCortex.Product", "Microsoft.Data.Sqlite",
        "SQLitePCLRaw.batteries_v2", "SQLitePCLRaw.core", "SQLitePCLRaw.provider.e_sqlite3"
    };
    private static readonly HashSet<string> FrameworkNames = new(StringComparer.Ordinal) {
        "System.Private.CoreLib", "System.Runtime", "System.Linq", "System.Collections", "System.Memory",
        "System.Runtime.InteropServices", "System.ComponentModel", "System.ComponentModel.Primitives", "Microsoft.Win32.Primitives"
    };
    private readonly CortexBuildOutputCohort cohort;
    private readonly Dictionary<string, (AssemblyName Name, string Path)> managed = new(StringComparer.Ordinal);

    private CortexBuildLoadContext(CortexBuildOutputCohort cohort) : base(isCollectible: false) => this.cohort = cohort;

    internal static CortexBuildLoadContext Open(CortexBuildOutputCohort cohort)
    {
        ArgumentNullException.ThrowIfNull(cohort);
        CortexBuildLoadContext loader;
        lock (OwnersGate) {
            if (attempted || retainedOwner is not null) throw new InvalidOperationException("This host already attempted its one build-loader generation.");
            attempted = true;
            loader = new CortexBuildLoadContext(cohort);
            // Root the only owner before attachment or any metadata read.
            // An exception or unload request is not proof CLR use has ended.
            retainedOwner = loader;
        }
        cohort.AttachLoader();
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies()) {
            string? simple = loaded.GetName().Name;
            if (simple is not null && PrivateNames.Contains(simple) ||
                loaded.GetType("Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody", false) is not null ||
                loaded.GetType("Pegasus.Cortex.Setup.CortexBuildHost", false) is not null)
                throw new InvalidOperationException("A competing public build or publication identity is already loaded.");
        }
        cohort.WithRows(rows => {
            foreach (var row in rows.Where(row => row.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) {
                string simpleFile = Path.GetFileNameWithoutExtension(row.Path);
                if (!PrivateNames.Contains(simpleFile)) {
                    if (string.Equals(simpleFile, "e_sqlite3", StringComparison.OrdinalIgnoreCase)) continue;
                    throw new InvalidDataException("Output contains an unsupported managed identity.");
                }
                var identity = AssemblyName.GetAssemblyName(row.Path);
                if (!string.Equals(identity.Name, simpleFile, StringComparison.Ordinal) ||
                    !loader.managed.TryAdd(simpleFile, (identity, row.Path)))
                    throw new InvalidDataException("Output assembly identity is duplicated or mismatched.");
            }
            if (!PrivateNames.SetEquals(loader.managed.Keys)) throw new InvalidDataException("The managed output closure is incomplete.");
        });
        return loader;
    }

    internal Assembly LoadSetup()
    {
        // Product opening is deliberately unavailable until the host/native
        // closure and phase ownership are qualified separately.
        if (!managed.TryGetValue("PegasusCortex.Setup", out var row)) throw new InvalidOperationException("Setup output is unavailable.");
        return LoadFromAssemblyPath(row.Path);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name is not null && managed.TryGetValue(name.Name, out var row)) {
            if (!string.Equals(row.Name.FullName, name.FullName, StringComparison.Ordinal))
                throw new InvalidOperationException("Private assembly identity differs from the retained generation.");
            return LoadFromAssemblyPath(row.Path);
        }
        if (name.Name is not null && FrameworkNames.Contains(name.Name)) {
            var matches = AssemblyLoadContext.Default.Assemblies.Where(a => string.Equals(a.GetName().FullName, name.FullName, StringComparison.Ordinal)).ToArray();
            string runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory()));
            if (matches.Length == 1 && !string.IsNullOrWhiteSpace(matches[0].Location) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(matches[0].Location)), runtime, StringComparison.OrdinalIgnoreCase)) return matches[0];
        }
        // Never return null or FileNotFoundException: those allow fallback.
        throw new InvalidOperationException("Unqualified build-host assembly resolution was refused.");
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
        throw new InvalidOperationException("Build-host native dependency resolution is not qualified.");
}
