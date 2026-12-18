using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

// Inert, build-only PowerShell type-binding experiment. It does not open a
// product package, transfer a lease, publish files, or prove native loading.
public sealed class CortexPublicationTypeJoinFixture : IDisposable
{
    private const string PublisherName = "Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody";
    private readonly PrivateBuildContext context;
    private readonly SafeFileHandle directory;
    private RetainedBuildInputs? output;
    private FixtureLoadContext? loader;
    private bool disposed;
    public string OutputPath { get; }
    public Type? PublisherType { get; private set; }

    private CortexPublicationTypeJoinFixture(PrivateBuildContext context, SafeFileHandle directory, string outputPath)
    { this.context = context; this.directory = directory; OutputPath = outputPath; }

    public static CortexPublicationTypeJoinFixture Open()
    {
        var context = PrivateBuildContext.Open(PrivateBuildSlot.CortexX64,
            CortexPublicationAccessPolicy.RequireHeldAncestor, CortexPublicationAccessPolicy.RequireHeldObject);
        SafeFileHandle? dir = null;
        try {
            string child = Path.Combine(context.Work, "publication-type-join");
            dir = RetainedWindowsPath.OpenDirectory(child);
            CortexPublicationAccessPolicy.RequireHeldObject(dir);
            return new(context, dir, Path.Combine(child, "CortexPublisherTypeFixture.dll"));
        } catch (Exception original) {
            var errors = new List<Exception> { original };
            try { dir?.Dispose(); } catch (Exception e) { errors.Add(e); }
            try { context.Dispose(); } catch (Exception e) { errors.Add(e); }
            if (errors.Count > 1) throw new AggregateException("Type fixture admission and cleanup failed.", errors);
            throw;
        }
    }

    // Reuse the one preserved R1 inert output; this never compiles or replaces
    // it. The exact held bytes and closed sibling plan are checked before load.
    public Type CaptureAndLoad()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (output is not null) throw new InvalidOperationException("The fixture output is already captured.");
        var entries = Directory.GetFileSystemEntries(Path.GetDirectoryName(OutputPath)!);
        if (entries.Length != 1 || !string.Equals(entries[0], OutputPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Type fixture output directory is not closed.");
        output = RetainedBuildInputs.Open([OutputPath]);
        output.RequireHeldFilesUnder(context.Work, CortexPublicationAccessPolicy.RequireHeldObject);
        output.Use(rows => {
            if (rows.Count != 1 || rows[0].Bytes != 10240 || rows[0].Sha256 != "4d74e71baa2cb021088ce979272147f14bf9914a86f8c1f04dbefcddc56e221e")
                throw new InvalidDataException("Preserved R1 fixture assembly differs from its held pin.");
        });
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (assembly.GetType(PublisherName, false) is not null) throw new InvalidOperationException("A public publisher type was already loaded.");
        loader = new FixtureLoadContext();
        var loaded = loader.LoadFromAssemblyPath(OutputPath);
        PublisherType = loaded.GetType(PublisherName, throwOnError: true) ?? throw new InvalidOperationException("Fixture publisher type is missing.");
        if (!ReferenceEquals(PublisherType.Assembly, loaded) || !ReferenceEquals(AssemblyLoadContext.GetLoadContext(loaded), loader))
            throw new InvalidOperationException("Fixture publisher type has unexpected ownership.");
        return PublisherType;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var failures = new List<Exception>();
        try { loader?.Unload(); } catch (Exception error) { failures.Add(error); }
        try { output?.Dispose(); } catch (Exception error) { failures.Add(error); }
        try { directory.Dispose(); } catch (Exception error) { failures.Add(error); }
        try { context.Dispose(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0) throw new AggregateException("Type fixture cleanup failed.", failures);
    }

    // Only assemblies already in the admitted host TCB may be shared. A
    // missing identity fails instead of falling back to unlisted probing.
    private sealed class FixtureLoadContext : AssemblyLoadContext
    {
        private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) {
            "System.Private.CoreLib", "System.Runtime", "System.Linq", "System.Collections", "System.Memory",
            "System.Runtime.InteropServices", "System.ComponentModel", "System.ComponentModel.Primitives", "Microsoft.Win32.Primitives"
        };
        internal FixtureLoadContext() : base(isCollectible: true) { }
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is null || !Allowed.Contains(name.Name))
                throw new InvalidOperationException("Fixture requested an unlisted host assembly.");
            var matches = AssemblyLoadContext.Default.Assemblies.Where(a =>
                string.Equals(a.GetName().FullName, name.FullName, StringComparison.Ordinal)).ToArray();
            string runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory()));
            if (matches.Length == 1 && !string.IsNullOrWhiteSpace(matches[0].Location) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(matches[0].Location)), runtime, StringComparison.OrdinalIgnoreCase)) return matches[0];
            throw new InvalidOperationException("Fixture requested a host assembly that is not already admitted.");
        }
        protected override IntPtr LoadUnmanagedDll(string name) =>
            throw new InvalidOperationException("This type-only fixture does not load native libraries.");
    }
}

