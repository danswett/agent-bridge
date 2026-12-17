# One roster API: consumer boundary and cutover

Status: consumer-migration design with an initial host architecture guard,
under [the roster epic][epic]. The original design was checked against Bridge
`bf9dd8581` on Dec 4, 2026 PT. The guard adds no endpoint, schema, producer,
consumer migration or runtime permission. [The migration issue][slice] remains
open until its entry-point tests and decision-path migrations land.

The existing [field and consumer inventory][inventory] remains canonical for
decision inputs, types, observations, disclosure gates and side-read gaps. Its
dated "Today" column is a historical baseline, not a current implementation
claim. This companion specifies the read boundary and acceptance of each
consumer cutover, without copying that inventory or the work owned below.
Current [registry protocol][registry] and [scale reconciliation][scale] own
negotiated wire limits; this note does not revive the inventory's older
fixed-budget/sharding plan or authorize a cap change.

## One fact surface, separate commands

Every watcher, end tool, Reaper, sender/router, placement policy and app must
read session and machine decision facts through the same account-scoped roster
API. CLI, MCP, PowerShell and app adapters may wrap it; none may maintain a
second authoritative roster or silently enrich replies from another source.

The logical read surface consists of bounded list pages, exact-key lookups and
scoped aggregates over one versioned projection. This is a contract, not new
operation names or a proposed replacement wire DTO. Reuse `fleet.list`,
`fleet.find` and the existing [host-local publication boundary][local] where
they meet it; missing fields or index coverage are explicit migration gaps.
Lookup activity from authenticated messages is a routing hint outside decision
facts: a `fleet.find` row carries it as `activity` beside `state: "unknown"`, and
it never counts or qualifies a decision ([Decision 4](roster-enrichment-decisions.md)).

| Layer | Allowed responsibility | Not allowed |
|---|---|---|
| Background producer | Observe host state and committed launcher, delivery, reply, assignment or provider records; publish typed facts with their original observations and provenance. | Invent unknown facts, refresh event time on heartbeat, or turn a host claim into verified authority. |
| Roster projection | Apply scope/disclosure rules, revision and execution fences, freshness, coverage and indices; expose unknown/refused explicitly. | Query HA, disk, transcripts, providers or per-machine channels while answering a read. |
| Consumer decision | Evaluate its policy from the roster inputs in the inventory and explicit command parameters. | Patch missing facts from sensors, launch ledgers, status files, PR bodies, local git or transcript inspection. |
| Command service | Independently enforce current authorization, grants, revocation, capacity, idempotence and atomic effect guards. | Treat a roster row, display role, request outcome or candidate list as permission. |

Producer journals remain authoritative for their own writes and recovery; they
are not an alternative consumer API. An effect-time guard may reject changed
state or an unsafe console immediately before typing/stopping. It cannot
silently replace the roster-based policy decision with another fact lookup.
Guards may only narrow/refuse that decision, never qualify an effect whose
required roster inputs are unknown.
Content rendering remains a separately authorized read, never a fallback for
session identity, progress, eligibility, completion or delivery.

## Read result and uncertainty contract

The inventory's `V` view fence and per-field observations apply to every adapter.
Account, connection/generation, revision, authorization and exact execution
bindings must survive projection and reply completion. Cache hits do not waive
these checks. `fresh:true` currently checks local publication currency, not a
post-request remote observation; see [host-local reads][local].

A positive result identifies the exact device/session execution and the
coverage on which it relies. A negative result requires complete coverage for
that key; partial/gated publication is not proof of absence. A unique trusted
exact-ID match among retained rows may resolve despite an unrelated incomplete
machine. This proves positive membership, not fleet-wide uniqueness against
omitted rows; command-time target/channel checks still apply. Do not extend
this positive-ID behavior into an unproved unique name or holder.
List pages and aggregates cannot mix scopes, generations or revisions.

