# Durable partitioned session log behind replicated relays

Part of https://github.com/danswett/agent-bridge/issues/6406.
Part of https://github.com/danswett/agent-bridge/issues/6362.

**Target design, Dec 9, 2026 PT.** The owner selected #6406's **Option A**:
a durable partitioned lifecycle/field log and current-state checkpoints behind
replicated serving relays. A host-held outbox with volatile relay rows is NOT
equivalent: it cannot recover an offline host's rows after all relay memory dies.
This is not Option A (sticky routing) in [relay scale-out](relay-scale-out.md).
No ingress, resource, setting, replica count or deployment changes here.
Until the implementation and rollout gates below land, the relay stays
single-replica. Phase 1 adds no grants, pins or new approval dependency.

**Slice 1 foundation:** `AgentBridge.Relay/FencedSessionLog.cs` provides an internal,
dark append core and atomic store-transition contract, exercised only by fake-store
tests. It checks writer/producer fences, ordered sequences, immutable retries and
separate bounded lifecycle/field results with atomic rejection-floor retirement.
Retirement uses an adapter-sized transaction budget; `pending` commits only bounded
retirement, not the requested append. Pending/unknown retries keep the same operation
identity, including cancellation or exceptions after transaction submission.
No durable adapter or ingress invokes it. Authentication, event allow-list/signature
validation, lease acquisition, backend feasibility and all later slices remain
required; the fake store proves no replicated durability or deployed recovery.

**Slice 2 foundation:** `AgentBridge.Relay/SessionLogProjection.cs` adds a dark,
bounded pure reducer and versioned checkpoint envelope for one bound partition/
publisher. It merges per-field observations, retains offline rows and verified
terminal evidence, checks contiguous offsets/class sequences and preserves
high-water/rejection floors. All rows are last-known, never live/action authority.
Host observation clocks never order or block replay. A pure admission preview must
run inside the same future fenced append transaction, with update/end headroom
reserved before admitting a session; a post-commit capacity refusal holds the view
incomplete, never skips an entry. Checkpoint sizing reserves rejection-floor growth.
Its internal start/fields/end JSON is not a negotiated wire schema or allow-list.
The injected end verifier must authenticate the owning machine and exact operation;
the checkpoint adapter must bind the SHA-256 digest to trusted committed metadata.
Neither exists in production here. Backend persistence/compaction, membership or
publisher migration, live confirmation, ingress and activation remain later work.

**Slice 3 foundation:** dark `AgentBridge.Relay/TableSessionLogStore.cs` implements the record below; fake-SDK tests only.

## 1. Scope and existing boundaries

