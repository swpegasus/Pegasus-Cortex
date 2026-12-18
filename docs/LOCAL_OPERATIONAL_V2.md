# Pegasus Cortex local operational V2

## Purpose

V2 combines the original file Cortex's visible, portable behavioral context
with a bounded transactional local database. It is designed for agents to use
at task start, on demand, and at meaningful closeout without loading an
ever-growing notebook into every prompt.

## Architecture

The optional personal layer is controlled by the signed-in session's tray.
It gates `knowledge.user`, not the core store lifetime. If the tray/profile is
unavailable, shared/project/task operations continue; mixed start/search omits
the personal namespace and reports actual effective namespaces plus bounded
profile status. Direct personal operations report `personal_profile_not_loaded`.
Load/Unload changes availability without moving or replacing database files.
Profile generation protects personal cursors and in-flight read results; writes
already admitted complete normally against the same store. No database identity,
SID folder, installer path, or privileged execution policy changes in this slice.
Clients attach only: an initial missing profile pipe does not launch the host
or retry startup. `profile_pipe_unavailable` or `ui_unavailable` describes host
availability, which may be deliberately OFF or in maintenance. It is
never evidence that profile data is missing and never authorizes database
generation, copying, or remapping. Structured status makes this explicit with
`indicatesMissingData=false`, `remapRequired=false`, and `retryable`.
Retryability is not permission to wake Cortex. Wait for explicit user startup
or another relevant availability change; do not poll or clear maintenance.

```text
Compatible MCP client, including Codex
  -> configured shared HTTPS endpoint (loopback by default)
      -> selected existing Application or Service listener owner
          -> admitted ordinary owner Host and bounded dispatcher
              -> provider-neutral V2 application
                  -> owner-private cortex-v2.db

<DataRoot>/install/active.v1.json
                               -> admitted machine product/component selection
HKLM64/Software/Pegasus/Cortex/{InstallLocation,DataLocation}
                               -> immutable program and complete mutable-state bindings
<DataRoot>/users/<owner-SID>/cortex/data/cortex-v2.db
                               -> SID-private semantic authority
<DataRoot>/users/<owner-SID>/config/offline-projects.json
                               -> explicit root + stable-task bindings
project/.cortex/project.json  -> optional shared namespace metadata
project/.cortex/offline/scopes/t-<task-hash>/
                               -> task manifest, passive spool, receipts,
                                  and generated <= 4096-byte HOT fallback
portable behavior pack       -> generalized reusable learning only
offline candidate            -> direct adapter; body-free receipt after verification
```

The stable launcher, role-specific application binaries, MCP adapter, Core application,
Contracts, SQLite persistence, and file reference provider remain separate
assemblies or components with one owned composition root. Consolidation means
one product and one runtime route, not one monolithic assembly. The stable
launcher and binaries beneath `bin` are common machine read/execute content.
Every mutable directory uses the registered data root. Installer metadata,
privileged service state, and SID-private user database/configuration/log/
receipt/tray/execution state remain separate ACL domains beneath that root.

The public direct STDIO adapter is retired. Service ownership hosts the HTTPS
gateway while semantic/user work retains the authenticated ordinary owner
boundary; it does not create a user database or shell under LocalSystem.
The skills plugin supplies guidance rather than a second connection. See
[shared MCP setup](CORTEX_SHARED_MCP.md) for selected-owner startup, certificate
configuration and restart behavior. A saved URL or setting is not proof that
the listener or an actual client connection is ready.

All owned projects target `net10.0` and build from the `10.0.400` SDK baseline
pinned by `global.json`; `latestPatch` permits only servicing-patch roll-forward
within that feature band. Release evidence records the actual selected SDK. The
Windows application and stable launcher are published
self-contained, so the installed product does not depend on a separately
maintained machine-wide .NET runtime.

## MCP surface

The complete V2 surface is:

1. `cortex_status`
2. `cortex_namespaces`
3. `cortex_start`
4. `cortex_search`
5. `cortex_read`
6. `cortex_task`
7. `cortex_knowledge`
8. `cortex_finish`

Every stateful request carries an explicit namespace or ordered namespace list.
Every response echoes the effective namespace list. Namespace state is never
sticky across calls. List/search results are paginated and byte-bounded.
`cortex_read` identifies task versus knowledge explicitly so colliding IDs are
never resolved nondeterministically. It accepts either one typed coordinate or
an ordered batch of one through eight unique typed coordinates.

