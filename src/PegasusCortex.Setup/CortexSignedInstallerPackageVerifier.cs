using System.Text.Json;
using Pegasus.Cortex.Product;

namespace Pegasus.Cortex.Setup;

internal sealed record CortexVerifiedInstallerPackageV1(
    string Root, string ReleaseVersion, string EntryPath, string ManifestPath, string SignaturePath,
    string ProductRoot, string ProductManifestSha256, string ProductSignatureSha256,
    IReadOnlyList<CortexVerifiedPackageFileV1> Files);

// The outer coordinator is a distinct signed role. A verified product DTO must
// never be promoted into proof that this enclosing package was admitted.
internal static class CortexSignedInstallerPackageVerifier
{
    private const string PackageSchema = "pegasus.cortex.local-operational-package/1.2";
    private const string SignatureSchema = "pegasus.package-signature/1.0";
    private const string TrustSchema = "pegasus.public-trust-bundle/1.0";
    private const string Role = "product-installer";

    internal static CortexVerifiedInstallerPackageV1 Verify(string packageRoot)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Signed Cortex installer admission requires Windows.");
        var root = CortexSignedProductPackageVerifier.RequireOrdinaryRoot(packageRoot);
        CortexSignedProductPackageVerifier.RejectReparseTree(root);
        CortexSignedProductPackageVerifier.RejectPrivateKeyShapedContent(root);
        var manifestPath = CortexSignedProductPackageVerifier.RequireOrdinaryFile(root, "package-manifest.json");
        var signaturePath = CortexSignedProductPackageVerifier.RequireOrdinaryFile(root, "package-manifest.p7s");
        var trustPath = CortexSignedProductPackageVerifier.RequireOrdinaryFile(root, "trust/trust-bundle.json");
        using var trustDocument = CortexSignedProductPackageVerifier.ReadJson(trustPath, "installer public trust bundle");
        RejectDuplicateProperties(trustDocument.RootElement);
        var trust = trustDocument.RootElement;
        CortexSignedProductPackageVerifier.RequireString(trust, "schema", TrustSchema);
        CortexSignedProductPackageVerifier.RequireString(trust, "channel", CortexProductIdentity.Channel);
        CortexSignedProductPackageVerifier.RequireString(trust, "rootThumbprint", CortexProductIdentity.ProdAlphaRootThumbprint);
        CortexSignedProductPackageVerifier.RequireString(trust, "publisherThumbprint", CortexProductIdentity.ProdAlphaPublisherThumbprint);
        var certificates = CortexSignedProductPackageVerifier.RequiredProperty(trust, "certificates", JsonValueKind.Array);
        if (certificates.ValueKind != JsonValueKind.Array || certificates.GetArrayLength() != 2)
            throw new InvalidDataException("The installer trust bundle must contain the two pinned certificates.");
        using var rootCertificate = CortexSignedProductPackageVerifier.LoadCertificate(root, certificates, "root", "pegasus-prod-alpha-root.cer", CortexProductIdentity.ProdAlphaRootThumbprint);
        using var publisher = CortexSignedProductPackageVerifier.LoadCertificate(root, certificates, "publisher", "pegasus-prod-alpha-publisher.cer", CortexProductIdentity.ProdAlphaPublisherThumbprint);
        CortexSignedProductPackageVerifier.ValidateCertificateIdentities(rootCertificate, publisher);
        var manifestBytes = CortexSignedProductPackageVerifier.ReadMetadataBytes(manifestPath, 4 * 1024 * 1024, "installer manifest");
        CortexSignedProductPackageVerifier.VerifyDetachedCms(manifestBytes,
            CortexSignedProductPackageVerifier.ReadMetadataBytes(signaturePath, 4 * 1024 * 1024, "installer signature"), publisher);
        using var document = CortexSignedProductPackageVerifier.ParseMetadataJson(manifestBytes, "installer manifest");
        RejectDuplicateProperties(document.RootElement);
        var manifest = document.RootElement;
        CortexSignedProductPackageVerifier.RequireString(manifest, "schema", PackageSchema);
        CortexSignedProductPackageVerifier.RequireString(manifest, "role", Role);
        CortexSignedProductPackageVerifier.RequireString(manifest, "channel", CortexProductIdentity.Channel);
        var release = CortexSignedProductPackageVerifier.RequiredString(manifest, "releaseVersion");
        if (!CortexProductIdentity.IsReleaseVersion(release)) throw new InvalidDataException("The installer release is invalid.");
        var signing = CortexSignedProductPackageVerifier.RequiredProperty(manifest, "signing", JsonValueKind.Object);
        CortexSignedProductPackageVerifier.RequireString(signing, "schema", SignatureSchema);
        CortexSignedProductPackageVerifier.RequireString(signing, "channel", CortexProductIdentity.Channel);
        CortexSignedProductPackageVerifier.RequireString(signing, "algorithm", "CMS-SHA256-RSA");
        CortexSignedProductPackageVerifier.RequireString(signing, "signedRole", Role);
        CortexSignedProductPackageVerifier.RequireString(signing, "signedReleaseVersion", release);
        CortexSignedProductPackageVerifier.RequireString(signing, "publisherThumbprint", CortexProductIdentity.ProdAlphaPublisherThumbprint);
        CortexSignedProductPackageVerifier.RequireString(signing, "rootThumbprint", CortexProductIdentity.ProdAlphaRootThumbprint);
        CortexSignedProductPackageVerifier.RequireString(signing, "detachedSignature", "package-manifest.p7s");
        CortexSignedProductPackageVerifier.RequireString(signing, "trustBundleManifest", "trust/trust-bundle.json");
        if (CortexSignedProductPackageVerifier.RequiredSha256(signing, "trustBundleSha256") != CortexSignedProductPackageVerifier.ComputeSha256(trustPath))
            throw new InvalidDataException("The installer trust bundle does not match its signed identity.");
        var identity = CortexSignedProductPackageVerifier.RequiredProperty(manifest, "identity", JsonValueKind.Object);
        CortexSignedProductPackageVerifier.RequireString(identity, "entryPoint", "PegasusCortexInstaller.exe");
        CortexSignedProductPackageVerifier.RequireString(identity, "productVersion", release);
        CortexSignedProductPackageVerifier.RequireString(identity, "companionProductRole", "product");
        var productManifestHash = CortexSignedProductPackageVerifier.RequiredSha256(identity, "companionProductManifestSha256");
        var productSignatureHash = CortexSignedProductPackageVerifier.RequiredSha256(identity, "companionProductSignatureSha256");
        var files = CortexSignedProductPackageVerifier.VerifyInventory(root, CortexSignedProductPackageVerifier.RequiredProperty(manifest, "files", JsonValueKind.Array), publisher);
        if (!files.Any(f => f.RelativePath == "PegasusCortexInstaller.exe") ||
            !files.Any(f => f.RelativePath == "product/package-manifest.json" && f.Sha256 == productManifestHash) ||
            !files.Any(f => f.RelativePath == "product/package-manifest.p7s" && f.Sha256 == productSignatureHash))
            throw new InvalidDataException("The signed installer omits its entry or exact companion metadata.");
        var entryPath = CortexSignedProductPackageVerifier.RequireOrdinaryFile(root, "PegasusCortexInstaller.exe");
        var productRoot = Path.Combine(root, "product");
        var product = CortexSignedProductPackageVerifier.Verify(productRoot);
        if (product.ReleaseVersion != release || CortexSignedProductPackageVerifier.ComputeSha256(product.ManifestPath) != productManifestHash ||
            CortexSignedProductPackageVerifier.ComputeSha256(product.SignaturePath) != productSignatureHash)
            throw new InvalidDataException("The companion product does not match the signed installer identity.");
        return new(root, release, entryPath, manifestPath, signaturePath, productRoot,
            productManifestHash, productSignatureHash, files);
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("A signed installer JSON object has duplicate properties.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
    }
}
