using System.Text;
using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2OperationalStore
{
    public ValueTask<CortexTaskResultV2> SubmitWithRetainedCopiesAsync(CortexTaskCommandV2 command,
        ICortexRetainedProjectionVerifier? verifier, ICortexLocalWriteAdmission? admission, CancellationToken token)
    {
        if (command.Action != CortexTaskActionV2.Submit) throw new ArgumentException("The submission capability accepts only submit.");
        return ExecuteTaskCoreAsync(command, token, verifier, admission);
    }

    public ValueTask<CortexTaskResultV2> ReviewAcceptWithRetainedCopiesAsync(CortexTaskCommandV2 command,
        ICortexRetainedProjectionVerifier? verifier, ICortexLocalWriteAdmission? admission, CancellationToken token)
    {
        if (command.Action != CortexTaskActionV2.ReviewAccept) throw new ArgumentException("The acceptance capability accepts only reviewAccept.");
        return ExecuteTaskCoreAsync(command, token, verifier, admission);
    }

    private static bool HasRetainedCopies(IReadOnlyList<CortexTaskEvidenceV2> evidence) =>
        evidence.Any(item => item.RetainedCopy is not null || item.Source == CortexJobEvidencePolicyV2.RetainedCopySource);

    private static void RequireCopyContext(ICortexRetainedProjectionVerifier? verifier, ICortexLocalWriteAdmission? admission)
    {
        if (verifier is null || admission is null)
            throw WorkflowError("copy_context_required", "Typed retained copies require the pure verifier and current local-write admission context.");
    }

    private async ValueTask<IReadOnlyList<SqliteCortexRetainedCopyPayloadWitness>> ValidateSubmittedCopiesAsync(IReadOnlyList<CortexTaskEvidenceV2> evidence,
        CortexTaskV2 task, ICortexRetainedProjectionVerifier? verifier, ICortexLocalWriteAdmission? admission,
        CancellationToken token)
    {
        if (!HasRetainedCopies(evidence)) return [];
        RequireCopyContext(verifier, admission);
        admission!.RequireWriteCurrent(task.Namespace, "cortex_task", token);
        var workflow = task.Workflow ?? throw WorkflowError("managed_task_required", "Typed copies require managed submission linkage.");
        var witnesses = new List<SqliteCortexRetainedCopyPayloadWitness>();
        foreach (var item in evidence.Where(item => item.RetainedCopy is not null ||
                     item.Source == CortexJobEvidencePolicyV2.RetainedCopySource))
        {
            token.ThrowIfCancellationRequested();
            CortexJobEvidencePolicyV2.ValidateRetainedCopyReference(item, task.Namespace);
            var reference = item.RetainedCopy!;
            var record = await _store.ReadVerifiedKnowledgeRevisionAsync(reference.Namespace, reference.RecordId,
                reference.Revision!.Value, token).ConfigureAwait(false) ??
                throw WorkflowError("copy_unavailable", "The exact retained-copy revision is unavailable; no replacement or source export was attempted.");
            var copy = ToKnowledge(record);
            var role = copy.RetainedJobEvidence ?? throw WorkflowError("copy_invalid", "The reference is not an immutable retained safe copy.");
            CortexJobEvidencePolicyV2.ValidateRetainedCopyBinding(item, role, workflow.Definition.ProjectId,
                workflow.ParticipantTaskId!, workflow.Definition.CoordinatorTaskId);
            var ack = CortexJobEvidencePolicyV2.VerifyReadback(copy, verifier, DateTimeOffset.UtcNow);
            if (ack.Verification != "copy_verified")
                throw WorkflowError("copy_unverified", "The stored safe projection could not be verified; no task mutation was appended.");
            witnesses.Add(new(reference, record.RevisionHash, record.ContentHash));
        }
        return witnesses.Distinct().ToArray();
    }

    public async ValueTask<CortexTaskResultV2> RetainJobEvidenceAsync(
        CortexTaskCommandV2 command, ICortexJobEvidenceBoundary boundary, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        CortexJobEvidencePolicyV2.Validate(command);
        var provenance = command.EffectiveProvenance ??
            throw new InvalidDataException("Safe-copy capture requires Core-stamped acquisition provenance.");
        boundary.RequireCurrent(token);
        var evidenceId = command.EvidenceId!;
        var selector = command.JobEvidenceSelector!;
        // The source's observation time and bytes are not retry identity. Resolve
        // the original global key before inspecting today's task or PAO source.
        var fingerprint = Fingerprint(JsonSerializer.Serialize(command, CortexV2Json.Options));
        var probe = new SqliteCortexV2AppendRequest(command.Namespace, KnowledgeKind, evidenceId, 0,
            command.IdempotencyKey!, provenance.Actor, "RetainJobEvidence", "Retained PAO safe evidence", [],
            string.Empty, Encoding.UTF8.GetBytes(string.Empty), Searchable: false)
        { IdempotencyFingerprint = fingerprint };

        async ValueTask<CortexTaskResultV2> OriginalAsync(SqliteCortexV2WriteResult result)
        {
            if (result.Disposition != SqliteCortexV2WriteDispositions.Idempotent)
                return new([command.Namespace], result.Disposition, null, [], null, null);
            var retained = await _store.ReadVerifiedKnowledgeRevisionAsync(command.Namespace, evidenceId,
                result.Revision!.Value, token).ConfigureAwait(false) ??
                throw new InvalidDataException("The committed safe-copy revision is unavailable; the owner export was not repeated.");
            var originalKnowledge = ToKnowledge(retained);
            if (originalKnowledge.RetainedJobEvidence is null)
                throw new InvalidDataException("The original request key did not retain a safe-copy role.");
            return new([command.Namespace], result.Disposition, null, [], null, null,
                RetainedEvidence: CortexJobEvidencePolicyV2.VerifyReadback(originalKnowledge, boundary, DateTimeOffset.UtcNow));
        }
        async ValueTask<CortexTaskResultV2> NoWriteAsync(string disposition,
            CortexRetainedJobEvidenceAckV2? noWriteAck = null)
        {
            // Another invocation may have committed the original request while
            // this call read its source. Never re-export or retag that copy.
            var replay = await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false);
            return replay is null
                ? new([command.Namespace], disposition, null, [], null, null, RetainedEvidence: noWriteAck)
                : await OriginalAsync(replay).ConfigureAwait(false);
        }
        var original = await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false);
        if (original is not null) return await OriginalAsync(original).ConfigureAwait(false);

        var head = await _store.ReadHeadProjectionAsync(command.Namespace, TaskKind, command.TaskId!, token).ConfigureAwait(false);
        if (head is null || head.Revision != command.ExpectedRevision)
            return await NoWriteAsync("stale-revision").ConfigureAwait(false);
        var workflow = ParseTaskMetadata(head.AttributesJson).Workflow ??
            throw WorkflowError("managed_task_required", "Safe evidence copies require an existing managed task and stored attempt.");
        var snapshot = await _store.ReadTaskWorkflowSnapshotAsync(command.Namespace, workflow.Definition.ProjectId,
            CortexTaskWorkflowLimitsV2.MaximumProjectTasks, token).ConfigureAwait(false);
        var view = new TaskWorkflowEligibility(snapshot, command.Namespace);
        if (!view.Heads.TryGetValue(command.TaskId!, out var current) || current.Revision != command.ExpectedRevision)
            return await NoWriteAsync("stale-revision").ConfigureAwait(false);
        workflow = view.ReadWorkflow(command.TaskId!);
        var currentMetadata = ParseTaskMetadata(current.AttributesJson);
        if (currentMetadata.Status == CortexTaskStatusV2.Archived && workflow.State != CortexTaskWorkflowStateV2.Accepted)
            throw WorkflowError("attempt_mismatch", "Archived safe-copy linkage requires an accepted managed task attempt.");
        if (workflow.State == CortexTaskWorkflowStateV2.Pending || workflow.AttemptId is null || workflow.ParticipantTaskId is null ||
            workflow.AttemptId != command.AttemptId)
            throw WorkflowError("attempt_mismatch", "Safe evidence capture requires the current stored non-pending attempt and participant.");
        if (command.ParticipantTaskId != workflow.ParticipantTaskId && command.ParticipantTaskId != workflow.Definition.CoordinatorTaskId)
            throw WorkflowError("participant_required", "Only the stored declared participant or Coordinator may link a safe copy.");
        var link = new CortexJobEvidenceLinkV2(workflow.Definition.ProjectId,
            new(command.Namespace, CortexRecordTypeV2.Task, command.TaskId!, current.Revision),
            workflow.AttemptId, workflow.ParticipantTaskId, workflow.Definition.CoordinatorTaskId);
        var exactTaskMetadata = await _store.ReadTaskWorkflowRevisionSnapshotAsync(command.Namespace, link.ProjectId,
            [new(command.TaskId!, current.Revision)], token).ConfigureAwait(false);
        if (exactTaskMetadata.Snapshot is null || exactTaskMetadata.MissingReferences.Count != 0)
            throw WorkflowError("task_metadata_unavailable", "The exact linked task metadata is unavailable; no owner export was requested.");
        // evidenceId is a prospective target, never permission to upgrade an
        // ordinary knowledge record or overwrite another safe copy.
        if (await _store.ReadHeadProjectionAsync(command.Namespace, KnowledgeKind, evidenceId, token).ConfigureAwait(false) is not null)
            return await NoWriteAsync("conflict").ConfigureAwait(false);

        boundary.RequireCurrent(token);
        // No Cortex writer semaphore or SQLite writer transaction spans this
        // awaited, same-admitted-client source read.
        var observation = await boundary.ReadOwnerExportAsync(selector, token).ConfigureAwait(false);
        CortexJobEvidencePolicyV2.ValidateObservation(observation, selector);
        if (observation.Status is not ("available" or "missing"))
        {
            var unavailable = new CortexRetainedJobEvidenceAckV2("copy_unverified", null, evidenceId, link, selector,
                observation.Status, null, null, false, null, "owner_export_unavailable");
            return await NoWriteAsync("evidence-unavailable", unavailable).ConfigureAwait(false);
        }
        var role = new CortexRetainedJobEvidenceV2(CortexRetainedJobEvidenceLimitsV2.Schema, evidenceId, link,
            command.ParticipantTaskId!, selector, observation.Facts!, observation.ProjectionSha256!,
            provenance.CapturedAtUtc, provenance, Relevant: true, Note: command.Reason);
        CortexJobEvidencePolicyV2.ValidateStored(role, command.Namespace, evidenceId, observation.CanonicalProjectionJson);
        var knowledge = new CortexKnowledgeV2(command.Namespace, evidenceId, 1,
            CortexKnowledgeStateV2.Active, CortexKnowledgeKindV2.Observation, CortexKnowledgeTierV2.Explicit,
            "Retained PAO safe evidence", observation.CanonicalProjectionJson!, [], provenance, null,
            provenance.CapturedAtUtc, provenance.CapturedAtUtc, null, RetainedJobEvidence: role);
        var append = KnowledgeAppend(knowledge, command.IdempotencyKey!, "RetainJobEvidence", 0,
            contentChanged: true, Encoding.UTF8.GetBytes(knowledge.Content), fingerprint) with
        {
            RetainedEvidenceMutation = SqliteCortexRetainedEvidenceMutation.Create,
            RequireCurrentBeforeCommit = () => boundary.RequireCurrent(token)
        };
        // Bound the complete wrapper and a complete verified response before any
        // write. This never substitutes a projection prefix or drops safe facts.
        CortexProgressPolicyV2.RequireAttributesFit(append.AttributesJson);
        var expectedAck = CortexJobEvidencePolicyV2.VerifyReadback(knowledge, boundary, DateTimeOffset.UtcNow);
        if (expectedAck.Verification != "copy_verified")
            throw new InvalidDataException("The admitted owner projection failed pure validation before capture.");
        EnsureResponseFits(new CortexTaskResultV2([command.Namespace], "idempotent", null, [], null, null,
            RetainedEvidence: expectedAck), command.MaxUtf8Bytes);
        var batch = await _store.AppendBatchAsync([append],
            [new(command.Namespace, snapshot.NamespaceRevisionCount)], token).ConfigureAwait(false);
        if (!batch.Committed) return await NoWriteAsync(batch.Disposition).ConfigureAwait(false);
        if (batch.Items[0].Disposition == SqliteCortexV2WriteDispositions.Idempotent)
            return await OriginalAsync(batch.Items[0]).ConfigureAwait(false);

        CortexRetainedJobEvidenceAckV2 acknowledgment;
        try
        {
            var readback = await _store.ReadVerifiedKnowledgeRevisionAsync(command.Namespace, evidenceId, 1, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("The committed retained-copy revision is unavailable.");
            var exact = ToKnowledge(readback);
            if (exact.Content != knowledge.Content || JsonSerializer.Serialize(exact.RetainedJobEvidence, CortexV2Json.Options) !=
                JsonSerializer.Serialize(role, CortexV2Json.Options))
                throw new InvalidDataException("The exact retained copy differs from the admitted immutable source and task link.");
            acknowledgment = CortexJobEvidencePolicyV2.VerifyReadback(exact, boundary, DateTimeOffset.UtcNow);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or KeyNotFoundException or
            JsonException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            // Commit already succeeded. Do not re-export, replay a new write or
            // mistake failed readback for evidence of no commit/effect.
            acknowledgment = new("copy_unverified", new(command.Namespace, CortexRecordTypeV2.Knowledge, evidenceId, 1),
                evidenceId, link, selector, observation.Status, null, null, true, null, "retained_readback_unavailable");
        }
        return new([command.Namespace], batch.Items[0].Disposition, null, [], null, null, RetainedEvidence: acknowledgment);
    }

    private static void RequireMutableKnowledgeOrEvidence(CortexKnowledgeV2 value)
    {
        RequireMutableKnowledge(value);
        if (value.RetainedJobEvidence is not null)
            throw WorkflowError("evidence_immutable", "Retained safe evidence changes relevance only through releaseJobEvidence; capture facts and bytes remain immutable.");
    }

    public async ValueTask<CortexKnowledgeResultV2> ReleaseJobEvidenceAsync(CortexKnowledgeCommandV2 command,
        ICortexRetainedProjectionVerifier verifier, ICortexLocalWriteAdmission admission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(admission);
        if (command.Action != CortexKnowledgeActionV2.ReleaseJobEvidence)
            throw new ArgumentException("The release capability accepts only releaseJobEvidence.");
        CortexJobEvidencePolicyV2.ValidateReleaseCommand(command);
        var provenance = command.EffectiveProvenance ?? throw new InvalidDataException("A release requires Core-stamped provenance.");
        admission.RequireWriteCurrent(command.Namespace, "cortex_knowledge", token);
        var id = command.RecordId!;
        var fingerprint = Fingerprint(JsonSerializer.Serialize(command, CortexV2Json.Options));
        var probe = new SqliteCortexV2AppendRequest(command.Namespace, KnowledgeKind, id, 1,
            command.IdempotencyKey!, provenance.Actor, "ReleaseJobEvidence", "Retained PAO safe evidence", [],
            string.Empty, null, Searchable: false) { IdempotencyFingerprint = fingerprint };

        async ValueTask<CortexKnowledgeResultV2> OriginalReleaseAsync(SqliteCortexV2WriteResult result)
        {
            if (result.Disposition != SqliteCortexV2WriteDispositions.Idempotent)
                return new([command.Namespace], result.Disposition, null);
            var record = await _store.ReadVerifiedKnowledgeRevisionAsync(command.Namespace, id,
                result.Revision!.Value, token).ConfigureAwait(false) ??
                throw new InvalidDataException("The committed exact release is unavailable; no new release or source read was attempted.");
            var released = ToKnowledge(record);
            return new([command.Namespace], result.Disposition, ToKnowledgeReceipt(released),
                RetainedEvidenceRelease: ReleaseReceipt(released));
        }
        async ValueTask<CortexKnowledgeResultV2> ReleaseNoWriteAsync(string disposition)
        {
            var replay = await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false);
            return replay is null ? new([command.Namespace], disposition, null) :
                await OriginalReleaseAsync(replay).ConfigureAwait(false);
        }
        var original = await _store.ProbeAppendReplayAsync(probe, token).ConfigureAwait(false);
        if (original is not null) return await OriginalReleaseAsync(original).ConfigureAwait(false);
        var head = await _store.ReadHeadProjectionAsync(command.Namespace, KnowledgeKind, id, token).ConfigureAwait(false);
        if (head is null || head.Revision != 1)
            return await ReleaseNoWriteAsync("stale-revision").ConfigureAwait(false);
        var captureRecord = await _store.ReadVerifiedKnowledgeRevisionAsync(command.Namespace, id, 1, token).ConfigureAwait(false)
            ?? throw WorkflowError("copy_unavailable", "The exact immutable capture is unavailable; nothing was released.");
        var capture = ToKnowledge(captureRecord);
        var role = capture.RetainedJobEvidence ?? throw WorkflowError("copy_invalid", "Only a retained safe-copy capture can be released.");
        if (CortexJobEvidencePolicyV2.VerifyReadback(capture, verifier, DateTimeOffset.UtcNow).Verification != "copy_verified")
            throw WorkflowError("copy_unverified", "The original copy could not be verified; nothing was released.");
        var updated = capture with
        {
            Revision = 2, State = CortexKnowledgeStateV2.Archived,
            RetainedJobEvidence = role with { Relevant = false, Release = provenance },
            Provenance = provenance, UpdatedAtUtc = provenance.CapturedAtUtc, ArchivedAtUtc = provenance.CapturedAtUtc
        };
        CortexJobEvidencePolicyV2.ValidateStoredKnowledge(updated);
        var append = KnowledgeAppend(updated, command.IdempotencyKey!, "ReleaseJobEvidence", 1,
            contentChanged: false, content: null, idempotencyFingerprint: fingerprint) with
        {
            RetainedEvidenceMutation = SqliteCortexRetainedEvidenceMutation.Release,
            RequireCurrentBeforeCommit = () => admission.RequireWriteCurrent(command.Namespace, "cortex_knowledge", token)
        };
        CortexProgressPolicyV2.RequireAttributesFit(append.AttributesJson);
        EnsureResponseFits(new CortexKnowledgeResultV2([command.Namespace], "idempotent", ToKnowledgeReceipt(updated),
            RetainedEvidenceRelease: ReleaseReceipt(updated)), command.MaxUtf8Bytes);
        var write = await _store.AppendAsync(append, token).ConfigureAwait(false);
        if (write.Disposition == SqliteCortexV2WriteDispositions.Idempotent)
            return await OriginalReleaseAsync(write).ConfigureAwait(false);
        if (write.Disposition != SqliteCortexV2WriteDispositions.Appended)
            return await ReleaseNoWriteAsync(write.Disposition).ConfigureAwait(false);
        // This lifecycle receipt is not a PAO ACK or a copy-verification claim.
        // Lost/unavailable readback remains uncertain and never triggers export.
        var exactRelease = await _store.ReadVerifiedKnowledgeRevisionAsync(command.Namespace, id, 2, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The committed release readback is unavailable.");
        var exact = ToKnowledge(exactRelease);
        return new([command.Namespace], write.Disposition, ToKnowledgeReceipt(exact),
            RetainedEvidenceRelease: ReleaseReceipt(exact));
    }

    private static CortexRetainedEvidenceReleaseReceiptV2 ReleaseReceipt(CortexKnowledgeV2 knowledge)
    {
        CortexJobEvidencePolicyV2.ValidateStoredKnowledge(knowledge);
        var role = knowledge.RetainedJobEvidence!;
        if (knowledge.Revision != 2 || role.Release is null || role.Relevant)
            throw new InvalidDataException("A release receipt requires the exact terminal archived second revision.");
        return new(new(knowledge.Namespace, CortexRecordTypeV2.Knowledge, knowledge.RecordId, 1),
            new(knowledge.Namespace, CortexRecordTypeV2.Knowledge, knowledge.RecordId, 2), false, role.Release);
    }
}

