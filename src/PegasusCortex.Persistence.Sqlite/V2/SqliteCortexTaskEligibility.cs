using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2OperationalStore
{
    // One bounded, parsed-once metadata view drives explicit and selected
    // claims. It never hydrates an unselected task's immutable content.
    private sealed class TaskWorkflowEligibility
    {
        private readonly string _namespace;
        private readonly string _projectId;
        private readonly IReadOnlyDictionary<string, TaskMetadata> _metadata;
        private readonly IReadOnlyDictionary<string, string[]> _requiredChildren;
        private readonly Dictionary<string, bool> _acceptance = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, SqliteCortexV2HeadProjection> Heads { get; }
        public IReadOnlyDictionary<string, CortexTaskWorkflowV2> Workflows { get; }

        public TaskWorkflowEligibility(SqliteCortexV2TaskWorkflowSnapshot snapshot, string @namespace)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (snapshot.Namespace != @namespace)
                throw new InvalidDataException("workflow_snapshot_namespace_invalid");
            _namespace = @namespace;
            _projectId = snapshot.ProjectId;
            if (!snapshot.Complete)
                throw WorkflowError("scan_incomplete", "The complete project workflow exceeds the bounded snapshot; no eligibility or completion was admitted.");
            Heads = snapshot.Items.ToDictionary(item => item.RecordId, StringComparer.Ordinal);
            _metadata = snapshot.Items.ToDictionary(item => item.RecordId,
                item => ParseTaskMetadata(item.AttributesJson), StringComparer.Ordinal);
            Workflows = _metadata.ToDictionary(item => item.Key, item => item.Value.Workflow ??
                throw new InvalidDataException("workflow_metadata_invalid"), StringComparer.Ordinal);
            foreach (var item in Workflows)
                CortexTaskWorkflowPolicyV2.ValidateStored(item.Value, @namespace, item.Key);
            _requiredChildren = Workflows.Where(item => item.Value.Definition.Required &&
                    item.Value.Definition.ParentTaskId is not null)
                .GroupBy(item => item.Value.Definition.ParentTaskId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(item => item.Key).ToArray(), StringComparer.Ordinal);
            // Relationships remain qualified by this complete same-namespace,
            // same-project snapshot, including data admitted by other typed owners.
            foreach (var item in Workflows)
            {
                var value = item.Value.Definition;
                if (value.Kind == CortexTaskWorkflowKindV2.Plan)
                {
                    if (value.PlanTaskId != item.Key || value.ParentTaskId is not null)
                        throw WorkflowError("hierarchy_invalid", "A stored plan has inconsistent stable references.");
                }
                else if (value.ParentTaskId is null || value.ParentTaskId == item.Key || value.PlanTaskId == item.Key ||
                    !Workflows.TryGetValue(value.ParentTaskId, out var parent) ||
                    !Workflows.TryGetValue(value.PlanTaskId, out var plan) ||
                    parent.Definition.PlanTaskId != value.PlanTaskId ||
                    parent.Definition.CoordinatorTaskId != value.CoordinatorTaskId ||
                    plan.Definition.Kind != CortexTaskWorkflowKindV2.Plan ||
                    plan.Definition.CoordinatorTaskId != value.CoordinatorTaskId)
                    throw WorkflowError("hierarchy_invalid", "A stored parent, plan or Coordinator reference is unresolved or inconsistent.");
                var ancestry = new HashSet<string>(StringComparer.Ordinal) { item.Key };
                for (var parentId = value.ParentTaskId; parentId is not null;)
                {
                    if (!ancestry.Add(parentId) || ancestry.Count > 32 || !Workflows.TryGetValue(parentId, out var ancestor))
                        throw WorkflowError("hierarchy_invalid", "Stored hierarchy is unresolved, cyclic or exceeds its depth bound.");
                    parentId = ancestor.Definition.ParentTaskId;
                }
                var dependencies = _metadata[item.Key].Dependencies;
                if (dependencies is null || dependencies.Count > CortexV2Limits.MaximumDependencies ||
                    dependencies.Any(id => string.IsNullOrWhiteSpace(id)) ||
                    dependencies.Distinct(StringComparer.Ordinal).Count() != dependencies.Count)
                    throw new InvalidDataException("workflow_dependency_metadata_invalid");
            }
        }

        public CortexTaskWorkflowV2 ReadWorkflow(string id)
        {
            return Workflows.TryGetValue(id, out var value) ? value :
                throw WorkflowError("reference_missing", "A required same-project managed task is missing.");
        }

        public bool Accepted(string id) => Accepted(id, visited: null);

        public void NoAcceptedAncestor(CortexTaskWorkflowDefinitionV2 value, string taskId)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { taskId };
            for (var parent = value.ParentTaskId; parent is not null; parent = ReadWorkflow(parent).Definition.ParentTaskId)
            {
                if (!seen.Add(parent) || seen.Count > 32)
                    throw WorkflowError("hierarchy_invalid", "Workflow hierarchy contains a cycle or exceeds its depth bound.");
                if (ReadWorkflow(parent).State is CortexTaskWorkflowStateV2.Accepted or CortexTaskWorkflowStateV2.PendingReview)
                    throw WorkflowError("parent_locked", "Reconcile or reopen the parent before changing required work beneath its review.");
            }
        }

        private bool Accepted(string id, HashSet<string>? visited)
        {
            var value = ReadWorkflow(id);
            var seen = visited is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(visited, StringComparer.Ordinal);
            if (!seen.Add(id) || seen.Count > 32)
                throw WorkflowError("hierarchy_invalid", "Workflow acceptance contains a cycle or exceeds its depth bound.");
            // Each project node is evaluated at most once. Diamond prerequisite
            // graphs share cached results; the active path still rejects cycles.
            if (_acceptance.TryGetValue(id, out var cached)) return cached;
            if (value.State != CortexTaskWorkflowStateV2.Accepted ||
                value.Submission is null || value.Review is not { Accepted: true } review ||
                review.Submission != value.Submission.SubmittedTask || review.AttemptId != value.AttemptId)
                return _acceptance[id] = false;
            var dependencies = _metadata[id].Dependencies;
            var acceptedDependencies = value.AcceptedDependencySubmissions ?? [];
            if (acceptedDependencies.Count != dependencies.Count)
                return _acceptance[id] = false;
            foreach (var dependencyId in dependencies)
            {
                if (!Accepted(dependencyId, seen) ||
                    !acceptedDependencies.Contains(ReadWorkflow(dependencyId).Submission!.SubmittedTask))
                    return _acceptance[id] = false;
            }
            if (_requiredChildren.TryGetValue(id, out var children) &&
                children.Any(child => !Accepted(child, seen)))
                return _acceptance[id] = false;
            return _acceptance[id] = true;
        }

        public IReadOnlyList<CortexRecordCoordinateV2> Dependencies(CortexTaskV2 task, bool preserveAttempt)
        {
            var references = new List<CortexRecordCoordinateV2>();
            foreach (var id in task.Dependencies)
            {
                // Direct dependency labels may be unresolved while work is
                // planned. Accepted prerequisite closure still uses exact refs
                // and keeps missing or malformed immutable references fatal.
                if (id == task.TaskId || !Workflows.TryGetValue(id, out var dependency) || !Accepted(id))
                    throw WorkflowError("dependency_unaccepted", "Every dependency must have an accepted current managed submission.");
                if (dependency.Definition.ProjectId != _projectId)
                    throw WorkflowError("dependency_project", "A dependency escaped the workflow project.");
                references.Add(dependency.Submission!.SubmittedTask);
            }
            if (preserveAttempt && !(task.Workflow!.AcceptedDependencySubmissions ?? [])
                .OrderBy(item => item.RecordId, StringComparer.Ordinal)
                .SequenceEqual(references.OrderBy(item => item.RecordId, StringComparer.Ordinal)))
                throw WorkflowError("dependency_attempt_changed", "A dependency submission changed after this claim; reconcile this attempt.");
            return references;
        }

        public void ValidateHierarchy(CortexTaskWorkflowDefinitionV2 value, string taskId)
        {
            if (value.Kind == CortexTaskWorkflowKindV2.Plan)
            {
                if (value.PlanTaskId != taskId || value.ParentTaskId is not null)
                    throw WorkflowError("hierarchy_invalid", "A plan references its own stable task ID and has no parent.");
            }
            else
            {
                if (value.ParentTaskId is null || value.ParentTaskId == taskId || value.PlanTaskId == taskId)
                    throw WorkflowError("hierarchy_invalid", "Sections and tasks require a distinct managed parent and plan.");
                var parent = ReadWorkflow(value.ParentTaskId);
                var plan = ReadWorkflow(value.PlanTaskId);
                if (parent.Definition.PlanTaskId != value.PlanTaskId ||
                    parent.Definition.CoordinatorTaskId != value.CoordinatorTaskId ||
                    plan.Definition.Kind != CortexTaskWorkflowKindV2.Plan ||
                    plan.Definition.CoordinatorTaskId != value.CoordinatorTaskId)
                    throw WorkflowError("hierarchy_invalid", "Parent, plan and Coordinator references must agree.");
                NoAcceptedAncestor(value, taskId);
            }
        }

        public IReadOnlyList<CortexRecordCoordinateV2> RequireClaimEligible(
            CortexTaskV2 task, CortexTaskCommandV2 command)
        {
            var workflow = task.Workflow ??
                throw WorkflowError("not_configured", "Enroll the task before using workflow fields.");
            if (command.ParticipantTaskId is null)
                throw WorkflowError("participant_required", "A managed mutation requires its actual declared participant reference.");
            if (workflow.State is not (CortexTaskWorkflowStateV2.Pending or CortexTaskWorkflowStateV2.ChangesRequested) ||
                task.Status is not (CortexTaskStatusV2.Open or CortexTaskStatusV2.Assigned) ||
                command.AttemptId is null || command.AttemptId == workflow.AttemptId ||
                task.Assignee is not null && task.Assignee != command.ClaimedBy)
                throw WorkflowError("claim_ineligible", "Claim needs ready work, the assigned label, and a fresh attempt ID.");
            NoAcceptedAncestor(workflow.Definition, task.TaskId);
            foreach (var other in Heads.Values.Where(item => item.RecordId != task.TaskId))
            {
                var prior = ReadWorkflow(other.RecordId);
                if (prior.ParticipantTaskId != command.ParticipantTaskId ||
                    prior.State is CortexTaskWorkflowStateV2.Pending or CortexTaskWorkflowStateV2.Accepted)
                    continue;
                if (prior.State != CortexTaskWorkflowStateV2.PendingReview ||
                    workflow.IndependentAssignment?.ParticipantTaskId != command.ParticipantTaskId ||
                    workflow.IndependentAssignment.CoordinatorTaskId != workflow.Definition.CoordinatorTaskId)
                    throw WorkflowError("participant_unsettled", "The participant has active, pending-review or recovery work; an independent pending-review exception must be explicit.");
            }
            return Dependencies(task, preserveAttempt: false);
        }

        public bool TryClaimEligible(string taskId, CortexTaskCommandV2 command,
            out IReadOnlyList<CortexRecordCoordinateV2> references)
        {
            var workflow = ReadWorkflow(taskId);
            var head = Heads[taskId];
            var metadata = _metadata[taskId];
            // This empty-body projection is confined to eligibility. It must
            // never escape as an exact task read, receipt, or execution brief.
            var projection = new CortexTaskV2(_namespace, taskId, head.Revision, metadata.Status,
                head.Title, string.Empty, metadata.Assignee, metadata.ClaimedBy, metadata.Dependencies,
                metadata.BlockedReason, metadata.CreatedAtUtc, metadata.UpdatedAtUtc,
                metadata.CompletedAtUtc, metadata.ArchivedAtUtc, metadata.Provenance,
                metadata.PhaseId, metadata.CheckpointSubject, workflow);
            try
            {
                references = RequireClaimEligible(projection, command);
                return true;
            }
            catch (CortexTaskWorkflowExceptionV2 error) when (error.Code is
                "workflow_claim_ineligible" or "workflow_parent_locked" or
                "workflow_participant_unsettled" or "workflow_dependency_unaccepted")
            {
                references = [];
                return false;
            }
        }
    }
}
