# Form-wait state and remote recovery

**Status: F1 observer implemented; F2/F3 remain proposed. No new action authority.**
Part of [the form-wait issue][issue] and [session launch reliability][epic].
The incident reported a Copilot question form scrolling out of view, a refused
phone answer, messages saying busy, and a Waiting session skipped by the reaper.
This note distinguishes that report from source behavior at the inspected main
commit; it is not a live reproduction or proof of the installed host's behavior.

F1 implementation: `CopilotInputState.ProtectedInput` now distinguishes a single
attributable form, permission, competing prompts, resumed leftovers, no protected
input, and unknown evidence. `ReplyService` implements `IProtectedInputObserver`;
callers supply the current source revision and full process incarnation on every
read. Cold reads populate the existing incremental reply cache. File replacement,
truncation, incomplete reads, changed source/process and undated or pre-process
protected prompts invalidate the diagnostic. Call identity/owner/time stay internal; no form
contents are retained in the summary. `None` is not proof of safe idle.
F2/F3 below remain unimplemented: no sender/wire/client reason, person recovery
hint, reaper annotation or new action is activated by F1.

## Current behavior

The source anchors below name immutable main commit
`fb2b0157a54e97e6709e454a26586d5dbdf4f3a0`.

| Seam | What the inspected source does |
| --- | --- |
| [Question projection][projection] and [Copilot events][events] | Visible pending questions project `Waiting`, not `Idle`. Main/delegate call ownership and completion events matter; a form can stay pending while other work writes output. |
| [Input observation][input] | `CopilotInput` reads the transcript once, then incrementally, tracking open `ask_user` calls, permissions and prompts left across resume. Its public `Asking` is coarse: it does not say which protected input is waiting. Unreadable input is conservatively asking. |
| [Reply checks][reply] | Known questions refuse as `Asking`. A held delivery gate may correctly return Busy first. The Copilot `RequireIdle` check precedes the incremental transcript check, so a transcript-only or delegate ask can instead appear busy. The final effect fence still forbids typing into an ask. |
| [Lite delivery][lite] | A known question refuses new sends with wire code `busy` and internal cause `Question`, including before lane admission. These are already different internal causes, but not an actionable form-specific sender result. Prior authenticated UUID outcomes are checked before new admission. |
| [Submit guard][submit] and [lane screens][screens] | Readiness excludes questions and requires verified safe input. The bounded screen projection is only idle/empty; its coarse non-idle deferral reason is `busy`. An already admitted item may wait through a later question without losing its queue identity. |
| [Form answering][answer] | The person answer path checks exact call, main-agent ownership, schema, current prompt set, process and focused screen before and between writes. Unverified or ambiguous focus is a refusal, not permission to guess focus. |
| [Stop][stop] and [stop prompt check][stop-check] | Current source already supports person-confirmed Stop of an asking session. It rechecks the held process/prompt and does not type `/exit` or Enter into the ask. The confirmation hint is generic; this is not evidence that remote Stop is wholly absent. |
| [Reaper policy][reaper-policy] and [native evidence][reaper-evidence] | The native producer leaves proof-bearing stop intents and role/custody unproved. With readable preservation settings, native rows KEEP for `recorded stop intents unreadable`; complete stop-intent evidence instead exposes `protected or unknown role`, before the state test. With synthetic/proven role/host evidence, Waiting fails freshly-idle; question then precedes custody checks. Preservation/stop-intent overrides retain their existing precedence. |
| [Reaper service][reaper-service] and [host wiring][reaper-host] | The present service emits dry-run receipts and keeps every session. Native wiring has no input-observer dependency. Its event-driven loop and bounded evidence read are not an automatic form recovery service. |
| [Health reducer][health] and [stale policy][stale] | The existing supervisor reducer has `WaitingOnQuestion`; conflicting/incomplete facts are unknown. Stale planning proposes actions for AgentError/Unresponsive, not Waiting forms. Neither reducer nor policy authorizes effects. |

