using System.Diagnostics;
using Pegasus.Cortex.Contracts.V2;
using Pegasus.Cortex.Core.V2;
using Pegasus.Cortex.Core.Knowledge;
using Pegasus.Cortex.Persistence.Sqlite.V2;

namespace Pegasus.Cortex.Geometry.Shadow;

/// <summary>Opt-in authenticated-owner composition hook, not a new public transport.
/// Observations happen after the provider returns; no original transaction is retained.
/// Does not own or dispose the wrapped provider. Ordinary result objects are returned verbatim.</summary>
public sealed class CortexObservedV2Store(ICortexV2Store inner, CortexGeometryShadow? shadow = null) : ICortexV2Store, ICortexKnowledgeSpaceMapper, ICortexJobEvidenceCopyStoreV2, ICortexRetainedEvidenceWorkflowStoreV2
{
    private readonly ICortexV2Store _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    public string CanonicalizeNamespace(string value) =>
        _inner is ICortexKnowledgeSpaceMapper mapper ? mapper.CanonicalizeNamespace(value) : value;
    public IReadOnlyList<string> CanonicalizeNamespaces(IReadOnlyList<string> values) =>
        _inner is ICortexKnowledgeSpaceMapper mapper ? mapper.CanonicalizeNamespaces(values) : values;

    private ValueTask<T> Invoke<T>(object? request, Func<CancellationToken, ValueTask<T>> call, CancellationToken token)
    {
        if (shadow is null || !shadow.Enabled) return call(token);
        return ObservedAsync();
        async ValueTask<T> ObservedAsync()
        {
            var total = Stopwatch.GetTimestamp();
            using var trace = CortexSqliteTraceMeasurement.Begin();
            try
            {
            var start = Stopwatch.GetTimestamp();
            T result;
            try { result = await call(token).ConfigureAwait(false); }
            catch
            {
                shadow.ProviderCompleted(Stopwatch.GetTimestamp() - start, trace, true);
                throw;
            }
            var providerTicks = Stopwatch.GetTimestamp() - start;
            shadow.ProviderCompleted(providerTicks, trace, false);
            var hook = Stopwatch.GetTimestamp();
            try { shadow.Observe(request, result, providerTicks, trace); }
            catch (Exception) { shadow.Failure("shadow-observer-failed"); }
            finally { shadow.ObserverCompleted(Stopwatch.GetTimestamp() - hook); }
            return result;
            }
            finally
            {
                trace.Dispose();
                shadow.Add(CortexShadowMetric.ForegroundCallTicks, Stopwatch.GetTimestamp() - total);
            }
        }
    }

