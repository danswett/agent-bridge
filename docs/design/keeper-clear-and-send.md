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
without a person using RDP. Recovery means: preserve the complete draft, clear
only that composer, prove it empty, then deliver one newly authorized message.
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
revision, a positive stuck threshold and the person-authorized policy revision.
A lead may arrange enrollment but an agent lead cannot write this setting.
The host verifies the authenticated caller against that enrollment, not against
a display name, a claimed role, a repository file or a message header.

Enrollment is not a new grant system. Use existing authenticated principal,
launch and policy checks. A replacement keeper, target restart, changed role
holder, expired binding, revoked authorization or uncertain process identity
invalidates the old association. A successor gains no authority automatically.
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

Before deletion, retain the complete escaped draft and its host escape marks
in a bounded host-owned recovery result reserved for person-authorized access.
This is not the keeper journal. The keeper sees counts and outcome metadata
only; raw draft text never enters agent replies, roster, messages or logs.
When a person-facing result view is present, it shows the literal full
`Cleared: ...` note, including when clearing or subsequent sending failed.
It never renders the draft as Markdown or automatically re-sends it.

The result must remain retrievable through the current person's authorized
channel even without a connected view at deletion time. This retention and
retrieval seam is missing today and must ship before enabling keeper clearing.
Use bounded protected host storage, not a shared TEMP file, plaintext audit or
general message queue. Its admission, quota, expiry and crash-safe publication
must be specified and tested in the preservation slice. If it cannot guarantee
whole-draft recovery for the admitted attempt, refuse before keys.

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
went preserves uncertainty and blocks another clear.

## Sender outcome, audit and failures

Return the original attempt ID, target execution, fixed reason, cleared character
count when known, clear disposition and ordinary delivery disposition.
Distinguish these outcomes:

| Outcome | Meaning and sender action |
|---|---|
| Refused before keys | No deletion or message typing; report the fixed cause. |
| Clear attempted, message not sent | Deletion may have occurred; preserve the full draft result and report the stopped stage. Never present as untouched. |
| Queued or pending | Accepted, not delivered. Track the original attempt; never resend. |
| Delivered | The normal reply confirmation proves this message was taken. An empty box alone is not delivery proof. |
| Unconfirmed | A clear or send may have acted; preserve its result and do not retry. |

Journal each admitted use with authenticated keeper identity, exact target
execution, attempt ID, policy revision, time, character count, stage and outcome.
Keep the draft, message text, escape marks and draft digest out of that journal.
Refusals have fixed codes and no content. Reserve audit capacity before keys;
if later audit finalization fails, surface that failure alongside the actual
key disposition, retain the pending record and block further recovery.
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
that preserves agent intent, crash-safe person-only draft retrieval and
count-only keeper recovery audit are not supplied by that person path.
The roster contract also identifies missing composer/progress producers.
Multiline/soft-wrap reconstruction and other adapters remain separate work.
The existing [person refusal PR](https://github.com/danswett/agent-bridge/pull/4275)
and queue integration are not adopted or edited by this design.

## Small buildable slices

Each slice targets at most 350 WHOLE lines, including tests and its update to
this canonical document, with a strict soft ceiling of 400. Split further if
implementation exceeds it. Proposed new file names below are not shipped APIs.
Land inert layers first; no slice enables recovery through a partial contract.

1. **Enrollment and admission, 250-350 WHOLE.** New
   `src/AgentBridge.Host.Core/KeeperClearPolicy.cs` and
   `tests/AgentBridge.Host.Core.Tests/KeeperClearPolicyTests.cs`; existing
   `src/AgentBridge.Host/HostSettings.cs`. Test default off, malformed threshold,
   non-keeper caller, person's non-agent target, absent/revoked association,
   role revision and both caller/target activation changes. No effect producer.
2. **Host-observed stuck episode, 250-350 WHOLE.** New
   `src/AgentBridge.Host.Core/KeeperComposerEpisode.cs` and
   `tests/AgentBridge.Host.Core.Tests/KeeperComposerEpisodeTests.cs`; existing
   `src/AgentBridge.Host/Lite/LaneScreens.cs`. Fake time/screen tests cover
   exact threshold, draft changes, progress, all background counts, open asks,
   unreadable/missing/ambiguous box and observation gaps. No keeper-side scan.
3. **Whole-draft preservation, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperClearRecoveryStore.cs` and
   `tests/AgentBridge.Host.Tests/KeeperClearRecoveryStoreTests.cs`; existing
   `src/AgentBridge.Host/ReplyClearWiring.cs`. Define bounded person-only protected
   retention/retrieval and expiry before integration. Test quota/write failure
   before keys, complete escaped recovery, no agent disclosure, revocation,
   restart recovery and unsupported wrapping/overlength refusal.
4. **Inert keeper clear transaction, 250-350 WHOLE.** New
   `src/AgentBridge.Host.Delivery/KeeperClearService.cs` and
   `tests/AgentBridge.Host.Delivery.Tests/KeeperClearServiceTests.cs`; existing
   `src/AgentBridge.Host.Delivery/ReplyService.Clear.cs`. Reuse/extract its clear
   primitive without loosening the person verifier. Fake-injector tests prove
   late prompts/identity changes stop keys, slow redraw waits for two reads,
   timeout stops sending and partial/uncertain deletion preserves the result.
5. **Authenticated action and durable disposition, 250-350 WHOLE.** New
   `src/AgentBridge.Host/KeeperClearAction.cs` and
   `tests/AgentBridge.Host.Tests/KeeperClearActionTests.cs`; existing
   `src/AgentBridge.Host/LocalApi.cs`. Wire only the verified keeper route using
   slices 1-4 and existing reply guards; no broad clear on ordinary send.
   Test forged host-only evidence, kill switch, exact message before submit,
   count-only audit, audit failure, duplicate/different requests and a crash
   after reservation. Unknown prior keys must block even a fresh episode request.
6. **Person recovery view and qualification, 250-350 WHOLE.** Existing
   `src/AgentBridge.App.Core/ReplyViewModel.cs`; new
   `tests/AgentBridge.App.Tests/KeeperClearRecoveryViewTests.cs`; this document.
   Connect the authorized retrieval seam, showing the complete literal cleared
   note and separate deletion/delivery states without sending the draft.
   Test no connected view at clear time, later authorized retrieval, expiry,
   revocation and unconfirmed copy. Qualify clear keys and delayed redraw only
   on an owner-approved disposable Azure VM; no load tests, test agent sessions
   or live-host changes. Activation is a separate person-authorized decision.

Source and protocol slices retain the applicable independent exact-head
review, input, privacy and test gates. This design is an earlier slice:
neither linked issue is complete merely because the document lands.
