# Host-native session supervisor

**Status: design with native dry-run evidence; no lifecycle policy activation.**
Part of [the supervisor umbrella][supervisor] and [HA retirement][retirement].
The supervisor watches session lifecycle without model tokens or recurring
coordinator sweeps. The reaper is its first policy, not a second fleet controller.

## Scope and existing work

The target is deterministic detection and management within minutes: role-aware
completion, agent-error recovery, stale probes, queue exceptions and launch caps.
PR/CI watching, arming and merging are explicitly OUT: repo-side merge-rule
App/workflow orchestration owns that loop, not the engine. This design grants no
permission, answers no trust or question prompt, changes no kill switch and
introduces no owner paging.

[Session watch](session-watch.md) is the earlier notification-only design, not
automatic-end authority. Reuse its ownership, episode deduplication and digest
boundaries; do not start a parallel watcher or add a new script credential.
[Session roles](session-role.md) remain labels that may refuse, never grant action.
The [relay registry stream](relay-registry-stream.md) is the read foundation;
[sub-second reads][reads] are a dependency, not a latency result claimed here.
Fleet F8 slices and existing offline observation stay interim until equivalent
native evidence passes; this note does not retire them or their safety gates.

The first implementation candidate is [S3b dry-run service][s3b], following the
[merged reaper policy][s3a]. S3b is a separate, unchanged implementation PR,
not shipped behavior asserted by this design and not a native GitHub stack.

## Placement, ownership and state

Each host supervises only sessions it owns. It consumes one account-scoped relay
registry subscription plus local session changes, with a proposed five-second
evaluation tick for elapsed time. Cache reads must not initiate network I/O;
one connection owns baseline/resync, not one request per session or policy.
Gaps, disconnects, incomplete discovery and unsupported streams invalidate
currentness. No legacy network-read, Home Assistant or model fallback is added.

Other hosts keep supervising their own sessions when a host leaves. Its sessions
become offline/unknown, not ended; peers may surface that exception but may not
take over, probe a different machine or launch replacements implicitly.
Until a native off-host observer exists, retain the interim offline check.

Host-local state is keyed by profile, host run, full session ID and launch
incarnation, with PID/start-time identity retained by the existing stop path.
The reaper rejects an all-zero session GUID as unknown identity. An all-zero
entry in its protected-ID or recorded-stop list makes that evidence unreadable
and keeps every local session; it is not an empty or nonmatching reservation.
A bounded private journal stores state episodes, action intents and outcomes;
it contains no credentials, prompt bodies, transcripts or display names used
as identity. Use the existing authenticated ownership record, or keep ownership
unknown; a writable JSON role or a session title never establishes a launcher.
Journal corruption, rollback or an unverified ownership record disables effects.

Relay state carries the last published projection and, in a later cap slice,
protected account-scoped launch reservations. It is not destructive authority:
the acting host revalidates its own exact session and lifecycle permissions.
There is no designated fleet machine, shared filesystem ledger or elected
coordinator. A restart reloads the local journal but re-establishes evidence
currentness; a cached idle row or old response is not a fresh completion.

## Per-session state machine

Record `state`, `enteredAt`, last verified observation, source/run revision,
recorded role, authenticated launcher/lead reference and current action episode.
State age measures time in a state, not time since the last transcript write.
Question/error/working evidence takes precedence over an idle display label.

| State | Positive evidence and permitted planning |
| --- | --- |
| Working | Current main turn, tools or background work observed; completion policies do not end it. |
| Idle | Freshly quiescent, with no pending question or running work; role policy may propose an action. |
| Waiting-on-question | Exact current question or trust/permission prompt pending; keep it, surface the existing exception, never answer. |
| Agent-error | Current classified agent fault, not a quoted or previous-turn error; propose bounded recovery only through an implemented, separately authorized generic adapter. |
| Unresponsive | Freshness/probe budget exhausted without a trustworthy response; mark unknown and request lead judgment, never infer exit. |
| Ended | Same-process exit/quiescence verified through the lifecycle path; absence from a stale roster is insufficient. |

Unknown is an evidence condition, not an idle/ended default. A missing field,
incomplete snapshot, unverified machine or ambiguous session preserves the last
state with a stale marker and blocks effects. A terminal receipt for an old
incarnation cannot end or remove a new process that reused its PID or label.
Transitions create monotonically identified local episodes. Track proposed,
authorized, requested, verified, refused and unknown action outcomes separately:
an accepted request is not a verified end or a completed recovery.

