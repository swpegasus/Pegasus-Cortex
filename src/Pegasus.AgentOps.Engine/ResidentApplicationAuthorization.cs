using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Pegasus.AgentOps.Protocol;
using Pegasus.Cortex.Product;
using Wire = Pegasus.AgentOps.Protocol.ResidentApplicationAuthorizationProtocol;

namespace Pegasus.AgentOps.Engine;

internal sealed record ResidentApplicationHandshakeOutcome(ResidentApplicationAuthorizationResult Result,
    ResidentApplicationAuthorizedSession? Session = null);

/// <summary>Handshake policy over already-verified peer evidence. Injectable storage callbacks are fixture seams, not public enrollment routes.</summary>
internal sealed class ResidentApplicationAuthorizationCoordinator(
    ResidentApplicationPeerEvidence peer,
    Func<CortexResidentApplicationStore?> readStore,
    Func<string, (CortexResidentApplicationRequest Request, string Sha256)?> readPending,
    Func<CortexResidentApplicationRequest, long, ResidentApplicationApprovalReference> retainPending,
    UserHostAdmission admission,
    Func<OperationRequest, CancellationToken, Task<OperationReceipt>> execute)
{
    internal ResidentApplicationHandshakeOutcome Apply(ResidentApplicationAuthorizationRequest request)
    {
        try
        {
            if (request.Version != Wire.Version || request.ApplicationId != Wire.ApplicationId || request.Mode != Wire.Mode ||
                request.Action is not ("status" or "enroll" or "connect") || !Wire.IsBindingId(request.BindingId) ||
                request.ScopeId is not null && !Wire.IsId(request.ScopeId) || request.Action != "status" && request.ScopeId is null)
                return Fail(Wire.Invalid);
            using var entered = admission.TryEnter();
            if (entered is null) return Fail(Wire.Busy);
            peer.RequireCurrent();
            if (request.BindingId != peer.Binding.BindingId) return Fail(Wire.Authentication);
            var store = readStore();
            if (store is not null) CortexResidentApplications.Validate(store);
            var grant = store?.Applications.SingleOrDefault(item => item.Request.ScopeId == request.ScopeId);
            if (grant is not null && !MatchesPeer(grant.Request, peer)) return Fail(Wire.Authentication);
            if (request.Action == "status")
            {
                if (request.Credential is not null || request.CredentialSha256 is not null) return Fail(Wire.Invalid);
                if (request.ScopeId is null) return new(Result(true, "absent"));
                if (grant is not null) return new(GrantResult(grant, ok: true));
                var pending = readPending(request.ScopeId);
                if (pending is null) return new(Result(true, "absent", scope: request.ScopeId));
                if (!MatchesPeer(pending.Value.Request, peer)) return Fail(Wire.Authentication);
                return new(Result(true, "pending", scope: request.ScopeId, approval: Approval(pending.Value, 0)));
            }
            if (request.Action == "enroll")
            {
                if (!Wire.IsHash(request.CredentialSha256) || request.Credential is not null) return Fail(Wire.Invalid);
                var enrollment = CortexResidentApplications.Validate(new CortexResidentApplicationRequest(
                    CortexResidentApplications.Version, Wire.ApplicationId, Wire.Mode, peer.Binding.BindingId,
                    peer.OwnerSid, peer.Binding.WorkerExecutable, peer.PublisherThumbprint.ToUpperInvariant(), request.ScopeId!, request.CredentialSha256!));
                if (grant is not null && grant.Request != enrollment) return Fail(Wire.ScopeChanged);
                if (store?.Applications.Any(item => item.Request.ScopeId != enrollment.ScopeId &&
                    (item.Request.CredentialSha256 == enrollment.CredentialSha256 || item.Enabled &&
                        (item.Request.OwnerSid == enrollment.OwnerSid || item.Request.BindingId == enrollment.BindingId))) == true)
                    return Fail(Wire.ScopeChanged);
                // This is the only handshake action that can create a pending public file.
                peer.RequireCurrent();
                var approval = retainPending(enrollment, grant?.Revision ?? 0);
                if (grant is { Enabled: true }) return new(GrantResult(grant, ok: true, approval: approval));
                return new(Result(true, "pending", scope: enrollment.ScopeId, approval: approval));
            }
            if (request.CredentialSha256 is not null || !Wire.TryDecodeCredential(request.Credential, out var secret)) return Fail(Wire.Invalid);
            try
            {
                if (grant is null)
                {
                    var pending = readPending(request.ScopeId!);
                    if (pending is null) return new(Result(false, "absent", Wire.Authentication, request.ScopeId));
                    if (!MatchesPeer(pending.Value.Request, peer) || !MatchesDigest(pending.Value.Request, secret)) return Fail(Wire.Authentication);
                    return new(Result(false, "pending", Wire.ApprovalRequired, request.ScopeId, approval: Approval(pending.Value, 0)));
                }
                if (!MatchesDigest(grant.Request, secret)) return Fail(Wire.Authentication);
                if (!grant.Enabled) return new(GrantResult(grant, ok: false, error: Wire.Revoked));
                var authority = CortexResidentApplications.Authenticate(store, request.ScopeId!, secret);
                if (authority is null) return Fail(Wire.Authentication);
                // Only the public immutable enrollment pin and generation survive the handshake.
                var session = new ResidentApplicationAuthorizedSession(peer, grant.Request, authority.Authority, authority.CredentialGeneration,
                    readStore, admission, execute);
                return new(GrantResult(grant, ok: true), session);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        catch (AgentOpsException) { return Fail(Wire.Authentication); }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or JsonException or System.Security.SecurityException)
        { return Fail(Wire.Unavailable); }
    }

    private ResidentApplicationHandshakeOutcome Fail(string error) => new(Result(false, "unavailable", error));
    private ResidentApplicationAuthorizationResult Result(bool ok, string state, string? error = null, string? scope = null,
        string? generation = null, long? revision = null, bool ordinary = false, bool full = false,
        ResidentApplicationApprovalReference? approval = null) => new(Wire.Version, ok, state, error,
            Wire.ApplicationId, Wire.Mode, peer.Binding.BindingId, scope, generation, revision, ordinary, full, approval);

    private ResidentApplicationAuthorizationResult GrantResult(CortexResidentApplicationGrant grant, bool ok,
        ResidentApplicationApprovalReference? approval = null, string? error = null) =>
        Result(ok, grant.Enabled ? "active" : "revoked", error, grant.Request.ScopeId, grant.CredentialGeneration,
            grant.Revision, grant.Enabled, grant.Enabled && grant.FullControl, approval);

    private static ResidentApplicationApprovalReference Approval((CortexResidentApplicationRequest Request, string Sha256) pending,
        long revision) => new(pending.Request.ScopeId, pending.Sha256, revision);

    internal static bool MatchesPeer(CortexResidentApplicationRequest request, ResidentApplicationPeerEvidence evidence) =>
        request.ApplicationId == Wire.ApplicationId && request.Mode == Wire.Mode && request.OwnerSid == evidence.OwnerSid &&
        request.BindingId == evidence.Binding.BindingId && request.WorkerExecutable == evidence.Binding.WorkerExecutable &&
        StringComparer.OrdinalIgnoreCase.Equals(request.PublisherThumbprint, evidence.PublisherThumbprint);

    private static bool MatchesDigest(CortexResidentApplicationRequest request, ReadOnlySpan<byte> secret)
    {
        Span<byte> digest = stackalloc byte[32];
        var expected = Convert.FromHexString(request.CredentialSha256);
        try { SHA256.HashData(secret, digest); return CryptographicOperations.FixedTimeEquals(digest, expected); }
        finally { CryptographicOperations.ZeroMemory(digest); CryptographicOperations.ZeroMemory(expected); }
    }
}

/// <summary>One authenticated generation. Every new admission refreshes the revision; no credential, replay or reconnect is retained.</summary>
internal sealed class ResidentApplicationAuthorizedSession(ResidentApplicationPeerEvidence peer,
    CortexResidentApplicationRequest enrollment, string authorityId, string generation, Func<CortexResidentApplicationStore?> readStore,
    UserHostAdmission admission, Func<OperationRequest, CancellationToken, Task<OperationReceipt>> execute)
{
    internal async Task<OperationReceipt> DispatchAsync(OperationRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AdmitRequest(request)) return Failure(request, Wire.Invalid);
        using var entered = admission.TryEnter();
        if (entered is null) return Failure(request, Wire.Busy);
        CortexResidentApplicationAuthority authority;
        try
        {
            peer.RequireCurrent();
            var store = readStore();
            if (store is null) return Failure(request, Wire.Authentication);
            CortexResidentApplications.Validate(store);
            var grant = store.Applications.SingleOrDefault(item => item.Request.ScopeId == enrollment.ScopeId);
            if (store.Authority != authorityId || grant is not { Enabled: true } || grant.Request != enrollment || grant.CredentialGeneration != generation ||
                !ResidentApplicationAuthorizationCoordinator.MatchesPeer(grant.Request, peer)) return Failure(request, Wire.Revoked);
            if (request.System && !grant.FullControl) return Failure(request, Wire.ApprovalRequired);
            authority = new(store.Authority, enrollment.ScopeId, generation, grant.Revision, enrollment.OwnerSid, enrollment.BindingId);
            if (CortexResidentApplications.Find(store, authority, requireFull: request.System) is null) return Failure(request, Wire.Authentication);
        }
        catch (Exception error) when (error is AgentOpsException or ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or JsonException or System.Security.SecurityException)
        { return Failure(request, Wire.Unavailable); }
        // Root's normal engine owns User/System routing and rechecks authority at effect admission.
        // A later revoke never cancels or replays this already-admitted callback.
        return await execute(request with { ApplicationAuthority = authority }, token).ConfigureAwait(false);
    }

    internal static bool AdmitRequest(OperationRequest request) => request is not null &&
        request.Op is { Length: > 0 and <= 96 } && !request.Op.Any(char.IsControl) && !request.Op.StartsWith('_') &&
        request.Op is not ("root" or "queue" or "application_access") &&
        !request.Op.StartsWith("root_", StringComparison.Ordinal) && !request.Op.StartsWith("queue_", StringComparison.Ordinal) &&
        !request.Op.StartsWith("application_access", StringComparison.Ordinal) && request.Arg is not null &&
        request.ConnectionAuthority is null && request.ApplicationAuthority is null && request.Root is null && request.PathRoots is null &&
        !request.Arg.Keys.Any(key => key is null || key.StartsWith('_') || key.Equals("root", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("root_code", StringComparison.OrdinalIgnoreCase) || key.StartsWith("credential", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("private", StringComparison.OrdinalIgnoreCase) || key.Contains("authority", StringComparison.OrdinalIgnoreCase));

    private static OperationReceipt Failure(OperationRequest request, string error) => new(false, Guid.NewGuid().ToString("N"),
        request.Rid ?? Guid.NewGuid().ToString("N"), "failed", request.Op is { Length: > 0 and <= 96 } ? request.Op : "resident_application", error);
}

/// <summary>Owner-lifetime private endpoint. No service, provider or database is started here.</summary>
[SupportedOSPlatform("windows")]
internal static class ResidentApplicationAuthorizationHost
{
    internal static Task RunAsync(CortexProductLayout layout, LocalPeer actualOwner, UserHostAdmission admission,
        Func<OperationRequest, CancellationToken, Task<OperationReceipt>> execute, CancellationToken token,
        IResidentApplicationPeerVerifier? verifier = null)
    {
        if (layout.OwnerSid != actualOwner.Sid || actualOwner.Session <= 0 || actualOwner.Elevated)
            throw new AgentOpsException(Wire.Authentication);
        var pending = new ResidentApplicationPendingRequests(layout);
        return RunPipeAsync(CortexProductIdentity.UserApplicationAuthorizationPipe(actualOwner.Session), actualOwner, admission,
            execute, verifier ?? new WindowsResidentApplicationPeerVerifier(),
            () => CortexResidentApplications.ReadForInstallRoot(layout.InstallRoot), pending.Read, pending.Retain, token);
    }

    // The transport loop accepts an injected proof and public store for isolated
    // owned-pipe fixtures. Production supplies only the fixed choices above.
    internal static async Task RunPipeAsync(string pipeName, LocalPeer actualOwner, UserHostAdmission admission,
        Func<OperationRequest, CancellationToken, Task<OperationReceipt>> execute, IResidentApplicationPeerVerifier verifier,
        Func<CortexResidentApplicationStore?> readStore,
        Func<string, (CortexResidentApplicationRequest Request, string Sha256)?> readPending,
        Func<CortexResidentApplicationRequest, long, ResidentApplicationApprovalReference> retainPending,
        CancellationToken token)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var slots = new SemaphoreSlim(8, 8);
        var handlers = new HashSet<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await slots.WaitAsync(stopping.Token).ConfigureAwait(false);
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = LocalPipeFactory.Create(pipeName, actualOwner.Sid);
                    await pipe.WaitForConnectionAsync(stopping.Token).ConfigureAwait(false);
                    var owned = pipe; pipe = null;
                    var handler = HandleOwnedAsync(owned);
                    lock (handlers) handlers.Add(handler);
                    _ = handler.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        lock (handlers) handlers.Remove(completed);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                catch { if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false); slots.Release(); throw; }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            stopping.Cancel();
            Task[] active; lock (handlers) active = handlers.ToArray();
            await Task.WhenAll(active).ConfigureAwait(false);
        }

        // A handler is not complete until its capacity slot has been returned;
        // shutdown awaits these tasks before disposing the semaphore.
        async Task HandleOwnedAsync(NamedPipeServerStream pipe)
        {
            try { await HandleAsync(pipe).ConfigureAwait(false); }
            finally { slots.Release(); }
        }

        async Task HandleAsync(NamedPipeServerStream pipe)
        {
            await using (pipe)
            {
                ResidentApplicationPeerEvidence? peer = null;
                try
                {
                    var handshake = await HandshakeAsync(pipe).ConfigureAwait(false);
                    peer = handshake.Peer;
                    if (handshake.Session is not { } session) return;
                    while (!stopping.IsCancellationRequested && pipe.IsConnected)
                    {
                        var request = await BinaryProtocol.ReadAsync<OperationRequest>(pipe, stopping.Token).ConfigureAwait(false);
                        var receipt = await session.DispatchAsync(request, stopping.Token).ConfigureAwait(false);
                        await BinaryProtocol.WriteAsync(pipe, receipt, stopping.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or AgentOpsException or JsonException or
                    ArgumentException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException) { }
                finally { peer?.Dispose(); }
            }
        }

        async Task<(ResidentApplicationPeerEvidence? Peer, ResidentApplicationAuthorizedSession? Session)> HandshakeAsync(NamedPipeServerStream pipe)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            ResidentApplicationPeerEvidence? peer = null;
            var transferred = false;
            var responseStarted = false;
            try
            {
                // RunAsClient requires received data. The client must independently attest this
                // actual server handle before it sends a connect frame containing any credential.
                var first = await BinaryProtocol.ReadAsync<JsonElement>(pipe, deadline.Token, Wire.MaximumHandshakeBytes).ConfigureAwait(false);
                var request = Wire.ParseRequest(first);
                peer = verifier.Verify(pipe, actualOwner);
                peer.RequireCurrent();
                var coordinator = new ResidentApplicationAuthorizationCoordinator(peer, readStore, readPending, retainPending, admission, execute);
                var outcome = coordinator.Apply(request);
                deadline.Token.ThrowIfCancellationRequested();
                responseStarted = true;
                await BinaryProtocol.WriteAsync(pipe, outcome.Result, deadline.Token, Wire.MaximumHandshakeBytes).ConfigureAwait(false);
                transferred = true;
                return (peer, outcome.Session);
            }
            catch (Exception error) when (error is AgentOpsException or ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
                CryptographicException or JsonException or System.Security.SecurityException)
            {
                if (responseStarted) throw; // A partial/lost response is never replaced with another outcome.
                var code = error is InvalidDataException or JsonException ? Wire.Invalid : Wire.Authentication;
                var result = new ResidentApplicationAuthorizationResult(Wire.Version, false, "unavailable", code,
                    Wire.ApplicationId, Wire.Mode, peer?.Binding.BindingId, OrdinaryAccess: false, FullControl: false);
                await BinaryProtocol.WriteAsync(pipe, result, deadline.Token, Wire.MaximumHandshakeBytes).ConfigureAwait(false);
                return (null, null);
            }
            finally { if (!transferred) peer?.Dispose(); }
        }
    }
}