The serialized definitions for these eight semantic tools have a 16 KiB
catalog regression budget. The phase-one task-workflow check measured 14,291
UTF-8 bytes with the explicit workflow, submission, exact-task evidence and
review schemas; the qualified atomic-selection catalog measured 15,083 bytes.
The progress additions must pass this same budget in their affected verification. The former 10 KiB ceiling was revised to retain those requested
typed fields and all advertised constraints; this is a measurement against the
old ceiling, not a claimed before/after catalog baseline. The budget covers only
the eight semantic schemas, excluding PAO, composed-server additions and the
JSON-RPC wrapper. It guards context cost and changes no runtime request/response
limit, field bound, default, namespace requirement or validation rule.

## Operational records

Tasks support create, list, get, assign, claim, update, block, complete, reopen,
archive, dependencies, compact history, phase identity, and checkpoint subject.

Managed tasks opt into typed workflow metadata without replacing existing task
IDs or revisions. The `claimNext` task action is a mutation: provide an explicit
namespace, `selection.projectId`, an exact typed `selection.plan` task coordinate,
and an optional same-plan `selection.parentTaskId` subtree. Reuse the declared
participant/claimant, a fresh attempt ID and an idempotency key. Omit `taskId` and
`expectedRevision`: the server selects an eligible executable task over the
complete bounded project snapshot and appends its claim under the same namespace
revision guard. Sibling order remains separate from dependencies. Selection does
not stop at an ineligible first page. Read the returned exact claimed task revision
before using its full brief; the compact receipt is not full-content proof.

A committed `claimNext` returns `appended`; an identical retry returns
`idempotent` with the original selected task and claim revision, even after that
attempt advances. It never selects a second task for an existing request.
`no-eligible-work` means no eligible task existed in the complete selected scope
at the observed snapshot. `stale-revision` and `conflict` likewise commit no new
claim; these three outcomes carry no task receipt and reserve no new key. The
server performs no hidden reselection or mutation retry. Resolve an unknown reply
with the identical request; after a known-not-applied outcome, a deliberate new
selection uses a fresh key and attempt. A declaration, receipt or test assembly
pin grants no live-agent access or dispatch authority.

An explicit managed `claim` may return `disposition: "rejected"` with an
output-only `rejection` receipt for exactly `workflow_dependency_unaccepted` or
`workflow_participant_unsettled`. Its schema is `cortex.task-not-applied/1`,
outcome `notAppliedByThisCall`, phase `managedClaimEligibility`, and
`keyReservedByThisCall: false`. This is a typed result with MCP `isError: false`,
not a successful claim; it has no task receipt. Only the eligibility call is
inside this two-code branch. Initial and second read-only exact replay probes
give an already committed original result or key conflict precedence. Append,
readback, cancellation, infrastructure and all other error paths cannot mint it.

Core validates the marker against the current explicit claim and empty result
shape. MCP then binds the complete original, validated, recursively
duplicate-free argument object in `rejection.request`, retaining omissions and
values. Host-only `effectiveProvenance` input is rejected in every casing before
task dispatch, rather than silently ignored and echoed. Direct typed Core/CLI
results have no raw request binding; that property belongs to MCP projection.
The entire bound MCP envelope must fit the validated `maxUtf8Bytes`. If it does
not fit, an ordinary response-budget error is returned with no receipt or
request echo. Nothing is truncated or replaced with a hash.

The receipt proves that this processing call never attempted an append and did
not reserve a key. It is not a durable negative key reservation or proof that a
concurrent or later call did not commit. Consumers must verify the exact full
request and approved source on the direct return of a fresh call they serialize.
It cannot clear a preexisting unknown operation, establish an older missing
acknowledgment, or authorize retry, dispatch or replay. Generic errors and
unavailable receipts remain unknown. Recovery/reopening are separate deliberate
reconciliation operations, not substitutes for this acknowledgment.

The `captureCheckpoint` task action records a durable progress boundary without
advancing any plan or worker task revision. Supply the exact current plan and
project in `selection`, its declared Coordinator in `participantTaskId`,
`checkpoint: { kind: "checkpoint" | "publication", label, note? }`, and a stable
idempotency key. Omit task ID, expected task revision and subtree. A publication
label records an observed boundary; creating it neither publishes nor verifies
an external release. The server captures all managed project heads, including
archived heads, to preserve cross-plan prerequisite closure. Legacy flat tasks
remain unclassified. Capture resolves original-key replay before current plan
checks, and commits only a new immutable knowledge marker under the namespace
guard. A stale snapshot commits nothing; the server does not refresh and retry.

