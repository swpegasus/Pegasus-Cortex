using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.AgentOps.Protocol;

namespace Pegasus.AgentOps.Engine;

/// <summary>Command boundaries reported by the original shell over an owner-local
/// control pipe. Terminal output is never parsed as an execution acknowledgement.</summary>
internal sealed class TerminalCommandTracker(TerminalOutputBuffer output) : IAsyncDisposable
{
    internal sealed class Command(string id, string code)
    {
        internal readonly string Id = id, Code = code;
        internal string State = "submitted";
        internal string? StartedAtUtc, CompletedAtUtc, Directory;
        internal int? ExitCode;
        internal long? OutputThroughCursor;
        internal bool CompletionReceived;
        internal Action? Changed;
    }

    private readonly object _gate = new();
    private readonly string _pipeName = "Pegasus.Cortex.Terminal." + Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private NamedPipeServerStream? _pipe;
    private Task? _server;
    private Task? _disposal;
    private Command? _active;
    private byte[] _boundary = [], _prefix = [];
    private int _shellPid;
    private bool _ended;

    internal string[] ShellArguments => ["-NoLogo", "-NoProfile", "-NoExit", "-Command", Bootstrap(_pipeName)];

    internal void Bind(int shellPid)
    {
        lock (_gate) { _shellPid = shellPid; _server = RunAsync(); }
    }

    internal bool BlocksSubmission { get { lock (_gate) return _active is { State: not "completed" }; } }

    internal Command Start(string id, string code)
    {
        lock (_gate)
        {
            if (_ended) throw new AgentOpsException("terminal_owner_lost");
            if (_server is null || _server.IsFaulted) throw new AgentOpsException("terminal_command_control_unavailable");
            if (_active is { State: not "completed" }) throw new AgentOpsException("terminal_command_unresolved");
            _active = new(id, code);
            _boundary = Encoding.ASCII.GetBytes("__PAO_COMMAND_END_" + id + "__");
            return _active;
        }
    }

