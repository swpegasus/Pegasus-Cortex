[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProjectRoot,
    [Parameter(Mandatory)][string]$ProductPackageRoot,
    [Parameter(Mandatory)][string]$Workspace,
    [Parameter(Mandatory)][string]$OutputExecutable,
    [Parameter(Mandatory)][string]$ReleaseVersion,
    [Parameter(Mandatory)][string]$FileVersion,
    [Parameter(Mandatory)][string]$PublisherThumbprint,
    [string]$Provider = 'Microsoft Software Key Storage Provider'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Only the candidate workspace can supply these resources. The release
# entry stays closed pending installation on a separate, clean machine.
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ([IO.Path]::GetFullPath($ProjectRoot) -ine $sourceRoot -or
    [IO.Path]::GetFullPath($Workspace) -ine (Join-Path $sourceRoot 'artifacts\build\installer-candidate') -or
    [IO.Path]::GetFullPath($ProductPackageRoot) -ine (Join-Path $sourceRoot 'artifacts\release\unified')) {
    throw 'A fresh, project-local candidate and signed unified product are required.'
}

$root = [IO.Path]::GetFullPath($ProjectRoot).TrimEnd('\','/')
. (Join-Path $root 'tools\CortexBuildWorkspace.ps1')
$work = Assert-CortexBuildPath -Path (Join-Path $Workspace 'private-bootstrap') -Boundary (Join-Path $root 'artifacts\build')
$output = [IO.Path]::GetFullPath($OutputExecutable)
$packageBoundary = [IO.Path]::GetFullPath((Join-Path $root 'artifacts\release\.cortex-installer-staging')).TrimEnd('\','/')
if (-not [string]::Equals([IO.Path]::GetDirectoryName($output), $packageBoundary, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The private outer must be created only in the owned installer staging directory.'
}
if ($ReleaseVersion -cnotmatch '^[12]\.\d{4}\.\d{2}\.\d{2}\.\d{2}\.\d{2}\.[A-D]$' -or
    $FileVersion -cnotmatch '^\d{1,5}\.\d{1,5}\.\d{1,5}\.\d{1,5}$' -or
    [IO.Path]::GetFileName($output) -cne 'PegasusCortexInstaller.exe') {
    throw 'Private bootstrap release identity is invalid.'
}
if (Test-Path -LiteralPath $output) { throw 'The public installer output already exists.' }
$version = Get-Content -LiteralPath (Join-Path $root 'VERSION.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]$version.releaseVersion -cne $ReleaseVersion -or [string]$version.fileVersion -cne $FileVersion) {
    throw 'Bootstrap and product release identities differ.'
}
$productAdmission = & (Join-Path $root 'tools\signing\Test-PegasusSignedPackage.ps1') `
    -PackageRoot $ProductPackageRoot -Role product -ReleaseVersion $ReleaseVersion
if (-not $productAdmission.Valid -or
    [string]$productAdmission.RootThumbprint -cne 'C5A084A372E3FD021A91C3B8A17F4C0F14C0A8CB' -or
    [string]$productAdmission.PublisherThumbprint -cne '6AE355621D021F7189D9511488DB4A8CB6240F12' -or
    $PublisherThumbprint -ine [string]$productAdmission.PublisherThumbprint) {
    throw 'The private bootstrap product does not match the pinned release publisher.'
}

# Bind the exact source inputs required for the next protected-load fixture.
# The updated launch environment and allocation guard need fresh qualification.
$fixtureInputs = [ordered]@{
    'tools/windows-installer/native/ProtectedStage.cpp' = '66af9616d91f72beeb541a3721ce25045439b44e1460f1d7fb50aa739103eda3'
    'tools/windows-installer/native/ProtectedStage.h' = 'a178c560c907b5558d3f7df84b45ed8784669eb6d5ce5113882e854e27ba6ecf'
    'tools/windows-installer/native/ResourceFile.cpp' = '378bad4b59f9f9cfb2da6644a26641b1ec3254662036903ca2a3ebf934ec4f8f'
    'tools/windows-installer/native/ResourceFile.h' = '2ba68d037717b63317e7fc9f2b0b5a48bc81520f290bbb333ff193389576ef26'
    'tools/windows-installer/native/ChildLaunch.cpp' = 'e8d0e003ab45e8cc22a2b0f42be4c7b95d5a6b5cb8afb30e2615feeb0885f196'
    'tools/windows-installer/native/ChildLaunch.h' = 'e902a2986dc8d224bd460f7da8748b5fd76c6e6abaa49411f4b32ac7bd629dbe'
}
foreach ($relative in $fixtureInputs.Keys) {
    if ((Get-FileHash -LiteralPath (Join-Path $root $relative) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $fixtureInputs[$relative]) {
        throw "Protected-stage source differs from the prepared fixture: $relative"
    }
}
$shared = Join-Path $root 'third_party\SharedInstallerBootstrap\v1'
$manifestPath = Join-Path $shared 'source-manifest.v1.json'
if ((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant() -cne 'd74b80a796c96c33f5cf35273c93da882ce3e14bbdca2b5e538e57b34212ff89') {
    throw 'The shared bootstrap source manifest differs from its reviewed snapshot.'
}
foreach ($item in @(
    @('LICENSE','d898c7e77d3288b6e97c6a2f47d2107d20e96b45b41ba93c7d749d37846434df'),
    @('PROVENANCE.md','1c5a24bca42bb8b76369f1633e40c5a50c61d8bf068ca02c46eded1f8af7cec6')
)) {
    if ((Get-FileHash -LiteralPath (Join-Path $shared $item[0]) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $item[1]) {
        throw 'The shared bootstrap license or provenance differs from its reviewed snapshot.'
    }
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$names = @('BootstrapContracts.cs','BootstrapControlPipe.cs','EmbeddedBootstrapIdentity.cs','NativeHandoff.cs','OriginalChildLifetime.cs')
if ($manifest.schema -cne 'pegasus.shared-installer-bootstrap.source-manifest/1' -or $manifest.sourceVersion -cne '1.0.1-source' -or
    @($manifest.files).Count -ne $names.Count) { throw 'The shared bootstrap manifest is invalid.' }
foreach ($name in $names) {
    $row = @($manifest.files | Where-Object { $_.path -ceq $name })
    if ($row.Count -ne 1) { throw 'The shared bootstrap source inventory is incomplete.' }
    $file = Get-Item -LiteralPath (Join-Path $shared $name) -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -ne [long]$row[0].bytes -or
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -cne [string]$row[0].sha256) {
        throw 'The shared bootstrap source does not match its reviewed inventory.'
    }
}

$dotnet = Join-Path ${env:ProgramFiles} 'dotnet\dotnet.exe'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf) -or -not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    throw 'The .NET SDK and Visual Studio C++ build tools are required.'
}
$installation = @(& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild `
    Microsoft.VisualStudio.Component.VC.Tools.x86.x64 Microsoft.VisualStudio.Component.Windows11SDK.26100 -property installationPath)
if ($LASTEXITCODE -ne 0 -or $installation.Count -ne 1) { throw 'Visual Studio C++ tools and the Windows 11 SDK are required.' }
$msbuild = Join-Path $installation[0] 'MSBuild\Current\Bin\MSBuild.exe'
foreach ($path in @($msbuild,
    (Join-Path $installation[0] 'MSBuild\Microsoft\VC\v180\Platforms\x64\PlatformToolsets\v145\Toolset.props'),
    (Join-Path $installation[0] 'MSBuild\Microsoft\VC\v180\Platforms\Win32\PlatformToolsets\v145\Toolset.props'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'The exact required MSBuild and v145 x64/Win32 toolsets are unavailable.' }
}
. (Join-Path $PSScriptRoot 'BootstrapBuild.ps1')
Initialize-CortexBootstrapBuild
# Inspect the individual images before nesting. Inspecting the final PE
# alone would miss a debug path embedded in the compressed NSIS plugin.
function Assert-BootstrapReleaseImage([string]$Path, [switch]$ManagedHost) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $reader = [Reflection.PortableExecutable.PEReader]::new($stream, [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            foreach ($entry in $reader.ReadDebugDirectory()) {
                if ($entry.Type -eq 'EmbeddedPortablePdb') { throw 'Bootstrap contains embedded debug symbols.' }
                if ($entry.Type -ne 'CodeView') { continue }
                $pdb = $reader.ReadCodeViewDebugDirectoryData($entry).Path
                if ($ManagedHost -and $pdb -ceq 'C:\a\_work\1\s\src\runtime\artifacts\obj\coreclr\windows.x64.Release\Corehost.Static\singlefilehost.pdb') { continue }
                if ($pdb -match '[:/\\]') { throw 'Bootstrap contains a build path in its debug directory.' }
            }
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}
$toolPins = @{}
foreach ($tool in $dotnet,$msbuild) {
    if ((Get-AuthenticodeSignature -LiteralPath $tool).Status -ne 'Valid') { throw 'The compiler signature could not be verified.' }
    $toolPins[$tool] = (Get-FileHash -LiteralPath $tool).Hash
}
foreach ($relative in $fixtureInputs.Keys) { $toolPins[(Join-Path $root $relative)] = $fixtureInputs[$relative] }
foreach ($row in $manifest.files) { $toolPins[(Join-Path $shared $row.path)] = $row.sha256 }
$managedInputs = @($shared,(Join-Path $root 'Directory.Build.props'),(Join-Path $root 'Directory.Version.props'),
    (Join-Path $root 'NuGet.Config'),(Join-Path $root 'src\PegasusCortex.SetupBootstrap'))
$nativeInputs = @(Join-Path $PSScriptRoot 'native')

if (Test-Path -LiteralPath $work) { throw 'An earlier private bootstrap workspace exists; inspect it before cleanup.' }
New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
foreach ($name in @('managed','guard-generated','guard-win32','guard-obj','inner','outer-generated','outer-x64','outer-obj')) {
    New-Item -ItemType Directory -Path (Join-Path $work $name) -ErrorAction Stop | Out-Null
}
# Use the one stable versioned cache admitted against the complete pinned ZIP.
$nsis = & (Join-Path $root 'tools\dependencies\Get-NsisBuildTool.ps1')
$compiler = [string]$nsis.Compiler
$systemDll = Join-Path ([string]$nsis.Root) 'Plugins\x86-unicode\System.dll'
if ((Get-FileHash -LiteralPath $compiler -Algorithm SHA256).Hash.ToLowerInvariant() -cne '25d1aa7081db1a9de9690b59983f9652b7409a189c3444328cc1841eff693e8d' -or
    (Get-FileHash -LiteralPath $systemDll -Algorithm SHA256).Hash.ToLowerInvariant() -cne '996645d7f16a6294babb6da83478062aed7b72318d7a51b66e90ab5d3edc51a5') {
    throw 'NSIS compiler or plugin differs from the prepared integrity fixture.'
}
$managed = Join-Path $work 'managed\managed-verifier.exe'
$managedProject = Join-Path $root 'src\PegasusCortex.SetupBootstrap\PegasusCortex.SetupBootstrap.csproj'
$managedBuild = Join-Path $work 'managed-build'
Invoke-RequiredBuild $dotnet @('restore', $managedProject, '--artifacts-path',$managedBuild, '--runtime','win-x64','--configfile',(Join-Path $root 'NuGet.Config'),
    '--locked-mode','--disable-parallel','-p:Configuration=Release','-p:SelfContained=true',
    '-p:PublishReadyToRun=false','-p:PublishAot=false','-p:NuGetAudit=false',
    '-p:PublishTrimmed=false','-p:EnableCompressionInSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true') $root $managedInputs $toolPins
Invoke-RequiredBuild $dotnet @('publish', $managedProject, '--artifacts-path',$managedBuild, '--configuration','Release','--runtime','win-x64',
    '--self-contained','true','--no-restore','--disable-build-servers','--output',(Join-Path $work 'managed'),
    '-nodeReuse:false','-p:UseSharedCompilation=false','-p:PublishReadyToRun=false','-p:PublishAot=false',
    '-p:DebugType=None','-p:DebugSymbols=false','-p:EnableSourceLink=false',('-p:PathMap=' + $root + '=/_/Cortex'),'-p:PublishTrimmed=false',
    '-p:EnableCompressionInSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true') $root $managedInputs $toolPins
if (-not (Test-Path -LiteralPath $managed -PathType Leaf)) { throw 'The self-contained managed verifier is missing.' }
Assert-BootstrapReleaseImage $managed -ManagedHost
$managedHash = (Get-FileHash -LiteralPath $managed -Algorithm SHA256).Hash.ToLowerInvariant()
& (Join-Path $root 'tools\windows-installer\New-PegasusManagedGuardHeader.ps1') -ProductRole cortex -ManagedVerifier $managed `
    -OutputHeader (Join-Path $work 'guard-generated\PegasusGuardIdentity.generated.h') | Out-Null
Invoke-RequiredBuild $msbuild @((Join-Path $root 'tools\windows-installer\native\PegasusBootstrapGuard.vcxproj'),
    '/p:Configuration=Release','/p:Platform=Win32','/nodeReuse:false',('/p:BootstrapGeneratedDir=' + (Join-Path $work 'guard-generated')),
    ('/p:OutDir=' + (Join-Path $work 'guard-win32') + '\'),('/p:IntDir=' + (Join-Path $work 'guard-obj') + '\')) $root `
    ($nativeInputs + (Join-Path $work 'guard-generated')) $toolPins
$guard = Join-Path $work 'guard-win32\PegasusBootstrap.dll'
Assert-BootstrapReleaseImage $guard
$guardHash = (Get-FileHash -LiteralPath $guard -Algorithm SHA256).Hash.ToLowerInvariant()
Import-Module (Join-Path $root 'tools\windows-installer\PegasusWindowsInstaller.psm1') -Force
$definition = Read-PegasusInstallerDefinition -Path (Join-Path $root 'deploy\x64\windows-installer.json')
$definition.releaseVersion = $ReleaseVersion; $definition.fileVersion = $FileVersion; $definition.launchPath = 'PegasusCortex.exe'
$inner = Join-Path $work 'inner\inner-installer.exe'
$source = New-PegasusWindowsInstallerSource -Definition $definition -ProductDirectory $ProductPackageRoot -OutputExecutable $inner `
    -PrivateBootstrapGuardDirectory (Join-Path $work 'guard-win32') -PrivateBootstrapGuardSha256 $guardHash `
    -PublisherThumbprint $PublisherThumbprint -Provider $Provider
$sourcePath = Join-Path $work 'inner\private-installer.nsi'
[IO.File]::WriteAllText($sourcePath, $source, [Text.UTF8Encoding]::new($false))
$nsisInputs = @($nsis.Root,$nsis.Archive,$sourcePath,$guard,$ProductPackageRoot,
    (Get-Command pwsh.exe -ErrorAction Stop).Source,(Join-Path $root 'tools\signing'))
$nsisPins = @{
    $compiler = $nsis.CompilerSha256
    $guard = $guardHash
    $sourcePath = (Get-FileHash -LiteralPath $sourcePath).Hash
    $systemDll = '996645d7f16a6294babb6da83478062aed7b72318d7a51b66e90ab5d3edc51a5'
}
# Re-admit the complete distribution and companion inside the retained window.
Invoke-RequiredBuild $compiler @('/V3','/WX','/NOCONFIG','/OUTPUTCHARSET','UTF8',$sourcePath) $work $nsisInputs $nsisPins {
    $again = & (Join-Path $root 'tools\dependencies\Get-NsisBuildTool.ps1')
    if ($again.Root -ine $nsis.Root -or $again.ArchiveSha256 -ine $nsis.ArchiveSha256) { throw 'The compiler distribution changed.' }
    $heldProduct = & (Join-Path $root 'tools\signing\Test-PegasusSignedPackage.ps1') -PackageRoot $ProductPackageRoot -Role product -ReleaseVersion $ReleaseVersion
    if (!$heldProduct.Valid -or $heldProduct.ManifestSha256 -ine $productAdmission.ManifestSha256 -or
        $heldProduct.SignatureSha256 -ine $productAdmission.SignatureSha256) { throw 'The installation source changed.' }
}
Assert-BootstrapReleaseImage $inner
$innerHash = (Get-FileHash -LiteralPath $inner).Hash
if ((Get-FileHash -LiteralPath $managed -Algorithm SHA256).Hash.ToLowerInvariant() -cne $managedHash) { throw 'The managed verifier changed after guard generation.' }
& (Join-Path $root 'tools\windows-installer\New-PegasusBootstrapResources.ps1') -ProductRole cortex -ReleaseVersion $ReleaseVersion `
    -ManagedVerifier $managed -InnerInstaller $inner -OutputDirectory (Join-Path $work 'outer-generated') | Out-Null
if ((Get-FileHash -LiteralPath $managed -Algorithm SHA256).Hash.ToLowerInvariant() -cne $managedHash) { throw 'The embedded verifier generation differs from the guard.' }
$versionWords = $FileVersion.Replace('.', ',')
$versionResource = @"
1 VERSIONINFO
FILEVERSION $versionWords
PRODUCTVERSION $versionWords
FILEFLAGSMASK 0x3fL
FILEFLAGS 0x0L
FILEOS 0x40004L
FILETYPE 0x1L
FILESUBTYPE 0x0L
BEGIN
  BLOCK "StringFileInfo"
  BEGIN
    BLOCK "040904b0"
    BEGIN
      VALUE "CompanyName", "Pegasus\0"
      VALUE "FileDescription", "Pegasus Cortex unified Prod Alpha installer\0"
      VALUE "FileVersion", "$FileVersion\0"
      VALUE "ProductName", "Pegasus Cortex\0"
      VALUE "ProductVersion", "$ReleaseVersion\0"
    END
  END
  BLOCK "VarFileInfo"
  BEGIN
    VALUE "Translation", 0x409, 1200
  END
END
"@
[IO.File]::AppendAllText((Join-Path $work 'outer-generated\BootstrapResources.generated.rc'), "`n" + $versionResource, [Text.UTF8Encoding]::new($false))
# Compile from the same retained resources as the guard. Never enable fixture switches.
$toolPins[$managed] = $managedHash
$toolPins[$inner] = $innerHash
Invoke-RequiredBuild $msbuild @((Join-Path $root 'tools\windows-installer\native\PegasusInstallerBootstrap.vcxproj'),
    '/p:Configuration=Release','/p:Platform=x64','/nodeReuse:false',('/p:BootstrapGeneratedDir=' + (Join-Path $work 'outer-generated')),
    ('/p:OutDir=' + (Join-Path $work 'outer-x64') + '\'),('/p:IntDir=' + (Join-Path $work 'outer-obj') + '\')) $root `
    ($nativeInputs + (Join-Path $work 'outer-generated')) $toolPins
$outer = Join-Path $work 'outer-x64\PegasusInstallerBootstrap.exe'
if (-not (Test-Path -LiteralPath $outer -PathType Leaf)) { throw 'The native outer installer is missing.' }
Assert-BootstrapReleaseImage $outer
$identity = [Diagnostics.FileVersionInfo]::GetVersionInfo($outer)
if ($identity.ProductVersion -cne $ReleaseVersion -or $identity.FileVersion -cne $FileVersion) {
    throw 'The native outer installer release metadata is invalid.'
}
Copy-Item -LiteralPath $outer -Destination $output -ErrorAction Stop
