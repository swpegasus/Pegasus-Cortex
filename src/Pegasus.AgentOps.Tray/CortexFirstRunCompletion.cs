using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pegasus.Cortex.Mcp.Hosting;
using Pegasus.Cortex.Product;

namespace Pegasus.AgentOps.Tray;

internal sealed record CortexFirstRunCompletionOptions(string PackageRoot, string? CodexHome);
internal sealed record CortexFirstRunCompletionResult(string State, string? ConnectionId = null, string? Issue = null);

// Public coordinates only. The selected Setup executable performs signed-package,
// installed-release, owner, target-file and Codex-closed admission before any effect.
internal sealed record CortexFirstRunPreflight(string Contract, int Version, bool Ok,
    string InstallRoot, string ReleaseVersion, string OwnerSid, string PackageRoot,
    string PackageManifestSha256, string CodexHome, bool RegistrationUnchanged,
    bool GuidanceUnchanged, string RegistrationOriginalSha256, string RegistrationResultSha256,
    string GuidanceOriginalSha256, string GuidanceResultSha256);

internal sealed record CortexFirstRunProgress(string Contract, int Version, CortexFirstRunPreflight Admission,
    string Stage, CortexMcpConnectionRequest? Request, string? SettingsSha256,
    string? CredentialGeneration, long? GrantRevision, string[] History, string? Issue = null, string? OriginalJobId = null);

internal interface ICortexFirstRunCompletionOperations : IDisposable
{
    Task<CortexFirstRunPreflight> PreflightAsync(CortexFirstRunCompletionOptions options, string? connectionId, CancellationToken token);
    CortexFirstRunProgress? ReadProgress(CortexFirstRunPreflight admission);
    void SaveProgress(CortexFirstRunProgress progress);
    CortexMcpSettings ReadSettings();
    Task<CortexMcpSetupResult> SetupAsync(CortexMcpSettings baseline, CancellationToken token);
    CortexMcpConnectionsSnapshot ReadConnections();
    CortexMcpConnectionDraft CreateConnection();
    Task<CortexMcpConnectionControlResult> ApproveAsync(CortexMcpConnectionRequest request, CancellationToken token);
    Task<bool> ConfigureAsync(CortexFirstRunCompletionOptions options, string connectionId, string feature, CancellationToken token);
    Task<bool> VerifyStatusAsync(Uri endpoint, string connectionId, string certificateSha256, CancellationToken token);
}

/// <summary>
/// One selected first-run action in the real ordinary Host. Existing certificate,
/// approval and Setup writers retain authority; this coordinator never writes TLS,
/// grants or Codex files itself. An interrupted mutation is never replayed.
/// </summary>
internal sealed class CortexFirstRunCompletion : IAsyncDisposable
{
    internal const string ProgressContract = "pegasus-cortex-first-run-completion";
    private readonly CortexFirstRunCompletionOptions options;
    private readonly Func<IDisposable> beginSetupOperation;
    private readonly ICortexFirstRunCompletionOperations operations;
    private readonly Action<CortexFirstRunCompletionResult>? observe;
    private CortexFirstRunProgress? progress;
    private CortexFirstRunCompletionResult result = new("pending");
    private CortexFirstRunCompletionDialog? dialog;
    private Task? ui;
    private int preparing;
    private int verifying;

    internal CortexFirstRunCompletion(CortexFirstRunCompletionOptions options, Func<IDisposable> beginSetupOperation)
        : this(options, beginSetupOperation, new NativeOperations()) { }

    internal CortexFirstRunCompletion(CortexFirstRunCompletionOptions options, Func<IDisposable> beginSetupOperation,
        ICortexFirstRunCompletionOperations operations, Action<CortexFirstRunCompletionResult>? observe = null)
    {
        this.options = options;
        this.beginSetupOperation = beginSetupOperation;
        this.operations = operations;
        this.observe = observe;
    }

    internal static CortexFirstRunCompletionOptions? ParseArguments(string[] args)
    {
        if (!args.Contains("--complete-setup", StringComparer.Ordinal)) return null;
        if (args is ["--complete-setup", "--package-root", var root])
            return new(PathArgument(root), null);
        if (args is ["--complete-setup", "--package-root", var package, "--codex-home", var home])
            return new(PathArgument(package), PathArgument(home));
        throw new ArgumentException("complete_setup_arguments_invalid: Use --complete-setup --package-root <absolute-root> [--codex-home <absolute-home>].");
    }

