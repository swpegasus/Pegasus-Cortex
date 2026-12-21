global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;

using System.Text;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.InstallerBuild;

// Used only by the private installer builder. The calling script owns the
// source/SDK and package admission policy. The job owner holds duplicates of
// the actual opened files and directories across every compiler descendant.
public sealed class BootstrapBuild : IDisposable
{
    private sealed class Lease(RetainedBuildInputs files) : IBuildAdmissionLifetime
    {
        public void RequireHeld() => files.Use(rows => {
            if (rows.Count == 0) throw new InvalidDataException("Missing compiler inputs.");
        });
    }

    private readonly RetainedBuildInputs inputs;
    private readonly Lease lease;
    private readonly object gate = new();
    private bool consumed;
    private OwnedBuildProcess? active;

    public BootstrapBuild(string[] files)
    {
        inputs = RetainedBuildInputs.Open(files);
        lease = new Lease(inputs);
    }

    public void CheckPin(string path, string expected)
    {
        inputs.Use(rows => {
            var actual = rows.Single(r => StringComparer.OrdinalIgnoreCase.Equals(r.Path, path));
            if (!StringComparer.OrdinalIgnoreCase.Equals(expected, actual.Sha256))
                throw new InvalidDataException("The held build input differs from the reviewed digest.");
        });
    }

    private static Dictionary<string, string> ToolEnvironment()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] { "SystemRoot", "SystemDrive", "WINDIR", "TEMP", "TMP", "ProgramData",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)",
            "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "USERNAME",
            "USERDOMAIN", "COMPUTERNAME", "HOMEDRIVE", "HOMEPATH", "ALLUSERSPROFILE", "PUBLIC", "PATHEXT" })
            if (Environment.GetEnvironmentVariable(name) is string value) result.Add(name, value);
        result["ComSpec"] = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        result["PATH"] = Environment.SystemDirectory + ";" + result["SystemRoot"] + ";" +
            Path.Combine(result["ProgramFiles"], "dotnet");
        result["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        result["MSBUILDDISABLENODEREUSE"] = "1";
        return result;
    }

    public void Run(string tool, string[] arguments, string directory)
    {
        lock (gate)
        {
            if (consumed) throw new InvalidOperationException("A compiler invocation cannot be replayed.");
            consumed = true;
            var id = Guid.NewGuid();
            OwnedBuildStart start;
            try { start = OwnedBuildProcess.Start(id, tool, arguments, directory, ToolEnvironment(), inputs, lease); }
            finally { active = OwnedBuildProcess.FindFor(id, lease); }
            if (active is null || !ReferenceEquals(active, start.Owner))
                throw new InvalidOperationException("Compiler process creation failed: " + start.ErrorCode);

            var observed = active.Observe(TimeSpan.FromMinutes(30), CancellationToken.None);
            bool uncertain = observed.State == OwnedBuildState.Unknown;
            // Do not release the input handles while the original job is still
            // live, including after a failed wait or a timeout stop request.
            while (observed.State == OwnedBuildState.Unknown)
            {
                Thread.Sleep(500);
                observed = active.Observe(TimeSpan.FromMinutes(1), CancellationToken.None);
            }
            active.Dispose();
            active = null;
            if (uncertain || start.State != OwnedBuildState.Running || observed.State != OwnedBuildState.Completed ||
                observed.ExitCode != 0 || observed.CleanupErrors.Count != 0 ||
                observed.StdoutTruncated || observed.StderrTruncated)
            {
                var trace = Encoding.UTF8.GetString(observed.Stdout) + Encoding.UTF8.GetString(observed.Stderr);
                throw new InvalidOperationException($"Installer compile failed ({observed.State}, {observed.ExitCode}, " +
                    $"start {observed.StartError}, uncertain {uncertain}). " + trace[Math.Max(0, trace.Length - 1600)..]);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            // In an unexpected observation exception the registered job owner
            // still roots its lease. Never dispose the live cohort under it.
            if (active is null) inputs.Dispose();
        }
    }
}
