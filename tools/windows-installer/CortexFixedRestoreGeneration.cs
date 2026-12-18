using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// One fixed offline restore process. A successful exit is only process
// evidence: it does not admit extracted files or authorize a build.
internal sealed partial class CortexFixedRestoreGeneration : IBuildAdmissionLifetime, IDisposable
{
    private readonly object gate = new();
    private readonly CortexFixedBuildInputs session;
    private readonly PrivateBuildContext context;
    private readonly CortexFixedDotnetTree dotnet;
    private readonly CortexFixedSourceProjection source;
    private readonly CortexFixedPackageFeed feed;
    private readonly CortexNuGetContentHashLoadContext reader;
    private readonly CortexFixedMachineDefaults defaults;
    private readonly CortexFixedNuGetMigrationMarker migration;
    private readonly CortexFixedNuGetUserSettings settings;
    private readonly Guid operation = Guid.NewGuid();
    private readonly List<SafeFileHandle> directories = [];
    private RetainedBuildInputs? childInputs;
    private OwnedBuildProcess? owner;
    private OwnedBuildObservation? lastObservation;
    private bool started, observing, terminal, disposed;

    internal CortexFixedRestoreGeneration(CortexFixedBuildInputs session, PrivateBuildContext context,
        CortexFixedDotnetTree dotnet, CortexFixedSourceProjection source, CortexFixedPackageFeed feed,
        CortexNuGetContentHashLoadContext reader, CortexFixedMachineDefaults defaults, CortexFixedNuGetMigrationMarker migration, CortexFixedNuGetUserSettings settings)
    { this.session = session; this.context = context; this.dotnet = dotnet; this.source = source; this.feed = feed; this.reader = reader; this.defaults = defaults; this.migration = migration; this.settings = settings; }