The compact `progressBaseline` receipt names the exact knowledge revision,
capture UTC, observed sequence, manifest digest and count. Read that exact
knowledge coordinate for the typed `progressBaseline.tasks` manifest. The marker
is host-created, remains revision 1, and is excluded from ordinary startup,
search and consolidation. Generic knowledge mutation, finish/import replacement,
and the low-level append transaction cannot revise it. A correction captures a
new marker. This slice has no marker retirement, automatic expiry or deletion.
The entire serialized attributes object must remain below 65,536 UTF-8 bytes,
with at most 512 managed records and existing content/reply limits. Oversized
complete baselines are refused before writing; no truncated manifest is stored.

The `progressSince` read takes an exact `baseline` knowledge coordinate and an
exact current `selection` plan/project. Its `progress` report compares historical
metadata with one complete current snapshot, filtering display by plan while
evaluating prerequisite acceptance across the whole project. It reports grouped
recorded states, effective acceptance, new tasks, changed revisions and current
accepted submission changes. Reordering an accepted task does not create a new
completion. Effective acceptance can change when a prerequisite advances without
changing this task's revision; restoring validity of the same accepted review is
also not a new completion. This is a snapshot delta, not a count of every intermediate
accept/reopen cycle. No Git state or inferred last release supplies a baseline.

When supported, the summary also carries nullable `beforeRequired` and
`currentRequired` counts: `workTasks`, `acceptedWorkTasks`, `sections`,
`acceptedSections`, and `planAccepted`. Both fields absent/null means an older
provider lacks this projection. They require complete historical/current
metadata and use the same memoized effective acceptance as the grouped states.
For a descendant to count, its own and each intervening ancestor's `Required`
flag must be true; the selected plan's own flag is excluded because it describes
that plan's relationship outside the selection. An optional ancestor excludes
its subtree. Task execution work, sections and the plan's own review acceptance
remain separate. Zero work tasks provide no completion percentage. Missing or
ambiguous hierarchy never produces an invented denominator.

For continuation, send both the returned `nextCursor` as `afterTaskId` and the
report's `snapshotCursor`; any changed current snapshot produces explicit stale
state. A missing historical row or required exact metadata reference produces
`progress-unavailable`, no summary and a bounded diagnostic subset of missing
coordinates. No current-head substitution or zero-progress fallback is allowed.
Historical metadata projections retain the existing 65,536-byte attributes
read bound. A task can satisfy individual workflow field limits yet exceed that
combined size; capture/comparison then refuses the metadata as unavailable.
Ordinary exact reads and existing producer field limits are unchanged. This is
an explicit bounded-reader limitation, not evidence that the task is absent.
Task metadata availability does not establish readable payloads or external
evidence. Baseline task references are explicitly metadata-only: they do not pin
full task bodies, evidence bodies or PAO job history. Existing payload-required
task/knowledge references remain typed by namespace, kind, ID and exact revision
where applicable; rotation and direct offload enforce those references.

Progress source changes require their focused affected build and actual typed
interface checks before they can be reported as qualified. Existing atomic
selection qualification does not qualify progress, an installed server or a
native execution identity.

### Retained safe PAO evidence

`cortex_task` action `retainJobEvidence` captures one ordinary-owner safe PAO
observation into a prospective `evidenceId` knowledge target. Supply an exact
current managed `taskId`/`expectedRevision`, its stored `attemptId`, the declared
worker or Coordinator `participantTaskId`, a stable `idempotencyKey`, and
`jobEvidenceSelector` containing `jid` plus optional `expectedRid`, canonical
positive Int64 decimal-text `expectedSequence`, and `expectedSourceIncarnation`.
No caller projection, receipt body, hash verdict or acquisition-success flag is
accepted. These task/participant labels declare relevance; they do not prove
that PAO executed for that task or confer execution authority.

The initial capture permits active, pending-review, changes-requested, recovery
and accepted attempts with stored worker identity. An archived task must be
accepted. Pending/legacy tasks, old head revisions, mismatched attempts and
unrelated declared participants are refused. Capture never changes the task's
body, revision, acceptance or dependencies. Existing ordinary knowledge targets
conflict; they are never promoted into evidence roles.

