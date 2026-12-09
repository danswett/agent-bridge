# No-restart update architecture (#6371)

Status: design for review (Opus writes; gpt-6-astra reviews before any build slice, owner
21:07 PT Dec 8). Epic: [#6362](https://github.com/danswett/agent-bridge/issues/6362).
Slices S4 [#6367](https://github.com/danswett/agent-bridge/issues/6367) and S5
[#6368](https://github.com/danswett/agent-bridge/issues/6368) stay HELD until the owner
approves this design. No product code changes with it. The only code is the component-table check
in §6.

The owner's end state (Dec 8 21:04 PT): "Update without restarting at all, unless it is REALLY a
critical process; then it should be as quick as just restarting the process. Everything downloads
and loads in the background." This doc decides:

- (a) how a release is staged;
- (b) what swaps with no restart;
- (c) how the one critical restart stays short and keeps sessions;
- (d) the component table and its check;
- (e) how S4 and S5 build toward the end state, and in what order.

It **builds on** [update-coordinator.md](update-coordinator.md) (#2869, slots and
the activation pointer) and [updates-fast-fleet-update.md](updates-fast-fleet-update.md) (#2225,
detection, Update all, halt policy). It does not replace either.

Citations are to `main` at 20960055f. "App" is the Windows app (`AgentBridge.exe`). "Host" is
`agent-bridge-host`. "hostw" is the launcher `agent-bridge-hostw`. A "slot" is an immutable
release folder (update-coordinator.md, C/D).

## 1. Where updates stand

**One update restarts everything on the machine.** After handover, `Platform.ApplyAndRestart` starts
Velopack's `Update.exe`. It stops **every process under the install root**: the app, hostw, the
host, and any injector run in flight. It then replaces `...\AgentBridgeApp\current` in place and
starts the app again, and the app starts the host again (`HostManager.StopAndApplyAsync`,
src/AgentBridge.App.Core/HostManager.cs:600; AutoUpdater.cs:1645). The two modes
(`UpdateWhenReady`, src/AgentBridge.App.Core/Stores.cs:133) choose only **when** that happens:

- **Restart to update** waits for the person.
- **Install between turns** waits for quiet (`SettleFor` 5 s, at most 6 h) inside the 02:00-05:00
  PT window (#4468).

Three costs follow:

1. **Replacing a live folder fails.** A file held open by another program stops the rename or
   replace of `current`, for example DiagTrack holding `mscordaccore.dll` (#3343). The
   Restart Manager wait (10/20/40/60 minutes) is a fallback, not a fix.
2. **The app must be running** to install, because the app runs the updater (epic item 4, S5).
3. **The host restart is not yet safe for sessions.**
   - Agent consoles are separate processes and outlive the host (agent-principals.md:321). The
     instance id hashes machine, session, pid and process start, so it is stable across host
     restarts (agent-principals.md:156).
   - A host restart reloads each session's settings from the last restore file (agent-resume.md:74,
     `RestoreRecorder`, src/AgentBridge.Host.Core/Restore/RestoreRecorder.cs).
   - Even so, VM4 lost its session lists at about 19:35 PT Dec 8. The roster's machine `lastSeen`
     froze for 85 minutes (#6362; `known[].lastSeen` is the last connected time,
     docs/protocol/roster.md:55-64; #6308).

**Already on main (#2869, all disabled or unwired):**

- **Slot preparation and validation:** `SlotPayloadRules`, `SlotPreparation`, `HostwBundle`.
- **Coordinator:** `CoordinatorImage`, `CoordinatorHandoff`, `UpdateCoordinator`,
  `UpdateCoordinatorRequest`.
- **Retry:** `UpdateApplyRetry` (E). `BeforeCommitAsync` retries only before the commit point.

All are in src/AgentBridge.App.Core. `VersionSkewHeal`, by contrast, is live: the app calls it
through `AutoUpdater.HealHostAsync` (src/AgentBridge.App.Core/AutoUpdater.cs:832-848).

**Not on main:**

- the pointer `SlotPointer` (D1);
- the stable-entry aliases (D2);
- `SlotMigration` (D3a);
- the slot locator and atomic migration (D3b/D3c);
- the `SlotActivation` setting;
- a headless updater (open PRs #3810, #3938, #3948).

**The host already restarts alone in one case.** `VersionSkewHeal` asks `host.restart`. The host
exits with 75, and hostw starts the replacement from its own folder (docs/app-windows.md:832-848;
src/AgentBridge.HostLauncher/Program.cs:12, :43). Sessions keep running, and the roster shows the
`restarting` witness meanwhile (docs/protocol/host-gone.md:353). That path is the base for (c).

## 2. Shape

Each release lives in its own slot. One small file says which slot is active. Swapping a component
means "the next start of it reads the new slot". Nothing running is ever rewritten.

```
download + verify ─► prepare slot (a) ─► gates ─► commit pointer ─► host-only switch (c)
  (background,          (immutable,        (halt,     (active-slot.json,   (exit 75, re-resolve,
   no visible effect)    leased)            quiet)     one atomic replace)  new host, health gate)
                                                                │
                              everything else picks it up on its next start (b)
```

**Why this answers each cost:**

1. **Nothing in place is renamed or replaced**, so a file held open (#3343) no longer matters.
2. **Commit and switch need no app**, so the host can drive them (S5).
3. **The critical restart becomes one process pair** (slot hostw and host). The app, agent
   consoles, hooks and the PWA are untouched (S4).
4. **Rollback is a pointer change**, not reinstalled bytes. That gives #2225 §10.2's "old version
   kept until the new one is proven".

## 3. (a) Staging in the background

**Where.** Each release goes into `root\slots\<release-identity>-<package-digest>`
(update-coordinator.md, C/D). A slot is filled whole, validated, then never written again. Readers
hold leases, so an in-use slot is never deleted.

**Who stages.**

- **Whichever of the app or the host is running.** The host already discovers releases through
  the shared `ReleaseDiscovery` cache (src/AgentBridge.Host/HostUpdates.cs:28;
  updates-fast-fleet-update.md §1).
- **One stager at a time.** The package writer lock that `UpdateCoordinator` already takes
  serializes the stagers.
- **S5 makes the host able to stage** with the app closed (§7, U7). Today the slot code is in
  App.Core, which the host does not reference. U7 moves the slot types (rules, preparation,
  pointer) into a library both reference. A Windows service is **not** chosen: the install is
  per-user under LocalAppData, and the logon-task hostw/host pair is already always on.

**Trust, unchanged:**

- the package checksum against its feed, before and after download (`VelopackUpdater.DownloadAsync`,
  src/AgentBridge.App/Platform.cs:171-189);
- the Authenticode checks at publish (updates-fast-fleet-update.md §1);
- `HostwBundle`'s closed-bundle check before a slot is usable;
- **the halt policy (#2230/#2234) gates the commit, not staging**, so staging a release that
  is later halted costs only disk.

**Invisible.** Staging shows no banner, takes no lock a session uses, and stops nothing. The card
shows "Ready" only once the slot validates (#2279 part A already reports bytes and readiness).

**Disk.** Three **managed** slots are kept, plus any slot a lease still holds:

- **active**, the one the pointer names;
- **previous**, the rollback target, kept until the next successful switch;
- **staging**, the one being prepared;
- **leased**: an older slot a running process still uses, for example a shown app on N while the
  host is on N+2. It is deleted the moment its last lease ends.

Before staging, a free-space check counts the leased slots too. If it fails, staging is refused or
deferred with a named reason (`low-disk`, census item, epic item 7) rather than fill the disk.

## 4. (b) Swap with no restart

The rule: **a component swaps on its own next start, from the slot the pointer names at that
moment.** It never swaps by being stopped. A running process keeps its slot (pinned at start, D2)
until it ends for its own reasons. So the components fall into four kinds:

- **Per-call programs.** Each call is new, so the swap is free:
  - **Injector.** A run started by the old host finishes on the old slot, which is leased.
  - **Hook.** The new host refreshes its serve copy at start (src/AgentBridge.Host/Program.cs:934-938).
    Hooks spool while the host is away.
- **The app (UI shell).** It keeps running on its old slot and swaps when it next starts.
  - **Who relaunches.** The person never has to. The app relaunches itself into the new slot only
    when no window is shown (tray only), no question, approval or Needs-you prompt is pending, and
    the machine is quiet as `SettleFor` defines it.
  - **Cost.** The tray icon re-registers. Nothing else is visible. Otherwise the swap happens at
    the next open or sign-in.
  - **Compatibility rule.** A shown app can stay open across several host updates, so "one release
    older" is not enough. The new host must serve **every app generation still running** on the
    machine, with capabilities negotiated and no hard version match. The running generations are
    known from the slot leases. If a release would drop pipe support that a running app needs, its
    activation is **deferred** until that app swaps. An app that the host still refuses as too old
    says "Reopen Slipgates to finish updating". That is the only visible case, and it is a defect
    to count.
  - **`VersionSkewHeal`.** Its rule (the host older than the app) stays. The new case, the app
    older than the host, is expected and healed by the relaunch above.
- **Web assets (PWA).** These are not in the machine package. Pages deploys them
  (.github/workflows/pages.yml).
  - The service worker fills a new release's cache whole before it takes over, then the app offers
    Reload (pwa/sw.js:1-17). That is already a hot swap on next use.
- **Cloud services.**
  - **Relay.** Azure Container Apps rolls a new revision through staging to prod, with smoke-test
    rollback (docs/relay-deploy.md). Hosts reconnect, and no machine restarts.
  - **Release feed and feedback inbox.** These are separate workers.

**Workers drain one at a time.** There is no long-lived worker process besides the app, hostw and
the host:

- **Delivery** and **Home Assistant** run inside the host.
- **Injector** and **Hook** are per-call.

So "drain" means that a call in flight ends on its old slot while new calls start on the new one.
**Any future long-lived worker** must either be per-call or drain and restart alone. It must also
get its own table row, and the check in §6 enforces the row.

## 5. (c) Restart only the host, in seconds

The host is the one critical process. It holds the pipe, the relay connection, delivery and the
roster entry, and its code changes in every release.

**Switch sequence**:

1. **Gates.** All of these must pass before the switch starts:
   - the slot is validated;
   - the halt policy allows the release;
   - the machine is quiet. This **drain** runs while the old host still serves, so it is not part
     of the outage: the host's usage probes settle (`SettledRestart.SettleFor`, 90 s,
     src/AgentBridge.Host/SettledRestart.cs:16) and the delivery gate is held up to 15 s
     (app-windows.md:842-846).
   - one of these is true: the person pressed, Update all reached this machine, or the window
     allows it. An owner press bypasses the window (epic item 1).
2. **Commit.** Under the package lock:
   - write a **switch transaction record** `update-txn.json` (generation, new slot, previous
     slot, release) with one `File.Replace`;
   - then publish `active-slot.json` the same way. This is D1, and it is the single commit
     point. Before this step, nothing has changed.

   The package lock is host-owned and dies with the host, so the transaction record is the fence
   that survives the switch.
3. **Exit.** The host records its departure (the confirmed-departure fact split from #2507) and
   saves its restore file (`RestoreRecorder`). It then exits with 75 (`host.restart`).
4. **Re-resolve.** Today the launcher starts the replacement from its own folder (Program.cs:12),
   which under slots is the **old** slot. So the slot hostw passes the 75 up as a distinct
   *switch* exit code.
   - **The root alias** (`root\agent-bridge-hostw.exe`, D2, never rewritten after bootstrap, D3a)
     takes custody of the transaction on that code. It reads the pointer once and starts the new
     slot's hostw. That hostw starts the new host.
   - **Ownership.** HostJob ties each host to its own slot hostw (#420), so the old pair has fully
     ended first.
   - **The exit code value** is U2's to fix.
   - **First switch on a legacy machine.** The legacy `HostSupervisor` restarts the host itself
     on 75, from its own folder (HostSupervisor.cs, `HostLauncherContract.Restart`). So the first
     switch must not use 75. U3 instead:
     - writes `HostLauncherContract.StopMarker`;
     - waits until both the legacy launcher and the host have exited;
     - then starts the root alias.
5. **Re-adopt.** The new host loads the restore file. It finds the same consoles by pid and start
   time, so the instance ids (agent-principals.md:156) and session ids are unchanged. It
   reconnects to the relay with its machine identity and sends a roster heartbeat that advances
   `lastSeen` (#6308). Until then the roster shows `restarting` (host-gone.md:353), and the app
   and PWA hold the window (host-gone.md:184, :546).
6. **Health gate** (#6221, #2225 §10.2). The new host passes only when all of these hold within
   the gate time:
   - its pipe answers;
   - the relay accepts it;
   - restore finished;
   - every session in the restore file is either listed or named with a reason.

   The new host writes a **health result file** bound to the transaction's generation and slot
   and to its own instance (pid plus process start time). The root alias ignores any result that
   does not match all of these.
7. **Recovery** if the gate fails, the gate time passes, or the host crashes before passing. The
   **root alias** runs it, and only while `active-slot.json` still names this transaction's
   generation (a newer commit wins):
   - stop the failed slot pair and wait until both have exited;
   - restore the previous slot's pointer from the transaction record;
   - start the previous slot's hostw;
   - persist the failure to `UpdateState.last` with `step: host-start` (#2507). The card shows
     it in plain words (#6222).
   - **Lock-out.** A durable per-machine, per-release failure count lives beside the transaction
     record. After two failed switches, that release is not activated on that machine again
     until a newer one appears. The count survives host and app exits.
   - `UpdateApplyRetry` (E) is **not** the recovery path: its `BeforeCommitAsync` retries only
     before the commit (src/AgentBridge.App.Core/UpdateApplyRetry.cs:29). Recovery and
     reactivation are specified here, separately.

**Who drives the switch.** Before the commit, whichever holds the package lock: the app's
`UpdateCoordinator`, or with the app closed, the host's stager (U7). The host never commits a
pointer and then waits for itself; the commit comes first, then exit 75. **After the commit the
root alias owns the transaction**: it outlives both hosts, watches for the matching health result
or the gate time passing, and runs recovery. It clears `update-txn.json` once the gate passes or
recovery finishes.

**Time budget.** Under 60 s per machine is S4's bar. It measures the **outage**: from the old
host's exit to the new host passing its health gate. These are targets that S1
([#6364](https://github.com/danswett/agent-bridge/issues/6364)) must measure, not claims:

| Step | Target | Source of the bound |
|---|---|---|
| Exit, re-resolve, start new host | ≤ 5 s | process start; no file copy |
| Restore, relay connect, first heartbeat | ≤ 15 s | S1 to measure |
| Health gate | ≤ 30 s | caps the outage |

Download, staging and the drain (up to 90 s of usage-probe settle plus up to 15 s of delivery
gate) all fall outside the 60 s: they happen earlier, while the old host still serves.

**Coordination members (H1).** The owner's H1 decision (agent-principals.md:1882-1897) pauses every
coordination member on a machine after **any** host restart, updates included. Members come back
only through **Resume them**, which a person signs. This design **does not change H1**:

- Plain sessions are unaffected.
- Members are paused once per update until the person resumes them.

Narrowing H1 for a verified update switch is a security question for the owner (§9, question 2),
not a slice.

## 6. (d) Component table

The rows describe the machine package, plus the deployments outside it. The values in the
"Restart now" and "Target" columns are:

- **yes:** an update stops a running process of this component.
- **no:** an update never stops a running process of it. It swaps on its next start or call
  (including a self-relaunch it chooses when hidden and idle), or it is not on the machine.
- **with X:** it ends and starts again exactly when X does, and it is never a restart of its own.
  This covers libraries loaded by X and a launcher whose job ties it to X.

**Rule (shrink only):**

- "Restart now" is the truth on main today. A slice that removes a restart edits its row in the
  same PR.
- The check pins the set of **yes** rows in each column. A yes set that differs from its pinned
  set fails it: a new yes fails, and so does a pinned row that is no longer yes until the pin is
  removed in the same PR.
- "Target" is this design. **Only the host is yes.**

<!-- component-table:start -->
| Component | Kind | Restart now | Target | Why |
|---|---|---|---|---|
| `AgentBridge.App` | exe, UI shell | yes | no | Today `Update.exe` stops it and starts it again. Target: it keeps its slot and relaunches only when hidden and idle, or at next open (§4). |
| `AgentBridge.App.Core` | library | with AgentBridge.App | with AgentBridge.App | App logic and updater. After C1 the hostw bundle carries a copy too; today hostw does not reference it. |
| `AgentBridge.Host` | exe, critical | yes | yes | It holds the pipe, relay connection, delivery and roster entry, and its code changes every release. It restarts alone in seconds with sessions re-adopted (§5). |
| `AgentBridge.Host.Core` | library | with AgentBridge.Host | with AgentBridge.Host | Host logic, restore and discovery. |
| `AgentBridge.Host.Delivery` | library | with AgentBridge.Host | with AgentBridge.Host | Delivery runs in the host process. |
| `AgentBridge.HomeAssistant` | library | with AgentBridge.Host | with AgentBridge.Host | Runs in the host (Program.cs:792-795). |
| `AgentBridge.HostLauncher` | exe, launcher | yes | with AgentBridge.Host | Today `Update.exe` stops it. Target: the root alias is never rewritten (D3a), and the slot hostw starts and ends with its host (HostJob), so it adds no restart of its own (§5). |
| `AgentBridge.Hook` | exe, per call | no | no | Each call is new. The host refreshes its serve copy at start, and calls spool while the host is away. |
| `AgentBridge.Hooks` | library | with AgentBridge.Hook | with AgentBridge.Hook | Also loaded by the host through Host.Core. |
| `AgentBridge.Injector` | exe, per call | yes | no | Today a run in flight under the install root is stopped. Target: it ends on its leased old slot, and new runs use the new one. |
| `AgentBridge.Local` | library | with AgentBridge.Host | with AgentBridge.Host | Pipe contract. The app loads it too, through App.Core. |
| `AgentBridge.Transport` | library | with AgentBridge.Host | with AgentBridge.Host | Relay transport. The app and relay load it too. |
| `AgentBridge.Protocol` | library | with AgentBridge.Host | with AgentBridge.Host | Wire types. The host, app and relay load it. |
| `AgentBridge.Roster` | library | with AgentBridge.Host | with AgentBridge.Host | Roster types. The host, app and relay load it. |
| `AgentBridge.AgentEnvelope` | library | with AgentBridge.Host | with AgentBridge.Host | Envelope types. The app loads it too. |
| `AgentBridge.FeedbackEnvelope` | library | with AgentBridge.App | with AgentBridge.App | Feedback bundle encryption, in the app. |
| `AgentBridge.FeedbackInbox` | cloud worker | no | no | A separate worker outside the machine package (docs/feedback-inbox.md). |
| `AgentBridge.ScriptRun` | library | no | no | Only tests reference it today. It gets a real row when a shipped exe loads it. |
| `AgentBridge.Relay` | cloud service | no | no | An Azure Container Apps revision swap with staging, prod and smoke rollback (docs/relay-deploy.md). Hosts reconnect. |
| `pwa` | web assets | no | no | Pages. The new service worker fills its cache whole, then the app offers Reload (pwa/sw.js). |
| `release-feed` | cloud worker | no | no | The Cloudflare release relay (infra/cloudflare/release-feed). Not on the machine. |
<!-- component-table:end -->

**The check** (tests/AgentBridge.Host.Core.Tests/UpdateComponentTableTests.cs, in this PR) reads
the table between the markers and fails if:

- a folder under `src/` has no row;
- `pwa` or `release-feed` has no row;
- a row names a project that no longer exists;
- a row repeats;
- a value is not `yes`, `no` or `with <row>`;
- a "Why" cell is empty;
- a Target of yes has a Restart now that is not yes;
- the yes set in either column differs from its pinned set. Restart now is pinned to App, Host,
  HostLauncher and Injector. Target is pinned to Host.

## 7. (e) How S4 and S5 get there: ordered slices

Slices U1-U11 follow. Each slice starts with its tests and stays under the size cap.

- **Review.** Slices that touch the update, install or signing path need two families (Quality).
- **Activation.** Everything stays behind `SlotActivation`, which is off when absent and turned on
  only by the owner, until U10.
- **Filing.** The lead files U2-U11 as sub-issues of #6362.

| # | Slice | Depends on | Reuses | Done when |
|---|---|---|---|---|
| U1 | This doc and the table check | — | — | The check passes on main and fails on a `src/` folder with no row (test). |
| U2 | D1 pointer, plus D2 root alias with the *switch* exit code and re-resolve | U1 | update-coordinator.md D1/D2, `HostwBundle` | Tests: two prepared slots. A switch exit code makes the root alias start the other slot's hostw exactly once. An invalid pointer fails closed. A pointer replace mid-read leaves readers on one generation. |
| U3 | D3a-c migration and stable entries | U2 | `SlotMigration` design, `SlotPreparation` | Legacy `current` is intact. The first commit routes the logon task and Run entry through the root aliases (tests). The first switch on a legacy machine uses the stop marker, not 75: a test starts from a running legacy launcher and checks that both the launcher and the host exit before the root alias starts, and that the legacy launcher never restarts the old host. |
| U4 | Host-only switch (S4 core) | U3 | `host.restart`, `VersionSkewHeal`'s ask path, `RestoreRecorder` | On a fleet VM with the setting on: these hold across three switches, from host logs: the same session ids and instance ids before and after; the app not restarted; the host serving within 20 s of exit. |
| U5 | Health gate and automatic recovery (S4) | U4 | #6221 health check, #2507 `step` | Tests: a health result from another generation, slot or host instance is ignored, and recovery does not run once a newer generation is committed. On an induced failing host start: the root alias stops the failed pair, the pointer is back on the previous slot and the old host is serving within 60 s, and the card shows the reason. After two failed switches the release is locked out on that machine, and the lockout survives host and app exits. |
| U6 | Roster freshness across the switch (S4) | U4, #6308 | `restarting` witness, heartbeat | Machine `lastSeen` advances within one heartbeat of the new host connecting. The PWA shows no gap beyond the `restarting` window (test plus a VM log check). |
| U7 | Headless staging and commit by the host (S5) | U4 | `ReleaseDiscovery`, slot types moved to a shared library, #3810/#3938/#3948 where they fit | With the app closed on a fleet VM, an owner press takes the machine from release N to N+1 through U4's switch. The app opened later relaunches into N+1. |
| U8 | App swap on next use and N-1 pipe compatibility | U4 | capability negotiation in the pipe hello | An app on N works against a host on N+1 (test). A hidden, idle app relaunches into N+1, and a shown window never does (test). With an app on N kept shown across two successive updates, activation of N+2 is deferred while N+2 would drop pipe support that app needs (test). |
| U9 | Slot retention and disk budget | U3 | lease rules of D1 | At most three managed slots plus leased slots are kept. Tests: a leased slot survives cleanup; a held lease blocks deletion; the free-space check counts leased slots, and low disk defers or refuses with `low-disk` in `UpdateState.last`. |
| U10 | Acceptance proof, then activation on | U5-U9 | update-coordinator.md "acceptance proof" | SRE runs the native acceptance proof on a fleet VM. The owner turns `SlotActivation` on. In that PR the table's Restart now values drop to their Target values, and the pins shrink to match. |
| U11 | Retire the legacy in-place path | U10, soak | C2 legacy path | Once every machine runs on slots, `StopAndApplyAsync`'s file-replace route is removed. The Restart Manager wait is gone. |

**S4 ([#6367](https://github.com/danswett/agent-bridge/issues/6367))** is U4 + U5 + U6, on top of
U2-U3. Its "under 60 s" is U4's sequence with §5's budget. "Same ids" is U4. "Roster fresh" is U6.
"Auto rollback with the reason shown" is U5.

**S5 ([#6368](https://github.com/danswett/agent-bridge/issues/6368))** is U7. It needs U4, because
a headless updater must not use the restart-everything path.

**U2, U3 and U9** are mostly the #2869 plan already approved in update-coordinator.md. This doc
adds only:

- the switch exit code, and the legacy stop-marker takeover for the first switch;
- the switch transaction record, the bound health result, and root-alias custody of recovery;
- the budget of three managed slots plus leased slots.

**Reuse of #2225** (epic item "do not duplicate"):

| #2225 work | Role here |
|---|---|
| Halt policy (#2230/#2234) | It gates the commit (§5 step 1), not staging. |
| Update all (#2273/#2274) | It drives the switch per machine. Waves stay as designed. |
| Progress (#2279, #2507) | Staging reports `downloaded`. The switch reports installing, departure, return and the failure `step` (`host-start`). |
| Health check (#6221) and failure report (#6222) | These are U5's gate and its reason text. |
| Roster update state (#6219) | It carries `restarting` and the switch result. |
| Retry (#2501/#2502) and recovery (#2277) | `UpdateApplyRetry` stays the pre-commit retry for staging and commit. Post-commit recovery and the two-failure lockout are §5 step 7. #2225 §10.2's "keep the old install" is the previous slot. |

## 8. What S0 and S1 must confirm

- **S0 census** ([#6363](https://github.com/danswett/agent-bridge/issues/6363)):
  - Which failures come from replacing `current` in place, and so vanish with slots (#3343 class:
    locked files, Restart Manager waits).
  - Which come from the app being closed, and so need U7.
  - Which come from the host's start, and so need U5's gate.
  - Any reason in none of these three needs its own slice, as the epic requires.
- **S1 timings** ([#6364](https://github.com/danswett/agent-bridge/issues/6364)):
  - Today's stop-to-serving time for the host alone. A `VersionSkewHeal` restart is the closest
    sample.
  - Restore and relay-connect times.
  - The cause of VM4's lost session lists at about 19:35 PT Dec 8. If restore missed them, U4's
    "every restored session listed or named" gate must cover that cause before U10.

This doc's slices do not wait for S0/S1 to be **written**, but U4's numbers and U5's gate time are
set from S1, and U10 does not start until S0 shows no failure class left without a slice.

## 9. Open questions

1. **Product.** Is the app's self-relaunch when hidden and idle (§4) acceptable, given that the
   tray icon re-registers? The alternative is to swap only at the next open or sign-in.
2. **Owner (security).** Should H1 stay as is for update switches, pausing coordination members
   until **Resume them**? Or should a switch into a verified, halt-checked slot carry members? This
   doc assumes H1 stands.
3. **Engineering.** Where do the shared slot types go for U7: a new library, or Host.Core? The
   table check gives a new library a row automatically.
4. **SRE.** Who owns the U10 acceptance VM, and which fleet VM is it?
