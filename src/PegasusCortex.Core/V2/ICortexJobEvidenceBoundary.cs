using Pegasus.Cortex.Contracts.V2;

namespace Pegasus.Cortex.Core.V2;

public interface ICortexRetainedProjectionVerifier
{
    // Pure byte/canonical/digest validation. No owner call, file or runtime read.
    CortexJobEvidenceObservationV2 ValidateRetainedProjection(
        string status, string canonicalProjectionJson, string projectionSha256);
}

// Bound to one admitted ordinary-owner invocation. Implementations must not
// weaken admission or replace this boundary with ambient mutable identity.
public interface ICortexJobEvidenceBoundary : ICortexRetainedProjectionVerifier
{
    ValueTask<CortexJobEvidenceObservationV2> ReadOwnerExportAsync(
        CortexJobEvidenceSelectorV2 selector, CancellationToken cancellationToken);

    // Synchronous bounded local permission/cancellation check immediately before
    // commit. Reads current policy (at most 128 KiB); fails fast on contended
    // commit admission. No owner RPC, async work or store reentry is permitted.
    void RequireCurrent(CancellationToken cancellationToken);
}

// Does not require PAO. Checks this invocation's exact namespace/tool and current
// client/connection permissions; commit admission is bounded and fails fast.
public interface ICortexLocalWriteAdmission
{
    void RequireWriteCurrent(string namespaceName, string toolName, CancellationToken cancellationToken);
}

// Optional capabilities; ordinary ICortexV2Store implementations remain valid.
public interface ICortexJobEvidenceCopyStoreV2
{
    ValueTask<CortexTaskResultV2> RetainJobEvidenceAsync(
        CortexTaskCommandV2 command, ICortexJobEvidenceBoundary boundary,
        CancellationToken cancellationToken);
}

public interface ICortexRetainedEvidenceWorkflowStoreV2
{
    ValueTask<CortexTaskResultV2> SubmitWithRetainedCopiesAsync(
        CortexTaskCommandV2 command, ICortexRetainedProjectionVerifier? verifier,
        ICortexLocalWriteAdmission? admission, CancellationToken cancellationToken);

    ValueTask<CortexTaskResultV2> ReviewAcceptWithRetainedCopiesAsync(
        CortexTaskCommandV2 command, ICortexRetainedProjectionVerifier? verifier,
        ICortexLocalWriteAdmission? admission, CancellationToken cancellationToken);

    ValueTask<CortexKnowledgeResultV2> ReleaseJobEvidenceAsync(
        CortexKnowledgeCommandV2 command, ICortexRetainedProjectionVerifier verifier,
        ICortexLocalWriteAdmission admission, CancellationToken cancellationToken);
}
