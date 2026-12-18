[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ExpectedDriverSha256,
    [ValidateSet('UnicodeInterop','WorkerSyntax')][string]$FixtureMode = 'UnicodeInterop'
)

# Fixture only. Dot-source in the reviewed persistent pwsh host; if an owned
# child remains uncertain, this runspace retains its archive/source/lock cohort.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or -not [Environment]::UserInteractive -or
    $PSVersionTable.PSEdition -ne 'Core' -or [IO.Path]::GetFileName([Environment]::ProcessPath) -ine 'pwsh.exe') { throw 'The fixed fixture requires an interactive x64 Windows pwsh host.' }
if ($MyInvocation.InvocationName -ne '.') { throw 'Dot-source this fixture in the reviewed persistent pwsh host.' }
$currentProcess = [Diagnostics.Process]::GetCurrentProcess()
try { if ($currentProcess.SessionId -le 0) { throw 'The fixed fixture requires a signed-in user session.' } } finally { $currentProcess.Dispose() }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$impersonated = [Security.Principal.WindowsIdentity]::GetCurrent($true)
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($identity.IsSystem -or $null -ne $impersonated -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The fixed fixture requires an ordinary, non-impersonated user.'
    }
} finally { if ($null -ne $impersonated) { $impersonated.Dispose() }; $identity.Dispose() }
if (Get-Variable -Name PegasusNoEffectRetained -Scope Global -ErrorAction SilentlyContinue) { throw 'A previous fixture scope is still retained.' }
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$cerebral = Join-Path (Split-Path -Parent $root) 'Pegasus Cerebral'
$driver = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
$entries = @(
    @('tests\PegasusCortex.Setup.Tests\FixtureSourcePinsBootstrap.cs',10156,'f906f840f065c8a23efe80cb7ddd227ab08fe1244d6039103692052e6895f790'),
    @('tests\PegasusCortex.Setup.Tests\FixtureGlobalUsings.cs',180,'1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398'),
    @('tools\windows-installer\shared\RetainedWindowsPath.cs',6284,'4ea20bcdcd3a2dfbe34e00065d37cf12c13abca2e032bf44305d21e09ba406a9'),
    @('tools\windows-installer\shared\RetainedBuildInputs.cs',7072,'1127f88908317574a2e756bdde55b03753d4db59d39ffe35b8586c2a53b5a7d1'),
    @('tools\windows-installer\shared\PrivateBuildContext.cs',8602,'ff71ed65291154b74992b5f8c9429dd3596ba3cb7216240c31fa9a9ba91edf76'),
    @('tools\windows-installer\shared\OwnedBuildJob.cs',9898,'2d274fc1774477c6262a9bd7810dd84ef9d7e239a328187237b03f7902492df3'),
    @('tools\windows-installer\shared\OwnedBuildProcess.cs',26076,'5e4e24ef5c34cf00df624c52401bb1a2175e45d7dc282bd85b4778af6cb173fa'),
    @('src\PegasusCortex.Setup\CortexPublicationAccessPolicy.cs',6224,'da02efa62e25027bc02258377a0ee704cf4e58a3074bad3bd9928239bb2dae1c'),
    @('tests\PegasusCortex.Setup.Tests\NoEffectCacheCustody.cs',25542,'25893a3f36f1b0adac700853dedaf4e342f29405c51edb8645f909820c4badb9'),
    @('tools\dependencies\CortexNsisPinnedArchive.psm1',16863,'5cdde5539ccbd70f5ce448ea031430ef121880165e9c9369109b28b832368bd1'),
    @('tools\dependencies\nsis-3.12.json',1396,'5a0dff158dd692a2d2aa81fa500982c444a7f24dca1028ec2fb209ce1159c607')
)
# Pin rows must be refreshed after any reviewed source change; they are not a
# mechanism to approve modified source at runtime.
$streams = [Collections.Generic.List[IO.FileStream]]::new()
$scope = $null; $fixture = $null; $archive = $null; $keep = $false; $primaryFailure = $null
try {
    $typeNames = @('NoEffectCacheCustody','NoEffectSourceCustody','Pegasus.InstallerBuild.Shared.OwnedBuildProcess',
        'Pegasus.InstallerBuild.Shared.OwnedBuildJob','Pegasus.InstallerBuild.Shared.RetainedWindowsPath',
        'Pegasus.InstallerBuild.Shared.RetainedBuildInputs','Pegasus.InstallerBuild.Shared.PrivateBuildContext',
        'Pegasus.Cortex.Setup.CortexPublicationAccessPolicy')
    foreach ($name in @('FixtureSourcePinsBootstrap','Pegasus.Cortex.Build.NsisDirectory') + $typeNames) {
        foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
            if ($null -ne $assembly.GetType($name, $false)) { throw "Competing fixture type is already loaded: $name" }
        }
    }
    $all = [Collections.Generic.List[object]]::new()
    foreach ($entry in $entries) { $all.Add(@([IO.Path]::GetFullPath((Join-Path $root $entry[0])),[long]$entry[1],[string]$entry[2])) }
    $nsi = $null; $emitter = $null
    if ($FixtureMode -eq 'UnicodeInterop') {
        $nsi = [IO.Path]::GetFullPath((Join-Path $cerebral 'tests\Packaging.Tests\UnicodeNsExecInterop.nsi'))
        $emitter = [IO.Path]::GetFullPath((Join-Path $cerebral 'tests\Packaging.Tests\UnicodeNsExecPathEmitter.ps1'))
        foreach ($item in @(@($nsi,1146,'077f29fad12c37093e2cfcff0c64843f11c40984ee35a54b46bb098ea19a39cb'),@($emitter,422,'aa65cf124c0264214b2c0f452ad4636fb320948bfe5be5e36fd80afad65c0850'))) {
            $all.Add(@($item[0], [long]$item[1], $item[2]))
        }
    }
    $all.Add(@($driver,(Get-Item -LiteralPath $driver).Length,$ExpectedDriverSha256))
    $workerSources = @()
    if ($FixtureMode -eq 'WorkerSyntax') {
        $workerRows = @(
            @((Join-Path $cerebral 'setup\Worker.nsi'),25829,'ff164615c997751d0c9eb52bfa08bd4b791532c408121b6c1a1c022c7cf30c94'),
            @((Join-Path $cerebral 'Directory.Build.props'),1403,'18e1a4d59f9df4cc8241b564de9beebb02f8c6e04ed69f768161c1ae52bc5af3'),
            @((Join-Path $cerebral 'assets\branding\cerebral-setup.ico'),119352,'30c61037ad112c645818d48908c177af6df585479d0b2a5190a36d68d135fedf'),
            @((Join-Path $cerebral 'assets\branding\cerebral\cerebral-installer-sidebar.bmp'),618006,'edd0faed1caa9d0a37994ece8feea2221d796168792234ca2613f0a75ae941fc'),
            @((Join-Path $root 'artifacts\build\current\release-work\guard-x86\PegasusBootstrap.dll'),139776,'7b18360d31444eb25bbc777512f8bdb2f122937577a36392ba9b6053dc2d0bac')
        )
        foreach ($row in $workerRows) {
            $path = [IO.Path]::GetFullPath($row[0]); $workerSources += $path
            $all.Add(@($path,[long]$row[1],[string]$row[2]))
        }
    }
    foreach ($row in $all) {
        $stream = [IO.FileStream]::new($row[0], [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $streams.Add($stream)
        if ($stream.Length -ne $row[1] -or (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant() -cne $row[2]) { throw 'A held fixture source does not match its reviewed pin.' }
        $stream.Position = 0
    }
    $reader = [IO.StreamReader]::new($streams[0], [Text.Encoding]::UTF8, $true, 4096, $true)
    try { $bootstrapText = $reader.ReadToEnd() } finally { $reader.Dispose(); $streams[0].Position = 0 }
    $bootstrapTypes = @(Add-Type -TypeDefinition $bootstrapText -PassThru -ErrorAction Stop)
    $bootstrapType = @($bootstrapTypes | Where-Object FullName -CEQ 'FixtureSourcePinsBootstrap')
    if ($bootstrapType.Count -ne 1) { throw 'Bootstrap source type ownership is unexpected.' }
    foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
        $candidate = $assembly.GetType('FixtureSourcePinsBootstrap', $false)
        if ($null -ne $candidate -and $candidate -ne $bootstrapType[0]) { throw 'A competing source bootstrap appeared.' }
    }
    $bootstrapType = $bootstrapType[0]
    $bootstrapType::RequireOrdinaryProcessToken()
    $scope = $bootstrapType::Open([string[]]($all | ForEach-Object { $_[0] }))
    foreach ($stream in $streams) { $stream.Position = 0 }
    for ($i=0; $i -lt $all.Count; $i++) {
        $scope.RequireExact($all[$i][0], $all[$i][1], $all[$i][2])
        if ((Get-FileHash -InputStream $streams[$i] -Algorithm SHA256).Hash.ToLowerInvariant() -cne $all[$i][2]) { throw 'A held source changed before compilation.' }
        $streams[$i].Position = 0
    }
    $csPaths = [string[]](1..8 | ForEach-Object { $all[$_][0] })
    $types = @(Add-Type -LiteralPath $csPaths -CompilerOptions '/nullable:enable' -PassThru -ErrorAction Stop)
    $fixtureType = $types | Where-Object FullName -CEQ 'NoEffectCacheCustody'
    if (@($fixtureType).Count -ne 1 -or $fixtureType.Assembly -ne ($types[0].Assembly)) { throw 'Fixture type ownership is unexpected.' }
    foreach ($name in $typeNames) {
        $owned = $fixtureType.Assembly.GetType($name, $false)
        if ($null -eq $owned) { throw "Fixture source type ownership is unexpected: $name" }
        foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
            $candidate = $assembly.GetType($name, $false)
            if ($null -ne $candidate -and $candidate -ne $owned) { throw "A competing fixture type appeared: $name" }
        }
    }
    Import-Module -Name $all[9][0] -ErrorAction Stop
    $contract = Get-Content -LiteralPath $all[10][0] -Raw -Encoding UTF8 | ConvertFrom-Json
    $archivePath = Join-Path $root 'artifacts\dependencies\nsis-3.12.zip'
    $archive = CortexNsisPinnedArchive\Open-CortexNsisPinnedArchive -ArchivePath $archivePath -Contract $contract
    $fixture = if ($FixtureMode -eq 'WorkerSyntax') { $fixtureType::OpenWorkerSyntax() } else { $fixtureType::Open() }
    if ([IO.Directory]::Exists($fixture.CacheDirectory)) { CortexNsisPinnedArchive\Assert-CortexNsisCacheExact -Archive $archive -Directory $fixture.CacheDirectory }
    else { [void](CortexNsisPinnedArchive\Expand-CortexNsisPinnedArchive -Archive $archive -Destination $fixture.CacheDirectory) }
    $files = [string[]]@($archive.Files.Values | ForEach-Object { Join-Path $fixture.CacheDirectory ($_.Relative.Replace('/', '\')) })
    $directories = [string[]]@($archive.Directories.Values | ForEach-Object { Join-Path $fixture.CacheDirectory ($_.Replace('/', '\')) })
    if ($FixtureMode -eq 'WorkerSyntax') { $fixture.CaptureWorkerSyntax($files, $directories, [string[]]$workerSources) }
    else { $fixture.CaptureCacheFiles($files, $directories, $nsi, $emitter, [Environment]::ProcessPath) }
    CortexNsisPinnedArchive\Assert-CortexNsisCacheExact -Archive $archive -Directory $fixture.CacheDirectory
    $global:PegasusNoEffectRetained = [pscustomobject]@{ Fixture=$fixture; Archive=$archive; SourcePins=$scope; Streams=$streams }
    if ($FixtureMode -eq 'WorkerSyntax') { $fixture.CompileWorkerSyntax() }
    else {
        $fixture.CompileFixedUnicodeFixture([Environment]::ProcessPath)
        $fixture.RunFixedUnicodeFixture([Environment]::ProcessPath)
    }
} catch { $primaryFailure = $_; throw }
finally {
    if ($null -ne $fixture -and -not $fixture.CanRelease) { $keep = $true; Write-Warning 'Fixture outcome is uncertain; keep this host alive and use PegasusNoEffectRetained.Fixture to observe the same owner.' }
    if (-not $keep) {
        $cleanupFailures = [Collections.Generic.List[Exception]]::new()
        try { if ($null -ne $fixture) { $fixture.Dispose() } } catch { $cleanupFailures.Add($_.Exception) }
        try { if ($null -ne $archive) { CortexNsisPinnedArchive\Close-CortexNsisPinnedArchive -Archive $archive } } catch { $cleanupFailures.Add($_.Exception) }
        try { if ($null -ne $scope) { $scope.Dispose() } } catch { $cleanupFailures.Add($_.Exception) }
        foreach ($stream in $streams) { try { $stream.Dispose() } catch { $cleanupFailures.Add($_.Exception) } }
        Remove-Variable -Name PegasusNoEffectRetained -Scope Global -ErrorAction SilentlyContinue
        if ($cleanupFailures.Count -gt 0) {
            if ($null -ne $primaryFailure) { Write-Warning 'Fixture cleanup also failed; the original failure remains primary.' }
            else { throw [AggregateException]::new('Fixture cleanup failed.', [Exception[]]$cleanupFailures.ToArray()) }
        }
    }
}
