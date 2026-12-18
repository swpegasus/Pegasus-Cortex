using System.Diagnostics;
using Pegasus.SetupBootstrap.Shared;

namespace Pegasus.Cortex.SetupBootstrap;

// Not yet a public entry. The caller must own setup for this entire method;
// cancellation of a pipe never cancels an entered trust executor.
internal static class CortexBootstrapCoordinator
{
    internal static int Run(CortexQualifiedSetup setup, CortexInstallerRequest request)
    {
        var context = (IQualifiedBootstrapContext)setup;
        using var control = BootstrapControlPipe.Create();
        using var trust = CortexTrustActionPipe.Create(control.Name);
        using var stop = new CancellationTokenSource();
        context.RequireStillOwned();
        var tail = request.ToNsisRawTail();
        var locator = "/PEGASUS_BOOTSTRAP_PIPE=" + control.Name;
        using var child = new Process { StartInfo = new ProcessStartInfo {
            FileName = context.InnerInstallerPath, WorkingDirectory = context.StageRoot, UseShellExecute = false,
            Arguments = tail.Length == 0 ? locator : locator + " " + tail
        }, EnableRaisingEvents = false };
        var associated = false;
        var observed = false;
        Task? guard = null;
        Task? trustTask = null;
        try
        {
            try
            {
                if (!child.Start()) throw new InvalidOperationException("The private installer did not start.");
                associated = true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                try { associated = !child.SafeHandle.IsInvalid && !child.SafeHandle.IsClosed; }
                catch (InvalidOperationException) { associated = false; }
                if (!associated) return 2;
                _ = OriginalChildLifetime.Wait(child); observed = true;
                return 3;
            }
            try { guard = control.AdmitAndSendAsync(child, context, stop.Token); }
            catch (Exception error) when (error is not OutOfMemoryException) { guard = Task.FromException(error); }
            try { trustTask = trust.ServeAsync(child, setup, stop.Token); }
            catch (Exception error) when (error is not OutOfMemoryException) { trustTask = Task.FromException(error); }

            int exit = OriginalChildLifetime.Wait(child);
            observed = true;
            stop.Cancel();
            try { guard.GetAwaiter().GetResult(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { try { trustTask.GetAwaiter().GetResult(); } catch (Exception drain) when (drain is not OutOfMemoryException) { } return 3; }
            try { trustTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (!trust.EnteredExecutor && trust.TerminalStatus < 0) { }
            catch (Exception error) when (error is not OutOfMemoryException) { return 3; }
            if (trust.EnteredExecutor && trust.TerminalStatus != 0) return 3;
            return exit;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Once an actual process handle is associated, a failure cannot be
            // described as definitely before dispatch.
            return associated ? 3 : 2;
        }
        finally
        {
            if (associated && !observed) _ = OriginalChildLifetime.Wait(child);
            stop.Cancel();
            // A trust executor that entered is synchronous under both leases;
            // await it even if the installer or response disappeared.
            if (guard is not null) try { guard.GetAwaiter().GetResult(); } catch (Exception error) when (error is not OutOfMemoryException) { }
            if (trustTask is not null) try { trustTask.GetAwaiter().GetResult(); } catch (Exception error) when (error is not OutOfMemoryException) { }
        }
    }
}
