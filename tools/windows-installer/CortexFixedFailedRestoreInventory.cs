using System.Text.Json;
using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Each named factory selects one exact diagnostic expected-byte plan for a
// terminated task-owned restore. Neither receipt grants file identity or build authority.
internal sealed class CortexFixedFailedRestoreInventory : IDisposable
{
    private sealed record ExpectedReceipt(string FileName, int Bytes, string Sha256,
        int ParentPid, string ParentStartUtc, string DriverSha256, string ObservationInputId,
        int ExitCode, string? PackageCaptureInputId, string? BuildInputCaptureInputId,
        string? BuildObservationInputId, string? OutputCaptureInputId, string? OutputCaptureState,
        string? ManagedPlanInputId, string? ManagedPlanDiagnosticSha256, int FileCount, int DirectoryCount);

    private static readonly ExpectedReceipt Failed = new(
        "CortexFailedRestoreInventory.json", 53411, "7f6db738bb48c3d848fa3c554c8e5ee49e09293a88829857793a2d40cbec4878",
        22492, "2026-11-29T21:20:03.5741146Z", "44cfbf136a318dac4184a5d7a37769e0d524d101c86dfe16e84d38652fd6a460",
        "2ad6b5336f4e4622819205c9c35492c1", 1, null, null, null, null, null, null, null, 234, 132);
    private static readonly ExpectedReceipt Successful = new(
        "CortexManagedPlanBuildInventory.json", 263971, "49eae615cf6bf03ba09bd5a29fe72946019b02c4e4e7b8750c604a38fd98610d",
        17936, "2026-11-30T04:17:39.2457534Z", "d9eb8016a5e2786bc953b398877f342544c0db0c8b3bcfb728c22ea8a659fb79",
        "626b095c0de646a89b461ab794d56853", 0, "2e94ef9b9a2f43e6955d6cfaf682dc33", "6ee25204e6134a1d84aadcf346d28501",
        "70a1107c32524caf916c6fd80ea6c25a", "c9f6fc2ec76b4d3e9955ddade71db386", "AdmittedClosedEleven",
        "b2c7af4bac7d4784ae49f00b44bd0d34", "a77780176329b3d9049c5f9c02cf4793ee5035fe5d76603c210b7483205ac142", 931, 183);

    private readonly RetainedBuildInputs receipt;
    internal IReadOnlyDictionary<string, (long Bytes, string Sha)> Files { get; }
    internal IReadOnlySet<string> Directories { get; }

    private CortexFixedFailedRestoreInventory(RetainedBuildInputs receipt,
        Dictionary<string, (long Bytes, string Sha)> files, HashSet<string> directories)
    { this.receipt = receipt; Files = files; Directories = directories; }

    internal static CortexFixedFailedRestoreInventory OpenFixed(string sourceRoot, string work)
        => OpenCore(sourceRoot, work, Failed);

    internal static CortexFixedFailedRestoreInventory OpenSuccessfulFixed(string sourceRoot, string work)
        => OpenCore(sourceRoot, work, Successful);

