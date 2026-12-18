using Pegasus.Cortex.Build;
using Pegasus.InstallerBuild.Shared;

// Qualifier-only entry: every owner is real and the production entry stays
// held. The host roots this object before acquisition or child dispatch.
public sealed class CortexOwnedHelperFixture
{
    private readonly object gate = new();
    private CortexFixedBuildInputs? session;
    private CortexFixedHelperGeneration? helper;
    private CortexNuGetContentHashLoadContext? reader;
    private CortexFixedRestoreGeneration? restore;
    private CortexBootstrapGeneration? build;
    private bool attempted;

    public void AcquireAndStart(string sourceRoot)
    {
        lock (gate) {
            if (attempted) throw new InvalidOperationException("The fixed helper qualifier cannot be replayed.");
            attempted = true;
            session = CortexFixedBuildInputs.AcquireForQualifier(sourceRoot);
            try { helper = session.StartFixedHelper(); }
            catch {
                // The same session remains rooted even if Start failed after
                // creating a child. Recovery never starts another process.
                try { helper = session.RecoverFixedHelper(); } catch (InvalidOperationException) { }
                throw;
            }
        }
    }

    // The underlying owned-process observer requests stop when the supplied
    // deadline expires. This is not a passive short-poll API.
    public string ObserveAndStopOnTimeout(int seconds)
    {
        if (seconds is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(seconds));
        CortexFixedHelperGeneration actual;
        lock (gate) { actual = helper ?? throw new InvalidOperationException("No fixed helper owner is available."); }
        OwnedBuildObservation result;
        try { result = actual.Observe(TimeSpan.FromSeconds(seconds), CancellationToken.None); }
        catch (Exception error) {
            var previous = actual.LastObservation;
            string diagnostics = previous is null ? "No process snapshot was returned." : "Last observed snapshot (may not be current):\n" + Describe(previous);
            throw new InvalidOperationException("Fixed helper observation or admission failed. " + diagnostics, error);
        }
        return Describe(result);
    }

    private static string Describe(OwnedBuildObservation result)
    {
        return $"state={result.State}; exitCode={result.ExitCode?.ToString() ?? "none"}; " +
            $"startError={result.StartError}; startCause={result.StartCause ?? "none"}; " +
            $"cleanupErrors=[{string.Join(", ", result.CleanupErrors)}]; " +
            $"stdoutCaptureTruncated={result.StdoutTruncated}; stderrCaptureTruncated={result.StderrTruncated}\n" +
            $"stdout retained capture tail (at most 4096 bytes):\n{Tail(result.Stdout)}\n" +
            $"stderr retained capture tail (at most 4096 bytes):\n{Tail(result.Stderr)}";
    }

    private static string Tail(byte[] bytes)
    {
        int offset = Math.Max(0, bytes.Length - 4096);
        return System.Text.Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }

    public bool RequestStop()
    {
        CortexFixedHelperGeneration actual;
        lock (gate) { actual = helper ?? throw new InvalidOperationException("No fixed helper owner is available."); }
        return actual.RequestStop();
    }

    // Explicit later review step only; acquisition and observation never call
    // this automatically. The same actual helper remains rooted by this host.
    public void OpenProductionReaderForLaterReview()
    {
        lock (gate) {
            reader = (helper ?? throw new InvalidOperationException("No fixed helper owner is available.")).OpenProductionReader();
        }
    }
    public bool ReaderRetained { get { lock (gate) { return reader is not null; } } }

    // These are separate explicit stages. Only the already-retained real
    // session supplies its entered reader, private context and fixed feed.
    public void CreateFixedFeed()
    {
        lock (gate) {
            (session ?? throw new InvalidOperationException("No fixed session is available.")).CreateFixedFeed();
        }
    }