    internal IReadOnlyDictionary<string, object?> Snapshot(Command command)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, object?>
            {
                ["completion"] = command.State,
                ["completionSource"] = "owned-shell-control",
                ["descendantOutcome"] = "unverified"
            };
            if (command.StartedAtUtc is not null) result["startedAtUtc"] = command.StartedAtUtc;
            if (command.CompletedAtUtc is not null) result["completedAtUtc"] = command.CompletedAtUtc;
            if (command.ExitCode is not null) result["exitCode"] = command.ExitCode;
            if (command.OutputThroughCursor is not null) result["outputThroughCursor"] = command.OutputThroughCursor;
            if (command.Directory is not null) result["directoryAtCompletion"] = command.Directory;
            return result;
        }
    }

    internal void Append(byte[] bytes, int count)
    {
        Command? changed = null;
        lock (_gate)
        {
            if (_active is null || _active.OutputThroughCursor is not null)
            { output.Append(bytes, count); return; }
            var data = new byte[_prefix.Length + count];
            _prefix.CopyTo(data, 0); bytes.AsSpan(0, count).CopyTo(data.AsSpan(_prefix.Length));
            var at = data.AsSpan().IndexOf(_boundary);
            if (at >= 0)
            {
                if (at > 0) output.Append(data, at);
                _active.OutputThroughCursor = (long)output.Snapshot()["latestCursor"]!;
                var remaining = data.AsSpan(at + _boundary.Length).ToArray();
                if (remaining.Length > 0) output.Append(remaining, remaining.Length);
                _prefix = [];
                CompleteIfReady(_active);
                changed = _active;
            }
            else
            {
                var retained = Math.Min(_boundary.Length - 1, data.Length);
                while (retained > 0 && !data.AsSpan(data.Length - retained).SequenceEqual(_boundary.AsSpan(0, retained))) retained--;
                var published = data.Length - retained;
                if (published > 0) output.Append(data, published);
                _prefix = data.AsSpan(published).ToArray();
            }
        }
        changed?.Changed?.Invoke();
    }

    internal void End()
    {
        Command? changed = null;
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
            if (_prefix.Length > 0) { output.Append(_prefix, _prefix.Length); _prefix = []; }
            if (_active is { State: not "completed" }) { _active.State = "unknown"; changed = _active; }
            _stop.Cancel(); _pipe?.Dispose();
            output.End();
        }
        changed?.Changed?.Invoke();
    }

    private void CompleteIfReady(Command command)
    {
        if (!command.CompletionReceived || command.OutputThroughCursor is null)
        { if (_ended) command.State = "unknown"; return; }
        command.State = "completed";
        command.CompletedAtUtc = DateTimeOffset.UtcNow.ToString("O");
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Command? executing = null;
            try
            {
                using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                lock (_gate) { if (_ended) return; _pipe = pipe; }
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != (uint)_shellPid)
                    continue;
                var begin = await BinaryProtocol.ReadAsync<ControlFrame>(pipe, _stop.Token, 16 * 1024).ConfigureAwait(false);
                lock (_gate)
                {
                    if (begin.Version != 1 || begin.Kind != "begin" || _active is null ||
                        begin.Id != _active.Id || _active.State != "submitted")
                        throw new IOException("Unexpected terminal control frame.");
                    executing = _active;
                    executing.State = "running";
                    executing.StartedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                }
                executing.Changed?.Invoke();
                await BinaryProtocol.WriteAsync(pipe, new { version = 1, id = executing.Id, code = executing.Code },
                    _stop.Token, 16 * 1024).ConfigureAwait(false);
                var complete = await BinaryProtocol.ReadAsync<ControlFrame>(pipe, _stop.Token, 16 * 1024).ConfigureAwait(false);
                lock (_gate)
                {
                    if (complete.Version != 1 || complete.Kind != "complete" || complete.Id != executing.Id ||
                        complete.ExitCode is null || complete.Directory?.Length > 2048)
                        throw new IOException("Invalid terminal completion frame.");
                    executing.ExitCode = complete.ExitCode;
                    executing.Directory = complete.Directory;
                    executing.CompletionReceived = true;
                    executing.State = "draining";
                    CompleteIfReady(executing);
                }
                executing.Changed?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException or AgentOpsException)
            {
                lock (_gate) { if (executing is not null && executing.State != "completed") executing.State = "unknown"; }
                executing?.Changed?.Invoke();
                if (_stop.IsCancellationRequested) return;
            }
            finally { lock (_gate) { _pipe = null; } }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) { End(); return new ValueTask(_disposal ??= FinishDisposeAsync()); }
    }

    private async Task FinishDisposeAsync()
    {
        if (_server is not null) await _server.ConfigureAwait(false);
        _stop.Dispose();
    }

    private sealed record ControlFrame(int Version, string Id, string Kind, int? ExitCode = null, string? Directory = null);

    // A short function invocation enters the PTY; command text travels only over
    // the owner-local pipe and is never echoed as an encoded wrapper. Dot-source
    // invocation preserves the terminal's ordinary PowerShell working context.
    private static string Bootstrap(string pipeName) => $$"""
        Remove-Module PSReadLine -ErrorAction SilentlyContinue
        function global:PSConsoleHostReadLine { [Console]::ReadLine() }
        function global:Invoke-CortexTrackedCommand {
            param([string]$__pao_id)
            $__pao_pipe = [IO.Pipes.NamedPipeClientStream]::new('.', '{{pipeName}}', [IO.Pipes.PipeDirection]::InOut)
            $__pao_reader = $null; $__pao_writer = $null
            try {
                $__pao_pipe.Connect(5000)
                $__pao_reader = [IO.BinaryReader]::new($__pao_pipe, [Text.Encoding]::UTF8, $true)
                $__pao_writer = [IO.BinaryWriter]::new($__pao_pipe, [Text.Encoding]::UTF8, $true)
                $__pao_bytes = [Text.Encoding]::UTF8.GetBytes((@{version=1;id=$__pao_id;kind='begin'} | ConvertTo-Json -Compress))
                $__pao_writer.Write([uint16]1); $__pao_writer.Write([uint16]0); $__pao_writer.Write([int]$__pao_bytes.Length); $__pao_writer.Write($__pao_bytes); $__pao_writer.Flush()
                if ($__pao_reader.ReadUInt16() -ne 1 -or $__pao_reader.ReadUInt16() -ne 0) { throw 'Invalid Cortex control version' }
                $__pao_length = $__pao_reader.ReadInt32()
                if ($__pao_length -lt 1 -or $__pao_length -gt 16384) { throw 'Invalid Cortex command frame' }
                $__pao_bytes = $__pao_reader.ReadBytes($__pao_length)
                if ($__pao_bytes.Length -ne $__pao_length) { throw 'Incomplete Cortex command frame' }
                $__pao_command = [Text.Encoding]::UTF8.GetString($__pao_bytes) | ConvertFrom-Json
                if ($__pao_command.version -ne 1 -or $__pao_command.id -ne $__pao_id) { throw 'Unexpected Cortex command frame' }
                $__pao_exit = $null
                try {
                    $global:LASTEXITCODE = 0
                    . ([scriptblock]::Create($__pao_command.code))
                    $__pao_success = $?
                    $__pao_exit = if ($LASTEXITCODE -ne 0) { [int]$LASTEXITCODE } elseif ($__pao_success) { 0 } else { 1 }
                } catch {
                    $__pao_exit = 1
                    Write-Error -ErrorRecord $_ -ErrorAction Continue
                } finally {
                    if ($null -ne $__pao_exit) {
                        [Console]::Write('__PAO_COMMAND_END_' + $__pao_id + '__')
                        $__pao_bytes = [Text.Encoding]::UTF8.GetBytes((@{version=1;id=$__pao_id;kind='complete';exitCode=$__pao_exit;directory=[string]$pwd.Path} | ConvertTo-Json -Compress))
                        $__pao_writer.Write([uint16]1); $__pao_writer.Write([uint16]0); $__pao_writer.Write([int]$__pao_bytes.Length); $__pao_writer.Write($__pao_bytes); $__pao_writer.Flush()
                    }
                }
            } finally {
                if ($null -ne $__pao_reader) { $__pao_reader.Dispose() }
                if ($null -ne $__pao_writer) { $__pao_writer.Dispose() }
                $__pao_pipe.Dispose()
            }
        }
        """;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
