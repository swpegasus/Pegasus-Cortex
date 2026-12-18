using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Pegasus.Cortex.Product;

/// <summary>Launches an already-admitted resident image through the actual user desktop.</summary>
[SupportedOSPlatform("windows")]
public static class CortexDesktopResidentLauncher
{
    public static void Launch(string executable) => Launch(executable, null, null);

    public static void Launch(string executable, string? completionPackageRoot, string? codexHome)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new InvalidDataException("The admitted resident executable is unavailable.");
        if (completionPackageRoot is null && codexHome is not null)
            throw new ArgumentException("A selected Codex home requires setup completion.");
        var parameters = completionPackageRoot is null ? string.Empty : SetupCompletionParameters(completionPackageRoot, codexHome);
        object? shell = null, windows = null, desktop = null, document = null, application = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("The user shell is unavailable.");
            windows = Invoke(shell, "Windows", BindingFlags.InvokeMethod, []);
            // A newly created Shell.Application runs in the requesting process.
            // Its own ShellExecute would retain that process's kill-on-close job.
            // Resolve the desktop's automation object, which lives in Explorer,
            // then obtain its Application. Only the admitted image and fixed
            // completion selector/paths are forwarded, never caller-supplied argv.
            object?[] find = [0, null, 8, 0, 1]; // Desktop, empty root, SWC_DESKTOP, HWND, SWFO_NEEDDISPATCH.
            var byReference = new ParameterModifier(find.Length);
            byReference[3] = true;
            desktop = windows.GetType().InvokeMember("FindWindowSW", BindingFlags.InvokeMethod, null, windows,
                find, [byReference], CultureInfo.InvariantCulture, null) ??
                throw new InvalidOperationException("The signed-in desktop is unavailable.");
            document = Invoke(desktop, "Document", BindingFlags.GetProperty, []);
            application = Invoke(document, "Application", BindingFlags.GetProperty, []);
            _ = application.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, application,
                [executable, parameters, Path.GetDirectoryName(executable)!, "open", 0], CultureInfo.InvariantCulture);
        }
        finally
        {
            // Release only the references acquired here; never disconnect a shared RCW.
            foreach (var value in new[] { application, document, desktop, windows, shell })
                if (value is not null && Marshal.IsComObject(value)) _ = Marshal.ReleaseComObject(value);
        }
    }

    public static string SetupCompletionParameters(string packageRoot, string? codexHome = null)
    {
        var package = RequireCompletionPath(packageRoot);
        var home = codexHome is null ? null : RequireCompletionPath(codexHome);
        return "--complete-setup --package-root \"" + package + "\"" +
            (home is null ? "" : " --codex-home \"" + home + "\"");
    }

    private static string RequireCompletionPath(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.Any(c => char.IsControl(c) || c == '"'))
            throw new InvalidDataException("Setup completion requires an explicit canonical local path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (!string.Equals(value, full, StringComparison.OrdinalIgnoreCase) ||
            full.Length > CortexProductLayout.MaximumWindowsPathCharacters || full.Length <= Path.GetPathRoot(full)!.Length)
            throw new InvalidDataException("Setup completion path is noncanonical or oversized.");
        return full;
    }

    private static object Invoke(object target, string member, BindingFlags flags, object?[] arguments) =>
        target.GetType().InvokeMember(member, flags, null, target, arguments, CultureInfo.InvariantCulture) ??
        throw new InvalidOperationException("The signed-in desktop automation object is unavailable.");
}
