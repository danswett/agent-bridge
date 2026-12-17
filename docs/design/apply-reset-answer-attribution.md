# Apply reset and answer attribution

Design only, Part of https://github.com/danswett/agent-bridge/issues/3137,
under https://github.com/danswett/agent-bridge/issues/728.
No implementation, runtime qualification or activation is claimed.

## Existing contract and missing slice

[PR 2948](https://github.com/danswett/agent-bridge/pull/2948) shipped the
[Windows sender presentation](ui.md#64-conversation) for
https://github.com/danswett/agent-bridge/issues/2928: capture a display label
at send time, bind it to the actual prompt, and retain it in history.
That presentation remains canonical; this note specifies only its missing
Apply/Answered reset. Main at
[3b8d77fb](https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9)
clears unmatched attribution on Restore, but not when Apply's current
implementation, Swap, replaces the expected words.

The original
[reset hunk](https://github.com/danswett/agent-bridge/commit/93c543f4195bfa2044026bffad78ecb26ee6c9f6)
is evidence, not a patch to replay. Its Apply portion and three dependent
tests were removed from PR 2948; the approved literal-scope revert stays intact.
The stale-answer reports were deduplicated through
https://github.com/danswett/agent-bridge/issues/3365 and
https://github.com/danswett/agent-bridge/issues/3175 into issue 3137.
An old prepared branch is not implementation custody.

## Required behavior

When a successful Apply replaces an arm's word-match state, discard both the
unmatched awaiting flag and its sender label in that same locked transition.
Answered, whether by a person or an agent, must not leave the previous arm
waiting to label text that arrives later. An answer continues its existing
turn; it is not a new prompt and must not label that turn's earlier prompt
with the answerer's name.

Keep the answerer's current driver and principal correct. A reset may be
needed even when the visible driver does not change. A rejected stale
generation operation must change nothing; old completion or restoration
must not clear a newer arm. Preserve Restore's existing invalidation and
its generation guard.

Already matched prompt provenance is different from an unmatched arm:
changing the driver, answering or restoring must not erase or rename the
sender already bound to a prompt. A genuinely new matching send can bind
its own label. A different, unmatched prompt must have no stale agent
origin or label, in live publication and in stored history.
Labels remain bounded, untrusted display text, never identity or authority;
retain existing Windows/PWA origin rendering and sanitization.

## Boundary and file overlap

This slice owns the arm-replacement reset and its driver/live/history
regressions. It does not redo PR 2948's PromptOrigin rendering, label cleaning,
SessionSource label propagation, history format or Restore fix. Read those
paths to verify their behavior, but change them only if a focused regression
proves a directly dependent defect. No protocol, delivery, authorization,
queue admission, key injection, retry, grant or lifecycle change is included.

The likely implementation files are
[SessionDrivers.cs](../../src/AgentBridge.Host.Core/SessionDrivers.cs) and
[DriverTests.cs](../../tests/AgentBridge.Host.Core.Tests/DriverTests.cs).
Read [SessionSource.cs](../../src/AgentBridge.Host.Core/SessionSource.cs) and
[HistoryReader.cs](../../src/AgentBridge.Host.Core/Conversation/HistoryReader.cs)
for end-to-end attribution. The existing owning host runs this logic;
unmatched state is host-run memory and bound labels use existing turn metadata.
Host departure transfers no arm or authority; restart adds no reconstructed
sender inference or new state store.

Overlap snapshot from Dec 5, 2026, 07:40 PT; PR bodies are not exact-head proof:

| PR | Boundary |
|---|---|
| [5309](https://github.com/danswett/agent-bridge/pull/5309) | Direct implementation overlap: SessionDrivers.cs, DriverTests.cs and SessionSource.cs; it owns busy-session exact-word batches and parser evidence. Wait for its integration or an explicit bounded writer ruling before implementation. Do not edit its files in this design PR. |
| [4195](https://github.com/danswett/agent-bridge/pull/4195) | BusyQueue settlement and Lite delivery tests; no planned reset-file overlap. Settlement changes stay out. |
| [5384](https://github.com/danswett/agent-bridge/pull/5384) | Unconfirmed UUID pump/worker fences; no planned reset-file overlap. Handoff recovery stays out. |
| [5301](https://github.com/danswett/agent-bridge/pull/5301) | Multi-adapter queue delivery and shared message/protocol docs; no planned reset-file overlap. Do not edit its shared docs or key path. |

This PR adds only this note, with no file overlap against those four PRs.
Recheck the actual integrated reset behavior before commissioning code:
later attribution work may already satisfy all of issue 3137.

## Sensitive paths and size

Use [quality/merge-rule.yml](../../quality/merge-rule.yml), not directory guesses.
Its current sensitive globs do not directly match the two likely implementation
files, SessionSource.cs or HistoryReader.cs. This assignment nevertheless
requires sensitive handling: soft 400 / hard 460 WHOLE and independent
two-family review; it does not change the evaluator's globs.
Protocol changes would match docs/protocol/** and src/AgentBridge.Protocol/**;
delivery changes would match src/AgentBridge.Host.Delivery/**.
Neither is in scope. The note changes no authorization or merge rule.

The design is one short, docs-only slice below 400 WHOLE.
Reserve at most 250 WHOLE for reset code, focused regressions and the design
update; that is a planning budget, not a measured implementation.
Measure additions plus deletions against the real merge base, including tests
and carried unmerged work. Keep implementation at or below issue 3137's
400-WHOLE requirement, not merely below the standing 460 hard band.
If it will exceed 400, separate the reset plus essential failing unit cases
from dependent live/history regression expansion, each at or below 400.
Never land a reset without its essential regression, or claim completion
before the dependent coverage is green.

## Verification plan

For this design run the repository's offline docs-links check with fragments
where supported, plus a whitespace/diff check. Author self-review is not a receipt.
Implementation begins tests-only RED against its actual fresh base, then one
GREEN implementation head; this note authorizes no deliberately red hosted push.

Driver regressions cover a turn counted before its text: replace the arm through
an agent answer, a human answer and a new arm, then observe different text.
Assert no stale prompt origin or label, without changing the intended driver.
Also cover a reset with unchanged visible driver, a rejected stale generation,
Restore, and preservation of a label already bound before the answer.

Use the existing Codex transcript fixture to separate task-start from prompt
arrival around an answer; compare both live origin/label and history origin/label.
Retain person prompts, ordinary agent sends, same-word distinct prompt records,
launch/resume and existing PromptOrigin tests. Do not treat a label-only assertion
as proof that the agent origin was cleared.

Run only the affected DriverTests and, if rendering changes, the existing
PromptOriginTests. A focused reset mutation must make its new regressions RED,
then be restored before the final GREEN check. Tests use synthetic profiles
and transcripts only on approved Azure VMs, no live bridge, test agent sessions,
load tests or configuration writes. Hosted CI and independent exact-head reads
remain separate gates. Code and complete coverage, not this design, are the
last slice that may close issue 3137.
