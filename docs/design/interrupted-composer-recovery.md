# Interrupted composer recovery

Design for [composer reachability](https://github.com/danswett/agent-bridge/issues/4791),
part of [messaging](https://github.com/danswett/agent-bridge/issues/728).
Status: design and proposed slices, Dec 5, 2026 PT. No implementation, activation,
native typing qualification, recovery or issue completion is claimed here.

Session-state correction (#6566): lane evidence is independent metadata, never
proof that the session failed. This supersedes the lane-derived `errored` state
and its admission/drain proposals below, without waiving any recovery or input fence.

## Owner decision, Dec 12 2026 (supersedes the lineage gate for these cases)

After sessions c77c98a8, 1905f164, adadae21 and c1ed40b3 wedged with the host's own interrupted text in their boxes
(`composerNotEmpty` at every safe point; nothing could feed or end them remotely), the owner ruled (relayed by the Chief, 13:3x PT):

* **(A) Own stranded text.** The host clears its own interrupted text when the box shows exactly the prefix it
  recorded typing, in that same session process (same PID and start time), and then redelivers the sends. Text
  equality within the same process is sufficient proof of ownership here; the input-lineage producer below is not
  required for this case. A box showing anything else (more, less, other words) is still never touched, and Enter
  is never pressed on a partial prefix. Redelivery runs through the normal lane gates, with the original request
  kept unconfirmed and recorded as cleared, never reported as delivered. Implementation: a follow-up slice.
* **(B) End on an occupied box.** A native end of a session this host's launch record shows an agent started
  (`LaunchService.IsAgentLaunched`) proceeds when the box is occupied or unverified: `/exit` is not typed and the
  process is terminated, as for a session asking a question. A person-launched session's occupied box still refuses.
  An agent's own `fleet end` keeps its existing idle and lane-error fences.
* **Startup settle.** A launch never seen ready waits the same 10 s settle (`LateReadySettle`) when its first
  transcript turn releases it, as one seen ready late already does
  ([#7036](https://github.com/danswett/agent-bridge/pull/7036)).
* **Unreadable stop audit (owner A, Chief 14:3x).** A person's End proceeds when the stop audit cannot be read or
  written and is recorded unaudited, as an HA stop is ([HA gate counters](ha-gate-counters.md)). Why one host's audit
  stays incomplete for good: [#7041](https://github.com/danswett/agent-bridge/issues/7041).

## Owner direction and scope

The [latest owner direction](https://github.com/danswett/agent-bridge/issues/4791#issuecomment-7440724295)
supersedes treating an uncertain composer as a silent deferral. The
[preceding direction](https://github.com/danswett/agent-bridge/issues/4791#issuecomment-7440661035)
permits Enter for this host's proven interrupted type, not arbitrary drafts.
The [incident evidence](https://github.com/danswett/agent-bridge/issues/5062#issuecomment-7436264239)
records an interrupted type followed by a target that stopped receiving.
This is supplied evidence, not a reproduced live test.

The receiving host distinguishes three occupied-composer cases:

| Evidence | Action and visible result |
|---|---|
| Proven own interrupted single-member attempt and execution | At the next existing safe point, finish with one fenced Enter; log `lane recovered` only after observed acceptance. When the whole paste went and only its Enter was withheld (its read-back gave up), that Enter needs the same whole box on two looks at least `ReplyOptions.RecoverySettle` (1 s) apart, and any other look starts the window over (P0, Dec 13: an Enter on the first look landed inside a paste still arriving). An Enter the transcript never records, with ours still in the box, was absorbed: ours stays owned for one fenced clear at idle, after which the send is offered again, never a second Enter. Without a lane, Lite makes the two looks itself (one Enter at most, no clear). Then permit eligible followers once that handoff is settled. |
| Own whole handoff whose Enter went unrecorded (owner decision 2026-12-06) | One more fenced Enter, claimed once, only while one drawn row shows exactly the reserved words and the transcript never advanced; otherwise no keys and `composer-unverified` ([conditions](../message-delivery.md)). |
| Proven foreign draft | No submit, deletion or typing. Keep deferring; roster and PWA card show `lane parked: foreign draft` and the episode's original time. Preserve the existing normalized activity/error; the draft does not itself create an agent error. |
| Unverified ownership, including no write record, mismatch or unreadable screen | No keys. Preserve actual session state and publish independent lane-error metadata under the [roster capability contract](../protocol/roster.md#session-registry-each-machines-sessions). Clients show the lane warning and `clear the input box at the machine`. |

Observation-only recovery wakes cover real admitted pending work and unresolved
interrupted handoffs, including targets latched `Unconfirmed` with no followers.
They must not depend on `HasPending`, dispatch eligibility or proving a safe point;
the current pump's `Wake`/`Current` exclusions cannot suppress these observations.
An episode begins when a fresh composer observation blocks that work or handoff,
or is unreadable. Missing/unreadable evidence escalates independently of key
eligibility; observing never grants keys, dispatch or latch release.
Ordinary UI observations while someone drafts, without a pending delivery, do
not start episodes unless an interrupted handoff remains unresolved. A positively
busy target remains a normal busy deferral until a safe point; unreadable evidence
is not positive busy proof. Missing proof escalates immediately, not after the old
two-minute draft threshold: the owner explicitly forbids silent parking.

An empty composer is a separate positive observation, not a fourth occupied case.
It permits the normal queue path only after all normal fences pass. Clear the
lane's error only after a fresh positive empty observation and the episode drain below;
do not clear another error, a possible handoff, or a different execution.
Never interpret missing fields, an elapsed timer or a heartbeat as recovery.

This changes the [roster error mapping](roster-contract.md#closed-state-error-recovery-and-legacy-mapping)
specifically for this owner's lane-parked exception: `not-responding` may use
category `other`, code `lane-parked` and the newly allowed closed `reason` member
`composer-unverified`. Amend normalizer rule 3 for exactly this tuple; no other
pair admits `reason`. Add `errorSupport:durable-v2` for the extended shape,
retaining durable-v1 handling. Old consumers normalize unsupported v2 to unknown,
not healthy; upgraded consumers use the exact tuple. The schema slice must update
the canonical inventory, ordered mapping and vectors together. The six-state
set is unchanged. No raw screen, draft, message or hash is public.

## Existing implementation and overlap

Source baseline:
[3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9](https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9).
The [delivery contract](../message-delivery.md) owns queue custody, ordering and
uncertainty; [host replies](../host-replies.md) owns adapter and person-clear rules.
This document owns the new interrupted-type exception, not a replacement queue.

| Existing seam | What exists and what is missing |
|---|---|
| [InjectionResult](../../src/AgentBridge.Host.Delivery/Contracts.cs), [worker evidence](../../src/AgentBridge.Host.Delivery/Windows/WorkerInjector.cs) | Count, fingerprint and submit evidence exist for a two-send text/submit plan. Claude chunk plans do not satisfy that evidence reader's supported shape. A chunk-aware record is required; never infer progress from a log's planned character count. |
| [AgentReply](../../src/AgentBridge.Host.Delivery/AgentReplies/AgentReply.cs) | Claude uses bounded chunks with pauses, Enter on the last chunk. A burst is not an atomic transaction; a later screen check can stop after earlier chunks. |
| [ReplyService](../../src/AgentBridge.Host.Delivery/ReplyService.cs) | One narrow Copilot cleanup clears a proven single-row prefix inside its original slot, without Enter. It is not cross-attempt Claude recovery or ownership storage. |
| [Handoff](../../src/AgentBridge.Host.Delivery/ReplyService.Handoff.cs) | Paste and submit are separately fenced. A possible handoff stays uncertain; exact full-message confirmation must not become prefix matching. |
| [Deferrals](../../src/AgentBridge.Host/DeliveryLaneScheduler.Deferrals.cs), [SubmitGuard](../../src/AgentBridge.Host.Delivery/SubmitGuard.cs) | Coarse deferral and delayed draft blocking exist. Neither proves foreign authorship nor publishes the owner's structured lane error. |

One batched PR read found no open interrupted-recovery design for 4791 and no
PR attributed to ENG5-DESIGN-COMPOSER-4791. Merged
[4796](https://github.com/danswett/agent-bridge/pull/4796) handles a labeled Claude
top rule; [5295](https://github.com/danswett/agent-bridge/pull/5295),
[5297](https://github.com/danswett/agent-bridge/pull/5297) and
[5299](https://github.com/danswett/agent-bridge/pull/5299) supply shared guards,
draft deferral and adapter mappings, not this recovery.

Active overlap, from that same read:

- [5301](https://github.com/danswett/agent-bridge/pull/5301) owns shared adapter,
  composer, ReplyService, worker, dispatch and LaneScreens integration.
- [5309](https://github.com/danswett/agent-bridge/pull/5309) owns sender attribution
  and `docs/message-delivery.md`; [4333](https://github.com/danswett/agent-bridge/pull/4333)
  owns session protocol/reply references.
- [3973](https://github.com/danswett/agent-bridge/pull/3973) owns legacy Claude
  held slots, Lite gates and restart handling.
- [3339](https://github.com/danswett/agent-bridge/pull/3339) owns own-residue
  clearing and its existing test file; do not transplant or replace it.
- [4892](https://github.com/danswett/agent-bridge/pull/4892),
  [4897](https://github.com/danswett/agent-bridge/pull/4897) and
  [4899](https://github.com/danswett/agent-bridge/pull/4899) overlap backlog
  producer, roster/protocol and PWA card files.
- [5152](https://github.com/danswett/agent-bridge/pull/5152) owns the Windows queue
  view; [5384](https://github.com/danswett/agent-bridge/pull/5384) owns fresh-UUID
  pump release after uncertainty.
- [5462](https://github.com/danswett/agent-bridge/pull/5462) owns
  `docs/design/busy-session-delivery.md`; its safe-point and receipt proposals
  do not grant recovery Enter or draft clearing.
- [5478](https://github.com/danswett/agent-bridge/pull/5478) owns
  `docs/design/keeper-clear-and-send.md` for person-enrolled keeper deletion.
  Foreign/unknown drafts here remain untouched; keeper escrow is not needed
  for this no-deletion exception and is not bypassed.

This cut changes none of those PRs' files. Later integration must obtain a
non-overlapping writer window from Engineering; an old snapshot is not custody.
The hypothetical classifier below is new files only, not a fix or rollout.
Step B is not taken: a meaningful first functional cut needs proof production,
write evidence, effect fencing and observable error recovery across occupied
files. It cannot fit 460 WHOLE as one safe, non-overlapping integration.

## Proof before Enter

The first implementation is explicitly **single-member-only**. Persist the original
injection attempt UUID and its complete ordered reservation list (exactly one
member UUID), authenticated sender/class, framing identity and execution/settings
fences, distinct from the recovery claim UUID. Missing or multi-member reservations
are unverified: no recovery Enter, manual-clear settlement or latch release.
For such attempts every reserved member stays durably `unconfirmed` and non-replayable, including
members beyond the written prefix. General batch recovery needs a later whole-attempt
design with per-member acceptance/settlement; text equality never narrows a batch.

Record the exact request, target activation, PID/start time, adapter, original
typed text, confirmed written prefix length/fingerprint, transcript boundary,
submit disposition and proof the previous injector can no longer act.
These are receiving-host facts; callers cannot supply or serialize them.
Retain the original admitted sender/account and current settings/kill fences.
No host record or inability to establish an execution means unverified.

Require a fresh complete recognized composer in a safe text mode. Match its
entire reconstructed content to exactly the recorded written prefix, including
framing and spaces. Verify the prefix fingerprint against the original text.
This is not "starts with the same message": trailing words, shortened text,
changed whitespace, hidden characters, lossy wrapping, attachment placeholders,
an incomplete surrogate pair and ambiguous paste blocks are unverified.
A matching hash alone does not prove authorship or permission to press a key.

Ownership additionally requires a same-execution uninterrupted input lineage
from the host's write to the current observation. If a trusted input observer
positively identifies someone else's current draft, foreign wins even if its
text matches the old host text. A mere mismatch, absence of a record, or lack
of observed input is NOT foreign proof. Missing lineage is unverified.
Existing screen readers alone do not produce that lineage. This design does not
claim a feasible input-lineage producer yet: cases 1 and 2 are blocked until
Engineering selects and verifies one; the present baseline can implement only
the explicit unverified case. A host-exclusive typing slot excludes concurrent
host writers, not a person's terminal input, so it is not sufficient proof.
Slice 3 starts with a feasibility gate and a separate named producer design,
not an assumed observer. Failed feasibility keeps proof-dependent own/foreign
paths disabled; slices 5-7 may independently deliver the unverified-only visible
error and positive-empty drain recovery under normal gates. Until that separate
path ships, the owner's no-silent-parking requirement remains unmet.

Reuse the existing typing slot and effect fences: account, sender authority,
target PID/start/activation, launch holds, G5, elevation, stop/kill, mode and
questions/permissions/trust. Recheck before Enter; no question is answered.
Queueable recovery waits for the existing safe point, not output silence,
tool completion, elapsed time or merely an empty-looking footer.
Never append the suffix, clear, press Escape/Ctrl+C, or bypass an unknown worker.

The owner's Enter may submit only a partial message, meaning a recorded prefix
strictly shorter than the complete authorized text. That is NOT proof the whole
message was delivered. An interruption after all text but before Enter instead
retains normal request-bound exact full-message confirmation: confirmed complete
delivery may become delivered, never `partial-prefix-submitted`. Without that
confirmation it stays unconfirmed. A consumed shorter prefix leaves the original
full delivery unconfirmed and retained, never automatically replayed under its
old or a fresh UUID. Record the accepted
prefix as partial recovery, once. Release only its target handoff latch after
durably recorded positive acceptance/non-replay disposition and no unresolved injector;
new eligible followers may then drain without resubmitting the original.
Acceptance is not a successful key write or an empty screen. An adapter without
request-bound acceptance proof stays unverified; copied text cannot settle it.
This is a proposed explicit exception to the current restart-only Unconfirmed
latch in `docs/message-delivery.md`, not permission under today's contract.
That document must be amended in slice 5 after its writer window is free.
For strictly shorter accepted prefixes, authenticated original-UUID status remains
`unconfirmed` with the fixed reason `partial-prefix-submitted`; it never becomes
delivered or a replayable queued item. Preserve status and idempotence through
existing retention/expiry horizons; followers do not change that original outcome.
Engineering must settle whether
adapter evidence can bind prefix acceptance before implementing latch release.

Reserve the recovery claim before Enter, keyed to the original injection attempt and
execution. A possible Enter, timeout, process replacement, failed post-key
journal write or unknown acceptance never permits a second Enter. The one
exception is the owner-approved Copilot Enter (OWNER DECISION 2026-12-06 15:1x PT:
"the host may press ONE more Enter on its OWN fully typed text ONLY when the composer
holds EXACTLY its reserved words, after a transcript re-check, claimed once per attempt"):
a whole handoff whose Enter went but whose prompt was never recorded, pressed once only
while one drawn row shows exactly those words and the transcript has never advanced;
its exact conditions are in [message delivery](../message-delivery.md).
Concurrent recovery and normal drain cannot claim the same slot.
`lane recovered` is emitted once for the settled attempt, not each heartbeat.
Logs contain opaque request/target IDs, fixed reasons and counts only.

## Placement, persistence and visible state

Recovery runs in the existing owning host, on any admitted machine, not a
machine-specific helper or a second pump. Reuse the protected queue payload's
existing retention, not a new durable text copy. Keep bounded proof text/lineage
in host memory only, within that payload's size/expiry limits. Release proof
references on settlement, foreign/unverified invalidation, expiry, kill, target
end/replacement, node departure and host shutdown. Do not promise zeroization
of immutable managed strings. Attempt dispositions are durable and content-free;
full/unsupported storage refuses recovery and shows unverified.

A host restart does not recreate ownership from composer equality. Persist
attempt disposition and lane errors under the roster's durable activation/
revision contract. Revalidate the same surviving execution; missing lineage
after restart remains unverified. A departed node never transfers Enter
authority or replay permission to another host. Existing host-local queue
durability is not a promise of fleet-wide payload recovery. Authenticated
roster consumers show stale/offline/unknown, never a cleared error.

Proposed additive optional `laneParked` metadata carries a closed reason
`foreign-draft`, `composer-unverified` or `retry-stalled`, `since` and its observation revision.
Explicit `laneParked:null` means recovered only with the same activation's newer
durable revision, committed after positive empty plus drain; omission is unknown.
Retain that null/revision under the roster's existing retention horizon, including
restart and publication. A new park supersedes it; kill, revocation, departure,
replacement or stale/offline evidence invalidates its healthy interpretation.
Schema and vectors cover parked, recovered-null, absent/legacy and stale revisions;
consumers reject older replay, never infer recovery from `error:null` alone.
Use same-account metadata sharing and freshness gates; no draft text, prefix or digest.
Unverified also sets the durable error and derived errored state atomically.
Keep that error visible through the episode drain after an empty observation;
clear only this episode after successful drain and explicit recovery commit.
Persist the first park's FIFO admission cut; drain its never-handed-off items by
delivery or reported durable drop. Later offers retain normal admission gates
(errored refuses, foreign-draft queues), cannot extend the cut and may outlive null.
An unrelated error, stale observation or replacement activation stays untouched.
PWA displays an instruction and no agent permission. (Owner P0, Dec 14, supersedes the
earlier "no remote-clear button": a pinned person may clear the box from Details,
`session.input.clear` in v1-sessions.md, confirming any words that are not a doorbell.)
To avoid an errored-state/drain deadlock, slice 5 must define a narrow recovery
transition for already admitted items in this episode: fresh proven empty,
normal underlying safe-point evidence and every effect fence still required.
Only this lane error may be bypassed for that transition, never new admission,
an unrelated agent error or consumer metadata. Default errored refusal remains.
The observation-only path must also handle manual clearing after an unverified
interrupted handoff, without requiring prefix acceptance. Require a fresh complete
recognized empty composer at a normal safe point, the same execution, all fences,
and proof the original injector can no longer act. Before releasing only that
target's dispatch latch, require the single-member attempt binding above and
durably retain its member UUID as `unconfirmed` and
non-replayable; do not claim its text was accepted or change its delivery outcome.
Only never-handed-off admitted followers may drain, each through normal fences.
No followers means the drain is already empty, not that the original was delivered.
Clear this episode's error only after that drain and an explicit recovery commit.
Missing evidence or a failed journal write keeps the latch/error; manual clearing
alone is insufficient. This is a second proposed latch exception for slice 5's
canonical contract amendment, not permission under today's restart-only contract.

## Chief addendum: empty-composer park, retries and backlog

The [second incident](https://github.com/danswett/agent-bridge/issues/4791#issuecomment-7441831972)
reports an empty Chief composer, 305 queued messages and no agent submit attempts
after 07:29 PT while person replies still typed. This is supplied evidence, not
a diagnosis or a reason to restart and replay the queue.

At **every existing safe-point notification**, reevaluate each parked target with
pending work or an unresolved attempt, even if `HasPending`/dispatch eligibility
excludes it. Route offer, session/idle change, fresh screen, capacity-return and
bounded retry-timer wakes through the same observation path; wakes are not safe
points themselves. Deduplicate one in-flight retry per target, never discard a
new safe-point revision arriving during it. Log **every retry** with a named
trigger and fixed result reason (`busy`, `screen-unreadable`, `composer-unverified`,
`foreign-draft`, `attempt-unverified`, `fence-refused`, `capacity-wait`,
`journal-failed`, `draining` or `recovered`), opaque IDs/revision and counts only.
This audit is separate from the existing rate-limited screen diagnostic.
Map foreign proof to `foreign-draft`, unknown composer/attempt (zero followers/batches
included) to `composer-unverified`, and empty-box stall/fence/capacity/journal refusal
to `retry-stalled`; logs retain detail. Empty unresolved attempts say `awaiting verified
attempt settlement`, not clear again. Preserve existing errors until episode recovery.

A fresh recognized empty composer with pending work but no dispatch progress
marks `retry-stalled`; absence of submit logs alone is not empty or safe proof.
Retry at that same safe point after normal fences, without ownership lineage
needed for an empty box. An unresolved attempt still requires the single-member
manual-clear settlement above, dead-injector proof and durable non-replay outcome
before followers drain. Unsupported batches remain unconfirmed/parked. A failed
retry retains the reason/time and next observation wake, not an indefinite silent
latch. Clear parking only after the persisted episode cut drains and the
revision-bound recovery commit; do not bypass unrelated errors or a stopped pump.

**Proposed backlog bounds, not an admission ceiling:** cap all lane dispatch at
**3 messages per distinct safe point**, including a recovery Enter's member,
plus existing **16 KiB framed burst** and shared **six agent handoffs per target/minute**
limits. Recovery Enter and each agent-containing drain spend one current handoff
slot; owner/system-only unchanged. Retain excess FIFO, not self-wake bursts; preserve precedence.
The 3-item cap persists after recovery; the existing oversized-single exception
to 16 KiB remains, subject to composer sizing, never permitting multiple members.
For never-reserved, explicitly supersedable informational updates only, propose
**30-minute expiry from original admission** and newest-wins coalescing by
authenticated sender + target activation + class + explicit topic key. Missing
keys are not coalescible; sender identity alone cannot discard unrelated work.
Commands, rulings, questions, receipts and possibly handed-off members are never
expired/coalesced by this rule. Unconfirmed items never enter the replay window.
Before removing an eligible stale/superseded item, durably commit its UUID's
`failed:expired`/`failed:superseded` outcome, preserve idempotence/retention and
report the dropped count/reason to its authenticated sender and the PWA.
Journal failure drops nothing and parks visibly; no text or generated summary
is public. Apply the same bounds after restart; clock uncertainty holds expiry.
This is a CHANGE to the canonical queue contract requiring its own gated slice,
not a restoration of the removed 50-item ceiling or permission to evict other work.

PWA card and machine view show **`lane parked: <reason>` next to the queued badge**,
including zero followers with an unresolved attempt. Use fixed readable reasons
and the episode time, accessible without colour alone; stale/unsupported metadata
says unknown, not recovered. Remove the label only on the explicit newer null.

Focused fake tests: every safe point retries (including an in-flight wake race,
no followers and `HasPending:false`); each refusal logs its reason; empty park
recovers without restart while foreign/unknown composers receive no keys; batch
and failed settlement never release the latch; 305 queued items drain at most 3
per safe point, current handoff limits and a finite episode cut despite later arrivals;
expiry/coalescing preserve protected items, FIFO, sender reports,
restart idempotence and failed-write custody; PWA shows badge/reason together and
accepts recovered-null while rejecting stale, revoked and replacement revisions.

**Open owner questions:** approve/tune the dispatch cap, informational expiry and coalescing
(not yet decided); whether partial-prefix submission is acceptable for every
message class; whether any manual disposition of unsupported batches is desired.
No agent may choose those answers. Input-lineage feasibility and request-bound
acceptance remain Engineering technical gates, not assumed owner decisions.

## Numbered implementation slices

Each estimate includes fake tests and canonical documentation updates. Estimates
are not measured admission: measure additions plus deletions at the actual base.
Sensitive soft 400 / hard 460 applies; split before exceeding the hard cap.
Existing overlapping files below are future file lists, not current custody.

1. **Inert classifier, 250-350 WHOLE.** New
   `src/AgentBridge.Host.Delivery/ComposerRecovery.cs` and
   `tests/AgentBridge.Host.Delivery.Tests/ComposerRecoveryTests.cs`.
   Classify supplied host-only proof and expose coarse error/parked projection.
   No observer, persistence, caller, keys, roster producer or activation.
   Fake tests distinguish own/foreign/unverified, exact prefix/fingerprint,
   unknown submit, stale execution, unreadable/empty and missing lineage.
2. **Chunk write evidence, 300-400 WHOLE.** Existing
   `src/AgentBridge.Host.Delivery/Windows/WorkerInjector.cs`,
   `src/AgentBridge.Injector/Program.cs`; new
   `tests/AgentBridge.Host.Delivery.Tests/ComposerChunkEvidenceTests.cs`.
   Preserve honest unknown progress and submit outcomes across interrupted
   Claude chunks, key-down partial writes, cancellation and worker loss.
   No recovery caller; two-send evidence must retain its existing behavior.
3. **Ownership feasibility, producer and bounded storage, split as needed.**
   First identify an adapter-specific trusted observation source and demonstrate
   host versus person input and invisible edits with bounded fake fixtures.
   No observer currently meets this contract; return for an Engineering ruling
   if feasibility fails. A separate producer design must name its source files
   before coding, rather than quietly weakening ownership to text equality.
   Proposed new
   `src/AgentBridge.Host.Delivery/ComposerOwnership.cs`,
   `tests/AgentBridge.Host.Delivery.Tests/ComposerOwnershipTests.cs`; later
   wiring in `src/AgentBridge.Host.Delivery/ReplyService.cs`.
   Bind trusted input lineage, process and original request; unavailable
   lineage remains unknown. Memory-only proof and content-free durable attempts need
   separate storage tests for full/write-failed/restart/replacement cases.
4. **One-shot recovery transaction, 350-400 WHOLE.** New
   `src/AgentBridge.Host.Delivery/ComposerRecoveryService.cs`,
   `tests/AgentBridge.Host.Delivery.Tests/ComposerRecoveryServiceTests.cs`;
   existing `ReplyService.cs` only after its writer window is free.
   Reserve, re-fence and Enter once; fake interruption, foreign edit, question,
   kill, stale process, concurrent claims, unknown acceptance and crash cases.
   No automatic activation until slice 5 and visible-state slices are complete.
5. **Safe-point drain and settlement, split into <=400-WHOLE cuts.**
   Existing `src/AgentBridge.Host/DeliveryDispatchPump.cs`,
   `DeliveryLaneScheduler.Dispatch.cs`, `DeliveryLaneScheduler.Recovery.cs`
   and `Lite/LaneComposition.cs` under that Host directory; new
   `tests/AgentBridge.Host.Tests/ComposerRecoveryDrainTests.cs`; existing
   `docs/message-delivery.md` and `docs/host-replies.md` for explicit exceptions.
   Bind exact original attempts and acceptance, preserve partial uncertainty,
   release only the proven latch, retry never-handed-off followers at a safe
   point, and log recovery once plus every retry's reason. Test FIFO, late consumption,
   single-member-only settlement, no replay, safe-point wake races and no starvation.
   Add observation-only cases for unreadable pending targets and latched handoffs
   without followers, positive busy deferral, complete-text exact confirmation,
   and unverified manual-clear settlement with/without followers and failed writes.
6. **Schema and durable error, separate <=400-WHOLE cuts.** Existing
   `src/AgentBridge.Protocol/Sessions.cs`, `docs/protocol/v1-sessions.md`,
   `docs/protocol/roster.md`, session/roster vectors and
   `docs/design/roster-contract.md`; new
   `src/AgentBridge.Host/ComposerLaneState.cs`,
   `tests/AgentBridge.Host.Tests/ComposerLaneStateTests.cs`.
   Define the additive field and exact kind/code/reason exception together.
   Persist episodes/recovery revisions; test each owner's state, unsupported
   producer, restart, stale replay, recovered-null retention/revocation and clearing
   only after empty plus drain. Add backlog bounds as a separately gated queue slice.
7. **Roster production and PWA, separate <=400-WHOLE cuts.** Existing
   `src/AgentBridge.Host/Fleet/FleetPublisher.cs`, `FleetPublication.cs`,
   `FleetList.cs`, `src/AgentBridge.Relay/RosterFields.cs`, `pwa/js/protocol.js`,
   `pwa/js/ui/session-card.js`, `pwa/js/ui/sessions-page.js`, `pwa/js/main.js`; new focused
   host roster and PWA lane-parked tests beside their existing suites.
   Verify fixed reason/time next to the queued badge, no content leak, both views,
   legacy/unknown presentation, accessibility and explicit recovery updates.
   No remote-clear action here (the person's own clear is `session.input.clear`);
   fake-only acceptance precedes any activation.

Only slice 1 could fit as new files now, but it is unwired and does not fulfill
a functional owner case; this delivery stops after Step A. Ownership production
and prefix acceptance are explicit technical blockers reported to Engineering,
not new owner approvals or a request to bypass safeguards. Later slices retain
normal independent exact-head review, input, technical, privacy and test gates.
Every introduced safety invariant needs a focused RED-first regression and
mutation evidence on an approved Azure VM. No live-machine typing, test agent
sessions, stress/soak tests, diagnostic dumps or host configuration changes.