    private static string PathArgument(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\r', '\n', '\0', '"']) >= 0 ||
            !Path.IsPathFullyQualified(value)) throw new ArgumentException("complete_setup_arguments_invalid: Setup paths must be absolute.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (!StringComparer.OrdinalIgnoreCase.Equals(full, Path.TrimEndingDirectorySeparator(value)))
            throw new ArgumentException("complete_setup_arguments_invalid: Setup paths must be canonical.");
        CortexProductLayout.RequirePathBudget(full);
        return full;
    }

    internal async Task<CortexFirstRunCompletionResult> PrepareAsync(CancellationToken token)
    {
        var selected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui = TrayUiThread.RunAsync(() =>
        {
            dialog = new CortexFirstRunCompletionDialog(() => selected.TrySetResult(true), () => selected.TrySetResult(false));
            dialog.Show();
            return new ApplicationContext(dialog);
        }, token);
        var selection = await AwaitSelectionAsync(selected.Task, ui, token).ConfigureAwait(false);
        if (selection is not null) return Publish(selection.State, selection.Issue);
        return await PrepareCoreAsync(token).ConfigureAwait(false);
    }

    internal static async Task<CortexFirstRunCompletionResult?> AwaitSelectionAsync(Task<bool> selected, Task ui, CancellationToken token)
    {
        await Task.WhenAny(selected, ui).ConfigureAwait(false);
        if (ui.IsCompleted)
        {
            try { await ui.ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            { token.ThrowIfCancellationRequested(); return new("needs_review", Issue: "setup_ui_failed:" + error.GetType().Name); }
            token.ThrowIfCancellationRequested();
            return selected.IsCompletedSuccessfully && !selected.Result
                ? new("cancelled") : new("needs_review", Issue: "setup_ui_ended_before_completion");
        }
        token.ThrowIfCancellationRequested();
        return await selected.ConfigureAwait(false) ? null : new("cancelled");
    }

    internal async Task<CortexFirstRunCompletionResult> PrepareCoreAsync(CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref preparing, 1, 0) != 0) return Publish("needs_review", "setup_already_started");
        try
        {
            var admission = await operations.PreflightAsync(options, null, token).ConfigureAwait(false);
            ValidateAdmission(admission, options);
            progress = operations.ReadProgress(admission);
            if (progress is not null)
            {
                ValidateProgress(progress, admission);
                // A delivered helper or vault write may have completed after the
                // last observation. Only explicit review may reconcile its intent.
                if (progress.Stage.EndsWith("_started", StringComparison.Ordinal) || progress.Stage == "needs_review")
                    return Publish("needs_review", progress.Issue ?? "previous_step_requires_review");
            }
            else Save(new(ProgressContract, 1, admission, "preflight_ready", null, null, null, null, ["preflight_ready"]));

            using var ownership = beginSetupOperation();
            if (progress!.Stage == "preflight_ready")
            {
                var baseline = operations.ReadSettings();
                RequireLoopbackApplication(baseline);
                Advance("tls_started");
                var setup = await operations.SetupAsync(baseline, token).ConfigureAwait(false);
                if (setup.JobId is not null)
                {
                    if (!CortexMcpConnections.IsId(setup.JobId)) return Review("certificate_job_identity_invalid");
                    Save(progress with { OriginalJobId = setup.JobId });
                }
                if (!setup.Ok || !setup.TlsQualified || setup.RequiresReview || setup.Retry is not null)
                    return Review("certificate_setup_not_confirmed");
                var saved = operations.ReadSettings();
                RequireLoopbackApplication(saved, enabled: true);
                Save(progress with { SettingsSha256 = CortexMcpSetupWorkflow.Fingerprint(saved) });
                Advance("tls_ready");
            }
            RequireCurrentSettings();
            if (progress.Stage == "tls_ready")
            {
                var existing = operations.ReadConnections();
                if (existing.Pending.Length != 0 || existing.Store?.Connections.Length > 0)
                    return Review("existing_connections_require_explicit_selection");
                Advance("credential_started");
                var draft = operations.CreateConnection();
                var request = CortexMcpConnections.Validate(draft.Request);
                // Save the actual ID/digest/request before UAC. A failure here
                // leaves credential_started on disk, which forbids a second key.
                progress = progress with { Request = request };
                Save(progress);
                Advance("connection_created");
                if (draft.Warning is not null) return Review("public_request_retention_not_confirmed");
            }
            var exact = progress.Request ?? throw new InvalidDataException("The exact connection request is missing.");
            if (progress.Stage == "connection_created")
            {
                if (operations.ReadConnections().Store?.Connections.Any(item => item.Request.ConnectionId == exact.ConnectionId) == true)
                    return Review("connection_approval_requires_explicit_review");
                Advance("approval_started");
                var approved = await operations.ApproveAsync(exact, token).ConfigureAwait(false);
                if (!approved.Confirmed) return Review("ordinary_approval_not_confirmed");
                var grant = RequireGrant(exact, null, null);
                Save(progress with { CredentialGeneration = grant.CredentialGeneration, GrantRevision = grant.Revision });
                Advance("approved");
            }
            RequireGrant(exact, progress.CredentialGeneration, progress.GrantRevision);
            if (progress.Stage == "approved")
            {
                var fresh = await operations.PreflightAsync(options, exact.ConnectionId, token).ConfigureAwait(false);
                RequireSameAdmission(progress.Admission, fresh);
                Advance("registration_started");
                if (!await operations.ConfigureAsync(options, exact.ConnectionId, "registration", token).ConfigureAwait(false))
                    return Review("codex_registration_not_confirmed");
                Advance("registration_applied");
            }
            if (progress.Stage == "registration_applied")
            {
                var fresh = await operations.PreflightAsync(options, exact.ConnectionId, token).ConfigureAwait(false);
                RequireSameAdmission(progress.Admission, fresh);
                if (!fresh.RegistrationUnchanged) return Review("codex_registration_changed");
                Advance("guidance_started");
                if (!await operations.ConfigureAsync(options, exact.ConnectionId, "guidance", token).ConfigureAwait(false))
                    return Review("codex_guidance_not_confirmed");
                Advance("guidance_applied");
            }
            if (progress.Stage == "guidance_applied")
            {
                var final = await operations.PreflightAsync(options, exact.ConnectionId, token).ConfigureAwait(false);
                RequireSameAdmission(progress.Admission, final);
                if (!final.RegistrationUnchanged || !final.GuidanceUnchanged) return Review("codex_configuration_not_confirmed");
                Save(progress with { Admission = final });
                Advance("ready_for_listener_start");
            }
            RequireCurrentSettings();
            RequireGrant(exact, progress.CredentialGeneration, progress.GrantRevision);
            return progress.Stage is "ready_for_listener_start" or "complete"
                ? Publish("ready_for_listener_start") : Review("setup_stage_invalid");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (Operational(error))
        {
            // Never publish exception messages: native/HTTP exceptions can embed
            // paths or request details. Intent remains durable if review cannot save.
            return Review(error is OperationCanceledException ? "setup_interrupted" : "setup_not_confirmed");
        }
    }

