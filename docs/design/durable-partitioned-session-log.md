# Durable partitioned session log behind replicated relays

Part of https://github.com/danswett/agent-bridge/issues/6406.
Part of https://github.com/danswett/agent-bridge/issues/6362.

**Design only, Dec 9, 2026 PT.** The owner selected #6406's **Option A**:
a durable partitioned lifecycle/field log and current-state checkpoints behind
replicated serving relays. A host-held outbox with volatile relay rows is NOT
equivalent: it cannot recover an offline host's rows after all relay memory dies.
This is not Option A (sticky routing) in [relay scale-out](relay-scale-out.md).
No product code, resource, setting, replica count or deployment changes here.
Until the implementation and rollout gates below land, the relay stays
single-replica. Phase 1 adds no grants, pins or new approval dependency.

## 1. Scope and existing boundaries

Amend the memory-only/republication recovery assumption in
[roster protocol](../protocol/roster.md#session-registry-each-machines-sessions),
[fleet registry](fleet-session-registry.md), [roster scale](roster-scale.md) and
[session set](session-set.md), and the volatile-backplane recommendation in
[relay scale-out](relay-scale-out.md). Their descriptions of current behavior
remain current until activation; this note specifies the replacement, not a
claim that those guarantees already ship.

The documented Azure registry checkpoint is best effort, keeps only the quiet
minute and does not gate put acknowledgement. It is not a committed lifecycle
log or a cross-replica sequencer. Machine-roster blobs and sealed arrangement
records are likewise not a substitute for durable session rows.

The log covers authenticated session lifecycle and allow-listed field changes,
plus durable queued-message envelopes and their acceptance/outcome metadata.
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

One partition has one logical writer at a time, on any relay. Lease acquisition
uses the store's linearizable compare-and-swap and returns a monotonically
increasing fencing token; every append and checkpoint publish checks it in that
same durable transaction. Lease time alone never fences an isolated old writer.
The storage adapter must provide a durable, replicated commit and conditional
transactions within a partition; process memory, local disk, eventual blob
overwrite and Redis pub/sub do not satisfy it. Backend selection/provisioning is
an implementation task, not authorization to create a service in this PR.

Answer success only after durable commit under that backend's replication
contract, never after enqueueing a background flush. An ambiguous timeout reports
an unknown/pending outcome; lookup or retry the SAME operation ID and immutable
content. An identical committed retry returns the prior offset/result; an ID
with different content or scope refuses explicitly. Never mint a new ID merely
because the acknowledgement was lost. Producer cursors and identity fences
survive compaction and restart; an older publisher cannot overwrite a newer one.
Wall-clock timestamps describe observation, never decide cross-writer order.

Within one partition, all consumers apply the same committed offset order.
Publisher sequences cannot skip predecessors silently: a gap requests bounded
resync and marks the view incomplete. A full authenticated snapshot may establish
a new producer baseline explicitly; it cannot manufacture omitted signed ends.
There is no global order across machines or accounts. Account-wide reads carry a
vector of partition offsets and the membership revision they cover, not a claimed
instantaneous global snapshot. Membership change during assembly invalidates
completeness and requires resync.

## 3. Projection, freshness and replica failover

Checkpoints contain the reduced session rows/field versions, signed terminal
evidence, producer/dedupe cursors and exact last applied offset. Publish one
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

A durable message is an application envelope, not a captured Noise transport
frame: channel keys/counters cannot be replayed after reconnect. The negotiated
envelope contract must bind authenticated sender identity/class, target account,
machine and execution incarnation, message ID, original acceptance time/expiry
and immutable payload integrity. Its body remains end-to-end protected for the
intended recipient using the existing authenticated device trust; relays must not
decrypt, reclassify a sender as owner or substitute an incarnation. Exact sealing,
sender authentication, rotation and byte limits require protocol vectors before
transport activation; this design alone adds no cryptographic wire format.

Append an envelope to the destination machine's partition. First offers follow
committed partition order; concurrent senders have no prior ordering promise.
Recovery can repeat an earlier ID after a later offer was accepted, but never
relabels it as a new message or orders effects by a new arrival timestamp.
`replay=true` is authenticated transport metadata attached on any recovery offer,
including an offer whose previous delivery is unknown; original identity, content
and acceptance time stay unchanged. It confers no authority or permission to type.
Never replay terminal output or previously issued console keys.

**Host dedupe.** Check the scoped message ID, immutable content and current
authority/incarnation against the existing protected queue/journal before
admission. Payload flush plus mailbox/journal commit precedes a host `queued`
ack. Duplicate accepted IDs return the recorded outcome without another queue
entry, mailbox sequence, TTL reset or doorbell obligation. A changed body,
sender/class or target under that ID refuses; unknown durable history holds
rather than guessing. TTL starts at original acceptance, not relay replay.
Owner messages keep the mailbox's no-expiry rule and reserve; expired agent/system
bodies are not offered as live. An uncertain typed handoff stays parked under
the existing no-retype rule, even if a relay re-offers the ID.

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

Relay admission, host acceptance, reader emission and host `read` are separate
durable outcomes. A consumer cursor advances only with its corresponding durable
acceptance/outcome; a disconnect cannot guess it forward. Host `queued` allows
the relay to stop offering the body but retains ID/outcome evidence; the host
mailbox now owns delivery and reports its later terminal result idempotently.
Revocation, account change or unsupported replay peers hold/refuse explicitly,
never downgrade to new-ID typed delivery.

## 5. Retention, privacy and bounded failure

Live and last-known offline session rows survive log compaction in current-state
checkpoints until authenticated end, forget or a separately implemented retention
transition. A timer or storage quota cannot silently erase the offline inventory.
Keep producer high-water marks and terminal/dedupe fences so an old publisher
cannot revive an ended execution. Compaction first verifies a recoverable
checkpoint and durable consumer coverage; an offline cursor outside the retained
suffix gets an explicit cursor-expired baseline, never invented history.
Signed-end proofs required by a current projection cannot be discarded with that
suffix. This does not add a cross-device Ended UI or change sealed arrangements.

Message bodies follow the mailbox's existing expiry and seven-day replay horizon,
including owner no-expiry before read; never trim an unread owner body to enforce
a replay horizon. Terminal body reclamation preserves ID/outcome fences. A
recipient log trimmed under that horizon must not be fed an older ordinary
delivery: enforce a retained delivery floor/generation at host and relay, or hold
for explicit recovery. A reset/missing recipient journal is unknown, not permission
to emit all historical messages again.

Bound record/page bytes, partition backlog, staging and subscriber buffers;
backpressure new admission with a fixed reason rather than evicting unread work.
Storage/replication loss refuses durable writes and authoritative reads; retain
already accepted work. An isolated relay may continue unrelated existing live
channels under their existing rules, never claim durable admission through them.
Checksums/versions detect torn or corrupt state; recovery never skips an unknown
entry and calls the remaining history complete. New schema readers refuse
unsupported required events and expose incomplete status.

Persist only the registry allow-list and protected message envelopes. Titles stay
sealed, paths/transcripts stay excluded, and durable storage does not make
unsigned rows trusted. Apply current account isolation, service access and
at-rest protection; no plaintext payload in diagnostics. Logs/metrics use fixed
reason codes, counts, sizes and latency, never account/device/session IDs, names,
bodies, keys or tokens. Additional at-rest consent/retention-policy controls stay
Phase 2, not a reason to choose the weaker volatile design or waive current gates.

## 6. Migration and activation

1. Ship the storage/reducer seams and fake recovery vectors dark. Keep legacy
   publication and the current single serving replica unchanged.
2. Implement the durable adapter, protocol negotiation, projection and routing.
   Shadow writes compare committed reductions, but the volatile path remains
   authoritative and makes no new durability promise.
3. Before cutover, drain in-flight writes for each partition, checkpoint its
   accepted legacy snapshot as a baseline, then atomically record the cutover
   offset/generation and switch acknowledgement authority to durable append.
   Legacy omissions remain incomplete; an offline row already lost before
   cutover cannot be reconstructed or claimed recovered. Late legacy writes are
   fenced, not dual-acknowledged. Resume from the committed marker after a crash.
4. With one serving replica, verify committed recovery while fake hosts remain
   disconnected, dedupe and replay vectors, byte budgets and visible failure.
   Route only negotiated peers to durable-message recovery; legacy peers retain
   their existing route and explicitly weaker guarantee, not a silent fallback.
5. Only after shared ordering, directory fencing, replay-capable host/readers and
   approved rollout evidence exist may staging test two serving replicas.
   Production remains one until its separate rollout admission; no resource,
   host-management or replica change is authorized by merging this design.

Rollback before cutover discards only shadow state. After durable acceptance,
retain the log/checkpoints and use a compatible durable reader/writer, even if
serving is pinned back to one replica. Never roll back to volatile-only code or
delete accepted records to make an older binary start. Freeze affected admission
with a named reason if compatibility cannot be proven.

## 7. Numbered implementation slices

WHOLE estimates include tests, docs and carries; each PR targets below 400 and
MUST stay below 460 if sensitive, 800 otherwise. Split again before exceeding
the applicable cap. These are plans, not writer/rollout grants. Every code slice
uses RED-first xUnit with fake store, clock, routing, host and recipient boundaries;
no network, real host or console keys.

| Order | Bounded slice and proposed seam | WHOLE | Depends on / acceptance |
|---|---|---|---|
| 1 | **First code slice: fenced partition append core** in `AgentBridge.Relay`, a new store interface and fake-store xUnit tests | 280-380 | This design; commit-before-ack, stale-fence refusal, identical-ID replay, conflicting-ID refusal and crash before/after commit |
| 2 | Pure lifecycle/field reducer and checkpoint contract | 260-380 | 1; disconnected-host recovery, gap/corruption refusal, retained offline rows, signed-end/generation fencing |
| 3 | Durable backend adapter: conditional append and operation-result transaction only | 260-390 | 1; selected service satisfies replicated commit/CAS; fake SDK faults and ambiguous commit, no provisioning |
| 4 | Durable checkpoint, suffix replay and safe compaction adapter | 260-390 | 2-3; crash at checkpoint publication/deletion, dedupe/terminal fences survive compaction |
| 5 | Registry publication admission and single-replica cutover marker, dark | 260-390 | 2-4; existing validation preserved, interrupted/legacy baseline incomplete, no volatile acknowledgement after cutover |
| 6 | Negotiated durable roster cursors/baseline vectors and relay framing | 240-380 | 2,5; membership-vector race, bounded gap resync, adjacent-version refusal; no client activation |
| 7 | Host/shared C# roster reader, then JS reader in a separate PR | 220-380 each | 6; same replay/freshness/offline/empty vectors, no new action authority |
| 8 | Store-fenced socket directory and cross-replica forwarding seam | 260-390 | 3,6; two fake relays, reconnect/old-holder fence, lost wakeup, account separation; replicas still one |
| 9 | Durable application-envelope protocol, sealing and replay-flag vectors | 240-380 | 1; identity/rotation/byte contract, raw Noise replay prohibited; no new grant/pin dependency |
| 10 | Relay envelope append, destination tail and durable outcome tracking | 260-390 | 3-4,8-9; commit/ack crash, ordered first offers, replay same ID, offline recipient and backpressure |
| 11 | Host mailbox replay admission/dedupe and outcome propagation | 260-390 | 9-10, #6335 guard; duplicate/conflict, unchanged TTL/class/incarnation, parked handoff never retyped |
| 12 | Recipient ingest/replay propagation, CLI then MCP in separate PRs | 220-380 each | 11, #6426 semantics; ingested/emitted/commit crash windows, same ID plus replay flag, retained delivery floor |
| 13 | Single-replica activation and rollback compatibility tests/docs | 220-380 | 5-12; fake total-relay restart with offline hosts, no new grant/pin; production rollout admission remains separate |
| 14 | Replicated-serving rollout/runbook and separately bounded configuration cut | 180-360 each | 13; approved staging failover evidence, compatible rollback and measured capacity before any production replica increase |

Acceptance is not a live SLO claim. Required fault cases include two isolated fake
writers, loss of every relay cache, offline hosts across recovery, a lagging
replica asked for absence, an account switch during replay, and revocation before
host admission. Duplicate offers and a crash at every durable/emit boundary must
show which layer owns the work, without claiming exactly-once side effects.
