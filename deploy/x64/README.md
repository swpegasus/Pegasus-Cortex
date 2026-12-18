# Pegasus Cortex unified Windows x64 release

Pegasus Cortex Prod Alpha is one signed Windows product with independently
selected immutable-program and mutable-state roots. The current source defaults are:

```text
C:\Program Files\Pegasus\Cortex\
  PegasusCortex.exe
  bin\pao.exe
  bin\semantics\...
  bin\host\...
  bin\service\...
  bin\ui\...
  installer\...
  tools\nsis\3.12\...
  manifests\...
C:\ProgramData\Pegasus\Cortex\
  install\...
  service\...
  users\<owner-SID>\config\...
  users\<owner-SID>\execution\...
  users\<owner-SID>\logs\...
  users\<owner-SID>\receipts\...
  users\<owner-SID>\tray\...
  users\<owner-SID>\cortex\data\cortex-v2.db
  users\<owner-SID>\cortex\backups\...
```

The stable launcher and role-specific binaries beneath `bin` are common machine
read/execute content. Every mutable directory uses the data root, with separate
ACL domains for installer metadata, privileged service state, and SID-private
user state. The 64-bit `HKLM\Software\Pegasus\Cortex` key persists canonical
`REG_SZ` values `InstallLocation` and `DataLocation`. Legacy installations with
no `DataLocation` retain the exact `<InstallRoot>\state` data root. An invalid
or unavailable registered location fails closed; ProgramData is a fresh-install
default, not a runtime fallback to a new empty database.

The shared NSIS Modern UI 2 wizard requests administrator elevation and uses a
traditional Welcome, notices, Recommended/Custom, relevant components and
locations, Ready summary, progress/details, and Finish workflow. Upgrade and
repair stop only owned product components when required; no generic Codex-close
warning appears for unselected integrations. After verified replacement the
backend registers automatic service/user-logon startup and verifies SCM state.
The elevated installer does not launch or gate success on an interactive host.
The user-logon Run value targets the stable GUI host under `bin\host` directly;
the root console-capable launcher remains available for Start Menu, CLI, and MCP
roles without becoming a resident terminal process.
The installer creates exactly one Start Menu entry named `Pegasus Cortex`;
configuration and service notifications are available from its
notification-area menu.
The reusable definition and instructions ship in
`tools/windows-installer/templates`; other products use the same generator.

No program rollback versions are intentionally retained. Current binaries use
stable root and `bin` paths. The post-startup `prune-program-versions` operation
removes admitted obsolete legacy versioned files using exact inventory evidence;
all mutable state/databases remain. Changed or unrecognized content is reported
rather than treated as disposable. Database backups are independent of program
replacement. Normal install never copies, seeds or migrates an existing DB.

This describes the source target, not an installed-machine acceptance result.
No live installation or database relocation was performed for this update.

The product contains the Cortex semantic MCP server, the signed-in user
host/tray, one LocalSystem execution service, transient execution and UI
helpers, and the stable `pao.exe` typed CLI. The host and service communicate
only through bounded authenticated local named pipes. The tray is the shared
human-facing status surface, but it is not an execution gate: ordinary user
operations use the user host, while root/System operations use the service.
The product creates no network listener and no firewall rule.

## Signed product layout

A release has exactly two admitted package roots:

```text
artifacts\release\
  unified\
    package-manifest.json
    package-manifest.p7s
    trust\                         # public certificates only
    PegasusCortex.exe
    bin\pao.exe
    bin\semantics\...
    bin\host\...
    bin\service\...
    bin\ui\...
    installer\PegasusCortex.Setup.exe
    state\                         # declared lifecycle paths, not package payload
  installer\
    PegasusCortexInstaller.exe     # small InstallShield-style NSIS coordinator
    product\                       # adjacent uncompressed signed product package
    installer-contract.v7.json
    package-manifest.json
    package-manifest.p7s
    trust\                         # public certificates only
```

The unified product catalog exposes exactly eight roles: `mcp`, `host`,
`service`, `pao`, `process-host`, `ui-host`, `launcher`, and `setup`. Each role
records its executable's actual component version independently of the signed
bundle release. Role versions do not need to match each other or the bundle;
signed role/path admission and the declared protocol/schema contracts determine
compatibility. Contract skew fails with bounded `contract_mismatch` details
instead of silently selecting another module. New catalogs also describe the
selected modules with independent module versions, exact role ownership,
provided/required contract tokens, and `none` or `preserve` state policy. Old
catalogs without that additive inventory remain valid upgrade sources. The
default local composition selects `storage.sqlite` because the current local
semantic runtime still depends directly on SQLite; it is an active required
module, while PostgreSQL and future storage providers remain optional add-on
candidates until the runtime has a validated provider-loader boundary. The
catalog already separates the data-only `knowledge.shared` and
`guidance.codex` boundaries, but this checkpoint does not claim separate
physical module archives or cross-module transactional installation. The
package also contains the
admitted NSIS 3.12 compiler and license, the two bounded managed
Codex guidance fragments, and the modular 77-record portable `knowledge.shared`
starter corpus. Project history, user preferences, messages, local databases,
machine receipts, and personal namespaces are never included in the starter
corpus.

