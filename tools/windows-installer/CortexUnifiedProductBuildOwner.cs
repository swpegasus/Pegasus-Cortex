using System.Collections.Concurrent;
using System.Security.Cryptography;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.InstallerBuild;

internal sealed record CortexBuildReceipt(Guid OperationId, string Stage, OwnedBuildState State, int? ExitCode,
    int StdoutBytes, string? StdoutSha256, bool StdoutTruncated, int StderrBytes, string? StderrSha256,
    bool StderrTruncated, int StartError, string? StartCause, string[] CleanupErrors, bool OwnerReleased,
    bool SoftUnknownObserved, bool ImageCoverageComplete, bool ImageAdmission,
    uint ImageTotalProcesses, uint ImageActiveProcesses, OwnedBuildImage[] Images, string? ImageFailure,
    OwnedBuildUnknownReason? FirstUnknown);

// One closed eight-role process lineage. The script cannot supply an executable,
// arbitrary arguments, a success flag, or a replacement operation identity.
internal sealed class CortexUnifiedProductBuildOwner : IDisposable
{
    private static readonly ConcurrentDictionary<Guid, CortexUnifiedProductBuildOwner> Pending = new();
    private readonly object gate = new();
    private readonly Guid id = Guid.NewGuid();
    private readonly CortexUnifiedProductInputs inputs;
    private readonly List<(OwnedBuildProcess Process, RetainedBuildInputs Extra)> settled = new(19);
    private readonly List<Exception> releaseErrors = new(37);
    private readonly string[] projects;
    private readonly string[] expectedFiles = ["Pegasus.AgentOps.ProcessHost.exe", "Pegasus.AgentOps.UiHost.exe", "PegasusCortex.exe", "PegasusCortex.exe", "PegasusCortex.Host.exe", "PegasusCortex.ExecutionService.exe", "pao.exe", "PegasusCortex.Setup.exe"];
    private readonly Dictionary<string, string> environment;
    private OwnedBuildProcess? active;
    private RetainedBuildInputs? pendingExtra;
    private Guid activeOperation;
    private int next;
    private bool attached, starting, uncertain, failed, disposed, closing;
    private CortexBuildReceipt? last;
    private CortexUnifiedProductBuildOwner(CortexUnifiedProductInputs inputs)
    {
        this.inputs = inputs;
        projects = ["Pegasus.AgentOps.ProcessHost", "Pegasus.AgentOps.UiHost", "PegasusCortex.Launcher", "PegasusCortex.App", "Pegasus.AgentOps.Tray", "Pegasus.AgentOps.Service", "pao", "PegasusCortex.Setup"];
        environment = new(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "SystemRoot", "WINDIR", "PATH", "PATHEXT", "COMSPEC", "OS", "PROCESSOR_ARCHITECTURE", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "HOMEDRIVE", "HOMEPATH" }) {
            var value = Environment.GetEnvironmentVariable(name);
            if (value is null) throw new InvalidDataException("A required ordinary build environment entry is missing: " + name);
            environment.Add(name, value);
        }
        environment.Add("DOTNET_CLI_TELEMETRY_OPTOUT", "1");
        environment.Add("DOTNET_NOLOGO", "1");
        environment.Add("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1");
        environment.Add("DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE", "true");
        SetFirstUseEnvironment(environment, inputs.Work);
        environment.Add("NUGET_PACKAGES", Path.Combine(inputs.Work, "packages"));
        environment.Add("NUGET_HTTP_CACHE_PATH", Path.Combine(inputs.Work, "http-cache"));
        environment["TEMP"] = Path.Combine(inputs.Work, "temp");
        environment["TMP"] = Path.Combine(inputs.Work, "temp");
    }
    private static void SetFirstUseEnvironment(Dictionary<string, string> selected, string work)
    {
        selected.Add("DOTNET_CLI_HOME", Path.Combine(work, "cli-home"));
        selected.Add("DOTNET_GENERATE_ASPNET_CERTIFICATE", "false");
        selected.Add("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "false");
    }
    internal static CortexUnifiedProductBuildOwner Open(CortexUnifiedProductInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var result = new CortexUnifiedProductBuildOwner(inputs);
        try {
            inputs.Attach(result); result.attached = true;
            if (!Pending.TryAdd(result.id, result)) throw new InvalidOperationException("Original product owner identity collision.");
            return result;
        } catch (Exception primary) {
            var later = new List<Exception>(1);
            if (result.attached) Attempt(() => inputs.Detach(result), later);
            Throw(primary, later); throw;
        }
    }
    internal Guid OperationId => id;
    internal CortexBuildReceipt? LastReceipt { get { lock (gate) return last; } }
    internal bool HasActive { get { lock (gate) return active is not null || starting; } }
    internal bool CanRelease { get { lock (gate) return !starting && active is null && pendingExtra is null && !uncertain && !closing && settled.All(x => !x.Process.IsObserving); } }
    internal static CortexUnifiedProductBuildOwner? FindRetained(Guid id) => Pending.TryGetValue(id, out var owner) ? owner : null;

    private void RequireNext(string stage)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (failed || uncertain || starting || active is not null || pendingExtra is not null || closing)
            throw new InvalidOperationException("The original build cannot advance after a failed or uncertain stage.");
        if (stage != StageAt(next))
            throw new InvalidOperationException("The requested postpublish operation is not next.");
        inputs.RequireHeld();
    }
    internal static string StageAt(int index) => index switch {
        0 => "sdk-preflight",
        >= 1 and <= 16 => ((index - 1) % 2 == 0 ? "restore:" : "publish:") + CortexUnifiedProductInputs.Roles[(index - 1) / 2],
        17 => "validate-catalog", 18 => "nsis-version",
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };
    internal CortexBuildReceipt RunNext(string stage)
    {
        lock (gate) {
            RequireNext(stage);
            string executable, directory;
            string[] arguments;
            if (next == 0) {
                executable = inputs.DotNet; directory = inputs.Root;
                arguments = ["--info"];
            } else if (next <= 16) {
                int i = (next - 1) / 2; bool restore = (next - 1) % 2 == 0;
                string role = CortexUnifiedProductInputs.Roles[i];
                string project = Path.Combine(inputs.Root, "src", projects[i], projects[i] + ".csproj");
                string output = Path.Combine(inputs.Work, "publishes", role);
                if (!restore) { inputs.CreateWorkChild("publishes/" + role); }
                executable = inputs.DotNet; directory = inputs.Root;
                var args = new List<string> { restore ? "restore" : "publish", project };
                if (restore) {
                    args.AddRange(["--runtime", "win-x64", "--configfile", Path.Combine(inputs.Root, "NuGet.Config"),
                         "--source", Path.Combine(inputs.Root, "dependencies", "packages"), "--disable-parallel",
                         "--disable-build-servers", "-nodeReuse:false",
                         "--artifacts-path", Path.Combine(inputs.Work, "artifacts"), "-p:Configuration=Release", "-p:SelfContained=true",
                         "-p:RestoreLockedMode=true", "-p:RestoreForceEvaluate=false", "-p:PublishReadyToRun=false", "-p:PublishAot=false", "-p:NuGetAudit=false"]);
                } else {
                    args.AddRange(["--configuration", "Release", "--runtime", "win-x64", "--self-contained", "true", "--no-restore",
                        "--disable-build-servers", "--artifacts-path", Path.Combine(inputs.Work, "artifacts"), "--output", output,
                         "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:RestoreLockedMode=true", "-p:RestoreForceEvaluate=false", "-p:PublishReadyToRun=false",
                        "-p:PublishAot=false", "-p:EnableSourceLink=false", "-p:PathMap=" + inputs.Root + "=/_/Cortex"]);
                }
                // MSBuild global properties win over Directory.Build.targets defaults.
                // The two providers are published before their copy targets run.
                args.Add("-p:AgentOpsProcessHostOutputDir=" + Path.Combine(inputs.Work, "publishes", "process-host"));
                args.Add("-p:AgentOpsUiHostOutputDir=" + Path.Combine(inputs.Work, "publishes", "ui-host"));
                if (role is "launcher" or "pao" or "setup")
                    args.AddRange(["-p:PublishTrimmed=false", "-p:EnableCompressionInSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true"]);
                arguments = args.ToArray();
            } else if (next == 17) {
                executable = Path.Combine(inputs.Product, "installer", "PegasusCortex.Setup.exe");
                directory = Path.Combine(inputs.Product, "installer");
                arguments = ["validate-catalog", Path.Combine(inputs.Product, "manifests", "releases", inputs.Release, "product-catalog.v1.json")];
            } else {
                executable = Path.Combine(inputs.Product, "tools", "nsis", "3.12", "Bin", "makensis.exe");
                directory = Path.GetDirectoryName(executable)!;
                arguments = ["/VERSION"];
            }
            return RunOriginal(stage, executable, arguments, directory);
        }
    }
    private CortexBuildReceipt RunOriginal(string stage, string executable, string[] arguments, string directory)
    {
        RetainedBuildInputs? extra = null; Exception? primary = null; bool sawUnknown = false, imageAdmission = false;
        OwnedBuildUnknownReason? firstUnknown = null;
        OwnedBuildObservation? observed = null;
        var later = new List<Exception>(4);
        activeOperation = Guid.NewGuid();
        try {
            extra = RetainedBuildInputs.Open([executable]); pendingExtra = extra;
            starting = true; uncertain = true;
            try {
                var started = OwnedBuildProcess.Start(activeOperation, executable, arguments, directory, environment, extra, inputs,
                    collectImages: true);
                active = started.Owner ?? OwnedBuildProcess.FindFor(activeOperation, inputs);
            } catch (Exception error) {
                primary = error;
                active ??= OwnedBuildProcess.FindFor(activeOperation, inputs);
            } finally { starting = false; }
            if (active is null) {
                // No acknowledgement is not proof that dispatch did not happen.
                // Pending retains the exact input and original identity indefinitely.
                while (active is null) { active = OwnedBuildProcess.FindFor(activeOperation, inputs); if (active is null) Thread.Sleep(250); }
                sawUnknown = true;
                firstUnknown ??= OwnedBuildUnknownReason.Boundary("OwnerRecovery", "OwnerUnavailable");
            }
            while (true) {
                TimeSpan boundary = stage.StartsWith("restore:", StringComparison.Ordinal) ||
                    stage.StartsWith("publish:", StringComparison.Ordinal)
                    ? TimeSpan.FromSeconds(1800) : stage == "validate-catalog"
                    ? TimeSpan.FromSeconds(120) : TimeSpan.FromSeconds(30);
                try { observed = active.ObserveOnly(boundary, CancellationToken.None); }
                catch (Exception error) {
                    primary ??= error; sawUnknown = true;
                    firstUnknown ??= OwnedBuildUnknownReason.Failure("ObserveCall", error);
                    Thread.Sleep(250); continue;
                }
                if (observed.State is OwnedBuildState.Unknown or OwnedBuildState.Running) {
                    if (observed.State == OwnedBuildState.Unknown) {
                        sawUnknown = true;
                        firstUnknown ??= observed.UnknownReason ??
                            OwnedBuildUnknownReason.Boundary("Observation", "Unavailable");
                    }
                    Thread.Sleep(250);
                    continue;
                }
                break;
            }
            if (observed is null) throw new InvalidOperationException("The original observation did not settle.");
            if (observed.State != OwnedBuildState.Completed || observed.ExitCode != 0 || observed.StdoutTruncated || observed.StderrTruncated || observed.CleanupErrors.Count != 0 || primary is not null || sawUnknown)
                primary ??= new IOException("The exact original build stage is nonqualifying.");
            if (primary is null) {
                inputs.RequireObservedImages(observed.Images);
                imageAdmission = true;
            }
            if (primary is null && stage == "nsis-version" &&
                !(System.Text.Encoding.UTF8.GetString(observed.Stdout) + System.Text.Encoding.UTF8.GetString(observed.Stderr)).Contains("v3.12", StringComparison.Ordinal))
                primary = new InvalidDataException("The original pinned NSIS compiler did not report v3.12.");
            if (primary is null && stage == "sdk-preflight") inputs.RequireSdkPreflight(observed.Stdout, observed.Stderr);
            if (primary is null) {
                active.WithSuccessfulTerminal(inputs, () => {
                    if (stage.StartsWith("restore:", StringComparison.Ordinal)) {
                        inputs.CaptureRestore(stage[8..]);
                    } else if (stage.StartsWith("publish:", StringComparison.Ordinal)) {
                        string role = stage[8..];
                        inputs.CapturePublished(role);
                        string expected = expectedFiles[Array.IndexOf(CortexUnifiedProductInputs.Roles, role)];
                        if (!File.Exists(Path.Combine(inputs.Work, "publishes", role, expected)))
                            throw new IOException("A successful full-eight role lacks its fixed executable.");
                        inputs.ReleaseRestoreAfterPublish(role);
                    }
                });
            }
        } catch (Exception error) { primary ??= error; }
        finally {
            if (observed is not null) {
                try {
                    last = new(activeOperation, stage, observed.State, observed.ExitCode,
                        observed.Stdout.Length, Convert.ToHexStringLower(SHA256.HashData(observed.Stdout)), observed.StdoutTruncated,
                        observed.Stderr.Length, Convert.ToHexStringLower(SHA256.HashData(observed.Stderr)), observed.StderrTruncated,
                        observed.StartError, observed.StartCause, observed.CleanupErrors.ToArray(), false, sawUnknown,
                        observed.Images?.Complete == true, imageAdmission, observed.Images?.TotalProcesses ?? 0,
                        observed.Images?.ActiveProcesses ?? 0, observed.Images?.Facts.ToArray() ?? [], observed.Images?.Failure,
                        firstUnknown);
                } catch (Exception error) { later.Add(error); }
            }
            if (active is not null && observed is not null && observed.State is not (OwnedBuildState.Running or OwnedBuildState.Unknown)) {
                var completed = active; var heldExtra = extra!;
                try { settled.Add((completed, heldExtra)); pendingExtra = null; active = null; uncertain = false; }
                catch (Exception error) { later.Add(error); uncertain = true; }
            }
            if (primary is not null || later.Count != 0 || sawUnknown) failed = true;
        }
        Throw(primary, later);
        if (sawUnknown || last is null) throw new IOException("The original observation was uncertain.");
        next++;
        return last;
    }
    public void Dispose()
    {
        lock (gate) {
            if (disposed) return;
            if (uncertain) throw new InvalidOperationException("An uncertain original owner release cannot be retried.");
            if (starting || active is not null || pendingExtra is not null || uncertain || closing || settled.Any(x => x.Process.IsObserving))
                throw new InvalidOperationException("Retain the same original processes and inputs through uncertainty.");
            closing = true; var later = releaseErrors;
            for (int i = settled.Count - 1; i >= 0; --i) {
                Attempt(settled[i].Process.Dispose, later);
                if (later.Count == 0) Attempt(settled[i].Extra.Dispose, later);
            }
            if (later.Count == 0 && attached) Attempt(() => { inputs.Detach(this); attached = false; }, later);
            if (later.Count == 0) { disposed = true; Pending.TryRemove(id, out _); }
            else uncertain = true;
            closing = false;
            Throw(null, later);
        }
    }
    private static void Attempt(Action action, List<Exception> later) { try { action(); } catch (Exception error) { later.Add(error); } }
    private static void Throw(Exception? primary, List<Exception> later) {
        if (primary is not null && later.Count != 0) throw new AggregateException(new[] { primary }.Concat(later));
        if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        if (later.Count != 0) throw new AggregateException(later);
    }
}

