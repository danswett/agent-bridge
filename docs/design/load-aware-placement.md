# Live load-aware launch placement

**DESIGN ONLY.** No code, test, setting, permission, deployment or mode change.
Part of the open [load-feed migration issue][feed]; the open [native client feed][client]
is a downstream consumer, not the placement engine. This plan implements the owner's
Nov 30 20:04 PT direction: targets follow live load and health, not remembered
machine state or periodic placement checks. Source baseline: Bridge
`73e08f0b10b58547a6dc96eaf06921fe1f88bcc4`, Dec 4, 2026 PT.

## Home and existing work

The [engine-boundary decision][boundary] puts generic placement, launch admission
and durable coordination in the **agent-bridge app engine**, implemented by host
and relay services. PR/CI interpretation, briefs and builder-demand policy belong
in a stampable blueprint workflow, not the generic engine. Fleet is retiring:
only temporary argument/result adapters belong there; no new fleet placement daemon.

[FleetPlacement](fleet-placement.md) and `FleetAutoLaunch` already select
`fleet launch --target auto` from authenticated host probes. Preserve the pure
ranker, exact device-ID binding, request deduplication, final chosen-host recheck
and no-fallback-on-refusal/uncertainty rules. Replace the probe's *measurement
source* with the verified roster read model; do not add a competing picker.
Authoritative launch/offer checks remain separate from informational health.
The [roster contract](roster-contract.md) forbids consumers repairing missing facts
with HA, files or per-machine side reads.

Historical [heartbeat writer][heartbeat] and [fast collector][collector] are
merged Fleet PRs, not current writers or a live-feed prerequisite. Their
[heartbeat issue][old-feed] is closed. [Reader v1.2][spec] lives on the closed
HA-signals issue; its [machine-free correction][machine-free] allows the comparison
on any available live node. The [fleet reader][reader] is migration/reference
code, not authority to revive HA or its old watchdog/timer proposals.

## Live record and freshness

Extend the signed machine **health record**, not a session row or HA sensor.
[MachineHealth](../protocol/roster.md) currently carries only
host version/update state; load below is **proposed**, not a shipped API.
Reuse the existing [MachineLoad sampler/units](../protocol/v1-machine-load.md)
and `FleetLoadRecord`; do not collect a second process snapshot.

| Proposed member | Producer / meaning |
|---|---|
| Envelope `machine`, host epoch, sequence, record `at` | Existing signed registry identity/order; exact device ID, never a display name. Scope/generation/revision/completeness come from the verified roster view. |
| `health.load.version`, `observedAt`, state, `windowMs`, `ageMs`, `staleAfterMs` | Versioned totals projection; original sampler time, positive measurement window/validity, nonnegative producer age; fresh/partial/stale/unavailable, never heartbeat time masquerading as a sample. |
| `cpuPercent`, `cpuPeakPercent`, `cores` | Finite 0..100 interval mean/peak, positive logical core count; retain actual sample window rather than relabel a 5-second observation as a 10-second mean. |
| `availableMemoryMiB`, `sessions` | Nonnegative available memory and complete live-session count; bytes to MiB exactly as `FleetLoadRecord.From`. Truncated session rows cannot prove the count. |
| `runQueue`, `runQueueAvg`, `runQueueMax` | Nonnegative, finite where fractional, unnormalized logical-core queue figures; rank/fullness use average divided by positive cores, never maximum. |
| Joined eligibility observations, outside `health.load` | Person-set machine role/protection, discovery hold, launch availability and existing launch offers, each with its own observation/revision. L2c-L2e supply the missing roster facts; missing is unproved, not eligible. |
| Joined capacity observations, outside `health.load` | L2d supplies complete sessions by state/role; L4c projects pending requests/recent failures from authoritative request/lifecycle records. Not inferred from a short list or names. |

