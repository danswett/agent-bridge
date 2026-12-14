# Fleet coordination in the app and host

Status: **proposed design, Dec 13, 2026 PT; docs only.** It builds nothing, enables nothing and changes no
permission, setting, grant or kill switch. Product wrote the outcomes and the order; **Engineering rules** on
every technical choice, boundary and slice size before a lane starts. Reader families clear it as a
design before any cut is assigned.

Owner, Dec 13, 23:14 PT (relayed by Chief S53): move the fleet coordination machinery into the app and host so
beta users get it, replacing the Chief's PowerShell loops and OneDrive files.

Related: [beta P0 portable fleet](beta-p0-portable-fleet.md) (the same goal at the contract level),
[native launcher](native-launcher.md), [session supervisor](session-supervisor.md),
[role roster](role-roster.md), [roster seats phase 1](roster-seats-phase1.md),
[session adoption](session-adoption.md), [launch-request index](roster-launch-request-index.md) and
[fleet script to native parity](fleet-script-native-parity.md). Where this note and one of those disagree on a
mechanism, that note rules until Engineering says otherwise.

## 1. The outcome

A beta user installs the app and gets, with no script, no OneDrive folder, no fleet checkout and no
`FLEET_TOOLS`:

1. **Every pull request head gets reviewed on its own.** Two readers from different model families read the exact
   head, write their verdicts as records, and end themselves.
2. **A coordinator that watches the work.** It nudges idle sessions, notices stalls and unhealthy sessions, and
   reports exceptions. Nothing needs a person or a model polling a loop.
3. **Launches and claims that survive restarts.** A queued launch, a reader's claim on a head and a role's seat
   are product state behind the relay. A host restart, an update or a lost machine loses none of them.
4. **Roles that hand over cleanly.** A role's holder can change (wedged, retired, updated) and a sender who
   addresses the role reaches the current holder, with the outgoing holder's notes travelling with the seat.

Done-when for the whole program: the Chief can retire its watcher loop, `launch-queue` folder, claim files,
verdict folder and `CURRENT-IDS.txt` for a project run on the product alone, and a beta tester can run the same
project with only the installed app.

## 2. What the Chief's machinery does today

