[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ExpectedDriverSha256,
    [switch]$NuGetContentHashOnly,
    [switch]$OwnedHelperOnly,
    [switch]$R1RecoveryPlanOnly,
    [switch]$FailedRestoreRecoveryPlanOnly,
    [switch]$SuccessfulRestoreRecoveryPlanOnly
)

# Default: preserved inert type binding. The explicit reader branch separately
# qualifies SDK content hashing; neither branch publishes or starts a product.
# Dot-source only in the reviewed ordinary, persistent pwsh host.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$selectedModes = @(@($NuGetContentHashOnly, $OwnedHelperOnly, $R1RecoveryPlanOnly, $FailedRestoreRecoveryPlanOnly, $SuccessfulRestoreRecoveryPlanOnly) | Where-Object { [bool]$_ }).Count
if ($selectedModes -gt 1) { throw 'Only one fixed qualifier mode may be selected.' }
$recoveryPlanOnly = $R1RecoveryPlanOnly -or $FailedRestoreRecoveryPlanOnly -or $SuccessfulRestoreRecoveryPlanOnly
if ($NuGetContentHashOnly -or $OwnedHelperOnly -or $recoveryPlanOnly) {
    # A distinct closed branch. It never opens the preserved R1 publisher DLL
    # or imports the publication module, and does not start a product build.
    $nugetHostHome = [IO.Path]::GetFullPath([IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles), 'PowerShell\7'))
    if (-not [OperatingSystem]::IsWindows() -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or
        -not [Environment]::UserInteractive -or $PSVersionTable.PSEdition -ne 'Core' -or $PSVersionTable.PSVersion.ToString() -cne '7.6.10' -or
        [Runtime.InteropServices.RuntimeInformation]::FrameworkDescription -cne '.NET 10.0.15' -or
        -not [string]::Equals([IO.Path]::GetFullPath([Environment]::ProcessPath), [IO.Path]::Combine($nugetHostHome, 'pwsh.exe'), [StringComparison]::OrdinalIgnoreCase) -or
        $MyInvocation.InvocationName -ne '.') { throw 'The fixed ordinary x64 system PowerShell 7.6.10/net10.0.15 dot-sourced host is required.' }
    if ($null -ne $ExecutionContext.SessionState.PSVariable.Get('global:PegasusNuGetHashRetained')) { throw 'A previous reader qualification remains retained.' }
    $process = [Diagnostics.Process]::GetCurrentProcess()
    try { if ($process.SessionId -le 0) { throw 'A signed-in session is required.' } } finally { $process.Dispose() }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $impersonated = [Security.Principal.WindowsIdentity]::GetCurrent($true)
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($identity.IsSystem -or $null -ne $impersonated -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'An ordinary non-impersonated process is required.'
        }
    } finally { if ($null -ne $impersonated) { $impersonated.Dispose() }; $identity.Dispose() }
    $defaults = $ExecutionContext.SessionState.PSVariable.GetValue('PSDefaultParameterValues')
    if ($null -ne $defaults -and ($defaults -isnot [Collections.IDictionary] -or $defaults.Count -ne 0)) { throw 'The fixed compiler branch requires an empty default-parameter table.' }
    $root = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..\..\..'))
    $driver = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
    $sourceRows = if ($recoveryPlanOnly) { @(
        @('tests\PegasusCortex.Setup.Tests\FixtureSourcePinsBootstrap.cs',10156,'6efbeb7a860f955c7b6299e2b2da78feff992183686ec3ddb32675c1b1b8793d'),
        @('tests\PegasusCortex.Setup.Tests\FixtureGlobalUsings.cs',180,'1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398'),
        @('tools\windows-installer\shared\RetainedWindowsPath.cs',6383,'20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd'),
        @('tools\windows-installer\shared\RetainedBuildInputs.cs',7870,'0305db601d39dcb91d7abe9c873d52a187a6e043c8a0e0032ee73073cbc1527c'),
        @('tools\windows-installer\shared\PrivateBuildContext.cs',10032,'e2116b2f56f251ba03ed368058003e0e1bd31f8fe64ac447d9dddd9bb66a0055'),
        @('src\PegasusCortex.Setup\CortexPublicationAccessPolicy.cs',7132,'f74887795200bb78dd2110864c6afa22175caa67922081b6f625c5e5c69eb3f2'),
        @('tools\windows-installer\CortexFixedSourceInputs.cs',7170,'999738fd30c99fe99ceaa67ae68dbdec9d108acbf87ce2de646ee6d66a871ec2'),
        @('tools\windows-installer\CortexFixedMachineToolSeed.cs',8418,'acf474e6c48c51389fa5ffd82a20a87a61e6215e2c3a5c5e614acf55599dcc84'),
        @('tools\windows-installer\CortexNuGetContentHashLoadContext.cs',52389,'d6e037808eea5eab9ba269669f9678c843473b3f84d884a0752a79404d5fdd89'),
        @('tools\windows-installer\CortexBuildContextIdentity.cs',6186,'223ba573363dada2a9d888c9f2f3cbc2fcf786ff179e64709c4d5f3db68dc7bc'),
        @('tools\windows-installer\CortexFixedR1RecoveryPlan.cs',24884,'01ea7f4cfca345105e714bf0fbfec15ef4dd71e4319222951b1fc8e942cc5326'),
        @('tools\windows-installer\CortexFixedFailedRestoreProfile.cs',3447,'5eb748738c018f7de1e07ddf65c06c2ab9f17fac8d675cf4586fe53357693846'),
        @('tools\windows-installer\CortexFixedFailedRestoreInventory.cs',10107,'59dada0c4a563e34507f79a7641d818ec7f80687a1482026e4fc5852ec2e068a'),
        @('tools\windows-installer\CortexFixedR1Cleanup.cs',6014,'b2d1b21bec9cb55e24a3533db5a50636d71b0804e61d16f9382915ef033bfa45'),
        @('tools\windows-installer\CortexFixedR1CleanupNative.cs',3698,'e64930e4d14ddaf0f7055ba6a1e831518d60986b7233d0f5e35464eba576a346'),
        @('tools\windows-installer\tests\CortexR1RecoveryFixture.cs',1646,'ea11bf5d146f42a5ade9e5a1ee8d230cf0e882216c1d099535b5779ccbcf1651')
    ) } elseif ($OwnedHelperOnly) { @(
        @('tests\PegasusCortex.Setup.Tests\FixtureSourcePinsBootstrap.cs',10156,'6efbeb7a860f955c7b6299e2b2da78feff992183686ec3ddb32675c1b1b8793d'),
        @('tests\PegasusCortex.Setup.Tests\FixtureGlobalUsings.cs',180,'1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398'),
        @('tools\windows-installer\shared\RetainedWindowsPath.cs',6383,'20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd'),
        @('tools\windows-installer\shared\RetainedBuildInputs.cs',7870,'0305db601d39dcb91d7abe9c873d52a187a6e043c8a0e0032ee73073cbc1527c'),
        @('tools\windows-installer\shared\PrivateBuildContext.cs',10032,'e2116b2f56f251ba03ed368058003e0e1bd31f8fe64ac447d9dddd9bb66a0055'),
        @('src\PegasusCortex.Setup\CortexPublicationAccessPolicy.cs',7132,'f74887795200bb78dd2110864c6afa22175caa67922081b6f625c5e5c69eb3f2'),
        @('tools\windows-installer\shared\OwnedBuildJob.cs',9898,'2d274fc1774477c6262a9bd7810dd84ef9d7e239a328187237b03f7902492df3'),
        @('tools\windows-installer\shared\OwnedBuildProcess.cs',27282,'ea10d65499ca4b1bceea9803f6550de194bfe37e87611af4a7e1c0eb9c93af5b'),
        @('tools\windows-installer\CortexBuildContextIdentity.cs',6186,'223ba573363dada2a9d888c9f2f3cbc2fcf786ff179e64709c4d5f3db68dc7bc'),
        @('tools\windows-installer\CortexFixedSourceInputs.cs',7170,'999738fd30c99fe99ceaa67ae68dbdec9d108acbf87ce2de646ee6d66a871ec2'),
        @('tools\windows-installer\CortexFixedSourceProjection.cs',9921,'8ba70328727205d289e5bd7957e7e983a5a60a7dbec39809425fc6d5efee4104'),
        @('tools\windows-installer\CortexPinnedBuildCopy.cs',3209,'29f7de2a18ec784feda70b24c5fe6005874f0513fb611703023a0fe09566b0c2'),
        @('tools\windows-installer\CortexFixedDotnetTree.cs',7048,'73f0b8eeb272e13e6091ffbccdb3f0612978a3b156b806afa4e56668b5af0dd5'),
        @('tools\windows-installer\CortexFixedMachineToolSeed.cs',8418,'acf474e6c48c51389fa5ffd82a20a87a61e6215e2c3a5c5e614acf55599dcc84'),
        @('tools\windows-installer\CortexFixedMachineDefaults.cs',5356,'d3e0043ce311549e82c57034c599081294777c5c79e04fa3b13d5409f3582e33'),
        @('tools\windows-installer\CortexFixedNuGetMigrationMarker.cs',4458,'4929eed328597da1bcd0d737ac4c574bcddb98468512e2a4f994607ae6590832'),
        @('tools\windows-installer\CortexFixedNuGetUserSettings.cs',9136,'4ec411d421beda7b75c0e040eb07c142034f452e26239f9cf979d7a6a8fb464c'),
        @('tools\windows-installer\CortexFixedSdkEnvironment.cs',3162,'4bc30cd018c26a1a2ca6031a75ed95a377773b0d643a3587eeeb2f725c667a38'),
        @('tools\windows-installer\CortexFixedBuildInputs.cs',11547,'46fdea849d7b52afc90bf0b82aa7264d534d485a54b3826a5a2519e42f54f0d4'),
        @('tools\windows-installer\CortexFixedHelperGeneration.cs',19093,'55b3fe28bba49a9f8472f8165aa8b48ff5830090a92588e42e5f8d017db48893'),
        @('tools\windows-installer\CortexNuGetContentHashLoadContext.cs',52389,'d6e037808eea5eab9ba269669f9678c843473b3f84d884a0752a79404d5fdd89'),
        @('tools\windows-installer\CortexFixedPackageFeed.cs',8170,'77cfa8e8203f22561e6c04b035141ca1a5b4d71f9c07a6c9fb8fd25fad780b3e'),
        @('tools\windows-installer\CortexFixedSdkStagePlan.cs',4140,'32913c800e41fb60ca22b832a9d421cc526554f6d0bbaae9fcd3a7194aa303e1'),
        @('tools\windows-installer\CortexFixedRestoreGeneration.cs',10341,'eb5f08166edd17886c08402ecaa92f893fc625ebc5dd2ac1f37241c9172b221b'),
        @('tools\windows-installer\CortexFixedRestoredPackages.cs',18618,'652c9e1528e5f30b75023be05b165feb63b0c817761fe337609ee0642b2cd290'),
        @('tools\windows-installer\CortexFixedRestoreBuildInputs.cs',46516,'428d642abd286c848e6293284c326fc4576e12c211e5a9e909b8b4b4414c790c'),
        @('tools\windows-installer\CortexNuGetGlobalCacheLayout.cs',2963,'20b4156d917b1945a3aacded3331e0c9a716c085af3048a574b30f5c78135a03'),
        @('tools\windows-installer\CortexBuildOutputCohort.cs',15908,'f26a5fa14fd32d57270e896cef3f5a017faa3ce4e483891d7afd3d37f3b7f962'),
        @('tools\windows-installer\CortexBuildOutputMetadata.cs',39739,'18555a51a4fca25fbc3ec532488d6fb955fd8f239dbb1229dc0e06aa4d11b72f'),
        @('tools\windows-installer\CortexBuildLoadContext.cs',26863,'3c31024af2f2c33bdf0dc8b463c43ee60e6d1883829371dae7405a8d5b44646a'),
        @('tools\windows-installer\tests\CortexOwnedHelperFixture.cs',8778,'8fa9f8df67d75aae37605a5871296ac4ce874a5937972f843a646a4ecf8d42f7'),
        @('tools\windows-installer\CortexFixedPackageArchiveInputs.cs',15133,'24863c6e6ee2f989799e968e9ee08731b7c254489f5935f4fba13c6f743a2ba7'),
        @('tools\windows-installer\Invoke-CortexFixedReaderCompile.ps1',5735,'79e7aa62db23fe8772cb11f022e557cd6c06d82de77f973695e6c4573eda5183'),
        @('tools\windows-installer\shared\ScopedBoundedReadStream.cs',4541,'8b2d6a8833a2af2476bbc670042aea8ae3b02c2ca0a8f63e3305dce359cbf016')
    ) } else { @(
        @('tests\PegasusCortex.Setup.Tests\FixtureSourcePinsBootstrap.cs',10156,'f906f840f065c8a23efe80cb7ddd227ab08fe1244d6039103692052e6895f790'),
        @('tests\PegasusCortex.Setup.Tests\FixtureGlobalUsings.cs',180,'1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398'),
        @('tools\windows-installer\shared\RetainedWindowsPath.cs',6383,'20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd'),
        @('tools\windows-installer\shared\RetainedBuildInputs.cs',7870,'0305db601d39dcb91d7abe9c873d52a187a6e043c8a0e0032ee73073cbc1527c'),
        @('tools\windows-installer\shared\PrivateBuildContext.cs',10032,'e2116b2f56f251ba03ed368058003e0e1bd31f8fe64ac447d9dddd9bb66a0055'),
        @('src\PegasusCortex.Setup\CortexPublicationAccessPolicy.cs',7132,'f74887795200bb78dd2110864c6afa22175caa67922081b6f625c5e5c69eb3f2'),
        @('tools\windows-installer\tests\CortexPublicationTypeJoinFixture.cs',15398,'0a92d7e8de5477c869ea98689df2cafed0294127d35ca33b3683e1ec8439883e'),
        @('tools\windows-installer\CortexFixedMachineToolSeed.cs',8418,'acf474e6c48c51389fa5ffd82a20a87a61e6215e2c3a5c5e614acf55599dcc84'),
        @('tools\windows-installer\CortexNuGetContentHashLoadContext.cs',48555,'0373e7dbf3a7c7f38496a233d9727c47c51279ad2aed2d19e623b741b1272a1d'),
        @('tools\windows-installer\CortexFixedPackageArchiveInputs.cs',10038,'86a32dcec72d439d37e05d979715c8d96cb03bd8442a80aac0442665c87c1082')
    ) }
    $all = [Collections.Generic.List[object]]::new()
    foreach ($row in $sourceRows) { $all.Add(@([IO.Path]::GetFullPath([IO.Path]::Combine($root, $row[0])),[long]$row[1],[string]$row[2])) }
    $all.Add(@($driver,[long]0,$ExpectedDriverSha256))
    $preservedHelper = [IO.Path]::GetFullPath([IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData), 'Pegasus\InstallerBuild\v1\work\cortex-x64\nuget-content-hash\CortexNuGetContentHashHelper.dll'))
    if ($NuGetContentHashOnly) { $all.Add(@($preservedHelper,[long]19968,'491e16ca2d0a566bc3ad0301ef85e79e71d2ed88643c24aa3b5b9b75f20e27d8')) }
    # Existing trusted-host compiler, not a caller or module-search locator.
    # Capture its actual bytes and bind the loaded module generation below.
    $utilityPath = [IO.Path]::Combine($nugetHostHome, 'Microsoft.PowerShell.Commands.Utility.dll')
    $all.Add(@($utilityPath,[long]0,$null))
    $streams = [Collections.Generic.List[IO.FileStream]]::new()
    $sourceScope = $null; $sdkScope = $null; $fixture = $null; $entered = $false; $primaryFailure = $null
    try {
        foreach ($row in $all) {
            $stream = [IO.FileStream]::new($row[0],[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            $streams.Add($stream)
            if ($row[1] -eq 0) { $row[1] = $stream.Length }
            $actualSha = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream))
            if ($null -eq $row[2]) { $row[2] = $actualSha }
            if ($stream.Length -ne $row[1] -or $actualSha -cne $row[2]) {
                throw 'An actual held reader source or driver differs from its reviewed pin.'
            }
            $stream.Position = 0
        }
        $names = @('FixtureSourcePinsBootstrap','Pegasus.Cortex.Build.CortexNuGetContentHashFixture',
            'Pegasus.Cortex.Build.CortexNuGetContentHashLoadContext','Pegasus.Cortex.Build.CortexFixedMachineToolSeed',
            'Pegasus.Cortex.Build.CortexFixedPackageArchiveFacade','Pegasus.Cortex.Build.CortexFixedPackageArchiveInputs',
            'Pegasus.InstallerBuild.Shared.PrivateBuildContext','Pegasus.InstallerBuild.Shared.RetainedBuildInputs',
            'Pegasus.InstallerBuild.Shared.RetainedWindowsPath','Pegasus.Cortex.Setup.CortexPublicationAccessPolicy')
        if ($OwnedHelperOnly) { $names += @('CortexOwnedHelperFixture','Pegasus.Cortex.Build.CortexFixedMachineDefaults','Pegasus.Cortex.Build.CortexFixedNuGetMigrationMarker','Pegasus.Cortex.Build.CortexFixedNuGetUserSettings','Pegasus.Cortex.Build.CortexFixedBuildInputs','Pegasus.Cortex.Build.CortexFixedHelperGeneration','Pegasus.Cortex.Build.CortexFixedPackageFeed','Pegasus.Cortex.Build.CortexFixedSdkStagePlan','Pegasus.Cortex.Build.CortexFixedRestoreGeneration','Pegasus.Cortex.Build.CortexNuGetGlobalCacheLayout','Pegasus.Cortex.Build.CortexBootstrapGeneration','Pegasus.Cortex.Build.CortexBuildOutputCohort','Pegasus.Cortex.Build.CortexBuildOutputMetadata','Pegasus.Cortex.Build.CortexBuildLoadContext') }
        if ($recoveryPlanOnly) { $names += @('CortexR1RecoveryFixture','Pegasus.Cortex.Build.CortexFixedR1RecoveryPlan','Pegasus.Cortex.Build.CortexFixedR1CleanupNative','Pegasus.Cortex.Build.CortexFixedFailedRestoreInventory','Pegasus.Cortex.Build.CortexFixedSourceInputs','Pegasus.Cortex.Build.CortexBuildContextIdentity') }
        foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
            if ($assembly.GetName().Name.StartsWith('NuGet.',[StringComparison]::Ordinal)) { throw 'A NuGet assembly was already loaded.' }
            foreach ($name in $names) { if ($null -ne $assembly.GetType($name,$false)) { throw "A competing reader qualification type exists: $name" } }
        }
        # Root before the first compiler entry, including exceptions. No
        # compiler failure or Unload request proves CLR references vanished.
        $global:PegasusNuGetHashRetained = [pscustomobject]@{ Streams=$streams; Sources=$null; SdkSources=$null; Fixture=$null }
        $entered = $true
        # Construct command metadata for the actual installed cmdlet type;
        # neither aliases/functions nor PSModulePath/autoload choose code.
        $utilityStream = $streams[$streams.Count - 1]
        $pe = [Reflection.PortableExecutable.PEReader]::new($utilityStream,[Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $definition = $metadata.GetAssemblyDefinition()
            $utilityName = [Reflection.AssemblyName]::new()
            $utilityName.Name = $metadata.GetString($definition.Name)
            $utilityName.Version = $definition.Version
            $utilityName.CultureName = $metadata.GetString($definition.Culture)
            $utilityName.SetPublicKey($metadata.GetBlobBytes($definition.PublicKey))
            $utilityMvid = $metadata.GetGuid($metadata.GetModuleDefinition().Mvid)
        } finally { $pe.Dispose(); $utilityStream.Position = 0 }
        if ($utilityName.Name -cne 'Microsoft.PowerShell.Commands.Utility' -or $utilityMvid -eq [Guid]::Empty) { throw 'The installed compiler assembly identity is invalid.' }
        $loadedUtility = [Collections.Generic.List[Reflection.Assembly]]::new()
        foreach ($assembly in [Runtime.Loader.AssemblyLoadContext]::Default.Assemblies) {
            if ($assembly.GetName().Name -ceq $utilityName.Name) { $loadedUtility.Add($assembly) }
        }
        if ($loadedUtility.Count -gt 1) { throw 'Competing compiler assembly identities are loaded.' }
        $utilityAssembly = if ($loadedUtility.Count -eq 1) { $loadedUtility[0] } else { [Runtime.Loader.AssemblyLoadContext]::Default.LoadFromAssemblyPath($utilityPath) }
        if ($utilityAssembly.GetName().FullName -cne $utilityName.FullName -or $utilityAssembly.ManifestModule.ModuleVersionId -ne $utilityMvid -or
            -not [string]::Equals($utilityAssembly.Location,$utilityPath,[StringComparison]::OrdinalIgnoreCase)) { throw 'The compiler is not the actual held installed generation.' }
        $addType = [Management.Automation.CmdletInfo]::new('Add-Type',$utilityAssembly.GetType('Microsoft.PowerShell.Commands.AddTypeCommand',$true))
        $textReader = [IO.StreamReader]::new($streams[0],[Text.Encoding]::UTF8,$true,4096,$true)
        try { $text = $textReader.ReadToEnd() } finally { $textReader.Dispose(); $streams[0].Position = 0 }
        $bootstrapTypes = @(& $addType -TypeDefinition $text -PassThru -ErrorAction Stop)
        $bootstrapType = $null
        foreach ($type in $bootstrapTypes) { if ($type.FullName -ceq 'FixtureSourcePinsBootstrap') { if ($null -ne $bootstrapType) { throw 'Duplicate bootstrap type.' }; $bootstrapType=$type } }
        if ($null -eq $bootstrapType) { throw 'The actual source bootstrap is missing.' }
        $bootstrapType::RequireOrdinaryProcessToken()
        $sourcePaths = [Collections.Generic.List[string]]::new()
        foreach ($row in $all) { $sourcePaths.Add($row[0]) }
        $sourceScope = $bootstrapType::Open($sourcePaths.ToArray())
        $global:PegasusNuGetHashRetained.Sources = $sourceScope
        foreach ($row in $all) { $sourceScope.RequireExact($row[0],$row[1],$row[2]) }
        # ArchiveInputs is intentionally excluded here: it belongs to the
        # preserved private same-ALC helper, not this Default assembly.
        $controllerSources = [Collections.Generic.List[string]]::new()
        $lastController = if ($recoveryPlanOnly) { 15 } elseif ($OwnedHelperOnly) { 30 } else { 8 }
        for ($index=1; $index -le $lastController; ++$index) { $controllerSources.Add($all[$index][0]) }
        $define = if ($OwnedHelperOnly) { '/define:CORTEX_OWNED_HELPER_QUALIFIER' } else { '/define:CORTEX_NUGET_HASH_QUALIFIER' }
        $types = @(& $addType -LiteralPath $controllerSources.ToArray() -CompilerOptions @('/nullable:enable',$define) -PassThru -ErrorAction Stop)
        $fixtureType = $null
        $expectedFixture = if ($recoveryPlanOnly) { 'CortexR1RecoveryFixture' } elseif ($OwnedHelperOnly) { 'CortexOwnedHelperFixture' } else { 'Pegasus.Cortex.Build.CortexNuGetContentHashFixture' }
        foreach ($type in $types) { if ($type.FullName -ceq $expectedFixture) { if ($null -ne $fixtureType) { throw 'Duplicate reader fixture type.' }; $fixtureType=$type } }
        if ($null -eq $fixtureType) { throw 'The actual reader fixture type is missing.' }
        foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
            $candidate = $assembly.GetType($fixtureType.FullName,$false)
            if ($null -ne $candidate -and $candidate -ne $fixtureType) { throw 'A competing reader fixture appeared.' }
        }
        if ($recoveryPlanOnly) {
            $fixture = [Activator]::CreateInstance($fixtureType)
            $global:PegasusNuGetHashRetained.Fixture = $fixture
            if ($SuccessfulRestoreRecoveryPlanOnly) { $fixture.CaptureSuccessfulRestore($root) }
            elseif ($FailedRestoreRecoveryPlanOnly) { $fixture.CaptureFailedRestore($root) }
            else { $fixture.Capture($root) }
            $fixture.Status
            return
        }
        if ($OwnedHelperOnly) {
            $fixture = [Activator]::CreateInstance($fixtureType)
            $global:PegasusNuGetHashRetained.Fixture = $fixture
            $fixture.AcquireAndStart($root)
            'Fixed helper attempt started; the exact session and process owner remain retained for explicit observation.'
            return
        }
        $fixture = $fixtureType::PrepareFixed()
        $global:PegasusNuGetHashRetained.Fixture = $fixture
        $sdkRows = $fixture.SdkReferenceRows
        if ($sdkRows.Length -ne 6) { throw 'The actual retained SDK references are incomplete.' }
        $sdkPaths = [Collections.Generic.List[string]]::new()
        foreach ($row in $sdkRows) { $sdkPaths.Add($row.Item1) }
        $sdkScope = $bootstrapType::Open($sdkPaths.ToArray())
        $global:PegasusNuGetHashRetained.SdkSources = $sdkScope
        foreach ($row in $sdkRows) { $sdkScope.RequireExact($row.Item1,$row.Item2,$row.Item3) }
        if (-not [string]::Equals($fixture.HelperOutputPath,$preservedHelper,[StringComparison]::OrdinalIgnoreCase)) { throw 'The preserved helper coordinate differs from the fixed private output.' }
        # R5's actual trusted compilation (driver e492f4be...) returned this
        # immutable DLL with seven validated CS1701 records. The exact three
        # unchanged helper sources AND DLL are already held by SourceScope.
        # Do not compile, overwrite, rename or claim new compiler evidence.
        $fixture.CapturePreservedR5AndOpen()
        $inspect = [Action[Collections.Generic.IReadOnlyList[IO.Stream],Collections.Generic.IReadOnlyList[string]]]{
            param($archives,$rows)
            if ($archives.Count -ne 7 -or $rows.Count -ne 7) { throw 'The actual archive lease did not admit seven archives.' }
            foreach ($archive in $archives) {
                if (-not $archive.CanRead -or $archive.CanWrite -or $archive.Length -lt 1 -or $archive.Length -gt 134217728) { throw 'An actual archive stream has invalid read-only custody.' }
            }
            foreach ($row in $rows) { if ($row.Split('|').Length -ne 4) { throw 'An archive diagnostic row is malformed.' } }
        }
        $fixture.WithHeldArchives($inspect)
        'PASS: actual isolated SDK reader normalized seven held fixed archives (read-only content hash, no signer or product authority).'
    } catch { $primaryFailure = $_; throw }
    finally {
        if ($entered) {
            if ($recoveryPlanOnly) { [Console]::Error.WriteLine('Qualification resources and any acquired plan remain retained; this driver did not invoke cleanup. Query CleanupStatus when a plan exists.') }
            elseif ($OwnedHelperOnly) { [Console]::Error.WriteLine('Helper qualification sources and any acquired session remain retained in this host; observe the same child and decide cleanup separately.') }
            else { [Console]::Error.WriteLine('Reader qualification sources, context, helper, SDK and archive custody remain retained until this owned host exits; no unload or cleanup is claimed.') }
        }
        else {
            $cleanup = [Collections.Generic.List[Exception]]::new()
            foreach ($stream in $streams) { try { $stream.Dispose() } catch { $cleanup.Add($_.Exception) } }
            if ($cleanup.Count -gt 0) {
                if ($null -ne $primaryFailure) { $cleanup.Insert(0,$primaryFailure.Exception); throw [AggregateException]::new('Source admission and cleanup failed.',$cleanup.ToArray()) }
                throw [AggregateException]::new('Source cleanup failed.',$cleanup.ToArray())
            }
        }
    }
    return
}
if (-not [OperatingSystem]::IsWindows() -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or
    -not [Environment]::UserInteractive -or $PSVersionTable.PSEdition -ne 'Core' -or
    [IO.Path]::GetFileName([Environment]::ProcessPath) -ine 'pwsh.exe' -or $MyInvocation.InvocationName -ne '.') { throw 'An interactive x64 persistent pwsh host is required.' }