The numerical field names preserve the existing v1 reader adapter; the containing
wire shape/capability requires L1 below. Unknown values stay absent/null, never
zero. Reject duplicate/unknown fields, invalid ranges/times, nonfinite numbers,
identity mismatches and unsupported versions before use, with a fixed diagnostic.
Known zero is retained. Partial required data excludes a placement candidate.

**L1 numeric-encoding prerequisite:** `FleetRecordSigning.CanonicalBytes` and
the PWA `fleet-registry-reader.js` canonicalizer accept only Int64 JSON integers.
Fractional source totals such as CPU 54.25 or queue average 1.5 cannot be copied
directly into signed `health.load`. Before L2a publishes, L1 must specify compatible
encoding (such as scaled integers with explicit units, scale, rounding and
range/overflow rules), or explicitly negotiate a canonicalization revision.
The choice remains **OPEN**. Shared host/PWA signing and verification vectors must
prove matching canonical bytes for fractional source samples, null vs zero and
numeric boundaries/overflow before publication.

Accept only same-account, pinned serving host signatures under existing
`AcceptHostSign`, capability and sharing gates. A signature does not grant launch
rights. Preserve disconnect/revocation/replay and page-generation fences.
Machine totals only: no session load rows, IDs, PIDs, paths, names, commands,
prompts, transcripts or credentials in this projection or its diagnostics.
The [relay numerical clearance][clearance] does not silently widen disclosure:
**OPEN L1:** settle the explicit load-sharing capability/consent and authorized
account/project projection; new sharing defaults OFF under the roster contract.
Local pipe `load.get` exposes narrower figures, not CPU/memory; do not widen it.
The last two table rows are separate roster-contract facts, not new load totals.
L5a matches the exact requested agent/model/profile/settings/workspace against
fresh declared offers and these facts; final grant/workspace admission remains
authoritative. Until their producers/projections land, dependent decisions HOLD.

Freshness is checked on each decision and again at dispatch, not by a polling
schedule. Use original sample age plus transport/cache residence and declared
validity, with the stricter producer/consumer window winning. Today MachineLoad
uses a 15-second stale boundary and the native picker uses 15 seconds; the
historical reader's 30 seconds and health metadata's 60 seconds cannot extend
that launch window. Validate source clock bounds; a future/unverifiable timestamp
cannot earn extra lifetime. Reconnect, signature loss, incomplete view or sequence
gap invalidates dependent evidence until an authenticated complete snapshot.
Duplicate samples never advance hysteresis; identity/epoch changes reset it.

Sampler cadence is measurement only. Load, eligibility, roster, session-end,
request-outcome and start-slot-release events drive reevaluation; coalesce within
existing publication bounds. A heartbeat neither renews load age nor triggers
work merely because an interval elapsed. Demand observes current freshness even
when no invalidation event has fired. Feed failure yields an explicit HOLD/refusal,
not a cached machine list, HA fallback, credential repair or alternate launch.

## Shadow, comparison and controlled gating

Keep `loadReaderMode=shadow` unchanged. Shadow evaluates the verified live feed
and records candidate reasons, sample identity/age, policy/limits version and
counterfactual choice alongside the existing decision. It **never reserves or
launches**, and a shadow disagreement cannot change targets or builder counts.
No prompts or private request bindings go in comparison logs.

Port the v1.2 behavioral fixtures: consecutive CPU/memory/queue breaches, reset
on a passing distinct sample, reopen requiring all relevant passes, pending cost,
two failures among five launches, unknown/stale handling and degraded margins.
Do not equate fixture parity with approval of historical gates. The current
[owner load rule][load-rule] makes **queue average/core >1 the only fullness
test**; CPU >85% sustained is a warning, not a gate. Keep native ranking
queue/core, CPU, known sessions, ordinal ID. Exactly one is not full; valid high
CPU does not exclude a candidate. Missing required queue/CPU/session facts do.