| Duty | Today (fleet-only) | Where it lives |
|---|---|---|
| Launch readers for each open, unheld, non-draft, not-red head with no verdict and no claim | Chief watcher, every 3 minutes | `chief-tools`, OneDrive `launch-requests` |
| Families per head: one for non-sensitive, two for sensitive; Fleet always two | Merge-rule policy, applied by the watcher | `pipeline-rules.md` |
| Verdict delivery | A text file per head and family, first line `VERDICT <repo>#<n> <head> <model> FULL CLEAN\|NOT CLEAN` | OneDrive `Verdicts` folder |
| Reader claims | A claim per head; a dead reader's claim is cleared by hand (the cause of #6894) | Chief state |
| Idle nudges, stalls, health | Each coordinator's own background watcher on roster state | Per-coordinator script |
| Launch queue | Request files per lead | OneDrive `launch-queue` |
| Who holds a role | `CURRENT-IDS.txt`, edited by the Chief | OneDrive |
| Ending sessions | Chief ends; readers also end when idle (#7165, merged) | Chief and host |

The pain is the same each time: a file or a loop on one machine is the only copy, so a reboot, a wedge or a
changed id silently stops the work.

## 3. What already exists to build on

| Piece | What it gives this program |
|---|---|
| #7232 (merged) | A session with no fleet name publishes the title a person gave it, so the roster can find it |
| #7260 | `fleet.list` roles view: one row per role from one registry snapshot and one seat read (dark; sensitive) |
| #7165 (merged) | The host ends an idle agent-launched reviewer after 10 quiet minutes |
| #7264, #7265, #7270 | Launch-request index L1a store, L1b relay messages, L2 host publisher (all dark behind `launchIndexV1`) |
| #7266 | Update health judgment (U4b), so a host switch can be judged healthy before it commits |
| #7267, #7268 | Session adoption record and the inbox hand-over of a lane's queued items (inert) |
| #7238 | Seat succession: a lapse is not stop proof; quiesce, end, vacate (sensitive) |
| #7269 | A remembered-activity hint is not a changed target (false `targetChanged` on live sends) |
| #6894 | Release and relaunch a reader claim older than 45 minutes whose session is gone (native, no `.ps1`) |
| Session supervisor | Pure policy over verified roster facts; reaper first, dry-run first |

None of these is a coordination feature by itself. Each slice below names which it extends.

## 4. Capabilities, outcomes and slices

Slice size follows the repository cap (400 WHOLE lines, sensitive included; 460 only for review fixes). A slice is dark
until Engineering names its activation. Lane names are the current builder lanes; Engineering may move a slice.

### C1. Automatic review per PR head

**Outcome.** When a head is pushed, the product launches the required readers, collects their verdicts as
records, and ends the readers. Quality still gates and arms; the product never merges.

**Done-when.**
- A reviewable head (open, non-draft, not red, not held, no live claim) gets the required families without a
  message from anyone: one family for non-sensitive, two for sensitive. The family rule is read from the
  project's merge-rule policy, not hard-coded.
- The pair is launched natively through the launch queue (C3), each with a claim on `<repo>#<n>@<head>` and
  family.
- Each reader writes one **verdict record**: repo, PR, full head, model, family, `FULL`, `CLEAN` or
  `NOT CLEAN`, with its findings text. A record is append-once, bound to the exact head; a changed head makes the
  old record stale, never reused. Partial reads and failed writes produce no record.
- A `NOT CLEAN` record is routed to the PR owner's session; a `CLEAN` record is available to Quality's receipt
  step. Readers keep posting their own receipts and statuses; qualification and arming stay with Quality and the
  merge rule (the current policy); this program changes where verdicts live, not who judges them.
- A reader ends itself when its record is written. The idle end (#7165) stays as the backstop.
- A claim with no verdict after 45 minutes and no live session is released and relaunched once per head and
  family, then escalated (#6894).
- Hold, focus notes and carried verdicts (a verdict carried over when the patch is unchanged) are product
  settings and records, not files in a shared folder.

| Slice | Outcome | Lane | Extends |
|---|---|---|---|
| C1a | Verdict record store: append-once per head and family, fenced, readable by the PR's coordinator and Quality | ROSTER | #7264 store pattern |
| C1b | Reader tool to submit a verdict record (replaces the file write); refuses partial or wrong-head reads | NATIVE | MCP tools |
| C1c | Review trigger: for each reviewable head, decide the families and request the launches; reads head state from the project provider | CI | repo-side policy pack |
| C1d | Paired launch with claim and automatic end on verdict; relaunch-once on a dead reader | NATIVE | #7165, #6894 |
| C1e | Carry, hold and focus as records; routing of `NOT CLEAN` to the PR owner | MESSAGING | role send (C4) |

Sensitive: C1a, C1b, C1d (they decide what counts as a review). Provider: ADO first for beta, GitHub second,
per the beta contract; the slice reads head state behind the project's existing provider seam.

### C2. Built-in coordinator role with a watch loop

**Outcome.** A coordinator is a built-in role, not a prompt a person pastes. Its loop runs in the host with no
model tokens and tells the coordinator, or acts within granted bounds, when something needs attention.

**Done-when.**
- The role has a catalog entry (#6862) with a default prompt, an end-when rule and a seat (C4).
- The watch reads the verified roster, never transcripts or file times, and detects: a session at a prompt or
  waiting 5 or more minutes, idle 20 or more minutes, missing, wedged (queued messages unread), and a blocked
  tool with unconsumed input.
- It acts only inside the supervisor's rules: a nudge is a message, an end follows the existing work-preserving
  checks and grants, and it never answers a trust or person-confirmation prompt.
- Exceptions go to the coordinator's inbox and the app's session card as one digest, not a flood and not a new
  paging channel; a repeated episode is reported once.
- A person can switch the loop off, and the owner kill switch stops it.

| Slice | Outcome | Lane | Extends |
|---|---|---|---|
| C2a | Coordinator role definition and defaults in the role catalog | NATIVE | #6862, role roster |
| C2b | Watch policy: idle, prompt-wait, missing, wedged-inbox, blocked-input episodes over roster facts (pure, dry-run first) | NATIVE | session supervisor |
| C2c | Digest and nudge delivery with episode de-duplication and a settings switch | MESSAGING | inbox, session watch |
| C2d | Health report on the roster: host version, update state, load | ROSTER | #7266, load heartbeat |

### C3. Launch queue and claims as host and relay state

**Outcome.** "Please launch this" and "I am reading this head" are durable records that any machine can see and
any restart keeps.

**Done-when.**
- A launch request is queued, not refused as busy; it survives a host restart and an update; its outcome is
  readable by request id from any eligible machine (the launch-request index).
- A claim is one record per subject (for example a head and family), with an owner session, a start time and an
  expiry. Two coordinators cannot both claim the same subject. An expired claim with a gone session is
  released by the host (C1d), logged by code only, never silently stolen from a live session.
- Both are account and project scoped, fenced and stopped by the existing kill switch; unavailable means hold.
- The `launch-queue` folder, `launched-sessions` ledger and claim files are no longer read for a
  product-only project. The fleet keeps them until its own cutover is signed off.

| Slice | Outcome | Lane | Extends |
|---|---|---|---|
| C3a | Finish the launch-request index (reader side and recovery) | ROSTER | #7264, #7265, #7270 |
| C3b | Claim store: acquire, renew, release, expire; one holder per subject | ROSTER | seat table and fence |
| C3c | Host claim client and the CLI/MCP verbs (`claims list`, `claims release` by a person) | NATIVE | C3b |
| C3d | Fleet cutover: the fleet reads the product queue and claims; folder and ledger go read-only | CI | fleet-tools-to-host |

### C4. Role handover and send by role

**Outcome.** A sender addresses a role; the product delivers to the seat's current holder. When the holder
changes, the next holder gets the previous one's handover.

**Done-when.**
- A role seat has one holder at a time. A wedged or retired holder is replaced through the succession rules
  (#7238): a lapse is not proof of stop, the old holder is confirmed stopped, and a person can vacate a seat.
- `send --role <role>` (and the matching MCP tool) resolves the seat's holder at send time, applies the same
  live checks and refusals as a send by session id, and names the holder it reached. A stale id is not a
  failure mode.
- A reference to the outgoing holder's handover artifact (never the note body, per the beta privacy boundary) and
  the queued items move with the seat (the inbox adoption hand-over, #7268); the successor sees them on its first
  read.
- `CURRENT-IDS.txt` is generated from the roster roles view (#7260) for the fleet's remaining needs, then
  retired.
- An update never drops a seat or a claim: the host switch carries both (UPDATES lane).

| Slice | Outcome | Lane | Extends |
|---|---|---|---|
| C4a | Seat succession end to end: quiesce, end, vacate, successor claim | ROSTER | #7238, roster seats |
| C4b | Role send: resolve by role at send time, same refusals, names the holder reached | MESSAGING | #7260, #7269 |
| C4c | Handover artifact reference on the seat: set at quiesce, read by the successor, queued items moved | MESSAGING | #7267, #7268 |
| C4d | Seats and claims survive a host update (restart test with fakes) | UPDATES | #7266, update restart test |
| C4e | Roles view feeds the fleet's ids file, then the file is removed | CI | #7260 |

### C5. What stays fleet-only

These stay in slipgates-fleet because they are this project's policy, not capabilities every beta user needs.
Engineering may rule a piece into the product later; none of it is promised here.

- The pipeline rules, owner-decision register and role documents of this project.
- Merge-rule policy values: which paths are sensitive, which families count, the required CI jobs and waivers.
  The product reads the policy; it does not own it.
- Quality's gate judgment, verification of reader receipts and statuses, qualification, and exact-head arming and merging.
- Cost, model and reader-cap choices for this fleet (the product exposes settings; the fleet chooses values).
- Machine setup and installers for the fleet's VMs.
- The Chief's own briefs, builder roster and review of owner-facing decisions.

## 5. Order

1. **Foundations first** (already moving): the launch-request index (C3a), seat succession (C4a), role send
   (C4b) and the verdict record store (C1a).
2. **Review next**: C1b, C1c, C1d, then C1e. This is the capability the owner named first and the one that
   removes the most Chief load.
3. **Coordinator**: C2a to C2d once the supervisor's dry-run evidence passes.
4. **Handover and cutover**: C4c to C4e and C3b to C3d, with the fleet cutting over one project at a time.

Each step is dark and flagged. Activation, and what proof it needs (fakes, a replay of past heads, a
dry-run beside the Chief's watcher), is Engineering's call. The Chief's watcher stays on until the product loop
has matched it on a real project for a period Engineering names.

## 6. Rules these slices keep

- Native first, no new `.ps1`, no Home Assistant path, no paste-path work.
- Existing grants, person approval, trust prompts, kill switches, work-preserving end checks and the sensitive
  two-family review stay in force. A record, a claim or a seat never authorizes an action by itself.
- No token or authorization header on any command line; no new credential for a loop.
- State is behind the relay and fenced. If it is unavailable, work holds; nothing falls back to a file.
- Records carry no transcript text beyond the verdict the reader chose to write.
- Quality alone gates and arms; the product's review is an input to Quality, not a replacement.

## 7. Open questions for Engineering

1. Where does head discovery live: a host poller, a provider webhook through the relay, or the repo-side pack
   (C1c)? Quota rules say no polling of GitHub; ADO needs its own answer.
2. Is the verdict record in the session log store, the seat table or a new relay table (C1a)?
3. Who posts the receipt once a verdict record exists: the reader's current mechanism, or a role-App admission
   later? This note assumes the reader's mechanism and no change.
4. Does the coordinator act on its own (nudge, end) at activation, or only report for a first period (C2)?
5. Which slices can run in parallel without touching the same files, given the lane file custody?
