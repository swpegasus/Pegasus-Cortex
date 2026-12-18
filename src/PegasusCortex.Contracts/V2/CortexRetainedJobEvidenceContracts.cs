namespace Pegasus.Cortex.Contracts.V2;

// Selectors identify an ordinary-owner safe export. They grant no execution or
// receipt-retention authority and never accept caller-supplied projection bytes.
public sealed record CortexJobEvidenceSelectorV2(
    string Jid, string? ExpectedRid = null, string? ExpectedSequence = null,
    string? ExpectedSourceIncarnation = null);

public sealed record CortexJobEvidenceFactsV2(
    string SourceKind, string SourceIncarnation, DateTimeOffset SourceIdentityEstablishedAtUtc,
    string SourceProvenance, string SourceState, string RequestedJid, DateTimeOffset ObservedAtUtc,
    bool Pruned, bool Discarded, string DetailAvailability,
    string? Rid, string? Sequence, DateTimeOffset? UpdatedAtUtc, bool? Ok, string? State, bool? Partial,
    string? OutcomeUncertainty, string? Execution, string? Retry,
    string? CurrentReceiptSha256, string? OriginalReceiptSha256, string OriginalDigestProvenance,
    string Retention, string? Operation = null, string? ErrorCode = null);

public sealed record CortexJobEvidenceObservationV2(
    string Status, string? CanonicalProjectionJson = null, string? ProjectionSha256 = null,
    CortexJobEvidenceFactsV2? Facts = null);

public sealed record CortexJobEvidenceLinkV2(
    string ProjectId, CortexRecordCoordinateV2 Task, string AttemptId,
    string ParticipantTaskId, string CoordinatorTaskId);

// The knowledge body is the owner-produced canonical SAFE projection, not a raw
// receipt, log or transcript. Relevant does not pin the PAO source job.
public sealed record CortexRetainedJobEvidenceV2(
    string Schema, string EvidenceId, CortexJobEvidenceLinkV2 Link, string RequestedByTaskId,
    CortexJobEvidenceSelectorV2 Selector, CortexJobEvidenceFactsV2 Facts, string ProjectionSha256,
    DateTimeOffset CapturedAtUtc, CortexProvenanceV2 Acquisition, bool Relevant = true, string? Note = null,
    CortexProvenanceV2? Release = null);

// copy_verified proves an exact retained safe copy, never operation success,
// external effects, live source availability or permanent source retention.
public sealed record CortexRetainedJobEvidenceAckV2(
    string Verification, CortexRecordCoordinateV2? Record, string EvidenceId,
    CortexJobEvidenceLinkV2 Link, CortexJobEvidenceSelectorV2 Selector, string SourceStatus,
    string? ProjectionSha256, CortexJobEvidenceFactsV2? Facts, bool Relevant,
    DateTimeOffset? ReadBackAtUtc, string? IssueCode = null)
{
    // Relevance belongs to Record's exact lifecycle revision, never a live head.
    public string RelevanceScope => "exactRevision";
}

public sealed record CortexRetainedEvidenceReleaseReceiptV2(
    CortexRecordCoordinateV2 Capture, CortexRecordCoordinateV2 Released, bool Relevant,
    CortexProvenanceV2 Release);

public static class CortexRetainedJobEvidenceLimitsV2
{
    public const string Schema = "cortex.retained-job-evidence/1";
    public const int MaximumSelectorIdentifierCharacters = 256;
    public const int MaximumSequenceCharacters = 19;
    public const int MaximumProjectionUtf8Bytes = 4096;
}
