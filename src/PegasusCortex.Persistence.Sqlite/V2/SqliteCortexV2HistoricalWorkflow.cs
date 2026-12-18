using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2Store
{
    /// <summary>
    /// Reconstructs exact historical workflow metadata, never record bodies or
    /// current-head fallbacks. MissingReferences is a diagnostic subset capped
    /// at 32 coordinates, not an exhaustive missing-reference count. Snapshot
    /// is null whenever a required exact metadata row is missing. A historical
    /// snapshot's zero namespace counter is not a live concurrency guard.
    /// </summary>
    public async ValueTask<(SqliteCortexV2TaskWorkflowSnapshot? Snapshot,
        IReadOnlyList<CortexRecordCoordinateV2> MissingReferences)> ReadTaskWorkflowRevisionSnapshotAsync(
        string ns, string projectId, IReadOnlyList<CortexProgressTaskRevisionV2> revisions,
        CancellationToken token = default)
    {
        ThrowIfDisposed();
        RequireIdentifier(ns, nameof(ns));
        RequireIdentifier(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(revisions);
        var requested = revisions.ToArray();
        if (requested.Length > CortexProgressLimitsV2.MaximumTasks)
            throw new ArgumentOutOfRangeException(nameof(revisions));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in requested)
        {
            ArgumentNullException.ThrowIfNull(item);
            RequireIdentifier(item.TaskId, nameof(item.TaskId));
            if (item.Revision < 1 || !ids.Add(item.TaskId))
                throw new ArgumentException("Historical task references must have unique IDs and positive revisions.", nameof(revisions));
        }
        await InitializeAsync(requireExisting: true, token).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(token).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, token).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var items = new List<SqliteCortexV2HeadProjection>(requested.Length);
        var missing = new List<CortexRecordCoordinateV2>();
        foreach (var item in requested)
        {
            token.ThrowIfCancellationRequested();
            var projection = await ReadVerifiedRevisionProjectionAsync(
                connection, transaction, ns, "task", item.TaskId, item.Revision, token).ConfigureAwait(false);
            if (projection is null)
            {
                missing.Add(new(ns, CortexRecordTypeV2.Task, item.TaskId, item.Revision));
                if (missing.Count == 32) break;
                continue;
            }
            RequireHistoricalWorkflowProject(projection, projectId);
            items.Add(projection);
        }
        if (missing.Count != 0)
        {
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return (null, missing.AsReadOnly());
        }

        // Flat coordinate and binding proofs are bounded by the admitted task
        // graph. No body, global graph or copied knowledge metadata is retained.
        var maximumCopies = CortexProgressLimitsV2.MaximumTasks * CortexTaskWorkflowLimitsV2.MaximumEvidence;
        var maximumVerified = CortexProgressLimitsV2.MaximumTasks *
            (CortexV2Limits.MaximumDependencies + 2 * CortexTaskWorkflowLimitsV2.MaximumEvidence + 4);
        var verified = requested.Select(item =>
            new CortexRecordCoordinateV2(ns, CortexRecordTypeV2.Task, item.TaskId, item.Revision)).ToHashSet();
        var bindings = new HashSet<HistoricalRetainedCopyBindingKey>();
        foreach (var item in items)
        {
            var workflow = RequireHistoricalWorkflowProject(item, projectId);
            var copyItems = workflow.Submission?.Evidence.Where(evidence => evidence.RetainedCopy is not null).ToArray() ?? [];
            var lifecycle = SqliteCortexV2OperationalStore.ReadPayloadLifecycle(ns, "task", item.AttributesJson);
            foreach (var reference in lifecycle.References.Where(reference => reference.Revision is not null))
            {
                token.ThrowIfCancellationRequested();
                if (reference.Namespace != ns)
                    throw new InvalidDataException("workflow_revision_reference_scope_invalid");
                if (reference.RecordType == CortexRecordTypeV2.Knowledge)
                {
                    if (reference.Revision != 1 || !copyItems.Any(evidence => evidence.RetainedCopy == reference))
                        throw new InvalidDataException("workflow_revision_reference_scope_invalid");
                    continue; // Every copy binding is proved below, not by coordinate alone.
                }
                if (reference.RecordType != CortexRecordTypeV2.Task)
                    throw new InvalidDataException("workflow_revision_reference_scope_invalid");
                if (verified.Contains(reference) || missing.Contains(reference)) continue;
                if (verified.Count >= maximumVerified)
                    throw new InvalidDataException("workflow_revision_reference_bound");
                var projection = await ReadVerifiedRevisionProjectionAsync(connection, transaction,
                    reference.Namespace, "task", reference.RecordId, reference.Revision!.Value, token).ConfigureAwait(false);
                if (projection is null)
                {
                    missing.Add(reference);
                    if (missing.Count == 32) break;
                }
                else
                {
                    RequireHistoricalWorkflowProject(projection, projectId);
                    verified.Add(reference);
                }
            }
            if (missing.Count == 32) break;
            foreach (var evidence in copyItems)
            {
                token.ThrowIfCancellationRequested();
                CortexJobEvidencePolicyV2.ValidateRetainedCopyReference(evidence, ns);
                var reference = evidence.RetainedCopy!;
                if (workflow.Submission is not { } submission || evidence.Task != submission.FullTask ||
                    workflow.ParticipantTaskId is not { } participant)
                    throw new InvalidDataException("workflow_revision_copy_binding_invalid");
                var binding = new HistoricalRetainedCopyBindingKey(reference, evidence.Task, evidence.AttemptId,
                    evidence.Sha256!, participant, workflow.Definition.CoordinatorTaskId,
                    evidence.ReceiptId, evidence.JobId, evidence.Location);
                if (bindings.Contains(binding)) continue;
                // A missing row already makes the entire reconstruction unavailable;
                // reusing that diagnostic never admits another owner's binding.
                if (missing.Contains(reference)) continue;
                if (bindings.Count >= maximumCopies || !verified.Contains(reference) && verified.Count >= maximumVerified)
                    throw new InvalidDataException("workflow_revision_reference_bound");
                CortexRetainedJobEvidenceV2? role = null;
                var projection = await ReadVerifiedRevisionProjectionAsync(connection, transaction,
                    ns, "knowledge", reference.RecordId, 1, token,
                    metadata => role = RequireHistoricalRetainedCopyMetadata(metadata)).ConfigureAwait(false);
                if (projection is null)
                {
                    missing.Add(reference);
                    if (missing.Count == 32) break;
                    continue;
                }
                CortexJobEvidencePolicyV2.ValidateRetainedCopyBinding(evidence, role ??
                    throw new InvalidDataException("workflow_revision_copy_metadata_unavailable"),
                    projectId, participant, workflow.Definition.CoordinatorTaskId);
                verified.Add(reference);
                bindings.Add(binding);
            }
            if (missing.Count == 32) break;
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        if (missing.Count != 0) return (null, missing.AsReadOnly());
        return (new SqliteCortexV2TaskWorkflowSnapshot(ns, projectId, 0, items.AsReadOnly(), Complete: true),
            Array.Empty<CortexRecordCoordinateV2>());
    }

    private sealed record HistoricalRetainedCopyBindingKey(
        CortexRecordCoordinateV2 Copy, CortexRecordCoordinateV2 Task, string AttemptId,
        string ProjectionSha256, string ParticipantTaskId, string CoordinatorTaskId,
        string? ReceiptId, string? JobId, string? Location);

    private static CortexTaskWorkflowV2 RequireHistoricalWorkflowProject(SqliteCortexV2HeadProjection item, string projectId)
    {
        using var document = JsonDocument.Parse(item.AttributesJson, new JsonDocumentOptions { MaxDepth = 16 });
        if (!document.RootElement.TryGetProperty("workflow", out var workflowJson))
            throw new InvalidDataException("workflow_revision_metadata_unavailable");
        var workflow = workflowJson.Deserialize<CortexTaskWorkflowV2>(CortexV2Json.Options) ??
            throw new InvalidDataException("workflow_revision_metadata_unavailable");
        CortexTaskWorkflowPolicyV2.ValidateStored(workflow, item.Namespace, item.RecordId);
        if (workflow.Definition.ProjectId != projectId)
            throw new InvalidDataException("workflow_revision_project_mismatch");
        return workflow;
    }

    private static CortexRetainedJobEvidenceV2 RequireHistoricalRetainedCopyMetadata(SqliteCortexV2AppendRequest metadata)
    {
        using var document = JsonDocument.Parse(metadata.AttributesJson, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Select(property => property.Name)
                .Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count() ||
            !root.EnumerateObject().All(property => property.Name is "state" or "kind" or "tier" or "provenance" or
                "supersededByRecordId" or "createdAtUtc" or "updatedAtUtc" or "archivedAtUtc" or "progressBaseline" or "retainedJobEvidence"))
            throw new InvalidDataException("workflow_revision_copy_metadata_invalid");
        var role = root.GetProperty("retainedJobEvidence").Deserialize<CortexRetainedJobEvidenceV2>(CortexV2Json.Options) ??
            throw new InvalidDataException("workflow_revision_copy_metadata_unavailable");
        CortexJobEvidencePolicyV2.ValidateStored(role, metadata.Namespace, metadata.RecordId);
        var provenance = root.GetProperty("provenance").Deserialize<CortexProvenanceV2>(CortexV2Json.Options);
        var created = root.GetProperty("createdAtUtc").Deserialize<DateTimeOffset>(CortexV2Json.Options);
        var updated = root.GetProperty("updatedAtUtc").Deserialize<DateTimeOffset>(CortexV2Json.Options);
        static bool NonNull(JsonElement value, string property) =>
            value.TryGetProperty(property, out var field) && field.ValueKind != JsonValueKind.Null;
        if (metadata.Kind != "knowledge" || metadata.ExpectedRevision != 0 || metadata.Searchable ||
            metadata.EventType != "RetainJobEvidence" || metadata.Actor != role.Acquisition.Actor ||
            !role.Relevant || role.Release is not null ||
            root.GetProperty("state").Deserialize<CortexKnowledgeStateV2>(CortexV2Json.Options) != CortexKnowledgeStateV2.Active ||
            root.GetProperty("kind").Deserialize<CortexKnowledgeKindV2>(CortexV2Json.Options) != CortexKnowledgeKindV2.Observation ||
            root.GetProperty("tier").Deserialize<CortexKnowledgeTierV2>(CortexV2Json.Options) != CortexKnowledgeTierV2.Explicit ||
            provenance is null || provenance != role.Acquisition || provenance.CapturedAtUtc.Offset != TimeSpan.Zero ||
            created.Offset != TimeSpan.Zero || updated.Offset != TimeSpan.Zero ||
            created != role.CapturedAtUtc || updated != role.CapturedAtUtc ||
            NonNull(root, "archivedAtUtc") || NonNull(root, "supersededByRecordId") || NonNull(root, "progressBaseline"))
            throw new InvalidDataException("workflow_revision_copy_metadata_invalid");
        return role;
    }

    private async ValueTask<bool> PayloadReferenceExistsAsync(SqliteConnection connection,
        SqliteTransaction transaction, CortexRecordCoordinateV2 reference, CancellationToken token)
    {
        RequireIdentifier(reference.Namespace, nameof(reference.Namespace));
        RequireIdentifier(reference.RecordId, nameof(reference.RecordId));
        var kind = PayloadReferenceKind(reference);
        if (reference.Revision is < 1)
            throw new InvalidDataException("payload_reference_revision_invalid");
        var revision = reference.Revision;
        if (revision is null)
        {
            var head = await ReadHeadMetadataAsync(connection, transaction, reference.Namespace,
                kind, reference.RecordId, token).ConfigureAwait(false);
            if (head is null) return false;
            revision = head.Revision;
        }
        return await ReadVerifiedRevisionProjectionAsync(connection, transaction, reference.Namespace,
            kind, reference.RecordId, revision.Value, token).ConfigureAwait(false) is not null;
    }

    private static string PayloadReferenceKind(CortexRecordCoordinateV2 reference) => reference.RecordType switch
    {
        CortexRecordTypeV2.Task => "task",
        CortexRecordTypeV2.Knowledge => "knowledge",
        _ => throw new InvalidDataException("payload_reference_kind_invalid")
    };

    private async ValueTask<SqliteCortexV2HeadProjection?> ReadVerifiedRevisionProjectionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string ns, string kind,
        string id, long revision, CancellationToken token,
        Action<SqliteCortexV2AppendRequest>? requireMetadata = null)
    {
        ValidateIdentity(ns, kind, id);
        if (revision < 1) throw new ArgumentOutOfRangeException(nameof(revision));
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT revision_hash,previous_revision_hash,content_hash,
              CASE WHEN length(title)<=512 THEN title END,
              CASE WHEN length(CAST(tags_json AS BLOB))<=32768 THEN tags_json END,
              CASE WHEN length(summary)<=4096 THEN summary END,
              CASE WHEN length(CAST(attributes_json AS BLOB))<=65536 THEN attributes_json END,
              CASE WHEN length(event_type)<=128 THEN event_type END,
              CASE WHEN length(actor)<=128 THEN actor END,
              CASE WHEN length(idempotency_key)<=128 THEN idempotency_key END,
              CASE WHEN length(occurred_at_utc)<=40 THEN occurred_at_utc END,is_searchable,
              length(CAST(attributes_json AS BLOB))
            FROM cortex_v2_record_revision
            WHERE namespace_name=$namespace AND kind=$kind AND record_id=$record AND revision=$revision;
            """;
        command.Parameters.AddWithValue("$namespace", ns);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$record", id);
        command.Parameters.AddWithValue("$revision", revision);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
        // Present oversized metadata exceeds this reader's bound; it is not missing.
        if (reader.GetInt64(12) > 65536)
            throw new InvalidDataException("payload_reference_metadata_too_large");
        if (Enumerable.Range(3, 8).Any(reader.IsDBNull) ||
            !SqliteCortexV2ColdPayloadFiles.IsHash(reader.GetString(0)) ||
            !SqliteCortexV2ColdPayloadFiles.IsHash(reader.GetString(2)) ||
            revision == 1 && !reader.IsDBNull(1) ||
            revision > 1 && (reader.IsDBNull(1) || !SqliteCortexV2ColdPayloadFiles.IsHash(reader.GetString(1))) ||
            reader.GetInt64(11) is not (0 or 1))
            throw new InvalidDataException("payload_reference_metadata_unavailable");
        var tags = reader.GetString(4);
        var candidate = ValidateAppend(new SqliteCortexV2AppendRequest(ns, kind, id, revision - 1,
            reader.GetString(9), reader.GetString(8), reader.GetString(7), reader.GetString(3),
            DeserializeTags(tags), reader.GetString(5), null, reader.GetInt64(11) == 1, reader.GetString(6)));
        if (RevisionHash(candidate, revision, reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2), tags, ParseUtc(reader.GetString(10))) != reader.GetString(0))
            throw new InvalidDataException("payload_reference_hash_invalid");
        requireMetadata?.Invoke(candidate);
        return new(ns, kind, id, revision, candidate.Title, candidate.Summary,
            candidate.AttributesJson, candidate.Searchable);
    }
}