The incident's inability to answer remotely is consistent with the same focus
boundary as [the earlier clipped-form issue][focus-issue]. A pending form is
positive evidence to **block ordinary text**, not evidence that its answer box
is currently visible or that a cancellation can safely be typed.

## Related work and ownership

These are snapshots from the assignment's one batched read, not current-status
claims or dependencies asserted to have merged.

| Related PR and inspected head | Boundary for this work |
| --- | --- |
| [Ambiguous form focus][focus-pr], `6e48edf2f931984944469bf8a7b731c892ac155c` | Owns answer-screen focus hardening, including clipped foreign elicitation and ambiguous headingless lists. Keep those refusals; do not duplicate its screen matcher or relax it to recover a wait. |
| [Bounded busy delivery design][busy-pr], `254f36f25de87ae9ef643e1c1a6623c3fa03c83f` | Owns working-session intake, safe points and queue timing/fairness. It explicitly excludes questions, permissions and ambiguous input. This note supplies protected-form diagnosis, not a new intake exception. |
| [Reaper dry runs][reaper-pr], `20c63f15c3fada9d1445d74c27ba317a5c8cc8da` | Owns stale-planning integration and dry-run intents, not form-specific sender results or person recovery. Its older dependent comparison includes inherited work; do not carry that whole diff. Compose with its eventual receipt boundary. |

None of those inspected scopes fully covers [the assigned issue][issue].
Reuse [message delivery](../message-delivery.md),
[person answers](../host-answers.md), [person Stop](../host-stop.md),
[host lifecycle](../host-lifecycle.md), [session watch](session-watch.md)
and [the supervisor design](session-supervisor.md).
This design adds no competing scheduler, retry queue, lifecycle policy or
automatic replacement launcher.

## Wanted behavior and contract

Keep the session's existing `Waiting` state when its question establishes it.
Add a **diagnostic**, not a seventh lifecycle state or a safe-idle exception.
A transcript-only delegate form not yet reflected in the source snapshot can
block typing while that snapshot says Working; do not falsify the session state.

Proposed fixed reason: `waitingForm`. It means a current, attributable Copilot
`ask_user` call is pending, **not** that the host can answer it. Unsupported form
schemas remain protected forms; their answerability is separately unknown.
Permission/trust, resume leftovers, multiple competing prompts and incomplete
input retain distinct protected/unknown diagnostics rather than being asserted
to be one currently answerable form. Normal generation, delivery-slot contention,
capacity and journal refusal remain their own reasons.

Extend the existing incremental input observation with a small immutable
protected-input summary. Retain call ID/owner and kind internally; do not expose
prompt text, arguments, choices, answers or transcript contents in messages,
logs or lifecycle receipts. Bind each use to the caller's existing full session,
host/source revision and process incarnation. A call ID alone is not identity.
File replacement/truncation, resume, an incomplete read or a changed incarnation
invalidates the summary for actions; absence of a form is not proof of idle.

Do not create a second transcript parser. F1 makes `ReplyService`'s existing
input cache available through a read-only observer interface, declared beside
`CopilotInputState`; it lazily creates cold entries and binds them to the current
source/process, rather than returning absent merely because no reply was sent.
The classification and observer accessor are F1-owned, not concurrent F2/F3 edits.
Unsupported repliers expose no observer: diagnostic unknown, never an idle default.
Preserve `Asking`, `Resumed` and their conservative existing semantics.
At effect time all existing account, grant, kill, custody, prompt and screen
checks still run. A cached diagnostic never authorizes keys or ending.

### Messages and durable offers

For a **new, otherwise authorized, definitely untyped** ordinary reply, or a
Lite send already rejected by its source-question gate, use fixed reason/code
`waitingForm` for an attributable form rather than generic busy. The sender can
say "Waiting on a question form; a person must answer it
or use confirmed Stop." It is a final result for this attempt: no retry loop,
alternate transport, ordinary reply, Esc, Enter or automatic dismissal.
Keep the existing outcome enum; unknown reason codes fail closed, not delivered.
Old hosts may still say busy; old clients must not gain new fallback behavior.

