using Microsoft.Win32;
using Pegasus.Cortex.Setup;
using System.Windows.Forms;

namespace Pegasus.Cortex.SetupBootstrap;

// Candidate paths are locators only. Admission is performed by the callback
// under real retained product and parent custody before selection succeeds.
internal static class CortexMaintenanceSource
{
    internal static string Select(string parentImage, CortexInstallerRequest request, Func<string, bool> admit) =>
        SelectUsing(parentImage, request, ReadRegisteredLocator, PickSource, admit);

    // Internal selection-only seam: fake locators/admission cannot construct a
    // package lease or bypass the real adapter's fixed verifier.
    internal static string SelectUsing(string parentImage, CortexInstallerRequest request,
        Func<(string? Root, string? Hint)> readLocator, Func<string?> browse, Func<string, bool> admit)
    {
        ArgumentNullException.ThrowIfNull(admit);
        ArgumentNullException.ThrowIfNull(readLocator);
        ArgumentNullException.ThrowIfNull(browse);
        var adjacent = Path.GetDirectoryName(parentImage) ?? throw new InvalidDataException("Installer source is missing.");
        if (!TryCanonicalLocal(adjacent, out var canonicalAdjacent)) throw new InvalidDataException("Installer source is invalid.");
        if (admit(canonicalAdjacent)) return canonicalAdjacent;
        if (!request.CanChooseMaintenanceSource)
            throw new InvalidDataException("The complete adjacent Cortex installer package is missing or invalid.");

        var (root, hint) = readLocator();
        if (!TryCanonicalLocal(root, out var registeredRoot) ||
            !string.Equals(Path.Combine(registeredRoot, "installer", "PegasusCortexInstaller.exe"),
                parentImage, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Maintenance requires the registered cached installer.");
        if (TryCanonicalLocal(hint, out var candidate) &&
            !string.Equals(candidate, canonicalAdjacent, StringComparison.OrdinalIgnoreCase) && admit(candidate)) return candidate;
        if (request.Silent) throw new InvalidDataException("The original verified Cortex installer package is required for silent maintenance.");

        var selected = browse();
        if (!TryCanonicalLocal(selected, out candidate) || !admit(candidate))
            throw new InvalidDataException("The selected Cortex installer package was not admitted.");
        return candidate;
    }

    private static (string? Root, string? Hint) ReadRegisteredLocator()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"Software\Pegasus\Cortex", writable: false);
        return (key?.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
            key?.GetValue("InstallSource", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
    }

    private static string? PickSource()
    {
        using var picker = new FolderBrowserDialog {
            Description = "Choose the folder containing the original complete Cortex installer package.",
            UseDescriptionForTitle = true, ShowNewFolderButton = false
        };
        return picker.ShowDialog() == DialogResult.OK ? picker.SelectedPath : null;
    }

    // Pure lexical admission, before File.Exists, directory enumeration or any
    // other I/O against a registry hint or user-provided candidate.
    internal static bool TryCanonicalLocal(string? value, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        try { canonical = CortexAdmittedProductLease.RequireCanonicalPath(value, allowVolumeRoot: false); return true; }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }
    }
}
