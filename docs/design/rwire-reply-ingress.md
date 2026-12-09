# R-WIRE: durable relay reply ingress

Part of [agent messaging](https://github.com/danswett/agent-bridge/issues/728).
Design slice of [R-WIRE](https://github.com/danswett/agent-bridge/issues/2957),
under [restart-safe replies](https://github.com/danswett/agent-bridge/issues/2780).

**Status, Dec 5, 2026 PT: proposal; documentation only.**
The issue's original stack and line numbers are historical. This note records its
missing production seam, not implementation, activation or an R-REAL GREEN result.
The [issue's Product ruling](https://github.com/danswett/agent-bridge/issues/2957#issuecomment-6966260501)
accepts an additive result field `reply_ack: {rid}`: durable acceptance, **queued,
not delivered**. An additional reply-ack event is out of scope.

## Current paths and existing designs

Source snapshot:
[main 3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9](https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9).

| Path | Built in this snapshot; remaining gap |
|---|---|
| Relay `session.reply` | [SessionService.ReplyAsync](../../src/AgentBridge.Host/SessionService.cs) passes the request through clear-confirmation wiring to the replier. It does not enter DurableInbox or return the proposed acceptance field. Local-pipe replies must remain unchanged. |
| Host-to-host `agent.lite.send` | [LiteReceiver](../../src/AgentBridge.Host/Lite/LiteReceiver.cs) authenticates channel, envelope and target, then calls [LiteDeliver](../../src/AgentBridge.Host/Lite/LiteDeliver.cs). LiteAck already preserves pending/queued/unconfirmed outcomes, but has no `reply_ack` member. Its replay/receipt table is process memory. |
| HA question-time agent queue | [HaConnector.Inbox](../../src/AgentBridge.HomeAssistant/HaConnector.Inbox.cs) persists qualifying queued HA messages through [DurableInbox](../../src/AgentBridge.HomeAssistant/DurableInbox.cs) before publishing HA queued acknowledgement. Recovery reads oldest-first; failed completion marks are retried. This is not relay ingress. |
| Host delivery lane | The [existing delivery contract](../message-delivery.md#message-delivery-envelope-lanes-and-journal-2568) already protects payloads, journals admission before durable queued acknowledgement, and recovers eligible never-handed-off work. Lane delivery is default off. It is not the issue's DurableInbox/reply_ack seam. |

DurableInbox is internal to the HA assembly. It stores a versioned snapshot,
serializes operations with an exclusive file lock, flushes before replacement,
and deduplicates by node/rid. It retains at most 100 entries per node and 1000
overall, pruning completed entries before refusing a full live queue.
It does not authenticate sender/content reuse, reserve a handoff, store exact
process authority or prove delivery. A completed rid can be forgotten by pruning;
an absent file currently means an empty inbox. These are limits, not indefinite
exactly-once guarantees.

This is distinct from [cross-transport claims](reply-deduplication.md), which
store no payload, and [relay store-and-forward](relay-store-and-forward.md), which
owns offline relay custody and a different negotiated acknowledgement protocol.
[Receipt lookup](reply-receipt-lookup.md) owns sender-scoped outcome inspection;
R-WIRE adds neither a lookup nor a resend policy.
The open [busy-session design](https://github.com/danswett/agent-bridge/pull/5462)
owns safe working intake and later consumption proof, not DurableInbox or this
additive acceptance field. R-WIRE cannot authorize its OPEN intake proposals.

HA already publishes an activity attribute also named `reply_ack`, with rid,
outcome and time, and optional sender/duplicate metadata
([HA acknowledgement](../ha-connector.md)).
It is a different consumer/transport contract, not the rid-only ReplyResult or
LiteAck member. This design neither replaces it nor completes the separately
pending HA protocol slice; normative docs must name the transport explicitly.

## Target path and prerequisite ruling

Both authorized relay routes enter one host-owned durable ingress coordinator.
It resolves an exact local target, captures the authenticated request and current
authority, persists through DurableInbox, then returns acceptance and schedules
the oldest eligible reply. The transport does not dispatch independently.
HA continues using its existing contract; no HA connection is required for relay
ingress. The shared adapter must distinguish HA and relay custody so an HA drain
cannot interpret a relay payload as card state or consume its terminal marker.
For relay-only hosts, the proposal uses a host-profile-owned
`relay-reply-inbox.json`, independent of HA's StateFile and connection lifecycle.
The existing `ha-reply-inbox.json` path stays unchanged. DurableInbox is the shared
store implementation, not a shared HA drain. The historical gate remains under
`homeAssistant.*` for compatibility but must be read independently of HA Enabled
or URL validity. Its new parse failures must be explicit, not silently enable it.

The requested `homeAssistant.durableReplyIngress` gate is absent from inspected
main. Its historical R-ON prerequisite must be reconciled or supplied separately;
this note does not claim that flag shipped. Preserve the
[accepted R-ON default](https://github.com/danswett/agent-bridge/issues/2780#issuecomment-6965911162):
true, including an absent setting; explicit false disables new durable admission.
An unreadable setting reports an explicit fixed-code failure, not legacy fallback.
Local-pipe, attachment, person clear/approval, launch and authorization contracts
are not widened.

**Gate-independent custody prerequisite:** before either relay route can reach
legacy keys, inspect retained ingress admission and the bound lane/claim handoff
state, even with both ingress and lanes off. Serialize that inspection and any
permitted handoff through the same custody authority and exact-target handoff
latch; hold that latch through legacy typing too. A gate change or concurrent
admission must not race a negative lookup into direct typing. Legacy behavior,
including its independently gated lane selection, is available with explicit
false only when validated initialization/retention evidence rules out prior
custody for the exact request binding and any unresolved predecessor for that
target/incarnation. A different rid cannot type past retained queued work or an
uncertain target reservation. An empty lookup alone is not that proof
when an initialized store is missing, unreadable or lacks coverage; hold visibly,
with no direct or memory-only fallback. Install this protection before wiring
either route or a rollback path.

A retained acceptance stays with its original coordinator, never migrates to
legacy typing. With false or unreadable, hold never-handed-off accepted work;
with true (including absent), only its original fenced dispatcher may resume it.
Any possible-handoff or uncertain reservation remains non-replayable under every
gate state. Disabling ingress cannot delete, release or bypass that reservation;
only the verified no-keys evidence and committed transition below may release it.
Held retries and new rids blocked by target custody get an explicit fixed-code
held/uncertain response consistent with retained key disposition, not delivery
or proof of no keys; result encoding belongs to the transport-result ruling below.
Metadata-only settlement, including proven Lite expiry before reservation, may
continue under false; it cannot release possible handoff without verified no-keys
evidence. An unreadable gate never permits legacy keys, even with no prior custody.

**OPEN before runtime integration:** Engineering must bind this ingress to the
existing host-lane authority, or explicitly rule that the historical R-WIRE issue
is superseded by that lane. Two independent queues/claims must never own the same
relay handoff. With lanes enabled, a future binding must reuse the existing
protected payload/journal and dispatcher, not add a competing drain or type
behind its unresolved handoff latch. The exact composed-store transaction and
HA-record separation need that ruling before slices 3-6; no inert scaffold
is permission to activate a second authority.

**Other pre-integration rulings:** the exact queued/held/uncertain representations
in ReplyResult and LiteAck, including retained key disposition on blocked retries,
the current device-authorization producer for recovered `session.reply`, and the
120-second Lite lifetime below. These are prerequisites, not invented permissions.

Payload protection must reuse existing host protection rather than persist
relay plaintext or signing credentials in the HA snapshot. Persist the immutable
request binding and protected payload/reference before accepting; an orphaned
payload without committed inbox admission is not dispatchable. A failed second
write is not acceptance. Recovery cannot reconstruct authority from display
sender text, a callback, a guessed process or an unprotected payload.

## Ordering, identity and acknowledgement

1. Use the original request UUID as rid. Bind the original authenticated account,
   sender principal/device, resolved full target and PID/start incarnation, exact
   content digest and retained authorization evidence. A node locator must resolve
   uniquely; it must not later select a different session sharing that prefix.
   Lite retains the original signed envelope; `session.reply` has no such envelope.
   The latter binds the authenticated SecureChannel PeerId/account and admitted
   host intent, then checks current authorization for that same device and target
   at dispatch. A saved PeerId or serialized callback alone is not authority;
   if no current authorization producer can restore it, recovery holds visibly.
2. The successful durable enqueue defines per-target FIFO order, not sender
   timestamps or file enumeration. Matching retries keep their original position.
   Unrelated targets may progress independently; use one dispatcher per target.
3. Only the successful acceptance commit permits `reply_ack: {rid}` in ReplyResult
   or LiteAck. This field contains rid only: no text, sender, key or preview.
   Existing fields retain their meanings; old readers may ignore the additive
   member. ReplyResult currently has only Delivered, Unconfirmed, Stale, Busy and
   Refused: **OPEN**, Product must bind a truthful existing outcome or approve a
   compatible queued outcome before slice 4. Do not report Delivered/Unconfirmed
   merely for admission or disguise rejection as success. No local-pipe,
   explicit-false or unreadable-gate result gets the new field; retained acceptance
   and no-replay custody still apply.
4. An authenticated identical retry returns the original acceptance field without
   another enqueue or dispatch, including after restart within valid authority
   when the gate is true. With false or unreadable, retain its custody without
   adding the field or passing the retry to a legacy replier.
   A valid re-sealed Lite retry of the same rid/content may re-ack a retained
   acceptance, but cannot replace its original envelope, renew dispatch authority
   or reopen a terminal record. An expired incoming envelope fails authentication
   before lookup and gets no acceptance field. A changed sender, target,
   incarnation or content under the same retained rid refuses explicitly.
   DurableInbox's existing same-rid return alone cannot enforce those checks.
5. Acceptance remains a historical fact even while dispatch is blocked. It does
   not renew an expired envelope, grant priority, answer a question, prove provider
   consumption, or authorize resend after unconfirmed delivery.
6. Before any possible keys, persist the handoff/no-replay reservation through the
   bound dispatcher. A recovered reservation is uncertain, never waiting work to
   type again. Only verified no-keys evidence and its committed transition may
   release a reservation for another attempt. Preserve an already observed
   possible handoff even if completion persistence later fails.

No stronger retention period is invented. The present capacity-pruned rid window
must be stated in protocol docs and tested; missing records after pruning cannot
prove non-delivery. Integration may not silently truncate accepted live work or
weaken the existing lane's retained handoff protection to match that window.

## Readiness, failures and recovery

Readiness must be installed before the coordinator starts draining. Recover
oldest-first and retain a wake when source state changes during startup or a
busy pass. Idle/no-question source evidence is necessary but not sufficient:
the existing composer, exact-process, account, grant, kill and per-key fences
still apply immediately before dispatch. For Lite, the accepted Product ruling
requires revalidation of the original signed envelope at dispatch. Missing
original authority holds visibly; proven expiry terminates as below.
Recovery never re-signs, extends its
lifetime or substitutes current sender presence for the original proof.

The Lite envelope maximum lifetime is **120 seconds**. Under the Product
dispatch-revalidation requirement, an accepted Lite reply cannot wait beyond its
original expiry and then deliver. Proven expiry commits an explicit terminal
expired/no-keys disposition and releases FIFO only after that write succeeds.
Unknown authorization holds; a possible-handoff reservation never expires back
into replayable work. Engineering/Product must reconcile this short window with
the busy/restart goal before activation; this design does not extend the protocol.

For queued `session.reply`, initially admit only ordinary text steering requests:
clear/draft confirmation, attachments, other modes and requested progress/timings
refuse explicitly before enqueue rather than snapshot live consent or pretend
queued acknowledgement is dispatch timing. Explicit-false legacy behavior is
unchanged only after the gate-independent custody prerequisite is satisfied.
Begin take-back tracking only at real dispatch, and invoke push.Replied/TakeBack
only on the existing Delivered/Unconfirmed completion conditions, never admission.
Do not keep a live channel or progress callback as restartable state.

| Failure boundary | Required behavior |
|---|---|
| Bad identity, signature, target or unsupported request | Existing explicit refusal, no enqueue, acceptance field or keys. |
| Enqueue/protection failure, malformed state, capacity or lock exhaustion | Explicit fixed-code failure; no new acceptance field and no memory-only/direct fallback. A missing previously initialized store must not silently recreate accepted custody. |
| Crash after acceptance, before acknowledgement | Restart discovers the committed binding; with true, an authenticated same-rid retry repeats acceptance without dispatching twice. False/unreadable retains custody without the field or legacy dispatch. |
| Restart with ingress false, absent or unreadable; lanes off | Inspect existing custody before either relay route can type. False/unreadable holds retained work without a new acceptance field; absent keeps the accepted true default. Possible handoff remains uncertain under all three states; failed inspection holds, never releases or bypasses a reservation. |
| Busy, question, draft, unknown screen or temporary source hold | Retain accepted work and its position. Recheck on the existing wake/pass mechanism; never type into or answer the protected prompt. |
| Positive account/process revocation or ended exact target | Commit an explicit terminal disposition through the bound store. Do not silently migrate to a successor or label the discarded reply delivered. |
| Proven original Lite expiry before reservation | Commit terminal expired/no-keys, retaining historical acceptance; then advance FIFO. Failed terminal persistence blocks advancement, not an expiry retry of keys. |
| Crash after reservation/possible keys, before completion | Preserve uncertainty and no-replay custody. No blind dispatch after restart, even when the source now looks idle. |
| Completion write failure | Retain the reservation; retry the metadata transition on a later pass, not the keys. Do not advance that target's next handoff through an unresolved latch. |
| Reply link closes or sender times out | Accepted work stays accepted; no extra event transport, automatic fallback or sender retry loop. |

Logs contain opaque IDs and fixed reason codes only. Fixture text, drafts, raw
screens, serialized envelopes and exception messages containing payloads must
not reach logs or acknowledgements. Runtime write tests use fake seams and
isolated temporary state, never installed hosts or live HA.

## What R-REAL needs to turn GREEN

R-REAL must exercise the actual production coordinator used by both relay
routes, not a DurableInbox-only test or a mock route that bypasses host wiring.
It needs the gate prerequisite and the queue-authority ruling above, committed
admission/acceptance semantics, installed readiness/wake hooks, and fenced recovery.
An end-to-end fake host restart must leave two distinct never-handed-off rids
in original FIFO order and dispatch each once when eligible. A repeated rid
must repeat acceptance without another key attempt.
For Lite, the positive restart test uses fake time inside the original 120-second
window; a separate long-busy/restart test must prove terminal expiry and safe
advancement, not successful delivery after that window.

Inject failures before each persistence boundary and after each handoff boundary.
Prove no acceptance field before admission, no keys after a failed write, no
replay after a possible handoff, and no dequeue past an unresolved predecessor.
Test explicit-false legacy equivalence only with proven no prior custody, absent
as default true, and unreadable as explicit failure. For both actual relay entry
points with lanes off, admit with the gate on, restart with false, absent and
unreadable, then authenticate an identical same-rid retry. Cover retained acceptance
both before reservation and after possible handoff, including failed completion
persistence. False/unreadable must hold never-handed-off work; absent may resume
only the original dispatch once. No retry may cause a second key attempt, and no
gate state may release or replay an unresolved reservation. Also prove a
missing/unreadable previously initialized custody store and an inspection/admission race cannot reach
legacy keys, and a different rid cannot pass the same target's retained queued
work or unresolved reservation. For Lite, keep the incoming retry inside its valid
envelope window so authentication refusal cannot mask a custody bypass. With
false/unreadable on both routes, test held same-rid retries and different-rid
target holds return the ruled response without the additive field, preserving retained uncertainty without
advertising delivery or safe resend of retained work. Test additive
serialization with old readers, original-envelope expiry/revocation, source wakes,
target/incarnation changes, capacity/pruning, corruption and fixture-secret exclusion.
These tests, both required independent exact-head families and green CI are
prerequisites, not results of this design PR. The issue's atomic occupied-slot
work and relay-server changes remain out of scope.

## Small buildable slices and writer windows

Each estimate is **unmeasured WHOLE additions plus deletions**, including tests
and docs, below the issue's 400-line soft cap. Split again if actual counts do
not fit. Every behavioral cut starts with focused failing tests. New filenames
below are proposed; integrate existing helpers instead when the ruling binds one.

1. **Gate prerequisite, target 180.** Reconcile R-ON before adding anything.
   If still missing, preserve default true (absent true, explicit false rollback)
   in setting parsing in
   `src/AgentBridge.HomeAssistant/HaSettings.cs`, `src/AgentBridge.Host/HostSettings.cs`
   and `src/AgentBridge.Host/Program.cs`; existing
   `tests/AgentBridge.HomeAssistant.Tests/SettingsTests.cs` and
   `tests/AgentBridge.Host.Tests/HostSettingsTests.cs`.
   Test absent/false/unreadable parsing. Keep route changes inert until the
   custody inspection/reservation seam in slices 2-3 is bound; neither false nor
   parse failure may wire a legacy shortcut. Slices 4-7 must prove both routes'
   gate-transition/restart cases above before integration.
   Overlap: [3454](https://github.com/danswett/agent-bridge/pull/3454) owns Program;
   this requires a released writer window, not a concurrent edit.
2. **Inert store seam, target 280.** `src/AgentBridge.HomeAssistant/DurableInbox.cs`,
   proposed host `DurableReplyIngress.cs`, and
   `tests/AgentBridge.HomeAssistant.Tests/DurableInboxTests.cs`.
   Expose one narrow adapter; tests pin current FIFO, original-entry dedupe,
   bounds, failed writes and separate HA/relay decoding. Pin the relay profile
   path with HA disabled/unconfigured; no production caller.
3. **Inert binding and reservation, target 350.** Proposed
   `src/AgentBridge.Host/DurableReplyBinding.cs` and
   `tests/AgentBridge.Host.Tests/DurableReplyBindingTests.cs`; the ruled shared
   inbox/protected-store adapter. Test immutable authenticated binding, conflict,
   orphan refusal, gate-independent custody inspection, prior-store loss and
   crash/no-replay transitions.
   Existing queue/journal writers must own any composed-store changes.
4. **First relay route and additive result, target 350.** After the ruling,
   `src/AgentBridge.Host/SessionService.cs`, ReplyResult in
   `src/AgentBridge.Protocol/Sessions.cs`,
   `tests/AgentBridge.Protocol.Tests/ReplyTests.cs`,
   `tests/AgentBridge.Host.Tests/ReplyChannelTests.cs`, and
   `docs/protocol/agent-operations.md`. Test secure relay selection, local-pipe
   exclusion, successful/failed admission, queued-not-delivered and explicit-false
   legacy behavior only after proven absence of prior request custody and
   unresolved target predecessors;
   false/unreadable held retry/new-rid responses preserving retained uncertainty
   without the field;
   refusal of queued clear/attachments/progress and dispatch-only take-back/push.
   Overlap: 3454 owns SessionService, 4333 owns Sessions;
   [3892](https://github.com/danswett/agent-bridge/pull/3892)
   owns agent-operations. Do not edit their files before release/integration.
5. **Lite route and acknowledgement, target 350.**
   `src/AgentBridge.Host/Lite/LiteReceiver.cs`, LiteDeliver's ruled ingress seam,
   `tests/AgentBridge.Host.Tests/Lite/LiteReceiverTests.cs` (including wire vectors), and
   `docs/protocol/agent-lite.md`. Test present/absent field, duplicate re-ack,
   failed-write silence, custody-checked explicit-false legacy behavior,
   false/unreadable held retry/new-rid responses preserving retained uncertainty
   without the field,
   unchanged signature/rate/replay refusals.
   Overlap: 3454 and [5301](https://github.com/danswett/agent-bridge/pull/5301)
   own LiteDeliver; 3892 also owns agent-lite. Await their integration.
6. **Readiness and recovery wiring, target 350.** Proposed
   `src/AgentBridge.Host/DurableReplyIngress.cs`,
   the ruled `src/AgentBridge.Host/DeliveryLaneScheduler.Dispatch.cs` wake hooks and
   `tests/AgentBridge.Host.Tests/DurableReplyIngressTests.cs`.
   Test initial idle source, retained wakes, FIFO restart, expired original
   authority/terminal advancement, restored relay-device authorization, exact
   process fencing and uncertain completion.
   Overlap: 5301 owns `DeliveryLaneScheduler.Dispatch.cs`; no second pump.
7. **R-REAL production-seam proof, target 300.**
   `tests/AgentBridge.Host.Tests/DurableReplyIngressTests.cs`,
   `tests/AgentBridge.Host.Tests/ReplyChannelTests.cs` and
   `tests/AgentBridge.Host.Tests/Lite/LiteReceiverTests.cs`, using both actual route
   entry points. Test the failure matrix above with no live session,
   load/soak or host process. Record what became built versus still missing.
   Earlier slices use Part of the issue; only its actual last slice may Fix it.

The one-time open-PR read also found
[4333](https://github.com/danswett/agent-bridge/pull/4333) on reply references,
[5477](https://github.com/danswett/agent-bridge/pull/5477) on app history and
[5463](https://github.com/danswett/agent-bridge/pull/5463) on form focus.
Those parser, app and form files stay outside R-WIRE. Sender receipt work in
[3891](https://github.com/danswett/agent-bridge/pull/3891) and relay receipt work in
[5110](https://github.com/danswett/agent-bridge/pull/5110) remain separate; do not
modify their sender, relay handler or canonical receipt docs for this seam.
The broad carry in [5128](https://github.com/danswett/agent-bridge/pull/5128)
also touches existing canonical docs; later normative updates need a writer window.

## Placement and verification boundary

The coordinator runs in any receiving host that owns the exact local session.
Durable state stays in that host's protected profile, using the existing local
session-custody boundary; no particular VM is a fleet-wide home. Node departure
does not transfer typing authority. A returning host restores only validated
same-account, same-incarnation never-handed-off work. Offline cross-host custody
remains the relay store-and-forward design, not this local inbox.

This PR changes only this note. Run the repository's offline Markdown link and
anchor check on it and check the diff for whitespace errors. No mutation,
runtime RED/GREEN, restart qualification, flag change or receipt is claimed.