The lane does **not** add a transcript pre-admission read in these slices. A
Working/Idle source snapshot with a hidden delegate form continues to admit and
queue an authorized offer; F1 evidence blocks handoff and explains its deferral,
not a new admission refusal. This preserves working-intake ownership.
If a form opens after admission, retain Queued/Pending and its exact payload,
account and incarnation. Add `waitingForm` to the existing serialized
`queueDeferral.reason` value set and host log; do not add a new session field.
It is not a
target-ended failure, discard, successful handoff or permission to admit a second
copy. Pending/queued/unconfirmed histories remain no-resend evidence. After a
verified person answer closes that exact call, the existing pump rechecks all
normal handoff fences; closing a form alone does not release delivery.

The current [deferral producer][deferrals] only receives idle/empty and calls
`SubmitGuard.Cause`; changing a log alone cannot change this wire projection.
F2 adds a separate read-only reason callback alongside screen readiness. Obtain
the bounded observation outside scheduler locks; carry it to `NoteReadiness`
without changing its safe-input tuple. Amend [the session spec][queue-spec],
vectors and Windows/PWA status facts. The protocol's reason is a string, but its
documented values are a contract. Existing clients preserve/ignore unknown values;
they must never read a new value as ready or enable a recovery action. New clients
show the person-only explanation even when the main status remains Working.
Queue age, deferral expiry and draft-blocking thresholds remain unchanged.

A ready-looking screen does not prove absence of a hidden form. If the final
reply guard returns definitely-no-keys `Asking`, dispatch feeds that result plus
a matching current F1 form observation back into the deferral before returning
Waiting. This feedback must survive `NoteReadiness(..., ready: true)` clearing
the earlier screen diagnostic. Keep the readiness tuple unchanged; never infer
the form from refusal text or relabel a real Busy, unknown or unconfirmed result.
Retain a still-current form-derived reason across ready samples while awaiting
the next reply; clear on newer contradictory evidence or normal expiry, not on
screen readiness alone. Test that the diagnostic does not transiently disappear.

Authorization/identity refusals, stopped lanes and existing-history lookup keep
their precedence. A true busy gate or spent capacity must not be masked as a
form result. Where fresh transcript-only input explains a state refusal, obtain
that observation inside the existing guarded path before settling on generic
busy, without moving or weakening the final key fence.

### Person recovery and lifecycle diagnostics

The authorized person sees Waiting plus the fixed reason and the existing
question/Stop affordances. Answer goes through the existing exact-question
route, including [event-verified clipped forms](../host-answers.md) that pass its
screen/focus checks. Unverified or ambiguous forms, and delegate, resumed or
unsupported forms, still direct the person to the machine. Show the actual
refusal, not a successful recovery.

Confirmed Stop is the existing remote escape when answering is unsafe. Require
the normal person-only confirmation, held process identity and audited Stop
path; do not send an exit command into the form. An expired confirmation,
changed process or unverified end is not success. Stop confirmation is
session/process-bound, not question-bound: a changed form in the same process
does not invalidate a still-valid token. Answer remains exact-question-bound.
Agents, reapers and
watchers gain **no answer, dismiss, confirmation or form-end authority**.
Existing non-form agent lifecycle grants are unchanged.

A general remote **dismiss without ending** is not established by this source
inspection. The answer path's bounded cancellation of its own partial write is
not such a capability. Do not expose a dismiss button or synthesize Esc from
transcript evidence alone. A supported exact-call provider channel, focused
screen proof, person authority and cancellation acknowledgement would all be
needed; that is an explicit lead question, not a promised action in these slices.

