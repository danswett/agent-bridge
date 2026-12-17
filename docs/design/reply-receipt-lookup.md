# Reply receipt lookup after exit 2

B1 [assignment](https://github.com/danswett/agent-bridge/issues/3098), under [agent messaging](https://github.com/danswett/agent-bridge/issues/728). Documentation only.
**Historical B1 snapshot:** sections 1-4 and their source references describe main
`e776d16933d653443ed7a4f83fac6e0357ad77a6`, with the explicitly dated update below.
They are not a current runtime inventory. Section 5 adds a proposed beta contract.
**No new receipt query is built or authorized here.** Exit 2 remains unconfirmed,
not success or non-delivery. B2 must not automatically resend or fall back.

## 1. What record proves receipt, for how long, and to whom?

HA exposes the latest `reply_ack` on `sensor.<node>_activity`:
`{rid,outcome,at,sender?,duplicate?}` ([creation][ha-ack], [publication][ha-publish]). Matching `delivered` is the host's outcome, not proof the
agent acted on the message. The helper also requires a status transition unless
the session was already working; a duplicate always exits 2 ([helper][ha-helper]).
`unconfirmed` never establishes delivery. An ack cannot override exit 4 (unsent words) or exit 5 (no observed turn).

The connector keeps one latest ack and an ordinal rid log per target session:
**50 ids**, evicting by count, not time-to-live ([HA log][ha-log]).
The log survives a connector pause, not process restart; session retirement removes
it after any in-flight delivery ([retirement][ha-retire]). The ack is retained in HA publication but replaceable;
neither it nor HA history guarantees a receipt retention window. A late missing ack proves nothing.

The helper reads HA state with the configured non-admin agent bearer token
([helper][ha-helper], lines 29-35, 70-94). An authorized HA reader can see the
published slot; neither `sender` text nor that read authenticates per-rid ownership.
Owner/operator inspection uses existing HA permissions. No per-agent receipt-only read boundary is established here.

Relay `LiteAck` is `{status,code,request,killEpoch}`, inline to the sending host ([receiver][relay-receiver]), not a stored, queryable receipt.
Its `delivered` means the delivery interface reports typed: main also maps an
underlying `Unconfirmed` to typed ([delivery][relay-delivery], lines 58-62).
It does not prove a new agent turn. The sender checks the request id, waits 10 seconds and closes the channel ([sender][relay-sender]).
The **150-second**, **4096-id**, memory-only replay store holds ids, not outcomes;
a restart forgets it. Envelope lifetime is at most 120 seconds ([receiver][relay-receiver], lines 82-105; [envelope][envelope]).

The private owner-readable audit targets 30 days / 64 MiB, but `agent.send` records a local attempt UUID different from the relay request UUID
([audit][audit], [local send][local-send], lines 41-57). It is no rid lookup.
`DurableInbox` stores node/rid and delivery timestamps, but has no production callers or receipt endpoint in this snapshot ([inbox][inbox]).
Update (design audit, 2026-11-21): since this snapshot, [#3344](https://github.com/danswett/agent-bridge/pull/3344) persists the HA connector's question-time reply queue through `DurableInbox` (`HaConnector.Inbox.cs`); it is still not a receipt lookup.

## 2. Does a read-only query exist?

**No authenticated sender-scoped lookup by rid is defined on inspected main.**
Existing L3 [send](https://github.com/danswett/agent-bridge/issues/1351) and L4 [receive/ack](https://github.com/danswett/agent-bridge/issues/1352) surfaces:

| Surface | Current request and result; not a receipt lookup |
|---|---|
| Local pipe `agent.send` | `{machine,session,text}` -> `{outcome,code,request}` ([local send][local-send]). |
| Secure host channel `agent.lite.send` | `{envelope,text,killEpoch}` -> inline `LiteAck`; receiver checks same-account/pinned peer, signature and replay ([receiver][relay-receiver]). |
| HA state `GET /api/states/sensor.<node>_activity` | Latest `attributes.reply_ack` only, not a rid-indexed record ([helper][ha-helper]). |
| Relay `registry-put` / `registry-get`, `roster-get`, presence | Session snapshots/device records, not message outcomes ([relay dispatch][relay-dispatch]). |

Registry fields include `lastReplyAt`, but no rid/receipt binding ([allow-list][registry-fields], [evidence fields][session-evidence]).
The host serves `agent.lite.send`, not receipt-get ([host dispatch][host-dispatch]); timestamp, presence or working state is no substitute.

## 3. Idempotency and repeats

HA generates `rs-<UUID>` unless given `-Rid` (1-64 letters, digits, `.`, `_`, `-`).
Uniqueness must cover the target session's remembered history across senders: the log key is rid, **not sender**. Never reuse it for different content.
A remembered completed rid types nothing and republishes its prior outcome with
`duplicate:true`; an in-flight repeat types nothing and awaits the first outcome.
A refusal forgets the rid; eviction/restart ends this duplicate protection
([HA log][ha-log], [duplicate handling][ha-repeat]). The helper's duplicate exit 2
is not upgraded to success, even when the cached outcome says delivered.

Relay generates a fresh UUID per send attempt; replay scope is receiving-host
memory keyed by `peerDeviceId/request`. A remembered repeat returns
`refused/replay`, not the original outcome; full unexpired storage refuses `busy`
([sender][relay-sender], [receiver][relay-receiver]).
**HA and relay do not share a rid namespace or deduplication ledger.**
A cross-transport resend is a new delivery risk, not an idempotent retry.
`AnswerNotConfirmed` describes an answer already typed once, not a receipt API;
shared reply reasons redact drafts ([answer reason][answer-reason], [reply reasons][reply-reasons]).

## PROPOSED smallest contract -- NOT BUILT

PROPOSED: one authenticated read-only lookup with transport, target, rid and original attempt marker; no endpoint name is reserved. The host derives the
caller principal and verifies a recorded send binding, never trusts `sender` text.
An agent reads only rids it sent (D2); owner reads need separate authority. Return a bound original outcome, recording time, receiver epoch and expiry, or an
explicit unknown/forbidden result. Bind payload hash and attempt to prevent an old
ack satisfying a different send. A duplicate marker adds no delivery proof.
Never promote typed-only/unconfirmed evidence into confirmed session receipt.
No send, press, retry, subscription, queue or transport fallback is part of this read.
Retention must cover the whole retry window; unknown retention cannot satisfy it.

PROPOSED placement: serve on any authorized live host, with protected account-scoped receipt state in the relay service, not a named VM. If a node leaves, another host
may read retained state; unavailable/expired state returns unknown, never success.
No such receipt store, authorization rule or availability guarantee is built here.

## 4. Failure table and defaults

| Observation | Fail-closed conclusion and action |
|---|---|
| No ack (timeout, overwritten slot, offline/restarted host, expiry) | Unknown, not proof nothing arrived; stop automatic resend/fallback. |
| Ack refused, including relay replay/busy/off | Not confirmed; preserve refusal, never convert to delivered or switch transports automatically. |
| Ack unreadable, unauthorized, malformed, wrong rid/target/epoch | Unknown; do not broaden access, scrape another principal or assume absent. |
| Stale ack from an earlier try | Not this attempt; reject old `at`/attempt binding, including a prior same-rid refusal. The helper snapshots stale `at` before send ([helper][ha-helper], lines 76-94). |

**Defaults taken:** D1 none assumed; B2 treats exit 2 as final. D2 agent reads only receipts for rids it sent (PROPOSED constraint, not current HA enforcement).
D3 retention shorter than any retry window means no fallback; unknown retention
also fails closed. These defaults grant no retry or implementation authority.
Acceptance checklist: `ReceiptLookup_DesignNote_AnswersAllFourQuestions` was recorded RED before this note. Sensitive: Quality obtains two independent reader families
on the exact head; this note is not a review receipt or rollout of B2.

## 5. PROPOSED beta sender resolution -- NOT BUILT

This docs-only delta for [beta exit](https://github.com/danswett/agent-bridge/issues/4859)
extends the canonical B1 note, not the existing implementation authors' scope.
Baseline main for this delta is `696013cc8dec39cc59d78cab09768145e78d03b1`.
It ships no endpoint, durable store, queue behavior, delivery guarantee or live
admission/enrollment. Same-person live admission remains separately gated.

### Preserve the approved strict-probe chain

The [strict-probe contract](../protocol/agent-lite.md#receipt-lookup-for-an-unconfirmed-send-design-slices-1-to-3)
and [approved design PR](https://github.com/danswett/agent-bridge/pull/3875)
remain authoritative for the existing work:

| Existing implementation work (not replaced here) | Boundary |
|---|---|
| [Receiver S1](https://github.com/danswett/agent-bridge/pull/3889) | Authenticated read-only probe; original outcomes in memory for 150 seconds, at most 4,096 ids. |
| [Sender S2](https://github.com/danswett/agent-bridge/pull/3891) | Sender-scoped request record and `agent.receipt`; memory only, at most 64 entries per credential, bounded by the original envelope's at-most-120-second lifetime. |
| [S2 operation docs](https://github.com/danswett/agent-bridge/pull/3892) | Caller rules and the distinction between an original refusal and lookup failure. |
| [Fleet S3](https://github.com/danswett/slipgates-fleet/pull/1167) | Bounded lookup after unconfirmed; never resend text or feed lookup results into busy retry or HA fallback. |

These are implementation-chain pointers, not claims that the chain is merged or
enabled. Their bounded **in-memory** records are not pre-effect durable sender
correlation. Owner-approved receiver retention stays memory-only, 150 seconds;
this proposal neither extends it nor makes the receiver journal durable.

### Durable correlation before effects; one immutable deadline

PROPOSED: the installed sender host must commit a protected sender-operation
record **before dispatch or any delivery effect**, not merely after a send returns
unconfirmed. Bind the authenticated account, originating sender principal and
credential scope, transport, target device/session incarnation, rid/request,
original attempt marker and payload hash (not message text). Reusing an operation
identity with different bindings is rejected, never treated as another send.
Receipt access remains sender-scoped; display names and `sender` text confer no
authority, and another credential cannot adopt the operation by knowing its rid.

Persist `firstAttemptAt` and `deadline = firstAttemptAt + 120 seconds` with that
record before dispatch. The first attempt starts this budget; completion of the
send, a probe, reconnect, process restart or display reopening never starts a new
one. During one process, use elapsed time against that same deadline. On recovery,
load the original times and operation; finalize immediately if overdue. An
unverifiable time basis or clock rollback must not extend waiting: fail closed to
terminal-unconfirmed. There is no fresh 120-second timer on lookup or restart.

If the initial durable commit fails, fail before dispatch and report the local
not-sent error explicitly; it is not an authenticated receiver refusal. Once
dispatch may have begun, lost state or an interrupted write cannot prove that
nothing was typed. Never resume dispatch from a recovered correlation record:
it records uncertainty, not an outbox or permission to replay.

Placement is the existing proposed account-scoped, protected receipt/correlation
state in the relay service, read through any authorized installed host, not a
named VM or a fleet repository. Payload hashes and metadata remain protected
against disclosure/tampering; the relay alone cannot authenticate a receiver
outcome. If a node leaves, another authorized host may recover the same record,
subject to the original sender scope, never inherit permission to send again.
If the service or record is unavailable, no alternate store or transport is
assumed. This durable sender metadata does not make queued message contents or
receiver outcomes durable; its schema, protection and recovery require future
implementation review.

### Display states for that same operation

These are PROPOSED display states, not new wire statuses or process exit codes.
Terminal means no more waiting or sending is required, not that delivery was
positively established. A caller may return uncertain earlier; it need not block
until the deadline.

| Display state | Terminal? | Required evidence / transition |
|---|---|---|
| Pending | No, only before the fixed deadline | Original attempt is outstanding; `queued`, `pending` and `in-flight` are not delivery proof. |
| Pending (unconfirmed) | No, only before the fixed deadline | No authenticated terminal outcome, including unknown or failed lookup. Show the uncertainty and original deadline. |
| Delivered | Yes | Authenticated, request-bound original receiver outcome establishing delivery; never infer it from presence, queue acceptance or a lookup-level success. It does not prove the agent acted or began a turn. Typed-only/unconfirmed evidence is not stronger session-receipt proof. |
| Refused | Yes | Authenticated evidence that the original request was refused before effects, with its original reason; a refused probe is not this evidence. |
| Dropped | Yes | Authenticated, original-request-bound evidence of a final drop without delivery effects. No such new wire outcome is introduced here; without that proof use unconfirmed. |
| Unconfirmed | Yes | At 120 seconds, absent an authenticated terminal outcome, close the wait as terminal-unconfirmed. Also use it on unrecoverable correlation/time evidence loss; never imply success or non-delivery. |

Late authenticated evidence may refine terminal-unconfirmed to the proven outcome
on the **same operation**, preserving its rid, first-attempt time, deadline and
history. It cannot reset a timer, create a new send, replay, retype, fall back or
promise eventual positive delivery. Evidence must bind the original peer,
principal, request, target incarnation, attempt and payload; stale evidence from
another operation or receiver epoch is not proof of this attempt.

### Retention and failure boundaries

| Failure / observation | Fail-closed resolution |
|---|---|
| No ack, unknown id, unreadable/malformed answer, denied probe, offline host or channel timeout | Original outcome remains unknown; pending-unconfirmed before the deadline, terminal-unconfirmed at it. A lookup refusal never becomes an original refusal. |
| Sender's 120-second memory record expires or is evicted at its per-credential cap | No probe authority or outcome is reconstructed from a rid alone. Durable metadata preserves the original deadline, not lookup availability; absent proof, terminal-unconfirmed at that deadline. |
| Receiver's 150-second / 4,096-id journal expires, fills or is lost on restart | Missing outcome is unknown, not delivered/refused/dropped. A lookup-level capacity refusal is not an original refusal. Do not extend retention or send again. |
| Sender restarts or its node leaves | Recover correlation only, with unchanged deadline and scope. No automatic dispatch; if already overdue, terminal-unconfirmed immediately. |
| Durable correlation is lost, evicted, corrupt or unreadable after possible dispatch | Report evidence loss, preserve any known operation identity/deadline and show terminal-unconfirmed; do not manufacture a fresh operation or classify it as refused. |
| Old ack, changed payload/target, wrong principal or mismatched attempt/epoch | Reject as proof of this operation; uncertainty cannot be repaired by borrowing another attempt's success or refusal. |

Future bounded implementation children must separately provide (1) pre-effect
durable sender metadata and authenticated recovery, including explicit retention,
capacity and evidence-loss behavior; (2) installed-host deadline/recovery and
same-operation late-evidence transitions; and (3) installed-product display and
failure-path tests for restart, eviction, clock uncertainty, scope and no second
delivery effect. These supplement, not replace or silently widen, S1/S2/S3.
No retention duration for the new durable record is approved by this note;
implementation must define it, preserve the fixed deadline and fail closed on
loss. A durable positive receiver receipt, broader visibility or retention change
needs separate Engineering/security approval. None is a prerequisite to accepting
this proposed documentation delta, and none is claimed shipped here.

## 6. Relay message receipt lookup contract -- PROPOSED, NOT BUILT

Part of [#5742](https://github.com/danswett/agent-bridge/issues/5742), under
[agent messaging](https://github.com/danswett/agent-bridge/issues/728). Documentation only;
baseline main `9400d738035bd2fa3ec94edfe3f3ed4cd4e0fa4a`. This section applies the
"PROPOSED smallest contract" and section 5 above to messages held by
[relay store-and-forward](relay-store-and-forward.md) (#5062). It does not change the Lite
probe chain of section 5 (S1/S2/S3), whose 150-second memory records stay as they are.
It builds, enables and approves nothing: every ruling below is a recommendation until the
owner records a decision in 6.6.

It is written against:
- the stored states in [Bounds and visible states](relay-store-and-forward.md#bounds-and-visible-states)
  and the slice plan's [S1, S9, S10, S11 and S13 cuts](relay-store-and-forward-slices.md),
  with open slices [#5576](https://github.com/danswett/agent-bridge/issues/5576)-[#5581](https://github.com/danswett/agent-bridge/issues/5581)
  (S10 is [#5579](https://github.com/danswett/agent-bridge/issues/5579));
- the merged S1 result reader `src/AgentBridge.Protocol/RelayMessages.cs`;
- the inert handler in open [PR #5110](https://github.com/danswett/agent-bridge/pull/5110),
  whose files stay its owner's;
- the host mailbox outcomes of [doorbell and mailbox delivery](doorbell-mailbox-delivery.md)
  ([#5872](https://github.com/danswett/agent-bridge/pull/5872),
  [#5984](https://github.com/danswett/agent-bridge/pull/5984)).

### 6.1 Lookup request

One control on the typed relay connection (X0), read-only with respect to delivery: it never
sends, retypes, retries, re-seals, retargets or subscribes.

| Field | Source | Rule |
|---|---|---|
| `t` | wire | `message-receipt`. |
| `host` | wire | Target host device id, lowercase. Required: a request id alone is ambiguous across target-host mailboxes. |
| `request` | wire | The original request UUID, `D` format, not empty. The sender takes it from its S4 outbox record, never from message text. |
| account | admission | Derived from authenticated relay admission; never a wire field. |
| sender device | admission | The authenticated caller device; never a wire field. |
| sender principal | admission | The principal the authenticated host vouches for on this connection (`IRelayMessageReceiptPeer.Principal` in #5110); never a wire field or display name. |

No session, text, payload hash, display name or wildcard is accepted. The caller takes account,
host, request and session from its S4 outbox record; the S1 reader checks only that the echoed
`host` and `request` match and attaches the rest locally (`RelayMessageCorrelation`). That is
correlation, not proof the stored receipt is bound to the same session or ciphertext: that
binding check belongs to the relay at lookup time and to S9's authenticated outcomes (O1).

### 6.2 Lookup result

`host` and `request` echo the validated request (null `host` if it was invalid). Then either a
`state` (with `reason` only for `failed`) or an `error` with `state:null`, because the S1 reader
requires the `state` property on every frame:

| Result | Meaning for the original operation | Terminal for waiting? |
|---|---|---|
| `state=queued` | In relay custody; offline or busy host is not failure. | No |
| `state=delivered-to-host` | The target host committed payload and journal and acknowledged. Not session delivery. | No |
| `state=delivered-to-session` | The host's authenticated outcome proves delivery into the session (6.4). Not proof the agent acted. | Yes |
| `state=failed`, `reason=<fixed>` | A committed failure with a fixed reason, for example `expired`, `queue-bound`, `target-ended`, `revoked`, `key-unavailable`. | Yes |
| `state=session-unconfirmed` (R4) | The host reports possible typing without proof. Never success, never non-delivery. | Yes |
| `state=expired-retention` | The receipt was retained and has now passed retention; only its binding tombstone is left. | Yes |
| `error=not-found` | Unknown to this caller: no such request in that mailbox, **or** it belongs to another sender (R1). | No (unknown) |
| `error=unavailable` | Storage or contention failure. Never success. | No (unknown) |
| `error=not-approved`, `bad-request`, `busy` (R7) | The lookup was refused. Says nothing about the original message. | No (unknown) |

Rules carried from sections 4-5 and S1: a lookup error is never an original refusal; unknown,
`expired-retention` and `unavailable` stay distinct; a state the reader does not know stays
unknown; terminal states never regress (`failed` and `delivered-to-session` are final, and
`session-unconfirmed` may only be refined to a proven outcome of the same binding while it is
still retained, R8); no result authorizes a resend, a new id or another transport.

**Contract gap to settle in S10 (engineering, not an owner ruling).** #5110 answers with
`t=message-receipt-result`, but the merged S1 reader accepts only `t=message-result` (the
`message-put` answer). Recommended: keep the distinct lookup type, so a retried put's answer is
never mistaken for a lookup answer on the same connection, and give the S1 reader an explicit
expected-type argument, in S10, without widening which fields it accepts.

### 6.3 Who may read

- **The original sender only.** The relay answers a stored receipt only when account, target
  host, sender device and sender principal all equal the binding committed at acceptance.
  Knowing the full address does not grant access. Another principal on the same host, another
  host of the same account, the target host and another account all get `not-found`.
- **Same-host honesty.** The relay authenticates the host device; the principal is what that
  host vouches for. Separation between principals on one host is a host rail, as in
  `CallerGuard`, not a boundary against code already running as that user.
- **The target host** does not use this lookup: it holds its own journal and mailbox outcomes.
- **Relay storage operators** read blobs through infrastructure access, outside this contract.
- **Persons**: see R2. No PWA, relay-admin or cross-account read is part of this contract.

### 6.4 States from the host's mailbox and typed outcomes

Relay messages reach the session through the host lane (S7). The host acknowledges
(`delivered-to-host`) only after its durable payload and journal writes, which for a mailbox
route is the flushed `mailboxed` record. Its later authenticated outcome (S9) maps as follows:

| Host outcome ([mailbox table](doorbell-mailbox-delivery.md)) | Relay receipt |
|---|---|
| mailbox `queued`, `rung` (doorbell typed; still unread) | stays `delivered-to-host` |
| mailbox `read` (a committed read returned it) | `delivered-to-session` |
| typed `delivered` (verified transcript sighting) | `delivered-to-session` |
| typed `unconfirmed` | `session-unconfirmed` (R4) |
| mailbox `expired` (host TTL, unread) | `failed`, `reason=expired-unread` (R5) |
| mailbox `purged` (a person purged it) | `failed`, `reason=purged` (R5) |
| `targetEnded` | `failed`, `reason=target-ended` |
| `accountChanged` | `failed`, `reason=revoked` (R5) |

A doorbell (`rung`) is never delivery, and neither is a socket write, a paste or queue
acceptance. Relay `failed:expired` stays reserved for relay TTL expiry with no committed host
acknowledgement; as the relay design says, a host write may still have happened before a lost
acknowledgement, so it is not proof of non-delivery.

### 6.5 Retention

- Non-terminal receipts (`queued`, `delivered-to-host`) last as long as custody: relay TTL
  (S11), or the host's mailbox TTL and outcome report once the host has acknowledged.
- Terminal receipts follow `receiptRetention`, counted from the first committed terminal transition,
  not acceptance (R3). After it, the binding tombstone answers `expired-retention`, never
  `not-found` and never proof of non-delivery. Tombstones stay permanent until the O5 storage
  decision; they still use account document space.
- The sender's S4 outbox record must outlive the receipt it looks up; when it is gone, the
  sender has no binding to check an answer against and shows unknown.
- A lookup may commit only a TTL transition that is already due (R6). It never changes any other
  state, frees nothing early and renews nothing.

### 6.6 Open rulings, with recommended answers

Each needs an owner decision recorded below before S10 or S11 depends on it.

| # | Question | Recommended answer |
|---|---|---|
| R1 | Who may read a relay receipt? | Only the original sender (account, target host, sender device and principal). Unknown and not-yours give the same `not-found`, so ids cannot be probed. |
| R2 | May a person read receipts? | Yes, at the sending machine only: a person-only `agent-bridge-host` command, refused inside agent sessions like `inbox show`, reading through that host's device for its own principals. No PWA or remote read yet. |
| R3 | Terminal receipt retention | 7 days from the terminal transition, matching the mailbox's 7-day retention of read blobs, so a sender's recovery window covers both. Unset in production stays refused (O2). |
| R4 | How is session-level uncertainty shown (O3)? | A fifth terminal state, `session-unconfirmed`. Older S1 readers see an unknown state and fail closed, unlike a reason on `delivered-to-host`, which they reject. |
| R5 | New fixed failure reasons (O2) | Add `expired-unread` and `purged`; map `accountChanged` to the existing `revoked`. No other new reasons. |
| R6 | May a lookup commit an already-due TTL transition? | Yes, as other queue operations already do (S11's lookup-triggered expiry). Nothing else is written. |
| R7 | Lookup rate | At most 60 lookups a minute per sender host, then `error=busy`. Clients look up on demand only and never poll. |
| R8 | Late authenticated outcome after a terminal state (O3) | Refine `session-unconfirmed` to a proven outcome only while the receipt is retained, without restarting retention. After the tombstone, record the late outcome only in the host's own journal; the lookup stays `expired-retention`. |

**Decisions recorded:** none yet. The owner's answer to each of R1-R8 goes here with its date,
time (PT) and source link.

[ha-ack]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.HomeAssistant/HaConnector.Replies.cs#L129-L139
[ha-publish]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.HomeAssistant/HaConnector.cs#L873-L874
[ha-helper]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/tools/agents/reply-session.ps1#L1-L180
[ha-log]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.HomeAssistant/HaConnector.Replies.cs#L53-L105
[ha-retire]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.HomeAssistant/HaConnector.cs#L724-L726
[relay-receiver]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host/Lite/LiteReceiver.cs#L11-L105
[relay-delivery]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host/Lite/LiteDeliver.cs#L58-L62
[relay-sender]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host/Lite/AgentLiteSender.cs#L35-L145
[envelope]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.AgentEnvelope/EnvelopeBody.cs#L54
[audit]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host/AgentAuditLog.cs#L28-L44
[local-send]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host/Lite/LiteAgentSend.cs#L7-L57
[inbox]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.HomeAssistant/DurableInbox.cs#L6-L69
[relay-dispatch]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Relay/RelayHub.cs#L310-L405
[registry-fields]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Relay/RosterFields.cs#L27-L28
[session-evidence]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Protocol/SessionEvidence.cs#L9-L10
[host-dispatch]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host/SessionService.cs#L267-L268
[ha-repeat]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.HomeAssistant/HaConnector.Replies.cs#L413-L427
[answer-reason]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Host.Delivery/DeliveryReasons.cs#L10-L15
[reply-reasons]: https://github.com/danswett/agent-bridge/blob/e776d16933d653443ed7a4f83fac6e0357ad77a6/src/AgentBridge.Protocol/ReplyReasons.cs#L5-L30
