# Windows installer bootstrap contract v1

Status: implementation in progress; not a release or security acceptance. The
native outer and guard have compiled with dummy resources, and pure frame and
synthetic custody fixtures have passed. The complete installer flow is not yet
wired or qualified; the requirements below include work still in progress.

The signed outer native executable is the user entry point. Its PE contains
RCDATA resource 101 (`managed-verifier.exe`), 102 (`inner-installer.exe`) and
103 (`bootstrap-identity.json`). The identity is a closed, versioned record
containing `contract`, integer `version`, `productRole`, `releaseVersion`, and
the ordered `resources` array. Its two records use `id`, `name`, `bytes` and
lowercase `sha256`, with IDs 101 and 102. The packaging generator derives the
record, native length/digest constants, and RC entries from the same inputs.
The native entry checks all three resources against its compiled constants;
the verifier independently reads the actual admitted parent image's resource.

The native source creates a unique stage beneath the Windows ProgramData known
folder, not Windows\Temp. It admits the parent directory's ownership and
delete-child permissions, pins the ancestor chain against replacement, and
creates an administrator/SYSTEM-only stage with an inheritable HIGH
no-write-up mandatory label. It rejects reparse points and creates its fixed
child files without replacement. TEMP, TMP and
DOTNET_BUNDLE_EXTRACT_BASE_DIR are set to the held stage root before managed
startup; profiler, startup-hook and runtime/dependency overrides are excluded
from the constructed child environment. Runtime behavior and actual plugin-leaf
label inheritance remain unverified.

The managed verifier inherits only a limited parent-process handle and an open
stage-directory handle through a STARTUPINFOEX allowlist; an early image-file
handle may also be included. The verifier checks the actual Windows parent,
start time, session, token and elevation, and separately checks the held early
image file, publisher and embedded identity against the admitted signed package.
Reopening an image path or accepting an inherited file handle is custody
evidence; neither independently proves that the file's bytes generated the
running process. The security boundary starts with a user-launched signed
elevated outer and an OS-protected stage; a malicious already-elevated parent is
outside that boundary. No arbitrary process-memory attestation is claimed.

The signed, elevated outer is the trust boundary. Process identity checks and
held file identity checks are separate consistency checks; a supplied or
reopened file handle does not independently prove which bytes were mapped into
the running parent. An already-elevated malicious parent is outside this
boundary. No arbitrary mapped-image or process-memory attestation is claimed.

The intended private NSIS coordinator calls Unicode x86 `PegasusBootstrap.dll`
export `PegasusBootstrap::Admit` first in `.onInit`, with no stack arguments.
The guard consumes exactly one private selector
`/PEGASUS_BOOTSTRAP_PIPE=Pegasus.Installer.Bootstrap.v1.<lowerGuid32>`; the
pipe name is a locator, not authority. It verifies the actual managed parent,
its process generation, elevated SID/session, protected stage and opened parent
file against the compiled managed-payload length and hash. Failure pushes an
empty string or sets NSIS's error flag; the caller must initialize its result,
check both errors and the popped value, and refuse before source reads.

The duplex one-shot handoff uses explicit little-endian fields:

1. **PGSR** is 20 bytes: `PGSR`, version and role (`uint16` each), inner PID
   (`uint32`) and inner creation FILETIME (`int64`). The guard first checks
   the kernel-reported server PID and sends this readiness record.
2. **PGSB** has a 72-byte header: `PGSB`, version and role (`uint16` each),
   total bytes and inner PID (`uint32` each), inner creation FILETIME (`int64`),
   managed PID (`uint32`), managed creation FILETIME (`int64`), 32 raw bytes of
   manifest SHA-256, root character count and zero reserved (`uint16` each).
   Its exact UTF-16LE root tail is 1–240 characters; total length is
   `72 + 2 * characters`. NUL, invalid UTF-16 and extra bytes are refused.
3. **PGSH** has a 16-byte header: `PGSH`, version and zero reserved (`uint16`
   each), count and total bytes (`uint32` each). Its tail is 1–60,000 unique,
   nonzero little-endian `uint64` child-owned handle values; total length is
   exactly `16 + 8 * count` and at most 512 KiB. Values must fit the x86 guard.
4. The verifier closes its pipe after the frames. The guard requires EOF;
   there is no acknowledgement or replay.

The trusted managed verifier is responsible for admitting the signed package,
retaining its actual source handles, and duplicating the complete admitted
cohort plus the **original inherited stage handle** into the exact inner
process before sending the frame. The guard validates disk-object type,
identity, path family and the stage/root directory matches. File identity
alone cannot prove a handle's sharing mode; the exact source handle transfer is
part of the trusted verifier contract. Validated duplicates and the guard's
held ancestor/image handles remain open until the NSIS process exits, including
if its managed parent dies after admission. An incomplete transfer or frame
must refuse before source reads. This behavior is drafted and awaits the real
combined transfer and parent-crash test.

The bounded original public command line is passed as one data argument to the
verifier; it is not proof of authority. The verifier must reject private
selectors in that public data and preserve NSIS's final unquoted `/D=...` when
launching the inner coordinator. Component UI and explicit UAC/trust choice are
to remain unchanged. Outcomes are not automatically retried or replayed. No
installation, signing or trust mutation is authorized by this specification.

## Qualification still required

`tests/BootstrapIntegrityFixture.nsi` is an owned test source, not a production
guard. Its pre-call pause allows a separate medium-token observer to inspect the
actual plugin directory and `System.dll` label, object identity and denied
access requests without writing to either object. The fixture's manually
extracted DLL observation alone does not prove the bytes and label used by any
later NSIS automatic extraction. A release requires an independently reviewed
test that connects the pre-load observation to the actual loaded file, and
verifies cleanup and failure handling. A real strict managed/guard transfer,
parent-crash test, private guard integration, native trust operation and clean
computer installation also remain release gates. No such result is implied by
the dummy compile or pure fixtures.
# Cortex production release hold

The Cortex release and installer producer entry points intentionally refuse
before building, signing, copying, or replacing artifacts. The protected
bootstrap integration and its real protected-load, custody, recovery and
fresh-machine qualification are incomplete. This hold has no override;
fixture-only native build switches do not authorize release. Previously
published and locally held artifacts are not changed by this source guard.

