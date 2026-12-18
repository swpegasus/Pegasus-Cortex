using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Pegasus.AgentOps.Protocol;

namespace Pegasus.AgentOps.Engine;

/// <summary>Owner-host lifetime only. No transcript, command text, input or output
/// enters SQLite, continuity, disk logs or the ordinary job recovery lane.</summary>
internal sealed class LocalTerminalManager(ToolRecipeOperations tools, string stateRoot) : IAsyncDisposable
{
    internal const int MaximumActive = 8, MaximumRetained = 32, MaximumCommands = 64, MaximumAttempts = 256;
    private readonly string _epoch = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private bool _disposed;
    private readonly TerminalReceiptStore _receipts = new(stateRoot);

    // No profile or persistent PSReadLine history is loaded. Basic console input
    // remains attached to a real ConPTY; callers may explicitly use interactive input.
    private sealed class Entry(string sid, string name, string identity, string launchDirectory, string executable,
        ConPtyTerminalProcess process, TerminalOutputBuffer output, TerminalCommandTracker tracker, IDisposable lifetime)
    {
        internal readonly string Sid = sid, Name = name, Identity = identity;
        internal readonly string LaunchDirectory = launchDirectory, Executable = executable;
        internal readonly ConPtyTerminalProcess Process = process;
        internal readonly TerminalOutputBuffer Output = output;
        internal readonly TerminalCommandTracker Tracker = tracker;
        internal readonly Dictionary<string, SavedCommand> Commands = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, Attempt> Attempts = new(StringComparer.Ordinal);
        internal readonly IDisposable Lifetime = lifetime;
        internal bool Attached = true, Closed, Held;
        internal string? HoldId, LastReleasedHoldId;
        internal TerminalSessionMetadata Metadata = new();
        internal long InputsSubmitted, DuplicateDeliveries, ReadCalls, Reconnects, Handoffs;
        internal readonly DateTimeOffset CreatedAtUtc = DateTimeOffset.UtcNow;
        internal string? LastAttempt, LastSavedCommand;
        internal Task? Pending;
    }
    private sealed class SavedCommand(string id, string text, bool tracked = false)
    {
        internal readonly string Id = id, Text = text;
        internal readonly bool Tracked = tracked;
        internal string? LastInput;
    }
    private sealed class Attempt(string id, string rid, string fingerprint, string? cid, string? reRunOf)
    {
        internal readonly string Id = id, Rid = rid, Fingerprint = fingerprint;
        internal readonly string? CommandId = cid, ReRunOf = reRunOf;
        internal readonly string SentAtUtc = DateTimeOffset.UtcNow.ToString("O");
        internal volatile string Delivery = "unknown";
        internal TerminalCommandTracker.Command? Tracked;
        internal TerminalSessionMetadata Metadata = new();
        internal bool TrackedRequested;
        internal volatile string? ReceiptIssue;
        internal string? Operation;
        internal string? SubmissionIssue;
    }

