# Roster scale

**Dec 9 design amendment, not activation:** [Durable partitioned session
log](durable-partitioned-session-log.md) replaces the proposed memory-only
restart/republication recovery model below with committed service-side history
and checkpoints. Paging/byte budgets and incomplete-view rules remain required;
this docs-only amendment does not increase the relay replica count.

Design and first slice for [5040](https://github.com/danswett/agent-bridge/issues/5040).
Related: [fit-before-sign](https://github.com/danswett/agent-bridge/issues/2837),
[completeness](https://github.com/danswett/agent-bridge/issues/2374) and
[names](https://github.com/danswett/agent-bridge/issues/2360).

## Current limits and failure

**Publication update (#6394):** discovery no longer caps at 250 rows. Readers can now assemble page sets: the relay streams and reads each committed set as one frame per page to readers that send `registry.pages`, and `RelayRegistryCache` assembles a machine's set into one record before `FleetList` reads it. Production page publication was held dark until (1) readers without `registry.pages` (the PWA, older hosts) degrade to the legacy path per machine instead of `update-needed` for the account, (2) the reader's 256-frame / 8 MiB baseline budget, which counts pages, scales or degrades an over-budget machine to a heartbeat-only record, and (3) a machine above 32 pages keeps heartbeating. Condition (3) is met: above 32 pages the host publishes one signed heartbeat-only record (`sessions: []`, `truncated: true`, `total`, health kept) that counts as a successful heartbeat, so `fleet list` shows the machine online with `complete: false` and `fleet.find` returns `registryIncomplete` for an absent id. Condition (2) is met for reads: each paged revision also carries a host-signed legacy companion (the newest fitting rows, at most 64, within 16 KiB, `truncated: true`), and a page-aware read past the budget reads paged machines as their companion, in machine id order, instead of failing (roster.md, "Dual view"). Condition (1) is met the same way: a reader without `registry.pages` reads a paged machine as its companion, and its stream gets the companion on each of the set's revisions; a set without a companion (recovered after a relay restart) reads offline to it until the next publish. With all three met, a host pages when its relay advertises both `registryPagesV1` and `registryDualViewV1` (an older relay refuses the companion); otherwise the production limits below still apply.

`src/AgentBridge.Host/Fleet/FleetPublisher.cs`, `PublishAsync`, selects
`Take(64)` and removes trailing sessions until the signed record fits 16 KiB.
It sets `truncated`/`total`; idle sessions compete for that same budget.
`src/AgentBridge.Relay/RosterFields.cs` enforces 64 sessions in `Check` and
16 KiB in `SessionRegistry.Put`. `RelayHub.RegistryAsync` enforces the 24 KiB
put-frame cap. These are bounded-message limits, not appropriate machine limits.
The relay registry and `RelayRegistryCache` currently retain one record per machine.
`FleetList.Find` checks truncation before looking for an exact ID, letting one
large machine deny all fleet lookups, including matches on other machines.

## Chosen publication scheme (subsequent slices, not shipped here)

The Dec 2 negotiated cap raise (96 KiB records, 128 KiB registry frames) carries
up to 64 fully enriched rows in one record; above that, legacy page sets (#6394,
above) will carry the rest once enabled. The v2 sketch below remains deferred.
The R1 full-enrichment vector needs 73,417 signed bytes reserved at 64 rows, so
all 64 rows fit under the negotiated record cap.
Use capability-negotiated `rosterPages`, with independently signed v2 records:
`machine`, `epoch`, `seq`, `at`, `page`, `pages`, `sessions` and existing
allow-listed evidence. All pages of a snapshot share epoch, sequence and time;
page numbers are zero-based. Pack by actual signed UTF-8 bytes under the existing
16 KiB record, 24 KiB frame and 64-row *page* limits. No machine-session ceiling.
Stable node ordering makes cuts deterministic; adding health evidence simply
reduces rows per page. Sign only finalized pages; reject an individually
unrepresentable row explicitly rather than silently dropping it.

The relay stages by (account, machine, epoch, sequence), stores pages by index,
rejects conflicting repeats, and commits only a complete generation. Baselines
and changes transmit one page per bounded frame; never concatenate a machine's
pages into a frame. Readers check page counts, gaps, order and signatures before
atomically replacing that machine. Partial generations expose page completeness,
never a false complete/absent result, and cannot suppress another machine's
published match. Bound staging bytes/time per account and backpressure puts;
resource refusal is explicit, never successful truncation. V1 peers keep their
old bounded format and explicit incomplete flag until upgraded.

Every host runs its publisher; the relay keeps account-scoped pages in memory.
A departing host becomes offline under existing presence/heartbeat rules.
A relay restart loses pages and hosts republish; no designated machine or disk
ledger owns roster state. New snapshots replace, rather than union, old rows:
ended/dead rows disappear on the next publication, bypassing ordinary coalescing.
Idle rows remain visible across pages, never evicted to make space.

The current v1 publication loop bypasses its ordinary 75 ms coalescing window on
`session.remove`, including during an existing window or an in-flight put. The
next successful snapshot replaces the old rows, so readers drop the removed row
while retained idle rows remain listed. Discovery holds and failed-put backoff
still apply; an `ending` state alone is not proof that a session has gone.

## Lookup index and first slice

Index immutable per-machine session rows by exact node and node-bound canonical
UUID. Bare node suffixes normalize to the node key. Reuse an index while the
published session collection is unchanged; rebuild on a new collection.
Keep current machine liveness, trust, stale-row and account/credential completion
fences outside the index. Retain all duplicates; never select a winner by order.
The cache is weakly keyed process memory and dies with the reader/process.

First slice implements that index and moves `incomplete` to the no-live-match
case. Local list packing sizes each machine once rather than repeatedly
serializing candidate pages; its whole-machine page contract is unchanged.
An observed unverified match still returns `unverified`; multiple trusted
matches remain `ambiguous`. A known unique trusted exact ID returns `found`
even with an incomplete machine. This proves positive membership, not absence
or fleet-wide uniqueness against omitted rows; the authenticated send still
checks the target machine/channel. Machine pins continue to restrict scope.
V1 publication truncation remains until the page producer/consumer slices land.

Current `fleet.find` deliberately rejects names. Its separate
[display-role discovery branch](../protocol/agent-operations.md#display-role-discovery-never-routing)
indexes immutable per-machine rows by exact normalized `displayRole` and optional
state, including `errored` and `parked`. Like the ID index it is weakly cached by
collection identity and rebuilt for mutable custom rosters. Current online/stale
checks and completeness projection remain outside the index.
It returns stable candidate rows, never a holder or send
target; incomplete machines remain marked without suppressing other candidates.
Names retain the content gate. The native Fleet CLI adapter calls this branch,
without selecting a holder. The legacy Fleet adapter remains a follow-up,
not a duplicate of the exact-ID index or end-to-end SLO harness. Successor-stable
role-ID routing still needs its own binding/holder contract.

## Follow-on slices and verification

1. Relay/protocol page validation, bounded staging, baseline/change framing and
   transport assembly; missing/duplicate/mixed-generation/cross-account tests.
2. Capability-gated host page publisher and readers; test all 1,500 rows across
   10 machines survive signed bounded pages, plus prompt ended-row removal.
3. Split oversized machines across local `fleet.list` pages and update consumers
   that currently require whole-machine pages; never return an oversized page.
4. Consumer field inventory in `roster-contract.md`, per-field freshness, health
   producers/relay allow-list, then migrate side-read consumers.
5. Successor-stable role indexes and end-to-end offline p95 measurements at 1,500 and
   5,000 sessions. Target list/find <300 ms per the expanded epic.

The first slice's bounded in-process test covers roster-core list/find and JSON
at 1,500 rows across 10 machines; API regressions pin the old truncated-machine
denial. It excludes auth/audit/disk/transport and is not proof of paged
publication, end-to-end latency or complete epic performance. No live hosts,
fleet traffic, synthetic agent processes or load/soak tests are involved.

## Offline SLO measurement

`RosterSloTests` in `tests/AgentBridge.Host.Tests/Fleet` measures
[5320](https://github.com/danswett/agent-bridge/issues/5320) without sockets,
live hosts, profiles or agent processes. It runs in the existing Host CI suite:
`dotnet test tests/AgentBridge.Host.Tests -c Release --filter FullyQualifiedName~RosterSloTests`.
Ten real publication loops, an in-memory relay registry and ten reducers share
a fake clock. Ten committed state changes each measure the slowest reader;
the simulated fan-out takes 10 ms per peer. CI asserts fleet-wide p99 <=2 s.
This tests publication cadence and reduction, not real network performance.

The shared large-roster fixture supplies 1,500 and 5,000 sessions on ten machines.
Twenty bounded roster-core samples assert find p95 <300 ms and list p95 <1 s,
including JSON projection, excluding authorization, audit, transport and frame
admission. These issue-specific SLO assertions use wall time for CPU work, not
fake zero-duration measurements; they are not load/soak tests or end-to-end proof.
Published-scale probes also run through the actual publisher and relay, pinning
the same latency thresholds over twenty directed samples per operation. Their
five-nines assertion now runs: paged publication (#6394) removed the 64-row
completeness gap. `FleetListTests.The_first_page_meets_its_latency_target_end_to_end_at_scale`
(#6878) times the paged first page through the real operation, authorization and audit
included, at 1500 and 5000 sessions against p95 < 300 ms (measured on a dev VM: 21 ms
and 55 ms).

Output starts `OFFLINE`, identifies scope/counts, reports correct/total reads,
availability against 99.999%, fractional allowed/remaining read-error budget,
PASS/FAIL, freshness p99 and operation p95. Each miss has its own numbered line:
`truncated`, `stale`, `relay_read_failed` or `timeout`; exception text is omitted.
A read is one complete list or exact lookup, not one row; incomplete/incorrect
answers consume budget. At 100,000 reads one miss exhausts the budget.
Small directed samples are regression evidence, not a five-nines production claim.

Discovery-index regressions compare all four roles and every supported state with
a linear oracle over 1,500 sessions on ten machines, including incomplete/offline
neighbors and both name gates. Twenty bounded authenticated/audited discovery
samples assert p95 <300 ms; they exclude transport and live hosts.

### Roster performance and reliability stats (owner, Dec 15)

Every roster read and every `fleet.list` and `fleet.find` call is counted with its outcome, so a
miss is a rate (85 misses of N reads), not a bare count. The host keeps, since it started: reads,
successes, misses by the fixed causes below, and read latency p50/p95; `fleet.list` calls, OK
calls, slow calls (250 ms or more) and latency; `fleet.find` calls by outcome (`found`,
`notFound`, `registryIncomplete`, `cancelled`, `unavailable`, ...) and latency; launches the
roster refused, by `roster-<cause>`; publications and their delay from a change to its put
(p50/p95); and, from the roster as last published (not counted as a read), machines, online,
machines with a record, and record staleness (median and maximum, seconds). Percentiles cover
the last 1,024 values of each. Nothing names an account, machine, session or message.

`agent-bridge-host roster stats [--json] [--profile <name>]` reads them from the running host
(`host.roster.stats`, any local caller). Every 10 minutes the host writes one fixed-key line for
the fleet telemetry collector: `roster stats: reads= read_ok= read_miss= miss_<cause>=…
read_p50_ms= read_p95_ms= list= list_ok= list_slow= list_p50_ms= list_p95_ms= find=
find_<outcome>=… find_p50_ms= find_p95_ms= refused= refused_<cause>=… published=
publish_p50_ms= publish_p95_ms= machines= online= records= stale_p50_s= stale_max_s=`, with `-`
for a value not yet known. Counts are cumulative since the host started.

### Relay-local read miss accounting (first slice of 5563)

The relay-local `RelayFleetRoster` now counts whole-view and exact-ID reads,
including captured messaging-connection reads, in one process-memory counter per
reader. Each miss writes one `roster read miss read=<count> cause=<fixed-code>`
host-log line; it contains no account, machine, session, message or exception text.
Causes distinguish disconnection, unavailable/invalid publication, account or
connection change, pending publication, membership change, cancellation, timeout,
read failure, truncation and expiry. A late completion-fence refusal charges the
original read at most once. Existing returned rows and refusal behavior stay intact;
ordinary offline/known-only rows and absence from a complete, unexpired view are
not read failures; a fresh online record refused as out of order is charged as
stale. An incomplete peer never charges a positive exact-ID match.
An invalid-record cause applies only to the connection and registry snapshot that
failed; a reset or new connection reads as unavailable. Absent-ID expiry checks use current
membership, machine scope and freshness; pin refusals charge the original read,
but consumer result-building failures do not.

`RosterSloMeasurements` uses the same counter and five-nines budget arithmetic.
Zero observations are unknown, not a passing SLO; at 100,000 reads one miss
exhausts the budget. These counters reset with the reader/process, not a durable
fleet-wide production window. The remainder of
[5563](https://github.com/danswett/agent-bridge/issues/5563) is consumer-level
incorrect/timeout accounting outside this relay-local boundary and a production
availability-window/export check; this slice claims neither.