public sealed partial class SqliteCortexV2Store
{
    private async ValueTask RequireRetainedCopyPayloadsAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string ns,
        IReadOnlyList<SqliteCortexRetainedCopyPayloadWitness> references, CancellationToken token)
    {
        // Maintenance shares this writer and transaction boundary. The exact
        // bytes proved outside the writer cannot disappear before their new
        // incoming task edge commits. This performs no PAO call or codec RPC.
        foreach (var witness in references)
        {
            var reference = witness.Record;
            _ = await ReadVerifiedRevisionProjectionAsync(connection, transaction, ns, "knowledge",
                reference.RecordId, 1, token).ConfigureAwait(false) ??
                throw new InvalidDataException("retained_copy_payload_unavailable");
            var record = await ReadRecordAsync(connection, transaction, ns, "knowledge", reference.RecordId,
                1, token).ConfigureAwait(false) ?? throw new InvalidDataException("retained_copy_payload_unavailable");
            if (record.RevisionHash != witness.RevisionHash || record.ContentHash != witness.ContentHash)
                throw new InvalidDataException("retained_copy_payload_identity_changed");
            var copy = SqliteCortexV2OperationalStore.ToKnowledge(record);
            if (copy.RetainedJobEvidence is null)
                throw new InvalidDataException("retained_copy_payload_invalid");
        }
    }

    // The payload reader and the historical metadata reader prove different
    // halves. A copy ACK requires both for one exact immutable read snapshot.
    internal async ValueTask<SqliteCortexV2Record?> ReadVerifiedKnowledgeRevisionAsync(
        string ns, string id, long revision, CancellationToken token)
    {
        ValidateIdentity(ns, "knowledge", id);
        if (revision < 1) throw new ArgumentOutOfRangeException(nameof(revision));
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(token).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, token).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);
        if (await ReadVerifiedRevisionProjectionAsync(connection, transaction, ns, "knowledge", id, revision, token)
                .ConfigureAwait(false) is null) return null;
        return await ReadRecordAsync(connection, transaction, ns, "knowledge", id, revision, token).ConfigureAwait(false);
    }
}