    internal async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(OperationRequest request,
        Func<IDisposable> admitLifetime, Func<IDisposable> admitInput, CancellationToken cancellationToken)
    {
        if (request.Root is not null || !TerminalContract.Validate(request.Arg, request.Body))
            throw new AgentOpsException("invalid");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local terminals require Windows.");
        var owner = LocalIdentity.Current();
        using (var identity = WindowsIdentity.GetCurrent())
            if (owner.Session <= 0 || owner.Sid == "S-1-5-18" ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new AgentOpsException("terminal_user_context_required");
        var op = request.Arg["op"];
        if (op == "close") return await CloseSessionAsync(request.Arg["sid"], cancellationToken).ConfigureAwait(false);
        Task? wait = null;
        Attempt? submitted = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) throw new AgentOpsException("terminal_owner_lost");
            if (op == "list") return Inventory(request.Detail);
            if (op == "receipt") return Receipt(request);
            if (op == "connect")
            {
                var name = request.Arg["name"];
                var width = Integer(request, "width", 100); var height = Integer(request, "height", 30);
                var output = new TerminalOutputBuffer();
                var tracker = new TerminalCommandTracker(output);
                ToolInvocation invocation;
                try { invocation = tools.PrepareTool("pwsh", tracker.ShellArguments, workspaceRoot: request.PathRoots?.GetValueOrDefault("cwd"), cwd: request.Cwd); }
                catch { await tracker.DisposeAsync().ConfigureAwait(false); throw; }
                if (invocation.Mode != ToolExecutionMode.User)
                { await tracker.DisposeAsync().ConfigureAwait(false); throw new AgentOpsException("auth"); }
                var identity = invocation.WorkingDirectory + "\n" + width + "\n" + height + "\n" + invocation.ExecutablePath;
                if (_names.TryGetValue(name, out var existing) && _sessions.TryGetValue(existing, out var previous) &&
                    !previous.Closed && !previous.Process.Lifetime.IsCompletedSuccessfully)
                {
                    await tracker.DisposeAsync().ConfigureAwait(false);
                    if (previous.Identity != identity) throw new AgentOpsException("terminal_connection_conflict");
                    previous.Attached = true;
                    return new Dictionary<string, object?> { ["sid"] = previous.Sid, ["state"] = State(previous) };
                }
                if (_sessions.Count >= MaximumRetained ||
                    _sessions.Values.Count(e => !e.Process.Lifetime.IsCompletedSuccessfully) >= MaximumActive)
                { await tracker.DisposeAsync().ConfigureAwait(false); throw new AgentOpsException("terminal_capacity"); }
                IDisposable lifetime;
                try { cancellationToken.ThrowIfCancellationRequested(); lifetime = admitLifetime(); }
                catch { await tracker.DisposeAsync().ConfigureAwait(false); throw; }
                ConPtyTerminalProcess process;
                try
                {
                    // Once launch admission succeeds, client cancellation cannot
                    // abandon the process. The owner retains it even after a lost reply.
                    process = await Task.Run(() => ConPtyTerminalProcess.StartProcess(invocation, width, height, tracker.Append, tracker.End)).ConfigureAwait(false);
                    tracker.Bind(process.Pid);
                }
                catch { lifetime.Dispose(); await tracker.DisposeAsync().ConfigureAwait(false); throw; }
                var sid = _epoch + ":" + Guid.NewGuid().ToString("N");
                var entry = new Entry(sid, name, identity, invocation.WorkingDirectory, invocation.ExecutablePath,
                    process, output, tracker, lifetime);
                _sessions.Add(sid, entry); _names[name] = sid;
                _ = RetireOwnershipAsync(entry);
                return new Dictionary<string, object?> { ["sid"] = sid, ["state"] = "connected" };
            }
            var session = Find(request.Arg["sid"]);
            if (op == "status")
            {
                var result = new Dictionary<string, object?> { ["state"] = State(session) };
                if (session.Held) { result["held"] = true; result["holdId"] = session.HoldId; }
                var observedCursor = request.Arg.TryGetValue("cursor", out var rawCursor)
                    ? long.Parse(rawCursor, CultureInfo.InvariantCulture) : (long?)null;
                if (request.Detail || observedCursor is not null) result["output"] = session.Output.Snapshot(observedCursor);
                if (request.Detail)
                {
                    result["pid"] = session.Process.Pid; result["start"] = session.Process.Start;
                    result["provider"] = "windows-conpty"; result["screenSupported"] = false;
                    result["survivesDisconnect"] = true; result["survivesHostRestart"] = false;
                    result["sid"] = session.Sid; result["name"] = session.Name;
                    result["hostEpoch"] = _epoch; result["generation"] = session.Sid[33..];
                    result["host"] = Environment.MachineName;
                    result["launchDirectory"] = session.LaunchDirectory;
                    result["executable"] = session.Executable;
                    // Arbitrary interactive input can change cwd or start SSH.
                    // Status never submits hidden shell probes to infer either.
                    result["currentDirectory"] = null; result["interactiveCompletion"] = "unknown";
                    result["pendingDelivery"] = session.Pending is { IsCompleted: false };
                    result["held"] = session.Held;
                    result["process"] = session.Process.Snapshot();
                    result["labels"] = session.Metadata.Snapshot();
                    result["metrics"] = new { createdAtUtc = session.CreatedAtUtc, sessionAgeSeconds =
                        (DateTimeOffset.UtcNow - session.CreatedAtUtc).TotalSeconds, inputsSubmitted = session.InputsSubmitted,
                        duplicateDeliveriesPrevented = session.DuplicateDeliveries, readCalls = session.ReadCalls,
                        reconnects = session.Reconnects, handoffs = session.Handoffs };
                    result["observedAtUtc"] = DateTimeOffset.UtcNow.ToString("O");
                    if (session.LastAttempt is { } attemptRid)
                        result["lastInput"] = InputStatus(session, null, attemptRid);
                }
                if (session.Process.OutputIssue is { } issue) result["issue"] = issue;
                return result;
            }
            if (op == "configure")
            {
                var configured = session.Metadata.Configure(request.Body!);
                if (session.Metadata.TaskId is not null && configured.TaskId != session.Metadata.TaskId)
                    throw new AgentOpsException("terminal_handoff_required");
                using var admission = admitInput();
                if (configured.RetainReceipts) _receipts.EnsureWritable();
                session.Metadata = configured;
                return new Dictionary<string, object?> { ["labels"] = configured.Snapshot() };
            }
            if (op == "handoff")
            {
                var target = TerminalSessionMetadata.Handoff(request.Body!);
                var cursor = request.Arg.TryGetValue("cursor", out var position) ? long.Parse(position, CultureInfo.InvariantCulture) : (long?)null;
                var output = session.Output.Snapshot(cursor);
                using var admission = admitInput();
                var from = session.Metadata.TaskId;
                session.Held = true; session.HoldId = Guid.NewGuid().ToString("N"); session.Handoffs++;
                // A review label never becomes a grant inherited by a new task.
                session.Metadata = session.Metadata with { TaskId = target.TaskId, Phase = "handoff", ApprovalRef = null };
                return new Dictionary<string, object?> { ["sid"] = session.Sid, ["handoffId"] = Guid.NewGuid().ToString("N"),
                    ["fromTaskId"] = from, ["toTaskId"] = target.TaskId, ["summary"] = target.Summary,
                    ["held"] = true, ["holdId"] = session.HoldId, ["state"] = State(session), ["output"] = output,
                    ["process"] = session.Process.Snapshot(), ["lastInput"] = InputStatus(session, null, null),
                    ["authority"] = "same-owner-coordination-only" };
            }
            if (op is "hold" or "resume")
            {
                using var admission = admitInput();
                if (op == "hold")
                {
                    session.HoldId ??= Guid.NewGuid().ToString("N");
                    session.Held = true;
                }
                else
                {
                    var expected = request.Arg["iid"];
                    if (session.HoldId != expected && (session.Held || session.LastReleasedHoldId != expected))
                        throw new AgentOpsException("terminal_hold_conflict");
                    session.LastReleasedHoldId = expected;
                    session.HoldId = null;
                    session.Held = false;
                }
                var held = new Dictionary<string, object?> { ["state"] = State(session), ["held"] = session.Held };
                if (session.HoldId is not null) held["holdId"] = session.HoldId;
                return held;
            }
            if (op is "disconnect" or "reconnect")
            {
                if (session.Closed || session.Process.Lifetime.IsCompletedSuccessfully) return new Dictionary<string, object?> { ["state"] = State(session) };
                session.Attached = op == "reconnect";
                if (op == "reconnect") session.Reconnects++;
                return new Dictionary<string, object?> { ["state"] = State(session) };
            }
            if (op == "read")
            {
                session.ReadCalls++;
                var offset = request.Arg.TryGetValue("cursor", out var raw) ? long.Parse(raw, CultureInfo.InvariantCulture) : (long?)null;
                return session.Output.Read(offset, Integer(request, "max", 4096),
                    request.Arg.GetValueOrDefault("fmt") == "base64", request.Detail);
            }
            if (op == "screen") throw new AgentOpsException("terminal_screen_unsupported");
            if (op == "recall") return Recall(session);
            if (op == "input_status") return InputStatus(session, request.Arg.GetValueOrDefault("iid"), request.Arg.GetValueOrDefault("original_rid"));
            if (op == "release")
            {
                if (!session.Process.Lifetime.IsCompletedSuccessfully) throw new AgentOpsException("terminal_not_releasable");
                await session.Tracker.DisposeAsync().ConfigureAwait(false);
                _sessions.Remove(session.Sid);
                foreach (var key in _names.Where(p => p.Value == session.Sid).Select(p => p.Key).ToArray()) _names.Remove(key);
                return new Dictionary<string, object?> { ["state"] = "released" };
            }
            var rid = request.Rid ?? throw new AgentOpsException("invalid");
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                op + "\n" + request.Arg.GetValueOrDefault("cid") + "\n" + request.Body)));
            // Exact known delivery can be reconciled after detach/exit without
            // reopening the session, even though NEW input is refused there.
            if (session.Attempts.TryGetValue(rid, out var prior))
            {
                if (prior.Fingerprint != fingerprint) throw new AgentOpsException("terminal_input_conflict");
                session.DuplicateDeliveries++;
                return Submitted(prior);
            }
            if (session.Held) throw new AgentOpsException("terminal_submission_held");
            if (session.Closed || session.Process.IsExited) throw new AgentOpsException("terminal_closed");
            if (!session.Attached) throw new AgentOpsException("terminal_disconnected");
            if (op == "resize")
            {
                using var effect = admitInput();
                session.Process.Resize(Integer(request, "width", 100), Integer(request, "height", 30));
                return new Dictionary<string, object?> { ["state"] = State(session) };
            }

            if (session.Pending is { IsCompleted: false }) throw new AgentOpsException("terminal_input_busy");
            if (op is "send" or "execute" or "input" or "repeat" && session.Tracker.BlocksSubmission)
                throw new AgentOpsException("terminal_command_unresolved");
            if (session.Attempts.Count >= MaximumAttempts) throw new AgentOpsException("terminal_history_full");
            SavedCommand? command = null;
            string text;
            string? reRunOf = null;
            if (op is "send" or "execute")
            {
                if (session.Commands.Count >= MaximumCommands) throw new AgentOpsException("terminal_history_full");
                command = new(Guid.NewGuid().ToString("N"), request.Body!, tracked: op == "execute");
                text = command.Text + "\r";
            }
            else if (op == "repeat")
            {
                if (!session.Commands.TryGetValue(request.Arg["cid"], out command)) throw new AgentOpsException("terminal_command_missing");
                reRunOf = command.LastInput;
                text = command.Text + "\r";
            }
            else text = op == "interrupt" ? "\u0003" : request.Body!;
            var effectLease = admitInput();
            submitted = new(Guid.NewGuid().ToString("N"), rid, fingerprint, command?.Id, reRunOf);
            submitted.Metadata = session.Metadata;
            submitted.Operation = op;
            submitted.TrackedRequested = command?.Tracked == true;
            // Reserve identity before optional persistence/control preparation.
            // A refused attempt must not become a new execution when its RID is
            // reconciled after the underlying storage becomes available.
            if (command is not null) { session.Commands[command.Id] = command; command.LastInput = submitted.Id; session.LastSavedCommand = command.Id; }
            session.Attempts.Add(rid, submitted); session.LastAttempt = rid;
            try
            {
                Persist(session, submitted, required: true);
                if (command?.Tracked == true)
                {
                    submitted.Tracked = session.Tracker.Start(submitted.Id, command.Text);
                    var trackedAttempt = submitted;
                    submitted.Tracked.Changed = () => Persist(session, trackedAttempt, required: false);
                    text = ". Invoke-CortexTrackedCommand '" + submitted.Id + "'\r";
                }
            }
            catch (Exception ex)
            {
                submitted.Delivery = "not_submitted";
                submitted.SubmissionIssue = ex is AgentOpsException failure ? failure.Code : "terminal_input_refused";
                try { Persist(session, submitted, required: false); } finally { effectLease.Dispose(); }
                throw;
            }
            session.InputsSubmitted++;
            var bytes = Encoding.UTF8.GetBytes(text);
            wait = session.Pending = Task.Run(() => DeliverAsync(session, submitted, bytes, effectLease));
        }
        finally { _gate.Release(); }
        // Observation cancellation never cancels delivery. Its original RID/input
        // remains inspectable; an unknown write must never be implicitly retried.
        try { await wait!.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        return Submitted(submitted!);
    }

    // Called only under the existing owner/session gate. Entries, including old
    // generations whose name has been reused, remain discoverable until release.
    // No output, input history, cwd or environment is observed by this read.
    private IReadOnlyDictionary<string, object?> Inventory(bool detail)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>(_sessions.Count);
        foreach (var entry in _sessions.Values.OrderBy(value => value.Name, StringComparer.Ordinal)
                     .ThenBy(value => value.Sid, StringComparer.Ordinal))
        {
            var row = new Dictionary<string, object?>
                { ["sid"] = entry.Sid, ["name"] = entry.Name, ["state"] = State(entry) };
            if (detail) { row["pid"] = entry.Process.Pid; row["start"] = entry.Process.Start; }
            if (detail && entry.Metadata != new TerminalSessionMetadata()) row["labels"] = entry.Metadata.Snapshot();
            if (entry.Held) row["held"] = true;
            rows.Add(row);
        }
        return new Dictionary<string, object?> { ["sessions"] = rows.AsReadOnly() };
    }

    private Entry Find(string sid)
    {
        if (!sid.StartsWith(_epoch + ":", StringComparison.Ordinal)) throw new AgentOpsException("terminal_owner_lost");
        return _sessions.TryGetValue(sid, out var entry) ? entry : throw new AgentOpsException("terminal_missing");
    }
    private async Task<IReadOnlyDictionary<string, object?>> CloseSessionAsync(string sid, CancellationToken cancellationToken)
    {
        Entry entry;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { entry = Find(sid); entry.Closed = true; }
        finally { _gate.Release(); }
        // Closing can take time. Other sessions and read-only observations of
        // this exact generation remain available while native cleanup settles.
        try { await entry.Process.CloseAsync().ConfigureAwait(false); }
        catch (TimeoutException) { throw new AgentOpsException("terminal_close_incomplete"); }
        await entry.Tracker.DisposeAsync().ConfigureAwait(false);
        entry.Lifetime.Dispose();
        return new Dictionary<string, object?> { ["state"] = "closed" };
    }
    private async Task DeliverAsync(Entry entry, Attempt attempt, byte[] bytes, IDisposable lease)
    {
        try { await entry.Process.WriteAsync(bytes).ConfigureAwait(false); attempt.Delivery = "delivered"; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        { attempt.Delivery = "unknown"; }
        finally { CryptographicOperations.ZeroMemory(bytes); try { Persist(entry, attempt, required: false); } finally { lease.Dispose(); } }
    }
    private static IReadOnlyDictionary<string, object?> Submitted(Attempt attempt)
    {
        var result = new Dictionary<string, object?> { ["input"] = attempt.Id, ["delivery"] = attempt.Delivery };
        if (attempt.CommandId is not null) result["cid"] = attempt.CommandId;
        if (attempt.ReceiptIssue is not null) result["receiptIssue"] = attempt.ReceiptIssue;
        if (attempt.SubmissionIssue is not null) result["issue"] = attempt.SubmissionIssue;
        return result;
    }
    private void Persist(Entry entry, Attempt attempt, bool required)
    {
        if (!attempt.Metadata.RetainReceipts) return;
        try
        {
            var tracked = attempt.Tracked is null ? null : entry.Tracker.Snapshot(attempt.Tracked);
            _receipts.Write(new TerminalReceiptData { SessionId = entry.Sid, InputId = attempt.Id, Rid = attempt.Rid,
                SubmittedAtUtc = attempt.SentAtUtc, Host = Environment.MachineName, ShellPid = entry.Process.Pid,
                ShellStart = entry.Process.Start, Delivery = attempt.Delivery,
                Operation = attempt.Operation, CommandId = attempt.CommandId, ReRunOf = attempt.ReRunOf,
                Completion = attempt.Delivery == "not_submitted" ? "not_started" : tracked?.GetValueOrDefault("completion") as string ?? (attempt.TrackedRequested ? "submitted" : "unknown"),
                ExitCode = tracked?.GetValueOrDefault("exitCode") as int?, OutputThroughCursor = tracked?.GetValueOrDefault("outputThroughCursor") as long?,
                StartedAtUtc = tracked?.GetValueOrDefault("startedAtUtc") as string,
                CompletedAtUtc = tracked?.GetValueOrDefault("completedAtUtc") as string,
                RequestFingerprint = attempt.CommandId is null ? null : attempt.Fingerprint, Labels = attempt.Metadata });
            attempt.ReceiptIssue = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or AgentOpsException)
        {
            attempt.ReceiptIssue = "terminal_receipt_write_failed";
            if (required) throw new AgentOpsException("terminal_receipt_write_failed", inner: ex);
        }
    }

    private IReadOnlyDictionary<string, object?> Receipt(OperationRequest request)
    {
        var sid = request.Arg["sid"];
        var record = _receipts.Read(sid, request.Arg.GetValueOrDefault("iid"), request.Arg.GetValueOrDefault("original_rid"));
        if (record is null) return new Dictionary<string, object?> { ["state"] = "missing", ["execution"] = "unverified" };
        var available = sid.StartsWith(_epoch + ":", StringComparison.Ordinal) && _sessions.ContainsKey(sid);
        var result = new Dictionary<string, object?> { ["sid"] = record.SessionId, ["input"] = record.InputId,
            ["original_rid"] = record.Rid, ["submittedAtUtc"] = record.SubmittedAtUtc, ["updatedAtUtc"] = record.UpdatedAtUtc,
            ["host"] = record.Host, ["pid"] = record.ShellPid, ["start"] = record.ShellStart,
            ["delivery"] = record.Delivery, ["lastRecordedCompletion"] = record.Completion,
            // A stored running/draining snapshot is not current liveness proof.
            ["completion"] = record.Delivery == "not_submitted" ? "not_started" : record.Completion == "completed" ? "completed" : "unknown",
            ["exitCode"] = record.ExitCode, ["outputThroughCursor"] = record.OutputThroughCursor,
            ["startedAtUtc"] = record.StartedAtUtc, ["completedAtUtc"] = record.CompletedAtUtc,
            ["operation"] = record.Operation, ["labels"] = record.Labels.Snapshot(),
            ["liveSessionAvailable"] = available, ["outputInReceipt"] = false };
        if (record.CommandId is not null) result["cid"] = record.CommandId;
        if (record.ReRunOf is not null) result["reRunOf"] = record.ReRunOf;
        if (record.RequestFingerprint is not null) result["requestFingerprint"] = record.RequestFingerprint;
        return result;
    }
    private static IReadOnlyDictionary<string, object?> Recall(Entry entry)
    {
        if (entry.LastSavedCommand is null) return new Dictionary<string, object?> { ["state"] = "empty" };
        var command = entry.Commands[entry.LastSavedCommand];
        var attempt = entry.Attempts.Values.Single(a => a.Id == command.LastInput);
        var result = new Dictionary<string, object?>(Submitted(attempt))
        { ["text"] = command.Text, ["sentAtUtc"] = attempt.SentAtUtc, ["completion"] = "unknown" };
        if (attempt.Tracked is not null)
            foreach (var pair in entry.Tracker.Snapshot(attempt.Tracked)) result[pair.Key] = pair.Value;
        if (attempt.Delivery == "not_submitted") result["completion"] = "not_started";
        if (attempt.ReRunOf is not null) result["reRunOf"] = attempt.ReRunOf;
        return result;
    }
    private static IReadOnlyDictionary<string, object?> InputStatus(Entry entry, string? id, string? originalRid)
    {
        var attempt = originalRid is not null ? entry.Attempts.GetValueOrDefault(originalRid) : id is null
            ? entry.LastAttempt is { } rid ? entry.Attempts[rid] : null
            : entry.Attempts.Values.SingleOrDefault(a => a.Id == id);
        if (attempt is null) return new Dictionary<string, object?> { ["state"] = id is null && originalRid is null ? "empty" : "missing" };
        var result = new Dictionary<string, object?>(Submitted(attempt))
        { ["sentAtUtc"] = attempt.SentAtUtc, ["completion"] = "unknown" };
        if (attempt.Tracked is not null)
            foreach (var pair in entry.Tracker.Snapshot(attempt.Tracked)) result[pair.Key] = pair.Value;
        if (attempt.Delivery == "not_submitted") result["completion"] = "not_started";
        if (attempt.ReRunOf is not null) result["reRunOf"] = attempt.ReRunOf;
        return result;
    }
    private static string State(Entry entry) => entry.Process.Lifetime.IsCompletedSuccessfully
        ? entry.Closed ? "closed" : "exited"
        : entry.Process.IsExited ? "closing" : entry.Closed ? "closing" : entry.Attached ? "connected" : "disconnected";
    private static int Integer(OperationRequest request, string key, int fallback) =>
        request.Arg.TryGetValue(key, out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;
    private static async Task RetireOwnershipAsync(Entry entry)
    { try { await entry.Process.Lifetime.ConfigureAwait(false); await entry.Tracker.DisposeAsync().ConfigureAwait(false); entry.Lifetime.Dispose(); } catch { /* Preserve ownership after unconfirmed native cleanup. */ } }

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { if (_disposed) return; _disposed = true; entries = _sessions.Values.ToArray(); }
        finally { _gate.Release(); }
        await Task.WhenAll(entries.Select(async entry =>
        {
            try { await entry.Process.CloseAsync().ConfigureAwait(false); await entry.Tracker.DisposeAsync().ConfigureAwait(false); }
            catch (TimeoutException) { /* Ownership remains visible until native cleanup completes. */ }
        })).ConfigureAwait(false);
    }
}
