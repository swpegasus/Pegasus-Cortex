using System.Text;
using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2OperationalStore
{
    private async ValueTask<CortexTaskResultV2> ExecuteWorkflowTaskAsync(
        CortexTaskCommandV2 command, SqliteCortexV2Record? existing,
        CortexProvenanceV2 provenance, CancellationToken token,
        ICortexRetainedProjectionVerifier? retainedVerifier = null, ICortexLocalWriteAdmission? localAdmission = null)
    {
        var current = existing is null ? null : ToTask(existing);
        var expected = command.Action == CortexTaskActionV2.Create ? 0 : command.ExpectedRevision!.Value;
        var fingerprint = Fingerprint(JsonSerializer.Serialize(command, CortexV2Json.Options));
        var probeTask = current ?? ApplyTaskCommand(command, null, provenance);
        var probe = TaskAppend(probeTask, command.IdempotencyKey!, command.Action.ToString(), expected,
            command.Action == CortexTaskActionV2.Create || command.Content is not null,
            command.Action == CortexTaskActionV2.Create || command.Content is not null
                ? Encoding.UTF8.GetBytes(command.Content!) : null, idempotencyFingerprint: fingerprint);
        // Resolve the original result before consulting today's eligibility. An
        // accepted old attempt must never be interpreted as a fresh command.
        if (await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false) is { } replay)
            return await WorkflowResultAsync(command, replay, current, token).ConfigureAwait(false);
        if (current is not null && current.Revision != expected)
            return new([command.Namespace], "stale-revision", ToTaskSummary(current), [], null, null);
        // A retry refers to its original immutable request, not today's newer
        // submission. Only a fresh exact-head write needs current copy context.
        var requiresCopyContext = command.Action == CortexTaskActionV2.Submit && HasRetainedCopies(command.Submission!.Evidence) ||
            command.Action == CortexTaskActionV2.ReviewAccept && current?.Workflow?.Submission is { } priorSubmission &&
            HasRetainedCopies(priorSubmission.Evidence);
        if (requiresCopyContext)
        {
            RequireCopyContext(retainedVerifier, localAdmission);
            localAdmission!.RequireWriteCurrent(command.Namespace, "cortex_task", token);
        }
        if (current?.Status == CortexTaskStatusV2.Archived && command.Action != CortexTaskActionV2.Reopen)
            throw WorkflowError("archived", "Reopen is required before a managed archived task can change.");

        var definition = command.Workflow ?? current?.Workflow?.Definition ??
            throw WorkflowError("not_configured", "This task has no managed workflow.");
        CortexTaskWorkflowPolicyV2.ValidateDefinition(definition);
        var snapshot = await _store.ReadTaskWorkflowSnapshotAsync(command.Namespace, definition.ProjectId,
            CortexTaskWorkflowLimitsV2.MaximumProjectTasks, token).ConfigureAwait(false);
        var eligibility = new TaskWorkflowEligibility(snapshot, command.Namespace);
        var heads = eligibility.Heads;
        var workflows = eligibility.Workflows;
        if (current?.Workflow is not null &&
            (!heads.TryGetValue(current.TaskId, out var observed) || observed.Revision != current.Revision))
            return new([command.Namespace], "stale-revision", ToTaskSummary(current), [], null, null);

        if (command.Action is CortexTaskActionV2.Create or CortexTaskActionV2.ConfigureWorkflow &&
            !heads.ContainsKey(command.TaskId!) && heads.Count >= CortexTaskWorkflowLimitsV2.MaximumProjectTasks)
            throw WorkflowError("project_bound", "A new workflow enrollment exceeds the project task bound; existing managed work remains operable.");

        void Coordinator(CortexTaskWorkflowV2 value)
        {
            if (command.ParticipantTaskId != value.Definition.CoordinatorTaskId)
                throw WorkflowError("coordinator_mismatch", "The declared Coordinator task reference does not match this workflow.");
        }

        IReadOnlyList<SqliteCortexRetainedCopyPayloadWitness> checkedRetainedCopies = [];
        CortexTaskV2 updated;
        if (command.Action is CortexTaskActionV2.Create or CortexTaskActionV2.ConfigureWorkflow)
        {
            if (command.ParticipantTaskId != definition.CoordinatorTaskId)
                throw WorkflowError("coordinator_mismatch", "Workflow enrollment requires its declared Coordinator reference.");
            if (current?.Workflow is { } enrolled)
            {
                Coordinator(enrolled);
                if (enrolled.State is not (CortexTaskWorkflowStateV2.Pending or CortexTaskWorkflowStateV2.ChangesRequested) ||
                    definition.ProjectId != enrolled.Definition.ProjectId ||
                    definition.PlanTaskId != enrolled.Definition.PlanTaskId ||
                    definition.CoordinatorTaskId != enrolled.Definition.CoordinatorTaskId ||
                    definition.Kind != enrolled.Definition.Kind || definition.ParentTaskId != enrolled.Definition.ParentTaskId)
                    throw WorkflowError("definition_locked", "Re-enrollment cannot replace identity, hierarchy or an active/reviewed definition.");
            }
            eligibility.ValidateHierarchy(definition, command.TaskId!);
            updated = (current ?? ApplyTaskCommand(command, null, provenance)) with
            {
                Revision = expected + 1, Status = CortexTaskStatusV2.Open,
                ClaimedBy = null, BlockedReason = null, CompletedAtUtc = null, ArchivedAtUtc = null,
                Workflow = new(definition, CortexTaskWorkflowStateV2.Pending),
                UpdatedAtUtc = provenance.CapturedAtUtc, Provenance = provenance
            };
        }
        else
        {
            var task = current ?? throw WorkflowError("not_configured", "Managed mutation requires a current task.");
            var workflow = task.Workflow ?? throw WorkflowError("not_configured", "Enroll the task before using workflow fields.");
            if (command.ParticipantTaskId is null)
                throw WorkflowError("participant_required", "A managed mutation requires its actual declared participant reference.");
            updated = task with { Revision = task.Revision + 1, UpdatedAtUtc = provenance.CapturedAtUtc,
                Provenance = provenance, PhaseId = command.PhaseId ?? task.PhaseId,
                CheckpointSubject = command.CheckpointSubject ?? task.CheckpointSubject };
            switch (command.Action)
            {
                case CortexTaskActionV2.Claim:
                {
                    IReadOnlyList<CortexRecordCoordinateV2> dependencies;
                    try
                    {
                        dependencies = eligibility.RequireClaimEligible(task, command);
                    }
                    catch (CortexTaskWorkflowExceptionV2 refusal) when (refusal.Code is
                        "workflow_dependency_unaccepted" or "workflow_participant_unsettled")
                    {
                        // This call has not attempted an append. Reconcile an
                        // identical commit that arrived after the initial probe;
                        // a conflict or failed probe must never become rejection.
                        if (await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false) is { } retained)
                            return await WorkflowResultAsync(command, retained, current, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        // Invocation-local proof only: another invocation can
                        // still reserve the key later. No negative key is stored.
                        var rejected = new CortexTaskResultV2([command.Namespace], "rejected",
                            null, [], null, null, Rejection: new(refusal.Code));
                        EnsureResponseFits(rejected, command.MaxUtf8Bytes);
                        return rejected;
                    }
                    updated = ApplyWorkflowClaim(task, command, provenance, dependencies);
                    break;
                }
                case CortexTaskActionV2.Submit:
                {
                    var input = command.Submission!;
                    if (workflow.State != CortexTaskWorkflowStateV2.Active ||
                        workflow.ParticipantTaskId != command.ParticipantTaskId || workflow.AttemptId != input.AttemptId)
                        throw WorkflowError("attempt_mismatch", "Only the exact active participant and attempt can submit.");
                    checkedRetainedCopies = await ValidateSubmittedCopiesAsync(input.Evidence, task,
                        retainedVerifier, localAdmission, token).ConfigureAwait(false);
                    _ = eligibility.Dependencies(task, preserveAttempt: true);
                    updated = updated with { Workflow = workflow with { State = CortexTaskWorkflowStateV2.PendingReview,
                        Submission = new(input.FullTask,
                            new(command.Namespace, CortexRecordTypeV2.Task, task.TaskId, updated.Revision),
                            input.AttemptId, command.ParticipantTaskId, input.Summary, input.Evidence, provenance.CapturedAtUtc),
                        Review = null } };
                    break;
                }
                case CortexTaskActionV2.ReviewAccept:
                case CortexTaskActionV2.ReviewChanges:
                {
                    Coordinator(workflow);
                    var input = command.Review!;
                    if (workflow.State != CortexTaskWorkflowStateV2.PendingReview || workflow.Submission is not { } submission ||
                        input.Submission != submission.SubmittedTask || input.AttemptId != workflow.AttemptId ||
                        input.AttemptId != submission.AttemptId)
                        throw WorkflowError("submission_stale", "Review must target the exact current submitted revision and attempt.");
                    var accepts = command.Action == CortexTaskActionV2.ReviewAccept;
                    var verified = input.VerifiedEvidenceIds ?? [];
                    if (verified.Any(id => !submission.Evidence.Any(item => item.EvidenceId == id)))
                        throw WorkflowError("evidence_mismatch", "Review names evidence outside the submitted attempt.");
                    if (accepts)
                    {
                        checkedRetainedCopies = await ValidateSubmittedCopiesAsync(submission.Evidence, task,
                            retainedVerifier, localAdmission, token).ConfigureAwait(false);
                        _ = eligibility.Dependencies(task, preserveAttempt: true);
                        if (verified.Count == 0 || submission.Evidence.Any(item =>
                            !verified.Contains(item.EvidenceId, StringComparer.Ordinal) ||
                            item.Availability is CortexTaskEvidenceAvailabilityV2.Missing or CortexTaskEvidenceAvailabilityV2.Unverified))
                            throw WorkflowError("evidence_unverified", "Acceptance requires explicit verification of every submitted evidence reference; missing or unverified evidence cannot prove completion.");
                        if (workflows.Any(child => child.Value.Definition.ParentTaskId == task.TaskId &&
                            child.Value.Definition.Required && !eligibility.Accepted(child.Key)))
                            throw WorkflowError("children_unaccepted", "Every required child and its required descendants must be accepted first.");
                    }
                    updated = updated with { Status = accepts ? CortexTaskStatusV2.Completed : CortexTaskStatusV2.Assigned,
                        CompletedAtUtc = accepts ? provenance.CapturedAtUtc : null, ClaimedBy = accepts ? task.ClaimedBy : null,
                        Workflow = workflow with { State = accepts ? CortexTaskWorkflowStateV2.Accepted : CortexTaskWorkflowStateV2.ChangesRequested,
                            Review = new(input.Submission, input.AttemptId, command.ParticipantTaskId, accepts,
                                input.Note, verified, provenance.CapturedAtUtc) } };
                    break;
                }
                case CortexTaskActionV2.Recover:
                case CortexTaskActionV2.Block:
                    if (workflow.State == CortexTaskWorkflowStateV2.Accepted ||
                        command.ParticipantTaskId != workflow.ParticipantTaskId &&
                        command.ParticipantTaskId != definition.CoordinatorTaskId)
                        throw WorkflowError("recovery_mismatch", "Recovery requires the current participant or Coordinator and preserves accepted work.");
                    updated = updated with { Status = CortexTaskStatusV2.Blocked, BlockedReason = command.Reason,
                        Workflow = workflow with { State = CortexTaskWorkflowStateV2.Recovery, RecoveryReason = command.Reason } };
                    break;
                case CortexTaskActionV2.AuthorizeIndependent:
                    Coordinator(workflow);
                    if (workflow.State != CortexTaskWorkflowStateV2.Pending)
                        throw WorkflowError("claim_ineligible", "Independent assignment authorization belongs to pending candidate work.");
                    updated = updated with { Workflow = workflow with { IndependentAssignment =
                        new(command.ParticipantTaskId, command.ClaimedBy!, command.Reason!, provenance.CapturedAtUtc) } };
                    break;
                case CortexTaskActionV2.Move:
                    Coordinator(workflow);
                    return await MoveWorkflowTaskAsync(command, task, heads, workflows, snapshot.NamespaceRevisionCount,
                        provenance, fingerprint, token).ConfigureAwait(false);
                case CortexTaskActionV2.Reopen:
                    Coordinator(workflow);
                    eligibility.NoAcceptedAncestor(definition, task.TaskId);
                    if (workflow.State is not (CortexTaskWorkflowStateV2.Accepted or CortexTaskWorkflowStateV2.Recovery or CortexTaskWorkflowStateV2.ChangesRequested))
                        throw WorkflowError("review_required", "Active or pending-review work must be reconciled through recovery or review before reopening.");
                    if (workflow.State == CortexTaskWorkflowStateV2.Recovery && string.IsNullOrWhiteSpace(command.Reason))
                        throw WorkflowError("reconciliation_required", "Reopening uncertain work requires an explicit reconciliation reason; it never replays effects.");
                    updated = updated with { Status = CortexTaskStatusV2.Open, ClaimedBy = null, CompletedAtUtc = null,
                        BlockedReason = null, ArchivedAtUtc = null, Workflow = new(definition, CortexTaskWorkflowStateV2.Pending) };
                    break;
                case CortexTaskActionV2.Archive:
                    Coordinator(workflow);
                    if (workflow.State != CortexTaskWorkflowStateV2.Accepted)
                        throw WorkflowError("unsettled_retained", "Active, pending and uncertain evidence cannot be archived as settled.");
                    updated = updated with { Status = CortexTaskStatusV2.Archived, ArchivedAtUtc = provenance.CapturedAtUtc };
                    break;
                case CortexTaskActionV2.Update:
                    if (workflow.State is CortexTaskWorkflowStateV2.PendingReview or CortexTaskWorkflowStateV2.Accepted ||
                        command.ParticipantTaskId != definition.CoordinatorTaskId &&
                        command.ParticipantTaskId != workflow.ParticipantTaskId)
                        throw WorkflowError("submission_locked", "Reconcile or reopen before editing a submitted or accepted task.");
                    updated = updated with { Title = command.Title ?? task.Title, Content = command.Content ?? task.Content };
                    break;
                case CortexTaskActionV2.Assign:
                case CortexTaskActionV2.DependencyAdd:
                case CortexTaskActionV2.DependencyRemove:
                    Coordinator(workflow);
                    eligibility.NoAcceptedAncestor(definition, task.TaskId);
                    if (workflow.State is not (CortexTaskWorkflowStateV2.Pending or CortexTaskWorkflowStateV2.ChangesRequested))
                        throw WorkflowError("definition_locked", "Assignments and dependencies change only while work is pending.");
                    if (command.DependencyId == task.TaskId)
                        throw WorkflowError("dependency_self", "A task cannot depend on itself.");
                    updated = ApplyTaskCommand(command, task, provenance);
                    break;
                default:
                    throw WorkflowError("review_required", "Managed tasks complete only through exact Coordinator review acceptance.");
            }
        }
        if (updated.Dependencies.Count > CortexV2Limits.MaximumDependencies)
            throw WorkflowError("dependency_bound", "The resulting managed dependency set exceeds its fixed bound.");
        CortexTaskWorkflowPolicyV2.ValidateStored(updated.Workflow!, command.Namespace, updated.TaskId);
        var append = TaskAppend(updated, command.IdempotencyKey!, command.Action.ToString(), expected,
            command.Action == CortexTaskActionV2.Create || command.Content is not null,
            command.Action == CortexTaskActionV2.Create || command.Content is not null
                ? Encoding.UTF8.GetBytes(updated.Content) : null, idempotencyFingerprint: fingerprint);
        if (checkedRetainedCopies.Count != 0)
            append = append with
            {
                RequireCurrentBeforeCommit = () => localAdmission!.RequireWriteCurrent(command.Namespace, "cortex_task", token),
                RequiredRetainedCopyPayloads = checkedRetainedCopies
            };
        EnsureResponseFits(new CortexTaskResultV2([command.Namespace], "appended", ToTaskSummary(updated), [], null, null),
            command.MaxUtf8Bytes);
        var batch = await _store.AppendBatchAsync([append],
            [new(command.Namespace, snapshot.NamespaceRevisionCount)], token).ConfigureAwait(false);
        if (!batch.Committed)
            return new([command.Namespace], batch.Disposition, current is null ? null : ToTaskSummary(current), [], null, null);
        return await WorkflowResultAsync(command, batch.Items[0], current, token).ConfigureAwait(false);
    }

    private static CortexTaskV2 ApplyWorkflowClaim(
        CortexTaskV2 task, CortexTaskCommandV2 command, CortexProvenanceV2 provenance,
        IReadOnlyList<CortexRecordCoordinateV2> dependencyReferences) => task with
    {
        Revision = task.Revision + 1,
        UpdatedAtUtc = provenance.CapturedAtUtc,
        Provenance = provenance,
        PhaseId = command.PhaseId ?? task.PhaseId,
        CheckpointSubject = command.CheckpointSubject ?? task.CheckpointSubject,
        Status = CortexTaskStatusV2.Claimed,
        ClaimedBy = command.ClaimedBy,
        BlockedReason = null,
        CompletedAtUtc = null,
        Workflow = task.Workflow! with
        {
            State = CortexTaskWorkflowStateV2.Active,
            AttemptId = command.AttemptId,
            ParticipantTaskId = command.ParticipantTaskId,
            Submission = null,
            Review = null,
            RecoveryReason = null,
            IndependentAssignment = null,
            AcceptedDependencySubmissions = dependencyReferences
        }
    };

    private async ValueTask<CortexTaskResultV2> WorkflowResultAsync(CortexTaskCommandV2 command,
        SqliteCortexV2WriteResult result, CortexTaskV2? current, CancellationToken token)
    {
        if (result.Disposition is not ("appended" or "idempotent"))
            return new([command.Namespace], result.Disposition, current is null ? null : ToTaskSummary(current), [], null, null);
        var stored = await _store.ReadRevisionAsync(command.Namespace, TaskKind, command.TaskId!,
            result.Revision!.Value, token).ConfigureAwait(false) ??
            throw new InvalidDataException("The committed workflow revision is unavailable.");
        return new([command.Namespace], result.Disposition, ToTaskSummary(stored), [], null, null);
    }

    private async ValueTask<CortexTaskResultV2> MoveWorkflowTaskAsync(CortexTaskCommandV2 command,
        CortexTaskV2 task, IReadOnlyDictionary<string, SqliteCortexV2HeadProjection> heads,
        IReadOnlyDictionary<string, CortexTaskWorkflowV2> workflows, long namespaceRevision, CortexProvenanceV2 provenance, string fingerprint, CancellationToken token)
    {
        var definition = task.Workflow!.Definition;
        if (task.Workflow.State is CortexTaskWorkflowStateV2.Active or CortexTaskWorkflowStateV2.PendingReview or CortexTaskWorkflowStateV2.Recovery)
            throw WorkflowError("placement_busy", "Reorder ready or accepted items; a running, submitted or uncertain brief keeps its exact revision.");
        var siblings = heads.Values.Where(item =>
        {
            var value = workflows[item.RecordId];
            return value.Definition.PlanTaskId == definition.PlanTaskId &&
                value.Definition.ParentTaskId == definition.ParentTaskId && item.RecordId != task.TaskId;
        }).OrderBy(item => workflows[item.RecordId].Definition.Order)
            .ThenBy(item => item.RecordId, StringComparer.Ordinal).ToList();
        var anchor = command.BeforeTaskId ?? command.AfterSiblingTaskId;
        var index = siblings.FindIndex(item => item.RecordId == anchor);
        if (index < 0)
            throw WorkflowError("placement_missing", "The placement anchor must be a distinct sibling in this plan.");
        var insertion = index + (command.AfterSiblingTaskId is null ? 0 : 1);
        var before = insertion == 0 ? (long?)null : workflows[siblings[insertion - 1].RecordId].Definition.Order;
        var after = insertion == siblings.Count ? (long?)null : workflows[siblings[insertion].RecordId].Definition.Order;
        long? sparseOrder = before is null && after >= long.MinValue + 1024 ? after - 1024 :
            after is null && before <= long.MaxValue - 1024 ? before + 1024 :
            before is not null && after is not null && (decimal)after.Value - before.Value > 1
                ? (long)decimal.Floor(((decimal)before.Value + after.Value) / 2) : null;
        var rebalance = sparseOrder is null;
        if (rebalance && siblings.Count + 1 > CortexTaskWorkflowLimitsV2.MaximumSiblingWrites)
            throw WorkflowError("placement_bound", "This sibling rebalance exceeds the bounded atomic write limit.");
        if (rebalance && siblings.Any(item => workflows[item.RecordId].State is
                CortexTaskWorkflowStateV2.Active or CortexTaskWorkflowStateV2.PendingReview or CortexTaskWorkflowStateV2.Recovery))
            throw WorkflowError("placement_busy", "No order gap is available; rebalance waits until running, submitted and uncertain sibling briefs are settled.");
        var target = heads[task.TaskId];
        siblings.Insert(insertion, target);
        var appends = new List<SqliteCortexV2AppendRequest>();
        CortexTaskV2? moved = null;
        for (var position = 0; position < siblings.Count; position++)
        {
            var item = siblings[position];
            if (!rebalance && item.RecordId != task.TaskId) continue;
            var original = item.RecordId == task.TaskId ? task :
                ToTask(await RequireHeadAsync(command.Namespace, TaskKind, item.RecordId, token).ConfigureAwait(false));
            if (original.Revision != item.Revision)
                return new([command.Namespace], "stale-revision", ToTaskSummary(task), [], null, null);
            var order = sparseOrder ?? checked((long)position * 1024);
            if (item.RecordId != task.TaskId && original.Workflow!.Definition.Order == order)
                continue;
            var updated = original with { Revision = original.Revision + 1,
                UpdatedAtUtc = provenance.CapturedAtUtc, Provenance = provenance,
                Workflow = original.Workflow! with { Definition = original.Workflow!.Definition with { Order = order } } };
            var key = item.RecordId == task.TaskId ? command.IdempotencyKey! :
                Fingerprint("workflow-move", command.IdempotencyKey!, item.RecordId);
            var append = TaskAppend(updated, key, "Move", original.Revision, false, null,
                idempotencyFingerprint: Fingerprint(fingerprint, item.RecordId));
            if (item.RecordId == task.TaskId)
            {
                moved = updated;
                // The primary receipt retains the exact original command key.
                appends.Insert(0, append with { IdempotencyFingerprint = fingerprint });
            }
            else appends.Add(append);
        }
        EnsureResponseFits(new CortexTaskResultV2([command.Namespace], "appended", ToTaskSummary(moved!), [], null, null),
            command.MaxUtf8Bytes);
        var batch = await _store.AppendBatchAsync(appends, [new(command.Namespace, namespaceRevision)], token).ConfigureAwait(false);
        if (!batch.Committed)
            return new([command.Namespace], batch.Disposition, ToTaskSummary(task), [], null, null);
        return await WorkflowResultAsync(command, batch.Items[0], task, token).ConfigureAwait(false);
    }

    private static CortexTaskWorkflowExceptionV2 WorkflowError(string code, string detail) =>
        new("workflow_" + code, detail);
}
