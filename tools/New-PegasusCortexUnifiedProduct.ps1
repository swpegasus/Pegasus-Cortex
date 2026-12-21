[CmdletBinding(DefaultParameterSetName='Signed')]
param(
    [string]$ProjectRoot = '',
    [string]$OutputRoot = '',
    [string]$OwnerAdminBaselinePackageRoot = '',
    [string]$OwnerAdminBaselineManifestSha256 = '',
    [string]$OwnerAdminBaselineSignatureSha256 = '',
    [string]$OwnerAdminRestorePropsPath = '',
    [string]$DotNetPath = 'C:\Program Files\dotnet\dotnet.exe',
    [Parameter(Mandatory,ParameterSetName='Signed')][string]$RootThumbprint,
    [Parameter(Mandatory,ParameterSetName='Signed')][string]$PublisherThumbprint,
    [string]$Provider = 'Microsoft Software Key Storage Provider',
    [switch]$FullEightCreateOnly,
    [Parameter(ParameterSetName='Unsigned')][switch]$FullEightUnsignedDiagnostic,
    [string]$FullEightWorkRoot = '',
    [string]$FullEightInputManifestPath = '',
    [string]$ExpectedFullEightInputManifestSha256 = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if($PSCmdlet.ParameterSetName -eq 'Unsigned' -and (-not$FullEightUnsignedDiagnostic -or -not$FullEightCreateOnly)){
    throw 'Unsigned diagnostics require the explicit full-eight create-only route.'
}
if (-not $FullEightCreateOnly) {
    . (Join-Path $PSScriptRoot 'CortexBuildWorkspace.ps1')
    . (Join-Path $PSScriptRoot 'CortexOwnerAdminPackageReuse.ps1')
}
$ownerAdminReuse=-not [string]::IsNullOrWhiteSpace($OwnerAdminBaselinePackageRoot)
$ownerAdminExplicitOutput=-not [string]::IsNullOrWhiteSpace($OutputRoot)
$script:fullEightInputs=$null
$script:fullEightOwner=$null
$script:fullEightSourceStreams=$null
$script:fullEightSourcePins=$null
$script:fullEightReceipts=[Collections.Generic.List[object]]::new()
$script:fullEightOutcome=$null

function Assert-OrdinaryDirectory {
    param([Parameter(Mandatory)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or
        (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
        throw "Expected an ordinary directory: '$Path'."
    }
}

function Assert-NoReparseTree {
    param([Parameter(Mandatory)][string]$Path)
    Assert-OrdinaryDirectory -Path $Path
    $reparse = @(Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction Stop |
        Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 })
    if ($reparse.Count -ne 0) {
        throw "A package source tree contains a reparse point: '$($reparse[0].FullName)'."
    }
}

function Get-Sha256 {
    param([Parameter(Mandatory)][string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Read-CortexPinnedManifest {
    param([string]$Path,[string]$ExpectedSha256)
    $stream=[IO.FileStream]::new($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try
    {
        if($stream.Length-lt 1-or$stream.Length-gt 16MB){throw 'The admitted manifest exceeds the bounded input contract.'}
        if([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()-cne$ExpectedSha256){throw 'Pinned manifest bytes changed.'}
        $stream.Position=0
        $reader=[IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true),$false,4096,$true)
        try{return $reader.ReadToEnd()|ConvertFrom-Json -Depth 40}
        finally{$reader.Dispose()}
    }
    finally{$stream.Dispose()}
}

function Get-CortexComponentVersion {
    param([Parameter(Mandatory)][string]$Path)
    $value = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path).ProductVersion
    if ([string]::IsNullOrWhiteSpace($value) -or
        $value -cnotmatch '^[12]\.\d{4}\.\d{2}\.\d{2}\.\d{2}\.\d{2}\.[A-D]$') {
        throw "A published Cortex component has no valid independent product version: '$Path'."
    }
    return $value
}

function Wait-FileReadyForSigning {
    param([Parameter(Mandatory)][string]$Path)
    for ($attempt = 1; $attempt -le 50; $attempt++) {
        try {
            $stream = [IO.File]::Open(
                $Path,
                [IO.FileMode]::Open,
                [IO.FileAccess]::ReadWrite,
                [IO.FileShare]::None)
            $stream.Dispose()
            return
        }
        catch [IO.IOException] {
            if ($attempt -eq 50) { throw }
            [Threading.Thread]::Sleep(100)
        }
    }
}

function Write-Json {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Value)
    [IO.File]::WriteAllText(
        $Path,
        (($Value | ConvertTo-Json -Depth 20) + "`n"),
        [Text.UTF8Encoding]::new($false))
}

function Invoke-Publish {
    param(
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$ExpectedFile,
        [switch]$SingleFile
    )
    if ($FullEightCreateOnly) {
        $name=[IO.Path]::GetFileNameWithoutExtension($Project)
        $role=switch($name){
            'Pegasus.AgentOps.ProcessHost' {'process-host'}
            'Pegasus.AgentOps.UiHost' {'ui-host'}
            'PegasusCortex.Launcher' {'launcher'}
            'PegasusCortex.App' {'app'}
            'Pegasus.AgentOps.Tray' {'tray'}
            'Pegasus.AgentOps.Service' {'service'}
            'pao' {'pao'}
            'PegasusCortex.Setup' {'setup'}
            default {throw 'The closed full-eight role is unsupported.'}
        }
        $fixedDestination=Join-Path (Join-Path $workRoot 'publishes') $role
        if($Destination-ine$fixedDestination){throw 'The role output must be the exact private owned publish directory.'}
        foreach($phase in @('restore','publish')){
            $receipt=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Run($script:fullEightOwner,($phase+':'+$role)) | ConvertFrom-Json -Depth 12
            if($receipt.state-cne'Completed' -or $receipt.exitCode-ne0 -or $receipt.softUnknownObserved -or
                $receipt.stdoutTruncated -or $receipt.stderrTruncated -or ($null-ne$receipt.cleanupErrors -and $receipt.cleanupErrors.Count-ne0)){throw 'The original full-eight role is nonqualifying.'}
            $script:fullEightReceipts.Add($receipt)
        }
        if(-not(Test-Path -LiteralPath (Join-Path $Destination $ExpectedFile) -PathType Leaf)){throw 'The original role lacks its fixed executable.'}
        return
    }
    if (Test-Path -LiteralPath $Destination) {
        throw "Publish destination is create-only: '$Destination'."
    }
    New-Item -ItemType Directory -Path $Destination -ErrorAction Stop | Out-Null
    $arguments = [Collections.Generic.List[string]]::new()
    foreach ($value in @(
        'publish', $Project, '--configuration', 'Release', '--runtime', 'win-x64',
        '--self-contained', 'true', '--no-restore', '--disable-build-servers', '--output', $Destination,
        '-nodeReuse:false', '-p:UseSharedCompilation=false',
        '-p:PublishReadyToRun=false', '-p:PublishAot=false',
        # SourceLink embeds the builder's absolute repository root in PDB JSON.
        # Retain symbols, but do not ship that machine-specific mapping.
        '-p:EnableSourceLink=false',
        ('-p:PathMap=' + $root + '=/_/Cortex'))) {
        $arguments.Add($value)
    }
    if ($SingleFile) {
        # Projects declare bundling locally. A global PublishSingleFile property
        # leaks into referenced libraries and changes their locked SDK graph.
        foreach ($value in @(
            '-p:PublishTrimmed=false',
            '-p:EnableCompressionInSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true')) {
            $arguments.Add($value)
        }
    }
    if($ownerAdminReuse)
    {
        foreach($value in @('--artifacts-path',(Join-Path $workRoot 'artifacts'),
            ('-p:CustomBeforeMicrosoftCommonProps='+$OwnerAdminRestorePropsPath),
            '-p:RestoreLockedMode=true','-p:CortexOwnerAdminReuseUnchangedRoles=true',
            '-p:AgentOpsNeedsProcessHost=false','-p:AgentOpsNeedsUiHost=false')){$arguments.Add($value)}
    }
    else
    {
        # The normal builder owns the graph it publishes. An earlier framework-
        # dependent test restore is not a self-contained release restore. Keep
        # single-file declarations local to their projects, as in publish above.
        $restoreArguments = [Collections.Generic.List[string]]::new()
        foreach ($value in @('restore', $Project, '--runtime', 'win-x64',
            '--configfile', (Join-Path $root 'NuGet.Config'), '--force-evaluate', '--disable-parallel',
            '-p:Configuration=Release', '-p:SelfContained=true', '-p:PublishReadyToRun=false',
            '-p:PublishAot=false', '-p:NuGetAudit=false')) { $restoreArguments.Add($value) }
        if ($SingleFile) {
            foreach ($value in @('-p:PublishTrimmed=false', '-p:EnableCompressionInSingleFile=true',
                '-p:IncludeNativeLibrariesForSelfExtract=true')) { $restoreArguments.Add($value) }
        }
        $restore = Invoke-CortexBuildProcess -Executable $DotNetPath -Arguments $restoreArguments.ToArray() `
            -WorkingDirectory ([IO.Path]::GetDirectoryName($Project))
        if ($restore.ExitCode -ne 0) {
            throw ('Normal product restore failed for ' + $Project + '. ' +
                (Get-CortexBuildProcessOutputTail -Text ($restore.StandardOutput + "`n" + $restore.StandardError)))
        }
    }
    $expectedPath = Join-Path $Destination $ExpectedFile
    $maximumAttempts=if($ownerAdminReuse){1}else{2}
    for ($attempt = 1; $attempt -le $maximumAttempts; $attempt++) {
        $result = Invoke-CortexBuildProcess `
            -Executable $DotNetPath `
            -Arguments $arguments.ToArray() `
            -WorkingDirectory ([IO.Path]::GetDirectoryName($Project))
        Write-Verbose (Get-CortexBuildProcessOutputTail -Text $result.StandardOutput)
        Write-Verbose (Get-CortexBuildProcessOutputTail -Text $result.StandardError)
        if ($result.ExitCode -ne 0) {
            $details = Get-CortexBuildProcessOutputTail -Text ($result.StandardOutput + "`n" + $result.StandardError)
            if (-not [string]::IsNullOrWhiteSpace($details)) { $details = "`n$details" }
            throw "dotnet publish failed for '$Project' with exit code $($result.ExitCode).$details"
        }
        if (Test-Path -LiteralPath $expectedPath -PathType Leaf) { break }
        if ($attempt -eq $maximumAttempts) {
            throw "dotnet publish returned success without the required output '$expectedPath'. Evidence is retained."
        }
        Write-Host "dotnet publish returned success without '$ExpectedFile'; retrying once with isolated build nodes."
    }
    Assert-NoReparseTree -Path $Destination
}

function Merge-TreeExact {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination
    )
    if(-not$FullEightCreateOnly){Assert-NoReparseTree -Path $Source}
    if($FullEightCreateOnly){
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild(
            $script:fullEightInputs,[IO.Path]::GetRelativePath($product,$Destination).Replace('\','/'))
    }elseif (-not (Test-Path -LiteralPath $Destination)) {
        New-Item -ItemType Directory -Path $Destination -ErrorAction Stop | Out-Null
    }
    Assert-OrdinaryDirectory -Path $Destination
    $sourceRoot = [IO.Path]::GetFullPath($Source).TrimEnd('\','/')
    $mergeFiles=if($FullEightCreateOnly){@([Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::ListHeldFilesUnder($script:fullEightInputs,$sourceRoot))}
        else{@(Get-ChildItem -LiteralPath $sourceRoot -Recurse -File -Force -ErrorAction Stop | ForEach-Object { $_.FullName })}
    $batchSources=$null
    $batchDestinations=$null
    if($FullEightCreateOnly){
        $batchSources=[Collections.Generic.List[string]]::new($mergeFiles.Count)
        $batchDestinations=[Collections.Generic.List[string]]::new($mergeFiles.Count)
    }
    foreach ($filePath in $mergeFiles) {
        $relative = [IO.Path]::GetRelativePath($sourceRoot, $filePath)
        if ([IO.Path]::IsPathRooted($relative) -or $relative.StartsWith('..')) {
            throw "Merge source escaped its root: '$filePath'."
        }
        # Account and interruption fixtures run only in a disposable test
        # machine. They are never part of the distributed installer tools.
        if ($rootPrograms -and $sourceRoot -ieq (Join-Path $root 'tools\windows-installer') -and
            $relative -match '^tests[\\/]') { continue }
        $target = Join-Path $Destination $relative
        $parent = Split-Path -Parent $target
        if(-not$FullEightCreateOnly -and -not(Test-Path -LiteralPath $parent)){
            New-Item -ItemType Directory -Path $parent -ErrorAction Stop | Out-Null
        }
        if($FullEightCreateOnly){$batchSources.Add($filePath);$batchDestinations.Add($target);continue}
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            if ((Get-Sha256 -Path $filePath) -cne (Get-Sha256 -Path $target)) {
                throw "Publish merge collision has different bytes: '$relative'."
            }
            continue
        }
        Copy-CortexProductFile -LiteralPath $filePath -Destination $target
    }
    if($FullEightCreateOnly -and $batchSources.Count-ne0){
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CopyProductFiles(
            $script:fullEightInputs,$batchSources.ToArray(),$batchDestinations.ToArray())
    }
}

function Merge-OwnedFilesExact {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string[]]$Names
    )
    if(-not$FullEightCreateOnly){Assert-NoReparseTree -Path $Source}
    Assert-OrdinaryDirectory -Path $Destination
    $batchSources=$null
    $batchDestinations=$null
    if($FullEightCreateOnly){
        $batchSources=[Collections.Generic.List[string]]::new($Names.Count)
        $batchDestinations=[Collections.Generic.List[string]]::new($Names.Count)
    }
    foreach ($name in $Names) {
        if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$') {
            throw "An owned publish filename is unsafe: '$name'."
        }
        $sourcePath = Join-Path $Source $name
        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
            if ($name.EndsWith('.pdb', [StringComparison]::OrdinalIgnoreCase)) { continue }
            throw "An owned publish file is absent: '$sourcePath'."
        }
        $targetPath = Join-Path $Destination $name
        if($FullEightCreateOnly){$batchSources.Add($sourcePath);$batchDestinations.Add($targetPath);continue}
        if (Test-Path -LiteralPath $targetPath -PathType Leaf) {
            if ((Get-Sha256 -Path $sourcePath) -cne (Get-Sha256 -Path $targetPath)) {
                throw "Owned publish collision has different bytes: '$name'."
            }
            continue
        }
        Copy-CortexProductFile -LiteralPath $sourcePath -Destination $targetPath
    }
    if($FullEightCreateOnly -and $batchSources.Count-ne0){
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CopyProductFiles(
            $script:fullEightInputs,$batchSources.ToArray(),$batchDestinations.ToArray())
    }
}

