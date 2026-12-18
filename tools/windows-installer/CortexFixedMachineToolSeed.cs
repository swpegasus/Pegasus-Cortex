using System.Security.Cryptography;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Fixed SDK host and NuGet reader identity anchors only. This is NOT the full
// SDK/native/reference closure, compiler admission, or authority to start a
// build. The remaining closure must be retained separately before any stage.
internal sealed class CortexFixedMachineToolSeed : IDisposable
{
    internal sealed record ToolRow(string Role, string Path, long Bytes, string Sha256, string? AssemblyIdentity);
    private readonly object gate = new();
    private readonly List<IDisposable> held;
    private readonly IReadOnlyList<ToolRow> rows;
    private bool disposed, borrowing;
    private CortexFixedMachineToolSeed(List<IDisposable> held, IReadOnlyList<ToolRow> rows) { this.held = held; this.rows = rows; }

    internal static CortexFixedMachineToolSeed OpenFixed()
    {
        string programFiles = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), false);
        string root = Path.Combine(programFiles, "dotnet");
        string sdk = Path.Combine(root, "sdk", "10.0.404");
        var files = new[] {
            (Role: "dotnet-host", Path: Path.Combine(root, "dotnet.exe"), Name: "", Version: "", Token: ""),
            (Role: "sdk-nuget-packaging", Path: Path.Combine(sdk, "NuGet.Packaging.dll"), Name: "NuGet.Packaging", Version: "7.9.0.0", Token: "31bf3856ad364e35"),
            (Role: "sdk-nuget-frameworks", Path: Path.Combine(sdk, "NuGet.Frameworks.dll"), Name: "NuGet.Frameworks", Version: "7.9.0.0", Token: "31bf3856ad364e35"),
            (Role: "sdk-nuget-versioning", Path: Path.Combine(sdk, "NuGet.Versioning.dll"), Name: "NuGet.Versioning", Version: "7.9.0.0", Token: "31bf3856ad364e35"),
            (Role: "sdk-nuget-common", Path: Path.Combine(sdk, "NuGet.Common.dll"), Name: "NuGet.Common", Version: "7.9.0.0", Token: "31bf3856ad364e35"),
            (Role: "sdk-nuget-configuration", Path: Path.Combine(sdk, "NuGet.Configuration.dll"), Name: "NuGet.Configuration", Version: "7.9.0.0", Token: "31bf3856ad364e35"),
            (Role: "sdk-newtonsoft", Path: Path.Combine(sdk, "Newtonsoft.Json.dll"), Name: "Newtonsoft.Json", Version: "13.0.0.0", Token: "30ad4fe6b2a6aeed")
        };
        var held = new List<IDisposable>();
        var rows = new List<ToolRow>();
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach (var item in files) {
                string path = RetainedWindowsPath.RequireCanonicalPath(item.Path, false);
                var ancestors = new Stack<string>();
                for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent)) ancestors.Push(parent);
                while (ancestors.TryPop(out var parent)) {
                    if (!directories.Add(parent)) continue;
                    var dir = RetainedWindowsPath.OpenDirectory(parent);
                    try {
                        bool volumeRoot = string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(parent)!), StringComparison.OrdinalIgnoreCase);
                        CortexPublicationAccessPolicy.RequireHeldMachineTool(dir, ancestor: true, volumeRoot: volumeRoot);
                        held.Add(dir);
                    } catch { dir.Dispose(); throw; }
                }
                SafeFileHandle file = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
                FileStream stream;
                try {
                    RetainedWindowsPath.RequireKind(file, false);
                    CortexPublicationAccessPolicy.RequireHeldMachineTool(file, ancestor: false, volumeRoot: false);
                    stream = new FileStream(file, FileAccess.Read);
                } catch { file.Dispose(); throw; }
                held.Add(stream);
                long length = stream.Length;
                if (length is < 1 or > 128 * 1024 * 1024) throw new InvalidDataException("Fixed machine tool size is outside its bound.");
                string sha = Convert.ToHexStringLower(SHA256.HashData(stream));
                if (stream.Length != length) throw new IOException("A held machine tool changed during capture.");
                stream.Position = 0;
                string? identityText = null;
                if (item.Name.Length != 0) {
                    // Metadata inspection does not execute or load the SDK DLL.
                    var identity = AssemblyName.GetAssemblyName(path);
                    string token = Convert.ToHexStringLower(identity.GetPublicKeyToken() ?? []);
                    if (!string.Equals(identity.Name, item.Name, StringComparison.Ordinal) ||
                        !string.Equals(identity.Version?.ToString(), item.Version, StringComparison.Ordinal) ||
                        !string.Equals(token, item.Token, StringComparison.Ordinal) ||
                        !string.IsNullOrEmpty(identity.CultureName))
                        throw new InvalidDataException("Fixed SDK reader assembly identity differs from its declared contract.");
                    identityText = identity.FullName;
                }
                rows.Add(new(item.Role, path, length, sha, identityText));
            }
            return new(held, Array.AsReadOnly(rows.ToArray()));
        } catch (Exception original) {
            var failures = new List<Exception> { original };
            for (int i = held.Count - 1; i >= 0; --i) try { held[i].Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 1) throw new AggregateException("Machine tool capture and cleanup failed.", failures);
            throw;
        }
    }

    internal void Use(Action<IReadOnlyList<ToolRow>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Machine tool callbacks cannot be nested.");
            borrowing = true;
            try { action(rows); } finally { borrowing = false; }
        }
    }

    // Borrow the actual file and ancestor objects with their fixed role/path
    // rows under the same gate. The recipient must duplicate the OS handles
    // before returning; neither rows nor borrowed wrappers are authority.
    internal void WithBorrowedHandles(Action<IReadOnlyList<ToolRow>, IReadOnlyList<SafeHandle>, IReadOnlyList<SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Machine tool callbacks cannot be nested.");
            borrowing = true;
            try {
                var actual = held.Select(item => item switch {
                    FileStream file => (SafeHandle)file.SafeFileHandle,
                    SafeFileHandle directory => directory,
                    _ => throw new InvalidOperationException("Unexpected machine tool handle type.")
                }).ToArray();
                var fileHandles = held.OfType<FileStream>().Select(file => file.SafeFileHandle).ToArray();
                if (actual.Any(handle => handle.IsClosed || handle.IsInvalid)) throw new IOException("Machine tool custody is unavailable.");
                if (fileHandles.Length != rows.Count) throw new IOException("Machine tool file coordinates are inconsistent.");
                action(rows, Array.AsReadOnly(actual), Array.AsReadOnly(fileHandles));
            } finally { borrowing = false; }
        }
    }
    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Machine tool custody cannot be released inside its callback.");
            if (disposed) return;
            disposed = true;
            var failures = new List<Exception>();
            for (int i = held.Count - 1; i >= 0; --i) try { held[i].Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Machine tool custody release failed.", failures);
        }
    }
}