The 77-record corpus is the current source composition. The installed signed
release still contains 76 records until an authorized rebuild/adoption. Cerebral
guides revision 5 is a data-only update, not live workflow or recipe registration.

## Build and signing

Use the SDK selected by `global.json`. Restore is lock-file based. A Prod Alpha
signing identity is held in `CurrentUser\My` under the exact subjects
`Pegasus Local Development Root CA` and `Pegasus Software Signing Prod Alpha`.
Keys should be non-exportable. Never copy a PFX, private key, PIN, password, or
signing secret into source, build output, logs, or packages.

Create the identity once, or select an existing exact identity:

```powershell
.\tools\signing\New-PegasusProdAlphaSigningIdentity.ps1

.\tools\signing\New-PegasusProdAlphaSigningIdentity.ps1 `
  -ExistingRootThumbprint '<root thumbprint>' `
  -ExistingPublisherThumbprint '<publisher thumbprint>'
```

The release order is fixed:

1. Publish all product roles.
2. Export only the public trust bundle.
3. Authenticode-sign every shipped PE and executable PowerShell payload.
4. Generate the canonical manifest over the signed bytes.
5. Sign the exact manifest with detached CMS.
6. Verify the detached signature first, then the complete inventory, lengths,
   hashes, roles, versions, signer chain, and trust bundle.
7. Build and sign the outer NSIS installer using the admitted compiler.

Build the unified product and then its full GUI installer:

`tools\Build-PegasusCortexRelease.ps1` is the single entrypoint for the two
builders and one focused release verification pass. Supply the exact root and
publisher thumbprints. It reuses the same outputs and does not install them.
The lower-level commands remain available for a targeted rebuild:

```powershell
$rootThumbprint = '<exact root thumbprint>'
$publisherThumbprint = '<exact publisher thumbprint>'

.\tools\New-PegasusCortexUnifiedProduct.ps1 `
  -RootThumbprint $rootThumbprint `
  -PublisherThumbprint $publisherThumbprint

.\tools\New-PegasusCortexNsisInstaller.ps1 `
  -RootThumbprint $rootThumbprint `
  -PublisherThumbprint $publisherThumbprint
```

Both builders replace their generated contents in the same output directories:
`artifacts\release\unified` and `artifacts\release\installer`. Versions remain
in the signed manifests, not in additional output folder names. Development
rebuilds can reuse the current release coordinate. Both builders serialize on
one build lock, reuse `artifacts\build\current`, and clear that scratch directory
when finished. No automatic baselines, archives, quarantines, or backup packages
are created. Output replacement rejects reparse points and stops on locked files.

## Install, update, and repair

Run the full installer from the release's `installer` directory:

```powershell
.\PegasusCortexInstaller.exe
```

The required component elevates, extracts the embedded unified package to a
private temporary directory, verifies its pinned detached signature and exact
contents, and invokes the packaged setup. Close Codex completely before running
install, upgrade, or repair; setup enforces this before stopping the Cortex
service or replacing program files. A fresh install selects empty
dedicated program and data folders, defaulting to `%ProgramFiles%\Pegasus\Cortex`
and `%ProgramData%\Pegasus\Cortex` respectively. Upgrade/repair reads the
registered locations, labels the required component with the detected mode,
and locks the existing locations. A missing legacy `DataLocation` resolves to
the exact registered program root's `state` directory. Retained data bindings
also remain locked on reinstall; setup does not relocate or adopt their
contents. Downgrades and arbitrary populated fresh-install roots are blocked.
Older Cortex installations without the newer location binding are admitted
only when their protected registration receipt, fixed Add/Remove Programs
entry, and existing legacy versioned product paths establish the same
installation. A stable-layout catalog can be repaired forward from an older
registered execution version; the legacy `state` data location remains
unchanged.

NSIS streams the setup adapter's bounded one-line stages and compact final
receipt into its visible details pane. Normal progress omits the internal RID;
diagnostics retain it in a persistent
`state\install\logs\setup-<rid>.log` and failure receipt once an admitted
install-state boundary is available. Upgrade/repair begins persistence before
lifecycle interruption. The installer maps adapter launch failure to code `8`
without parsing its output. The backend owns bounded waits; NSIS adds no
inactivity timeout and does not open a separate blank setup console. The setup
rejects reparse or escaped paths,
preflights space, provisions the declared program/data ACL layout, drains only admitted
Cortex processes, verifies and atomically replaces each immutable file,
and registers the unified service, supervised user host/tray, exact
product-local `pao.exe` PATH entry, and both location bindings.

