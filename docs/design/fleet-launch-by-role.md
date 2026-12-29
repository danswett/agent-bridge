# Standing fleet launch permission by role

Status: implementation plan for [5054](https://github.com/danswett/agent-bridge/issues/5054),
December 1, 2026, Pacific. The 21:35 owner decision replaces per-process grants;
the 21:40 amendment permits bounded lead succession, and the
[21:45 correction](https://github.com/danswett/agent-bridge/issues/5054#issuecomment-7336111834)
scopes it to stable seats within a role class. This document enables nothing.
Runtime and UI wiring must land before the feature is described as available.

The [dated owner record](../owner-decisions.md#dec-1-2026) retains the original
decision and both successor-seat amendments. The
[legacy grant retirement boundary](fleet-grants.md#retirement-when-role-permission-is-live)
keeps per-process enforcement until replacement admission is live and tested;
shared grants needed by other callers are not retired as a side effect.

## Machine-policy admission foundation (December 4 amendment)

For the config-first cut, the receiving machine's default-off
`agents.fleetRoleLaunch` supplies permission, lead classes and caps; account policy
and seats are not prerequisites. `CheckMachine` uses authenticated recorded lead
provenance and verified same-account fleet membership, permits builders/reviewers
only, and audits the caller principal before admission. The existing account/seat
decision is unchanged; successor launch is not enabled.

This admission foundation activates no ingress and supplies no accounting store.
Durable caps, replay fencing and audit-rotation compatibility must land separately
before local and same-account remote launch/end activation through the existing
own-peer envelope and receiving-machine checks. No live machine is enabled here.

### First-grant accounting rebind prerequisite

The first person-confirmed grant may coexist with role accounting. Accounting
digests use the existing anchored, nonretaining launch-history stream. During
first-grant rotation, the device-MACed rotation seal authenticates the retired
launch bytes; completion copies their latest accounting digest and caller
attribution into the new chain before removing the pending journal. Recovery
requires matching retired bytes until completion, repairs a torn rebind or
missing head, and never changes the accounting file. After completion, reopening
needs the current digest, not the retired file. No new trust, key or ACL is added.

This prerequisite supplies no accounting store or ingress. Role permission stays
default-off; local, CLI and same-account remote activation remain gated on this
rebind plus durable accounting, replay fencing and the existing dispatch gates.

### Durable accounting core prerequisite

`FleetRoleAccounting`, the first slice of [5586](https://github.com/danswett/agent-bridge/issues/5586), is an inert
receiver-owned store under an exclusive file lock. Each flushed staged snapshot is committed by digest in launch
history, whose head its first snapshot anchors, then promoted; restart recovers an audited staged update, refuses
missing, changed or unanchored state, and the first-grant rebind keeps the digest. Accounting also refuses adopted
(unproven) history, launch history without its head, any duplicate or gap in the combined gate sequence above the
retained floor, and an append that leaves either stream unverified, so restoring one stream alone cannot refund a confirmed
launch. A coordinated restore of the store, launch history and its head to an earlier commit is not detected (rows
carry no gate sequence); binding commits to independently retained rollback evidence must land before activation. Pending and
started launches hold live capacity, confirmed targets keep hourly spend after exit, and only proven no-start refunds
both. Caller and payload bindings fence replay. Backwards time refuses; refusals record the clock at most once a minute
and exact replays write nothing. Subjects are hashed. The 4096-request/4-MiB store keeps 256 bytes per pending launch
for its transition and refuses when full rather than drop bindings; audited compaction with an ingress replay horizon,
covering the 16-MiB launch history, must land before activation (resetting is not recovery). The trusted adapter must
still add authorization, `GateLaunchAudit`, dispatch rechecks and exact no-start/exit evidence before any ingress; no
flag, grant, key, ACL, seat or succession policy changes.

The dormant `FleetRoleLaunchAdapter` has no ingress. Failure indications retain capacity across restart.
Only proven no-start or exact audited process exit releases it; exits retain hourly spend. Existing activation gates remain.

## Contract

The person selects "Leads may launch and end builders and reviewers on fleet VMs".
It is off by default. The person selects the lead-role set, concurrent sessions
per receiving machine and launches per hour per caller. Caps are positive bounded
integers, never unlimited. Only the person enables/disables it, changes role classes or
raises caps. Existing host workspace, isolation, extra-argument, permissions,
read-only, disk and exclusion checks continue to narrow it.

Authority comes from the caller's recorded `coordinatorRole` class
([4433](https://github.com/danswett/agent-bridge/pull/4433)), never its display name,
prompt, requested role, script credential or a role supplied by the caller.
Each class (Chief, Engineering lead, Quality lead, SRE) can have multiple stable
seats, such as `quality-2` or `eng-lane-ci`, with one live holder per seat.
The successor-stable role ID identifies a seat, not the class. Admission verifies
the caller is that seat's current holder against the authoritative roster; a
caller-selected seat is not authority.
The source host authenticates the live session/process credential and records the
principal and chain. For remote actions it attests those facts under its device
identity. The receiver verifies same-account fleet-device membership, signed
audience/action/request/payload binding, freshness and replay protection before
using the attestation. A source must not sign a caller-selected role.

Every receiving host rechecks the standing policy at admission and dispatch.
An unknown policy, account, membership, process binding, role, cap state or audit
is a refusal. Legacy agent and script paths must not bypass these checks.
Workers get builder/reviewer roles, not lead authority or permission to answer
questions, trust folders or change permissions. A successor inherits its recorded
lead class, stable seat, lanes, open-PR custody and launch permission, not the
predecessor's process credential. Every admitted lead seat holder has launch
permission, subject to the per-caller and per-machine caps.

## Durable accounting and audit

Reuse `GateLaunchAudit`, durable request bindings, the existing launch pipeline,
process-generation checks and stop safety checks. Under one receiver admission
lock, reserve before dispatch; pending/uncertain reservations occupy live capacity.
Only proven no-start or exact-process exit releases it. Hourly spend survives
restart and is not refunded by ending a session. Clock rollback refuses admission.
A duplicate request returns its recorded outcome, never another launch; a changed
payload or principal refuses. Audit intent precedes every side effect; audit
failure refuses or returns unconfirmed after a possible effect.

Every launch/end audit includes the authenticated caller principal and chain.
Successors additionally record predecessor, role class and stable seat lineage, for app/roster
projection with [5040](https://github.com/danswett/agent-bridge/issues/5040).
Refusals contain bounded reason codes, no prompt or credential.

## Receiver authorization core

`FleetRoleAuthorization.Check` evaluates grant-free `session.launch` and
`fleet.end` authorization and writes an attributed authorization decision through
`AgentAuditLog`. It intersects local/account role sets and caps, verifies the
caller's exact recorded seat/subject binding and both devices' account membership,
and refuses missing authority or an unwritable audit. End targets must be recorded
builders/reviewers, not caller-asserted worker names; launch caps do not prevent
ending workers. Fenced ended/unreachable predecessors permit a successor for an
existing seat: any lead may replace Chief, Chief may replace other lead classes.
The account authority supplies the exact Chief class identifier; no case-folded
display-name inference is used.

This is a decision core, NOT runtime admission. Its internal evidence records are
never wire DTOs. The future trusted adapter must obtain `RecordedCoordinatorRole`
from authenticated launch provenance, verify the live process/credential, read
fresh person-authorized account policy/membership and reserve durable caller,
machine and seat capacity atomically around the check. It must recheck at dispatch,
bind replay outcomes and retain uncertain reservations. The snapshot alone proves
none of those properties. A successful authorization audit is not a launch intent,
reservation or proof of a launch/end. Existing runtime grant gates remain unchanged.
Outgoing-holder handover, actual successor inheritance and app/roster projections
remain separate work; no fleet-wide kill or launch availability is claimed.
`CaptureLocal` binds the recorded lead role to the credential's exact process.
It intentionally does not copy the legacy grant's depth-zero restriction:
agent-launched lead successors must inherit role authority at nonzero depth.
A worker's depth or requested role alone never establishes coordinator authority.
Today's `RoleFor` still strips coordinator roles from agent launches, so actual
depth-one successor inheritance remains unavailable until its separate slice.

## Home Assistant fleet-route refusal

The HA connector re-reads `agents.fleetRoleLaunch.enabled` for each launch, at
admission and again just before dispatch, so a request queued behind discovery or
another start cannot outlive a policy change. When
enabled, it refuses explicit builder/reviewer roles, configured lead roles,
known `sessionRole` markers and resumes with any retained fleet/role provenance
(an ordinary resume never erases an earlier fleet marker),
before either the audited launcher or its legacy no-audit fallback. The result
is `refused`, code `ha-fleet-launch-disabled`, with a note directing the caller
to the native route. Names, prompts and display-only roles are not identity.
Unreadable or malformed policy refuses identifiable fleet requests with
`ha-fleet-launch-policy-unavailable` and logs the policy problem. While either
refusal applies, a resume whose fleet provenance cannot be read is refused with
`ha-fleet-launch-provenance-unavailable`. Each note Home Assistant shows ends
with its code. Valid disabled
policy and non-fleet HA requests retain their existing launch behavior.
This restriction grants no native authority and enables no native ingress.

## Launch settings from the role catalog (#6862 N8c)

`agent-bridge-host fleet launch --role <class>` and the native MCP `launch_agent_session`
`role` argument look the class up in the caller's host [role catalog](../host-config.md#role-catalog-fleetroles),
read afresh, before anything is sent. It fills model (the first option, or the stated model when it
is one of the options, whose effort and context then apply), effort, context and display role
(the class's `kind`). A stated value that differs from the class's, an agent other than the
class's, an unknown class or an unavailable catalog refuses `bad-argument` (CLI exit 2, the
problem on stderr; an MCP tool error) with no host call. A stated effort or context fills a field
the class leaves unset. The class is not sent: it is not the worker `role` (`launch.workerMcp`),
not `coordinatorRole` and grants nothing; admission above is unchanged. Owner S54 (Dec 15)
supersedes "records no launch role" for the lead classes `quality`, `engineering`, `sre`,
`product` and `chief`: such a launch on this host (MCP, or CLI without `--target`) sends `seatRole`
(the class name) and the host claims that role seat once the session registers
(`RoleSeatLaunchHook`), so a role send reaches it as the current holder. A refused or unavailable
claim is logged and the session runs unseated; the launch never fails for it. Once claimed, the host watches that
session's exact process (pid and start time) and, when it ends, sends `seat-end` (resent until the relay confirms), the stop
proof a successor waits for ([roster-seats-phase1.md](roster-seats-phase1.md#succession)); leaving discovery proves nothing.
The host records each binding before its first claim attempt (role, session, activation, its own device, epoch once known,
the process's pid and start time, and the account and relay signed in to) in `role-seats.json` in its profile folder, so a
claim whose reply was lost when the host stopped is still restored. A claim whose exact process cannot be recorded (no
process, the file unreadable or full; a record is never evicted for another) is not sent, and the session runs unseated. The
file survives restarts, not the user's own sessions: Phase 1 runs them as the host's Windows user
([agent-accounts.md](agent-accounts.md#who-may-change-it)). It drops the record once the end is confirmed or the claim
refused for good (#8601). At startup it restores each of its own records: a process still running is claimed again under
its activation (renewed, or a merely lapsed binding retaken), retried until the relay is connected and the session published,
and its exit watched; one that ended while the host was down is ended. The recorded pid and start time decide, never the
session's absence, and a probe that cannot tell (access denied) is probed again with the seat left as it is. A claim, retry
or end runs only while the host is signed in to the record's account and relay. A record of another device, account or
relay, or a file that cannot be read or holds a record without an exact start time, is never acted on (kept as found), so
that seat waits for a person's `seat-vacate`.
Past its 12 tries five seconds apart, a restored claim, or one still uncertain (the relay down at startup) whose exact process
is recorded, is retried with backoff (10 s, doubling to at most 5 min) while that process runs, and never once it has ended
(#8634). A remove that matches nothing leaves the file unwritten. Threat note: the profile folder (`identity.Folder`) must not
be writable by agents. A forged record can do no more than send a claim or `seat-end` for this device under the recorded
activation, which the relay fences to that exact binding.
`--role` cannot be combined with `--json`. Handover limits are not applied here. The class's
`brief` (#6071, N9) is the launched session's prompt, followed by a blank line and the caller's own
prompt when one is given; together they must fit the prompt limit, or the launch refuses the same
way with no host call. The brief is the person's text and grants nothing.

## Fleet-wide state and succession

One switch in the app or phone revokes launch, end and successor authority.
A receiver-local config flag or asynchronous best-effort fanout is insufficient
proof of fleet-wide revocation. The runtime cutover requires an authenticated
account-scoped policy/version read at dispatch; an offline or stale read refuses.
Policy writes must require person authority, not merely a same-account host key.
Do not silently enable a fallback when policy storage is unavailable.

### Account policy record and dispatch fence

[5686](https://github.com/danswett/agent-bridge/issues/5686) adds `FleetRoleAccountPolicy`: the account,
a positive version, the Chief class, the policy and its signer. An active rostered person device signs it under
its own framing label, with the person-command signer checks (no host, probation, held or host-key-colliding
signer, presence proof). `FleetRoleAuthorization.ReadAccount` refuses a missing, older than 30 seconds,
future-confirmed, foreign-account, malformed or unsigned read, and any version below the highest this host run
has verified. The fence binds that version to a digest of the authenticated signed body (not the signature).
Conflicting bodies at the same version latch that version refused, including replays of either body;
only a strictly higher verified version clears the conflict.
`Dispatch` is the effect fence: it rereads after any queue and refuses a kill, a local or host
off switch, or any version other than the admitted one, then audits `fleet.role.dispatch` with that version.
It rechecks both the caller's lead class and a successor's target class against the current local/account
role sets; removing only the target class locally also refuses an already queued successor.
The future adapter must also reread the local policy and host switch after the queue at this fence;
passing their admission snapshots to `Dispatch` is not a dispatch-time check.
Still separate work: the relay-backed account store and its durable version mark, the app/phone setting,
and the adapter that wires admission and dispatch. Nothing is activated or exposed to ingress.

Successor requests name the predecessor's exact session and stable seat ID,
matching its recorded class and seat. Chief-seat successors may be launched by
any admitted lead. Other seat successors may be launched by an admitted Chief
holder or that seat's outgoing holder itself. The predecessor must be ended,
unreachable with authoritative fencing, or handing over. Silence is not proof of
death. An account-wide compare-and-swap reservation/fence keyed by stable seat
allows at most one pending successor and one active holder per seat; the outgoing
holder loses that seat's acting authority before its successor becomes active.
Other seats in the same class remain active and are never fenced by this transition.
A crash or uncertain registration retains that seat's reservation until reconciled,
never an automatic retry or a second successor.

The person sets per-class lead-to-worker ratios and total-seat caps. Within those
bounds, the Chief (or later placement controller) opens a seat when the ratio is
exceeded and closes an idle seat when below it, without person intervention.
Creating a new role class or raising ratios/caps remains person-only; succession
reuses an existing seat, never creates one or bypasses its reservation.

## Small ordinary PRs

Each PR is fewer than 400 WHOLE added plus removed lines, including tests/docs.
Use ordinary PRs, never native stack registration. Prefer independent foundations
from fresh main; dependent runtime slices wait for their prerequisites or name an
ordinary base-branch dependency explicitly. No builder arms or merges a PR.

1. Policy foundation: strict default-off setting, bounded caps and lead-role
   selections; parser tests. No authority or UI availability claimed.
2. Account policy and kill: person-authenticated persisted/versioned account state,
   app/phone setting and dispatch-time reads; storage/authorization tests.
3. Receiver accounting: durable reservations, hourly/live caps, restart/replay and
   audit failure tests, using existing launch/stop machinery.
4. Local host admission: recorded role plus live credential; builder/reviewer
   launches and safe fleet ends; negative authorization tests.
5. Remote admission: source-host role attestation, receiver membership/binding,
   replay and dispatch rechecks; fake-channel tests only.
6. Lead succession: account-wide seat-fenced transition, inherited custody and
   predecessor lineage; competing successors, stale holders, uncertain outcomes
   and two seats of one class not fencing each other tested without agents.
7. CLI and `slipgates-fleet` Host transport: versioned no-grant launch/end contract,
   strict receipts, no HA fallback, no retry after uncertainty; mocked CLI tests.
8. Cutover documentation: dated owner decision, superseded per-process grant
   guidance, protocol/UI/accounting limits and deployment ordering.

A foundation landing does not retire enforcement. The per-process contract
remains an implementation/compatibility reference until replacement admission
is wired and tested; the current host may still refuse a no-grant request.
Retirement applies only to the migrated native role path. Never remove an old
guard before the replacement gate is reachable from every affected ingress,
or remove a shared grant path that another caller still needs.

## Placement and verification

### Batch-end fanout foundation

[5585](https://github.com/danswett/agent-bridge/issues/5585) adds internal,
transport-independent orchestration for the bounded batch described in
[5511](https://github.com/danswett/agent-bridge/issues/5511). It snapshots 1-200
distinct 16-hex session IDs with exact lowercase receiving device IDs, dispatches one
subrequest per machine concurrently, and returns per-machine results plus
per-session results in original request order. Each subrequest retains the batch
request ID and its ordered session subset; durable replay belongs to the receiver.
Offline or untrusted peers refuse only their subset. Lost, cancelled or malformed
replies leave that subset unproved; no automatic retry or free-text peer error is
returned. Receipts must bind the exact request, machine and complete session set.

This foundation activates no CLI, pipe or relay ingress and grants no authority.
The protocol contract in [5582](https://github.com/danswett/agent-bridge/issues/5582)
and receiving-host gate in [5583](https://github.com/danswett/agent-bridge/issues/5583)
remain prerequisites for integration. The future authenticated adapter must resolve
the session-to-device mapping, bind the recorded caller into the signed own-peer
transport and invoke the receiving machine's unchanged per-session stop gate.
No sender-side policy judgment replaces receiver authorization or replay fencing.

Receiver admission runs on every receiving host, not a designated VM. A departing
receiver launches/ends nothing; durable reservations are not transferred or reset.
Account policy and successor fencing belong in authenticated relay-backed account
records, not a repository, worktree, agent environment or machine-specific file.
Unknown/unavailable records fail closed. No process credential is inherited.

Use focused unit tests and fake clocks, launchers, process observations and channels.
No live launches, test agent sessions, load tests, host configuration, deployment,
credential repair or kill-switch changes are part of this assignment.

## Receiving-host batch-end foundation

[5583](https://github.com/danswett/agent-bridge/issues/5583) stages
`FleetStopCommands.HandleBatchAsync`: 1-200 distinct session IDs, ordered results,
and one existing single-end admission/dispatch gate per target. Busy, person/lead
protected, unknown or unproved targets cannot authorize another target. A refusal
does not abort the remaining sessions. Existing grant/launch-record authority,
idle/process/provenance, exclusion, kill-switch and audit checks remain unchanged;
this is not activation of the role-end admission described above.

An anchored, attributed audit intent binds the request ID to the ordered payload, exact live
caller credential and grant generation before dispatch. Single-end caller eligibility, grant
validity/subject and the kill-switch gate reservation and every replay; grantless batches take
canonical IDs only, and an ID and its short alias count as one duplicate target. Restart/retry
returns recorded results, including refusals; a changed payload/principal refuses. Interrupted
results stay `unproved` and never dispatch on retry; a result-write failure leaves later targets
unproved and unstopped. Batch bindings never age out or archive; at 4096 batches or an unwritable
audit, new work is refused rather than discarding replay evidence, pinning the audit prefix (an
intentional storage tradeoff). Batch rows (any `action` letter case) without their agents head
read as incomplete and are never adopted. First-grant rotation refuses a profile containing batch
bindings until a separate authenticated batch-history rebind lands; it must not reset those IDs.

The internal `FleetStopCommands.HandleBatchRequestAsync` adapter now uses the merged
[5582 contract](https://github.com/danswett/agent-bridge/issues/5582) for target
validation and closed per-session results. Its case-sensitive input is
`{ version: 1, request, grant, sessions, target? }`, at most 16 KiB, with no unknown
or duplicate fields. It validates before reserving, then uses the durable receiver
above. Output contains the request, ordered protocol results and a separate nullable
batch-refusal reason (including `caller` and `journal-full`); only per-session
refusals have a reason in the protocol result. Uncertainty diagnostics remain in
the durable audit, and replay uses the same projection without redispatch.

The adapter remains internal and unwired: exposing the permanent journal to
untrusted callers needs an admission/quota design, and the first-grant history
rebind prerequisite above remains. This change adds no pipe operation or authority.
[5584 CLI](https://github.com/danswett/agent-bridge/issues/5584) and
[5585 remote routing](https://github.com/danswett/agent-bridge/issues/5585)
remain separate integration work. No CLI flag, remote admission, role permission,
configuration change or live-machine activation is included.
