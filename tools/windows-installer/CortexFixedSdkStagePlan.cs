using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Closed command data for the fixed offline Setup build. This is not an SDK,
// feed, source, process, or output admission and does not authorize dispatch.
// The owner must create and retain the matching private inputs first. In
// particular, the private NuGet configuration must contain only the admitted
// local feed; the repository configuration includes a network source.
internal sealed class CortexFixedSdkStagePlan
{
    private CortexFixedSdkStagePlan(string host, string workingDirectory,
        IReadOnlyList<string> restore, IReadOnlyList<string> build, string setupOutputDirectory)
    { Host = host; WorkingDirectory = workingDirectory; Restore = restore; Build = build; SetupOutputDirectory = setupOutputDirectory; }

    internal string Host { get; }
    internal string WorkingDirectory { get; }
    internal IReadOnlyList<string> Restore { get; }
    internal IReadOnlyList<string> Build { get; }
    internal string SetupOutputDirectory { get; }

    internal static CortexFixedSdkStagePlan Create(PrivateBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string work = RetainedWindowsPath.RequireCanonicalPath(context.Work, false);
        string source = Child(work, "source-projection");
        string project = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(source, "src", "PegasusCortex.Setup", "PegasusCortex.Setup.csproj"), false);
        string config = Child(source, "offline-nuget.config");
        string packages = Child(work, "nuget-packages");
        string artifacts = Child(work, "sdk-artifacts");
        string host = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"), false);

        // PublishSingleFile stays at the project's declared value: changing it
        // may also change the locked ILLink dependency. This is a normal build,
        // not a publish, and the actual output layout remains unqualified.
        string[] common = ["-p:RuntimeIdentifier=win-x64", "-p:SelfContained=false", "-p:UseAppHost=false",
            "-p:UseSharedCompilation=false", "-p:EnableSourceLink=false", "-noAutoResponse",
            "-p:ImportDirectoryPackagesProps=false", "-p:DiscoverEditorConfigFiles=false", "-p:DiscoverGlobalAnalyzerConfigFiles=false",
            "-p:ImportByWildcardBeforeMicrosoftCommonProps=false", "-p:ImportByWildcardAfterMicrosoftCommonProps=false",
            "-p:ImportUserLocationsByWildcardBeforeMicrosoftCommonProps=false", "-p:ImportUserLocationsByWildcardAfterMicrosoftCommonProps=false",
            "-p:ImportByWildcardBeforeMicrosoftCommonTargets=false", "-p:ImportByWildcardAfterMicrosoftCommonTargets=false",
            "-p:ImportUserLocationsByWildcardBeforeMicrosoftCommonTargets=false", "-p:ImportUserLocationsByWildcardAfterMicrosoftCommonTargets=false",
            "-p:CustomBeforeMicrosoftCommonProps=", "-p:CustomAfterMicrosoftCommonProps=",
            "-p:CustomBeforeMicrosoftCommonTargets=", "-p:CustomAfterMicrosoftCommonTargets="];
        var restore = new List<string> { "restore", project, "--configfile", config,
            "--packages", packages, "--artifacts-path", artifacts, "--locked-mode", "--disable-build-servers",
            "--disable-parallel", "--no-http-cache", "-p:NuGetAudit=false", "-p:RestoreAdditionalProjectSources=",
            "-p:Configuration=Release" };
        restore.AddRange(common);
        var build = new List<string> { "build", project, "--no-restore", "--disable-build-servers",
            "--artifacts-path", artifacts, "-c", "Release", "-nodeReuse:false" };
        build.AddRange(common);
        string output = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(artifacts, "bin", "PegasusCortex.Setup", "release_win-x64"), false);
        return new(host, source, restore.AsReadOnly(), build.AsReadOnly(), output);
    }

    private static string Child(string parent, string name) =>
        RetainedWindowsPath.RequireCanonicalPath(Path.Combine(parent, name), false);
}