#if CORTEX_NUGET_HASH_QUALIFIER
namespace Pegasus.Cortex.Build
{
// Independent from the preserved publisher-type experiment above. Only the
// fixed source-pinned driver compiles this branch. No caller path, package
// list, verifier, command, or success flag is accepted by this fixture.
public sealed class CortexNuGetContentHashFixture
{
    private static bool preparationAttempted;
    private static CortexNuGetContentHashFixture? retained;
    private readonly PrivateBuildContext context;
    private readonly CortexFixedMachineToolSeed sdk;
    private readonly RetainedBuildInputs host, compilation;
    private readonly SafeFileHandle directory;
    private readonly Tuple<string, long, string>[] sdkReferences;
    private RetainedBuildInputs? output;
    private CortexNuGetContentHashLoadContext? loader;
    private bool captureAttempted;
    public string HelperOutputPath { get; }

    private CortexNuGetContentHashFixture(PrivateBuildContext context, CortexFixedMachineToolSeed sdk,
        RetainedBuildInputs host, RetainedBuildInputs compilation, SafeFileHandle directory,
        Tuple<string, long, string>[] sdkReferences, string path)
    {
        this.context = context; this.sdk = sdk; this.host = host; this.compilation = compilation;
        this.directory = directory; this.sdkReferences = sdkReferences; HelperOutputPath = path;
    }

