using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.Cortex.Product;

/// <summary>Public desktop enrollment metadata, not a credential or an access grant.</summary>
public sealed record CortexCerebralResidentBinding(int Version, string BindingId, string OwnerSid,
    string WorkerExecutable, string DataDirectory)
{
    public const int CurrentVersion = 1;
    public const int MaximumDocumentBytes = 16 * 1024;
    private static readonly string[] Fields = ["version", "bindingId", "ownerSid", "workerExecutable", "dataDirectory"];

    public static CortexCerebralResidentBinding Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is < 2 or > MaximumDocumentBytes) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray(), new() { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!Fields.Contains(property.Name, StringComparer.Ordinal) || !names.Add(property.Name)) throw Invalid();
            if (names.Count != Fields.Length || !root.GetProperty("version").TryGetInt32(out var version)) throw Invalid();
            var binding = new CortexCerebralResidentBinding(version, Text("bindingId"), Text("ownerSid"),
                Text("workerExecutable"), Text("dataDirectory"));
            binding.Validate();
            return binding;

            string Text(string name) => root.GetProperty(name).ValueKind == JsonValueKind.String
                ? root.GetProperty(name).GetString() ?? throw Invalid() : throw Invalid();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            // Imported values must not escape through a parser diagnostic.
            throw new InvalidDataException("resident_enrollment_invalid", new FormatException(error.GetType().Name));
        }
    }

    /// <summary>Pure v1 admission. The data locator is never opened by this contract.</summary>
    public void Validate()
    {
        if (Version != CurrentVersion || !Guid.TryParseExact(BindingId, "N", out var id) || id == Guid.Empty ||
            BindingId != id.ToString("N") || !IsOrdinaryOwnerSid(OwnerSid)) throw Invalid();
        RequireLocalPath(WorkerExecutable, directory: false, CortexProductLayout.MaximumWindowsPathCharacters);
        // Preserve the owning product's v1 public locator contract. It is not a Cortex IO path.
        RequireLocalPath(DataDirectory, directory: true, 2048);
        if (!WorkerExecutable[(WorkerExecutable.LastIndexOf('\\') + 1)..]
            .Equals("Cerebral.Worker.exe", StringComparison.OrdinalIgnoreCase)) throw Invalid();
        var program = WorkerExecutable[..WorkerExecutable.LastIndexOf('\\')];
        if (program.Length <= 3) throw Invalid();
        var parent = program[..program.LastIndexOf('\\')];
        var install = program.EndsWith("\\Worker", StringComparison.OrdinalIgnoreCase) &&
            parent.EndsWith("\\Applications", StringComparison.OrdinalIgnoreCase)
            ? parent[..parent.LastIndexOf('\\')] : program;
        if (Inside(DataDirectory.TrimEnd('\\'), install) || Inside(install, DataDirectory.TrimEnd('\\'))) throw Invalid();
    }

    public static bool IsOrdinaryOwnerSid(string? value)
    {
        if (value is null || value.Length > 184) return false;
        var parts = value.Split('-');
        return parts.Length == 8 && parts[0] == "S" && parts[1] == "1" &&
            (parts[2] == "5" && parts[3] == "21" || parts[2] == "12" && parts[3] == "1") &&
            parts.Skip(4).All(part => uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                part == number.ToString(CultureInfo.InvariantCulture));
    }

    internal static void RequireLocalPath(string? value, bool directory, int maximumCharacters)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumCharacters || value.Length <= 3 ||
            !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\' || value.AsSpan(2).Contains(':') ||
            value.Any(char.IsControl) || value.Contains('/') || value.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
            throw Invalid();
        var normalized = directory ? value.TrimEnd('\\') : value;
        if (normalized.Length <= 3 || normalized.Contains("\\\\", StringComparison.Ordinal) ||
            !directory && normalized.EndsWith('\\')) throw Invalid();
        foreach (var part in normalized.Split('\\').Skip(1))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                maximumCharacters <= CortexProductLayout.MaximumWindowsPathCharacters && Encoding.UTF8.GetByteCount(part) > 255)
                throw Invalid();
            var name = part.Split('.')[0].ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" || name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
                name[3] is >= '1' and <= '9') throw Invalid();
        }
    }

    private static bool Inside(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    private static InvalidDataException Invalid() => new("resident_enrollment_invalid");
}

/// <summary>Read-only machine anchors. No service enrollment, environment or file fallback.</summary>
public static class CortexCerebralResidentEnrollment
{
    public const string RegistryPath = @"Software\Pegasus\Cerebral\LocalTransport";
    public const string UserBindingValueName = "UserBindingJson";
    private const int MaximumRegistryBytes = CortexCerebralResidentBinding.MaximumDocumentBytes * 2 + 2;
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static CortexCerebralResidentBinding? ReadRegisteredUser()
    {
        var text = ReadProtectedString(RegistryPath, UserBindingValueName, MaximumRegistryBytes);
        if (text is null) return null;
        var binding = CortexCerebralResidentBinding.Parse(StrictUtf8.GetBytes(text));
        RequireLocalImagePath(binding.WorkerExecutable);
        // DataDirectory is an opaque public enrollment locator here. Do not touch its private contents or ACLs.
        return binding;
    }