Missing, unsupported, stale, revoked, conflicting or unavailable inputs remain
unknown. Consumers surface the affected input and a bounded reason, without
raw prompts, credentials, paths or private record text. They retain protected
sessions, refuse unsafe placement/delivery/end, or escalate through a known
roster-bound lead; they never turn unknown into idle, empty, unprotected,
finished, failed launch, available capacity or permission to retry.

Disconnect, revision gap, account/scope change and unproved process continuity
invalidate dependent decisions. Reconnecting cannot revive an earlier capture
that was fenced by a gap. A host restart preserves execution identity only
with proof of the same surviving process; a new/unknown incarnation cannot
inherit a stop intent, completion result or reply-clearance observation.

## Decision-to-gap map

These are cutover requirements, not additional schema definitions. Exact
member shapes and all existing gaps remain in the [inventory][inventory].

| Consumer decision | Required roster input groups | Side-read boundary that must disappear |
|---|---|---|
| Watcher: count capacity; route/escalate work or unhealthy owners | State/age, health, explicit roles, `launch`, `assignment`, `completion`, `delivery`, seat/custody coverage. | HA status/health, name-regex role guesses, private status/launch maps and PR-body owner inference. |
| End: protect, admit one end, confirm its exact outcome | Execution identity, `lifecycle`, `custody`, `stopIntent`, `ended`, `completion`, `git`, background/ask state and machine protection. | HA shell/working/end confirmation, lead-name regex and local launch-result or prior-attempt joins. |
| Reaper: keep, recycle or escalate | End inputs plus progress, waits/errors, compactions, transcript bytes, context use and known lead binding. | Transcript/session-directory inspection, per-candidate git reads, protection/reservation files as private facts. |
| Send/route: select an exact target; deliver/queue/refuse; correlate a receipt | Live execution, composer/readiness, attention/asks, delivery summary and exact-ID receipt; verified seat/custody only for future seat routing. | HA sensors/acknowledgments, local delivery-log inference, cached holder maps and guessed title/role routing. |
| Placement: exclude/rank/reserve | Complete machine eligibility, sampled load, capacity, launch offers, runner/provider state, pending requests and role/model aggregates. | Per-machine KPI snapshots, separate load probes, pending/live ledger mirrors and local offer joins. |
| App: show health/queue/wait/usage/update and enable an action | Same scoped session/machine facts, observation ages and action-specific inputs; separate command authorization. | Independent hello/session/usage/update summary probes or cached files overriding roster facts. |

Launch recovery additionally needs the inventory's sessionless `Q` request
index: caller-scoped request/alias identity, actual outcome, permissions,
registration and original retention. A live session is not proof that a
particular request succeeded; a missing/expired result is not proof it failed.
The [native launcher][launcher] owns the replacement request record. Retire
consumer launch-ledger reads only after exact-request recovery is represented
through the roster; do not delete command-side durable deduplication or audit.

Waiting for a reply is another producer obligation. The expected-reply
foundation in [S12a][reply] offers
`ReplyExpectations.HasOutstanding(account, sender, incarnation)` to its owning
host adapter. That adapter must use the shared store, not open a second owner,
and project the fact for [awaitingAnswer][waiting] consumers. Unknown process
binding is unknown, never false. Clearance requires exact authenticated
delivery of the request, then a later Working observation attributed to that
same request and incarnation. A receipt/queue acknowledgment alone, an unrelated
reply, timeout or a new incarnation cannot clear the wait. Consumers read the
projection, never the marker store. S12a alone does not wire or publish this state.

## Reconcile existing work, do not duplicate it

The following is a Dec 4, 2026 PT scope snapshot, not CI or deployment evidence.