Four independent routines control Codex integration: install/repair or remove
for registration and guidance. All start inactive. The wizard runs no hidden
setup/state probe before showing its choices, and an unselected routine performs
no target inspection, extraction, or mutation:

- **Register Cortex in Codex:** atomically configures one general
  `mcp_servers.pegasus_cortex` STDIO route to the stable installed executable.
  It disables only the exact previous `pegasus-cortex-client@pegasus-suite`
  plugin connection, preserving plugin files and unrelated configuration.
- **Use Cortex guidance in Codex:** atomically applies only the managed Cortex
  and PAO blocks to the selected global `AGENTS.md`, preserving unrelated text.
  The Cortex block stays compact and points agents to live MCP instructions,
  compact search, and selected exact reads. Setup does not access Codex memories.

The completion page also offers an unchecked **View included programming
guidance** action. It opens the signed, 1.2 KiB packaged overview at
`docs\STARTER_PROGRAMMING_TENETS.txt`. The overview explains how agents search
the 77-record `knowledge.shared` starter corpus; it neither injects the corpus
into context nor changes an existing database.

Neither option is required for installing or running Cortex, PAO, or Cerebral.
With both off, setup does not resolve or modify Codex configuration/guidance;
existing integrations are not removed. Cortex remains a standalone MCP-capable
product, callable as `PegasusCortex.exe stdio`. The default selected Codex home
is `CODEX_HOME` when present, otherwise the installing user's `.codex` directory.
No Codex executable or account login is required by these installer actions.

For a nonstandard Codex home, pass the exact global guidance target:

```powershell
.\PegasusCortexInstaller.exe '/CODEXREGISTER=1' '/CODEXGUIDANCE=1' `
  '/CODEXHOME=D:\Exact\CodexHome'
```

Each selection accepts exactly `0` or `1`. Value `1` chooses the independent
install/repair routine. On an installed product, value `0` chooses the matching
removal routine; otherwise it is no action. `/CODEXAGENTS=<absolute-AGENTS.md>`
overrides only the guidance target and does not enable either routine.
The ordinary NSIS `/S` mode supports explicitly selected unattended upgrades.
Windows elevation is still required; it does not bypass UAC or trust consent.
Restart Codex after replacing its active connection so the new tool schema and
managed guidance are loaded.

### Cerebral prerequisite

Cerebral remains independently installed and updated. Its installer may check
the 64-bit location binding and bounded `state/install/active.v1.json` catalog
before changing its own files. The first release with User application-lifetime
operations is `1.2026.09.13.18.40.A`; check the relevant execution component
versions as well as the catalog release, since components can differ.
Catalog compatibility is not a substitute for signed package admission.
The local `pao --json help app_start` operation can check the client contract
without contacting the tray/service. A prerequisite check must not open Cortex
databases, require Codex integration, or treat tray availability as installation.

Install, repair, and update build forward in the same installation root. An
equal release is idempotent. The active catalog changes only after file
admission; the complete admitted `state` tree is preserved. No product rollback
copies are created. A later failure leaves completed verified replacements in
place, reports `repair-required`, and is resolved by rerunning the corrected
package. A bounded administrator-owned `state\install\locations.v1.json`
receipt retains both chosen roots for retry even before first activation;
this setup-only receipt is not a runtime alternative to the registry binding.
A locked file, digest mismatch, unsafe ACL, wrong signer, wrong
role/version, service-start failure, or tampered package still fails with a
bounded stage and diagnostic log. Atomic file replacement and cleanup of failed
registration or explicit trust changes remain security boundaries, not retained
product backup copies.

Normal installation, repair, and upgrade never open, copy, replace, seed, or
migrate Cortex or legacy database files. Setup creates directories, applies
ACLs, and installs admitted program content only. Runtime owns database
initialization, schema evolution, and explicit data operations; legacy source
databases remain untouched. There is no silent dual-store fallback or implicit
data relocation.

The installer displays Prod Alpha machine trust as a separate optional
component. Ordinary install/repair does not silently broaden trust. The trust
operation validates the pinned root and publisher leaf, exact subjects,
validity, Code Signing EKU, and chain before touching `LocalMachine\Root` or
`LocalMachine\TrustedPublisher`. It is idempotent and reference-counted,
preserves preexisting matching trust, and removes only trust installed by
Pegasus after no installed component still depends on it.
Explicitly selected trust remains installed if product setup later fails;
rerun the corrected package to repair. Trust operations themselves still undo
incomplete certificate additions. Shared ownership is recorded in the 64-bit
HKLM Pegasus trust key so separate products cannot remove each other's trust.

Successful installation writes the normal 64-bit Windows Add/Remove Programs
entry, a signed `Uninstall.exe`, one all-users Start Menu shortcut named
`Pegasus Cortex`, and a
validated `state\install\uninstall.v1.dat` inventory. Uninstall uses that exact
file/length/SHA-256 list to remove admitted immutable files; it preserves
changed files rather than deleting them blindly. Uninstall retains every
semantic database, mutable state, and the `InstallLocation`/`DataLocation`
association. Trust removal remains a separate optional component. The expert
`remove-all-state` adapter remains confined to the install root and never
removes a separately configured data root or legacy source database, but the
ordinary Windows uninstaller does not expose it.

## Non-mutating release acceptance

These checks do not install the product or change machine trust:

```powershell
.\tests\PegasusCortex.Deployment.Tests\Test-DeploymentPlan.ps1
.\tests\PegasusCortex.Deployment.Tests\Test-ProdAlphaSigning.ps1

