using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Pegasus.Cortex.Setup;
using Pegasus.SetupBootstrap.Shared;

namespace Pegasus.Cortex.SetupBootstrap;

// The internal shared interface carries held custody, never admission itself.
// A cached parent is joined to an actually admitted kit by held byte identity;
// this is not independent attestation of the parent's mapped process image.
internal sealed class CortexQualifiedSetup : IQualifiedBootstrapContext, IDisposable
{
    private readonly NativeHandoff handoff;
    private readonly CortexAdmittedProductLease.CortexAdmittedInstallerLease kit;
    private readonly EmbeddedBootstrapIdentity.HeldStageFiles stageFiles;
    private readonly CortexRetainedInstallerImage parentImage;
    private readonly CortexVerifiedInstallerPackageV1 verified;
    private readonly string manifestSha256;
    internal CortexInstallerRequest Request { get; }
    internal string OriginalCommandLine => handoff.OriginalCommandLine;
    internal string ParentImagePath => handoff.ParentImagePath;
    private readonly object lifetimeGate = new();
    private bool disposed, inUse;

    private CortexQualifiedSetup(NativeHandoff handoff,
        CortexAdmittedProductLease.CortexAdmittedInstallerLease kit,
        EmbeddedBootstrapIdentity.HeldStageFiles stageFiles,
        CortexRetainedInstallerImage parentImage, CortexVerifiedInstallerPackageV1 verified, string manifestSha256,
        CortexInstallerRequest request)
    {
        this.handoff = handoff;
        this.kit = kit;
        this.stageFiles = stageFiles;
        this.parentImage = parentImage;
        this.verified = verified;
        this.manifestSha256 = manifestSha256;
        Request = request;
    }

