using System.Collections.ObjectModel;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Deterministic environment data for the future fixed offline build. It does
// not admit the SDK, verify packages, create directories, or authorize launch.
// The caller must create/admit each private directory under the actual context
// and establish the complete SDK/tool/input closure before this is usable.
internal static class CortexFixedSdkEnvironment
{
    internal static IReadOnlyDictionary<string, string> Create(PrivateBuildContext context, CortexFixedMachineDefaults defaults, CortexFixedNuGetUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(settings);
        string windows = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows), false);
        string programFiles = "", programFilesX86 = "";
        defaults.WithRoots((pf, x86) => { programFiles = pf; programFilesX86 = x86; });
        string appData = "";
        settings.WithRoot(path => appData = path);
        string work = RetainedWindowsPath.RequireCanonicalPath(context.Work, false);
        string system32 = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(windows, "System32"), false);
        string dotnetRoot = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(programFiles, "dotnet"), false);
        string dotnetHost = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(dotnetRoot, "dotnet.exe"), false);
        string PrivateChild(string name) => RetainedWindowsPath.RequireCanonicalPath(Path.Combine(work, name), false);
        string privateHome = PrivateChild("dotnet-home");
        string privateTemp = PrivateChild("temp");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["SystemRoot"] = windows,
            ["WINDIR"] = windows,
            ["PROGRAMFILES"] = programFiles,
            ["PROGRAMFILES(X86)"] = programFilesX86,
            ["APPDATA"] = appData,
            ["ComSpec"] = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(system32, "cmd.exe"), false),
            ["PATH"] = system32,
            ["TEMP"] = privateTemp,
            ["TMP"] = privateTemp,
            ["DOTNET_ROOT"] = dotnetRoot,
            ["DOTNET_HOST_PATH"] = dotnetHost,
            ["DOTNET_ROLL_FORWARD"] = "Disable",
            ["DOTNET_CLI_HOME"] = privateHome,
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "true",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["NUGET_PACKAGES"] = PrivateChild("nuget-packages"),
            ["NUGET_HTTP_CACHE_PATH"] = PrivateChild("nuget-http-cache"),
            ["NUGET_PLUGINS_CACHE_PATH"] = PrivateChild("nuget-plugins-cache"),
            ["NUGET_SCRATCH"] = PrivateChild("nuget-scratch"),
            ["NUGET_XMLDOC_MODE"] = "none"
        };
        return new ReadOnlyDictionary<string, string>(result);
    }
}
