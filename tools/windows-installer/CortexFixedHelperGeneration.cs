using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// One fixed compiler child and its actual retained inputs. This is not a
// package verifier or a release authority. The enclosing session owns this
// object before Start enters staging or process creation.
internal sealed class CortexFixedHelperGeneration : IBuildAdmissionLifetime, IDisposable
{
    private static readonly (string Relative, long Bytes, string Sha, string Name)[] Sources = [
        ("tests\\PegasusCortex.Setup.Tests\\FixtureGlobalUsings.cs", 180, "1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398", "FixtureGlobalUsings.cs"),
        ("tools\\windows-installer\\shared\\RetainedWindowsPath.cs", 6383, "20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd", "RetainedWindowsPath.cs"),
        ("tools\\windows-installer\\shared\\ScopedBoundedReadStream.cs", 4541, "8b2d6a8833a2af2476bbc670042aea8ae3b02c2ca0a8f63e3305dce359cbf016", "ScopedBoundedReadStream.cs"),
        ("tools\\windows-installer\\CortexFixedPackageArchiveInputs.cs", 15133, "24863c6e6ee2f989799e968e9ee08731b7c254489f5935f4fba13c6f743a2ba7", "CortexFixedPackageArchiveInputs.cs"),
        ("tools\\windows-installer\\Invoke-CortexFixedReaderCompile.ps1", 5735, "79e7aa62db23fe8772cb11f022e557cd6c06d82de77f973695e6c4573eda5183", "Invoke-CortexFixedReaderCompile.ps1")
    ];
    private readonly object gate = new();
    private static readonly object ReaderGate = new();
    private static CortexFixedHelperGeneration? retainedReaderOwner;
    private readonly CortexFixedBuildInputs session;
    private readonly PrivateBuildContext context;
    private readonly CortexFixedMachineToolSeed sdk;
    private readonly CortexFixedDotnetTree host;
    private readonly CortexFixedMachineDefaults defaults;
    private readonly CortexFixedNuGetMigrationMarker migration;
    private readonly CortexFixedNuGetUserSettings settings;
    private readonly string sourceRoot;
    private readonly Guid operation = Guid.NewGuid();
    private readonly List<SafeFileHandle> directories = [];
    private readonly List<FileStream> stagedPins = [];
    private RetainedBuildInputs? sources, compilation, runtime, childInputs, output;
    private OwnedBuildProcess? owner;
    private OwnedBuildObservation? lastObservation;
    private CortexNuGetContentHashLoadContext? productionReader;
    private bool started, observing, terminal, captureAttempted, qualified, readerEntered, disposed, parentSealed, released;
    private Exception? captureFailure;

    internal CortexFixedHelperGeneration(CortexFixedBuildInputs session, PrivateBuildContext context, CortexFixedMachineToolSeed sdk,
        CortexFixedDotnetTree host, CortexFixedMachineDefaults defaults, CortexFixedNuGetMigrationMarker migration, CortexFixedNuGetUserSettings settings, string sourceRoot)
    { this.session = session; this.context = context; this.sdk = sdk; this.host = host; this.defaults = defaults; this.migration = migration; this.settings = settings; this.sourceRoot = sourceRoot; }

