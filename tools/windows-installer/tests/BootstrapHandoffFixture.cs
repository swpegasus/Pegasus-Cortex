// Disposable Windows Sandbox integration fixture only. No product admission,
// certificate action, Setup launch or writes to any package file.
using Microsoft.Win32.SafeHandles;
using Pegasus.SetupBootstrap.Shared;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

internal sealed class BootstrapHandoffFixture(
    NativeHandoff parent, EmbeddedBootstrapIdentity.HeldStageFiles images,
    SafeFileHandle root, FileStream marker, string hash) : IQualifiedBootstrapContext
{
    private const string Source = @"C:\Program Files\PegasusHandoffFixture";
    public BootstrapProductRole Role => BootstrapProductRole.Cortex;
    public string KitSourceRoot => Source;
    public string StageRoot => parent.StagePath;
    public string InnerInstallerPath => images.Inner.Name;
    public string ManifestSha256 => hash;
    public long NativeParentStartFileTime => parent.ParentStartFileTime;

    public void RequireStillOwned()
    {
        parent.RequireStillOwned();
        if (root.IsClosed || root.IsInvalid || marker.SafeFileHandle.IsClosed) throw new InvalidDataException();
    }

    public void WithBorrowedCustodyHandles(Action<SafeHandle> inspect)
    {
        RequireStillOwned();
        inspect(root);
        inspect(marker.SafeFileHandle);
        inspect(images.Managed.SafeFileHandle);
        inspect(images.Inner.SafeFileHandle);
        inspect(parent.StageDirectoryHandle);
        RequireStillOwned();
    }

    private static int Main(string[] args)
    {
        int phase = 10;
        try
        {
            if (Environment.UserName != "WDAGUtilityAccount") return phase;
            phase = 11;
            using var handoff = NativeHandoff.Open(args);
            var outer = Path.Combine(Source, "PegasusCortexInstaller.exe");
            var command = "\"" + outer + "\" ";
            bool loss = handoff.OriginalCommandLine == command + "--test-owner-loss";
            if (handoff.ParentImagePath != outer || (!loss && handoff.OriginalCommandLine != command + "--test-normal")) return 12;
            phase = 13;
            var identity = EmbeddedBootstrapIdentity.ReadResourceData(handoff, outer, "handoff-test-1", BootstrapProductRole.Cortex);
            phase = 14;
            using var files = identity.HoldStageFiles(handoff);
            phase = 15;
            using var source = CreateFileW(Source, 0x80, 1, 0, 3, 0x02200000, 0);
            using var sample = File.OpenRead(Path.Combine(Source, "fixture.txt"));
            if (source.IsInvalid || sample.Length != "fixture-v1"u8.Length) return phase;
            var digest = SHA256.HashData(sample);
            if (!digest.SequenceEqual(SHA256.HashData("fixture-v1"u8))) return phase;
            var test = new BootstrapHandoffFixture(handoff, files, source, sample, Convert.ToHexString(digest).ToLowerInvariant());
            phase = 16;
            using var pipe = BootstrapControlPipe.Create();
            using var child = new Process { StartInfo = new ProcessStartInfo(test.InnerInstallerPath) {
                WorkingDirectory = test.StageRoot, UseShellExecute = false, Arguments = "/PEGASUS_BOOTSTRAP_PIPE=" + pipe.Name
            }};
            if (!child.Start()) return phase;
            try
            {
                phase = 17;
                using var stop = new CancellationTokenSource();
                var send = pipe.AdmitAndSendAsync(child, test, stop.Token);
                if (loss)
                {
                    send.GetAwaiter().GetResult();
                    phase = 18;
                    var clock = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(test.StageRoot, "guard.ready")))
                    {
                        if (child.HasExited || clock.Elapsed > TimeSpan.FromSeconds(20)) return phase;
                        Thread.Sleep(25);
                    }
                    // Abrupt self-exit after the guard confirms admission. The
                    // independent observer must see the source still locked.
                    Environment.Exit(73);
                }
                int exit = OriginalChildLifetime.Wait(child);
                stop.Cancel();
                send.GetAwaiter().GetResult();
                return exit;
            }
            finally { _ = OriginalChildLifetime.Wait(child); }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Handoff fixture phase {0}, {1}, {2:X8}", phase, error.GetType().Name, error.HResult);
            return phase;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa,
        uint disposition, uint flags, nint template);
}