| Work | What this contract may rely on | What it does not establish |
|---|---|---|
| [Merged display-role discovery][discovery] | Exact normalized `displayRole` and optional state produce descriptive candidate rows; names keep the content gate. | A candidate is never a selected holder, send target, seat/custody claim or authority. Discovery is a linear filter, not an indexed class router. |
| [Role ingress R2][role-ingress] (in flight) | Its assigned scope is strict admission/internal preservation of role-only metadata. | No producer/projection, holder selection, routing, grants, completeness or density/cap change; do not duplicate its schema. |
| [Exact-ID publication index][index] (in flight) | Its assigned scope is publication-time candidate indexing behind existing liveness/account/trust/completion fences. | No name/seat routing, metadata schema or consumer side-read deletion; retain the existing custom scoped-reader path. |
| [Expected-reply S12a][reply] (in flight) | Its assigned scope is the durable marker engine and read-only shared-store query for the roster producer. | No production composition, reply wire metadata, receiver integration, Reaper cutover or completed awaitingAnswer projection. |

The [existing role-seat contract][inventory] remains the design reference for
several seats per class and one current holder per seat. Neither legacy
`sessionRole`, descriptive `displayRole` nor a name is a seat binding.
No cutover may claim those paused/unimplemented authority features shipped
merely because role metadata was admitted or discovery returned one candidate.

## Guard test and ordered consumer cutovers

### Initial host HA/launch-ledger guard

