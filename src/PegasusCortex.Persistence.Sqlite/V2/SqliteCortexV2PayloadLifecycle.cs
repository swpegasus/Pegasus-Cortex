using System.Text.Json;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;

namespace Pegasus.Cortex.Persistence.Sqlite.V2;

internal sealed record SqliteCortexPayloadLifecycle(bool Archived, DateTimeOffset? ArchivedAtUtc,
    DateTimeOffset UpdatedAtUtc, IReadOnlyList<CortexRecordCoordinateV2> References,
    IReadOnlyList<CortexRecordCoordinateV2> MetadataReferences);

public sealed partial class SqliteCortexV2OperationalStore
{
    // Only typed coordinates create references. Opaque source/receipt strings
    // and bodies are never interpreted. Baselines require retained metadata,
    // while workflow/evidence references preserve their payload semantics.
    internal static SqliteCortexPayloadLifecycle ReadPayloadLifecycle(string ns, string kind, string attributes)
    {
        using var document = JsonDocument.Parse(attributes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Select(p => p.Name)
            .Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count()) throw InvalidLifecycle();
        static bool Utc(DateTimeOffset value) => value.Offset == TimeSpan.Zero;
        static bool Identifier(string? value) => value is { Length: > 0 and <= CortexV2Limits.MaximumIdentifierCharacters } &&
            char.IsAsciiLetterOrDigit(value[0]) && value.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
        if (!Identifier(ns)) throw InvalidLifecycle();
        CortexRecordCoordinateV2 Logical(CortexRecordTypeV2 type, string id) => new(ns, type, id, Revision: null);
        CortexRecordCoordinateV2 Exact(CortexRecordCoordinateV2 reference)
        {
            CortexTaskWorkflowPolicyV2.RequireExactTask(reference, ns);
            return reference;
        }
        if (kind == TaskKind)
        {
            if (new[] { "status", "dependencies", "createdAtUtc", "updatedAtUtc", "provenance" }.Any(name => !root.TryGetProperty(name, out _))) throw InvalidLifecycle();
            var value = ParseTaskMetadata(attributes);
            if (!Enum.IsDefined(value.Status) || value.Provenance is null ||
                value.Dependencies is null || value.Dependencies.Count > CortexV2Limits.MaximumDependencies ||
                value.Dependencies.Any(id => !Identifier(id)) || !Utc(value.UpdatedAtUtc) ||
                !Utc(value.CreatedAtUtc) || value.ArchivedAtUtc is { } archived && !Utc(archived) ||
                !root.EnumerateObject().All(p => p.Name is "status" or "assignee" or "claimedBy" or
                    "dependencies" or "blockedReason" or "createdAtUtc" or "updatedAtUtc" or "completedAtUtc" or
                    "archivedAtUtc" or "provenance" or "checkpoint" or "evidence" or "handoff" or "phaseId" or "checkpointSubject" or "workflow")) throw InvalidLifecycle();
            var isArchived = value.Status == CortexTaskStatusV2.Archived;
            if (isArchived && value.ArchivedAtUtc is null) throw InvalidLifecycle();
            var references = value.Dependencies.Select(id => Logical(CortexRecordTypeV2.Task, id)).ToList();
            if (value.Workflow is { } workflow)
            {
                CortexTaskWorkflowPolicyV2.ValidateStored(workflow);
                references.Add(Logical(CortexRecordTypeV2.Task, workflow.Definition.PlanTaskId));
                if (workflow.Definition.ParentTaskId is { } parent) references.Add(Logical(CortexRecordTypeV2.Task, parent));
                if (workflow.Submission is { } submission)
                {
                    references.Add(Exact(submission.FullTask));
                    references.Add(Exact(submission.SubmittedTask));
                    references.AddRange(submission.Evidence.Select(item => Exact(item.Task)));
                    foreach (var item in submission.Evidence)
                    {
                        CortexJobEvidencePolicyV2.ValidateRetainedCopyReference(item, ns);
                        if (item.RetainedCopy is { } copy)
                            references.Add(copy);
                    }
                }
                if (workflow.Review is { } review) references.Add(Exact(review.Submission));
                if (workflow.AcceptedDependencySubmissions is { } dependencies)
                    references.AddRange(dependencies.Select(Exact));
                // Pinning expresses relevance inside Cortex only. It does not
                // protect a referenced PAO job or claim a durable receipt copy.
                if (workflow.State is not CortexTaskWorkflowStateV2.Accepted ||
                    workflow.Submission?.Evidence.Any(item => item.Pinned) == true)
                    isArchived = false;
            }
            return new(isArchived, isArchived ? value.ArchivedAtUtc : null, value.UpdatedAtUtc,
                references.Distinct().ToArray(), []);
        }
        if (kind == KnowledgeKind)
        {
            if (new[] { "state", "kind", "tier", "createdAtUtc", "updatedAtUtc", "provenance" }.Any(name => !root.TryGetProperty(name, out _))) throw InvalidLifecycle();
            var value = ParseKnowledgeMetadata(attributes);
            if (!Enum.IsDefined(value.State) || !Enum.IsDefined(value.Kind) || !Enum.IsDefined(value.Tier) ||
                value.Provenance is null || !Utc(value.CreatedAtUtc) || !Utc(value.UpdatedAtUtc) ||
                value.ArchivedAtUtc is { } archived && !Utc(archived) ||
                value.SupersededByRecordId is { } id && !Identifier(id) ||
                !root.EnumerateObject().All(p => p.Name is "state" or "kind" or "tier" or "provenance" or
                    "supersededByRecordId" or "createdAtUtc" or "updatedAtUtc" or "archivedAtUtc" or "progressBaseline" or "retainedJobEvidence")) throw InvalidLifecycle();
            var isArchived = value.State == CortexKnowledgeStateV2.Archived;
            if (isArchived && value.ArchivedAtUtc is null) throw InvalidLifecycle();
            var references = new List<CortexRecordCoordinateV2>();
            var metadataReferences = new List<CortexRecordCoordinateV2>();
            if (value.SupersededByRecordId is { } replacement)
                references.Add(Logical(CortexRecordTypeV2.Knowledge, replacement));
            if (value.ProgressBaseline is { } baseline)
            {
                CortexProgressPolicyV2.ValidateStored(baseline, ns);
                metadataReferences.Add(Exact(baseline.AnchorPlan));
                metadataReferences.AddRange(baseline.Tasks.Select(item =>
                    new CortexRecordCoordinateV2(ns, CortexRecordTypeV2.Task, item.TaskId, item.Revision)));
                // A marker is an immutable active evidence owner, including when
                // malformed imported state claims it was archived.
                isArchived = false;
            }
            if (value.RetainedJobEvidence is { } evidence)
            {
                CortexJobEvidencePolicyV2.ValidateStored(evidence, ns, evidence.EvidenceId);
                var lifecycleProvenance = evidence.Release ?? evidence.Acquisition;
                if (value.ProgressBaseline is not null || value.SupersededByRecordId is not null ||
                    value.Kind != CortexKnowledgeKindV2.Observation || value.Tier != CortexKnowledgeTierV2.Explicit ||
                    value.CreatedAtUtc != evidence.CapturedAtUtc || value.Provenance != lifecycleProvenance ||
                    value.UpdatedAtUtc != lifecycleProvenance.CapturedAtUtc ||
                    (evidence.Relevant
                        ? value.State != CortexKnowledgeStateV2.Active || value.ArchivedAtUtc is not null
                        : value.State != CortexKnowledgeStateV2.Archived || value.ArchivedAtUtc != lifecycleProvenance.CapturedAtUtc))
                    throw InvalidLifecycle();
                metadataReferences.Add(Exact(evidence.Link.Task));
                // Release retires only this copy's own relevance. Incoming task
                // payload references still protect it through the normal guard.
                isArchived = !evidence.Relevant;
            }
            return new(isArchived, isArchived ? value.ArchivedAtUtc : null, value.UpdatedAtUtc,
                references.Distinct().ToArray(), metadataReferences.Distinct().ToArray());
        }
        throw InvalidLifecycle();
    }

    private static InvalidDataException InvalidLifecycle() => new("payload_lifecycle_metadata_unavailable");
}