Reaper/Stop reporting should record the fixed form reason beside their existing
eligibility/confirmation result. Add an optional, bounded form-diagnostics list
to `SessionReaperEvidence` and `SessionReaperReceipt` in the service file, keyed
by full session/incarnation, without modifying `ReaperDecision.Reason` or policy
record types. This is an additive **local receipt** field, not a session wire field;
preserve the dry-run integration's existing reason consumers. Native evidence
collects the diagnostic through F1's injected observer in the same stable evidence
read. An unavailable/currentness-failed observer yields unknown/absent form data,
never a substitute complete observation. Preserve policy reasons and
and the reaper's 30-minute builder/60-minute reviewer thresholds. A long wait is
not permission to probe, end, dismiss or launch a successor. Form state age is
age of that attributable wait episode, not time since any transcript append.
Unknown episode age stays unknown; no new "stuck after N minutes" threshold.

Use the existing local evidence and receipt/notification seams. A host departure,
source gap or restart makes the diagnostic stale/unknown, not idle or ended.
Other hosts may show the exception but cannot assume custody or terminate the
departed host's process. Retain existing watch episode deduplication and owner
routing; this note enables no new notice transport, timer or owner paging.

## Ordered implementation slices

The [Fleet cap register][caps] currently sets sensitive soft **400 WHOLE**
and hard **460 WHOLE** lines. Estimates below include additions plus deletions,
tests and documentation against each slice's actual merge base; they are
planning budgets, not measured diffs. Each slice targets the soft cap, never the
hard cap. Recalculate before publication, including carried work; split rather
than exceed 400. F1 is implemented as described above; F2/F3 and policy
activation remain proposed.

### F1: shared protected-input classification (estimate 270 WHOLE)

Files:
[`CopilotPrompts.cs`](../../src/AgentBridge.Host.Delivery/Copilot/CopilotPrompts.cs),
[`ReplyService.cs`](../../src/AgentBridge.Host.Delivery/ReplyService.cs)
and
[`ProtectedInputObserverTests.cs`](../../tests/AgentBridge.Host.Delivery.Tests/ProtectedInputObserverTests.cs).

Add the summary and read-only observer interface/accessor to the current
incremental input cache, retaining ownership/kind/currentness without changing
`Asking` or readiness. No wire, UI, reaper or action change. The accessor performs
lazy creation and invalidation; consumers reuse it, not the private `InputOf`
lookup or independent full-file scanners. This is independently buildable first.
Focused fake-transcript tests cover main and delegate asks, an unrecognized
schema, competing permission/ask, exact-call close versus another open call,
resume leftovers and unreadable/truncated input. Assert no clear/idle inference
and cold/warm accessor behavior, invalidation and incremental reuse.

### F2: refusal and queued-wait projection (estimate 390 WHOLE; after F1)

Files:
[`ReplyService.cs`](../../src/AgentBridge.Host.Delivery/ReplyService.cs),
[`SubmitGuard.cs`](../../src/AgentBridge.Host.Delivery/SubmitGuard.cs),
[`LiteDeliver.cs`](../../src/AgentBridge.Host/Lite/LiteDeliver.cs),
[`LiteReplyGate.cs`](../../src/AgentBridge.Host/Lite/LiteReplyGate.cs),
[`LiteRefusals.cs`](../../src/AgentBridge.Host/Lite/LiteRefusals.cs),
[`LaneScreens.cs`](../../src/AgentBridge.Host/Lite/LaneScreens.cs),
[`DeliveryLaneScheduler.cs`](../../src/AgentBridge.Host/DeliveryLaneScheduler.cs),
[`DeliveryLaneScheduler.Dispatch.cs`](../../src/AgentBridge.Host/DeliveryLaneScheduler.Dispatch.cs),
[`DeliveryLaneScheduler.Deferrals.cs`](../../src/AgentBridge.Host/DeliveryLaneScheduler.Deferrals.cs),
[`Sessions.cs`](../../src/AgentBridge.Protocol/Sessions.cs),
[`StatusRules.cs`](../../src/AgentBridge.App.Core/StatusRules.cs),
[`status.js`](../../pwa/js/status.js),
[`AgentLiteDeliveryTests.cs`](../../tests/AgentBridge.Host.Tests/AgentLiteDeliveryTests.cs),
[`LaneScreensTests.cs`](../../tests/AgentBridge.Host.Tests/Lite/LaneScreensTests.cs),
[`CopilotReplyTests.cs`](../../tests/AgentBridge.Host.Delivery.Tests/CopilotReplyTests.cs),
[`SessionStatusTests.cs`](../../tests/AgentBridge.App.Tests/SessionStatusTests.cs),
[`sessions.json`](../protocol/vectors/sessions.json),
[`status.test.mjs`](../../pwa/test/unit/status.test.mjs),
[`protocol.test.mjs`](../../pwa/test/unit/protocol.test.mjs),
[agent-lite spec](../protocol/agent-lite.md) and
[session spec](../protocol/v1-sessions.md). Update [message delivery](../message-delivery.md)
only its directly affected deferral/refusal rows.

