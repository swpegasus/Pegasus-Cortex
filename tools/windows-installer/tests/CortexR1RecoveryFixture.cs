using Pegasus.Cortex.Build;

// The persistent host roots this wrapper before capture. Cleanup is an
// explicit separate call against its actual fixed plan, never automatic.
public sealed class CortexR1RecoveryFixture
{
    private CortexFixedR1RecoveryPlan? plan;
    private bool attempted;

    public void Capture(string sourceRoot)
    {
        if (attempted) throw new InvalidOperationException("The fixed R1 recovery plan cannot be replayed.");
        attempted = true;
        plan = CortexFixedR1RecoveryPlan.OpenFixed(sourceRoot);
    }

    public void CaptureFailedRestore(string sourceRoot)
    {
        if (attempted) throw new InvalidOperationException("The fixed recovery plan cannot be replayed.");
        attempted = true;
        plan = CortexFixedR1RecoveryPlan.OpenFailedRestore(sourceRoot);
    }

    public void CaptureSuccessfulRestore(string sourceRoot)
    {
        if (attempted) throw new InvalidOperationException("The fixed recovery plan cannot be replayed.");
        attempted = true;
        plan = CortexFixedR1RecoveryPlan.OpenSuccessfulRestore(sourceRoot);
    }

    public void Recheck() => (plan ?? throw new InvalidOperationException("No retained R1 plan is available.")).Recheck();

    public void CleanupFixed() => (plan ?? throw new InvalidOperationException("No retained R1 plan is available.")).CleanupFixed();
    public string CleanupStatus => plan?.CleanupStatus ?? "No retained R1 plan.";

    public string Status => plan is null ? "No retained R1 plan." :
        "Fixed objects and inventory were captured read-only; Recheck is read-only and CleanupStatus reports the action state.";
}
