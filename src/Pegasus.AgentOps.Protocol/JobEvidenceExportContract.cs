using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pegasus.AgentOps.Protocol;

public sealed record JobEvidenceExportRequestV1(string Jid, string? ExpectedRid = null,
    string? ExpectedSequence = null, string? ExpectedSourceIncarnation = null);

public sealed record JobEvidenceSourceV1(string Kind, string Incarnation,
    string IdentityEstablishedUtc, string Provenance);

public sealed record JobEvidenceReceiptV1(string Jid, string Rid, string Sequence, string UpdatedUtc,
    bool Ok, string State, string? Operation, string? ErrorCode, bool Partial, string OutcomeUncertainty,
    string? Execution, string? Retry, IReadOnlyList<string> OmittedMetadata);

public sealed record JobEvidenceProjectionV1(string Schema, string SourceState,
    JobEvidenceSourceV1 Source, string RequestedJid, JobEvidenceReceiptV1? Receipt,
    string ObservedUtc, bool Pruned, bool Discarded, string DetailAvailability,
    string? CurrentReceiptSha256, string? OriginalReceiptSha256,
    string OriginalDigestProvenance, string Retention);

/// <summary>
/// An owner-produced safe projection, never a raw OperationReceipt copy.
/// CanonicalProjectionJson is text so consumers can verify its exact UTF-8
/// digest without depending on an execution runtime or another canonicalizer.
/// Retention remains unprotected; this contract grants no execution authority.
/// </summary>
public sealed record JobEvidenceExportV1(string Schema, string Status,
    string? CanonicalProjectionJson, string? ProjectionSha256);

