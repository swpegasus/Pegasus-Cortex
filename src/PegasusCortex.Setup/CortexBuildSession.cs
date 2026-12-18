using Pegasus.InstallerBuild.Shared;
using Pegasus.Cortex.Build;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.Cortex.Setup;

internal sealed record CortexBuildDispatch(OwnedBuildState State, int ErrorCode);

// Product-owned lifetime, not a generic admission flag. Only the real signed
// product factory can create a session. The process owner retains this object
// strongly while active/unknown; a caller cannot release either lease early.
internal sealed class CortexBuildSession : IBuildAdmissionLifetime, IDisposable
{
    private readonly object gate = new();
    private readonly PrivateBuildContext context;
    private readonly CortexAdmittedProductLease product;
    private OwnedBuildProcess? process;
    private bool observing, terminal, disposed;

    private CortexBuildSession(PrivateBuildContext context, CortexAdmittedProductLease product)
    { this.context = context; this.product = product; }

    internal static CortexBuildSession Open(string admittedProductRoot, SafeFileHandle priorRoot, SafeFileHandle priorWork)
    {
        ArgumentNullException.ThrowIfNull(priorRoot);
        ArgumentNullException.ThrowIfNull(priorWork);
        var context = PrivateBuildContext.Open(PrivateBuildSlot.CortexX64,
            CortexPublicationAccessPolicy.RequireHeldAncestor, CortexPublicationAccessPolicy.RequireHeldObject);
        try {
            // Both actual prior handles must remain held by their owner for this
            // synchronous comparison; only then may the real verifier open.
            context.WithIdentityHandles((root, work) => CortexBuildContextIdentity.RequireSameObjects(priorRoot, priorWork, root, work));
            return new(context, CortexAdmittedProductLease.Open(admittedProductRoot));
        }
        catch (Exception original)
        {
            try { context.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException("Build session admission and cleanup failed.", original, cleanup); }
            throw;
        }
    }

    internal string WorkDirectory { get { lock (gate) { RequireHeld(); return context.Work; } } }
    internal string NsisCache { get { lock (gate) { RequireHeld(); return context.NsisCache; } } }

    public void RequireHeld()
    {
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); }
    }

    internal CortexBuildDispatch Start(Guid operationId, string executable, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment, RetainedBuildInputs inputs)
    {
        lock (gate)
        {
            RequireHeld();
            if (process is not null) throw new InvalidOperationException("The prior build process has not been released.");
            try
            {
                var result = OwnedBuildProcess.Start(operationId, executable, arguments, context.Work, environment, inputs, this);
                process = result.Owner;
                terminal = false;
                return new(result.State, result.ErrorCode);
            }
            catch
            {
                // A registered owner may exist even if dispatch could not
                // return normally. Retain its exact session until observed.
                process = OwnedBuildProcess.FindFor(operationId, this);
                terminal = false;
                throw;
            }
        }
    }

    internal OwnedBuildObservation Observe(TimeSpan timeout, CancellationToken cancellationToken)
    {
        OwnedBuildProcess owner;
        lock (gate)
        {
            RequireHeld();
            if (observing) throw new InvalidOperationException("A build observation is already active.");
            owner = process ?? throw new InvalidOperationException("No build process is owned by this session.");
            observing = true;
        }
        try
        {
            var result = owner.Observe(timeout, cancellationToken);
            lock (gate)
                terminal = result.State is OwnedBuildState.NeverStarted or OwnedBuildState.Completed or
                    OwnedBuildState.Stopped or OwnedBuildState.CaptureFailed;
            return result;
        }
        finally { lock (gate) observing = false; }
    }

    internal bool RequestStop()
    {
        lock (gate) { RequireHeld(); return process?.RequestStop() ?? false; }
    }

    internal void ReleaseTerminalProcess()
    {
        lock (gate)
        {
            RequireHeld();
            if (observing || !terminal || process is null) throw new InvalidOperationException("Build process is active or not proven terminal.");
            process.Dispose();
            process = null;
            terminal = false;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (observing || process is not null) throw new InvalidOperationException("An active or unreleased build process retains the session.");
            disposed = true;
            var failures = new List<Exception>();
            try { product.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { context.Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Build session custody release failed.", failures);
        }
    }
}
