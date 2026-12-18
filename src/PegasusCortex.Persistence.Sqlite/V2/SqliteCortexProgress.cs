using System.Text;
using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2OperationalStore
{
    private async ValueTask<CortexTaskResultV2> ExecuteProgressAsync(
        CortexTaskCommandV2 command, CancellationToken token)
    {
        return command.Action == CortexTaskActionV2.CaptureCheckpoint
            ? await CaptureProgressAsync(command, token).ConfigureAwait(false)
            : await CompareProgressAsync(command, token).ConfigureAwait(false);
    }

    private async ValueTask<CortexTaskResultV2> CaptureProgressAsync(
        CortexTaskCommandV2 command, CancellationToken token)
    {
        var provenance = command.EffectiveProvenance ??
            throw new InvalidDataException("A progress capture requires Core-stamped provenance.");
        var selection = command.Selection!;
        var fingerprint = Fingerprint(JsonSerializer.Serialize(command, CortexV2Json.Options));
        var markerId = "progress." + Fingerprint(command.Namespace, provenance.Actor, command.IdempotencyKey!);
        // Generated manifest/time are deliberately absent from the request fingerprint.
        // The same original key resolves before today's plan and snapshot are inspected.
        var probe = new SqliteCortexV2AppendRequest(command.Namespace, KnowledgeKind, markerId, 0,
            command.IdempotencyKey!, provenance.Actor, "CaptureCheckpoint", "Progress baseline",
            [], string.Empty, Encoding.UTF8.GetBytes(string.Empty), Searchable: false)
        {
            IdempotencyFingerprint = fingerprint
        };
        async ValueTask<CortexTaskResultV2> OriginalAsync(SqliteCortexV2WriteResult result)
        {
            if (result.Disposition != SqliteCortexV2WriteDispositions.Idempotent)
                return new([command.Namespace], result.Disposition, null, [], null, null);
            var exact = await _store.ReadRevisionAsync(command.Namespace, KnowledgeKind, markerId,
                result.Revision!.Value, token).ConfigureAwait(false) ??
                throw new InvalidDataException("The retained progress marker is unavailable.");
            var marker = ToKnowledge(exact).ProgressBaseline ??
                throw new InvalidDataException("The retained progress result lost its typed marker.");
            return new([command.Namespace], result.Disposition, null, [], null, null,
                ProgressBaseline: CortexProgressPolicyV2.ToReceipt(command.Namespace, markerId, marker));
        }
        async ValueTask<CortexTaskResultV2> NoWriteAsync(string disposition)
        {
            // Reconcile a concurrent identical commit using a read-only probe, never
            // rerun capture against a newer project snapshot.
            var replay = await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false);
            return replay is null
                ? new([command.Namespace], disposition, null, [], null, null)
                : await OriginalAsync(replay).ConfigureAwait(false);
        }
        var original = await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false);
        if (original is not null) return await OriginalAsync(original).ConfigureAwait(false);
        var snapshot = await _store.ReadTaskWorkflowSnapshotAsync(command.Namespace, selection.ProjectId,
            CortexTaskWorkflowLimitsV2.MaximumProjectTasks, token).ConfigureAwait(false);
        var eligibility = new TaskWorkflowEligibility(snapshot, command.Namespace);
        if (!ProgressAnchorMatches(eligibility, selection))
            return await NoWriteAsync("stale-revision").ConfigureAwait(false);
        if (eligibility.ReadWorkflow(selection.Plan.RecordId).Definition.CoordinatorTaskId != command.ParticipantTaskId)
            throw WorkflowError("coordinator_required", "Only the declared plan Coordinator may capture its baseline.");
        var tasks = snapshot.Items.OrderBy(item => item.RecordId, StringComparer.Ordinal)
            .Select(item => new CortexProgressTaskRevisionV2(item.RecordId, item.Revision)).ToArray();
        var retained = await _store.ReadTaskWorkflowRevisionSnapshotAsync(command.Namespace, selection.ProjectId,
            tasks, token).ConfigureAwait(false);
        if (retained.Snapshot is null || retained.MissingReferences.Count != 0)
            throw WorkflowError("baseline_references_unavailable", "Required historical task metadata is unavailable; nothing was captured.");
        foreach (var taskId in eligibility.Workflows.Keys)
        {
            token.ThrowIfCancellationRequested();
            _ = eligibility.Accepted(taskId);
        }
        var baseline = new CortexProgressBaselineV2("cortex.progress-baseline/1", selection.ProjectId,
            selection.Plan, command.ParticipantTaskId!, command.Checkpoint!.Kind, command.Checkpoint.Label,
            command.Checkpoint.Note, provenance.CapturedAtUtc, snapshot.NamespaceRevisionCount,
            tasks, CortexProgressPolicyV2.ManifestSha256(tasks));
        CortexProgressPolicyV2.ValidateStored(baseline, command.Namespace);
        var knowledge = new CortexKnowledgeV2(command.Namespace, markerId, 1,
            CortexKnowledgeStateV2.Active, CortexKnowledgeKindV2.Observation, CortexKnowledgeTierV2.Verified,
            "Progress baseline: " + baseline.Label,
            "Immutable Cortex managed-project progress baseline. Publication labels describe a declared observation.",
            [], provenance, null, provenance.CapturedAtUtc, provenance.CapturedAtUtc, null, baseline);
        var append = KnowledgeAppend(knowledge, command.IdempotencyKey!, "CaptureCheckpoint", 0,
            contentChanged: true, Encoding.UTF8.GetBytes(knowledge.Content), fingerprint);
        // Count the entire attributes wrapper, not merely the manifest, before any write.
        CortexProgressPolicyV2.RequireAttributesFit(append.AttributesJson);
        if (knowledge.Content.Length > CortexV2Limits.MaximumContentCharacters)
            throw new InvalidDataException("The progress marker content exceeds the semantic limit.");
        var receipt = CortexProgressPolicyV2.ToReceipt(command.Namespace, markerId, baseline);
        EnsureResponseFits(new CortexTaskResultV2([command.Namespace], "idempotent", null, [], null, null,
            ProgressBaseline: receipt), command.MaxUtf8Bytes);
        var batch = await _store.AppendBatchAsync([append],
            [new(command.Namespace, snapshot.NamespaceRevisionCount)], token).ConfigureAwait(false);
        if (!batch.Committed) return await NoWriteAsync(batch.Disposition).ConfigureAwait(false);
        if (batch.Items[0].Disposition == SqliteCortexV2WriteDispositions.Idempotent)
            return await OriginalAsync(batch.Items[0]).ConfigureAwait(false);
        return new([command.Namespace], batch.Items[0].Disposition, null, [], null, null, ProgressBaseline: receipt);
    }

    private async ValueTask<CortexTaskResultV2> CompareProgressAsync(CortexTaskCommandV2 command, CancellationToken token)
    {
        var coordinate = command.Baseline!;
        var record = await _store.ReadRevisionAsync(command.Namespace, KnowledgeKind, coordinate.RecordId,
            coordinate.Revision!.Value, token).ConfigureAwait(false);
        if (record is null)
            throw WorkflowError("baseline_unavailable", "The exact progress baseline is unavailable; no progress was inferred.");
        var baseline = ToKnowledge(record).ProgressBaseline ??
            throw WorkflowError("baseline_invalid", "The exact knowledge revision is not a typed progress baseline.");
        var selection = command.Selection!;
        if (baseline.ProjectId != selection.ProjectId || baseline.AnchorPlan.RecordId != selection.Plan.RecordId)
            throw WorkflowError("selection_scope_invalid", "The baseline and current plan must belong to the same project.");
        var current = await _store.ReadTaskWorkflowSnapshotAsync(command.Namespace, selection.ProjectId,
            CortexTaskWorkflowLimitsV2.MaximumProjectTasks, token).ConfigureAwait(false);
        var now = new TaskWorkflowEligibility(current, command.Namespace);
        if (!ProgressAnchorMatches(now, selection))
            return new([command.Namespace], "stale-revision", null, [], null, null);
        var cursor = "progress1." + current.NamespaceRevisionCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." +
            Fingerprint(command.Namespace, coordinate.RecordId, coordinate.Revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                baseline.ManifestSha256, JsonSerializer.Serialize(selection, CortexV2Json.Options));
        if (command.SnapshotCursor is not null && command.SnapshotCursor != cursor)
            return new([command.Namespace], "stale-revision", null, [], null, null);
        var beforeResult = await _store.ReadTaskWorkflowRevisionSnapshotAsync(command.Namespace, selection.ProjectId,
            baseline.Tasks, token).ConfigureAwait(false);
        // Exact metadata existence is distinct from payload availability. Validate
        // references for the current snapshot too, without following newer heads.
        var currentResult = await _store.ReadTaskWorkflowRevisionSnapshotAsync(command.Namespace, selection.ProjectId,
            current.Items.Select(item => new CortexProgressTaskRevisionV2(item.RecordId, item.Revision)).ToArray(),
            token).ConfigureAwait(false);
        var missing = beforeResult.MissingReferences.Concat(currentResult.MissingReferences).Distinct()
            .OrderBy(item => item.RecordId, StringComparer.Ordinal).ThenBy(item => item.Revision).ToArray();
        var receipt = CortexProgressPolicyV2.ToReceipt(command.Namespace, coordinate.RecordId, baseline);
        if (missing.Length != 0 || beforeResult.Snapshot is null || currentResult.Snapshot is null)
        {
            var unavailable = new CortexProgressReportV2(receipt, current.NamespaceRevisionCount, cursor,
                false, missing, null, []);
            var result = new CortexTaskResultV2([command.Namespace], "progress-unavailable", null, [], null, null,
                Progress: unavailable);
            EnsureResponseFits(result, command.MaxUtf8Bytes);
            return result;
        }
        var before = new TaskWorkflowEligibility(beforeResult.Snapshot, command.Namespace);
        var planId = selection.Plan.RecordId;
        var ids = before.Workflows.Where(item => item.Value.Definition.PlanTaskId == planId).Select(item => item.Key)
            .Concat(now.Workflows.Where(item => item.Value.Definition.PlanTaskId == planId).Select(item => item.Key))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var items = new List<CortexProgressItemV2>(ids.Length);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            CortexTaskWorkflowV2? oldWorkflow = before.Workflows.TryGetValue(id, out var oldValue) &&
                oldValue.Definition.PlanTaskId == planId ? oldValue : null;
            CortexTaskWorkflowV2? newWorkflow = now.Workflows.TryGetValue(id, out var newValue) &&
                newValue.Definition.PlanTaskId == planId ? newValue : null;
            var oldAccepted = oldWorkflow is not null && before.Accepted(id);
            var newAccepted = newWorkflow is not null && now.Accepted(id);
            var oldReference = oldWorkflow is not null && before.Heads.TryGetValue(id, out var oldHead)
                ? new CortexRecordCoordinateV2(command.Namespace, CortexRecordTypeV2.Task, id, oldHead.Revision) : null;
            var newReference = newWorkflow is not null && now.Heads.TryGetValue(id, out var newHead)
                ? new CortexRecordCoordinateV2(command.Namespace, CortexRecordTypeV2.Task, id, newHead.Revision) : null;
            // Restored prerequisite validity of the SAME review is not a new completion.
            var newlyAccepted = newAccepted && (oldWorkflow?.Review is not { Accepted: true } oldReview ||
                oldReview.Submission != newWorkflow!.Review!.Submission || oldReview.AttemptId != newWorkflow.Review.AttemptId);
            items.Add(new(id, oldReference, newReference, oldWorkflow?.State, newWorkflow?.State,
                oldAccepted, newAccepted, oldReference != newReference || oldAccepted != newAccepted, newlyAccepted));
        }
        CortexProgressRequiredCountsV2 RequiredCounts(TaskWorkflowEligibility view)
        {
            var root = view.ReadWorkflow(planId).Definition;
            if (root.Kind != CortexTaskWorkflowKindV2.Plan || root.PlanTaskId != planId || root.ParentTaskId is not null)
                throw WorkflowError("hierarchy_invalid", "Required progress needs one unambiguous selected plan root.");
            // The root is an anchor. Its own Required flag does not erase the
            // required work inside it. Each snapshot owns its own path memo.
            var required = new Dictionary<string, bool>(StringComparer.Ordinal) { [planId] = true };
            var path = new HashSet<string>(StringComparer.Ordinal);
            bool RequiredForPlan(string id)
            {
                if (required.TryGetValue(id, out var value)) return value;
                if (!path.Add(id) || path.Count > 32 || !view.Workflows.TryGetValue(id, out var workflow) ||
                    workflow.Definition.PlanTaskId != planId || workflow.Definition.ParentTaskId is not { } parent)
                    throw WorkflowError("hierarchy_invalid", "Required progress hierarchy is unresolved, cyclic or outside the selected plan.");
                try
                {
                    // Resolve even optional paths so broken ancestry cannot be
                    // hidden by a false Required flag.
                    var parentRequired = RequiredForPlan(parent);
                    return required[id] = workflow.Definition.Required && parentRequired;
                }
                finally { path.Remove(id); }
            }
            var workTasks = 0;
            var acceptedWorkTasks = 0;
            var sections = 0;
            var acceptedSections = 0;
            foreach (var item in view.Workflows.Where(item => item.Value.Definition.PlanTaskId == planId))
            {
                token.ThrowIfCancellationRequested();
                if (item.Key == planId) continue;
                if (!RequiredForPlan(item.Key)) continue;
                switch (item.Value.Definition.Kind)
                {
                    case CortexTaskWorkflowKindV2.Task:
                        workTasks++;
                        if (view.Accepted(item.Key)) acceptedWorkTasks++;
                        break;
                    case CortexTaskWorkflowKindV2.Section:
                        sections++;
                        if (view.Accepted(item.Key)) acceptedSections++;
                        break;
                    default:
                        throw WorkflowError("hierarchy_invalid", "Only work tasks and sections can descend from the selected plan.");
                }
            }
            return new(workTasks, acceptedWorkTasks, sections, acceptedSections, view.Accepted(planId));
        }
        IReadOnlyList<CortexProgressGroupV2> Groups(TaskWorkflowEligibility view) =>
            view.Workflows.Where(item => item.Value.Definition.PlanTaskId == planId)
                .GroupBy(item => (item.Value.Definition.Kind, item.Value.State))
                .OrderBy(group => group.Key.Kind).ThenBy(group => group.Key.State)
                .Select(group => new CortexProgressGroupV2(group.Key.Kind, group.Key.State, group.Count(),
                    group.Count(item => view.Accepted(item.Key)))).ToArray();
        var summary = new CortexProgressSummaryV2(Groups(before), Groups(now),
            items.Count(item => item.Baseline is null), items.Count(item => item.Baseline is not null && item.Current is not null && item.Baseline != item.Current),
            items.Count(item => item.NewlyAccepted), RequiredCounts(before), RequiredCounts(now));
        if (command.AfterTaskId is not null && !ids.Contains(command.AfterTaskId, StringComparer.Ordinal))
            throw WorkflowError("cursor_invalid", "The progress continuation no longer names this exact result scope.");
        var page = items.Where(item => command.AfterTaskId is null ||
            string.CompareOrdinal(item.TaskId, command.AfterTaskId) > 0).Take(command.Limit + 1).ToArray();
        var more = page.Length > command.Limit;
        var selected = page.Take(command.Limit).ToArray();
        var report = new CortexProgressReportV2(receipt, current.NamespaceRevisionCount, cursor, true, [], summary, selected);
        var response = new CortexTaskResultV2([command.Namespace], "progress", null, [], null,
            more ? selected[^1].TaskId : null, Progress: report);
        EnsureResponseFits(response, command.MaxUtf8Bytes);
        return response;
    }

    private static bool ProgressAnchorMatches(TaskWorkflowEligibility view, CortexTaskClaimNextInputV2 selection) =>
        view.Heads.TryGetValue(selection.Plan.RecordId, out var head) && head.Revision == selection.Plan.Revision &&
        view.ReadWorkflow(selection.Plan.RecordId).Definition.Kind == CortexTaskWorkflowKindV2.Plan;

    private static void RequireMutableKnowledge(CortexKnowledgeV2 value)
    {
        if (value.ProgressBaseline is not null)
            throw WorkflowError("baseline_immutable", "Progress baselines are immutable. Capture a new marker for a correction.");
    }
}
