# Local PAO terminals (source contract v1)

This additive terminal family runs in the existing authenticated signed-in user
execution host. It uses a real Windows ConPTY with PowerShell 7. The source
implementation and isolated tests do not install or activate it in an existing
Cortex installation. Existing finite PAO operations retain their contracts.

## Lifetime and authority

A terminal is one original live shell and its owned Windows job. Its working
directory, environment, variables and functions survive client requests,
disconnect and reconnect while that owner host remains alive. Closing an MCP
adapter or cancelling an output observation does not terminate the shell.

The source provider requires an unelevated interactive user context. Root
arguments, the privileged broker, service/frozen direct execution and System
fallback cannot create or operate a terminal. There is no alternate-user,
administrator, remote, credential-vault or transfer implementation in this
family. No new registration, service or dependency is needed.

A shell working directory is not filesystem confinement. These operations
deliberately submit interactive shell text in the authenticated user's existing
authority. They do not confer the immutable-script, exact-path or collision
guarantees of typed filesystem or finite registered-script operations. Those
existing operations keep their validation and security boundaries.

The PowerShell profile is fixed: no user startup profile, no PSReadLine disk
history, and basic console line input. This is an interactive shell, not
app_start (which discards output) or a sequence of new noninteractive scripts.

Each returned sid binds the owner-host epoch and exact terminal generation.
A different host epoch returns terminal_owner_lost. Reconnect never launches a
replacement shell, restores a prepared environment or resubmits input.
Natural shell exit and explicit close retire the owned process tree.
Host shutdown ends its owned terminals; there is no restart persistence.

New opens and input/control effects require ordinary maintenance admission.
A live terminal remains visible as an active maintenance effect for its whole
native lifetime, without occupying the global mutation scheduler. Reads,
status, history inspection and exact cleanup remain available while fenced.
Unknown selectors remain mutations. The generic reentrant-mutation guard is
unchanged for effects, while the enumerated read-only terminal selectors are
read-only.

## Fixed operations

CLI uses `pao terminal list` without a session selector. Other actions use
`pao terminal ACTION` followed by NAME for connect or SID otherwise.
Additional fields use key=value. send and input receive text through standard
input with --stdin; command text is never an argv argument. send accepts a
single nonsecret line without a trailing newline and adds the shell Return.
input forwards its supplied bytes as UTF-8 without adding Return.

MCP uses the existing single pao tool with terminal_ACTION as its op. Ask pao
help terminal_ACTION for that leaf's fields; no whole catalog is returned in
an ordinary terminal result.

