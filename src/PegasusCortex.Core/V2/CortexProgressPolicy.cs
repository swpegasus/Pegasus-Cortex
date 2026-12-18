using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.Retention;
using static Pegasus.Cortex.Core.V2.CortexV2Policy;

namespace Pegasus.Cortex.Core.V2;

public static class CortexProgressPolicyV2
{
    public static bool IsAction(CortexTaskActionV2 action) =>
        action is CortexTaskActionV2.CaptureCheckpoint or CortexTaskActionV2.ProgressSince;

    public static bool IsReadAction(CortexTaskActionV2 action) => action is
        CortexTaskActionV2.List or CortexTaskActionV2.Get or CortexTaskActionV2.History or CortexTaskActionV2.ProgressSince;

    public static bool HasProgressInput(CortexTaskCommandV2 command) =>
        IsAction(command.Action) || command.Checkpoint is not null ||
        command.Baseline is not null || command.SnapshotCursor is not null;

    public static void Validate(CortexTaskCommandV2 command)
    {
        if (!IsAction(command.Action))
        {
            if (command.Checkpoint is not null || command.Baseline is not null || command.SnapshotCursor is not null)
                throw new ArgumentException("Checkpoint, baseline and snapshotCursor belong only to their progress actions.");
            return;
        }
        var selection = command.Selection ?? throw new ArgumentException("A progress action requires selection.");
        RequireIdentifier(selection.ProjectId, nameof(selection.ProjectId));
        CortexTaskWorkflowPolicyV2.RequireExactTask(selection.Plan, command.Namespace);
        if (selection.ParentTaskId is not null)
            throw new ArgumentException("Progress capture and comparison use a complete project with one selected plan, not a parent subtree.");
        if (command.TaskId is not null || command.ExpectedRevision is not null || command.Title is not null ||
            command.Content is not null || command.Assignee is not null || command.ClaimedBy is not null ||
            command.AttemptId is not null || command.Reason is not null || command.DependencyId is not null ||
            command.Dependencies is not null || command.FirstRevision is not null || command.LastRevision is not null ||
            command.PhaseId is not null || command.CheckpointSubject is not null || command.Workflow is not null ||
            command.Submission is not null || command.Review is not null || command.BeforeTaskId is not null ||
            command.AfterSiblingTaskId is not null)
            throw new ArgumentException("Progress actions cannot edit or claim tasks; marker identity and revisions are server-owned.");

        if (command.Action == CortexTaskActionV2.CaptureCheckpoint)
        {
            RequireIdentifier(command.ParticipantTaskId, nameof(command.ParticipantTaskId));
            if (command.Checkpoint is not { } input || command.Baseline is not null ||
                command.AfterTaskId is not null || command.SnapshotCursor is not null ||
                command.Limit != CortexV2Limits.DefaultPageSize)
                throw new ArgumentException("Capture requires checkpoint input and has no baseline or paging inputs.");
            RequireEnum(input.Kind, nameof(input.Kind));
            RequireText(input.Label, CortexProgressLimitsV2.MaximumLabelCharacters, nameof(input.Label));
            RequireOptionalText(input.Note, CortexProgressLimitsV2.MaximumNoteCharacters, nameof(input.Note), allowEmpty: true);
        }
        else
        {
            if (command.Checkpoint is not null || command.ParticipantTaskId is not null || command.IdempotencyKey is not null)
                throw new ArgumentException("ProgressSince is a read and accepts no checkpoint, participant or write key.");
            RequireKnowledgeReference(command.Baseline, command.Namespace);
            if ((command.AfterTaskId is null) != (command.SnapshotCursor is null))
                throw new ArgumentException("afterTaskId and snapshotCursor must be absent together or supplied together.");
            RequireOptionalIdentifier(command.AfterTaskId, nameof(command.AfterTaskId));
            RequireOptionalCursor(command.SnapshotCursor, nameof(command.SnapshotCursor));
        }
    }

