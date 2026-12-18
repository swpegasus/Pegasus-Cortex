using Pegasus.Cortex.Contracts.V2;
using static Pegasus.Cortex.Core.V2.CortexV2Policy;

namespace Pegasus.Cortex.Core.V2;

public sealed class CortexTaskWorkflowExceptionV2(string code, string detail) : InvalidOperationException(code + ": " + detail)
{
    public string Code { get; } = code;
}

public static class CortexTaskWorkflowPolicyV2
{
    public static CortexTaskWorkflowSummaryV2? ToSummary(CortexTaskWorkflowV2? value)
    {
        if (value is null) return null;
        ValidateStored(value);
        return new(value.Definition.ProjectId, value.Definition.PlanTaskId, value.Definition.CoordinatorTaskId,
            value.Definition.Kind, value.Definition.ParentTaskId, value.Definition.Order, value.Definition.Required,
            value.State, value.AttemptId, value.ParticipantTaskId, value.Submission?.SubmittedTask,
            value.Submission?.FullTask, value.RecoveryReason is { Length: > 256 } reason ? reason[..256] : value.RecoveryReason,
            value.IndependentAssignment?.ParticipantTaskId);
    }

    public static bool IsWorkflowAction(CortexTaskActionV2 action) => action is
        CortexTaskActionV2.ConfigureWorkflow or CortexTaskActionV2.Submit or
        CortexTaskActionV2.ReviewAccept or CortexTaskActionV2.ReviewChanges or
        CortexTaskActionV2.Recover or CortexTaskActionV2.AuthorizeIndependent or CortexTaskActionV2.Move or CortexTaskActionV2.ClaimNext;

    public static bool HasWorkflowInput(CortexTaskCommandV2 command) =>
        IsWorkflowAction(command.Action) || command.Workflow is not null ||
        command.ParticipantTaskId is not null || command.AttemptId is not null ||
        command.Submission is not null || command.Review is not null ||
        command.BeforeTaskId is not null || command.AfterSiblingTaskId is not null || command.Selection is not null;

    public static void Validate(CortexTaskCommandV2 command)
    {
        RequireOptionalIdentifier(command.ParticipantTaskId, nameof(command.ParticipantTaskId));
        RequireOptionalIdentifier(command.AttemptId, nameof(command.AttemptId));
        RequireOptionalIdentifier(command.BeforeTaskId, nameof(command.BeforeTaskId));
        RequireOptionalIdentifier(command.AfterSiblingTaskId, nameof(command.AfterSiblingTaskId));
        if (command.Workflow is { } definition)
        {
            ValidateDefinition(definition);
            if (command.Action is not (CortexTaskActionV2.Create or CortexTaskActionV2.ConfigureWorkflow))
                throw new ArgumentException("Workflow definition is admitted only by create or configureWorkflow.");
        }
        if (command.Action == CortexTaskActionV2.ConfigureWorkflow && command.Workflow is null)
            throw new ArgumentException("configureWorkflow requires workflow.");
        if (IsWorkflowAction(command.Action) || command.Workflow is not null)
            RequireIdentifier(command.ParticipantTaskId, nameof(command.ParticipantTaskId));
        if (command.AttemptId is not null && command.Action is not (CortexTaskActionV2.Claim or CortexTaskActionV2.ClaimNext))
            throw new ArgumentException("Top-level attemptId is only valid for claim or claimNext.");
        if ((command.Action == CortexTaskActionV2.ClaimNext) != (command.Selection is not null))
            throw new ArgumentException("claimNext requires selection and no other action accepts it.");
        if (command.Selection is { } selection)
        {
            RequireIdentifier(selection.ProjectId, nameof(selection.ProjectId));
            RequireExactTask(selection.Plan, command.Namespace);
            RequireOptionalIdentifier(selection.ParentTaskId, nameof(selection.ParentTaskId));
            RequireIdentifier(command.AttemptId, nameof(command.AttemptId));
            RequireIdentifier(command.ClaimedBy, nameof(command.ClaimedBy));
            if (command.TaskId is not null || command.ExpectedRevision is not null ||
                command.Title is not null || command.Content is not null || command.Assignee is not null ||
                command.Reason is not null || command.DependencyId is not null || command.Dependencies is not null ||
                command.FirstRevision is not null || command.LastRevision is not null || command.AfterTaskId is not null ||
                command.Limit != CortexV2Limits.DefaultPageSize)
                throw new ArgumentException("claimNext owns task selection and revision; task edits and list cursors/limits are not selection inputs.");
        }
        if ((command.Action == CortexTaskActionV2.Submit) != (command.Submission is not null))
            throw new ArgumentException("submit requires its typed submission and no other action accepts it.");
        if (command.Submission is { } submission)
        {
            RequireExactTask(submission.FullTask, command.Namespace, command.TaskId);
            if (submission.FullTask.Revision != command.ExpectedRevision)
                throw new ArgumentException("The submitted full task must match expectedRevision.");
            RequireIdentifier(submission.AttemptId, nameof(submission.AttemptId));
            RequireText(submission.Summary, CortexV2Limits.MaximumEvidenceCharacters, nameof(submission.Summary));
            ValidateEvidence(submission.Evidence, submission.FullTask, submission.AttemptId);
        }
        var reviews = command.Action is CortexTaskActionV2.ReviewAccept or CortexTaskActionV2.ReviewChanges;
        if (reviews != (command.Review is not null))
            throw new ArgumentException("Review actions require their typed review and no other action accepts it.");
        if (command.Review is { } review)
        {
            RequireExactTask(review.Submission, command.Namespace, command.TaskId);
            RequireIdentifier(review.AttemptId, nameof(review.AttemptId));
            RequireText(review.Note, CortexV2Limits.MaximumReasonCharacters, nameof(review.Note));
            if (review.VerifiedEvidenceIds is { } ids)
                RequireIdentifiers(ids, CortexTaskWorkflowLimitsV2.MaximumEvidence, nameof(review.VerifiedEvidenceIds));
        }
        var placement = command.BeforeTaskId is not null || command.AfterSiblingTaskId is not null;
        if (command.Action == CortexTaskActionV2.Move)
        {
            if (!placement || command.BeforeTaskId is not null && command.AfterSiblingTaskId is not null)
                throw new ArgumentException("move requires exactly one beforeTaskId or afterSiblingTaskId.");
        }
        else if (placement)
            throw new ArgumentException("Sibling placement is only valid for move.");
        if (command.Action is CortexTaskActionV2.Recover or CortexTaskActionV2.AuthorizeIndependent)
            RequireText(command.Reason, CortexV2Limits.MaximumReasonCharacters, nameof(command.Reason));
        if (command.Action == CortexTaskActionV2.AuthorizeIndependent)
            RequireIdentifier(command.ClaimedBy, nameof(command.ClaimedBy));
    }