function Copy-CortexProductFile {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath,[Parameter(Mandatory)][string]$Destination)
    if($FullEightCreateOnly){
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CopyProductFile($script:fullEightInputs,$LiteralPath,$Destination)
    }else{Copy-Item -LiteralPath $LiteralPath -Destination $Destination -ErrorAction Stop}
}

# This private projection is pure: it neither opens an image nor grants one
# admission. The failure report uses its complete rows and exact omission count.
function Select-CortexFullEightObservedImages {
    param([object[]]$ObservedImages)
    if([object]::ReferenceEquals($ObservedImages,$null) -or $ObservedImages.Count-gt4096){
        throw 'The observed image list exceeds its fixed bound.'
    }
    $imageFacts=[Collections.Generic.List[object]]::new(8)
    $strictUtf8=[Text.UTF8Encoding]::new($false,$true)
    foreach($fact in $ObservedImages){
        if($imageFacts.Count-ge8 -or $null-eq$fact -or $fact -isnot [pscustomobject] -or
           @($fact.PSObject.Properties).Count-ne3 -or $null-eq$fact.PSObject.Properties['pid'] -or
           $null-eq$fact.PSObject.Properties['birth'] -or $null-eq$fact.PSObject.Properties['path']){continue}
        $pidValue=$fact.pid; $birthValue=$fact.birth; $imagePath=$fact.path
        if(($pidValue -isnot [int] -and $pidValue -isnot [long] -and $pidValue -isnot [uint32]) -or
           ($birthValue -isnot [int] -and $birthValue -isnot [long]) -or
           $imagePath -isnot [string]){continue}
        $imagePid=[long]$pidValue; $birth=[long]$birthValue
        if($imagePid -lt 1 -or $imagePid -gt [uint32]::MaxValue -or $birth -lt 1 -or
           [string]::IsNullOrWhiteSpace($imagePath) -or $imagePath -match '\p{Cc}'){continue}
        $pathAllowed=$false
        try{$pathAllowed=[IO.Path]::IsPathFullyQualified($imagePath) -and
                $strictUtf8.GetByteCount($imagePath)-le512}
        catch [ArgumentException]{$pathAllowed=$false}
        if(-not$pathAllowed){continue}
        $imageFacts.Add([ordered]@{pid=$imagePid.ToString([Globalization.CultureInfo]::InvariantCulture);
                birth=$birth.ToString([Globalization.CultureInfo]::InvariantCulture);path=$imagePath})
    }
    $omittedImageFacts=$ObservedImages.Count-$imageFacts.Count
    [pscustomobject]@{Facts=$imageFacts.ToArray();FactCount=$ObservedImages.Count;
        ReportedCount=$imageFacts.Count;OmittedCount=$omittedImageFacts;Partial=($omittedImageFacts-gt0)}
}