## Role policies

Policies are configurable by recorded role, with mutation disabled by default.
Timing below describes the target, not a relaxation of current reaper guards.
Every effect below is conditional on an implemented and separately authorized
generic effect adapter. A merged design, recovery implementation or journal
does not by itself authorize effects or activate policy.

| Policy | Proposed trigger | Required evidence and result |
| --- | --- | --- |
| Reviewer completion | First fresh idle observation after its attributable verdict | Explicit final verdict from that session's current review episode, no question/tools/open owned work, and all lifecycle guards; request end without the legacy aging delay. |
| One-shot completion | First idle AFTER a verified started/completed main turn | A declared one-shot launch and attributable completion, not initial startup idle, an old reply or a delegate's response; all lifecycle guards still apply. |
| Builder completion | Idle after its owned PR is verified merged or closed | Authenticated ownership plus current PR outcome as lifecycle evidence only, complete published/contained work and clean, unstashed, non-operation git state; neither merged nor closed alone proves work is disposable or authorizes disposal. |
| Agent-error recovery | Fresh supported recoverable fault | Bounded generic recovery adapter, only once implemented and separately authorized; unknown fault or permission/sign-in question is not an automatic retry. On verified failure, propose end only with separate end authority and preservation evidence, then notify its lead. |
| Stale session | Currentness expires, then one bounded native probe fails | Mark unresponsive; tell the authenticated lead that a successor is needed. Requesting a successor does not launch one or transfer work. |
| [Queue backlog][backlog] | Configured digest/notice/alarm threshold crossed | Emit one deduplicated exception through existing authorized delivery policy; no recursive wake, new owner pager or unbounded message retries. |

Leads, person sessions, unknown roles, explicit KEEP/private/held sessions and
the caller's own protected session do not become disposable. A non-lead role is
not proof that a session is not a coordinator. Re-read all protection and
launch-provenance evidence immediately before effects; missing means KEEP.
Unknown work, PR ownership, completion, stop-intent or containment evidence
also means KEEP, including Agent-error sessions.

The present reaper policy uses 30-minute builder/60-minute reviewer idle ages
and a one-local-reviewer reserve. Those remain unchanged in S3b. The umbrella's
immediate verdict-idle/one-shot target requires a separately reviewed policy
migration, explicitly covering thresholds and reserve semantics; this design
does not silently reinterpret the current policy or enable new defaults.