    internal void Start()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started) throw new InvalidOperationException("The fixed helper cannot be replayed.");
            started = true;
            string root = RetainedWindowsPath.RequireCanonicalPath(sourceRoot, false);
            string work = RetainedWindowsPath.RequireCanonicalPath(context.Work, false);
            string inputs = Path.Combine(work, "reader-inputs");
            string outputDirectory = Path.Combine(work, "reader-production");
            var paths = Sources.Select(item => RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, item.Relative), false)).ToArray();
            sources = RetainedBuildInputs.Open(paths);
            sources.Use(rows => {
                if (rows.Count != Sources.Length) throw new InvalidDataException("The fixed helper sources are incomplete.");
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Bytes != Sources[i].Bytes || rows[i].Sha256 != Sources[i].Sha)
                        throw new InvalidDataException("A fixed helper source differs from its reviewed bytes.");
            });
            compilation = CortexNuGetContentHashLoadContext.CaptureFixedCompilationReferences(sdk);
            runtime = CortexNuGetContentHashLoadContext.CaptureFixedHostImplementations();
            OpenNewDirectory(inputs); OpenNewDirectory(outputDirectory);
            // The closed environment points the child at this private path;
            // do not let it inherit or fall back to an unrelated system temp.
            OpenNewDirectory(Path.Combine(work, "temp"));
            var stagedPaths = new List<string>();
            sources.WithBorrowedObjects((rows, _, files) => {
                for (int i = 0; i < rows.Count; i++) {
                    string target = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(inputs, Sources[i].Name), false);
                    stagedPins.Add(CortexPinnedBuildCopy.Create(target, files[i], rows[i].Bytes, rows[i].Sha256));
                    stagedPaths.Add(target);
                }
            });
            var refs = new List<string>();
            compilation.Use(rows => refs.AddRange(rows.Select(row => row.Path)));
            if (refs.Count is < 1 or > 128) throw new InvalidDataException("Fixed compiler references exceed their bound.");
            byte[] refBytes = new UTF8Encoding(false, true).GetBytes(string.Join('\n', refs) + "\n");
            if (refBytes.Length > 65536) throw new InvalidDataException("Fixed compiler references exceed their byte bound.");
            string refInput = Path.Combine(inputs, "references-input.txt");
            string refPath = Path.Combine(inputs, "references.txt");
            using (var writer = new FileStream(refInput, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read)) {
                RetainedWindowsPath.RequireKind(writer.SafeFileHandle, false);
                CortexPublicationAccessPolicy.RequireHeldObject(writer.SafeFileHandle);
                writer.Write(refBytes); writer.Flush(true);
                stagedPins.Add(CortexPinnedBuildCopy.Create(refPath, writer.SafeFileHandle, refBytes.Length, Convert.ToHexStringLower(SHA256.HashData(refBytes))));
            }
            stagedPaths.Add(refPath);
            string pwsh = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"), false);
            childInputs = RetainedBuildInputs.Open(stagedPaths.Concat(refs).Append(pwsh));
            childInputs.RequireHeldFilesUnder(inputs, CortexPublicationAccessPolicy.RequireHeldObject);
            childInputs.WithBorrowedObjects((actual, _, actualFiles) => {
                if (actual.Count != stagedPaths.Count + refs.Count + 1) throw new IOException("Fixed child inputs are incomplete.");
                for (int i = 0; i < stagedPins.Count; i++) CortexBuildContextIdentity.RequireSameFile(stagedPins[i].SafeFileHandle, actualFiles[i]);
                compilation!.WithBorrowedObjects((expected, _, expectedFiles) => {
                    if (expected.Count != refs.Count) throw new IOException("Compiler reference custody changed.");
                    for (int i = 0; i < refs.Count; i++) CortexBuildContextIdentity.RequireSameFile(expectedFiles[i], actualFiles[stagedPaths.Count + i]);
                });
                host.WithBorrowedHandles((hostRows, _, hostFiles) => {
                    int index = -1;
                    for (int i = 0; i < hostRows.Count; i++) if (string.Equals(hostRows[i].Path, pwsh, StringComparison.OrdinalIgnoreCase)) { if (index >= 0) throw new IOException("Duplicate fixed host."); index = i; }
                    if (index < 0) throw new IOException("The actual host is outside the held machine tree.");
                    CortexBuildContextIdentity.RequireSameFile(hostFiles[index], actualFiles[^1]);
                });
            });
            string script = Path.Combine(inputs, Sources[4].Name);
            migration.RequireCurrent();
            settings.RequireCurrent();
            var env = CortexFixedSdkEnvironment.Create(context, defaults, settings);
            try {
                var start = OwnedBuildProcess.Start(operation, pwsh,
                    ["-NoLogo", "-NoProfile", "-NonInteractive", "-File", script], work, env, childInputs, this);
                owner = start.Owner;
            } finally { owner ??= OwnedBuildProcess.FindFor(operation, this); }
            if (owner is null) throw new IOException("The fixed compiler owner could not be retained.");
        }
    }

    public void RequireHeld() { lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); } }

    internal OwnedBuildObservation Observe(TimeSpan timeout, CancellationToken cancellation)
    {
        OwnedBuildProcess actual;
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing || owner is null) throw new InvalidOperationException("The fixed compiler cannot be observed.");
            observing = true; actual = owner;
        }
        try {
            var state = actual.Observe(timeout, cancellation);
            lock (gate) {
                lastObservation = state;
                if (state.State is OwnedBuildState.Completed or OwnedBuildState.Stopped or OwnedBuildState.CaptureFailed or OwnedBuildState.NeverStarted) terminal = true;
                if (state.State != OwnedBuildState.Completed || state.ExitCode != 0 || qualified) return state;
                if (captureAttempted) throw new InvalidOperationException("The fixed helper output capture already failed and cannot be replayed.", captureFailure);
                captureAttempted = true;
                try {
                    if (state.StdoutTruncated || state.StderrTruncated) throw new InvalidDataException("Compiler diagnostic capture was truncated.");
                    var warnings = ParseWarnings(state.Stdout);
                    CortexNuGetContentHashLoadContext.RequireCompilerWarnings(sdk, compilation!, runtime!, warnings);
                    actual.WithSuccessfulTerminal(this, () => {
                        string path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "reader-production", "CortexNuGetContentHashHelper.dll"), false);
                        output = RetainedBuildInputs.Open([path]);
                        output.RequireHeldFilesUnder(Path.Combine(context.Work, "reader-production"), CortexPublicationAccessPolicy.RequireHeldObject);
                    });
                    qualified = true;
                } catch (Exception error) { captureFailure = error; throw; }
                return state;
            }
        } finally { lock (gate) { observing = false; } }
    }

    // Diagnostics only. A snapshot never grants generation authority and may
    // predate a later failed observation; callers must label it accordingly.
    internal OwnedBuildObservation? LastObservation { get { lock (gate) return lastObservation; } }

    internal bool RequestStop()
    {
        OwnedBuildProcess actual;
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            actual = owner ?? throw new InvalidOperationException("The fixed compiler owner is unavailable.");
        }
        return actual.RequestStop();
    }

    internal static IReadOnlyList<string> ParseWarnings(byte[] bytes)
    {
        var warnings = new List<string>();
        int? declaredCount = null;
        foreach (string line in new UTF8Encoding(false, true).GetString(bytes).Split('\n')) {
            string text = line.TrimEnd('\r');
            const string prefix = "PEGASUS_WARNING_V1:";
            const string countPrefix = "PEGASUS_WARNING_COUNT_V1:";
            if (text.StartsWith(countPrefix, StringComparison.Ordinal)) {
                string number = text[countPrefix.Length..];
                if (declaredCount is not null || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                    count is < 0 or > 128 || count.ToString(CultureInfo.InvariantCulture) != number)
                    throw new InvalidDataException("Compiler warning count is invalid.");
                declaredCount = count;
                continue;
            }
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (declaredCount is not null || warnings.Count >= 128 || text.Length > 8192)
                throw new InvalidDataException("Compiler warning frames are out of order or exceed their bound.");
            string encoded = text[prefix.Length..];
            byte[] decoded = Convert.FromBase64String(encoded);
            if (Convert.ToBase64String(decoded) != encoded) throw new InvalidDataException("A compiler warning frame is not canonical.");
            warnings.Add(new UTF8Encoding(false, true).GetString(decoded));
        }
        if (declaredCount is null || declaredCount != warnings.Count)
            throw new InvalidDataException("Compiler warning frames are incomplete.");
        return warnings.AsReadOnly();
    }

    // Only the real successfully observed owner can supply its exact retained
    // output and context to the production reader; no caller metadata mints it.
    internal CortexNuGetContentHashLoadContext OpenProductionReader()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!qualified || output is null || runtime is null || owner is null || observing)
                throw new InvalidOperationException("The exact helper generation is not qualified.");
            lock (ReaderGate) {
                if (retainedReaderOwner is not null || readerEntered) throw new InvalidOperationException("A production reader was already attempted.");
                retainedReaderOwner = this;
                readerEntered = true;
            }
            productionReader = CortexNuGetContentHashLoadContext.OpenProduction(this, sdk, output, runtime, context);
            return productionReader;
        }
    }

    internal CortexNuGetContentHashLoadContext GetProductionReader()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (ReaderGate) {
                if (!readerEntered || !ReferenceEquals(retainedReaderOwner, this) || productionReader is null)
                    throw new InvalidOperationException("The actual production reader is unavailable.");
                return productionReader;
            }
        }
    }

    internal void RequireProductionObjects(CortexFixedMachineToolSeed candidateSdk, RetainedBuildInputs candidateOutput,
        RetainedBuildInputs candidateRuntime, PrivateBuildContext candidateContext)
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!qualified || !ReferenceEquals(sdk, candidateSdk) || !ReferenceEquals(output, candidateOutput) ||
                !ReferenceEquals(runtime, candidateRuntime) || !ReferenceEquals(context, candidateContext))
                throw new InvalidOperationException("The production reader does not have the actual qualified helper objects.");
            lock (ReaderGate) {
                if (!readerEntered || !ReferenceEquals(retainedReaderOwner, this))
                    throw new InvalidOperationException("The production reader owner was not retained before entry.");
            }
            GC.KeepAlive(session);
        }
    }

    internal bool CanRelease { get { lock (gate) return !readerEntered && !observing && (owner is null || terminal); } }
    internal void SealForParentRelease()
    {
        lock (gate) {
            if (released) return;
            if (disposed) throw new InvalidOperationException("The helper is already sealed by another release.");
            if (readerEntered || observing || owner is not null && !terminal)
                throw new InvalidOperationException("The helper is in use, active, or unknown.");
            disposed = true;
            parentSealed = true;
        }
    }

    internal void ReleaseAfterParentSeal()
    {
        lock (gate) {
            if (released) return;
            if (!parentSealed) throw new InvalidOperationException("The helper was not sealed for its parent.");
            released = true;
            ReleaseCore();
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (released) return;
            if (disposed) throw new InvalidOperationException("The helper is sealed for parent release.");
            if (readerEntered) throw new InvalidOperationException("The production reader owns this session until host exit.");
            if (observing || owner is not null && !terminal) throw new InvalidOperationException("The exact helper child is active or unknown.");
            disposed = true;
            released = true;
            ReleaseCore();
        }
    }

    private void ReleaseCore()
    {
        var errors = new List<Exception>();
        try { output?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { owner?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { childInputs?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { runtime?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { compilation?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { sources?.Dispose(); } catch (Exception error) { errors.Add(error); }
        for (int i = stagedPins.Count - 1; i >= 0; --i) try { stagedPins[i].Dispose(); } catch (Exception error) { errors.Add(error); }
        for (int i = directories.Count - 1; i >= 0; --i) try { directories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
        if (errors.Count != 0) throw new AggregateException("Fixed helper cleanup failed.", errors);
    }

    private void OpenNewDirectory(string path)
    {
        path = RetainedWindowsPath.RequireCanonicalPath(path, false);
        if (!CreateDirectory(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error(), "The fixed helper directory exists or is unavailable.");
        var handle = RetainedWindowsPath.OpenDirectory(path);
        try { CortexPublicationAccessPolicy.RequireHeldObject(handle); directories.Add(handle); } catch { handle.Dispose(); throw; }
    }
    [DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
}
