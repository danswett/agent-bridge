# Retire the F-chain into native commands and app views

Design-only for [5538][issue], under [Fleet retirement][epic].
No script, caller, workflow, grant, flag, cap or installed state changes here.
The mapping covers F1-F9, including both uses of F9, and the Chief watcher.
It proposes cutover dependencies, not a new Product rank or runtime permission.

## Boundary and evidence

The [owner's engine correction][boundary] and [blueprint-pack decision][pack]
win over older "everything in the engine" wording:

- **Engine:** generic session health, usage, roster, messaging, launch/end,
  assignment and protected durable claims. Machine effects run on the target
  installed host; shared coordination belongs behind the relay.
- **Blueprint pack:** repository-specific PR/CI interpretation, review policy,
  receipts, arming, reruns, failure routing and slice/brief policy. Native
  repo-side code belongs in `tools/AgentBridge.Quality`, with workflows/config
  in agent-bridge that can be stamped onto another repository.
- **App:** exposes engine state and proposed pack-backed views; rendering a
  PR or button does not move its policy or publication authority into the host.
  No replacement requires a slipgates-fleet runtime checkout or a new wrapper.

[The canonical engine map][map] owns component boundaries and current custody;
[the script inventory][inventory] owns per-file deletion evidence.
This is not another live status ledger or a replacement for either.
Existing CLI/Quality names below were checked in agent-bridge at
[6f1adf162][source]. **Existing** means source exists, not installed parity.
**Proposed** names an app view or native responsibility, not a callable verb.
Use direct installed native commands, never a script that invokes them.

## F-chain replacement map

Host names below are `agent-bridge-host` verbs; Quality names are commands of
the native `agent-bridge-quality` tool. Options and admission remain owned by
[native launch][launcher] and the individual command contracts.

| Step / responsibility | Native command or app-view destination | What remains to cut over |
| --- | --- | --- |
| F1 telemetry and meter | Existing app Usage view and host usage reads; existing Quality `red-minutes` for CI evidence; proposed pack KPI view | Split host usage from repository KPIs/GitHub call metering. Preserve source, freshness, missing/error and account scope; no invented dollar-spend figure. |
| F2 event pump | Existing Quality `wake-watch` and host `send --session-id`; proposed pack event-consumer view | Prove provider event/cursor and notification parity. CI interpretation stays pack-side; delivery targets an exact session ID. A wake acceptance is not final delivery. |
| F3 messenger and roster | Existing host `send --session-id`, `sessions find --session-id`, `fleet list` | Cut callers to ID addressing with bounded results and explicit uncertainty. Display names/discovery candidates never confer holder authority or become send targets. |
| F4 merge shepherd | Existing Quality `merge-rule`; proposed pack merge-queue view/native shepherd action | Evaluation alone is not arm/merge parity. Keep exact-head gates, independent reads and Quality holds; only the approved Quality/Chief path arms or merges. |
| F5 main guardian | Proposed pack main-health view/native rerun-once action; existing Quality CI evidence commands | Preserve the [rerun-once-only direction][authority] and durable once-per-action exclusion. Quarantine and automatic revert remain OFF; `rerun-known-flakes` is not proof of main-rerun parity. |
| F6 review orchestration | Proposed app Review queue backed by engine assignment/claims and pack receipt policy; existing Quality `post-receipt` | Native reader admission/execution and exact-head family policy need separate parity. Keep original FULL verdicts and approved publication custody; author self-review never substitutes. |
| F7 dispatcher and end requests | Existing host `fleet options`, `fleet launch`, `launches status`, `fleet end`; proposed Backlog/Assignments view | Pack selects ready slices, builds briefs and interprets labels; engine admits effects and retains correlated outcomes. Project ordering, durable claims and all-caller exclusion must be proven before automatic placement. |
| F8 governor and reaper | Existing Usage/Fleet views and host `fleet end`; proposed native generic-health/reaper policy | Budget/PR hygiene stays pack-side; host owns health and end effects. Preserve work, private/held custody and waiting-on-question state. Idle or missing roster rows alone never prove safe ending. |
| F9 keeper / succession | Proposed app Role-seat/Handover view backed by engine fenced claims and lifecycle | Requires confirmed-stop, retained messaging outcomes and protected handover. Role-ID routing is decided, not proof of shipped holder resolution; new grants/autonomous succession are not authorized here. |
| F9 reclamation | Proposed Workspace retirement view: host workspace inventory/effects, pack PR association | Placement detail remains OPEN in the canonical map. Proposed split follows the boundary, not a new implementation: live writer/open-PR checks precede any separately authorized, exact-path cleanup. |

F7 uses the [approved Project fields][rank]: product-only backlog, `Priority`,
numeric **epic-only** `Rank` (ascending), then issue number; slices inherit
their epic's rank. Unreadable, malformed or misconfigured input admits nothing,
not an empty ready queue. Proven-unranked slices follow ranked slices; unknown
rank input is not proof of unranked work. No board or pace changes here.
The [F7 authority decision][authority] is gated direction, not activation:
contract/native-launch prerequisites and a separate go-live order still apply.

### Chief watcher responsibilities

The watcher is not a tenth engine service. Its existing responsibilities split:

| Watcher responsibility | Replacement surface / boundary |
| --- | --- |
| Roster cache, session-health/idle alarms and builder-floor nudge | Fleet/Health view and native generic session watch; builder-floor, merge-stall and queue policy remain pack-side. |
| Idle reaper (ending, not an alarm) | Host `fleet end` plus F8 native reaper policy, preserving work/custody and pending questions. Retire the watcher's ender in Phase 4 only when native end/reaper parity and exclusive effect ownership are proven. |
| PR discovery, owner resolution, red/conflict/thread routing | Proposed pack Review/Build queue view and native provider adapters; engine only delivers the result to a verified exact session ID. |
| Auto-readers | F6 assignment/launch plus pack readiness/family policy, preserving the [watcher-launched-reader rule][readers] until its replacement is explicitly admitted. |
| Main/cancelled-only reruns, arm/merge, verdict carry | Pack-side native actions and approved publisher route. Cancelled-only rerun replacement and receipt representation remain OPEN; no implicit F5 expansion or new poster. |

## Where it runs, node loss and state

The generic engine runs on installed hosts plus the product's relay-backed
coordination service. Repo-specific actions run in repository automation or a
scoped native pack executor on any eligible node, never a named coordinator VM.
The app is a client, not the scheduler's durable owner.

When an executor leaves, another eligible node may resume **observation** from
verified durable evidence. It cannot infer a free claim, completed send, stopped
session or no-effect failure from absence, timeout or an expired lease.
Effects remain fenced at the receiving host and require original
request/intent correlation plus independently valid authority.

Shared jobs, assignments, claims and fences use the [protected engine-state
boundary][state]; its detailed schema/host join is still a proposal.
Host request/result records retain target-local effect evidence; repository
PR/check/receipt facts remain in their provider's authoritative records.
Proposed pack cursors/action identities must be durably correlated to those
records, not only an executor's memory or a new OneDrive/Git ownership ledger.
Unknown commits/outcomes retain reservations; unavailable or unverified state
means HOLD, never an empty replacement store or automatic replay.
Migration must reconcile legacy records without resetting consumed one-shot
keys, rewriting audit history or deleting unresolved/private evidence.

## What is dropped, and what is not

- Drop F-numbered scheduled scripts/services as fleet runtime dependencies,
  HA/MQTT launch slots and Fleet-checkout bootstrap once their callers retire.
  Do not retain `.ps1`, embedded PowerShell, CMD/VBS chains or new wrappers
  that merely invoke native executables.
- Drop duplicate local/OneDrive launch, claim and ownership ledgers as authority
  **only after** verified native-state migration; retain audit/evidence under
  its existing protection and retention contract.
- Drop display-name addressing and machine-pinned coordinator ownership.
  Keep discovery separate from verified session/seat identity.
- Exclude unattended quarantine/revert and autonomous succession from this
  retirement cut. Do not silently enable them because native code exists.
- Keep exact-head receipts, family rules, Quality judgment/holds, publication
  roles, grant caps/audit/revocation, person-only trust and permissions,
  capacity checks, kill switches, explicit refusal and no-retry uncertainty.
  No flags, role grants, host repairs or process/task deletion follow here.

## Proposed cutover order and rollback

This is a dependency order. Independent surfaces may proceed in parallel;
each cut has its own canonical issue, sole writer and measured WHOLE.
Do not import an open sibling PR or create a second implementation.
The [owner's native-command sequence][native] remains: native docs/callers,
person-approved per-host grant/native launch-end setup, then HA launch retirement.
Already proven send/find/list paths need no new blanket documentation hold.

| Phase | Admission evidence before cutover | Reversal on failure |
| --- | --- | --- |
| 1. Record each contract and native gap | Complete F/Watcher responsibility and caller inventory; native source/options and explicit missing parity. | Leave that surface's current callers unchanged; no new script/wrapper. Documentation can land independently. |
| 2. Prove native observation and notification | F1/F3, generic health and F2 notification: fake positive/negative contracts; separate authorized disposable-Azure-VM proof for installed delivery and node loss. | Stop the failed caller cut; retain original IDs/results and explicit unknowns. No blind resend or HA fallback after refusal. |
| 3. Admit protected state and lifecycle | Accepted state/CAS/fencing/host join, restart/revocation/all-caller exclusion; person-approved grant setup and native launch/end parity. | Disable new effect admission, reconcile the original intent. Never clear a claim, renew authority or start a replacement to make rollback look green. |
| 4. Cut F6/F7/F8, then keeper when admitted | Assignment/reader/brief parity, Project input, safe idle/end and handover evidence. Before admitting native reaper effects, fence/quiesce and retire the watcher's idle-ender. Separate go-live decision; preserve family/custody rules. | Pause new assignment/effects; keep in-flight ownership and pending questions. Resume only from verified retained evidence, not fresh IDs; never reactivate both enders. |
| 5. Replace repo-side watcher/F4/F5 jobs | Native pack provider/action parity, exact-head receipts, holds, bounded rerun exclusion and approved publisher authority; accepted [provider/person contracts][portable]. | Disable the new action executor. Restore a prior approved caller only after proven quiescence/fencing and retained-state compatibility; never run old/new effect writers together. |
| 6. Retire HA/scripts and the Fleet dependency | All affected callers cut, installed tasks/copies separately reconciled, rollback/evidence retained, beta acceptance independently commissioned. | Halt cleanup if any dependency remains. Restore only explicitly authorized compatible artifacts; otherwise HOLD. No automatic reinstall, task repair or broad deletion. |

Rollback is first **stop admitting new effects**, not replay the old chain.
Exclusive effect ownership applies in every phase, including the watcher-to-F8
idle-reaper cut; an observation-only shadow must never admit end effects.
A lost acknowledgment, missing node or failed state read cannot establish
quiescence. Preserve original bindings and report the blocker to the lead;
person-only trust/grant/host changes stay with the person.

## Gap slices found on Dec 13, 23:30 PT

Reconciled against today's state; this adds no step to the map above. Done:
native launch, end, send, find and list; roster names (#7232); the idle end of
an agent-launched reviewer (#7165). In PR: the roles view (#7260), seat
succession (#7238), the launch-request index (#7264, #7265, #7270), switch
health (#7266), adoption and inbox hand-over (#7267, #7268), hint handling
(#7269). Designed, not started: reader launch and claims (F6), placement (F7),
reaper host integration (F8), role send ([role-ids](role-ids.md)). The
slices below are in no design; lanes are proposals and Engineering rules.

| Gap | Outcome | Proposed lane |
| --- | --- | --- |
| Review per PR head (F6 names launch, claims and policy, not the trigger or the record) | A new head starts one reader per required family; a changed head makes the old read stale; each reader's final verdict is a durable record bound to the exact head, each reader posts its own receipt and exact-head status, then ends when its record is written, and a `NOT CLEAN` record reaches the PR owner's session. Quality verifies, gates and arms. | ROSTER (record), NATIVE (launch) |
| Head change as a trigger (no design says how the host learns of a new head without polling GitHub) | One owner-approved source of head changes; Engineering rules on it. | Engineering |
| Built-in coordinator role (the supervisor covers generic idle and stall health; builder floor, merge-stall and nudges stay pack-side) | A beta user's fleet gets the coordinator's nudges, stall and health reports from the product, report-only first. | MESSAGING |
| `CURRENT-IDS.txt` retirement (role send is designed; its replacement for the file is not) | The file is generated from the roles view, then removed once role send is live. | CI |
| Claims across a host update (supervisor and index designs do not say seats and claims survive the switch) | An update keeps every seat and claim, proven by a restart test. | UPDATES |

## Evidence for later implementation cuts

Use focused fake tests first: scope mismatch, stale fence, duplicate intent,
lost commit/ack, restart after intent, malformed/partial provider pages,
unranked-versus-unreadable rank, revoked/exhausted grant, unsafe end and changed review head.
Each effect test proves zero extra launch/send/end/arm/rerun admissions.
Verify native exit/JSON failures propagate rather than becoming success or zero.
Installed parity, node-loss and beta acceptance belong to separately authorized
disposable Azure VM work, never live-person-machine experiments or load tests.
No implementation, runtime parity, caller retirement or beta PASS is claimed
by this design. Open provider/receipt/reclamation details stay with their
canonical contracts; they are not permission to guess an API.

[issue]: https://github.com/danswett/agent-bridge/issues/5538
[epic]: https://github.com/danswett/agent-bridge/issues/5434
[boundary]: https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349
[pack]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-engine-boundary-blueprint-pack
[map]: https://github.com/danswett/slipgates-fleet/blob/main/docs/design/f-lane-engine-map.md#the-two-homes
[inventory]: ../beta-exit-powershell-inventory.md
[source]: https://github.com/danswett/agent-bridge/commit/6f1adf162a7b85bb38960654157c21d7edb8c969
[launcher]: native-launcher.md
[authority]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-f-lane-authority
[rank]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-5-f7-numeric-rank
[readers]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#watcher-launched-readers
[state]: https://github.com/danswett/slipgates-fleet/blob/main/docs/design/native-fleet-state-contract.md#decided-boundary-and-prior-art
[native]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#native-fleet-commands
[portable]: https://github.com/danswett/slipgates-fleet/blob/main/docs/design/portable-fleet.md
