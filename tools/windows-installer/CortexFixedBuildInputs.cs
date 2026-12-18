using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Predispatch ownership only. The public/production path remains unavailable
// until a fixed, owned helper generation, host closure, feed, restore and
// output contract are all qualified. These objects alone authorize no process.
internal sealed class CortexFixedBuildInputs : IDisposable
{
    private static readonly object RetentionGate = new();
    private static CortexFixedBuildInputs? clrRetained;
    private readonly object gate = new();
    private readonly CortexFixedSourceInputs source;
    private readonly CortexFixedMachineToolSeed seed;
    private readonly CortexFixedDotnetTree dotnet;
    private readonly CortexFixedDotnetTree host;
    private readonly CortexFixedMachineDefaults defaults;
    private readonly CortexFixedNuGetMigrationMarker migration;
    private readonly CortexFixedNuGetUserSettings settings;
    private readonly PrivateBuildContext context;
    private readonly CortexFixedSourceProjection projection;
    private readonly string sourceRoot;
    private CortexFixedHelperGeneration? helper;
    private CortexFixedPackageFeed? feed;
    private CortexFixedRestoreGeneration? restore;
    private CortexBootstrapGeneration? build;
    private bool feedAttempted;
    private bool disposed, enteredClr;

    private CortexFixedBuildInputs(CortexFixedSourceInputs source, CortexFixedMachineToolSeed seed,
        CortexFixedDotnetTree dotnet, CortexFixedDotnetTree host, CortexFixedMachineDefaults defaults, CortexFixedNuGetMigrationMarker migration, CortexFixedNuGetUserSettings settings, PrivateBuildContext context,
        CortexFixedSourceProjection projection, string sourceRoot)
    { this.source = source; this.seed = seed; this.dotnet = dotnet; this.host = host; this.defaults = defaults; this.migration = migration; this.settings = settings; this.context = context; this.projection = projection; this.sourceRoot = sourceRoot; }

    internal static CortexFixedBuildInputs OpenFixed(string sourceRoot) =>
        throw new NotSupportedException("Fixed helper generation and the complete offline build input contract are not yet qualified.");

#if CORTEX_OWNED_HELPER_QUALIFIER
    // A separately compiled qualifier uses the same actual acquisitions. It
    // does not enable the production entry or create synthetic authority.
    internal static CortexFixedBuildInputs AcquireForQualifier(string sourceRoot) => AcquireBeforeClr(sourceRoot);
#endif

