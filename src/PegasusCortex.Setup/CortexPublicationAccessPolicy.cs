using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Pegasus.Cortex.Setup;

// Publication-only policy, evaluated on the same held kernel object. The
// effective build user, SYSTEM and Administrators are trusted; malicious
// processes under those identities remain inside the build-host trust boundary.
// This does not grant authority, change an ACL, or replace the build lock.
internal static class CortexPublicationAccessPolicy
{
    private const uint Mutation = (uint)(FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) |
        0x10000000u | 0x40000000u; // GENERIC_ALL / GENERIC_WRITE

    internal static void RequireHeldObject(SafeHandle handle)
        => RequireHeld(handle, ancestor: false, volumeRoot: false, machineTool: false);

    internal static void RequireHeldAncestor(SafeHandle handle, bool volumeRoot)
        => RequireHeld(handle, ancestor: true, volumeRoot: volumeRoot, machineTool: false);

    // Fixed machine-tool profile: current user is NOT a trusted writer. This
    // admits only Windows installer, SYSTEM and Administrators for protected
    // tool ownership/mutation; private build output keeps its existing policy.
    internal static void RequireHeldMachineTool(SafeHandle handle, bool ancestor, bool volumeRoot)
        => RequireHeld(handle, ancestor, volumeRoot, machineTool: true);

    private static void RequireHeld(SafeHandle handle, bool ancestor, bool volumeRoot, bool machineTool)
    {
        ArgumentNullException.ThrowIfNull(handle);
        using var identity = WindowsIdentity.GetCurrent();
        var effectiveUser = identity.User ?? throw new UnauthorizedAccessException("The effective build user is unavailable.");
        if (handle.IsClosed || handle.IsInvalid) throw new IOException("Publication custody handle is unavailable.");
        var result = GetSecurityInfo(handle, 1, 0x00000005, out _, out _, out _, out _, out var descriptor);
        if (result != 0) throw new Win32Exception(checked((int)result), "Publication access descriptor is unavailable.");
        try
        {
            if (descriptor == IntPtr.Zero) throw new UnauthorizedAccessException("Publication access descriptor is missing.");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 65536) throw new UnauthorizedAccessException("Publication access descriptor is outside its bound.");
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            RequireDescriptorCore(bytes, effectiveUser, ancestor, volumeRoot, machineTool);
        }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    // Internal pure seam for synthetic descriptors; it creates no custody or
    // publication authority. Production reads bytes only from a held handle.
    internal static void RequireDescriptor(byte[] bytes, SecurityIdentifier effectiveUser)
        => RequireDescriptorCore(bytes, effectiveUser, ancestor: false, volumeRoot: false, machineTool: false);

    internal static void RequireAncestorDescriptor(byte[] bytes, SecurityIdentifier effectiveUser, bool volumeRoot)
        => RequireDescriptorCore(bytes, effectiveUser, ancestor: true, volumeRoot: volumeRoot, machineTool: false);

    internal static void RequireMachineToolDescriptor(byte[] bytes, SecurityIdentifier effectiveUser, bool ancestor, bool volumeRoot)
        => RequireDescriptorCore(bytes, effectiveUser, ancestor, volumeRoot, machineTool: true);

    private static void RequireDescriptorCore(byte[] bytes, SecurityIdentifier effectiveUser, bool ancestor, bool volumeRoot, bool machineTool)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(effectiveUser);
        RawSecurityDescriptor descriptor;
        try { descriptor = new RawSecurityDescriptor(bytes, 0); }
        catch (Exception error) when (error is ArgumentException or OverflowException or IndexOutOfRangeException)
        { throw new UnauthorizedAccessException("Publication access descriptor is malformed.", error); }
        const string windowsInstallerOwner = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        var trusted = machineTool
            ? new HashSet<string>(StringComparer.Ordinal) { "S-1-5-18", "S-1-5-32-544", windowsInstallerOwner }
            : new HashSet<string>(StringComparer.Ordinal) { effectiveUser.Value, "S-1-5-18", "S-1-5-32-544" };
        bool acceptedOwner = descriptor.Owner is not null && (trusted.Contains(descriptor.Owner.Value) ||
            ancestor && volumeRoot && descriptor.Owner.Value == windowsInstallerOwner);
        if (!acceptedOwner || descriptor.DiscretionaryAcl is null)
            throw new UnauthorizedAccessException("Publication owner or discretionary access list is not trusted.");
        foreach (GenericAce entry in descriptor.DiscretionaryAcl)
        {
            // Conservatively reject callback, object-specific and other ACE
            // forms instead of interpreting conditions or object inheritance.
            if (entry is not CommonAce ace || ace.IsCallback ||
                ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw new UnauthorizedAccessException("Publication access list contains an unsupported entry.");
            // Inherit-only entries have no access effect on this held object;
            // each selected child is independently admitted before use.
            if (ancestor && (ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            // Windows normally allows authenticated users to create directories
            // on a volume root. This does not permit deleting or modifying the
            // held selected child or its ACL; that child is admitted separately.
            uint forbidden = ancestor && volumeRoot ? Mutation & ~0x00000004u : Mutation;
            if (ace.AceQualifier == AceQualifier.AccessAllowed && !trusted.Contains(ace.SecurityIdentifier.Value) &&
                (unchecked((uint)ace.AccessMask) & forbidden) != 0)
                throw new UnauthorizedAccessException("Publication access list permits mutation by a foreign principal.");
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(SafeHandle handle, int objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