Amend the memory-only/republication recovery assumption in
[roster protocol](../protocol/roster.md#session-registry-each-machines-sessions),
[fleet registry](fleet-session-registry.md), [roster scale](roster-scale.md) and
[session set](session-set.md), and the volatile-backplane recommendation in
[relay scale-out](relay-scale-out.md). Current behavior remains until activation;
this note specifies its replacement, not guarantees that already ship.

The documented Azure registry checkpoint is best effort, keeps only the quiet
minute and does not gate put acknowledgement. It is not a committed lifecycle
log or a cross-replica sequencer. Machine-roster blobs and sealed arrangement
records are likewise not a substitute for durable session rows.

The log covers authenticated session lifecycle and allow-listed field changes,
plus existing durable message capsules and their custody/outcome metadata.
It does NOT persist terminal streams, raw Noise frames, prompts, questions,
approvals, console drafts or arbitrary relay traffic. The
[mailbox design](doorbell-mailbox-delivery.md), [message delivery](../message-delivery.md)
and [composer guard issue #6335](https://github.com/danswett/agent-bridge/issues/6335)
still own host admission and the one path that types. A relay commit is neither
host mailbox acceptance nor recipient delivery.

Where it runs: interchangeable service relays, with a service-managed durable
store in the account's existing residency boundary. When a relay leaves, another
reconstructs from that store; only sockets and bounded caches are process-local.
No fleet VM, host disk or designated agent session holds the authoritative log.
Hosts keep their existing protected delivery journal/mailbox, and recipients keep
their ingest evidence; these protect local handoff, not relay roster recovery.

## 2. Partition, identity and commit contract

The logical partition key is `(residency boundary, authenticated account ID,
stable owning machine ID)`. It is derived from the authenticated connection and
current membership, never a request-selected account, display name or short node.
Hash logical keys into storage shards; shard placement changes no logical key.
A session key additionally includes roster generation and full execution session
ID. No title, role or fuzzy match joins executions.

Every lifecycle/field entry binds schema version, partition, membership generation,
publisher incarnation, producer sequence, operation ID, event kind and bounded
allow-listed payload. Session entries also bind the exact execution. Preserve
publisher signature evidence where required; a relay log offset is not a signature.
The store assigns a strictly increasing partition offset. A transaction atomically
checks the current writer fence and producer cursor, appends the entry, and updates
the operation-ID result. The current-state reducer consumes committed entries only.
Producer cursors are per lifecycle/field class/incarnation; durable sequences exclude
heartbeat-only puts and are not legacy snapshot sequences. Message dedupe uses account/target-host/
sender/request binding and immutable digest; it does not demand a host publisher sequence.
Reserve separate message and lifecycle budgets, including update/end/checkpoint
headroom for every admitted execution; message backlog cannot consume that reserve.

One partition has one logical writer at a time, on any relay. Lease acquisition
uses the store's linearizable compare-and-swap and returns a monotonically
increasing fencing token; every append and checkpoint publish checks it in that
same durable transaction. Lease time alone never fences an isolated old writer.
The storage adapter must provide a durable, replicated commit and conditional
transactions within a partition; process memory, local disk, eventual blob
overwrite and Redis pub/sub do not satisfy it. Before adapter slice 3, Engineering
records a backend choice, atomic fence/append/result/floor-and-eviction feasibility tests, measured
write amplification and per-partition rate/byte budgets. Provisioning follows
existing resource admission; neither this design nor the choice creates a service.
An ingress replica forwards appends to the lease holder with the original operation
ID; only holder failure/lease expiry permits fenced takeover, not each request.
Bound forwarding/retry queues and return pending/unavailable rather than thrash leases.
Do not append heartbeat or `observedAt`-only republishes (currently every 20 seconds).
They update bounded live presence only; recovery retains the last committed
observation and starts stale until a live authenticated heartbeat arrives.
Coalesce unacknowledged field changes within the recorded rate budget; never drop
acknowledged events or let field churn starve lifecycle/end admission.

Answer success only after durable commit under that backend's replication
contract, never after enqueueing a background flush. An ambiguous timeout reports
an unknown/pending outcome; lookup or retry the SAME operation ID and immutable
content. While its result is retained under section 5, an identical committed retry
returns the prior offset/result; an ID with different content or scope refuses
explicitly. An expired result returns `retry-expired`, not success or a new append.
Lifecycle/field operation IDs derive from their immutable scoped producer sequence;
an ID presented with another sequence refuses. Never mint a new ID or sequence
merely because the acknowledgement was lost. Producer cursors and identity fences
survive compaction and restart; an older publisher cannot overwrite a newer one.
Wall-clock timestamps describe observation, never decide cross-writer order.

Within one partition, all consumers apply the same committed offset order.
Publisher sequences cannot skip predecessors silently: a gap requests bounded
resync and marks the view incomplete. A full authenticated snapshot may establish
a new producer baseline explicitly; it cannot manufacture omitted signed ends.
Stage legacy whole-machine snapshots within their existing 96 KiB/page, 32-page
bounds, binding every page to the same account/generation/publisher/sequence.
Atomically commit a manifest of validated bounded entries only when every page is
present; publish no partial reduction or success. An omitted row becomes unobserved/
incomplete, never ended; `finished` is a field, not authenticated terminal proof.
The host publisher must persist operation identity/sequence and produce the signed
end specified by session-set D2/D3 before automatic end reduction is activated.
On startup reconcile durable execution identities; sign ends only with exact-process-
ended proof, never PID absence/reuse or snapshot omission. Without proof retain rows.
There is no global order across machines or accounts. Account-wide reads carry a
vector of partition offsets and the membership revision they cover, not a claimed
instantaneous global snapshot. Membership change during assembly invalidates
completeness and requires resync.

## 3. Projection, freshness and replica failover

Checkpoints contain the reduced session rows/field versions, signed terminal
evidence, producer high-water/rejection floors, dedupe cursors and exact last applied offset. Publish one
atomically with its fence and integrity/version metadata, only after all referenced
entries are committed. A replacement loads a valid checkpoint and replays its
committed suffix. A missing/corrupt checkpoint rebuilds from retained log; if
neither covers the required prefix, return unavailable/incomplete, never empty.

Log replay restores last-known rows even when their hosts are offline. It does
NOT renew their original observation or heartbeat deadline. Offline, stale,
sharing-off, discovery-held and ended remain distinct. A socket loss or heartbeat
expiry changes presence, not lifecycle; only owning-machine terminal evidence
ends an execution. A reconstructed row is non-actionable until current freshness,
membership, binding and the existing action-specific authority checks pass.
Forget/revocation advances the durable generation fence and removes that
projection from ordinary reads; late entries cannot resurrect it. No signed-end
or roster-trust enforcement prerequisite is waived by persistence.

A relay may serve authoritative reads only after catching up to the requested
committed cursor and checking current membership. An isolated or lagging relay
may label its cache stale/incomplete, but cannot return authoritative `notFound`
or a successful durable write. A complete empty result requires coverage of all
expected partitions for the captured membership revision. A known positive row
does not prove fleet-wide uniqueness against missing partitions.

Subscribe before baseline, bind callbacks to account/connection/generation, then
apply contiguous changes after its offset vector. Resume cursors use durable
partition offsets plus schema/membership generation, not a relay's process-local
stream generation. A gap or expired cursor requests a bounded fresh baseline,
never a partial-as-complete view or per-row polling. Legacy `registryStreamV1`
keeps its existing generation/revision rules; advertise a separate negotiated
capability only after new protocol vectors and both reader paths exist.

Sockets still need routing: an authenticated account/device directory maps each
connection to a relay and a store-fenced connection generation. An old holder must
fail the generation check before forwarding after replacement. Cross-replica
wakeups are hints to tail committed offsets, not the durable transport. Lost
wakeups are recovered by bounded background tailing from stored cursors; multiple
relays never create separate truths. No account is permanently homed on one relay.

## 4. Message replay and two-stage dedupe

Engineering's ruling associated with
[PR #6426](https://github.com/danswett/agent-bridge/pull/6426) is **at least once**:
recovery keeps the same message ID and explicitly marks replay. Do not promise
exactly-once model receipt. New sends and relay-driven recovery are distinct:
senders query the existing ID/outcome, not resend with new IDs.

### Reuse the custody foundation, do not create a parallel queue

Re-back `RelayMessageQueue` (#5062) with the partitioned log, preserving its
conditional acceptance, per-session heads, request-binding dedupe and sender-scoped
lookup. The existing account-wide ETag-CAS document supports v2 and evidence-fenced
v3 under a 192 KiB ceiling. Migration preserves `RelayMessageEvidence` unchanged,
including its authenticated account/sender-device binding; refuse mismatched
evidence and v2-with-evidence before rewriting custody. Keep the v3 anti-downgrade
fence through cutover AND rollback so an older writer cannot strip that proof.
Its `RelayMessageBounds`, `messageTtl`, `receiptRetention` and v1 `migration-required`
refusal stay binding until an explicit, versioned storage migration replaces them.
Cross-partition account quotas need shared conditional reservations, not per-relay
counters; reserve before append, release only after a proven abort/retirement.
The migration marker permits one custody authority, never old-document plus new-log
dual admission. `RelayApp`/`RelayHub` already wire `message-put` admission:
`Relay:Messages:Enabled` defaults off, but enabled ingress durably accepts today.
End-to-end delivery/recovery remains unwired and `agentStoreForwardV1` unadvertised;
this new scalable backing activates neither.

Persist unchanged `DurableMessageCapsule` bytes, not captured Noise frames:
reconnected channel keys/counters differ. Reuse its P-256/HKDF/AES-GCM and versioned
AAD binding, `RelayTargetKeyStore` and `RelayMessageComposer` retry ciphertext.
Use claim-signing-v2 `DurableMessageEligibility` for grant-free agent sessions,
not the grant-requiring legacy `DurableMessageAdmission` path. Encryption alone
is not sender authentication; preserve the signed claim/device proof, exact
incarnation, current approvals/kill-switch checks and immutable content binding.
Owner messages keep their existing owner-authenticated route/class; this does not
reclassify an agent as owner. Extend existing wire vectors for replay/rotation/limits,
not a second sealing format; absent/changed keys refuse without resealing.
Keep #6399's protected sender custody. It is never deleted by age (#6809): an item
is released only by `delivered`, a durable receiver `queued`, or a send that never
left or was refused before delivery; a full outbox (1,024 files or 64 MiB) refuses
new sends `custodyFull`, and host status shows what is held. From 75% full, aged items are archived, not deleted (#9847). Later sender
receipt/resend integration keeps the original ID and exposes unknown outcomes.

Append a capsule to the destination machine's message stream. First offers to
each target session follow committed offset order; concurrent senders have no prior
ordering promise. Per-session durable outcome cursors/heads advance independently:
an uncertain or unacknowledged head parks only that session, not other sessions or
registry projection. Partition append order is not a global delivery barrier.
Recovery can repeat an earlier ID after a later offer was accepted, but never
relabels it as a new message or orders effects by a new arrival timestamp.
`replay=true` is authenticated transport metadata attached on any recovery offer,
including an offer whose previous delivery is unknown; original identity, content
and acceptance time stay unchanged. It confers no authority or permission to type.
Never replay terminal output or previously issued console keys.

**Host dedupe.** Check the scoped message ID, immutable content and current
authority/incarnation against the existing protected queue/journal before
admission. Payload flush plus mailbox/journal commit precedes a **host-accepted**
ack (distinct from the relay receipt named `queued`). Duplicates return the recorded outcome without another queue
entry, mailbox sequence, TTL reset or doorbell obligation. A changed body,
sender/class or target under that ID refuses; unknown durable history holds
rather than guessing. Host TTL starts at original host acceptance, not relay replay.
Owner messages keep the mailbox's no-expiry rule and reserve; expired agent/system
bodies are not offered as live. An uncertain typed handoff stays parked under
the existing no-retype rule, even if a relay re-offers the ID.
Relay `messageTtl` instead bounds relay custody before committed host confirmation.
`failed:expired` means that confirmation is missing, NOT that the host never wrote:
a late host ack cannot cause new delivery or revive an expired body. Preserve the
same-ID reconciliation evidence without silently changing that terminal receipt.

**Recipient dedupe.** The reader's durable ingest log binds account, target
incarnation, message ID and part identity to immutable content, and serializes
readers. Record ingested before emission, flush output, record emitted, then
commit the host page. Already-emitted IDs/parts are not emitted again by an
ordinary read; ingested-but-unemitted entries remain eligible. If output was
flushed but its emitted marker was lost, recovery may emit it again with the same
ID and visible replay flag. That unavoidable crash window is at least once, not
proof that the model consumed it. Log/commit uncertainty never becomes delivery
success. Explicit person/agent page replay remains visibly deliberate and does
not create a second host delivery. Propagating the replay flag through mailbox
pages and both reader doors is required before durable replay is enabled.

Relay receipts remain only `queued`, `delivered-to-host`, `failed:expired` and
`expired-retention`; do not store reader/session-delivery states in that schema.
Host acceptance, reader emission and host `read` belong to their own durable
journals. Each per-session cursor advances only with its durable outcome, never
on disconnect. Committed host confirmation changes relay `queued` to
`delivered-to-host` and retires ciphertext; it is not model receipt. Later host/
reader outcomes remain idempotent and need separately versioned writers/readers
before any new sender-visible state is advertised.
Revocation, account change or unsupported replay peers hold/refuse explicitly,
never downgrade to new-ID typed delivery.

## 5. Retention, privacy and bounded failure

Lifecycle/field result retention is separate from row lifetime and message custody.
Keep results for at most 24 hours from durable commit, bounded additionally to
4,096 results and 4 MiB per partition, split equally into lifecycle/end and field
pools. Each pool retires its own oldest committed-offset prefix at its age/count/
byte limit; field churn cannot evict lifecycle/end results. Retries never renew
retention. These are maximums, not a guaranteed 24-hour lookup window.
Append and lookup expire results using store time before returning a retained result.
Backpressure if a single bounded result cannot fit; never append without capacity
for its atomic result/floor transaction. Message IDs retain section 4's existing
request-binding, receipt and tombstone rules, not lifecycle producer sequences.

Before removing any result, atomically advance a durable `rejectedThroughSequence`
floor through its sequence for that partition/membership/class/incarnation.
Evict only contiguous producer prefixes in bounded adapter-sized chunks; each chunk
advances its floor and deletes its mappings in one fenced transaction. Every append checks that floor, including
after restart or compaction: a sequence at/below it returns `retry-expired` without
appending, even if its operation ID is no longer indexed. Above it, a missing result
at/below the committed producer high-water mark returns `unknown` and holds for
reconciliation, never re-appends or fabricates the original offset/result.
Unavailable floor/cursor state returns unavailable. A caller cannot turn either
expired or unknown into a fresh operation merely by choosing another ID/sequence.
`retry-expired` identifies a retired committed sequence, not proof of the supplied
content or its original result. For it or `unknown`, the host publisher retains its
original outbox and requests an authoritative scope/high-water/current-projection
read. Matching operation-bound state, signed-end proof or superseding field evidence
below settles the outbox; otherwise it stays visibly pending for storage/recovery
reconciliation, never re-signed as a new end. Missing reconciliation blocks activation.
Authoritative same-field/scope version AND committed high-water at/beyond the old
sequence settle its field outbox as superseded, not proof of its original result.
A new current field value may use a fresh sequence after reconciliation, never re-ID old work.
Floors/high-water marks are committed metadata carried through checkpoints, suffix
replay and compaction; deletion cannot outrun their recoverable durable coverage.
Retire old producer cursors only behind a durable membership/incarnation fence
that rejects their entire scope; never accumulate an unbounded cursor per restart.
Fake-clock/store tests must cover retries just before/at expiry, count/byte eviction,
changed-content/sequence retries, missing results, and crashes around floor/deletion,
then restart/compaction: expired operations never append twice or claim old results.

Live and last-known offline session rows survive log compaction in current-state
checkpoints until authenticated end or explicit authorized forget/revocation/
account deletion. No timeout-based offline deletion policy is selected here.
A timer or storage quota cannot silently erase the offline inventory.
Keep producer high-water marks and terminal/dedupe fences so an old publisher
cannot revive an ended execution. Compaction first verifies a recoverable
checkpoint and durable consumer coverage; an offline cursor outside the retained
suffix gets an explicit cursor-expired baseline, never invented history.
Signed-end proofs required by a current projection cannot be discarded with that
suffix. This does not add a cross-device Ended UI or change sealed arrangements.

Message bodies follow the mailbox's existing expiry and seven-day replay horizon,
including owner no-expiry before read; never trim an unread owner body to enforce
a replay horizon. Relay custody retains its separately configured TTL/receipt
rules above, not an invented seven-day relay-receipt expiry. Terminal body reclamation preserves ID/outcome fences. A
recipient log trimmed under that horizon must not be fed an older ordinary
delivery: enforce a retained delivery floor/generation at host and relay, or hold
for explicit recovery. A reset/missing recipient journal is unknown, not permission
to emit all historical messages again.

Bound record/page bytes, retained inventory, partition backlog, staging and subscriber
buffers; backpressure new sessions/messages with a fixed reason rather than evicting
offline rows/unread work. Reserved lifecycle/update/end headroom remains available.
Expose capacity; only existing machine-level forget is proposed, not per-session forget.
Unprovable ends stay retained and quota-bound until that machine is forgotten, which
also removes its live rows: an explicit residual limitation, not unlimited inventory.
Revocation/forget purges affected projections/capsules under a generation fence;
account deletion purges bodies/metadata, checkpoints and backups under existing deletion policy.
Keep only permitted non-identifying fences, or retire the entire generation so
deletion cannot allow resurrection. Deny reads immediately; retries cannot restore
purged bodies. Device-local journals follow their existing cleanup boundaries,
not an unfulfillable promise to erase a disconnected device remotely.
Storage/replication loss refuses durable writes and authoritative reads; retain
already accepted work. An isolated relay may continue unrelated existing live
channels under their existing rules, never claim durable admission through them.
Checksums/versions detect torn or corrupt state; recovery never skips an unknown
entry and calls the remaining history complete. New schema readers refuse
unsupported required events and expose incomplete status.

Persist only the registry allow-list and protected capsules. Existing relay-visible
bounded session names, owner principals, PR and state fields become durable data;
the old quiet-minute erasure no longer describes that proposed storage. Detail
titles stay sealed, paths/transcripts stay excluded, and durable storage does not make
unsigned rows trusted. Apply current account isolation, service access and
at-rest protection; no plaintext payload in diagnostics. Logs/metrics use fixed
reason codes, counts, sizes and latency, never account/device/session IDs, names,
bodies, keys or tokens. Update the linked registry privacy table with the cutover
contract; diagnostic "not logged" still applies, not "never durably stored".
The existing privacy, isolation, encryption-at-rest and deletion tests are Phase 1
technical gates. Additional consent/retention-policy controls stay Phase 2, not a
new owner approval dependency or a reason to choose the weaker volatile design.

## 6. Migration and activation

1. Ship the storage/reducer seams and fake recovery vectors dark. Keep legacy
   publication and the current single serving replica unchanged.
2. Record backend feasibility/capacity; implement the durable adapter, signed-end
   publisher dependency, protocol negotiation, projection, routing and purge paths.
   Shadow writes compare committed reductions; the existing roster and durable
   message-custody paths remain authoritative, with no new durability promise.
3. Before cutover, fence new `message-put` admissions and drain every enabled
   `Relay:Messages:Enabled` writer and in-flight ETag-CAS update before copying
   v2/v3 custody, preserving evidence and its anti-downgrade fence. Drain registry
   writes for each partition, checkpoint its accepted legacy snapshot as a baseline,
   then atomically record the cutover offset/generation and switch acknowledgement
   authority to durable append.
   Legacy omissions remain incomplete; an offline row already lost before
   cutover cannot be reconstructed or claimed recovered. Late legacy writes are
   fenced, not dual-acknowledged. Resume from the committed marker after a crash.
   The marker records the minimum compatible storage/protocol version. Relay
   startup must read it before serving and fail closed on unknown/incompatible state.
4. With one serving replica, verify committed recovery while fake hosts remain
   disconnected, dedupe and replay vectors, byte budgets and visible failure.
   Include enabled-ingress custody accepted before cutover, concurrent/retried
   puts, stale-writer refusal and evidence-preserving compatible rollback.
   Route only negotiated peers to durable-message recovery; legacy peers retain
   their existing route and explicitly weaker guarantee, not a silent fallback.
5. Only after shared ordering, directory fencing, replay-capable host/readers and
   approved rollout evidence exist may staging test two serving replicas.
   Production remains one until its separate rollout admission; no resource,
   host-management or replica change is authorized by merging this design.

Rollback before cutover discards only shadow state. After durable acceptance,
retain the log/checkpoints and use a compatible durable reader/writer, even if
serving is pinned back to one replica. Before cutover, the deploy owner must bound
automatic previous-digest smoke recovery and manual `rollback_to` to a validated
compatible-digest floor; pre-marker binaries cannot enforce their own refusal.
Keep a compatible recovery digest available and test both workflow paths before
activation. If none qualifies, deploy recovery leaves durable admission unavailable
with a named reason rather than starting volatile-only code or deleting records.
This plan changes no workflow or production automatic-deploy authority in this PR.

## Backend record: Azure Table Storage (Dec 11 2026)

The feasibility record section 2 requires before adapter slice 3. **Engineering ruling (Dec 11):** Azure Table Storage in the EXISTING roster StorageV2
account (`infra/modules/roster-store.bicep`, Standard_LRS, shared key off, blob only
today). Cosmos DB is not chosen: a new resource, RU cost and another identity surface.
No provisioning and no relay wiring happen before the cutover slices. Enabling the
table service, its encryption setting and a table-scoped data role for the relay's
managed identity is a separate, later infra PR through normal resource admission.
LRS writes return only after all three synchronous replicas are written, which meets
section 2's replicated-commit contract within one datacenter; whether zone loss must
also be survived (ZRS) is decided in that infra PR, not here.

Sources (Microsoft Learn, read Dec 11 2026): [Scalability and performance targets for Table storage](https://learn.microsoft.com/en-us/azure/storage/tables/scalability-targets), [Performing entity group transactions](https://learn.microsoft.com/en-us/rest/api/storageservices/performing-entity-group-transactions), [Understanding the Table service data model](https://learn.microsoft.com/en-us/rest/api/storageservices/understanding-the-table-service-data-model),
[Common REST API error codes](https://learn.microsoft.com/en-us/rest/api/storageservices/common-rest-api-error-codes), [Table Storage error codes](https://learn.microsoft.com/en-us/rest/api/storageservices/table-service-error-codes), [Data redundancy](https://learn.microsoft.com/en-us/azure/storage/common/storage-redundancy), [Design for query](https://learn.microsoft.com/en-us/azure/storage/tables/table-storage-design-for-query).

| Table Storage limit (Learn) | Value |
|---|---|
| Entity group transaction | At most 100 entities, payload under 4 MiB, one PartitionKey, each entity once, one change set, atomic |
| Entity size | 1 MiB, all property values included |
| Properties per entity | 255 including PartitionKey, RowKey, Timestamp: 252 custom |
| String / binary property | 64 KiB (strings are UTF-16, about 32 K characters) |
| PartitionKey / RowKey | Strings up to 1,024 characters; no `/`, `\`, `#`, `?` or control characters |
| Per-partition target | Up to 2,000 entities/s (1 KiB entities) |
| Per-account target | 20,000 transactions/s (1 KiB entities). The blob page now states no architectural account limit, but the table page still lists 20,000; we plan against 20,000 |
| Throttling | 503 `ServerBusy` or 500 `OperationTimedOut`; Learn: a timed-out operation "may or may not have succeeded", query state before retrying |

### Layout: one logical partition is one table partition

PartitionKey is a hex HMAC, under a relay-held key, of the logical partition
`(residency, account, machine)`, so every transaction for one log stays in one table
partition and a key reveals no identity. Rows (RowKey; sequences and offsets zero-padded
to 19 digits):

| Row | Contents | Size |
|---|---|---|
| `S` (state) | Fence, lease holder and expiry, producer scope, last offset, per-class high-water, `rejectedThroughSequence`, retained result count/bytes, log start, checkpoint pointer (offset, chunk count, SHA-256, version) | Under 1 KiB, about 20 properties |
| `E~{offset}` (entry) | The serialized `CommittedEntry` as binary: at most `RosterFields.MaxRecordBytes` (96 KiB, 98,304 bytes), split 64 KiB + 32 KiB over two properties | At most about 97 KiB |
| `R~{class}~{membership}~{incarnation}~{sequence}` (result) | Self-contained copy of the same `CommittedEntry`, so lookup never depends on an uncompacted entry row. The key carries the producer scope that `FencedSessionLog.Id` binds, so incarnations never collide; it is 76 characters (19-digit numbers, 32-hex GUID), far under the 1,024 limit | Same as `E` |
| `C~{offset}~{n}` (checkpoint chunk) | Up to 15 binary properties of 64 KiB: 960 KiB of checkpoint bytes, 64 KiB left for keys and metadata | Under 1 MiB |

Every write transaction updates `S` with `If-Match` on its ETag. Lease acquisition is
the same conditional update with `Fence + 1`; the first row is an insert that fails
`EntityAlreadyExists` if present. Single-entity reads and writes on the primary are
strongly consistent, which gives the linearizable compare-and-swap section 2 needs.

### 1. One append in one transaction

| Operation in one batch | Entities | Payload (worst case) |
|---|---|---|
| Update `S` (fence/producer checked against the read state, `If-Match` ETag) | 1 | About 1 KiB |
| Insert `E~{offset}` and the scoped `R` row | 2 | 2 x 131,072 bytes (96 KiB base64-encoded) = 256 KiB |
| Delete retired results, floor advanced in `S` | At most 64 (the core's default retirement budget) | About 0.5 KiB each, about 32 KiB |
| **Total** | **67 of 100** | **About 290 KiB of 4 MiB (14x headroom)** |

The adapter must refuse a retirement budget above 97 (100 minus the three append
entities) and check both limits before sending. A `pending` result commits only `S`
plus its deletes (at most 65 entities). Deletes use `If-Match: *`, so a missing result row
fails the whole batch: unavailable, never an unproved floor.
Checkpoints (`SessionLogProjection` bound: 4,096 rows, 4 MiB) do not fit one batch:
4 MiB is 5 chunk entities of 960 KiB, and base64 makes each about 1.25 MiB on the wire.
Stage chunks two entities per batch (2.5 MiB) under a new checkpoint offset; they are
invisible until one publish transaction updates the `S` pointer (offset, chunk count,
SHA-256) under the fence and deletes the previous checkpoint's chunks (at most 6
entities). A crash between staging and publish leaves unreferenced chunks to delete
later, never a partial checkpoint. A typical checkpoint (73,417 bytes for 64 fully
enriched rows, about 1.15 KiB a row; 500 rows is about 560 KiB) is one chunk. Slice 5b's
legacy baseline manifest (32 pages of 96 KiB) uses the same stage-then-pointer pattern.

### 2. Throughput and headroom

Planning workload (no heartbeat-only appends, section 2), on the roster fixtures of
1,500 and 5,000 sessions over ten machines (ten partitions): one coalesced field change
per session every 30 s, and a **mean execution lifetime of 1 hour**, so executions start
at N / 3,600 per second and each adds 2 lifecycle appends (start, end). Total appends/s
= N / 30 + 2N / 3,600. Entity operations per append: 3 at commit, 1 inline result
eviction once a pool is full, about 1.01 for compaction (one entry delete plus `S` per
99) and about 0.003 for checkpoints: about 5; one extra replica tailing each append: 6.

| Load (2 replicas) | Field + lifecycle appends/s, account | Per partition | Entity ops/s per partition | vs 2,000 | Account ops/s | vs 20,000 |
|---|---|---|---|---|---|---|
| 1,500 sessions | 50 + 0.83 = 50.8 | 5.1 | 30.5 | 66x | 305 | 66x |
| 5,000 sessions | 166.7 + 2.8 = 169.4 | 16.9 | 102 | 20x | 1,016 | 20x |
| Recorded cap | n/a | 120 (100 field + 20 lifecycle) | 720 | 2.8x | n/a | n/a |

The account target allows 20,000 / 6 = 3,333 appends/s; at 1/30 + 2/3,600 = 0.0339
appends/s per session that is about 98,000 sessions, or nineteen 5,000-session accounts.
A 10-minute mean lifetime would add 16.7 lifecycle appends/s per 5,000 sessions (18x).
Background tailing (one query per partition per replica per 30 s) is under 1 op/s; replicas forward, not multiply, writes.
**Recorded per-partition budget:** at most 100 field appends/s (unacknowledged field
changes coalesce above it), a separate 20 lifecycle appends/s reserve that field churn
cannot consume, 256 KiB/s of entry content, and at most one checkpoint per 60 s. Over
budget returns `pending` with a fixed reason; nothing is dropped.

Learn states targets in entities and transactions, assuming 1 KiB entities. The byte
rows below are OUR conversion (KiB moved / 1 KiB), not a Learn target; measure them.

| Per partition | Entry writes (`E` + `R` + 1.1 KiB rows) | Checkpoint writes | Tail reads, 1 extra replica | KiB-equivalents/s | vs 2,000 |
|---|---|---|---|---|---|
| 5,000 sessions | 58 | 9 (560 KiB per 60 s) | 20 | 87 | 23x |
| Cap, checkpoint at most per 60 s | 644 | 68 (4 MiB / 60 s) | 256 | 968 | 2.1x |
| Cap, checkpoint per 1,024 entries only (rejected) | 644 | 480 (4 MiB per 8.5 s) | 256 | 1,380 | 1.4x |

### 3. Write amplification

| Logical write | Entities written | Bytes stored per logical byte |
|---|---|---|
| Append, 1 KiB entry | 3 (`S`, `E`, `R`), later 1 result delete and 1 entry delete | 2L + about 1.1 KiB: 3.1x at 1 KiB, 2.0x at 96 KiB |
| Checkpoint, C bytes | ceil(C / 960 KiB) chunk inserts + 1 `S` update + old-chunk deletes | About 1.0x (C), every 1,024 entries or 15 changed minutes, at most once per 60 s |
| Checkpoint amortized per append | | +0.55x typical (560 KiB / 1,024), +4x worst (4 MiB / 1,024) at 1 KiB entries |
| Compaction | 1 `S` update per 99 entry deletes | No payload bytes |

Base64 adds a third to binary bytes on the wire, not at rest. Indexing results by
offset instead of copying the entry would cut appends to about 2.1x; that coupling of
result and log retention is a measured-later optimization, not slice 3.

### 4. Floor and eviction chunks

Each eviction chunk is one batch: update `S` (advance `rejectedThroughSequence` to the
last deleted sequence and decrement the retained count/bytes) plus at most 64 deletes
of the contiguous `R` rows above the old floor. Cost: one request, at most 65 entity
operations, about 33 KiB of payload. Steady state needs no separate chunk: a full pool
retires one result inside each append. The worst case, both 2,048-result pools expiring
together after 24 idle hours, needs 4,096 / 64 = 64 chunks, each returned as `pending`
and committed before the requested append. Log compaction after a published checkpoint
deletes contiguous `E` rows below it in chunks of 1 `S` (log start, under the fence) plus
99 deletes: 1,024 entries need 11 chunks; 60 s at the cap (7,200 entries) needs 73.

### 5. Ambiguous commit: read back, never retry blind

A timeout, transport failure, 500 `OperationTimedOut`, or `EntityAlreadyExists` on an
insert after send is resolved by POINT reads only (PartitionKey and RowKey; Design for
query: `or` over RowKeys is a partition scan): read `S` (ETag e1), the scoped `R` row, `S` again (e2). Independent reads share no snapshot, so the observation is
valid only if e1 = e2: every write transaction rewrites `S`, so no commit, retirement or
fence change happened between them. Otherwise repeat, at most 3 times (9 point reads),
then `unknown`. Store time `now` is the response time of the second `S` read. Batches are
atomic, so the `R` row exists exactly when that append committed and is unretired.

| Read-back observation (e1 = e2) | Decision |
|---|---|
| `R` matches operation ID, scope and content; `now` < its time + 24 h; sequence above the floor; retained count/bytes within pool limits | Committed: return its stored offset |
| `R` matches but expired by store time, or its pool is over limit (retirement owed) | `pending`: re-run the same transition, which retires first; never success |
| `R` present, different content | `operation-conflict` |
| `R` absent, `S` fence differs from the writer's | Fenced out: `stale-fence`; forward the same operation ID to the new holder; no lease takeover |
| `R` absent, sequence at or below `rejectedThroughSequence` | `retry-expired` |
| `R` absent, sequence at or below high-water | `unknown`: hold for reconciliation |
| `R` absent, sequence is high-water + 1, same fence | Not committed: re-evaluate the SAME transition with `If-Match: e2` |
| e1 never equals e2, or a read fails | `unknown`; the caller keeps the original operation ID |
| Any other combination, e.g. `R` at or below the floor | `unavailable`: inconsistent state, never initialized or guessed |

A 412 `UpdateConditionNotSatisfied` on `S` proves the whole batch failed: re-read and
re-evaluate, at most 3 times, then `pending`.

### 6. Throttled or unavailable backend

503 `ServerBusy` and 500 `OperationTimedOut` back off exponentially with jitter (100 ms
doubling, 2 s cap, at most 4 attempts, 5 s per operation); every post-send failure goes
through read-back first. Then the append returns `pending` or `unavailable` with a fixed
reason and the partition enters an explicit degraded state (metric and status, probed
every 30 s): no silent loss and no fabricated success. The holder keeps its lease while
degraded: the lease (30 s, renewed every 10 s) outlives the backoff, and throttling or
`unavailable` never triggers a takeover, so there is no lease thrash. Until activation the
relay keeps serving its in-memory `SessionRegistry` and `RegistrySnapshot` view; after it,
readers keep the last committed checkpoint and label the view stale/incomplete.

### 7. Rollback

Until activation the adapter is dark: not registered, no table, no role. Production
stays on the in-memory `SessionRegistry` plus the best-effort `RegistrySnapshot` blob.
Shadow writes (section 6 step 2) can be stopped and their rows deleted. Slice 5c's
cutover marker is a conditional (ETag) row read before serving. While no durable
acceptance follows the marker's cutover offset, a compatible binary can conditionally
set it back to legacy-authoritative. After any durable acceptance, reversal means a
compatible durable reader/writer pinned to one replica, keeping log and checkpoints;
clearing the marker to return to volatile acknowledgement is not allowed.

### 8. Slice 3 feasibility tests (fake SDK, no network)

| Test | Proves |
|---|---|
| `Append_FenceEntryResultAndFloor_OneBatch` | `S`, `E`, `R` and retirement deletes in one change set, one PartitionKey |
| `Append_StaleFence_CommitsNothing` | A higher fence in `S` refuses with no row written |
| `Eviction_FloorAndDeletes_AllOrNothing` | A fault inside a chunk leaves floor and rows unchanged; a missing `R` row fails the chunk |
| `AmbiguousCommit_ReadBack_DecisionTable` | Every row above via point reads only: moving `S` ETag, expired or retirement-owed result answers `pending`, another incarnation's key never matches, fenced out |
| `EtagConflict_ReevaluatesBounded_ThenPending` | 412 re-reads and re-evaluates at most 3 times |
| `Throttled_BoundedBackoff_DegradedNoLeaseChange` | 503 and 500 vectors, 5 s cap, degraded status, lease untouched |
| `Batch_Boundary_100Entities_4MiB` | 100 entities and just under 4 MiB send; 101 or 4 MiB refuse before send |
| `Entity_Boundary_64KiBProperty_1MiB_252Properties` | Entry and checkpoint chunk splits at each limit |

### 9. Measured later on a real account, not now

After the infra PR is admitted, staging measures: batch latency p50/p99, actual wire
bytes with base64 and MIME framing, sustained per-partition rate at the 720 ops/s cap,
503 rate and recovery, ambiguous-commit frequency and checkpoint publish time. Results
update this record before slice 13c activation. The infra change (table service, table
encryption, Storage Table Data Contributor on the table only, redundancy choice) is
admitted by the infra owner through normal resource admission, not by this design.

## 7. Numbered implementation slices

WHOLE estimates include tests, docs and carries; each PR targets below 400 and
MUST stay below 460 if sensitive, 800 otherwise. Split again before exceeding
the applicable cap. These are plans, not writer/rollout grants. Every code slice
uses RED-first xUnit with fake store, clock, routing, host and recipient boundaries;
no network, real host or console keys.

| Order | Bounded slice and proposed seam | WHOLE | Depends on / acceptance |
|---|---|---|---|
| 1 | **First code slice: fenced partition append core** in `AgentBridge.Relay`, a new store interface and fake-store xUnit tests | 280-380 | This design; commit-before-ack, stale-fence refusal, retained identical-ID replay, conflicting-ID refusal, bounded results/rejection-floor expiry and crash before/after commit |
| 2 | Pure lifecycle/field reducer and checkpoint contract | 260-380 | 1; disconnected-host recovery, omission/finished never end, gaps/corruption, retained offline rows, high-water/rejection-floor and signed-end/generation vectors |
| 3 | Durable backend adapter: conditional append/result and bounded floor/eviction transactions | 260-390 | 1; backend feasibility/rate/byte/transaction-chunk budgets: satisfied by the Azure Table Storage backend record above; replicated commit/CAS, atomic floor-plus-delete chunks, fake SDK faults and ambiguous commit, no provisioning |
| 4 | Durable checkpoint, suffix replay and safe compaction adapter | 260-390 | 2-3; crash at checkpoint publication/deletion, rejection-floor/high-water and dedupe/terminal fences survive result eviction, compaction and restart |
| 5a | Host lifecycle publisher operation identity and signed-end integration | 240-380 | 2, session-set D2/D3 signed-end contract/verifier; durable identity/sequence; lost-ack end expiry reconciles signed proof after field bursts; superseded-field reconciliation/new-value vectors; unknown holds original outbox; startup signs ends only with exact-process-ended proof, otherwise retains quota-bound rows; no PID/omission inference |
| 5b | Paged publication staging and atomic manifest admission, dark | 260-390 | 3-4,5a; all/missing/reordered legacy pages, independent producer classes, lifecycle reserve, no heartbeat-only appends |
| 5c | Single-replica cutover marker and startup compatibility fence, dark | 240-380 | 5b; crash-safe baseline, minimum storage/protocol version, unavailable store/old binary refuses service |
| 6 | Negotiated durable roster cursors/baseline and publisher outcome/reconciliation frames plus relay handler | 240-380 | 1-2,5c; authoritative scope/high-water/projection reads; append offset/pending/unavailable/retry-expired/unknown vectors; membership-vector race, bounded gap resync, adjacent-version/retired-scope refusal; no client activation |
| 7 | Host/shared C# roster reader, then JS reader in a separate PR | 220-380 each | 6; same replay/freshness/offline/empty vectors, no new action authority |
| 8 | Store-fenced writer/socket routing and cross-replica forwarding seam | 260-390 | 3,6; two fake relays, bounded holder forwarding/takeover, reconnect fence, lost wakeup; replicas still one |
| 9 | Existing capsule/Eligibility, key-store/composer and replay-wire integration vectors | 240-380 | 1; claim-signing v2, grant-free authority, unchanged ciphertext/ID, rotation/byte refusal; no raw Noise replay |
| 10a | Queue v2/v3-to-log custody migration and conditional account quota reservations | 260-390 | 3-4,5c,9; enabled-ingress custody and in-flight puts, one authority, unchanged account/sender-bound evidence, v2-with-evidence refusal, v3 downgrade fence through cutover/rollback, retained bounds/receipts/tombstones, no mixed storage or over-admission |
| 10b | Per-session relay offer/outcome cursors and sender custody/receipt integration | 260-390 | 8,10a; one parked session cannot block another, TTL/late-ack ambiguity, original ID after sender pruning |
| 11 | Host mailbox replay admission/dedupe and outcome propagation | 260-390 | 9,10b, #6335 guard; duplicate/conflict, host-vs-relay TTL/class/incarnation, parked handoff never retyped |
| 12 | Recipient ingest/replay propagation, CLI then MCP in separate PRs | 220-380 each | 11, #6426 semantics; ingested/emitted/commit crash windows, same ID plus replay flag, retained delivery floor |
| 13a | Durable purge/generation retirement and privacy-table contract | 240-380 | 4,10a-12; revoke/delete during replay, checkpoint/backup coverage, offline inventory quota reserve, no payload diagnostics |
| 13b | Deploy compatibility floor for automatic smoke recovery/manual rollback | 220-380 | 5c; reject pre-marker digest, compatible recovery available, no compatible digest leaves admission unavailable |
| 13c | Single-replica activation and recovery tests/docs | 220-380 | 5a-13b; fake total-relay restart with offline hosts, existing privacy/test gates; no new grant/pin or approval dependency |
| 14 | Replicated-serving rollout/runbook and separately bounded configuration cut | 180-360 each | 13c; approved staging failover evidence, compatible rollback and measured capacity before any production replica increase |

Required faults: isolated fake writers, total cache loss, offline hosts across recovery,
lagging-replica absence, account switch/revocation during replay, duplicate offers
and crashes at every durable/emit boundary. Show custody, never exactly-once side
effects or a live SLO claim.
