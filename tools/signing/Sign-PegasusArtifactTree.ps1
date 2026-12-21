[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$PublisherThumbprint,
    [string]$Provider = 'Microsoft Software Key Storage Provider',
    [switch]$IncludePowerShell,
    [switch]$PreserveValidPublisherSignatures,
    [hashtable]$PreservedFileHashes=@{},
    [switch]$SingleAttempt,
    [string[]]$ExpectedSignableRelativePaths=@()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'PegasusSigning.psm1') -Force

$root = [IO.Path]::GetFullPath($PackageRoot).TrimEnd('\', '/')
function Get-BoundedProductInventory {
    param([string]$SelectedRoot)
    $files=[Collections.Generic.List[IO.FileInfo]]::new(20000)
    $directories=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $pending=[Collections.Generic.Stack[string]]::new()
    $pending.Push($SelectedRoot)
    $seen=0
    while($pending.Count-ne0){
        $current=$pending.Pop()
        $directory=[IO.DirectoryInfo]::new($current)
        if(-not$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)){
            throw 'A selected product directory is absent or redirected.'
        }
        if(-not$directories.Add($directory.FullName)){throw 'A selected product directory repeats.'}
        foreach($entry in $directory.EnumerateFileSystemInfos()){
            $seen++
            if($seen-gt20000){throw 'The signable product inventory exceeds its fixed entry bound.'}
            if($entry.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'A selected product member is redirected.'}
            $relative=[IO.Path]::GetRelativePath($SelectedRoot,$entry.FullName)
            if([IO.Path]::IsPathRooted($relative) -or $relative.StartsWith('..') -or [string]::IsNullOrWhiteSpace($relative)){
                throw 'A selected product member escaped the admitted root.'
            }
            if($entry -is [IO.DirectoryInfo]){
                if($pending.Count-ge20000){throw 'The product directory queue exceeds its fixed bound.'}
                $pending.Push($entry.FullName)
            }elseif($entry -is [IO.FileInfo]){$files.Add($entry)}
            else{throw 'An unsupported product member is present.'}
        }
    }
    return [pscustomobject]@{Files=$files;Directories=$directories}
}
function Assert-BoundedNoPrivateKeyMaterial {
    param([Collections.Generic.IReadOnlyList[IO.FileInfo]]$Files)
    $privateExtensions=@('.pfx','.p12','.p8','.key','.pem','.pvk','.jks','.keystore')
    foreach($item in $Files){
        if($privateExtensions -ccontains $item.Extension.ToLowerInvariant() -or
           $item.BaseName -match '(?i)(?:^|[-_. ])(?:private[-_ ]?key|signing[-_ ]?secret|password|pin)(?:$|[-_. ])'){
            throw "Private-key-shaped package content is prohibited: '$($item.FullName)'."
        }
        if($item.Length-le1048576 -and $item.Extension -in @('.txt','.json','.xml','.config','.ps1','.psm1','.md','.cer')){
            $stream=$null;$primary=$null
            try{
                $stream=[IO.FileStream]::new($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
                if($stream.Length-gt1048576 -or $stream.Length-lt0){throw 'A selected private-key scan input changed its bounded length.'}
                $bytes=[byte[]]::new([int]$stream.Length)
                $stream.ReadExactly($bytes,0,$bytes.Length)
                if($stream.Length-ne$bytes.Length){throw 'A selected private-key scan input changed while held.'}
                if([Text.Encoding]::ASCII.GetString($bytes) -match '-----BEGIN (?:ENCRYPTED )?PRIVATE KEY-----'){
                    throw "Private key text is prohibited in a package: '$($item.FullName)'."
                }
            }catch{$primary=$_.Exception}
            finally{
                if($null-ne$stream){
                    try{$stream.Dispose()}catch{
                        if($null-ne$primary){throw [AggregateException]::new('Private-key refusal and reader close both failed',([Exception[]]@($primary,$_.Exception)))}
                        throw
                    }
                }
            }
            if($null-ne$primary){throw $primary}
        }
    }
}
if($SingleAttempt){
    if($PreserveValidPublisherSignatures -or $PreservedFileHashes.Count-ne0){throw 'The full-product one-attempt route cannot preserve caller-supplied signatures.'}
    if($ExpectedSignableRelativePaths.Count-lt1 -or $ExpectedSignableRelativePaths.Count-gt16000){throw 'The one-attempt signer requires the fixed held signable inventory.'}
    $bounded=Get-BoundedProductInventory -SelectedRoot $root
    Assert-BoundedNoPrivateKeyMaterial -Files $bounded.Files
}else{Assert-PegasusNoPrivateKeyMaterial -Root $root}
$trust = Read-PegasusTrustBundle -PackageRoot $root
$publisher = Get-PegasusStoreCertificate `
    -Thumbprint $PublisherThumbprint `
    -StoreLocation CurrentUser `
    -Provider $Provider `
    -RequirePrivateKey
if ((ConvertTo-PegasusThumbprint $publisher.Thumbprint) -cne
    (ConvertTo-PegasusThumbprint $trust.Publisher.Thumbprint)) {
    throw 'The selected private publisher key does not match the package public trust bundle.'
}

$extensions = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($extension in @('.exe', '.dll')) { $null = $extensions.Add($extension) }
if ($IncludePowerShell) {
    foreach ($extension in @('.ps1', '.psm1', '.psd1')) { $null = $extensions.Add($extension) }
}
# Collect the whole branch output. Strict mode also needs an array for a single installer.
$files = @(
    if ($SingleAttempt) {
        $bounded.Files | Where-Object { $extensions.Contains($_.Extension) } | Sort-Object FullName
    } else {
        Get-ChildItem -LiteralPath $root -Recurse -Force -File -ErrorAction Stop |
            Where-Object { $extensions.Contains($_.Extension) } | Sort-Object FullName
    }
)
if ($files.Count -eq 0) { throw 'The artifact tree contains no signable files.' }
if($SingleAttempt){
    $expectedNames=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($name in $ExpectedSignableRelativePaths){
        if($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._/-]{0,238}$' -or $name.Contains('..') -or $name.Contains('\') -or
           -not$expectedNames.Add($name)){throw 'The held signable inventory contains an unsafe or duplicate relative name.'}
    }
    $actualNames=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($file in $files){[void]$actualNames.Add([IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/'))}
    if(-not$expectedNames.SetEquals($actualNames)){throw 'The exact held and actual signable product inventories differ before signing.'}
}
function Assert-PegasusPreservedSignature {
    param([string]$Path,[string]$ExpectedSha256,[string]$SelectedPublisher)
    if($ExpectedSha256-cnotmatch '^[a-f0-9]{64}$' -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()-cne$ExpectedSha256){throw 'A preserved artifact changed.'}
    $signature=Get-AuthenticodeSignature -LiteralPath $Path -ErrorAction Stop
    if($null-eq$signature.SignerCertificate -or (ConvertTo-PegasusThumbprint $signature.SignerCertificate.Thumbprint)-cne(ConvertTo-PegasusThumbprint $SelectedPublisher) -or $signature.Status-in@([Management.Automation.SignatureStatus]::NotSigned,[Management.Automation.SignatureStatus]::HashMismatch)){throw 'A preserved artifact is not signed by the selected publisher.'}
}
$signedCount=0;$preservedCount=0
foreach ($file in $files) {
    $relative=[IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
    if($PreservedFileHashes.ContainsKey($relative))
    {
        $expected=[string]$PreservedFileHashes[$relative]
        if(-not $PreserveValidPublisherSignatures){throw 'Preserved hash input requires explicit preservation mode.'}
        Assert-PegasusPreservedSignature -Path $file.FullName -ExpectedSha256 $expected -SelectedPublisher $publisher.Thumbprint
        $preservedCount++
        continue
    }
    if($PreserveValidPublisherSignatures)
    {
        $existing=Get-AuthenticodeSignature -LiteralPath $file.FullName -ErrorAction Stop
        if($existing.Status -eq [Management.Automation.SignatureStatus]::Valid -and
           $null -ne $existing.SignerCertificate -and
           (ConvertTo-PegasusThumbprint $existing.SignerCertificate.Thumbprint) -ceq
           (ConvertTo-PegasusThumbprint $publisher.Thumbprint)){$preservedCount++;continue}
    }
    if($SingleAttempt){
        $unsigned=Get-AuthenticodeSignature -LiteralPath $file.FullName -ErrorAction Stop
        if($unsigned.Status -ne [Management.Automation.SignatureStatus]::NotSigned -and
           ($unsigned.Status -ne [Management.Automation.SignatureStatus]::Valid -or $null-eq$unsigned.SignerCertificate)){
            throw "The one-attempt signer requires an unsigned or valid previously signed original file: '$($file.FullName)'."
        }
    }
    $result = $null
    $maximumAttempts=if($SingleAttempt -or $PreserveValidPublisherSignatures){1}else{50}
    for ($attempt = 1; $attempt -le $maximumAttempts; $attempt++) {
        try {
            $result = Set-AuthenticodeSignature `
                -LiteralPath $file.FullName `
                -Certificate $publisher `
                -HashAlgorithm SHA256 `
                -ErrorAction Stop
            break
        }
        catch [IO.IOException] {
            if ($attempt -eq $maximumAttempts) { throw }
            [Threading.Thread]::Sleep(100)
        }
    }
    if ($null -eq $result.SignerCertificate -or
        (ConvertTo-PegasusThumbprint $result.SignerCertificate.Thumbprint) -cne
            (ConvertTo-PegasusThumbprint $publisher.Thumbprint) -or
        $result.Status -in @(
            [Management.Automation.SignatureStatus]::NotSigned,
            [Management.Automation.SignatureStatus]::HashMismatch)) {
        throw "Authenticode signing failed for '$($file.FullName)'."
    }
    if($SingleAttempt){
        $current=Get-AuthenticodeSignature -LiteralPath $file.FullName -ErrorAction Stop
        if($result.Status -ne [Management.Automation.SignatureStatus]::Valid -or
           $current.Status -ne [Management.Automation.SignatureStatus]::Valid -or
           $null-eq$current.SignerCertificate -or
           (ConvertTo-PegasusThumbprint $current.SignerCertificate.Thumbprint) -cne
               (ConvertTo-PegasusThumbprint $publisher.Thumbprint)){
            throw "The one-attempt product signer did not produce a current valid selected-publisher signature for '$($file.FullName)'."
        }
    }
    $signedCount++
}
if($SingleAttempt){
    $after=Get-BoundedProductInventory -SelectedRoot $root
    $beforeFiles=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($entry in $bounded.Files){[void]$beforeFiles.Add($entry.FullName)}
    $afterFiles=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($entry in $after.Files){[void]$afterFiles.Add($entry.FullName)}
    if(-not$beforeFiles.SetEquals($afterFiles) -or -not$bounded.Directories.SetEquals($after.Directories)){
        throw 'The one-attempt product inventory changed during signing.'
    }
    Assert-BoundedNoPrivateKeyMaterial -Files $after.Files
}

[pscustomobject]@{
    PackageRoot = $root
    PublisherThumbprint = (ConvertTo-PegasusThumbprint $publisher.Thumbprint)
    Provider = $Provider
    SignedFiles = $signedCount
    PreservedFiles = $preservedCount
    Timestamped = $false
}
