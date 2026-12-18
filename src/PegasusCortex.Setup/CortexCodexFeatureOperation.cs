using System.Security.Principal;
using System.Security.Cryptography;
using Pegasus.Cortex.Product;

namespace Pegasus.Cortex.Setup;

internal sealed record CortexCodexFeatureReceiptV1(
    string Contract,
    int Version,
    string Feature,
    string Action,
    string Disposition,
    bool Installed);

internal sealed record CortexCompleteSetupPreflightReceiptV1(
    string Contract, int Version, bool Ok, string InstallRoot, string ReleaseVersion, string OwnerSid,
    string PackageRoot, string PackageManifestSha256, string CodexHome,
    bool RegistrationUnchanged, bool GuidanceUnchanged,
    string RegistrationOriginalSha256, string RegistrationResultSha256,
    string GuidanceOriginalSha256, string GuidanceResultSha256);

internal static class CortexCodexFeatureOperation
{
    internal static CortexCodexFeatureReceiptV1 Execute(CortexCodexFeatureOptions request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ConnectionId is not null &&
            (request.Feature != CortexCodexFeature.Registration || request.Action != CortexCodexFeatureAction.Install))
            throw new ArgumentException("A connection ID is valid only for registration install.");
        var (package, layout, _) = Admit(request.PackageRoot, request.InstallRoot);

        var options = new CortexInstallPackageOptions(
            package.Root,
            layout.InstallRoot,
            request.CodexAgentsPath,
            CodexHome: request.CodexHome,
            CodexRegisterAction: request.Feature == CortexCodexFeature.Registration ? request.Action : CortexCodexFeatureAction.Keep,
            CodexGuidanceAction: request.Feature == CortexCodexFeature.Guidance ? request.Action : CortexCodexFeatureAction.Keep,
            CodexConnectionId: request.ConnectionId);
        var plan = CortexCodexIntegration.Prepare(options, layout, target =>
            CortexCodexGuidanceInstaller.PrepareFromVerifiedPackage(
                package, CortexProductCatalogV1.ReadExact(package.CatalogPath), target));

        // Product installation is independent of Codex, but a selected Codex
        // feature changes Codex-owned files. Enforce the close requirement at
        // that exact mutation boundary, after every read-only admission check.
        CortexProductInstallLifecycle.PrepareCodexFeatureChange();

        string disposition;
        if (request.Feature == CortexCodexFeature.Registration)
        {
            var receipt = request.Action == CortexCodexFeatureAction.Install
                ? plan.Registration?.Apply()
                : plan.RegistrationRemoval?.Apply();
            if (receipt is null)
                throw new InvalidOperationException("The registration feature did not produce its selected operation.");
            disposition = receipt.Disposition;
            plan = plan with
            {
                Selection = plan.Selection with
                {
                    LegacyPluginDisabled = request.Action == CortexCodexFeatureAction.Install
                        ? receipt.LegacyPluginDisabled
                        : plan.Selection.LegacyPluginDisabled
                }
            };
        }
        else
        {
            var receipt = request.Action == CortexCodexFeatureAction.Install
                ? plan.Guidance?.Apply()
                : plan.GuidanceRemoval?.Apply();
            if (receipt is null)
                throw new InvalidOperationException("The guidance feature did not produce its selected operation.");
            disposition = receipt.Disposition;
        }

        CortexCodexIntegration.WriteSelection(layout, plan.Selection);
        return new(
            "pegasus-cortex-codex-feature",
            1,
            request.Feature.ToString().ToLowerInvariant(),
            request.Action.ToString().ToLowerInvariant(),
            disposition,
            request.Feature == CortexCodexFeature.Registration
                ? plan.Selection.Register
                : plan.Selection.Guidance);
    }

    internal static CortexCompleteSetupPreflightReceiptV1 Preflight(CortexCompleteSetupPreflightOptions request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (package, layout, manifestSha) = Admit(request.PackageRoot, request.InstallRoot);
        var plan = CortexCodexIntegration.Prepare(new(package.Root, layout.InstallRoot, null,
                CodexHome: request.CodexHome,
                CodexRegisterAction: CortexCodexFeatureAction.Install,
                CodexGuidanceAction: CortexCodexFeatureAction.Install,
                CodexConnectionId: request.ConnectionId), layout,
            target => CortexCodexGuidanceInstaller.PrepareFromVerifiedPackage(
                package, CortexProductCatalogV1.ReadExact(package.CatalogPath), target), requireEnabledRegistration: true);
        // This command deliberately never persists a report, target directory,
        // selection, certificate or credential. Both optional writers retain
        // their own readmission, Codex-closed and file-preimage checks.
        CortexProductInstallLifecycle.RequireCodexClosed();
        return DescribePreflight(plan, package.Root, package.ReleaseVersion, manifestSha);
    }

    internal static CortexCompleteSetupPreflightReceiptV1 DescribePreflight(
        CortexCodexIntegrationPlan plan, string packageRoot, string releaseVersion, string manifestSha)
    {
        var registration = plan.Registration?.Update ?? throw new InvalidOperationException("Missing registration preflight.");
        var guidance = plan.Guidance?.Update ?? throw new InvalidOperationException("Missing guidance preflight.");
        return new("pegasus-cortex-complete-setup-preflight", 1, true,
            plan.Selection.InstallRoot, releaseVersion, plan.Selection.OwnerSid, packageRoot, manifestSha,
            plan.Selection.Home ?? throw new InvalidOperationException("Missing selected Codex home."),
            registration.Existed && !registration.Changed, guidance.Existed && !guidance.Changed,
            registration.OriginalSha256, registration.ResultSha256, guidance.OriginalSha256, guidance.ResultSha256);
    }

    private static (CortexVerifiedProductPackageV1 Package, CortexProductLayout Layout, string ManifestSha) Admit(
        string packageRoot, string installRoot)
    {
        var root = CortexCodexFileUpdate.RequireCanonical(packageRoot);
        var manifestPath = CortexCodexFileUpdate.RequireTarget(Path.Combine(root, "package-manifest.json"), "package-manifest.json");
        // Keep the exact manifest bytes stable through signature admission and
        // hashing. A subsequent command still re-verifies the original package.
        using var manifest = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (manifest.Length is <= 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException("The signed package manifest exceeds its bound.");
        var manifestSha = Convert.ToHexStringLower(SHA256.HashData(manifest));
        var package = CortexSignedProductPackageVerifier.Verify(root);
        var ownerSid = WindowsIdentity.GetCurrent().User?.Value ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var layout = CortexProductLayout.ForInstallRoot(CortexCodexFileUpdate.RequireCanonical(installRoot), ownerSid);
        var registered = CortexProductLayout.ResolveCurrent();
        if (!string.Equals(layout.InstallRoot, registered.InstallRoot, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(layout.ActiveCatalogPath))
            throw new InvalidDataException("The selected Codex feature requires the registered Cortex installation.");
        CortexProductStateProvisioner.RequireInstallReceiptBoundary(layout);
        var catalog = CortexProductCatalogV1.ReadExact(layout.ActiveCatalogPath);
        if (!string.Equals(catalog.ReleaseVersion, package.ReleaseVersion, StringComparison.Ordinal))
            throw new InvalidDataException("The selected Codex feature package does not match the installed Cortex release.");
        return (package, layout, manifestSha);
    }
}
