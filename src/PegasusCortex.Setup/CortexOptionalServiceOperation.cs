using System.Security.Principal;
using System.Text.Json;
using Pegasus.Cortex.Product;

namespace Pegasus.Cortex.Setup;

internal sealed record CortexOptionalServiceReceiptV1(
    string Contract, int Version, string ReleaseVersion, string Service,
    bool Created, string Startup, bool StartRequested);

/// <summary>Fixed elevated service installation; ordinary installation is independent.</summary>
internal static class CortexOptionalServiceOperation
{
    internal static CortexOptionalServiceReceiptV1 Install(string installRoot,
        Action<string, string>? progress = null)
    {
        AtStage("optional-service-eligibility", installRoot, () =>
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Optional Cortex service installation requires Windows.");
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Installing the optional Cortex service requires Windows elevation.");
        }, progress);
        var registered = AtStage("optional-service-layout", installRoot, () =>
        {
            var layout = CortexProductLayout.ResolveCurrent();
            var requested = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
            if (!string.Equals(requested, layout.InstallRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Optional service installation requires the registered Cortex product.");
            return layout;
        }, progress);
        var admitted = AtStage("optional-service-package", registered.InstallRoot,
            () => CortexSignedProductPackageVerifier.VerifyInstalledService(registered), progress);
        var existed = AtStage("optional-service-existing", admitted.Executable,
            () => CortexWindowsProductRegistration.HasOwnedOptionalService(registered, admitted.Executable), progress);
        AtStage("optional-service-state", registered.ServiceStateDirectory, () =>
        {
            CortexPrivilegedCodePath.RequireProtectedAncestors(Directory.Exists(registered.ServiceStateDirectory)
                ? registered.ServiceStateDirectory : Path.GetDirectoryName(registered.ServiceStateDirectory)!);
            CortexProductStateProvisioner.EnsureServiceConfiguration(registered);
        }, progress);
        AtStage("optional-service-maintenance", registered.DataRoot,
            () => CortexOptionalMaintenanceDefaults.Ensure(registered, allowFresh: !existed), progress);
        var created = AtStage("optional-service-create", admitted.Executable,
            () => CortexWindowsProductRegistration.InstallOptionalService(registered, admitted.Executable), progress);
        var receipt = new CortexOptionalServiceReceiptV1("pegasus-cortex-optional-service", 1,
            admitted.Catalog.ReleaseVersion, CortexProductIdentity.ServiceName, created,
            created ? "manual" : "preserved", StartRequested: false);
        // A small install receipt is sufficient; no database or runtime startup
        // is involved, and an existing Disabled service is never enabled here.
        AtStage("optional-service-receipt", registered.InstallStateDirectory, () =>
        {
            var destination = Path.Combine(registered.InstallStateDirectory, "optional-service.v1.json");
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, receipt);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }, progress);
        return receipt;
    }

    internal static T AtStage<T>(string stage, string? target, Func<T> action,
        Action<string, string>? progress = null)
    {
        Report(progress, stage, "started");
        try
        {
            var result = action();
            Report(progress, stage, "complete");
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException and not CortexProductInstallStageException and not OutOfMemoryException)
        {
            Report(progress, stage, "failed");
            // Retain the exact native cause. The top-level reporter projects its
            // type/code; wrapping must not turn an SCM failure into generic I/O.
            throw new CortexProductInstallStageException(stage, target, error);
        }
    }

    internal static void AtStage(string stage, string? target, Action action,
        Action<string, string>? progress = null) =>
        AtStage<object?>(stage, target, () => { action(); return null; }, progress);

    private static void Report(Action<string, string>? progress, string stage, string status)
    {
        // Diagnostics are best effort after admission. A full log volume must
        // not replace an already-completed service result or its original error.
        try { progress?.Invoke(stage, status); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }
}