`HostDecisionBoundaryTests` implements the bounded architecture-test slice of
[5562](https://github.com/danswett/agent-bridge/issues/5562). Its checked-in
entry-point census covers `FleetEndCommands`, `StopCommands`, `SendCommands`,
`SessionReaperHost`, `SessionReaperService`, `SessionReaperPolicy`,
`SessionWatchLoop`, `SessionWatch`, `StaleSessionPolicy` and `BusyQueueWatcher`.
It follows statically resolved method references, method and static-field owner
initializers, delegate targets and async/iterator bodies across the host,
host-core, delivery and HA assemblies.
A referenced HA
client/reader or local launch/owner ledger dependency fails, including a read
hidden behind a helper or generic type argument. The ledger census includes
`LaunchStatusLedger` and `LaunchRequestStore`. Literal HA state endpoints and
native launch/owner journal paths also fail, including relative `api/states`
endpoints and `launch-status/results.json` with either path separator. Findings
include the consumer call chain. The forbidden-read fixtures are inspected,
never run; only the test harness's own initializer is excluded during fixture
inspection, with a harmless fixture proving it does not contaminate findings.

This is not complete roster-only acceptance. Injected delegates, interface or
virtual implementations, dynamically constructed paths, reflection and
out-of-process implementations still need
throwing/counting fakes at their actual composition boundaries. New decision
adapters must join the census. Command-side authorization, durable command
replay and producer recovery remain separate; this test does not remove their
journals or qualify them as consumer facts.

The end CLI's authenticated pipe adapter now resolves each new target through
`fleet.find`; recorded outcomes replay before that read, and unresolved batch
targets refuse independently. The selected full identity comes only from the
roster, with no HA or launch-ledger fallback.
The remaining census gaps are explicit: end command-side safety still uses
native evidence; Reaper still acquires native `ISessionSource` evidence and deny-only
stop history; session-watch accepts snapshot/owner callbacks; busy-send watch
still reads its delivery tracking store and transcript. These are existing
[5319](https://github.com/danswett/agent-bridge/issues/5319) consumer-migration
gaps, not new exemptions or claims of roster-only behavior. The guard catches
new reachable HA/local-launch reads in the listed adapters while those
entry-point migrations and runtime-fake proofs remain outstanding.

Complete the runtime failing-read tests before migrating a decision path.
Those tests must exercise the actual consumer entry
point, not only a new pure policy helper while the old wrapper still reads HA.

Give each decision adapter a typed roster reader and a command boundary.
Forbidden fact sources must either be unreachable by construction or supplied
as throwing/counting fakes at the legacy adapter boundary. Exercise successful,
unknown, stale, partial, missing and refusal cases; none may touch HA, files,
transcripts, local session sources, git or per-machine fact probes. Producers
and command-side safety checks have their own tests, not blanket exemptions
that permit consumer side reads.

Keep a checked-in consumer/call-site census with this architecture test so a
new adapter cannot bypass it. Explicitly record each unmigrated call site,
its gap and migration issue; no wildcard exemptions. This legacy-gap list
may only shrink: new unlisted adapters/reads fail, and each cut removes its
entry and turns its actual entry-point test from RED to GREEN. Remaining
listed gaps are not a claim of roster-only acceptance. A dependency/import
check supplements runtime fakes; a keyword grep alone cannot prove the
property. Prove the migrated test goes red
when one forbidden read is restored in an otherwise successful decision path,
then restore the intended source before publication.

Migrate one consumer per reviewed cut, with dependencies satisfied:

1. [End path][end-cut]: remove the HA/native-roster disagreement; missing
   protection, execution or completion evidence keeps the session.
2. Reaper: move health/progress and end eligibility onto the same roster seam;
   preserve reserve thresholds, protected work and uncertain-intent no-retry.
3. Send/route resolution: preserve exact-node routing and command fences;
   replace side facts without promoting display-role discovery to routing.
4. Watcher, placement and app adapters: close each inventory gap with its
   producer/projection first, then delete that consumer's old decision read.

Each cut names the inventory rows it closes, proves unknown/refusal behavior
without fallback, and preserves safety/parity tests. Incomplete producers
block only the affected migration/effect, not unrelated proven exact-ID reads.
Do not ship an apparently working consumer that secretly falls back to HA or a
ledger. Only the last cut satisfying [the issue's done-when][slice] closes it.

## Node loss and acceptance evidence

Producers run on the owning hosts; authenticated account-scoped projections
and indices are served by any eligible connected host. No named VM is a roster
owner. Durable source records stay in their approved native/service stores;
connection-local immutable views rebuild from the relay stream. Durable
cross-host seat/custody authority, where required, follows the inventory's
account-service design, not an ad-hoc file on one machine.

Node loss marks dependent facts offline/stale or unknown; missing discovery is
not an ended tombstone. Retain the canonical request/receipt/end histories
under their existing horizons. A surviving node may serve a valid scoped
projection, but cannot invent lost completion, registration, a successor or
authority. If the projection cannot be re-established, refuse visibly.

The epic's current bar includes p99 state-change visibility within 2 seconds,
99.999% correctly answered reads with a measured error budget and cause-coded
misses, and sub-second reads. The inventory's stricter p95 <300 ms acceptance
for indexed lookups, aggregates, pages and full enumeration at 1,500/5,000
sessions remains a failing acceptance gate, not proof supplied by this
document or an in-memory index alone. Qualification must cover authentication, projection,
serialization, coverage and resync/unknown behavior without consumer I/O.
Use bounded offline fixtures on authorized disposable test VMs, never load,
soak or stress runs on the live fleet.

Completion evidence for this migration consists of the canonical inventory,
the failing-read architecture test and each consumer's deletion/parity proof.
No merged doc, admitted metadata field, candidate result, local test or PR
description by itself proves rollout, the reliability SLO or full epic closure.

[slice]: https://github.com/danswett/agent-bridge/issues/5319
[epic]: https://github.com/danswett/agent-bridge/issues/5040
[inventory]: roster-contract.md
[registry]: ../protocol/roster.md
[scale]: roster-scale.md
[local]: local-fleet-registry.md
[launcher]: https://github.com/danswett/agent-bridge/issues/5292
[waiting]: https://github.com/danswett/agent-bridge/issues/5316
[discovery]: https://github.com/danswett/agent-bridge/pull/5330
[role-ingress]: https://github.com/danswett/agent-bridge/pull/5238
[index]: https://github.com/danswett/agent-bridge/pull/5323
[reply]: https://github.com/danswett/agent-bridge/pull/5331
[end-cut]: https://github.com/danswett/slipgates-fleet/issues/1634