if (Get-Variable -Name PegasusTypeJoinRetained -Scope Global -ErrorAction SilentlyContinue) { throw 'A previous type fixture remains retained.' }
$currentProcess = [Diagnostics.Process]::GetCurrentProcess()
try { if ($currentProcess.SessionId -le 0) { throw 'A signed-in user session is required.' } } finally { $currentProcess.Dispose() }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$impersonated = [Security.Principal.WindowsIdentity]::GetCurrent($true)
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($identity.IsSystem -or $null -ne $impersonated -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'An ordinary, non-impersonated user is required.' }
} finally { if ($null -ne $impersonated) { $impersonated.Dispose() }; $identity.Dispose() }

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$driver = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
$entries = @(
    @('tests\PegasusCortex.Setup.Tests\FixtureSourcePinsBootstrap.cs',10156,'f906f840f065c8a23efe80cb7ddd227ab08fe1244d6039103692052e6895f790'),
    @('tests\PegasusCortex.Setup.Tests\FixtureGlobalUsings.cs',180,'1722fce7429bf6a97267a9630d97326c94eb1eb1a16667d8c9d7884ac983e398'),
    @('tools\windows-installer\shared\RetainedWindowsPath.cs',6383,'20b61d34dc895e87cec3b656f5ae34a3536045b97057debfd465a58c4d5478bd'),
    @('tools\windows-installer\shared\RetainedBuildInputs.cs',7870,'0305db601d39dcb91d7abe9c873d52a187a6e043c8a0e0032ee73073cbc1527c'),
    @('tools\windows-installer\shared\PrivateBuildContext.cs',10032,'e2116b2f56f251ba03ed368058003e0e1bd31f8fe64ac447d9dddd9bb66a0055'),
    @('src\PegasusCortex.Setup\CortexPublicationAccessPolicy.cs',7132,'f74887795200bb78dd2110864c6afa22175caa67922081b6f625c5e5c69eb3f2'),
    @('tools\windows-installer\tests\CortexPublicationTypeJoinFixture.cs',15398,'0a92d7e8de5477c869ea98689df2cafed0294127d35ca33b3683e1ec8439883e'),
    @('third_party\SharedInstallerPublication\v1\Pegasus.DirectoryIdentity.cs',11123,'a7ef40af89cc3449636ec45011ca7a53be766471851016be9306f8ee04b7b50d'),
    @('third_party\SharedInstallerPublication\v1\Pegasus.InstallerPublication.psm1',10073,'c5c2a6bc8cbcbffe83083d4634a231366e0f53927602f22485d1a189cf478ff1'),
    @('third_party\SharedInstallerPublication\v1\source-manifest.v1.json',414,'4b858c01379b9ac18639f6d961225d864fc4a3fbf6b2e05e1b960b6b9a80b18e'),
    @('third_party\SharedInstallerPublication\v1\PROVENANCE.md',2083,'1c8285a56bd6040804edaae2af0742226d205889e5104dbf36632886aed1718f'),
    @('third_party\SharedInstallerPublication\v1\LICENSE',7617,'d898c7e77d3288b6e97c6a2f47d2107d20e96b45b41ba93c7d749d37846434df')
)
$streams = [Collections.Generic.List[IO.FileStream]]::new()
$scope = $null; $fixture = $null; $primaryFailure = $null; $retainUntilHostExit = $false
try {
    $publisherName = 'Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody'
    $typeNames = @('FixtureSourcePinsBootstrap','CortexPublicationTypeJoinFixture',$publisherName,
        'Pegasus.InstallerBuild.Shared.RetainedWindowsPath','Pegasus.InstallerBuild.Shared.RetainedBuildInputs',
        'Pegasus.InstallerBuild.Shared.PrivateBuildContext','Pegasus.Cortex.Setup.CortexPublicationAccessPolicy')
    foreach ($name in $typeNames) {
        foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
            if ($null -ne $assembly.GetType($name, $false)) { throw "A competing fixture type is already loaded: $name" }
        }
    }
    $all = [Collections.Generic.List[object]]::new()
    foreach ($entry in $entries) { $all.Add(@([IO.Path]::GetFullPath((Join-Path $root $entry[0])),[long]$entry[1],[string]$entry[2])) }
    $r1Output = [IO.Path]::GetFullPath((Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'Pegasus\InstallerBuild\v1\work\cortex-x64\publication-type-join\CortexPublisherTypeFixture.dll'))
    $all.Add(@($r1Output,[long]10240,'4d74e71baa2cb021088ce979272147f14bf9914a86f8c1f04dbefcddc56e221e'))
    $all.Add(@($driver,(Get-Item -LiteralPath $driver).Length,$ExpectedDriverSha256))
    foreach ($row in $all) {
        $stream = [IO.FileStream]::new($row[0],[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $streams.Add($stream)
        if ($stream.Length -ne $row[1] -or (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant() -cne $row[2]) { throw 'Held fixture source differs from its pin.' }
        $stream.Position = 0
    }
    $reader = [IO.StreamReader]::new($streams[0],[Text.Encoding]::UTF8,$true,4096,$true)
    try { $text = $reader.ReadToEnd() } finally { $reader.Dispose(); $streams[0].Position = 0 }
    $bootstrap = @(Add-Type -TypeDefinition $text -PassThru -ErrorAction Stop | Where-Object FullName -CEQ 'FixtureSourcePinsBootstrap')
    if ($bootstrap.Count -ne 1) { throw 'Bootstrap type ownership is unexpected.' }
    foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
        $candidate = $assembly.GetType('FixtureSourcePinsBootstrap',$false)
        if ($null -ne $candidate -and $candidate -ne $bootstrap[0]) { throw 'Competing bootstrap type appeared.' }
    }
    $bootstrapType = $bootstrap[0]
    $bootstrapType::RequireOrdinaryProcessToken()
    $scope = $bootstrapType::Open([string[]]($all | ForEach-Object { $_[0] }))
    for ($i=0; $i -lt $all.Count; $i++) { $scope.RequireExact($all[$i][0],$all[$i][1],$all[$i][2]) }
    $types = @(Add-Type -LiteralPath ([string[]](1..6 | ForEach-Object { $all[$_][0] })) -CompilerOptions '/nullable:enable' -PassThru -ErrorAction Stop)
    $fixtureType = @($types | Where-Object FullName -CEQ 'CortexPublicationTypeJoinFixture')
    if ($fixtureType.Count -ne 1) { throw 'Type fixture ownership is unexpected.' }
    $fixtureType = $fixtureType[0]
    foreach ($name in $typeNames[1..($typeNames.Count-1)]) {
        if ($name -eq $publisherName) { continue }
        $owned = $fixtureType.Assembly.GetType($name,$false)
        if ($null -eq $owned) { throw "Expected fixture type is missing: $name" }
        foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
            $candidate = $assembly.GetType($name,$false)
            if ($null -ne $candidate -and $candidate -ne $owned) { throw "A competing fixture type appeared: $name" }
        }
    }
    $fixture = $fixtureType::Open()
    # PowerShell may retain types or load a competing copy even on refusal.
    # Keep the exact cohort and private lock until this owned host naturally
    # exits; an Unload request is not proof that CLR references are gone.
    $global:PegasusTypeJoinRetained = [pscustomobject]@{ Fixture=$fixture; SourcePins=$scope; Streams=$streams }
    $retainUntilHostExit = $true
    if (-not [string]::Equals($fixture.OutputPath, $r1Output, [StringComparison]::OrdinalIgnoreCase)) { throw 'Preserved fixture path differs from the fixed retained input.' }
    # R1 is retained as an exact immutable input; do not compile, overwrite,
    # delete or rename it. The helper rechecks its own held bytes before load.
    $actualType = $fixture.CaptureAndLoad()
    # Register the exact custom-context assembly with PowerShell's supported
    # module API before the shared module's name-based type check can run.
    Import-Module -Assembly $actualType.Assembly -ErrorAction Stop
    $registeredType = $publisherName -as [type]
    if (-not [object]::ReferenceEquals($actualType, $registeredType)) {
        throw 'PowerShell did not register the exact isolated publication type.'
    }
    Import-Module -Name $all[8][0] -ErrorAction Stop
    $literalType = $publisherName -as [type]
    $command = Get-Command -Module 'Pegasus.InstallerPublication' -Name 'Invoke-PegasusStagedDirectoryPublish' -ErrorAction Stop
    $parameterType = $command.Parameters['PreacquiredIdentityCustody'].ParameterType
    if (-not [object]::ReferenceEquals($actualType, $literalType) -or -not [object]::ReferenceEquals($actualType, $parameterType)) {
        throw 'PowerShell publication type does not match the exact isolated assembly type.'
    }
    foreach ($assembly in [AppDomain]::CurrentDomain.GetAssemblies()) {
        $candidate = $assembly.GetType($publisherName,$false)
        if ($null -ne $candidate -and -not [object]::ReferenceEquals($candidate,$actualType)) { throw 'A competing public publisher type appeared.' }
    }
    'PASS: exact isolated publisher type matches PowerShell literal and parameter types.'
} catch { $primaryFailure = $_; throw }
finally {
    if ($retainUntilHostExit) { Write-Warning 'Type-fixture custody is retained until this owned host exits; no unload or cleanup is claimed.' }
    else {
    $errors = [Collections.Generic.List[Exception]]::new()
    try { if ($null -ne $fixture) { $fixture.Dispose() } } catch { $errors.Add($_.Exception) }
    try { if ($null -ne $scope) { $scope.Dispose() } } catch { $errors.Add($_.Exception) }
    foreach ($stream in $streams) { try { $stream.Dispose() } catch { $errors.Add($_.Exception) } }
    if ($errors.Count -gt 0) {
        if ($null -ne $primaryFailure) { Write-Warning 'Fixture cleanup also failed; the original failure remains primary.' }
        else { throw [AggregateException]::new('Fixture cleanup failed.',[Exception[]]$errors.ToArray()) }
    }
    }
}