dotnet run `
  --project '.\tests\PegasusCortex.Setup.Tests\PegasusCortex.Setup.Tests.csproj' `
  -c Release
```

The deployment check verifies both detached signatures, exact inventories, one
signing identity, the v6 section-isolated installer contract, all eight catalog roles,
the self-contained .NET 10 x64 shape, the shared starter corpus, managed
guidance, and read-only admission through the packaged setup executable. The
signing test covers unsigned, tampered, re-signed, wrong-signer, untrusted-root,
invalid-validity, wrong-EKU, wrong-role/version, trust-bundle, private-key, and
trust ownership/reference-count failures. Setup tests use isolated fixtures to
exercise destination admission, data-location preservation, ACL planning,
service recovery policy, managed-guidance idempotency, lifecycle drain,
program-only install/update, locked-file recovery, and digest-failure handling.
Running a named check is separate from reporting its result; these instructions
do not establish live installation or database-migration evidence.

The built-in read-only setup checks are also available directly:

```powershell
$release = '<release>'
$product = '.\artifacts\release\unified'
& "$product\installer\PegasusCortex.Setup.exe" verify-package $product
& "$product\installer\PegasusCortex.Setup.exe" validate-catalog `
  "$product\manifests\releases\$release\product-catalog.v1.json"
```

## Runtime diagnostics and data behavior

The ordinary PowerShell adapter follows the machine-registered PowerShell
installation automatically. Its bootstrap-owned definition is not an immutable
binary pin: routine updates at the installed path do not require hash approval.
Exact path/reparse checks and admitted-script protection remain in force; custom
tool pins and signed product/package admission are unchanged. This does not add
a background updater, periodic review job, or Git dependency.

After an authorized installation:

```powershell
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$cortex = Join-Path $programFiles 'Pegasus\Cortex\PegasusCortex.exe'
& $cortex warmup
& $cortex version
& $cortex status
& $cortex doctor
& $cortex backup
& $cortex migrate-knowledge-spaces
& $cortex seed-defaults
& $cortex import-behavior-pack --pack-root 'C:\staging\portable-pack' --namespace knowledge.shared
```

The central database is
`<DataRoot>\users\<owner-SID>\cortex\data\cortex-v2.db`. Online backups are written
under `<DataRoot>\users\<owner-SID>\cortex\backups` and contain the consistent
database snapshot plus its manifest; Cortex does not copy live SQLite/WAL
files directly.

On an empty store, startup seeds all 77 starter records atomically into the
single `knowledge.shared` geometric space. A nonempty store is left unchanged.
`seed-defaults` is the explicit corpus reconciliation operation. The
`import-behavior-pack` shape is the stable single-module operation; it accepts
one absolute v2 pack directory and the exact `knowledge.shared` namespace, but
never a database path. Missing records are created, exact records are unchanged,
and a higher `packRevision` can replace only an older record owned by that same
pack. Foreign, locally edited, ambiguous, or same-revision conflicts reject the
whole batch atomically. `knowledge.user` and every `project.*` namespace remain
local and are never portable package targets.

`migrate-knowledge-spaces` is the explicit one-hop data conversion. It creates
the normal online backup, copies active `shared.general` and
`shared.programming` heads to `knowledge.shared`, copies `user.preferences` to
`knowledge.user`, and archives the legacy heads. It does not enumerate or
modify `project.*` records.

The signed-in host records bounded tray-restart diagnostics in
`state\users\<owner-SID>\logs\execution-host.log` with one rotated predecessor.
Entries contain UTC time, event, exception type, and HRESULT only; they do not
capture requests, command output, paths, environment values, or UI text.
Service lifecycle failures remain available through Windows service and
application event logs.