# A failed original can still have a terminal observation. Keep only neutral,
# bounded facts from that SAME owner before its independent release.
function Select-CortexFullEightFirstUnknown {
    param([bool]$SoftUnknownObserved,[object]$FirstUnknown)
    if(-not$SoftUnknownObserved){
        if($null-ne$FirstUnknown){throw 'An original without soft uncertainty has an unexpected reason.'}
        return $null
    }
    if($null-eq$FirstUnknown -or $FirstUnknown -isnot [pscustomobject] -or
       @($FirstUnknown.PSObject.Properties.Name).Count-ne4){
        throw 'The first soft uncertainty reason is unavailable or malformed.'
    }
    foreach($key in @('site','category','exceptionCategory','nativeCode')){
        if($null-eq$FirstUnknown.PSObject.Properties[$key]){
            throw 'The first soft uncertainty reason has an unsupported shape.'
        }
    }
    $site=[string]$FirstUnknown.site
    $category=[string]$FirstUnknown.category
    $permitted=($site-ceq'RootWait' -and $category -cin @('UnexpectedNativeResult','Exception')) -or
        ($site-cin @('EmptyJobConfirmation','JobMembershipProbe','TerminalConfirmation','ObserveCall') -and
         $category-ceq'Exception') -or
        ($site-ceq'SoftBoundary' -and $category -cin @('Deadline','Cancellation')) -or
        ($site-ceq'OwnerRecovery' -and $category-ceq'OwnerUnavailable') -or
        ($site-ceq'Observation' -and $category-ceq'Unavailable')
    if(-not$permitted){throw 'The first soft uncertainty reason is outside its fixed vocabulary.'}
    $exceptionCategory=$FirstUnknown.exceptionCategory
    $nativeCode=$FirstUnknown.nativeCode
    if($category-ceq'Exception'){
        if($exceptionCategory -isnot [string] -or
           $exceptionCategory -cnotin @('Win32Exception','IOException','InvalidOperationException','Other')){
            throw 'The first soft uncertainty exception category is unsupported.'
        }
    }elseif($null-ne$exceptionCategory){throw 'A nonexception uncertainty has an exception category.'}
    if($null-ne$nativeCode){
        if($exceptionCategory-cne'Win32Exception' -or
           ($nativeCode -isnot [int] -and $nativeCode -isnot [long]) -or
           $nativeCode-lt1 -or $nativeCode-gt[int]::MaxValue){
            throw 'The first soft uncertainty native code is unsupported.'
        }
    }
    [pscustomobject]@{site=$site;category=$category;
        exceptionCategory=$exceptionCategory;nativeCode=$nativeCode}
}