Completion status (G5, #4887): the one-shot row and an idle-end for reviewers
are partly met by `EndWhenIdleService` (#5650), outside the reaper. It ends a
`--end-when-idle` launch at its first quiet idle after observed work, held 30
seconds, and only while that launch's own provenance binds the session's
current process, so startup idle and resumed sessions never qualify. It
observes work and quiet only: it does not verify that the main turn completed
or hold for an expected reply, so completion 2a is partial (#5650 shipped flag
persistence only; see [launcher parity §4.6](native-launcher.md#46-end-when-idle-but-not-while-awaiting-an-answer)).

It ends a reviewer an agent launched (never a resume or a lead) once it has
been quiet for 10 minutes after observed work. A reviewer launched with
`endWhenIdle: false` gets no hold. An eligible explicit `--end-when-idle`
takes the 30-second path, which wins over the 10-minute fallback; an eligible
reviewer idle with agent-error attention still gets 10 minutes. Both run unless
`agents.endWhenIdle.enabled` is stated false (Chief S53/S54).

The reaper's 60-minute reviewer age and one-reviewer reserve are dry-run reaper
policy only, not a backstop: `SessionReaperService` stops no session, and
`EndWhenIdleService` does not apply the reserve. Ending a reviewer at its
verdict, rather than after the quiet hold, needs a verdict source attributable
to the session's current review episode. It remains gated with G6.

Builder PR evidence is authenticated lifecycle input only, never effect authority.
PR/CI interpretation, review, receipts, arming and merging remain repo-side,
not an engine-owned automation loop.

The engine's generic **notify session** hook is an interface only here: an
authorized caller names an exact session and bounded notice through the existing
audited delivery boundary. It adds no CI policy, repository credentials, arming
or merge capability to the engine. Repo-side orchestration may use that same
interface; its CI-loop design follows the reaper slices and is not specified here.

### Stale-policy evaluator (second policy slice)

`Host/Supervision/StaleSessionPolicy` is a pure evaluator, not activation.
It delegates all six state names, identity/currentness validation and state age
to `SessionHealthState.Reduce`; it does not classify raw session display fields.
The caller supplies the prior immutable health state, exact identity and verified
observation. The constructor accepts a threshold from one second to one day.
Only current state with a known age can propose an action: an aged Agent-error
proposes a native probe; an aged Unresponsive state, already backed by explicit
bounded-probe exhaustion, proposes a stale mark and a lead notice. Other states
propose nothing. Unknown, stale, held, incomplete or conflicting mid-turn facts
block planning, even when the last verified state was Unresponsive.

The result contains the reducer's health/age projection and a proposed next action.
Evaluation neither probes nor notifies: there are no effect callbacks, session
mutations, timers, tasks, credentials or runtime callers. Repeated evaluation is
not dispatch or durable deduplication. A future executor must revalidate current
evidence, protection and authenticated ownership, persist/reconcile bounded
episode intents and use the separately authorized generic action boundary.
After a source restart or clock rollback, the reducer can retain a null state age
until the state changes; planning stays blocked. The wiring slice must reconcile
that evidence discontinuity rather than supply a fabricated age.

**Reaper dry-run composition:** with `reaper.stalePolicy` (default off), the
session reaper passes each cycle's verified health facts through the shared dry-run
planner at a 15-minute threshold on the reaper's one-minute cadence. Receipts
record state, currentness, age, next action and intents; no effects are dispatched.
Disabling the policy, unverified or lost evidence, or
a cycle without a written receipt discards the prior states, reconciling the
discontinuity rather than carrying an age across it.

**Native producer:** read-only evidence binds a recorded launch UUID, exact live PID/UTC
start and stable runtime UUID. Missing/expired/revoked/adopted/unbound credentials,
incomplete transcripts or unsupported agents stay unknown; work/questions/classified
parser faults exclude idle, and watchdog/Ending proves neither probe exhaustion nor exit.
Accepted native boundaries, separate from reduction time, restart but never backdate age.
Acquisition keeps its start timestamp/two-minute budget, non-overlap and cancellation.
Probes precede discovery outside credential locks; snapshots revalidate metadata only.
With stalePolicy off, no health acquisition, probes or health fields.
Retention caps are 256 files/16 MiB/seven days (about 4.3 hours at one/minute).

**Runtime effects remain outside this slice:** no probe executor, wire or
`fleet.list` `since`/`secondsInState` changes, second timer, borrowed credential or HA fallback.
Roster/app visibility, role policies, recovery, backlog supervision and atomic caps remain open.

No automatic agent-error end bypasses an unresolved work-preservation check.
[Recovery work][recovery-a], [its continuation][recovery-b] and
[stuck Stop][stuck-stop] must compose with the same native identity/evidence
rule. When Stop cannot verify quiescence, keep an unknown/ending outcome and
its occupied capacity; do not claim ended, retry blindly or kill another PID.

## Action boundary, recovery and caps

Pure evaluation produces an intent containing policy/episode, exact target
incarnation, evidence revision and proposed operation. The executor rechecks
freshness, protection, the authenticated launch relationship, action scope,
grant validity and kill epoch, then uses the existing audited lifecycle path.
Being host code, a relay reader or a recorded role grants no new principal.
If that path cannot authorize a supervisor intent, the result is blocked:
adding such an adapter is separately reviewed work, not borrowing a person's,
an agent's or a script's credential. Trust and kill switches stay person-only.

Persist the intent before effects. Replays use the same idempotency identity;
an unknown accepted outcome is reconciled, not reissued as a fresh stop.
Host restart, network loss and uncertain delivery never replay terminal effects
or spend a second recovery/launch grant. The existing same-process fencing,
stop confirmation/provenance, legacy-bridge guards and audit remain mandatory.
This design authorizes neither a fabricated confirmation nor force termination.

**Audited adapter seam:** `SupervisorActionAdapter` is the sole supervisor action
entry point, with `reaper.supervisorActions` default off and strict boolean parsing.
Off refuses and logs every request to the host log without consuming shared audit
quota. On still refuses without a separately
implemented native boundary: the switch is not provenance, a grant or Stop authority.
The adapter writes an `AgentAuditLog` intent before dispatch and a correlated
refused/requested/verified/unknown outcome afterward. A failed intent write blocks
dispatch; a failed outcome write reports unknown, retaining the intent. Boundary
exceptions/cancellation remain visible and are audited as unknown, never retried.
Throwing audit callbacks follow the same failed-write contract; diagnostic log
failures cannot change an action result or replace the original exception.
These diagnostic rows are not lifecycle gate receipts or proof of process exit.
**Stale notice (G2):** the only boundary is SupervisorNoticeBoundary, which files
a host system notice to the stalled session and refuses End, Recover and Probe.
With stalePolicy and supervisorActions both on, a lead-notice plan's
notify-session intent files one notice per stale episode; nothing is marked or ended.
The episode id hashes the session's native state start, kind, launch and exact
process, never the host run or host entry time, so after a restart the lane journal's
keyed notice id answers Known instead of sending again. Without a native start no
notice is sent. Other planners remain dry-run; authority checks and
immediate-completion migration remain separately reviewed work.
**Unresponsive evidence (G4a):** with stalePolicy and `reaper.unresponsiveEvidence`
(default off) both on, the native producer marks a Working turn Unresponsive when
neither its last progress nor its newest transcript record has moved for
`reaper.unresponsiveQuietMinutes` (whole minutes 1-1440, default 10), it has no running
tool, background work, question or error, and the next reaper pass, within 20 minutes,
finds the same PID, process start and transcript times. That unchanged reconfirmation is
the bounded probe: nothing is typed or sent. Model and hook records count as transcript
records (#9766). Only a pass whose discovery checks all held can be the first sighting, and
each pass carries its own revision, so the mark lands on the reconfirming pass even when
the session list has not changed. The state starts at the stalled transcript
time, so a host restart reconfirms once and names the same episode. The mark only feeds
the G2 notice; it never ends or kills a session.
**Backlog notice (G3):** with stalePolicy and supervisorActions both on, each pass reads
every observed session's lane backlog. When BacklogPolicy finds it Overloaded (15
queued, or the oldest older than 30 minutes, on evidence under 90 seconds old), the
same boundary files one host notice to that session. The notice id hashes the
profile, session and oldest undelivered message id, so it repeats neither on later
passes nor after a restart; once that message is delivered, a new overload is a new
notice. Unavailable or stale backlog evidence, or backing-up below overload, sends nothing.

Recovery/probing has bounded attempts, concurrency and backoff per episode.
The initial proposal is one probe, at most ten seconds, after 60 seconds of
unverified liveness; tune with evidence before activation. A long-idle session
with fresh native liveness is not stale. A probe cannot type, answer, restart
a host or mutate credentials. One failed approved recovery records why and
escalates to the lead; no indefinite model/token retry loop is introduced.

Role caps are launch admission, not post-launch cleanup. A roster count followed
by launch races across hosts and is insufficient. A later slice must reserve
an account/role slot atomically before launch, bind it to a unique launch intent,
and reconcile reservations with verified starts/ends. A reservation is capacity,
not authority to launch or stop. Existing person-issued capped/audited/revocable
launch permissions and host safety checks still apply.

An unstarted reservation may expire only when its launch is proven aborted;
lease expiry or an offline host never releases a running/unknown session slot.
Concurrent starts, ambiguous responses, restarts and host departure must not
overshoot the cap. Until a protected atomic admission path exists, no fleet-wide
cap-enforcement claim is made; an enabled enforced cap must refuse managed
launches rather than pretend a cached count is an admission transaction.

## Visibility, budgets and failure behavior

Publish state age, evidence age, role trust, next proposed action, outcome/reason
and last successful supervisor pass as a compact roster projection; any new
wire fields need a versioned compatibility slice, not this document.
The app renders an exceptions list: blocked/unknown actions, failed recovery,
stale supervision and backlog. Successful routine ticks do not wake models.
Lead notices require a verified launch owner and existing delivery authority;
unknown ownership or a refused send remains visible, never guessed or sent
through HA. This note does not implement paging or notification changes.

Bound journal size, retained episodes, per-pass work, pending probes and digest
rates. Coalesce by episode/severity and apply backpressure; one stalled worker
must not block reading other sessions. Expose read/evaluation latency, cache age,
probe budget, unknown outcomes and cap reservations without prompt content.
The target read latency is sub-second; neither it nor the within-minutes
detection objective is proven by a healthy relay alone.

## Delivery sequence and proof

All slices stay under 400 WHOLE changed lines, including tests/docs, unless an
exact-head exception is approved. Use independent PRs off main where possible;
if a dependency is unavoidable, wait for it to land or use a plain base chain,
never native stack registration. Quality owns gates, independent receipts,
arming and merges. A docs merge or green dry-run CI is not live activation.

1. **Design first (this note):** agree states, ownership, failure boundaries and
   slice order under the umbrella; leave F8 interim work in place.
2. **First policy slice, S3b:** the existing dry-run service candidate contributes
   atomic receipts, two-minute bounded config/snapshot acquisition, non-overlap
   after timeout and shutdown cancellation. It has no stop adapter, leaves native
   roles/stop intents unproved and keeps every real session, even with live set.
   A settled pass now waits for a session change, the next idle or verdict
   threshold or a 15-minute bound, never more often than once a minute; failed
   passes and the stale planner keep the one-minute pass. This establishes a
   dry-run tick, not end-to-end supervisor acceptance.
3. **Native evidence and common scheduler:** gather verifiable roles, current
   turn/verdict, custody, git/PR state, launch ownership and durable stop intents.
   Move the prototype policy under one supervisor scheduler; do not retain two
   independent timers or executors. Test unknown evidence as KEEP before effects.
   `SessionEvidenceGatherer` is evidence only. The reaper's dry-run cycle is the
   one supervisor scheduler: with `reaper.stalePolicy` on, each cycle drives one
   gatherer tick over the native health facts it captured, and the stale planner
   plans from the published snapshot; the gatherer runs no timer of its own. Each
   tick reads every listed session within one shared deadline, publishes an
   immutable snapshot through `SessionHealthState`, and leaves failed, empty or
   overrunning reads Unknown. A read still running from an
   earlier tick is counted as pending, never stacked; it takes no action. Each read
   has its own cancellation source, and an overrun or caller cancellation reaches
   each through an independent `CancelAsync`, so a blocking callback cannot hold
   another read, the tick or the caller.
   An interrupted tick, a failed or unreceipted cycle, or a cycle with the policy
   off invalidates the published snapshot's currentness, preserving last-known
   kinds and verification times rather than reporting sessions ended. No age is
   available while evidence is Unknown, and only a Current state carries into the
   next tick, so no state age crosses a gap.
   Failed discovery and cancellation still propagate to the caller; invalidation
   does not advance the last successful tick or its timestamp. A later successful
   tick can establish Current evidence again.
   A null discovery collection or null identity is failed discovery, not an empty
   or partial roster: reject the tick before starting reads and retain the prior
   sessions as Unknown. An explicitly empty collection remains a valid empty roster.
4. **Audited action adapter and policy migration:** separately review provenance,
   replay, same-process quiescence and the immediate-completion threshold change;
   include Agent-error/idle-reader Stop cases. Ship default-off with dry-run/live
   agreement evidence, not an enabled flag or a claim that Stop is repaired.
5. **Additional policies:** bounded recovery/stale probes, backlog exceptions and
   atomic role-cap admission, in bounded independently reviewed cuts.
6. **Canary and interim retirement:** require separately approved canary scope,
   two-family exact-head reviews for sensitive changes, rollback and zero wrong
   targets. Remove each interim observer only after its native replacement has
   equivalent evidence and an accepted off-host failure observer.

Tests-first proof uses fake clocks, snapshots, lifecycle adapters and process
identities. Cover old/delegate verdicts, startup idle, closed PR with dirty work,
unknown roles/custody, stale/partial discovery, PID reuse, missing authority,
expired grants, kill-switch refusal, duplicate/unknown intents, journal restart,
recovery failure, held Stop, simultaneous cap reservations and offline capacity.
No fake accepted stop is evidence of real process exit. Later approved disposable
canary evidence must prove bounded detection, no duplicate/wrong-session effects,
accurate occupied slots and responsive reads without waking models.

[supervisor]: https://github.com/danswett/agent-bridge/issues/4887
[retirement]: https://github.com/danswett/agent-bridge/issues/1396
[reads]: https://github.com/danswett/agent-bridge/issues/4801
[s3a]: https://github.com/danswett/agent-bridge/pull/3014
[s3b]: https://github.com/danswett/agent-bridge/pull/4881
[recovery-a]: https://github.com/danswett/agent-bridge/issues/4863
[recovery-b]: https://github.com/danswett/agent-bridge/issues/4878
[backlog]: https://github.com/danswett/agent-bridge/issues/4877
[stuck-stop]: https://github.com/danswett/agent-bridge/issues/2910