`LiteComposition` passes F1's observer to Lite/LaneScreens via the replier's
read-only interface; `LaneScreens` offers a reason separately from readiness.
Carry that bounded value through scheduler call sites to the deferral producer;
do not duplicate scanning or infer it from a non-idle screen. Consume it for
guarded ordinary-reply/source-question refusals, queued diagnostics and client
facts, not new success/state/outcome. Native sender already preserves refusal
codes; no sender retry or fleet-tool edit. `pwa/js/protocol.js` already preserves
string reasons and needs compatibility tests, not a new reader field.
Focused fake source/injector tests cover visible and transcript-only/delegate
forms, true gate contention, permissions/unknown evidence, hidden-delegate lane
admission and a form opening after admission. Assert zero keys, preserved
UUID/payload/history, the wire reason and person-only client facts, including
ready-screen plus hidden-form refusal feedback after the screen diagnostic clears, no
target-ended classification, and normal revalidation after exact-call closure.
Verify stopped-lane, authorization and history precedence and unknown-code
handling; keep the clipped-form and working-intake exclusions intact. Budget
roughly 140 code WHOLE, 200 focused tests/vectors and 50 spec lines; measure,
and return an over-cap implementation for reslicing before push.

### F3: person recovery hints and dry-run visibility (estimate 370 WHOLE; after F1)

Files:
[`StopService.cs`](../../src/AgentBridge.Host.Delivery/StopService.cs),
[`Program.cs`](../../src/AgentBridge.Host/Program.cs),
[`SessionReaperHost.cs`](../../src/AgentBridge.Host/Reaping/SessionReaperHost.cs),
[`SessionReaperNativeEvidence.cs`](../../src/AgentBridge.Host/Reaping/SessionReaperNativeEvidence.cs),
[`SessionReaperService.cs`](../../src/AgentBridge.Host/Reaping/SessionReaperService.cs),
[`StopFlowTests.cs`](../../tests/AgentBridge.Host.Tests/StopFlowTests.cs),
[`SessionReaperNativeEvidenceTests.cs`](../../tests/AgentBridge.Host.Tests/SessionReaperNativeEvidenceTests.cs),
[`SessionReaperServiceTests.cs`](../../tests/AgentBridge.Host.Tests/SessionReaperServiceTests.cs),
[host Stop](../host-stop.md) and [host lifecycle](../host-lifecycle.md).

`Program` injects F1's replier observer into Stop options and reaper host wiring;
the native reader takes that callback. Stop retains its current conservative
full-scan safety check; reuse F1 only for the diagnostic, never replace that
check with cached proof. The service adds the separate receipt list described
above; policy types, eligibility and reason strings stay unchanged. Keep the
fixed reason in host diagnostics and explain it through the existing person
Stop reason text; do not add a new session protocol field or dismissal action.
Compose with the dry-run integration's final seam rather than copying its diff.
Focused fake process/source/clock tests cover unsafe-answer/confirmed Stop with
no typed exit, expired token and process reuse, agent refusal, unchanged KEEP
precedence, stale evidence and restart. Assert no reaper effects, fabricated age
or raw form contents. Check a cold observer and absent adapter, unchanged
`recorded stop intents unreadable` KEEP beside the annotation, and the
`protected or unknown role` KEEP when stop-intent evidence is complete.
Check additive receipt round-tripping.
Existing answer-focus regressions remain required. Budget 100 code WHOLE,
220 focused test lines and 50 documentation lines; measure before publication.