    public static void ValidateStored(CortexProgressBaselineV2 baseline, string ns)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ValidateHeader(baseline.Schema, baseline.ProjectId, baseline.AnchorPlan, baseline.CoordinatorTaskId,
            baseline.Kind, baseline.Label, baseline.CapturedAtUtc, baseline.SnapshotRevisionCount,
            baseline.ManifestSha256, ns);
        RequireOptionalText(baseline.Note, CortexProgressLimitsV2.MaximumNoteCharacters, nameof(baseline.Note), allowEmpty: true);
        ValidateRevisions(baseline.Tasks);
        if (!baseline.Tasks.Any(task => task.TaskId == baseline.AnchorPlan.RecordId && task.Revision == baseline.AnchorPlan.Revision) ||
            baseline.ManifestSha256 != ManifestSha256(baseline.Tasks))
            throw new InvalidDataException("progress_baseline_manifest_invalid");
        CortexRetentionContentPolicy.RequireSemanticAccepted(baseline.Label, baseline.Note);
        RequireAttributesFit(JsonSerializer.Serialize(baseline, CortexV2Json.Options));
    }

    public static string ManifestSha256(IReadOnlyList<CortexProgressTaskRevisionV2> entries)
    {
        ValidateRevisions(entries);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries, CortexV2Json.Options)));
    }

    public static CortexProgressBaselineReceiptV2 ToReceipt(string ns, string markerId, CortexProgressBaselineV2 baseline)
    {
        RequireIdentifier(markerId, nameof(markerId));
        ValidateStored(baseline, ns);
        return new(new(ns, CortexRecordTypeV2.Knowledge, markerId, 1), baseline.Schema, baseline.ProjectId,
            baseline.AnchorPlan, baseline.CoordinatorTaskId, baseline.Kind, baseline.Label, baseline.CapturedAtUtc,
            baseline.SnapshotRevisionCount, baseline.Tasks.Count, baseline.ManifestSha256);
    }

    // Providers must call this for the final whole attributes object as well as
    // the marker itself; the wrapper and provenance count toward the same bound.
    public static void RequireAttributesFit(string attributesJson)
    {
        ArgumentNullException.ThrowIfNull(attributesJson);
        if (Encoding.UTF8.GetByteCount(attributesJson) >= CortexProgressLimitsV2.MaximumAttributesUtf8Bytes)
            throw new CortexTaskWorkflowExceptionV2("workflow_progress_manifest_too_large",
                "The entire serialized marker attributes object must be smaller than 65536 UTF-8 bytes.");
    }

    public static void ValidateReceipt(CortexProgressBaselineReceiptV2 receipt, string ns)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        RequireKnowledgeReference(receipt.Record, ns);
        if (receipt.Record.Revision != 1 || receipt.TaskCount is < 1 or > CortexProgressLimitsV2.MaximumTasks)
            throw new InvalidDataException("progress_baseline_receipt_invalid");
        ValidateHeader(receipt.Schema, receipt.ProjectId, receipt.AnchorPlan, receipt.CoordinatorTaskId,
            receipt.Kind, receipt.Label, receipt.CapturedAtUtc, receipt.SnapshotRevisionCount, receipt.ManifestSha256, ns);
    }

    public static void ValidateResult(CortexTaskResultV2 result, CortexTaskCommandV2 command)
    {
        if (!IsAction(command.Action))
        {
            if (result.ProgressBaseline is not null || result.Progress is not null)
                throw new InvalidDataException("A non-progress action returned marker or progress data.");
            return;
        }
        if (result.Task is not null || result.Items.Count != 0 || result.History is not null)
            throw new InvalidDataException("Progress actions cannot return a task mutation or legacy task page.");
        var scope = command.Selection!;
        if (result.Disposition is "stale-revision" or "conflict")
        {
            if (result.ProgressBaseline is not null || result.Progress is not null || result.NextCursor is not null)
                throw new InvalidDataException("A no-write progress result carried a baseline, report or cursor.");
            return;
        }
        if (command.Action == CortexTaskActionV2.CaptureCheckpoint)
        {
            if (result.Disposition is not ("appended" or "idempotent") || result.ProgressBaseline is not { } receipt ||
                result.Progress is not null || result.NextCursor is not null)
                throw new InvalidDataException("Capture must return exactly one immutable baseline receipt.");
            ValidateReceipt(receipt, command.Namespace);
            if (receipt.ProjectId != scope.ProjectId || receipt.AnchorPlan != scope.Plan ||
                receipt.CoordinatorTaskId != command.ParticipantTaskId || receipt.Kind != command.Checkpoint!.Kind ||
                receipt.Label != command.Checkpoint.Label)
                throw new InvalidDataException("The captured baseline escaped its exact scope or declared Coordinator input.");
            return;
        }
        if (result.ProgressBaseline is not null || result.Progress is not { } report)
            throw new InvalidDataException("ProgressSince must return its typed report.");
        ValidateReceipt(report.Baseline, command.Namespace);
        if (report.Baseline.Record != command.Baseline || report.Baseline.ProjectId != scope.ProjectId ||
            report.Baseline.AnchorPlan.RecordId != scope.Plan.RecordId ||
            report.CurrentSnapshotRevisionCount < report.Baseline.SnapshotRevisionCount)
            throw new InvalidDataException("The progress comparison escaped its baseline, project or plan.");
        RequireOptionalCursor(report.SnapshotCursor, nameof(report.SnapshotCursor));
        if (string.IsNullOrEmpty(report.SnapshotCursor) ||
            command.SnapshotCursor is not null && report.SnapshotCursor != command.SnapshotCursor)
            throw new InvalidDataException("The progress page lost its exact snapshot pin.");
        ArgumentNullException.ThrowIfNull(report.Missing);
        ArgumentNullException.ThrowIfNull(report.Items);
        if (report.Missing.Count > CortexProgressLimitsV2.MaximumTasks ||
            report.Missing.Distinct().Count() != report.Missing.Count)
            throw new InvalidDataException("Missing baseline coordinates are unbounded or duplicated.");
        foreach (var missing in report.Missing)
        {
            ArgumentNullException.ThrowIfNull(missing);
            if (missing.RecordType == CortexRecordTypeV2.Task)
                CortexTaskWorkflowPolicyV2.RequireExactTask(missing, command.Namespace);
            else if (missing.RecordType == CortexRecordTypeV2.Knowledge)
            {
                RequireKnowledgeReference(missing, command.Namespace);
                if (missing.Revision != 1)
                    throw new InvalidDataException("Missing retained-copy metadata must name the original knowledge revision.");
            }
            else throw new InvalidDataException("A missing workflow reference has an unsupported record kind.");
        }
        if (result.Disposition == "progress-unavailable")
        {
            if (report.Complete || report.Summary is not null || report.Items.Count != 0 ||
                report.Missing.Count == 0 || result.NextCursor is not null)
                throw new InvalidDataException("Unavailable progress must expose missing references without counts or items.");
            return;
        }
        if (result.Disposition != "progress" || !report.Complete || report.Missing.Count != 0 || report.Summary is null ||
            report.Items.Count > command.Limit)
            throw new InvalidDataException("ProgressSince returned an incomplete or unbounded successful comparison.");
        ValidateSummary(report.Summary);
        var previous = command.AfterTaskId;
        foreach (var item in report.Items)
        {
            ValidateItem(item, command.Namespace);
            if (previous is not null && string.CompareOrdinal(previous, item.TaskId) >= 0)
                throw new InvalidDataException("Progress items are duplicated, out of order or behind the page cursor.");
            previous = item.TaskId;
        }
        RequireOptionalIdentifier(result.NextCursor, nameof(result.NextCursor));
        if (result.NextCursor is not null && (report.Items.Count == 0 || result.NextCursor != report.Items[^1].TaskId))
            throw new InvalidDataException("A progress next cursor must be its returned last task ID.");
    }

    private static void ValidateHeader(string schema, string projectId, CortexRecordCoordinateV2 anchorPlan,
        string coordinator, CortexProgressCheckpointKindV2 kind, string label, DateTimeOffset captured,
        long revisionCount, string hash, string ns)
    {
        RequireNamespace(ns);
        RequireIdentifier(projectId, nameof(projectId));
        RequireIdentifier(coordinator, nameof(coordinator));
        CortexTaskWorkflowPolicyV2.RequireExactTask(anchorPlan, ns);
        RequireEnum(kind, nameof(kind));
        RequireText(label, CortexProgressLimitsV2.MaximumLabelCharacters, nameof(label));
        if (schema != CortexProgressLimitsV2.Schema || captured == default || captured.Offset != TimeSpan.Zero || revisionCount < 1 ||
            hash is not { Length: 64 } || hash.Any(character =>
                character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidDataException("progress_baseline_header_invalid");
    }

    private static void ValidateRevisions(IReadOnlyList<CortexProgressTaskRevisionV2> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count is < 1 or > CortexProgressLimitsV2.MaximumTasks)
            throw new ArgumentException("A complete marker manifest must contain one through 512 task revisions.");
        string? previous = null;
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            RequireIdentifier(entry.TaskId, nameof(entry.TaskId));
            if (entry.Revision < 1 || previous is not null && string.CompareOrdinal(previous, entry.TaskId) >= 0)
                throw new ArgumentException("Marker task IDs must be unique, ordinally sorted and carry positive revisions.");
            previous = entry.TaskId;
        }
    }

    private static void RequireKnowledgeReference(CortexRecordCoordinateV2? reference, string ns)
    {
        ArgumentNullException.ThrowIfNull(reference);
        RequireNamespace(reference.Namespace);
        RequireIdentifier(reference.RecordId, nameof(reference.RecordId));
        if (reference.Namespace != ns || reference.RecordType != CortexRecordTypeV2.Knowledge || reference.Revision is null or < 1)
            throw new ArgumentException("An exact same-namespace knowledge baseline coordinate is required.");
    }

    private static void ValidateSummary(CortexProgressSummaryV2 summary)
    {
        static (int Total, int Accepted) Groups(IReadOnlyList<CortexProgressGroupV2> groups)
        {
            ArgumentNullException.ThrowIfNull(groups);
            var coordinates = new HashSet<(CortexTaskWorkflowKindV2, CortexTaskWorkflowStateV2)>();
            var total = 0;
            var accepted = 0;
            foreach (var group in groups)
            {
                ArgumentNullException.ThrowIfNull(group);
                RequireEnum(group.Kind, nameof(group.Kind));
                RequireEnum(group.State, nameof(group.State));
                if (!coordinates.Add((group.Kind, group.State)) || group.Count < 1 ||
                    group.EffectiveAccepted < 0 || group.EffectiveAccepted > group.Count ||
                    group.State != CortexTaskWorkflowStateV2.Accepted && group.EffectiveAccepted != 0)
                    throw new InvalidDataException("progress_group_invalid");
                total = checked(total + group.Count);
                accepted = checked(accepted + group.EffectiveAccepted);
            }
            if (total is < 1 or > CortexProgressLimitsV2.MaximumTasks)
                throw new InvalidDataException("progress_group_total_invalid");
            return (total, accepted);
        }
        var before = Groups(summary.Before);
        var current = Groups(summary.Current);
        if (summary.Added < 0 || summary.Added > current.Total || summary.RevisionChanged < 0 ||
            summary.RevisionChanged > Math.Min(before.Total, current.Total) ||
            summary.NewlyAccepted < 0 || summary.NewlyAccepted > current.Accepted)
            throw new InvalidDataException("progress_summary_invalid");
        if (summary.BeforeRequired is null && summary.CurrentRequired is null) return;
        if (summary.BeforeRequired is null || summary.CurrentRequired is null)
            throw new InvalidDataException("progress_required_counts_invalid");

        static void Required(CortexProgressRequiredCountsV2 counts, IReadOnlyList<CortexProgressGroupV2> groups)
        {
            var work = groups.Where(group => group.Kind == CortexTaskWorkflowKindV2.Task).ToArray();
            var sections = groups.Where(group => group.Kind == CortexTaskWorkflowKindV2.Section).ToArray();
            var plans = groups.Where(group => group.Kind == CortexTaskWorkflowKindV2.Plan).ToArray();
            if (counts.WorkTasks < 0 || counts.AcceptedWorkTasks < 0 || counts.AcceptedWorkTasks > counts.WorkTasks ||
                counts.Sections < 0 || counts.AcceptedSections < 0 || counts.AcceptedSections > counts.Sections ||
                counts.WorkTasks > work.Sum(group => group.Count) ||
                counts.AcceptedWorkTasks > work.Sum(group => group.EffectiveAccepted) ||
                counts.WorkTasks - counts.AcceptedWorkTasks > work.Sum(group => group.Count - group.EffectiveAccepted) ||
                counts.Sections > sections.Sum(group => group.Count) ||
                counts.AcceptedSections > sections.Sum(group => group.EffectiveAccepted) ||
                counts.Sections - counts.AcceptedSections > sections.Sum(group => group.Count - group.EffectiveAccepted) ||
                plans.Sum(group => group.Count) != 1 ||
                counts.PlanAccepted != (plans.Sum(group => group.EffectiveAccepted) == 1))
                throw new InvalidDataException("progress_required_counts_invalid");
        }
        Required(summary.BeforeRequired, summary.Before);
        Required(summary.CurrentRequired, summary.Current);
    }

    private static void ValidateItem(CortexProgressItemV2 item, string ns)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireIdentifier(item.TaskId, nameof(item.TaskId));
        if (item.Baseline is null && item.Current is null)
            throw new InvalidDataException("A progress item has no exact task reference.");
        void Side(CortexRecordCoordinateV2? reference, CortexTaskWorkflowStateV2? state, bool accepted)
        {
            if (reference is null)
            {
                if (state is not null || accepted) throw new InvalidDataException("An absent progress side carried state.");
                return;
            }
            CortexTaskWorkflowPolicyV2.RequireExactTask(reference, ns, item.TaskId);
            if (state is null) throw new InvalidDataException("An exact progress side omitted recorded state.");
            RequireEnum(state.Value, nameof(state));
            if (accepted && state != CortexTaskWorkflowStateV2.Accepted)
                throw new InvalidDataException("Effective acceptance disagrees with recorded state.");
        }
        Side(item.Baseline, item.BaselineState, item.BaselineEffectiveAccepted);
        Side(item.Current, item.CurrentState, item.CurrentEffectiveAccepted);
        if (item.Baseline is not null && item.Current is not null && item.Current.Revision < item.Baseline.Revision)
            throw new InvalidDataException("A current task revision precedes its exact baseline.");
        var changed = item.Baseline != item.Current || item.BaselineState != item.CurrentState ||
            item.BaselineEffectiveAccepted != item.CurrentEffectiveAccepted;
        // The store compares exact accepted submission/attempt identities. A
        // compact item cannot distinguish a new review from restored validity
        // of the same review, so only enforce the provable implication here.
        if (item.Changed != changed || item.NewlyAccepted &&
            (!item.CurrentEffectiveAccepted || item.Baseline == item.Current))
            throw new InvalidDataException("Progress flags disagree with the exact snapshot comparison.");
    }
}
