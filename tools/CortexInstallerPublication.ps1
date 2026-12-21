# Release installer directories are create-only. No fallback to copying
# individual files when the identity-preserving sibling rename is unavailable.
function Publish-CortexInstallerStage {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Stage,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][string]$CompanionManifestSha256,
        [Parameter(Mandatory)][string]$CompanionSignatureSha256
    )
    $ErrorActionPreference = 'Stop'
    $base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $release = Join-Path $base 'artifacts\release'
    if ($Stage -ine (Join-Path $release '.cortex-installer-staging') -or
        [IO.Path]::GetDirectoryName($Destination) -ine $release -or
        [IO.Path]::GetFileName($Destination) -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,95}$' -or
        (Test-Path -LiteralPath $Destination)) { throw 'Use a fresh installer destination directly under artifacts/release.' }

    $shared = Join-Path $base 'third_party\SharedInstallerPublication\v1'
    $pins = @{
        'Pegasus.DirectoryIdentity.cs'='a7ef40af89cc3449636ec45011ca7a53be766471851016be9306f8ee04b7b50d'
        'Pegasus.InstallerPublication.psm1'='c5c2a6bc8cbcbffe83083d4634a231366e0f53927602f22485d1a189cf478ff1'
    }
    foreach ($name in $pins.Keys) {
        $entry = Get-Item -LiteralPath (Join-Path $shared $name) -Force
        if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $entry.FullName).Hash -ine $pins[$name]) {
            throw 'Shared installer publication source differs from its reviewed inventory.'
        }
    }
    Import-Module (Join-Path $shared 'Pegasus.InstallerPublication.psm1') -Scope Local -Force
    $shape = @{
        'LICENSE'='Leaf'; 'README.md'='Leaf'; 'PegasusCortexInstaller.exe'='Leaf'
        'installer-contract.v7.json'='Leaf'; 'package-manifest.json'='Leaf'; 'package-manifest.p7s'='Leaf'
        'product'='Container'; 'trust'='Container'; 'optional-data'='Container'
    }
    function Confirm-Installer([string]$Directory) {
        $verify = Join-Path $PSScriptRoot 'signing\Test-PegasusSignedPackage.ps1'
        $installer = & $verify -PackageRoot $Directory -Role product-installer -ReleaseVersion $ReleaseVersion
        $companion = & $verify -PackageRoot (Join-Path $Directory 'product') -Role product -ReleaseVersion $ReleaseVersion
        foreach ($observed in @($installer, $companion)) {
            if ($observed.Valid -ne $true -or $observed.ReleaseVersion -cne $ReleaseVersion -or
                $observed.RootThumbprint -ine 'C5A084A372E3FD021A91C3B8A17F4C0F14C0A8CB' -or
                $observed.PublisherThumbprint -ine '6AE355621D021F7189D9511488DB4A8CB6240F12') {
                throw 'Installer or companion release signature mismatch.'
            }
        }
        if ($companion.ManifestSha256 -ine $CompanionManifestSha256 -or
            $companion.SignatureSha256 -ine $CompanionSignatureSha256) {
            throw 'The installer companion differs from the admitted product.'
        }
        return $installer
    }
    $before = Confirm-Installer $Stage
    $commit = Invoke-PegasusStagedDirectoryPublish -StagingRoot $Stage -DestinationRoot $Destination -ExpectedNewEntries $shape
    if ($commit.Mode -cne 'AtomicCreate' -or @($commit.CleanupPending).Count -or (Test-Path -LiteralPath $Stage)) {
        throw 'Installer publication was not confirmed. Preserve both locations for review.'
    }
    $after = Confirm-Installer $Destination
    if ($before.ManifestSha256 -cne $after.ManifestSha256 -or $before.SignatureSha256 -cne $after.SignatureSha256) {
        throw 'The installer changed during publication. Preserve the destination for review.'
    }
    return $after
}
