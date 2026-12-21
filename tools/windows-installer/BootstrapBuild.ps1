function Initialize-CortexBootstrapBuild {
    $pins = [ordered]@{
        'RetainedWindowsPath.cs'='20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd'
        'RetainedBuildInputs.cs'='0305db601d39dcb91d7abe9c873d52a187a6e043c8a0e0032ee73073cbc1527c'
        'OwnedBuildJob.cs'='2d274fc1774477c6262a9bd7810dd84ef9d7e239a328187237b03f7902492df3'
        'OwnedBuildProcess.cs'='ea10d65499ca4b1bceea9803f6550de194bfe37e87611af4a7e1c0eb9c93af5b'
    }
    $sources = foreach ($name in $pins.Keys) {
        $path = Join-Path $PSScriptRoot "shared\$name"
        if ((Get-FileHash -LiteralPath $path).Hash -ine $pins[$name]) { throw "Unrecognized compiler owner source $name." }
        $path
    }
    Add-Type -Path ($sources + (Join-Path $PSScriptRoot 'BootstrapBuild.cs')) -CompilerOptions '/nullable:enable' -ErrorAction Stop
}

# Pin the named inputs before the final verification. The shared owner also
# holds duplicates until the child, all descendants and both readers finish.
function Invoke-RequiredBuild {
    param([string]$Executable, [string[]]$Arguments, [string]$Directory,
        [string[]]$Inputs, [Collections.IDictionary]$Pins = @{}, [scriptblock]$Confirm)
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in (@($Executable) + $Inputs + @($Pins.Keys))) {
        if ([string]::IsNullOrWhiteSpace($path)) { throw 'Missing compiler input.' }
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected compiler input.' }
        if ($item.PSIsContainer) {
            foreach ($entry in Get-ChildItem -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop) {
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected input tree.' }
                if (!$entry.PSIsContainer) { [void]$paths.Add($entry.FullName) }
            }
        } else { [void]$paths.Add($item.FullName) }
    }
    $held = [Pegasus.Cortex.InstallerBuild.BootstrapBuild]::new([string[]]$paths)
    try {
        foreach ($path in $Pins.Keys) { $held.CheckPin($path,$Pins[$path]) }
        if ($Confirm) { & $Confirm }
        $held.Run($Executable,$Arguments,$Directory)
    } finally { $held.Dispose() }
}
