using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Product;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Setup;

// Authority comes only from Open's actual verifier call under retained named-file
// custody. A public verified-package DTO cannot construct this lease. Directory
// handles prevent replacement, not arbitrary new entries or DLL discovery in a
// writable package root; the lease admits held bytes for the trust operation.
internal sealed class CortexAdmittedProductLease : IDisposable
{
    private const string RootCertificatePath = "trust/pegasus-prod-alpha-root.cer";
    private const string PublisherCertificatePath = "trust/pegasus-prod-alpha-publisher.cer";
    private const int MaximumEntries = 20000;
    private readonly CapturedPackage _capture;

    private CortexAdmittedProductLease(CapturedPackage capture) => _capture = capture;

    // Distinct authority for the signed outer role. Only this fixed factory
    // can create it; an ordinary verified-product DTO is never accepted.
    internal sealed class CortexAdmittedInstallerLease : IDisposable
    {
        private readonly CapturedPackage _capture;
        private CortexAdmittedInstallerLease(CapturedPackage capture) => _capture = capture;
        internal static CortexAdmittedInstallerLease Open(string packageRoot)
        {
            return new(CaptureInstallerAndAdmit(packageRoot, CortexSignedInstallerPackageVerifier.Verify));
        }
        // Borrowed handles are valid only under the synchronous callback lock.
        // Callers may duplicate them into the exact admitted child but must not
        // dispose, retain or use them after this callback.
        internal void Use(Action<CortexVerifiedInstallerPackageV1, IReadOnlyList<SafeHandle>> action) => _capture.UseInstaller(action);
        public void Dispose() => _capture.Dispose();
    }

    internal static CortexAdmittedProductLease Open(string packageRoot)
    {
        // CaptureAndAdmit is private. Only this production factory turns its
        // result into authority, using the real verifier and pinned certificates.
        var capture = CaptureAndAdmit(packageRoot, CortexSignedProductPackageVerifier.Verify);
        try
        {
            capture.Use(_ => {
                using var root = ReadCertificate(capture, RootCertificatePath);
                using var publisher = ReadCertificate(capture, PublisherCertificatePath);
                CortexSignedProductPackageVerifier.ValidateCertificateIdentities(root, publisher);
            });
            return new(capture);
        }
        catch (Exception error) { ReleaseAfterFailure(capture, error); throw; }
    }

    // The lifecycle lock covers the ENTIRE callback, including executor effects.
    // Certificate copies are derived from retained inventory bytes each time and
    // disposed even if the callback fails. The callback is synchronous: it must
    // not retain the copies or queue effects that outlive the callback.
    internal void Use(Action<CortexVerifiedProductPackageV1, X509Certificate2, X509Certificate2> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _capture.Use(package => {
            using var root = ReadCertificate(_capture, RootCertificatePath);
            using var publisher = ReadCertificate(_capture, PublisherCertificatePath);
            action(package, root, publisher);
        });
    }

    public void Dispose() => _capture.Dispose();

    private static X509Certificate2 ReadCertificate(CapturedPackage capture, string relative)
    {
        var certificate = X509CertificateLoader.LoadCertificate(capture.ReadRetainedBytes(relative, 16 * 1024));
        if (!certificate.HasPrivateKey) return certificate;
        certificate.Dispose();
        throw new InvalidDataException("Admitted trust inputs must be public certificates.");
    }

    // This deterministic seam returns custody, never a production lease. The
    // focused fixture invokes it privately with synthetic admission; Open above
    // has no caller-supplied verifier, certificate or trusted-metadata shortcut.
    private static CapturedPackage CaptureAndAdmit(string packageRoot,
        Func<string, CortexVerifiedProductPackageV1> admit)
    {
        ArgumentNullException.ThrowIfNull(admit);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var capture = new CapturedPackage(RequireCanonicalPath(packageRoot, allowVolumeRoot: false));
        try
        {
            capture.RetainTree();
            capture.Bind(admit(capture.Root));
            return capture;
        }
        catch (Exception error) { ReleaseAfterFailure(capture, error); throw; }
    }

    // Like the product fixture seam, this returns only private custody state;
    // the installer lease factory always supplies the real signed verifier.
    private static CapturedPackage CaptureInstallerAndAdmit(string packageRoot,
        Func<string, CortexVerifiedInstallerPackageV1> admit)
    {
        ArgumentNullException.ThrowIfNull(admit);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var capture = new CapturedPackage(RequireCanonicalPath(packageRoot, allowVolumeRoot: false));
        try
        {
            capture.RetainTree();
            capture.BindInstaller(admit(capture.Root));
            return capture;
        }
        catch (Exception error) { ReleaseAfterFailure(capture, error); throw; }
    }

