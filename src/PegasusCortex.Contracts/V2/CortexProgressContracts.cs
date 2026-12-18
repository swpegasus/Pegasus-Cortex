using System.Text.Json.Serialization;

namespace Pegasus.Cortex.Contracts.V2;

// Markers describe retained snapshot data. Publication is a caller-declared
// baseline category; it neither publishes nor verifies an external release.
public enum CortexProgressCheckpointKindV2 { Checkpoint, Publication }

public sealed record CortexProgressCheckpointInputV2(
    [property: JsonRequired] CortexProgressCheckpointKindV2 Kind,
    string Label,
    string? Note = null);

// These references preserve immutable task metadata for comparison. They do not
// pin task bodies, evidence payloads or PAO source jobs against offload/retention.
public sealed record CortexProgressTaskRevisionV2(string TaskId, long Revision);

public sealed record CortexProgressBaselineV2(
    string Schema,
    string ProjectId,
    CortexRecordCoordinateV2 AnchorPlan,
    string CoordinatorTaskId,
    [property: JsonRequired] CortexProgressCheckpointKindV2 Kind,
    string Label,
    string? Note,
    DateTimeOffset CapturedAtUtc,
    long SnapshotRevisionCount,
    IReadOnlyList<CortexProgressTaskRevisionV2> Tasks,
    string ManifestSha256);

public sealed record CortexProgressBaselineReceiptV2(
    CortexRecordCoordinateV2 Record,
    string Schema,
    string ProjectId,
    CortexRecordCoordinateV2 AnchorPlan,
    string CoordinatorTaskId,
    CortexProgressCheckpointKindV2 Kind,
    string Label,
    DateTimeOffset CapturedAtUtc,
    long SnapshotRevisionCount,
    int TaskCount,
    string ManifestSha256);

public sealed record CortexProgressGroupV2(
    CortexTaskWorkflowKindV2 Kind,
    CortexTaskWorkflowStateV2 State,
    int Count,
    int EffectiveAccepted);

// Required descendants include their own and intervening ancestor flags; the
// selected plan's own flag does not suppress its internal work. Tasks are
// executable work, sections are separate, and zero tasks imply no work ratio.
public sealed record CortexProgressRequiredCountsV2(
    int WorkTasks,
    int AcceptedWorkTasks,
    int Sections,
    int AcceptedSections,
    bool PlanAccepted);

public sealed record CortexProgressSummaryV2(
    IReadOnlyList<CortexProgressGroupV2> Before,
    IReadOnlyList<CortexProgressGroupV2> Current,
    int Added,
    int RevisionChanged,
    int NewlyAccepted,
    // Both null means the provider does not support required-for-plan counts.
    CortexProgressRequiredCountsV2? BeforeRequired = null,
    CortexProgressRequiredCountsV2? CurrentRequired = null);

// NewlyAccepted describes a new accepted review/submission identity. Restored
// effective validity of the same review is a change, not another completion.
public sealed record CortexProgressItemV2(
    string TaskId,
    CortexRecordCoordinateV2? Baseline,
    CortexRecordCoordinateV2? Current,
    CortexTaskWorkflowStateV2? BaselineState,
    CortexTaskWorkflowStateV2? CurrentState,
    bool BaselineEffectiveAccepted,
    bool CurrentEffectiveAccepted,
    bool Changed,
    bool NewlyAccepted);

// Complete describes reconstruction of the bounded snapshots, not the final
// page. Items are one page; the enclosing task result carries its raw next ID.
// Missing is a bounded, non-exhaustive diagnostic subset. Its count is not the
// total number of missing references.
public sealed record CortexProgressReportV2(
    CortexProgressBaselineReceiptV2 Baseline,
    long CurrentSnapshotRevisionCount,
    string SnapshotCursor,
    bool Complete,
    IReadOnlyList<CortexRecordCoordinateV2> Missing,
    CortexProgressSummaryV2? Summary,
    IReadOnlyList<CortexProgressItemV2> Items);

public static class CortexProgressLimitsV2
{
    public const string Schema = "cortex.progress-baseline/1";
    public const int MaximumTasks = 512;
    public const int MaximumLabelCharacters = 256;
    public const int MaximumNoteCharacters = 2048;
    public const int MaximumSnapshotCursorCharacters = 256;
    // The entire serialized storage attributes object must be strictly smaller.
    public const int MaximumAttributesUtf8Bytes = 65536;
}
