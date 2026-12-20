#requires -Version 7.4
# Inspect the release wizard with inert placeholders. No installer runs here.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
Import-Module (Join-Path $root 'tools\windows-installer\PegasusWindowsInstaller.psm1') -Force
$definition = Read-PegasusInstallerDefinition -Path (Join-Path $root 'deploy\x64\windows-installer.json')
$expected = 'installer/PegasusCortexInstaller.exe'
foreach ($file in 'tools\New-PegasusCortexNsisInstaller.ps1','deploy\x64\New-PegasusCortexV2PackageManifest.ps1') {
    $contract = Get-Content -LiteralPath (Join-Path $root $file) -Raw
    if (-not $contract.Contains("the signed coordinator is cached as $expected;", [StringComparison]::Ordinal)) {
        throw "Maintenance identity differs from the protected bootstrap in $file."
    }
}

$trial = [IO.Directory]::CreateTempSubdirectory('CortexInstallerSource-')
try {
    $product = Join-Path $trial.FullName 'product'
    foreach ($relative in 'PegasusCortex.Setup.exe','PegasusCortex.exe','branding\Cortex.Setup.ico',
        'licenses\INSTALLATION-NOTICES.txt','installer\Invoke-PegasusProdAlphaTrust.ps1','docs\STARTER_PROGRAMMING_TENETS.txt') {
        $file = Join-Path $product $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file)) | Out-Null
        [IO.File]::WriteAllText($file, 'inert test input')
    }
    $guard = Join-Path $trial.FullName 'PegasusBootstrap.dll'
    [IO.File]::WriteAllText($guard, 'test guard identity only')
    $request = @{
        ProductDirectory=$product
        Definition=$definition
        PrivateBootstrapGuardDirectory=$trial.FullName
        PrivateBootstrapGuardSha256=(Get-FileHash -LiteralPath $guard).Hash.ToLowerInvariant()
    }
    $source = New-PegasusWindowsInstallerSource @request
    foreach ($fragment in @(
        'PegasusBootstrap::Admit /NOUNLOAD',
        'StrCpy $PayloadRoot "$PayloadSourceRoot\product"',
        '"$PayloadRoot\PegasusCortex.Setup.exe" "install-package" "$PayloadRoot"',
        'PegasusBootstrap::CurrentOuterPath /NOUNLOAD',
        'CopyFiles /SILENT "$PayloadSourceRoot\PegasusCortexInstaller.exe" "$INSTDIR\installer\PegasusCortexInstaller.exe"',
        '"$INSTDIR\installer\PegasusCortexInstaller.exe" /MAINTENANCE=modify',
        '"$INSTDIR\installer\PegasusCortexInstaller.exe" /MAINTENANCE=repair',
        'Delete "$INSTDIR\installer\PegasusCortexInstaller.exe"'
    )) {
        if (-not $source.Contains($fragment, [StringComparison]::Ordinal)) {
            throw "Missing protected wizard operation $fragment"
        }
    }
    if ($source.Contains('installer\Setup.exe') -or $source.Contains('CopyFiles /SILENT "$EXEPATH"') -or
        $source.Contains('installer\PegasusCortex.Setup.exe')) {
        throw 'The protected wizard contains a legacy backend or unverified maintenance route.'
    }
    [IO.File]::AppendAllText($guard, 'altered')
    $refused = $false
    try { New-PegasusWindowsInstallerSource @request | Out-Null }
    catch { if ($_.Exception.Message -notlike '*guard does not match*') { throw }; $refused = $true }
    if (-not $refused) { throw 'The wizard accepted the changed guard.' }
} finally {
    $trial.Refresh()
    if ($trial.Parent.FullName -ine [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        -not $trial.Name.StartsWith('CortexInstallerSource-', [StringComparison]::Ordinal) -or
        ($trial.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        @(Get-ChildItem -LiteralPath $trial.FullName -Force -Recurse | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) {
        throw 'The source fixture directory changed.'
    }
    Remove-Item -LiteralPath $trial.FullName -Recurse -Force
}
'PASS guarded installer source, root setup, maintenance copy, Modify, Repair, removal and changed guard refusal.'
