# Roster truth: architecture assessment and findings

Assessment for [#6373](https://github.com/danswett/agent-bridge/issues/6373),
under [#6308](https://github.com/danswett/agent-bridge/issues/6308), dated
2026-12-11. Source baseline: `af22de0be6e2d91e4544b95e4de2da0b1c65db58`.
Paths and line numbers below refer to that commit, not a moving PR head.
This is a source-based assessment, not an implementation, rollout approval,
production availability measurement or independent review receipt.

## Assessment

**No: the present roster is not yet a complete single source of session facts.**
It has useful truthful-unknown behavior, local immutable reads and substantial
stream/paging foundations, but its production publisher loses coverage, its
session inventory is not durable, and several consumers retain other fact paths.
It cannot presently substantiate the requested 1000+ fully enriched sessions,
sub-second reads, distributed updates and five-nines useful lookup availability.
Explicit unavailability is safer than fabricated success, but still consumes
that availability budget.

**Keep the chosen architecture, rather than inventing another roster engine.**
The [durable partitioned log](durable-partitioned-session-log.md) already selects
the service-managed authority; the [field contract](roster-contract.md),
[consumer boundary](roster-consumer-boundary.md) and
[batch lifecycle](batch-lifecycle.md) supply the remaining target contracts.
The gap is implementing and proving that coherent design end to end.

This assessment traces host discovery/publication, relay admission/retention,
stream cache/reduction, fleet reads and representative app/lifecycle consumers.
The session-local consumer census covered PWA, Windows Machines, Reaper, placement,
launch and batch end. It is not a proof that every dynamic consumer has migrated.
Reproductions below are deterministic **test specifications, not executed tests**.
No live host, message, launch, end, restart or load experiment was performed.

Phase 1 follows [#6381](https://github.com/danswett/agent-bridge/issues/6381) and
[#6382](https://github.com/danswett/agent-bridge/issues/6382): do not reintroduce
grants, policy caps, pins or agent restrictions as prerequisites for reliability.
Keep own-account isolation, the owner kill switch, input/privacy protections,
process identity, duplicate-effect fences and preservation of uncertain work.
Historical policy wording in linked designs is not a new Phase 1 gate.

## What is already better than the incident brief

- `Roster.cs:36,395-399` refreshes online presence every 20 seconds; the separate
  ten-minute storage reread is not the online heartbeat cadence. Do not repeat
  the old ten-minute `lastSeen` diagnosis as a current confirmed defect.
- `FleetList.cs:522-550` distinguishes a proven complete negative from unavailable
  or incomplete lookup. An unrelated incomplete machine need not hide a proven
  exact-ID positive. Names remain display metadata, not routing identities.
- `RelayFleetRoster.Local.cs` maintains immutable local captures and incremental
  machine reductions; `RelayRegistryCache.cs` detects gaps and resyncs instead
  of treating a missing baseline as a successful empty roster.
- `RosterFields.cs:73-78,193-241` already admits/stages page sets and shard
  envelopes; complete revisions commit together. `FleetList.Pages.cs:14-16,142-169`
  already splits a single large machine by rows and bytes. Neither is proof
  that the current host publisher emits a lossless fleet.
- `FleetPublication.cs` coalesces changes while draining notifications during I/O;
  held agent kinds no longer stop every other kind's machine heartbeat.
  `FleetPublisher.cs:72-95` already publishes negotiated model/context fields.
- `SessionSource.cs`, in `Commit`, explicitly treats a parked delivery lane as
  delivery evidence, not proof the agent failed. The December 8 working-but-ERRORED
  samples in #6308 remain attributed incident reports, not a reproduced current
  root cause. Delivery failure must stay separate from execution/work state.

## Findings

Seven P1 gaps and one P2 risk/evidence gap follow. No P0 is established by this
source-only assessment. These are bounded follow-up candidates for Engineering;
they do not duplicate or supersede already-owned implementation slices.

Source paths below are relative to these directories:

| Files | Directory |
|---|---|
| Publisher/publication, fleet list/pages, local roster reducer | `src/AgentBridge.Host/Fleet/` |
| `Roster.cs`, `RosterFields.cs`, `RegistrySnapshot.cs` | `src/AgentBridge.Relay/` |
| `RelayRegistryCache.cs` | `src/AgentBridge.Transport/` |
| `SessionSource.cs` | `src/AgentBridge.Host.Core/` |
| `Fleet*Commands.cs`, `FleetEndBatch.cs`, `FleetAutoLaunch.cs` | `src/AgentBridge.Host/` |
| `FleetPlacement.cs`; `LaunchService.cs` | `src/AgentBridge.Host.Core/Load/`; `src/AgentBridge.Host.Delivery/Launch/` |
| `SessionReaper*.cs`; `Machines.cs` | `src/AgentBridge.Host/Reaping/`; `src/AgentBridge.App.Core/` |
| `host-session.js`, `fleet.js`; `RosterSloTests.cs` | `pwa/js/`; `tests/AgentBridge.Host.Tests/Fleet/` |

### F1 - P1: production coverage still has two population ceilings

**Evidence:** `FleetPublisher.cs:43-71,114-138` selects the newest 64 sessions and
can evict more rows to fit a record. `SessionSource.cs:18,526-542` caps discovery
at 250; overflow marks affected agent kinds held. The publisher then omits held
kinds with explicit truncation, potentially hiding retained rows of that kind.
This is truthful incompleteness, not an ended-state assertion, but it prevents
complete lookup/filtering. Relay paging admission does not remove either ceiling.

**Fake repro:** publish 65 valid sessions from one fake source and look up the
oldest; repeat with wide optional metadata. Exercise discovery with 251 fixtures
and check coverage of the overflowing kind, not only the returned row count.

**Fix:** complete the existing lossless publisher/shard cut, with byte-bounded
pages and revision-bound manifests; replace discovery's population cutoff with
bounded incremental enumeration. Preserve prior last-known rows as explicitly
unobserved, never live proof, during a held producer. Do not merely raise 64/250.

### F2 - P1: presence expiry and socket loss destroy recoverable session inventory

**Evidence:** `RosterFields.cs:146-154,248-279,284-327` retains session records in
memory, drops them on disconnect and erases their payload after a quiet minute.
`RegistrySnapshot.cs:7-12,44-71,84-110` is a best-effort single-blob checkpoint;
rehydration retains original receipt time and does not restore expired inventory.
That is deliberately not the selected durable log. A restarted reader cannot
recover old offline executions or terminal evidence from an expired checkpoint.

**Fake repro:** accept a session, checkpoint, advance a fake clock beyond 60
seconds without a signed end, then restart relay and reader. Require retained
last-known inventory with offline/unknown observations, not live routing proof
or inferred end. Inject a lost checkpoint write and repeat.

**Fix:** implement the chosen durable lifecycle/field authority with durable
commit acknowledgements and recovery cursors. Keep presence as an expiring
observation, not a row-deletion clock. Authenticated end/forget and tombstone
retention govern shared lifecycle; compaction must retain replay/rejection floors.
Do not revive old receipt times or promise durability from the current blob.

### F3 - P1: reconnect discards the reader's last-known capture

**Evidence:** `FleetList.cs:139-148` clears cached/reduced/published state on every
registry attachment, including same-account reconnect.
`RelayRegistryCache.cs`, in `BeginBaseline` and its gap/reset paths, also clears
connection-local publication. Same-attachment stale retention cannot cover that
replacement. Reads fail closed while rebuilding; this is not successful empty
enumeration, but it misses #6308's stale-but-served inventory requirement.

**Fake repro:** establish a verified capture, reconnect the same account, and
delay the new baseline. Listing must retain visibly stale rows while current
lookup/effects remain fenced. Switch account or revoke membership in a separate
case: old-account data must not remain accessible.

**Fix:** separate scoped last-known display/inventory storage from the actionable
connected capture. Publish a new immutable complete capture atomically after
resync; never mix pages, credentials or generations. Credential/account removal
invalidates disclosure immediately. Do not weaken existing effect-time fences.

### F4 - P1: lookup retry does not cover the required 30-second outage

**Evidence:** `FleetList.cs:477-513` makes at most four attempts with delays
1, 2 and 4 seconds. It therefore cannot demonstrate #6308's required recovery
from a 30-second relay blip, a known open requirement in
[local fleet registry](local-fleet-registry.md). Longer retry alone cannot fix F2/F3.

**Fake repro:** make a fake registry unavailable through second 29 and complete
at second 30. A valid lookup with an adequate caller deadline must eventually
find the execution; cancellation and an insufficient deadline must remain explicit.

**Fix:** use one deadline-bounded, cancellable reconnect/resync wait with jitter
and a defined total budget covering the acceptance case, rather than repeated
per-item polling. Resume waiting readers from publication notifications. Recheck
identity/freshness at completion; do not turn an outage into `notFound`.

### F5 - P1: optional enrichment shares the critical publication failure domain

**Evidence:** `FleetPublisher.cs:62-109,114-149` calls launch, name/role, screen
and health producers in the serialized machine publication path and serializes
one combined record. Slow/failing optional producers can delay/fail that path;
wide data can evict session rows. `RosterFields.cs:54-84` rejects the submitted
record for invalid optional members; this is correct strict v1 admission, but
not independent group isolation. Fixed capability/DTO switches are not a general
N-column producer API. Existing sharded-envelope support is a foundation, not
proof that these current producers use isolated publication.

**Fake repro:** block/throw one fake enrichment producer while base state changes;
inject an invalid optional group and a maximum-sized valid one. Require continued
base lifecycle/presence delivery and an explicit failed/unknown group with its
original observation age. No silent default or whole-machine freshness renewal.

**Fix:** implement negotiated, versioned group envelopes on the existing roster
transport. Validate/budget each group independently, with bounded producer
workers and coalescing queues, priority for lifecycle, explicit failure status
and original measurement time. Preserve strict schemas inside each group;
do not make v1 accept arbitrary JSON or ignore invalid mandatory identity.

### F6 - P1: app and Reaper consumers still have parallel fact sources

**Evidence:** PWA `host-session.js:129-135,288-291,551-565` aggregates per-host
session channels; `fleet.js:34-44,210-216,381-415` maintains/probes machine facts.
Windows `Machines.cs:9-26,181-185` also keeps per-machine connection/session state.
`SessionReaperHost.cs:7-15` consumes native source evidence;
`SessionReaperNativeEvidence.cs:15-16,41-43` leaves roles/completion/git/PR/verdict
inputs unproved. Reaper is dry-run/fail-closed today, not an unsafe live reaper.
The app snapshot-gap fences already shipped; they do not consolidate sources.

**Fake repro:** feed roster and per-host fakes conflicting facts into each actual
consumer entry point. After migration, side-fact readers must throw if invoked,
while normal roster reads still work. Missing idle/completion evidence must keep
an item ineligible, not become false/zero or trigger a filesystem/provider scan.

**Fix:** finish the [consumer census/cutover](roster-consumer-boundary.md).
Publish missing facts from their owning producers; route app, discovery, placement,
launch follow, Reaper and automation reads through the one scoped roster API.
Retain local process-safety checks only as deny-only effect guards, not as a way
to repair unknown roster facts. Producer journals are not competing read APIs.

### F7 - P1: current lifecycle paths do not yet provide the required batch engine

**Evidence:** `FleetEndBatch.cs:34-35,58-67` serializes batches under a semaphore
and awaits stops sequentially; `FleetStopCommands.cs:27,53` has another shared
semaphore. Reservations/outcomes already protect replay and must be preserved.
`FleetLaunchCommands.cs:47,64-68,109` submits one launch input; the inspected
entry points do not supply a mixed-target batch manifest/Q stream.
`FleetAutoLaunch.cs:186-212` sequentially probes placement per host rather than
reading one roster snapshot. Zero-session hosts already participate via presence;
`FleetPlacement.cs:42-53` permits zero load. Do not re-report that old omission.
`LaunchService.cs:1589-1595` releases start serialization before registration
follow, so a lock held through registration is not a confirmed current defect.

**Fake repro:** submit 20 mixed-host items; block the first fake stop/start and
verify independent items progress. Drop/restart a host during an uncertain launch,
resume from the same request/status cursor, and prove one effect and truthful
per-item pending/terminal outcomes. Include a fresh zero-session placement target.

**Fix:** implement [batch lifecycle](batch-lifecycle.md) using durable batch/item
identities and bounded concurrent execution, not a global lock. Replace placement
probes/status polling with roster indices and one resumable outcome stream.
Keep replay uncertainty `unproved/pending`, never redispatch because a terminal
row is absent. The existing 200-item wire bound is not itself a 1000-session
scale defect; byte/memory safety bounds and chunking are distinct from policy caps.

### F8 - P2: bounded replies do not bound first-page work or prove the full SLO

**Evidence:** `FleetList.Pages.cs:94-103,142-169` projects the whole roster, sizes
all rows and materializes all pages before returning page one. That couples
first-page CPU/allocation to total rows and exposed columns, even for page size 1.
`RosterSloTests.cs:84-107,218-241` measures useful bounded core paths but excludes
auth/audit/transport in its core fixture; published-scale five-nines assertion
is explicitly skipped. This is a risk/evidence gap, not a measured latency breach.

**Fake repro:** exercise real authenticated read/audit/projection/serialization
with 1500/5000 rows, many optional groups, concurrent subscribers, and a size-1
first page. Record first-page, indexed lookup, full-enumeration latency and
allocations separately; charge stale/incomplete/unavailable answers as misses.

**Fix:** maintain query indices and reusable immutable group projections at
commit time; encode only requested groups/pages. Page machine summaries too if
they exceed the response budget. Prove the contract's end-to-end p95 <300 ms
targets as well as sub-second user reads; do not relax thresholds to fit tests.

## Recommended implementation shape

### One authority, many isolated producers and read replicas

Use the already-selected partition `(residency, account, machine)` and execution
identity including generation/full session ID. Lifecycle, host presence, process
binding, delivery health, work completion and optional enrichment are distinct
facts. Idle is not completed work; a parked inbox is not an errored execution;
offline is not ended; an unsupported field is not false or zero.

The service behind the relay commits fenced writer tokens, operation-ID results,
lifecycle events and group revisions before acknowledging durability. Host
discovery/journals, update/load samplers and repository adapters produce facts
asynchronously. Repository CI/PR interpretation remains blueprint policy, not
logic in the generic engine. Neither a designated VM nor a Fleet script owns
the authoritative roster. This follows the engine's existing two-home boundary.

Retain the selected log's **separate lifecycle/field cursors and budgets**.
Partition/order updates by execution/group; encode only changed bounded groups.
Independent producer revisions, `observedAt`, quality, expiry and dependencies
let an enrichment failure invalidate its own outputs without poisoning identity.
Fresh presence never renews stale work evidence. Consumers request projections,
not N new network fetches; excluded/private groups must not leak via aggregates.
N is not free: storage/ingest cost grows with changed data, but narrow reads and
base lifecycle fanout must not grow with unrelated enrichment.

Reducers subscribe before baseline, apply contiguous durable offsets and publish
immutable indexed snapshots. Authorized connected hosts run local read reducers;
replacement relay-serving nodes rebuild account projections from the durable
service. Today the single relay has only best-effort checkpoint recovery.
Missing pages/gaps mean unknown for their coverage;
snapshot vectors are not a fictitious globally simultaneous cut. Maintain exact
execution, machine, role-seat/custody and launch-request indices at commit time,
including empty hosts and requests not yet bound to a session.
Use the existing [seat](roster-seat-index.md),
[custody](roster-custody-index.md) and
[request](roster-launch-request-index.md) contracts, not parallel maps.

On host loss, retain committed lifecycle and request outcomes, expire dependent
observations and expose last-known inventory. On reducer loss, another reducer
replays its durable cursor. On authority outage, keep isolated stale display
data and explicit pending/unavailable semantics; never synthesize current proof.
Compaction/checkpoints preserve operation deduplication and fencing floors.
No timeout proves a process stopped or permits a replacement launch.

### Storage choice and migration cost

Retain the design's backend-adapter seam. A managed transactional database with
an append table, fenced partition row, unique operation keys and outbox is the
simplest concrete implementation candidate; Azure SQL fits that shape.
A partition-transaction store/change feed is another candidate if all fence,
append and operation-result records fit one transactional partition.
This is a recommendation for a measured adapter cut, not a provisioned backend.
Blob checkpoints alone cannot supply those semantics; a cache/pub-sub bus alone
cannot be the durable authority.

Tradeoffs are write latency/cost, retention/compaction, hot-machine partitions,
residency and replay lag. Start with one relay and the current transport; no
replica increase or production activation follows from this assessment.
The largest migration costs are writer fencing/recovery and removing consumer
side reads, not choosing a faster JSON serializer. Keep legacy peers explicitly
incomplete; do not advertise new completeness before all required groups exist.

### Batch and restart behavior

Capture placement/filter inputs from one scoped roster view, reserve items
durably, then dispatch independent items concurrently with bounded resources.
Revalidate exact execution/process identity and kill/account boundaries at effect
time. Idle + ended-work requires both known facts, no outstanding protected work
and the existing preservation checks; absence/age is not proof of completion.
Persist each item's reservation and result without holding an execution-wide
lock across external I/O. A restarted batch resumes known item outcomes and
holds uncertain effects rather than blindly retrying them.

An updating/restarting host should expose truthful `pending: host updating`
for queued work, under the same immutable message/launch IDs. Reuse existing
message custody/queue machinery and launch journals; no competing inbox.
Transport retries are at-least-once; exactly one effect needs durable deduplication
at the effect boundary and an explicit unproved outcome where that proof fails.
Adopt and measure the lifecycle design's proposed bounds: for a healthy update,
at most 10 seconds from interruption to reattach and resume of dispatch (the
adapter's startup/registration budget is reported separately), and pending visible
within 2 seconds of detected disconnection. These are proposed targets, not
deployed guarantees or a promise during unbounded outage; past 10 seconds retain
pending/overdue with cause and custody, never drop or relaunch. Specify queue
deadlines and test mid-send/mid-launch restart with current vendor hooks only.

## Completion evidence and ordered cuts

1. Finish lossless discovery/publication and group-isolated admission. Prove
   complete 1500/5000-session fixtures through the real publisher and relay.
2. Land the chosen dark durable authority, then recovery/stale-inventory adapters;
   preserve old scope/account fences and test crash/commit/ack boundaries.
3. Add missing producer groups/indices and migrate each consumer with throwing
   side-read fakes. A census row is complete only at the actual entry point.
4. Build concurrent batch dispatch and streamed recovery on those indices.
   Test zero-session placement, partial outcomes, cancellation and uncertain work.
5. Run bounded end-to-end scale/fault suites with whole response assembly and
   auth/audit included. Count false state, missing rows, stale success, timeout and
   explicit unavailability against useful-read availability. Publish p95 read and
   p99 commit-to-reader propagation, full-enumeration time and allocation budgets.

Keep the contract's <300 ms read / <=2 s propagation acceptance distinct from a
production 99.999% availability claim. Twenty synthetic successes and a fake
fanout do not establish that reliability. Production evidence needs a defined
measurement window, useful-answer denominator, exclusions and error budget;
this docs-only assessment neither runs nor authorizes a live measurement.

Left out: runtime/schema changes, deployments/settings, new grants/restrictions,
live experiments, issue creation and consumer cutover. Engineering owns mapping
these findings to existing slices or new P1 follow-ups; in-flight PRs are not
treated as merged. Completing this assessment does not complete #6308/#6374 or
approve held lifecycle implementation work.
