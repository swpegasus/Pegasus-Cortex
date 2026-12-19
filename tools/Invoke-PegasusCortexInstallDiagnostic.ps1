<#
Runs the admitted Setup EXE and captures bounded installation diagnostics.
This is an installation action, not a read-only diagnostic. -PlanOnly validates
and records the exact native command plan without starting any executable.
Core installation and selected Codex features remain separate native operations.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $PackageRoot,
    [Parameter(Mandatory = $true)]
    [string] $ReportPath,
    [string] $SetupPath,
    [string] $InstallRoot,
    [string] $DataRoot,
    [string] $CodexHome,
    [switch] $CodexRegister,
    [switch] $CodexGuidance,
    [switch] $InstallExecutionService,
    [switch] $CompleteSetup,
    [switch] $PlanOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Resolve-LocalDiagnosticPath([string] $Value) {
    $resolved = [IO.Path]::GetFullPath($Value)
    if ($resolved.Length -gt 240 -or $resolved.StartsWith('\\') -or
        ($resolved.Substring([IO.Path]::GetPathRoot($resolved).Length).Split([IO.Path]::DirectorySeparatorChar) |
            Where-Object { $_ -in @('.', '..') -or $_ -match '[:*?"<>|\x00-\x1f]' -or
                $_ -match '^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]|CONIN\$|CONOUT\$)(?:\.|$)' -or
                $_.EndsWith('.') -or $_.EndsWith(' ') })) {
        throw 'A canonical local path within the 240-character product budget is required.'
    }
    $ancestor = $resolved
    while (-not [string]::IsNullOrWhiteSpace($ancestor)) {
        if (([IO.File]::Exists($ancestor) -or [IO.Directory]::Exists($ancestor)) -and
            ([IO.File]::GetAttributes($ancestor) -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Setup diagnostic paths cannot traverse reparse points.'
        }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
    return $resolved
}

$package = Resolve-LocalDiagnosticPath $PackageRoot
$report = Resolve-LocalDiagnosticPath $ReportPath
$setup = if ([string]::IsNullOrWhiteSpace($SetupPath)) {
    $candidates = @('PegasusCortex.Setup.exe', 'installer\PegasusCortex.Setup.exe' |
        ForEach-Object { Resolve-LocalDiagnosticPath ([IO.Path]::Combine($package, $_)) } |
        Where-Object { [IO.File]::Exists($_) })
    if ($candidates.Count -ne 1) { throw 'The admitted package must contain exactly one Pegasus Cortex Setup executable.' }
    $candidates[0]
} else {
    Resolve-LocalDiagnosticPath $SetupPath
}
if (-not [IO.File]::Exists($setup)) {
    throw 'The selected Pegasus Cortex Setup executable is missing.'
}
if ([IO.File]::Exists($report) -or [IO.Directory]::Exists($report)) {
    throw 'The report destination is occupied; preserve the original report and select a new filename.'
}
if (($CodexRegister -or $CodexGuidance -or $InstallExecutionService -or $CompleteSetup) -and
    [string]::IsNullOrWhiteSpace($InstallRoot)) {
    throw 'Selected follow-up actions require an explicit InstallRoot before installation starts.'
}
if ($CompleteSetup -and ($CodexRegister -or $CodexGuidance)) {
    throw 'CompleteSetup already selects authenticated Codex registration and guidance; do not also select individual Codex features.'
}
if (-not [string]::IsNullOrWhiteSpace($CodexHome) -and -not ($CodexRegister -or $CodexGuidance -or $CompleteSetup)) {
    throw 'CodexHome requires an explicitly selected Codex registration or guidance feature.'
}

$core = [Collections.Generic.List[string]]::new()
$core.Add('install-package')
$core.Add($package)
foreach ($option in @(@('--install-root', $InstallRoot), @('--data-root', $DataRoot))) {
    if (-not [string]::IsNullOrWhiteSpace($option[1])) {
        $core.Add($option[0])
        $core.Add((Resolve-LocalDiagnosticPath $option[1]))
    }
}
$plan = [Collections.Generic.List[object]]::new()
$plan.Add([ordered]@{ name = 'core'; arguments = $core.ToArray() })
if ($InstallExecutionService) {
    $plan.Add([ordered]@{ name = 'optional-service'; arguments = @(
        'install-execution-service', '--install-root', (Resolve-LocalDiagnosticPath $InstallRoot)) })
}
foreach ($feature in @('registration', 'guidance')) {
    if (($feature -eq 'registration' -and -not $CodexRegister) -or
        ($feature -eq 'guidance' -and -not $CodexGuidance)) { continue }
    $arguments = [Collections.Generic.List[string]]::new()
    foreach ($argument in @('configure-codex-feature', $package, '--install-root',
        (Resolve-LocalDiagnosticPath $InstallRoot), '--feature', $feature, '--action', 'install')) {
        $arguments.Add($argument)
    }
    if (-not [string]::IsNullOrWhiteSpace($CodexHome)) {
        $arguments.Add('--codex-home')
        $arguments.Add((Resolve-LocalDiagnosticPath $CodexHome))
    }
    $plan.Add([ordered]@{ name = $feature; arguments = $arguments.ToArray() })
}
if ($CompleteSetup) {
    $arguments = [Collections.Generic.List[string]]::new()
    foreach ($argument in @('start-user-session', '--install-root',
        (Resolve-LocalDiagnosticPath $InstallRoot), '--complete-setup', '--package-root', $package)) {
        $arguments.Add($argument)
    }
    if (-not [string]::IsNullOrWhiteSpace($CodexHome)) {
        $arguments.Add('--codex-home')
        $arguments.Add((Resolve-LocalDiagnosticPath $CodexHome))
    }
    $plan.Add([ordered]@{ name = 'native-completion'; arguments = $arguments.ToArray() })
}

function Receive-BoundedDiagnosticOutput([Diagnostics.Process] $Process, [Collections.IDictionary] $Record) {
    # Both pipes must keep draining even after their retained prefixes are full.
    # Fixed read buffers avoid ReadToEnd's unbounded allocation and line buffering.
    $streams = @(
        @{ reader = $Process.StandardOutput; buffer = [char[]]::new(4096); prefix = [Text.StringBuilder]::new(16384); characters = [long]0; task = $null },
        @{ reader = $Process.StandardError; buffer = [char[]]::new(4096); prefix = [Text.StringBuilder]::new(16384); characters = [long]0; task = $null }
    )
    try {
        foreach ($state in $streams) { $state.task = $state.reader.ReadAsync($state.buffer, 0, $state.buffer.Length) }
        while ($true) {
            $pending = [Threading.Tasks.Task[]]@($streams | Where-Object { $null -ne $_.task } | ForEach-Object { $_.task })
            if ($pending.Length -eq 0) { break }
            [void][Threading.Tasks.Task]::WhenAny($pending).GetAwaiter().GetResult()
            foreach ($state in $streams) {
                if ($null -eq $state.task -or -not $state.task.IsCompleted) { continue }
                $count = $state.task.GetAwaiter().GetResult()
                if ($count -eq 0) { $state.task = $null; continue }
                $state.characters += $count
                $retained = [Math]::Min($count, 16384 - $state.prefix.Length)
                if ($retained -gt 0) { [void]$state.prefix.Append($state.buffer, 0, $retained) }
                $state.task = $state.reader.ReadAsync($state.buffer, 0, $state.buffer.Length)
            }
        }
    }
    finally {
        $Record.stdout = $streams[0].prefix.ToString()
        $Record.stderr = $streams[1].prefix.ToString()
        $Record.stdoutCharacters = $streams[0].characters
        $Record.stderrCharacters = $streams[1].characters
        $Record.stdoutTruncated = $streams[0].characters -gt 16384
        $Record.stderrTruncated = $streams[1].characters -gt 16384
    }
}

# Admit the report before any native effect. Keep this CreateNew handle, so a
# later collision or unavailable parent cannot erase the original observations.
$parent = [IO.Path]::GetDirectoryName($report)
if ([string]::IsNullOrWhiteSpace($parent)) { throw 'The report path has no parent directory.' }
[IO.Directory]::CreateDirectory($parent) | Out-Null
$stream = [IO.File]::Open($report, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$steps = [Collections.Generic.List[object]]::new()
$wrapperExitCode = 0
$setupSha256 = $null
$preparationFailure = $null
try {
    # This is a pre-launch observation, not an authority or custody guarantee.
    $setupSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $setup).Hash.ToLowerInvariant()
    if (-not $PlanOnly) {
        foreach ($step in $plan) {
            $record = [ordered]@{
                name = $step.name
                started = $false
                state = 'launching'
                childOutcome = 'not_started'
                exitCode = $null
                exitCodeObserved = $false
                outcomeUnknown = $false
                failurePhase = $null
                cause = $null
                win32 = $null
                stdout = ''
                stderr = ''
                stdoutCharacters = [long]0
                stderrCharacters = [long]0
                stdoutTruncated = $false
                stderrTruncated = $false
            }
            $steps.Add($record)
            $wrapperExitCode = 1
            $phase = 'launch'
            $process = [Diagnostics.Process]::new()
            try {
                $start = [Diagnostics.ProcessStartInfo]::new()
                $start.FileName = $setup
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardOutput = $true
                $start.RedirectStandardError = $true
                foreach ($argument in $step.arguments) { $start.ArgumentList.Add($argument) }
                $process.StartInfo = $start
                if (-not $process.Start()) { throw 'The admitted setup process did not start.' }
                $record.started = $true
                $record.state = 'observing'
                $record.childOutcome = 'unknown'
                $record.outcomeUnknown = $true
                $phase = 'observation'
                Receive-BoundedDiagnosticOutput $process $record
                # Observe the original child naturally. Never kill/retry or proceed
                # to a later feature after a failed or uncertain observation.
                $process.WaitForExit()
                $record.exitCode = $process.ExitCode
                $record.exitCodeObserved = $true
                $record.outcomeUnknown = $false
                $record.childOutcome = 'exited'
                $record.state = 'exited'
                $wrapperExitCode = $record.exitCode
            }
            catch {
                $cause = $_.Exception.GetBaseException()
                $record.state = if ($record.started) { 'observation_failed' } else { 'launch_failed' }
                $record.failurePhase = $phase
                $record.cause = $cause.GetType().Name
                if ($cause -is [ComponentModel.Win32Exception]) { $record.win32 = $cause.NativeErrorCode }
                # A wrapper failure is not a fabricated native exit. After launch,
                # retain Unknown and leave the original process untouched.
                $record.exitCode = $null
                $record.exitCodeObserved = $false
                $record.outcomeUnknown = $record.started
                $record.childOutcome = if ($record.started) { 'unknown' } else { 'not_started' }
                $wrapperExitCode = 1
            }
            finally { $process.Dispose() }
            if ($wrapperExitCode -ne 0) { break }
        }
    }
}
catch {
    $wrapperExitCode = 1
    $preparationFailure = $_.Exception.GetBaseException().GetType().Name
}
finally {
    try {
        $last = if ($steps.Count -gt 0) { $steps[$steps.Count - 1] } else { $null }
        $result = [ordered]@{
            contract = 'pegasus-cortex-setup-diagnostic'
            version = 2
            planOnly = $PlanOnly.IsPresent
            setupSha256 = $setupSha256
            setupHashObservation = 'before_native_execution'
            wrapperExitCode = $wrapperExitCode
            preparationFailure = $preparationFailure
            exitCode = if ($null -ne $last) { $last.exitCode } else { $null }
            exitCodeObserved = $null -ne $last -and $last.exitCodeObserved
            outcomeUnknown = $null -ne $last -and $last.outcomeUnknown
            stdout = if ($null -ne $last) { $last.stdout } else { '' }
            stderr = if ($null -ne $last) { $last.stderr } else { '' }
            plan = $plan.ToArray()
            steps = $steps.ToArray()
            complete = -not $PlanOnly -and $wrapperExitCode -eq 0 -and $steps.Count -eq $plan.Count
            # Startup receipt confirms launch, not the later authenticated MCP check.
            mcpCompletion = if ($CompleteSetup) { 'inspect_native_completion' } else { 'not_selected' }
        }
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($result | ConvertTo-Json -Depth 6 -Compress) + [Environment]::NewLine)
        $stream.Write($bytes)
        $stream.Flush($true)
    }
    finally { $stream.Dispose() }
}
exit $wrapperExitCode