**OPEN L3:** reconcile the historical CPU/memory hysteresis/degraded policy with
that current rule before production. `docs/fleet-load-limits.json` lacks required
v1.2 reopen/consecutive/pending/degraded keys; it is not a complete reader config.
Engineering owns schema, SRE proposes values, the lead secures required policy
rulings. Version and validate one limits set, retain its last-good revision with
an alert, and HOLD with no valid policy; no silent defaults or private overrides.
If L3 retains hysteresis, L4b owns its durable reader state: policy revision,
device/host epoch, last sample key, consecutive counts and last-good reading.
CAS/fencing advances a distinct sample once across coordinators/restarts, in the
same transaction as selection. Shadow state has an isolated non-effectful namespace.

SRE's **one-hour comparison** pairs hand observations and the feed at **10 sample
times**: CPU within **10 percentage points**, free memory within **1 GB**, queue
average within **1**, sessions **equal** ([exact criteria][spec]). Name the
available live node, units, actual sample times/ages and each result; no fixed
machine assignment. SRE must resolve GB/GiB and sampling-window alignment before
collection. Missing pairs fail completeness, not count as matching zeros.
Hand readings remain the source of truth until SRE records a pass.
This design authorizes no comparison run on the owner's/live machines.

Cutover additionally requires merged L1-L7 and all their prerequisites, signed/privacy/ordering fixtures,
restart/concurrent-reservation/uncertain-outcome proofs, explained shadow
disagreements and the L3 ruling. **OPEN:** SRE/Quality/lead record the approved
comparison environment and sufficient shadow coverage; no invented tolerance or
automatic one-hour activation. The authorized operator separately changes mode
after the existing launch/rollout gates; this document grants no enablement.
Rollback suppresses new automatic placement and reports why; it never falls back
to ungated launches, releases possibly-live reservations or replays requests.

## `-Pick`, reservations and dispatch

`Invoke-LoadReader -Store -Machines -Read -FetchLimits [-Pick]` supplies useful
semantics: evaluate and select while the shared store transaction holds, record
pending cost **before unlock**. Its four members (`Load`, `Save`, `TryLock`,
`Unlock`) become a thin compatibility adapter to an engine account/project-scoped
durable store with CAS/fencing, not production JSON/local locks.
Machine capacity is shared account-wide across projects; project quotas are
separate intersections, never independent ledgers that double-book one host.

Native flow: validate the existing live caller/grant/kill-switch/permission and
request binding; acquire/fence current policy, complete view and machine budget;
evaluate only eligible exact IDs; atomically choose one and reserve using the
principal-scoped **request ID**, target ID, sample/view revisions and fence token;
return that reservation; persist dispatch intent; then recheck the same target's
fresh load, eligibility, authority and capacity at the actual start slot.
`-Pick` may select only from the transaction's admissible candidates; validate
its return, since today's callback is trusted. It is not a launch authority.

Today the reader returns `Chosen` without the reservation ID and status updates
find the newest pending entry by machine. L4/L5 provide native exact-request
correlation; L7 must return/update the **exact request/reservation** in fleet glue,
including conflicting/repeated updates and out-of-order outcomes.
`Invoke-LiveLaunches` carries that ID
to the native engine; do not independently call `Select-Placement` after `-Pick`.
Shadow has no effectful `-Pick`; gating cannot proceed with a missing verdict.

Started records remain charged until authoritative load/lifecycle accounting
proves their cost is represented, then avoid counting it twice. A confirmed
no-start/verified exit may release the capacity reservation; hourly admission
charges retain their existing windows regardless of outcome. Uncertain, offline,
restarted or possibly-live outcomes keep a durable hold, never a new target.
Lease expiry may let another coordinator reconcile under a new fence; it does
**not** erase an in-flight reservation or prove no process started. The historical
pending-cost window expiring likewise cannot release an uncertain launch.
Relay/store unavailable means HOLD; no lowest-ID/local-lock degraded launch.
Reconciliation follows the [native queue/claims design](native-launcher.md),
without duplicating its request store, claims or lifecycle authority.

