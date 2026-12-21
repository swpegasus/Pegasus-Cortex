#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Instance,
    [Parameter(Mandatory)][string]$PayloadRoot,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$ManifestSha256
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-OrdinaryPath([string]$Path) {
    for ($current = $Path; $current; $current = Split-Path -Parent $current) {
        if ([IO.File]::GetAttributes($current).HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw "A rehearsal path is redirected: $current"
        }
    }
}

function New-ProtectedDirectory([string]$Path, [Security.Principal.SecurityIdentifier]$Reader, [switch]$StateDirectory) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($administrators)
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $administrators, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    if (-not $StateDirectory) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $system, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    if ($Reader) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $Reader, 'ReadAndExecute', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    if (Test-Path -LiteralPath $Path) { throw "A rehearsal directory already exists: $Path" }
    [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($Path), $acl) | Out-Null
}

function Set-AdministratorOwner([string]$Path) {
    $file = [IO.FileInfo]::new($Path)
    $acl = [IO.FileSystemAclExtensions]::GetAccessControl($file)
    $acl.SetOwner($administrators)
    [IO.FileSystemAclExtensions]::SetAccessControl($file, $acl)
}

function Invoke-ServiceCommand([string[]]$Arguments) {
    $result = & $sc @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Windows service $($Arguments[0]) failed ($LASTEXITCODE): $($result -join ' ')" }
}

function Get-RehearsalService {
    Get-CimInstance Win32_Service -Filter "Name = '$name'"
}

function Assert-RehearsalService($Service) {
    if (-not $Service -or $Service.Name -cne $name -or $Service.PathName -cne $imageCommand -or
        $Service.StartName -ine $account -or $Service.StartMode -ne 'Manual') {
        throw 'The Windows service does not match the rehearsal registration.'
    }
}

function Invoke-RehearsalStatus([string]$Operation, [int]$ServicePid) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "Pegasus.Cortex.Rehearsal.$Instance",
        'InOut', 'Asynchronous', 'Impersonation')
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    try {
        $null = $pipe.ConnectAsync($timeout.Token).GetAwaiter().GetResult()
        [uint32]$serverPid = 0
        if (-not [CortexRehearsalPipe]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$serverPid) -or
            $serverPid -ne $ServicePid) { throw 'The rehearsal pipe belongs to a different process.' }

        $rid = [guid]::NewGuid().ToString('N')
        $body = [Text.Encoding]::UTF8.GetBytes((@{op = $Operation; rid = $rid; arg = @{}} | ConvertTo-Json -Compress))
        $header = [byte[]]::new(8)
        $header[0] = 1
        [BitConverter]::GetBytes($body.Length).CopyTo($header, 4)
        $null = $pipe.WriteAsync($header, 0, 8, $timeout.Token).GetAwaiter().GetResult()
        $null = $pipe.WriteAsync($body, 0, $body.Length, $timeout.Token).GetAwaiter().GetResult()
        $null = $pipe.ReadExactlyAsync($header, 0, 8, $timeout.Token).AsTask().GetAwaiter().GetResult()
        $size = [BitConverter]::ToInt32($header, 4)
        if ([BitConverter]::ToInt32($header, 0) -ne 1 -or $size -lt 1 -or $size -gt 8192) {
            throw 'The rehearsal pipe returned an invalid frame.'
        }
        $body = [byte[]]::new($size)
        $null = $pipe.ReadExactlyAsync($body, 0, $size, $timeout.Token).AsTask().GetAwaiter().GetResult()
        $reply = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json -AsHashtable
        if ($reply.rid -cne $rid) { throw 'The rehearsal receipt is for a different request.' }
        return $reply
    } finally {
        $pipe.Dispose()
        $timeout.Dispose()
    }
}

$owner = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($owner)
if ($owner.User.IsWellKnown([Security.Principal.WellKnownSidType]::LocalSystemSid) -or
    -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This rehearsal requires the signed-in administrator maintenance session.'
}
if ($Instance -cne ([guid]::ParseExact($Instance, 'N')).ToString('N') -or $Instance -eq [guid]::Empty.ToString('N')) {
    throw 'A fresh canonical rehearsal instance ID is required.'
}

$administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$systemDirectory = [Environment]::SystemDirectory
$sc = Join-Path $systemDirectory 'sc.exe'
$name = "PegasusCortex.Rehearsal.$Instance"
$account = "NT SERVICE\$name"
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) $name
$program = Join-Path $root 'program'
$state = Join-Path $root 'state'
$config = Join-Path $state 'service.v1.json'
$image = Join-Path $program 'PegasusCortex.ExecutionService.exe'
$imageCommand = '"{0}" --rehearsal-service {1}' -f $image, $Instance
$keyName = "SOFTWARE\$name"

