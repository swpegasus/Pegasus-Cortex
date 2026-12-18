using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Mechanical copy from an already admitted held object. Neither the supplied
// identity nor the resulting file is package, source, or execution authority.
internal static class CortexPinnedBuildCopy
{
    internal static FileStream Create(string target, SafeFileHandle source, long bytes, string sha256)
    {
        var writer = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        FileStream? transitional = null, pinned = null, result = null;
        Exception? failure = null;
        try {
            RetainedWindowsPath.RequireKind(writer.SafeFileHandle, false);
            CortexPublicationAccessPolicy.RequireHeldObject(writer.SafeFileHandle);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536]; long offset = 0;
            while (offset < bytes) {
                int take = checked((int)Math.Min(buffer.Length, bytes - offset));
                int read = RandomAccess.Read(source, buffer.AsSpan(0, take), offset);
                if (read <= 0) throw new EndOfStreamException("A held input ended during the private copy.");
                writer.Write(buffer, 0, read); sha.AppendData(buffer, 0, read); offset += read;
            }
            if (Convert.ToHexStringLower(sha.GetHashAndReset()) != sha256)
                throw new InvalidDataException("A held input differs during the private copy.");
            writer.Flush(flushToDisk: true);
            transitional = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            RetainedWindowsPath.RequireKind(transitional.SafeFileHandle, false);
            CortexBuildContextIdentity.RequireSameFile(writer.SafeFileHandle, transitional.SafeFileHandle);
            writer.Dispose();
            pinned = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            RetainedWindowsPath.RequireKind(pinned.SafeFileHandle, false);
            CortexPublicationAccessPolicy.RequireHeldObject(pinned.SafeFileHandle);
            CortexBuildContextIdentity.RequireSameFile(transitional.SafeFileHandle, pinned.SafeFileHandle);
            result = pinned; pinned = null;
        } catch (Exception error) { failure = error; }
        finally {
            var errors = new List<Exception>();
            try { pinned?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { transitional?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { writer.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (failure is not null || errors.Count != 0) {
                if (failure is not null) errors.Insert(0, failure);
                try { result?.Dispose(); } catch (Exception error) { errors.Add(error); }
                throw new AggregateException("Private input copy or cleanup failed.", errors);
            }
        }
        return result ?? throw new InvalidOperationException("The private input copy was not retained.");
    }
}