    internal static CortexQualifiedSetup Open(string[] args)
    {
        var handoff = NativeHandoff.Open(args);
        CortexAdmittedProductLease.CortexAdmittedInstallerLease? kit = null;
        EmbeddedBootstrapIdentity.HeldStageFiles? stageFiles = null;
        CortexRetainedInstallerImage? parentImage = null;
        try
        {
            if (!string.Equals(Path.GetFileName(handoff.ParentImagePath), "PegasusCortexInstaller.exe", StringComparison.Ordinal))
                throw new InvalidDataException("The native parent is not the Cortex installer.");
            var request = CortexInstallerRequest.Parse(handoff.OriginalCommandLine, handoff.ParentImagePath);
            parentImage = CortexRetainedInstallerImage.Open(handoff.ParentImagePath);
            var capturedParent = parentImage;
            bool AdmitCandidate(string root)
            {
                CortexAdmittedProductLease.CortexAdmittedInstallerLease? candidate = null;
                try
                {
                    candidate = CortexAdmittedProductLease.CortexAdmittedInstallerLease.Open(root);
                    var matches = false;
                    candidate.Use((package, _) => {
                        var outer = package.Files.Single(file => file.RelativePath == "PegasusCortexInstaller.exe");
                        matches = capturedParent.Bytes == outer.Bytes && capturedParent.Sha256 == outer.Sha256;
                    });
                    if (!matches) { candidate.Dispose(); return false; }
                    kit = candidate;
                    return true;
                }
                catch (Exception error) when (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
                { candidate?.Dispose(); return false; }
                catch (IOException error) when (error.InnerException is System.ComponentModel.Win32Exception native && native.NativeErrorCode is 2 or 3)
                { candidate?.Dispose(); return false; }
                catch { candidate?.Dispose(); throw; }
            }
            _ = CortexMaintenanceSource.Select(handoff.ParentImagePath, request, AdmitCandidate);
            if (kit is null) throw new InvalidDataException("The installer candidate was not admitted.");
            CortexVerifiedInstallerPackageV1? verified = null;
            EmbeddedBootstrapIdentity? identity = null;
            string? hash = null;
            kit.Use((candidate, _) => {
                var outer = candidate.Files.Single(file => file.RelativePath == "PegasusCortexInstaller.exe");
                if (capturedParent.Bytes != outer.Bytes || capturedParent.Sha256 != outer.Sha256)
                    throw new InvalidDataException("The held parent image differs from the admitted installer row.");
                handoff.RequireStillOwned();
                identity = EmbeddedBootstrapIdentity.ReadResourceData(handoff, handoff.ParentImagePath,
                    candidate.ReleaseVersion, BootstrapProductRole.Cortex);
                using var manifest = File.OpenRead(candidate.ManifestPath);
                hash = Convert.ToHexStringLower(SHA256.HashData(manifest));
                verified = candidate;
            });
            if (verified is null || identity is null || hash is null)
                throw new InvalidDataException("The installer admission did not complete.");
            stageFiles = identity.HoldStageFiles(handoff);
            handoff.RequireStillOwned();
            return new(handoff, kit, stageFiles, parentImage, verified, hash, request);
        }
        catch
        {
            stageFiles?.Dispose();
            kit?.Dispose();
            parentImage?.Dispose();
            handoff.Dispose();
            throw;
        }
    }

    BootstrapProductRole IQualifiedBootstrapContext.Role => BootstrapProductRole.Cortex;
    string IQualifiedBootstrapContext.KitSourceRoot => verified.Root;
    string IQualifiedBootstrapContext.StageRoot => handoff.StagePath;
    string IQualifiedBootstrapContext.InnerInstallerPath => Path.Combine(handoff.StagePath, "inner-installer.exe");
    string IQualifiedBootstrapContext.ManifestSha256 => manifestSha256;
    long IQualifiedBootstrapContext.NativeParentStartFileTime => handoff.ParentStartFileTime;
    void IQualifiedBootstrapContext.RequireStillOwned() => RequireStillOwned();

    void IQualifiedBootstrapContext.WithBorrowedCustodyHandles(Action<SafeHandle> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        UseHeld(() => {
            handoff.RequireStillOwned();
            kit.Use((_, handles) => {
                foreach (var handle in handles) inspect(handle);
                inspect(stageFiles.Managed.SafeFileHandle);
                inspect(stageFiles.Inner.SafeFileHandle);
                inspect(handoff.StageDirectoryHandle);
                handoff.RequireStillOwned();
            });
        });
    }

    private void RequireStillOwned()
    {
        UseHeld(() => {
            handoff.RequireStillOwned();
            kit.Use((_, _) => handoff.RequireStillOwned());
        });
    }

    // The complete synchronous operation stays inside both real custody
    // leases. The server supplies the final live-child check; no caller can
    // supply a certificate or replace the package admission decision.
    internal void InstallTrust(Action requireChild, Action enteringExecutor)
    {
        ArgumentNullException.ThrowIfNull(requireChild);
        ArgumentNullException.ThrowIfNull(enteringExecutor);
        UseHeld(() => {
            kit.Use((candidate, _) => {
                handoff.RequireStillOwned();
                using var product = CortexAdmittedProductLease.Open(candidate.ProductRoot);
                requireChild();
                handoff.RequireStillOwned();
                enteringExecutor();
                CortexMachineTrustExecutor.Execute(true, product);
            });
        });
    }

    private void UseHeld(Action action)
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (inUse) throw new InvalidOperationException("Installer custody callbacks cannot be nested.");
            inUse = true;
            try { action(); }
            finally { inUse = false; }
        }
    }

    public void Dispose()
    {
        lock (lifetimeGate)
        {
            if (disposed) return;
            if (inUse) throw new InvalidOperationException("Installer custody cannot be released from an active callback.");
            disposed = true;
            try { stageFiles.Dispose(); }
            finally { try { kit.Dispose(); } finally { try { parentImage.Dispose(); } finally { handoff.Dispose(); } } }
        }
    }
}