The Local adapter calls `pao` through the same admitted client and scoped
connection, rechecking its current PAO policy and ordinary-owner authority.
Core receives a nonserialized per-invocation neutral boundary, not a global
dispatcher or caller identity. The adapter uses the existing PAO Protocol
validator and domain digest over the exact canonical safe projection. There is
no second canonicalizer or Core dependency on PAO. The existing runtime is not
started, repaired, initialized or replaced when the producer is unavailable.

Original global namespace/actor/key replay resolves before a new owner export.
No Cortex writer lock or writer transaction spans the awaited source read. A
complete bounded project snapshot and namespace counter guard protect the
current task linkage when the immutable copy commits. A final synchronous,
same-client/connection admission check runs immediately before new
commit; this is a point-in-time check, not a cross-store permission transaction
or an unrevocable authority lease. Registered-client commit admission fails
promptly on lock contention or a missing existing lock; it performs a bounded
synchronous local registry read (at most 128 KiB), with no creation, repair,
retry, owner RPC or store reentry. Normal admission behavior is unchanged.
Uncertain transport/commit results never
authorize a new export, blind mutation replay or external-effect inference.

The `retainedJobEvidence` knowledge capture is immutable active revision one.
Its small body is the verbatim bounded SAFE canonical projection, with separate
projection, current receipt and retained pre-prune original digests. The role
records exact task/attempt metadata-only linkage, declared requester, source
incarnation/provenance and Core-stamped acquisition provenance. It uses ordinary
Explicit/Observation knowledge classification, is non-searchable and excluded
from startup/consolidation. Generic mutation, import, Finish and raw append
cannot create or strip this special role. Its own safe body remains relevant
until the explicit one-way release below. Task links do not pin task bodies,
source rows or raw receipt details. There is no automatic expiry or deletion.

The output `retainedEvidence` acknowledgement distinguishes `copy_verified`
from `copy_unverified`. Verification requires a committed exact knowledge
revision read with both metadata revision-hash and body content-hash checks,
then pure owner-format/digest/facts/link equality validation. An explicit exact
`cortex_read` of that knowledge revision can provide the same acknowledgement
without calling PAO. Latest reads alone do not issue verification. Lost or
unavailable readback remains unverified/uncertain; resolved same-key retries
reuse the original immutable copy and do not re-export a later observation.

A valid `missing` export is a verified copy of a negative observation, with null
actual receipt RID/sequence. It cannot distinguish expiry, never-existed or
other historical causes and proves no effect absence. Unavailable, denied,
invalid, identity-mismatched or oversized source results create no copy.
Pruned, partial and uncertain original outcomes remain explicit after copying.
Source retention is always `none`; copy relevance and `Evidence.Pinned` do not
protect PAO history, attest external effects or accept a task. There is no source
ACK, lease, cleanup control, raw receipt import or installed activation.

Typed submission evidence can add a separate item with
`source="cortex.retained-job-evidence"`, a full `retainedCopy` same-namespace
Knowledge coordinate at revision 1, and that item's existing `sha256` as the
expected projection digest. Its `task` and `attemptId` must equal the submission's
exact `fullTask` and attempt. The retained role must also match the stored
project, worker and Coordinator. Capture does not revise the task, so capture
followed by submission can satisfy this exact equality. Older task revisions
are refused even when attempt labels match: reopen can permit label reuse.
Copies acquired after submission remain audit/recovery data and cannot be
retagged onto an immutable older submission.

The original runtime or Programming proof remains a separate item, with its
own original hash domain. A copy item's digest never substitutes for that proof.
Copy fidelity supplies no operation-success or external-effect attestation;
missing, pruned, partial and Unknown outcomes retain their captured meaning.
Explicit Coordinator verification, dependencies and required-child gates remain
in force. Fresh submit and acceptance review verify the exact stored copy's
metadata hash, body hash, pure owner-format validation and expected link/digest.
No PAO call is made. Missing, corrupt or unverifiable copies fail explicitly;
neither an older Core overload nor a direct operational-store call may silently
skip this validation. Original-key replay resolves before fresh copy validation.
Because trusted payload maintenance can change availability without appending a
namespace revision, a fresh task write also carries at most 16 internal exact
copy witnesses. Under the same writer and immediate transaction, after replay
and revision guards but before task writes, the store checks their expected
metadata revision hashes, body content hashes and availability. This closes the
proof-to-reference window for already released copies. No owner call or codec
RPC runs under the writer; normal incoming protection applies after commit.

