using System.Text;
using System.Text.Json;

namespace Pegasus.AgentOps.Engine;

/// <summary>Caller-declared coordination labels, never an authorization grant.</summary>
internal sealed record TerminalSessionMetadata(string? TaskId = null, string? Purpose = null,
    string? Phase = null, string? ApprovalRef = null, bool RetainReceipts = false)
{
    internal IReadOnlyDictionary<string, object?> Snapshot() => new Dictionary<string, object?>
    { ["taskId"] = TaskId, ["purpose"] = Purpose, ["phase"] = Phase, ["approvalRef"] = ApprovalRef,
        ["retainReceipts"] = RetainReceipts, ["authority"] = "caller-declared-labels" };

    internal TerminalSessionMetadata Configure(string body)
    {
        using var document = Parse(body, ["version", "taskId", "purpose", "phase", "approvalRef", "retainReceipts"]);
        var root = document.RootElement;
        var retain = RetainReceipts;
        if (root.TryGetProperty("retainReceipts", out var flag))
        {
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AgentOpsException("invalid");
            retain = flag.GetBoolean();
        }
        return new(Text(root, "taskId", 128) ?? TaskId, Text(root, "purpose", 256) ?? Purpose,
            Text(root, "phase", 64) ?? Phase, Text(root, "approvalRef", 128) ?? ApprovalRef, retain);
    }

    internal static (string TaskId, string? Summary) Handoff(string body)
    {
        using var document = Parse(body, ["version", "toTaskId", "summary"]);
        return (Text(document.RootElement, "toTaskId", 128) ?? throw new AgentOpsException("invalid"),
            Text(document.RootElement, "summary", 256));
    }

    private static JsonDocument Parse(string body, string[] allowed)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 4 }); }
        catch (JsonException) { throw new AgentOpsException("invalid"); }
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)) ||
            root.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1) ||
            !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)
        { document.Dispose(); throw new AgentOpsException("invalid"); }
        return document;
    }

    private static string? Text(JsonElement root, string name, int maximumBytes)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw new AgentOpsException("invalid");
        string text;
        int bytes;
        try { text = value.GetString()!; bytes = new UTF8Encoding(false, true).GetByteCount(text); }
        catch (Exception ex) when (ex is InvalidOperationException or EncoderFallbackException)
        { throw new AgentOpsException("invalid"); }
        if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl) || bytes > maximumBytes)
            throw new AgentOpsException("invalid");
        return text;
    }
}
