# Fixed helper-only child. The owning build session must stage and retain the
# exact source files and reference-list bytes before launching this process.
# This script supplies no admission or success authority to its parent.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or
    $PSVersionTable.PSVersion.ToString() -cne '7.6.10' -or
    [Runtime.InteropServices.RuntimeInformation]::FrameworkDescription -cne '.NET 10.0.15') {
    throw 'The fixed x64 system PowerShell compiler profile is required.'
}
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$hostPath = [IO.Path]::GetFullPath([IO.Path]::Combine($programFiles, 'PowerShell\7\pwsh.exe'))
if (-not [string]::Equals([IO.Path]::GetFullPath([Environment]::ProcessPath), $hostPath, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The compiler process is not the fixed system host.'
}
$work = [IO.Path]::GetFullPath([IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData), 'Pegasus\InstallerBuild\v1\work\cortex-x64'))
$inputs = [IO.Path]::Combine($work, 'reader-inputs')
$sources = @(
    [IO.Path]::Combine($inputs, 'FixtureGlobalUsings.cs'),
    [IO.Path]::Combine($inputs, 'RetainedWindowsPath.cs'),
    [IO.Path]::Combine($inputs, 'ScopedBoundedReadStream.cs'),
    [IO.Path]::Combine($inputs, 'CortexFixedPackageArchiveInputs.cs')
)
$referenceFile = [IO.Path]::Combine($inputs, 'references.txt')
$output = [IO.Path]::Combine($work, 'reader-production', 'CortexNuGetContentHashHelper.dll')
$referenceInfo = [IO.FileInfo]::new($referenceFile)
if (-not $referenceInfo.Exists -or $referenceInfo.Length -lt 1 -or $referenceInfo.Length -gt 65536) {
    throw 'The fixed compiler-reference input is unavailable or outside its bound.'
}
$references = [IO.File]::ReadAllLines($referenceFile, [Text.Encoding]::UTF8)
if ($references.Count -lt 1 -or $references.Count -gt 128) { throw 'The fixed compiler-reference count is invalid.' }
foreach ($reference in $references) {
    if ([string]::IsNullOrWhiteSpace($reference) -or $reference.Length -gt 240 -or
        -not [IO.Path]::IsPathFullyQualified($reference) -or
        -not [string]::Equals([IO.Path]::GetFullPath($reference), $reference, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'A fixed compiler-reference coordinate is invalid.'
    }
}
# Emit warnings as ordinary diagnostics; the parent verifies their exact grammar
# and metadata against its own retained SDK, compiler and runtime objects.
$utilityPath = [IO.Path]::Combine($programFiles, 'PowerShell\7\Microsoft.PowerShell.Commands.Utility.dll')
$utilityStream = [IO.File]::Open($utilityPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $pe = [Reflection.PortableExecutable.PEReader]::new($utilityStream, [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
    try {
        $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $definition = $metadata.GetAssemblyDefinition()
        $utilityName = [Reflection.AssemblyName]::new()
        $utilityName.Name = $metadata.GetString($definition.Name)
        $utilityName.Version = $definition.Version
        $utilityName.CultureName = $metadata.GetString($definition.Culture)
        $utilityName.SetPublicKey($metadata.GetBlobBytes($definition.PublicKey))
        $utilityMvid = $metadata.GetGuid($metadata.GetModuleDefinition().Mvid)
    } finally { $pe.Dispose() }
    if ($utilityName.Name -cne 'Microsoft.PowerShell.Commands.Utility' -or $utilityMvid -eq [Guid]::Empty) {
        throw 'The fixed compiler assembly identity is invalid.'
    }
    $loaded = [Collections.Generic.List[Reflection.Assembly]]::new()
    foreach ($assembly in [Runtime.Loader.AssemblyLoadContext]::Default.Assemblies) {
        if ($assembly.GetName().Name -ceq $utilityName.Name) { $loaded.Add($assembly) }
    }
    if ($loaded.Count -gt 1) { throw 'Competing compiler assembly identities are loaded.' }
    $utility = if ($loaded.Count -eq 1) { $loaded[0] } else { [Runtime.Loader.AssemblyLoadContext]::Default.LoadFromAssemblyPath($utilityPath) }
    if ($utility.GetName().FullName -cne $utilityName.FullName -or $utility.ManifestModule.ModuleVersionId -ne $utilityMvid -or
        -not [string]::Equals($utility.Location, $utilityPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The compiler is not the fixed installed generation.'
    }
} finally { $utilityStream.Dispose() }
$compiler = [Management.Automation.CmdletInfo]::new('Add-Type', $utility.GetType('Microsoft.PowerShell.Commands.AddTypeCommand', $true))
$warnings = @()
& $compiler -LiteralPath $sources -ReferencedAssemblies $references -OutputAssembly $output `
    -CompilerOptions @('/nullable:enable','/define:PEGASUS_ISOLATED_HASH_READER','/warnaserror-:1701') `
    -WarningVariable warnings -WarningAction Continue -ErrorAction Stop
if ($warnings.Count -gt 128) { throw 'Compiler warnings exceed their fixed count bound.' }
foreach ($warning in $warnings) {
    $message = [string]$warning.Message
    if ($message.Length -gt 2048) { throw 'A compiler warning exceeds its fixed text bound.' }
    # The parent checks this bounded diagnostic data against the actual held
    # metadata. This framing is not a success or compiler-provenance claim.
    [Console]::Out.WriteLine('PEGASUS_WARNING_V1:' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($message)))
}
[Console]::Out.WriteLine('PEGASUS_WARNING_COUNT_V1:' + $warnings.Count.ToString([Globalization.CultureInfo]::InvariantCulture))
