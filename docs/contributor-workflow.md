# Contributor workflow

This is the durable reference for claiming work, communicating and handing it off.
Start with [CONTRIBUTING.md](../CONTRIBUTING.md).
[AGENTS.md](../AGENTS.md) owns safety, Git, validation and merge requirements;
this page does not create exceptions to them.
Current role holders and their acceptance links live in
[status: running work](status.md#running-work), not in this procedure.
Outside contributors (pull requests only, no fleet access) may use
[outside-contributors.md](outside-contributors.md) for background. Where it
conflicts, that guide is historical/superseded, not a source of permission:
current AGENTS and the Fleet register control; published heads never rebase or
force-push, and Quality controls PR/body custody and arming; reviewer readers post their own
receipts and statuses, which Quality spot-checks.

## Operational sources of truth

| Record | Owns |
|---|---|
| Canonical issue | Scope, acceptance criteria, priority, accepted implementation owner, dependencies and next action |
| Implementation PR | Exact head, CI, actual review, finding dispositions, unresolved threads and readiness evidence for Quality |
| GitHub Project views, once configured | Filterable indexes over those issues and PRs; not a second plan or evidence of acceptance |
| [#170 root/index](https://github.com/danswett/agent-bridge/issues/170), after verified cutover | Current roles, operating rules and links; not a repeated whole-project inventory or per-PR queue |
| Repository docs and approved designs | Durable architecture, roadmap and decisions; not a minute-by-minute activity log |

[Product, #696](https://github.com/danswett/agent-bridge/issues/696), is the interim
home of the ONE ordered backlog in agent-bridge pending its repo file, managed and reordered by Product.
Reconcile Project 1 to that order; Fleet #251 is a pointer, not a second backlog.
Docs-only PRs use Quality's fast lane. SG Chief of Staff records priority decisions on canonical issues and
owns issue triage, deduplication, routing and escalation.
Keep cross-track dependencies on their canonical issues. Put readiness and
merge/rebase requests on the PR for Quality. Public issue and PR updates work
without private Project access.

## Claiming work

**Exception:** @welshofer and his agents have standing accepted scope for all of
agent-bridge (owner decision, Dec 20, 2026). They skip the claiming steps below and
need no Quality push go; they push their own branches and open their own PRs. Merging
still goes through the merge rule. See [AGENTS.md, Collaborators](../AGENTS.md).

Before editing, read the canonical issue, recent comments, dependencies and linked
open PRs. Record the contributor or agent accepting a bounded scope and the next
deliverable there. If a scope has an accepted owner already, obtain their explicit
agreement to a split or handoff; do not take over their branch, delegates or worktree.
A proposal to change priority goes to Product, not a unilateral relabel.

A suggested owner is **unclaimed** until explicitly accepted. Link the acceptance
receipt; preserve existing delegates and contributor branch ownership. A shared
GitHub account, an unverified checkbox, silence or an old ready packet is not a new
acceptance. If the next action requires owner input, state the precise decision;
do not relabel an already-approved requirement as blocked on design.

An acceptance can be a short issue comment:

```text
I accept <bounded scope> on #<issue>; existing owner agreement: <link, if needed>.
Contributor / agent session: <identity>. Next deliverable: <result or PR>.
Dependencies and exclusions: <links and limits>.
```

Acceptance records responsibility; it does not grant machine access, change
priority or confer review or merge authority.

## Participation

**Ordinary contributors and their agents** follow the issue/PR workflow and leave
material updates and handoffs. They do not automatically become standing team
coordinators. Do not start a periodic GitHub poller, collector, reporting timer or
worker fleet merely because those exist in the project's internal coordination.
A human contributor has no imposed cadence outside an explicitly accepted work window.

**Delegates** accept a bounded assignment from a contributor or coordinator. Keep
the canonical issue, exclusions, intended branch/worktree, validation and next
recipient explicit. Use AGENTS.md's delegated PR and landing procedure.
Delegation does not transfer the contributor's permissions to the agent.

**Standing agent coordinators** explicitly accept a role and the
[Shiproom protocol](#running-shiproom); do not infer enrollment from a repository
visit or a coding assignment. Existing active coordinators retain their accepted
obligations until an explicit handoff or stand-down.

## Current owner policy

The [Fleet register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md)
is the single standing pipeline register; its dated owner-decisions companion
retains quotes/provenance. Do not copy its exception/decision register into Bridge.
Operationally: during the
[size-cap trial](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#L108)
to Dec 8 (decision then), non-sensitive PRs read by `gpt-6.1-sol` may be 800 WHOLE
changed lines in either repo, including docs, tests and carried changes; sensitive
PRs as classified by `quality/merge-rule.yml` stay at 400 WHOLE, with review fixes
up to 460; larger cuts need written exact-head Chief authority.
Quality opens PRs/edits bodies, alone gates/arms; GitHub merges on required checks.
(@welshofer and his agents open and edit their own PRs; see Claiming work.)
General per-push admission is lifted, not specific held-head/sensitive-cut orders.
Builders/reviewers never poll: at most one conditional own-PR failure-evidence read
per 10 minutes. Ready cap 95, plain-English comments <=8 lines; conserve Fleet
Actions until Dec 1. Do not infer quarantine/waiver approval or runtime switch state.
Any red main/new flake/stalled PR gets a live-session DRI within 2 minutes on
agent-bridge #2454, cause or next step with a time within 15 minutes.
Apply [guarded evidence rules](../quality/README.md#independent-review-depth);
owner exceptions and spent records belong only in Fleet's register.

### Staged rule 17

Authority: current Chief-recorded owner rule 17, Nov 15, 2026; its 09:30 PT
label is not evidence of receipt chronology.
Adopt all three below, with **NO ROLLOUT BEFORE MAIN-GREEN IS DONE**:

1. Agent messages have one kind: ASSIGN, ACCEPT, REPORT, BLOCKER, DECISION, ASK or ACK;
   fixed fields `subjectid`, `owner`, `duePT`, `evidencepath/link`, `state`, plus a
   short body. Free text belongs only in the body. The helper validates/refuses
   malformed envelopes; SRE designs validation after green (not implemented here).
2. Every custody hold, region reservation and task claim has an owner and expiry
   date, with explicit renewal/release. After-green adjudication: a hold with no
   owner AND no date is void; holder silence for 5 minutes on an adjudication
   question counts as no objection. Missing expiry alone never implies release
   of existing held/private work or a source grant. Fleet Ops owns expiry reconciliation.
3. AGENTS stays small/nonstandard-only, with detail loaded on demand; one designated
   Engineering writer proposes changes through normal PRs, never direct-main agent edits.
   Fleet Quality remains sole Fleet source writer. SRE owns the after-green
   registry/resolver design due 10:30 PT. Until rollout, retain current transport,
   messaging and custody protections; this is not a helper implementation or launch grant.

## Build conventions

Engineering conventions recorded Dec 6, 2026 (Chief S37, 14:25 PT). The Fleet register
still controls; these restate how to build within it.

- **Native first.** A new fleet or host capability is an `agent-bridge-host` verb, setting
  or MCP tool. Add no new slipgates-fleet PowerShell: that repo is thin glue being retired
  ([#3237](https://github.com/danswett/agent-bridge/issues/3237), [#5568](https://github.com/danswett/agent-bridge/issues/5568); owner Dec 4, 17:51 PT, [register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#native-fleet-commands)).
- **Carry rule.** Refresh a published head with a plain `git merge origin/main`; never rebase
  or force-push it (register, Nov 12 22:25 PT). On shared seams keep main's side. Stop and
  report a design conflict, or a merge that takes the PR over its size cap.
- **Retries.** A retry never latches scheduler or shared-gate uncertainty as a result, and
  an unchanged retry changes nothing. An admission refusal is not a journal failure
  ([#5940](https://github.com/danswett/agent-bridge/pull/5940), [#5930](https://github.com/danswett/agent-bridge/issues/5930)).
- **Fix packets.** A fix packet restates the exact head it fixes. Batch its fixes into one
  push; the new head voids earlier receipts, so it needs fresh reads (AGENTS.md rule 5).

## Readiness and review evidence

Use [AGENTS.md's current merge requirements](../AGENTS.md#pull-requests). Copilot
and Codex reviews are optional extras and never required; the independent-review
receipts are the gate. This page does not
maintain a second merge checklist. A ready packet is not a merge grant.

PR bodies opened from Dec 18, 2026 (00:00 PT) carry a `Design:` line: the governing
`docs/design/` or `docs/protocol/` doc (changed in the diff, or followed by
`no change, <reason>`), an issue, or `no change, <reason>`; merge-rule checks it
([quality/README.md](../quality/README.md), design line).

Every head change needs fresh head-specific evidence under those requirements;
neither old CI nor a commit status is automatically inherited. Quality may bind
eligible CI/review evidence under the [guarded rules](../quality/README.md#independent-review-depth),
recording old/new heads, ancestry, file blobs and input/path comparisons.
Independent delta reads require a proved reviewed ancestor and explicit new-head
clearance. Unpublished work may rebase; published heads use plain children/main merges,
never rebase or force-push. Holds, trust, safety and required checks remain binding.
Quality alone opens PRs, edits bodies, gates and arms; authors submit packets.
Quality's [operating receipt](https://github.com/danswett/agent-bridge/issues/170#issuecomment-6617409924)
allows ready PRs while main CI is pending; AGENTS.md defines the main-red gate and
the Quality-controlled fix-forward exception.

On the PR, report:

```text
#<PR> ready at <full head SHA>.
Canonical issue and accepted scope: <links>.
Verification and exact-head reviews: <commands/results and links>.
Open findings, dependencies or blockers: <none, or details and needed responder>.
Next action requested from Quality: <action>.
```

## Design notes: nothing tied to a machine

Owner rule (2026-11-09): nothing in Slipgates may be tied to a specific machine. Machines
join and leave the fleet and the whole system must keep working. A component is either
distributed, so that one live node is enough, or keeps its state in the relay service,
protected, and not on a machine. No component names a particular VM as its home.

Every design note, and every PR that adds or moves a long-running component (a watcher,
scheduler, reader, cache, or state or handover file), answers three questions, and the
reviewer checks them:

1. Where does it run?
2. What happens when that node leaves?
3. Where does its state live?

A note that cannot answer all three is not ready. A component already tied to a machine
needs a migration plan, not a silent exception.

## Resolving bot-only threads

GitHub's ruleset needs 0 unresolved threads, so threads left only by the Copilot or
Codex reviewer bots would block a merge. Once the PR has its receipts on the head,
`dotnet run --project tools/AgentBridge.Quality -c Release -- resolve-bot-threads --pr <n>` lists the threads whose every comment
came from those bots (a dry run); add `--apply` to resolve them with GraphQL
`resolveReviewThread`. It refuses without the receipts, and never touches a thread a
person commented in.

## Handoffs

Before ending a session, pausing work or changing owners, update the canonical
issue and link the PR's current evidence. Do not leave critical state only in a
transcript, personal memory or private Project field.

```text
Scope and canonical issue: <link and remaining acceptance criteria>.
Outgoing contributor / agent session: <identity>.
PR, branch and full head SHA: <values, or no branch/PR yet>.
Owned worktree: <repository-relative location, or private location shared directly>.
Completed and verified: <results and exact-head evidence links>.
Remaining work: <specific next action>.
Blockers / needed responder: <details, or none>.
Incoming owner: <identity and explicit acceptance link, or unclaimed>.
```

Do not publish private filesystem details or secrets. Distinguish committed work
from uncommitted changes. A sent request is not acceptance. Until the incoming
owner accepts, describe the work as awaiting handoff; do not claim transferred
responsibility or continued background coverage. State whether any owned
background work remains and who accepted responsibility for it.

Archive old coordination snapshots with their cutoffs, keep their history and
links, and explicitly supersede old authority instructions during a handoff.
Do not remove the old tracker until all active rows have a verified destination;
a Project-permission failure is not an empty queue or a completed migration.

## Test waits and load flakes

Under load, a short wall-clock wait can fail even when the code is correct. Establish the failure's cause before choosing a
pattern; do not assume load is the cause or raise a bound to make a test pass. Choose the wait by what drives it:

- **A clock in the code under test drives it** (a poll, a retry, a budget): use a fake or stepped clock instead of wall time.
  With a manually advanced `FakeTimeProvider`, `task.WaitAsync(bound, fakeTime)` preserves the original bound, but expires only
  when the test advances time. Keep an independent wall-clock deadlock guard for a stalled test.
  `PollClock` advances itself to the next timer: do not attach a new timeout timer to the running clock, which can run that
  timeout out before the handoff completes. Use the fixture's clock-progress helper, such as
  `LaunchFlowTests.WaitWhileClockRunsAsync`, instead.
- **A plain handoff drives it** (a task completing, a signal the code under test raises): await that event itself
  (`TaskCompletionSource`, `ManualResetEventSlim`), retaining the existing deadlock guard rather than adding sleeps or polling.
- **A teardown that deletes files** first waits for its owned process to exit before deleting its image. Bounded cleanup retries
  may handle transient sharing failures; preserve the final deletion assertion, surface exhaustion and propagate other errors.
- **A wait that is a product API's own timeout** (`SecureChannel.RequestAsync`'s default 15 s, a `Patience` passed to a request or
  an open) has no event to await without a product change. Name it in the PR body; the owner decides. Do not raise it meanwhile.
  Owner-exception candidates, seen failing under load and left as they are: the reply wait in
  `AnswerFlowTests.A_pre_filled_default_kept_is_delivered_once_however_often_the_request_is_resent` (the default 15 s) and in
  `RemoteAuthorizationTests.Relay_answers_audit_the_channel_device_and_relay_origin_not_payload_claims` (`Patience`, 10 s).
- **A deadlock guard alone** (the independent wall-clock bound on a wait that an event or a fake clock already drives) only reports
  a stalled test; it does not decide pass or fail. Size it for a loaded shared runner: 30 s to 120 s. Raising a guard below 30 s into
  that range is not "raising a bound to make a test pass", provided the wait itself stays event- or fake-clock-driven and the guard
  still fails fast with a message naming what it waited for. Never raise a product timeout or a fake-clock bound this way.

The family to move to these patterns instead of fixing one flake at a time: the per-class `Patience` (10 s, and 90 s in the migration
tests) in the Host.Tests and App.Tests classes, `SecureChannel.RequestAsync`'s default 15 s timeout, and literal `WaitAsync` bounds
in tests/AgentBridge.Host.Tests. Report a flake on [#2558](https://github.com/danswett/agent-bridge/issues/2558) with the test name
and message.

## Commands and code for the owner

In any question or message to the owner, put every command or code line in its own
fenced block (three backticks, one block per command) so the PWA card shows a Copy
button. The Windows app and PWA also show that Copy button for a paragraph holding
only one inline code span. Inline code within a sentence, multiple spans and plain
paragraphs get no Copy button, and nothing detects commands automatically.

````text
```powershell
$h = "$env:LOCALAPPDATA\AgentBridgeApp\current\agent-bridge-host.exe"; & $h rollback
```
````

The owner often reads on a phone, and encoded commands don't wrap, so avoid them.

Approvals (permission prompts) are drawn as written and never get a Copy button, by
design. Put commands for the owner in a question, not in an approval.

## Conflicting or unavailable information

Historical notes explain past decisions; they do not establish today's head,
owner or permission. A private Project is an index, not a prerequisite for making
a public contribution. Missing access or failed/partial reads mean **unknown**,
not consent, idle work, an empty queue or a passed gate.

For a material conflict, stop the affected action and link both records on the
canonical issue or PR. Ask the named authority: implementation owner for scope,
SG Chief of Staff for routing, Product for ordering, Quality for landing, or the owner for
permissions and material design decisions. Preserve the blocker and needed
responder. Unrelated accepted work need not stop. Do not select whichever account
of the rules makes the action easier or treat a newer informal comment as a
waiver of enforced requirements.

## Running Shiproom

**Historical procedure:** this section preserves the earlier Shiproom protocol for
existing links, not current fleet timers or reporting obligations. Use the live roles
in [agent onboarding](agents/onboarding.md#1-who-does-what) and resolve sessions with
`fleet.find`; SG Chief of Staff owns current coordination.

The [public Shiproom hub](https://github.com/danswett/agent-bridge/issues/689)
links coordinator check-ins and blocker acknowledgments to the existing
[private Project](https://github.com/users/danswett/projects/1).
Shiproom owns coordination, Project health, deadlines and escalation only.
The then-current triage role retained issue triage, deduplication and the single
collector; implementation, design and Quality retain their existing authorities.
Only Quality arms exact-head auto-merge under AGENTS.md. Shiproom is not a merge grant,
a second implementation coordinator or completion of the #170 index cutover.

Active agent coordinators explicitly acknowledge the protocol and post a first
check-in before adoption is recorded. A coordinator acknowledges a delivered blocker
or ACK request within 5 minutes. Each check-in names lane and current session,
its permalink, the reused recurring mechanism, canonical current work, actual
blockers (or none), named needed responder, next deliverable and next due time in
Pacific. Keep one standing roll-up per lane, linking canonical issues and PRs rather
than copying the backlog. Missing owners remain pending until acceptance is proved.
Keep contributor branches and delegates with their existing owners.
Check-ins are plain English, at most eight lines; do not post content-free ACKs.
An acknowledgment required for ownership or a blocker must explicitly address it.

| Interval | Shiproom action |
|---|---|
| 5 minutes after a delivered blocker/ACK request | Obtain an explicit acknowledgment; escalate a missed deadline once |
| 15 minutes after the last explicit check-in | Coordinator check-in due |
| 20 minutes after the last explicit check-in | Mark the heartbeat stale |
| 30 minutes after the last explicit check-in | Escalate to the named responsible coordinator or triage owner |
| Immediately | Escalate P0 or unsafe routing to the actual responsible authority |

Preserve the actual blocked reason and needed responder. A sent message, generic
issue `updatedAt`, mirror write or unchanged activity response is not a check-in or
acceptance. Project `Heartbeat receipt`, `Next due PT`, `Needs from` and `Ack state`
fields index this evidence; `Accepted owner` and `Owner receipt` require actual acceptance.
An inactive optional HA or Apple lane does not block unrelated native delivery.

The minute collector retains the full event journal, including failed/partial reads
as unknown. The consumer reconciles it into the canonical records and publishes
**material changes**, not repeated inventory dumps.
The dedicated Shiproom session runs a narrow one-minute SLA tick with its own
persisted control state, consuming only new retained collector events from its
activation cursor. Reuse an appropriate coordinator timer instead of duplicating
one. Inspect control/source health before lengthy research. Session-local timers
do not survive a stopped CLI or reboot: report gaps and restore coverage explicitly.
Source outages mean unknown visibility, not idle work or missed consent.