    public static void ValidateStored(CortexTaskWorkflowV2 value, string? ns = null, string? taskId = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateDefinition(value.Definition);
        RequireEnum(value.State, nameof(value.State));
        RequireOptionalIdentifier(value.AttemptId, nameof(value.AttemptId));
        RequireOptionalIdentifier(value.ParticipantTaskId, nameof(value.ParticipantTaskId));
        RequireOptionalText(value.RecoveryReason, CortexV2Limits.MaximumReasonCharacters, nameof(value.RecoveryReason));
        if (value.State is CortexTaskWorkflowStateV2.Active or CortexTaskWorkflowStateV2.PendingReview or CortexTaskWorkflowStateV2.Accepted &&
            (value.AttemptId is null || value.ParticipantTaskId is null))
            throw new InvalidDataException("workflow_metadata_invalid");
        if (value.Submission is { } submission)
        {
            if (submission.FullTask is null || submission.SubmittedTask is null)
                throw new InvalidDataException("workflow_metadata_invalid");
            var exactNamespace = ns ?? submission.FullTask.Namespace;
            RequireExactTask(submission.FullTask, exactNamespace, taskId);
            RequireExactTask(submission.SubmittedTask, exactNamespace, taskId ?? submission.FullTask.RecordId);
            RequireIdentifier(submission.ParticipantTaskId, nameof(submission.ParticipantTaskId));
            RequireIdentifier(submission.AttemptId, nameof(submission.AttemptId));
            RequireText(submission.Summary, CortexV2Limits.MaximumEvidenceCharacters, nameof(submission.Summary));
            ValidateEvidence(submission.Evidence, submission.FullTask, submission.AttemptId);
            if (submission.FullTask.Revision >= submission.SubmittedTask.Revision ||
                submission.AttemptId != value.AttemptId || submission.ParticipantTaskId != value.ParticipantTaskId ||
                submission.SubmittedAtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException("workflow_metadata_invalid");
        }
        if (value.State is CortexTaskWorkflowStateV2.PendingReview or CortexTaskWorkflowStateV2.Accepted && value.Submission is null)
            throw new InvalidDataException("workflow_metadata_invalid");
        if (value.Review is { } review)
        {
            RequireIdentifier(review.CoordinatorTaskId, nameof(review.CoordinatorTaskId));
            RequireIdentifier(review.AttemptId, nameof(review.AttemptId));
            RequireText(review.Note, CortexV2Limits.MaximumReasonCharacters, nameof(review.Note));
            RequireIdentifiers(review.VerifiedEvidenceIds, CortexTaskWorkflowLimitsV2.MaximumEvidence, nameof(review.VerifiedEvidenceIds));
            if (value.Submission is null || review.Submission != value.Submission.SubmittedTask ||
                review.AttemptId != value.AttemptId || review.CoordinatorTaskId != value.Definition.CoordinatorTaskId ||
                review.ReviewedAtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException("workflow_metadata_invalid");
            if (review.VerifiedEvidenceIds.Any(id => !value.Submission.Evidence.Any(item => item.EvidenceId == id)) ||
                review.Accepted && (review.VerifiedEvidenceIds.Count == 0 ||
                    value.Submission.Evidence.Any(item => !review.VerifiedEvidenceIds.Contains(item.EvidenceId, StringComparer.Ordinal) ||
                        item.Availability is CortexTaskEvidenceAvailabilityV2.Missing or CortexTaskEvidenceAvailabilityV2.Unverified)))
                throw new InvalidDataException("workflow_metadata_invalid");
        }
        if (value.State == CortexTaskWorkflowStateV2.Accepted && value.Review is not { Accepted: true } ||
            value.State == CortexTaskWorkflowStateV2.Recovery && string.IsNullOrWhiteSpace(value.RecoveryReason))
            throw new InvalidDataException("workflow_metadata_invalid");
        if (value.IndependentAssignment is { } independent)
        {
            RequireIdentifier(independent.CoordinatorTaskId, nameof(independent.CoordinatorTaskId));
            RequireIdentifier(independent.ParticipantTaskId, nameof(independent.ParticipantTaskId));
            RequireText(independent.Reason, CortexV2Limits.MaximumReasonCharacters, nameof(independent.Reason));
            if (independent.CoordinatorTaskId != value.Definition.CoordinatorTaskId || independent.AuthorizedAtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException("workflow_metadata_invalid");
        }
        if (value.AcceptedDependencySubmissions is { } dependencies)
        {
            if (dependencies.Count > CortexV2Limits.MaximumDependencies ||
                dependencies.Any(item => item is null) ||
                dependencies.Select(item => item.RecordId).Distinct(StringComparer.Ordinal).Count() != dependencies.Count)
                throw new InvalidDataException("workflow_metadata_invalid");
            foreach (var reference in dependencies)
                RequireExactTask(reference, ns ?? reference.Namespace);
        }
    }

    public static void ValidateDefinition(CortexTaskWorkflowDefinitionV2 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireIdentifier(value.ProjectId, nameof(value.ProjectId));
        RequireIdentifier(value.PlanTaskId, nameof(value.PlanTaskId));
        RequireIdentifier(value.CoordinatorTaskId, nameof(value.CoordinatorTaskId));
        RequireOptionalIdentifier(value.ParentTaskId, nameof(value.ParentTaskId));
        RequireEnum(value.Kind, nameof(value.Kind));
        RequireText(value.AcceptanceCriteria, CortexTaskWorkflowLimitsV2.MaximumAcceptanceCriteriaCharacters,
            nameof(value.AcceptanceCriteria));
    }

    public static void RequireExactTask(CortexRecordCoordinateV2 value, string ns, string? taskId = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireNamespace(value.Namespace);
        RequireIdentifier(value.RecordId, nameof(value.RecordId));
        if (value.RecordType != CortexRecordTypeV2.Task || value.Revision is null or < 1 ||
            value.Namespace != ns || taskId is not null && value.RecordId != taskId)
            throw new ArgumentException("An exact same-namespace task coordinate with positive revision is required.");
    }

    public static void ValidateEvidence(IReadOnlyList<CortexTaskEvidenceV2> values,
        CortexRecordCoordinateV2 task, string attemptId)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count is < 1 or > CortexTaskWorkflowLimitsV2.MaximumEvidence)
            throw new ArgumentException("Submission requires bounded evidence.");
        if (values.Any(item => item is null))
            throw new ArgumentException("Evidence cannot contain null entries.", nameof(values));
        if (values.Select(item => item.EvidenceId).Distinct(StringComparer.Ordinal).Count() != values.Count)
            throw new ArgumentException("Submission requires uniquely identified evidence.");
        foreach (var item in values)
        {
            ArgumentNullException.ThrowIfNull(item);
            RequireIdentifier(item.EvidenceId, nameof(item.EvidenceId));
            CortexJobEvidencePolicyV2.ValidateRetainedCopyReference(item, task.Namespace);
            RequireExactTask(item.Task, task.Namespace, task.RecordId);
            if (item.Task != task || item.AttemptId != attemptId)
                throw new ArgumentException("Evidence must match the submitted full task revision and attempt.");
            RequireIdentifier(item.Source, nameof(item.Source));
            RequireText(item.Summary, CortexTaskWorkflowLimitsV2.MaximumEvidenceSummaryCharacters, nameof(item.Summary));
            RequireEnum(item.Availability, nameof(item.Availability));
            RequireOptionalIdentifier(item.ReceiptId, nameof(item.ReceiptId));
            RequireOptionalIdentifier(item.JobId, nameof(item.JobId));
            RequireOptionalText(item.Location, CortexTaskWorkflowLimitsV2.MaximumEvidenceLocationCharacters, nameof(item.Location));
            if (item.Sha256 is { } hash && (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigit(c))))
                throw new ArgumentException("Evidence sha256 must contain exactly 64 hexadecimal digits.");
        }
    }
}