    internal async Task ObserveSharedStartupAsync(CortexMcpHostState state, CancellationToken token)
    {
        if (result.State != "ready_for_listener_start" || progress?.Request is null ||
            Interlocked.CompareExchange(ref verifying, 1, 0) != 0) return;
        try
        {
            RequireCurrentSettings();
            var settings = state.StartupSettings ?? throw new InvalidDataException();
            RequireLoopbackApplication(settings, enabled: true);
            var expected = new UriBuilder("https", settings.ServerName, settings.Port, CortexMcpHostController.EndpointPath).Uri;
            if (state.Status != CortexMcpHostStatus.Ready || state.CurrentOwner != CortexMcpOwner.Application ||
                state.EffectiveOwner != CortexMcpOwner.Application || state.PendingRestart || state.Endpoint != expected ||
                state.TlsQualification?.Success != true || CortexMcpSetupWorkflow.Fingerprint(settings) != progress.SettingsSha256)
            { Publish("listener_not_ready", "selected_listener_not_ready"); return; }
            RequireGrant(progress.Request, progress.CredentialGeneration, progress.GrantRevision);
            var verified = await operations.VerifyStatusAsync(expected, progress.Request.ConnectionId,
                settings.ApplicationCertificate!.CertificateId, token).ConfigureAwait(false);
            RequireGrant(progress.Request, progress.CredentialGeneration, progress.GrantRevision);
            RequireCurrentSettings();
            if (!verified) { Publish("listener_not_ready", "authenticated_status_not_confirmed"); return; }
            Advance("complete");
            Publish("complete");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (Operational(error))
        { Publish("listener_not_ready", "authenticated_status_not_confirmed"); }
    }

    private CortexMcpConnectionGrant RequireGrant(CortexMcpConnectionRequest request, string? generation, long? revision)
    {
        var grant = operations.ReadConnections().Store?.Connections.SingleOrDefault(item => item.Request.ConnectionId == request.ConnectionId);
        if (grant is not { Enabled: true, FullControl: false } || grant.Request != request ||
            !CortexMcpConnections.IsId(grant.CredentialGeneration) || grant.Revision < 1 ||
            generation is null && revision is null && grant.Revision != 1 ||
            generation is not null && grant.CredentialGeneration != generation || revision is not null && grant.Revision != revision)
            throw new InvalidDataException("The exact ordinary connection grant changed.");
        return grant;
    }

    private void RequireCurrentSettings()
    {
        var current = operations.ReadSettings();
        RequireLoopbackApplication(current, enabled: true);
        if (CortexMcpSetupWorkflow.Fingerprint(current) != progress?.SettingsSha256)
            throw new InvalidDataException("The selected MCP settings changed.");
    }

    internal static void RequireLoopbackApplication(CortexMcpSettings settings, bool enabled = false)
    {
        settings = CortexMcpSettingsStore.Validate(settings);
        if (settings.Owner != CortexMcpOwner.Application || enabled && !settings.Enabled ||
            !IPAddress.TryParse(settings.BindAddress, out var address) || !IPAddress.IsLoopback(address) ||
            !new UriBuilder("https", settings.ServerName, settings.Port).Uri.IsLoopback || settings.AllowPrivateNetwork ||
            enabled && (settings.CertificateAuthority is not { Location: "LocalMachine", Store: "Root" } ||
                settings.ApplicationCertificate is not { Location: "CurrentUser", Store: "My" }))
            throw new InvalidDataException("First-run completion requires the loopback Application owner.");
    }

    internal static void ValidateAdmission(CortexFirstRunPreflight value, CortexFirstRunCompletionOptions selection)
    {
        if (value.Contract != "pegasus-cortex-complete-setup-preflight" || value.Version != 1 || !value.Ok ||
            !SamePath(value.PackageRoot, selection.PackageRoot) || selection.CodexHome is not null && !SamePath(value.CodexHome, selection.CodexHome) ||
            string.IsNullOrWhiteSpace(value.ReleaseVersion) || string.IsNullOrWhiteSpace(value.OwnerSid) ||
            !Hash(value.PackageManifestSha256) || !Hash(value.RegistrationOriginalSha256) || !Hash(value.RegistrationResultSha256) ||
            !Hash(value.GuidanceOriginalSha256) || !Hash(value.GuidanceResultSha256)) throw new InvalidDataException("Invalid setup preflight.");
        _ = PathArgument(value.InstallRoot); _ = PathArgument(value.CodexHome);
    }

    private static void RequireSameAdmission(CortexFirstRunPreflight original, CortexFirstRunPreflight current)
    {
        ValidateAdmission(current, new(original.PackageRoot, original.CodexHome));
        if (!SamePath(original.InstallRoot, current.InstallRoot) || original.ReleaseVersion != current.ReleaseVersion ||
            original.OwnerSid != current.OwnerSid || original.PackageManifestSha256 != current.PackageManifestSha256)
            throw new InvalidDataException("Setup admission changed.");
    }

    private static void ValidateProgress(CortexFirstRunProgress value, CortexFirstRunPreflight current)
    {
        string[] stages = ["preflight_ready", "tls_started", "tls_ready", "credential_started", "connection_created",
            "approval_started", "approved", "registration_started", "registration_applied", "guidance_started",
            "guidance_applied", "ready_for_listener_start", "complete", "needs_review"];
        if (value.Contract != ProgressContract || value.Version != 1 || value.Admission is null ||
            value.History is not { Length: > 0 and <= 32 } || !stages.Contains(value.Stage, StringComparer.Ordinal) ||
            value.History[^1] != value.Stage || value.History.Any(item => !stages.Contains(item, StringComparer.Ordinal)) ||
            value.Issue is { Length: > 96 } || value.OriginalJobId is not null && !CortexMcpConnections.IsId(value.OriginalJobId))
            throw new InvalidDataException("Invalid first-run progress.");
        RequireSameAdmission(value.Admission, current);
        if (value.Request is not null) CortexMcpConnections.Validate(value.Request);
        if (value.SettingsSha256 is not null && !Hash(value.SettingsSha256)) throw new InvalidDataException();
    }

    private void Advance(string stage) => Save(progress! with { Stage = stage, History = [.. progress!.History, stage], Issue = null });
    private void Save(CortexFirstRunProgress value) { operations.SaveProgress(value); progress = value; Publish(value.Stage, value.Issue); }
    private CortexFirstRunCompletionResult Review(string issue)
    {
        if (progress is not null && progress.Stage != "needs_review")
        {
            try { Save(progress with { Stage = "needs_review", History = [.. progress.History, "needs_review"], Issue = issue }); }
            catch (Exception error) when (Operational(error)) { /* Keep the earlier durable intent and exact ID; no replay. */ }
        }
        return Publish("needs_review", issue);
    }
    private CortexFirstRunCompletionResult Publish(string state, string? issue = null)
    {
        result = new(state, progress?.Request?.ConnectionId, issue);
        try { observe?.Invoke(result); } catch (Exception error) when (Operational(error)) { }
        dialog?.Report(result);
        return result;
    }
    internal static bool SamePath(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);
    internal static bool Hash(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool Operational(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or Win32Exception or JsonException or CryptographicException or OperationCanceledException or
        HttpRequestException or NotSupportedException or System.Security.SecurityException or OverflowException or KeyNotFoundException or FormatException;

    public async ValueTask DisposeAsync()
    {
        dialog?.CloseOwned();
        if (ui is not null) try { await ui.ConfigureAwait(false); } catch (Exception error) when (Operational(error)) { }
        operations.Dispose();
    }

    private sealed class NativeOperations : ICortexFirstRunCompletionOperations
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
        private readonly CortexMcpConnectionsControl connections = new();
        private CortexProductLayout? layout;
        private string? setup;
        private string? setupSha;
        private string? progressPath;
        private FileStream? progressLock;
        private byte[]? expectedProgress;

        public async Task<CortexFirstRunPreflight> PreflightAsync(CortexFirstRunCompletionOptions options, string? connectionId, CancellationToken token)
        {
            var installed = CortexMcpSettingsControl.ResolveInstalledHost();
            layout ??= CortexProductLayout.ResolveCurrent();
            using var identity = WindowsIdentity.GetCurrent();
            if (!SamePath(installed.Root, layout.InstallRoot) || layout.OwnerSid != identity.User?.Value ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || Process.GetCurrentProcess().SessionId <= 0)
                throw new UnauthorizedAccessException();
            setup ??= Path.Combine(installed.Root, CortexProductCatalogV1.StableRolePaths["setup"].Replace('/', Path.DirectorySeparatorChar));
            CortexPrivilegedCodePath.RequireProtectedImage(installed.Root, setup);
            using var held = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexStringLower(SHA256.HashData(held));
            if (setupSha is not null && setupSha != hash) throw new InvalidDataException("Setup image changed.");
            setupSha = hash;
            var args = new List<string> { "complete-setup-preflight", options.PackageRoot, "--install-root", installed.Root };
            if (options.CodexHome is not null) args.AddRange(["--codex-home", options.CodexHome]);
            if (connectionId is not null) args.AddRange(["--connection", connectionId]);
            var start = new ProcessStartInfo(setup) { UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(setup)! };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start) ?? throw new IOException("Setup preflight did not start.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var output = ReadBoundedAsync(child.StandardOutput.BaseStream, 16_384, timeout.Token);
                var errors = ReadBoundedAsync(child.StandardError.BaseStream, 4096, timeout.Token);
                await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var bytes = await output.ConfigureAwait(false);
                _ = await errors.ConfigureAwait(false);
                if (child.ExitCode != 0) throw new InvalidDataException("Setup preflight refused.");
                UniqueJson(bytes);
                var result = JsonSerializer.Deserialize<CortexFirstRunPreflight>(bytes, Json) ?? throw new InvalidDataException();
                ValidateAdmission(result, options);
                if (!SamePath(result.InstallRoot, installed.Root) || result.OwnerSid != layout.OwnerSid ||
                    result.ReleaseVersion != CortexProductCatalogV1.ReadExact(layout.ActiveCatalogPath).ReleaseVersion)
                    throw new InvalidDataException("Setup preflight does not match this installation.");
                return result;
            }
            catch
            {
                // This is our read-only preflight child, never a delivered mutation.
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
                throw;
            }
        }

        public CortexFirstRunProgress? ReadProgress(CortexFirstRunPreflight admission)
        {
            if (layout is null) throw new InvalidOperationException();
            CortexUserStateDirectories.EnsureExecution(layout);
            progressPath ??= Path.Combine(layout.TrayStateDirectory, "first-run-completion.v1.json");
            var lockPath = Path.Combine(layout.TrayStateDirectory, "first-run-completion.lock");
            CortexProductLayout.RequirePathBudget(progressPath); CortexProductLayout.RequirePathBudget(lockPath);
            CortexProductLayout.RejectExistingReparseComponents(lockPath);
            if (progressLock is null)
            {
                if (!File.Exists(lockPath)) using (CreatePrivate(lockPath)) { }
                RequirePrivate(lockPath);
                progressLock = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            if (!File.Exists(progressPath)) { expectedProgress = null; return null; }
            RequirePrivate(progressPath);
            var bytes = ReadFile(progressPath, 32_768);
            UniqueJson(bytes);
            expectedProgress = bytes;
            return JsonSerializer.Deserialize<CortexFirstRunProgress>(bytes, Json) ?? throw new InvalidDataException();
        }

        public void SaveProgress(CortexFirstRunProgress value)
        {
            if (progressLock is null || progressPath is null || layout is null || value.History.Length > 32)
                throw new InvalidOperationException();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
            if (bytes.Length > 32_768) throw new InvalidDataException();
            var exists = File.Exists(progressPath);
            if (exists != (expectedProgress is not null)) throw new InvalidDataException("First-run progress changed.");
            if (exists)
            {
                RequirePrivate(progressPath);
                if (!ReadFile(progressPath, 32_768).AsSpan().SequenceEqual(expectedProgress))
                    throw new InvalidDataException("First-run progress changed.");
            }
            var temporary = progressPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            CortexProductLayout.RequirePathBudget(temporary);
            try
            {
                using (var output = CreatePrivate(temporary)) { output.Write(bytes); output.Flush(true); }
                if (exists) File.Replace(temporary, progressPath, null);
                else File.Move(temporary, progressPath, false);
                RequirePrivate(progressPath);
                expectedProgress = bytes;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private FileStream CreatePrivate(string path) => new FileInfo(path).Create(FileMode.CreateNew,
            FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize,
            FileShare.None, 4096, FileOptions.None,
            CortexUserStateDirectories.CreateWindowsUserFileSecurity(new SecurityIdentifier(layout!.OwnerSid)));
        private void RequirePrivate(string path)
        {
            CortexProductLayout.RejectExistingReparseComponents(path);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new InvalidDataException();
            CortexUserStateDirectories.RequireWindowsUserStateAccess(new FileInfo(path).GetAccessControl(), new SecurityIdentifier(layout!.OwnerSid));
        }
        public CortexMcpSettings ReadSettings() => CortexMcpSettingsControl.ReadCurrent();
        public Task<CortexMcpSetupResult> SetupAsync(CortexMcpSettings baseline, CancellationToken token) =>
            new CortexMcpSetupControl().SetupAsync(new(baseline, true, CortexMcpOwner.Application), token);
        public CortexMcpConnectionsSnapshot ReadConnections() => connections.Read();
        public CortexMcpConnectionDraft CreateConnection() => connections.Create("Codex", "OpenAI Codex", null);
        public Task<CortexMcpConnectionControlResult> ApproveAsync(CortexMcpConnectionRequest request, CancellationToken token) =>
            connections.ApproveAsync(request, 0, false, token);

        public async Task<bool> ConfigureAsync(CortexFirstRunCompletionOptions options, string connectionId, string feature, CancellationToken token)
        {
            if (layout is null || setup is null || feature is not ("registration" or "guidance") || !CortexMcpConnections.IsId(connectionId))
                throw new InvalidOperationException();
            using var held = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexStringLower(SHA256.HashData(held)) != setupSha) throw new InvalidDataException();
            var start = new ProcessStartInfo(setup) { UseShellExecute = true, Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(setup)! };
            foreach (var arg in new[] { "configure-codex-feature", options.PackageRoot, "--install-root", layout.InstallRoot,
                "--feature", feature, "--action", "install" }) start.ArgumentList.Add(arg);
            if (feature == "registration") { start.ArgumentList.Add("--connection"); start.ArgumentList.Add(connectionId); }
            if (options.CodexHome is not null) { start.ArgumentList.Add("--codex-home"); start.ArgumentList.Add(options.CodexHome); }
            token.ThrowIfCancellationRequested();
            using var child = Process.Start(start);
            if (child is null) return false;
            // A closed/cancelled progress window cannot cancel delivered UAC work.
            await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return child.ExitCode == 0;
        }

        public Task<bool> VerifyStatusAsync(Uri endpoint, string connectionId, string certificateSha256, CancellationToken token) =>
            // Status versions the semantic component, not the package/transport.
            VerifyHttpStatusAsync(endpoint, connectionId, CortexLocalProductCommands.Version, certificateSha256,
                CortexMcpClientCredentials.ReadHeaderJson, token);
        public void Dispose() => progressLock?.Dispose();

        internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken token)
        {
            using var output = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) return output.ToArray();
                if (output.Length + read > maximum) throw new InvalidDataException("Bounded setup response exceeded its limit.");
                output.Write(buffer, 0, read);
            }
        }
        private static byte[] ReadFile(string path, int maximum)
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 || input.Length > maximum) throw new InvalidDataException();
            var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes); return bytes;
        }
    }

    internal static void UniqueJson(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 32 });
        Check(document.RootElement);
        static void Check(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject()) { if (!names.Add(property.Name)) throw new JsonException(); Check(property.Value); }
            }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Check(item);
        }
    }

    internal static bool AcceptServerCertificate(string expectedSha256, string actualSha256, SslPolicyErrors errors) =>
        errors == SslPolicyErrors.None && Hash(expectedSha256) && actualSha256 == expectedSha256;

    internal static async Task<bool> VerifyHttpStatusAsync(Uri endpoint, string connectionId, string expectedStatusVersion, string certificateSha256,
        Func<string, string> readHeaders, CancellationToken token, HttpMessageHandler? fixtureHandler = null)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "https" || !endpoint.IsLoopback || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != CortexMcpHostController.EndpointPath ||
            !CortexMcpConnections.IsId(connectionId) || !Hash(certificateSha256)) throw new InvalidDataException();
        // Require normal Windows TLS trust AND the admitted startup leaf identity.
        // The callback cannot accept a chain/name error or an arbitrary response pin.
        // The vault header remains in this local client only; never print a request
        // or exception message, persist a session ID, or invoke a helper subprocess.
        using var handler = fixtureHandler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => certificate is not null &&
                AcceptServerCertificate(certificateSha256, Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256)), errors)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        string? session = null;
        var protocol = "2025-11-25";
        using var headerJson = JsonDocument.Parse(readHeaders(connectionId));
        if (headerJson.RootElement.EnumerateObject().Count() != 1 ||
            !headerJson.RootElement.TryGetProperty("Authorization", out var header) || header.ValueKind != JsonValueKind.String)
            throw new InvalidDataException();
        var authorization = header.GetString()!;
        if (!authorization.StartsWith("Bearer " + connectionId + ".", StringComparison.Ordinal) || authorization.Length != 83)
            throw new InvalidDataException();
        try
        {
            using (var initialized = await Send(HttpMethod.Post, new { jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new { protocolVersion = protocol, capabilities = new { }, clientInfo = new { name = "Cortex first-run", version = "1" } } }).ConfigureAwait(false))
            {
                if (!initialized.Headers.TryGetValues("Mcp-Session-Id", out var ids)) throw new InvalidDataException();
                session = ids.Single();
                if (!CortexMcpConnections.IsId(session)) throw new InvalidDataException();
                var root = await ReadRpc(initialized, 1).ConfigureAwait(false);
                var negotiated = root.GetProperty("result");
                protocol = negotiated.GetProperty("protocolVersion").GetString() ?? throw new InvalidDataException();
                if (protocol is not ("2025-11-25" or "2025-06-18" or "2025-03-26")) throw new InvalidDataException();
            }
            using (var notification = await Send(HttpMethod.Post, new { jsonrpc = "2.0", method = "notifications/initialized" }).ConfigureAwait(false))
                if (notification.StatusCode != HttpStatusCode.Accepted) return false;
            using var status = await Send(HttpMethod.Post, new { jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "cortex_status", arguments = new { } } }).ConfigureAwait(false);
            var response = await ReadRpc(status, 2).ConfigureAwait(false);
            var tool = response.GetProperty("result");
            if (!tool.TryGetProperty("isError", out var isError) || isError.ValueKind != JsonValueKind.False ||
                !tool.TryGetProperty("structuredContent", out var structured)) return false;
            return structured.TryGetProperty("state", out var state) && state.GetString() == "ready" &&
                structured.TryGetProperty("version", out var version) && version.GetString() == expectedStatusVersion &&
                structured.TryGetProperty("product", out var product) && product.GetString() == "Pegasus Cortex";
        }
        finally
        {
            if (session is not null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var request = new HttpRequestMessage(HttpMethod.Delete, endpoint);
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
                request.Headers.Add("Mcp-Session-Id", session); request.Headers.Add("MCP-Protocol-Version", protocol);
                using var closed = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cleanup.Token).ConfigureAwait(false);
                if (closed.StatusCode != HttpStatusCode.NoContent)
                    throw new InvalidDataException("Owned MCP session cleanup was not confirmed.");
            }
        }

        async Task<HttpResponseMessage> Send(HttpMethod method, object? body)
        {
            using var request = new HttpRequestMessage(method, endpoint);
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (session is not null) { request.Headers.Add("Mcp-Session-Id", session); request.Headers.Add("MCP-Protocol-Version", protocol); }
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        }
        async Task<JsonElement> ReadRpc(HttpResponseMessage response, int id)
        {
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new InvalidDataException();
            var bytes = await NativeOperations.ReadBoundedAsync(await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false), 65_536, deadline.Token).ConfigureAwait(false);
            UniqueJson(bytes);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("jsonrpc").GetString() != "2.0" ||
                root.GetProperty("id").GetInt32() != id || root.TryGetProperty("error", out _) || !root.TryGetProperty("result", out _))
                throw new InvalidDataException();
            return root.Clone();
        }
    }
}

