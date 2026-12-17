> **ORDER SOURCE (owner, 2026-12-03):** the order of epics in this issue is the one source of priority. Priority labels and https://roadmap.slipgates.com/ derive from it. [backlog/backlog.md](https://github.com/danswett/agent-bridge/blob/main/backlog/backlog.md) is history (last edited 2026-11-23). The Chief keeps this order current; the owner confirms it weekly (Mondays).
>
> **Order confirmed 2026-12-03 by Chief S27, on owner direction.**

---

> **Hub moved (11-07 16:00 PT):** #689 is full (2,500-comment limit). Post all [to:<team>] messages and check-ins on #1185. Older #689 comment links stay valid.

# Product priorities: Now, Next, Later

**Owner:** Head of Product (Copilot session `3dad9c05`). This issue owns **which work comes first**. It doesn't own how or when work lands: Shiproom (#689), TPM/triage, Quality, A and B keep their current roles. **Signed off by the owner on 2026-11-04, 11:45 PT.**

The goal is unchanged from the 10-29 decision: parity, then migrate every machine, then retire agent-ha-bridge (P7). Within that goal, nothing ranks above people being able to trust what they send and approve, and the app working every day.

## Product tenets

- **You never have to RDP into a machine** (owner, 2026-11-04). Anything that can only be fixed or diagnosed at the machine is a product gap. It is labelled [`needs-rdp`](https://github.com/danswett/agent-bridge/labels/needs-rdp) and prioritised by rule 5.

- **Every element has a purpose** (owner, 2026-11-05). Nothing is drawn twice on one screen; if two elements show the same fact, one goes.

## Current order (roadmap order source)

Order updated 2026-12-03 by Chief S27 per owner priority.

https://roadmap.slipgates.com/ reads this table: one epic per row, the epic number first and no other issue number in the row. Ranks 7 on keep their previous relative order. The older orders further down are history.

| Rank | Epic | Priority |
|---|---|---|
| 1 | [#728](https://github.com/danswett/agent-bridge/issues/728) Message delivery: no agent message is stuck, lost or silently queued (queue drain and lane-full fixes are its children) | P0 |
| 2 | [#4104](https://github.com/danswett/agent-bridge/issues/4104) CI capacity: self-hosted runner pools, sharding and merge-rule capacity | P0 |
| 3 | [#5292](https://github.com/danswett/agent-bridge/issues/5292) Session launch reliability: single launcher, launch as binding, launch-binding core fix, CLI discovery | P1 |
| 4 | [#4859](https://github.com/danswett/agent-bridge/issues/4859) Beta exit: a beta user runs a full fleet with only the installed product | P1 |
| 5 | [#1248](https://github.com/danswett/agent-bridge/issues/1248) Fleet operating model: process, CI speed, control plane | P2 |
| 6 | [#1396](https://github.com/danswett/agent-bridge/issues/1396) HA retirement: Slipgates replaces Home Assistant | P2 |
| 7 | [#2225](https://github.com/danswett/agent-bridge/issues/2225) Slipgates updates | |
| 8 | [#1885](https://github.com/danswett/agent-bridge/issues/1885) Roadmap page and epic dashboard | |
| 9 | [#1881](https://github.com/danswett/agent-bridge/issues/1881) Fleet view | |
| 10 | [#747](https://github.com/danswett/agent-bridge/issues/747) Dogfood readiness | |
| 11 | [#535](https://github.com/danswett/agent-bridge/issues/535) Rebrand to Slipgates | |
| 12 | [#568](https://github.com/danswett/agent-bridge/issues/568) Ops: SRE plan | |
| 13 | [#749](https://github.com/danswett/agent-bridge/issues/749) Trust: input integrity and approval safety | |
| 14 | [#750](https://github.com/danswett/agent-bridge/issues/750) Daily-use reliability | |
| 15 | [#751](https://github.com/danswett/agent-bridge/issues/751) Migration off the legacy daemon | |
| 16 | [#2293](https://github.com/danswett/agent-bridge/issues/2293) Efficiency | |
| 17 | [#357](https://github.com/danswett/agent-bridge/issues/357) Quality: test harness in rings | |
| 18 | [#597](https://github.com/danswett/agent-bridge/issues/597) Perf: replies faster | |
| 19 | [#1146](https://github.com/danswett/agent-bridge/issues/1146) Cross-machine session migration | |
| 20 | [#1547](https://github.com/danswett/agent-bridge/issues/1547) Fleet capacity and placement | |
| 21 | [#1548](https://github.com/danswett/agent-bridge/issues/1548) Headless launches | |
| 22 | [#1549](https://github.com/danswett/agent-bridge/issues/1549) Conversation UI, part 1 (full) | |
| 23 | [#1724](https://github.com/danswett/agent-bridge/issues/1724) Conversation UI, part 2 | |
| 24 | [#1843](https://github.com/danswett/agent-bridge/issues/1843) Agent error sessions | |
| 25 | [#1882](https://github.com/danswett/agent-bridge/issues/1882) Apple, macOS and Linux clients (parked) | |
| 26 | [#2353](https://github.com/danswett/agent-bridge/issues/2353) Immutable update slots | |
| 27 | [#3052](https://github.com/danswett/agent-bridge/issues/3052) Cut H: fleet-launch grant | |
| 28 | [#4100](https://github.com/danswett/agent-bridge/issues/4100) Flaky tests tracker | |
| 29 | [#5040](https://github.com/danswett/agent-bridge/issues/5040) Roster is the single real-time session authority (newly labelled epic) | |
| 30 | [#3238](https://github.com/danswett/agent-bridge/issues/3238) HA retirement, part 2 (overflow, newly labelled epic) | |

## Earlier orders (history; superseded 2026-12-03)

## Current order (single source, moved here from fleet #251 on Nov 15 08:10 PT by owner correction)
Owner-confirmed via Chief Nov 11 15:12 PT; updated Nov 12. Copied verbatim from slipgates-fleet #251 comment 6809404983; edit this issue from now on.

**PRODUCT ORDER, single source (owner-confirmed via Chief, Nov 11 15:12 PT; updated 20:55 PT with the updates epic at 4). Replaces earlier orders on this thread; #696 table and Project ranks follow it.**
1. Merge pipeline health: main green, Actions queue under 25, PWA Pages deploy (agent-bridge #2143, #2130, #2094). Follow-up directly after main is green (owner order, Nov 15): agent-bridge #2677, sensitive merge-rule fix so one receipt plus Copilot no longer counts as the second family; technical owner Engineering Lead, repair builder unassigned, not ready, no launch.
2. Coordinator keeper and stuck-prompt guard: keeper #341 S1 to S3 (roles registry; liveness and size rules; successor launch, announce, end old one) and guard #400 G1 #401 and G2 #402 (needs agent-bridge #2135). Rest of #341 and #400 (G3 #403, G4 #404, S4 on) stay behind.
3. GitHub quota and security: #383 (#384, #385, broker #408, then #386 to #389), key hygiene #406.
4. Slipgates updates (agent-bridge epic #2225, owner: updates are a total mess; added Nov 11 20:51 PT): fast detection, no check that a quota can refuse, one-press update and Update all from the Fleet page, deterministic progress, confirmation. Engineering's Opus design first; Product slices it the hour the design lands. Existing update issues (#1740, #1920, #1246, #1159) fold under it.
5. Builders always full and F7: placement #394 to #397, name-only messenger lookup #433, model cap #255, F7 heal #381, retry #413; together with the overwritten-answers fix (agent-bridge #2144: #2145, then #2146).
5a. App efficiency (agent-bridge epic #2293, owner direction Nov 12 09:55 PT): tiny memory, tiny network payloads with no chatter, minimal idle CPU, polished UX, for native, host and PWA. Right behind pipeline, reliability and the F chain; baseline and idle-timer audit slices #2283 and #2284 first; Opus design writer in the repo; Product slices once the design lands.
6. HA retirement (#1396, agent-bridge) and load parity proof (#314 and #315 to #320). Signed-roster name lookup hardening (agent-bridge #2243) sits in this chain directly behind host signing #1776 and #2151; not-ready until both merge.
7. Owner UI: iPad Fleet grid #2068, reply box #2037, fleet figures; then #1641 dotted-square fix, then #2339 (desktop composer narrower than conversation column; Nov 12).
8. status.slipgates.com (agent-bridge #2136, S1 to S5).
9. P2 chains: unread #521, groups #2072, motion #232, Windows Fleet grid #1868.
10. Merge-rate friction removal (agent-bridge epic #1248, owner 23:58 PT, 12 merges an hour target), behind everything above: #1837 first, then #1755, #1250, #1252, #1253, #1254, #1255. Engineering cuts and marks ready; no machine-specific parts.
11. Slipgates install and first-run setup UI (existing epic agent-bridge #384; added Nov 15 08:50 PT on the Chief's decision, last rank pending owner review): a guided install and first-run setup view, same capabilities as Settings, that replaces the current setup script. Until it is delivered, R8 stays the way to bring a node online and SRE may fix hosts by hand until R8 is proven reliable. Planning only: no launches, labels or dispatcher changes. Machine-independent per the owner rule below.
Owner rule (Chief, Nov 11 23:10 PT): nothing machine-specific. Every producer, task or service runs from the repo on any machine or in hosted CI with a lease or standby. First fix: move the roadmap counts producer (#1933) to a machine-independent runner, top priority after the shepherd fix; SRE lists every machine-specific item on #187 within 24 hours. Product rejects any slice that adds a single-machine dependency.
Rules: ready labels stay only on slices that are unowned and unblocked; within a tier, lowest slice number first unless a predecessor says otherwise. Fleet Ops picks launches by tier, then by slice number. Engineering cuts #341 S1 to S3 and #400 G1 and G2 next. Held and not ready: #420 and #432 (closed, replaced by #511) (machine pin, unapproved).

The tables below are kept for history.

## Current order (rewritten 2026-11-11 01:20 PT; supersedes the table below where they differ)
Owner decisions: nothing waits for a date, work starts the moment its real blocker clears (11-11); the date columns are removed. Reliability gets added capacity; Apple, work scopes and paging/alerting are parked.

History: | Rank | Epic | Stage | First signal (not a date) |
History: |---|---|---|---|
History: | 1 | Owner P0s and CI: #1927, #1931, #1942, then the flake fixes (#1902, #1903, #1909, #1910); Reliability [#750](https://github.com/danswett/agent-bridge/issues/750) and [#357](https://github.com/danswett/agent-bridge/issues/357) | Building | PR 1935, PR 1939 and PR 1946 merged |
History: | 2 | Launch-time role names #1829 (PR 1833), then #1776 and the #55 slices for verified names | Building | PR 1833 correction push and both family receipts |
History: | 3 | HA retirement [#1396](https://github.com/danswett/agent-bridge/issues/1396), which now includes messaging cut-over [#728](https://github.com/danswett/agent-bridge/issues/728) as slice S1 | Building | Gate is the load parity proof (#1949, fleet #315 to #320), then the HA-off rehearsal (one machine, then all four), then owner sign-off; #1407, #1418, #1419 and #525 to #527 are ready now |
History: | 3a | Slipgates updates epic [#2225](https://github.com/danswett/agent-bridge/issues/2225) (owner: updates are a total mess): fast detection, one-press Update and Update all from the Fleet page, deterministic progress | Design | Engineering Opus design note posted on #2225, then Product slices it |
History: | 4 | Roadmap page [#1885](https://github.com/danswett/agent-bridge/issues/1885): #1955 Blocked badge (B1 #1956, B2 #1957), #1941 look, #1944 and #1945 tiles, #1933 and #1943 counts | Building | #1956 draft PR; counts producer is live |
History: | 5 | Fleet view and Machines card [#1881](https://github.com/danswett/agent-bridge/issues/1881) (#1733, #1740, #1947) and Conversation UI [#1549](https://github.com/danswett/agent-bridge/issues/1549) / [#1724](https://github.com/danswett/agent-bridge/issues/1724) (Sessions header #1890, search #289) | Building | #1947 draft PR; #1869 merge |
History: | 6 | Fleet operating model and F-chain [#1248](https://github.com/danswett/agent-bridge/issues/1248), capacity and placement [#1547](https://github.com/danswett/agent-bridge/issues/1547), headless launches [#1548](https://github.com/danswett/agent-bridge/issues/1548) | Building | per fleet #22 index |
History: | 7 | Dogfood readiness / Beta [#747](https://github.com/danswett/agent-bridge/issues/747), Trust [#749](https://github.com/danswett/agent-bridge/issues/749), Ops [#568](https://github.com/danswett/agent-bridge/issues/568), Migration [#751](https://github.com/danswett/agent-bridge/issues/751) (legacy daemon only), Rebrand, Performance | Building / Next | per epic tracker |
History: | Parked | Apple; work and personal scopes #1540; owner paging and alerting | Parked by owner | resumes only when the owner says |

Every issue and PR sits under one epic tracker (reconciled 2026-11-11, report on fleet #251).
(Older table follows; kept for history.)

## The order

| Horizon | Epic | What "done" means |
|---|---|---|
| **Now** (first, 11-06) | **4 Dogfood readiness**, which absorbs Setup (#747, added 11-04) | 5 beta testers install without help, update safely, report in two taps and opt in to telemetry, watched by a Customer Feedback Lead. Owner decision 11-06: ahead of Trust and Daily-use, taken as teams finish current items (ORDER CHANGE 8). P0 fixes already in flight are not displaced (#54, #231, #384, #451 and the new items) |
| **Now** | **1 Trust**: input integrity and approval safety | Nothing a person sends or approves is altered, duplicated, misdisplayed or applied to the wrong prompt. Includes #209, #212, #220, #662 (P0), #690, #491, #55 |
| **Now** | **2 Daily-use reliability** (the owner's own reports) | Updating doesn't kill the app (#516, #530), usage is right (#499, #200), history scrolls (#292), nothing crashes (#493), HOME stops reconnecting every 199 s (#403). Since 11-05 also: notifications (#913) and the phone (#661 delegate clutter, #620/#631 header and layout) |
| Next (1st) | **14 Agent messaging**: same account, on the relay (#728, added 11-04) | Agents message each other through the native protocol and relay, attributed and signed, so no agent-to-agent path needs HA. Gated on #55 and the owner's design decisions |
| Next (2nd) | **3 Migration** | DASDESK, then the Mac and HOME migrate; HA works with no legacy daemon (#317, #387, #388, #319); parity gaps closed |
| Next (3rd) | **10 Apple: Mac host** (split 11-05) | What the Mac needs to migrate off agent-ha-bridge: portable Mac host setup (#405), and the Mac host parts of #358 and #397. Team **Apple** |
| Next | **5 Rebrand** | Every visible surface says Slipgates, on app.slipgates.com and relay.slipgates.com (#535) |
| Next | **6 Ops basics** | Alerts fire before the owner notices, and a bad relay deploy or app release rolls back (#568). Fleet views, flags and the status page are Later |
| Later | **7 Performance** | #597, mostly landed; close it out |
| Later | **8 Conversation UI** | Needs you filter (#520), unread state, search (#661 moved to Daily-use on 11-05) |
| Parked | **9 Polish and motion** | Motion, reorder, widget (the compact phone header moved to Daily-use on 11-05). Accessibility bugs (#365, #366, #369, #370, #371, #373) are exempt and stay Next |
| Parked | **10 Apple clients** | The Apple session workbench and the iOS and macOS app UI (#358's client parts, #665/#675). Team **Apple** (`[to:apple]`, @welshofer's agents) |
| Parked | **11 Federation**, cross-account only (same-account messaging moved to 14 on 11-04) | #519, #626 and #257. The design is kept; nothing is built until migration is done |
| Continuous | **12 Quality** | Flaky tests and CI (#357) |

Every open issue is on the [Project](https://github.com/users/danswett/projects/1) with an **Epic** and a **Horizon** field. Priority (P0 to P3) stays in labels, the single source for it.

## Rules while this order holds

1. **The P0s land first.** #321 (#220), #326 (#212) and #338 (#209) get Quality's merge order ahead of everything else once each meets the merge rule. #662 is P0 as of today.
2. **Feature freeze until the P0s close.** No new slice starts in a Later or Parked epic. Open PRs may still land under the normal merge rule, because finished work isn't wasted, but they get no new delegates or capacity.
3. **Intake.** Every new issue gets an Epic and a Horizon when it's triaged. A new feature or design idea starts **Parked**. A bug that fits Trust or Daily-use goes straight to **Now**. Anything unclear is left without a Horizon and raised here.
4. **Changing the order** is decided here, by the Head of Product with the owner. A role that disagrees comments here; it doesn't relabel the issue.
5. **No-RDP gaps.** An issue whose fix or diagnosis needs someone at the machine gets `needs-rdp` and is at least **P1**. If the gap leaves a session or a machine stuck, it goes to **Now**. Otherwise it goes to the front of its goal's queue. A remedy of "do it at the machine" counts as a gap, even when it is the safe interim answer.
6. **Closing issues.** TPM closes duplicates directly. Stale issues are closed only after Product confirms the batch (posted here, answered within a day). **Inactivity alone never makes an issue stale**: it must be superseded, obsolete, or a bug left unreproducible for 7 days after information was asked for. Never proposed for closing: trackers, ranked items, `needs-owner`, owner reports, P0, `needs-rdp`, security, or anything with an open PR.
7. **Order changes reach Engineering as one notice** (owner, 2026-11-05). When the owner and Product reorder, Product edits Rank on the Project and posts one comment here starting **ORDER CHANGE**: each item's old and new position, why, and one urgency. **Next grant** (default): the next free slot goes to it; in-flight work finishes. **Preempt**: Engineering pauses its lowest-ranked in-flight work (left as a draft, not discarded) to free a slot now. Preempt overrides the 40-PR new-work freeze. Engineering answers on the notice within **15 minutes**: team, slot, ETA, or the specific blocker. Silence is a miss and is named in the next report. The dashboard (#755) shows the top 10 and flags each top-5 item with no open PR, and every non-draft PR that serves no Now item.

## Changes since 11-04 (updated 11-07 12:50 PT)

- **Beta first, messaging in parallel.** The beta gate is #738 (PWA and Windows), #740, #384 slice 3, #744, #540/#762/#735 and #393. Not gated: signing, the clean-VM gate (#736), automatic diagnostics. When the gate closes, Agent messaging (#728) moves to the top of Now.
- **Top of Now:** #1123 (refused-answer dead end, with a phone-side escape) at 0.05, then #1049 token rotation (0.3).
- **Messaging (#728) slices, all Next:** #912 (design PR #1122) 1, #720 2, #45 3, #722 4, #723 5, #726 6, #727 7, #724 8, #721 9, #725 10, #1082 11, #1134 11.5.
- **Added to the backlog:** #1142 launch options and switching (Next 4.5; later PRs 11.6 and 11.7), #1144 host resource tracking with #1150 and #1151 (Next 4.2-4.22), #1148 relay scale-out (Next 11.8), #1146 cross-machine session migration (Later 5), #1147 Machines page overhaul (Later 5.5), #1138 CLI build validation lab (Ops, Next 13). #826 is Next 12.5, with no deadline.
- **Owner decisions, 11-07:** diagnostics are opt-in worldwide, permanently. No outside attorney for the beta; the residual legal risk is accepted. Beta cohort is US-only, invited adults. #55 relay deploy approved once review is clean. #1142 costly-tier increases are allowed from the phone with a confirm and audit. #842 Copilot review waived. #1161 Update now gets its own extra restart allowance (1 per 6 hours). #819 sits under Ops.
- **Closed:** #1018.
- **Invitations stay blocked** until the #744 facts box is complete and the privacy and terms links are verified.








