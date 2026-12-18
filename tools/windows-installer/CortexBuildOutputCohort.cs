using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;
using Pegasus.Cortex.Setup;

namespace Pegasus.Cortex.Build;

// One parent-owned fixed build attempt. The parent retains the real restore,
// source, package, SDK and settings owners through terminal or Unknown.
internal sealed class CortexBootstrapGeneration : IBuildAdmissionLifetime
{
    private readonly object gate = new();
    private readonly CortexFixedBuildInputs parent;
    private readonly PrivateBuildContext context;
    private readonly CortexFixedRestoreGeneration restore;
    private readonly CortexFixedSourceProjection source;
    private readonly CortexFixedDotnetTree dotnet;
    private readonly CortexFixedDotnetTree host;
    private readonly CortexFixedMachineDefaults defaults;
    private readonly CortexFixedNuGetMigrationMarker migration;
    private readonly CortexFixedNuGetUserSettings settings;
    private readonly Guid operation = Guid.NewGuid();
    private RetainedBuildInputs? launchInputs;
    private OwnedBuildProcess? owner;
    private OwnedBuildObservation? lastObservation;
    private CortexBuildOutputCohort? output;
    private CortexBuildOutputMetadata? metadata;
    private CortexBuildLoadContext.ManagedPlan? managedPlan;
    private bool started, observing, terminal, captureAttempted, metadataAttempted, managedPlanAttempted, sealedForRelease, released;

    internal CortexBootstrapGeneration(CortexFixedBuildInputs parent, PrivateBuildContext context,
        CortexFixedRestoreGeneration restore, CortexFixedSourceProjection source, CortexFixedDotnetTree dotnet, CortexFixedDotnetTree host,
        CortexFixedMachineDefaults defaults, CortexFixedNuGetMigrationMarker migration, CortexFixedNuGetUserSettings settings)
    { this.parent = parent; this.context = context; this.restore = restore; this.source = source; this.dotnet = dotnet; this.host = host;
      this.defaults = defaults; this.migration = migration; this.settings = settings; }

    internal static CortexBootstrapGeneration StartFixed() =>
        throw new NotSupportedException("The production build entry remains unqualified.");

