#if CORTEX_REHEARSAL_SERVICE
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Pegasus.AgentOps.Engine;
using Pegasus.AgentOps.Protocol;
using Pegasus.Cortex.Product;

namespace Pegasus.AgentOps.Service;

// A rehearsal build has no production entry point. It exercises the actual
// Windows service lifetime and an authenticated status pipe without hosting PAO.
internal static class CortexRehearsalService
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var command, var id] || command is not ("--rehearsal-plan" or "--rehearsal-service") ||
            !Guid.TryParseExact(id, "N", out var instance) || instance == Guid.Empty || instance.ToString("N") != id)
            return 2;

        var plan = new RehearsalPlan(id);
        if (command == "--rehearsal-plan")
        {
            Console.WriteLine(JsonSerializer.Serialize(plan));
            return 0;
        }
        if (!WindowsServiceHelpers.IsWindowsService()) return 3;

        var settings = new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true };
        var builder = Host.CreateApplicationBuilder(settings);
        builder.Services.AddSingleton(plan);
        builder.Services.AddWindowsService(options => options.ServiceName = plan.ServiceName);
        builder.Logging.ClearProviders();
        builder.Services.AddHostedService<RehearsalWorker>();
        using var host = builder.Build();
        await host.RunAsync();
        return Environment.ExitCode;
    }

    private sealed record RehearsalPlan(string Instance)
    {
        public string ServiceName => $"PegasusCortex.Rehearsal.{Instance}";
        public string Account => $@"NT SERVICE\{ServiceName}";
        public string RegistryKey => $@"SOFTWARE\{ServiceName}";
        public string InstanceRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ServiceName);
        public string ProgramRoot => Path.Combine(InstanceRoot, "program");
        public string StateRoot => Path.Combine(InstanceRoot, "state");
        public string PipeName => $"Pegasus.Cortex.Rehearsal.{Instance}";
    }

    // Use the Win32 application-defined range (bit 29) so the controller
    // can distinguish startup failures even if it misses the live process.
    // No trace file or extra write permission is needed for the service SID.
    private enum Failure
    {
        Identity = 0x20000001, ImageLocation, ImageProtection, Registration,
        Configuration, StatePermissions, Pipe
    }

    private sealed class RehearsalWorker(RehearsalPlan plan, IHostApplicationLifetime lifetime,
        IHostLifetime hostLifetime) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var stage = Failure.Identity;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var serviceSid = (SecurityIdentifier)new NTAccount(plan.Account).Translate(typeof(SecurityIdentifier));
                if (identity.User != serviceSid) throw new UnauthorizedAccessException("The rehearsal requires its own Windows virtual service account.");

                stage = Failure.ImageLocation;
                var image = Environment.ProcessPath ?? throw new InvalidOperationException("The rehearsal image is unavailable.");
                if (!SamePath(image, Path.Combine(plan.ProgramRoot, "PegasusCortex.ExecutionService.exe")))
                    throw new InvalidDataException("The rehearsal is running from an unexpected directory.");
                stage = Failure.ImageProtection;
                CortexPrivilegedCodePath.RequireProtectedImage(plan.ProgramRoot, image);

                stage = Failure.Registration;
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var registration = machine.OpenSubKey(plan.RegistryKey, writable: false)
                    ?? throw new InvalidDataException("The rehearsal registration is absent.");
                RequireRegisteredPath(registration, "ProgramRoot", plan.ProgramRoot);
                RequireRegisteredPath(registration, "StateRoot", plan.StateRoot);

                stage = Failure.Configuration;
                var configuration = ServiceConfigurationLoader.Load(plan.StateRoot, Path.Combine(plan.StateRoot, "service.v1.json"));
                stage = Failure.Pipe;
                await AuthenticatedPipeHost.RunOperationsAsync(plan.PipeName, configuration.OwnerSid,
                    (request, peer, token) => ReadStatus(configuration.OwnerSid, request, peer, token), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (error is ServiceConfigurationException { Code: "service_state_acl_invalid" })
                    stage = Failure.StatePermissions;
                Environment.ExitCode = (int)stage;
                if (hostLifetime is WindowsServiceLifetime service) service.ExitCode = (int)stage;
                lifetime.StopApplication();
            }
        }

        private Task<OperationReceipt> ReadStatus(string ownerSid, OperationRequest request, LocalPeer peer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowed = peer.Sid == ownerSid && request.Op == "rehearsal-status" && !request.System &&
                request.Root is null && request.Body is null && request.Arg.Count == 0 &&
                request.ConnectionAuthority is null && request.ApplicationAuthority is null;
            return Task.FromResult(new OperationReceipt(allowed, Guid.NewGuid().ToString("N"), request.Rid ?? Guid.NewGuid().ToString("N"),
                allowed ? "done" : "failed", "rehearsal-status", allowed ? null : "invalid",
                Data: allowed ? new Dictionary<string, object?>
                {
                    ["instance"] = plan.Instance,
                    ["service"] = plan.ServiceName,
                    ["pid"] = Environment.ProcessId
                } : null));
        }

        private static void RequireRegisteredPath(RegistryKey registration, string name, string expected)
        {
            if (registration.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value ||
                registration.GetValueKind(name) != RegistryValueKind.String || !SamePath(expected, value))
                throw new InvalidDataException("The rehearsal registration does not match its isolated paths.");
        }

        private static bool SamePath(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
#endif
