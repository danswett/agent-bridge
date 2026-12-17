# Batching: launch width versus compact framing

Part of https://github.com/danswett/agent-bridge/issues/5397.
Epic: https://github.com/danswett/agent-bridge/issues/728.
**Dec 5, 2026 PT: proposal only; the owner decides.** No default, framing,
renderer qualification, sender authority or delivery policy changes here.

## Baseline and ownership

Read at [main 6e62fc9cb3d8c5b315e202dc2666f640e5456b48](https://github.com/danswett/agent-bridge/commit/6e62fc9cb3d8c5b315e202dc2666f640e5456b48).
The issue's reversible ruling accepts best-effort batching at 100 columns,
including one message per idle boundary. It is not a universal one-message cap:
an oversized head can wait without typing, and a fitting prefix can contain more.
Since https://github.com/danswett/agent-bridge/issues/5875, a head larger than a
readable composer is refused once as `tooLargeToVerify`; a zero budget still waits.
Each new typed Lite send reads the target's composer, and a readable too-small read refuses it
at send time, so the sender hears the code; an unreadable read never refuses. Mail the mailbox files is never read for this.
[LaunchedConsoleSize](../../src/AgentBridge.Host.Delivery/Launch/LaunchedConsoleSize.cs)
requests 100 columns at launch and first read, not a composer byte budget.

Since https://github.com/danswett/agent-bridge/issues/6110, `CopilotInputBoxReader.Fit` sizes the framed
text before reservation as at most `max(3, (viewportHeight - 4) / 2)` word-wrapped lines of `borderWidth - 4` cells, and no more than the `viewportHeight - 3` rows it can show.
[The 100-column fake](../../tests/AgentBridge.Host.Tests/DeliveryLaneSchedulerTests.Reply.cs)
already wraps and confirms two journal frames. This supersedes the historical
one-row assumption as source evidence, **not as live-renderer qualification**.
[The delivery contract](../message-delivery.md) remains normative.

[Batch selection](../../src/AgentBridge.Host/DeliveryLaneScheduler.Batch.cs) keeps
the FIFO prefix, 16 KiB framed UTF-8 burst budget and per-member authority.
Journal frames reserve maximum sequence space. Verified Lite offers instead
share one presentation frame for joined bodies with the same complete principal;
recovered offers without that principal keep journal framing, not promoted marks.
[Dispatch](../../src/AgentBridge.Host/DeliveryLaneScheduler.Dispatch.cs) trims the
reserved prefix before keys. Whole-composer and exact raw-prompt checks still gate
Enter and confirmation; uncertain handoffs never replay.

One batched overlap read found the choice still open:
[5309](https://github.com/danswett/agent-bridge/pull/5309) and its held tests-only
[5385](https://github.com/danswett/agent-bridge/pull/5385) own sender attribution;
[5301](https://github.com/danswett/agent-bridge/pull/5301),
[5384](https://github.com/danswett/agent-bridge/pull/5384) and
[5406](https://github.com/danswett/agent-bridge/pull/5406) own overlapping dispatch,
composer, uncertainty and raw attribution work. This PR changes none of their files.
Merged [5462](https://github.com/danswett/agent-bridge/pull/5462)'s
[busy-delivery design](busy-session-delivery.md) retains composer sizing but does
not select a wider console or compact frame. Its safe-intake/Q5 proposals stay separate.

## Size evidence, not throughput qualification

Static UTF-8 counts use body `x`, sender `agent:a`, machine `m`, session
`0123456789abcdef`, request `11111111-1111-4111-8111-111111111111`, timestamp
`2026-12-05T08:00:00-08:00`, normal priority and maximum sequence
`q9223372036854775807`. Bodies join with two ASCII spaces.

| Presentation | One body: bytes | Two bodies: bytes |
|---|---:|---:|
| Current journal envelope, each member framed | 128 | 258 |
| Current Lite frame, same principal, no optional warnings rendered | 137 | 140 |
| Current Lite sizing reservation, both optional warnings included | 238 | 241 |
| Illustrative per-member compact candidate, below | 78 | 158 |

The candidate is `[SG agent m/0123456789abcdef r=<36-character request UUID> user=no] x`.
It is **not an approved format**: 78 bytes excludes stale/send-time warnings and
is only a lower bound. Production [Lite framing](../../src/AgentBridge.Host/Lite/LiteDeliver.cs)
reserves both warnings even before they become applicable. Longer identities,
escaped bodies, Unicode and actual viewport height change every result.

For a two-offer backlog, theoretical journal-prefix counts are:

| Border width | One usable row: budget / members | Three usable rows: budget / members |
|---|---|---|
| 100 | 96 / 0 | 288 / 2 |
| 160 | 156 / 1 | 468 / 2 |
| 200 | 196 / 1 | 588 / 2 |

The reserved shared Lite frame fits both offers in all three-row examples and
neither offer in any one-row example. The compact lower bound fits one/one/two
at one row, but its omitted warnings make those counts inadmissible today.
Thus 160 or 200 columns alone does **not** guarantee two messages per boundary.
These are arithmetic results, not measured production delivery or a no-loss proof.

## Options and recommendation for the owner

| Option | Delivery and sender mark | Launch-path change | Wrap/truncation risk |
|---|---|---|---|
| Wider minimum, candidate 200 columns | More bytes fit in the same visible height; best-effort boundaries, original journal evidence and trusted sender mark stay unchanged. | Change the post-start minimum in `LaunchedConsoleSize`; owner approval must also reconcile `ConsoleStartup.Size`'s current 160-column startup cap. Preserve PID/start-time binding, buffer-before-window growth, both bounded attempts and larger buffers. Cover Copilot and Agency; do not assume other adapters are qualified. | Display/terminal may refuse growth, resize later or show clipped borders/footer. Use observed geometry, log failure, never buffer-only widening or forced retries. |
| Compact framing at the existing 100 columns | Less overhead can increase a fitting prefix without creating busy-intake permission. Keep full per-member UUID/sender/time/sequence/MAC in the journal and complete principal-bound exact raw attribution. Text alone never supplies the trusted sender mark. | No launch-width change; change the Lite formatter, byte reservation and exact-prompt expectations together, plus canonical presentation docs and fake tests. A journal-kernel change separately needs parser/vector compatibility approval. | Removing identity, warning meaning, request binding or unambiguous boundaries risks spoofing/false attribution. Never truncate bodies/IDs, collapse meaningful separators, or confirm a clipped/changed prompt. |

**Recommendation for the owner:** keep 100-column best-effort behavior now;
qualify the current wrapped path before buying a framing change. If that evidence
shows useful additional throughput at wider sizes, prefer a reversible **200-column
minimum** over compact framing first: it preserves the existing provenance format.
Do not adopt it if windows refuse growth or measured batches do not improve.
That choice also proposes raising the startup width cap from 160 to 200 in
[ConsoleStartup.Size](../../src/AgentBridge.Host.Delivery/Launch/AgentStarter.cs),
still clamped to the display's reported maximum; its 50-row cap stays unchanged.
Keeping the 160 startup cap while requesting 200 afterwards is not silently approved.
Compact framing remains a separate owner-approved presentation contract, including
fully reserved optional warnings; the sample above is not a runtime recommendation.
Neither option changes protected-input fences, handoff caps, safe-intake authority
or the one-message-per-boundary outcome when only one member fits.

## Small buildable slices, all proposals under 400 WHOLE

1. **Sizing evidence, estimate 180 WHOLE:** extend existing fake scheduler/composer
   tests at 100/160/200 columns and one/three usable rows; count actual formatter
   bytes and reserved members for journal versus same-principal Lite framing,
   maximum sequences, stale markers, mixed principals, Unicode and exact fit.
2. **Renderer qualification, estimate 150 WHOLE:** a bounded fixture/acceptance
   update for the actual supported Copilot/Agency renderer on a disposable VM,
   covering wrap, full footer/borders, shrink before Enter, clipped raw prompts
   and two queued offers. Report observed bytes/members per idle boundary and
   renderer version. No live fleet, test-agent launches, stress or soak here;
   any needed runtime launch requires separate Chief admission. This is a
   prerequisite to either runtime option, not a new multi-row budget change.
3. **Wider launch, estimate 250 WHOLE, only if selected after 1-2:** the post-start
   200-column minimum and startup cap together, plus focused launch-size tests
   and canonical launch-doc update. Cover `ConsoleStartup.Size` at display limits
   below/above 200, unchanged height, refused/lying resize, preserved larger buffers
   and scroll position, PID reuse, first-read-once and post-launch manual shrink.
   No terminal settings, minimized-window change or resizing daemon.
   Keep the old policy until approved.
4. **Compact alternative, estimate 350 WHOLE, only if selected instead of 3:**
   approve exact versioned Lite presentation/escaping/warning text, then change
   formatter, conservative budget, driver expectations and canonical docs together.
   Fake tests must reject forged, joined/foreign, truncated or separator-changed
   prompts and retain every member's journal outcome after an uncertain handoff.
   Wait for overlapping attribution writers; no kernel/parser change in this slice.

Estimates include docs/tests and are not measured diffs or writer grants.
Use [existing regression tests](../../tests/AgentBridge.Host.Tests/DeliveryLaneSchedulerTests.cs)
for FIFO, rate, revoked authority, reservation failure and no replay; do not weaken them.
This document runs only shipped offline Markdown/link checks and author self-review,
not runtime tests, mutations or qualification.

Placement is the existing admitted target host's launcher/dispatch path, never a
named machine. State stays in its protected queue/journal and current memory-only
attribution arm. A departing node does not authorize migration, replay or restoration
of that arm from text; relay custody remains with the separate busy-delivery work.