if (-not [IO.Path]::IsPathFullyQualified($PayloadRoot) -or
    $PayloadRoot -ine [IO.Path]::GetFullPath($PayloadRoot)) { throw 'An absolute canonical payload root is required.' }
$manifestPath = Join-Path (Split-Path -Parent $PayloadRoot) "rehearsal-$Instance.json"
Assert-OrdinaryPath $manifestPath
$manifestStream = [IO.File]::OpenRead($manifestPath)
try {
    if ($manifestStream.Length -gt 128KB) { throw 'The rehearsal manifest exceeds its size limit.' }
    $manifestBytes = [byte[]]::new([int]$manifestStream.Length)
    $manifestStream.ReadExactly($manifestBytes)
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($manifestBytes)) -ine $ManifestSha256) {
        throw 'The rehearsal manifest hash changed.'
    }
    $manifest = [Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json -AsHashtable
} finally {
    $manifestStream.Dispose()
}

$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$copied = [Collections.Generic.List[string]]::new()
if ($manifest.instance -cne $Instance -or $manifest.files.Count -lt 1 -or $manifest.files.Count -gt 512) {
    throw 'The rehearsal manifest does not describe this instance.'
}
foreach ($entry in $manifest.files) {
    if ($entry.name -cnotmatch '^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\.(exe|dll|json|pdb|txt|xml|map)$' -or
        -not $names.Add($entry.name) -or $entry.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
        $entry.bytes -lt 1 -or $entry.bytes -gt 64MB) { throw "Invalid rehearsal manifest entry: $($entry.name)" }
}
if (-not $names.Contains('PegasusCortex.ExecutionService.exe')) { throw 'The rehearsal executable is absent from the manifest.' }
Assert-OrdinaryPath $PayloadRoot
Assert-OrdinaryPath (Split-Path -Parent $root)

Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class CortexRehearsalPipe
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
'@