    public ValueTask<CortexStatusV2> StatusAsync(CancellationToken ct) =>
        Invoke(null, _inner.StatusAsync, ct);
    public ValueTask<CortexNamespacesResultV2> ListNamespacesAsync(CortexNamespacesRequestV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.ListNamespacesAsync(r, t), ct);
    public ValueTask<CortexStartResultV2> StartAsync(CortexStartRequestV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.StartAsync(r, t), ct);
    public ValueTask<CortexSearchResultV2> SearchAsync(CortexSearchRequestV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.SearchAsync(r, t), ct);
    public ValueTask<CortexReadResultV2> ReadAsync(CortexReadRequestV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.ReadAsync(r, t), ct);
    public ValueTask<CortexTaskResultV2> ExecuteTaskAsync(CortexTaskCommandV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.ExecuteTaskAsync(r, t), ct);
    public ValueTask<CortexTaskResultV2> RetainJobEvidenceAsync(
        CortexTaskCommandV2 r, ICortexJobEvidenceBoundary boundary, CancellationToken ct) =>
        _inner is ICortexJobEvidenceCopyStoreV2 copyStore
            ? Invoke(r, t => copyStore.RetainJobEvidenceAsync(r, boundary, t), ct)
            : throw new CortexTaskWorkflowExceptionV2("workflow_job_evidence_provider_unsupported", "The wrapped provider cannot retain owner job evidence.");
    public ValueTask<CortexTaskResultV2> SubmitWithRetainedCopiesAsync(CortexTaskCommandV2 r,
        ICortexRetainedProjectionVerifier? verifier, ICortexLocalWriteAdmission? admission, CancellationToken ct) =>
        _inner is ICortexRetainedEvidenceWorkflowStoreV2 store
            ? Invoke(r, t => store.SubmitWithRetainedCopiesAsync(r, verifier, admission, t), ct)
            : r.Submission?.Evidence.Any(item => item.Source == CortexJobEvidencePolicyV2.RetainedCopySource || item.RetainedCopy is not null) == true
                ? throw new CortexTaskWorkflowExceptionV2("workflow_retained_copy_provider_unsupported", "The wrapped provider cannot validate submitted retained copies.")
                : ExecuteTaskAsync(r, ct);
    public ValueTask<CortexTaskResultV2> ReviewAcceptWithRetainedCopiesAsync(CortexTaskCommandV2 r,
        ICortexRetainedProjectionVerifier? verifier, ICortexLocalWriteAdmission? admission, CancellationToken ct) =>
        _inner is ICortexRetainedEvidenceWorkflowStoreV2 store
            ? Invoke(r, t => store.ReviewAcceptWithRetainedCopiesAsync(r, verifier, admission, t), ct)
            : Invoke(r, t => ReviewLegacyAsync(r, t), ct);
    public ValueTask<CortexKnowledgeResultV2> ReleaseJobEvidenceAsync(CortexKnowledgeCommandV2 r,
        ICortexRetainedProjectionVerifier verifier, ICortexLocalWriteAdmission admission, CancellationToken ct) =>
        _inner is ICortexRetainedEvidenceWorkflowStoreV2 store
            ? Invoke(r, t => store.ReleaseJobEvidenceAsync(r, verifier, admission, t), ct)
            : throw new CortexTaskWorkflowExceptionV2("workflow_retained_copy_provider_unsupported", "The wrapped provider cannot release retained evidence relevance.");
    private async ValueTask<CortexTaskResultV2> ReviewLegacyAsync(CortexTaskCommandV2 r, CancellationToken ct)
    {
        var expected = r.ExpectedRevision!.Value;
        CortexTaskV2 RequireTask(CortexReadResultV2 value, long? revision)
        {
            if (value.Record is not CortexTaskV2 task || task.Namespace != r.Namespace || task.TaskId != r.TaskId ||
                value.RecordType != CortexRecordTypeV2.Task || value.RecordId != r.TaskId || task.Revision != value.Revision ||
                value.Revision < 1 || revision is not null && value.Revision != revision || value.RetainedEvidence is not null ||
                !value.EffectiveNamespaces.SequenceEqual([r.Namespace], StringComparer.Ordinal))
                throw new InvalidDataException("The wrapped provider returned no matching typed task revision for legacy review admission.");
            return task;
        }
        var head = await _inner.ReadAsync(new(r.Namespace, CortexRecordTypeV2.Task, r.TaskId!, null), ct).ConfigureAwait(false);
        var target = RequireTask(head, null);
        if (head.Revision < expected)
            return new([r.Namespace], "stale-revision", null, [], null, null);
        // Inspect the immutable expected submission, so a later copy-bearing
        // head cannot hide a legitimate older no-copy replay.
        if (head.Revision > expected)
        {
            var exact = await _inner.ReadAsync(new(r.Namespace, CortexRecordTypeV2.Task, r.TaskId!, expected), ct).ConfigureAwait(false);
            target = RequireTask(exact, expected);
        }
        if (target.Workflow is { } workflow)
            CortexTaskWorkflowPolicyV2.ValidateStored(workflow, r.Namespace, r.TaskId);
        if (target.Workflow?.Submission?.Evidence.Any(item =>
            item.Source == CortexJobEvidencePolicyV2.RetainedCopySource || item.RetainedCopy is not null) == true)
            throw new CortexTaskWorkflowExceptionV2("workflow_retained_copy_provider_unsupported", "The wrapped provider cannot validate retained-copy reviews.");
        return await _inner.ExecuteTaskAsync(r, ct).ConfigureAwait(false);
    }
    public ValueTask<CortexKnowledgeResultV2> ExecuteKnowledgeAsync(CortexKnowledgeCommandV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.ExecuteKnowledgeAsync(r, t), ct);
    public ValueTask<CortexFinishResultV2> FinishAsync(CortexFinishRequestV2 r, CancellationToken ct) =>
        Invoke(r, t => _inner.FinishAsync(r, t), ct);
}