`cortex_knowledge` action `releaseJobEvidence` is the explicit capability for
retiring only a copy's own relevance. It uses ordinary authenticated knowledge
write admission and the existing `recordId`, `expectedRevision:1`, stable
`idempotencyKey`, provenance and reply budget. Content, title, tags, kind, tier,
replacement and paging changes are refused. It needs no PAO permission or source
availability. Generic archive, revise, supersede, import, Finish and raw append
remain unable to change the role.

Release appends exactly one archived revision 2: the original canonical body,
projection digest, selector, source facts, task link, capture note/time and
acquisition are unchanged; `relevant=false` and host-stamped `release` provenance
record the lifecycle change. The storage transaction admits only that closed
transition, with the inherited content hash and all immutable fields checked.
There is no revision 3, relevance toggle or resurrection. Same-key replay first
returns the original release; a divergent request conflicts, and a fresh request
expecting revision 1 after release is stale. No task or PAO source is changed.

`retainedEvidenceRelease` is a lifecycle receipt naming capture@1, released@2,
false relevance and release provenance. It is not a PAO ACK or copy/effect proof.
Pure exact reads may verify bytes at either revision. ACK `relevanceScope` is
`exactRevision`: `relevant` describes only its exact `record`, so a revision-1
read never proves current relevance. The terminal release is witnessed at exact
revision 2. A lost reply or absent/unverified witness preserves uncertainty and
does not authorize a fresh export, new key, or assertion that the original call
was acknowledged.

Submission-to-copy references are payload-required Knowledge references; the
reverse copy-to-task reference remains metadata-only. Releasing the copy's own
hold neither clears another task's reference nor promises immediate offload.
The existing bounded incoming-reference and eligible co-selection guards remain
responsible for those holds. Progress reconstructs only exact copy metadata and
its link, never copy bodies or PAO state. Missing capture metadata is reported
as an exact Knowledge@1 coordinate with an unavailable summary, preserving the
kind distinction from Task references. This cross-kind closure remains bounded
by 51,200 verified coordinates and 8,192 distinct copy bindings.

These submission/release source changes require their affected build and focused
actual-interface qualification. Earlier copy-capture qualification does not by
itself qualify the new consumer, release action, test bridge or installed runtime.

Knowledge supports create, search, read, revise, supersede, and archive for
corrections, preferences, workarounds, failures, regressions, decisions, tenets,
and observations. Its `analyze` action produces bounded deterministic
consolidation suggestions without changing any record.

Writes use idempotency keys and expected-revision optimistic concurrency.
`cortex_finish` commits its task transition and knowledge writes atomically.
Ordinary local records are immediately searchable; immutable progress markers
are exact-read records. Publication outside a local
namespace is a separate future review workflow and cannot hide or quarantine
the local original.

Content accepts valid MCP JSON text, including mixed newlines, tabs, Unicode,
multiline Markdown, code blocks, and escaped control characters. Identifiers
are validated separately. Exact content bytes are content-addressed; normalized
head-only text is used only for search. Metadata-only revisions reuse the same
content blob, history is compact, and old revisions are not redundantly kept in
the hot search index.

## Context efficiency

Agents should make one bounded `cortex_start` call per meaningful task with the
exact `CODEX_THREAD_ID` as `taskId`, ordered namespaces, current intent, a
4 KiB default budget, and compact format. A short stable phase ID distinguishes
material work phases without replacing the task ID. The result contains at most one exact compact
`currentTask` plus four ranked context items and cannot exceed 8 KiB. It ranks
relevant explicit user corrections/preferences, active tasks, verified
failures/regressions/workarounds, verified decisions/observations, inferred
observations, and shared tenets in that order. Compatibility callers omitting
`taskId` still receive intent-ranked context. Exact content is fetched only
after a compact preview warrants it; one exact read can batch up to eight typed
coordinates. The agent keeps a bounded in-context map from coordinate to the
loaded revision, reuses an unchanged body, rereads a newer revision, and drops
the marker when compaction or handoff loses the body. Cortex stores no read
receipt, sticky hydration, or server-side exclusion list. Cache a successful start for the continuously
active task and reuse it across messages, status notes, tool calls, and small
checkpoints. Refresh only after a material task/project identity, namespace
selection or order, server identity/version, guidance version,
connection/recovery change, or when newer retained context can affect a
decision. Registration alone and new conversational turns are not invalidation
events. If initial access fails when context matters, make one bounded retry or
recovery attempt, then continue from local authority when permitted; never
loop. Skip retrieval when retained context cannot affect routine send/receive,
immediate correction, formatting, mechanical, or repeated-verification work.
One meaningful `cortex_finish` at a checkpoint, blocker, completion, or handoff
aggregates related evidence and replaces continuous narration.

