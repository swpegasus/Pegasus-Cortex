using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Pegasus.Cortex.Product;

namespace Pegasus.Cortex.Setup;

// Internal implementation only. It is not an entry point: the only execution
// path requires a live, privately constructed admitted-package lease.
internal static class CortexMachineTrustExecutor
{
    private const string Component = "pegasus.cortex";
    private const string MutexName = @"Global\Pegasus.ProdAlpha.Trust";
    private static readonly string KeyName = @"Software\Pegasus\Trust\ProdAlpha\" + CortexProductIdentity.ProdAlphaRootThumbprint;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Execute(bool install, CortexAdmittedProductLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.Use((_, root, publisher) => ExecuteHeld(install, root, publisher));
    }

    private static void ExecuteHeld(bool install, X509Certificate2 root, X509Certificate2 publisher)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Machine trust requires explicit administrator elevation.");
        if (root.HasPrivateKey || publisher.HasPrivateKey) throw new InvalidDataException("Trust inputs must be public certificates.");
        CortexSignedProductPackageVerifier.ValidateCertificateIdentities(root, publisher);
        using var mutex = new Mutex(false, MutexName);
        bool locked;
        try { locked = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { mutex.ReleaseMutex(); throw new InvalidOperationException("A previous machine trust operation requires reconciliation."); }
        if (!locked) throw new InvalidOperationException("Another Pegasus trust operation is active.");
        try { ExecuteUnderLock(install, root, publisher); }
        finally { mutex.ReleaseMutex(); }
    }

    private static void ExecuteUnderLock(bool install, X509Certificate2 root, X509Certificate2 publisher)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var existingKey = machine.OpenSubKey(KeyName, writable: false);
        object? raw = existingKey?.GetValue("Ownership", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        CortexMachineTrustState? state;
        if (raw is null) state = ReadLegacyState();
        else if (raw is string text && text.Length <= 16384)
            state = CortexMachineTrustTransition.ParseState(Encoding.UTF8.GetBytes(text), CortexProductIdentity.ProdAlphaRootThumbprint, CortexProductIdentity.ProdAlphaPublisherThumbprint);
        else throw new InvalidDataException("Invalid Pegasus trust ownership value.");

        using var roots = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        using var publishers = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
        roots.Open(OpenFlags.ReadOnly);
        publishers.Open(OpenFlags.ReadOnly);
        var existingRoots = roots.Certificates.Find(X509FindType.FindByThumbprint, root.Thumbprint, validOnly: false);
        var existingPublishers = publishers.Certificates.Find(X509FindType.FindByThumbprint, publisher.Thumbprint, validOnly: false);
        if (existingRoots.Count > 1 || existingPublishers.Count > 1) throw new InvalidDataException("Duplicate machine trust identity.");
        var plan = CortexMachineTrustTransition.Plan(install, Component, CortexProductIdentity.ProdAlphaRootThumbprint,
            CortexProductIdentity.ProdAlphaPublisherThumbprint, state, existingRoots.Count == 1, existingPublishers.Count == 1);
        // Freeze and bound the exact next registry value before opening stores
        // for mutation or touching either certificate.
        string nextJson = FreezeNextState(plan);
        roots.Close(); publishers.Close();
        roots.Open(OpenFlags.ReadWrite);
        publishers.Open(OpenFlags.ReadWrite);
        ApplyPlan(plan,
            () => roots.Add(root), () => publishers.Add(publisher),
            () => roots.Remove(root), () => publishers.Remove(publisher),
            () => roots.Remove(existingRoots[0]), () => publishers.Remove(existingPublishers[0]),
            () => {
                using var key = machine.CreateSubKey(KeyName, writable: true) ?? throw new IOException("Cannot persist Pegasus trust ownership.");
                // A tombstone prevents the legacy input from resurrecting an
                // owner after the last component has been removed.
                key.SetValue("Ownership", nextJson, RegistryValueKind.String);
            });
    }

    internal static string FreezeNextState(CortexMachineTrustPlan plan)
    {
        var next = plan.NextState ?? new CortexMachineTrustState(CortexMachineTrustTransition.Schema,
            CortexMachineTrustTransition.Channel, CortexProductIdentity.ProdAlphaRootThumbprint,
            CortexProductIdentity.ProdAlphaPublisherThumbprint, false, false, Array.Empty<string>());
        string json = JsonSerializer.Serialize(next, Json);
        if (Encoding.UTF8.GetByteCount(json) > 16384)
            throw new InvalidDataException("Pegasus trust ownership value exceeds its bound.");
        return json;
    }

    // Injectable effect callbacks are internal so rollback ordering can be
    // exercised without accessing the machine certificate or registry stores.
    internal static void ApplyPlan(CortexMachineTrustPlan plan, Action addRoot, Action addPublisher,
        Action rollbackRoot, Action rollbackPublisher, Action removeRoot, Action removePublisher, Action persist)
    {
        bool addedRoot = false, addedPublisher = false;
        try
        {
            if (plan.AddRoot) { addRoot(); addedRoot = true; }
            if (plan.AddPublisher) { addPublisher(); addedPublisher = true; }
            if (plan.RemovePublisher) removePublisher();
            if (plan.RemoveRoot) removeRoot();
            persist();
        }
        catch
        {
            // Match existing transition behavior: undo certificates introduced by
            // this attempt, leaving pre-existing certificates untouched.
            if (addedPublisher) rollbackPublisher();
            if (addedRoot) rollbackRoot();
            throw;
        }
    }

    private static CortexMachineTrustState? ReadLegacyState()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Pegasus", "Cortex");
        var path = Path.Combine(root, "state", "install", "trust.v1.json");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Legacy trust state is not an ordinary file.");
        CortexPrivilegedCodePath.RequireProtectedImage(root, path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 16384) throw new InvalidDataException("Invalid legacy trust state length.");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Legacy trust state changed during reading.");
        ReadOnlyMemory<byte> json = bytes;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
        return CortexMachineTrustTransition.ParseState(json, CortexProductIdentity.ProdAlphaRootThumbprint, CortexProductIdentity.ProdAlphaPublisherThumbprint);
    }
}