| Operation | Required input | Behavior |
| --- | --- | --- |
| terminal_list | none; optional detail | List the current owner's at most 32 retained generations as sid/name/state. Detail adds cached PID/start only. Includes closed generations until release, even after a name is reused. Never reads output/history or attaches/starts a shell. |
| terminal_connect | name; optional cwd, ws, width, height | Open the fixed PowerShell provider or reattach to the same live named identity. A conflicting live name fails. |
| terminal_status | sid; optional detail, cursor | Read connection/lifetime state. Detail includes exact host epoch/generation, cached PID/start, launch directory, pending input, process cleanup and output metadata. A supplied cursor reports this caller's unread retained bytes without retrieving output. |
| terminal_configure | sid, text | Apply version 1 JSON labels (taskId, purpose, phase, approvalRef) and optional retainReceipts. No environment or command body is accepted in this configuration. |
| terminal_handoff | sid, text; optional cursor | Version 1 JSON toTaskId and optional nonsecret summary. Hold the same generation and return current process/output/input metadata without transcripts. Clear the old approval-reference label. |
| terminal_receipt | sid; exactly one iid or original_rid | Read an opt-in retained metadata receipt, including after Host loss. Never reconstruct or reopen a terminal. Missing/expired means unverified, not unexecuted. |
| terminal_disconnect | sid | Detach the logical local attachment and refuse new input; keep the original shell and buffer. |
| terminal_reconnect | sid | Reattach to that same generation; never submit input or create a shell. |
| terminal_hold | sid | Block new input/control on this exact terminal; returns holdId. Observation, old-RID reconciliation and explicit close remain available. |
| terminal_resume | sid, iid | Release only the hold identified by iid=holdId. A stale resume cannot release a later hold. Never submits or repeats input. |
| terminal_read | sid; optional cursor, max, fmt | Retrieve an absolute byte range from retained RAM without consuming or executing anything. |
| terminal_send | sid, text; optional rid | Remember and submit a NONSECRET single-line command as a new input attempt. |
| terminal_execute | sid, text; optional rid | Track NONSECRET PowerShell code in the existing shell. Query input_status for the explicit completion/exit/output boundary. Multiline code is accepted within the same 4096-byte input bound. |
| terminal_input | sid, text; optional rid | Forward interactive input without retaining its text as a saved command. This is not a protected credential-entry API. |
| terminal_recall | sid | Retrieve the last saved command, including its current attempt metadata. Unremembered input and interrupts do not replace the saved-command pointer. |
| terminal_input_status | sid; optional iid or original_rid | Read the last input's metadata or one exact original attempt. Tracked execute attempts include command outcome and captured-output cursor; free-form attempts remain completion unknown. Explicit missing targets return missing; no history returns empty. The two target selectors are mutually exclusive. |
| terminal_repeat | sid, cid; optional rid | Submit the exact retained command as a NEW intentional attempt in the current prepared session. |
| terminal_resize | sid, width, height | Resize the owned ConPTY. |
| terminal_interrupt | sid; optional rid | Send Ctrl+C to this terminal's input channel. This is a delivery acknowledgement, not command-completion proof. |
| terminal_close | sid | Terminate only the exact owned generation, await confirmed native lifetime/cleanup, then acknowledge closed. A timeout remains incomplete. |
| terminal_release | sid | Forget RAM history for a confirmed inactive generation and reclaim capacity. Active or unconfirmed work cannot be released. |
| terminal_screen | sid | Explicitly report terminal_screen_unsupported. This provider has no terminal-emulator viewport/history projection; a transcript tail is not advertised as a screen. |

Widths are 1..512 cells and heights 1..200; defaults are 100x30. No desktop
window is opened. In a local provider, disconnect means attachment detach,
not a remote network transport operation. Future remote transport controls
must not silently inherit local work-survival guarantees.

## Minimal results and recovery

Terminal CLI (including --json) and MCP return the same requested JSON payload,
apart from MCP's required content wrapper. Terminal output does not add a
routine receipt, input echo, schema/version, hash, catalog or diagnostics.
Explicit read detail adds the original byte-range start/end, byte count and
SHA-256. Its hash covers original output bytes, not JSON or normalized text;
base64 remains the exact-byte representation. Normal reads omit this evidence.
Existing nonterminal formatting is unchanged.

Examples of payload shapes, not actual execution results:

    {"sid":"HOST_EPOCH:GENERATION","state":"connected"}
    {"state":"disconnected"}
    {"cursor":412,"text":"Build succeeded."}
    {"input":"INPUT_ID","delivery":"delivered","cid":"SAVED_COMMAND_ID"}

The example sid/IDs above are placeholders; real handles are opaque exact
values. Use returned cursor values directly. Input delivered means the pipe
write completed; it does not mean the shell ran or completed a command.
Generic ConPTY output or a prompt does not prove a per-command exit code.
For free-form send/input, requested recall/input status therefore reports
completion unknown. Use execute when a command-level outcome is required.

## Tracked commands

Execute uses the same original PowerShell process and working context. Its
fixed helper communicates through an owner-local CurrentUserOnly pipe; the
Host checks the connecting process against the original shell PID. Code is
sent over that channel, not echoed as a large terminal wrapper. The reserved
helper names and variables use Invoke-CortexTrackedCommand and __pao_; do not
overwrite them. Execute is for the original PowerShell command line, not an
interactive nested application or SSH prompt.

Completion requires both an explicit shell control result and the command's
captured output boundary. Pending input becomes submitted, running, draining,
completed or unknown. The completion includes the observed shell result,
exitCode and outputThroughCursor; directoryAtCompletion is an observation at
that boundary, not a claim about the directory after later input. The shell
result uses the last native exit code (reset before each tracked command), or
the final PowerShell success/terminating-error result. It does not validate the
command's intended effects. Background descendants and external effects remain
unverified. Output after that boundary can still come from background work.

