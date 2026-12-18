using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pegasus.AgentOps.Protocol;
using Pegasus.Cortex.Product;

namespace Pegasus.AgentOps.Engine;

internal sealed record TerminalReceiptData
{
    public int Version { get; init; } = 1;
    public required string SessionId { get; init; }
    public required string InputId { get; init; }
    public required string Rid { get; init; }
    public required string SubmittedAtUtc { get; init; }
    public required string Host { get; init; }
    public required int ShellPid { get; init; }
    public required string ShellStart { get; init; }
    public string? Operation { get; init; }
    public string? CommandId { get; init; }
    public string? ReRunOf { get; init; }
    public string Delivery { get; init; } = "unknown";
    public string Completion { get; init; } = "unknown";
    public int? ExitCode { get; init; }
    public long? OutputThroughCursor { get; init; }
    public string? StartedAtUtc { get; init; }
    public string? CompletedAtUtc { get; init; }
    public string? RequestFingerprint { get; init; }
    public TerminalSessionMetadata Labels { get; init; } = new();
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>Opt-in, body-free receipts beneath the existing execution state.
/// Missing/expired metadata never proves that an operation did not execute.</summary>
internal sealed class TerminalReceiptStore(string stateRoot, int capacity = 1024, Func<DateTimeOffset>? clock = null)
{
    private const int MaximumBytes = 16 * 1024;
    private readonly object _gate = new();
    private readonly string _directory = Path.GetFullPath(Path.Combine(stateRoot, "terminal-receipts"));
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal void EnsureWritable()
    {
        if (_directory.Length + 38 > 240) throw new AgentOpsException("terminal_receipt_path");
        CortexUserStateDirectories.EnsureCurrentUserDirectory(_directory);
    }

