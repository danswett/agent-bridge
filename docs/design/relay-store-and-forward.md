# Relay store-and-forward

Design and staged implementation for [the owner requirement](https://github.com/danswett/agent-bridge/issues/5062).
No deployment, host change, retention-policy approval or runtime activation is
authorized by this document.

## Custody and placement

The relay accepts an agent message by committing it to shared relay storage,
then returns `queued` with its target-host mailbox and request id. An offline
host or busy session is not a refusal. A socket write, Noise response or
memory-only enqueue is not durable acceptance. A failed storage operation never
produces an accept receipt.

The queue runs in the relay service, not on a fleet machine. State lives in a
dedicated Azure Blob container, through managed identity, with conditional ETag
writes. Relay replicas and hosts may leave: another relay reads the same queue;
host disconnects leave relay custody unchanged. No per-replica file, fleet
script, account-roster write-behind cache or in-memory fallback owns acceptance.
The first storage cut reuses `IRosterStore`'s conditional-write contract, not
the roster's delayed writer or its container/lifecycle policy.

A logical mailbox holds one account/target-host pair, with session addresses
inside it. The v2 store co-locates an account's mailboxes in one conditional
document: storage names hash the account under `messages/v2/`, and each entry
binds its canonical target host. One CAS atomically checks account-wide capacity
and accepts a message, so different target mailboxes cannot race past the ceiling.
The existing 192 KiB document ceiling now applies to the whole account, including
retained receipts; the 1024-entry ceiling remains per target mailbox.
There is no automatic v1 migration. An operation addressing an existing
`messages/v1/` mailbox refuses `migration-required`, never an unknown receipt.
Before any runtime activation, use a fresh queue store or migrate the entire
account's v1 custody; mixing old and new storage is not supported.
Every operation derives the account and caller device from authenticated relay
admission, never a payload's claimed identity. Only an approved host may submit;
only the authenticated target host may acknowledge. Enforce-mode pending or
removed devices cannot queue, subscribe or acknowledge. Recheck approval before
forwarding and before the host's eventual handoff.

## Independent encryption, not replayed Noise

`RelayHub.ForwardAsync` currently routes opaque binary Noise frames to a live
socket. `ChannelHub` loses its channel keys and nonce state on reconnect. Do not
persist and replay those frames, or introduce plaintext text into relay controls.

Use a separately versioned, independently decryptable message capsule sealed to
the target host's persistent device key. Its authenticated associated data binds
account, sender host/principal, target host/session, request id and version.
The host verifies the sender's device proof, signed principal, body hash and
target binding before lane admission; relay metadata is routing, not authority.
Offline key discovery and rotation need an authenticated durable key record.
Missing or changed keys must be visible, never silently resealed or retargeted.
The capsule/profile and key-discovery cut must precede production admission.

The inert `DurableMessageCapsule` encryption sub-slice is implemented separately
from Noise: P-256 ephemeral agreement, HKDF-SHA256 and AES-256-GCM, with target
incarnation additionally bound in AAD. It neither verifies the sender nor admits
a message. The separate, inert `DurableMessageAdmission` profile checks sender
proof/signature/hash, exact binding and caller-supplied current authority, returning
only a message; it neither persists acceptance evidence nor calls the lite validator.
Inert authenticated key records now use conditional shared storage and
the current trusted roster's hostSign; record versions advance monotonically and
stale sender versions fail visibly. ECDH replacement changes host identity and
remains deferred, as does production wiring. No production caller uses the capsule,
profile or key store.
An inert `RelayMessageComposer` now resolves that store before sealing a fresh
message, retaining the exact key version and composition time. Key-resolution
refusals surface as `key-unavailable`; a caller-supplied original composition is
reused only for the unchanged binding/body, never resealed on retry. It adds no
admission, durable sender retention or runtime caller.
An inert `RelayMessageTargetResolver` may resolve a `message-put` target from the
trusted roster's rows for the authenticated account: the named host must list the
session. Unknown and other-account targets (including an optional `account`
naming another account) fail as `target-unknown` and `target-other-account`; an
unreadable or late (5 s) roster is `unavailable`. None is rerouted. An identical
retry returns that host's committed receipt before the roster is read. With a
resolver, a put naming no host stays `bad-request` until host-less binding lands.
No production roster adapter or caller configures it yet.

Existing lite envelopes expire after 120 seconds and require a present sender.
Do not extend or bypass that validator to drain an old queue. Define and review
a separate durable-message admission profile: verify authority at acceptance,
retain its authenticated evidence, and recheck current account, kill switches,
device approval, target incarnation and applicable grants before keys. A queue
entry cannot issue priority, approve a prompt or renew a grant.

## Wire and host lane acknowledgement

Add a negotiated `agentStoreForwardV1` capability; existing binary forwarding
and lite operations retain their contracts.

1. Sender submits `message-put` with request id, exact target host/session and
   capsule. After the conditional storage commit, `message-result` says
   `queued`. Retrying an identical request returns its existing receipt.
   Success and refusal results include the validated, lowercase target `host`
   and `request`, so equal UUIDs in different mailboxes remain distinguishable.
   A missing or invalid target produces a null `host`, never an unchecked echo.
   Results include `reason` only when the stored receipt has one, such as `expired`.
2. A capable host subscribes after its durable lane adapter is attached.
   The replica holding that subscription reads the shared mailbox immediately
   and reconciles it periodically while the host stays connected, at a bounded
   interval even when there are no local puts or outstanding deliveries.
   Shared storage alone does not wake another replica's process-local socket:
   accepting on A must not require the host on B to reconnect. Each reconciliation
   forwards the oldest queued entry of each target session as `message-deliver`,
   carrying its first acceptance time as `acceptedAt` (unix seconds) for the O1 freshness check.
   After approval awaits, each offer rechecks expiry using the queue's clock and TTL.
   Subscription/reconnect restarts reconciliation; optional cross-replica
   notifications may accelerate it but never replace periodic storage reads.
   Missing acknowledgements trigger bounded-backoff retransmission, not failure.
3. The host decrypts, authenticates and writes the lane payload **and enqueue
   journal**, including request/body/account/sender/process binding. Only after
   both durable writes succeed may it send `message-ack` / `delivered-to-host`.
   An acknowledgement repeats the request and target binding. Pending,
   uncertain, legacy Claude `queued`, socket receipt and keys-going do not qualify.
4. The relay verifies the acknowledging socket is that mailbox's target host,
   commits `delivered-to-host`, and retires ciphertext while preserving the
   receipt and original capsule digest. Failure to commit leaves it queued.
5. The host drains its durable lane at a safe turn boundary, preserving existing
   account/process/grant/kill and no-answering-questions fences. Its later
   authenticated outcome advances the receipt to `delivered-to-session` or
   `failed` with a fixed reason.

An acknowledgement lost after the host write causes a duplicate offer. The
host queries its durable request binding and re-acknowledges without typing or
allocating another lane item. The durable dedup/tombstone lifetime must cover
the relay retry and receipt-retention horizons. Never retry a potentially typed
handoff merely because its session receipt is missing.

### Role-addressed puts (#6866)

A relay with role seats and messaging on advertises `roleSendV1`; a sender must not
send these members to a relay that does not, since an older relay ignores them and
would queue the put unadmitted. A `message-put` may then add `roleId` (the seat),
`epoch` (an integer of at least 1) and `holder` (the holder's full session id), all or
none, naming the binding the sender resolved and sealed for: that epoch, `holder` as the
holder session and the put's `host` as the holder's host. The put's `session` stays the
routed node and must be `holder`'s (`agent_bridge_` and its first 16 hex digits), or the
put is `bad-request`. Before queuing, the seat store admits that exact binding
in one transaction that rewrites the fence, so no send is admitted after the holder's
end, kill or revocation commits. Anything else refuses and queues nothing: `stale`
(another epoch, session or host; resolve again), `no-holder`, `closed`, `killed`,
`busy`, `unknown` and `unavailable`; a sender no longer approved when the
transaction asks is `not-approved`. Admission records file the seat refusals as
`role-refused`. One member without the other, or an invalid epoch, is `bad-request`;
a relay without seats answers `unsupported`. A retry of an already-committed request
gets its receipt first, whatever the seat holds now. Admission commits before the
queue write, so a later queue refusal leaves a started send unqueued; a retry with
the same request is admitted afresh against the binding as it then is.

## Deduplication, ordering and concurrency

Within an account/target-host mailbox, request UUIDs are unique, including terminal
receipts. Bind the id permanently to sender host/principal, target session and
capsule digest. Same id/same binding is idempotent; any difference is a visible
`request-conflict`, not an overwrite. Sender retries retain the original capsule
bytes, mailbox and id. The same UUID may exist in different target-host mailboxes.
Reads return copies, not mutable storage-owned buffers.

Account-document ETag compare-and-swap is the linearization point for acceptance, ordering and
acknowledgement across replicas. A conflict retries against the latest document;
exhausted contention reports `unavailable`, never success. A restarted relay
reconstructs from storage with no scan of another session's files.

Accepted mailbox order is monotonic. Forward only the first unacknowledged
entry per target session; unrelated sessions may progress independently.
Concurrent replica sends can duplicate that head, never authorize concurrent
typing: durable host dedup serializes admission. Relay order means acceptance
order, not sender wall clocks or eventual session completion across priorities.
After a committed host acknowledgement, the next entry for that session can
advance. Urgent authority remains the host lane's existing policy.

## Bounds and visible states

States are `queued`, `delivered-to-host`, `delivered-to-session` and `failed`.
Failures have fixed reasons such as `expired`, `queue-bound`, `target-ended`,
`revoked` and `key-unavailable`; a transient offline/busy host stays `queued`.
Ended exact-session routes fail visibly. Seat routes require authenticated
successor resolution and resealing; do not silently rewrite an exact address.

TTL, per-sender/per-target bytes and count, account ceilings and terminal
receipt retention are explicit configuration and must be approved before
activation. Capacity and expiry never evict a live entry silently. A new
message beyond an admission bound fails visibly without disturbing accepted
messages. Expired accepted entries become durable `failed:expired` receipts.
The foundational queue has a hard account-document bound, and request bindings that last until `requestBindingLifetime` (below).
Optional `messageTtl`, unset by default, commits `failed:expired` receipts on
queue operations; it has no timer, garbage collection or runtime caller.
Expiry records a missing committed host acknowledgement, not proof of no host
write; late/lost acknowledgements must never prompt a resend with a new id.
Inert optional `RelayMessageBounds` now bounds queued capsule bytes/count per
target-host mailbox and per sender host within it (across principals/sessions).
All limits default unset; optional sender share (1-99%) caps that host's use of
configured target bounds, rounded down, reserving room for other senders.
Optional `AccountCount` and `AccountBytes`, also unset by default, bound queued
capsules across every target mailbox of the account. A new over-ceiling message
refuses `account-bound`, without evicting accepted entries; exact retries still
return their receipt. Host acknowledgement or a committed TTL transition frees
quota. Queue operations apply TTL account-wide before checking the ceiling.
Terminal receipts do not consume admission quotas but still consume document space.
Optional `receiptRetention`, unset by default, keeps terminal receipts forever
unless configured. A configured duration runs from the committed host-ack or
observed TTL transition, not acceptance; existing queue operations alone replace
elapsed receipts with permanent binding/digest tombstones. Authorized lookup and
same-id retries return distinct `expired-retention`, never unknown or proof of
non-delivery. Never resend under a new id. No timer or GC thread is added.
Tombstones consume document/entry capacity until `requestBindingLifetime` deletes them (below); scalable
account storage, production policy, durable admission and runtime wiring remain deferred.
Its finite store cannot claim the complete never-full requirement.

Receipt lookup addresses `(authenticated account, target host, request id)` and
authorizes only the original sender host/principal within that mailbox. A
request id alone is ambiguous across target hosts; knowing the full address
does not grant access to another sender's receipt.
Extend [the receipt lookup](https://github.com/danswett/agent-bridge/pull/3889);
its 150-second in-memory replay table is not the durable queue's receipt store.
Unknown, expired retention and unavailable storage are distinct outcomes.
Roster queue depth and oldest age include relay custody separately from host
lane backlog; [roster fields](https://github.com/danswett/agent-bridge/issues/5040)
must not double count a host-acknowledged item.

## Migration and delivery cuts

The [protected host payload foundation](https://github.com/danswett/agent-bridge/pull/4880)
is merged, but does not prove a durable lane exists. The
[persist/recover integration](https://github.com/danswett/agent-bridge/pull/4882)
and [batch drain](https://github.com/danswett/agent-bridge/pull/4885)
remain separate open work with their existing holds. This design does not
release those holds or substitute for their review.

Land small plain PRs: this design; an inert conditional-storage queue with
in-process restart/dedup/order/ack tests; capsule and durable admission profile;
relay control handlers and subscription/reconnect reconciliation worker;
host adapter above the landed durable lane; sender/key discovery and receipt
lookup; then TTL/bounds, roster/ended-seat handling and rollout. Each PR stays
below 400 whole lines.
The `RelayMessageQueue` and inert per-socket `RelayMessageHandlers` cores are
implemented, including periodic shared-store reconciliation and bounded retry.
Defaults-off `Relay:Messages:Enabled` now wires put-only socket ingress: an enforce-mode
signed roster must currently approve both authenticated sender and target as hosts.
`Relay:Messages:AccountUrl`, `Container` (default `messages`) and optional
`ManagedIdentityClientId` configure a dedicated Azure store; enabling without a
store fails startup, never falls back to memory. Only tests inject shared storage.
Enabling also needs the store-and-forward policy (#7847), or startup fails:
`Relay:Messages:MessageTtl`, `ReceiptRetention` and `RequestBindingLifetime`
(TimeSpans; the last at least the first two together), plus optional admission
bounds `TargetCount`, `TargetBytes`, `SenderCount`, `SenderBytes`,
`SenderSharePercent`, `AccountCount` and `AccountBytes` (RelayMessageBounds), all
passed to the ingress and socket queues. Without them every acknowledged message's
binding stayed in the one account document, and after a few hundred messages every
put was refused `queue-bound` for good. `RequestBindingLifetime` ends that: an
`expired-retention` tombstone whose request is older than it is deleted on the
next queue operation, freeing its entry and bytes; lookup then answers unknown, and
a retry under that id is a new message. So it must outlast every sender's retry
horizon (above: the tombstone lifetime must cover the relay retry and
receipt-retention horizons). No defaults are set; the production values the owner
approved (Dec 16), 7 days TTL, 7 days receipt retention and a 30-day binding
lifetime, are in [relay-deploy.md](../relay-deploy.md).
Ingress checks capsule framing, commits before returning a receipt, and refuses
subscribe/ack. It does not authenticate encrypted sender evidence or advertise
`agentStoreForwardV1`. Production admission/evidence/key policy, forward-until-durable-host-ack,
sender status, successor routing and worker lifecycle wiring remain deferred.
An inert receipt-query handler now reads sender-authorized mailbox receipts,
including failed-expiry outcomes and permanent `expired-retention` tombstones.
Responses include target host/request correlation; non-owners see only unknown.
The reader accepts `queued`, `delivered-to-host`, `failed:expired`, `expired-retention`
and, with S9 (#5578, O3 as ruled in [slices](relay-store-and-forward-slices.md)), the
target host's `message-outcome`: `delivered-to-session`, `failed:target-ended|refused`,
sticky `Uncertain`, `Late` on expiry and `OutcomeAt`, in a version 4 document (from its
first S9 admission, which reserves outcome room) fenced like version 3. Answers and
lookups carry `uncertain` and `late` through the connection to the sender, which reads
either (unless delivered-to-session) as Unconfirmed `handoff unconfirmed`, never safe to
resend. The host notes each request once the relay holds its ack (`relay-message-outcomes`)
and, every 5 seconds, reports what its delivery journal has settled: delivered, uncertain
(typing it could not confirm, or a record it no longer trusts) or failed (a drop or refusal,
which the journal allows only before any handoff). It never re-types to obtain a report.
With S13 (#5675, as Engineering ruled), a delivery for an exact target with no live process
is reported `failed:target-ended` only on positive evidence. That means a durable record
(`ended-sessions`, kept 7 days) that a stable discovery pass removed a session this host
had seen with its exact process, and that no incarnation of it is live now. The lane must
also hold no record of the request, so nothing was sent. Offline, unknown, held discovery,
a session never seen here or a restart before a stable pass leave it queued.
Other failures (`queue-bound`, `revoked`, `key-unavailable`)
remain deferred; seeded records with those states return storage `unavailable`. The schema has no
stored `Reason` or `ReceiptExpiresAt` fields; expiry uses `TerminalAt` and the
configured retention duration. Admission refusals are not stored failure receipts.
With S10 (#5579) a host socket's `message-receipt {request, host, principal}` reaches that
handler (`RelayMessageLookup`), answered `message-receipt-result`. The principal counts only
when it is the asking host's own (`agent:<device>/...`), else `not-approved`; another
principal reads `not-found`. The host's `RelayMessageReceiptClient` asks over its connection,
keyed apart from the request's put, and reads each answer distinctly. Unknown, unavailable
(including no answer within 10 seconds) and a refusal never mean not delivered.
Do not advertise the capability until all required production pieces exist.
Mixed versions explicitly report unsupported; never downgrade an accepted
durable message to legacy immediate typing or ask the sender to resend a new id.
Rollback disables new admission, not retention or ownership of existing items.

Validation uses fake shared storage and in-process endpoints/lanes only:
restart after accept; commit failure and CAS races; lost ack and host reopen;
same-id conflicting body/principal; account/host isolation; same-session FIFO
and unrelated-session progress; accepted on A while the host stays connected
to B, with no notification or reconnect, delivered by B's periodic reconciliation;
same sender/principal and UUID in two target-host mailboxes with different
outcomes, each lookup returning only that mailbox's receipt and refusing a
different sender/principal. No live relay, live host or load test is needed.