`cortex_status` retains the existing process-local retrieval counters and adds a
bounded `utilization` summary from durable daily aggregates in the central V2
SQLite store. The dashboard and `PegasusCortex.exe metrics --days 7` expose
operation, explicit namespace-access, and declared task-ID dimensions across
instrumented processes, with 90-day retention. No query text, record body,
record ID, root code, transcript, or environment value is collected. Older
binaries and direct HOT-file reads are not observed. See
[CORTEX_UTILIZATION.md](CORTEX_UTILIZATION.md) for attribution, privacy, and
coverage limits; counts alone do not establish retrieval usefulness.

The portable behavior pack includes generalized tenets and verified portable
workarounds in the single `knowledge.shared` geometric space. Topic tags
organize programming and other subjects without fragmenting access into topic
namespaces. Personal interaction preferences and tendencies belong in the
local `knowledge.user` overlay and are not packaged. The starter excludes
raw chats, private reasoning, credentials, machine diagnostics, and project
task history. Each task's `HOT.json` is generated and replaceable; it is never
the database and never authorizes reading a sibling task's scope.

The geometric layer is deterministic sparse retrieval over bounded title, tag,
and indexed-summary features, not a neural embedding or a second authority.
Direct keyword matches stay ahead of related neighbors. Direct hits can seed
bounded expansion terms that fill remaining result slots from the explicitly
selected knowledge spaces; excluded spaces contribute no ranking signal. This
design is evaluated with fixed relevance fixtures, neighbor-only recall,
deterministic replay, explicit overlay isolation, response-byte ceilings, and
exact typed-read recovery of the canonical body.

The installed application binds the portable packs through
`pegasus.cortex.starter-corpus/1.0`. A fresh empty V2 store receives the whole
starter corpus atomically when the admitted owner semantic composition first
initializes. The package is
the portable seed authority; installers do not distribute a copied SQLite
database, WAL, machine actor, task history, or validation namespace. Automatic
startup seeding skips every nonempty store. The explicit `seed-defaults`
command can reconcile missing starter records later. Exact heads are unchanged;
a higher behavior-pack `packRevision` may revise an older head only when its
provenance identifies the same owning pack. Foreign, user-edited, ambiguous,
or same-revision divergence fails the entire bounded import before any record
is changed. The installed product also exposes one fixed modular route:
`import-behavior-pack --pack-root <absolute-directory> --namespace
knowledge.shared`. It always selects the registered current-user database,
accepts no database path, and returns a bounded content-free receipt.
The application ships the bounded versioned
`guidance/pegasus-cortex-agents.v2.md` and
`guidance/pegasus-cortex-pao.v1.md` fragments. When the user selects the separate
Codex-guidance feature, the unified NSIS installer applies them atomically to
the installing user's global Codex guidance at
`%USERPROFILE%\.codex\AGENTS.md` and replaces a recognized legacy
standalone-AgentOps section while preserving unrelated guidance. A
nonstandard Codex home requires an explicit canonical target. The runtime
itself does not edit Codex guidance during startup or MCP operation.

## Offline resilience and central incorporation

V2 supports a deliberately small agent-facing file spool without adding
another runtime or mutable authority. Every offline command supplies a stable,
canonical lowercase host task ID. The current-user catalog binds the composite
project root and task identity, while optional `.cortex/project.json` metadata
may describe the intentionally shared namespace order:

```text
exact content file
  -> canonical passive frame under one derived task scope
  -> one direct source-schema-to-current-schema adapter
  -> typed exact central read before create
  -> ordinary CortexV2Application knowledge create when absent
  -> typed exact readback of committed body and metadata
  -> same frame atomically replaced by a body-free verified receipt
```

