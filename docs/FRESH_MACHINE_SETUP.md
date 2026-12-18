# Fresh-machine deployment and diagnosis

Use a complete signed Windows x64 distribution. Keep its installer EXE, `product`
directory, public verification material and selected data sidecars together after
extracting the archive. A source ZIP, or a coordinator EXE copied by itself, is
not an installable product. End users need no developer SDK or signing keys.

The completion selectors described here are included in the signed
`2.2026.11.28.22.54.A` distribution. The earlier
`2.2026.11.22.03.54.A` EXEs use the existing manual workflow in
[MCP connection setup](MCP_CONNECTION_SETUP.md). Source/fixture checks do not
establish a successful installation on a clean PC.

## Choose the components

| Component | Purpose | Selection |
|---|---|---|
| Core installation | Signed application roles, tools and selected external data location | Required |
| Ordinary User Host | Continuity and user-context execution in the signed-in session | Start deliberately after core installation |
| Execution service | Protected System operations | Optional; separate elevated installation |
| Local MCP HTTPS and CA | Streamable HTTP endpoint trusted by local Windows clients | Explicit native completion or Settings setup |
| MCP connection | A unique user-vault credential and remembered approval | Explicit ordinary-access approval; Full control stays off |
| Codex registration and guidance | Exact local header-helper configuration and packaged tool instructions | Selected client integration; Codex/ChatGPT must be closed for these changes |

The ordinary User Host does not require the privileged service. Installing that
service creates a LocalSystem service with manual startup and leaves it stopped.
An existing startup policy, including Disabled, is preserved. A stopped service
after installation is therefore not itself a failure. Start it deliberately
through the supported service controls when System work is needed.

## Native completion from the supplied executables

First install the complete product through `PegasusCortexInstaller.exe`, or use
the signed package's `installer\PegasusCortex.Setup.exe install-package` command.
Finish active work and exit an existing Cortex normally before an update. The
installer does not kill another generation to obtain a maintenance window.

After core installation, while Codex and ChatGPT are closed, select native
completion. Substitute your actual extracted product directory and registered
installation root:

```powershell
& 'D:\CortexDownload\product\installer\PegasusCortex.Setup.exe' `
  start-user-session --install-root 'C:\Program Files\Pegasus\Cortex' `
  --complete-setup --package-root 'D:\CortexDownload\product'
```

Use `--codex-home <absolute-folder>` only for a deliberately selected alternate
Codex home. The new Host runs as the installation owner's ordinary Windows user,
even when the admitted Setup caller is elevated. It refuses an existing Host for
this mode; use its Settings instead, or deliberately exit it before starting
completion. It never stops or replaces that existing Host automatically.

Completion validates the signed source package against the installed release and
owner before certificate or credential creation. It then:

1. Uses the existing certificate workflow with Application ownership and loopback
   defaults. It creates/selects target-machine TLS material and uses the fixed
   Windows approval helper to trust the public CA in the Windows LocalMachine
   Root store. Read and approve the normal Windows prompts.
2. Creates a connection credential in the current user's Windows vault and
   retains its exact public request before asking for ordinary-access approval.
   Full control is a separate later choice.
3. Calls the native Codex feature writers for registration and guidance. The
   registration includes the installed local header helper and this connection's
   public ID. It preserves unrelated configuration and refuses a conflicting
   Cortex helper rather than replacing another connection silently.
4. Starts the normal HTTPS endpoint and checks an authenticated `cortex_status`
   using that exact approved connection and normal Windows TLS trust.

`ready_for_listener_start` is a preparation result. Only the later authenticated
check establishes completion. A startup process receipt alone does not establish
MCP readiness. Open Codex afterwards and verify its own connection; the native
check does not prove that Codex has reloaded its configuration.

Cancellation, a refused approval or an uncertain helper outcome retains earlier
completed steps and the exact public connection identity. Do not create another
credential, replay a mutation or remove an uncertain request to manufacture a
clean result. Review the native progress indication and Connections & access.

## Explicit service installation

The current NSIS wizard does not include a service section. Use Cortex's native
service controls, or run the fixed Setup action from a deliberately elevated
PowerShell session after the core installation:

```powershell
& 'D:\CortexDownload\product\installer\PegasusCortex.Setup.exe' `
  install-execution-service --install-root 'C:\Program Files\Pegasus\Cortex'
```

The updated action retains the setup stage, original exception type and numeric
Windows error code in its structured setup diagnostics. Keep the first failed
report. Do not repeatedly run installation, enable an unrelated service or change
its account in response to a generic exit code. The exact stage and Windows code
are needed to distinguish package admission, state protection, SCM creation and
post-install reporting failures.

## Scripted plan and bounded diagnostics

The repository's `tools\Invoke-PegasusCortexInstallDiagnostic.ps1` invokes the
same fixed native operations. It is an installation action unless `-PlanOnly` is
selected. Start with a plan using a new report filename:

```powershell
& .\tools\Invoke-PegasusCortexInstallDiagnostic.ps1 `
  -PackageRoot 'D:\CortexDownload\product' `
  -InstallRoot 'C:\Program Files\Pegasus\Cortex' `
  -ReportPath 'D:\CortexDownload\setup-plan.json' `
  -InstallExecutionService -CompleteSetup -PlanOnly
```

For an actual selected installation, omit `-PlanOnly`, use another new report
filename, and use the required ordinary Windows elevation for machine actions.
Omit `-InstallExecutionService` when System execution is not needed. The wrapper
never elevates itself, installs trust on its own or starts an alternate shell.

The wrapper stops at the first nonzero native result and does not retry. Its
report contains the exact argument plan, bounded stdout/stderr and observed child
exit results. An existing report is refused. Its `complete` field means all
selected native invocations exited zero; `mcpCompletion=inspect_native_completion`
means the later Host progress and authenticated check must still be inspected.

For manual feature-only selection, `-CodexRegister` and `-CodexGuidance` remain
separate native actions. URL-only registration does not create a credential or
grant. `-CompleteSetup` already selects authenticated registration and guidance,
so combining it with those individual switches is refused before any execution.

## Trust, privacy and tool readiness

Public publisher certificates verify the signed distribution. They are separate
from the local MCP CA and server certificate. Do not transfer developer signing
keys, TLS private keys, certificate-store handles, connection vault credentials,
personal databases or another user's configuration to a new computer.

MCP configuration contains a public connection selector and a local helper
command, not a bearer token. Credential headers must go only to the requesting
local client; do not run the header helper through captured PAO output, paste its
output into diagnostics or store it in guidance.

Install the registered PowerShell 7 x64 MSI separately for persistent terminals
and registered PowerShell tools. Deliberately restart the ordinary Host after
adding it. Built-in filesystem operations, registered tools and privileged
System execution have different readiness requirements. PAO help examples are
argument templates: replace paths, registrations and owned-session handles with
real admitted values. See [Windows service operations](PAO_WINDOWS_SERVICES.md)
and [persistent terminals](PAO_LOCAL_TERMINALS.md).

## Verification boundary for this source change

The affected Setup, AgentOps and Dashboard projects compile successfully. Focused
checks passed for service-failure diagnostics, fixed startup and registration,
all 182 advertised PAO operation descriptions/examples, ten controlled wrapper
tests, and 140 deterministic coordinator/fake-HTTP assertions. Initial failing
checks and their source corrections remain recorded in the local validation
packets; they were not relabeled as passes.

These checks did not install a service, import a certificate, approve a real
connection, write a live client configuration or deploy to a clean PC. The
reported new-PC service failure still needs its actual Windows error and package
version for diagnosis. Exercising the full selected workflow on a clean PC
remains a separate deployment check.
