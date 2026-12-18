using Pegasus.AgentOps.Protocol;

namespace Pegasus.AgentOps.Engine;

public sealed partial class AgentOpsEngine
{
    private static bool IsEvidenceExport(OperationRequest request) =>
        request.Op == "job" && request.Arg.GetValueOrDefault("op") == "evidence_export";

    private void InitializeOwnerEvidenceIdentity()
    {
        if (!_directOnly && _userHostAdmission is not null) _ = _store.InitializeOwnerEvidenceIdentity();
    }

    private OperationReceipt ExportJobEvidence(OperationRequest request, string observerJid, string observerRid,
        CancellationToken cancellationToken)
    {
        JobEvidenceExportV1 result;
        if (_directOnly || _userHostAdmission is null || request.Root is not null || request.System || request.Ws is not null ||
            request.Cwd is not null || request.Body is not null || request.PathRoots is { Count: > 0 } || request.Arg.ContainsKey(AuthenticatedFrozenKey))
            result = JobEvidenceExportContract.Unavailable("auth");
        else if (request.Arg.Keys.Any(key => key is not ("op" or "jid" or "expected_rid" or "expected_seq" or "expected_source" or "rid")))
            result = JobEvidenceExportContract.Unavailable("invalid_request");
        else
        {
            var selection = new JobEvidenceExportRequestV1(request.Arg.GetValueOrDefault("jid") ?? "",
                request.Arg.GetValueOrDefault("expected_rid"), request.Arg.GetValueOrDefault("expected_seq"), request.Arg.GetValueOrDefault("expected_source"));
            if (!JobEvidenceExportContract.ValidRequest(selection)) result = JobEvidenceExportContract.Unavailable("invalid_request");
            else
            {
                try
                {
                    RequireCurrentRequestAuthority(request);
                    cancellationToken.ThrowIfCancellationRequested();
                    lock (_admissionGate)
                        result = _stopping ? JobEvidenceExportContract.Unavailable("host_stopping") : _store.ExportEvidence(selection, cancellationToken);
                }
                catch (AgentOpsException) { result = JobEvidenceExportContract.Unavailable("auth"); }
            }
        }
        // This observer is not durable work and must never claim/replay a RID,
        // pump recovery, compact history, or turn missing evidence into success
        // of the original operation. Only this safe DTO crosses the boundary.
        var observed = result.Status is "available" or "missing";
        return new(observed, observerJid, observerRid, observed ? "done" : "failed", JobEvidenceExportContract.PublicOperation,
            observed ? null : "evidence_" + result.Status,
            Data: new Dictionary<string, object?> { ["evidence"] = result });
    }

    // Shared with ordinary receipt execution: an ephemeral export must not skip
    // the current connection/application revocation check merely to avoid RID replay.
    private void RequireCurrentRequestAuthority(OperationRequest req)
    {
        if(req.ConnectionAuthority is not null&&req.ApplicationAuthority is not null)throw new AgentOpsException("mixed_authority");
        if(req.ApplicationAuthority is { } application)
        {
            bool active;
            try{active=_applicationAuthorization?.Invoke(application,req.System)==true;}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or
                System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or InvalidDataException){active=false;}
            if(!active)throw new AgentOpsException("resident_application_revoked");
        }
        if(req.ConnectionAuthority is { } authority)
        {
            bool active;
            try{active=_connectionAuthorization?.Invoke(authority,req.System)==true;}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or
                System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException){active=false;}
            if(!active)throw new AgentOpsException("connection_revoked");
        }
    }
}
