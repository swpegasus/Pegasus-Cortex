using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2OperationalStore
{
    private async ValueTask<CortexTaskResultV2> ExecuteClaimNextAsync(
        CortexTaskCommandV2 command, CortexProvenanceV2 provenance, CancellationToken token)
    {
        var selection = command.Selection!;
        var fingerprint = Fingerprint(JsonSerializer.Serialize(command, CortexV2Json.Options));
        async ValueTask<CortexTaskResultV2> OriginalResultAsync(SqliteCortexV2WriteResult replay) =>
            await WorkflowResultAsync(command with { TaskId = replay.RecordId }, replay, null, token).ConfigureAwait(false);
        async ValueTask<CortexTaskResultV2> NoWriteAsync(string disposition)
        {
            // Another copy of this exact request can commit after our first probe.
            // Reconcile its retained result without retrying selection or mutation.
            var replay = await _store.ProbeTaskSelectionReplayAsync(command.Namespace, provenance.Actor,
                command.IdempotencyKey!, fingerprint, token).ConfigureAwait(false);
            return replay is null
                ? new([command.Namespace], disposition, null, [], null, null)
                : await OriginalResultAsync(replay).ConfigureAwait(false);
        }

        var original = await _store.ProbeTaskSelectionReplayAsync(command.Namespace, provenance.Actor,
            command.IdempotencyKey!, fingerprint, token).ConfigureAwait(false);
        if (original is not null)
            return await OriginalResultAsync(original).ConfigureAwait(false);
        var snapshot = await _store.ReadTaskWorkflowSnapshotAsync(command.Namespace, selection.ProjectId,
            CortexTaskWorkflowLimitsV2.MaximumProjectTasks, token).ConfigureAwait(false);
        if (!snapshot.Complete)
            throw WorkflowError("scan_incomplete", "ClaimNext requires the complete bounded project snapshot.");
        var eligibility = new TaskWorkflowEligibility(snapshot, command.Namespace);
        var planId = selection.Plan.RecordId;
        if (!eligibility.Heads.TryGetValue(planId, out var planHead) ||
            eligibility.ReadWorkflow(planId).Definition.Kind != CortexTaskWorkflowKindV2.Plan)
            throw WorkflowError("selection_scope_invalid", "The exact selected plan is not in this managed project.");
        if (planHead.Revision != selection.Plan.Revision)
            return await NoWriteAsync("stale-revision").ConfigureAwait(false);
        var root = selection.ParentTaskId ?? planId;
        if (!eligibility.Workflows.TryGetValue(root, out var parent) || parent.Definition.PlanTaskId != planId)
            throw WorkflowError("selection_scope_invalid", "The selected parent must belong to the exact same project and plan.");

        var children = eligibility.Workflows.Where(item => item.Value.Definition.PlanTaskId == planId &&
                item.Value.Definition.ParentTaskId is not null)
            .GroupBy(item => item.Value.Definition.ParentTaskId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.OrderBy(item => item.Value.Definition.Order)
                    .ThenBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Key).ToArray(),
                StringComparer.Ordinal);
        var candidates = new List<string>();
        void Traverse(string id, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 32 || candidates.Count > CortexTaskWorkflowLimitsV2.MaximumProjectTasks)
                throw WorkflowError("hierarchy_invalid", "Selection exceeds its complete bounded hierarchy.");
            if (children.TryGetValue(id, out var descendants))
                foreach (var child in descendants) Traverse(child, depth + 1);
            if (eligibility.ReadWorkflow(id).Definition.Kind == CortexTaskWorkflowKindV2.Task)
                candidates.Add(id);
        }
        Traverse(root, 0);
        // Read limits do not page this mutation's candidate search. The already
        // complete project snapshot bounds every node and edge; ready work after
        // an ineligible prefix cannot be silently skipped as an empty result.
        foreach (var id in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!eligibility.TryClaimEligible(id, command, out var dependencies))
                continue;
            var selected = await RequireHeadAsync(command.Namespace, TaskKind, id, token).ConfigureAwait(false);
            if (selected.Revision != eligibility.Heads[id].Revision)
                return await NoWriteAsync("stale-revision").ConfigureAwait(false);
            var task = ToTask(selected);
            var claimed = ApplyWorkflowClaim(task, command, provenance, dependencies);
            CortexTaskWorkflowPolicyV2.ValidateStored(claimed.Workflow!, command.Namespace, claimed.TaskId);
            EnsureResponseFits(new CortexTaskResultV2([command.Namespace], "appended",
                ToTaskSummary(claimed), [], null, null), command.MaxUtf8Bytes);
            var append = TaskAppend(claimed, command.IdempotencyKey!, "ClaimNext", task.Revision,
                contentChanged: false, content: null, idempotencyFingerprint: fingerprint);
            var batch = await _store.AppendBatchAsync([append],
                [new(command.Namespace, snapshot.NamespaceRevisionCount)], token).ConfigureAwait(false);
            if (!batch.Committed)
                return await NoWriteAsync(batch.Disposition).ConfigureAwait(false);
            return await WorkflowResultAsync(command with { TaskId = id }, batch.Items[0], task, token).ConfigureAwait(false);
        }
        // Empty and stale outcomes commit no task revision and reserve no key.
        return await NoWriteAsync("no-eligible-work").ConfigureAwait(false);
    }
}