## Builder target follows load, not a remembered number

The blueprint owns ready work, assignment custody, budget and rollout demand;
the engine exposes **additional admissible capacity**, not GitHub/CI decisions.
The blueprint intersects that result with its demand/allowance, from one
complete live view and its reservation revision:
`additional = min(eligible headroom slots, remaining applicable live/grant/project
budgets, approved rollout allowance, unassigned ready demand)`.
Subtract unaccounted reservations once; current available memory already reflects
running work. Missing capacity/role counts produce HOLD, never a guessed zero.
The desired total is current verified builders plus additional; reuse an eligible
idle builder with no assignment before creating another. Falling capacity pauses
new assignments/starts; it never ends or moves an existing builder by itself.

**OPEN L6:** approve the slot-cost/memory-reserve calibration per requested workload
and accounting proof. A possible estimate is
`floor((availableMemoryMiB - reserveMiB - unaccountedPendingMiB) / costMiB)`,
clamped nonnegative and intersected with fresh non-full queue and existing caps.
This is a proposal, not an admitted memory gate; unknown/nonpositive costs cannot
produce a slot. CPU remains warning/ranking only. No fixed host list, per-machine
magic cap, session-count ratio fallback or opportunistic policy change.
The current `FLEET_BUILDER_TARGET` remains the authorized rollout ceiling until
the capacity contract and policy cutover are admitted; absence still means no
builder launch. L6 supplies a live desired target under that ceiling, not a
repository-variable write or a second fleet governor.

## Tests-first buildable sequence and custody

Every row is a proposed **<400 WHOLE** additions+deletions, including tests/docs;
estimates are not measured diffs or launch permissions. Start from merged main,
write compiling failing behavioral tests first, then implementation and focused
green checks. Split before starting if the complete acceptance cannot fit.
All new file names below are explicitly proposed; use existing fixtures/runners.
Sensitive surfaces keep the merge rule's required independent families.

