[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputRoot,
    [ValidatePattern('^10\.0\.\d+$')][string]$RuntimeVersion = '10.0.16',
    [ValidatePattern('^PegasusCortex\.Rehearsal(\.[A-Za-z0-9_-]{1,32})?$')]
    [string]$ServiceName = 'PegasusCortex.Rehearsal',
    [string]$CerebralRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$fixtureParent = Join-Path $source '.tmp'
$output = [IO.Path]::GetFullPath($OutputRoot)
if (-not [IO.Path]::IsPathFullyQualified($OutputRoot) -or
    [IO.Path]::GetDirectoryName($output) -ine $fixtureParent -or
    (Test-Path -LiteralPath $output)) {
    throw 'Use a new, absolute, direct child of the Cortex checkout .tmp folder for the rehearsal.'
}

function Assert-OrdinaryPath([string]$Path) {
    for ($current = $Path; $current; $current = Split-Path -Parent $current) {
        if ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "A rehearsal path is linked: $current"
        }
    }
}

Assert-OrdinaryPath $source
[IO.Directory]::CreateDirectory($fixtureParent) | Out-Null
Assert-OrdinaryPath $fixtureParent
New-Item -ItemType Directory -Path $output -ErrorAction Stop | Out-Null

$pegasus = Join-Path $output 'Pegasus'
$cortex = Join-Path $pegasus 'Cortex'
$runtime = Join-Path $pegasus 'Shared\Dotnet'
$work = Join-Path $output 'build'
$dotnetRoot = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet'
$dotnet = Join-Path $dotnetRoot 'dotnet.exe'
Assert-OrdinaryPath $dotnet
[IO.Directory]::CreateDirectory($work) | Out-Null

# The compile inputs stay in the source checkout. Any lock-file updates belong
# to the rehearsal, including for referenced projects.
$restoreProps = Join-Path $work 'Restore.props'
@'
<Project>
  <PropertyGroup>
    <NuGetLockFilePath>$(MSBuildThisFileDirectory)locks\$(MSBuildProjectName).json</NuGetLockFilePath>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $restoreProps -Encoding utf8

