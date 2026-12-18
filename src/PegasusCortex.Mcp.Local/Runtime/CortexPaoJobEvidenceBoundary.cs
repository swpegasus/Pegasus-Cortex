using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pegasus.AgentOps.Protocol;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Mcp.Local.Runtime;

/// <summary>
/// Invocation-local bridge to the same admitted PAO client. It retains only the
/// producer's closed safe projection; no receipt, output or execution authority.
/// </summary>
internal sealed class CortexPaoJobEvidenceBoundary(
    Func<JsonElement, CancellationToken, ValueTask<JsonObject>> callPao,
    Action<CancellationToken> requireCurrent,
    Action<string, string, CancellationToken> requireWriteCurrent) : ICortexJobEvidenceBoundary, ICortexLocalWriteAdmission
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    public async ValueTask<CortexJobEvidenceObservationV2> ReadOwnerExportAsync(
        CortexJobEvidenceSelectorV2 selector, CancellationToken cancellationToken)
    {
        try
        {
            RequireCurrent(cancellationToken);
            var arguments = new JsonObject
            {
                ["op"] = JobEvidenceExportContract.PublicOperation,
                ["jid"] = selector.Jid,
                ["output"] = "structured"
            };
            if (selector.ExpectedRid is not null) arguments["expected_rid"] = selector.ExpectedRid;
            if (selector.ExpectedSequence is not null) arguments["expected_seq"] = selector.ExpectedSequence;
            if (selector.ExpectedSourceIncarnation is not null) arguments["expected_source"] = selector.ExpectedSourceIncarnation;
            // This callback is the same ClientApplication's PAO entry, including
            // registration policy, owner admission and current connection grant.
            var response = await callPao(JsonSerializer.SerializeToElement(arguments), cancellationToken).ConfigureAwait(false);
            if (response["structuredContent"] is not JsonObject body)
                return new("source_unavailable");
            if (body["error"] is JsonObject error)
                return new(error["code"]?.GetValue<string>() switch
                {
                    "host_stopping" => "host_stopping",
                    "client_auth_failed" or "execution_authorization_required" or "connection_revoked" => "auth",
                    _ => "source_unavailable"
                });
            // Bound text before serialization/deserialization. Older raw receipt
            // envelopes and any additional fields cannot become retained evidence.
            if (body.Count is < 2 or > 4 || body.Any(item => item.Key is not
                ("schema" or "status" or "canonicalProjectionJson" or "projectionSha256")) ||
                !Text(body["schema"], 64, out var schema) || !Text(body["status"], 32, out var status) ||
                !OptionalText(body["canonicalProjectionJson"], JobEvidenceExportContract.MaximumUtf8Bytes, out var text) ||
                !OptionalText(body["projectionSha256"], 64, out var sha))
                return new("source_unavailable");
            var observation = Observe(new(schema!, status!, text, sha));
            if (observation.Status is "available" or "missing" && response["isError"]?.GetValue<bool>() != false)
                return new("source_invalid");
            return observation;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (UnauthorizedAccessException) { return new("auth"); }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or JsonException or NotSupportedException)
        { return new("source_unavailable"); }
    }

    public CortexJobEvidenceObservationV2 ValidateRetainedProjection(
        string status, string canonicalProjectionJson, string projectionSha256) =>
        Observe(new(JobEvidenceExportContract.Schema, status, canonicalProjectionJson, projectionSha256));

    public void RequireCurrent(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        requireCurrent(cancellationToken);
    }

    public void RequireWriteCurrent(string namespaceName, string toolName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        requireWriteCurrent(namespaceName, toolName, cancellationToken);
    }

    private static CortexJobEvidenceObservationV2 Observe(JobEvidenceExportV1 export)
    {
        // The shared Protocol validator owns canonical form and ProjectionDigest.
        // Invoke it once here; exact readback takes this pure path with no PAO call.
        if (!JobEvidenceExportContract.Validate(export)) return new("source_invalid");
        if (export.Status is not ("available" or "missing")) return new(export.Status);
        var projection = JsonSerializer.Deserialize<JobEvidenceProjectionV1>(export.CanonicalProjectionJson!, Json)!;
        var receipt = projection.Receipt;
        return new(export.Status, export.CanonicalProjectionJson, export.ProjectionSha256, new(
            projection.Source.Kind, projection.Source.Incarnation, Utc(projection.Source.IdentityEstablishedUtc),
            projection.Source.Provenance, projection.SourceState, projection.RequestedJid, Utc(projection.ObservedUtc),
            projection.Pruned, projection.Discarded, projection.DetailAvailability,
            receipt?.Rid, receipt?.Sequence, receipt is null ? null : Utc(receipt.UpdatedUtc),
            receipt?.Ok, receipt?.State, receipt?.Partial, receipt?.OutcomeUncertainty, receipt?.Execution, receipt?.Retry,
            projection.CurrentReceiptSha256, projection.OriginalReceiptSha256, projection.OriginalDigestProvenance,
            projection.Retention, receipt?.Operation, receipt?.ErrorCode));
    }

    private static DateTimeOffset Utc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static bool Text(JsonNode? node, int maximum, out string? text)
    {
        text = null;
        return node is JsonValue value && value.TryGetValue(out text) && text is { Length: > 0 } && text.Length <= maximum;
    }

    private static bool OptionalText(JsonNode? node, int maximum, out string? text)
    {
        text = null;
        return node is null || Text(node, maximum, out text);
    }
}
