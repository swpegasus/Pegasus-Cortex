using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Pegasus.AgentOps.Engine;
using Pegasus.AgentOps.Protocol;
using Pegasus.Cortex.Product;

namespace Pegasus.AgentOps.Tray;

internal sealed record CortexResidentApplicationControlSelection(string Action, string ScopeId,
    string RequestSha256, long ExpectedRevision, string Level);
internal sealed record CortexResidentApplicationControlResult(bool Confirmed, string? Error = null);

/// <summary>Fixed installed-Host approval route for the separate resident application grant.</summary>
internal static class CortexResidentApplicationControl
{
    internal static CortexResidentApplicationStore? Read()
    {
        var context = RequireContext(high: false);
        return CortexResidentApplications.ReadForInstallRoot(context.Layout.InstallRoot);
    }

    internal static CortexResidentApplicationControlSelection ParseArguments(string action, string scopeId,
        string requestSha256, string expectedRevision, string level)
    {
        if (!ResidentApplicationAuthorizationProtocol.IsId(scopeId) ||
            !long.TryParse(expectedRevision, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            revision < 0 || revision == long.MaxValue || expectedRevision != revision.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("Invalid resident application control selection.");
        if (action == "approve")
        {
            if (!ResidentApplicationAuthorizationProtocol.IsHash(requestSha256) || level is not ("ordinary" or "full"))
                throw new InvalidDataException("Invalid resident application approval selection.");
        }
        else if (action is "revoke-full" or "revoke-all")
        {
            if (requestSha256 != "-" || revision < 1 || level != (action == "revoke-full" ? "ordinary" : "disabled"))
                throw new InvalidDataException("Invalid resident application revocation selection.");
        }
        else throw new InvalidDataException("Unknown resident application control action.");
        return new(action, scopeId, requestSha256, revision, level);
    }

    internal static string[] Arguments(CortexResidentApplicationControlSelection selection) =>
        [ResidentApplicationAuthorizationProtocol.ApprovalHelperSelector, selection.Action, selection.ScopeId,
            selection.RequestSha256, selection.ExpectedRevision.ToString(CultureInfo.InvariantCulture), selection.Level];

    internal static int RunElevated(string action, string scopeId, string requestSha256,
        string expectedRevision, string level)
    {
        try
        {
            var selection = ParseArguments(action, scopeId, requestSha256, expectedRevision, level);
            var context = RequireContext(high: true);
            if (selection.Action == "approve") Approve(context, selection);
            else
            {
                // An old installation is not needed to revoke its public grant.
                // The protected record and current Cortex owner remain mandatory.
                _ = RequireCurrentGrant(context, selection.ScopeId, selection.ExpectedRevision);
                CortexResidentApplications.RevokeForInstallRoot(context.Layout.InstallRoot, selection.ScopeId,
                    selection.ExpectedRevision, selection.Action == "revoke-full");
            }
            return 0;
        }
        catch (UnauthorizedAccessException) { return 12; }
        catch (Exception error) when (Expected(error)) { return 8; }
    }

    internal static async Task<CortexResidentApplicationControlResult> RevokeAsync(string scopeId,
        long expectedRevision, bool fullControlOnly, CancellationToken cancellationToken)
    {
        try
        {
            var selection = ParseArguments(fullControlOnly ? "revoke-full" : "revoke-all", scopeId, "-",
                expectedRevision.ToString(CultureInfo.InvariantCulture), fullControlOnly ? "ordinary" : "disabled");
            var context = RequireContext(high: false);
            var before = RequireCurrentGrant(context, selection.ScopeId, selection.ExpectedRevision);
            var result = await ExecuteAsync(context.Host, selection, cancellationToken).ConfigureAwait(false);
            if (!result.Confirmed) return result;
            var saved = CortexResidentApplications.ReadForInstallRoot(context.Layout.InstallRoot)?.Applications
                .SingleOrDefault(item => item.Request.ScopeId == selection.ScopeId);
            return saved is not null && saved.Request == before.Request &&
                saved.CredentialGeneration == before.CredentialGeneration &&
                saved.Revision == checked(before.Revision + 1) && !saved.FullControl &&
                saved.Enabled == (fullControlOnly && before.Enabled)
                ? new(true)
                : new(false, "The resident application change could not be confirmed. Refresh before another action.");
        }
        catch (OperationCanceledException)
        { return new(false, "Cancelled before the Windows approval helper started."); }
        catch (Exception error) when (Expected(error))
        { return new(false, "Resident application change was not confirmed: " + error.GetType().Name + ". Refresh before another action."); }
    }

    private static void Approve(OwnerContext context, CortexResidentApplicationControlSelection selection)
    {
        var pending = new ResidentApplicationPendingRequests(context.Layout).Read(selection.ScopeId) ??
            throw new InvalidDataException("The resident application request is unavailable.");
        var request = CortexResidentApplications.Validate(pending.Request);
        if (request.ScopeId != selection.ScopeId || pending.Sha256 != selection.RequestSha256 ||
            request.OwnerSid != context.Owner.Sid)
            throw new UnauthorizedAccessException("The resident application request changed.");
        var probe = new WindowsResidentApplicationIdentityProbe();
        var binding = probe.ReadEnrollment() ?? throw new UnauthorizedAccessException("Resident enrollment is unavailable.");
        binding.Validate();
        if (binding.OwnerSid != context.Owner.Sid || binding.OwnerSid != request.OwnerSid ||
            binding.BindingId != request.BindingId || !SamePath(binding.WorkerExecutable, request.WorkerExecutable))
            throw new UnauthorizedAccessException("Resident enrollment does not match the request.");
        probe.RequireProtectedExecutable(binding.WorkerExecutable);
        var publisher = AuthenticodePublisher.ReadTrustedPublisher(binding.WorkerExecutable);
        RequirePublisher(request.PublisherThumbprint, publisher);
        RequirePublisher(context.PublisherThumbprint, publisher);
        // Recheck the protected anchors after collecting the signed-image proof.
        // Neither request text nor a stale public scope can substitute another owner.
        if (probe.ReadEnrollment() != binding || !SamePath(probe.ReadRegisteredCortexHostExecutable(), context.Host))
            throw new UnauthorizedAccessException("Resident enrollment changed during approval.");
        CortexResidentApplications.ApproveForInstallRoot(context.Layout.InstallRoot, request,
            selection.Level == "full", selection.ExpectedRevision);
    }

    private static CortexResidentApplicationGrant RequireCurrentGrant(OwnerContext context, string scopeId, long revision)
    {
        var grant = CortexResidentApplications.ReadForInstallRoot(context.Layout.InstallRoot)?.Applications
            .SingleOrDefault(item => item.Request.ScopeId == scopeId) ??
            throw new InvalidDataException("The resident application is not registered.");
        if (grant.Request.OwnerSid != context.Owner.Sid || grant.Revision != revision)
            throw new UnauthorizedAccessException("The resident application owner or approval changed. Refresh.");
        return grant;
    }

    private static OwnerContext RequireContext(bool high)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident approval requires Windows.");
        var owner = LocalIdentity.Current();
        if (!CortexCerebralResidentBinding.IsOrdinaryOwnerSid(owner.Sid) || owner.Session <= 0 || owner.Elevated != high)
            throw new UnauthorizedAccessException("Resident approval requires the same signed-in Windows owner.");
        var installed = CortexMcpSettingsControl.ResolveInstalledHost();
        var layout = CortexProductLayout.ResolveCurrent();
        if (layout.OwnerSid != owner.Sid || !SamePath(layout.InstallRoot, installed.Root) ||
            !SamePath(owner.ApplicationPath, installed.Host) ||
            !SamePath(CortexCerebralResidentEnrollment.ReadRegisteredCortexHostExecutable(), installed.Host))
            throw new UnauthorizedAccessException("Resident approval requires the registered installed Cortex Host.");
        if (high && CortexOwnerElevation.HighIdentity(owner, owner,
                WindowsOwnerAdminLauncher.CaptureElevatedPeerIdentity) is null)
            throw new UnauthorizedAccessException("Resident approval requires the actual elevated owner token.");
        layout.RequireExecutionPathsWithinInstallRoot();
        // ResolveInstalledHost already enforces protected code and ancestors.
        // Read no private service state and never create a fallback binding.
        return new(layout, owner, installed.Host, AuthenticodePublisher.ReadTrustedPublisher(installed.Host));
    }

    private static async Task<CortexResidentApplicationControlResult> ExecuteAsync(string host,
        CortexResidentApplicationControlSelection selection, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(host)!
        };
        foreach (var argument in Arguments(selection)) start.ArgumentList.Add(argument);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var process = Process.Start(start);
            if (process is null) return new(false, "The Windows approval helper did not start.");
            // Cancellation or UI disposal cannot retract a delivered UAC action.
            // Keep this original child until exit; never kill, detach or repeat it.
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return process.ExitCode == 0 ? new(true) :
                new(false, "Resident application change was not confirmed (helper exit " + process.ExitCode + "). Refresh.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { return new(false, "Windows approval was cancelled. Refresh before choosing another action."); }
    }

    private static bool SamePath(string? first, string second) =>
        first is not null && StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private static void RequirePublisher(string expected, string actual)
    {
        if (expected.Length != 40 || actual.Length != 40 ||
            expected.Any(c => !char.IsAsciiHexDigit(c)) || actual.Any(c => !char.IsAsciiHexDigit(c)) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)))
            throw new UnauthorizedAccessException("The resident application's publisher does not match.");
    }

    private static bool Expected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or Win32Exception or NotSupportedException or System.Text.Json.JsonException or
        CryptographicException or OverflowException or AgentOpsException or System.Security.SecurityException;

    private sealed record OwnerContext(CortexProductLayout Layout, LocalPeer Owner, string Host, string PublisherThumbprint);
}