An unresolved tracked command blocks new command/input submissions; reads,
status, intentional interrupt and exact close remain available. No prompt text
is used as a completion signal. If the shell exits or the control channel is
lost before the result/boundary is reconciled, completion remains unknown and
no command is replayed. Inspect that original attempt; closing/replacing a lost
generation does not recreate or re-execute it. Repeat of a tracked command is
a new intentional tracked attempt with the existing reRunOf linkage.

Detailed status distinguishes the root shell's observed exit code, owned
Windows-job process count, cleanup progress, output draining and session
settlement. Session settled means that shell exited with a known code, its job
is empty, cleanup completed and draining reported no loss. It is not the
completion state of an arbitrary command inside a still-running shell. A
retention gap is reported separately: successful draining does not mean every
old byte remains in the bounded buffer. Status does not send hidden commands to
discover cwd, environment, foreground work or a remote SSH identity; the launch
directory is labelled separately and current directory remains unverified.

A submission hold survives disconnect/reconnect and repeated connect to the
same generation. It neither cancels pending delivery nor kills work. Resume is
explicit and bound to the current holdId; the hold ID is a coordination token,
not a new authorization grant. These controls retain the same authenticated
ordinary-owner boundary as the terminal itself.

## Labels, held handoff and optional receipts

Configure once per session using a bounded JSON body, for example:

    {"version":1,"taskId":"project-task","purpose":"local build","phase":"review","approvalRef":"review-reference","retainReceipts":true}

Labels are caller-declared coordination metadata, not authenticated task
identity or authorization. Changing an established task label requires an
explicit handoff. Detailed list/status can show labels without command history.
Handoff accepts {"version":1,"toTaskId":"next-task","summary":"Observe before resuming"}.
It sends no chat messages and accesses no external agent thread. The recipient
uses the returned SID and current holdId for observation and deliberate resume.
It stays within the existing authenticated Windows-owner boundary; it creates
no per-agent, cross-user or remote grant. The previous approvalRef is cleared;
existing receipts preserve the labels associated with their original attempts.

Receipt retention is disabled by default. Enabling it creates a private
terminal-receipts directory under the existing ordinary execution state.
Receipts retain immutable attempt/session identity, request fingerprint for
remembered nonsecret commands, operation/repeat linkage, submission/outcome
timestamps, shell/host identity and labels. They contain no command body, raw
input, transcript, environment or credential. Unremembered input has no stored
request fingerprint. Admission persists the initial metadata before submitting
input; an initial storage failure refuses submission. A later update failure
is exposed as receiptIssue without inventing a different execution outcome.
An admission/preparation failure before any input write reserves the original
attempt and reports not_submitted/not_started. Recovery of that same RID never
turns it into fresh execution after storage recovers. This differs from an
uncertain pipe write after submission, which remains unknown. An intentional
new attempt always needs a new request identity.

Retention is capped at 1024 records with seven-day visibility. Expired owned
metadata is reclaimed when admitting a new receipt, including abandoned atomic
write temporaries. There is no background cleanup service or raw-output disk
retention. A full unexpired store refuses further retained admissions rather
than silently losing identities. Disabling retention affects future attempts;
it does not erase earlier metadata.

After Host restart, completed stored outcomes remain readable, while incomplete
snapshots are unknown. A stored running snapshot is never current liveness
proof. Old live SIDs still return terminal_owner_lost; receipt reads create no
shell and retain no old output. Missing/expired metadata never makes retry safe.
Metadata reads and receipt lookup do not execute, renew expiry or rewrite state.

Detailed status also exposes observed session age, input/read/reconnect/handoff
counts and exact duplicate deliveries prevented. These are local counters, not
claims about authentication repetitions avoided or measured token savings.

Clients establish a RID before sending terminal requests, including before
the first named-pipe frame. An exact repeated delivery RID returns the
original attempt; different payload bytes under that RID fail. A transport
failure after submission exposes unknown delivery and original_rid when
needed. Query terminal_input_status with that original_rid even if the reply
containing iid/cid was lost or subsequent input has occurred. Reconciliation
also works after disconnect/close and never reopens or executes the session.