    internal void Start()
    {
        lock (gate) {
            if (started || sealedForRelease || released) throw new InvalidOperationException("The fixed build cannot be replayed.");
            started = true;
            var plan = CortexFixedSdkStagePlan.Create(context);
            string project = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "source-projection", "src", "PegasusCortex.Setup", "PegasusCortex.Setup.csproj"), false);
            restore.WithQualifiedBuildInputs(this, (generatedRows, generatedHandles) => {
                source.WithHeldFiles((sourceRows, _, sourceHandles) => dotnet.WithBorrowedHandles((toolRows, _, toolHandles) => {
                    int projectIndex = FindUnique(sourceRows, project), hostIndex = FindUnique(toolRows, plan.Host);
                    string[] paths = generatedRows.Select(row => row.Path).Append(project).Append(plan.Host).ToArray();
                    launchInputs = RetainedBuildInputs.Open(paths);
                    launchInputs.WithBorrowedObjects((actual, _, handles) => {
                        if (actual.Count != paths.Length) throw new IOException("The fixed build launch cohort is incomplete.");
                        for (int i = 0; i < generatedRows.Count; i++)
                            CortexBuildContextIdentity.RequireSameFile(generatedHandles[i], handles[FindUnique(actual, generatedRows[i].Path)]);
                        CortexBuildContextIdentity.RequireSameFile(sourceHandles[projectIndex], handles[FindUnique(actual, project)]);
                        CortexBuildContextIdentity.RequireSameFile(toolHandles[hostIndex], handles[FindUnique(actual, plan.Host)]);
                    });
                }));
                migration.RequireCurrent(); settings.RequireCurrent();
                var environment = CortexFixedSdkEnvironment.Create(context, defaults, settings);
                restore.RequireFixedProjectUserFilesAbsent();
                try {
                    var start = OwnedBuildProcess.Start(operation, plan.Host, plan.Build, plan.WorkingDirectory,
                        environment, launchInputs ?? throw new IOException("The fixed build launch cohort is unavailable."), this);
                    owner = start.Owner;
                    if (start.State == OwnedBuildState.NeverStarted && owner is null) terminal = true;
                } finally { owner ??= OwnedBuildProcess.FindFor(operation, this); }
                if (owner is null) throw new IOException("The exact fixed build process owner is unavailable.");
            });
        }
    }

    private static int FindUnique(IReadOnlyList<RetainedBuildInput> rows, string path)
    {
        int found = -1;
        for (int i = 0; i < rows.Count; i++) if (string.Equals(rows[i].Path, path, StringComparison.OrdinalIgnoreCase)) {
            if (found >= 0) throw new InvalidDataException("A fixed build input is duplicated."); found = i;
        }
        return found >= 0 ? found : throw new InvalidDataException("A fixed build input is missing.");
    }

    public void RequireHeld() { lock (gate) { if (sealedForRelease || released) throw new InvalidOperationException("Fixed build custody is unavailable."); GC.KeepAlive(parent); } }

    internal OwnedBuildObservation Observe(TimeSpan timeout, CancellationToken cancellation)
    {
        OwnedBuildProcess actual;
        lock (gate) {
            if (sealedForRelease || released || observing || owner is null) throw new InvalidOperationException("The fixed build cannot be observed.");
            observing = true; actual = owner;
        }
        try {
            var result = actual.Observe(timeout, cancellation);
            lock (gate) {
                lastObservation = result;
                if (result.State is OwnedBuildState.Completed or OwnedBuildState.Stopped or OwnedBuildState.CaptureFailed or OwnedBuildState.NeverStarted) terminal = true;
                return result;
            }
        } finally { lock (gate) { observing = false; } }
    }

    internal OwnedBuildObservation? LastObservation { get { lock (gate) return lastObservation; } }
    internal bool RequestStop()
    {
        OwnedBuildProcess actual;
        lock (gate) { if (sealedForRelease || released) throw new InvalidOperationException("Fixed build custody is unavailable."); actual = owner ?? throw new InvalidOperationException("The fixed build owner is unavailable."); }
        return actual.RequestStop();
    }

    internal void CaptureOutput()
    {
        lock (gate) {
            if (sealedForRelease || released || observing || owner is null || captureAttempted) throw new InvalidOperationException("The fixed build output cannot be captured.");
            captureAttempted = true;
            output = CortexBuildOutputCohort.Capture(this);
        }
    }

    internal void PrepareOutputMetadata()
    {
        lock (gate) {
            if (sealedForRelease || released || observing || output is null || metadataAttempted)
                throw new InvalidOperationException("The fixed build metadata cannot be prepared.");
            metadataAttempted = true;
            metadata = CortexBuildOutputMetadata.Prepare(output);
        }
    }

    internal string MetadataStatus
    {
        get { lock (gate) return metadata is null ? "No retained output metadata." : metadata.Status; }
    }

    internal void PrepareManagedHostPlan()
    {
        lock (gate) {
            if (sealedForRelease || released || observing || output is null || metadata is null || managedPlanAttempted)
                throw new InvalidOperationException("The fixed managed host plan cannot be prepared.");
            managedPlanAttempted = true;
            managedPlan = CortexBuildLoadContext.PrepareManagedPlan(output, metadata, host, dotnet);
        }
    }

    internal string ManagedHostPlanStatus
    {
        get { lock (gate) return managedPlan is null ? "No retained managed host metadata plan." : managedPlan.Status; }
    }

    internal void SealForParentRelease()
    {
        lock (gate) {
            if (observing || owner is not null && !terminal) throw new InvalidOperationException("The fixed build is active or unknown.");
            sealedForRelease = true;
        }
    }

    internal void ReleaseAfterParentSeal()
    {
        lock (gate) {
            if (!sealedForRelease) throw new InvalidOperationException("The fixed build was not sealed.");
            if (released) return; released = true;
            var errors = new List<Exception>();
            try { output?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { owner?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { launchInputs?.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Fixed build custody release failed.", errors);
        }
    }

    internal void WithSuccessfulGeneration(Action<PrivateBuildContext> capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        lock (gate)
        {
            if (sealedForRelease || released) throw new InvalidOperationException("Fixed build custody is unavailable.");
            var actual = owner ?? throw new InvalidOperationException("No exact owned bootstrap generation exists.");
            actual.WithSuccessfulTerminal(this, () => capture(context));
        }
    }
}

// Actual retained output files and context identity. It can only be created
// inside the exact bootstrap owner's successful-terminal callback. The closed
// framework-dependent/no-apphost output plan remains a candidate until the
// fixed SDK invocation and its restored inputs are independently qualified.
internal sealed class CortexBuildOutputCohort : IDisposable
{
    private static readonly string[] ClosedNames = [
        "PegasusCortex.Setup.dll", "PegasusCortex.Product.dll", "PegasusCortex.Setup.deps.json",
        "PegasusCortex.Setup.runtimeconfig.json", "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.batteries_v2.dll",
        "SQLitePCLRaw.core.dll", "SQLitePCLRaw.provider.e_sqlite3.dll", "e_sqlite3.dll",
        "PegasusCortex.Product.pdb", "PegasusCortex.Setup.pdb"
    ];
    private readonly object gate = new();
    private readonly SafeFileHandle outputDirectory;
    private readonly RetainedBuildInputs files;
    private readonly CortexBuildContextIdentity contextIdentity;
    private bool disposed, borrowing, loaderAttached;
    private CortexBuildOutputCohort(SafeFileHandle outputDirectory, RetainedBuildInputs files, CortexBuildContextIdentity contextIdentity)
    { this.outputDirectory = outputDirectory; this.files = files; this.contextIdentity = contextIdentity; }

    internal static CortexBuildOutputCohort Capture(CortexBootstrapGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        CortexBuildOutputCohort? result = null;
        generation.WithSuccessfulGeneration(context => {
            SafeFileHandle? directory = null;
            RetainedBuildInputs? retained = null;
            CortexBuildContextIdentity? identity = null;
            try {
                string root = CortexFixedSdkStagePlan.Create(context).SetupOutputDirectory;
                directory = RetainedWindowsPath.OpenDirectory(root);
                CortexPublicationAccessPolicy.RequireHeldObject(directory);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int count = 0;
                foreach (string entry in Directory.EnumerateFileSystemEntries(root)) {
                    if (++count > ClosedNames.Length || !names.Add(Path.GetFileName(entry) ?? throw new InvalidDataException("Output file name is unavailable.")))
                        throw new InvalidDataException("The actual build output exceeds or duplicates its closed candidate plan.");
                }
                if (count != ClosedNames.Length || !names.SetEquals(ClosedNames))
                    throw new InvalidDataException("The actual build output differs from its closed candidate plan.");
                retained = RetainedBuildInputs.Open(ClosedNames.Select(name => Path.Combine(root, name)));
                retained.RequireHeldFilesUnder(root, CortexPublicationAccessPolicy.RequireHeldObject);
                identity = CortexBuildContextIdentity.Capture(context);
                result = new CortexBuildOutputCohort(directory, retained, identity);
                directory = null; retained = null; identity = null;
            } catch (Exception original) {
                var failures = new List<Exception> { original };
                try { identity?.Dispose(); } catch (Exception e) { failures.Add(e); }
                try { retained?.Dispose(); } catch (Exception e) { failures.Add(e); }
                try { directory?.Dispose(); } catch (Exception e) { failures.Add(e); }
                if (failures.Count > 1) throw new AggregateException("Build output capture and cleanup failed.", failures);
                throw;
            }
        });
        return result ?? throw new InvalidOperationException("Owned build output was not captured.");
    }

    // The callback is synchronous, and may inspect only the actual held rows
    // and borrow root/work handles; the cohort remains sole handle owner.
    internal void WithRows(Action<IReadOnlyList<RetainedBuildInput>> action)
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Output cohort callbacks cannot be nested.");
            borrowing = true;
            try { files.Use(action); } finally { borrowing = false; }
        }
    }

    internal void WithBorrowedFiles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Output cohort callbacks cannot be nested.");
            borrowing = true;
            try { files.WithBorrowedObjects((rows, _, handles) => action(rows, handles)); }
            finally { borrowing = false; }
        }
    }

    internal void WithContextIdentity(Action<SafeFileHandle, SafeFileHandle> action)
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Output cohort callbacks cannot be nested.");
            borrowing = true;
            try { contextIdentity.WithBorrowedHandles(action); } finally { borrowing = false; }
        }
    }

    internal void AttachLoader()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (loaderAttached) throw new InvalidOperationException("An output loader is already attached.");
            loaderAttached = true;
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing || loaderAttached) throw new InvalidOperationException("Output cohort cannot be released during a callback or active loader.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            try { contextIdentity.Dispose(); } catch (Exception e) { errors.Add(e); }
            try { files.Dispose(); } catch (Exception e) { errors.Add(e); }
            try { outputDirectory.Dispose(); } catch (Exception e) { errors.Add(e); }
            if (errors.Count != 0) throw new AggregateException("Build output cohort release failed.", errors);
        }
    }
}

