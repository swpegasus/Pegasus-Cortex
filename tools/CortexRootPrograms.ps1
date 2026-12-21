# Shared by the normal, signed product producer and its isolated x64 build test.
# The maintenance and pinned historical build profiles retain their own layouts.
function Publish-CortexRootPrograms {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Product,
        [Parameter(Mandatory)][string]$Work,
        [Parameter(Mandatory)][string]$DotNetPath,
        [Parameter(Mandatory)][string]$ReleaseVersion
    )
    $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    foreach ($path in $Product,$Work) {
        $directory = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if (-not $directory.PSIsContainer -or $directory.Attributes -band [IO.FileAttributes]::ReparsePoint -or
            @(Get-ChildItem -LiteralPath $path -Force -ErrorAction Stop).Count) {
            throw 'The x64 program merge requires fresh empty output directories.'
        }
    }
    if ([IO.Path]::GetFullPath($Work).TrimEnd('\') -ieq [IO.Path]::GetFullPath($Product).TrimEnd('\')) {
        throw 'Published programs cannot include their build files.'
    }
    $plan = @(
        @('mcp',          'semantics', 'PegasusCortex.App',          'PegasusCortex.Semantics'),
        @('host',         'execution', 'Pegasus.AgentOps.Tray',      'PegasusCortex.Host'),
        @('service',      'execution', 'Pegasus.AgentOps.Service',   'PegasusCortex.ExecutionService'),
        @('pao',          'execution', 'pao',                        'pao'),
        @('process-host', 'execution', 'Pegasus.AgentOps.ProcessHost','Pegasus.AgentOps.ProcessHost'),
        @('ui-host',      'execution', 'Pegasus.AgentOps.UiHost',    'Pegasus.AgentOps.UiHost'),
        @('launcher',     'launcher',  'PegasusCortex.Launcher',     'PegasusCortex'),
        @('setup',        'installer', 'PegasusCortex.Setup',        'PegasusCortex.Setup')
    )

    # Keep each role's intermediate output outside the package. The apphosts use
    # the machine .NET installation provisioned by Cerebral before Cortex setup.
    $common = @('--runtime','win-x64','--artifacts-path',(Join-Path $Work 'obj'),
        '-p:Configuration=Release','-p:SelfContained=false','-p:PublishSingleFile=false',
        '-p:PublishTrimmed=false','-p:EnableCompressionInSingleFile=false',
        '-p:AgentOpsNeedsProcessHost=false','-p:AgentOpsNeedsUiHost=false',
        ('-p:CustomBeforeDirectoryBuildProps=' + (Join-Path $PSScriptRoot 'CortexRootPrograms.props')),
        '-p:CortexFlatLayout=true','-p:AppHostDotNetSearch=Global','-p:PublishReadyToRun=false',
        '-p:PublishAot=false','-p:DebugType=None','-p:DebugSymbols=false','-p:EnableSourceLink=false',
        '-p:UseSharedCompilation=false','-m:1','-nr:false',('-p:PathMap=' + $source + '=/_/Cortex'))
    $catalog = foreach ($row in $plan) {
        $role,$component,$project,$entry = $row
        $projectPath = Join-Path $source "src\$project\$project.csproj"
        $out = Join-Path $Work $role
        Write-Verbose "Publishing $project"
        foreach ($operation in 'restore','publish') {
            $arguments = if ($operation -eq 'restore') {
                @('restore',$projectPath,'--locked-mode','--disable-parallel','--configfile',(Join-Path $source 'NuGet.Config'),'-p:NuGetAudit=false') + $common
            } else {
                @('publish',$projectPath,'--no-restore','--disable-build-servers','--output',$out) + $common
            }
            $result = Invoke-CortexBuildProcess -Executable $DotNetPath -Arguments $arguments -WorkingDirectory $source
            if ($result.ExitCode -ne 0) {
                $reason = Get-CortexBuildProcessOutputTail -Text ($result.StandardOutput + $result.StandardError) -MaximumCharacters 3000
                throw "Cortex $project $operation failed ($($result.ExitCode)). $reason"
            }
        }

        # Each role must publish its own complete entry, even when another role
        # already supplied an identical dependency to the common directory.
        foreach ($suffix in 'exe','dll','deps.json','runtimeconfig.json') {
            if (-not (Test-Path -LiteralPath (Join-Path $out "$entry.$suffix") -PathType Leaf)) {
                throw "Incomplete $role application. Missing $entry.$suffix."
            }
        }
        if ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $out "$entry.exe")).ProductVersion -cne $ReleaseVersion) {
            throw "The $role executable differs from the requested release."
        }
        foreach ($file in Get-ChildItem -LiteralPath $out -Force -Recurse -ErrorAction Stop) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected role output.' }
            if ($file.PSIsContainer) { continue }
            $relative = [IO.Path]::GetRelativePath($out,$file.FullName)
            if ($relative -match '^(bin[\\/]|[.][.][\\/])' -or $file.Name -in 'coreclr.dll','hostfxr.dll','hostpolicy.dll' -or
                $file.Extension -in '.pdb','.pfx','.db','.key','.log','.dmp') { throw "Unexpected $role output $relative." }
            $target = Join-Path $Product $relative
            if ([IO.File]::Exists($target)) {
                if ((Get-FileHash -LiteralPath $target).Hash -cne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                    throw "Nonidentical files in the Cortex product root at $relative."
                }
            } else {
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                [IO.File]::Copy($file.FullName,$target,$false)
            }
        }
        [ordered]@{role=$role;component=$component;componentVersion=$ReleaseVersion;relativePath="$entry.exe"}
    }
    $catalog
}
