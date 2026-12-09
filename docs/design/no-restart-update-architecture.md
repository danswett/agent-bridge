# No-restart update architecture (#6371)

Status: design for review (Opus writes; gpt-6-astra reviews before any build slice, owner 21:07 PT Dec 8).
Epic: [#6362](https://github.com/danswett/agent-bridge/issues/6362). S4 [#6367](https://github.com/danswett/agent-bridge/issues/6367)
and S5 [#6368](https://github.com/danswett/agent-bridge/issues/6368) stay HELD for approved design and census; S4 also needs timings.
Doc only. The §6 table check, its pins and test selection, the durable receiver journal, sender
outbox, launch queue and the red-first fake-host restart test (§5a) land in the tests slice.

The owner's end state (Dec 8 21:04 PT): "Update without restarting at all, unless it is REALLY a critical process; then it should be as quick as just restarting the process. Everything downloads and loads in the background."

The owner's design rule (Dec 9 01:15 PT): updates never wait on sessions or questions; sessions
are re-attached after the update; every other skip or defer condition is justified or removed (§5b).

It **builds on** [update-coordinator.md](update-coordinator.md) (#2869, slots and
the activation pointer) and [updates-fast-fleet-update.md](updates-fast-fleet-update.md) (#2225,
detection, Update all, halt policy). It does not replace either.

Citations: `main` at 9af4ba392. App = `AgentBridge.exe`; Host = `agent-bridge-host`;
hostw = `agent-bridge-hostw`; slot = immutable release folder (update-coordinator.md C/D).

## 1. Where updates stand

**One update restarts everything under the install root:** app, hostw, host and in-flight injectors.
`Platform.ApplyAndRestart` runs Velopack `Update.exe`, replaces `...\AgentBridgeApp\current`
and relaunches app then host (`HostManager.StopAndApplyAsync`, HostManager.cs:600;
AutoUpdater.cs:1645). `UpdateWhenReady` (Stores.cs:133) chooses only when:

- **Restart to update** waits for the person.
- **Install between turns** waits for quiet (`SettleFor` 5 s, at most 6 h) inside the 02:00-05:00
  PT window (#4468). The target removes this quiet wait (owner rule); the window stays a schedule.

Three costs follow: locked files prevent replacing `current` (DiagTrack holding `mscordaccore.dll`,
#3343; Restart Manager's 10/20/40/60-minute wait is only a fallback); the app must be running
to install (S5); and host restart is not yet session-safe. Consoles outlive the host and their instance
ids hash machine, session, pid and process start (agent-principals.md:156, :321).
`RestoreRecorder` reloads settings (agent-resume.md:74), but VM4 lost its lists about 19:35 PT Dec 8
and its machine `lastSeen` froze for 85 minutes (#6362, #6308; docs/protocol/roster.md:55-64).

**On main, disabled or unwired (#2869):** `SlotPayloadRules`, `SlotPreparation`, `HostwBundle`,
`CoordinatorImage`, `CoordinatorHandoff`, `UpdateCoordinator`, `UpdateCoordinatorRequest` and
`UpdateApplyRetry` (E, pre-commit only), all in src/AgentBridge.App.Core.
`VersionSkewHeal` is live through `AutoUpdater.HealHostAsync` (AutoUpdater.cs:832-848).
**Not on main:** `SlotPointer` (D1), stable-entry aliases (D2), `SlotMigration` (D3a), the slot
locator/atomic migration (D3b/D3c), `SlotActivation`, or a headless updater (open #3810/#3938/#3948).

**Host-only precedent:** `VersionSkewHeal` asks `host.restart`; exit 75 restarts from hostw's folder
(docs/app-windows.md:832-848; HostLauncher/Program.cs:12, :43). Sessions survive while the roster
shows `restarting` (docs/protocol/host-gone.md:353).

## 2. Shape

Each immutable release has its own slot; one file chooses the active slot for the next start.

```
background download/verify -> immutable leased slot -> gates -> atomic active-slot.json
    -> host-only switch, re-resolve and health gate; other components swap on next start
```

Nothing live is replaced (#3343); commit needs no app (S5); only the slot hostw/host pair restarts
(S4), not the app, consoles, hooks or PWA. Rollback changes a pointer, not bytes (#2225 §10.2).

## 3. (a) Staging in the background

Each release is filled whole into `root\slots\<release-identity>-<package-digest>`, validated,
then immutable (update-coordinator.md C/D). Readers hold leases; in-use slots are never deleted.
The app or host stages under `UpdateCoordinator`'s single package-writer lock. Host discovery
already uses the shared `ReleaseDiscovery` cache (src/AgentBridge.Host/HostUpdates.cs:28).
Under that lock, staging defers while a transaction is pending and proceeds inertly after terminal
`failed-recovery` (§5b). U7 moves the App.Core slot types into a shared library for headless
staging; no Windows service: this is a per-user LocalAppData install with an always-on logon-task
hostw/host pair.

Trust stays: feed checksum before/after download (`VelopackUpdater.DownloadAsync`,
src/AgentBridge.App/Platform.cs:171-189), publish Authenticode checks and `HostwBundle` validation.
Halt policy (#2230/#2234) gates commit, not staging. Staging stops nothing, shows no banner and
takes no session lock; the card says Ready only after validation (#2279).
Keep three managed slots (active, previous rollback target until the next successful switch,
staging), plus older leased slots (for example app N with host N+2). Delete an older slot only
after its last lease ends. The pre-staging free-space check includes leased slots and refuses
or defers with `low-disk` (epic item 7), rather than filling the disk.

## 4. (b) Swap with no restart

**Each component starts from the pointer's slot at that moment; a running process keeps its
pinned slot until it ends for its own reasons (D2).** Injector calls finish on their leased slot.
The new host refreshes Hook's serve copy at startup (src/AgentBridge.Host/Program.cs:934-938);
hooks spool while it is away.

The UI app stays on its slot while shown. It self-relaunches only when tray-only and no question,
approval or Needs-you prompt is shown; otherwise it swaps at next open/sign-in. This is not an
update wait: the update has already committed and the host serves the old app (below). It only
avoids destroying a prompt the person is looking at; prompt state lives in the host and
reattaches. Only the tray icon re-registers. The host must serve **every running app generation**,
known from leases, with negotiated capabilities rather than a hard version match. The
compatibility set also includes the last-healthy slot's app generation even without a lease: an
app opened during pending health is pinned there (§5 step 2). Defer activation if the candidate
or rollback host would drop support for any generation in that set.
"Reopen Slipgates to finish updating" remains a counted defect if a too-old app is refused.
`VersionSkewHeal` still heals host-older-than-app; app-older-than-host is expected.

PWA assets deploy through Pages (.github/workflows/pages.yml); the service worker fills the new
cache before takeover and offers Reload (pwa/sw.js:1-17). Relay uses Azure Container Apps
staging/prod revision swaps and smoke rollback (docs/relay-deploy.md), with hosts reconnecting.
Release feed and feedback inbox are separate workers, not machine processes.
Delivery and Home Assistant run inside the host; Hook/Injector are per-call. Draining means calls
finish on old slots while new calls start on new slots. Future long-lived workers must drain and
restart individually and receive a §6 row.

## 5. (c) Restart only the host, in seconds

The host is the one critical process. It holds the pipe, the relay connection, delivery and the
roster entry, and its code changes in every release.

**Switch sequence**:

1. **Gates.** All of these must pass before the switch starts; none waits on sessions or questions:
   - the slot is validated;
   - the halt policy allows the release;
   - one of these is true: the person pressed, Update all reached this machine, or the window
     allows it. An owner press bypasses the window (epic item 1).
   There is no drain: the old host's usage settle (`SettleFor` 90 s, SettledRestart.cs:16) and
   the 15 s delivery hold (app-windows.md:842-846) are removed from the update path. In-flight
   sends and launches keep their IDs across the outage instead (§5a).
   Start/find the root alias in observe-only mode, including on legacy machines; complete startup
   reconciliation before taking the commit lock. It starts no host yet. Persist a restore snapshot.
   Under the package lock, refuse a pending transaction (terminal-failure admission: step 7);
   persist `baseline-handoff` with committer pid/start time and a deadline before quiescing writes.
   A prior stager must finish first. The running observer monitors owner liveness and that deadline;
   dead owner or expiry triggers Abort handoff. Reconciliation leaves a live, unexpired handoff
   with its owner; it never aborts it merely because the pointer is not yet published.
   **Baseline.** With registry writes quiesced, cut an immutable session baseline into the
   transaction: each live session's id and instance id with its console pid and process start
   time. Registrations and discoveries arriving after the cut are queued durably, not refused;
   the new host replays them before health. Persist the baseline and queue binding, then release
   the package lock; baseline mutations revalidate transaction identity, phase and deadline under it.
   Every new registration/discovery remains durably journaled until the selected host's health
   commit and registry-writer handoff, one serialized boundary. Replay completion alone never
   enables direct writes: replay the final queued tail at that boundary, then route later writes
   normally. Rollback therefore retains arrivals after candidate replay but before health commits.
   **Abort handoff.** If acknowledgment fails or publication never occurs, persist abort intent.
   The authoritative old host (or its same-slot restart) idempotently replays that durable queue,
   then atomically returns registrations/discoveries to normal registry writes. Retain the queue
   and baseline until that host acknowledges completion; crashes resume this abort, never discard it.
2. **Commit.** Under the package lock:
   - only the matching live owner may advance its unexpired `baseline-handoff` record. Revalidate
     identity, phase and deadline under the lock before publication; an abort cannot be overwritten.
     Refuse another commit while any transaction is pending handoff, health, abort or recovery; a later
     activation waits for it to clear, so it never replaces the pending baseline or makes an
     unhealthy candidate the next rollback target;
   - complete that **switch transaction record** `update-txn.json` (generation, new slot, previous
     target (slot or absent-pointer legacy `current`), release, old pair identities and exit deadline).
     Write each JSON file to a same-directory temporary file, flush/close it, then atomically rename
     for first publication or `File.Replace` for an existing destination (D1); never replace an
     absent destination;
   - the root alias must acknowledge independent transaction observation **before** publication.
     Bind acknowledgment to transaction and alias pid/start time; recheck that instance immediately
     before pointer publication. Observation acknowledgment must not wait on the writer's held lock.
     Without it, do not commit. Startup reconciliation, under the same lock, sends an abandoned,
     expired or aborted unpublished transaction through Abort handoff before discard (old pair runs);
   - publish `active-slot.json` using that first-publication/replacement protocol: the single
     commit point, with `pending-health` phase already persisted. Before it, the old pointer
     remains authoritative. No power-loss durability claim.
   - **Launch pinning.** While any transaction record exists (any phase, including failed-recovery),
     app launches and new app starts use its recorded last-healthy slot, not the pointer. Readers
     take no package lock, so selection is one generation-validated read: read `update-txn.json`
     (generation, phase), then the pointer, lease the chosen slot, then re-read both; if either
     changed, drop that lease and retry. The record is written before the pointer, cleared only after
     health commits or an acknowledged unpublished abort (pointer unchanged), and every pointer change
     carries a new generation, so a racing start retries and never starts the candidate. Both the candidate and
     the rollback target must serve every leased app generation AND the last-healthy slot's app
     generation even when no app is open; otherwise do not commit.
3. **Exit.** Release the commit lock; record departure (#2507), checkpoint `RestoreRecorder`,
   then exit 75 (`host.restart`) for slot hosts; legacy hosts instead follow the stop-marker path.
4. **Re-resolve.** Today the launcher starts the replacement from its own folder (Program.cs:12),
   which under slots is the **old** slot. So the slot hostw passes the 75 up as a distinct
   *switch* exit code.
   - **The root alias** (`root\agent-bridge-hostw.exe`, D2, never rewritten after bootstrap, D3a)
     already watches the transaction independently; the code is only a wake hint, not custody.
     Before acknowledgment, a separate native watchdog in that same immutable launcher image
     must be running outside the observer's and slot pairs' jobs. It retains the observer's
     process handle and restarts it within 2 s of death, including detection and relaunch.
     The replacement takes the per-user observer singleton and reconciles the durable transaction;
     it retains the original absolute deadline. The watchdog never starts a host itself.
     U2/U3 bootstrap this mode for slot and legacy layouts; it adds no package or external service.
     The logon task's current `PT1M` failure retry is NOT this recovery mechanism.
     If the old host crashes or hangs after publication without returning 75, the exit deadline
     triggers recovery. It must confirm the old pair ended before starting either replacement.
     A normal switch reads the pointer once and starts the new slot's hostw, then its host.
   - **Ownership.** HostJob ties each host to its own slot hostw (#420), so the old pair has fully
     ended first. **The exit code value** is U2's to fix.
   - **First switch on a legacy machine.** The legacy `HostSupervisor` restarts the host itself
     on 75, from its own folder (HostSupervisor.cs, `HostLauncherContract.Restart`). So the first
     switch must not use 75. U3 instead:
     - the commit side writes `HostLauncherContract.StopMarker` after publication; the observer
       owns a deadline fallback to write it and stop only the recorded legacy pair if needed;
     - waits until both the legacy launcher and the host have exited;
     - then the already-observing root alias may start the slot pair.
5. **Re-adopt.** The new host loads the restore file. It finds the same consoles by pid and start
   time, so the instance ids (agent-principals.md:156) and session ids are unchanged. It
   reconnects to the relay with its machine identity and sends a roster heartbeat that advances
   `lastSeen` (#6308). Until then the roster shows `restarting` (host-gone.md:353), and the app
   and PWA hold the window (host-gone.md:184, :546).
6. **Health gate** (#6221, #2225 §10.2). The new host passes only when all of these hold within
   the gate time:
   - its pipe answers;
   - the relay accepts it;
   - restore finished and every queued registration/discovery from the baseline cut is replayed;
   - **every still-live baseline session is listed with unchanged session and instance ids.**
     A baseline session may be absent only with verified termination: no process matches its
     pid plus start time. Any failed, partial or unresolved re-adoption or discovery fails health;
     a reason string is not a pass.

   The new host writes a **health result file** bound to the transaction's generation and slot
   and to its own instance (pid plus process start time). The root alias ignores any result that
   does not match all of these.
7. **Recovery** if exit/health deadlines pass, a gate fails, or a host crashes before passing.
   The **root alias** serializes recovery and commit with the same package-writer lock.
   Re-read generation under that lock before any stop, rollback or transaction cleanup.
   In EVERY recovery path, including an already-running observer, an unpublished transaction
   requiring abort follows Abort handoff before discard, without stopping/starting hosts for the
   update or incrementing failure counts. A live, unexpired handoff is not an abort trigger. A newer generation
   wins: never stop its pair, overwrite its pointer or delete its transaction.
   Retain the lock through generation validation, rollback publication and recovery completion
   or the durable failed-recovery transition below; no wait extends the original absolute deadline.
   **Recovery intent first:** before any rollback pointer publication, persist in the transaction
   record the recovery phase and the intended rollback generation and target (same atomic write
   protocol). Each step below records its completion there. An observer that starts, or restarts
   after a crash at any boundary, resumes from the recorded phase idempotently: stop (no-op if
   already ended), publish (no-op if the pointer already holds that generation), start (no-op if
   the recorded pair is serving), accounting, cleanup. The failure is counted exactly once per
   transaction generation (see Lock-out: one atomic write, keyed by generation):
   - stop the failed slot pair and wait until both have exited;
   - publish the previous slot at a strictly newer generation, never reuse the failed generation;
     for legacy rollback, restore the recorded absent-pointer layout under the lock, retaining
     a durable generation high-water mark to prevent reuse, and clear the stop marker;
   - start the previous slot's hostw, or the legacy `current` launcher for that layout;
   - the rollback host must pass the same strict health check, including idempotent replay of
     the retained post-baseline queue and unchanged live baseline identities. Retain the queue
     and transaction until its replay/write-resumption acknowledgment; a crash resumes replay.
     Candidate replay is not proof of rollback replay. No custody cleanup before rollback health;
   - persist the failure to `UpdateState.last` with `step: host-start` (#2507), shown plainly (#6222).
   - **Lock-out.** A durable per-machine, per-release record lives beside the transaction
     record. It holds the set of counted failed generations; the count is that set's size.
     Accounting adds the generation in one atomic write (same protocol), so a replay is a no-op
     and a crash cannot double-count or lose it. After two failed switches, that release is not
     activated on that machine again until a newer one appears. It survives host and app exits.
   - `UpdateApplyRetry` (E) is **not** the recovery path: `BeforeCommitAsync` retries only before
     the commit (src/AgentBridge.App.Core/UpdateApplyRetry.cs:29); recovery is specified here.

   **Failed recovery.** If rollback fails or remains unhealthy, stop waiting by the original 60 s
   deadline. After the once-only accounting above, atomically persist terminal `failed-recovery`
   with the reason, recorded pair/pointer identities and last-healthy target; release the lock.
   The observer records the failure in `UpdateState.last` for app display, never success. Staging
   proceeds (§5b), but every entry (including logon/root aliases) starts/adopts hosts only via a fenced
   successor; a surviving rollback pair keeps journaling registrations, not normal registry writes.
   The observer re-probes prerequisites on startup, owner retry and bounded backoff, without a
   host-restart loop. Restored prerequisites admit same-slot recovery of the recorded rollback/
   last-healthy slot ONLY; a validated newer release may admit a corrective switch. All normal gates,
   including release lockout, apply; each successor's failure counts once for its own generation/release.
   Under the lock, prove pair ownership and fence prior actions by phase/transaction/generation;
   uncertainty starts nothing, reports HOLD and re-probes. Archive the terminal record durably before
   atomic replacement with a linked successor, preserving high-water mark, accounting, last-healthy/
   app pin, leases, original baseline and journaled queue (no empty recut). Startup follows the link;
   only successor strict health commits replay/write resumption, even for a late-healthy rollback pair.
   Until then, retain evidence/leases and owed message/launch IDs; never promote an unhealthy slot.

**Custody:** app `UpdateCoordinator` or host stager (U7) commits; the acknowledged root observer
outlives both hosts and owns post-commit health/recovery, never depending on a clean exit.
Successful-health cleanup revalidates generation, transaction identity AND `pending-health` phase
under the same lock, verifies both recorded pair instances are still alive (pid/start time), and
requires an unexpired health deadline; death/expiry takes recovery, even after a successful file.
Persisting recovery intent leaves that phase irreversibly; late candidate health cannot clear it,
publish success or bypass failure accounting, even before rollback publication.
Rollback/successor health uses the same liveness/deadline guards in its matching phase.
Clear only that transaction after phase-matching health or completed healthy recovery, never HOLD.

**Time budget:** S4 outage from old exit to a healthy host (new, or the rolled-back previous
slot) must be under 60 s, one absolute deadline. The candidate's exit/health deadlines are 60 s
minus a rollback reserve (stop, start previous slot, re-adopt) that S1 measures, so recovery
still fits inside the 60 s. The reserve includes the watchdog's full 2 s observer-relaunch bound;
U5 measures that real relaunch path, not a manually restarted observer. If neither host can pass,
failed-recovery is durable by 60 s; report the outage-budget breach, not a healthy recovery.
S1 ([#6364](https://github.com/danswett/agent-bridge/issues/6364)) must measure these targets:

| Step | Target | Source of the bound |
|---|---|---|
| Exit, re-resolve, start new host | ≤ 5 s | process start; no file copy |
| Restore, relay connect, first heartbeat | ≤ 15 s | S1 to measure |
| Health gate | ≤ 30 s | caps the outage |

**Coordination members (H1), phase-aware.** The owner's later 21:28 PT Dec 8 decision
([#6381](https://github.com/danswett/agent-bridge/issues/6381), [#6382](https://github.com/danswett/agent-bridge/issues/6382))
defers messaging/agent restrictions to Phase 2: Phase 1 update recovery never leaves members
policy-paused awaiting signed Resume; only the own-account boundary and owner kill switch remain.
Trust prompts stay person-only; token handling is unchanged. H1's restart pause/signed Resume
(agent-principals.md:1882-1897) is Phase 2 policy (#6382, owner go-ahead), not an update prerequisite.

## 5a. Host updating or restarting mid-send or mid-launch (owner scenario, Dec 9)

The outage in §5 (and any plain host restart) can land while a sender is mid-send or a launch is
mid-flight on the target host. Required behavior, with no new vendor hooks (today's hooks only):

- **Messages.** A message stays in the sender's custody until the target host acknowledges it.
  The sender retries under the **same message id**; the receiver dedups by id, so after reattach
  it is delivered exactly once. A re-offer of an id whose typing may already have happened is
  never blindly repeated: it is resolved from transcript/injector evidence, else stays
  `unconfirmed` under today's rules. This builds on the unwired relay custody foundation
  (`RelayMessageQueue`, request-binding dedup, message-delivery.md:225) and the rule that a
  same-UUID retry must be unchanged (message-delivery.md:651, :703-709).
- **Launches.** A launch request is keyed by `(scope, callerScopeKey, machine, requestId)` and is
  discoverable before any session exists (roster-launch-request-index.md:29-48). It queues under
  the **same request id** and runs exactly once per request id when the host is back. A request
  whose process may already have started is resolved from roster/process evidence, never
  relaunched blindly; ambiguous ones HOLD. `unconfirmed`/`busy`/`unknown` keep that identity
  (:141); a new id or reused expired id is never recovery (:146-149).
- **Outcome.** The sender sees a truthful `pending: host updating`, never a refusal or a loss.
  The roster shows `restarting` (host-gone.md:353) for the same window.
- **Maximum window.** Target: 60 s from old-host exit to a healthy host, including rollback (§5).
  Candidate timeout starts rollback early enough for that bound. If rollback also fails, report
  `host recovery failed`/HOLD from the observer by 60 s; retain IDs, never promise delivery while unhealthy.
- **Test (tests slice).** A red-first fake-host restart test drops the host mid-send and
  mid-launch and brings it back: one delivery and one launch, with the same ids, including drops
  just before and just after the irreversible effect but before it is journaled. It lands with the
  durable receiver journal, sender outbox and launch queue, not in this doc PR.

## 5b. Skips and defers kept (owner rule)

Updates never wait on sessions or questions. Every remaining skip or defer, with its reason:

- **Low disk.** Staging a slot that cannot fit would corrupt or fail mid-copy; defer with
  `low-disk` (§3, U9).
- **Halt policy** (#2230/#2234). An owner/Quality stop on a bad release; it gates commit only.
- **Pipe-compatibility defer** (§4, U8). The candidate and rollback host must serve leased app
  generations and the last-healthy app generation, including an app opened during pending health.
- **Transaction serialization** (§5 step 2). Staging and commit both check under the package lock
  and defer while any transaction is pending baseline handoff, health, abort or recovery. A stager
  already holding the lock finishes before transaction creation; no extraction/validation may
  acquire or retain it during pending health/recovery, so recovery never queues behind staging.
  Terminal `failed-recovery` releases the lock and the staging defer: inert staging into a new
  leased slot proceeds, so a corrective release first published after the failure can be prepared.
  It never touches transaction evidence or the failed, last-healthy or leased slots. Activation,
  host start/adoption and successor replacement still need step 7's fenced successor admission.
- **Two-failure lockout** (§5 step 7). Prevents a crash loop on a release that failed twice.
- **Shown-window app relaunch** (§4). Times only the app's own relaunch, never the update.
- **Trigger: owner press, Update all, or the 02:00-05:00 PT window.** These choose when an update
  starts; the window is a schedule, not a session wait. Whether it should remain is open (§9).

## 6. (d) Component table

Rows cover the package and external deployments. "Restart now" and "Target" mean:

- **yes:** an update stops a running process of this component.
- **no:** an update never stops a running process of it. It swaps on its next start or call
  (including a self-relaunch it chooses when hidden and idle), or it is not on the machine.
- **with X:** it ends and starts again exactly when X does, and it is never a restart of its own.
  This covers libraries loaded by X and a launcher whose job ties it to X.

**Rule (shrink only):**

- "Restart now" is the truth on main today; a slice that removes a restart edits its row in the PR.
- The check pins the set of **yes** rows in each column. A yes set that differs from its pinned
  set fails it: a new yes fails, and so does a pinned row that is no longer yes until the pin is
  removed in the same PR.
- Permitted **with** relationships are pinned too: a `no` to `with` change or a new dependency
  fails even without a new literal `yes`. Adding a row does not silently authorize a restart.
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
| `AgentBridge.HostLauncher` | exe, launcher | yes | with AgentBridge.Host | Today `Update.exe` stops it. Target: the immutable root observer and its separate watchdog stay running; only the slot hostw starts and ends with its host (HostJob), with no separate update restart (§5). |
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

**The check** (tests/AgentBridge.Host.Core.Tests/UpdateComponentTableTests.cs, tests slice) rejects missing
`src/`, `pwa` or `release-feed` rows, unknown/duplicate rows, invalid values/references, empty
reasons, Target yes without Restart now yes, differing yes pins and unpinned `with` relationships.
Restart now pins App/Host/HostLauncher/Injector; Target pins Host. The check, its pins and the
catalog trigger for doc-only edits land in the tests slice, not this doc PR.

## 7. (e) How S4 and S5 get there: ordered slices

Slices U1-U11 follow. Each slice starts with its tests and stays under the size cap.

- **Review.** Slices that touch the update, install or signing path need two families (Quality).
- **Activation.** Everything stays behind `SlotActivation`, which is off when absent and turned on
  only by the owner, until U10.
- **Filing.** The lead files U2-U11 as sub-issues of #6362.
- **Prerequisites, not U10 paperwork:** S0 census must be posted in #6362 before implementation
  starts; S4/U4-U6 also wait for S1 timings there and owner-approved, gpt-6-astra-reviewed design.
  S5/U7 waits for that design and census. Design work may continue; these holds remain.

| # | Slice | Depends on | Reuses | Done when |
|---|---|---|---|---|
| U1 | This doc; table check, fake-host restart test, receiver journal, sender outbox and launch queue in the tests slice | — | — | The check passes on main and fails on a `src/` folder with no row (test). The §5a fake-host restart test passes: one delivery, one launch, same ids. |
| U2 | D1 pointer, plus D2 root alias with the *switch* exit code and re-resolve | U1 | update-coordinator.md D1/D2, `HostwBundle` | Tests: two prepared slots. A switch exit code makes the root alias start the other slot's hostw exactly once. An invalid pointer fails closed. A pointer replace mid-read leaves readers on one generation. |
| U3 | D3a-c migration and stable entries | U2 | `SlotMigration` design, `SlotPreparation` | Legacy `current` is intact. The first commit routes the logon task and Run entry through the root aliases (tests). The first switch on a legacy machine uses the stop marker, not 75: a test starts from a running legacy launcher and checks that both the launcher and the host exit before the root alias starts, and that the legacy launcher never restarts the old host. |
| U4 | Host-only switch (S4 core) | U3 | `host.restart`, `VersionSkewHeal`'s ask path, `RestoreRecorder` | On a fleet VM with the setting on: these hold across three switches, from host logs: the same session ids and instance ids before and after; the app not restarted; the host serving within 20 s of exit. |
| U5 | Health gate and automatic recovery (S4) | U4, S0, S1 | #6221 health check, #2507 `step` | Tests: reject foreign health and missing/stale alias acknowledgment; reconcile on alias startup. Committer death before or after acknowledgment, up to `update-txn.json` publication but before `active-slot.json` publication, follows Abort handoff: old pair untouched, failure count unchanged. Committer death after pointer publication: the observer completes the switch or recovers, counting a failed switch generation exactly once. The running observer aborts on owner death/deadline, preserves a live unexpired owner, and refuses that owner's late commit after abort. Failed acknowledgment and pre-publication death replay post-baseline registrations on the old host and resume writes before discard; crash during abort replay loses or duplicates none. Crash/hang after commit recovers without 75; first-switch failure restores legacy and clears the marker. Recovery generations never repeat. Pending transactions refuse commit AND staging; race staging lock acquisition with commit/recovery and prove extraction never delays rollback. Race recovery/cleanup with a newer generation and preserve its pair, pointer and transaction. Rollback completes inside the same 60 s. Failed start rolls back, serves within 60 s and shows the reason. Two failed switches durably lock out the release. Strict health: a missing live baseline session, a changed session or instance id, or an unreplayed queued registration fails health; absence passes only with verified termination. Fail the candidate before/during replay AND after replay with a new registration while another health gate remains pending: rollback replays every registration exactly once and resumes writes before cleanup; crash/restart the rollback host during replay too. Crash the observer at each recovery boundary, including after stopping the candidate and before/after rollback pointer publication: the actual watchdog relaunches within 2 s and recovery resumes from intent, publishes once and counts once, inside the original 60 s. A late successful candidate health result after recovery intent, before and after observer relaunch, cannot clear recovery or failure accounting. Kill the candidate after health-file publication but before health commit; delay success consumption to/past its deadline: neither commits success or deletes evidence. Fail candidate AND rollback health with the relay unavailable: terminal failure and lock release by 60 s, one failure count, unchanged last-healthy/app pin, retained baseline/queue/IDs and a truthful failure. Restore prerequisites without a new release, exercise logon/manual start and late rollback health, or publish a newer corrective release only after terminal failure (never pre-staged): it stages inertly under the released lock, then only a fenced successor starts/adopts a host and resumes writes, preserving custody and release lockout. Crash at archive/replacement boundaries; count each failed successor once and replay once; reject superseded observers' late stop/start/health actions. App launches resolve the last-healthy slot until health commits. |
| U6 | Roster freshness across the switch (S4) | U4, #6308 | `restarting` witness, heartbeat | Machine `lastSeen` advances within one heartbeat of the new host connecting. The PWA shows no gap beyond the `restarting` window (test plus a VM log check). |
| U7 | Headless staging and commit by the host (S5) | U4 | `ReleaseDiscovery`, slot types moved to a shared library, #3810/#3938/#3948 where they fit | With the app closed on a fleet VM, an owner press takes the machine from release N to N+1 through U4's switch. The app opened later relaunches into N+1. |
| U8 | App swap on next use and N-1 pipe compatibility | U4 | capability negotiation in the pipe hello | An app on N works against a host on N+1 (test). A hidden, idle app relaunches into N+1, and a shown window never does (test). With an app on N kept shown across two successive updates, activation of N+2 is deferred while N+2 would drop pipe support that app needs (test). With the app closed on N, reject N+2 if either host cannot serve N; when compatible, open the app during pending health and verify its N pin works with both candidate and rollback hosts. With a fake file system, interleave app starts at every boundary of transaction write, pointer publication, rollback publication and health-commit cleanup: only a validated selection starts, which is the last-healthy slot until health commits and never the candidate; every tentative lease from a retried read is released. |
| U9 | Slot retention and disk budget | U3 | lease rules of D1 | At most three managed slots plus leased slots are kept. Tests: a leased slot survives cleanup; a held lease blocks deletion; the free-space check counts leased slots, and low disk defers or refuses with `low-disk` in `UpdateState.last`. |
| U10 | Acceptance proof, then activation on | U5-U9 | update-coordinator.md "acceptance proof" | SRE runs the native acceptance proof on a fleet VM. The owner turns `SlotActivation` on. In that PR the table's Restart now values drop to their Target values, and the pins shrink to match. |
| U11 | Retire the legacy in-place path | U10, soak | C2 legacy path | Once every machine runs on slots, `StopAndApplyAsync`'s file-replace route is removed. The Restart Manager wait is gone. |

**S4** = U4-U6 on U2-U3; **S5** = U7 on U4, not restart-everything. U2/U3/U9 reuse #2869,
adding the switch code, legacy takeover, acknowledged recovery, bound health and slot budget.

| #2225 work | Role here |
|---|---|
| Halt policy (#2230/#2234) | It gates the commit (§5 step 1), not staging. |
| Update all (#2273/#2274) | It drives the switch per machine. Waves stay as designed. |
| Progress (#2279, #2507) | Staging reports `downloaded`. The switch reports installing, departure, return and the failure `step` (`host-start`). |
| Health check (#6221) and failure report (#6222) | These are U5's gate and its reason text. |
| Roster update state (#6219) | It carries `restarting` and the switch result. |
| Retry (#2501/#2502) and recovery (#2277) | `UpdateApplyRetry` stays the pre-commit retry for staging and commit. Post-commit recovery and the two-failure lockout are §5 step 7. #2225 §10.2's "keep the old install" is the previous slot. |

## 8. Required S0 and S1 evidence

**S0** ([#6363](https://github.com/danswett/agent-bridge/issues/6363)) posts the ranked 14-day census
of every VM's host/updater failures in #6362 **before implementation slices start**. Locked files/
Restart Manager map to slots, app-closed to U7, host-start to U5; every other reason with a hit gets
its own eliminating slice, not just reporting.
**S1** ([#6364](https://github.com/danswett/agent-bridge/issues/6364)) posts read-only two-VM check,
download, install, restart and re-adopt timings before S4/U4-U6. Measure host stop-to-serving,
restore and relay connect (`VersionSkewHeal` is the closest sample); set U4/U5 budgets from this.
Investigate VM4's 19:35 PT Dec 8 list loss; cover the cause in restored-session health before U10.
U10 additionally requires no census failure class left without a fix slice; it does not defer S0/S1.

## 9. Open questions

1. **Product.** Is the app's self-relaunch when hidden and idle (§4) acceptable, given that the
   tray icon re-registers? The alternative is to swap only at the next open or sign-in.
2. **Engineering.** Track H1 in #6382's gate inventory for Phase 2; no Phase 1 signed-Resume gate.
3. **Engineering.** Where do the shared slot types go for U7: a new library, or Host.Core? The
   table check gives a new library a row automatically.
4. **SRE.** Who owns the U10 acceptance VM, and which fleet VM is it?
5. **Product.** Should the 02:00-05:00 PT window remain the default trigger (§5b), or should a
   release activate as soon as it is staged?
