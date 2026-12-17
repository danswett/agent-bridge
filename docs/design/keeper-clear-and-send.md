# Keeper-owned clear-and-send

Design for [the keeper clear-and-send issue](https://github.com/danswett/agent-bridge/issues/2135),
part of [session launch reliability](https://github.com/danswett/agent-bridge/issues/5292).
This document proposes the bounded agent exception requested by that issue.
It implements nothing, enables nothing and gives no agent configuration authority.

The existing [host reply contract](../host-replies.md#clear-and-send-is-wired-804-slice-3b)
owns person-confirmed clear-and-send. This document owns only keeper recovery;
it does not replace that contract, the [agent delivery guards](agent-principals.md),
or the [roster contract](roster-contract.md). Ordinary agent sends still refuse
occupied composers.

## Purpose and boundary

A keeper may recover a stuck composer in a specifically enrolled agent session
without a person using RDP. Recovery means: preserve the complete screen-derived
draft except the named outer-whitespace loss, clear only that composer, prove it
empty, then deliver one newly authorized message.
It is not permission to interrupt work, answer a question, dismiss a trust or
permission prompt, repair a host, restart an agent or change a kill switch.

[Composer reachability](https://github.com/danswett/agent-bridge/issues/4791)
is separate. Its missing-box, unreadable-screen and hint-classification problems
are not evidence of a draft that should be deleted. The open
[multi-adapter queue integration](https://github.com/danswett/agent-bridge/pull/5301)
does not authorize clearing. Neither queued delivery nor an ordinary
`composerNotEmpty` refusal grants this action.

The first implementation supports Copilot's already guarded clear primitive
only. Claude, Codex, multiline drafts and ambiguous soft wraps remain refused
until their reconstruction and clear behavior are independently supported.
No adapter or CLI-version capability is inferred from its name or host version.

## Who owns the action

The receiving host owns every decision and keystroke. The keeper requests
recovery; it cannot supply screen evidence, a person signature, a draft source
or a host verification callback.

A person enrolls a role's targets through an authorized person-facing setting,
default off. The enrollment records the exact target session and process
activation, the exact keeper principal and its activation, the role binding
revision, a finite stuck threshold and the person-authorized policy revision.
This design proposes a five-minute minimum and default; shorter thresholds
refuse. This is a proposed safety bound, not an activated setting.
Enrollment explicitly warns that an abandoned draft in this agent session may
include the person's own text and may be cleared after that interval. The host
does not infer draft authorship from content. Any observed input or progress
resets the interval; an unchanged draft alone cannot grant recovery authority.
A lead may arrange enrollment but an agent lead cannot write this setting.
The host verifies the authenticated caller against that enrollment, not against
a display name, a claimed role, a repository file or a message header.

Enrollment is not a new grant system. Use existing authenticated principal,
launch and policy checks. A replacement keeper, target restart, changed role
holder, expired binding, revoked authorization or uncertain process identity
invalidates the old association. A successor gains no authority automatically.
The person-facing enrollment service may bind an already-approved role policy
to a new execution only through that policy's explicit current authorization;
otherwise the person must enroll the new execution again. This re-enrollment
cost is intentional, not a name-based automatic transfer.
Missing roster support or an unverifiable enrollment means refusal.

The keeper recovery enablement is separate from the existing person-only
`replies.clearAndSend` confirmation policy. Both retain their own default-off
semantics. Enabling one never enables the other. The current account-wide kill
switch and receiving-host policy can always refuse keeper recovery.
An agent cannot enroll a person's non-agent session under an agent-looking name.

## Preconditions: positive evidence of a stuck composer

All conditions below must hold together, again in the host's typing slot:

1. The target is the same live, enrolled agent execution and the caller is
   its current authorized keeper. The role, policy and principal revisions match.
2. The host has continuously observed a complete, nonempty main composer
   with unchanged recoverable content for longer than the enrolled threshold.
   Use host-observed episode time and structured progress evidence, not file
   modification time, a consumer's clock or a sender's assertion.
3. No foreground turn, background tool, shell or delegate is running.
   Neither transcript nor screen shows a question, approval, permission or trust
   prompt. Unknown attention, background state or idle evidence refuses.
4. The supported adapter positively recognizes one complete main prompt box
   and its safe input mode. Shell mode, vim normal mode, multiple boxes,
   an off-screen edge, unreadable screen, placeholders and unverified suggestions
   are refusals, never evidence that the composer is empty or clearable.
5. The host can preserve and return the entire escaped draft within its
   supported bound, without cutting an escape or surrogate pair. It knows the
   source of every reconstructed line break. Uncertain reconstruction refuses
   before any key.
6. No competing reply, answer, clear or pending handoff owns the typing slot.
   The normal launch, G5, read-only, elevation, account and authorization
   checks pass, and a recoverable result and count-only audit can be reserved.

A changed draft, new progress, reconnect gap, expired observation or replaced
process resets the stuck episode; it does not retain an old threshold age.
The [roster's safety freshness](roster-contract.md#view-identity-and-lifecycle)
is a ceiling on advisory evidence, not a replacement for fresh command-side
screen, identity and authority checks. Missing producers are implementation
dependencies, not permission for a keeper to inspect transcripts itself.
An empty composer follows ordinary sending; it is never a successful clear.

## What is cleared and preserved

Clear only the current main composer, not transcript output, queued messages,
attachments, command history, other sessions or a person's non-agent composer.
The recovery request binds the new message, target execution and original
attempt identity. The host binds its observed draft digest and screen rows
inside the slot; a changed draft refuses rather than deleting newer input.

Use the existing screen-derived source decision: outer whitespace that cannot
be distinguished from terminal padding is the named loss. Interior spaces must
remain. Proven soft wraps reconstruct as spaces, not invented hard newlines;
when the adapter cannot distinguish wrapping from original line breaks, refuse.
The initial single-row limit is intentionally unchanged. Do not lift the
500-escaped-character bound merely to make an eight-line draft pass.

Before deletion, commit the complete escaped draft and its host escape marks
as a bounded encrypted recovery result in protected relay-backed storage,
with a durable acknowledgement independent of the receiving host.
This is not the keeper journal. The keeper sees counts and outcome metadata
only; raw draft text never enters agent replies, roster, messages or logs.
When a person-facing result view is present, it shows the literal full
`Cleared: ...` note specified by
[the original person UI design](https://github.com/danswett/agent-bridge/issues/804#issuecomment-6649220075),
including when clearing or subsequent sending failed.
It never renders the draft as Markdown or automatically re-sends it.

The retrieval principal is a currently authorized person in the enrolling
person's account, using a currently pinned approved person device with an
enrolled recovery-recipient key or an authorized person-device key rotation.
A keeper
credential, role holder or enrolling device alone is not retrieval authority.
The person device retrieves directly from the relay, never through a host.
No connected view is required at deletion. This retention/retrieval seam is
missing today and must ship before enabling keeper clearing.
The receiving host's disk must not be the only copy of the draft, its locator
or its decryption material. At enrollment, obtain a durable person-device
acknowledgement of recovery-recipient key custody through the authenticated
person channel (slice 2 using slice 5). Use existing approved person-device
keys, not a new offline recovery key. Before keys, verify that custody remains
authorized, wrap the escrow key for those recipients, and durably commit the
ciphertext, wrapped keys and retrieval metadata. No connected view is required
at deletion time; missing, revoked or unacknowledged recipient custody refuses.
The keeper and relay never receive plaintext or an unwrapped recovery key.
A newly approved device gains no old escrow access without authorized key rotation.
Use bounded protected storage, not a shared TEMP file, plaintext audit or
general message queue. Its admission, quota, expiry and crash-safe publication
must be specified and tested in the preservation slice. Keeper/enrollment
revocation does not erase escrow or remove the account's independent person
retrieval route. A revoked person device cannot retrieve it; another currently
authorized person device in the same account can, until the recorded expiry.
Expiry is suspended while an irreversible attempt remains unreconciled.
Those entries still consume the store's bounded quota; a full store refuses
new clears rather than deleting unresolved escrow.
No revoked device is silently re-approved, and no other account gains access.
If whole-draft recovery cannot survive permanent node loss, refuse before keys.

## Where recovery runs and what survives node departure

Follow [the machine-independent design rule](../contributor-workflow.md#design-notes-nothing-tied-to-a-machine).
The observer and injector run only in the target's owning host; node departure
stops observation and invalidates execution-bound enrollment. No successor
inherits clearing authority, a stuck episode or permission to replay keys.
Durable enrollment revisions, attempt reservations, count-only dispositions,
escrow locators and ciphertext live in protected account-scoped relay storage;
local copies are caches, never the sole authoritative state.
Person-held decryption material remains available independently of that host.
Current authorized recovery recipients can retrieve, authenticate and decrypt
the full result without the departed node. Node loss after reservation leaves
the original attempt unconfirmed, not untouched, even if its final journal
write is missing. Only explicit reconciliation can settle it; retrieving a
draft or moving its storage never transfers execution authority.
Current [blob storage](../protocol/blobs.md) is not sufficient escrow: its
recipient-bound tickets expire and its lifecycle deletes blobs regardless of
unreconciled attempts. Durable escrow retention, key custody and retrieval are
missing prerequisites, not a claim that attachment tickets already provide them.

## One fenced attempt

Within the existing serialized typing slot, reserve the original request and
preserved result, then recheck enrollment, caller, target incarnation, episode,
mode, prompts, draft digest and policy before the first key.
Hold the adapter's clear keys to the exact observed rows and safe footer.
Never use Escape, repeated Escape or Ctrl+C as recovery shortcuts.

After clearing, use a bounded wait for two consecutive positive empty-box reads,
not a fixed 150 ms settle. Retain the existing two-second ceiling and recheck
authority and prompt safety throughout. A nonempty or unreadable read breaks
the consecutive pair. Timeout or a changed fence stops before message typing.

Only then run the existing agent reply path. Revalidate its empty-box and
prompt guards before the message burst, and require the complete composer to
equal exactly the framed authorized message before the chosen submit key.
Keep [input-integrity guards](https://github.com/danswett/agent-bridge/issues/662)
and their [delivery repair](https://github.com/danswett/agent-bridge/pull/700).
Do not convert the keeper into person intent to reuse a person verifier.
No extra Enter, altered message, shell-mode exit or automatic draft restoration
is allowed.

Durably reserve the irreversible attempt before keys. An identical request
returns its recorded disposition without clearing or sending again. A reused
identity with different message, caller, target or activation refuses.
An in-flight, partially cleared, unconfirmed or crash-interrupted attempt is
not replayable, including under a new request identity for the same episode.
Recovery must reconcile its original disposition; inability to prove no keys
went preserves uncertainty and blocks recovery of that target activation,
regardless of keeper replacement. It is not a fleet-wide block. A person may
release it only after retrieving the draft and reconciling the original attempt,
including proof no injector/handoff can still act. An acknowledgement alone
is insufficient. Ending that exact execution and explicitly enrolling a new
one also starts a new scope; the old attempt is never replayed.
Separately, after retrieving the draft, a person may confirm permanent node
retirement, revoke that execution's enrollment and durably fence its relay
reservation to release old escrow/quota. This retention release keeps the
attempt unconfirmed and old activation blocked; it grants no keys or replay.

## Sender outcome, audit and failures

Return the original attempt ID, target execution, fixed reason, cleared character
count when known, clear disposition and ordinary delivery disposition.
Distinguish these outcomes:

| Outcome | Meaning and sender action |
|---|---|
| Refused before keys | No deletion or message typing; report the fixed cause. |
| Clear attempted, message not sent | Preserve the draft and report the stage to the responsible lead/person. Do not automatically use ordinary send to finish this recovery. |
| Queued or pending | Accepted, not delivered. Track the original attempt; never resend. |
| Delivered | The normal reply confirmation proves this message was taken. An empty box alone is not delivery proof. |
| Unconfirmed | A clear or send may have acted; preserve its result and do not retry. |

Journal each admitted use with authenticated keeper identity, exact target
execution, attempt ID, policy revision, time, character count, stage and outcome.
Keep the draft, message text, escape marks and draft digest out of that journal.
Refusals have fixed codes and no content. Reserve audit capacity before keys;
if later audit finalization fails, surface that failure alongside the actual
key disposition, retain the pending record and block this target activation
until the original audit is reconciled. An unavailable shared audit store also
refuses new admissions; it does not imply that other targets had keys sent.
Never rewrite a post-key failure as a no-key refusal.

The person-only preserved result has independent access checks, including on
repeat lookup after revocation. Agents receive no remembered draft even when
they guess an attempt ID. Account or target changes cannot retrieve another
person's result. Turning the feature off stops new effects but does not erase
the original uncertain disposition or person-authorized recovery result.
No host setting, permission card or kill switch is changed by failure handling.

## Built versus missing

Main already contains the Copilot input-box reader, single-row clear primitive,
row/footer fences, two-empty-read bounded wait, full-length pre-key refusal,
and relay person confirmation wiring in
`src/AgentBridge.Host.Delivery/ReplyService.Clear.cs`,
`src/AgentBridge.Host.Delivery/Copilot/CopilotInputBox.cs`,
`src/AgentBridge.Host/ReplyClearWiring.cs` and
`src/AgentBridge.Host/ReplyClearConfirmations.cs`.
The later wired contract in host replies supersedes the foundation section's
historical claim of no production person-confirmation producer.
Source presence is not live qualification or activation proof.

Keeper enrollment/admission, process-bound stuck episodes, a keeper action
that preserves agent intent, node-loss-safe person-only draft retrieval and
count-only keeper recovery audit are not supplied by that person path.
The roster contract also identifies missing composer/progress producers.
Multiline/soft-wrap reconstruction and other adapters remain separate work.
The existing [person refusal PR](https://github.com/danswett/agent-bridge/pull/4275)
and queue integration are not adopted or edited by this design.

## Small buildable slices

Each slice must stay under 400 WHOLE lines, targeting 350 or fewer, including
tests and its update to this canonical document. Split further if
implementation exceeds it. Proposed new file names below are not shipped APIs.
Land inert layers first; no slice enables recovery through a partial contract.

1. **Enrollment policy and admission, 200-300 WHOLE.** New
   `src/AgentBridge.Host.Core/KeeperClearPolicy.cs` and
   `tests/AgentBridge.Host.Core.Tests/KeeperClearPolicyTests.cs`; existing
   `src/AgentBridge.Host/HostSettings.cs`. Test default off, malformed threshold,
   non-keeper caller, person's non-agent target, absent/revoked association,
   role revision and both caller/target activation changes. No effect producer.
2. **Person enrollment service, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperClearEnrollment.cs` and
   `tests/AgentBridge.Host.Tests/KeeperClearEnrollmentTests.cs`; existing
   `src/AgentBridge.Host/LocalApi.cs`. Add a local person-App write/read/revoke
   route, never an agent settings operation. Cache enrollment revisions and
   recipient custody only after slice 5's durable relay acknowledgement;
   Until slice 5 lands, enrollment refuses. Test absent/pending acknowledgement,
   consent to clearing abandoned person-entered drafts, exact activation binding,
   restart/re-enrollment, revoked person device and forged role/name.
3. **Host-observed stuck episode, 200-300 WHOLE.** New
   `src/AgentBridge.Host.Core/KeeperComposerEpisode.cs` and
   `tests/AgentBridge.Host.Core.Tests/KeeperComposerEpisodeTests.cs`.
   Define an explicit input containing draft digest, mode, progress,
   background counts, open asks, identity and original observation time.
   Fake time/evidence tests cover
   exact threshold, draft changes, progress, all background counts, open asks,
   unreadable/missing/ambiguous box and observation gaps. No keeper-side scan.
4. **Host evidence producer, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperComposerObserver.cs` and
   `tests/AgentBridge.Host.Tests/KeeperComposerObserverTests.cs`; existing
   `src/AgentBridge.Host/SessionService.cs` and
   `src/AgentBridge.Host/Lite/LaneScreens.cs`. The host-owned observation loop
   feeds slice 3 from structured session progress/background/asks and the
   existing adapter screen reader. LaneScreens' idle/empty snapshot alone is
   insufficient; produce digest/mode and original timestamps explicitly.
   Test unavailable producers, missing background/progress fields, stale reads,
   interrupted observation and shutdown. Missing trustworthy source fields
   remain unknown and are a prerequisite under the roster contract, not
   permission to synthesize them. No separate keeper timer or transcript scan.
5. **Protected relay escrow service, 250-350 WHOLE.** New
   `src/AgentBridge.Relay/KeeperClearEscrow.cs` and
   `tests/AgentBridge.Transport.Tests/KeeperClearEscrowTests.cs`; existing
   `src/AgentBridge.Protocol/Sessions.cs`, `docs/protocol/v1-sessions.md`,
   `docs/protocol/vectors/sessions.json`,
   `tests/AgentBridge.Protocol.Tests/ProtocolVectors.cs` and `docs/protocol/blobs.md`.
   Define authenticated host commit/reserve/outcome and person enrollment/
   key-ack messages; bind writer auth to the pinned host, account and revision.
   Persist ciphertext, wrapped keys, locators, reservations, enrollment/revocation
   revisions and recipient custody independently of hosts. Test wire vectors,
   pre-key acknowledgement, node loss, writer/account/recipient isolation,
   quota refusal, unresolved retention and retired-node escrow release.
   This is the prerequisite service, not a new grant or clearing executor.
6. **Whole-draft preservation, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperClearRecoveryStore.cs` and
   `tests/AgentBridge.Host.Tests/KeeperClearRecoveryStoreTests.cs`; existing
   `src/AgentBridge.Transport/Blobs.cs`. Define a narrow adapter to the
   prerequisite protected durable escrow service, not a new attachment-ticket
   store. That service must retain account-scoped encrypted escrow, locators,
   reservations and person key-custody acknowledgements independently of a node;
   if absent, this slice remains inert and recovery cannot enable.
   Commit escrow and durable person key custody before keys. Test quota/write failure
   before keys, complete escaped recovery, no agent disclosure, revocation,
   restart and permanent node-loss recovery, missing key acknowledgement,
   interrupted commit and unsupported wrapping/overlength refusal.
7. **Person retrieval route, 200-300 WHOLE.** New
   `src/AgentBridge.Relay/KeeperClearRecoveryApi.cs`,
   `src/AgentBridge.Transport/KeeperClearRecoveryClient.cs` and
   `tests/AgentBridge.Transport.Tests/KeeperClearRecoveryTests.cs`; existing
   `src/AgentBridge.Protocol/Sessions.cs`, `docs/protocol/v1-sessions.md`,
   `docs/protocol/vectors/sessions.json`, with
   `tests/AgentBridge.Protocol.Tests/ProtocolVectors.cs`.
   Own person-device-to-relay retrieve/rotate/release messages and handlers.
   An existing authorized recipient unwraps/re-wraps the escrow key on its device.
   Commit re-wrapped keys only after the new recipient's custody acknowledgement.
   Activation-block release requires retrieved escrow and host proof no
   injector/handoff can act; until slice 9's disposition checks land, refuse.
   Retired-node escrow release requires person retirement, enrollment revocation
   and relay fencing; never lift the old activation block or authorize replay.
   Test keeper denial, guessed attempt IDs, current person-device checks,
   same-account recovery after keeper revocation or permanent receiving-node loss,
   missing/departed recovery recipient, authorized key rotation, expiry suspension,
   premature/unauthorized release, retirement retaining uncertainty/no replay,
   and cross-account denial.
8. **Inert keeper clear transaction, 250-350 WHOLE.** New
   `src/AgentBridge.Host.Delivery/KeeperClearService.cs` and
   `tests/AgentBridge.Host.Delivery.Tests/KeeperClearServiceTests.cs`; existing
   `src/AgentBridge.Host.Delivery/ReplyService.Clear.cs` and
   `src/AgentBridge.Host.Delivery/ReplyService.cs`. Reuse/extract its clear
   primitive without loosening the person verifier. Fake-injector tests prove
   late prompts/identity changes stop keys, slow redraw waits for two reads,
   timeout stops sending and partial/uncertain deletion preserves the result.
9. **Durable attempt and count-only audit, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperClearJournal.cs` and
   `tests/AgentBridge.Host.Tests/KeeperClearJournalTests.cs`.
   Reserve the irreversible attempt durably in the protected relay service
   before keys, link its committed person-only escrow,
   and record count-only outcomes. Test audit unavailable before/after keys,
   crash/node-loss reconciliation without replay, target-activation block scope, person-reconciled
   release, replacement execution, conflicting request reuse and fresh-ID
   replay prevention. No action is exposed yet.
10. **Authenticated keeper action, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperClearAction.cs` and
   `tests/AgentBridge.Host.Tests/KeeperClearActionTests.cs`; existing
   `src/AgentBridge.Host/LocalApi.cs`,
   `src/AgentBridge.Host.Delivery/ReplyService.cs` and
   `src/AgentBridge.Protocol/Sessions.cs` for host-only request/result seams.
   Wire only the verified keeper route after slices 1-9 and existing reply
   guards; no broad clear on ordinary send.
   Test forged host-only evidence, kill switch, exact message before submit,
   no draft in keeper results, duplicate/different requests and unknown prior
   keys blocking a fresh episode request. Do not set person Steer intent.
11. **Person recovery view and qualification, 250-350 WHOLE.** Existing
   `src/AgentBridge.App.Core/ReplyViewModel.cs`; new
   `tests/AgentBridge.App.Tests/KeeperClearRecoveryViewTests.cs`; this document.
   Connect slice 7's authorized retrieval seam in the Windows app, showing the
   complete literal cleared note and separate deletion/delivery states without
   sending the draft. PWA/Apple parity follows in separate UI slices; do not
   claim those views shipped or make them a second keeper-authority path.
   Test no connected view at clear time, later authorized retrieval, expiry,
   revocation and unconfirmed copy. Qualify clear keys and delayed redraw only
   on an owner-approved disposable Azure VM; no load tests, test agent sessions
   or live-host changes. Activation is a separate person-authorized decision.

Source and protocol slices retain the applicable independent exact-head
review, input, privacy and test gates. This design is an earlier slice:
neither linked issue is complete merely because the document lands.