    internal void Write(TerminalReceiptData value)
    {
        lock (_gate)
        {
            EnsureWritable();
            if (!TerminalContract.Id(value.InputId) || !TerminalContract.Handle(value.SessionId)) throw new AgentOpsException("invalid");
            var target = Path.Combine(_directory, value.InputId + ".json");
            if (File.Exists(target))
            {
                var prior = ReadFile(target);
                if (prior.InputId != value.InputId || prior.SessionId != value.SessionId || prior.Rid != value.Rid ||
                    prior.ShellPid != value.ShellPid || prior.ShellStart != value.ShellStart || prior.Host != value.Host ||
                    prior.SubmittedAtUtc != value.SubmittedAtUtc || prior.Labels != value.Labels ||
                    prior.Operation != value.Operation || prior.CommandId != value.CommandId || prior.ReRunOf != value.ReRunOf ||
                    prior.RequestFingerprint != value.RequestFingerprint)
                    throw new AgentOpsException("terminal_receipt_conflict");
                // Delivery and completion can be observed on different threads.
                // Preserve later established facts if an earlier callback arrives last.
                if (Rank(prior.Completion) > Rank(value.Completion))
                    value = value with { Completion = prior.Completion, ExitCode = prior.ExitCode,
                        OutputThroughCursor = prior.OutputThroughCursor };
                if (prior.Delivery == "delivered") value = value with { Delivery = "delivered" };
                if (prior.Delivery == "not_submitted" && value.Delivery == "delivered")
                    throw new AgentOpsException("terminal_receipt_conflict");
                if (prior.Delivery == "not_submitted") value = value with { Delivery = "not_submitted", Completion = "not_started" };
                if (prior.ExitCode is not null && value.ExitCode is not null && prior.ExitCode != value.ExitCode ||
                    prior.OutputThroughCursor is not null && value.OutputThroughCursor is not null && prior.OutputThroughCursor != value.OutputThroughCursor)
                    throw new AgentOpsException("terminal_receipt_conflict");
                value = value with { ExitCode = value.ExitCode ?? prior.ExitCode,
                    OutputThroughCursor = value.OutputThroughCursor ?? prior.OutputThroughCursor,
                    StartedAtUtc = value.StartedAtUtc ?? prior.StartedAtUtc, CompletedAtUtc = value.CompletedAtUtc ?? prior.CompletedAtUtc };
            }
            else PruneForAdmission();
            value = value with { UpdatedAtUtc = _clock() };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
            if (bytes.Length > MaximumBytes) throw new AgentOpsException("terminal_receipt_size");
            var temporary = Path.Combine(_directory, "t-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           4096, FileOptions.WriteThrough))
                { stream.Write(bytes); stream.Flush(flushToDisk: true); }
                File.Move(temporary, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, value.UpdatedAtUtc.UtcDateTime);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    internal TerminalReceiptData? Read(string sid, string? iid, string? originalRid)
    {
        lock (_gate)
        {
            if (!TerminalContract.Handle(sid) || iid is not null && !TerminalContract.Id(iid) ||
                (iid is null) == (originalRid is null)) throw new AgentOpsException("invalid");
            if (!Exists()) return null;
            AdmitReadDirectory();
            var paths = iid is not null ? new[] { Path.Combine(_directory, iid + ".json") } :
                Directory.EnumerateFiles(_directory, "*.json").Take(capacity + 1).ToArray();
            if (paths.Length > capacity) throw new AgentOpsException("terminal_receipt_capacity");
            TerminalReceiptData? found = null;
            foreach (var path in paths)
            {
                if (!File.Exists(path)) continue;
                var record = ReadFile(path);
                if (record.SessionId != sid || iid is not null && record.InputId != iid ||
                    originalRid is not null && record.Rid != originalRid) continue;
                if (found is not null) throw new AgentOpsException("terminal_receipt_conflict");
                if (_clock() - record.UpdatedAtUtc > TimeSpan.FromDays(7)) continue;
                found = record;
            }
            return found;
        }
    }

    private bool Exists()
    {
        try
        {
            if ((File.GetAttributes(_directory) & FileAttributes.Directory) == 0) throw new AgentOpsException("terminal_receipt_path");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private void AdmitReadDirectory()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0) throw new AgentOpsException("terminal_receipt_path");
        using var identity = WindowsIdentity.GetCurrent();
        CortexUserStateDirectories.RequireWindowsUserStateAccess(new DirectoryInfo(_directory)
            .GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), identity.User!, CortexUserStateAccess.Read);
    }

    private TerminalReceiptData ReadFile(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!TerminalContract.Id(Path.GetFileNameWithoutExtension(path)) ||
            (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new AgentOpsException("terminal_receipt_path");
        using var identity = WindowsIdentity.GetCurrent();
        CortexUserStateDirectories.RequireWindowsUserStateAccess(new FileInfo(path)
            .GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), identity.User!, CortexUserStateAccess.Read);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumBytes) throw new AgentOpsException("terminal_receipt_size");
        TerminalReceiptData record;
        try
        {
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject()
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1))
                throw new AgentOpsException("terminal_receipt_invalid");
            record = document.RootElement.Deserialize<TerminalReceiptData>(Json) ?? throw new AgentOpsException("terminal_receipt_invalid");
        }
        catch (JsonException) { throw new AgentOpsException("terminal_receipt_invalid"); }
        if (record.Version != 1 || !TerminalContract.Id(record.InputId) || !TerminalContract.Handle(record.SessionId) ||
            Path.GetFileNameWithoutExtension(path) != record.InputId || record.Rid is not { Length: > 0 and <= 128 } ||
            record.Rid.Any(char.IsControl) || record.Labels is null || record.ShellPid <= 0 ||
            !DateTimeOffset.TryParse(record.SubmittedAtUtc, out _) || !DateTimeOffset.TryParse(record.ShellStart, out _) ||
            record.Delivery is not ("unknown" or "delivered" or "not_submitted")) throw new AgentOpsException("terminal_receipt_invalid");
        _ = Rank(record.Completion);
        return record;
    }

    private void PruneForAdmission()
    {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(_directory).Take(capacity + 1))
        {
            var name = Path.GetFileName(path);
            var receipt = name.EndsWith(".json", StringComparison.Ordinal) && TerminalContract.Id(name[..^5]);
            var temporary = name.StartsWith("t-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) && TerminalContract.Id(name[2..^4]);
            if (!receipt && !temporary || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new AgentOpsException("terminal_receipt_path");
            if (_clock().UtcDateTime - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(7))
            {
                if (receipt) _ = ReadFile(path);
                File.Delete(path);
            }
            else count++;
        }
        if (count >= capacity) throw new AgentOpsException("terminal_receipt_capacity");
        if (Directory.EnumerateFiles(_directory).Take(capacity + 1).Count() >= capacity)
            throw new AgentOpsException("terminal_receipt_capacity");
    }

    private static int Rank(string value) => value switch
    { "not_started" => 0, "submitted" => 0, "running" => 1, "draining" => 2, "unknown" => 3, "completed" => 4, _ => throw new AgentOpsException("terminal_receipt_invalid") };
}
