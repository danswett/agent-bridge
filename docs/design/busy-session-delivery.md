# Busy-session delivery: D0 design

Part of #3574 (https://github.com/danswett/agent-bridge/issues/3574).
Part of #5062 (https://github.com/danswett/agent-bridge/issues/5062).

**Status, Dec 5, 2026 PT:** D0 was documentation only; Chief now authorized
the separately scoped, inert C1 readiness selector described below.
Q1 accepts queue-by-default and the safe-point/inbox/capped-exception rule.
The 120-second, 15-minute and three-batch figures remain OPEN proposals.
**Dec 2026 (#6154):** Q5 is CLOSED below. Busy Copilot delivery of agent messages is wired behind
`agentMessaging.copilotBusyQueue` (default off; see [host-config.md](../host-config.md)): normal = text, 300 ms,
Ctrl+Q; urgent (lane priority `urgent` only, still behind the person-issued agent-priority grant and its 3/hour cap) =
Enter at most once per session per 60 s, else Ctrl+Q; idle (status and screen both idle) = Enter. The key is chosen
after the paste and only an Enter actually sent spends the steer. An interrupted Ctrl+Q send stays `Unconfirmed` and is
never resumed with Enter. Doorbell rings must use the same `QueueSubmitPolicy.Choose` and steer budget. Other agents are unchanged.
**Dec 11, 2026 (#6805):** the person's own normal message (owner lane, `mode: "queue"`) to a working Copilot is
always sent with Ctrl+Q at once, with or without the setting; the setting still governs agent messages.
The [current delivery contract](../message-delivery.md) remains the implementation reference;
normative changes must accompany a separately authorized activating PR.

## Scope and baseline

[3574](https://github.com/danswett/agent-bridge/issues/3574) requires an authorized
ordinary relay offer to be accepted and queued rather than refused solely because
the session is busy. Durable `Queued` is not `Delivered`; idle, trust and replay
fences remain. Its historical `RequireIdle` line numbers are not current-source proof.
The separate [same-host offline issue](https://github.com/danswett/agent-bridge/issues/3573)
is not part of this cut. No new issue or completion claim is needed.

The R21 symptom is different: accepted messages remain awaiting a safe point for
many minutes while the console reports `idle=false`, `footer=turn`.
The [never-full queue work](https://github.com/danswett/agent-bridge/issues/4877)
does not by itself supply a safe-point signal or bounded consumption.

**Q1 reconciliation:** delivery to a working session requires an authoritative safe
point, an exact provider inbox, or Engineering's explicitly capped working-intake
exception. That exception never permits forced input, typing over a draft or
answering a protected prompt. It supersedes "normal never steers" only to that extent.
An empty composer, tool completion, output silence or background count alone is
not authoritative permission. Preserve the separately ruled cap; do not infer a
new allowance from existing urgent or six-handoffs/minute limits. Runtime binding
must identify its exact cap/configuration and producer; D0 invents neither.

## Source evidence

Snapshot: [fresh-main bc1d79b8576527629e79af94fb40be2fedf2b41d](https://github.com/danswett/agent-bridge/commit/bc1d79b8576527629e79af94fb40be2fedf2b41d).
The original source-only review preceded the batching integration in this snapshot.

| Seam | Current evidence |
|---|---|
| [SubmitGuard](../../src/AgentBridge.Host.Delivery/SubmitGuard.cs) | Emits the coarse busy deferral; generic generating turns are not idle. The anchored background-only exception is narrower. |
| [LaneScreens](../../src/AgentBridge.Host/Lite/LaneScreens.cs) | Reads the actual console; stale or unreadable tri-state evidence never means empty/idle. |
| [DispatchPump](../../src/AgentBridge.Host/DeliveryDispatchPump.cs) | Already wakes/retries one flight per target, capped at two seconds; it does not wait for background shell exit. Unconfirmed handoffs latch the target. |
| [Dispatch](../../src/AgentBridge.Host/DeliveryLaneScheduler.Dispatch.cs) | Initial and pre-handoff selection use idle/empty policy. Every member reserves before keys; after reservation ReplyService owns the fresh composer/Enter fence. |
| [ReplyService](../../src/AgentBridge.Host.Delivery/ReplyService.cs) and [handoff](../../src/AgentBridge.Host.Delivery/ReplyService.Handoff.cs) | Separate paste/submit fences; the recorded prompt must exactly equal the full typed (collapsed) framed text. Confirmation still times out after 60 seconds. Late observation logs, not settlement. |
| [InputObservation](../../src/AgentBridge.Host/InputObservation.cs) | Pure projection, not an input-ownership or pause producer. |
| [QueueSubmitPolicy](../../src/AgentBridge.Host.Delivery/QueueSubmitPolicy.cs) | Unknown/unsupported native capability is not verified by a footer or this design. |

Copilot deliberately stays Working after requested tools; a tool-result gap is not
a pause lease. A completed foreground turn may be idle with background work alive.
Claude is still on the legacy busy-queue path in this snapshot. Enqueue evidence
is acceptance; its later own user prompt is consumption. Do not transplant legacy
grouped/repeated Enter into shared lanes. [Shared multi-adapter lanes](https://github.com/danswett/agent-bridge/pull/5301)
are an integration dependency, not assumed released by this document.
Legacy Claude can refuse followers with `queueHeld`/`statusFull`; the desired
queue-by-default coverage is a gap L1b must close, not current shared-lane behavior.

## Intake contract: provider ruling, inactive C1 readiness

The [Chief's Dec 5 ruling](https://github.com/danswett/agent-bridge/issues/3574#issuecomment-7447256250)
identifies Copilot CLI 1.0.121's mid-turn Enter inbox, not tool completion or
background counts, as the provider intake. It permits a C1-only split before
activation. Other providers remain outside that exception.

`WorkingIntakeSelector` is internal, unwired and default-disabled. It classifies
fresh, stable, process-bound Working observations using the existing safe main-box
reader; background agents/shells do not veto readiness. Unknown protection,
parked/typing state, provider version, identity, stale/future reads and unsafe
composers yield closed reasons with no screen/message text. A candidate retains
only the target session, process incarnation and exact provider version.
It is **not** an intake intent, authority grant, reservation, submit plan or receipt.
No production caller uses it, including when `laneDelivery` is enabled.

Activation must supply the trusted observation source, current account/settings/kill
and sender fences, the host-created non-wire intent, and fresh revalidation before
reservation, paste and Enter. It must enforce one steering submit/session/60 seconds
and same-sender batches under 4096 characters without truncation. C1 does not spend
that budget or claim bounded queue wait. All nonempty composers, including an own
partial, still wait here: the independently verified own-prefix producer belongs
to the excluded recovery transaction, not a caller-supplied ownership flag.
Consumption must be proved by the provider transcript/events; composer clearing
and timeline echo alone remain accepted-unconfirmed, never Delivered or replay permission.

Separate eligibility, safe intake, provider consumption and confirmed delivery.
Keep existing idle/background paths and normal/fyi priority unchanged.
A new optional host-only intake selector defaults absent/inert, even if lane delivery
is enabled. Both initial selection and final fences must validate the complete
intent and its current producer proof, not merely compare the Enter key.
Never pass `urgent=true` for normal/fyi, mint a grant or change `Header.Priority`.
Any request member is non-wire, host-created and excluded from JSON serialization.
The capped exception's authority is a host-created intent granted only under
Engineering's ruled cap/configuration and current shared settings/kill snapshot.
If that binding is absent, the exception is inactive. Empty composer, identity
and ordinary sender authority are necessary but do not themselves create the intent.

Require exact live session/PID/start/account binding, current admitted authority,
settings and kill epoch, a fresh complete recognized safe composer, and the approved
safe-point/inbox/capped-exception proof. Copilot needs sufficient mode evidence
(at least 80 columns); Claude needs its strict composer, not a guessed prompt.
Recheck every member before reservation, paste and submit. Paste and Enter are
separate effects; after paste, prove the full reserved composer and current mode.

Exclusions always win: own/delegate question, permission/folder/owner trust,
unknown/resumed dialog, shell/vim-normal/slash/bang input, draft or observed typing,
ambiguous/stale/unreadable screen, unknown authority/incarnation, stop/kill or latch.
Hook spools and printed waiting text do not grant input authority. Screen checks
alone cannot atomically exclude a person appearing in the read-to-key gap.
No Ctrl+C, Escape, stop/cancel, forced submit or composer clearing is introduced.
A possible paste/submit becomes `Unconfirmed`, never a claim of "nothing typed".

## Q5 CLOSED: exact receipt and proof-specific latch settlement

**Answer (#6154):** for lane delivery, confirmation is only the matching transcript `user.message`, which for a Ctrl+Q
send must carry `delivery: "queued"`, within the lane's fixed 60-second window; a screen hint or successful keys never confirm. The
`session.reply` working-session mode ([host-replies.md](../host-replies.md), #2468) is not implemented by this. Without
it the outcome stays `Unconfirmed` with the existing latch and no replay. No provider receipt, `AwaitingConsumption`,
15-minute deadline or late text-match release is adopted; the proposals below are history only.

The 60-second confirmation timeout followed by a host-run target latch can freeze
later messages even if a long-running tool eventually consumes the first steer.
Copilot may join pending host and foreign steers into one prompt. A whole raw
prompt match then fails; contains/prefix/flattened matching must not replace it.

**Preferred proposal:** a qualified provider inbox/receipt binds the original
request UUIDs, exact framed batch, authenticated principal, target incarnation,
generation and pre-handoff transcript boundary. Acceptance and consumption are
separate durable facts. A provider producer must prove these bindings; no such
production producer is claimed here. Successful keys or a screen hint cannot
create a non-latching `AwaitingConsumption` success-shaped state.

**Candidate receipt policy, pending ruling:** only an exact bound intake receipt
may enter `AwaitingConsumption`. A proposed absolute 15-minute consumption deadline
does not refresh on a turn/reoffer/retry. At the bound, retain the payload and
report `consumptionUnconfirmed`, not Delivered, expiry or permission to resend.
Without that receipt retain today's `Unconfirmed` and no-replay behavior.

**Candidate late settlement, pending separate ruling:** a read-only, untaken,
exact raw own-main prompt after the bound boundary may prove consumption of every
reserved member. Bind it to the original reservation, full framing, account and
incarnation; identical text typed later by a person is not sufficient attribution.
The typed frame's request/sender markers bind the expected text, but copying those
markers cannot prove provider-origin consumption. Q5 must supply independently
verified request-bound provenance/claim evidence; text equality alone cannot release.
Flush each member's consumed outcome before releasing only that handoff's target
latch. Permit NEW queued UUIDs only if no other possible handoff remains unresolved.
Never submit the old UUID again. Joined/foreign/changed/truncated prompts or a
failed/ambiguous journal write preserve uncertainty and the latch.

Host restart resets an in-memory run latch, not the old journal outcome or proof
of non-delivery. Historical handed-off UUIDs remain inert and never auto-replay.
Do not restart a host as a workaround. Engineering must bind the producer,
durable proof/claim store, concurrency and restart settlement semantics before C2.

## Proposed bound, fairness, batching and privacy

**OPEN bound:** 120 seconds to handoff-or-visible-blocker, not unconditional delivery.
`Header.At` measures host-queue age only: `DeliveryLaneScheduler.Enqueue` overwrites
it with target-host time before journaling, excluding prepare/send age.
The end-to-end bound needs a separate immutable proposed `PreparedAt`, captured at
original preparation and durably bound to the request UUID, authenticated sender/account
and target incarnation before acceptance. Preserve it across enqueue, reoffer, retry
and recovery; never derive it from the overwritten `Header.At`.
Runtime binding must identify trusted preparation/clock evidence; no current field
or approved timestamp producer is claimed here. Use proven prepare/send age plus
monotonic elapsed time in-run, and original preparation age on recovery. Old recovered
offers may be immediately overdue, labelled recovery-aged rather than live attempts.
A missing preparation timestamp or unprovable/backwards clock gives
`waitClockUnproven`, never a fresh budget or a host-queue-age fallback.
This differs from the existing continuous-draft timer and Claude consumption watch.

At the bound retain the payload/UUID and expose nonterminal `Queued` plus
`queueWaitExceeded` and a closed blocker: `protectedInput`, `composerNotEmpty`,
`screenUnreadable`, `authorityUnproven`, `handoffRateHeld`, `ownerPrecedence`,
`handoffUnconfirmed` or `providerBusyNoIntake`. The latter maps to legacy `busy`
for older clients only through an approved additive wire/vector contract.
Status must remain observable while a confirmation flight blocks; do not recursively
enqueue the diagnostic or require sender polling/resend. Only never-handed-off
work is eligible for later retry, and it too waits while the target's run latch
persists. A run ending resets only that in-memory latch, not old uncertainty or
replay authority; Q5 remains the proposed in-run proof-specific release.

**OPEN fairness:** after three durably reserved granted-agent urgent batches,
serve the oldest eligible normal/fyi agent prefix. Preserve owner/system precedence,
FIFO, grants and handoff caps; infinite owner traffic is not bounded.
Charge per target/batch, conservatively on uncertain reservations, not per key/member.
Normal service resets the episode; recovery must preserve authenticated budget
history, never reset it to create more urgent overtaking. Unknown budget is exhausted.
A blocked target must not monopolize the shared typing slot; no second pump/watcher.

Reuse same-principal FIFO-prefix batching and the 16 KiB framed UTF-8 burst budget,
plus actual full-composer sizing. Preserve UUID/sender/time/sequence and every
member's authorization; flush all reservations before any key. Never truncate,
promote recovered attribution, bypass a too-large composer or inject behind an
unresolved possible handoff. One agent-containing batch spends one target slot.
Log opaque IDs, closed reasons/categories and bounded counts/ages only, at most
once/target/minute plus one deadline transition. Never message/draft/transcript,
raw screen/footer, command, key or credential content.

## Placement and staged ownership

Runs in the existing admitted target host/pump, never a named fleet machine.
State remains the existing protected host payload store and metadata journal.
When that node leaves, local acceptance is not fleet-wide durability: no guessed
migration/replay is allowed. [5062](https://github.com/danswett/agent-bridge/issues/5062)
owns relay custody/host acknowledgement; its unwired foundations are not production
recovery proof. A returning host rechecks account, incarnation and authority.
No new long-running component or machine-local coordination file is introduced.

The one-time ownership review covered [3454](https://github.com/danswett/agent-bridge/pull/3454),
[3973](https://github.com/danswett/agent-bridge/pull/3973),
[5016](https://github.com/danswett/agent-bridge/pull/5016),
[5301](https://github.com/danswett/agent-bridge/pull/5301) and
[5406](https://github.com/danswett/agent-bridge/pull/5406).
This base includes 5016; the earlier open-head snapshot is not current custody proof.
LiteReplyGate remains read-only. D0 owns only this new document; later writer windows
must release overlapping guard/dispatch/reply/composer/attribution files explicitly.

Remaining cuts, OPEN for their own binding after the inert C1 selector:
C2 receipt/late settlement (380), W1a host wait projection (300), W1b wire/vectors/clients
(340), F1 journal fairness (370), L1a Claude readiness (230), L1b shared intake (350),
A1 default-off activation plus normative docs (300), P1 qualification reconciliation (130).
These are unmeasured estimates, not permission for a combined PR or a new provider adapter.
C2 needs Q5; Claude needs shared-lane integration; F1 needs the journal/index owner.
A1 needs all accepted proofs, the separately ruled working-intake cap and an explicit
settings owner. Normative policy changes land in the SAME activating PR.

## Fake-only RED-first acceptance plan for later runtime cuts

1. Busy ordinary offer accepts durable Queued, never busy-refused or falsely Delivered;
   absent approved intake it waits for idle, then hands off once with current fences.
2. Reproduce `footer=turn`, `idle=false`, attached shell and two same-principal offers;
   approved proof admits one fitting batch, not one message per turn or shell exit.
3. Missing/revoked proof or cap, draft, questions/trust, stale/narrow/ambiguous composer,
   identity/kill changes before reservation/paste/Enter: zero unauthorized keys.
4. Raw changed/foreign/joined prompts never confirm or promote attribution; uncertain
   paste/submit never replays. Consume after 60001 ms to reproduce the latch.
5. Prove exact late settlement, all-member durable outcomes and only new-UUID release;
   race duplicate settlement/restart/journal failure without loss or double delivery.
6. Fake 119999/120000 ms, reoffer/recovery/clock reversal and blocked confirmation:
   one visible bound, no budget reset/drop. Preparation older than 120 seconds is
   already overdue at first host enqueue even when `Header.At` is fresh; missing
   preparation proof stays clock-unproven. Verify fairness across batches/targets.
7. Claude acceptance versus consumption, composer-sized batches and fixture-secret
   log exclusion. No live session, installed host, stress/soak, trace or dump.

D0 ran documentation checks only. C1 adds fake-only readiness tests, not native
qualification or runtime delivery proof. Later sensitive guards require focused GREEN
and individual mutations on approved disposable hosts before activation.