    private static CortexFixedFailedRestoreInventory OpenCore(string sourceRoot, string work, ExpectedReceipt expected)
    {
        string root = RetainedWindowsPath.RequireCanonicalPath(sourceRoot, false);
        work = RetainedWindowsPath.RequireCanonicalPath(work, false);
        string path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, "artifacts", "build", "current", expected.FileName), false);
        RetainedBuildInputs? receipt = null;
        try {
            receipt = RetainedBuildInputs.Open([path]);
            receipt.Use(rows => {
                if (rows.Count != 1 || rows[0].Bytes != expected.Bytes || rows[0].Sha256 != expected.Sha256)
                    throw new InvalidDataException("The fixed restore inventory differs from its recorded bytes.");
            });
            var bytes = new byte[expected.Bytes];
            receipt.WithBorrowedObjects((rows, _, handles) => {
                if (rows.Count != 1 || handles.Count != 1 || RandomAccess.GetLength(handles[0]) != bytes.Length)
                    throw new InvalidDataException("The retained restore inventory length changed.");
                int offset = 0;
                while (offset < bytes.Length) {
                    int read = RandomAccess.Read(handles[0], bytes.AsSpan(offset), offset);
                    if (read <= 0) throw new EndOfStreamException("The retained restore inventory is incomplete.");
                    offset += read;
                }
                if (RandomAccess.GetLength(handles[0]) != bytes.Length)
                    throw new InvalidDataException("The retained restore inventory length changed.");
            });
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var json = document.RootElement;
            string[] fields = ["schema", "parentPid", "parentStartUtc", "driverSha256", "observationInputId", "observedState", "observedExitCode", "scope", "directories", "files"];
            RequireFields(json, expected.PackageCaptureInputId is null ? fields : [.. fields, "packageCaptureInputId", "buildInputCaptureInputId",
                "buildObservationInputId", "outputCaptureInputId", "outputCaptureState", "managedPlanInputId", "managedPlanDiagnosticSha256"]);
            if (json.GetProperty("schema").GetString() != "pegasus.cortex.owned-restore-recovery-inventory/1" ||
                json.GetProperty("parentPid").GetInt32() != expected.ParentPid || json.GetProperty("parentStartUtc").GetString() != expected.ParentStartUtc ||
                json.GetProperty("driverSha256").GetString() != expected.DriverSha256 ||
                json.GetProperty("observationInputId").GetString() != expected.ObservationInputId ||
                json.GetProperty("observedState").GetString() != "Completed" || json.GetProperty("observedExitCode").GetInt32() != expected.ExitCode ||
                json.GetProperty("scope").ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The fixed restore inventory identity is invalid.");
            if (expected.PackageCaptureInputId is not null &&
                (json.GetProperty("packageCaptureInputId").GetString() != expected.PackageCaptureInputId ||
                 json.GetProperty("buildInputCaptureInputId").GetString() != expected.BuildInputCaptureInputId ||
                 json.GetProperty("buildObservationInputId").GetString() != expected.BuildObservationInputId ||
                 json.GetProperty("outputCaptureInputId").GetString() != expected.OutputCaptureInputId ||
                 json.GetProperty("outputCaptureState").GetString() != expected.OutputCaptureState ||
                 json.GetProperty("managedPlanInputId").GetString() != expected.ManagedPlanInputId ||
                 json.GetProperty("managedPlanDiagnosticSha256").GetString() != expected.ManagedPlanDiagnosticSha256 ||
                 json.GetProperty("scope").GetString() != "Diagnostic bytes after actual same-owner Build Completed/0, eleven-file output admission and metadata-only managed plan preparation; no continuing custody, native identities, deletion permission, product load or release authority."))
                throw new InvalidDataException("The successful-restore diagnostic identity is invalid.");
            var dirArray = json.GetProperty("directories"); var fileArray = json.GetProperty("files");
            if (dirArray.ValueKind != JsonValueKind.Array || dirArray.GetArrayLength() != expected.DirectoryCount ||
                fileArray.ValueKind != JsonValueKind.Array || fileArray.GetArrayLength() != expected.FileCount)
                throw new InvalidDataException("The fixed restore inventory count is invalid.");
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in dirArray.EnumerateArray())
                if (!dirs.Add(FixedChild(work, entry.GetString()))) throw new InvalidDataException("The fixed directory inventory collides.");
            var files = new Dictionary<string, (long Bytes, string Sha)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in fileArray.EnumerateArray()) {
                RequireFields(entry, "relativePath", "bytes", "sha256");
                string child = FixedChild(work, entry.GetProperty("relativePath").GetString());
                long length = entry.GetProperty("bytes").GetInt64();
                string sha = entry.GetProperty("sha256").GetString() ?? "";
                if (length < 0 || length > 128 * 1024 * 1024 || sha.Length != 64 || sha.Any(c => !char.IsAsciiHexDigitLower(c)) || !files.TryAdd(child, (length, sha)))
                    throw new InvalidDataException("The fixed file inventory is invalid or collides.");
            }
            var result = new CortexFixedFailedRestoreInventory(receipt, files, dirs);
            receipt = null;
            return result;
        } catch (Exception original) {
            try { receipt?.Dispose(); } catch (Exception close) { throw new AggregateException("Fixed inventory admission and cleanup failed.", original, close); }
            throw;
        }
    }

    private static string FixedChild(string work, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('/') ||
            relative.Split('\\').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("A fixed inventory coordinate is invalid.");
        string child = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(work, relative), false);
        if (!child.StartsWith(work + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A fixed inventory coordinate escapes the workspace.");
        return child;
    }

    private static void RequireFields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A fixed inventory object is invalid.");
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateObject()) if (!names.Contains(item.Name, StringComparer.Ordinal) || !found.Add(item.Name))
            throw new InvalidDataException("A fixed inventory field is unknown or duplicated.");
        if (found.Count != names.Length) throw new InvalidDataException("A fixed inventory object is incomplete.");
    }

    public void Dispose() => receipt.Dispose();
}
