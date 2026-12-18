using System.Globalization;
using System.Text;
using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using static Pegasus.Cortex.Core.V2.CortexV2Policy;

namespace Pegasus.Cortex.Core.V2;

public static class CortexJobEvidencePolicyV2
{
    public const string RetainedCopySource = "cortex.retained-job-evidence";

    public static void ValidateRetainedCopyReference(CortexTaskEvidenceV2 item, string ns)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Source != RetainedCopySource)
        {
            if (item.RetainedCopy is not null)
                throw new ArgumentException("Only retained-copy evidence may contain retainedCopy.");
            return;
        }
        if (item.RetainedCopy is not { } copy || copy.Namespace != ns ||
            copy.RecordType != CortexRecordTypeV2.Knowledge || copy.Revision != 1 || !Hash(item.Sha256))
            throw new ArgumentException("Retained-copy evidence requires an exact same-namespace Knowledge@1 and its projection digest.");
        RequireIdentifier(copy.RecordId, nameof(copy.RecordId));
        RequireNamespace(copy.Namespace);
    }

    // EvidenceId remains the submission's review label. The full RetainedCopy
    // coordinate, not that label or an opaque location, identifies the copy.
    public static void ValidateRetainedCopyBinding(CortexTaskEvidenceV2 item, CortexRetainedJobEvidenceV2 role,
        string projectId, string participantTaskId, string coordinatorTaskId)
    {
        ValidateRetainedCopyReference(item, item.Task.Namespace);
        if (item.RetainedCopy is not { } copy)
            throw new InvalidDataException("A retained-copy binding omitted its coordinate.");
        ValidateStored(role, copy.Namespace, copy.RecordId);
        if (!role.Relevant || role.Release is not null || item.Sha256 != role.ProjectionSha256 ||
            role.Link.Task != item.Task || role.Link.AttemptId != item.AttemptId || role.Link.ProjectId != projectId ||
            role.Link.ParticipantTaskId != participantTaskId || role.Link.CoordinatorTaskId != coordinatorTaskId)
            throw new InvalidDataException("The retained copy does not match the exact submission task, attempt, participant or Coordinator.");
        if (item.Location is not null ||
            item.ReceiptId is not null && (role.Facts.Rid is null || item.ReceiptId != role.Facts.Rid) ||
            item.JobId is not null && item.JobId != role.Facts.RequestedJid)
            throw new InvalidDataException("Retained-copy optional references must match verified source facts; location is not a copy identity.");
    }

    public static void ValidateReleaseCommand(CortexKnowledgeCommandV2 command)
    {
        if (command.Action != CortexKnowledgeActionV2.ReleaseJobEvidence) return;
        if (command.ExpectedRevision != 1 || command.Kind is not null || command.Tier is not null ||
            command.Title is not null || command.Content is not null || command.Tags is not null ||
            command.ReplacementRecordId is not null || command.AfterRecordId is not null ||
            command.Limit != CortexV2Limits.DefaultPageSize)
            throw new ArgumentException("releaseJobEvidence accepts only an exact capture revision, key and provenance.");
    }

    public static void ValidateReleaseResult(CortexKnowledgeResultV2 result, CortexKnowledgeCommandV2 command)
    {
        if (command.Action != CortexKnowledgeActionV2.ReleaseJobEvidence)
        {
            if (result.RetainedEvidenceRelease is not null)
                throw new InvalidDataException("An unrelated knowledge result carried an evidence release.");
            return;
        }
        if (result.Analysis is not null) throw new InvalidDataException("An evidence release cannot return analysis.");
        if (result.Disposition is "stale-revision" or "conflict")
        {
            if (result.RetainedEvidenceRelease is not null)
                throw new InvalidDataException("A stale/conflicting release cannot claim a lifecycle transition.");
            return;
        }
        if (result.Disposition is not ("appended" or "idempotent") || result.RetainedEvidenceRelease is not { } release ||
            result.Record is not { } record || record.State != CortexKnowledgeStateV2.Archived ||
            record.Kind != CortexKnowledgeKindV2.Observation || record.Tier != CortexKnowledgeTierV2.Explicit ||
            record.Revision != 2 || record.Namespace != command.Namespace || record.RecordId != command.RecordId)
            throw new InvalidDataException("An evidence release omitted its exact archived receipt.");
        if (release.Relevant || release.Capture != new CortexRecordCoordinateV2(command.Namespace, CortexRecordTypeV2.Knowledge, command.RecordId!, 1) ||
            release.Released != new CortexRecordCoordinateV2(command.Namespace, CortexRecordTypeV2.Knowledge, command.RecordId!, 2))
            throw new InvalidDataException("An evidence release changed its capture coordinate or relevance scope.");
        ValidateProvenance(release.Release);
    }

    public static bool IsAction(CortexTaskActionV2 action) => action == CortexTaskActionV2.RetainJobEvidence;
    public static bool HasInput(CortexTaskCommandV2 command) =>
        IsAction(command.Action) || command.JobEvidenceSelector is not null || command.EvidenceId is not null;

    public static void Validate(CortexTaskCommandV2 command)
    {
        if (!IsAction(command.Action))
        {
            if (command.JobEvidenceSelector is not null || command.EvidenceId is not null)
                throw new ArgumentException("Job evidence selectors are admitted only by retainJobEvidence.");
            return;
        }
        RequireIdentifier(command.TaskId, nameof(command.TaskId));
        RequireIdentifier(command.ParticipantTaskId, nameof(command.ParticipantTaskId));
        RequireIdentifier(command.AttemptId, nameof(command.AttemptId));
        RequireIdentifier(command.IdempotencyKey, nameof(command.IdempotencyKey));
        RequireIdentifier(command.EvidenceId, nameof(command.EvidenceId));
        if (command.ExpectedRevision is null or < 1)
            throw new ArgumentException("Retaining job evidence requires an exact current task revision.");
        ValidateSelector(command.JobEvidenceSelector);
        if (command.Title is not null || command.Content is not null || command.Assignee is not null ||
            command.ClaimedBy is not null || command.DependencyId is not null || command.Dependencies is not null ||
            command.FirstRevision is not null || command.LastRevision is not null || command.AfterTaskId is not null ||
            command.Limit != CortexV2Limits.DefaultPageSize || command.PhaseId is not null || command.CheckpointSubject is not null ||
            command.Workflow is not null || command.Submission is not null || command.Review is not null ||
            command.BeforeTaskId is not null || command.AfterSiblingTaskId is not null || command.Selection is not null ||
            command.Checkpoint is not null || command.Baseline is not null || command.SnapshotCursor is not null)
            throw new ArgumentException("retainJobEvidence accepts only exact task/attempt coordinates, evidence ID, owner selector and reason.");
    }

    public static void ValidateSelector(CortexJobEvidenceSelectorV2? selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (!OwnerIdentifier(selector.Jid) || selector.ExpectedRid is not null && !OwnerIdentifier(selector.ExpectedRid) ||
            selector.ExpectedSequence is not null && !Sequence(selector.ExpectedSequence) ||
            selector.ExpectedSourceIncarnation is not null && !Incarnation(selector.ExpectedSourceIncarnation))
            throw new ArgumentException("The owner job selector is invalid.");
    }

    public static void ValidateObservation(CortexJobEvidenceObservationV2 observation, CortexJobEvidenceSelectorV2 selector)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ValidateSelector(selector);
        if (!SourceStatus(observation.Status)) throw new InvalidDataException("job_evidence_source_status_invalid");
        if (observation.Status is not ("available" or "missing"))
        {
            if (observation.CanonicalProjectionJson is not null || observation.ProjectionSha256 is not null || observation.Facts is not null)
                throw new InvalidDataException("Unavailable owner evidence cannot carry projection data.");
            return;
        }
        if (observation.CanonicalProjectionJson is not { } body || !Hash(observation.ProjectionSha256) ||
            Encoding.UTF8.GetByteCount(body) > CortexRetainedJobEvidenceLimitsV2.MaximumProjectionUtf8Bytes)
            throw new InvalidDataException("job_evidence_projection_unavailable");
        ValidateFacts(observation.Facts);
        var facts = observation.Facts!;
        if (!FactsMatchSelector(facts, selector) || (facts.SourceState == "missing") != (observation.Status == "missing"))
            throw new InvalidDataException("job_evidence_selector_mismatch");
        Pegasus.Cortex.Core.Retention.CortexRetentionContentPolicy.RequireSemanticAccepted(body);
    }

    public static void ValidateStored(CortexRetainedJobEvidenceV2 role, string ns, string recordId, string? body = null)
    {
        ArgumentNullException.ThrowIfNull(role);
        RequireNamespace(ns);
        RequireIdentifier(recordId, nameof(recordId));
        RequireIdentifier(role.EvidenceId, nameof(role.EvidenceId));
        RequireIdentifier(role.RequestedByTaskId, nameof(role.RequestedByTaskId));
        ValidateLink(role.Link, ns);
        ValidateSelector(role.Selector);
        ValidateFacts(role.Facts);
        RequireOptionalText(role.Note, CortexV2Limits.MaximumReasonCharacters, nameof(role.Note));
        if (role.EvidenceId != recordId || role.Schema != CortexRetainedJobEvidenceLimitsV2.Schema || !Hash(role.ProjectionSha256) ||
            !Utc(role.CapturedAtUtc) || role.Acquisition is null || !Utc(role.Acquisition.CapturedAtUtc) ||
            role.Acquisition.CapturedAtUtc != role.CapturedAtUtc || role.Relevant != (role.Release is null) ||
            role.RequestedByTaskId != role.Link.ParticipantTaskId && role.RequestedByTaskId != role.Link.CoordinatorTaskId)
            throw new InvalidDataException("retained_job_evidence_metadata_invalid");
        ValidateProvenance(role.Acquisition);
        if (role.Release is { } release) ValidateProvenance(release);
        if (!FactsMatchSelector(role.Facts, role.Selector))
            throw new InvalidDataException("retained_job_evidence_selector_mismatch");
        // Canonical/digest proof is supplied by the pure owner-format validator,
        // never by a second canonicalizer or a Protocol dependency in Core.
        if (body is not null && Encoding.UTF8.GetByteCount(body) > CortexRetainedJobEvidenceLimitsV2.MaximumProjectionUtf8Bytes)
            throw new InvalidDataException("retained_job_evidence_projection_too_large");
        Pegasus.Cortex.Core.Retention.CortexRetentionContentPolicy.RequireSemanticAccepted(
            role.Note, body, role.Acquisition.SourceId, role.Acquisition.Evidence, role.Acquisition.VerifiedSource?.Label);
    }

    public static void ValidateStoredKnowledge(CortexKnowledgeV2 knowledge)
    {
        var role = knowledge.RetainedJobEvidence ?? throw new InvalidDataException("The record has no retained job evidence role.");
        ValidateStored(role, knowledge.Namespace, knowledge.RecordId, knowledge.Content);
        if (knowledge.Kind != CortexKnowledgeKindV2.Observation || knowledge.Tier != CortexKnowledgeTierV2.Explicit ||
            knowledge.CreatedAtUtc != role.CapturedAtUtc || knowledge.SupersededByRecordId is not null || knowledge.ProgressBaseline is not null)
            throw new InvalidDataException("The retained evidence envelope changed its immutable capture.");
        if (role.Relevant)
        {
            if (knowledge.Revision != 1 || knowledge.State != CortexKnowledgeStateV2.Active ||
                knowledge.Provenance != role.Acquisition || knowledge.UpdatedAtUtc != role.CapturedAtUtc || knowledge.ArchivedAtUtc is not null)
                throw new InvalidDataException("A relevant retained copy must be its active first revision.");
        }
        else if (role.Release is not { } release || knowledge.Revision != 2 || knowledge.State != CortexKnowledgeStateV2.Archived ||
            knowledge.Provenance != release || knowledge.UpdatedAtUtc != release.CapturedAtUtc || knowledge.ArchivedAtUtc != release.CapturedAtUtc)
            throw new InvalidDataException("A released copy must be its exact archived second revision.");
    }

    public static CortexRetainedJobEvidenceAckV2 VerifyReadback(
        CortexKnowledgeV2 knowledge, ICortexRetainedProjectionVerifier? boundary, DateTimeOffset readBackAtUtc)
    {
        ValidateStoredKnowledge(knowledge);
        var role = knowledge.RetainedJobEvidence!;
        var coordinate = new CortexRecordCoordinateV2(knowledge.Namespace, CortexRecordTypeV2.Knowledge, knowledge.RecordId, knowledge.Revision);
        var status = role.Facts.SourceState == "missing" ? "missing" : "available";
        if (boundary is not null)
        {
            try
            {
                var observation = boundary.ValidateRetainedProjection(status, knowledge.Content, role.ProjectionSha256);
                ValidateObservation(observation, role.Selector);
                if (observation.Status == status && observation.CanonicalProjectionJson == knowledge.Content &&
                    observation.ProjectionSha256 == role.ProjectionSha256 && observation.Facts == role.Facts)
                    return new("copy_verified", coordinate, role.EvidenceId, role.Link, role.Selector, status,
                        role.ProjectionSha256, role.Facts, role.Relevant, readBackAtUtc);
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException)
            {
                // Bad retained bytes or a failed pure verifier yield no copy proof.
                // Cancellation and infrastructure failures are not converted.
            }
        }
        return new("copy_unverified", coordinate, role.EvidenceId, role.Link, role.Selector, status,
            null, null, role.Relevant, null, boundary is null ? "retained_validator_unavailable" : "retained_projection_invalid");
    }

    public static void ValidateResult(CortexTaskResultV2 result, CortexTaskCommandV2 command)
    {
        if (!IsAction(command.Action))
        {
            if (result.RetainedEvidence is not null) throw new InvalidDataException("An unrelated task result carried retained evidence.");
            return;
        }
        if (result.Task is not null || result.Items is not { Count: 0 } || result.History is not null ||
            result.NextCursor is not null || result.Progress is not null || result.ProgressBaseline is not null || result.Rejection is not null)
            throw new InvalidDataException("Retaining evidence cannot return an ordinary task mutation receipt.");
        if (result.Disposition is "stale-revision" or "conflict")
        {
            if (result.RetainedEvidence is not null) throw new InvalidDataException("A stale/conflict result cannot claim retained evidence.");
            return;
        }
        if (result.Disposition is not ("appended" or "idempotent" or "evidence-unavailable") || result.RetainedEvidence is not { } ack)
            throw new InvalidDataException("The retained evidence result omitted its explicit verification outcome.");
        ValidateAck(ack, command.Namespace);
        if (ack.Record is { } capture && (capture.Revision != 1 || !ack.Relevant) ||
            ack.EvidenceId != command.EvidenceId || ack.Selector != command.JobEvidenceSelector ||
            ack.Link.Task.RecordId != command.TaskId || ack.Link.Task.Revision != command.ExpectedRevision || ack.Link.AttemptId != command.AttemptId ||
            command.ParticipantTaskId != ack.Link.ParticipantTaskId && command.ParticipantTaskId != ack.Link.CoordinatorTaskId ||
            result.Disposition == "evidence-unavailable" && (ack.Verification != "copy_unverified" || ack.Record is not null || ack.Relevant) ||
            (result.Disposition is "appended" or "idempotent") && ack.Record is null)
            throw new InvalidDataException("The retained evidence receipt escaped its exact requested task, attempt or source.");
    }

    public static void ValidateAck(CortexRetainedJobEvidenceAckV2 ack, string ns)
    {
        ArgumentNullException.ThrowIfNull(ack);
        RequireIdentifier(ack.EvidenceId, nameof(ack.EvidenceId));
        ValidateLink(ack.Link, ns);
        ValidateSelector(ack.Selector);
        if (!SourceStatus(ack.SourceStatus) || ack.Record is { } record &&
            (record.Namespace != ns || record.RecordType != CortexRecordTypeV2.Knowledge || record.RecordId != ack.EvidenceId || record.Revision is not (1 or 2) || ack.Relevant != (record.Revision == 1)))
            throw new InvalidDataException("retained_job_evidence_ack_scope_invalid");
        if (ack.Record is { } exact) RequireIdentifier(exact.RecordId, nameof(exact.RecordId));
        if (ack.Verification == "copy_verified")
        {
            if (ack.Record is null || !Hash(ack.ProjectionSha256) || ack.Facts is null ||
                ack.ReadBackAtUtc is not { } at || !Utc(at) || ack.IssueCode is not null)
                throw new InvalidDataException("Verified retained evidence requires exact readback proof.");
            ValidateFacts(ack.Facts);
            if (!FactsMatchSelector(ack.Facts, ack.Selector) || (ack.SourceStatus == "missing") != (ack.Facts.SourceState == "missing") ||
                ack.SourceStatus is not ("available" or "missing"))
                throw new InvalidDataException("Verified retained facts disagree with their source.");
        }
        else if (ack.Verification != "copy_unverified" || ack.ProjectionSha256 is not null || ack.Facts is not null ||
            ack.ReadBackAtUtc is not null || ack.IssueCode is null || ack.Record is null && ack.Relevant)
            throw new InvalidDataException("Unverified retained evidence must not manufacture copy proof.");
        RequireOptionalIdentifier(ack.IssueCode, nameof(ack.IssueCode));
    }

    private static void ValidateLink(CortexJobEvidenceLinkV2 link, string ns)
    {
        ArgumentNullException.ThrowIfNull(link);
        RequireIdentifier(link.ProjectId, nameof(link.ProjectId));
        CortexTaskWorkflowPolicyV2.RequireExactTask(link.Task, ns);
        RequireIdentifier(link.AttemptId, nameof(link.AttemptId));
        RequireIdentifier(link.ParticipantTaskId, nameof(link.ParticipantTaskId));
        RequireIdentifier(link.CoordinatorTaskId, nameof(link.CoordinatorTaskId));
    }

    private static void ValidateFacts(CortexJobEvidenceFactsV2? facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.SourceKind != "ordinary_engine" || !Incarnation(facts.SourceIncarnation) || !Utc(facts.SourceIdentityEstablishedAtUtc) ||
            facts.SourceProvenance is not ("owner_initialized" or "owner_adopted") || !Utc(facts.ObservedAtUtc) ||
            !OwnerIdentifier(facts.RequestedJid) || facts.Retention != "none" || facts.SourceState is not ("available" or "pruned" or "missing"))
            throw new InvalidDataException("job_evidence_facts_invalid");
        if (facts.SourceState == "missing")
        {
            if (facts.Pruned || facts.Discarded || facts.DetailAvailability != "missing" ||
                facts.Rid is not null || facts.Sequence is not null || facts.UpdatedAtUtc is not null || facts.Ok is not null ||
                facts.State is not null || facts.Partial is not null || facts.OutcomeUncertainty is not null ||
                facts.Execution is not null || facts.Retry is not null || facts.Operation is not null || facts.ErrorCode is not null ||
                facts.CurrentReceiptSha256 is not null || facts.OriginalReceiptSha256 is not null || facts.OriginalDigestProvenance != "not_available")
                throw new InvalidDataException("Missing job evidence cannot carry a receipt.");
            return;
        }
        if (!OwnerIdentifier(facts.Rid) || !Sequence(facts.Sequence) || facts.UpdatedAtUtc is not { } updated || !Utc(updated) ||
            facts.Ok is null || facts.Partial is null || facts.State is not ("queued" or "running" or "done" or "failed" or "canceled" or "attention" or "recovery_required") ||
            facts.OutcomeUncertainty is not ("pending" or "declared_unknown" or "not_declared" or "unavailable_after_prune") ||
            facts.Execution is not (null or "not_dispatched" or "started" or "partial" or "unknown") ||
            facts.Retry is not (null or "safe" or "after_correction" or "reconcile_first" or "not_supported") ||
            facts.Operation is not null && !SafeLabel(facts.Operation) || facts.ErrorCode is not null && !SafeLabel(facts.ErrorCode) ||
            !Hash(facts.CurrentReceiptSha256) || facts.Pruned != (facts.SourceState == "pruned") || facts.Discarded && !facts.Pruned ||
            facts.DetailAvailability != (facts.Pruned ? "not_retained" : "not_exported") ||
            (facts.OriginalReceiptSha256 is null ? facts.OriginalDigestProvenance != "not_available" :
                !facts.Pruned || !Hash(facts.OriginalReceiptSha256) || facts.OriginalDigestProvenance != "stored_preprune_marker"))
            throw new InvalidDataException("job_evidence_receipt_facts_invalid");
    }

    private static void ValidateProvenance(CortexProvenanceV2 provenance)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        RequireIdentifier(provenance.Actor, nameof(provenance.Actor));
        RequireEnum(provenance.Source, nameof(provenance.Source));
        if (!Utc(provenance.CapturedAtUtc)) throw new InvalidDataException("Evidence provenance requires a UTC capture time.");
        provenance.VerifiedSource?.Validate();
        Pegasus.Cortex.Core.Retention.CortexRetentionContentPolicy.RequireSemanticAccepted(
            provenance.SourceId, provenance.Evidence, provenance.VerifiedSource?.Label);
    }

    private static bool FactsMatchSelector(CortexJobEvidenceFactsV2 facts, CortexJobEvidenceSelectorV2 selector) =>
        facts.RequestedJid == selector.Jid &&
        (selector.ExpectedSourceIncarnation is null || selector.ExpectedSourceIncarnation == facts.SourceIncarnation) &&
        (facts.SourceState == "missing" ||
            (selector.ExpectedRid is null || selector.ExpectedRid == facts.Rid) &&
            (selector.ExpectedSequence is null || selector.ExpectedSequence == facts.Sequence));

    private static bool SourceStatus(string value) => value is "available" or "missing" or "source_unavailable" or
        "identity_mismatch" or "source_invalid" or "too_large" or "invalid_request" or "auth" or "host_stopping";
    private static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    private static bool OwnerIdentifier(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');
    private static bool Sequence(string? value) => value is { Length: > 0 and <= 19 } && value[0] != '0' &&
        value.All(c => c is >= '0' and <= '9') &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;
    private static bool Incarnation(string? value) => value is { Length: 32 } && value.Any(c => c != '0') &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Hash(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool SafeLabel(string value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
}