    public void StartFixedRestore()
    {
        lock (gate) {
            var actual = session ?? throw new InvalidOperationException("No fixed session is available.");
            try { restore = actual.StartFixedRestore(); }
            catch {
                // The session stores the actual attempt before Start can
                // stage inputs or create a child. Recover only that attempt.
                try { restore = actual.RecoverFixedRestore(); } catch (InvalidOperationException) { }
                throw;
            }
        }
    }

    // Do not retain the fixture gate across Observe: a concurrent explicit
    // stop must still reach this same actual owner. Timeout requests stop.
    public string ObserveRestoreAndStopOnTimeout(int seconds)
    {
        if (seconds is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(seconds));
        CortexFixedRestoreGeneration actual;
        lock (gate) { actual = restore ?? throw new InvalidOperationException("No fixed restore owner is available."); }
        OwnedBuildObservation result;
        try { result = actual.Observe(TimeSpan.FromSeconds(seconds), CancellationToken.None); }
        catch (Exception error) {
            var previous = actual.LastObservation;
            string diagnostics = previous is null ? "No process snapshot was returned." : "Last observed snapshot (may not be current):\n" + Describe(previous);
            throw new InvalidOperationException("Fixed restore observation failed. " + diagnostics, error);
        }
        return Describe(result);
    }

    public bool RequestRestoreStop()
    {
        CortexFixedRestoreGeneration actual;
        lock (gate) { actual = restore ?? throw new InvalidOperationException("No fixed restore owner is available."); }
        return actual.RequestStop();
    }

    public void CaptureRestoredPackages()
    {
        lock (gate) {
            (restore ?? throw new InvalidOperationException("No fixed restore owner is available.")).CaptureRestoredPackages();
        }
    }

    public void CaptureFixedBuildInputs()
    {
        lock (gate) {
            (restore ?? throw new InvalidOperationException("No fixed restore owner is available.")).CaptureFixedBuildInputs();
        }
    }

    public void StartFixedBuild()
    {
        lock (gate) {
            var actual = session ?? throw new InvalidOperationException("No fixed session is available.");
            try { build = actual.StartFixedBuild(); }
            catch { try { build = actual.RecoverFixedBuild(); } catch (InvalidOperationException) { } throw; }
        }
    }

    public string ObserveBuildAndStopOnTimeout(int seconds)
    {
        if (seconds is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(seconds));
        CortexBootstrapGeneration actual;
        lock (gate) { actual = build ?? throw new InvalidOperationException("No fixed build owner is available."); }
        try { return Describe(actual.Observe(TimeSpan.FromSeconds(seconds), CancellationToken.None)); }
        catch (Exception error) {
            var previous = actual.LastObservation;
            string diagnostics = previous is null ? "No process snapshot was returned." : "Last observed snapshot (may not be current):\n" + Describe(previous);
            throw new InvalidOperationException("Fixed build observation failed. " + diagnostics, error);
        }
    }

    public bool RequestBuildStop()
    {
        CortexBootstrapGeneration actual;
        lock (gate) { actual = build ?? throw new InvalidOperationException("No fixed build owner is available."); }
        return actual.RequestStop();
    }

    public void CaptureFixedBuildOutput()
    {
        lock (gate) { (build ?? throw new InvalidOperationException("No fixed build owner is available.")).CaptureOutput(); }
    }

    public void PrepareFixedOutputMetadata()
    {
        lock (gate) { (build ?? throw new InvalidOperationException("No fixed build owner is available.")).PrepareOutputMetadata(); }
    }

    public string FixedOutputMetadataStatus
    {
        get { lock (gate) return (build ?? throw new InvalidOperationException("No fixed build owner is available.")).MetadataStatus; }
    }

    public void PrepareFixedManagedHostPlan()
    {
        lock (gate) { (build ?? throw new InvalidOperationException("No fixed build owner is available.")).PrepareManagedHostPlan(); }
    }

    public string FixedManagedHostPlanStatus
    {
        get { lock (gate) return (build ?? throw new InvalidOperationException("No fixed build owner is available.")).ManagedHostPlanStatus; }
    }
}
