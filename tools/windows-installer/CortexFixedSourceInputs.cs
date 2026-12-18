using System.Text.Json;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// The reviewed manifest is outside the Setup/Product compilation target, so
// this bootstrap source can pin it without a self-referential source hash.
// This is source custody only: it cannot authorize execution, package use or
// publication. A future fixed host must compile this exact reviewed source.
internal sealed class CortexFixedSourceInputs : IDisposable
{
    private const string ManifestSha256 = "2411605357037d8837731095a9ade392ee245300b10e8d30829b975a4d09f79d";
    private const int ManifestRows = 81;
    private readonly object gate = new();
    private readonly string root;
    private readonly RetainedBuildInputs manifest;
    private readonly RetainedBuildInputs files;
    private bool disposed, borrowing;
    private CortexFixedSourceInputs(string root, RetainedBuildInputs manifest, RetainedBuildInputs files) { this.root = root; this.manifest = manifest; this.files = files; }

    // sourceRoot is a locator only. The fixed externally reviewed manifest and
    // every actual held input must match; no caller file list or verdict enters.
    internal static CortexFixedSourceInputs OpenFixed(string sourceRoot)
    {
        string root = RetainedWindowsPath.RequireCanonicalPath(sourceRoot, false);
        string manifestPath = Path.Combine(root, "tools", "windows-installer", "CortexBuildSourceManifest.json");
        RetainedBuildInputs? manifest = null, files = null;
        try {
            manifest = RetainedBuildInputs.Open([manifestPath]);
            manifest.Use(rows => {
                if (rows.Count != 1 || rows[0].Sha256 != ManifestSha256 || rows[0].Bytes > 256 * 1024)
                    throw new InvalidDataException("The fixed source manifest differs from its reviewed pin.");
            });
            // The actual manifest file and ancestors remain held while this
            // same path is read, preventing write/delete/namespace replacement.
            byte[] bytes = File.ReadAllBytes(manifestPath);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var json = document.RootElement;
            RequireFields(json, "schema", "profile", "files");
            if (json.GetProperty("schema").GetString() != "pegasus.cortex.bootstrap.source/1" ||
                json.GetProperty("profile").GetString() != "setup-build-win-x64-framework-dependent")
                throw new InvalidDataException("The fixed source manifest identity is invalid.");
            var entries = json.GetProperty("files");
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != ManifestRows)
                throw new InvalidDataException("The fixed source manifest count is invalid.");
            var expected = new Dictionary<string, (long Bytes, string Sha)>(StringComparer.OrdinalIgnoreCase);
            string prefix = root + Path.DirectorySeparatorChar;
            foreach (var entry in entries.EnumerateArray()) {
                RequireFields(entry, "path", "bytes", "sha256");
                string relative = entry.GetProperty("path").GetString() ?? throw new InvalidDataException("A source coordinate is missing.");
                string sha = entry.GetProperty("sha256").GetString() ?? "";
                long length = entry.GetProperty("bytes").GetInt64();
                if (relative.Length is < 1 or > 200 || relative.StartsWith('/') || relative.Contains('\\') ||
                    relative.Split('/').Any(part => part is "" or "." or "..") ||
                    sha.Length != 64 || sha.Any(c => !char.IsAsciiHexDigitLower(c)) || length < 0)
                    throw new InvalidDataException("A fixed source row is invalid.");
                string path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)), false);
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !expected.TryAdd(path, (length, sha)))
                    throw new InvalidDataException("A fixed source coordinate escaped or collided.");
            }
            files = RetainedBuildInputs.Open(expected.Keys);
            files.Use(rows => {
                if (rows.Count != expected.Count) throw new InvalidDataException("The held source inventory differs from the fixed manifest.");
                foreach (var row in rows)
                    if (!expected.TryGetValue(row.Path, out var required) || row.Bytes != required.Bytes || row.Sha256 != required.Sha)
                        throw new InvalidDataException("A held source file differs from the fixed manifest.");
            });
            var result = new CortexFixedSourceInputs(root, manifest, files);
            manifest = null; files = null;
            return result;
        } catch (Exception original) {
            var failures = new List<Exception> { original };
            try { files?.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { manifest?.Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 1) throw new AggregateException("Fixed source admission and cleanup failed.", failures);
            throw;
        }
    }

    private static void RequireFields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A source manifest object is invalid.");
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateObject()) if (!names.Contains(item.Name, StringComparer.Ordinal) || !found.Add(item.Name))
            throw new InvalidDataException("A source manifest object has an unknown or duplicate field.");
        if (found.Count != names.Length) throw new InvalidDataException("A source manifest object is incomplete.");
    }

    internal void WithHeldFiles(Action<string, IReadOnlyList<RetainedBuildInput>, IReadOnlyList<System.Runtime.InteropServices.SafeHandle>, IReadOnlyList<Microsoft.Win32.SafeHandles.SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Source custody callbacks cannot be nested.");
            borrowing = true;
            try { files.WithBorrowedObjects((rows, all, heldFiles) => action(root, rows, all, heldFiles)); } finally { borrowing = false; }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (borrowing) throw new InvalidOperationException("Source custody cannot be released inside its callback.");
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            try { files.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { manifest.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Source custody release failed.", errors);
        }
    }
}