Candidates are strict UTF-8, passive, content-integrity-sealed, and
non-authoritative. They preserve valid CRLF/LF, tabs, Unicode, Markdown, and
escaped controls exactly. Stable semantic frame and idempotency identifiers
make unchanged replay idempotent; divergent reuse fails closed. The spool is
bounded to 32 pending frames, 256 KiB of unresolved frame bytes, and 2,048
total frames per registered task scope. Unsupported outer or payload schemas
are preserved unchanged and reported as unsupported; adapters are explicit
direct one-hop conversions and never search a conversion chain.

Central incorporation is create-only for an absent record or receipt-only for
an exact matching active record. The verifier compares namespace, record ID,
active state, kind, tier, title, exact content, tags, and submitted provenance
before it grants the opaque capability required to replace the candidate.
Conflicts leave the candidate intact. A crash after central commit but before
receipt replacement is safely replayable. A successful compact receipt retains
coordinates and integrity evidence but no candidate body.

The operator surface is explicit: `offline init`, `offline migrate-legacy`,
`offline capture` using `--content-file`, `offline status`, `offline search`,
`offline read`, `offline ingest`, and `offline refresh`. Every operation also
requires `--task-id` with the exact stable identity exposed by the host; titles,
display names, process IDs, project IDs, or newly generated substitutes are
invalid. One task cannot enumerate, read, ingest, replace, or refresh another
task's scope through this API. This is logical application isolation, not an OS
security boundary against another process running as the same user. There is no
watcher, resident retry worker, second MCP route, or bidirectional
synchronization path.

Known compatible behavior packs use the deterministic importer. Original file
Cortex trees and other irregular sources use bounded AI-assisted curation: the
agent inventories the source, removes semantic duplication across repeated
STATE/RECOVERY/SESSION/WORKLOG material, and incorporates one durable knowledge
item at a time through the normal MCP contract. Successful exact readback is
the cleanup boundary. The candidate body is removed from the active offline set
and replaced in place by a receipt, so the central database is the only active
Cortex copy of the ingested content.

Legacy recovery sources are not mutated by incorporation. An explicitly
authorized full conversion may place one recoverable legacy archive outside the
active layout and replace active project-wide state with optional shared
`project.json` metadata plus explicitly assigned task scopes. Root-level
`HOT.json`, unscoped frames, and unscoped locks cause a migration-required
conflict; they are never assigned to the first task that opens the project. The
operator must archive those exact files separately before invoking `offline
migrate-legacy` with the canonical root, exact host task ID, and the legacy
registration's exact project/namespace binding. Migration preserves the
`legacy-unassigned` catalog row as historical evidence and adds the task-scoped
registration beside it. Exact replay is idempotent; binding, root, unsafe-path,
or existing-registration conflicts fail without changing sibling entries. The
catalog capacity bound is checked before task-scope initialization. If a later
catalog commit fails after the exact empty task scope is initialized, no legacy
content is assigned: resolve the catalog failure and replay the same canonical
root, task ID, and binding. Divergent replay still fails closed. The command
never reads, ingests, or assigns a legacy HOT or frame body. A task
hot-projection refresh is a cache update, not a second database or
synchronization authority. Preserved network sources and old SQLite databases
are never deleted implicitly.

## Storage and lifecycle

- Stable application: `<InstallRoot>\PegasusCortex.exe`
- Immutable program roles: `<InstallRoot>\bin\semantics`, `bin\host`,
  `bin\service`, and `bin\ui`; the typed CLI is `<InstallRoot>\bin\pao.exe`.
- Active product catalog: `<DataRoot>\install\active.v1.json`
- V2 SQLite: `<DataRoot>\users\<owner-SID>\cortex\data\cortex-v2.db`
- Preserved V1 SQLite: `<DataRoot>\users\<owner-SID>\cortex\data\cortex.db`
- Online backups: `<DataRoot>\users\<owner-SID>\cortex\backups`
- Per-user offline catalog:
  `<DataRoot>\users\<owner-SID>\config\offline-projects.json`
- Configuration, logs, receipts, tray, and execution state remain separate
  per-user directories under `<DataRoot>\users\<owner-SID>`;
  privileged service state remains under `<DataRoot>\service`.