| Order / estimated WHOLE | Files and bounded cut | Failing-first acceptance / dependency |
|---|---|---|
| L1 / 320-390 | `src/AgentBridge.Protocol/MachineHealth.cs`, new `MachineLoadObservation.cs`; `tests/AgentBridge.Protocol.Tests/ProtocolVectors.cs`; roster protocol doc | Closed typed totals/capability/consent contract; compatible numeric encoding and shared host/PWA canonicalization vectors required before L2a publication; null vs zero, malformed/duplicate/future/identity-invalid data rejected; no content fields. Existing signed envelope unchanged; disclosure ruling and protocol/health custody handover below first. |
| L2a / 300-390 | `src/AgentBridge.Host/Fleet/FleetPublisher.cs`, `FleetPublication.cs`, `src/AgentBridge.Host/Program.cs`; existing `tests/AgentBridge.Host.Tests/Fleet/MachineHealthTests.cs` | After L1: one sampler, original sample time, sharing/capability off, sample-event publication, unchanged heartbeat does not rejuvenate load; full record density. Wait for publisher custody below. |
| L2b / 300-390 | `src/AgentBridge.Relay/RosterFields.cs`, `RelayHub.cs`; `src/AgentBridge.Host/Fleet/FleetList.cs`, `FleetList.Pages.cs`; existing `LocalFleetRegistryTests.cs` and Transport `RosterFieldsTests.cs` | After L1/L2a: strict ingress, authorized projection; invalid signature, gap/replay/offline, late page/reconnect and unsupported capability stay unknown; no local-pipe widening or silent row loss. Wait for ingress custody below. |
| L2c / 280-390 | New `src/AgentBridge.Protocol/PlacementMachineFacts.cs`, `tests/AgentBridge.Protocol.Tests/PlacementMachineFactsTests.cs`; roster protocol doc | After L1/canonical R6-health owner handover: bounded separate role/protection/discovery/availability, complete state/role counts and revisioned pending/failure counter contract; no content leakage or load nesting. Existing offer contract reused; unknown/partial cannot qualify. |
| L2d / 300-390 | New `src/AgentBridge.Host/Fleet/PlacementFactsProducer.cs`; `FleetPublisher.cs`, `Program.cs`; new `tests/AgentBridge.Host.Tests/Fleet/PlacementFactsProducerTests.cs` | After L2c/publisher handover: derive facts from existing person settings/session source/launch-offer producers; unknown role or held/incomplete discovery cannot become available slots, original observation times retained. No second discovery or guessed defaults. |
| L2e / 300-390 | `src/AgentBridge.Relay/RosterFields.cs`, `src/AgentBridge.Host/Fleet/FleetList.cs`, `FleetList.Pages.cs`; existing ingress/`LocalFleetRegistryTests.cs` | After L2b/L2d/ingress handover: strict negotiated separate facts projection, scope/completeness/freshness checks, old relay/invalid/offline observations HOLD. No consumer side-read repair. |
| L3 / 300-390 | New `src/AgentBridge.Host.Core/Load/PlacementLoadPolicy.cs`, `tests/AgentBridge.Host.Core.Tests/PlacementLoadPolicyTests.cs`; existing limits JSON | After L2b and policy ruling: version/range/unknown-key errors explicit, distinct-sample shadow v1.2 fixtures, native >1 queue boundary and high-CPU eligibility preserved; no default or mode activation. |
| L4a / 300-390 | New `src/AgentBridge.Host.Core/Load/PlacementReservation.cs`, `PlacementReservationPolicy.cs`, `tests/AgentBridge.Host.Core.Tests/PlacementReservationTests.cs` | After L3: pure request-keyed state transitions; pending accounting, conflicting updates, uncertain holds, fence expiry never frees possible work. No effects or store. |
| L4b / 300-390 | New `src/AgentBridge.Relay/PlacementReservationStore.cs`, `tests/AgentBridge.Transport.Tests/PlacementReservationStoreTests.cs` | After L4a and separately admitted durable record substrate: same-account cross-project atomic capacity, concurrent callers exactly one winner, stale fence/non-holder/cross-account denied; reader state/sample dedupe and reservation survive restart, unavailable HOLD. No storage/auth substrate squeezed into this cut. |
| L4c / 280-390 | New `src/AgentBridge.Host/Fleet/PlacementAccountingProjection.cs`, `tests/AgentBridge.Host.Tests/Fleet/PlacementAccountingProjectionTests.cs`; `FleetPublisher.cs`, `FleetList.cs` | After L4b/L2e and native request/lifecycle outcome producers: wire L2c pending/failure aggregates from exact-request records with revision/completeness; uncertain stays held, missing records not zero, no duplicate charge. Project through admitted roster metadata, never `health.load`. |
| L5a / 300-390 | `src/AgentBridge.Host/FleetAutoLaunch.cs`; new `RosterPlacementInput.cs`; `tests/AgentBridge.Host.Tests/FleetAutoLaunchTests.cs` | After L2e/L3: shadow-only verified roster adapter, no per-machine load repair, complete freshness/offer binding and existing request duplicate/no-fallback proofs. No reservation dispatch yet. |
| L5b / 300-390 | `src/AgentBridge.Host/FleetAutoLaunch.cs`; new `PlacementReservationClient.cs`; existing `FleetAutoLaunchTests.cs` | After L4b/L5a and native start-slot/outcome contracts: reserve-before-dispatch, same-host slot recheck, exact-ID outcome correlation, transport loss/restart/no-start accounting. Gate remains operator-controlled; never select another host. |
| L6 / 280-390 | New `src/AgentBridge.Host.Core/Load/BuilderCapacity.cs`, `tests/AgentBridge.Host.Core.Tests/BuilderCapacityTests.cs`; blueprint capacity-result contract doc | After L5b/L4c and slot calibration ruling: complete totals, pending counted once, unknown HOLD, idle reuse signal, workload/budget/rollout intersections, no CPU gate or automatic end. Blueprint demand/caller wiring is a separate bounded consumer cut. |
| L7 / 250-390 | Fleet `dispatcher/FleetLoad.psm1`, `FleetLaunch.psm1`, `FleetBuilder.psm1`; existing `Test-FleetLoad.ps1`, `Test-FleetBuilder.ps1` | After L5b/L6 and admitted native capacity API: only thin CLI/result adapters, exact reservation ID carried through `-Pick`, missing verdict refuses gating, shadow no reservation; load-derived desired target respects explicit rollout ceiling. Retire duplicated policy/state, never add automation. |

