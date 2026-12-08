# One Starting experience for every session launch

Status: **proposal, design only**. Part of
[Starting for all launches](https://github.com/danswett/agent-bridge/issues/1732),
under [daily-use reliability](https://github.com/danswett/agent-bridge/issues/750).
No implementation, automatic retry, new storage or rollout is authorized here.

## Existing decisions and scope

The [accepted contract-only slice](https://github.com/danswett/agent-bridge/issues/1732#issuecomment-6811948763)
adds a fixed starting refusal code and sub-kind, retaining fallback words and
every reply gate. It approves neither a host queue nor automatic client delivery.
The [Product acceptance criteria](https://github.com/danswett/agent-bridge/issues/1732#issuecomment-6774102220)
require visible unsent messages, ordered once-only delivery after a fresh ready
check, and no automatic answer to a trust or permission question.
The [Creative assessment](https://github.com/danswett/agent-bridge/issues/1732#issuecomment-6774102267)
proposes wording, a five-message cap and 60-second / three-minute indications;
those numbers are not accepted policy.

This proposal supplies the missing shared experience for normal launch, resume,
restore, Move, Recycle and a discovered interactive session still starting.
It covers the PWA and Windows app; later clients reuse the same facts and words.
It does not change discovery accounting, Move ownership, launch grants, stopping,
approval eligibility or existing busy-session message queues.
Plain-text held replies come first; attachments retain their existing staging
and expiry rules and are not automatically held by this proposal.

The existing [reply gate](../host-replies.md#before-and-after-typing) is the safety
authority. The [roster contract](roster-contract.md) is the common session-fact
read model, not an input permission. The [roster anchor](roster-anchor.md) owns
identity, attribution and node-loss rules. [Move UI](ui.md) and the
[pending-launch design](agent-launch-scope.md#132-typed-result-and-origin-behavior)
own their progress and person-action contracts; this document adds one shared
startup presentation, not competing lifecycle authorities.

## Facts, identity and producers

The owning host derives startup facts from its launch record, process-bound
discovery, supported agent readiness observations and existing reply gate.
No client, agent, relay heartbeat or display name can set readiness.
Pre-registration cards and pending writes/events wait for the complete
[pending-launch enablement gate](agent-launch-scope.md#13-pending-launches-and-needs-you-2357--1472):
[C1](https://github.com/danswett/agent-bridge/issues/1413), enforce mode, approved
presence and the protected repair/restore gateway. Its missing owner, journal,
clock, replay, binding, start-claim, observer, detector and closure helpers remain
separate [prerequisite cuts](agent-launch-scope.md#136-bounded-implementation-cuts).
This design neither supplies those prerequisites nor permits partial enablement.
Until available, existing registered-session behavior and launch rules remain.

Keep startup lifecycle separate from two other facts:

- The roster activity state remains working, waiting, idle, ending, errored or
  unknown. Do not add Starting to that closed enum or treat unknown as idle.
- Having once been seen ready removes the startup hold; it does not prove that
  the current main input is empty, ready or safe to type into.

Extend the pending-launch projection with observation freshness and the existing
stored episode-start time; expose its existing state/outcome/code/ready-evidence
fields rather than another authoritative stage enum. Discovered starts with no
verified start time show unknown age. Clients use the roster's skew/freshness
rules for age indications, never observation time as a replacement launch time.
Once registration binds an execution, include its canonical session and
activation identity. Until then it is a pending launch, not a fabricated session
or a reply target. Reuse the pending-launch identity and result contract.
The host commits facts coherently; the authenticated roster carries them with
its existing freshness, scope and completeness fences. Clients discard older
revisions and never merge facts from different executions.

Readiness uses the existing agent-specific evidence:

- Copilot: a supported complete main prompt box and footer, without a startup
  question, or the existing positive activity evidence described by the reply gate.
- An agent that registers only when ready: its correctly bound registration.
  Registration for any other adapter does not silently acquire that meaning.
- Resume and restore: only evidence from this attempt's process and its own
  transcript after this attempt began; not old activity or a resume marker alone.
- Claude and Codex: their supported host adapters and the same existing gate,
  never a name, elapsed time or an assumed Copilot screen shape.

Open questions and permission/trust observations take precedence even after
positive activity. A subagent's open question still blocks where the existing
gate blocks it. Unknown observation stays unknown.

The accepted refusal contract uses starting plus unreadable, folder-trust,
startup-question or never-ready sub-kinds, with the existing reason as fallback.
Its wire shape belongs in the protocol slice. Clients must not infer these codes
by matching English text. Only a positively observed question yields Needs you;
unreadable is not proof of a question or a terminal failure.

## Shared stages and transitions

These are proposed presentation stages, not new roster activity states.

| Stage | Who establishes it and what changes it |
| --- | --- |
| Starting | The host has a bound launch/discovered startup with no positive ready evidence and no detected blocking question. Ready evidence advances it; a real question gives Needs you; proven failure gives Not started; loss of trustworthy evidence gives Unknown. |
| Needs you | The host positively observes a startup trust, sign-in or permission question. Only the existing person-answer path can resolve it. After resolution, remain Starting until readiness is observed. Answer expiry alone neither closes the process nor makes it ready. |
| Ready | The host has positively seen this execution ready. Remove the Starting overlay and display its ordinary activity state. Every actual reply still needs current safe input, authorization and question checks. |
| Not started | The host proves no start or never-ready closure of the exact owned attempt. Never infer this from age, an absent row, a follower timeout or an offline machine. Any replacement needs separate authorization and identity. |
| Closed | A verified dismissal or withdrawal before readiness. Say Launch cancelled or Launch withdrawn, not a startup error. Preserve unsent drafts; no automatic replacement. |
| Unknown | The host or client cannot verify the current startup facts, binding or freshness. Keep the last known stage visibly stale; stop automatic dispatch. Fresh coherent facts can restore the stage, never a timer. |

The shared client reducer maps the existing lifecycle as follows; invalid pairs
are protocol errors and produce Unknown, never effects or a replacement launch.

| Authoritative state/outcome | Presentation |
| --- | --- |
| Pending `starting`, without a positive question | Starting |
| `needsPerson`, `answering`, `expired`, with retained positive question | Needs you; expired means the answer deadline passed, not that the process ended |
| `closing`, `reconciliationRequired` | Unknown, or Needs you with a reconciliation warning if a positive question is retained; no new ordinary reply or retry |
| `started` with real session and ready evidence | Ready, subject to current ordinary input/question gates |
| `notStarted`, `exited`, with never-ready proof | Not started; distinguish Launch refused from a genuine startup failure |
| `dismissed`, `withdrawn`, with never-ready proof | Closed, with the actual person/origin action named |
| `closedUnconfirmed`, unreadable readback or unavailable fields | Unknown, even with closed=true; unknown readiness history is not failure or retry proof |
| Native `started`, `waiting-on-person` | Ready only with matching positive ready evidence; otherwise Starting, or Needs you for the retained question |
| Native live `queued`, `starting`, `following` | Starting; queued is a request-keyed card, not yet a reply target. Matching positive readiness or question evidence advances the bound execution to Ready or Needs you |
| Native `pending` response | Use its named live state only with fresh coherent facts; a lost answer or missing state gives Unknown, never permission to relaunch |
| Native `failed restarted` or `failed abort-unverified` receipt | Unknown until exact startup reconciliation; fresh matched execution facts then restore Starting, Ready or Needs you without rewriting the failed receipt |
| Native `refused`, `failed queue-timeout`, or verified never-ready tree exit/abort | Not started only with positive no-start or closure/history proof; otherwise Unknown |

Native live state and immutable command receipts are distinct under
[native-launcher sections 4.1-4.3](native-launcher.md#41-durable-host-launch-queue-2743).
Recovery requires its S4/S5 exact process-tree reconciliation and S6 lifecycle
binding, not a matching title or reused PID. A recovered ready execution may
leave Unknown even while its original failed receipt remains failed. A current
question wins over readiness; missing evidence preserves claims and reservations.

The native launcher's approved startup abort is its separate host-owned safety
path, not an action caused by these display thresholds. Its question/turn checks,
exact ownership and whole-tree exit verifier remain prerequisites. Verified abort
may supply Not started proof; unverified abort keeps identity and reservations.

A later question in an already-ready session is its normal Needs you experience,
not a new Starting episode. A host restart invalidates current input observations;
retained launch history may explain the stage but never authorizes typing.

Normal launches show a request-keyed pending card before registration. Bind that
card to exactly one registered execution without duplicating it. If the binding
is missing or ambiguous, retain an unresolved pending card and do not send.
Manually discovered starts need authoritative process/session binding; do not
invent a pending launch or classify every unrecognised process as a new session.

For Move and Recycle, the existing strip remains the detailed progress view.
The target uses this same Starting overlay until host readiness is positively
seen; an online row or step 5 alone is not readiness proof. The strip's existing
completion contract still gates hand-off independently.
The source's ownership and cancellation rules remain unchanged.
Never redirect a held message from the source to the target, or from an old
execution to its replacement, just because titles match.
Move's source Send prohibition from step 1 wins over the general held-reply rule;
source drafts stay paused. Only unattempted items or proven-no-key items with a
released matching claim generation become Not sent with Copy/Discard when moved.
Other attempted, accepted and uncertain items retain their dispositions, original
request UUID/execution binding, sequence and fence generation. Uncertainty says
**Delivery unknown. Do not send again.** Move completion supplies neither no-send
nor fence-settlement proof and never releases the source target fence, retargets
or replays an item. Only the result/settlement rules below may advance that fence.
The target can hold an ordinary draft explicitly addressed to its exact execution,
but cannot inject or answer before both step 5 and the fresh reply gates succeed.

## What the person sees

Every tile, list row and session header uses one presentation reducer:
an icon plus **Starting**, never colour alone. Use a spinner normally and a
static clock under reduced motion. The header says
**Starting. Not ready for messages yet.** The row replaces the last-message
preview with Starting; history remains intact.

Where no independent Move, ended-session or authorization rule disables Send,
the reply box stays usable and focused. A Send press while Starting creates a
visible unsent item with **Will send when ready**, not a red refusal or a delivered
bubble. The person can edit or cancel an item before dispatch; editing changes
the draft, not a previously attempted request.
Needs you shows the genuine next step beside the normal question UI. It never
turns an ordinary reply into an approval. The person may resolve the question
only where the existing authorization and presence rules permit it.

Machine discovery Loading is a separate machine-level explanation. Genuine
discovery holds retain their real reason and protections. An expected startup
does not clear a hold, suppress its reason or make another session ready.
An offline machine or stale projection says readiness cannot be checked;
an unknown new field from an older host does not enable automatic sending.
Existing manual reply behavior remains available under its existing gates.

## Proposed sender-held messages

**CHANGE requiring acceptance:** use a protected device-local held-draft store,
not a host startup queue. This follows the Engineering proposal but does not
claim that it was approved. It also does not replace the established
[delivery and claim stores](reply-deduplication.md#relationship-to-existing-docs).

A draft belongs to the authenticated account, sender device and exact target
execution, or to the original launch request until its unique execution binding
is proven. It has one logical draft identity, exact content and local sequence.
Only its originating device dispatches it. Other devices see host startup facts,
not those private drafts; copying text elsewhere is a new person action.
There is no automatic cross-device, cross-account or cross-execution transfer.

Persist text only in protected device storage: Windows user-bound protection;
PWA authenticated encryption with a non-extractable device-local wrapping key.
These are proposed new capabilities, not assertions about existing draft storage.
Do not put plaintext in localStorage, logs, roster fields or relay records.
Browser storage is not protection against same-origin script compromise or a
compromised local user. Storage loss remains a disclosed limit; failed persistence
keeps the text in the composer and reports it, never claims a safely held item.
Logout locks/removes account access; explicit discard deletes the held content.
There is no silent age-based deletion.

One device-local transactional dispatcher owns each draft and a shared per-target
drain fence, keyed by account, device and exact session/activation. Atomic store
claims fence PWA tabs; Windows uses its protected store plus an exclusive
per-account OS lock across windows/processes and the same persisted target fence.
Binding a launch-request draft to its execution must atomically join that target's
sequence and fence; ambiguous binding pauses dispatch, never creates a second drain.
Claim the oldest draft and target fence together, recording its draft/request ID
and ownership generation before handoff. A second owner is read-only; lock
contention pauses dispatch with an explicit reason. Persist dispatch intent and request
identity before any network handoff. Recovery of an attempted item is uncertain until its existing
receipt/claim evidence proves the result; an expired tab lease is not no-send proof.
The same conservative rule covers a crash after journaling but before networking:
the draft remains visible and may stay unconfirmed indefinitely if no read-only
receipt lookup is available. Neither lost evidence nor a freed OS lock permits replay.

The target fence remains occupied after receiver acceptance or queue admission
until delivery is confirmed. No tab, window or process may claim a later draft
while that predecessor is in flight, paused or uncertain, even if it owns a
different draft or an owner's lease expires. Recovery reconciles the recorded
predecessor, not the next item. Proven no-key release may allow that same draft
to retry under the rules below; it does not advance the sequence. Only confirmed
delivery, or explicit cancellation/discard after proven no keys, settles the
predecessor. Settle and advance atomically against the matching fence generation;
late callbacks cannot release a successor's fence.

On fresh coherent Ready facts for the same execution, dispatch the oldest item
only if its target fence is held, the normalized roster state/error is eligible
for ordinary delivery, and current input-ready and question facts permit it.
Apply the roster's [closed state and error rules](roster-contract.md#closed-state-error-recovery-and-legacy-mapping):
errored or unknown never permits automatic delivery or queue admission.
Missing, unsupported, partial, conflicting or expired error-support/error evidence
normalizes to unknown; Ready startup evidence cannot override that refusal.
The host rechecks that normalized state/error eligibility and every normal gate
again immediately before typing. Its fresh checks win a race with a new error,
trust question, occupied composer or kill switch. A refusal stops the drain,
never bypasses a gate or clears someone else's draft.

**Prerequisite B, proposed activation-bound reply command:** today's
[ReplyRequest](../../src/AgentBridge.Protocol/Sessions.cs) carries a session ID,
not the sender's expected activation.
[ReplyService](../../src/AgentBridge.Host.Delivery/ReplyService.cs) resolves that
ID's current process; its existing gates cannot prevent an old draft reaching a
replacement between the client's Ready check and receipt at the host.
Both drains require a negotiated command binding the canonical session ID,
expected activation identity, stable request UUID and exact content. Local pipe
and authenticated person-relay ingress must preserve that binding. The receiver
validates the expected activation before any typing claim or outcome-cache
lookup and revalidates the same execution immediately before any key can go.
Missing, stale or mismatched identity refuses before keys; never substitute the
current activation or disclose a replacement's cached outcome. A change after
possible key handoff remains uncertain, never proven no-send. An older host or
unnegotiated command pauses automatic dispatch, with no legacy-command fallback;
existing manually initiated reply behavior stays under its existing gates.
B's receiver-fence cut also owns the normalized state/error check at the final
typing fence for both ingress routes, including late-error refusal tests. It
depends on the roster contract's implemented durable-v1 error producer and
structured recovery observations for the same activation; that design alone is
not a shipped producer. Missing/unsupported evidence remains unknown and blocks
automatic delivery. Both drains wait for that producer and receiver check as
part of B, not just for activation binding or their own client-side checks.

Allocate one stable request UUID before the first handoff, with exact content and
target; preserve it across transports and safe retries. After a proven no-key
release, the receiver alone may reacquire that same key with a new generation
and generation-scoped outcome cache. Never mint a UUID to escape a stored outcome.
Editing after a settled no-key attempt requires an explicit new draft identity,
not reuse with different bytes. Reconnect never creates another attempt.
**Prerequisite D:** implement and test the
[deduplication contract](reply-deduplication.md) cuts 1a, 1b, 2, 3 and applicable 4,
plus local and person-relay `session.reply` integration with that same claim
authority. The cited cuts cover Lite and HA, not the clients'
[SessionService reply ingress](../../src/AgentBridge.Host/SessionService.cs).
Its UUID outcome cache can return an earlier Starting refusal instead of rechecking readiness.
Both client routes must acquire, complete and release matching shared generations,
scope outcome memory to canonical session and claim generation, and retain the
activation/content binding on duplicate comparison. Only proven NoKeysSent may
release; reacquiring the same UUID gets a new generation and reruns fresh gates,
never the previous generation's refusal. Cross-route races must yield one claim,
and stale completion/release must not affect its successor. Both drains wait for
B and all of D; accepted designs alone are not shipped claim/receipt capabilities.
The new starting-refusal path must prove and preserve NoKeysSent through every
conversion before it can release a claim. A fixed reason code alone is not proof.

| Attempt result | Held-draft treatment |
| --- | --- |
| Starting with proven no keys and released matching generation | Remain unsent; wait for a newer fresh Ready observation, then use the same UUID through normal gates |
| Positive trust/question refusal with proven no keys | Pause for the person; no automatic answer; only fresh resolved-question and Ready facts permit a safe retry |
| Other final refusal, including composer-not-empty, rate, busy, unreadable or changed binding | Stop the drain, show Not sent and the real next step only if no keys are proven; no automatic retry or HA fallback |
| Unconfirmed, missing acknowledgement, unknown disposition or expired attempt evidence | Delivery unknown; stop automatic dispatch, never replay or retarget |
| Queued/accepted or delivered | Preserve its existing progress/receipt semantics; never resend |

This intentionally adds no automatic busy/offline fallback to held drafts.
Receipt resolution, if offered, requires the read-only
[status store](https://github.com/danswett/agent-bridge/issues/3926) and
[lookup](https://github.com/danswett/agent-bridge/issues/3875) or their implemented
successors. Without them uncertainty is a disclosed persistent limit.
Do not implement a second independent typing-claim authority.

An acknowledged or receiver-queued attempt is no longer sender-held and is never
resent; it keeps the existing delivery-progress treatment. The initial drain
retains the shared target fence and waits for confirmed delivery before any
owner dispatches the next item. Unconfirmed, lost acknowledgement,
unreadable receipt or expired attempt evidence stops the drain and says
**Delivery unknown. Do not send again.** It never becomes Not sent.
The guarantee is no duplicate typing attempt from automatic recovery, not
exactly-once delivery after an uncertain handoff.

Only a confirmed delivered result removes the unsent treatment as a sent message.
Before-dispatch Cancel removes the draft atomically. Once dispatch may have
started, Cancel cannot promise recall; use existing pending-message actions only
where supported. Restored unattempted drafts stay visible and paused until fresh
target binding and readiness are verified; attempted drafts never replay on reload.

## Slow startup, failure and node loss

**Proposed display thresholds, awaiting acceptance:** after 60 seconds of a known
startup episode, say **Still starting. This is taking longer than usual.**
After three minutes without readiness, say **Still not ready**, with a supported
reason and next step. These are display escalations only. They never release
input, answer a question, stop a process or declare that it did not start.
Use the host's episode time and verified freshness; do not restart the age on
reconnect, duplicate events or client reload. Unknown time displays unknown age.

A proven never-ready terminal failure says **This session did not start**, with
the safe fixed reason; pre-start refusal says **Launch refused** instead.
Unattempted drafts remain **Not sent**, with Copy, Edit or Discard.
A person may choose a new target explicitly; this is never an automatic retry.
Offer Open on the machine only when supported. A Retry action first reconciles
the original launch through its existing authorized request/status path; it
cannot create a second possibly-live launch. Person-required waits and uncertain
launches have no automatic Retry. Keep existing launch deadlines, reservations
and verified-closure rules, including the [native-launcher design](native-launcher.md).

The proposed initial cap is five unattempted plain-text drafts per target on a
device, each within the existing reply-size bound. At capacity, keep new text in
the composer and say **Wait until the session is ready to send more.**
Do not evict earlier drafts. Cap and storage budgets need acceptance before build.

Where it runs: every owning host produces facts; authenticated roster services
distribute them; each person's app renders and owns its private held drafts.
When a host leaves: its execution becomes offline/unknown, dispatch pauses and
no other host inherits it. When the sender device leaves: no other device drains
its drafts. Where state lives: existing host launch/discovery authorities and
scoped roster projections hold facts; protected sender storage holds draft text
and attempt evidence. There is no fixed fleet machine, detached watcher or
relay payload queue added by this design.

## Tests and small buildable slices

Each behavior slice adds focused failing-first tests with fake process, screen,
clock, storage and channel adapters. No live host restart, real prompt answering,
load test or owner-machine experiment is needed. Required acceptance includes
all launch paths, activity without current safe input, open subagent questions,
late readiness, stale/reordered observations, activation changes, older hosts,
reconnect and two-tab races, store failure, uncertain handoff, and reduced motion.
For both local and person-relay `session.reply`, test replacement after Ready,
before claim/cache lookup and during an in-flight delivery before typing: no
old draft reaches the replacement. Test Starting/NoKeysSent release followed by
same-UUID Ready reacquisition, generation-scoped cache results, cross-route races
and stale releases; possible keys never permit release or replay.
For each client drain, test Ready plus usable input with errored/unknown state,
missing or unsupported error support, and absent/expired error evidence: no
dispatch or queue admission. An error appearing after Ready but before typing
must also refuse at the host's final effect fence; B's receiver-fence cut owns
that test on both ingress routes, not either client-drain slice.
Across two PWA tabs and two Windows windows/processes, hold two distinct ordered
drafts for one target. Accept/queue the first without confirming delivery: the
second cannot dispatch, including after owner loss or lease expiry. Confirming
delivery advances once; uncertainty and stale-generation completion never advance.
In both clients, Move after dispatch/lost acknowledgement preserves Delivery
unknown, original attempt evidence and the occupied source fence across reload:
no replay, retarget or sequence advance. Accepted/queued/delivered states remain;
Not sent needs no attempt, or proven no keys plus matching-generation release.

The following are proposed commissioning units, not ready labels or new grants.
Estimates are WHOLE additions plus deletions including tests and dependent docs;
every slice targets less than 400 and splits again if its measured delta exceeds
that reservation. Accept the held-draft mechanism, retention/privacy treatment,
cap and timing choices before commissioning automatic delivery.
Storage and draft-lifecycle cuts may land as disabled foundations, not an enabled
hold feature. Enable Starting Send interception, new held-draft persistence and
**Will send when ready** only with that client's gated drain (20 for PWA, 22 for
Windows), all its implemented prerequisites and accepted policies. Until then,
preserve existing manually initiated reply behavior. Each foundation cut tests
that missing drain enablement cannot accept a held draft or promise future dispatch.
Every cut includes its own transition/failure vectors, not just the final test cut.
Prerequisite P means the complete pending-launch gate and separately commissioned
13.6 helpers above. B comprises a negotiated binding contract (200 WHOLE) and
receiver validation/final-key fencing (300), each with replacement/legacy vectors.
The receiver cut owns final state/error checks and late-error vectors and depends
on the separately implemented durable-v1 error producer/recovery contract above;
it cannot assume today's launch gate supplies that check.
D includes the dedup cuts above plus separate local `session.reply` integration
(250) and person-relay integration (250), each with generation/no-key/cache vectors;
both ingress cuts depend on B and the shared migrated claim ledger.
Use confirmed delivery, not an unnamed receiver-ordering capability, to advance
the initial drain. No parallel dispatch from multiple sender devices is promised;
ordering is the originating device's sequence, not a global order of human input.

1. **Refusal contract, 200 WHOLE; prior accepted contract:** reconcile main, fixed
   codes/fallback words and no-key vectors. Cite completed work rather than rebuild.
2. **Projection contract, 250; P:** extend existing lifecycle identity/freshness/
   episode-time fields and state mapping; test strict/legacy/cross-activation input.
3. **Normal-launch producer, 250; P, 2:** observe existing launch readiness;
   test request-to-execution binding and no duplicated pending card.
4. **Resume/restore producer, 250; P, 2:** current-attempt evidence only;
   test old transcripts, restarts and lost bindings.
5. **Discovery producer, 250; 2:** supported adapter/process binding only;
   test missing start time and genuine holds, without new pending-journal writes.
6. **Question precedence, 250; 3, 4, 5:** integrate supported adapter observations;
   test subagent questions, resolution, expiry and activity without safe input.
7. **Move/Recycle binding, 250; 3, 4, 6:** feed target facts without reassigning
   source drafts; test step-5 versus ready and Send/cancellation precedence.
8. **Roster publication, 250; 2, 3, 4, 5, 6:** host-scoped fact publication;
   test coherent revision and absence/unknown behavior.
9. **Roster relay projection, 250; 8:** preserve scope, identity and freshness
   through list/events; test reorder, disconnect and older-host compatibility.
10. **PWA stage reducer, 220; 7, 9:** derive shared words/age/hold precedence;
    test lifecycle table, skew and stale facts, without new sending behavior.
11. **PWA views, 250; 10:** tile/row/header and strip integration;
    test focus, reduced motion, accessibility and truthful next steps.
12. **Windows stage reducer, 220; 7, 9:** same mapping and freshness vectors.
13. **Windows views, 250; 12:** same words, strip/accessibility/next-step tests.
14. **PWA protected storage, 300; accepted storage policy:** authenticated
    encryption and account-scoped persistence adapter; test failure and key loss.
15. **PWA draft lifecycle, 250; 11, 14, accepted cap:** visible unsent drafts,
    capacity/edit/cancel/reload and safe Move disposition; test no eviction/account leakage.
16. **PWA tab claims, 250; 15:** atomic draft ownership and shared target drain fence;
    test distinct-draft two-tab races, binding, owner loss and no uncertain advance.
17. **Windows protected storage, 250; accepted storage policy:** user-bound
    protection/account separation; test failed writes, logout and recovery.
18. **Windows draft lifecycle, 250; 13, 17, accepted cap:** Move/edit/cancel/capacity
    and OS-lock/target-fence ownership; test distinct drafts across windows/processes.
19. **PWA attempt journal, 250; D, 16:** persist UUID/content/intent before handoff;
    test crash boundaries, same-ID generation release and uncertain recovery/Move.
20. **PWA gated drain, 300; B, D, 1, 10, 19, accepted automatic delivery:** sequential
    state/error/input-gated delivery; test late errors, trust races and target-fence barriers.
21. **Windows attempt journal, 250; D, 18:** same intent/generation/crash/Move vectors.
22. **Windows gated drain, 300; B, D, 1, 12, 21, accepted automatic delivery:** same
    state/error and target-fence/refusal/receipt vectors; no new receiver queue.
23. **Optional receipt resolution, 250; 19, 21, implemented 3926/3875:** read-only
    result lookup; test unknown after restart and no resend on missing results.
24. **Cross-path acceptance, 300; 11, 13, 20, 22:** fake-channel launch/Move/
    Recycle, two-device, host-loss and reload tests; record shipped coverage here.

Work for [discovery Loading](https://github.com/danswett/agent-bridge/issues/118)
and [restart process accounting](https://github.com/danswett/agent-bridge/issues/919)
keeps its own files and safety accounting. This design consumes their truthful
facts; it neither repairs those processes nor substitutes Starting for a genuine
hold. The related [restart-boundary tests](https://github.com/danswett/agent-bridge/pull/5329)
are test-only evidence, not readiness or protected-draft implementation.