function Save-CortexFullEightLastStageOnFailure {
    param([object]$Inputs,[object]$Owner,[int]$CompletedStages,
          [Collections.Generic.List[Exception]]$Failures)
    $stream=$null
    try{
        if($CompletedStages-lt0 -or $CompletedStages-ge19){throw 'There is no pending fixed original stage to report.'}
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($Inputs)
        $raw=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Last($Owner)
        if([string]::IsNullOrEmpty($raw) -or [Text.Encoding]::UTF8.GetByteCount($raw)-gt1048576){
            throw 'The original last-stage observation is absent or exceeds its bound.'
        }
        $last=$raw|ConvertFrom-Json -Depth 12 -ErrorAction Stop
        $expected=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::ExpectedStage($CompletedStages)
        $operation=[string]$last.operationId
        if($last.stage-cne$expected -or $operation-cnotmatch '^[a-f0-9]{32}$' -or
           $operation-ceq('0'*32) -or $last.images -isnot [array] -or $last.images.Count-gt4096 -or
           $last.softUnknownObserved -isnot [bool] -or
           $last.imageCoverageComplete -isnot [bool] -or $last.imageAdmission -isnot [bool] -or
           ($last.imageTotalProcesses -isnot [long] -and $last.imageTotalProcesses -isnot [int]) -or
           ($last.imageActiveProcesses -isnot [long] -and $last.imageActiveProcesses -isnot [int]) -or
           ($null-ne$last.imageFailure -and ([string]$last.imageFailure).Length-gt128)){
            throw 'The actual last-stage observation is stale, incomplete or unsupported.'
        }
        $projection=Select-CortexFullEightObservedImages -ObservedImages $last.images
        $firstUnknown=Select-CortexFullEightFirstUnknown -SoftUnknownObserved $last.softUnknownObserved -FirstUnknown $last.firstUnknown
        $record=[ordered]@{
            schema='pegasus.cortex.full-eight-last-stage-on-failure/2'
            tier='bounded-observation-not-qualification'
            operationId=$operation
            stage=[string]$last.stage
            state=[string]$last.state
            exitCode=$last.exitCode
            stdoutBytes=$last.stdoutBytes
            stdoutSha256=$last.stdoutSha256
            stdoutTruncated=$last.stdoutTruncated
            stderrBytes=$last.stderrBytes
            stderrSha256=$last.stderrSha256
            stderrTruncated=$last.stderrTruncated
            softUnknownObserved=$last.softUnknownObserved
            firstUnknown=$firstUnknown
            imageEnabled=$true # The fixed RunOriginal call selected collectImages:true.
            imageCoverageComplete=$last.imageCoverageComplete
            imageAdmission=$last.imageAdmission
            imageTotalProcesses=$last.imageTotalProcesses
            imageActiveProcesses=$last.imageActiveProcesses
            imageFactCount=$projection.FactCount
            imageReportedCount=$projection.ReportedCount
            imageOmittedCount=$projection.OmittedCount
            imageFactsPartial=$projection.Partial
            imageFacts=$projection.Facts
            imageFailure=$last.imageFailure
        }
        $bytes=[Text.UTF8Encoding]::new($false).GetBytes((ConvertTo-Json -InputObject $record -Compress -Depth 5))
        if($bytes.Length-lt1 -or $bytes.Length-gt16384){throw 'The neutral original-stage report exceeds its bound.'}
        $work=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Work($Inputs)
        $path=Join-Path $work 'full-eight-last-stage-on-failure.json'
        $stream=[IO.FileStream]::new($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        $stream.Write($bytes,0,$bytes.Length)
        $stream.Flush($true)
        $stream.Position=0
        $read=[byte[]]::new($bytes.Length)
        $offset=0
        while($offset-lt$read.Length){
            $count=$stream.Read($read,$offset,$read.Length-$offset)
            if($count-le0){throw 'The same held report writer could not read back every byte.'}
            $offset+=$count
        }
        if(-not [System.Linq.Enumerable]::SequenceEqual([byte[]]$bytes,[byte[]]$read)){
            throw 'The same held report writer read back different bytes.'
        }
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($Inputs)
    }catch{$Failures.Add($_.Exception)}
    finally{if($null-ne$stream){try{$stream.Dispose()}catch{$Failures.Add($_.Exception)}}}
}

# Private Source assembly only. The four existing custody/process primitives and
# the two product files are compiled from their exact held UTF-8 bytes, never
# reopened by the compiler. The isolated ObserveOnly successor must first be
# promoted to the normal Cortex source coordinate by separate review.
function Initialize-CortexFullEightOwner {
    param([string]$Project,[string]$Work,[string]$Output,[string]$Manifest,[string]$ExpectedSha,[string]$Release)
    if(('CortexUnifiedProductSourceAnchor' -as [type]) -or
       ('Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBuildOwner' -as [type])){throw 'The private product build requires a fresh source host.'}
    $specs=@(
        @((Join-Path $Project 'tools\windows-installer\shared\RetainedWindowsPath.cs'),6383,'20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd'),
        @((Join-Path $Project 'tools\windows-installer\shared\RetainedBuildInputs.cs'),7870,'0305db601d39dcb91d7abe9c873d52a187a6e043c8a0e0032ee73073cbc1527c'),
        @((Join-Path $PSScriptRoot 'windows-installer\full-eight\OwnedBuildJob.cs'),28797,'1ca45fc83f70d4f27e7d668bec12ad276110513a9f31da80d02907af3da56b72'),
        @((Join-Path $PSScriptRoot 'windows-installer\full-eight\OwnedBuildProcess.cs'),30154,'77d9641361d1c0636951a635164f01509c44af2c180b8d3167d431769db7765a'),
        @((Join-Path $PSScriptRoot 'windows-installer\CortexUnifiedProductInputs.cs'),82174,'a5320d3adfa64da9e577424f4e7b6ff9fd35e2c59a6b8d9603da35649708af83'),
        @((Join-Path $PSScriptRoot 'windows-installer\CortexUnifiedProductBuildOwner.cs'),21286,'ac6a61f1dfbdc95bb51625403c6e9ca7db6abda11d61f2dc94b0360df913db38')
    )
    $script:fullEightSourcePins=$specs
    $script:fullEightSourceStreams=[Collections.Generic.List[IO.FileStream]]::new(6)
    $texts=[Collections.Generic.List[string]]::new(6)
    foreach($spec in $specs){
        $stream=[IO.File]::Open([string]$spec[0],[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try{$script:fullEightSourceStreams.Add($stream)}catch{$stream.Dispose();throw}
        if($stream.Length-ne[long]$spec[1] -or [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream))-cne[string]$spec[2]){throw 'The exact producer Source cohort differs.'}
        $stream.Position=0
        $reader=[IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true),$false,4096,$true)
        try{$texts.Add($reader.ReadToEnd())}finally{$reader.Dispose()}
    }
    $source="#nullable enable`nglobal using System;`nglobal using System.IO;`nglobal using System.Linq;`nglobal using System.Collections.Generic;`nglobal using System.Threading;`nglobal using System.Threading.Tasks;`n"
    for($i=0;$i-lt$texts.Count;$i++){
        $text=$texts[$i]
        $ns=if($i-lt4){'Pegasus.InstallerBuild.Shared'}else{'Pegasus.Cortex.InstallerBuild'}
        if($i-eq0){
            $conditional="#if PEGASUS_ISOLATED_HASH_READER`nnamespace Pegasus.InstallerBuild.IsolatedHashReader;`n#else`nnamespace Pegasus.InstallerBuild.Shared;`n#endif"
            if(-not$text.Contains($conditional)){throw 'The retained native Source header changed.'}
            $text=$text.Replace($conditional,'')
        }else{
            $declaration='namespace '+$ns+';'
            if(($text.Split([string[]]@($declaration),[StringSplitOptions]::None)).Count-ne2){throw 'The selected product Source namespace changed.'}
            $text=$text.Replace($declaration,'')
        }
        $source+='namespace '+$ns+" {`n"+$text+"`n}`n"
    }
    $source+="public static class CortexUnifiedProductSourceAnchor {}`n"
    Add-Type -TypeDefinition $source -Language CSharp -ErrorAction Stop
    $assembly=[CortexUnifiedProductSourceAnchor].Assembly
    $bridge=$assembly.GetType('Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge',$true)
    if(-not$bridge.IsPublic){throw 'The fixed product bridge is not public.'}
    $script:fullEightInputs=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::OpenInputs($Project,$Work,$Output,$Manifest,$ExpectedSha,$Release)
    $script:fullEightOwner=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::OpenOwner($script:fullEightInputs)
}

if ([string]::IsNullOrWhiteSpace($ProjectRoot)) {
    $ProjectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
}
$root = [IO.Path]::GetFullPath($ProjectRoot).TrimEnd('\','/')
Assert-OrdinaryDirectory -Path $root
if (-not (Test-Path -LiteralPath $DotNetPath -PathType Leaf)) {
    throw "The source-declared .NET SDK host is absent: '$DotNetPath'."
}

$version = Get-Content -LiteralPath (Join-Path $root 'VERSION.json') -Raw -Encoding UTF8 |
    ConvertFrom-Json -Depth 20 -ErrorAction Stop
$releaseVersion = [string]$version.releaseVersion
if ($releaseVersion -cnotmatch '^[12]\.\d{4}\.\d{2}\.\d{2}\.\d{2}\.\d{2}\.[A-D]$' -or
    [string]$version.releaseChannel -cne 'Prod Alpha') {
    throw 'VERSION.json does not identify one canonical Prod Alpha release.'
}
if ($FullEightCreateOnly -and ([string]::IsNullOrWhiteSpace($OutputRoot) -or [string]::IsNullOrWhiteSpace($FullEightWorkRoot) -or
    [string]::IsNullOrWhiteSpace($FullEightInputManifestPath) -or $ExpectedFullEightInputManifestSha256 -cnotmatch '^[a-f0-9]{64}$')) {
    throw 'The full-eight create-only route requires exact fresh work/output roots and an externally pinned input manifest.'
}
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $root 'artifacts\release\unified'
}
$releaseBoundary = Join-Path $root 'artifacts\release'
$output = if($FullEightCreateOnly){[IO.Path]::GetFullPath($OutputRoot)}else{Assert-CortexBuildPath -Path $OutputRoot -Boundary $releaseBoundary}
$reuseInventory=@()
if($FullEightCreateOnly){
    if($ownerAdminReuse -or $OwnerAdminBaselineManifestSha256 -or $OwnerAdminBaselineSignatureSha256 -or $OwnerAdminRestorePropsPath){throw 'Full-eight and owner-admin reuse are disjoint modes.'}
    $workspace=$null
}
elseif($ownerAdminReuse)
{
    if(-not $ownerAdminExplicitOutput -or
       $OwnerAdminBaselineManifestSha256 -cnotmatch '^[a-f0-9]{64}$' -or
       $OwnerAdminBaselineSignatureSha256 -cnotmatch '^[a-f0-9]{64}$' -or
       -not [IO.Path]::IsPathFullyQualified($OwnerAdminRestorePropsPath) -or
       -not (Test-Path -LiteralPath $OwnerAdminRestorePropsPath -PathType Leaf))
    {throw 'Owner-admin reuse requires explicit create-only output, exact baseline manifest/signature pins and prepared strict restore props.'}
    if(Test-Path -LiteralPath $output){throw "Create-only product output already exists: '$output'. Retain it for review."}
    $baseline=[IO.Path]::GetFullPath($OwnerAdminBaselinePackageRoot).TrimEnd('\','/')
    Assert-NoReparseTree -Path $baseline
    if($baseline -eq $output -or $baseline.StartsWith($output+'\',[StringComparison]::OrdinalIgnoreCase) -or $output.StartsWith($baseline+'\',[StringComparison]::OrdinalIgnoreCase))
    {throw 'Owner-admin baseline and candidate output must be disjoint.'}
    $baselineManifest=Join-Path $baseline 'package-manifest.json';$baselineSignature=Join-Path $baseline 'package-manifest.p7s'
    if((Get-Sha256 $baselineManifest)-cne$OwnerAdminBaselineManifestSha256 -or (Get-Sha256 $baselineSignature)-cne$OwnerAdminBaselineSignatureSha256){throw 'The pinned baseline manifest/signature changed.'}
    $baselineBody=Read-CortexPinnedManifest -Path $baselineManifest -ExpectedSha256 $OwnerAdminBaselineManifestSha256
    $baselineVerification=& (Join-Path $root 'tools\signing\Test-PegasusSignedPackage.ps1') -PackageRoot $baseline -Role product -ReleaseVersion ([string]$baselineBody.releaseVersion)
    if(-not $baselineVerification.Valid -or -not [StringComparer]::OrdinalIgnoreCase.Equals($baselineVerification.PublisherThumbprint,$PublisherThumbprint) -or -not [StringComparer]::OrdinalIgnoreCase.Equals($baselineVerification.RootThumbprint,$RootThumbprint))
    {throw 'The verified baseline does not match the selected existing signer identities.'}
    if((Get-Sha256 $baselineManifest)-cne$OwnerAdminBaselineManifestSha256 -or (Get-Sha256 $baselineSignature)-cne$OwnerAdminBaselineSignatureSha256){throw 'The verified baseline identity changed during admission.'}
    if([StringComparer]::Ordinal.Compare($releaseVersion,[string]$baselineBody.releaseVersion)-le 0){throw 'Owner-admin candidate requires a fresh release newer than the baseline.'}
    $reuseInventory=@(Get-CortexOwnerAdminReuseInventory -Manifest $baselineBody)
    $workspace = Enter-CortexBuildWorkspace -ProjectRoot $root -CreateOnlyName ('pao-maintenance-product-'+$releaseVersion)
}
else
{
    if($OwnerAdminBaselineManifestSha256 -or $OwnerAdminBaselineSignatureSha256 -or $OwnerAdminRestorePropsPath){throw 'Reuse-only fields require an explicit owner-admin baseline.'}
    $workspace = Enter-CortexBuildWorkspace -ProjectRoot $root
}
$fullEightPrimary=$null
$fullEightCleanup=[Collections.Generic.List[Exception]]::new(14)
$fullEightDiagnosticErrors=[Collections.Generic.List[Exception]]::new(2)
$fullEightAllLate=[Collections.Generic.List[Exception]]::new(16)
try {
if($FullEightCreateOnly){
    if([IO.Path]::GetFullPath($DotNetPath)-cne[IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles),'dotnet','dotnet.exe')){
        throw 'The full-eight owner uses only the fixed normal .NET host selected by its closed manifest.'
    }
    Initialize-CortexFullEightOwner -Project $root -Work $FullEightWorkRoot -Output $output `
        -Manifest $FullEightInputManifestPath -ExpectedSha $ExpectedFullEightInputManifestSha256 -Release $releaseVersion
    $workRoot=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Work($script:fullEightInputs)
    $product=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Product($script:fullEightInputs)
    foreach($owned in @('artifacts','publishes','packages','http-cache','temp','cli-home')){
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateWorkChild($script:fullEightInputs,$owned)
    }
    $sdkPreflight=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Run($script:fullEightOwner,'sdk-preflight') | ConvertFrom-Json -Depth 12
    $script:fullEightReceipts.Add($sdkPreflight)
    if($sdkPreflight.state-cne'Completed' -or $sdkPreflight.exitCode-ne0 -or
       $sdkPreflight.softUnknownObserved -or $sdkPreflight.imageAdmission-ne$true){
        throw 'The same-original normal SDK resolver preflight is nonqualifying.'
    }
}else{
    if($ownerAdminReuse){New-Item -ItemType Directory -Path $output -ErrorAction Stop|Out-Null}
    else{Reset-CortexBuildDirectory -Path $output -Boundary $releaseBoundary}
    $workRoot = $workspace.Path
    $product = $output
}

$bin = Join-Path $product 'bin'
$semantics = Join-Path $bin 'semantics'
$hostPayload = Join-Path $bin 'host'
$service = Join-Path $bin 'service'
$ui = Join-Path $bin 'ui'
$installer = Join-Path $product 'installer'
$setupRelative = 'PegasusCortex.Setup.exe'
if ($ownerAdminReuse) {
    $setupRelative = @($reuseInventory | Where-Object {
        $_.Path -cin 'PegasusCortex.Setup.exe', 'installer/PegasusCortex.Setup.exe'
    } | ForEach-Object Path)[0]
}
$setupExecutable = Join-Path $product $setupRelative
$paoRelative = 'pao.exe'
if ($ownerAdminReuse) {
    $paoPaths = @($baselineBody.files | Where-Object { $_.path -cin 'pao.exe', 'bin/pao.exe' })
    if ($paoPaths.Count -ne 1) { throw 'The maintenance baseline must identify exactly one PAO executable.' }
    $paoRelative = $paoPaths[0].path
}
$paoExecutable = Join-Path $product $paoRelative
$publishes = Join-Path $workRoot 'publishes'
if(-not $FullEightCreateOnly){New-Item -ItemType Directory -Path $publishes -ErrorAction Stop | Out-Null}

# Only the separately pinned historical diagnostic and maintenance profiles
# use the split layout. Every new kit takes all eight roles from one build.
$rootPrograms = -not ($FullEightCreateOnly -or $ownerAdminReuse)
if ($rootPrograms) {
    . (Join-Path $PSScriptRoot 'CortexRootPrograms.ps1')
    $roles = @(Publish-CortexRootPrograms -Product $product -Work $publishes -DotNetPath $DotNetPath -ReleaseVersion $releaseVersion)
    if ($roles.Count -ne 8) { throw 'The Windows program inventory is incomplete.' }
} else {
if($FullEightCreateOnly){
    Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.ProcessHost\Pegasus.AgentOps.ProcessHost.csproj') -Destination (Join-Path $publishes 'process-host') -ExpectedFile 'Pegasus.AgentOps.ProcessHost.exe'
    Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.UiHost\Pegasus.AgentOps.UiHost.csproj') -Destination (Join-Path $publishes 'ui-host') -ExpectedFile 'Pegasus.AgentOps.UiHost.exe'
}
if(-not $ownerAdminReuse)
{
Invoke-Publish -Project (Join-Path $root 'src\PegasusCortex.Launcher\PegasusCortex.Launcher.csproj') -Destination (Join-Path $publishes 'launcher') -ExpectedFile 'PegasusCortex.exe' -SingleFile
Copy-CortexProductFile -LiteralPath (Join-Path $publishes 'launcher\PegasusCortex.exe') -Destination (Join-Path $product 'PegasusCortex.exe')
if (Test-Path -LiteralPath (Join-Path $publishes 'launcher\PegasusCortex.pdb')) {
    Copy-CortexProductFile -LiteralPath (Join-Path $publishes 'launcher\PegasusCortex.pdb') -Destination (Join-Path $product 'PegasusCortex.pdb')
}

}
if($ownerAdminReuse)
{
    foreach($project in @('src\PegasusCortex.App\PegasusCortex.App.csproj','src\Pegasus.AgentOps.Tray\Pegasus.AgentOps.Tray.csproj','src\Pegasus.AgentOps.Service\Pegasus.AgentOps.Service.csproj','src\pao\pao.csproj'))
    {
        $restore=Invoke-CortexBuildProcess -Executable $DotNetPath -WorkingDirectory $root -Arguments @(
            'restore',(Join-Path $root $project),'--runtime','win-x64','--artifacts-path',(Join-Path $workRoot 'artifacts'),
            ('-p:CustomBeforeMicrosoftCommonProps='+$OwnerAdminRestorePropsPath),'-p:RestoreLockedMode=true','-p:SelfContained=true',
            '-p:CortexOwnerAdminReuseUnchangedRoles=true','-p:AgentOpsNeedsProcessHost=false','-p:AgentOpsNeedsUiHost=false')
        if($restore.ExitCode-ne 0){throw ('Strict owner-admin production restore failed. '+(Get-CortexBuildProcessOutputTail ($restore.StandardOutput+"`n"+$restore.StandardError)))}
    }
}
if($FullEightCreateOnly){
    Invoke-Publish -Project (Join-Path $root 'src\PegasusCortex.App\PegasusCortex.App.csproj') -Destination (Join-Path $publishes 'app') -ExpectedFile 'PegasusCortex.exe'
    Merge-TreeExact -Source (Join-Path $publishes 'app') -Destination $semantics
    Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.Tray\Pegasus.AgentOps.Tray.csproj') -Destination (Join-Path $publishes 'tray') -ExpectedFile 'PegasusCortex.Host.exe'
    Merge-TreeExact -Source (Join-Path $publishes 'tray') -Destination $hostPayload
    Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.Service\Pegasus.AgentOps.Service.csproj') -Destination (Join-Path $publishes 'service') -ExpectedFile 'PegasusCortex.ExecutionService.exe'
    Merge-TreeExact -Source (Join-Path $publishes 'service') -Destination $service
}else{
    Invoke-Publish -Project (Join-Path $root 'src\PegasusCortex.App\PegasusCortex.App.csproj') -Destination $semantics -ExpectedFile 'PegasusCortex.exe'
    Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.Tray\Pegasus.AgentOps.Tray.csproj') -Destination $hostPayload -ExpectedFile 'PegasusCortex.Host.exe'
    Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.Service\Pegasus.AgentOps.Service.csproj') -Destination $service -ExpectedFile 'PegasusCortex.ExecutionService.exe'
}
if(-not $ownerAdminReuse)
{
if(-not $FullEightCreateOnly){Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.ProcessHost\Pegasus.AgentOps.ProcessHost.csproj') -Destination (Join-Path $publishes 'process-host') -ExpectedFile 'Pegasus.AgentOps.ProcessHost.exe'}
$processHostFiles = @(
    'Pegasus.AgentOps.ProcessHost.exe', 'Pegasus.AgentOps.ProcessHost.dll',
    'Pegasus.AgentOps.ProcessHost.deps.json', 'Pegasus.AgentOps.ProcessHost.runtimeconfig.json',
    'Pegasus.AgentOps.ProcessHost.pdb')
Merge-OwnedFilesExact -Source (Join-Path $publishes 'process-host') -Destination $hostPayload -Names $processHostFiles
Merge-OwnedFilesExact -Source (Join-Path $publishes 'process-host') -Destination $service -Names $processHostFiles
if($FullEightCreateOnly){Merge-TreeExact -Source (Join-Path $publishes 'ui-host') -Destination $ui}
else{Invoke-Publish -Project (Join-Path $root 'src\Pegasus.AgentOps.UiHost\Pegasus.AgentOps.UiHost.csproj') -Destination $ui -ExpectedFile 'Pegasus.AgentOps.UiHost.exe'}
}
Invoke-Publish -Project (Join-Path $root 'src\pao\pao.csproj') -Destination (Join-Path $publishes 'pao') -ExpectedFile 'pao.exe' -SingleFile
Merge-OwnedFilesExact -Source (Join-Path $publishes 'pao') -Destination (Split-Path -Parent $paoExecutable) -Names @('pao.exe', 'pao.pdb')
if(-not $ownerAdminReuse)
{
Invoke-Publish -Project (Join-Path $root 'src\PegasusCortex.Setup\PegasusCortex.Setup.csproj') -Destination (Join-Path $publishes 'setup') -ExpectedFile 'PegasusCortex.Setup.exe' -SingleFile
Merge-TreeExact -Source (Join-Path $publishes 'setup') -Destination $product
}
}
if (-not $ownerAdminReuse) {
if ($FullEightCreateOnly) {
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs, 'installer')
} else {
    New-Item -ItemType Directory -Path $installer -ErrorAction Stop | Out-Null
}
foreach ($deploymentFile in @(
        'Invoke-PegasusProdAlphaTrust.ps1', 'PegasusSigning.psm1', 'PegasusTrust.psm1')) {
    Copy-CortexProductFile `
        -LiteralPath (Join-Path $root ("tools\signing\" + $deploymentFile)) `
        -Destination (Join-Path $installer $deploymentFile)
}

}
if($ownerAdminReuse){Copy-CortexOwnerAdminReusedRoles -BaselineRoot $baseline -ProductRoot $product -Inventory $reuseInventory}

$requiredEntrypoints = if ($rootPrograms) {
    foreach ($row in $roles) { Join-Path $product $row.relativePath }
} else { @(
    (Join-Path $product 'PegasusCortex.exe'),
    (Join-Path $semantics 'PegasusCortex.exe'),
    (Join-Path $hostPayload 'PegasusCortex.Host.exe'),
    (Join-Path $service 'PegasusCortex.ExecutionService.exe'),
    $paoExecutable,
    (Join-Path $hostPayload 'Pegasus.AgentOps.ProcessHost.exe'),
    (Join-Path $ui 'Pegasus.AgentOps.UiHost.exe'),
    $setupExecutable) }
foreach ($entrypoint in $requiredEntrypoints) {
    if (-not (Test-Path -LiteralPath $entrypoint -PathType Leaf)) {
        throw "A unified product entrypoint is absent: '$entrypoint'."
    }
}

if($ownerAdminReuse)
{
    foreach($entrypoint in @((Join-Path $semantics 'PegasusCortex.exe'),(Join-Path $hostPayload 'PegasusCortex.Host.exe'),(Join-Path $service 'PegasusCortex.ExecutionService.exe'),$paoExecutable))
    {if((Get-CortexComponentVersion $entrypoint)-cne$releaseVersion){throw 'A freshly affected role does not carry the reviewed fresh candidate version.'}}
}

$nsisTarget = Join-Path $product 'tools\nsis\3.12'
if($FullEightCreateOnly){
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($script:fullEightInputs)
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs,'tools/nsis')
    Import-Module -Name (Join-Path $root 'tools\dependencies\CortexNsisPinnedArchive.psm1') -Force -ErrorAction Stop
    $nsisContract=Get-Content -LiteralPath (Join-Path $root 'tools\dependencies\nsis-3.12.json') -Raw -Encoding UTF8 | ConvertFrom-Json -Depth 12 -ErrorAction Stop
    if($nsisContract.contract-cne'pegasus-cortex-build-dependency' -or $nsisContract.productVersion-cne'3.12' -or
       [string]$nsisContract.archive.sha256-cne'56581f90db321581c5381193d796fffcf2d24b2f8fed2160a6c6a3baa67f2c4f'){
        throw 'The fixed NSIS archive contract differs from the admitted dependency.'
    }
    $nsisArchive=$null
    try{
        $nsisArchive=Open-CortexNsisPinnedArchive -ArchivePath ([Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::NsisArchive($script:fullEightInputs)) -Contract $nsisContract
        [void](Expand-CortexNsisPinnedArchive -Archive $nsisArchive -Destination $nsisTarget)
        [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CaptureNsisDistribution($script:fullEightInputs)
    }finally{
        if($null-ne$nsisArchive){Close-CortexNsisPinnedArchive -Archive $nsisArchive}
    }
    $dependency=[pscustomobject]@{ArchiveSha256='56581f90db321581c5381193d796fffcf2d24b2f8fed2160a6c6a3baa67f2c4f';Root=$nsisTarget;VersionProbeExecuted=$false;VersionSource='pinned_archive_contract'}
}else{
    New-Item -ItemType Directory -Path (Split-Path -Parent $nsisTarget) -Force -ErrorAction Stop | Out-Null
    # The resolver holds the pinned archive through full cache admission and writes
    # this create-only target directly from that archive, never from cache files.
    $dependency = & (Join-Path $root 'tools\dependencies\Get-NsisBuildTool.ps1') `
        -CacheRoot (Join-Path $root 'artifacts\dependencies') -DestinationRoot $nsisTarget
}
if ([string]$dependency.ArchiveSha256 -cne
    '56581f90db321581c5381193d796fffcf2d24b2f8fed2160a6c6a3baa67f2c4f') {
    throw 'NSIS resolution did not admit the pinned distribution archive.'
}
if ([IO.Path]::GetFullPath([string]$dependency.Root) -cne [IO.Path]::GetFullPath($nsisTarget) -or
    $dependency.VersionProbeExecuted -ne $false -or $dependency.VersionSource -cne 'pinned_archive_contract') {
    throw 'NSIS resolution did not materialize the selected archive-owned target.'
}

$licenses = Join-Path $product 'licenses'
Merge-TreeExact -Source (Join-Path $root 'licenses') -Destination $licenses
# Keep one canonical first-party grant in source and ship its exact text with every product.
Copy-CortexProductFile -LiteralPath (Join-Path $root 'LICENSE') `
    -Destination (Join-Path $licenses 'Pegasus-Community-License-1.0.txt')
Copy-CortexProductFile -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $product 'LICENSE')
Copy-CortexProductFile -LiteralPath (Join-Path $root 'README.md') `
    -Destination (Join-Path $product 'README.md')
$nsisLicense = Join-Path $nsisTarget 'COPYING'
if (-not (Test-Path -LiteralPath $nsisLicense -PathType Leaf)) {
    throw 'The official NSIS distribution is missing COPYING.'
}
if($FullEightCreateOnly){[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs,'licenses/nsis-3.12')}
else{New-Item -ItemType Directory -Path (Join-Path $licenses 'nsis-3.12') -ErrorAction Stop | Out-Null}
Copy-CortexProductFile -LiteralPath $nsisLicense -Destination (Join-Path $licenses 'nsis-3.12\COPYING')
# Preserve the maintained documentation tree and its relative handbook/setup
# links. A flat allowlist left the shipped README pointing at absent guides.
Merge-TreeExact -Source (Join-Path $root 'docs') -Destination (Join-Path $product 'docs')
# Keep the linked client reference usable in source and in the signed product.
$clientReference = 'integrations\codex\pegasus-cortex-client\skills\pegasus-cortex-client\references\capabilities.md'
$referenceTarget = Join-Path $product $clientReference
if($FullEightCreateOnly){[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs,[IO.Path]::GetRelativePath($product,[IO.Path]::GetDirectoryName($referenceTarget)).Replace('\','/'))}
else{New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($referenceTarget)) -Force -ErrorAction Stop | Out-Null}
Copy-CortexProductFile -LiteralPath (Join-Path $root $clientReference) -Destination $referenceTarget

# Ship the same shared source tools used by Cortex, with public identity only.
if($FullEightCreateOnly){[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs,'branding')}
else{New-Item -ItemType Directory -Path (Join-Path $product 'branding') -ErrorAction Stop | Out-Null}
Copy-CortexProductFile -LiteralPath (Join-Path $root 'src\Pegasus.AgentOps.Tray\Assets\Pegasus.AgentOps.ico') `
    -Destination (Join-Path $product 'branding\PegasusCortex.ico')
Copy-CortexProductFile -LiteralPath (Join-Path $root 'src\Pegasus.AgentOps.Tray\Assets\Cortex.Setup.ico') `
    -Destination (Join-Path $product 'branding\Cortex.Setup.ico')
Merge-TreeExact -Source (Join-Path $root 'tools\windows-installer') -Destination (Join-Path $product 'tools\windows-installer')
$sharedSigning = Join-Path $product 'tools\signing'
if($FullEightCreateOnly){[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs,'tools/signing')}
else{New-Item -ItemType Directory -Path $sharedSigning -ErrorAction Stop | Out-Null}
foreach ($name in @('PegasusSigning.psm1', 'PegasusTrust.psm1',
    'New-PegasusProdAlphaSigningIdentity.ps1', 'Export-PegasusProdAlphaTrustBundle.ps1',
    'Sign-PegasusArtifactTree.ps1', 'Sign-PegasusSingleFile.ps1',
    'Protect-PegasusPackageManifest.ps1', 'Test-PegasusSignedPackage.ps1',
    'Invoke-PegasusProdAlphaTrust.ps1')) {
    Copy-CortexProductFile -LiteralPath (Join-Path $root ('tools\signing\' + $name)) -Destination (Join-Path $sharedSigning $name)
}

$catalogDirectory = Join-Path $product "manifests\releases\$releaseVersion"
if($FullEightCreateOnly){[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CreateProductChild($script:fullEightInputs,('manifests/releases/'+$releaseVersion))}
else{New-Item -ItemType Directory -Path $catalogDirectory -ErrorAction Stop | Out-Null}
$catalogPath = Join-Path $catalogDirectory 'product-catalog.v1.json'
if (-not $rootPrograms) {
$roles = @(
    [ordered]@{ role='mcp'; component='semantics'; componentVersion=(Get-CortexComponentVersion (Join-Path $product 'bin\semantics\PegasusCortex.exe')); relativePath='bin/semantics/PegasusCortex.exe' },
    [ordered]@{ role='host'; component='execution'; componentVersion=(Get-CortexComponentVersion (Join-Path $product 'bin\host\PegasusCortex.Host.exe')); relativePath='bin/host/PegasusCortex.Host.exe' },
    [ordered]@{ role='service'; component='execution'; componentVersion=(Get-CortexComponentVersion (Join-Path $product 'bin\service\PegasusCortex.ExecutionService.exe')); relativePath='bin/service/PegasusCortex.ExecutionService.exe' },
    [ordered]@{ role='pao'; component='execution'; componentVersion=(Get-CortexComponentVersion $paoExecutable); relativePath=$paoRelative },
    [ordered]@{ role='process-host'; component='execution'; componentVersion=(Get-CortexComponentVersion (Join-Path $product 'bin\host\Pegasus.AgentOps.ProcessHost.exe')); relativePath='bin/host/Pegasus.AgentOps.ProcessHost.exe' },
    [ordered]@{ role='ui-host'; component='execution'; componentVersion=(Get-CortexComponentVersion (Join-Path $product 'bin\ui\Pegasus.AgentOps.UiHost.exe')); relativePath='bin/ui/Pegasus.AgentOps.UiHost.exe' },
    [ordered]@{ role='launcher'; component='launcher'; componentVersion=(Get-CortexComponentVersion (Join-Path $product 'PegasusCortex.exe')); relativePath='PegasusCortex.exe' },
    [ordered]@{ role='setup'; component='installer'; componentVersion=(Get-CortexComponentVersion $setupExecutable); relativePath=$setupRelative })
}
$modules = @(
    [ordered]@{
        moduleId='core.bootstrap'; kind='core'; moduleVersion=$releaseVersion; required=$true; statePolicy='none';
        roles=@('launcher','setup'); provides=@('product.catalog/1'); requires=@()
    },
    [ordered]@{
        moduleId='semantics.local'; kind='runtime'; moduleVersion=$releaseVersion; required=$true; statePolicy='none';
        roles=@('mcp'); provides=@('cortex.mcp/2'); requires=@('storage.sqlite/2')
    },
    [ordered]@{
        moduleId='execution.local'; kind='runtime'; moduleVersion=$releaseVersion; required=$true; statePolicy='preserve';
        roles=@('host','service','process-host','ui-host'); provides=@('execution.local/1'); requires=@()
    },
    [ordered]@{
        moduleId='pao.client'; kind='tooling'; moduleVersion=$releaseVersion; required=$true; statePolicy='none';
        roles=@('pao'); provides=@('pao/3'); requires=@('execution.local/1')
    },
    [ordered]@{
        moduleId='storage.sqlite'; kind='storage'; moduleVersion=$releaseVersion; required=$true; statePolicy='preserve';
        roles=@(); provides=@('storage.sqlite/2'); requires=@()
    },
    [ordered]@{
        moduleId='assets.files'; kind='storage'; moduleVersion=$releaseVersion; required=$false; statePolicy='preserve';
        roles=@(); provides=@('assets.files/2'); requires=@()
    },
    [ordered]@{
        moduleId='assets.chat-icons'; kind='knowledge'; moduleVersion=$releaseVersion; required=$false; statePolicy='none';
        roles=@(); provides=@('assets.chat-icons/1'); requires=@('assets.files/2')
    },
    [ordered]@{
        moduleId='knowledge.shared'; kind='knowledge'; moduleVersion=$releaseVersion; required=$false; statePolicy='preserve';
        roles=@(); provides=@('knowledge.shared/1'); requires=@()
    },
    [ordered]@{
        moduleId='guidance.codex'; kind='guidance'; moduleVersion=$releaseVersion; required=$false; statePolicy='none';
        roles=@(); provides=@('guidance.codex/2'); requires=@()
    })
Write-Json -Path $catalogPath -Value ([ordered]@{
    contract='pegasus-cortex-product-catalog'; version=1; product='Pegasus Cortex';
    releaseVersion=$releaseVersion; channel='Prod Alpha'; executionProtocol='1.0';
    cortexMcpSchema=2; paoSchema=3;
    stateSchemas=[ordered]@{ install=1; semantic=2; execution=1; applicationAuthorization=1; userExecution=1; tray=1 };
    roles=$roles; modules=$modules
})
if($FullEightCreateOnly){
    $catalogValidation=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Run($script:fullEightOwner,'validate-catalog') | ConvertFrom-Json -Depth 12
    $script:fullEightReceipts.Add($catalogValidation)
    if($catalogValidation.state-cne'Completed' -or $catalogValidation.exitCode-ne0 -or $catalogValidation.softUnknownObserved){throw 'The actual catalog validator is nonqualifying.'}
}else{
    $catalogValidation = Invoke-CortexBuildProcess `
        -Executable $setupExecutable `
        -Arguments @('validate-catalog', $catalogPath) `
        -WorkingDirectory (Split-Path -Parent $setupExecutable) `
        -TimeoutSeconds 120
    if ($catalogValidation.ExitCode -ne 0) {
        $details = Get-CortexBuildProcessOutputTail -Text ($catalogValidation.StandardOutput + "`n" + $catalogValidation.StandardError)
        if (-not [string]::IsNullOrWhiteSpace($details)) { $details = "`n$details" }
        throw "The published setup rejected the generated product catalog.$details"
    }
    Wait-FileReadyForSigning -Path $setupExecutable
}

if($FullEightUnsignedDiagnostic){
    # Observe the already captured NSIS distribution before any trust export or signing.
    $compilerProbe=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Run($script:fullEightOwner,'nsis-version') | ConvertFrom-Json -Depth 12
    $script:fullEightReceipts.Add($compilerProbe)
    if($compilerProbe.state-cne'Completed' -or $compilerProbe.exitCode-ne0 -or $compilerProbe.softUnknownObserved -or
       $compilerProbe.imageAdmission-ne$true -or $compilerProbe.stdoutTruncated -or $compilerProbe.stderrTruncated -or
       ($null-ne$compilerProbe.cleanupErrors -and $compilerProbe.cleanupErrors.Count-ne0)){
        throw 'The original unsigned NSIS version probe is nonqualifying.'
    }
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CaptureFinalProduct($script:fullEightInputs)
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($script:fullEightInputs)
}else{

& (Join-Path $root 'tools\signing\Export-PegasusProdAlphaTrustBundle.ps1') `
    -PackageRoot $product -RootThumbprint $RootThumbprint -PublisherThumbprint $PublisherThumbprint | Out-Null
$preservedHashes=@{}
if($ownerAdminReuse){foreach($entry in $reuseInventory){$preservedHashes[[string]$entry.Path]=[string]$entry.Sha256}}
if($FullEightCreateOnly){
    $signableNames=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::PrepareSigningTransition($script:fullEightInputs)
    & (Join-Path $root 'tools\signing\Sign-PegasusArtifactTree.ps1') `
        -PackageRoot $product -PublisherThumbprint $PublisherThumbprint -Provider $Provider -IncludePowerShell `
        -SingleAttempt -ExpectedSignableRelativePaths $signableNames | Out-Null
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::SealSigningTransition($script:fullEightInputs)
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($script:fullEightInputs)
}else{
    & (Join-Path $root 'tools\signing\Sign-PegasusArtifactTree.ps1') `
        -PackageRoot $product -PublisherThumbprint $PublisherThumbprint -Provider $Provider -IncludePowerShell `
        -PreserveValidPublisherSignatures:$ownerAdminReuse -PreservedFileHashes $preservedHashes | Out-Null
}
if($ownerAdminReuse){Assert-CortexOwnerAdminReusedRoles -ProductRoot $product -Inventory $reuseInventory}

$compiler = Join-Path $nsisTarget 'Bin\makensis.exe'
$admittedCompilerSha = Get-Sha256 -Path $compiler
Write-Json -Path (Join-Path $nsisTarget 'pegasus-nsis-admission.v1.json') -Value ([ordered]@{
    contract='pegasus-cortex-bundled-nsis'; version=1; nsisVersion='3.12';
    archiveSha256='56581f90db321581c5381193d796fffcf2d24b2f8fed2160a6c6a3baa67f2c4f';
    compilerRelativePath='Bin/makensis.exe';
    upstreamCompilerSha256='25d1aa7081db1a9de9690b59983f9652b7409a189c3444328cc1841eff693e8d';
    admittedCompilerSha256=$admittedCompilerSha
})
if($FullEightCreateOnly){
    $compilerProbe=[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::Run($script:fullEightOwner,'nsis-version') | ConvertFrom-Json -Depth 12
    $script:fullEightReceipts.Add($compilerProbe)
    if($compilerProbe.state-cne'Completed' -or $compilerProbe.exitCode-ne0 -or $compilerProbe.softUnknownObserved){throw 'The exact original NSIS version probe is nonqualifying.'}
}else{
    $compilerProbe = Invoke-CortexBuildProcess `
        -Executable $compiler `
        -Arguments @('/VERSION') `
        -WorkingDirectory ([IO.Path]::GetDirectoryName($compiler)) `
        -TimeoutSeconds 30
    $compilerVersion = $compilerProbe.StandardOutput + $compilerProbe.StandardError
    if ($compilerProbe.ExitCode -ne 0 -or $compilerVersion -notmatch 'v3\.12') {
        throw 'The signed product-local NSIS compiler failed its exact version probe.'
    }
}

& (Join-Path $root 'deploy\x64\New-PegasusCortexV2PackageManifest.ps1') `
    -PackageRoot $product -ReleaseVersion $releaseVersion -Role product `
    -PublisherThumbprint $PublisherThumbprint -RootThumbprint $RootThumbprint | Out-Null
& (Join-Path $root 'tools\signing\Protect-PegasusPackageManifest.ps1') `
    -PackageRoot $product -PublisherThumbprint $PublisherThumbprint -Provider $Provider | Out-Null
if($FullEightCreateOnly){
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CaptureFinalProduct($script:fullEightInputs)
}
$verification = & (Join-Path $root 'tools\signing\Test-PegasusSignedPackage.ps1') `
    -PackageRoot $product -Role product -ReleaseVersion $releaseVersion
if($FullEightCreateOnly){
    if($verification.Valid -ne $true -or
       -not [StringComparer]::OrdinalIgnoreCase.Equals([string]$verification.PublisherThumbprint,$PublisherThumbprint) -or
       -not [StringComparer]::OrdinalIgnoreCase.Equals([string]$verification.RootThumbprint,$RootThumbprint)){
        throw 'The exact held final product did not qualify under the selected publisher and public root.'
    }
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($script:fullEightInputs)
}

$completedOutcome=[pscustomobject]@{
    ReusedRoles = $(if($ownerAdminReuse){@('launcher','setup','process-host','ui-host')}else{@()})
    ProductRoot = $output
    ReleaseVersion = $releaseVersion
    Channel = 'Prod Alpha'
    PackageManifestSha256 = (Get-Sha256 -Path (Join-Path $output 'package-manifest.json'))
    PackageSignatureSha256 = (Get-Sha256 -Path (Join-Path $output 'package-manifest.p7s'))
    PublisherThumbprint = $verification.PublisherThumbprint
    RootThumbprint = $verification.RootThumbprint
    NsisVersion = '3.12'
    NsisAdmittedCompilerSha256 = $admittedCompilerSha
}
if($FullEightCreateOnly){
    [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::RequireInputs($script:fullEightInputs)
    $script:fullEightOutcome=$completedOutcome
}else{$completedOutcome}
}
}
catch{
    if(-not$FullEightCreateOnly){throw}
    $fullEightPrimary=$_.Exception
    if($FullEightUnsignedDiagnostic -and $null-ne$script:fullEightOwner -and
       $null-ne$script:fullEightInputs -and $script:fullEightReceipts.Count-lt19){
        try{Save-CortexFullEightLastStageOnFailure -Inputs $script:fullEightInputs -Owner $script:fullEightOwner `
                -CompletedStages $script:fullEightReceipts.Count -Failures $fullEightDiagnosticErrors}
        catch{$fullEightDiagnosticErrors.Add($_.Exception)}
    }
}
finally {
    if(-not$FullEightCreateOnly){Exit-CortexBuildWorkspace -Workspace $workspace}
    else{
        $ownerClosed=$null-eq$script:fullEightOwner
        if(-not$ownerClosed){
            while(-not [Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CanRelease($script:fullEightOwner)){
                [Threading.Thread]::Sleep(500)
            }
            try{[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CloseOwner($script:fullEightOwner);$ownerClosed=$true}
            catch{$fullEightCleanup.Add($_.Exception)}
        }
        if(-not$ownerClosed){
            # A failed terminal owner close retains its actual inputs in this
            # foreground host. Releasing them or returning would lose custody.
            while($true){[Threading.Thread]::Sleep(1000)}
        }
        if($null-ne$script:fullEightInputs){
            try{[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::CloseInputs($script:fullEightInputs)}
            catch{
                $fullEightCleanup.Add($_.Exception)
                while($true){[Threading.Thread]::Sleep(1000)}
            }
        }
        if($null-ne$script:fullEightSourceStreams){
            for($i=$script:fullEightSourceStreams.Count-1;$i-ge0;$i--){
                try{
                    $held=$script:fullEightSourceStreams[$i]
                    if($held.Length-ne[long]$script:fullEightSourcePins[$i][1]){throw 'A held Source length changed after the original build.'}
                    $held.Position=0
                    if([Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($held))-cne[string]$script:fullEightSourcePins[$i][2]){
                        throw 'A held Source digest changed after the original build.'
                    }
                }catch{$fullEightCleanup.Add($_.Exception)}
                try{$script:fullEightSourceStreams[$i].Dispose()}catch{$fullEightCleanup.Add($_.Exception)}
            }
        }
    }
}
if($FullEightCreateOnly){
    foreach($lateFailure in $fullEightDiagnosticErrors){$fullEightAllLate.Add($lateFailure)}
    foreach($lateFailure in $fullEightCleanup){$fullEightAllLate.Add($lateFailure)}
    if($null-ne$fullEightPrimary -and $fullEightAllLate.Count-ne0){throw [AggregateException]::new('Full-eight product body and release failed',([Exception[]](@($fullEightPrimary)+$fullEightAllLate.ToArray())))}
    if($null-ne$fullEightPrimary){throw $fullEightPrimary}
    if($fullEightAllLate.Count-ne0){throw [AggregateException]::new('Full-eight product release failed',$fullEightAllLate.ToArray())}
    if($FullEightUnsignedDiagnostic){
        if($script:fullEightReceipts.Count-ne19){throw 'The unsigned observation lacks the complete fixed original stage sequence.'}
        for($i=0;$i-lt19;$i++){
            if($script:fullEightReceipts[$i].stage-cne[Pegasus.Cortex.InstallerBuild.CortexUnifiedProductBridge]::ExpectedStage($i)){
                throw 'The unsigned observation has a different original stage sequence.'
            }
        }
        [pscustomobject]@{
            Contract='pegasus.cortex.full-eight-unsigned-observation/1'
            Tier='unsigned-pre-sign-cpu-observation'
            ProductRoot=$output
            ReleaseVersion=$releaseVersion
            OriginalOperations=@($script:fullEightReceipts.ToArray())
            OriginalOwnersReleased=$true
            InputCustodyReleased=$true
            HeldSourcesReleased=$true
            SignerInvoked=$false
            PackagePublished=$false
            InstallerQualified=$false
        }
    }else{
        $script:fullEightOutcome | Add-Member -NotePropertyName OriginalOperations -NotePropertyValue @($script:fullEightReceipts.ToArray()) -PassThru |
            Add-Member -NotePropertyName OriginalOwnersReleased -NotePropertyValue $true -PassThru
    }
}