Input delivery runs independently of output draining. At most one write is
pending per terminal. The caller observes it for at most two seconds;
observation timeout/cancellation leaves the original host-owned write
tracked, never cancels or resends an uncertain suffix. Inspect the original
attempt. Delivery errors remain unknown rather than invented as not-sent or
completed. A new input cannot pass a pending write.

RecallLast and RunAgain are separate. terminal_recall only reads.
terminal_repeat takes the saved cid, not regenerated command text. It
allocates a new input attempt and RID, links reRunOf to the previous attempt
and preserves earlier delivery records. Files referenced by an interactive
command are read in their current state; no old file is restored. A deliberate
new attempt is not reconciliation of an uncertain old one.

## Bounded memory and bytes

There are at most eight active and 32 retained generations per owner host.
Each has a 1 MiB output ring, at most 64 saved nonsecret commands and 256
delivery attempts. Capacity errors are explicit. Close and release inactive
generations to reclaim session capacity. Use `terminal_list` after reconnecting
or losing a client-side SID to discover actual current-owner generations; the
returned SID still has to be used for exact close/release. This list is owner
local and host-lifetime only, not a persisted inventory restored after reboot.
Saved-command/attempt capacity does
not silently discard RID identities and then execute an old retry as new.

No raw terminal stream, command history, interactive input or terminal response
is written to the generic job database, its recovery queue, continuity
records or disk logs by these operations. The terminal route bypasses durable
Claim/Finish/SqliteJobStore entirely. Input text is carried in the existing
nonserialized Body. The bounded RAM buffer lasts only for this owner host.
Do not put secrets in remembered commands. Unremembered input does not promise
that an arbitrary program will not echo it; credential handling is outside
this phase.

The opt-in receipt store above is separate from this raw-content prohibition
and from the generic job database. Its body-free metadata does not make shells,
commands, raw output or prepared environments survive a restart.

Cursors count original application-output bytes, excluding the tracked helper's
internal boundary marker. max is 4..65536 (default 4096) bytes of
retained output. fmt=text returns UTF-8 text and does not split a trailing
scalar while more output may arrive. At EOF an incomplete scalar advances
with explicit encodingLoss rather than leaving a stuck cursor. Invalid
UTF-8 similarly reports encodingLoss; fmt=base64 retrieves exact retained
bytes. After eviction, gap and earliest are explicit; reads cannot recover
discarded bytes. more and ended are included when material. The stream can
contain VT control sequences; there is no claimed rendered-screen parser.

## Implementation and qualification

Production ownership is in Engine/LocalTerminalManager.cs,
ConPtyTerminalProcess.cs, TerminalOutputBuffer.cs and
AgentOpsEngine.Terminals.cs, with narrow protocol, dispatch, maintenance and
CLI/MCP integration. The real ConPTY child is suspended until exact Windows
job ownership is established. Explicit null standard handles prevent a
redirected parent's handles from escaping the pseudoconsole. Input and output
are serviced separately; output remains drained during ClosePseudoConsole.
PID/start are cached before process-handle disposal, and close awaits the
same lifetime task used by ownership and release.

Microsoft's ConPTY lifecycle documentation and its maintainer discussion of
redirected parent handles informed these boundaries:

- https://learn.microsoft.com/en-us/windows/console/creating-a-pseudoconsole-session
- https://github.com/microsoft/terminal/discussions/15814

The focused console driver is tests/Pegasus.AgentOps.Terminal.Tests. It uses
only isolated source/test roots and emits sanitized fixture facts, not
terminal transcripts. It separates deterministic buffer/contract checks,
a real local named-pipe lost-reply fixture, CLI/MCP projection checks, real
ConPTY prepared state/rerun/cleanup checks and owner-host disposal. Qualified
reports and original failed fixtures are retained under the task-owned
artifacts/validation/pterm-81be leaf. These are source-runtime facts, not an
installed rollout, provider benchmark, remote test or elevated-session test.