The durable record substrate and native queue/claims/start-slot work are explicit
prerequisites, **not claimed built by these rows**. Leads cut their missing work
under the existing engine/native-launch plans with the same <400 requirement.

Verified open custody at design time: [publisher-budget PR][publisher-pr] owns
`FleetPublisher.cs`, `FleetPublication.cs`, `Program.cs` and density tests, and is
stacked on its relay-budget parent. [role-ingress PR][ingress-pr] owns
`RosterFields.cs`, `RelayHub.cs`, `FleetList.cs`, registry protocol and ingress
fixtures, including `docs/protocol/roster.md`. L1/L2 must wait for their merged
contracts and author/lead handover; do not
edit, cherry-pick or replace those heads. [health PR][health-pr] is **merged**,
not an open owner; version/update health is reusable prior art, not load support.
L1/L3-L7 and remaining L2 files have **OPEN builder/PR custody**, not an unclaimed
writing grant. L1's `MachineHealth.cs` and L2c-L2e additionally require canonical
[R6][r6]/[health remainder][health-issue] producer custody and prerequisite
handover, not parallel replacement authors. Coordinate
[builder-demand work][targets] rather than duplicating their slices.

## Lead rulings before implementation/cutover

**OPEN:** L1 privacy/capability/wire ownership; L3 current-rule reconciliation and
complete versioned limits; durable reservation substrate and uncertain-accounting
contract; workload slot calibration and blueprint consumer cut; SRE comparison
units/environment/coverage and recorded pass; ownership after overlapping PRs
merge; authorized mode/rollout operator. Existing grants, trust/permission prompts,
kill switches, resource/capacity checks and exact-head independent reads remain
mandatory. [Repository PR rules](../../AGENTS.md#pull-requests) govern landing:
Quality gates and arms exact-head auto-merge; GitHub performs the merge when
required checks pass. Builders never arm or merge. This design grants no landing
authority and is no readiness receipt.

[feed]: https://github.com/danswett/agent-bridge/issues/3046
[client]: https://github.com/danswett/agent-bridge/issues/2611
[boundary]: https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349
[heartbeat]: https://github.com/danswett/slipgates-fleet/pull/244
[collector]: https://github.com/danswett/slipgates-fleet/pull/308
[old-feed]: https://github.com/danswett/slipgates-fleet/issues/205
[spec]: https://github.com/danswett/agent-bridge/issues/1587#issuecomment-6756497167
[machine-free]: https://github.com/danswett/agent-bridge/issues/1587#issuecomment-6756507833
[reader]: https://github.com/danswett/slipgates-fleet/blob/main/docs/fleet-load-reader.md
[clearance]: https://github.com/danswett/agent-bridge/issues/1150#issuecomment-6787433188
[load-rule]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md
[publisher-pr]: https://github.com/danswett/agent-bridge/pull/5241
[ingress-pr]: https://github.com/danswett/agent-bridge/pull/5238
[health-pr]: https://github.com/danswett/agent-bridge/pull/5328
[r6]: https://github.com/danswett/agent-bridge/issues/4974
[health-issue]: https://github.com/danswett/agent-bridge/issues/5318
[targets]: https://github.com/danswett/slipgates-fleet/issues/256