public static class JobEvidenceExportContract
{
    public const int MaximumUtf8Bytes = 4096;
    public const string Schema = "pegasus.pao.job-evidence-export/1";
    public const string ProjectionSchema = "pegasus.pao.job-evidence-projection/1";
    public const string PublicOperation = "job_evidence_export";
    // Exactly one NUL byte separates the literal domain text from the payload.
    private static readonly byte[] Domain = Encoding.UTF8.GetBytes("pegasus.pao.job-evidence.projection.v1\0");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.Default,
        MaxDepth = 8
    };
    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
        { "queued", "running", "done", "failed", "canceled", "attention", "recovery_required" };
    private static readonly HashSet<string> UnavailableStates = new(StringComparer.Ordinal)
        { "source_unavailable", "identity_mismatch", "source_invalid", "too_large", "invalid_request", "auth", "host_stopping" };

    public static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or ':');

    public static bool IsIncarnation(string? value) => value is { Length: 32 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');

    public static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool TrySequence(string? value, out long sequence)
    {
        sequence = 0;
        return value is { Length: > 0 and <= 19 } && value[0] != '0' && value.All(c => c is >= '0' and <= '9') &&
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out sequence) && sequence > 0;
    }

    public static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    public static bool IsUtc(string? value) => value is { Length: 28 } &&
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _);

    public static bool ValidRequest(JobEvidenceExportRequestV1 request) => request is not null && IsIdentifier(request.Jid) &&
        (request.ExpectedRid is null || IsIdentifier(request.ExpectedRid)) &&
        (request.ExpectedSequence is null || TrySequence(request.ExpectedSequence, out _)) &&
        (request.ExpectedSourceIncarnation is null || IsIncarnation(request.ExpectedSourceIncarnation));

    public static JobEvidenceExportV1 Unavailable(string status) =>
        new(Schema, UnavailableStates.Contains(status) ? status : "source_unavailable", null, null);

    public static JobEvidenceExportV1 Create(JobEvidenceProjectionV1 projection)
    {
        if (!ValidProjection(projection)) return Unavailable("source_invalid");
        var canonical = CanonicalJson(projection);
        var result = new JobEvidenceExportV1(Schema, projection.SourceState == "missing" ? "missing" : "available",
            canonical, ProjectionDigest(canonical));
        return JsonSerializer.SerializeToUtf8Bytes(result, Json).Length <= MaximumUtf8Bytes ? result : Unavailable("too_large");
    }

    public static string ProjectionDigest(string canonicalProjectionJson)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Domain);
        hash.AppendData(Encoding.UTF8.GetBytes(canonicalProjectionJson));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Checks the bounded envelope, canonical bytes and declared digest; not external effects or source retention.</summary>
    public static bool Validate(JobEvidenceExportV1 export)
    {
        try
        {
            if (export is null || export.Schema != Schema || export.Status is not { Length: > 0 and <= 32 } ||
                export.CanonicalProjectionJson is { Length: > MaximumUtf8Bytes } ||
                JsonSerializer.SerializeToUtf8Bytes(export, Json).Length > MaximumUtf8Bytes) return false;
            if (UnavailableStates.Contains(export.Status)) return export.CanonicalProjectionJson is null && export.ProjectionSha256 is null;
            if (export.Status is not ("available" or "missing") || export.CanonicalProjectionJson is not { } text ||
                !IsSha256(export.ProjectionSha256) || Encoding.UTF8.GetByteCount(text) > MaximumUtf8Bytes) return false;
            var projection = JsonSerializer.Deserialize<JobEvidenceProjectionV1>(text, Json);
            return projection is not null && ValidProjection(projection) && CanonicalJson(projection) == text &&
                (projection.SourceState == "missing") == (export.Status == "missing") && ProjectionDigest(text) == export.ProjectionSha256;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    public static string Serialize(JobEvidenceExportV1 export) => JsonSerializer.Serialize(export, Json);

    private static bool ValidProjection(JobEvidenceProjectionV1 p)
    {
        if (p is null || p.Schema != ProjectionSchema || p.Source is null || p.Source.Kind != "ordinary_engine" ||
            !IsIncarnation(p.Source.Incarnation) || !IsUtc(p.Source.IdentityEstablishedUtc) ||
            p.Source.Provenance is not ("owner_initialized" or "owner_adopted") || !IsIdentifier(p.RequestedJid) ||
            !IsUtc(p.ObservedUtc) || p.Retention != "none") return false;
        if (p.SourceState == "missing") return p.Receipt is null && !p.Pruned && !p.Discarded &&
            p.DetailAvailability == "missing" && p.CurrentReceiptSha256 is null && p.OriginalReceiptSha256 is null && p.OriginalDigestProvenance == "not_available";
        var r = p.Receipt;
        return (p.SourceState is "available" or "pruned") && r is not null && r.Jid == p.RequestedJid &&
            IsIdentifier(r.Jid) && IsIdentifier(r.Rid) && TrySequence(r.Sequence, out _) && IsUtc(r.UpdatedUtc) && States.Contains(r.State) &&
            (r.Operation is null || SafeLabel(r.Operation)) && (r.ErrorCode is null || SafeLabel(r.ErrorCode)) &&
            (r.OutcomeUncertainty is "pending" or "declared_unknown" or "not_declared" or "unavailable_after_prune") &&
            (r.Execution is null or OperationExecutionState.NotDispatched or OperationExecutionState.Started or OperationExecutionState.Partial or OperationExecutionState.Unknown) &&
            (r.Retry is null or OperationRetryDisposition.Safe or OperationRetryDisposition.AfterCorrection or OperationRetryDisposition.ReconcileFirst or OperationRetryDisposition.NotSupported) &&
            r.OmittedMetadata is not null && r.OmittedMetadata.Count <= 4 && r.OmittedMetadata.Distinct(StringComparer.Ordinal).Count() == r.OmittedMetadata.Count &&
            r.OmittedMetadata.All(value => value is "operation" or "error" or "execution" or "retry") && IsSha256(p.CurrentReceiptSha256) &&
            p.Pruned == (p.SourceState == "pruned") && (!p.Discarded || p.Pruned) && p.DetailAvailability == (p.Pruned ? "not_retained" : "not_exported") &&
            (p.OriginalReceiptSha256 is null ? p.OriginalDigestProvenance == "not_available" : p.Pruned && IsSha256(p.OriginalReceiptSha256) && p.OriginalDigestProvenance == "stored_preprune_marker");
    }

    private static bool SafeLabel(string value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static string CanonicalJson(JobEvidenceProjectionV1 p)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.Default }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", p.Schema); writer.WriteString("sourceState", p.SourceState);
            writer.WriteStartObject("source"); writer.WriteString("kind", p.Source.Kind); writer.WriteString("incarnation", p.Source.Incarnation);
            writer.WriteString("identityEstablishedUtc", p.Source.IdentityEstablishedUtc); writer.WriteString("provenance", p.Source.Provenance); writer.WriteEndObject();
            writer.WriteString("requestedJid", p.RequestedJid);
            if (p.Receipt is not { } r) writer.WriteNull("receipt");
            else
            {
                writer.WriteStartObject("receipt"); writer.WriteString("jid", r.Jid); writer.WriteString("rid", r.Rid); writer.WriteString("sequence", r.Sequence);
                writer.WriteString("updatedUtc", r.UpdatedUtc); writer.WriteBoolean("ok", r.Ok); writer.WriteString("state", r.State);
                writer.WriteString("operation", r.Operation); writer.WriteString("errorCode", r.ErrorCode); writer.WriteBoolean("partial", r.Partial);
                writer.WriteString("outcomeUncertainty", r.OutcomeUncertainty);
                writer.WriteString("execution", r.Execution); writer.WriteString("retry", r.Retry); writer.WriteStartArray("omittedMetadata");
                foreach (var omitted in r.OmittedMetadata.Order(StringComparer.Ordinal)) writer.WriteStringValue(omitted);
                writer.WriteEndArray(); writer.WriteEndObject();
            }
            writer.WriteString("observedUtc", p.ObservedUtc); writer.WriteBoolean("pruned", p.Pruned); writer.WriteBoolean("discarded", p.Discarded);
            writer.WriteString("detailAvailability", p.DetailAvailability); writer.WriteString("currentReceiptSha256", p.CurrentReceiptSha256);
            writer.WriteString("originalReceiptSha256", p.OriginalReceiptSha256); writer.WriteString("originalDigestProvenance", p.OriginalDigestProvenance);
            writer.WriteString("retention", p.Retention); writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