    internal void Start()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started) throw new InvalidOperationException("The fixed restore cannot be replayed.");
            started = true;
            string work = RetainedWindowsPath.RequireCanonicalPath(context.Work, false);
            foreach (string name in new[] { "dotnet-home", "nuget-packages", "nuget-http-cache", "nuget-plugins-cache", "nuget-scratch", "sdk-artifacts" })
                OpenNewDirectory(Path.Combine(work, name));
            var plan = CortexFixedSdkStagePlan.Create(context);
            string projectionRoot = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(work, "source-projection"), false);
            string[] selected = [
                RetainedWindowsPath.RequireCanonicalPath(Path.Combine(projectionRoot, "src", "PegasusCortex.Setup", "PegasusCortex.Setup.csproj"), false),
                RetainedWindowsPath.RequireCanonicalPath(Path.Combine(projectionRoot, "offline-nuget.config"), false),
                RetainedWindowsPath.RequireCanonicalPath(Path.Combine(projectionRoot, "global.json"), false)
            ];
            source.WithHeldFiles((sourceRows, _, sourceFiles) => feed.WithBorrowedObjects((feedRows, _, feedFiles) =>
                dotnet.WithBorrowedHandles((toolRows, _, toolFiles) => {
                    if (feedRows.Count != 10 || feedFiles.Count != feedRows.Count) throw new InvalidDataException("The actual fixed feed is incomplete.");
                    int[] sourceIndices = selected.Select(path => FindUnique(sourceRows, path)).ToArray();
                    int hostIndex = FindUnique(toolRows, plan.Host);
                    var paths = selected.Concat(feedRows.Select(row => row.Path)).Append(plan.Host).ToArray();
                    childInputs = RetainedBuildInputs.Open(paths);
                    childInputs.WithBorrowedObjects((actual, _, handles) => {
                        if (actual.Count != paths.Length) throw new IOException("Fixed restore inputs are incomplete.");
                        for (int i = 0; i < selected.Length; i++)
                            CortexBuildContextIdentity.RequireSameFile(sourceFiles[sourceIndices[i]], handles[i]);
                        for (int i = 0; i < feedRows.Count; i++)
                            CortexBuildContextIdentity.RequireSameFile(feedFiles[i], handles[selected.Length + i]);
                        CortexBuildContextIdentity.RequireSameFile(toolFiles[hostIndex], handles[^1]);
                    });
                })));
            try {
                migration.RequireCurrent();
                settings.RequireCurrent();
                var environment = CortexFixedSdkEnvironment.Create(context, defaults, settings);
                RequireFixedProjectUserFilesAbsent();
                var start = OwnedBuildProcess.Start(operation, plan.Host, plan.Restore, plan.WorkingDirectory,
                    environment, childInputs ?? throw new IOException("Fixed restore inputs were not retained."), this);
                owner = start.Owner;
            } finally { owner ??= OwnedBuildProcess.FindFor(operation, this); }
            if (owner is null) throw new IOException("The exact restore process owner could not be retained.");
        }
    }

    private static int FindUnique(IReadOnlyList<RetainedBuildInput> rows, string path)
    {
        int result = -1;
        for (int i = 0; i < rows.Count; i++) if (string.Equals(rows[i].Path, path, StringComparison.OrdinalIgnoreCase)) {
            if (result >= 0) throw new InvalidDataException("A fixed restore input is duplicated.");
            result = i;
        }
        return result >= 0 ? result : throw new InvalidDataException("A fixed restore input is missing.");
    }

    // NuGet/MSBuild can import a project-local .user file even with the
    // fixed profile's other auto-imports disabled. The projection's held
    // project files and ancestors bind both parent namespaces during checks.
    internal void RequireFixedProjectUserFilesAbsent()
    {
        source.WithHeldFiles((rows, _, handles) => {
            foreach (string name in new[] { "PegasusCortex.Product", "PegasusCortex.Setup" }) {
                string project = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(context.Work, "source-projection", "src", name, name + ".csproj"), false);
                int index = FindUnique(rows, project);
                using (var current = RetainedWindowsPath.OpenRetainedEntry(project, 0x80000000))
                    CortexBuildContextIdentity.RequireSameFile(handles[index], current);
                string userFile = RetainedWindowsPath.RequireCanonicalPath(project + ".user", false);
                if (GetFileAttributes(userFile) != uint.MaxValue) throw new InvalidDataException("A fixed project-local user import exists.");
                int error = Marshal.GetLastWin32Error();
                if (error != 2) throw new Win32Exception(error, "A fixed project-local user import cannot be inspected.");
            }
        });
    }

    public void RequireHeld() { lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); GC.KeepAlive(session); } }

    internal OwnedBuildObservation Observe(TimeSpan timeout, CancellationToken cancellation)
    {
        OwnedBuildProcess actual;
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing || owner is null) throw new InvalidOperationException("The fixed restore cannot be observed.");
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
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); actual = owner ?? throw new InvalidOperationException("The fixed restore owner is unavailable."); }
        return actual.RequestStop();
    }

    public void Dispose()
    {
        lock (gate) {
            if (disposed) return;
            if (boundBuild is not null || observing || owner is not null && !terminal) throw new InvalidOperationException("The fixed restore is active, unknown, or retained by its fixed build.");
            disposed = true;
            var errors = new List<Exception>();
            try { fixedBuildInputs?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { restoredPackages?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { owner?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { childInputs?.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (int i = directories.Count - 1; i >= 0; --i) try { directories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Fixed restore custody release failed.", errors);
        }
    }

    private void OpenNewDirectory(string path)
    {
        path = RetainedWindowsPath.RequireCanonicalPath(path, false);
        if (!CreateDirectory(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error(), "A fixed restore directory exists or is unavailable.");
        var handle = RetainedWindowsPath.OpenDirectory(path);
        try { CortexPublicationAccessPolicy.RequireHeldObject(handle); directories.Add(handle); } catch { handle.Dispose(); throw; }
    }

    [DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
    [DllImport("kernel32.dll", EntryPoint="GetFileAttributesW", CharSet=CharSet.Unicode, SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileAttributes(string path);
}
