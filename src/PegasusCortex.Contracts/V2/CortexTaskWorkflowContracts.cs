using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pegasus.Cortex.Contracts.V2;

// Workflow is an opt-in coordination contract over the existing immutable task
// revisions. Participant IDs are declared references, never authenticated chat
// identities, execution grants, or a live-thread transport.
public enum CortexTaskWorkflowKindV2 { Plan, Section, Task }
public enum CortexTaskWorkflowStateV2 { Pending, Active, PendingReview, ChangesRequested, Recovery, Accepted }
public enum CortexTaskEvidenceAvailabilityV2 { ReferenceOnly, Available, Missing, Unverified }

public sealed record CortexTaskWorkflowDefinitionV2(
    string ProjectId,
    string PlanTaskId,
    string CoordinatorTaskId,
    [property: JsonRequired] CortexTaskWorkflowKindV2 Kind,
    string AcceptanceCriteria,
    string? ParentTaskId = null,
    long Order = 0,
    bool Required = true);

// ClaimNext is a mutation over a complete bounded scope. The selected task ID
// and expected task revision are server-owned; the input pins the full plan.
public sealed record CortexTaskClaimNextInputV2(
    string ProjectId,
    CortexRecordCoordinateV2 Plan,
    string? ParentTaskId = null);

// This output is emitted only by a managed claim eligibility decision before
// append. It describes this call, not a durable reservation or a promise about
// another concurrent/later invocation of the same key. MCP binds the validated
// result to its complete original argument object in rejection.request.
public sealed record CortexTaskNotAppliedV2(string Code)
{
    public string Schema => "cortex.task-not-applied/1";
    public string Outcome => "notAppliedByThisCall";
    public string Phase => "managedClaimEligibility";
    public bool KeyReservedByThisCall => false;
    // MCP output binding only. Provider/Core handoff must leave this absent.
    public JsonElement? Request { get; init; }
}

// Availability describes the referenced source as declared by the caller.
// Pinned is Cortex relevance metadata; neither field pins a PAO job or claims
// that Cortex holds a retained receipt copy or has verified an external effect.
public sealed record CortexTaskEvidenceV2(
    string EvidenceId,
    CortexRecordCoordinateV2 Task,
    string AttemptId,
    string Source,
    string Summary,
    [property: JsonRequired] CortexTaskEvidenceAvailabilityV2 Availability,
    string? ReceiptId = null,
    string? JobId = null,
    string? Location = null,
    string? Sha256 = null,
    bool Pinned = false,
    CortexRecordCoordinateV2? RetainedCopy = null);

public sealed record CortexTaskSubmissionInputV2(
    CortexRecordCoordinateV2 FullTask,
    string AttemptId,
    string Summary,
    IReadOnlyList<CortexTaskEvidenceV2> Evidence);

public sealed record CortexTaskSubmissionV2(
    CortexRecordCoordinateV2 FullTask,
    CortexRecordCoordinateV2 SubmittedTask,
    string AttemptId,
    string ParticipantTaskId,
    string Summary,
    IReadOnlyList<CortexTaskEvidenceV2> Evidence,
    DateTimeOffset SubmittedAtUtc);

public sealed record CortexTaskReviewInputV2(
    CortexRecordCoordinateV2 Submission,
    string AttemptId,
    string Note,
    IReadOnlyList<string>? VerifiedEvidenceIds = null);

public sealed record CortexTaskReviewV2(
    CortexRecordCoordinateV2 Submission,
    string AttemptId,
    string CoordinatorTaskId,
    bool Accepted,
    string Note,
    IReadOnlyList<string> VerifiedEvidenceIds,
    DateTimeOffset ReviewedAtUtc);

public sealed record CortexTaskIndependentAssignmentV2(
    string CoordinatorTaskId,
    string ParticipantTaskId,
    string Reason,
    DateTimeOffset AuthorizedAtUtc);

public sealed record CortexTaskWorkflowV2(
    CortexTaskWorkflowDefinitionV2 Definition,
    CortexTaskWorkflowStateV2 State,
    string? AttemptId = null,
    string? ParticipantTaskId = null,
    CortexTaskSubmissionV2? Submission = null,
    CortexTaskReviewV2? Review = null,
    string? RecoveryReason = null,
    CortexTaskIndependentAssignmentV2? IndependentAssignment = null,
    IReadOnlyList<CortexRecordCoordinateV2>? AcceptedDependencySubmissions = null);

// Compact task receipts never hydrate evidence or duplicate acceptance criteria.
// Read the exact task revision for the complete workflow and retained evidence.
public sealed record CortexTaskWorkflowSummaryV2(
    string ProjectId,
    string PlanTaskId,
    string CoordinatorTaskId,
    [property: JsonRequired] CortexTaskWorkflowKindV2 Kind,
    string? ParentTaskId,
    long Order,
    bool Required,
    CortexTaskWorkflowStateV2 State,
    string? AttemptId,
    string? ParticipantTaskId,
    CortexRecordCoordinateV2? SubmittedTask,
    CortexRecordCoordinateV2? FullTask,
    string? RecoveryReason,
    string? IndependentParticipantTaskId);

public static class CortexTaskWorkflowLimitsV2
{
    public const int MaximumEvidence = 16;
    public const int MaximumEvidenceSummaryCharacters = 1024;
    public const int MaximumEvidenceLocationCharacters = 1024;
    public const int MaximumAcceptanceCriteriaCharacters = 4096;
    public const int MaximumProjectTasks = 512;
    public const int MaximumSiblingWrites = 128;
}
