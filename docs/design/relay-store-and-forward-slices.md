# Relay store-and-forward: remaining slices

Companion to the [canonical custody design](relay-store-and-forward.md), originally
landed in [5065](https://github.com/danswett/agent-bridge/pull/5065), for
[the owner requirement](https://github.com/danswett/agent-bridge/issues/5062).
This is a gap and sequencing plan, not another wire/crypto specification, ownership
transfer, activation approval or claim that the parent issue is complete.

Evidence snapshot: December 5, 2026, 00:32 PT; inspected main
[73e08f0b](https://github.com/danswett/agent-bridge/commit/73e08f0b10b58547a6dc96eaf06921fe1f88bcc4).
The named PR states, not their historical body instructions, determine what landed.
[4880](https://github.com/danswett/agent-bridge/pull/4880),
[4882](https://github.com/danswett/agent-bridge/pull/4882) and
[4885](https://github.com/danswett/agent-bridge/pull/4885) are **DONE**.
Do not rebuild their protected payload, restart/FIFO recovery or batch-drain chain.
That does not prove relay-to-host wiring or release remaining runtime/policy holds.

## Done-when reconciliation

| Issue requirement | What the canonical design already specifies | Remaining implementation/proof |
|---|---|---|
| 1. Durable ordered store, request-ID dedup, immediate accept receipt | Custody and placement; Deduplication, ordering and concurrency; commit before `queued`, per-session heads and immutable mailbox/request binding | Authenticated production admission/evidence and sender retention; connect the existing CAS queue, rather than add another queue |
| 2. Forward until the host's durable lane ACK, across disconnect/restart/update | Wire and host lane acknowledgement; subscribed replica reconciles shared storage, host writes payload AND journal before ACK, duplicate reoffers do not type twice | Socket/task lifetime binding, decrypt/admit-to-lane adapter, permission-independent real drain/recovery fences, durable ACK and outcome replay; two-replica/host-reopen integration |
| 3. Request-ID status and roster depth/oldest age | Bounds and visible states; original-sender lookup at account/target-host/request, four delivery states, relay custody separate from host backlog | Durable session outcome transitions, production lookup/sender operation and roster projection; extend [3889](https://github.com/danswett/agent-bridge/pull/3889), not its 150-second memory journal |
| 4. Busy always queued; ended session resolves successor or fails visibly | Custody; wire ACK boundary; Bounds and visible states; busy/offline retain custody, exact-session end is visible, no silent retarget | Actual sender entry-point routing plus admission/drain/recovery eligibility for every supported agent; retain turn-boundary/no-answering fences, authenticated exact-session failure; seat semantics remain OPEN |
| 5. Bound queue/TTL with visible failure, never silent drop | Bounds and visible states; explicit quotas/TTL/receipt retention, failure committed before reporting, late ACK is not proof of no host write | Approved settings wired through production, all fixed failure outcomes, migration/capacity disposition and expired-retention lookup; finite permanent tombstones are not a never-full solution |

## Shipped foundations and gaps

S2's inert `DurableMessageEligibility` now reuses the signed claim, device proof,
body hash and account/trust/kill/target checks, with current live sender and target
incarnations instead of transient launch credentials or an ordinary-send grant.
Missing launch metadata is allowed; supplied credentials and launcher names retain
their format and size validation before the claim is serialized for authentication.
Permission modes are descriptive, including unknown restored modes. The legacy
grant-shaped admission profile retains its contract. S1 remains a prerequisite;
production proof packaging (O1), lane admission/drain/recovery (S7/F1), typed
controls and runtime wiring remain unimplemented by this cut.

[5066](https://github.com/danswett/agent-bridge/pull/5066) supplies `RelayMessageQueue`;
[5099](https://github.com/danswett/agent-bridge/pull/5099) independent capsules;
[5111](https://github.com/danswett/agent-bridge/pull/5111) defaults-off TTL;
[5116](https://github.com/danswett/agent-bridge/pull/5116) signed key records; and
[5127](https://github.com/danswett/agent-bridge/pull/5127) inert quotas/fairness.
Current main also has the pure `DurableMessageAdmission`, `RelayMessageComposer`,
account-wide v2 CAS/quotas and terminal-retention tombstones. Reuse them.
`RelayMessageIngress` is registered, defaults off and **put-only**: it validates
capsule framing and approved hosts, not encrypted sender evidence. Subscribe/ACK
remain unsupported; `RelayMessageHandlers` reconciliation has no production caller.
No production `agentStoreForwardV1` advertisement exists. `RelayClient.Unhandled`
is internal/test-only and its raw JSON sender is private: a typed production control
API is missing, not an already-usable host seam.

The pure admission profile currently requires a grant and launch-shaped principal
evidence. It cannot simply be wired as ordinary messaging eligibility: the
[owner's permission-independent messaging decision](https://github.com/danswett/agent-bridge/issues/5062#issuecomment-7434482119)
requires account/trust plus a live agent session, regardless of permission mode or
lost launch records. Signature/device/account/incarnation/kill checks remain real
gates; priority and prompt approval are separate authorities, never supplied by a queue.
Busy screen/question fences defer **typing**, not durable normal-message acceptance.
Native memory-only `pending` or an exit-code label cannot authorize relay retirement.
The landed normal lane entry/recovery gates still use launch-shaped target fences
and a Copilot-only restriction; Claude/Codex durable host-held integration awaits
the busy/multi-adapter owners. Admission-only eligibility does not repair those
later fences. F1 must bind the real drain/recovery path, not inject `current=true`
in an adapter test or ACK a payload that will remain permanently ineligible.
The actual `LocalApi` -> `AgentLiteSender`/`LiteAgentSend` -> `SendCommands` path
also remains legacy: presence lookup can refuse offline targets and CLI errors
can lose the request ID. Outbox/composition alone does not switch that path.

The [owner's eight observed traps](https://github.com/danswett/agent-bridge/issues/5062#issuecomment-7433889969)
also require stable request IDs on pre-send/error paths, explicit oversize outcomes,
restored-session eligibility and no incidental GitHub dependency in messaging.
PATH/host setup and detached-caller repairs are separate existing work, not permission
to change this host or widen this relay slice. Replay/missing-body log growth is a
separate recovery follow-up, not a reason to discard accepted custody.

## Ownership fence

One paginated open-PR file snapshot covered 238 PRs; do not poll it from this plan.
The snapshot is not a future claim or launch admission. **No slice below edits the
canonical document or the receipt-handler files owned by 5110.**

| Open owner | Reserved files / integration surface | Disposition |
|---|---|---|
| [5110](https://github.com/danswett/agent-bridge/pull/5110) | `docs/design/relay-store-and-forward.md`, `src/AgentBridge.Relay/RelayMessageReceiptHandler.cs`, `tests/AgentBridge.Transport.Tests/RelayMessageReceiptHandlerTests.cs` | Keep canonical doc untouched; S10 consumes the handler only after its landing; no duplicate lookup implementation |
| [5128](https://github.com/danswett/agent-bridge/pull/5128) | Canonical doc, `docs/message-delivery.md`, protocol/host docs and other paths | Manifest is **100 of 474 files**, not complete. All code-slice custody remains HOLD until the lead supplies the complete scoped disposition; absence from this snapshot is not proof of freedom |
| [4892](https://github.com/danswett/agent-bridge/pull/4892), [5238](https://github.com/danswett/agent-bridge/pull/5238) | `RelayHub.cs`, `RosterFields.cs`, host fleet-roster publication | Owners land/hand off hooks; companion slices do not patch these files concurrently |
| [2914](https://github.com/danswett/agent-bridge/pull/2914), [3178](https://github.com/danswett/agent-bridge/pull/3178); test owners [3062](https://github.com/danswett/agent-bridge/pull/3062), [4038](https://github.com/danswett/agent-bridge/pull/4038) | Additional `RosterFields.cs` owners; `tests/AgentBridge.Transport.Tests/RosterFieldsTests.cs` respectively | X3 requires these owners too; use new backlog tests, do not edit their shared test file |
| [3891](https://github.com/danswett/agent-bridge/pull/3891), [5264](https://github.com/danswett/agent-bridge/pull/5264), [5325](https://github.com/danswett/agent-bridge/pull/5325), [5326](https://github.com/danswett/agent-bridge/pull/5326) | `Lite/AgentLiteSender.cs`; 5264 also `RelayClient.cs` | Consume sender/receipt identity work, do not fork it or touch its files while owned |
| [3062](https://github.com/danswett/agent-bridge/pull/3062), [5241](https://github.com/danswett/agent-bridge/pull/5241) | `RelayClient.cs` | No public generic control seam exists; X0 needs an explicit owner handoff after landing, not access to test-only/raw controls |
| Host entry-point owners, including [4892](https://github.com/danswett/agent-bridge/pull/4892), [5191](https://github.com/danswett/agent-bridge/pull/5191), [5406](https://github.com/danswett/agent-bridge/pull/5406) | `Program.cs` has 29 observed open owners | X2 remains HOLD for a complete lead custody disposition, not merely these three PRs landing |
| [5016](https://github.com/danswett/agent-bridge/pull/5016), [5301](https://github.com/danswett/agent-bridge/pull/5301), [5406](https://github.com/danswett/agent-bridge/pull/5406) | Scheduler dispatch/batch/recovery, `LiteDeliver.cs`, `LiteReplyGate.cs`, shared lane tests | Reuse landed lane; defer busy/multi-adapter integration until owners land; new adapter tests must not alter their test files |
| [3454](https://github.com/danswett/agent-bridge/pull/3454), [3973](https://github.com/danswett/agent-bridge/pull/3973), [3977](https://github.com/danswett/agent-bridge/pull/3977), [3980](https://github.com/danswett/agent-bridge/pull/3980), [4195](https://github.com/danswett/agent-bridge/pull/4195), [5326](https://github.com/danswett/agent-bridge/pull/5326) | Additional `LiteDeliver.cs` owners; 3454/3973 also `LiteReplyGate.cs` | F1 needs the complete drain/recovery fence handoff, not only the three busy PRs landing |
| [5145](https://github.com/danswett/agent-bridge/pull/5145) | `Lite/LiteAgentSend.cs`, `LocalApi.cs` | X2b waits for this owner as well as the sender identity owners; X2c changes CLI semantics, not current owned LocalApi files |
| [4897](https://github.com/danswett/agent-bridge/pull/4897), [5384](https://github.com/danswett/agent-bridge/pull/5384); test-project owner [5376](https://github.com/danswett/agent-bridge/pull/5376) | `Lite/LaneComposition.cs`; `tests/AgentBridge.Host.Tests/AgentBridge.Host.Tests.csproj` respectively | F1 and X4 require these additional composition/recovery/test-project owners to land or explicitly hand off |
| [5326](https://github.com/danswett/agent-bridge/pull/5326) | `Lite/LiteContracts.cs` as well as sender/delivery files above | X2b includes this sender-input contract owner; no concurrent request-ID schema changes |
| [4888](https://github.com/danswett/agent-bridge/pull/4888), [4900](https://github.com/danswett/agent-bridge/pull/4900), [4902](https://github.com/danswett/agent-bridge/pull/4902), [4904](https://github.com/danswett/agent-bridge/pull/4904), [5191](https://github.com/danswett/agent-bridge/pull/5191) | Lane backlog/digest/payload/recovery/actions and shared scheduler files | No replacement lane, retirement policy, recovery fix or person-only queue action in the relay adapters |

## Ordered buildable cuts

Paths below are exact relative paths using these prefixes: `P` =
`src/AgentBridge.Protocol/`; `R` = `src/AgentBridge.Relay/`; `T` =
`src/AgentBridge.Transport/`; `E` = `src/AgentBridge.AgentEnvelope/`; `H` =
`src/AgentBridge.Host/`. `TP`, `TT`, `TH` mean respectively
`tests/AgentBridge.Protocol.Tests/`, `tests/AgentBridge.Transport.Tests/`,
`tests/AgentBridge.Host.Tests/`. Proposed filenames are new unless marked existing.
Every cut also updates **this companion file only** for its implementation status;
that documentation and all tests count in the estimate. Canonical/policy docs are
not rewritten. Estimates are total additions **plus deletions**, not production LOC.
Land this plan first; land cuts in dependency order as plain PRs. If a coherent cut
exceeds its upper estimate, split again before opening it; no size exception assumed.
Tests are written first and run RED against the missing behavior, then GREEN.
Already-shipped behavior gets integration proof, not a fabricated RED claim.
All proofs use fake time/storage, temporary protected files and in-process endpoints;
no live relay, installed host, load test, approval answer or capability qualification.

| Cut / WHOLE estimate | Exact files (plus this companion) | Tests first / acceptance proof | Dependencies and ownership |
|---|---|---|---|
| S1 message contract, 220-320 | `P/RelayMessages.cs`; `TP/RelayMessagesTests.cs` | Account/host/request/session correlation; reject duplicate type/bad ID/oversize; queued/host/session/failed and retention/storage distinctions; unknown stays unknown | Custody clearance; OPEN O1/O3 for unsettled schema; reuse canonical contract |
| S2 normal-message eligibility, 250-380 | `E/DurableMessageAdmission.cs` (existing); `E/DurableMessageEligibility.cs`; `TT/DurableMessageEligibilityTests.cs` | Every permission mode and authenticated restored session succeeds without transient launch/grant records; wrong account/device/incarnation and kill fail; normal eligibility cannot mint priority or answer authority | S1; OPEN O1; separate ordinary-message proof from legacy grant-shaped profile, never weaken its existing callers |
| S3 authenticated key wire seam, 230-350 | `R/RelayMessageKeys.cs`; `TT/RelayMessageKeysTests.cs` | Publish/resolve from trusted current roster; offline target; unavailable/changed key; no payload-supplied authority or silent rotation | S1/S2; existing key store/composer; socket hooks await X1 |
| S4 durable sender outbox, 240-360 | `H/RelayMessageOutbox.cs`; `TH/RelayMessageOutboxTests.cs` | Restart before/after put and lost acceptance receipt retains the same binding/ID/ciphertext; failed local write is explicit; conflicting retry never reseals | S1/S3; OPEN O1 proof packaging; reuse protected-file primitives, not ephemeral Noise |
| S5 production admission evidence, 270-390 | `R/RelayMessageIngress.cs` (existing); `R/RelayMessageQueue.cs` (existing); `R/RelayMessageAdmission.cs`; `TT/RelayMessageAdmissionTests.cs` | Authenticated outer binding/evidence retained atomically with capsule; commit failure/CAS race has no accept; same ID conflicts; offline/busy is not rejection | S1-S4; OPEN O1 evidence format/migration; framing-only ingress is insufficient; custody clearance before existing-file edits |
| S6 subscribed relay peer lifetime, 230-350 | `R/RelayMessageSocket.cs`; `TT/RelayMessageSocketTests.cs` | Attach before subscribe, immediate reconciliation; put on A reaches host on B without reconnect; missing ACK retries same head; disconnect cancels and awaits worker | S5; reuse `RelayMessageHandlers`, not a second reconciler; X1 supplies real socket hook |
| S7 capsule-to-lane adapter, 260-380 | `H/RelayMessageLane.cs`; `TH/RelayMessageLaneTests.cs` | Open/authenticate current evidence, pass exact sender/process/body to existing `Offer`; ACK only durable `Queued` after payload AND journal; failed writes/memory-only pending/socket receipt never ACK | S2/S5/S6; landed lane chain; busy integration waits for 5016/5301/5406 owners; X2 supplies real host hook |
| F1 owner handoff: drain/recovery eligibility, 250-390 | `H/Lite/LiteReplyGate.cs`, `H/Lite/LiteDeliver.cs`, `H/Lite/LaneComposition.cs` (all existing); `TH/RelayMessageRecoveryFenceTests.cs` | Normal relay path uses account/trust/live-session and exact process/kill fences at admission, safe-point drain AND real `RecoveryFence`; restart with lost launch records works for Copilot/Claude/Codex after adapter owners land; drafts/questions defer typing, priority remains separately gated | S2/S7; all busy/fence/composition owners resolve custody; no concurrent edits or blanket weakening of legacy/priority callers |
| S8 host reoffer/reopen proof, 180-280 | `TH/RelayMessageLaneRecoveryTests.cs` | Crash before/after payload, journal and ACK; matching durable request re-ACKs without new lane entry/typing; conflicting principal/body fails; restored sessions drain through F1's real recovery fence for each supported adapter; historical potential handoff never replays | S7/F1; use existing journal/store, no replacement recovery engine; this is integration proof, not another recovery engine |
| S9 durable session outcomes, 270-390 | `H/RelayMessageOutcomeOutbox.cs`; `R/RelayMessageQueue.cs` (existing); `R/RelayMessageOutcomes.cs`; `TH/RelayMessageOutcomeOutboxTests.cs`; `TT/RelayMessageOutcomesTests.cs` | Confirmed per-ID journal outcome survives restart/lost report; only target host advances its bound request; wrong session/account and late state regression fail; ambiguous keys never become delivered | S7/S8; OPEN O3 terminal/uncertain representation; keep host-ACK binding/digest after ciphertext retirement |
| S10 durable lookup integration, 210-330 | `R/RelayMessageLookup.cs`; `H/RelayMessageReceiptClient.cs`; `TT/RelayMessageLookupTests.cs`; `TH/RelayMessageReceiptClientTests.cs` | Original sender only; equal UUIDs in two hosts isolated; queued/host/session/failed, unknown/expired-retention/unavailable distinct; pre-send errors keep correlated ID without claiming queued | S1/S4/S9; 5110 and sender owners must land first; consume their handlers/identity records, do not edit or duplicate them |
| S11 production bounds/TTL settings, 220-340 | `R/RelayMessagePolicy.cs`; `R/RelayMessageIngress.cs` (existing); `TT/RelayMessagePolicyTests.cs` | Wire approved options into the shared queue; count/byte/account/sender-share races, lookup-triggered offline expiry, failed expiry commit, late ACK and near-full retirement remain truthful | S5/S9/S10; OPEN O2 settings; reuse existing bounds/expiry/retention; no eviction or inferred delivery absence |
| S12 relay backlog projection, 230-350 | `R/RelayMessageQueue.Backlog.cs`; `R/RelayMessageBacklog.cs`; `TT/RelayMessageBacklogTests.cs` | Depth/oldest include queued relay custody only; host ACK removes relay contribution; host lane is separate; account/session isolation and stale/unavailable fields not zero success | S9/S11; existing partial queue seam; roster publication awaits X3/4892/5238 and [5040](https://github.com/danswett/agent-bridge/issues/5040) scope |
| S13 exact-session ending, 220-340 | `H/RelayMessageTargetResolver.cs`; `R/RelayMessageOutcomes.cs` (from S9); `TH/RelayMessageTargetResolverTests.cs`; `TT/RelayMessageTargetEndedTests.cs` | Positive ended/incarnation evidence commits visible `target-ended`; offline/unknown/busy never masquerades as ended; lost failure report repeats safely; accepted exact target is never rewritten | S9/S10; OPEN O4 for seat successors; visible failure is the safe supported path until that decision |

S8's bounded crash/reoffer proof for [5673](https://github.com/danswett/agent-bridge/issues/5673)
protects an orphan payload before any refusal can journal a conflicting binding.
The offered sender, target and normalized body must match its durable record as
well as the saved payload; an inconsistent offer refuses without recording it.
The original still queues and types once while the host lives. That protection
ends at restart: the restart collects a payload the journal never routed (#6612,
[doorbell-mailbox-delivery](doorbell-mailbox-delivery.md)), so the first arrival
of that UUID wins and a later conflicting offer is refused (`requestReused`),
held and never acked or typed. Against a conflicting re-offer the guard is the
relay's own same-id
[`request-conflict`](relay-store-and-forward.md#deduplication-ordering-and-concurrency)
check (relay-store-and-forward.md:156). This does not complete F1's real
multi-adapter recovery-fence proof or historical potential-handoff nonreplay.

S1's existing `message-result` projection is implemented in `RelayMessages`:
typed queued/host/session/failed receipts retain the operation's account/session
and require exact host/request correlation. Its strict bounded parser rejects
duplicate/unknown fields and malformed IDs; unknown, expired retention and storage
unavailability stay distinct. This is an inert result-only cut of
[5566](https://github.com/danswett/agent-bridge/issues/5566), not authentication,
delivery wiring, a new proof schema, or resolution of OPEN O1/O3. Command/control
contracts remain for the later typed-client cut X0.

F1's refusal-parity proof for [5651](https://github.com/danswett/agent-bridge/issues/5651)
uses signed requests through `LiteReceiver` and the real `LiteDeliver` with fake screens.
Occupied drafts, discovered questions and trust dialogs preserve the direct path's
refusal codes without typing; an empty-screen control still delivers. This proves
the existing Lite path only, not the pending durable drain/recovery eligibility handoff.

F1's eligibility handoff for [5672](https://github.com/danswett/agent-bridge/issues/5672)
is implemented in `LaneCompositionRelayHandoff` and `LiteComposition.RecoveryFence`:
the adapter takes only durable relay offers, marks the saved payload as relay, and
joins the message's own fences with the lane's real recovery fence at admission and
safe-point drain. For a relay item that fence checks account, the kill and messaging
trust switches, the live session and its exact process, never launch records, so a
restart that lost them still drains. A question showing at admission or drain, or a
draft, queues the message and defers typing without revoking. An explicit admission
fence covers the whole offer, including mailbox acceptance; mailbox reads, drain
and restart recovery retain the full fence, independent of how often admission checks it.
Legacy and priority
items keep their launch-shaped fence. The relay fence admits Copilot targets only
until the Claude/Codex adapter owners land; device approval is not yet persisted
for recovery, and nothing in production pulls from the relay yet.

S3's per-socket key controls are implemented in `RelayMessageKeys`: an approved
host publishes its own signed key record, and a sender resolves a same-account
target's record only through the trusted current roster. Account and publishing
host come from the authenticated peer, never from the control. Because the durable
record resolves without presence, an offline target is not a refusal. Unknown key,
changed key, unapproved device and roster or storage outage each return a distinct
refusal, and nothing rotates silently. This is an inert cut of
[5576](https://github.com/danswett/agent-bridge/issues/5576): the production roster
binding, socket registration and advertisement wait for X1.

S4's inert host `RelayMessageOutbox` persists the full binding, request ID, body
digest, target key version and independently sealed capsule before returning it.
It reuses the private-folder/write-through file primitives with CurrentUser
DPAPI protection and one exclusive writer. Restart before or after a put, or a
lost acceptance receipt, retains those exact bytes; a conflicting retry fails
before key lookup or resealing. Damaged storage and failed/uncertain local writes
throw rather than claim queued acceptance. Records are retained, not retired by
a socket receipt. This completes the bounded outbox seam in
[5577](https://github.com/danswett/agent-bridge/issues/5577), not authentication,
O1 proof packaging, production sender routing, outcome retirement or X2 wiring.
The DPAPI outbox tests execute on Windows and report skipped elsewhere.

S5's queue entries carry only relay outer evidence (account, socket device and the
`host-socket+roster-enforce/1` profile), written in the same conditional write as
the capsule. A failed, uncertain or lost commit answers `unavailable` and a same-ID
retry either finds that entry or retries. A replay never rewrites evidence. Legacy
entries without evidence still read. Misbound evidence fails closed. The previous
relay's codec drops unknown fields and reads only document version 2, so a document
holding evidence is written, and stays, version 3 at the same name: an old
replica's in-flight conditional write misses, and its retry or a rollback answers
`unavailable` for that account instead of stripping evidence. A version-2 document
holding evidence fails closed. This slice of
[5667](https://github.com/danswett/agent-bridge/issues/5667) is not a proof
package or O1 schema migration, so OPEN O1 is still open.

The following integration cuts are **owner handoffs after landing**, not permission
to edit currently reserved files. They are essential: inert seams alone do not meet
any end-to-end Done-when claim. Full scoped custody must be supplied before execution.

| Cut / WHOLE estimate | Exact files (plus this companion) | Tests first / acceptance proof | Dependencies |
|---|---|---|---|
| X0 typed client controls, 220-350 | `T/RelayClient.cs` (existing); `T/RelayMessageConnection.cs`; `TT/RelayMessageConnectionTests.cs` | Capability-bound typed put/subscribe/ACK/outcome/lookup dispatch, per-host/request correlation, bounded frames, reconnect clears capability; no production access to raw/test-only controls | S1/S3/S6/S9/S10; 3062/5241/5264 and all client owners resolve custody; no advertisement yet |
| X1 relay socket binding, 180-280 | `R/RelayHub.cs` (existing); `R/RelayApp.cs` (existing); `TT/RelayMessageLifecycleTests.cs` | Authenticated peer, bounded controls, shared queue instance, attach/start/await worker; revocation and disconnect cancel offers; startup store failure stays fatal | S3/S5/S6/S11; 4892/5238 and complete 5128 disposition; no capability advertisement yet |
| X2b sender routing, 250-390 | `H/Lite/AgentLiteSender.cs`, `H/Lite/LiteAgentSend.cs`, `H/Lite/LiteContracts.cs` (all existing); `H/Lite/RelayMessageSender.cs`; `TH/RelayMessageSenderRouteTests.cs` | Select durable put for admitted normal agent sends; propagate original ID through local op/outbox/receipt; known approved offline target queues without presence refusal; busy cannot return legacy refusal; never downgrade accepted custody | S4/S7-S10/F1/X0/X1; 3891/5145/5264/5325/5326 plus complete sender-contract custody; OPEN O1 offline address binding |
| X2c CLI receipt/error semantics, 210-330 | `H/SendCommands.cs` (existing); `TH/RelayMessageSendCommandsTests.cs` | Real CLI -> local agent.send path keeps a request ID on pre-send/failure outcomes, reports `textTooLong` not usage, routes verified offline IDs via durable sender; exit 6 only with durable queued acceptance; unknown outcome forbids resend | X2b/S10; preserve input/credential/trust gates; no host setup or arbitrary offline-name routing |
| X2 host/sender binding, 210-330 | `H/Program.cs` (existing); `H/Lite/RelayMessageComposition.cs`; `TH/RelayMessageCompositionTests.cs` | Wire LocalApi's sender factory to X2b and bind each typed relay connection to outbox/lane/outcomes; reconnect resumes IDs; restored target uses F1; no GitHub call on send path | S4/S7-S10/S13/F1/X0/X1/X2b/X2c; sender/busy owners land and lead accepts complete Program.cs custody |
| X3 roster binding, 250-390 | `R/RelayHub.cs` (existing); `R/RosterFields.cs` (existing); `H/Fleet/RelayFleetRoster.Local.cs` (existing); `H/Fleet/RelayMessageBacklogProjection.cs`; `TT/RelayMessageBacklogRosterTests.cs`; `TH/RelayMessageBacklogProjectionTests.cs` | Add accepted relay-custody fields at the registry read/projection boundary, separate from host-published backlog; strict parser/read projection round-trip; unavailable relay remains explicit, no double counting | S12/X0/X2; 2914/3178/4892/5238 field owners and 3062/4038 test owners resolve complete custody; accepted 5040 field contract; split again if additional files are needed |
| X4 capability/mixed-version proof, 240-380 | `R/RelayHub.cs` (existing); `H/Lite/RelayMessageComposition.cs` (from X2); `TT/RelayMessageEndToEndTests.cs`; `TH/RelayMessageSendEndToEndTests.cs`; `TH/AgentBridge.Host.Tests.csproj` (existing, in-process relay test reference) | Real CLI/local agent.send through fake replicas and production fence/lane seams: queued -> host -> session; offline/busy/restored targets for each adapter; old peer unsupported, no durable downgrade; admission-off retains/drains old custody | S1-S13/F1/X0-X3/X2b/X2c; OPEN O2/O5 and all source/test-project custody resolved; advertisement only when required pieces exist; no deployment/activation claim |

**X4 status, first part ([5689](https://github.com/danswett/agent-bridge/issues/5689)):**
`RelayMessageCompositionTests.A_message_to_an_offline_host_is_queued_then_held_at_that_host_once`
runs both hosts' real `RelayMessageComposition` against the relay's real
`RelayMessageHandlers`, `RelayMessageQueue` and `RelayMessageReceiptHandler` in
process, with fakes only for the sockets and the lane. A put to an offline host is
`queued`. When the host comes online it subscribes, opens and verifies the capsule,
and the lane holds it once before the host acknowledges. The relay's receipt then
reads `delivered-to-host`, and the sender's retry of the same request sees it,
without resealing. A later reconciliation offers nothing. It proves the queued and
host legs only. The sender still learns `delivered-to-host` only by retrying, and
there is no session outcome until S9/S10
([5578](https://github.com/danswett/agent-bridge/issues/5578),
[5579](https://github.com/danswett/agent-bridge/issues/5579)). In production the
sender has no key client yet (X3), so it refuses `keyUnavailable`. The CLI,
adapter, busy/restored and mixed-version legs stay with the rest of X4.

**X0 status ([5657](https://github.com/danswett/agent-bridge/issues/5657)):** a narrow,
inert, internal X0 has landed. `RelayMessageConnection` carries a device's put,
subscribe, ACK and deliver controls over one signed-in `RelayClient` socket. Sign-in
must succeed as the expected account and device; otherwise the connection carries
nothing and has a typed close reason. Results are correlated by request and host;
capsules, hosts and frames are bounded; a reconnect clears the binding and waiting
requests. It has no production caller or advertisement. Outcome/lookup dispatch and the
capability binding remain with X0's dependencies above.

**X1 status ([5660](https://github.com/danswett/agent-bridge/issues/5660)):** issue 5660
scopes X1 as hub routing. `RelayHub` now attaches every signed-in connection to
`RelayMessageSockets` after `ready` and hands it the `message-*` controls, so puts still
pass only `RelayMessageIngress` admission. The socket's worker offers a connection only
its own device's queued messages. Subscribe, every offer and ACK re-read the shared roster's
enforce-mode host approval, as put admission does, so a removal made on another replica
stops an open socket, and an unreadable roster refuses as `unavailable` while custody
stays queued; nothing is broadcast. A put for a target that is not connected is
`queued` and stays held until that target subscribes. Disconnect cancels and awaits the
worker. No capability is advertised; S11 settings remain open.

**X3 status ([5680](https://github.com/danswett/agent-bridge/issues/5680)):** issue
5680 scopes X3 as binding a relay message target to its trusted roster key, not the
backlog fields in the X3 row above; those fields stay open there. An inert,
optional key binding has landed in `RelayMessageTargetResolver`: with a key store and
trusted roster, a `message-put` must pin a positive `keyVersion`, and the single
resolved host must hold a key record that the current trusted roster verifies at that
version. After a roster change rotates the host's hostSign, the old record refuses as
`key-unavailable`, and once the host re-signs at a new version the old pin refuses as
`key-changed`. An unpublished or unapproved record also refuses as `key-unavailable`,
and an unreadable or late roster is `unavailable`. An accepted request's identical
retry still returns its receipt, so it is never resealed. The key store still refuses
to publish over a record the current roster cannot verify, so a hostSign rotation
needs that record replaced. `RosterFields.cs`, the production roster adapter and the
caller are unchanged.

**X2b status ([5662](https://github.com/danswett/agent-bridge/issues/5662)):** issue
5662 scopes X2b as the agent send path handing a message to the relay sender under a
stable id, narrower than the X2b row above. An inert `RelayMessageSender` has landed,
along with an optional `AgentLiteSender.Relay` route. When set, the route takes a
session caller's normal-priority send to another machine, provided it has no reason,
topic or sentAt and the host is signed in. It does not read presence or sign. Script
callers, same-machine sends and other sends keep the lite path. The caller's request
id, or a new one, becomes the binding request. `RelayMessageOutbox` holds one sealed
capsule under that id before an `IRelayMessagePut` gets it, so a retry after a restart
puts the same id and ciphertext without resolving a key. Reuse of an id with another
binding or text, an oversize or invalid binding, an unresolvable key and an unwritable
outbox are local refusals that send nothing. As on the lite path, messaging turned off
or a lapsed caller after custody is taken puts nothing, and messaging turned off during
or before the answer to the put is unconfirmed. A timeout, lost channel or answer for
another request is unconfirmed, with no fallback to the lite channel. Queued and
at-host answers are queued, at-session is delivered, and failed or refused answers
are refused with the relay's reason. The plaintext carries the sender's signed lite envelope (O1, below). Still open:
- target-instance pinning
- X2 composition onto `RelayMessageConnection`
- pending resume after reconnect
- outbox retirement
- the S9/S10/X1 dependencies and the custody owners listed in the row

**X2 status ([5671](https://github.com/danswett/agent-bridge/issues/5671)):** issue 5671
scopes X2 as one composition root behind one setting. Host `relayMessages.enabled`,
off unless exactly `true` and read at start, makes `RelayMessageComposition` set
`AgentLiteSender.Relay`, build `RelayMessageLane` on F1's `LaneCompositionRelayHandoff`,
and bind a fresh `RelayMessageConnection` to each relay socket, which subscribes after
the lane is attached. The connection borrows the socket and never closes it. A delivery
opens only against this host's exact routing, with the principal tied to its sender
host, and is acknowledged only after the lane holds it durably. Since O1 a delivery is offered only when its
sealed lite envelope verifies against the sender host's pinned key; otherwise it is refused unopened and stays queued at the relay. Off, none of it is
built and the sender is `AgentLiteSender.ForHost` unchanged. Still open: the host key
client (sends refuse `keyUnavailable`), outcomes and the capability advertisement.

## OPEN decisions and completion gates

**O1 - Proof and eligibility:** lead must bind durable authenticated ordinary-message
evidence to stable live-agent identity after restart, without permission-mode/launch
records or an ordinary-send grant prerequisite. Decide the serialized claim/proof
package, what the relay can verify without decryption, and its persisted schema.
Existing signatures, AAD, device proofs and host verification must not be bypassed;
relay-visible principal metadata alone is not authority. Required behavior is decided;
the compatible production representation/migration is OPEN. Bind the same normal
eligibility at drain and restart recovery, not only acceptance; preserve current
account/device/process/kill evidence and separately gated priority. Decide how
ID-first addressing retains a verified exact account/host/session binding while
the target is offline; absence of live presence cannot itself refuse a known target.

O1 decision (Engineering, Dec 12, accepted with amendments): the capsule plaintext
(version 1) is the sender's signed lite envelope (`LiteProfile.Seal`, the same
principal, credential tag, request and data hash as a direct send), followed by the UTF-8 text
(`RelayMessageEvidence`). The receiving host verifies it on every pull from the relay, so whenever the relay
offers it again, also after a restart. The signing key comes only from the account's pinned own-peer record for the
sender host (`OwnPeers`), never from live presence; an unpinned or cleared host fails
closed and the capsule stays queued unopened. Once the lane holds an item it types
only while its sender host stays pinned: drain requires the exact key it verified
with, and restart recovery requires the host to still be pinned, because the saved
item names only the sender principal. So a re-pin under a new key between acceptance
and a restart is not caught; persisting the verified key is a later cut. The envelope's request, principal
host/session and target host/session must equal the relay binding, and the principal
must be an agent. Freshness (amendment b) is judged against the relay's first
acceptance time, which the relay now sends as `acceptedAt` on `message-deliver`; a
delivery without it is not raised and stays queued. The envelope must satisfy
acceptedAt - 120 s <= issuedAt <= acceptedAt + 5 s, so a stockpiled envelope cannot
be put later. At drain and restart it is not re-aged (the relay TTL is O2), but the
signature, binding match, request-id dedup, kill and account checks repeat.
A request id is consumed only once the receiver acknowledges it; a replay of a drained
capsule is answered from the lane's record and never queued again. Priority stays
normal only. The sender seals only for a request it does not yet hold, and the outbox
digest stays over the text, so a retry re-puts the first capsule unchanged. Known
limit: a capsule whose first put never reached the relay, retried more than 120 s
after sealing, is accepted but never opens. It stays queued until the TTL, because a
reseal under the same id would conflict at a relay that did accept it; outbox
retirement owns that. Relay-side verification without decryption stays open.

**O2 - Bounds:** production TTL, byte/count/share/account limits, receipt retention,
additional fixed failure codes and expiry maintenance cadence need lead disposition.
Defaults-off primitives and hard 192 KiB account documents are not policy approval.
Storage failure is explicit, never a success-shaped memory fallback. TTL can mean
missing committed host ACK, not proof of no host write; never resend with a new ID.

**O3 - Outcomes:** settle how `delivered-to-host` persists while session handoff is
uncertain and how terminal retention interacts with later authenticated outcomes.
Never label socket/paste/queued evidence `delivered-to-session`, erase uncertainty,
regress a terminal failure or retry potentially typed keys to obtain a receipt.

**O3 decision (Engineering, Dec 14 11:25 PT: LANE-NATIVE's proposal accepted as written).**
It keeps the relay's host-custody fact and the session fact apart, and makes every
transition monotonic under the existing account-document CAS.

1. *States.* The four visible states stay: `queued`, `delivered-to-host`,
   `delivered-to-session` and `failed` with a fixed reason. Uncertainty is not a fifth
   state. It is a sticky `uncertain: true` set on a `delivered-to-host` entry, with its
   `OutcomeAt`, and kept if that entry later becomes `delivered-to-session`. The custody fact stays true and stays visible.
2. *Transitions.* Anything not listed is refused as `state-regression` and logged by
   code only. The same report repeated is idempotent.
   - `queued` to `delivered-to-host`: the host's ack (today).
   - `queued` to `failed:expired`: the TTL. It records a missing committed ack, not proof
     that nothing was written (O2), so it keeps item 6's `late`. Admission bounds such as
     `queue-bound` refuse a new put and never fail an accepted entry.
   - Any other failure of an accepted request, in any relay state, needs the target
     host's authenticated proof that no send was possible (item 5). S13's ended or
     incarnation evidence alone is not enough, because an ack can be lost after the
     host typed.
   - `queued` to an outcome: an authenticated, durably bound outcome may establish host
     custody and apply its outcome in one CAS, so a lost ack never blocks reporting. This
     never reoffers keys or asks for retyping.
   - `delivered-to-host` to `delivered-to-session`: the host reports a journal outcome
     `delivered` (typed and confirmed, or a mailbox `read`).
   - `delivered-to-host` to `failed`: `target-ended` or `refused`, only when the host's
     journal proves no possible send for the request. That means no handoff or typed
     record and no send evidence (`DeliveryJournal` `sendEvidence`).
   - `delivered-to-host` to `uncertain`: a handoff, typed or unconfirmed record, or a
     later drop or target end that follows a possible send.
   - `uncertain` to `delivered-to-session`: allowed when a late authentic confirmation
     arrives. `uncertain` never becomes `failed`, so it is never offered as safe to resend.
   - `delivered-to-session` and `failed` are terminal and never change.
3. *Who.* Only the mailbox's target host advances an entry. As with `message-ack`, the
   account and device come from the approved, authenticated socket, which locates that
   account's target-host and request entry and checks its session. A wrong claimed host
   is `not-target`, a session mismatch is `request-conflict`, and an absent entry is
   `not-found`. A digest check would be new and needs its own wire field.
4. *Wire.* `message-outcome {request, host, session, outcome: "delivered" | "uncertain"
   | "failed", reason?}`, answered by the correlated `message-result` with the stored
   state plus `uncertain` and `late` when set. The host's `RelayMessageOutcomeOutbox` saves each report before sending
   it and resends until the relay commits it or answers with a terminal or
   `expired-retention` receipt. A lost report repeats safely because every step is
   idempotent. The host never re-types to obtain a report.
5. *Host mapping* (from `DeliveryJournal.Terminal` and the lane's query):
   - `delivered` reports delivered.
   - Any record with send evidence reports uncertain, even when its last terminal is a
     drop or `targetEnded`.
   - `targetEnded` with no possible send reports `failed:target-ended`.
   - `refused` with no possible send reports `failed:refused`. The host's own code stays
     host-side, and a fixed relay reason list is the O2 extension.
   - Mailbox `queued` and lane pending report nothing yet.
6. *Retention.* `receiptRetention` runs from the latest committed transition (`TerminalAt`,
   or `OutcomeAt` when later). A report for a retained-out tombstone is answered
   `expired-retention`, and the host stops resending it.
   - `failed:expired` means no committed host ack, not "never written" (O2). Ruled: an
     authenticated outcome that arrives for it later keeps the failure and adds
     `late: delivered | uncertain` with its `OutcomeAt`; the report is not dropped. A late
     `delivered` never turns `failed` into `delivered`. Lookup then tells the sender not
     to resend.
7. *Schema.* New optional entry fields: `Uncertain`, `OutcomeAt`, `Reason` and `Late`.
   A document that holds any of them is written as version 4, fenced exactly like
   version 3's evidence. An older replica misses the ETag and fails closed. The reader
   validates each state's allowed fields.
8. *Sender view* (S10 lookup and the put retry). `uncertain` and `late` travel in both
   receipts, the transport and the typed receipt model (`RelayMessages`). The flag is
   history and is kept after a confirmation, so `uncertain` may sit on
   `delivered-to-session`. As in the lane's `Query`, an authenticated
   `delivered-to-session` wins; otherwise the flags are checked before the ordinary mapping:
   - `uncertain`, or `late` on a failure, reads as Unconfirmed `handoff unconfirmed`;
     never resend.
   - `delivered-to-session` reads as Delivered.
   - `failed:target-ended` reads as Refused `targetEnded`.
   - `delivered-to-host` reads as Queued `delivered-to-host`.
   - Socket, paste or queued evidence never reads as `delivered-to-session`.

S9 builds items 1-5 and 7. S10 builds item 8's lookup. S13 makes the target
host's `target-ended` report visible, gated by item 5's no-possible-send proof.

**O4 - Seats:** decide authenticated successor resolution and immutable logical-seat
versus exact-session binding/custody transfer. No accepted request is silently
resealed, retargeted or assigned a new retry ID. S13 exposes a visible failure first;
successor routing requires a separate lead-approved, sub-400-WHOLE plan.

**O5 - Lifetime capacity/migration:** v2 keeps permanent tombstones, so configured
receipt expiry does not free document/entry space. Decide scalable custody/dedup
storage or an explicit visible lifetime-capacity disposition before the full claim.
If new storage is chosen, scope three separately tested cuts: storage/CAS contract
(`R/RelayMessageStorage.cs`, `TT/RelayMessageStorageTests.cs`, 240-360); queue bridge
(`R/RelayMessageQueue.cs`, `R/RelayMessageStorageAdapter.cs`,
`TT/RelayMessageStorageAdapterTests.cs`, 260-390); whole-account migration/reopen
(`R/RelayMessageMigration.cs`, `TT/RelayMessageMigrationTests.cs`, 240-380).
All include this companion, depend sequentially after the chosen storage contract,
and preserve atomic account quota/order/dedup plus accepted custody on interruption.
Provider/schema/compaction and execution ownership remain OPEN, not assumed approved.
No v1/v2 mixing, forgetting IDs, partial migration or rollback dropping custody.

Completion requires the integrated fake-endpoint proofs, resolved decisions and
actual landed owner hooks, then separately authorized production verification.
Finite foundations, local GREEN and this design do not close the issue.
This design and earlier implementation slices use
`Part of https://github.com/danswett/agent-bridge/issues/5062`; only the actual last
slice, when all five Done-when requirements are proved, uses `Fixes` with that full URL.