    public static CortexNuGetContentHashFixture PrepareFixed()
    {
        if (preparationAttempted || retained is not null) throw new InvalidOperationException("This host already attempted its reader preparation.");
        preparationAttempted = true;
        string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            RuntimeInformation.FrameworkDescription != ".NET 10.0.15" || Environment.ProcessPath is not { } image ||
            !SamePath(image, Path.Combine(home, "pwsh.exe")))
            throw new PlatformNotSupportedException("The fixed ordinary Program Files PowerShell host is required.");
        PrivateBuildContext? context = null;
        CortexFixedMachineToolSeed? sdk = null;
        RetainedBuildInputs? host = null, compilation = null;
        SafeFileHandle? directory = null;
        try {
            context = PrivateBuildContext.Open(PrivateBuildSlot.CortexX64,
                CortexPublicationAccessPolicy.RequireHeldAncestor, CortexPublicationAccessPolicy.RequireHeldObject);
            sdk = CortexFixedMachineToolSeed.OpenFixed();
            Tuple<string, long, string>[] sdkRows = [];
            sdk.Use(rows => {
                sdkRows = rows.Where(row => row.AssemblyIdentity is not null)
                    .Select(row => Tuple.Create(row.Path, row.Bytes, row.Sha256)).ToArray();
                if (sdkRows.Length != 6) throw new InvalidDataException("The actual SDK reader reference set is incomplete.");
            });
            host = CortexNuGetContentHashLoadContext.CaptureFixedHostImplementations();
            RequireMachineCohort(host);
            // Add-Type replaces its default reference set when an explicit
            // list is supplied. These are admitted COMPILATION references;
            // the reader ALC separately uses held runtime implementations.
            compilation = CortexNuGetContentHashLoadContext.CaptureFixedCompilationReferences(sdk);
            RequireMachineCohort(compilation);
            string child = Path.Combine(context.Work, "nuget-content-hash");
            // Reuse only the preserved R5 directory and exact immutable DLL.
            // This path never creates, compiles, resets or replaces output.
            directory = RetainedWindowsPath.OpenDirectory(child);
            CortexPublicationAccessPolicy.RequireHeldObject(directory);
            string helperPath = Path.Combine(child, "CortexNuGetContentHashHelper.dll");
            var entries = Directory.GetFileSystemEntries(child);
            if (entries.Length != 1 || !SamePath(entries[0], helperPath))
                throw new IOException("The preserved R5 helper directory must contain only its one fixed DLL.");
            retained = new(context, sdk, host, compilation, directory, sdkRows,
                helperPath);
            return retained;
        }
        catch (Exception original) {
            var errors = new List<Exception> { original };
            try { directory?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { compilation?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { host?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { sdk?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { context?.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException("Reader preparation and cleanup failed; no output was removed.", errors);
            throw;
        }
    }

    // Locators originate only in actual retained fixed cohorts. The driver
    // additionally holds/hashes the SDK rows through its source-pin bootstrap.
    public Tuple<string, long, string>[] SdkReferenceRows => sdkReferences.ToArray();
    public string[] CompilerReferencePaths
    {
        get {
            string[] paths = [];
            compilation.Use(rows => paths = rows.Select(row => row.Path).ToArray());
            return paths;
        }
    }

    public void RequireCompilerWarnings(IReadOnlyList<string> warnings) =>
        CortexNuGetContentHashLoadContext.RequireCompilerWarnings(sdk, compilation, host, warnings);

    // The fixed driver holds the three unchanged R5 sources plus this exact
    // already-compiled file. The successful R5 compiler call and its seven
    // validated warnings are prior evidence, never a new compilation claim.
    // No caller verdict, output selector or generic reuse option is accepted.
    public void CapturePreservedR5AndOpen()
    {
        if (captureAttempted) throw new InvalidOperationException("The reader helper capture cannot be retried.");
        captureAttempted = true;
        RetainedWindowsPath.RequireKind(directory, true);
        output = RetainedBuildInputs.Open([HelperOutputPath]);
        output.RequireHeldFilesUnder(context.Work, CortexPublicationAccessPolicy.RequireHeldObject);
        output.Use(rows => {
            if (rows.Count != 1 || rows[0].Bytes != 19968 || rows[0].Sha256 != "491e16ca2d0a566bc3ad0301ef85e79e71d2ed88643c24aa3b5b9b75f20e27d8")
                throw new InvalidDataException("The actual held helper differs from the immutable R5 file.");
        });
        loader = CortexNuGetContentHashLoadContext.Open(sdk, output, host, context);
    }

    public void WithHeldArchives(Action<IReadOnlyList<Stream>, IReadOnlyList<string>> inspect)
    {
        var actual = loader ?? throw new InvalidOperationException("No actual reader helper has completed admission.");
        actual.WithHeldArchives(inspect);
    }

    private static void RequireMachineCohort(RetainedBuildInputs inputs)
    {
        inputs.WithBorrowedHandles((_, handles) => {
            foreach (var handle in handles) {
                if (!GetFileInformationByHandleEx(handle, 9, out var tag, 8) || (tag.Attributes & 0x400) != 0)
                    throw new IOException("A compiler input has no plain held native identity.");
                var buffer = new System.Text.StringBuilder(512);
                uint count = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (count == 0 || count >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
                    throw new IOException("A compiler input has no canonical native path.");
                string path = RetainedWindowsPath.RequireCanonicalPath(buffer.ToString()[4..], true);
                bool volumeRoot = SamePath(path, Path.GetPathRoot(path)!);
                CortexPublicationAccessPolicy.RequireHeldMachineTool(handle, (tag.Attributes & 0x10) != 0, volumeRoot);
            }
        });
    }
    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
    [StructLayout(LayoutKind.Sequential)] private struct Tag { internal uint Attributes, ReparseTag; }
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeHandle file, int kind, out Tag tag, int length);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetFinalPathNameByHandle(SafeHandle handle, System.Text.StringBuilder path, uint capacity, uint flags);
}
}
#endif
