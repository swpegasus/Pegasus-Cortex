using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pegasus.AgentOps.Protocol;

namespace Pegasus.AgentOps.Engine;

internal sealed partial class SqliteJobStore
{
    private const string EvidenceIdentityTable = "job_evidence_identity_v1";
    private JobEvidenceSourceV1? _evidenceSource;

    // Explicit admitted OWNER startup only. Generic construction and observers
    // never call this initializer. The engine must already hold owner.lock.
    internal bool InitializeOwnerEvidenceIdentity()
    {
        lock (_gate)
        {
            _evidenceSource = null;
            try
            {
                using var transaction = _connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
                using var version = _connection.CreateCommand(); version.Transaction = transaction;
                version.CommandText = "PRAGMA user_version";
                var marker = Convert.ToInt64(version.ExecuteScalar(), CultureInfo.InvariantCulture);
                using var table = _connection.CreateCommand(); table.Transaction = transaction;
                table.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name)";
                table.Parameters.AddWithValue("$name", EvidenceIdentityTable);
                var exists = Convert.ToInt64(table.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
                if (marker == 0 && !exists)
                {
                    using var legacy = _connection.CreateCommand(); legacy.Transaction = transaction;
                    legacy.CommandText = "SELECT EXISTS(SELECT 1 FROM jobs LIMIT 1)";
                    var adopted = Convert.ToInt64(legacy.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
                    using var create = _connection.CreateCommand(); create.Transaction = transaction;
                    create.CommandText = "CREATE TABLE job_evidence_identity_v1(singleton INTEGER PRIMARY KEY CHECK(singleton=1),version INTEGER NOT NULL CHECK(version=1),incarnation TEXT NOT NULL,established_utc TEXT NOT NULL,provenance TEXT NOT NULL)";
                    create.ExecuteNonQuery();
                    using var insert = _connection.CreateCommand(); insert.Transaction = transaction;
                    insert.CommandText = "INSERT INTO job_evidence_identity_v1(singleton,version,incarnation,established_utc,provenance) VALUES(1,1,$id,$utc,$provenance)";
                    insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    insert.Parameters.AddWithValue("$utc", JobEvidenceExportContract.Utc(DateTimeOffset.UtcNow));
                    insert.Parameters.AddWithValue("$provenance", adopted ? "owner_adopted" : "owner_initialized");
                    insert.ExecuteNonQuery();
                    using var mark = _connection.CreateCommand(); mark.Transaction = transaction;
                    mark.CommandText = "PRAGMA user_version=1";
                    mark.ExecuteNonQuery();
                }
                else if (marker != 1 || !exists) return false;
                var source = ReadEvidenceIdentity(transaction);
                if (source is null) return false;
                transaction.Commit(); _evidenceSource = source; return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                // Optional evidence failure never repairs identity or prevents
                // ordinary execution. Export remains explicitly unavailable.
                return false;
            }
        }
    }

    private JobEvidenceSourceV1? ReadEvidenceIdentity(SqliteTransaction transaction)
    {
        using var version = _connection.CreateCommand(); version.Transaction = transaction;
        version.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(version.ExecuteScalar(), CultureInfo.InvariantCulture) != 1) return null;
        using var read = _connection.CreateCommand(); read.Transaction = transaction;
        read.CommandText = "SELECT singleton,version,CASE WHEN length(CAST(incarnation AS BLOB))=32 THEN incarnation END," +
            "CASE WHEN length(CAST(established_utc AS BLOB))=28 THEN established_utc END," +
            "CASE WHEN length(CAST(provenance AS BLOB))<=17 THEN provenance END FROM job_evidence_identity_v1 LIMIT 2";
        using var reader = read.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(0) != 1 || reader.GetInt64(1) != 1 ||
            reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4)) return null;
        var source = new JobEvidenceSourceV1("ordinary_engine", reader.GetString(2), reader.GetString(3), reader.GetString(4));
        return !reader.Read() && JobEvidenceExportContract.IsIncarnation(source.Incarnation) &&
            JobEvidenceExportContract.IsUtc(source.IdentityEstablishedUtc) &&
            source.Provenance is "owner_initialized" or "owner_adopted" ? source : null;
    }

    internal JobEvidenceExportV1 ExportEvidence(JobEvidenceExportRequestV1 request, CancellationToken cancellationToken)
    {
        if (!JobEvidenceExportContract.ValidRequest(request)) return JobEvidenceExportContract.Unavailable("invalid_request");
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_evidenceSource is null) return JobEvidenceExportContract.Unavailable("source_unavailable");
            try
            {
                // One owner-connection snapshot binds metadata and the exact
                // receipt bytes. No request column, recovery or write is used.
                using var transaction = _connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
                var source = ReadEvidenceIdentity(transaction);
                if (source is null || source != _evidenceSource) return JobEvidenceExportContract.Unavailable("source_unavailable");
                if (request.ExpectedSourceIncarnation is not null && request.ExpectedSourceIncarnation != source.Incarnation)
                    return JobEvidenceExportContract.Unavailable("identity_mismatch");
                using var read = _connection.CreateCommand(); read.Transaction = transaction;
                read.CommandText = "SELECT jid,CASE WHEN length(CAST(rid AS BLOB))<=256 THEN rid END,seq," +
                    "CASE WHEN length(CAST(updated_utc AS BLOB))<=40 THEN updated_utc END,pruned_utc IS NOT NULL,discarded_utc IS NOT NULL," +
                    "CASE WHEN length(CAST(receipt AS BLOB))<=$maximum THEN receipt END FROM jobs WHERE jid=$jid";
                read.Parameters.AddWithValue("$jid", request.Jid); read.Parameters.AddWithValue("$maximum", ProtocolVersion.MaxFrameBytes);
                string jid, rid, updated, serialized; long sequence; bool pruned, discarded;
                using (var reader = read.ExecuteReader())
                {
                    if (!reader.Read()) return JobEvidenceExportContract.Create(new(
                        JobEvidenceExportContract.ProjectionSchema, "missing", source, request.Jid, null,
                        JobEvidenceExportContract.Utc(DateTimeOffset.UtcNow), false, false, "missing", null, null, "not_available", "none"));
                    if (reader.IsDBNull(1) || reader.IsDBNull(3)) return JobEvidenceExportContract.Unavailable("source_invalid");
                    jid = reader.GetString(0); rid = reader.GetString(1); sequence = reader.GetInt64(2); updated = reader.GetString(3);
                    pruned = reader.GetBoolean(4); discarded = reader.GetBoolean(5);
                    if (reader.IsDBNull(6)) return JobEvidenceExportContract.Unavailable("too_large");
                    serialized = reader.GetString(6);
                }
                if (jid != request.Jid || request.ExpectedRid is not null && rid != request.ExpectedRid ||
                    request.ExpectedSequence is not null && sequence.ToString(CultureInfo.InvariantCulture) != request.ExpectedSequence)
                    return JobEvidenceExportContract.Unavailable("identity_mismatch");
                cancellationToken.ThrowIfCancellationRequested();
                var projection = ProjectEvidence(source, jid, rid, sequence, updated, serialized, pruned, discarded);
                return projection is null ? JobEvidenceExportContract.Unavailable("source_invalid") : JobEvidenceExportContract.Create(projection);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (JsonException) { return JobEvidenceExportContract.Unavailable("source_invalid"); }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            { return JobEvidenceExportContract.Unavailable("source_unavailable"); }
        }
    }

    private static JobEvidenceProjectionV1? ProjectEvidence(JobEvidenceSourceV1 source, string jid, string rid,
        long sequence, string updated, string serialized, bool pruned, bool discarded)
    {
        using var document = JsonDocument.Parse(serialized, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Text(root, "jid") != jid || Text(root, "rid") != rid ||
            !root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            Text(root, "state") is not { } state ||
            !DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.None, out var updateTime)) return null;
        if (root.TryGetProperty("partial", out var partialValue) && partialValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        var partial = Flag(root, "partial");
        if (root.TryGetProperty("data", out var rawData) && rawData.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) return null;
        var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("seq", out var seq) &&
            (seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out var receiptSeq) || receiptSeq != sequence)) return null;
        foreach (var flag in new[] { "history_pruned", "history_discarded", "outcome_unknown" })
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(flag, out var field) &&
                field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        pruned |= Flag(data, "history_pruned"); discarded |= Flag(data, "history_discarded");
        var omitted = new List<string>(4);
        var op = Text(root, "op");
        if (op is null || !EvidenceOperations.Contains(op)) { omitted.Add("operation"); op = null; }
        var error = Text(root, "err");
        if (error is not null && !EvidenceErrors.Contains(error)) { omitted.Add("error"); error = null; }
        var failure = root.TryGetProperty("failure", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
        var execution = Fact(failure, "execution");
        if (execution is not null && execution is not (OperationExecutionState.NotDispatched or OperationExecutionState.Started or OperationExecutionState.Partial or OperationExecutionState.Unknown))
        { omitted.Add("execution"); execution = null; }
        var retry = Fact(failure, "retry");
        if (retry is not null && retry is not (OperationRetryDisposition.Safe or OperationRetryDisposition.AfterCorrection or OperationRetryDisposition.ReconcileFirst or OperationRetryDisposition.NotSupported))
        { omitted.Add("retry"); retry = null; }
        var uncertainty = state is "queued" or "running" ? "pending" :
            state is "attention" or "recovery_required" || execution == OperationExecutionState.Unknown || Flag(data, "outcome_unknown")
                ? "declared_unknown" : pruned ? "unavailable_after_prune" : "not_declared";
        var original = Text(data, "original_receipt_sha256");
        if (!pruned || !JobEvidenceExportContract.IsSha256(original)) original = null;
        var currentBytes = Encoding.UTF8.GetBytes(serialized);
        string current;
        try { current = Convert.ToHexStringLower(SHA256.HashData(currentBytes)); }
        finally { CryptographicOperations.ZeroMemory(currentBytes); }
        return new(JobEvidenceExportContract.ProjectionSchema, pruned ? "pruned" : "available", source, jid,
            new(jid, rid, sequence.ToString(CultureInfo.InvariantCulture), JobEvidenceExportContract.Utc(updateTime), ok.GetBoolean(),
                state, op, error, partial, uncertainty, execution, retry, omitted.ToArray()),
            JobEvidenceExportContract.Utc(DateTimeOffset.UtcNow), pruned, discarded, pruned ? "not_retained" : "not_exported",
            current, original, original is null ? "not_available" : "stored_preprune_marker", "none");
    }

    private static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static bool Flag(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;
    private static string? Fact(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var field) ? Text(field, "value") : null;

    // This is a representation allowlist, not a dispatch catalog. Unrecognized
    // future labels are omitted rather than forwarding caller-controlled text.
    private static readonly HashSet<string> EvidenceOperations = new(StringComparer.Ordinal)
    {
        "run", "pwsh", "stat", "ls", "find", "search", "rd", "read_lines", "head", "tail", "diff", "count", "sha",
        "mkdir", "wr", "replace", "edit", "patch", "cp", "mv", "rm", "realpath", "basename", "dirname", "sort", "uniq", "du", "df",
        "encoding_inspect", "encoding_convert", "zip_create", "zip_list", "zip_test", "zip_extract", "7z_list", "7z_test", "7z_extract",
        "git_status", "git_diff", "git_log", "git_show", "git_rev_parse", "dotnet_build", "dotnet_test", "dotnet_restore", "dotnet_clean", "dotnet_pack", "dotnet_publish",
        "proc_ls", "proc_inspect", "proc_wait", "proc_stop", "proc_tree", "proc_threads", "net_list", "diag", "do",
        "job_ls", "job_stat", "job_log", "job_wait", "job_cancel", "job_retry", "job_prune", "job_evidence_export"
    };
    private static readonly HashSet<string> EvidenceErrors = new(StringComparer.Ordinal)
    {
        "invalid", "auth", "access", "internal", "precondition", "not_found", "canceled", "timeout", "external_failed", "queue_full",
        "recovery_required", "copy_failed", "maintenance_busy", "host_stopping", "job_pruned", "outcome_unknown", "state_owned"
    };
}
