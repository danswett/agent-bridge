# Runtime-neutral inbox contract (design)

Design slice of [#6432](https://github.com/danswett/agent-bridge/issues/6432), under the
messaging epic [#6306](https://github.com/danswett/agent-bridge/issues/6306) and Phase 1
[#6381](https://github.com/danswett/agent-bridge/issues/6381). This file adds no code. It
fixes the contract, the store, the adapter surface, the headless launch mode and the
slice plan. [console-input-retirement.md](console-input-retirement.md) lists every
console read and keystroke the plan removes.

Source lines are cited at `main` 67b6b92b (2026-12-08 22:47 PT). Runtime claims carry
an evidence tag:

- **D**: provider documentation.
- **S**: provider source at a pinned commit.
- **Q**: not yet proven. The adapter slice's conformance fixture must record it before
  the capability may be advertised.

R1–R11 are listed under [References](#references).

## 1. Scope and rules

- **One contract.** Every ingress (person reply, agent send, launch instruction, answer,
  cancel) becomes one immutable envelope in one store. Typing is never the delivery
  path.
- **No typing fallback.** If an adapter lacks a capability, the operation stays visibly
  `unsupported` or keeps waiting with a reason. It is never sent as keystrokes and
  never screen-read for success.
- **Phase 1 authority is minimal.** Two checks only: the own-account boundary (a domain
  accepts only its signed-in account's senders) and the owner kill switch. Grants,
  pins and restriction gates are Phase 2 and are not designed here.
- **Not approved:** PostgreSQL, a central or relay service, per-message files, or any
  dependency on a new vendor hook. Vendor asks are optional and tracked in ENG299.
- **Truthful outcomes.** An unknown outcome is `reconciling`. A transport write, a send
  return value, a queue-change event or a screen read is never reported as delivered.

## 2. Envelope

An envelope is immutable once accepted. Field names are normative; the types live in
slice a1.

| Field | Rule |
|---|---|
| `version` | Contract version, currently `1`. Unknown major version: refuse before custody. |
| `operationId` | Sender-chosen UUID. Key for dedup and every retry. Never regenerated on retry. |
| `account` | Storage-domain account key. Must equal the receiving domain or the envelope is refused. |
| `authenticatedOrigin` | `{kind: person|agent|host|script, host, session?}`, taken from the authenticated transport (pipe principal, relay device key). A body prefix is never origin. |
| `destination` | `{logicalSessionId, addressMode: exact|successor-allowed, runtimeEpoch?}`. `exact` never follows a resumed or replaced session. |
| `streamId`, `streamEpoch`, `senderSequence` | Per-sender ordering. A gap holds later items, and a lower epoch is refused as stale. |
| `verb` | `append | steer | cancel-turn | answer | launch-instruction`. |
| `class` | `urgent | normal | expiring`. Urgent means priority and a boundary schedule, not permission to abort. |
| `schedule` | `next-eligible-boundary | next-turn`. |
| `expectedTurnId`, `expectedOwnerRevision` | Required for `steer`, `cancel-turn` and `answer`. |
| `questionId` | Required for `answer`, refused on every other verb. The runtime's question ID (§6). It is in the fingerprint, so a retry or replay stays bound to that one question even when two questions share a turn. |
| `contentType`, `originalUtf8Length`, `payloadDigest` | SHA-256 over the exact UTF-8 bytes. Text is never normalized, trimmed or re-wrapped. |
| `payload` | The complete body, at most 256 KiB, stored encrypted. Never split into model-visible fragments. |
| `createdAt`, `acceptedAt`, `expiresAt?` | `acceptedAt` is set by the store. `expiring` requires `expiresAt`. |
| `correlationId`, `replyTo`, `supersedes?` | Threading. `supersedes` may only target the same sender's own operation. |

Identity rules:

1. The store computes `fingerprint` = SHA-256 over every sender-set field (all fields
   except `acceptedAt`). A duplicate `operationId` with the same fingerprint returns the
   existing receipt. It is never a second delivery.
2. A duplicate `operationId` with a different fingerprint becomes the terminal
   `identity-conflict` for the new attempt. The original is untouched. Tombstones keep
   `operationId`, `fingerprint` and the terminal state, so both rules still hold after
   GC.
3. **Retry horizon.** Senders stop retrying an `operationId` 20 h after `createdAt`. The
   store refuses, before admission, any envelope whose `createdAt` is more than 20 h
   older than the store clock (1 h skew allowance). The refusal is `expired`, and the
   sender shows `expired-unsent`. It also refuses, before admission, any `createdAt`
   more than 1 h ahead of the store clock (`clock-skew`; the sender keeps custody and
   shows the reason). Tombstones live 24 h after the terminal state. Because
   `createdAt` ≤ first `acceptedAt` + 1 h, the last admissible retry is at most 22 h
   after first acceptance, so a late retry can never pass dedup after its tombstone is
   gone.
4. Agent input can never approve trust, permissions or questions. An `answer` envelope
   is valid only with `authenticatedOrigin.kind = person` (see §6).
5. A person's submit in the runtime's own UI bumps `ownerRevision`. Controls carrying an
   older `expectedOwnerRevision` fail stale.

## 3. Receipt state machine

Progress states only move forward. Each transition and its outbox row commit in one
SQLite transaction. `reconciling` is a status flag on top of the last proven progress
state, not a reset of it.

```
queued -> provider-admitted -> runtime-ingested -> applied -> processed
   (any progress state) + reconciling flag while the next effect is unknown
cancel-requested -> cancelled | already-completed | cancel-unknown (reconciling)
terminal before dispatch only: expired | superseded
terminal anywhere: target-ended (with last proven progress kept)
terminal at intake only: identity-conflict
```

`queued` has a durable `dispatchIntent` sub-state, committed before the adapter call.
Once `dispatchIntent` is set, `expired` and `superseded` are no longer allowed, unless
the keeper journal proves no effect and clears it (§7 item 3). An operation that might
have reached the runtime never shows a terminal that hides that.

| State | Meaning | Evidence required |
|---|---|---|
| `queued` | Durable custody in the store. | Committed row with body. |
| `provider-admitted` | The runtime API accepted the call. | An API return value (for example the Copilot message ID [R2]). This is not consumption. |
| `runtime-ingested` | The runtime recorded the input. | A runtime event correlated by ID: Copilot `user.message` [R2], Codex accepted `turnId` with `clientUserMessageId` [R10], Claude SDK user-message echo (Q). |
| `applied` | The input reached the model at a boundary. | An adapter-declared boundary event. Unsupported runtimes never reach this state, and their receipt says so. |
| `processed` | The turn that consumed it ended. | Turn-end event naming that turn. |
| `reconciling` | Effect unknown, for example after a crash between dispatch intent and event. | Set on any gap. Cleared only by `QueryOutcome` or `Subscribe` evidence. |
| `cancel-requested` | A cancel control is accepted. | Committed control row. |
| `cancelled` / `already-completed` | Cancel won or lost the race. | Correlated evidence for the expected turn: an aborted end for `cancelled`, or that turn's normal end before the cancel effect for `already-completed`. Without it: `cancel-unknown`, reconciling. |
| `expired`, `superseded` | Terminal before dispatch intent only. | Store clock or sender supersede. |
| `target-ended` | Terminal. | Runtime ended event or keeper-observed process exit. |
| `identity-conflict` | Terminal for the new attempt at intake. | Fingerprint mismatch. |

Notifications are wake hints. Consumers reconcile with `Subscribe(afterCursor)` and
`QueryOutcome(operationId)`, so a lost notification is never re-sent as a new
operation. Receipts are visible to the sender and the owner, and never to other agents.

## 4. Store: one SQLite file per account domain, 192 MiB

**Location.** `%LOCALAPPDATA%\AgentBridge\inbox\<accountKey>\inbox.db`, one database per
signed-in-account storage domain. Startup refuses OneDrive, network or other synced
paths (`technical: store-path-synced`). There is no file per message, receipt, chunk,
claim or launch. Access is through `Microsoft.Data.Sqlite` only.

**Pragmas.** `journal_mode=WAL`, `synchronous=FULL`, `page_size=4096`,
`auto_vacuum=INCREMENTAL`, `max_page_count=32768` (a hard 128 MiB file cap),
`journal_size_limit=16777216`, and `wal_autocheckpoint=1000`. Bodies are AES-GCM
encrypted BLOBs. The data key is protected with DPAPI CurrentUser, and nonce plus tag
are stored per row.

**Tables (slice a2).**

- `operations`: envelope metadata.
- `bodies`: encrypted payload, deleted at terminal.
- `receipts`: state and cursor.
- `outbox`: notifications.
- `controls`: cancel, steer and answer fences.
- `launches`: launch requests keyed by request ID.
- `keeper_submissions`: keeper journal of `operationId` to native ID (§7).
- `tombstones`: operationId, fingerprint and terminal state, kept for the dedup horizon.
- `budget`: per-component reserved and used bytes.
- `audit`: ring buffer.

**Budget (bytes reserved at admission, worst case).**

| Component | Cap MiB | Notes |
|---|---:|---|
| Payload (`bodies`) | 64 | Inside the DB cap. Per session at most 2 MiB and 128 live operations. Body at most 256 KiB. |
| Metadata and index (`operations`, `receipts`, `tombstones`, `outbox`) | 48 | Inside the DB cap. |
| Recovery and control (`controls`, `launches`, `keeper_submissions`) | 16 | Inside the DB cap. |
| **DB file total** | **128** | `max_page_count` enforces it. |
| WAL | 16 | `journal_size_limit` only truncates after a checkpoint, so it is not the cap. Enforced by the WAL write gate below. |
| SHM | 1 | The wal-index uses 32 KiB per 4096 WAL frames, so about 32 KiB at a 16 MiB WAL. 1 MiB is reserved. |
| Audit export | 8 | A rotated pair of 4 MiB, outside the DB. |
| GC and migration scratch | 32 | Import and schema migration copy in batches of 8 MiB or less through scratch, then delete it. Each WAL transaction from a batch is 2 MiB or less. There is no full-file `VACUUM` or `VACUUM INTO`. |
| **Total** | **185** | Leaves 7 MiB margin under 192 MiB. |

**WAL write gate.** Every writer goes through one per-domain gate: admission, receipt
transitions, outbox, controls, launches, keeper journal, GC, incremental vacuum and
migration. Before `BEGIN IMMEDIATE` a writer reserves its transaction kind's declared
worst-case WAL bytes, and releases them after commit. Each kind has a fixed maximum,
checked by a test: admission 320 KiB (256 KiB body plus metadata), a state transition
with its outbox row 64 KiB, a keeper journal or launch row 16 KiB, a GC, vacuum or
migration step 2 MiB. The gate compares WAL size plus live reservations with three
thresholds:

- from 8 MiB, new custody gets `backpressure: wal` (the sender keeps custody);
- from 10 MiB, maintenance (GC, vacuum, migration) is deferred;
- progress writes (transitions, outbox, controls, keeper journal) may use the 6 MiB
  above that as reserved completion headroom, up to 16 MiB. Beyond it they wait. A
  waiting writer loses nothing: the keeper does not call the runtime before its
  journal row commits, and the adapter cursor is not advanced, so a missed event is
  re-read by `Subscribe(afterCursor)`.

After each commit above 4 MiB the gate runs `wal_checkpoint(TRUNCATE)`. While any
writer waits on the gate, it also retries the checkpoint on a timer, independent of
commits, and wakes waiting writers once headroom returns. Every
transaction is short, and no reader holds a snapshot across awaits. Blocked-reader
test (slice a2): hold a reader snapshot, drive every writer kind, and assert the WAL
never exceeds 16 MiB, custody gets `backpressure: wal`, progress writes wait without
loss, and all complete once the reader releases, with no further commit needed.

**Admission and GC.**

- Admission reserves the envelope's worst-case bytes in each affected component in the
  same transaction as `queued`. If a reservation fails, the sender keeps custody and
  gets a `backpressure` receipt with the component name.
- Accepted unread work is never evicted. Eviction order: optional detail (audit, outbox
  rows already acknowledged), then tombstones older than the dedup horizon (24 h after
  the terminal state, longer than the 22 h admissible retry window of §2 rule 3).
- A body is deleted in the transaction that makes its operation terminal or
  `processed`. The receipt shrinks to a tombstone of 128 bytes or less.
- `PRAGMA incremental_vacuum(N)` runs at idle in steps of 2 MiB or less. Free pages are
  reused, so the file does not grow back after a drain.

Fleet-scale check (slice a2 test, fakes only): 1024 simulated sessions, each sending
and draining, over 7 simulated days on a fake clock. After each simulated day:

- every component is within its cap;
- the total stays at or below 185 MiB;
- the DB file stays within ±10% of day 1 once drained;
- zero rows remain for drained operations except tombstones inside the horizon.

This runs in CI with fake runtimes, never against a live bridge.

## 5. Adapter interface

One adapter per runtime implements:

```
Negotiate()            -> Capabilities, runtimeEpoch, Snapshot
Send(envelope)         -> Admitted(nativeId?) | Refused(reason) | Unsupported(capability)
Steer(envelope)        -> same; requires expectedTurnId
Cancel(controlId, runtimeEpoch, expectedTurnId, expectedOwnerRevision, scope)
                       -> Cancelled | AlreadyCompleted | CancelUnknown | Stale | Unsupported
Answer(questionId, envelope) -> Answered | Stale(questionId gone) | Unsupported
Subscribe(afterCursor) -> stream of RuntimeEvent (state, ingest, boundary, turn end, question)
QueryOutcome(operationId) -> Evidence(state) | Unknown | Unsupported
Quiesce() / Resume(runtimeEpoch)
```

`Capabilities` declares each item below as `supported`, `qualified(reason)` or
`unsupported`: verbs and schedules, safe points, max input bytes (including envelope
overhead), source attribution, keyed idempotence, durable ingestion query, applied
receipt, effect-time fencing, cancel scope, concurrent owner input, resume cursor,
crash domain, question answering and state events. The core routes on these
declarations only. If an operation needs an unsupported item, it gets
`unsupported:<item>` and stays in custody until it expires or is cancelled. No adapter
may type, paste, read a screen or kill a process to fill a gap.

**Fence.** `Cancel` and `Steer` compare `runtimeEpoch`, `expectedTurnId` and
`expectedOwnerRevision` at the latest point our side controls (just before the API
call, under the adapter's per-session lock). §8 states where the runtime itself does
not re-check at the effect.

## 6. Launch mode, state and questions

**Headless by default.** A launch starts the runtime through its API, not a console
prompt. Today
[Launchers.cs:162-173](../../src/AgentBridge.Host.Delivery/Launch/Launchers.cs) starts
Copilot in a console with `-i <prompt>`, and Claude and Codex with `--`
([Launchers.cs:52](../../src/AgentBridge.Host.Delivery/Launch/Launchers.cs)).

| Runtime | Headless mode | Evidence |
|---|---|---|
| Copilot CLI | CLI server driven by the SDK client protocol (`session.send`, events), or ACP | D/S [R1, R2, R3 topic:acp] |
| Claude Code | Agent SDK streaming input (`ClaudeSDKClient`) | D [R7]; the CLI stream-JSON process underneath is Q |
| Codex | `codex app-server` over stdio JSON-RPC. The host already starts one at [CodexUsageProbe.cs:164](../../src/AgentBridge.Host.Core/Usage/CodexUsageProbe.cs) | D/S [R9, R10] |

**Session keeper.** Each headless runtime runs under a small per-session keeper
process. The keeper is the adapter's crash domain: it holds the runtime's stdio, its
per-session lock and the last cursor. It talks to the host over the existing local
pipe ([local-pipe.md](local-pipe.md)). A host update replaces the host, not keepers. A
keeper is replaced only when its session is idle, and replacing it bumps
`runtimeEpoch`.

**Console is for debugging only.** A launch flag `--debug-console` keeps today's
console launch for a person to watch. The bridge still never types into it or reads
it. The app offers an optional read-only live view and transcript, rendered from
`Subscribe` events.

**State comes from runtime events only.** No screen reading.

| State | Copilot | Claude | Codex |
|---|---|---|---|
| busy / turn start | turn and assistant events [R2] (Q exact names) | streaming messages after a send [R7] | `turn/started` [R9] |
| idle / turn end | live `session.idle`, which is ephemeral; after a reconnect `unknown` until fresh evidence (§8) [R2, R3] | `ResultMessage` [R7] | `turn/completed` [R9] |
| waiting on question or approval | SDK permission and user-input request callbacks (Q) | `can_use_tool` callback [R7] (Q for AskUserQuestion) | server approval requests [R9] (Q names) |
| compacting | compaction events (Q) | `PreCompact` hook [R5] | compact turns are rejected by `turn/steer` [R10] |
| ended | keeper-observed process exit. A client disconnect is only `unknown` [R2] | `SessionEnd` hook or keeper-observed exit [R5] | keeper-observed exit; a thread close alone is `unknown` [R9] |

A state the adapter cannot observe is published as `unknown`, never inferred as idle.

**Questions and approvals in the app.** A runtime question or approval request becomes
a `question` record with the runtime's `questionId`, shown in the app. Only an
authenticated person on the owner account may answer (an `answer` envelope with
`expectedTurnId` and the `questionId`). The adapter answers through the runtime API
callback for that exact `questionId`. An answer for a question that has closed fails
`Stale` and is never replayed onto a later question. Ordinary mail that arrives while a
question is open stays in custody and is never delivered as an answer.

## 7. Host update or restart mid-send and mid-launch

**Scenario.** The host updates or restarts while operations or launches are in flight.

**Design.**

1. **Sender custody.** Each sender client (app, PWA, agent MCP shim, peer host) keeps
   an outbox row until it sees a receipt of `queued` or later. A retry always reuses
   the same `operationId` and the same launch `requestId`.
2. **Quiesce.** The host moves Running → Quiescing → Stopped, the fix for ENG260 F14
   ([PlannedStops.cs](../../src/AgentBridge.Host/PlannedStops.cs),
   [HostUpdates.cs](../../src/AgentBridge.Host/HostUpdates.cs)). While Quiescing it
   accepts no new custody. It answers new and retried calls with
   `pending: host-updating` and `retryAfter` (a truthful, non-terminal status), lets
   in-flight transactions commit, and stops.
3. **Keepers stay, and they dedup.** Keepers keep their runtimes. A keeper commits
   `submitting(operationId)` to its `keeper_submissions` table (same domain DB, in the
   recovery budget) before the runtime call, then the result: `admitted(nativeId)`, or
   `not-submitted(reason)` only for a proven no-effect outcome. Proven means the call
   never left the keeper (pipe write failed before any byte), or the runtime returned a
   refusal the adapter declares as no-effect in `Capabilities` (`no-effect refusals`,
   Q until the conformance fixture proves each one). A `not-submitted` row clears
   `dispatchIntent` back to plain `queued`, so a same-ID retry may submit again under
   the same row (attempt counter bumped), and `expired` or `superseded` become legal
   again. A row left `submitting` (crash, timeout, transport error after a write) or
   `admitted` refuses a second submit and goes to `reconciling`. This closes the gap
   where the host committed `dispatchIntent` but crashed before recording
   `provider-admitted`.
4. **Reattach.** The new host opens the store and re-arms every non-terminal row, so no
   drainer is left idle. It asks each keeper `Negotiate()` with the stored
   `runtimeEpoch`. Before any new send it reconciles every row with `dispatchIntent`,
   `provider-admitted` or `reconciling`: keeper journal first, then `QueryOutcome`.
   Same-ID retries arriving now dedupe against the store (§2 rule 1).
5. **Launches.** A launch `requestId` is a `launches` row. The host commits `starting`
   with a fresh keeper nonce before creating the keeper process. Registration is a
   compare-and-swap in one store transaction: it succeeds only if the row is
   `starting`, unregistered and still holds that keeper's nonce. The host commits it
   before acknowledging, and a keeper starts the runtime only after that
   acknowledgment. On reattach, a registered `starting` row adopts its keeper. A row
   still unregistered 30 s after reattach is re-armed: one transaction replaces the
   nonce (invalidating the old one), and only then is a new keeper spawned under the
   same `requestId`. A late registration from the old keeper fails the compare-and-swap
   and that keeper exits without starting a runtime, so at most one runtime starts. A
   retry with the same ID returns the row's state.

**Maximum window (target, not a measurement).** At most 120 target seconds from the
start of Quiescing until queued work is *eligible and dispatched* to its runtime:

- at most 15 s to quiesce;
- at most 75 s for the update and the new host process;
- at most 30 s to reattach, reconcile and dispatch.

Consumption depends on the target's turn (a busy session takes `next-turn` work only at
its boundary), so it is not inside this bound. After 120 s the status becomes
`pending: host-updating-overdue`, still non-terminal. The sender keeps custody and
never re-sends under a new ID.

**Exactly once, stated precisely.**

- Custody is exactly once by `operationId`.
- Runtime submission is at most once per `operationId` for any attempt that might
  have had an effect, by the keeper journal. Only attempts proven no-effect (item 3)
  are retried under the same ID.
- If a keeper or runtime crashes between `submitting` and an ingest event, the row is
  `reconciling` until `QueryOutcome` finds the ID (Copilot `user.message` [R2], Codex
  `clientUserMessageId` [R10]) or the runtime proves absence. If absence can't be
  proven, the row stays `reconciling`, visible to the sender. Delivery is never
  guessed.

**Test (slice e).** Fake host plus fake keeper plus fake runtime, run in CI:

- Kill the host at each commit gap: after `queued`, after `dispatchIntent` before the
  keeper call, after the keeper's `submitting`, and after `provider-admitted`.
- Kill the host during a launch, before and after keeper registration, and delay the
  original keeper's registration past the 30 s re-arm.
- Retry the same IDs while it is Quiescing.
- Restart the host.
- Assert, per ID: one possibly effectful runtime submission (proven no-effect attempts
  excluded), exactly one correlated runtime ingestion
  (`runtime-ingested` matched by ID, not a submit count) after reattach, and the
  sender's receipt converging to `runtime-ingested` or later for that same ID. Assert
  one launch per request ID (the late original keeper is refused),
  `pending: host-updating` seen by the sender, and dispatch within the window on a
  fake clock.
- A fake runtime that admits and then drops the message must leave the row
  `reconciling`, never delivered. Also kill the keeper mid-submit and assert
  `reconciling`, not success. A proven no-effect refusal followed by a same-ID retry
  must submit once more and ingest once.

## 8. Guarantees with today's hooks

Host-side mechanisms only: custody, IDs, dedup at our ingestion boundary, idle and turn
detection from events, and our-side fencing. None depends on a new vendor hook. Where
today's hooks cannot prove an outcome, the receipt says `reconciling` or
`cancel-unknown`. A missing event is never read as success or as a specific failure.

**Copilot CLI**

- *Urgent steer:* `send({mode:"immediate"})` injects before the next LLM request. If the
  turn ends first, it falls back to queued [R1 L35-68].
  - Best achievable: send at the boundary and record `applied` only when an event shows
    it.
  - Residual: the fallback is silent. Detection: with no correlated in-turn event the
    receipt stays `provider-admitted` with `boundary: unknown`. It never claims
    `next-turn` or `applied`.
- *Next turn:* `mode:"enqueue"` waits for the turn and for background agents
  [R1 L262-275]. Send returns a message ID on admission, not consumption [R2].
- *Dedup:* no durable keyed idempotence was established for `clientTurnId` [R2].
  - Best achievable: our store dedups, and the keeper submits at most once.
  - Residual: a keeper crash mid-send leaves the row `reconciling`, settled by
    `user.message` correlation.
- *Cancel:* `abort()` carries only the sessionId and resolves on acknowledgment [R2].
  - Best achievable: our fence under the keeper lock, plus requiring a matching
    aborted idle for that turn.
  - Residual: a delayed abort can hit a later turn, and today's events may not prove
    which turn it stopped. Detection: `cancelled` or `already-completed` only with
    correlated turn evidence; otherwise `cancel-unknown` plus an audit flag.
    `preToolUse` timeouts are not a fence [R3].
- *State:* `session.idle` is ephemeral: it is not written to the session log and
  cannot be recovered through `getMessages` [R2]. Replaying the timeline therefore
  never establishes idle. After a reconnect the adapter publishes `unknown` until fresh
  evidence arrives: a new live idle or turn event, or a qualified current-state query
  (Q; none is established today).

**Claude Code**

- *Steer:* `SendMessage` reaches a busy session between tool calls and starts a turn
  when idle [R4]. No full acknowledgment schema exists, so we report at most
  `provider-admitted` from it.
- *Headless:* the SDK keeper owns input. One complete message per send; never split
  [R7].
- *Hook context:* text over 10,000 characters spills to a file with a 2,000-character
  preview [R5], so hooks are not a whole-message path. Bodies above the negotiated
  limit get `unsupported:max-input`.
- *MCP channel:* next turn only, and can be dropped [R6]. Wake hint only.
- *Cancel:* `interrupt()` has no expected turn [R7].
  - Best achievable: our fence, then drain to `ResultMessage` and check the turn.
  - Residual: a race with a new owner turn. Detection: `already-completed` only when
    the expected turn's `ResultMessage` precedes the interrupt; otherwise
    `cancel-unknown`.
- *Owner composer keys* belong to the person [R8]. They are never used.

**Codex**

- *Steer:* `turn/steer(threadId, input, expectedTurnId, clientUserMessageId)` is checked
  atomically in core, and compact and review turns are rejected [R9, R10]. This is the
  only runtime with an effect-time steer fence.
- *Start:* `turn/start` is start-or-steer [R10], so normal mail can steer a turn the
  person just started.
  - Best achievable: the keeper is the sole input owner in headless mode.
  - Residual for a shared TUI: a returned `turnId` that is not a new turn is reported
    as `steered-into-turn`. If that can't be told apart, the receipt is `reconciling`.
- *Cancel:* `turn/interrupt` validates, then sends an untargeted `Op::Interrupt`
  [R11], so it is not compare-and-swap at the effect (B282-04).
  - Best achievable: our fence plus an exact interrupted terminal for that `turnId`.
  - Residual: a narrow race. Detection: `cancelled` needs that turn's interrupted
    terminal, `already-completed` needs its normal completion first, and anything
    else is `cancel-unknown`. Never send an empty `turnId`.
- *Transport:* stdio only. WebSocket is experimental [R9].

## 9. What this removes

| Problem | Removed? | Residual risk |
|---|---|---|
| [#6307](https://github.com/danswett/agent-bridge/issues/6307) lane bodies typed into the console | Yes, once each runtime's typing path is retired (slices r-c, r-l) | None for headless sessions. Debug-console sessions get no typed delivery at all. |
| [#6335](https://github.com/danswett/agent-bridge/issues/6335) doorbell guard and liveness | Yes. The doorbell is replaced by API wake (slice r-l) | None from the console. A runtime outage is reported as `unknown`. |
| Empty-box or queued misreport ([v1-input-observation.md](v1-input-observation.md): queued source UNKNOWN) | Yes. Queued comes from receipts, not screens | A runtime without an ingest event never shows `runtime-ingested`, and says so. |
| Half-typed messages (`InjectionStatus.Interrupted`, [Contracts.cs:3-12](../../src/AgentBridge.Host.Delivery/Contracts.cs)) | Yes. Whole bodies go through the API | None from keys. Claude hook spill is avoided by the limit. |
| Stuck or occupied boxes ("clear the input box at the machine", [SessionSource.cs:1529](../../src/AgentBridge.Host.Core/SessionSource.cs)) | Yes. The bridge never writes the composer | A person's own draft in a debug console is theirs. |
| Exact-turn cancel races | Narrowed, not removed | Copilot, Claude and Codex all lack effect-time cancel CAS (§8). Detected and reported. |

## 10. Slice plan

Every slice is at most 460 WHOLE lines, red-first against fake runtimes, and owns
disjoint files so slices can run in parallel once their dependency lands. New code goes
in `src/AgentBridge.Inbox/` and `tests/AgentBridge.Inbox.Tests/`. Only a1 edits the
solution and csproj files. Later slices add files inside their own folder.

| Slice | Owns | Depends on | Red test first |
|---|---|---|---|
| a1 contract | `Inbox/Contract/*`, csproj, sln, `Inbox.Tests/Contract/*` | none | Reference model: state machine, identity-conflict, fence staleness |
| a2 store | `Inbox/Store/*`, `Inbox.Tests/Store/*` | a1 | Budget caps, WAL gate blocked-reader test, crash-atomic transitions, 1024-session 7-day flat-disk test |
| b Copilot | `Inbox/Adapters/Copilot/*`, its tests | a1 | Fake CLI server: immediate fallback stays boundary-unknown, uncorrelated abort is cancel-unknown, `user.message` reconcile |
| c Claude | `Inbox/Adapters/Claude/*`, its tests | a1 | Fake stream-JSON SDK: interrupt drain, 10,000-character limit to unsupported, SendMessage admitted-only |
| d Codex | `Inbox/Adapters/Codex/*`, its tests | a1 | Fake app-server: steer expectedTurnId, compact rejected, interrupt race |
| e custody and restart | `Inbox/Host/*`, its tests | a2 | Fake-host restart test (§7) |
| f headless launch and keeper | `Inbox/Keeper/*`, `Launch/HeadlessLaunch.cs` | e, plus one of b/c/d | Launch once per requestId across a crash at either side of keeper registration and a late registration after re-arm; keeper journal refuses a second uncertain submit and allows a same-ID retry after proven no-effect |
| g app questions and live view | `Inbox/Questions/*`, app view files | e | Answer bound to the envelope's questionId, owner-only, stale refused |
| h state from events | `Inbox/State/*`, one line in `SessionSource` | b, c, d | `unknown` never published as idle; client disconnect is not `ended` |
| r-* console retirement | see [console-input-retirement.md](console-input-retirement.md) | listed there (shared files run in order) | Each route returns `unsupported`, never keys |

Migration follows #6432's order A–F. E converges one provider at a time and never
dual-delivers: an operation is owned either by the new inbox or by the legacy lane,
recorded in its row.

## References

- R1: Copilot SDK steering and queueing, [L35-68](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/docs/features/steering-and-queueing.md#L35-L68), [L262-275](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/docs/features/steering-and-queueing.md#L262-L275)
- R2: Copilot SDK [session.ts L1047-1110](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/session.ts#L1047-L1110), [L3478-3503](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/session.ts#L3478-L3503), [client.ts L865-883](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/client.ts#L865-L883), [streaming-events.md L603-610](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/docs/features/streaming-events.md#L603-L610)
- R3: [Copilot CLI command reference](https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-command-reference). The hooks and ACP topics are from CLI 1.0.123 built-in documentation.
- R4: [Claude cross-session messaging](https://code.claude.com/docs/en/cross-session-messaging#message-delivery)
- R5: [Claude hooks](https://code.claude.com/docs/en/hooks#posttoolbatch), [context spill](https://code.claude.com/docs/en/hooks#add-context-for-claude)
- R6: [Claude channels](https://code.claude.com/docs/en/channels-reference#notification-format)
- R7: [Claude Agent SDK client](https://code.claude.com/docs/en/agent-sdk/python#claudesdkclient), [interrupts](https://code.claude.com/docs/en/agent-sdk/python#example---using-interrupts)
- R8: [Claude interactive controls](https://code.claude.com/docs/en/interactive-mode#general-controls)
- R9: [Codex app-server](https://learn.chatgpt.com/docs/app-server)
- R10: Codex [turn.rs L181-205](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server-protocol/src/protocol/v2/turn.rs#L181-L205), [turn_processor.rs L805-825](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L805-L825), [L1298-1433](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L1298-L1433)
- R11: Codex [interrupt L1693-1781](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L1693-L1781), [handlers.rs L848-861](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/core/src/session/handlers.rs#L848-L861)