    // This private acquisition is deliberately not connected to OpenFixed yet.
    // It admits actual objects, not caller lists or a claimed verification bit.
    private static CortexFixedBuildInputs AcquireBeforeClr(string sourceRoot)
    {
        CortexFixedSourceInputs? source = null;
        CortexFixedMachineToolSeed? seed = null;
        CortexFixedDotnetTree? dotnet = null;
        CortexFixedDotnetTree? host = null;
        CortexFixedMachineDefaults? defaults = null;
        CortexFixedNuGetMigrationMarker? migration = null;
        CortexFixedNuGetUserSettings? settings = null;
        PrivateBuildContext? context = null;
        CortexFixedSourceProjection? projection = null;
        try {
            source = CortexFixedSourceInputs.OpenFixed(sourceRoot);
            seed = CortexFixedMachineToolSeed.OpenFixed();
            dotnet = CortexFixedDotnetTree.OpenFixed();
            host = CortexFixedDotnetTree.OpenPowerShellFixed();
            defaults = CortexFixedMachineDefaults.OpenFixed();
            migration = CortexFixedNuGetMigrationMarker.OpenFixed();
            settings = CortexFixedNuGetUserSettings.OpenFixed();
            context = PrivateBuildContext.Open(PrivateBuildSlot.CortexX64,
                CortexPublicationAccessPolicy.RequireHeldAncestor, CortexPublicationAccessPolicy.RequireHeldObject);
            projection = CortexFixedSourceProjection.Create(source, context);
            var owner = new CortexFixedBuildInputs(source, seed, dotnet, host, defaults, migration, settings, context, projection, sourceRoot);
            source = null; seed = null; dotnet = null; host = null; defaults = null; migration = null; settings = null; context = null; projection = null;
            return owner;
        } catch (Exception original) {
            var failures = new List<Exception> { original };
            try { projection?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { context?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { settings?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { migration?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { defaults?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { host?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { dotnet?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { seed?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { source?.Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 1) throw new AggregateException("Fixed build-input acquisition and cleanup failed.", failures);
            throw;
        }
    }

    // Only this actual owner can start the one fixed helper generation. It is
    // retained here before staging or process creation, including failure paths.
    internal CortexFixedHelperGeneration StartFixedHelper()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (helper is not null) throw new InvalidOperationException("This fixed session already attempted its helper.");
            helper = new CortexFixedHelperGeneration(this, context, seed, host, defaults, migration, settings, sourceRoot);
            helper.Start();
            return helper;
        }
    }

    internal CortexFixedHelperGeneration RecoverFixedHelper()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            return helper ?? throw new InvalidOperationException("No fixed helper attempt exists in this session.");
        }
    }

    // Uses only the session's actual entered reader and context; no caller
    // stream, package list, path or verification claim enters this factory.
    internal void CreateFixedFeed()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (feedAttempted) throw new InvalidOperationException("The fixed package feed cannot be replayed.");
            var actual = helper ?? throw new InvalidOperationException("The actual helper is unavailable.");
            var reader = actual.GetProductionReader();
            feedAttempted = true;
            feed = CortexFixedPackageFeed.Create(reader, context);
        }
    }

    internal CortexFixedRestoreGeneration StartFixedRestore()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (restore is not null) throw new InvalidOperationException("This fixed session already attempted its restore.");
            var actualFeed = feed ?? throw new InvalidOperationException("The actual fixed feed is unavailable.");
            var actualReader = (helper ?? throw new InvalidOperationException("The actual helper is unavailable.")).GetProductionReader();
            restore = new CortexFixedRestoreGeneration(this, context, dotnet, projection, actualFeed, actualReader, defaults, migration, settings);
            restore.Start();
            return restore;
        }
    }

    internal CortexFixedRestoreGeneration RecoverFixedRestore()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            return restore ?? throw new InvalidOperationException("No fixed restore attempt exists in this session.");
        }
    }

    internal CortexBootstrapGeneration StartFixedBuild()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (build is not null) throw new InvalidOperationException("This fixed session already attempted its build.");
            var actualRestore = restore ?? throw new InvalidOperationException("The actual fixed restore is unavailable.");
            var candidate = new CortexBootstrapGeneration(this, context, actualRestore, projection, dotnet, host, defaults, migration, settings);
            actualRestore.BindFixedBuild(candidate);
            build = candidate;
            build.Start();
            return build;
        }
    }

    internal CortexBootstrapGeneration RecoverFixedBuild()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            return build ?? throw new InvalidOperationException("No fixed build attempt exists in this session.");
        }
    }

    // The owner must be strongly rooted before entering a noncollectible CLR
    // loader. An entered loader may retain these objects until process exit;
    // no failed dispatch, timeout or unload request makes disposal safe.
    private void RetainBeforeClr()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (RetentionGate) {
                if (enteredClr || clrRetained is not null) throw new InvalidOperationException("This host already retained a fixed build input owner.");
                clrRetained = this;
                enteredClr = true;
            }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (disposed) return;
            if (enteredClr) throw new InvalidOperationException("Fixed build inputs remain held until their CLR host exits.");
            if (build is not null) throw new InvalidOperationException("Fixed build inputs remain held with their build attempt.");
            // The helper is sealed while the parent gate is held. A failed
            // precondition leaves every parent object usable and retained.
            helper?.SealForParentRelease();
            disposed = true;
            var failures = new List<Exception>();
            // A restore can only be created after reader entry, for which the
            // helper seal above refuses. A later lock-handoff design must handle
            // its lifetime explicitly before changing this invariant.
            try { feed?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { helper?.ReleaseAfterParentSeal(); } catch (Exception error) { failures.Add(error); }
            try { projection.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { context.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { settings.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { migration.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { defaults.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { host.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { dotnet.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { seed.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { source.Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Fixed build-input custody release failed.", failures);
        }
    }
}