    private static void ReleaseAfterFailure(CapturedPackage capture, Exception original)
    {
        try { capture.Dispose(); }
        catch (Exception cleanup) { throw new AggregateException("Package admission and custody release failed.", original, cleanup); }
    }

    private sealed record RetainedFile(FileStream Stream, long Bytes, string Sha256);

    private sealed class CapturedPackage(string root) : IDisposable
    {
        private readonly object _gate = new();
        private readonly List<IDisposable> _handles = new();
        private readonly Dictionary<string, SafeFileHandle> _directories = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RetainedFile> _files = new(StringComparer.Ordinal);
        private CortexVerifiedProductPackageV1? _package;
        private CortexVerifiedInstallerPackageV1? _installer;
        private bool _disposed, _using;
        internal string Root { get; } = root;

        internal void RetainTree()
        {
            // Retain from the volume down before opening any package member.
            var ancestors = new Stack<string>();
            for (string? path = Root; path is not null; path = Path.GetDirectoryName(path)) ancestors.Push(path);
            while (ancestors.TryPop(out var ancestor)) RetainDirectory(ancestor);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>();
            pending.Enqueue(Root);
            long totalBytes = 0;
            while (pending.TryDequeue(out var directory))
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    RequireCanonicalPath(path, allowVolumeRoot: false);
                    var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
                    if (!names.Add(relative) || names.Count > MaximumEntries)
                        throw new InvalidDataException("The package has a case collision or exceeds its entry bound.");
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("The package contains a redirected entry.");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        RetainDirectory(path);
                        pending.Enqueue(path);
                        continue;
                    }
                    // Reuse the existing precise GENERIC_READ/shareREAD/plain
                    // entry opener; never a MAXIMUM_ALLOWED mutable-root helper.
                    var handle = CortexQuiescentDatabaseSnapshot.OpenRetainedEntry(path, 0x80000000);
                    FileStream stream;
                    try
                    {
                        RequireKind(handle, directory: false);
                        stream = new FileStream(handle, FileAccess.Read);
                    }
                    catch { handle.Dispose(); throw; }
                    _handles.Add(stream);
                    var bytes = stream.Length;
                    totalBytes = checked(totalBytes + bytes);
                    if (totalBytes > 8L * 1024 * 1024 * 1024)
                        throw new InvalidDataException("The package exceeds the retained-byte budget.");
                    var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
                    if (stream.Length != bytes) throw new IOException("A package file changed during capture.");
                    stream.Position = 0;
                    _files.Add(relative, new(stream, bytes, hash));
                }
            }
        }

        private void RetainDirectory(string path)
        {
            if (_directories.ContainsKey(path)) return;
            var handle = OpenDirectory(path);
            _handles.Add(handle);
            _directories.Add(path, handle);
        }

        internal void Bind(CortexVerifiedProductPackageV1 verified)
        {
            ArgumentNullException.ThrowIfNull(verified);
            var frozen = BindInventory(verified.Root, verified.ManifestPath, verified.SignaturePath, verified.Files,
                Path.GetRelativePath(Root, verified.CatalogPath).Replace('\\', '/'));
            _package = verified with { Files = frozen };
        }

        internal void BindInstaller(CortexVerifiedInstallerPackageV1 verified)
        {
            ArgumentNullException.ThrowIfNull(verified);
            if (!string.Equals(verified.EntryPath, Path.Combine(Root, "PegasusCortexInstaller.exe"), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(verified.ProductRoot, Path.Combine(Root, "product"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The verified installer paths do not match retained custody.");
            var frozen = BindInventory(verified.Root, verified.ManifestPath, verified.SignaturePath, verified.Files, "PegasusCortexInstaller.exe");
            _installer = verified with { Files = frozen };
        }

        private IReadOnlyList<CortexVerifiedPackageFileV1> BindInventory(string verifiedRoot, string manifestPath, string signaturePath,
            IReadOnlyList<CortexVerifiedPackageFileV1> files, string requiredRelative)
        {
            if (!string.Equals(verifiedRoot, Root, StringComparison.OrdinalIgnoreCase) ||
                manifestPath != Path.Combine(Root, "package-manifest.json") ||
                signaturePath != Path.Combine(Root, "package-manifest.p7s") ||
                files is null || files.Count is < 1 or > MaximumEntries)
                throw new InvalidDataException("The verified package does not match retained custody.");
            foreach (var metadata in new[] { "package-manifest.json", "package-manifest.p7s" })
                if (!_files.ContainsKey(metadata)) throw new InvalidDataException("Package signature metadata was not retained.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var frozen = new List<CortexVerifiedPackageFileV1>();
            foreach (var item in files)
            {
                if (item is null) throw new InvalidDataException("The verified inventory has a missing row.");
                CortexSignedProductPackageVerifier.RequireImmutableInstallPath(item.RelativePath);
                if (!names.Add(item.RelativePath) || item.RelativePath is "package-manifest.json" or "package-manifest.p7s" ||
                    !_files.TryGetValue(item.RelativePath, out var file) || file.Bytes != item.Bytes || file.Sha256 != item.Sha256)
                    throw new InvalidDataException("The verified inventory differs from retained package bytes.");
                frozen.Add(new(item.RelativePath, item.Bytes, item.Sha256));
            }
            if (frozen.Count != _files.Count - 2 || !names.Contains(requiredRelative))
                throw new InvalidDataException("The verified inventory is not the retained named-file cohort.");
            // Array.AsReadOnly prevents consumers casting IReadOnlyList back to
            // a mutable array and changing the proof supplied to later callbacks.
            return Array.AsReadOnly(frozen.ToArray());
        }

        internal void UseInstaller(Action<CortexVerifiedInstallerPackageV1, IReadOnlyList<SafeHandle>> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_gate)
            {
                RequireAlive();
                if (_using) throw new InvalidOperationException("Package custody callbacks cannot be nested.");
                _using = true;
                try
                {
                    var borrowed = _handles.Select(h => h switch {
                        FileStream file => (SafeHandle)file.SafeFileHandle,
                        SafeFileHandle directory => directory,
                        _ => throw new InvalidOperationException("Unexpected retained handle type.")
                    }).ToArray();
                    action(_installer ?? throw new InvalidOperationException("Installer admission is incomplete."), Array.AsReadOnly(borrowed));
                }
                finally { _using = false; }
            }
        }

        internal void Use(Action<CortexVerifiedProductPackageV1> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_gate)
            {
                RequireAlive();
                if (_using) throw new InvalidOperationException("Package custody callbacks cannot be nested.");
                _using = true;
                try { action(_package ?? throw new InvalidOperationException("Package admission is incomplete.")); }
                finally { _using = false; }
            }
        }

        internal byte[] ReadRetainedBytes(string relative, int maximumBytes)
        {
            // Called only from Use while its lock covers both reading and effects.
            if (!Monitor.IsEntered(_gate)) throw new InvalidOperationException("Certificate reading requires the active custody callback.");
            RequireAlive();
            if (!_using || !_files.TryGetValue(relative, out var file))
                throw new InvalidOperationException("The selected certificate has no active package custody.");
            file.Stream.Position = 0;
            var bytes = CortexSignedProductPackageVerifier.ReadBoundedMetadata(file.Stream, maximumBytes, "retained trust certificate");
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != file.Sha256)
                throw new InvalidDataException("A retained trust certificate differs from its admitted bytes.");
            return bytes;
        }

        private void RequireAlive()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_directories.Values.Any(handle => handle.IsClosed || handle.IsInvalid) ||
                _files.Values.Any(file => file.Stream.SafeFileHandle.IsClosed || file.Stream.SafeFileHandle.IsInvalid))
                throw new IOException("Retained package custody is unavailable.");
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                // Concurrent Dispose waits for Use. A callback cannot release its
                // own custody early through Monitor's same-thread reentrancy.
                if (_using) throw new InvalidOperationException("Cannot dispose package custody inside its callback.");
                _disposed = true;
                Exception? failure = null;
                for (var i = _handles.Count - 1; i >= 0; i--)
                    try { _handles[i].Dispose(); } catch (Exception error) { failure ??= error; }
                _handles.Clear();
                _files.Clear(); _directories.Clear(); _package = null; _installer = null;
                if (failure is not null) throw new IOException("Package custody release failed.", failure);
            }
        }
    }

    internal static string RequireCanonicalPath(string path, bool allowVolumeRoot)
        => RetainedWindowsPath.RequireCanonicalPath(path, allowVolumeRoot);

    internal static SafeFileHandle OpenDirectory(string path)
        => RetainedWindowsPath.OpenDirectory(path);

    internal static void RequireKind(SafeFileHandle handle, bool directory)
        => RetainedWindowsPath.RequireKind(handle, directory);
}
