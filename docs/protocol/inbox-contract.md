# Runtime-neutral inbox contract (design)

Part of [#6432](https://github.com/danswett/agent-bridge/issues/6432), under [#6306](https://github.com/danswett/agent-bridge/issues/6306) and Phase 1 [#6381](https://github.com/danswett/agent-bridge/issues/6381).
This is a proposed contract, not implemented adapters or a completed issue. [console-input-retirement.md](console-input-retirement.md) inventories the console paths it replaces.
Source citations use `main` 67b6b92b (2026-12-08 22:47 PT). Evidence tags: **D** provider documentation; **S** pinned provider source; **Q** unproven until an adapter conformance fixture records evidence. R1-R11 are under [References](#references).

## 1. Scope and rules

- Every ingress (person reply, agent send, launch instruction, answer, cancel) becomes an immutable envelope in one store. No typing, paste or screen-read success path, including fallback.
- Core routing uses capabilities, not provider-name branches. Unsupported work stays visibly `unsupported:<capability>` in custody until authorized operation withdrawal (§3) or an ended outcome; only explicitly expiring notices may expire. Unknown effects stay `reconciling`, never success-shaped.
- Phase 1 authority checks are the authenticated own-account boundary and owner kill switch. Grants, pins and additional restrictions are Phase 2. Agent input cannot approve, answer trust or impersonate the person.
- No PostgreSQL, new central/relay service, per-message files or new vendor hooks. Existing authenticated transport may carry status; vendor asks in ENG299 are optional.

## 2. Envelope

Immutable once accepted; slice a1 defines the types. Original text is never normalized, trimmed or rewrapped.

| Field | Rule |
|---|---|
| `version` | `1`; unknown major refused before custody. |
| `operationId` | Sender-chosen UUID; dedup key reused on every retry. |
| `account` | Must match the receiving signed-in-account storage domain. |
| `authenticatedOrigin` | `{kind, host, session?}`; kind is person, agent, host or script, from authenticated transport (pipe principal or relay device key), never a body prefix. |
| `destination` | `{logicalSessionId, addressMode, runtimeEpoch?}`; address mode is exact or successor-allowed. Every `exact` operation on an existing runtime, including `append`, requires the sender-bound `runtimeEpoch` at intake; never follow or fill it from a replacement. `steer`, `cancel-turn` and `answer` require it in either mode. Initial launch creation uses its unique `requestId`, not an as-yet nonexistent runtime epoch. |
| `streamId`, `streamEpoch`, `senderSequence` | Per-authenticated-sender ordering; gaps hold later items until durably closed below; lower epochs are stale. |
| `verb` | `append`, `steer`, `cancel-turn`, `answer`, `launch-instruction`. |
| `class`, `schedule` | Class: urgent, normal, expiring; schedule: next-eligible-boundary, next-turn. `expiring` is an explicit opt-in for disposable `append` notices only, never required work, controls, answers or launches. Urgent grants priority, not permission to abort. |
| `expectedTurnId`, `expectedOwnerRevision` | Required for `steer`, `cancel-turn`, `answer`. |
| `questionId` | Required for `answer`, refused on every other verb; bridge-issued UUID durably mapped to `(logicalSessionId, runtimeEpoch, nativeQuestionId)` (§6), never a bare native ID. |
| `contentType`, `originalUtf8Length`, `payloadDigest`, `payload` | SHA-256 over exact UTF-8 bytes; complete encrypted body, at most 256 KiB; no model-visible fragments. |
| `createdAt`, `acceptedAt`, `expiresAt?` | Store sets `acceptedAt`; only `expiring` notices permit and require `expiresAt`; refuse it otherwise. |
| `correlationId`, `replyTo`, `supersedes?` | Threading; supersede only the same sender's own operation. |

1. `fingerprint` is SHA-256 over every sender-set field (all except `acceptedAt`, including `questionId`). Same ID/fingerprint returns existing evidence, never another delivery.
2. Different content under an existing ID returns terminal `identity-conflict` for that attempt only; original evidence is untouched. Tombstones retain ID, fingerprint and full final result (§4).
3. Senders stop submission retries 20 h after `createdAt`. For a new ID, intake allows age at most 21 h (20 h plus 1 h skew), and future skew at most 1 h; otherwise `submission-window-ended`/`clock-skew` before custody. Non-expiring work remains visibly sender-owned pending explicit disposition, not expired or silently discarded. Only an opted-in notice reaching `expiresAt` gets `expired-unsent`. Last admissible retry is therefore at most 22 h after first acceptance; dedup retention is at least 24 h after settlement.
4. Existing-ID outcome queries and acknowledgements are authorized lookups, not new admission; the 20 h submission limit never blocks result recovery or expires accepted work. Matching old retries return retained evidence, never a new delivery.
5. Only `authenticatedOrigin.kind = person` may answer. Every person `append`, `steer` or `answer` through app/PWA/API ingress, as well as a runtime-UI submit, advances durable `ownerRevision`; older targeted controls fail stale.
   At ingress, authenticate/authorize and dedup first, then validate question/turn/epoch against current **pre-increment** state. A mismatched expected revision may rebase at intake only for that same authenticated person's app/PWA/API `append`/`steer`/`answer`, when every increment since the expected revision is durably proven to be that person's accepted envelopes. Future revisions, runtime-UI input, missing history or unknown increments refuse stale. Atomically accept, increment once and persist the effective intake fence, assigned revision and outbox; rejection or same-ID retry never increments. Never rewrite the immutable expected revision/fingerprint.
   At dispatch the same person-only rule permits intervening known own-envelope increments since the assigned revision; persist the effective fence with intent and revalidate epoch/turn/question. UI events use durable event-ID dedup under the same serialization; without replay-stable observable UI identity, concurrent-UI fencing stays unqualified. Preserve acceptance order among inputs eligible at the same boundary, but dispatch answers ahead of blocked next-turn appends. Two valid answers to different questions created at revision R must both pass intake and dispatch; neither waits on work it unblocks. Agent controls and cancel never get either rebase.

**Sequence-gap closure (a1/a2/e-s).** If notice N expires before acceptance while N+1 is already queued, the durable sender shim submits authenticated `CloseGap(streamId, streamEpoch, senderSequence, operationId, fingerprint, reason)` to the inbox core, not the runtime adapter. It binds the original sender, destination and notice metadata; `notice-expired` requires the original explicitly expiring notice and elapsed `expiresAt`. Explicit `sender-cancelled` may instead dispose of never-accepted work; a timer alone cannot cancel it. This reconciliation control remains admissible after the submission-age limit.
Under the store transaction/gates, verify the sender owns that stream/epoch and the sequence/ID is not accepted or possibly effectful; atomically persist terminal `skipped(reason)`, ID/fingerprint evidence, contiguous sequence watermark and receipt outbox before releasing N+1. A conflicting identity is refused; an already accepted N returns existing evidence and can settle only through §3, never through a skip. Matching repeated gap closures return the same result. Skips follow final-result ack/retention (§4); the durable watermark rejects late skipped sequences even after their tombstones are collected.
Already accepted later work retains custody and reservations across the gap, never expires unless itself an opted-in notice, and is not dropped or renumbered by a new stream epoch. Epoch rollover requires a durably closed, gap-free stream with no non-terminal accepted work; old outcomes remain queryable. If the destination ends without an eligible successor, settle proven never-dispatched queued items `target-ended` and return that outcome to new attempts, without waiting for missing sequences; effect gaps retain reconciliation (§3).

## 3. Receipt state machine

Each transition and its notification outbox row commit in one SQLite transaction. `reconciling` overlays the last proven progress, never resets it.

```text
queued -> provider-admitted -> runtime-ingested -> applied -> processed
cancel-requested -> cancelled | already-completed | cancel-unknown (reconciling)
terminal before effect: expired | superseded | rejected-stale | withdrawn
terminal answer only: answer-resolved (may precede consuming turn end)
terminal after effect gaps resolved: target-ended (preserve last proven progress)
terminal at intake only: identity-conflict (new attempt only)
terminal at gap closure only: skipped(notice-expired | sender-cancelled)
```

| State | Required evidence |
|---|---|
| `queued` | Durable row, body and budget reservation. |
| `provider-admitted` | Runtime API accepted the call; a returned native message ID is not consumption. |
| `runtime-ingested` (= delivered) | ID-correlated runtime evidence: Copilot `user.message` [R2], Codex accepted turn plus `clientUserMessageId` [R10], Claude SDK user-message echo (Q). |
| `applied` | Adapter-declared correlated boundary event; unsupported adapters never claim it. |
| `processed` | End of the turn that consumed the input. |
| `answer-resolved` | Durable, uniquely correlated runtime evidence that this operation's answer resolved its bridge question in the same epoch/turn; API admission or an unrelated question close is insufficient. Terminal for the answer, not the turn. |
| `cancel-requested` | Durable cancel-control row. |
| `cancelled` / `already-completed` | Expected turn's correlated aborted end **and ownership proof through that effect** / normal end preceding cancel effect; otherwise `cancel-unknown`, reconciling. |
| `expired` / `superseded` | Explicitly expiring notice reaches its deadline / sender supersede before any possible effect. Accepted required work never expires. |
| `rejected-stale` | Proven no-effect rejection of an accepted exact `append`, `answer`, `steer` or `cancel-turn` because its applicable question/epoch/turn/revision is stale. |
| `target-ended` | Proven runtime end or keeper-observed process exit **and no unresolved effect gap**, not a client disconnect. Exit alone never settles an uncertain submit/control, deletes its body or removes it from non-terminal reconciliation. |
| `skipped(reason)` | Authenticated durable gap closure for a never-accepted sequence (§2), not proof of runtime delivery or cancellation. |
| `withdrawn` | Authorized operation-ID withdrawal with every attempt proven no-effect and future dispatch fenced, committed with its terminal receipt (§3 below). |
| `reconciling` | Any effect gap; only journal, `QueryOutcome` or subscribed evidence can clear it. |

Before calling an adapter, commit `dispatchIntent`. Expiry, supersede and `rejected-stale` are then forbidden unless the keeper proves **every attempt had no effect**, with no admission/ingestion evidence (§7).
A stale fence detected before dispatch, or an adapter's qualified no-effect `Stale`, atomically records that proof, clears intent, commits `rejected-stale` plus outbox, deletes the body and releases live-operation reservations.
This also terminates `cancel-requested`; the target operation/turn is unchanged. For exact `Send`, `Answer` and `Steer` the same mapping applies. `Answered`/`Admitted` alone proves admission only; `Cancelled` still needs the correlated terminal evidence above.
An answer instead settles `answer-resolved` as soon as its uniquely correlated question-resolution evidence is journaled with the final receipt/outbox, without waiting for turn end; it need not pass through message-ingestion states the provider cannot prove. Persist the one-operation-per-question binding before submission; duplicate answers cannot claim another operation's resolution. Missing or ambiguous resolution stays reconciling. Adapters lacking qualified resolution evidence declare `unsupported:answer-resolution`; they cannot pass the headless answer gate.
A timeout, partial write, ambiguous `Stale` or any earlier uncertain attempt stays reconciling with intent/custody retained; neither a later refusal nor an expired timer erases a possible effect.
The final receipt remains durably queryable and budgeted until result acknowledgement and dedup retention both permit collection (§4).
For unfenced cancel, a correlated abort alone is insufficient: recheck the epoch and owner revision after the effect and require complete observation of concurrent owner input. A newer revision, missing observation or ambiguous ordering stays `cancel-unknown`, even for an abort of the expected turn. Only a qualified runtime atomic fence can replace that evidence; the pre-call lock alone cannot.

Notifications are wake hints. `Subscribe(afterCursor)` and `QueryOutcome(operationId)` reconcile gaps without creating new operations. Receipts are visible only to the sender and owner.

**Operation withdrawal (a1/a2/e-s).** Core `Withdraw(operationId, fingerprint)` is available to the original authenticated sender or the authenticated owner-account person, including after the submission window; no runtime turn or new operation slot is required. Under the dispatch lock and store gates, atomically exclude future dispatch, prove every attempt no-effect, record `withdrawn` plus outbox, delete the body and release unused body/dispatch reservations. The retained final result and record/progress credit follow §4's acknowledgement rules. A racing dispatcher must recheck the committed terminal state before any call.
Already-terminal work returns its existing result; confirmed effect returns `not-withdrawable` with existing evidence. Any uncertain prior handoff remains reconciling with custody/reservations retained, never silently withdrawn or retried. Repeated matching withdrawal returns the same evidence; unauthorized or conflicting identity is refused without altering the operation. This disposes of accepted non-expiring unsupported work, unlike never-accepted `CloseGap`, and never implies runtime cancellation.

## 4. Store: one SQLite file per account domain, 192 MiB per host

`%LOCALAPPDATA%\AgentBridge\inbox\<accountKey>\inbox.db`, via `Microsoft.Data.Sqlite`; startup refuses OneDrive/network/synced paths (`technical: store-path-synced`). No per-message, receipt, chunk, claim or launch files.
Pragmas: WAL, `synchronous=FULL`, `page_size=4096`, `auto_vacuum=INCREMENTAL`, `max_page_count=32768`, `journal_size_limit=16777216`, `wal_autocheckpoint=1000`. AES-GCM bodies use a DPAPI CurrentUser-protected key and per-row nonce/tag.
Tables: `operations`, `bodies`, `receipts` (cursor/final revision/result ack), `outbox` (wake acknowledgements), `controls`, `sessions` (launch mode/exclusive input owner), `launches`, `keeper_submissions`, `tombstones`, `budget`, bounded `audit`.

All caps below are **aggregate across every active and retained account store on the host**, not a fresh allowance per account. Account changes do not reset accounting: old DB/WAL/SHM, unacknowledged results, audit and scratch stay charged. Preserve account isolation; byte accounting grants no cross-account result access.
A host-wide OS mutex precedes every per-domain gate and serializes aggregate measurement/reservation through commit across local host, supervisor and keeper processes. Reconstruct totals from all account directories and their durable budget rows on startup or abandoned-mutex recovery before any writer runs; never trust a current-account-only ledger. Charge bootstrap files and worst-case growth before opening a new store. If aggregate capacity is unavailable, backpressure the new/current account; never delete retained results to make an account switch succeed.

| Component | Cap MiB | Reservation rule |
|---|---:|---|
| Payload | 64 | Inside DB; per session 2 MiB / 128 live or unacknowledged operations, with protected control/gap reserves below; body <=256 KiB. |
| Metadata/index, including retained outcomes | 48 | Inside DB; reserve worst-case final result, ack and outbox space before acceptance. |
| Recovery/control, including launch/update records | 16 | Inside DB. |
| **DB total** | **128** | Sum of all account DBs; per-file `max_page_count` is only an additional guard. |
| WAL | 16 | Write gate below; `journal_size_limit` alone is not a cap. |
| SHM | 1 | About 32 KiB wal-index per 4096 frames; reserve 1 MiB. |
| Audit export | 8 | Rotated pair of 4 MiB. |
| GC/migration scratch | 32 | Batches <=8 MiB, WAL transaction <=2 MiB; delete scratch; no full `VACUUM`/`VACUUM INTO`. |
| **Total** | **185** | 7 MiB margin under 192 MiB. |

**WAL gate.** Every writer (admission, transitions/outbox, controls, launches, keeper/status journal, GC, vacuum, migration) takes the host-wide aggregate gate then its account-scoped OS mutex before `BEGIN IMMEDIATE`, holding both through commit; no inverse lock order.
An abandoned mutex requires SQLite recovery and aggregate remeasurement, never trusting stale reservations. WAL thresholds and completion headroom below apply to the sum across all account stores, not independently per WAL.
Reserve tested worst-case WAL growth per transaction: admission 448 KiB, transition plus outbox 64 KiB, keeper/launch/status row 16 KiB, maintenance 2 MiB; release after commit.
Compare actual WAL plus live reservations: from 8 MiB backpressure new custody (`backpressure: wal`); from 10 MiB defer maintenance; the remaining 6 MiB is completion headroom. No writer may exceed 16 MiB; progress writers wait without advancing adapter cursors or calling runtimes before journal commit.
After a commit above 4 MiB run `wal_checkpoint(TRUNCATE)`; while writers wait, retry checkpoint on a timer independently of commits and wake them when space returns. Transactions are short; readers never hold snapshots across awaits.
The a2 blocked-reader fixture drives every writer kind, proves WAL <=16 MiB and custody backpressure, then releases the reader and proves waiting progress completes without another commit.

**Result retention and GC.** Admission reserves each affected component atomically with custody; failed reservation leaves custody upstream with named `backpressure`.
**Protected progress capacity (a1/a2).** Of each session's 128 live/unacknowledged slots, at most 120 are ordinary work; reserve two for answers, two for cancellation and four for distinct `CloseGap` closures, with negotiated simultaneous-question/gap bounds. Only answers carry a body (<=256 KiB); cancels/gaps are bounded metadata-only records. Reserve their worst-case bodies, final-result/ack metadata and WAL bytes within the session's 2 MiB and the host component caps before admitting dependent work; never overbook the 16 MiB recovery/control component or payload/metadata/WAL caps. Apply the same protected partition to stable-principal quotas.
Ordinary work and retained tombstones cannot borrow those slots or bytes. Each admitted later sequence with a gap reserves its closure's record/result bytes before taking custody; if the negotiated gap bound is exceeded, backpressure that later sequence upstream. A full ordinary queue or retained ordinary results therefore cannot prevent the already-budgeted answer/cancel or gap closure. Completion and outcome acks consume existing reservations, not new operation slots.
At answer/control/gap admission, separately reserve its eventual tombstone in the general metadata component. On durable outcome ack, atomically move its retained evidence into that reservation and immediately replenish its live slot/body/progress credit; no 24 h wait. The tombstone remains byte-charged to session/principal and host until GC, not charged to the reusable progress credit. Reserve fresh next-result retention bytes for each subsequent answer/control/gap from protected metadata headroom before acceptance; actual byte exhaustion may backpressure, but retained tombstone count alone never does. Ordinary admission cannot borrow protected live or next-result reservations. a2b reading: a stored record is its own tombstone, so its metadata is charged once from admission to GC, against the protected metadata reserve while that lasts and general metadata beyond it; ack replenishes the slot and body credit and never adds charge.
For answers, the durable sender shim persists `answer-resolved` then sends `AckOutcome` immediately, even while the consuming turn is running. Journaled resolution/final outbox, sender persistence and durable ack/release recover independently across crashes; replay replenishes the reservation exactly once, never resubmits the answer. Thus sequential questions reuse answer credit before turn end, subject to the declared byte budget, not the two-slot simultaneous-question bound.
Never evict accepted unread work **or unacknowledged final results**. Evict optional audit and acknowledged wake rows first. Delete encrypted bodies at a terminal/processed transition, retaining the complete final receipt (IDs, fingerprint, final revision, native/input/turn IDs, boundary, scope/remainingWork and last proven progress).
`AckOutcome(operationId, fingerprint, finalRevision)` is sender-authenticated, idempotent and durable in the same store. The sender sends it only after committing that final result to its own durable store. Wrong revision/fingerprint or unknown ID is not an acknowledgement; owner viewing and notification acknowledgements do not count.
An ack response lost in transit is safely retried; after GC an authenticated repeat returns `not-retained` and creates no operation. The sender already has its durable result.
GC may delete final evidence **only when the matching final revision is durably acknowledged AND at least 24 h has elapsed since settlement**. Queries/acks still work after 20 h; a duplicate after collection is too old for admission (§2).
Retained results consume the metadata cap indefinitely; if a sender never acknowledges, backpressure new admission, never evict its result. Reserved completion/ack space lets already accepted work settle; WAL waits remain lossless.
Live work and unacknowledged outcomes remain charged to their session and stable authenticated sender principal (at most 2 MiB / 128 live/unacknowledged records per principal), not an envelope-chosen identity; ordinary work cannot use the protected progress partition. A full sender gets `backpressure: results-unacked`; live-body reservations transfer to retained-result reservations. A durable matching result ack releases the operation's record slot immediately, **not** its dedup evidence: acknowledged tombstones stay byte-charged to session/principal and host metadata until retention permits GC, but no longer count toward the 128-record quota. Byte exhaustion still backpressures, never discards retained evidence. A settled ordinary record (append, steer, launch instruction) leaves its session's 2 MiB / 128-record quota at settlement, acked or not, and stays charged to host metadata and DB until GC: no sender acks agent mail yet and GC is not built, so charging those tombstones to the session wedged it for good after 78 messages (`backpressure: session` while idle). Answers, cancels and gaps keep the protected-reserve accounting above. (2026-12-16, live-site deviation approved by Engineering: GC plus sender `AckOutcome` is the follow-up that restores the session bound; until then the host's metadata cap still backpressures, and the host logs once each time metadata crosses three quarters of it.)
Short-lived scripts/agents use an e-s durable ingress shim as sender/result owner; without durable result custody, refuse new acceptance. Abandoned-client quotas are owner-visible; there is no silent discard or ack-on-behalf exception.
Reuse free pages; idle incremental vacuum steps are <=2 MiB. The a2 fake-clock test retains an unacked result beyond 24 h through restart/query, rejects a wrong ack, replays a lost ack, then collects only after both conditions.
CI-only flat-disk fixture: 1024 simulated sessions, 7 fake days of send/drain/**durable result ack**. Each day all caps and total <=185 MiB hold; drained DB remains within +/-10% of day 1; only unexpired dedup tombstones remain. Never run this load fixture on a live bridge.
The a2 account-switch fixture retains account A's unacked results/WAL, switches to B, then restarts with both stores: all component sums and reservations remain within the shared caps, B backpressures at exhaustion, and A's result is recoverable only after authenticating as A. Include concurrent keeper writes and new-store/GC/migration scratch.

## 5. Adapter interface

```text
Negotiate() -> Capabilities, runtimeEpoch, Snapshot
Send(envelope) / Steer(envelope) -> Admitted(nativeId?) | Refused(reason) | Stale | Unsupported
Cancel(controlId, runtimeEpoch, expectedTurnId, expectedOwnerRevision, scope)
  -> Cancelled | AlreadyCompleted | CancelUnknown | Stale | Unsupported
Answer(questionId, envelope) -> Answered | Stale | Unsupported
Subscribe(afterCursor) -> RuntimeEvent(state, ingest, boundary, turn end, question, question resolution)
QueryOutcome(operationId) -> Evidence(state) | Unknown | Unsupported
Quiesce() / Resume(runtimeEpoch)
```

`Capabilities` declares supported/qualified(reason)/unsupported: verbs, schedules, safe points, max input bytes including overhead, source attribution, keyed idempotence, durable ingestion query, applied receipt, effect-time fencing, cancel scope, concurrent owner input, resume cursor, crash domain, questions/resolution evidence, state events and proven-no-effect refusal kinds.
The core selects only these declarations. An unsupported capability never causes typing, screen reading or process killing.
Our fence compares `runtimeEpoch`, `expectedTurnId`, the effective owner revision (person queue rule in §2, otherwise `expectedOwnerRevision`) and, for answers, `questionId`, just before the API call under the keeper's per-session lock. Runtime effect-time gaps remain explicit (§8).

## 5a. Steering: reaching a session that is in a turn (owner decision, Dec 16)

One rule for every agent. Urgent mail, and anything from the owner, is **steered now** into the turn that is running. Normal mail waits for the **next turn**. Both are delivered at once, as a new turn, when a turn is only being **held open by background agents**. A steer never cancels: urgent grants priority, not permission to abort (§2).

A session is in one of three phases, which every adapter reports in its snapshot (`RuntimeSnapshot.Phase`): `Idle` (no turn), `Working` (the main agent is in a turn), `Background` (a turn is still open only because background agents run; a person at a console would simply type now). An adapter that cannot tell `Working` from `Background` says `Working`, never `Background`: a message delivered as a new turn into a main agent still at work is the harm to avoid. Left unstated, an open turn is `Working`.

**A sender never sends a steer.** A steer must name the turn it is meant for, and only the keeper knows the turn. A sender sends an `append` with its class and schedule (urgent and owner mail: `urgent`, `next-eligible-boundary`; normal mail: `normal`, `next-turn`), and the keeper decides from the adapter's phase at the moment of dispatch:

| Phase | Urgent or owner mail | Normal mail |
|---|---|---|
| `Idle` | `Send`: starts a turn | `Send`: starts a turn |
| `Working` | `Steer` into the open turn, the keeper adding the turn id, epoch and owner revision it read. An adapter that cannot steer: queued first in line, and held | Queued until the turn ends or the phase becomes `Background` |
| `Background` | `Send`: delivered now, as a new turn. An adapter that cannot start one then: queued first, and held | The same |

Order is kept within a kind; urgent and owner mail goes ahead of queued normal mail; answers go ahead of everything. One steer a minute per session, as typed sessions have; owner mail is not limited. A message is steered or queued, never both, unless the steer was proven to have had no effect.

`SteerAsync` delivers the payload, unaltered, into the turn named by `ExpectedTurnId` and only that turn. If that turn is no longer open it writes nothing and is `stale:turn`, proven no effect; it never starts a turn and never cancels or interrupts (an adapter whose only mid-turn door is an interrupt does not have steering and declares it unsupported). It is idempotent by operation id as `SendAsync` is. A steer whose outcome is unknown is never sent again by any door. Receipts are the usual ones: provider-admitted when the runtime accepts the call, runtime-ingested only on evidence that names the message, processed at the end of the turn that consumed it.

Capabilities say the truth, with a reason when qualified or unsupported: `Steer`, `NextEligibleBoundary`, `EffectTimeFencing` (the runtime itself refuses a steer for an ended turn), `SafePoints` (where in a turn a steered message is read), `ConcurrentOwnerInput`, and `BackgroundPhase` (the adapter can report `Background` and start a turn in it). A message queued behind a turn for any of these reasons is **held**: a state, not an outcome, shown by the keeper's turn report and, after ten minutes for urgent and owner mail, told to the owner and the sender.

Steering is not cancel (a person's or a lead's decision, or the automatic rule for a provably stuck turn, through `CancelAsync`), not an answer (`AnswerAsync`, ahead of all mail), and not for typed sessions, which have the keyboard and their own rule.
## 6. Launch mode, state and questions

r-0 owns the shared `sessions` gate keyed by logical session ID: persist launch mode and exclusive `inputOwner = legacy | inbox`; a missing pre-upgrade record means legacy, never inbox. Stage g, r-q, r-c/r-k/r-x, r-l and r-s API routes inertly behind that gate; landing a cut never disables a legacy session's input. At r-t, activate a runtime only after its complete answer/resolution, reply, lane and stop/recovery paths (`Cancel`, keeper shutdown/liveness) plus f-u/e-s/adapter qualify. Persist ownership before publishing: new headless launch and all required API routes activate together, never a partial switch or console fallback. Before activation new launches remain legacy. Today [Launchers.cs](../../src/AgentBridge.Host.Delivery/Launch/Launchers.cs) uses Copilot `-i <prompt>` and Claude/Codex `--`.
The host reads the gate for input ownership from every store on disk (#7788): a session is inbox-owned if any store has its row. The signed-in account's store is read through its open store; another account's, and the signed-in one when it cannot open, are read only by a read-only open of the file by path (`query_only`, never a write, checkpoint or migration) asking whether the session's row exists. A signed-in store that cannot open still reports inbox delivery unavailable. A store that cannot be read even that way, or whose schema the host does not know, fails closed: every session reads as inbox-owned. Either fault is host attention, `host.status` `inboxStore` ([local-pipe.md](local-pipe.md)), shown on the app's Settings host line.
Existing legacy sessions retain their sole qualified legacy route until ended or explicitly migrated. Migration quiesces legacy dispatch, settles/reconciles prior handoffs and revokes its ownership before granting inbox ownership; if a new runtime is required, end/relaunch at idle without open questions or accepted exact/control work and bump epoch. Persist/recover the ownership transition so no operation can reach both paths; uncertain legacy effects never import/replay. Do not delete legacy routing while any session still owns it.

| Runtime | Headless mode | Evidence |
|---|---|---|
| Copilot CLI | CLI server via SDK protocol (`session.send`, events), or ACP | D/S [R1-R3] |
| Claude Code | Agent SDK streaming `ClaudeSDKClient`; underlying CLI stream-JSON process is Q | D [R7] |
| Codex | `codex app-server`, stdio JSON-RPC; already started by [CodexUsageProbe.cs](../../src/AgentBridge.Host.Core/Usage/CodexUsageProbe.cs) | D/S [R9-R10] |

**Update-independent lifetime (slice f-u, prerequisite to restart claims).** A per-account local supervisor and per-session keepers run on whichever device owns the runtime; no fixed machine or new service.
Deploy verified signed, self-contained immutable images under `%LOCALAPPDATA%\AgentBridge\keepers\<version>`, **outside** the Velopack installation. Executables, libraries, runtime dependencies and working directories must not resolve into the package/current tree. Sessions share version images, not per-message copies.
The supervisor/keepers and their runtime children are not owned by a host-exit kill job or disposable host stdio; they retain their transport and runtime handles through host exit. Explicit updater process selection must spare that tree, not merely assume process separation.
This changes packaging/update coordination: today's [HostUpdates.cs](../../src/AgentBridge.Host/HostUpdates.cs) and [installed-update behavior](../app-windows.md) terminate package processes. f-u must prove the real packaged updater spares external children and leaves their streams usable.
**Host updates never wait on sessions, turns, background work or open questions** (owner, Dec 9 01:15 PT). Keepers preserve runtime/question identity while the host stops and reattaches; quiescing waits only for bounded store transactions, never for a session to become idle or a person to answer.
Host releases must support every active or retained keeper/supervisor protocol, regardless of how many host releases have elapsed; the two-image cap is not a two-host-release compatibility window. Keep a compatible protocol path while an old image is retained. `runtimeEpoch` identifies the runtime incarnation, not a host/keeper image version; reattach or a qualified handoff retaining the same runtime preserves it. An optional replacement that creates a new runtime bumps it only at idle with no open question or accepted exact/control work; otherwise defer that replacement, **not the host update**. Collect an old image only after all users exit; at most two keeper image versions. Image bytes have a separate installer budget, never charged as inbox message storage.
a2/f-u migrations must preserve reads and writes by every active or retained keeper/supervisor version, tested across versions under the cross-process gate. Defer an incompatible schema migration and keep the new host on the compatible schema; never wait for sessions/questions or store users to leave before updating the host.
Upgrade the supervisor only with host Running and no active update generation. Transfer device identity/cursors under an exclusive transport-owner lease, never two relay connections; if handoff cannot complete safely, retain the current supervisor and defer its upgrade, not the host update. Any connection gap is pending-unreachable with IDs retained, not an asserted updating window (f-u).
Each keeper owns runtime stdio, lock and cursor and journals to the account DB; host communication uses [local-pipe.md](local-pipe.md). Losing the owning device leaves sender-retained work pending; accepted work on its lost local store is unavailable, not silently migrated or delivered.

`--debug-console` is person-only viewing; no bridge input or screen reading. Optional app live view/transcript renders `Subscribe` events.

A keeper has no stdio, so its own log lines also go to its host's `logs/host.log`, prefixed `keeper <launch request, first 8>:`. ACP takes one prompt per turn, so a turn that never ends (an agent looping on compaction, a lost response) holds all later mail at `queued` while keeper and runtime look alive. Once such a turn has run 30 minutes with prompts held behind it, the keeper logs `[keeper-turn-long]` naming the turn, its age and the held count, and again each time that age doubles. It reports, never recovers: ending or restarting the session stays a person's or lead's call.

The keeper also tells its host which turn it is in, with the `keeper.turn` op over its registered pipe connection: `{request, turn, since, held, urgent, origin}`, where `origin` (`keeper`, `schedule` or `runtime`, §11.2; absent means `keeper`) says who started the turn, and where `turn` and `since` (ISO 8601) are null or absent between turns and `held`/`urgent` count the prompts waiting behind the turn. It sends on each change, again over each new connection (a restarted host has forgotten every report), and every 2 minutes while a turn stays open. The host takes a report only from the connection registered for that launch, logs `[keeper-turn]` when a turn opens, when its held counts change and when it ends, forgets it when the connection closes, and treats a report older than 5 minutes as unknown. The host uses it to say what mail is held behind (FABLE-TURNS-REVIEW step 1).

| State | Copilot | Claude | Codex |
|---|---|---|---|
| busy / turn start | Turn/assistant events (Q exact names) [R2] | Streaming messages after send [R7] | `turn/started` [R9] |
| idle / turn end | Live ephemeral `session.idle`; reconnect stays `unknown` (§8) | `ResultMessage` [R7] | `turn/completed` [R9] |
| question / approval | SDK callbacks (Q) | `can_use_tool` (AskUserQuestion Q) [R7] | Server approval requests (names Q) [R9] |
| compacting | Compaction events (Q) | `PreCompact` [R5] | Compact turns reject steer [R10] |
| ended | Keeper-observed process exit | `SessionEnd` or process exit [R5] | Process exit; thread close alone is unknown |

Unobservable state or client disconnect is `unknown`, never inferred idle/ended.
A runtime question has a durable unique key `(logicalSessionId, runtimeEpoch, nativeQuestionId)` and one persisted bridge UUID exposed as `questionId`; duplicate events reuse that mapping. Native IDs may repeat across processes or epochs. Persistence, callbacks, resolution evidence and replay resolve the full tuple, then enforce person authorization and turn/revision fences; no lookup by native ID alone. Only an authenticated owner-account person can answer.
If the person closes it between acceptance and dispatch, settle the queued answer `rejected-stale` with proven no-effect (§3); never replay onto another question. Ordinary mail stays queued, never becomes an answer.

## 7. Host update or restart mid-send and mid-launch

The following are proposed implementation requirements, not guarantees of today's host.

1. **Sender custody (e-s).** App, PWA, agent MCP shim and peer host persist an outbox before discovery/send, retaining it until `queued` or later. Every retry preserves the envelope, `operationId` and launch `requestId`; sender result persistence precedes `AckOutcome`.
2. **Status during Stopped (e-s + f-u).** The update-independent supervisor owns the existing authenticated discovery/status transport continuously, including its single relay connection for the same logical host ID; the host proxies through it. No dual connection or new relay storage/service.
   Before quiescing, commit a bounded update-generation record (account, exact device ID, generation, start/deadline, phase) in the control budget. The supervisor answers authenticated `QueryAvailability` on local IPC/existing peer transport while the host is Stopped, without accepting message/launch custody.
   New senders need no prior operation or cached lease: the still-present supervisor supplies fresh same-account device-authenticated evidence. e-s changes discovery and [AgentLiteSender.cs](../../src/AgentBridge.Host/Lite/AgentLiteSender.cs)'s early absent-target refusal, plus app/PWA/MCP/launch callers, to consult this path and persist retries.
   Only a matching authenticated active generation yields `pending: host-updating` and `retryAfter`; it is not acceptance. Missing responder, unknown device, wrong account, invalid/stale generation or kill switch never fabricates updating status or bypasses existing authority. Unreachable retained work shows pending-unreachable; definitive authority refusals remain refusals.
   The responder freshly reports overdue after the deadline, or closes the generation on authenticated Running handback; sender caches alone cannot assert current updating. Unexpected host crashes without an announced generation remain pending-unreachable, same IDs.
3. **Quiesce (e).** Running -> Quiescing -> Stopped ([PlannedStops.cs](../../src/AgentBridge.Host/PlannedStops.cs), [HostUpdates.cs](../../src/AgentBridge.Host/HostUpdates.cs)). Commit status before planned stop, accept no new custody, answer `pending: host-updating`, finish bounded in-flight transactions, then stop; never wait on sessions or open questions.
4. **Keeper dedup (f).** Before a runtime call, commit `submitting(operationId)` in `keeper_submissions`; afterwards commit `admitted(nativeId)` or proven `not-submitted(reason)`. Proof means no byte left the keeper, or a no-effect refusal qualified by conformance.
   No-effect permits same-row, same-ID retry with bumped attempt count, clearing intent only when every attempt is proven no-effect. `submitting`/`admitted` never submits again without proof of absence; timeout/crash/partial-write uncertainty is reconciling, not delivery.
5. **Reattach (e).** Rearm every non-terminal drainer, negotiate stored `runtimeEpoch`, then reconcile intent/admitted/uncertain rows using the keeper journal and `QueryOutcome` before new sends. Same-ID retries dedupe. Live keepers ingest once across a host-only restart. While a keeper runs, each drain pass (and each runtime progress event, which wakes one) also persists what that keeper's own runtime proves for an operation it admitted, for the same turn (ingested, processed), into the durable receipt; a terminal receipt releases its body. That runtime evidence lasts only the keeper's life and is never claimed as a durable ingestion query.
6. **Launch once (f).** Persist `starting(requestId, keeperNonce)` before spawning. Registration CAS accepts an unregistered starting row with that nonce and authenticated keeper instance; commit identity before ack. No keeper starts a runtime before that acknowledgement. A registered row accepts a retry from the **same nonce and keeper identity**, returning the committed acknowledgement, including after host reattach.
   Reattach adopts that keeper and replays ack; it must not change its nonce. Ack replay is not a new start command: the surviving keeper has one startup latch/journal for that request and starts its runtime once. If the keeper itself dies at an uncertain start boundary, reconcile rather than spawn a possible duplicate.
   At 10 s from reattach start, CAS only a still-starting, unregistered row with its old nonce: mark it given up (an empty keeper, which no identity can be). The launch's spawn parameters (cwd, permissions, model, account) are never persisted, so no replacement is spawned: the request answers refused `host-restarted`, its row stays so the request ID never starts again, and the person relaunches under a new request ID (MESSAGING and LANE-NATIVE, Dec 14; the window is the seconds between spawn and registration). Losing that CAS means adopt/reconcile, not give up. Late original registrations and session names on a given-up row are refused `given-up` and never start. Registered retries cannot admit another keeper identity.
   While the host runs, a launch's keeper must name its session within 90 s or the launch answers `unconfirmed`. A keeper that exits unnamed fails the launch at once. Its own ACP negotiation (initialize and `session/new` or `session/load`) is bounded at 3 minutes, after which the keeper exits. One still unnamed 4 minutes past the 90 s is ended by its pid and start time, and its launch is given up. A resume not loaded within its 2 minutes ends its keeper the same way. The session's commit and the give-up take the same per-launch claim: once a session is committed the launch is never given up and its keeper is never ended for it, and once the launch is given up its keeper's `keeper.session` is refused `given-up`.
   **Suspend and resume (app update).** An app update stops a registered keeper whose session is named only between turns. When the host is asked to stop for an update (`HostStopRequest.PlannedReplacement`, or the updater's own stop), once deliveries are held it suspends every keeper connected to it in one transaction, or none: if any of their sessions is in a turn (a live dispatch claim, or an operation provider-admitted, runtime-ingested or applied and not yet terminal), nothing is suspended, the stop is refused busy and the updater tries again. A reconciling receipt waiting on a runtime that can no longer answer (possible-effect, cancel-unknown) is not a turn, so it never blocks an update. Each suspended keeper is then sent `keeper.end` before the stop is accepted; if one is not reached (within 5 s) it stays suspended (its broken link reconnects, is refused `stale-nonce`, and the keeper exits), the stop is refused busy, and all are resumed as below. A keeper not connected is not suspended (it is not resumed after the update). From then on no dispatch claim is made for a suspended or resume-failed session: the claim is refused `suspended` and the operation stays queued for the resumed keeper. If the stop is abandoned (the host keeps running), the keepers suspended for it are resumed as after a host start, only once their old processes have exited (a keeper holds its session's drain until it exits). The row is CAS'd from that keeper's `<identity> <session>` to suspended (`* <session>`) with a new nonce, so the stopping keeper never registers again. The session stays the launch's and inbox-owned, and what arrives for it waits. To resume, the host CASs a suspended row to a fresh nonce and spawns a keeper with `--resume <session>`. Registration at that nonce restores `<identity> <session>`, and that keeper's `keeper.session` for the same session is acked again. The keeper loads the session with ACP `session/load` (only if the agent declares `loadSession`) and never starts a new one. A load that cannot happen exits the keeper with code 9 and the stderr line `[keeper-resume-failed]`. The host then CASs the row, from that resume's nonce, to resume-failed (`! <session>`). Neither mark is ever a keeper identity. Registrations and session names on a suspended row are refused `suspended`, and on a failed one `resume-failed`. At its first spawn the host keeps the launch's folder, permissions, model and depth in `launches/<request>.json` under the inbox folder; never the environment, the account's token or the agent credential, which are made again for the resume (a new agent credential at that depth, named to the session once it is named again). Once the new host serves its local pipe, suspended launches are resumed one at a time (none while the pipe is off; they stay suspended); each has 2 minutes to register and name its session again. One that cannot be resumed (its settings not kept, its account refused, its keeper ended or late) is marked resume-failed, its settings file deleted, a still-running keeper ended, its new agent credential revoked, and the host logs `[keeper-resume-failed]` and pushes the account's devices a notice in its own words (how many sessions could not be resumed, to resume them from Launch). With its keeper gone the session has no row to show an attention on.

   **Convert to headless (adopt).** A typed session can become a launch: in one transaction the store inserts a row born suspended (`* <session>`) at the adopt nonce and makes the session's input inbox-owned. It refuses `session-named-elsewhere` when any launch's row holds the session and `session-owned` when the inbox already owns it, so one session has one launch at most. The host then stops the console between turns and resumes the row as above. Because ACP's load takes no lock, the host refuses `other-holder` when any Copilot runtime besides that console (and its self-relaunch wrapper) holds the session by an `inuse` lock or a `--session-id`, and `holders-unknown` when the processes, the session folder or a lock's runtime cannot be read: checked before `/exit` is typed, again once the console exited (nothing is adopted), and again just before the resume (the adopted row is given up and the other runtime is left alone). If the console does not stop, the host undoes the adoption from the adopt nonce only, before any resume: the row is given up (its request never starts) and the session's input goes back to the console.

**120 s target, not a measurement:** quiesce <=15 s; updater/new host <=75 s; reattach/reconcile/dispatch <=30 s. Within the last 30 s, reserve 10 s for scan/registration grace, 15 s for replacement creation/registration/runtime startup, and 5 s for dispatch.
Eligible dispatch, not model consumption of `next-turn` work, is bounded. Exceeding any allocation produces non-terminal `pending: host-updating-overdue` from the live responder; keep IDs/custody, never invent success or retry under a new ID.
No exactly-once claim covers keeper/runtime loss without durable correlated query support: such outcomes stay reconciling. Custody dedups by ID; only proven-no-effect attempts may be resubmitted.

**Required red-first qualification (not executed by this design PR):**

| Slice | Fixture / assertion |
|---|---|
| a1, a2, e-s | Notice N expires before acceptance with N+1 queued: authenticated gap closure survives restart and releases N+1 once; lost ack/repeated closure and late N never deliver N. Reject foreign/conflicting skips and skips over accepted/uncertain N; epoch rollover cannot discard queued work. Required work survives its submission window; ended destinations settle queued work despite gaps. |
| a1 | Missing `runtimeEpoch` on exact append or steer/cancel/answer is refused before custody (controls in both address modes); delay first admission of exact append across replacement and reject its old epoch, with no successor delivery. Initial launch remains epoch-free. Non-notices cannot carry expiry. |
| a1, g | Person closes a question after answer acceptance, before dispatch: terminal rejected-stale, body/live budget released, final result retained. Effect-time no-effect stale steer/cancel also terminates; ambiguous stale/earlier uncertain attempt retains reconciling. |
| a1, e, g | Queue an old cancel, accept person app/PWA steer or answer, then dispatch cancel: stale/no effect. Two different same-turn questions answered concurrently at revision R both pass intake and dispatch with distinct assigned revisions; same-ID/crash replay increments once. Cover steer then append and answer bypass of blocked next-turn append. Reject intervening UI/unknown increments, future revisions, foreign principals and changed targets; fingerprint stays immutable. |
| a1, a2, g | Two live logical sessions emit native question 0; a replacement epoch reuses 0 again. All bridge IDs/records remain distinct; replay dedupes only its tuple, and an old callback/answer/resolution cannot read, overwrite or resolve a new question. |
| a1, a2, e-s | Accept non-expiring unsupported work with no turn, then authorized operation-ID withdrawal durably releases its body/dispatch budget; ack releases its slot. Restart/repeat returns the same terminal result. Race dispatch, deny foreign/conflicting withdrawal, and retain every uncertain handoff reconciling; known effect cannot be withdrawn. |
| a2 | Unacked final result survives >24 h and restart; wrong/lost ack, ack-plus-horizon GC. Send/drain/durably ack more than 128 operations inside 24 h: retained tombstones alone never exhaust record quota; bytes remain charged. Abandoned principal backpressures ordinary work, not reserved owner controls or other sessions. Aggregate/account-switch caps, retained-version compatibility, WAL and flat-disk fixtures (§4). |
| a1, a2, g | Fill ordinary slots/bytes with required next-turn work and retained outcomes while a question blocks draining: owner answer and cancel still persist and dispatch. Separately saturate behind missing expired N: reserved CloseGap persists its result/watermark and releases N+1. Drain/ack >8 controls in 24 h with bytes available: credits replenish before tombstone GC. All partitions/caps hold; excess live controls/gaps or actual byte exhaustion truthfully backpressure. |
| a1, a2, e-s, g | With ordinary capacity saturated by next-turn work and protected bytes available, ask/resolve at least three sequential questions in one still-running turn. Admission alone releases nothing; each correlated answer-resolved result is durably persisted/acked and its credit reused before turn end. Crash after resolution/outbox commit, after sender persistence before ack, and after ack/release commit before response; replay/query/ack releases once, never redelivers an answer or strands credit. |
| e, f | Drop host after queued, intent, keeper submitting and admitted; retry identical IDs during Quiescing **and first-create sends/launches while Stopped**; restart and assert one ID-correlated ingestion, converged sender receipt and one launch per request ID. |
| f | Crash precisely after registration commit before ack; same keeper retries after reattach and receives ack, starting once. Replay ack again: no extra start. Wrong nonce/identity rejected. Delay original beyond 10 s; replacement takes a nonzero 15 s to start, dispatch by 120 s; late original never starts. |
| e-s, f-u | New sender with empty cache queries live Stopped responder: truthful pending, durable same-ID retries, then dispatch. Missing/wrong-account/stale status never claims updating; kill switch still refuses. Overdue and unexpected-crash cases preserve custody without fabricated status. |
| f | Admit then drop input, or kill keeper mid-submit: reconciling, never delivered. Proven no-effect then retry: another attempt but exactly one ingestion. |
| e, f | Runtime exits during uncertain submit/cancel: preserve body/intent and non-terminal reconciliation across restart, never terminal target-ended from exit alone. Unfenced cancel races person input into the same turn after pre-call check: correlated abort still yields cancel-unknown, not cancelled; unchanged fully observed ownership can settle. |
| e, f-u | Queued exact append defers an optional runtime-replacing keeper upgrade, never a host update. Real incarnation loss before dispatch yields no-effect rejected-stale for that append; uncertain earlier effects still reconcile. A same-runtime handoff preserves epoch and queued work. |
| g, r-0, r-c/r-k/r-x, r-q, r-l, r-s, r-t | Upgrade with an existing legacy session lacking an ownership row; between every staged answer/reply/lane/stop cut, new launches and existing sessions retain sole legacy input. Crash/recover activation/migration: no route gap or dual delivery. After qualification activate a fresh headless session: app/PWA permission answer/resolution, person reply, agent/lane mail and stop/recovery use only inbox/API; the old session keeps legacy until migrated/ended. Deletion refuses while legacy owners remain. |
| e, f-u, g | Across at least three host releases with the original keeper pinned by a busy turn, background work and unanswered question: each fake update stops/reattaches within budget without waiting; question ID/answer route and queued work survive. Deferred keeper/supervisor/schema upgrades never defer the host update or remove retained-version compatibility. |
| f-u | On disposable Azure only, install a real package, keep runtime busy with an open question, apply real packaged update without waiting on either, first-create send/launch during Stopped; verify supervisor/keeper/runtime process identity, usable streams, IDs, ingestion, ack replay, single launch and measured window. Fake survival alone does not qualify packaging. |

## 8. Guarantees with today's hooks

Host-side custody, dedup and fencing require no new vendor hooks. Missing evidence remains unknown; capabilities are qualified, never promised from a send return.

**Staged Copilot adapter:** `Host.Delivery/Inbox/CopilotInboxAdapter.cs` contains only
the fake-qualified SDK input mapping: normal `Send` uses `enqueue`; urgent `Steer`
uses `immediate`, never abort. `InboxDispatch` is a validated-envelope projection;
its fingerprint comes from authenticated ingress, never a body prefix.
`IInboxInputGate` is the minimal shared ownership/fence lease seam, not a new
ownership store: missing/legacy rows cannot grant a lease. Neither it nor
`ICopilotSdkInput` has a production implementation or registration in this cut.
Legacy reply, planner, detector and doorbell routes are unchanged. Replay protection
is bounded to this adapter's lifetime (128 attempt fingerprints/results, without
retaining settled plaintext); exhaustion is explicitly unsupported, not transient
backpressure. Durable keeper
replay, ingestion/query, applied receipts, effect-time fencing, answers and cancel
remain unsupported. A native ID proves only provider admission; missing IDs,
all non-fatal SDK failures and cancellation after handoff remain reconciling.
Lease-release failures are explicit and preserve any known native admission ID.
This does not activate headless input or qualify restart, concurrent-UI or live SDK behavior.

**Copilot ACP adapter (`Inbox/Adapters/Copilot`, fake-qualified only):** ACP v1 over the keeper-owned stdio of `copilot --acp` (CLI 1.0.125), not the SDK seam above, using only `initialize`, `session/new`, `session/prompt`, `session/cancel` and `session/update` ([prompt turn](https://agentclientprotocol.com/protocol/v1/prompt-turn)). ACP v1 allows one `session/prompt` per session until its `stopReason` response (mid-turn input is only in the v2 draft), so steer and next-eligible-boundary are `unsupported: acp:one-prompt-per-turn`; a send during a turn waits in the adapter's FIFO, never refused or typed, and is provider-admitted only once its prompt is written. Runtime-ingested needs the prompt response or a turn-content `session/update` (message, thought, tool call, plan) received after that prompt's write started, counted only if the write succeeds; command/mode/config/usage updates are not evidence. A normal `stopReason` is processed; `cancelled` ends the turn without processed. A failed write or a faulted/malformed prompt response keeps the op reconciling and the session blocked (no next prompt) until exit or transport close. A prompt is a `text/plain` payload, or an `application/vnd.agent-bridge.prompt+json` body (`InboxPrompt`: words plus files the host staged for a reply's attachments), sent as a text block then, per file, an inline `image` block (png, jpeg, gif or webp, at most 3 MiB each and 15 MiB per prompt, only when `initialize` declared `promptCapabilities.image`) or a baseline `resource_link` to the staged copy (kept 24 hours from staging, `AttachmentOptions.KeepStagedFor`); a body that is not a prompt is `unsupported:prompt-body`.
`session/cancel` is session-scoped and observes no ownership, so cancel is qualified `cancel-unknown-only`: an aborted end stays cancel-unknown (§3), a normal stop first is already-completed, and results replay per turn. Payloads are dropped once written or withdrawn; identities, results, turn history and events are capped at 1024, evicting only settled work, else refusing with `backpressure:adapter-capacity`. Stream close is unknown/reconciling, never idle or ended; ended needs keeper-observed exit. Permission requests (`session/request_permission`) are open questions: each gets a bridge question ID derived from the runtime incarnation, ACP session and the agent's request ID (a duplicate keeps it; another session or incarnation never collides), is bound to the turn it was asked in (closed, answered `cancelled`, at that turn's end; a replayed request never reopens an answered or closed one), shows its tool call (an id-only request is filled in from the turn's own `tool_call` updates; one that still cannot say what it would allow, or offers no usable option, fails closed) and offered options, and is answered by a person choosing one offered `optionId`. Writing the response is provider admission only (JSON-RPC has no acknowledgement); `answer-resolved` needs the agent's later `tool_call_update` for that tool call, and a closed transport leaves it admitted. An unknown, closed or non-offered answer is stale or refused with no effect, and the answer operation and its question are reserved together. Cancel answers every pending request `cancelled` before `session/cancel` (prompt-turn#cancellation), and any request for a turn being cancelled, or past the open-question cap, is answered `cancelled` too (fails closed, nothing open is evicted); a closed transport closes them. Forms (`elicitation/create`, the [elicitation RFD](https://agentclientprotocol.com/rfds/elicitation)) are offered only when the keeper asks for them (`clientCapabilities.elicitation.form`, which is what makes Copilot give its model `ask_user`); not offered, the request is method-not-found, and a mode other than `form` is invalid params. A form is an open question bound to its turn like a permission request, but its bridge question ID is derived from the ACP session and the request's `toolCallId` alone (`FormQuestionId`), the same tool call the host reads as the `ask_user` call in the session's events, so the host can name the question it shows. It shows the form's message and field names, and is answered by a person with a JSON object naming only those fields, sent as `accept` with that content; anything else is refused with no effect. A duplicate of the open request keeps it; another for the same tool call (open, answered or closed), a request-scoped one or one for another session, one with no `toolCallId`, message or fields, outside a turn, during a cancel or past the caps is answered `cancel`, as is one its turn outlived or a cancel closes. The keeper dispatches a queued answer on every drain wake, apart from the ordered pass, so an answer is never behind a next-turn prompt held until the turn waiting on it ends (§2); it is fenced on runtime epoch, turn and open question from the runtime's snapshot (a question no longer open is `stale:question`, never sent), needs no schedule capability (a schedule picks a prompt boundary), is journaled admitted once its response is written, and the adapter's outcome query reports an answer operation admitted, then `answer-resolved` once its evidence is seen, with the answered native ID. Durable question mapping across host restart, owner-revision fences and the app's answer route are g's host side; no keyed idempotence or durable query beyond the adapter's lifetime.
**Live evidence (Dec 13, CLI 1.0.125, a fleet VM, run with the owner's approval):**
- `initialize` v1 advertises `loadSession` and session `list`/`close`.
- `session/new` returns models, modes and config options; `--model` sets the current model.
- A prompt streams `agent_message_chunk` (with `messageId`) and ends `end_turn`, with `usage`. A shell tool call (`tool_call` kind `execute`, then `tool_call_update`) ran **without** any `session/request_permission`, so tool approval is decided by launch flags or configuration, not by an asked question; g needs a qualified permission request first.
- `session/cancel` mid-stream ends the prompt `cancelled`.
- Authentication comes from the CLI's own login unless a token environment variable overrides it; an overriding account without quota still ends each turn `end_turn`, with the error only as message text (no `messageId`, no `usage`). So `end_turn` alone does not prove the input was processed by a model (Q: a qualified error signal).
- **Still required:** whether the `session/prompt` response waits for background agents. If it returns while they still run, the next held prompt is delivered into that busy state with unknown effect; if it waits, held mail waits too. h (`Inbox/State/RuntimeState`) therefore folds the adapter's own ordered event log from its first event (including the adapter's `negotiated` event). Its state holds as of its cursor only: a gap or a lost stream stays unknown, and idle needs negotiation with no turn open.

**Codex user input (X3, first part, fake-qualified only, #7947):** the server's own request `item/tool/requestUserInput` (`threadId`, `turnId`, `itemId`, `questions[]` of `id`, `header`, `question`, `isOther`, `isSecret`, `options[]`; shape read from the installed Codex's generated schema) is how `request_user_input` reaches a client however the model made the call. The adapter opens one question for it, bound to this thread and to its own turn (the open one, or the one whose `turn/start` is not yet answered), carrying what it asks as data; it is in the negotiation snapshot's open questions and raises a `question` event. It closes with a `question-closed` event when its turn ends, when the server sends `serverRequest/resolved` for that request, or when the stream closes, and the same request never reopens it. A request that cannot be shown whole, is for another thread or turn, or is of another kind opens nothing. Not yet answered: `Answer` and `AnswerResolution` stay unsupported and no response is written, so until the next slice the request waits as an approval's does.

**Codex app-server adapter (`Inbox/Adapters/Codex`, X1, fake-qualified only):** JSON-RPC lines without the `jsonrpc` member over the keeper-owned stdio of `codex app-server`, using only `initialize`, `initialized`, `thread/start`, `turn/start`, `turn/interrupt`, `item/*` and `turn/completed` [R9]. Because `turn/start` during a turn steers into it, the adapter starts a turn only when none is open; a send during a turn waits in its FIFO, never refused or typed. Provider-admitted needs `turn/start`'s answer naming the turn; runtime-ingested needs an `item/*` notification for that turn on this thread, including one read before the answer. `turn/completed` `completed` is processed; `interrupted` and `failed` end the turn without processed. A JSON-RPC error to `turn/start` is a refusal that is not proven no-effect (reconciling) and dispatch continues; no answer, or one without a turn ID, keeps the op reconciling and dispatch blocked until exit or transport close. Cancel is turn-scoped `turn/interrupt` of the expected turn, qualified `cancel-unknown-only` as for Copilot: an interrupted or failed end, or a transport close before the end, stays cancel-unknown, and a completed end first is already-completed. Capacity, payload dropping, event history, close and ended follow the Copilot adapter. Steer (`turn/steer`, X2), approvals as questions (X3) and the keeper child with live qualification (X4) are later slices; until X3, approval requests stay unanswered.

| Runtime | Best achievable with current API | Residual / detection |
|---|---|---|
| Copilot steer | `send({mode:"immediate"})` before next LLM request [R1] | Silent fallback if turn ends; without correlated in-turn evidence stay provider-admitted, boundary unknown, never claim applied/next-turn. |
| Copilot next-turn | `mode:"enqueue"` waits for turn and background agents [R1-R2] | Returned message ID is admission only. |
| Copilot dedup | Store/keeper at-most-once possibly effectful submit | No established durable keyed idempotence for `clientTurnId`; crash reconciles via `user.message` [R2]. |
| Copilot cancel | Our-side lock/fence plus expected turn's aborted idle and ownership proof (§3) | `abort()` is session-scoped, ack only; may hit newer owner input in the same or a later turn. Missing effect/ownership proof = cancel-unknown. Hook timeout is not a fence [R2-R3]. |
| Copilot state | Live `session.idle` | Ephemeral, absent from session log/getMessages. Timeline replay never proves idle; reconnect stays unknown until fresh live idle/turn evidence or qualified current-state query (Q, none established) [R2-R3]. |
| Claude steer/headless | `SendMessage` between tool calls, starts turn if idle; SDK owns whole-message input [R4,R7] | No complete SendMessage ack schema: at most admitted. |
| Claude hooks/channel | Hooks add context; channel is wake hint only [R5-R6] | >10,000 characters spill to file with 2,000-character preview; refuse over negotiated limit. Channel is next-turn only and may drop. |
| Claude cancel | Our fence, interrupt then drain to expected `ResultMessage`, with ownership proof (§3) [R7] | No expected-turn parameter; owner-turn race. Already-completed only when expected normal result precedes interrupt; otherwise cancel needs aborted end and unchanged observed ownership or stays cancel-unknown. Composer keys belong to person [R8]. |
| Codex steer | `turn/steer(threadId,input,expectedTurnId,clientUserMessageId)`, atomic core check [R9-R10] | Compact/review turns rejected. Only current effect-time steer fence. |
| Codex start | Keeper sole input owner in headless mode | `turn/start` is start-or-steer. Shared TUI may steer new owner turn: report steered-into-turn when proven, else reconciling [R10]. |
| Codex cancel/transport | Our fence plus exact interrupted terminal and ownership proof (§3); stdio only | `turn/interrupt` validates then untargeted `Op::Interrupt`, no effect-time CAS (B282-04); never empty turn ID. Normal end first = already-completed; missing effect/ownership proof = cancel-unknown. WebSocket experimental [R9,R11]. |

## 9. What this removes

| Problem | Removal and remaining risk |
|---|---|
| [#6307](https://github.com/danswett/agent-bridge/issues/6307) typed lane bodies; [#6335](https://github.com/danswett/agent-bridge/issues/6335) doorbell guard/liveness | r-c/r-l replace typing and doorbell with API input/wake; runtime outage remains unknown. |
| Empty/queued box misreports ([observation](v1-input-observation.md)) | Queue from receipts, never screen state; adapters without ingest evidence never claim delivered. |
| Half-typed `InjectionStatus.Interrupted` ([Contracts.cs](../../src/AgentBridge.Host.Delivery/Contracts.cs)) | Whole-body API delivery; enforce hook-spill limits. |
| Occupied/stuck box ([SessionSource.cs](../../src/AgentBridge.Host.Core/SessionSource.cs)) | Never touch composer; person's debug-console draft remains theirs. |
| Exact-turn cancel races | Narrowed, not removed: all three lack cancel effect-time CAS; expose uncertainty (§8). |

## 10. Slice plan

Each implementation cut targets <=400 WHOLE, hard <=460 under the standing size rule; split further when needed. Red-first against fakes; no adapter implementation approved by merging this design.
New files go in `src/AgentBridge.Inbox/` and `tests/AgentBridge.Inbox.Tests/`; only a1 edits csproj/solution. Folder ownership is disjoint; shared updater/client edits serialize.

| Slice | Owns | Depends on / red-first proof |
|---|---|---|
| a1 contract | `Inbox/Contract/*`, project/solution, contract tests | None; reference model, exact incarnation/owner revision fences, notice-only expiry/gap closure, effect uncertainty, terminal stale and capability matrix. |
| a2 store | `Inbox/Store/*`, store tests | a1; aggregate budget/WAL/atomicity, protected progress capacity, gap watermark, result ack/dedup quotas, flat-disk fixtures. |
| b / c / d adapters | Separate `Inbox/Adapters/` provider folders and tests | a1; per-provider gaps and truthful capabilities from §8. |
| e custody/restart | `Inbox/Host/*`, tests | a2; fake-host restart/reconciliation. |
| f keeper/launch | `Inbox/Keeper/*`, `Launch/HeadlessLaunch.cs`, tests | e and one adapter; journal, idempotent registration/ack, nonzero replacement startup. |
| f-u packaging/status | `Inbox/Update/*`, packaging/updater integration, tests | f; external supervisor/transport ownership, installed-update survival without session/question waits, compatible protocol/schema/image lifecycle. Subdivide by file seam within cap. |
| e-s sender/discovery | App/PWA/MCP/peer-host/launch outboxes, availability clients, tests | e, f-u; gap closure, remove offline-before-status path, first-created Stopped requests. Client cuts serialize shared files and each stays within cap. |
| g questions/live view | `Inbox/Questions/*`, app view files/tests | e and selected adapter; exact question identity, owner-only answers, durable retry-safe person revision, stale receipt. |
| h state | `Inbox/State/*`, SessionSource seam, tests | b,c,d; unknown never idle, disconnect never ended. |
| r-* retirement | [Inventory and order](console-input-retirement.md) | Stage inert routes; activate launch/input ownership together only after prerequisites qualify; retain unmigrated legacy routes. |

Migration follows #6432 A-F: import only never-handed-off work, converge one provider at a time, never dual-deliver. Each row records legacy-lane or new-inbox ownership. Runtime qualification and relay tests run only on disposable Azure.

## 11. Headless/typed parity

Owner rule ([#8288](https://github.com/danswett/agent-bridge/issues/8288)): a headless session has the same support as a typed one. Acceptance: the Fleet Reporter is launched headless with its brief and hourly schedule and runs through an installed update with nothing typed. This section covers Copilot (`copilot --acp`). Claude and Codex parity is row 20.

### 11.1 Runtime evidence

These results come from probing Copilot CLI 1.0.128 the way the keeper launches it: `copilot --acp --model m` in the session cwd, with `session/new(cwd, mcpServers:[])` and every runtime event opted in.

| Probe | Result |
|---|---|
| `/every 2m P`, `/after 1m P` as `session/prompt` | Each returns at once with `end_turn` and the text "Scheduled #n ...". The runtime then emits `sessionEvent session.schedule_created {id, intervalMs, prompt, recurring, origin}`. |
| Scheduled firing | The turn arrives with no client request. It is a run of notifications only: `user.message` ("[Scheduled prompt #n]\n P"), `assistant.turn_start`, `usage_update`, message chunks, `assistant.usage`, `assistant.turn_end`, `session.usage_checkpoint`, `assistant.idle`, `session.idle`. There is no `session/prompt`, no JSON-RPC id and no live `user_message_chunk`. |
| Restart, then `session/load` | The history replays, including the scheduled turn. **No schedule fires again**: schedules live only in process memory. |
| `available_commands_update` | Sent after `session/new`: 44 commands plus skills. `/compact` runs. `/model` replies that its picker is interactive-only. |
| `mcpServers:[]` | User-configured MCP servers still load. Every session streams a "Connected Connectors could not be loaded" warning as a message chunk. |
| Instructions, skills, agents | The cwd `AGENTS.md`, user and built-in skills, and built-in custom agents all load. |
| `configOptions` | `mode`, `model`, `reasoning_effort`, `contextTier` and `allow_all` are all settable via `session/set_config_option`. Changing the model changes the effort and context domains. |
| Usage | The `session/prompt` result `usage`; `usage_update {used,size}`; `assistant.usage` per call. `session.usage_checkpoint` is sent as `{omitted:"too-large"}` above 32 KiB. |

The adapter therefore always opts in to the `github.com/copilot.events` meta: `user.message`, `assistant.turn_start`, `assistant.turn_end`, `assistant.usage`, `assistant.idle`, `session.idle`, `session.schedule_created` and `session.usage_checkpoint`. Without them, a turn the keeper did not start has no visible start or end.

### 11.2 Runtime-origin turns

A turn that the keeper did not start with `session/prompt` is **runtime-origin**: a schedule firing, background-work completion or Autopilot. The keeper must handle these exactly like its own turns:

1. On a `user.message` or `assistant.turn_start` with no outstanding `session/prompt`, open turn `acp-run-N` with origin `schedule` (when the `user.message` source is `schedule-<id>`) or `runtime`.
2. Report it through `keeper.turn` (§6) with an `origin` field, and stream its chunks to the transcript the same way.
3. While it runs, do **not** send `session/prompt`, because a second prompt replaces the running turn (§5a). Queued messages stay held until `assistant.idle`; urgent ones use `_session/steering`. If steering is `stale:turn` (§5a) during a runtime-origin turn, the message stays held and is not delivered by `session/prompt`.
4. The turn ends at `assistant.turn_end` followed by `assistant.idle`; `aborted` marks it interrupted. The session is idle only at `session.idle`.
5. A runtime-origin turn whose end is never seen would hold mail forever. If such a turn shows no `session/update` for the stuck-turn bound, the keeper sends `session/cancel` for it, records it interrupted, and releases held mail on the following idle (follow-up slice N1e).

N1a subscribes only the events it needs to open and close a turn (`user.message` and `assistant.idle`). The other opted-in events are taken up by the slices that use them: N10 usage, N9 background work, and N1b `session.schedule_created`.

### 11.3 Durable schedules (row 1)

The runtime runs the schedule; the keeper makes it survive a restart.

- **Ledger.** The keeper journal records each `session.schedule_created` as `{runtimeId, intervalMs, prompt, recurring, origin, createdAt, lastFiredAt}`. A `user.message` from the schedule (the runtime marks it with source `schedule-<id>`; the visible "[Scheduled prompt #id]" text is not parsed) updates `lastFiredAt`. A one-off (`recurring:false`) entry is deleted after it fires.
- **Re-arm.** After `session/load` on a keeper restart (crash, update suspend/resume, or #7782 resume), the keeper re-arms each entry in a keeper-origin turn before releasing held messages:
  - If the entry is overdue, the keeper first stamps it (recurring) or deletes it (one-off), then sends its prompt once as a normal turn. An overdue one-off ends there.
  - A recurring entry is then re-made as `/every <interval> <prompt>`, counted from now, so its phase may drift by up to one interval. A one-off is re-made as `/after <remaining> <prompt>`.
  - Each re-made prompt is expected. The runtime's `session.schedule_created` for it moves the entry to the new incarnation and runtime id instead of adding one. An entry whose notice was never recorded stays in its old incarnation and is re-armed once on the next load, because the runtime that held it ended with the keeper. A restart can therefore cost at most one missed fire, never a double fire.
  - A session that leaves the inbox (owner no longer Inbox) loses its entries.
- **Cancel.** A probe against Copilot CLI 1.0.128 found that the runtime has no schedule cancel or list command and no event except `session.schedule_created`. `/every <word> ...` creates a schedule and does not manage one, and `/session` has no schedule subcommand. The ledger is therefore the only list of schedules. To cancel, the keeper deletes the ledger entry and reloads the session in a new runtime process: it ends the ACP child, starts a new one, and runs `session/load`. Only a new process drops runtime schedules. The same probe showed that `session/load` in the running process is refused (-32602, already loaded) and its schedules keep firing. The remaining entries are then re-armed as above. Delete and reload happen in one journal transaction, so a crash between them still leaves the ledger correct. Concretely, one transaction deletes the entry and marks the session reload-pending; the keeper clears the mark only after every remaining entry has re-armed, so a keeper killed in between reloads on its next start. A schedule can still fire once between the cancel and the reload; that turn is relayed like any runtime-origin turn (§11.2) and is not re-armed. The reload waits until no turn runs (keeper-origin or runtime-origin), so a cancel never aborts a running turn. Background agents or shells the runtime still holds after `assistant.idle` end with the ACP child, and their later results are not relayed; a cancel is an explicit owner action, so this is accepted. Nothing extra is relayed: the reload is a `session/load`, and its replay is not turn evidence (§8). Cancel is host-side: callers with store access cancel through the owner-gated store, then wake the keeper.
- **Self-paced schedules.** `/every <prompt>` with no interval creates a self-paced schedule (`selfPaced:true`, no `intervalMs`). The runtime chooses when to run it again. The ledger records it with `intervalMs` null and re-arms it as `/every <prompt>`. It is never treated as overdue.
- **No host scheduler.** A schedule is session state. Copilot's own scheduler, made durable by the ledger, gives typed and headless sessions the same `/every` semantics. A host-side timer would be a second source of truth.
- **Required tests.** Fakes cover each of these:
  - the keeper is killed between the journal write and the re-arm, and between re-arm and ack, with exactly one live schedule afterwards;
  - an overdue fire happens on restart;
  - a one-off schedule that already fired is not re-armed;
  - a held message waits behind a scheduled turn.

### 11.4 Session state record (rows 9, 10, 21)

On every event that changes it, the keeper publishes one record per session:

`{turn: idle|running(origin), backgroundWork, openQuestion, schedules[], commands[], config{model,mode,effort,contextTier,allowAll}, configOptions[], usage{used,size,lastCall}}`

- `configOptions[]` is `{id, current, allowed[]}` per runtime config option. It is re-published on every `config_option_update` and after a model change, because the model changes the effort and context domains.
- The app and PWA change an option with the host op `session.setConfig {sessionId, option, value}`, advertised by the capability `session.setConfig`. The keeper applies it through `session/set_config_option`. A refusal (unknown option, value outside `allowed`, the runtime refused it, or no answer within the per-call bound) returns `{refused, reason}` with a reason the client can display as is; nothing is retried.

- The host session source feeds the record into `SessionState`/`SessionTracker` and an `IUsageCollector`, so the list, PWA and HA consume it without changes.
- `backgroundWork` is nonzero between `assistant.idle` and `session.idle`, or while a subagent event with an `agentId` is open.
- `usage` sums `assistant.usage`. It never depends on `session.usage_checkpoint`, which can be omitted.

### 11.4a Headless transcript (row 16)

Today the adapter uses `session/update` only as turn evidence and stores nothing. It also drops replayed history on load. As a result, `session.history` ([History.cs](../../src/AgentBridge.Protocol/History.cs)) has no source for headless sessions.

- **Where it lives.** The keeper keeps a bounded transcript beside its journal, in the keeper state folder (one file per session). Each turn is mapped to `HistoryTurn`:
  - `user_message_chunk` or `user.message` becomes the prompt, with `TurnKind.Scheduled` for the §11.2 schedule origin.
  - `agent_message_chunk` becomes a Response part, `agent_thought_chunk` a Reasoning part, and `tool_call` with its `tool_call_update`s a Tool part keyed by `toolCallId`.
  - The transcript is served through the existing `session.history` op and capability.
- **Retention.** The transcript keeps the most recent turns that fit `HistoryLimits` and `HistoryBudget`, the same trimming order as typed sessions, and is written atomically per completed turn.
  - A running turn is held in memory, flushed at `assistant.turn_end`, and served by `session.history` while it runs, because a headless session has no screen to show it. It is marked by a new optional `HistoryTurn.Running` (N16a adds it to History.cs); older clients ignore the field.
  - The file is written in the keeper state folder under the user's profile, with the same ACL and in the same plaintext form as the runtime's own session-state event log, which already holds the same content. It is not encrypted. The HistoryKey seals paging cursors only and is not an at-rest key.
  - A turn interrupted by a crash is rebuilt by replay, below.
- **Load replay rebuilds and never appends.** On `session/load`, the keeper builds the replayed `session/update` stream into a fresh transcript, then swaps it in. Replay is the source of truth for everything it covers. A replay that covers less than the saved transcript (for example after compaction) never shrinks it: saved turns older than the replay's first turn are kept. Turn ids are derived from the turn's position and prompt (a replay carries no real start time), not generated at load, so they stay stable across a rebuild and paging cursors survive a resume. Live turns after the load append as usual. Remote readers use the same `session.history` op through the relay; there is no separate remote path. Replay never counts as turn evidence (§8), so it cannot mark a message delivered.
- **Plan part.** A new `HistoryPartKind.Plan` carries the latest ACP `plan` entries for the turn (`{content, status, priority}`, replaced on each update, never appended).
  - Clients that do not know the kind read it as `Unknown`, which is the existing tolerant path. `TurnKind.Scheduled` gets the same handling: an older client that does not know it renders the turn as a normal prompt.
  - FLEETUI and APPUI add rendering.

### 11.5 Row decisions

Status: **S** = supported today, **P** = planned slice, **O** = owned elsewhere.

| # | Capability | St | Decision | Owner / slice |
|---|---|---|---|---|
| 1 | Scheduler | P | §11.2 runtime-origin turns plus the §11.3 durable ledger. | NATIVE N1a relay, N1b ledger and re-arm |
| 2 | Slash commands | P | Publish `available_commands_update` in `commands[]`. A prompt whose first token is a listed command goes out as `session/prompt` only when the session is idle, never as steering, because steering skips slash commands. Interactive-only replies such as `/model` stay visible; the app uses row 5 controls instead. | NATIVE N2 |
| 3 | MCP servers | S | User MCP servers load with `mcpServers:[]`, the same as typed sessions. The connectors warning is a runtime message and is not filtered. Per-launch servers are not a typed feature either. | NATIVE (verify in N2 tests) |
| 4 | Steering | P | No new design: land the existing stack #8088 > #8134 > #8143. Holding messages during runtime-origin turns is part of N1a (§11.2), not this row. | NATIVE (existing stack); MESSAGING for delivery semantics |
| 5 | Model/mode/effort/context | P | Apply launch options after `session/new`/`load` through `session/set_config_option`. App changes use the same call. Each `config_option_update` refreshes `config` and `configOptions[]` (§11.4), and the domain is reread after a model change. The app sends `session.setConfig` (§11.4). A refused context shrink is shown, not retried. | NATIVE N5 + APPUI |
| 6 | ask_user | S/P | Forms are already negotiated. N6 checks the elicitation schema and makes `openQuestion` drive the phone/HA prompt (row 8). | NATIVE N6 |
| 7 | Permissions/folder trust | S/P | Keep the #5144 rule. Send `interactive:false` explicitly and opt in to `approveReadOnlyShellCommands`. Map the launch `--allow-all` to the `allow_all` config option. | NATIVE N7 |
| 8 | Hooks → HA bridge | P | N8 first probes whether `preToolUse`/`agentStop` hooks run under ACP. If they do, nothing is added. If not, the keeper emits the bridge events from `assistant.idle`, elicitation and permission requests, **exactly once** per event, keyed by turn and request. | NATIVE N8 |
| 9 | Background agents/async shells | P | §11.4 `backgroundWork`; subagent events carry an `agentId`. | NATIVE N9 + SESSIONLIST |
| 10 | Usage | P | §11.4 `usage` into `IUsageCollector`. | NATIVE N10 + SESSIONLIST |
| 11 | Launch attachments | P | Stop refusing them. Attachments become resource content blocks in the first `session/prompt`, journaled with it so the #7803 hold covers them. A machine that accepts them advertises the launch capability `launch.headlessAttachments`; size, count and type limits are those of a typed launch, enforced by the same check. | NATIVE N11 + APPUI |
| 12 | Resume/transfer | P | Keeper `session/load` already works. Launch resume follows #7782 option (a) under the #7992 fence, and §11.3 re-arms schedules. | NATIVE (#7782), UPDATES |
| 13 | First prompt lost | P | #7803 / #7922. | UPDATES |
| 14 | End / endWhenIdle / ownership | P | Fix #7791: an ended session releases inbox ownership in the same transaction as the end. `endWhenIdle` waits for `session.idle` **and** an empty schedule ledger; a scheduled session never idle-ends. | NATIVE N14 |
| 15 | Launch-option parity | O | #7713. | APPUI |
| 16 | Transcript view | P | §11.4a: the keeper keeps a transcript served by `session.history`, load replay rebuilds it, and a new Plan part is added. Rendering belongs to the app and fleet UI. | NATIVE N16a transcript, N16b Plan part; APPUI + FLEETUI render |
| 17 | AGENTS.md/skills/agents | S | Verified to load (§11.1). | NATIVE (no slice) |
| 18 | Compaction | S | Automatic in the runtime; `/compact` goes through row 2; `usage_update` shows the effect. | NATIVE (covered by N2, N5) |
| 19 | Roster headless launch | O | Brief as the first prompt, then its `/every` line in a second turn (§11.3). | ROSTER |
| 20 | Claude/Codex headless | O | Not designed here. See Fable's stacks #8105 and #8142 and the #8278 question seam. | Fable |
| 21 | Session list/attention | O | Consumes §11.4. | SESSIONLIST |

### 11.6 Slices

- Every slice:
  - stays within 520 lines and is red-first against the ACP fake;
  - gets reads from two families;
  - may land in any order after its dependency.
- N1a depends on nothing. It must land first because every other row assumes runtime-origin turns are seen and held messages are protected.
- N1b depends on N1a, as do N2, N5, N9, N10 and N16a. N16b depends on N16a.
- N1c (re-arm after load, #8305) depends on N1b. N1d (cancel by delete and reload) depends on N1c. N1e (cancel a runtime-origin turn whose end is never seen, §11.2 item 5) depends on N1a.
- N14 depends on N1b.
- The Fleet Reporter acceptance run happens after N1c, N5 and N14, on a disposable VM:
  1. launch headless;
  2. install an update mid-schedule;
  3. confirm the next fire reports.

## References

- R1: Copilot SDK steering/queueing [L35-68](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/docs/features/steering-and-queueing.md#L35-L68), [L262-275](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/docs/features/steering-and-queueing.md#L262-L275).
- R2: Copilot SDK [session.ts L1047-1110](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/session.ts#L1047-L1110), [L3478-3503](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/session.ts#L3478-L3503), [client.ts L865-883](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/client.ts#L865-L883), [streaming-events L603-610](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/docs/features/streaming-events.md#L603-L610).
- R3: [Copilot CLI reference](https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-command-reference); hooks/ACP evidence from CLI 1.0.123 built-in documentation.
- R4: [Claude cross-session messaging](https://code.claude.com/docs/en/cross-session-messaging#message-delivery).
- R5: [Claude hooks](https://code.claude.com/docs/en/hooks#posttoolbatch), [context spill](https://code.claude.com/docs/en/hooks#add-context-for-claude).
- R6: [Claude channels](https://code.claude.com/docs/en/channels-reference#notification-format).
- R7: [Claude SDK client](https://code.claude.com/docs/en/agent-sdk/python#claudesdkclient), [interrupts](https://code.claude.com/docs/en/agent-sdk/python#example---using-interrupts).
- R8: [Claude interactive controls](https://code.claude.com/docs/en/interactive-mode#general-controls).
- R9: [Codex app-server](https://learn.chatgpt.com/docs/app-server).
- R10: Codex [turn.rs L181-205](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server-protocol/src/protocol/v2/turn.rs#L181-L205), [turn_processor L805-825](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L805-L825), [L1298-1433](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L1298-L1433).
- R11: Codex [interrupt L1693-1781](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L1693-L1781), [handlers L848-861](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/core/src/session/handlers.rs#L848-L861).