function Publish-Role([string]$ProjectRoot, [string]$Project, [string]$App, [string]$Destination) {
    $projectPath = Join-Path $ProjectRoot "src\$Project\$Project.csproj"
    Assert-OrdinaryPath $projectPath
    $publish = Join-Path $work "publish\$Project"
    & $dotnet publish $projectPath -c Release -r win-x64 --self-contained false --nologo `
        --disable-build-servers '-m:1' '-nr:false' --artifacts-path (Join-Path $work 'obj') -o $publish `
        '-p:UseSharedCompilation=false' '-p:PublishSingleFile=false' '-p:PublishTrimmed=false' `
        '-p:AgentOpsNeedsProcessHost=false' '-p:AgentOpsNeedsUiHost=false' `
        '-p:CortexOwnerAdminReuseUnchangedRoles=true' '-p:CortexFlatLayout=true' `
        '-p:RestoreLockedMode=false' '-p:NuGetAudit=false' `
        "-p:CustomBeforeDirectoryBuildProps=$restoreProps" `
        '-p:AppHostDotNetSearch=AppRelative' '-p:AppHostRelativeDotNet=..\Shared\Dotnet' | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The rehearsal publish failed for $Project." }

    $exe = Join-Path $publish "$App.exe"
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing published entry point: $App" }
    $image = [IO.File]::ReadAllBytes($exe)
    if ($image.Length -lt 64 -or [BitConverter]::ToUInt16($image, 0) -ne 0x5a4d) { throw "Invalid apphost: $App" }
    $pe = [BitConverter]::ToInt32($image, 60)
    if ($pe -lt 64 -or $pe -gt $image.Length - 6 -or [BitConverter]::ToUInt32($image, $pe) -ne 0x4550 -or
        [BitConverter]::ToUInt16($image, $pe + 4) -ne 0x8664 -or
        -not [Text.Encoding]::ASCII.GetString($image).Contains('..\Shared\Dotnet', [StringComparison]::Ordinal)) {
        throw "The apphost does not match the x64 shared-layout contract: $App"
    }

    [int]$sharedFiles = 0
    foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
        $target = Join-Path $Destination $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            if ((Get-FileHash -LiteralPath $file.FullName).Hash -cne (Get-FileHash -LiteralPath $target).Hash) {
                throw "Nonidentical files target the same rehearsal path: $Project / $relative"
            }
            $sharedFiles++
        } else {
            Copy-Item -LiteralPath $file.FullName -Destination $target
        }
    }
    [pscustomobject]@{ project = $Project; executable = "$App.exe"; identicalFilesMerged = $sharedFiles }
}

$roles = [ordered]@{
    'Pegasus.AgentOps.ProcessHost' = 'Pegasus.AgentOps.ProcessHost'
    'Pegasus.AgentOps.UiHost' = 'Pegasus.AgentOps.UiHost'
    'PegasusCortex.App' = 'PegasusCortex.Semantics'
    'Pegasus.AgentOps.Tray' = 'PegasusCortex.Host'
    'Pegasus.AgentOps.Service' = 'PegasusCortex.ExecutionService'
    'PegasusCortex.Launcher' = 'PegasusCortex'
    'PegasusCortex.Setup' = 'PegasusCortex.Setup'
    'pao' = 'pao'
}
$cortexRoles = @(foreach ($role in $roles.GetEnumerator()) {
    Publish-Role $source $role.Key $role.Value $cortex
})
$cerebralRoles = @()
if ($CerebralRoot) {
    $cerebralRoles = @(foreach ($role in 'Cerebral.Worker', 'Cerebral.Integrator', 'Cerebral.Orchestrator') {
        Publish-Role $CerebralRoot $role $role (Join-Path $pegasus 'Cerebral')
    })
}

foreach ($relative in @('dotnet.exe', "host\fxr\$RuntimeVersion", "shared\Microsoft.NETCore.App\$RuntimeVersion",
        "shared\Microsoft.WindowsDesktop.App\$RuntimeVersion", "shared\Microsoft.AspNetCore.App\$RuntimeVersion")) {
    $inputPath = Join-Path $dotnetRoot $relative
    Assert-OrdinaryPath $inputPath
    if (Test-Path -LiteralPath $inputPath -PathType Container) {
        if (@(Get-ChildItem -LiteralPath $inputPath -Recurse -Force -Attributes ReparsePoint).Count) {
            throw "The runtime contains a linked entry: $inputPath"
        }
    }
    $destination = Join-Path $runtime $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
    Copy-Item -LiteralPath $inputPath -Destination $destination -Recurse -ErrorAction Stop
}
foreach ($product in @(Get-Item -LiteralPath $cortex) + @(Get-Item -LiteralPath (Join-Path $pegasus 'Cerebral') -ErrorAction SilentlyContinue)) {
    if (@(Get-ChildItem -LiteralPath $product.FullName -Filter 'coreclr.dll' -Recurse -File).Count) {
        throw "The $($product.Name) program folder contains a private CLR."
    }
    foreach ($configuration in Get-ChildItem -LiteralPath $product.FullName -Filter '*.runtimeconfig.json' -File) {
        $options = (Get-Content -Raw -LiteralPath $configuration.FullName | ConvertFrom-Json).runtimeOptions
        $frameworks = if ($options.PSObject.Properties['frameworks']) { $options.frameworks } else { $options.framework }
        foreach ($framework in $frameworks) {
            $required = [version]$framework.version
            $available = [version]$RuntimeVersion
            if ($framework.name -cnotin @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App', 'Microsoft.AspNetCore.App') -or
                $required.Major -ne $available.Major -or $required.Minor -ne $available.Minor -or $required -gt $available) {
                throw "The staged shared runtime cannot meet $($configuration.Name) requirements."
            }
        }
    }
}

# A plan is data-only. The current product service has fixed registry and pipe
# identities, so the alternate name alone is insufficient to run it safely.
[pscustomobject]@{
    kind = 'clean-layout-rehearsal'
    cortex = $cortexRoles
    cerebral = $cerebralRoles
    sharedRuntime = $runtime
    runtimeVersion = $RuntimeVersion
    machinePathEntry = $cortex
    servicePlan = [ordered]@{
        name = $ServiceName
        serviceKey = "HKLM\SYSTEM\CurrentControlSet\Services\$ServiceName"
        productionProductKey = 'HKLM\SOFTWARE\Pegasus\Cortex'
        image = Join-Path $cortex 'PegasusCortex.ExecutionService.exe'
        rehearsalData = Join-Path $output 'state\Cortex'
        requiresIsolatedProductBinding = $true
        applied = $false
        started = $false
    }
    packagedApplicationsLaunched = $false
} | ConvertTo-Json -Depth 6
