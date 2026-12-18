using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

public sealed partial class SqliteCortexV2Store
{
    /// <summary>
    /// Reads the original retained result before a domain adapter evaluates
    /// current eligibility. Uses the same hash and payload verifier as append;
    /// it neither stages a revision nor creates an absent database.
    /// </summary>
    internal async ValueTask<SqliteCortexV2WriteResult?> ProbeAppendReplayAsync(
        SqliteCortexV2AppendRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var validated = ValidateAppend(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_options.DatabasePath))
            return null;
        await InitializeAsync(requireExisting: true, cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var prepared = await PrepareAppendAsync(
            connection, transaction, validated, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return prepared.Replay;
    }

    /// <summary>
    /// Resolves the immutable result of a selection request before today's plan
    /// or candidates are inspected. A retained key never becomes a new selection.
    /// The fingerprint is supplied only by the internal workflow adapter.
    /// </summary>
    internal async ValueTask<SqliteCortexV2WriteResult?> ProbeTaskSelectionReplayAsync(
        string ns,
        string actor,
        string key,
        string fingerprint,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        RequireIdentifier(ns, nameof(ns));
        RequireIdentifier(actor, nameof(actor));
        RequireIdentifier(key, nameof(key));
        if (fingerprint is not { Length: 64 } || fingerprint.Any(character =>
                character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("A selection fingerprint must be one lowercase SHA-256 value.", nameof(fingerprint));
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_options.DatabasePath))
            return null;
        await InitializeAsync(requireExisting: true, cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var retained = await FindIdempotencyAsync(
            connection, transaction, ns, actor, key, cancellationToken).ConfigureAwait(false);
        if (retained is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var conflict = new SqliteCortexV2WriteResult(
            SqliteCortexV2WriteDispositions.Conflict, ns, "task", retained.RecordId,
            Revision: null, ActualRevision: null, RevisionHash: null, ContentHash: null);
        if (retained.Kind != "task" || retained.Revision < 2)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return conflict;
        }
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT event_type FROM cortex_v2_record_revision
                 WHERE namespace_name = $namespace AND kind = 'task'
                   AND record_id = $record AND revision = $revision;
                """;
            command.Parameters.AddWithValue("$namespace", ns);
            command.Parameters.AddWithValue("$record", retained.RecordId);
            command.Parameters.AddWithValue("$revision", retained.Revision);
            var eventType = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (eventType is not string value || !string.Equals(value, "ClaimNext", StringComparison.Ordinal))
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return conflict;
            }
        }

        // RequestHash uses this internal fingerprint in place of volatile task
        // metadata. Only the original selected coordinate and prior revision are
        // reconstructed; no current head or replacement candidate is consulted.
        var probe = ValidateAppend(new SqliteCortexV2AppendRequest(
            ns, "task", retained.RecordId, retained.Revision - 1, key, actor,
            "ClaimNext", "Task selection replay", [], string.Empty, ContentUtf8: null)
        {
            IdempotencyFingerprint = fingerprint
        });
        var prepared = await PrepareAppendAsync(
            connection, transaction, probe, cancellationToken).ConfigureAwait(false);
        var result = prepared.Replay ??
            throw new InvalidDataException("The retained task selection lost its idempotency result.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Reads bounded managed workflow heads without hydrating content. Counter
    /// capture precedes the scan in the same read transaction, so its value can
    /// guard both changed heads and phantom additions before a later append.
    /// </summary>
    public async ValueTask<SqliteCortexV2TaskWorkflowSnapshot> ReadTaskWorkflowSnapshotAsync(
        string ns,
        string projectId,
        int limit = 512,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        RequireIdentifier(ns, nameof(ns));
        RequireIdentifier(projectId, nameof(projectId));
        if (limit is < 1 or > 512)
            throw new ArgumentOutOfRangeException(nameof(limit));
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var revisionCount = await ReadNamespaceRevisionCountAsync(
            connection, transaction, ns, cancellationToken).ConfigureAwait(false);
        var items = new List<SqliteCortexV2HeadProjection>(limit + 1);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT h.kind, h.record_id, h.revision, r.title, r.summary,
                       r.attributes_json, r.is_searchable
                  FROM cortex_v2_record_head h
                  JOIN cortex_v2_record_revision r
                    ON r.namespace_name = h.namespace_name
                   AND r.kind = h.kind
                   AND r.record_id = h.record_id
                   AND r.revision = h.revision
                 WHERE h.namespace_name = $namespace
                   AND h.kind = 'task'
                   AND json_extract(r.attributes_json, '$.workflow.definition.projectId') = $projectId
                 ORDER BY h.record_id
                 LIMIT $limitPlusOne;
                """;
            command.Parameters.AddWithValue("$namespace", ns);
            command.Parameters.AddWithValue("$projectId", projectId);
            command.Parameters.AddWithValue("$limitPlusOne", limit + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(new(ns, reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5),
                    reader.GetInt64(6) == 1));
            }
        }
        var complete = items.Count <= limit;
        if (!complete)
            items.RemoveAt(items.Count - 1);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(ns, projectId, revisionCount, items.AsReadOnly(), complete);
    }

    private static SqliteCortexV2NamespaceRevisionGuard[] ValidateNamespaceRevisionGuards(
        IReadOnlyList<SqliteCortexV2NamespaceRevisionGuard> guards)
    {
        if (guards.Count > 8)
            throw new ArgumentOutOfRangeException(nameof(guards));
        var values = guards.ToArray();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var guard in values)
        {
            ArgumentNullException.ThrowIfNull(guard);
            RequireIdentifier(guard.Namespace, nameof(guard.Namespace));
            if (guard.ExpectedRevisionCount < 0)
                throw new ArgumentOutOfRangeException(nameof(guard.ExpectedRevisionCount));
            if (!namespaces.Add(guard.Namespace))
                throw new ArgumentException("Namespace guards must have unique namespaces.", nameof(guards));
        }
        return values;
    }

    private static async ValueTask<long> ReadNamespaceRevisionCountAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string ns,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision_count FROM cortex_v2_namespace WHERE namespace_name = $namespace;";
        command.Parameters.AddWithValue("$namespace", ns);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var count = value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        if (count < 0)
            throw new InvalidDataException("The Cortex v2 namespace revision counter is invalid.");
        return count;
    }
}