internal sealed class CortexFirstRunCompletionDialog : Form
{
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(550, 0), Text = "Ready to set up." };
    private readonly Label connection = new() { AutoSize = true, MaximumSize = new Size(550, 0) };
    private readonly Button start = new() { Text = "Set up Cortex and Codex", AutoSize = true };
    private readonly Button close = new() { Text = "Cancel", AutoSize = true };
    private bool running;
    private bool ownedClose;
    private readonly Action cancelled;

    internal CortexFirstRunCompletionDialog(Action begin, Action cancelled)
    {
        this.cancelled = cancelled;
        Text = "Complete Cortex setup"; ClientSize = new Size(600, 275); MinimumSize = Size;
        StartPosition = FormStartPosition.CenterScreen; MaximizeBox = false;
        var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(18) };
        body.Controls.Add(new Label { AutoSize = true, Font = new Font(Font, FontStyle.Bold), Text = "Set up this computer" });
        body.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(550, 0), Margin = new Padding(3, 8, 3, 12),
            Text = "Create this computer's local HTTPS certificates, trust its public CA in Windows, approve an ordinary Codex connection, and install Codex configuration and guidance. Close Codex first. Windows will ask for the selected protected changes. Full control stays off." });
        body.Controls.Add(status); body.Controls.Add(connection);
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.Add(start); buttons.Controls.Add(close); body.Controls.Add(buttons); Controls.Add(body);
        start.Click += (_, _) => { if (running) return; running = true; start.Enabled = false; close.Text = "Hide"; begin(); };
        close.Click += (_, _) => { if (running) Hide(); else Close(); };
        FormClosing += (_, e) => { if (!ownedClose && running) { e.Cancel = true; Hide(); } else cancelled(); };
    }

    internal void Report(CortexFirstRunCompletionResult value)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke((Action)(() =>
        {
            if (IsDisposed || Disposing) return;
            status.Text = value.State switch
            {
                "complete" => "Setup complete. The normal shared HTTPS listener answered authenticated Cortex status. Reopen Codex to load the connection.",
                "ready_for_listener_start" => "Configuration is saved. Waiting for the normal shared listener and authenticated status check.",
                "needs_review" => "Setup needs review. Completed work and the original connection are retained; no step was replayed. Review Shared MCP and Connections & access in Settings before another attempt.",
                "listener_not_ready" => "Configuration is saved, but the selected listener's authenticated readiness is not confirmed.",
                _ => "Setup: " + value.State.Replace('_', ' ')
            };
            connection.Text = (value.ConnectionId is null ? "" : "Connection ID: " + value.ConnectionId) +
                (value.Issue is null ? "" : "\nIssue: " + value.Issue);
            if (value.State is "complete" or "needs_review" or "listener_not_ready" or "cancelled")
            { running = false; start.Enabled = false; close.Text = "Close"; }
        })); } catch (InvalidOperationException) { }
    }
    internal void CloseOwned()
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke((Action)(() => { ownedClose = true; Close(); })); } catch (InvalidOperationException) { }
    }
}