F2 and F3 can be prepared independently after F1, with no concurrent ownership
of F1's observer. Reconcile related PRs' landed seams before each implementation.
Run catalog-selected focused suites, including F2's PWA unit/Playwright and
protocol-vector checks, on an approved/disposable host;
all process/screen/clock scenarios use fakes, never the reported live session.

## Lead questions and completion boundary

1. Engineering/Product: is remote dismiss-without-end required for completion,
   and does the supported CLI expose an exact-call cancellation channel? Until
   proven and separately scoped, offer existing safe Answer/confirmed Stop only.
2. Engineering/Product: approve `waitingForm` as the additive final refusal code
   and read-only queued reason/status facts. A richer phone/roster action card,
   new session field or dismissal capability needs a separately bounded slice.
3. Engineering: assign F3's dry-run receipt seam after [the reaper PR][reaper-pr],
   and retain the supervisor/watch ownership for any later deduplicated notice.
   No notification activation, stuck-age policy or agent recovery grant is implied.

These questions do not block the design-only PR. The issue stays open: this is
**Part of**, not Fixes. Its final implementation slice must demonstrate actionable
form refusal, preserved delivery safety, person recovery and visible KEEP reasons,
then state explicitly whether dismissal is supported or remains separately open.
Until proof-bearing stop-intent and role/custody evidence lands, native reaper
completion proves only a form annotation beside the existing
`recorded stop intents unreadable` KEEP (or `protected or unknown role` KEEP
with complete stop-intent evidence), not a form-specific eligibility decision
or an ability to reap Waiting.

[issue]: https://github.com/danswett/agent-bridge/issues/5244
[epic]: https://github.com/danswett/agent-bridge/issues/5292
[focus-issue]: https://github.com/danswett/agent-bridge/issues/5051
[focus-pr]: https://github.com/danswett/agent-bridge/pull/5463
[busy-pr]: https://github.com/danswett/agent-bridge/pull/5462
[reaper-pr]: https://github.com/danswett/agent-bridge/pull/5128
[caps]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md
[projection]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Core/Parsing/SessionState.cs#L123-L134
[events]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Core/Parsing/CopilotParser.cs#L644-L668
[input]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Delivery/Copilot/CopilotPrompts.cs#L5-L70
[reply]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Delivery/ReplyService.cs#L480-L585
[lite]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Lite/LiteDeliver.cs#L139-L190
[submit]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Delivery/SubmitGuard.cs#L29-L70
[screens]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Lite/LaneScreens.cs#L19-L75
[deferrals]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/DeliveryLaneScheduler.Deferrals.cs#L20-L38
[queue-spec]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/docs/protocol/v1-sessions.md#L2132
[answer]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Delivery/AnswerService.cs#L739-L801
[stop]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Delivery/StopService.cs#L190-L355
[stop-check]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host.Delivery/StopService.cs#L423-L466
[reaper-policy]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Reaping/SessionReaperPolicy.cs#L45-L66
[reaper-evidence]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Reaping/SessionReaperNativeEvidence.cs#L19-L42
[reaper-host]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Reaping/SessionReaperHost.cs#L7-L15
[reaper-service]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Reaping/SessionReaperService.cs#L39-L125
[health]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Supervision/SessionHealthState.cs#L6-L84
[stale]: https://github.com/danswett/agent-bridge/blob/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0/src/AgentBridge.Host/Supervision/StaleSessionPolicy.cs#L21-L32
