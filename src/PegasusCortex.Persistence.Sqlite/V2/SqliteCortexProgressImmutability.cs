using Microsoft.Data.Sqlite;
using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2Store
{
    private async ValueTask RequireMutableProgressHeadAsync(SqliteConnection connection,
        SqliteTransaction transaction, SqliteCortexV2AppendRequest request, long revision, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CASE WHEN EXISTS(
                SELECT 1 FROM cortex_v2_record_revision r, json_each(r.attributes_json) p
                 WHERE r.namespace_name=$ns AND r.kind='knowledge' AND r.record_id=$id AND r.revision=$revision
                   AND p.key='retainedJobEvidence' AND p.type<>'null') THEN 2
              WHEN EXISTS(
                SELECT 1 FROM cortex_v2_record_revision r, json_each(r.attributes_json) p
                 WHERE r.namespace_name=$ns AND r.kind='knowledge' AND r.record_id=$id AND r.revision=$revision
                   AND p.key='progressBaseline' AND p.type<>'null') THEN 1 ELSE 0 END;
            """;
        command.Parameters.AddWithValue("$ns", request.Namespace);
        command.Parameters.AddWithValue("$id", request.RecordId);
        command.Parameters.AddWithValue("$revision", revision);
        var role = await command.ExecuteScalarAsync(token).ConfigureAwait(false) ??
            throw new InvalidDataException("progress_role_state_unavailable");
        // Inspect every occurrence: SQLite path lookup and semantic JSON readers
        // can disagree on duplicate keys. Any non-null role fails closed.
        var roleKind = Convert.ToInt64(role, System.Globalization.CultureInfo.InvariantCulture);
        if (request.RetainedEvidenceMutation == SqliteCortexRetainedEvidenceMutation.Release)
        {
            if (roleKind != 2) throw new InvalidOperationException("retained_job_evidence_release_requires_capture");
            await RequireValidRetainedReleaseAsync(connection, transaction, request, revision, token).ConfigureAwait(false);
            return;
        }
        if (roleKind == 2)
            throw new InvalidOperationException("retained_job_evidence_immutable");
        if (roleKind != 0)
            throw new InvalidOperationException("progress_baseline_immutable");
    }

    private static async ValueTask RequireRetainedEvidenceCreationAsync(SqliteConnection connection,
        SqliteTransaction transaction, SqliteCortexV2AppendRequest request, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM json_each($attributes) WHERE key='retainedJobEvidence' AND type<>'null');";
        command.Parameters.AddWithValue("$attributes", request.AttributesJson);
        var exists = Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture) != 0;
        if (request.RetainedEvidenceMutation switch
            {
                SqliteCortexRetainedEvidenceMutation.None => exists,
                SqliteCortexRetainedEvidenceMutation.Create => !exists || request.ExpectedRevision != 0,
                SqliteCortexRetainedEvidenceMutation.Release => !exists || request.ExpectedRevision != 1,
                _ => true
            })
            throw new InvalidOperationException("retained_job_evidence_creation_requires_typed_capture");
    }

    private async ValueTask RequireValidRetainedReleaseAsync(SqliteConnection connection, SqliteTransaction transaction,
        SqliteCortexV2AppendRequest request, long revision, CancellationToken token)
    {
        if (revision != 1 || request.ExpectedRevision != 1 || request.ContentUtf8 is not null ||
            request.EventType != "ReleaseJobEvidence")
            throw new InvalidOperationException("retained_job_evidence_release_invalid");
        _ = await ReadVerifiedRevisionProjectionAsync(connection, transaction, request.Namespace, "knowledge",
            request.RecordId, 1, token).ConfigureAwait(false) ?? throw new InvalidDataException("The capture metadata is unavailable.");
        var original = await ReadRecordAsync(connection, transaction, request.Namespace, "knowledge", request.RecordId,
            1, token).ConfigureAwait(false) ?? throw new InvalidDataException("The immutable capture body is unavailable.");
        using var oldDocument = JsonDocument.Parse(original.AttributesJson);
        using var newDocument = JsonDocument.Parse(request.AttributesJson);
        RequireUniqueRoleProperties(oldDocument.RootElement);
        RequireUniqueRoleProperties(newDocument.RootElement);
        var oldKnowledge = SqliteCortexV2OperationalStore.ToKnowledge(original);
        var oldRole = oldKnowledge.RetainedJobEvidence ?? throw new InvalidDataException("The current head has no retained role.");
        var newRole = newDocument.RootElement.GetProperty("retainedJobEvidence")
            .Deserialize<CortexRetainedJobEvidenceV2>(CortexV2Json.Options) ?? throw new InvalidDataException("The release role is absent.");
        if (newRole.Release is not { } release || release.Actor != request.Actor ||
            (newRole with { Relevant = true, Release = null }) != oldRole)
            throw new InvalidOperationException("retained_job_evidence_release_changes_capture");
        var expected = oldKnowledge with
        {
            Revision = 2, State = CortexKnowledgeStateV2.Archived, RetainedJobEvidence = newRole,
            Provenance = release, UpdatedAtUtc = release.CapturedAtUtc, ArchivedAtUtc = release.CapturedAtUtc
        };
        CortexJobEvidencePolicyV2.ValidateStoredKnowledge(expected);
        var expectedAppend = SqliteCortexV2OperationalStore.KnowledgeAppend(expected, request.IdempotencyKey,
            "ReleaseJobEvidence", 1, contentChanged: false, content: null);
        using var expectedDocument = JsonDocument.Parse(expectedAppend.AttributesJson);
        if (request.Title != expectedAppend.Title || !request.Tags.SequenceEqual(expectedAppend.Tags, StringComparer.Ordinal) ||
            request.Summary != expectedAppend.Summary || request.Searchable ||
            !JsonElement.DeepEquals(newDocument.RootElement, expectedDocument.RootElement))
            throw new InvalidOperationException("retained_job_evidence_release_changes_capture");
    }

    private static void RequireUniqueRoleProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("retained_job_evidence_metadata_duplicate");
                RequireUniqueRoleProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RequireUniqueRoleProperties(item);
    }
}
