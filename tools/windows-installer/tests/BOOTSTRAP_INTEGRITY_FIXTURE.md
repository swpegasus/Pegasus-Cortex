# Installer temporary-file integrity fixture

The protected-load host checks the temporary directory and actual NSIS plugin
image. The separate handoff fixture checks transfer and interruption with an
inert file. Neither installs Pegasus. The automated route below requires an
isolated guest because it creates a temporary local account.

Use the existing stable work root `artifacts/build/current/release-work/mic-fixture`.
The proposed bounded preparation is:

1. Verify the exact NSIS 3.12 archive and distribution against
   `tools/dependencies/nsis-3.12.json` using the existing dependency admission.
   Compile `BootstrapIntegrityFixture.nsi` with that admitted compiler and
   its own x86 Unicode `System.dll`; set `BOOTSTRAP_FIXTURE_OUTPUT` to
   `mic-fixture/fixture-nsis.exe`. This executable does no setup work.
2. In an empty generated-input directory under that same work root, run
   `New-PegasusBootstrapResources.ps1` with product role `cortex`, an explicit
   fixture release string, the fixture NSIS executable as `ManagedVerifier`,
   and `BootstrapIntegrityFixture.nsi` as the inert `InnerInstaller`. The
   generated resource identities bind exactly those bytes.
3. Build `BootstrapIntegrityHost.vcxproj` for Release/x64 with
   `EnableIntegrityFixture=true` and `BootstrapGeneratedDir` set to that
   generated-input directory. Its output is the test-only
   `BootstrapIntegrityHost.exe`, not a release installer. It reuses the real
   `ProtectedStage`, `ResourceFile` and `ChildLaunch` source.

## Automated guest run

Use a fresh, offline Windows Sandbox with no Pegasus registrations. Map the
test files read-only at `C:\Qualification` and an empty results folder at
`C:\Results`. The controller runs as the elevated default guest account.
It creates a random standard user in the guest solely for the medium-integrity
observations and removes that account in cleanup. Never run this controller on
the host or include test files in the installer.

1. Build the host described above and compile `BootstrapGuestObserver.cs`
   as an x64 executable with the 64-bit .NET Framework compiler.
2. Publish `BootstrapHandoffFixture.csproj` as a self-contained Release win-x64
   single file to private scratch. Generate the Cortex managed guard header
   from that verifier and compile the native Win32 guard. Compile
   `BootstrapHandoffFixture.nsi` with `GUARD_DIR` and `FIXTURE_EXE` set to the
   guard folder and private inner output. Generate resources from those exact
   two images with the Cortex role and `handoff-test-1` version. Compile the
   native x64 outer as `handoff.exe`. Use `EnableIncompleteBootstrap=true`
   only for these isolated guard and outer fixture builds.
3. Map the three executables and `Invoke-BootstrapGuestChecks.ps1`. Run the
   script using their independently measured SHA-256 values as `-HostSha256`,
   `-ObserverSha256` and `-HandoffSha256`. Capture the output and exit code.
4. Require both medium observations to match the high-integrity objects and
   deny every modification attempt, including at the debugger load event.
   Require the normal handoff to exit cleanly. For verifier loss require exit
   73, continued refusal of writes to the inert source until the original
   child exits, and successful release afterwards. The interruption case
   intentionally retains a stage. Destroy the guest after the observations.

## Interpreting results

A manual launch without arguments still supports an operator pause. Typing
`PRELOAD-VERIFIED` is only an attestation. Use the automated observer above
for a repeatable check of the pre-load and actual load event. A missing
event handle, timeout, mismatched identity or hash, failed debugger detach
or unsuccessful cleanup invalidates the load check.

The host permits sharing for its pre-load read. The separate observer must
demonstrate the access denials independently. Require `LOADED_MATCH=1`,
`CHILD_EXIT_OK=1` and `CLEANUP_OK=1`. Never replay or kill the child to
satisfy a check. On uncertain child lifetime keep the stage for inspection.
Keep all fixture build outputs outside the distributed package.
