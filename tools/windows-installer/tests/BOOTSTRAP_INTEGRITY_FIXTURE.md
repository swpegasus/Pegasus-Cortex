# Installer temporary-file integrity fixture

This is an isolated review fixture. Compiling the fixture and running the
frame tests alone do not establish a successful protected load.
It performs no product installation, registry, certificate, service, network,
or machine-configuration operation. It does not exercise the signed package
admission, private installer guard, or transferred-handle crash behavior.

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

The live test is pending. The Setup test project still needs the independent
medium-integrity observer described below. Do not release the barrier without
the matching pre-load receipt. A queued non-interactive run cannot supply the
operator's confirmation.

Once the observer is available and the elevated test has been reviewed and
authorized, run the fixture host with no arguments. It creates its own protected stage, prints
`PRELOAD_PATH` and a volume ID, file ID and SHA-256, and attaches a debugger
only to its own fixture child. Before the plugin call, run
`PegasusCortex.Setup.Tests.dll --bootstrap-mic-observe <plugin-directory>`
as the actual separate medium-integrity signed-in user. Use the directory
containing the printed `System.dll`, not the DLL path itself. Retain its PASS
receipt and compare the observed file identity with the host's pre-load ID.
Only after that check, enter `PRELOAD-VERIFIED` in the host console within
60 seconds; the input is not echoed. The operator's entry is an attestation,
so an absent or mismatched saved receipt makes the test inconclusive even if
the host succeeds. The host then releases the fixture's pre-load barrier.
Repeat the read-only medium observation after `LOADED_MATCH=1`, while the
fixture's plugin call is still sleeping. The observer only attempts opens; it
does not write or delete.

The host must show matching actual debugger load-event file ID, final path and
SHA-256, `LOADED_MATCH=1`, `CHILD_EXIT_OK=1`, and `CLEANUP_OK=1`. Both medium
observations must independently report HIGH no-write-up labels and denial of
the specified modification accesses. Retain the bounded receipts, compiler and
fixture hashes, token levels, and cleanup result. A missing load-event file
handle, missed observation window, error, or unmatched ID/hash is inconclusive
or a failure, never a pass. A failure to detach the debugger invalidates the
live observation window even if event draining permits safe child exit. The
preload file handle shares read/write/delete and
is closed before the automatic plugin extraction, so the observation does not
artificially deny replacement. The debugger pauses its own child briefly to
observe the actual loader event; this is a test mechanism only.

The host does not kill or replay its child. It waits for natural exit, releases
the two fixture resource handles, and cleans only its own newly created stage.
On uncertain child lifetime it retains the stage rather than treating cleanup
as complete. Any retained stage is reported for separately reviewed cleanup;
do not delete unrelated files or prior stages. Build artifacts remain in the
single fixture work root and must not be included in a product distribution.