    public static string? ReadRegisteredCortexHostExecutable()
    {
        var root = ReadProtectedString(CortexDataLocation.RegistryKeyPath, CortexDataLocation.InstallLocationValueName,
            CortexProductLayout.MaximumWindowsPathCharacters * 2 + 2);
        if (root is null) return null;
        CortexCerebralResidentBinding.RequireLocalPath(root, directory: true, CortexProductLayout.MaximumWindowsPathCharacters);
        if (root.EndsWith('\\')) throw new InvalidDataException("resident_host_registration_invalid");
        var image = CortexProductCatalogV1.ReadForInstallRoot(root).RolePath(root, "host");
        CortexCerebralResidentBinding.RequireLocalPath(image, directory: false, CortexProductLayout.MaximumWindowsPathCharacters);
        RequireLocalImagePath(image);
        return image;
    }

    private static void RequireLocalImagePath(string image)
    {
        if (new DriveInfo(Path.GetPathRoot(image)!).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new InvalidDataException("resident_image_local_drive_required");
        CortexProductLayout.RejectExistingReparseComponents(image);
    }

    private static string? ReadProtectedString(string path, string valueName, int maximumBytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident enrollment requires Windows.");
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(path, writable: false);
        if (key is null) return null;
        RequireProtection(key.Handle);
        uint size = 0;
        var status = RegQueryValueEx(key.Handle, valueName, 0, out var type, null, ref size);
        if (status == 2) { RequireProtection(key.Handle); return null; }
        if (status != 0) throw ReadError(status);
        if (type != 1 || size is < 4 || size > maximumBytes || (size & 1) != 0) throw new InvalidDataException("resident_enrollment_registry_invalid");
        var bytes = new byte[checked((int)size)];
        status = RegQueryValueEx(key.Handle, valueName, 0, out type, bytes, ref size);
        if (status != 0) throw ReadError(status);
        if (type != 1 || size != bytes.Length || bytes[^1] != 0 || bytes[^2] != 0) throw new InvalidDataException("resident_enrollment_registry_changed");
        try
        {
            var text = StrictUnicode.GetString(bytes, 0, bytes.Length - 2);
            if (text.Contains('\0') || StrictUtf8.GetByteCount(text) > CortexCerebralResidentBinding.MaximumDocumentBytes)
                throw new InvalidDataException("resident_enrollment_registry_invalid");
            RequireProtection(key.Handle); // Same key, not a reopen that could observe a replacement.
            return text;
        }
        catch (Exception error) when (error is DecoderFallbackException or EncoderFallbackException)
        { throw new InvalidDataException("resident_enrollment_unicode_invalid"); }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireProtection(SafeRegistryHandle key)
    {
        var result = GetSecurityInfo(key, 4, 5, out _, out _, out _, out _, out var descriptor);
        if (result != 0) throw new UnauthorizedAccessException("resident_enrollment_protection_unavailable", new Win32Exception(checked((int)result)));
        try
        {
            var size = GetSecurityDescriptorLength(descriptor);
            if (size is < 20 or > 65536) throw new InvalidDataException("resident_enrollment_protection_invalid");
            var bytes = new byte[checked((int)size)]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            RequireProtectedRegistry(new RawSecurityDescriptor(bytes, 0));
        }
        finally { if (descriptor != 0) _ = LocalFree(descriptor); }
    }

    [SupportedOSPlatform("windows")]
    internal static void RequireProtectedRegistry(RawSecurityDescriptor descriptor)
    {
        const uint readMask = 0x00020019 | 0x80000000 | 0x20000000;
        if (descriptor.Owner?.Value is not ("S-1-5-18" or "S-1-5-32-544") || descriptor.DiscretionaryAcl is not { } acl ||
            !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) ||
            !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) || acl.Count > 128)
            throw new UnauthorizedAccessException("resident_enrollment_unprotected");
        foreach (var ace in acl)
            if (ace is not CommonAce common || common.IsCallback ||
                common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied) ||
                common.AceQualifier == AceQualifier.AccessAllowed &&
                (unchecked((uint)common.AccessMask) & ~readMask) != 0 &&
                common.SecurityIdentifier.Value is not ("S-1-5-18" or "S-1-5-32-544"))
                throw new UnauthorizedAccessException("resident_enrollment_unprotected");
    }

    private static IOException ReadError(int status) => new("resident_enrollment_unavailable", new Win32Exception(status));
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string name, nint reserved, out uint type, [Out] byte[]? data, ref uint size);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeRegistryHandle handle, int objectType, uint information,
        out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint pointer);
}
