using System.Security.Cryptography;

namespace Pegasus.Cortex.Setup;

// Holds the actual parent image and its ancestors; it is a file-custody
// primitive, not independent proof of the bytes mapped into a process.
internal sealed class CortexRetainedInstallerImage : IDisposable
{
    private readonly List<IDisposable> held;
    private bool disposed;
    private CortexRetainedInstallerImage(List<IDisposable> held, long bytes, string sha256)
    { this.held = held; Bytes = bytes; Sha256 = sha256; }
    internal long Bytes { get; }
    internal string Sha256 { get; }

    internal static CortexRetainedInstallerImage Open(string imagePath)
    {
        var path = CortexAdmittedProductLease.RequireCanonicalPath(imagePath, allowVolumeRoot: false);
        if (!string.Equals(Path.GetFileName(path), "PegasusCortexInstaller.exe", StringComparison.Ordinal))
            throw new InvalidDataException("The retained installer image has an unexpected name.");
        var held = new List<IDisposable>();
        try
        {
            var ancestors = new Stack<string>();
            for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent)) ancestors.Push(parent);
            while (ancestors.TryPop(out var directory)) held.Add(CortexAdmittedProductLease.OpenDirectory(directory));
            var handle = CortexQuiescentDatabaseSnapshot.OpenRetainedEntry(path, 0x80000000);
            FileStream stream;
            try
            {
                CortexAdmittedProductLease.RequireKind(handle, directory: false);
                stream = new FileStream(handle, FileAccess.Read);
            }
            catch { handle.Dispose(); throw; }
            held.Add(stream);
            var bytes = stream.Length;
            if (bytes is <= 0 or > 512L * 1024 * 1024) throw new InvalidDataException("The installer image size is outside its bound.");
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (stream.Length != bytes) throw new IOException("The installer image changed while held.");
            return new(held, bytes, hash);
        }
        catch
        {
            for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
    }
}