// PowerShell receives only this closed product operation surface. The actual
// input, process, job and namespace owners never become script-owned handles.
public static class CortexUnifiedProductBridge
{
    private static CortexUnifiedProductInputs Inputs(object value) => value as CortexUnifiedProductInputs
        ?? throw new InvalidDataException("Wrong full-eight input owner.");
    private static CortexUnifiedProductBuildOwner Owner(object value) => value as CortexUnifiedProductBuildOwner
        ?? throw new InvalidDataException("Wrong full-eight original owner.");
    public static object OpenInputs(string root, string work, string product, string manifest, string expectedSha, string release) =>
        CortexUnifiedProductInputs.Open(root, work, product, manifest, expectedSha, release);
    public static object OpenOwner(object inputs) => CortexUnifiedProductBuildOwner.Open(Inputs(inputs));
    public static string Work(object inputs) => Inputs(inputs).Work;
    public static string Product(object inputs) => Inputs(inputs).Product;
    public static string NsisArchive(object inputs) => Inputs(inputs).NsisArchive;
    public static void CreateWorkChild(object inputs, string relative) => Inputs(inputs).CreateWorkChild(relative);
    public static void CreateProductChild(object inputs, string relative) => Inputs(inputs).CreateProductChild(relative);
    public static void RequireInputs(object inputs) => Inputs(inputs).RequireHeld();
    public static void CaptureFinalProduct(object inputs) => Inputs(inputs).CaptureFinalProduct();
    public static void CaptureNsisDistribution(object inputs) => Inputs(inputs).CaptureNsisDistribution();
    public static string[] PrepareSigningTransition(object inputs) => Inputs(inputs).PrepareSigningTransition();
    public static void SealSigningTransition(object inputs) => Inputs(inputs).SealSigningTransition();
    public static void CopyProductFile(object inputs, string source, string destination) => Inputs(inputs).CopyProductFile(source, destination);
    public static void CopyProductFiles(object inputs, string[] sources, string[] destinations) =>
        Inputs(inputs).CopyProductFiles(sources, destinations);
    public static string[] ListHeldFilesUnder(object inputs, string root) => Inputs(inputs).ListHeldFilesUnder(root);
    public static string Run(object owner, string stage) => Json(Owner(owner).RunNext(stage));
    public static string ExpectedStage(int index) => CortexUnifiedProductBuildOwner.StageAt(index);
    public static string? Last(object owner) { var receipt = Owner(owner).LastReceipt; return receipt is null ? null : Json(receipt); }
    public static bool CanRelease(object owner) => Owner(owner).CanRelease;
    public static void CloseOwner(object owner) => Owner(owner).Dispose();
    public static void CloseInputs(object inputs) => Inputs(inputs).Dispose();
    private static string Json(CortexBuildReceipt r) => System.Text.Json.JsonSerializer.Serialize(new {
        operationId = r.OperationId.ToString("N"), stage = r.Stage, state = r.State.ToString(), exitCode = r.ExitCode,
        stdoutBytes = r.StdoutBytes, stdoutSha256 = r.StdoutSha256, stdoutTruncated = r.StdoutTruncated,
        stderrBytes = r.StderrBytes, stderrSha256 = r.StderrSha256, stderrTruncated = r.StderrTruncated,
        startError = r.StartError, startCause = r.StartCause, cleanupErrors = r.CleanupErrors,
        ownerReleased = r.OwnerReleased, softUnknownObserved = r.SoftUnknownObserved,
        imageCoverageComplete = r.ImageCoverageComplete, imageAdmission = r.ImageAdmission,
        imageTotalProcesses = r.ImageTotalProcesses, imageActiveProcesses = r.ImageActiveProcesses,
        images = r.Images.Select(x => new { pid = x.Pid, birth = x.Birth, path = x.Path }).ToArray(),
        imageFailure = r.ImageFailure,
        firstUnknown = r.FirstUnknown is { } reason ? new {
            site = reason.Site, category = reason.Category,
            exceptionCategory = reason.ExceptionCategory, nativeCode = reason.NativeCode
        } : null
    });
}