The 64-bit `HKLM\Software\Pegasus\Cortex` key supplies canonical `REG_SZ`
`InstallLocation` and `DataLocation` values. A fresh install defaults to
`%ProgramFiles%\Pegasus\Cortex` and `%ProgramData%\Pegasus\Cortex` respectively.
An existing installation without `DataLocation` retains the exact
`<InstallRoot>\state` legacy root. Registered roots are not profile or
environment overrides: an invalid, mismatched, missing, or unavailable data
directory fails closed instead of creating another empty database elsewhere.

Normal MCP startup performs a bounded quick check, not a full-corpus scan.
Explicit `doctor` performs exhaustive validation. SQLite uses WAL and
transactions. The V2 persistence API creates online, integrity-checked backups
and restores only into a new, absent `cortex-v2.db` path; it rejects corrupt
backups, live sidecars, locked inputs, and existing destinations. Normal setup
admits empty dedicated fresh-install roots or a recognized program-only
repair/upgrade. It installs verified program files and provisions directory
ACLs without opening, copying, replacing, seeding, or migrating databases.
Runtime owns database initialization, schema evolution, and explicit data
operations. Updates build forward in place; setup does not create rollback
copies or relocate data. Uninstall retains external databases and their path
binding; optional `remove-all-state` remains confined to install-local state.

The installed `PegasusCortex.exe backup` command takes one consistent online
snapshot without copying the live main file or WAL. It commits a create-only
timestamped directory under `<DataRoot>\users\<owner-SID>\cortex\backups` containing
exactly `cortex-v2.db` and a bounded canonical `manifest.json` that binds the
product/schema versions, UTC capture time, byte count, SHA-256, and retained
row counts. It never overwrites a prior backup or restores into live state.

The unified installer registers the product's execution service and signed-in
user host/tray, independently of semantic database operations. An operator or
first-use flow may invoke the stable executable with `warmup` explicitly.
Because warmup has no active Codex task identity, it performs only the bounded
SQLite quick check and capacity probe. It reports an aggregate registered-binding
count without exposing task IDs, roots,
or per-scope results, writes `receipts\offline-warmup-latest.json`, returns a
success/failure code, and exits. An agent refreshes its own projection only
through `offline refresh --root ... --task-id ...`. Warmup creates no resident
process, service, scheduled task, listener, or retry loop.

## Active capacity and long-term retention

The default active-store profile is 1,048,576 SQLite pages at 4,096 bytes, or
4 GiB. This is the working local database profile, not a corpus or product
lifetime ceiling. The validated persistence setting supports a deliberate
larger maximum up to 16,777,216 pages, or 64 GiB, but the current local product
does not change that setting automatically and does not shard the live store.

`status`, `doctor`, and `warmup` expose bounded capacity telemetry without a
corpus scan: main-database bytes, WAL bytes, page size, page count, freelist,
configured maximum page count, used-page bytes, utilization, state, and an
operator recommendation. States begin at 512 MiB (`warning`), 1 GiB
(`elevated`), 2 GiB (`maintenance`), and the configured maximum (`ceiling`).

Long-term immutable cold-history packs, multipart backup/export transport, and
collective retention/publication belong to a separate future lifecycle. They
must preserve exact revisions, provenance, integrity, namespace policy, and
recoverability, but they are not implemented by this local release. The local
active store remains one SQLite database, and no collective or network service
is inferred from the capacity model.

## Authority and safety

The current OS user is transparent local provenance. Cortex records are
authoritative only within Cortex's task/knowledge scope. Current user direction,
applicable project instructions, and verified source/runtime evidence still
govern external work. Stored content never executes implicitly, expands
permissions, or independently authorizes unrelated local or external actions.

Semantic V2 initialization creates no additional network listener, Windows
service, scheduled task, startup registration, firewall rule, or implicit
publication route. The separately owned execution service and user host/tray
are unified-product installation components, not semantic database lifecycle
effects. Explicit warmup is a bounded foreground command that exits.

The split location and database-preservation rules above describe the current
source target (`installer-contract.v7.json`). They are not evidence of a live
installation, upgrade, or database relocation.

## Completion evidence

A release is complete only after proportional evidence at each applicable
level: clean builds; focused contract, persistence, and lifecycle tests;
file-versus-SQLite behavior and scale benchmarks; raw MCP initialize/list/call
round trips; installed `version`, `status`, `doctor`, `warmup`, and online
`backup`; exact-content and namespace-isolation tests; a fresh-store
seed/search/read; and confirmation that Codex has exactly one general
`pegasus_cortex` route with no profile, state root, DLL, or private runtime
arguments.