$keyOwned = $false
$serviceOwned = $false
$rootOwned = $false
$process = $null
$machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
$stage = 'collision-check'
$bodyFailure = $null
$cleanupFailure = $null
$servicePid = 0
$serviceExitCode = $null
$scmExitCode = $null
try {
    $existing = $machine.OpenSubKey($keyName)
    if ($existing) { $existing.Dispose(); throw 'The rehearsal registry key already exists.' }
    if ((Get-RehearsalService) -or (Test-Path -LiteralPath $root)) { throw 'The rehearsal instance already exists.' }
    $stage = 'register'
    New-ProtectedDirectory $root
    $rootOwned = $true
    Invoke-ServiceCommand @('create', $name, 'binPath=', $imageCommand, 'start=', 'demand', 'obj=', $account)
    $serviceOwned = $true
    Assert-RehearsalService (Get-RehearsalService)
    $serviceSid = [Security.Principal.NTAccount]::new($account).Translate([Security.Principal.SecurityIdentifier])
    New-ProtectedDirectory $program $serviceSid
    New-ProtectedDirectory $state $serviceSid -StateDirectory
    $acl = [IO.FileSystemAclExtensions]::GetAccessControl([IO.DirectoryInfo]::new($root))
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($serviceSid, 'ReadAndExecute', 'Allow'))
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($root), $acl)

    $stage = 'stage-protected-payload'
    foreach ($entry in $manifest.files) {
        $source = Join-Path $PayloadRoot $entry.name
        Assert-OrdinaryPath $source
        $inputStream = [IO.File]::Open($source, 'Open', 'Read', 'Read')
        try {
            if ($inputStream.Length -ne $entry.bytes -or
                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($inputStream)) -ine $entry.sha256) {
                throw "The rehearsal payload differs from its pin: $($entry.name)"
            }
            $inputStream.Position = 0
            $destination = Join-Path $program $entry.name
            $outputStream = [IO.File]::Open($destination, 'CreateNew', 'Write', 'None')
            $copied.Add($destination)
            try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
        } finally { $inputStream.Dispose() }
    }
    [IO.File]::WriteAllText($config, (@{
        contract = 'pegasus-cortex-execution-service'; version = 1; ownerSid = $owner.User.Value
    } | ConvertTo-Json -Compress))
    Set-AdministratorOwner $image
    Set-AdministratorOwner $config
    $registry = $machine.CreateSubKey($keyName)
    $keyOwned = $true
    try {
        $registry.SetValue('ProgramRoot', $program, 'String')
        $registry.SetValue('StateRoot', $state, 'String')
    } finally { $registry.Dispose() }

    $stage = 'start'
    Invoke-ServiceCommand @('start', $name)
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $service = Get-RehearsalService
        Assert-RehearsalService $service
        if ($service.State -ne 'Start Pending') { break }
        Start-Sleep -Milliseconds 250
    } while ($deadline.Elapsed.TotalSeconds -lt 15)
    $servicePid = [int]$service.ProcessId
    if ($service.State -ne 'Running' -or $servicePid -le 0) { throw 'The rehearsal service did not reach Running.' }
    $process = [Diagnostics.Process]::GetProcessById($servicePid)
    $null = $process.Handle
    if ($process.Path -ine $image) { throw 'The rehearsal process is running a different image.' }

    $stage = 'authenticated-status'
    $reply = Invoke-RehearsalStatus 'rehearsal-status' $servicePid
    if (-not $reply.ok -or $reply.state -cne 'done' -or $reply.data.instance -cne $Instance -or
        $reply.data.service -cne $name -or $reply.data.pid -ne $servicePid) {
        throw 'The authenticated receipt does not identify the isolated service.'
    }
    $refusal = Invoke-RehearsalStatus 'stat' $servicePid
    if ($refusal.ok -or $refusal.state -cne 'failed' -or $refusal.err -cne 'invalid') {
        throw 'The rehearsal accepted an operation beyond its status check.'
    }
} catch {
    $bodyFailure = "$stage - $($_.Exception.Message)"
} finally {
    try {
        if ($serviceOwned) {
            $service = Get-RehearsalService
            Assert-RehearsalService $service
            if ($service.State -ne 'Stopped' -and $service.State -ne 'Stop Pending') { Invoke-ServiceCommand @('stop', $name) }
            $deadline = [Diagnostics.Stopwatch]::StartNew()
            do {
                $service = Get-RehearsalService
                Assert-RehearsalService $service
                if ($service.State -eq 'Stopped') { break }
                Start-Sleep -Milliseconds 250
            } while ($deadline.Elapsed.TotalSeconds -lt 15)
            if ($service.State -ne 'Stopped' -or ($process -and -not $process.WaitForExit(5000))) {
                throw 'The original rehearsal process has not exited.'
            }
            # Capture the stopped instance before deletion. The first SCM
            # sample can already be Stopped, with no original PID to open.
            $scmExitCode = $service.ExitCode
            if ($process) { $serviceExitCode = $process.ExitCode }
            Invoke-ServiceCommand @('delete', $name)
            if (Get-RehearsalService) { throw 'The rehearsal service has not been removed.' }
        }
        if ($keyOwned) { $machine.DeleteSubKey($keyName, $true) }
        if ($rootOwned) {
            Assert-OrdinaryPath $root
            foreach ($file in $copied) { [IO.File]::Delete($file) }
            if ([IO.Directory]::Exists($state)) {
                [IO.File]::Delete($config)
                [IO.Directory]::Delete($state)
            }
            if ([IO.Directory]::Exists($program)) { [IO.Directory]::Delete($program) }
            [IO.Directory]::Delete($root)
        }
    } catch {
        $cleanupFailure = $_.Exception.Message
    } finally {
        if ($process) { $process.Dispose() }
        $machine.Dispose()
        $owner.Dispose()
    }
}

$failureStage = switch ($scmExitCode) {
    0x20000001 { 'identity' }
    0x20000002 { 'image-location' }
    0x20000003 { 'image-protection' }
    0x20000004 { 'registration' }
    0x20000005 { 'configuration' }
    0x20000006 { 'state-permissions' }
    0x20000007 { 'pipe' }
    default { $null }
}
if (-not ($bodyFailure -or $cleanupFailure) -and ($serviceExitCode -ne 0 -or $scmExitCode -ne 0)) {
    $bodyFailure = 'The original rehearsal service did not exit with code 0.'
}
if ($bodyFailure -and $failureStage) { $bodyFailure += " Service stage: $failureStage." }
$ok = -not ($bodyFailure -or $cleanupFailure)
[pscustomobject]@{
    ok = $ok; instance = $Instance; service = $name; servicePid = $servicePid
    registryKey = "HKLM\$keyName"; dataFolder = $state; stagedFiles = $copied.Count
    serviceExitCode = $serviceExitCode; scmExitCode = $scmExitCode; failureStage = $failureStage
    testFailure = $bodyFailure; cleanupFailure = $cleanupFailure
} | ConvertTo-Json -Compress
if (-not $ok) { exit 1 }
