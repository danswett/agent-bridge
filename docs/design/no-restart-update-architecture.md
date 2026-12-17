# No-restart update architecture (#6371)

Status: design for review (Opus writes; gpt-6-astra reviews before build slices, owner 21:07 PT Dec 8).
Epic: [#6362](https://github.com/danswett/agent-bridge/issues/6362). S4 [#6367](https://github.com/danswett/agent-bridge/issues/6367) and
S5 [#6368](https://github.com/danswett/agent-bridge/issues/6368) stay HELD for approved design/census; S4 also needs timings.
Doc only: §6 check/pins/test selection and §5a journal/outbox/queue/restart tests need explicit scope
on [S7 #6370](https://github.com/danswett/agent-bridge/issues/6370) before implementation; U10 requires them on main.

The owner's end state (Dec 8 21:04 PT): "Update without restarting at all, unless it is REALLY a critical process; then it should be as quick as just restarting the process. Everything downloads and loads in the background."

The owner's design rule (Dec 9 01:15 PT): updates never wait on sessions or questions; sessions
are re-attached after the update; every other skip or defer condition is justified or removed (§5b).

It **builds on** [update-coordinator.md](update-coordinator.md) (#2869, slots and
the activation pointer) and [updates-fast-fleet-update.md](updates-fast-fleet-update.md) (#2225,
detection, Update all, halt policy). It does not replace either.

Citations: `main` at 9af4ba392. App = `AgentBridge.exe`; Host = `agent-bridge-host`;
hostw = `agent-bridge-hostw`; slot = immutable release folder (update-coordinator.md C/D).

## 1. Where updates stand

**Today one update restarts app, hostw, host and in-flight injectors under the install root.**
`Platform.ApplyAndRestart` runs Velopack `Update.exe`, replaces `...\AgentBridgeApp\current`, then
relaunches app/host (HostManager.cs:600; AutoUpdater.cs:1645). `UpdateWhenReady` (Stores.cs:133) waits
for **Restart to update**, or applies automatically with **Install between turns** at any time
(owner, Dec 13 10:27 PT), or inside an update window a person chose (#4468). Running turns and pending questions no longer hold automatic admission
(#6500, #6530); idle snapshots still settle for 5 s, while unread snapshots retain their hold.
The target removes the remaining session waits, not the schedule.
Locked files block `current` replacement (DiagTrack's `mscordaccore.dll`, #3343; Restart Manager's
10/20/40/60-minute wait is only a fallback); install needs the app (S5); host restart is not session-safe.
Consoles outlive the host; instance ids hash machine/session/pid/process start (agent-principals.md:156, :321).
`RestoreRecorder` reloads settings (agent-resume.md:74), but VM4 lost its lists about 19:35 PT Dec 8
and its machine `lastSeen` froze for 85 minutes (#6362, #6308; docs/protocol/roster.md:55-64).

**On main, disabled or unwired (#2869):** `SlotPayloadRules`, `SlotPreparation`, `HostwBundle`,
`CoordinatorImage`, `CoordinatorHandoff`, `UpdateCoordinator`, `UpdateCoordinatorRequest` and
`UpdateApplyRetry` (E, pre-commit only), all in src/AgentBridge.App.Core.
`VersionSkewHeal` is live through `AutoUpdater.HealHostAsync` (AutoUpdater.cs:832-848).
**On main since U1-U3, mostly unwired:** `SlotPointer` (D1), the stable entries (`SlotEntry` and the root
launcher's `StableEntryMode`, D2), `SlotMigration`'s bootstrap (D3a) and atomic publication,
`SlotActivation`, and the U2 primitives `UpdateTransaction`, `UpdateCommitter`, `BaselineHandoff`,
`UpdateObserver`, `UpdateWatchdog` and `UpdateReconciler`. **Not on main:** the slot locator
`SlotVelopackLocator` (D3b), D3c's app and host cutover, or a headless updater (open #3810/#3938/#3948).

**Host-only precedent:** `VersionSkewHeal` asks `host.restart`; exit 75 restarts from hostw's folder
(docs/app-windows.md:832-848; HostLauncher/Program.cs:12, :43). Sessions survive while the roster
shows `restarting` (docs/protocol/host-gone.md:353).

## 2. Shape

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
Under that lock, staging defers for writer intent OR a pending transaction; it proceeds inertly after terminal
`failed-recovery` (§5b). U7 moves the App.Core slot types into a shared library for headless
staging; no Windows service: this is a per-user LocalAppData install with an always-on logon-task
hostw/host pair.

Trust stays: feed checksum before/after download (`VelopackUpdater.DownloadAsync`,
src/AgentBridge.App/Platform.cs:171-189), publish Authenticode checks and `HostwBundle` validation.
Halt policy (#2230/#2234) gates commit, not staging. Staging stops nothing, shows no banner and
takes no session lock; the card says Ready only after validation (#2279).
Keep three managed slots (active, rollback until next success, staging), plus older leased slots
(app N with host N+2, for example). Delete only after the last lease ends. Count leased slots in
pre-staging free space; refuse/defer with `low-disk` (epic item 7), never fill the disk.
On main (U9b): `SlotPreparation.Prepare` and `SlotMigration.Prepare` check the root's volume before writing (payload
expanded size, plus the package when uncached, plus max(10%, 256 MiB)); short or unreadable, the install is deferred
as Refused with code `low-disk`, no backoff. Retention is #8100.

## 4. (b) Swap with no restart

**Each component starts from the pointer's slot at that moment; a running process keeps its
pinned slot until it ends for its own reasons (D2).** Injector calls finish on their leased slot.
The new host refreshes Hook's serve copy at startup (src/AgentBridge.Host/Program.cs:934-938);
hooks spool while it is away.

The shown app stays on its slot. Self-relaunch requires tray-only, no question/approval/Needs-you
prompt AND no attachments, in-flight preparation or unsent text it cannot keep in any view model
(plain reply text is saved and restored, D3a, U8c below). Recheck/fence
app input through exit; a new draft cancels relaunch. Otherwise retain the app until person-chosen
close/open or sign-in: hiding is not proof of no work. Host activation never waits. Host prompts
reattach; the tray icon re-registers. Serve **every running app generation** (leases) by negotiated
capabilities, not a hard version match, PLUS the last-healthy app generation without a lease:
apps opened during pending health pin there (§5 step 2). Defer activation if either candidate or
rollback host drops any such generation. "Reopen Slipgates to finish updating" is still a defect.
`VersionSkewHeal` heals host-older-than-app; app-older-than-host is expected.

**U8b (#6640, ruling D2a).** Staging stamps `slots\<slot>.manifest.json` beside each slot with
`{"oldestApp":"0.1.N"}`: the slot's `PipeCompatibility.OldestApp` (src/AgentBridge.Local), read from
its own `AgentBridge.Local.dll` metadata, never by loading it. Without a stamp, admission reads that
library itself. Each installed app writes `app-leases\<pid>-<start ticks>.json` (`{"version":...}`)
once it runs and removes it on a clean exit; a lease whose process no longer runs is ignored and
removed. `AdmissionGates.AppsServed`, beside the lockout under the observer's lock, refuses the
switch with `app-older-than-slot: <app> < <floor>` while a live lease or the last-healthy app (the
pointer's current release, else legacy `current\AgentBridge.exe`) is older than the floor. It
fails closed: `slot-manifest-unreadable`, `app-lease-unreadable` or `pointer-unreadable`, and an
app release that is not `0.1.N` counts as older. The reason is logged as `update observer:
request-refused: <reason>`, as other admission refusals are, and the next trigger retries. Raise
`OldestApp` in the release that first drops pipe support an older app needs.

**U8c (#6841, ruling D3a).** Once a switch has committed (no transaction left) and the pointer's slot
is not the app's own folder, the app's one-minute update tick relaunches it from the stable root
entry with `--background`, only while all of these hold: its window is hidden in the tray; no
editor, Launch or Settings draft is open; no reply or answer is on its way; no session's turn is
running and no question waits; and every card's only draft is plain reply text (no attachment,
file being read, failed reply, question words or parked reply). Those words are saved to the
profile's `relaunch-drafts.json`, written whole, before the app quits, and put back into each
card's reply box once it shows again, only while that box is empty; what is not put back stays
saved. Check, save and quit run in one go on the UI thread, so nothing is typed or sent between
them. A damaged drafts file is never overwritten and holds the relaunch, as does a new slot the stable
entry would not start (its launch read falls back to the app's own slot), so it never relaunches in a
loop. Each reason to wait is
logged once as `update: not relaunching onto the new slot yet: <reason>`; the next tick looks again.

PWA assets deploy through Pages (.github/workflows/pages.yml); the service worker fills the new
cache before takeover and offers Reload (pwa/sw.js:1-17). Relay uses Azure Container Apps
staging/prod revision swaps and smoke rollback (docs/relay-deploy.md), with hosts reconnecting.
Release feed and feedback inbox are separate workers, not machine processes.
Delivery and Home Assistant run inside the host; Hook/Injector are per-call. Old calls retain their
slots; new calls use new slots, subject to cross-generation effect exclusion (§5 step 1).
Future long-lived workers drain and restart individually and receive a §6 row.

## 5. (c) Restart only the host, in seconds

**Switch sequence** (the host holds pipe, relay, delivery and roster; its code changes every release):

1. **Gates.** All of these must pass before the switch starts; none waits on sessions or questions:
   - the slot is validated and the halt policy allows the release;
   - owner press/Update all/window triggers it; an owner press bypasses the window (epic item 1).
   No usage drain: remove `SettleFor` 90 s (SettledRestart.cs:16) and the 15 s hold (app-windows.md:842-846); retain input integrity/IDs (§5a).
   Start/find the root alias in observe-only mode, including on legacy machines; complete startup
   reconciliation before taking the commit lock. It starts no host yet. Persist a restore snapshot.
   Before ANY new committer-helper admission or helper lock request (legacy AND slot layouts), verify
   a ready native watchdog from the immutable root launcher image, outside observer/slot jobs. It retains
   the observer handle and relaunches within 2 s of death; no readiness acknowledgment, no helper. Replacement
   takes the per-user observer singleton and reconciles with original absolute deadlines. Watchdog starts no host; observer abort/recovery never waits on readiness.
   U2/U3 bootstrap both layouts without a new package/service. The logon task's `PT1M` retry is NOT this recovery.
   App/host coordinators use an isolated one-transaction native committer in the immutable root image;
   the UI/slot host never holds the lock while a transaction is pending.
   **Serialize before admission:** retain the inert helper handle; the observer first takes the package mutex,
   waiting for any prior stager with no writer/update clock or effect fence yet. Keep accepted update custody
   and report staging pending; old host serves. Under lock, recheck slot/generation, halt/kill-switch and trigger
   eligibility (including window-only expiry); refuse invalid gates, existing intent or pending transaction (step 7).
   `AdmissionGates.Halt` (U5) is the halt gate, on the verified policy the machine's hosts last renewed
   (`ReleaseDiscovery.CachedHaltPolicy`, no request): a halted release is refused even under a stale policy, and without
   a fresh one nothing is admitted. `AdmissionGates.Window` (U5) is the trigger's eligibility: each request names its
   trigger, and an explicit one (a person's press, Update all, the launcher's `--update-switch-v1`) bypasses the install
   window and the person's hold, as the app never holds a press; one the window started is admitted only while that
   profile's window is open and nothing is held, read from its settings (unreadable settings refuse). The person's hold is
   this machine's update kill switch for unasked updates. `AdmissionGates.Lockout` (U5) refuses a release whose activation
   failed twice (`switch-failures.json`, never last-healthy recovery); a journal whose history was lost counts as one
   failure for every release. The committer asks the release's gates (its halt, its lockout) again under the lock (U5):
   closed before its record, nothing is published; closed by the commit point (a halt published after registration),
   the record moves to aborting and the old pointer stands. An aborted switch is completed by the observer once the old
   host acknowledged the abort (`UpdateReconciler.CompleteAbort`, U5): its record, handoff and intent cleared, so the next
   update may come; while no effect is fenced on the old host (fencing is its own slice), there is nothing to restore and
   the observer acknowledges it. Then durably
   register PID/start, transaction/expected generation, `startedAt`, `updateDeadline = startedAt + 60 s`
   and a nonrenewable 5 s writer deadline in `writer-intent.json`; unlock, then admit the sole helper.
   No helper lock request before that registration. Stagers recheck intent under the mutex BEFORE extraction;
   they yield while it exists, including after observer death. Clear intent only after proven helper exit AND
   durable transaction takeover, no-handoff reconciliation or acknowledged abort; pending transactions still bar staging.
   Helper lock acquisition, baseline and FINAL unlock inherit both deadlines; restart never renews them.
   Under the lock, the matching live helper revalidates intent/generation/phase/deadlines and
   persist `baseline-handoff` with the SAME identity/deadlines and old pointer/pair identities BEFORE
   fencing effects or quiescing writes; the ready observer acknowledges durable custody before either.
   The observer monitors owner liveness/deadlines; death or expiry triggers Abort handoff.
   A live, unexpired handoff stays with its owner, even before pointer publication.
   **Bounded effect handoff before publication:** requests bind transaction/generation; the old host serializes
   their APPLICATION with abort restoration, rechecking durable identity/phase/deadlines, not just at dispatch.
   Only a matching live `baseline-handoff` may fence. Before abort acknowledgment, retain a durable abort/
   supersession tombstone across cleanup/restart, so delayed requests cannot refence. Fence old-generation
   effect admission, including admitted tasks not yet spawning/typing; snapshot custody, never wait for completion.
   Reserve before spawn; bind worker PID/start before its first key, target PID/start/activation,
   session, message/attempt IDs and slot lease. Candidate/rollback/successor hosts adopt these
   content-free records before effects: preserve per-target AND machine-wide typing exclusion
   until positive worker-end proof (PID reuse is not survival). Missing acknowledgment/identity,
   including legacy's first switch, carries a durable host-wide unknown-worker fence; activation
   continues, effects stay pending/HOLD. Clear unknown only after pre-handoff spawners are fenced (even
   on an unchanged host after abort) or ended, AND a complete same-account census by injector-image identity
   across legacy/leased slots proves every possible old worker ended; denied/partial inspection stays HOLD, never time-based.
   Records/leases outlive transaction cleanup. Worker-end proof does not clear an ambiguous attempt's
   non-replay latch; composer equality never authorizes Enter or draft deletion.
   **Baseline.** Quiesce registry writes; persist an immutable transaction baseline: each live
   session/instance id and console pid/start time, bound to its durable queue, then release the lock.
   Baseline mutations revalidate transaction identity/phase/deadline under it. Later registrations/
   discoveries are durably queued, not refused, until health commit AND registry-writer handoff,
   one serialized boundary. The new host replays before health; replay completion alone never
   enables direct writes. Replay the final tail at that boundary, then route later writes normally.
   Rollback retains arrivals after candidate replay but before health commit.
   **Abort handoff.** Failed acknowledgment or no publication persists abort intent. Under the lock,
   revalidate transaction/generation, abort phase and unchanged old pointer. The authoritative old host
   (or same-slot restart) idempotently replays registrations, then acknowledges atomic restoration of
   normal registry writes AND safe effect admission for that transaction/generation. Retain unknown-worker
   fences and ambiguous-attempt non-replay latches; fresh safe sends/launches progress only when their safety
   fences permit. Keep queue/baseline until that acknowledgment; crashes resume abort, never discard it.
2. **Commit.** Under the package lock:
   - only the matching live owner advances its unexpired `baseline-handoff`; revalidate identity/
     phase/deadline and halt/trigger gates under lock before publication; never overwrite abort. Refuse another commit
     during pending handoff/health/abort/recovery: no replacing its baseline or promoting an
     unhealthy candidate to rollback target;
   - complete that **switch transaction record** `update-txn.json` (generation, new slot, previous
     target (slot or absent-pointer legacy `current`), release, old pair identities and inherited deadlines).
     Write JSON to a same-directory temporary file, flush/close, then atomically rename for first
     publication or `File.Replace` an existing destination (D1); never replace an absent destination;
   - the root alias must acknowledge independent transaction observation **before** publication.
     Bind acknowledgment to transaction and alias pid/start time; recheck that instance immediately
     before pointer publication. Observation acknowledgment must not wait on the writer's held lock.
     `UpdateAcknowledgment` (U4) carries it: the observer writes `update-ack.json` naming the record and itself,
     without the lock; the committer's acknowledgment waits for the one that names its record.
     The committer helper (U4, `CommitHelper`, the launcher's `--update-commit-v1`) waits to be named by the
     intent the observer registered for it (`UpdateRequest`), persists its handoff with the pair serving now under
     the lock, then commits; an admitted helper that ends before handing off has its intent cleared by the observer.
     `SwitchRequester` (U4) asks for one switch: it starts the root watchdog when none is ready, starts the helper
     with its ask (a new transaction, the generation after every one used), and asks the observer to admit it.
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
3. **Exit.** After committer unlock, the observer asks the recorded old host to record departure
   (#2507), checkpoint `RestoreRecorder`, then exit 75 (`host.restart`); legacy uses the stop-marker path.
   `SwitchExit` (U4a) asks for 75 only when the recorded launcher passes it up (a slot hostw the root alias started);
   otherwise, legacy's first switch included, it leaves by the stop marker. It waits for both of the old pair to end by
   an exit cutoff never later than the transaction's deadline, never renewing it; past it recovery (step 7) takes over.
4. **Re-resolve.** Today's launcher starts from its own **old-slot** folder (Program.cs:12).
   Slot hostw must therefore pass 75 up as a distinct *switch* exit code.
   - **The root alias** (`root\agent-bridge-hostw.exe`, D2, never rewritten after bootstrap, D3a)
     already watches the transaction independently; the code is only a wake hint, not custody.
     If the old host crashes or hangs after publication without returning 75, the exit deadline
     triggers recovery. It must confirm the old pair ended before starting either replacement.
     A normal switch reads the pointer once and starts the new slot's hostw, then its host.
   - **Ownership.** HostJob ties each host to its own slot hostw (#420), so the old pair has fully
     ended first. **The exit code value** is `HostLauncherContract.Switch` (76). The root alias
     marks the slot hostw it starts with `AGENT_BRIDGE_STABLE_ENTRY` (`1`, or `switch` for the
     one started after a switch, which leaves a stop marker standing rather than clearing it as a
     start on purpose would). Only a hostw so marked passes 75 up as 76; on 76 the root alias reads
     the pointer once and starts the active slot's hostw, once per switch. The app's root
     `AgentBridge.exe` returns any code unchanged.
   - **First switch on a legacy machine.** The legacy `HostSupervisor` restarts the host itself
     on 75, from its own folder (HostSupervisor.cs, `HostLauncherContract.Restart`). So the first
     switch must not use 75. U3 instead:
     - write `HostLauncherContract.StopMarker` after publication; the observer's deadline fallback
       writes it and stops only the recorded legacy pair if needed;
     - only after both legacy launcher and host exit may the observing root alias start the slot pair.
       `LegacySwitch` (U3) does this with a marker naming the switch's generation: it clears only its own marker before
       starting the root alias, so a person's Stop written meanwhile stands and nothing starts.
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

   The new host's **health result file** binds transaction generation/slot and its own pid/start.
   The root alias ignores any result that does not match all of these.
   `SwitchHealth.Judge` (U4b) is that judgment: a result for another switch or host is ignored; a missing check, a
   baseline for another switch, or a live baseline session not listed once under its ids fails by name.
   `SwitchCompletion` (U4c) composes steps 3-7 after publication: exit, then the health gate until the cutoff
   (update deadline less the rollback reserve; the exit cutoff is never later); a pass clears the transaction only
   while, under the lock, the cutoff has not passed and the new pair that passed (host and launcher) still runs. A
   failed verdict, a damaged health file, an old pair still running at its cutoff, a new pair that ended or was
   replaced before its pass was committed, or the cutoff itself starts recovery, carried to completion under the lock.
   It acts only on its own transaction: a newer generation is never recovered or cleared from it. No caller yet. A
   commit or finished recovery closes the switch under the lock (#7824): the baseline handoff first (while its record
   still stands as the takeover), then the record, then the writer intent once its helper provably exited (otherwise
   no-handoff reconciliation clears it later). Still to come: recovery clears its transaction before any rollback
   health gate (U5). U4 queues no registrations; once the registry-writer queue comes, its replay acknowledgment must
   precede the handoff's clearing.
   `UpdateObserverLoop` (U4) is the root observer's loop around it: each look carries on a recovery already
   begun, leaves terminal failed recovery, and otherwise reconciles under the lock, completing a published switch
   pending health. A relaunched observer finds the old pair gone and does not exit it again; a legacy start its
   predecessor left unfinished (the pair gone, the switch's own stop marker still standing) is finished once
   (`LegacySwitch.FinishStart`, U5), and a person's Stop in its place starts nothing. No caller yet.
   `InstallProcesses` (U4) finds this installation's pairs by image and parent: a host whose parent is the
   launcher beside it, never the same image run as an agent's helper; any doubt names no pair, so the switch
   fails safe through its health gate. Only a slot launcher the root alias started passes 75 up as Switch.
   The launcher image runs it (U4): `--update-watchdog-v1` keeps `--update-observer-v1` running, which takes the
   per-user singleton and runs the loop with `ObserverHosts` and `ObserverRecovery`; each takes only `--profile`,
   and the installation is always the image's own. The switch's trigger is `--update-switch-v1` (U4): from the root
   image, it prepares a slot from a package checked against its SHA-256 and asks `SwitchRequester` for one host-only
   switch to it, which starts the watchdog when none is ready; the app is left running.
   Its trigger says who started it (U7a): `--trigger explicit` (a person, the default) or `window` (held by the
   install window and hold at admission); with slot activation off it stages nothing and exits 3, so the host's
   or app's install keeps the legacy path.
   The host's install (U7c, Home Assistant's Install) goes through the root launcher's switch trigger first, explicit,
   with the downloaded package and its SHA-256: published, the host stays and the observer restarts it; with
   activation off a host run from legacy current goes on to the in-place install, which C5 still refuses once slots are
   in use; any other answer is a refusal. A host run from a slot finds its installation through D3b's slot locator.
   With the app closed (U7d, `HeadlessInstall`) the host carries out Install between turns itself: only when the
   profile has it (the default since Dec 14; a person's Restart to update refuses) with downloads on and no app runs for the profile (its run marker's lock); nothing waits on
   sessions or questions. It checks, downloads, renews the verified halt policy, and asks the switch with
   `--trigger window` (admission holds it
   to the window and hold, and refuses a halted or locked-out release), never in place; refusals back off.
   The in-place install (the app's helper, the coordinator adapter's Update.exe) and a switch never overlap (U7e,
   `SwitchFence`): the in-place side takes `inplace-apply.lock` alone (inheritable, so Update.exe holds it until it
   ends), then reads the switch's records (an intent, or a transaction in any phase, failed recovery included,
   refuses it); the committer, its intent standing, refuses at its gates while that lock is held. Whichever comes
   second sees the other. A root the person cannot write is refused: Update.exe would relaunch itself elevated,
   outside the lock.
   Rollback health (U5, first slice): recovery's previous pair counts as started only once its host answers on the
   profile's pipe (`ObserverRecovery.PipeAnswers`; a refusal is an answer); until then the step stays undone and
   recovery ends in terminal failed recovery at its deadline. Strict rollback health (sessions, registrations) follows.
   A recovered rollback ends the switch's custody as a commit does: its handoff while its record stands, the record,
   then the intent; a handoff that cannot go yet keeps the record, and the next look resumes the recovery and retries.
7. **Recovery** if exit/health deadlines pass, a gate fails, or a host crashes before passing.
   The **root alias** serializes recovery and commit with the same OS package-writer mutex.
   **Hung-owner takeover:** the pre-armed writer intent applies even before baseline persistence/
   acknowledgment. Expiry before OR after pointer publication terminates only that helper via its
   retained handle; prove exit, then acquire the abandoned mutex, never steal a live owner's lock.
   Requesters cannot publish/revive helpers; baseline mutations also use the helper. Re-read
   transaction/phase/generation AND pointer: unpublished means Abort handoff; only an absent baseline
   AND transaction proves no handoff began. Published means switch/recovery. Reserve takeover/reap
   inside the original 60 s; the watchdog also detects a hung lock-owning observer and proves exit
   before relaunch. Preserve both deadlines; unprovable exit is HOLD/budget breach, never unsafe success.
   Re-read generation under the lock before any host stop, rollback or transaction cleanup.
   In EVERY recovery path, unpublished aborts follow Abort handoff before discard, without update
   stops/starts or failure counts. A live unexpired handoff is not an abort trigger. A newer generation
   wins: never stop its pair, overwrite its pointer or delete its transaction.
   Retain the lock through generation validation, rollback publication and recovery completion
   or the durable failed-recovery transition below; no wait extends the original absolute deadline.
   **Recovery intent first:** before any rollback pointer publication, persist in the transaction
   record the recovery phase, intended rollback generation/target and each step's completion
   (same atomic-write protocol). After startup/crash at any boundary, resume idempotently:
   stop (no-op if ended), publish (no-op if pointer has that generation), start (no-op if recorded
   pair serves), accounting, cleanup. Count failed activations once per generation (Lock-out, atomic keyed write):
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
   - **Lock-out.** A durable per-machine/release failed-update generation set counts activations
     atomically: replay is a no-op, crashes cannot lose/double-count it. Two failures block new updates
     to that release until a newer one appears, never restoration/adoption of the recorded last-healthy
     target. Recovery failures are journaled separately once per generation, not added to that set.
   - `UpdateApplyRetry` (E) is **not** the recovery path: `BeforeCommitAsync` retries only before
     the commit (src/AgentBridge.App.Core/UpdateApplyRetry.cs:29); recovery is specified here.

   **Failed recovery.** By the original 60 s deadline, account once and atomically persist terminal
   `failed-recovery` with reason, pair/pointer identities and last-healthy target; release the lock.
   Record failure in `UpdateState.last`, never success. Staging proceeds (§5b); every entry,
   including logon/root aliases, starts/adopts hosts only via a fenced successor. A surviving rollback
   pair journals registrations, not normal registry writes. Re-probe on startup, owner retry and bounded
   backoff, not a host-restart loop. Restore the recorded rollback/last-healthy slot ONLY,
   automatically outside the window without owner press or Update all.
   Recovery bypasses trigger and failed-update activation lockout ONLY for that recorded last-healthy
   target; ownership/generation, account, kill-switch, halt and strict-health fences remain. A validated
   newer corrective switch needs all normal activation gates; its failures count in that release's failed-update
   set. Journal last-healthy successor failures separately once per generation/release; they never lock out that target.
   Under the lock, prove pair ownership and fence prior actions by phase/transaction/generation;
   uncertainty starts nothing, reports HOLD and re-probes. Archive the terminal record durably before
   atomic replacement with a linked successor, preserving high-water mark, accounting, last-healthy/
   app pin, leases, original baseline and journaled queue (no empty recut). Startup follows the link;
   only successor strict health commits replay/write resumption, even for a late-healthy rollback pair.
   Until then, retain evidence/leases and owed message/launch IDs; never promote an unhealthy slot.
   **Interruption and retry (#7824).** Sleep, power loss or a reboot can outlast the whole 60 s deadline mid-switch.
   Recovery begun after that deadline records its own recovery deadline (now plus the rollback reserve), so its steps
   still run. Without failure evidence the switch is marked interrupted: it was cut off, not judged, so nothing counts
   against its release. `UpdateReconciler.RetryRecovery` (startup re-probe or owner retry) returns a failed recovery to
   recovering at the step it reached, under a strictly later recovery deadline, and the record is cleared once every
   step is done. The app stays pinned to the last-healthy slot meanwhile.

**Custody:** app `UpdateCoordinator` or host stager (U7) requests the isolated committer;
the acknowledged root observer outlives both hosts and owns health/recovery, never relying on exit 75.
Successful-health cleanup revalidates generation, transaction identity AND `pending-health` phase
under the same lock, verifies both recorded pair instances are still alive (pid/start time), and
requires an unexpired health deadline; death/expiry takes recovery, even after a successful file.
Persisting recovery intent leaves that phase irreversibly; late candidate health cannot clear it,
publish success or bypass failure accounting, even before rollback publication.
Rollback/successor health uses the same liveness/deadline guards in its matching phase.
Clear only that transaction after phase-matching health or completed healthy recovery, never HOLD.

**Time budget:** under 60 s from post-staging writer-intent registration to healthy candidate/rollback. Baseline,
transaction, abort and recovery inherit the pre-fence absolute deadline; no reset at exit or observer restart.
Exit/health cutoffs reserve rollback, checkpoint/shutdown, hung-writer reap and the watchdog's full 2 s relaunch.
U5 measures the real path. If neither host passes, terminalize by that deadline; report failure, never success.
S1 ([#6364](https://github.com/danswett/agent-bridge/issues/6364)) measures these targets:

| Step | Target | Source of the bound |
|---|---|---|
| Handoff, checkpoint, exit, re-resolve, start new host | ≤ 5 s | within the original deadline; no file copy |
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
- **Maximum window.** Under 60 s from pre-fence writer-intent registration, including shutdown and rollback (§5).
  Exit/health cutoffs reserve rollback inside that same deadline. If rollback also fails, report
  `host recovery failed`/HOLD from the observer by 60 s; retain IDs, never promise delivery while unhealthy.
- **Test (tests slice).** A red-first fake-host restart test drops the host mid-send and
  mid-launch and brings it back: one delivery and one launch, with the same ids, including drops
  just before and just after the irreversible effect but before it is journaled. It lands with the
  durable receiver journal, sender outbox and launch queue, not in this doc PR. First cut:
  `tests/AgentBridge.Host.Tests/HostUpdateRestartTests.cs` drives the real relay sender, outbox,
  lane and `LaunchStartQueue`; relay queue, receiver journal, outbox retry and launch queue are
  fakes pending their lanes. Keep an old worker
  alive across candidate AND rollback start; a different-ID request cannot overlap its effects.
  Include missing acknowledgment/legacy-first-switch and PID reuse; complete census clears unknown,
  partial census cannot. Cleanup retains fencing; no draft submission/deletion/replay or update wait.

## 5b. Skips and defers kept (owner rule)

Updates never wait on sessions or questions. Every remaining skip or defer, with its reason:

- **Low disk.** Staging a slot that cannot fit would corrupt or fail mid-copy; defer with
  `low-disk` (§3, U9).
- **Halt policy** (#2230/#2234). An owner/Quality stop on a bad release; it gates commit only.
- **Pipe-compatibility defer** (§4, U8). The candidate and rollback host must serve leased app
  generations and the last-healthy app generation, including an app opened during pending health.
  The candidate's side is `AdmissionGates.AppsServed` (U8b, §4); the rollback host already served them.
- **Transaction serialization** (§5 step 1). Existing staging completes BEFORE timed helper admission;
  no outage/effect fence or clock starts while waiting. The observer registers intent under the mutex
  before releasing it to the helper. Stagers check intent AND transaction there before extraction:
  no staging races into the admission-to-baseline gap or queues recovery behind extraction/validation.
  Terminal `failed-recovery` releases the lock and the staging defer: inert staging into a new
  leased slot proceeds, so a corrective release first published after the failure can be prepared.
  It never touches transaction evidence or the failed, last-healthy or leased slots. Activation,
  host start/adoption and successor replacement still need step 7's fenced successor admission.
- **Two-failure update lockout** (§5 step 7). Blocks failed-update activation, never last-healthy recovery.
- **App relaunch** (§4). Shown prompts or unsent work retain only the app, never defer the host update.
- **Trigger: owner press, Update all, or Install between turns (any time by default, or a chosen window).** These choose when an update
  starts, never when same-slot recovery runs (§5 step 7); schedule retention is open (§9).

## 6. (d) Component table

Rows cover the package and external deployments. "Restart now" and "Target" mean:

- **yes:** an update stops a running process of this component.
- **no:** never stopped for update; swaps at next start/call (or §4's work-free self-relaunch), or is off-machine.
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
| `AgentBridge.HostLauncher` | exe, launcher | yes | with AgentBridge.Host | Today `Update.exe` stops it. Target: root observer/watchdog stay running; isolated committer mode owns transaction writes; only slot hostw restarts with its host (HostJob), with no separate update restart (§5). |
| `AgentBridge.Hook` | exe, per call | no | no | Each call is new. The host refreshes its serve copy at start, and calls spool while the host is away. |
| `AgentBridge.Hooks` | library | with AgentBridge.Hook | with AgentBridge.Hook | Also loaded by the host through Host.Core. |
| `AgentBridge.McpShim` | exe, per CLI session | no | no | The stable MCP server an agent CLI runs (#7455), from a private copy outside the installation, so an update does not end it; it starts the host's `mcp` server again after the update. |
| `AgentBridge.Injector` | exe, per call | yes | no | Today a run in flight under the install root is stopped. Target: it ends on its leased old slot, and new runs use the new one. |
| `AgentBridge.Local` | library | with AgentBridge.Host | with AgentBridge.Host | Pipe contract. The app loads it too, through App.Core. |
| `AgentBridge.Transport` | library | with AgentBridge.Host | with AgentBridge.Host | Relay transport. The app and relay load it too. |
| `AgentBridge.Protocol` | library | with AgentBridge.Host | with AgentBridge.Host | Wire types. The host, app and relay load it. |
| `AgentBridge.Roster` | library | with AgentBridge.Host | with AgentBridge.Host | Roster types. The host, app and relay load it. |
| `AgentBridge.AgentEnvelope` | library | with AgentBridge.Host | with AgentBridge.Host | Envelope types. The app loads it too. |
| `AgentBridge.FeedbackEnvelope` | library | with AgentBridge.App | with AgentBridge.App | Feedback bundle encryption, in the app. |
| `AgentBridge.FeedbackInbox` | cloud worker | no | no | A separate worker outside the machine package (docs/feedback-inbox.md). |
| `AgentBridge.FeedbackDispatch` | cloud function | no | no | An Azure Function outside the machine package that dispatches the feedback workflows (docs/feedback-inbox.md). |
| `AgentBridge.ScriptRun` | library | no | no | Only tests reference it today. It gets a real row when a shipped exe loads it. |
| `AgentBridge.Inbox` | library | no | no | The Copilot ACP inbox adapter (#6432). Only tests reference it today. It gets a real row when a shipped exe loads it. |
| `AgentBridge.Relay` | cloud service | no | no | An Azure Container Apps revision swap with staging, prod and smoke rollback (docs/relay-deploy.md). Hosts reconnect. |
| `pwa` | web assets | no | no | Pages. The new service worker fills its cache whole, then the app offers Reload (pwa/sw.js). |
| `release-feed` | cloud worker | no | no | The Cloudflare release relay (infra/cloudflare/release-feed). Not on the machine. |
<!-- component-table:end -->

**The check** (tests/AgentBridge.Host.Core.Tests/UpdateComponentTableTests.cs, S7 scope above) rejects missing
`src/`, `pwa` or `release-feed` rows, unknown/duplicate rows, invalid values/references, empty
reasons, Target yes without Restart now yes, differing yes pins and unpinned `with` relationships.
Pins: Restart now = App/Host/HostLauncher/Injector; Target = Host; S7 also adds doc-only catalog selection.

## 7. (e) How S4 and S5 get there: ordered slices

- **Review.** Every slice starts red-first under its size cap; update/install/signing need two families (Quality).
- **Activation.** `SlotActivation` stays off when absent, owner-only on, until U10.
- **Filing.** Before closing #6371, the lead files/links U2-U11 under #6362 and records S7's explicit U1 scope.
- **Prerequisites, not U10 paperwork:** S0 census in #6362 before implementation; S4/U4-U6 also need
  S1 timings and owner-approved, gpt-6-astra-reviewed design. S5/U7 needs design/census; design work may continue.

| # | Slice | Depends on | Reuses | Done when |
|---|---|---|---|---|
| U1 | This doc; table check, fake-host restart test, receiver journal, sender outbox and launch queue in the tests slice | — | — | The check passes on main and fails on a `src/` folder with no row (test). The §5a fake-host restart test passes: one delivery, one launch, same ids. |
| U2 | D1 pointer; D2 root observer/watchdog/isolated committer, *switch* code and re-resolve | U1 | update-coordinator.md D1/D2, `HostwBundle` | Tests: launcher image supplies all three native modes, helper cannot lock before durable admission. Two prepared slots: a switch exit code makes the root alias start the other slot's hostw exactly once. An invalid pointer fails closed. A pointer replace mid-read leaves readers on one generation. |
| U3 | D3a-c migration and stable entries; bootstrap all three launcher modes on legacy | U2 | `SlotMigration` design, `SlotPreparation` | Legacy `current` is intact; observer/watchdog/isolated committer work in both layouts. The first commit routes the logon task and Run entry through the root aliases (tests). The first switch on a legacy machine uses the stop marker, not 75: a test starts from a running legacy launcher and checks that both the launcher and the host exit before the root alias starts, and that the legacy launcher never restarts the old host. |
| U4 | Host-only switch (S4 core) | U3 | `host.restart`, `VersionSkewHeal`'s ask path, `RestoreRecorder` | On a fleet VM with the setting on: these hold across three switches, from host logs: the same session ids and instance ids before and after; the app not restarted; the host serving within 20 s of pre-fence writer-intent registration, never resetting the deadline at exit. |
| U5 | Health gate and automatic recovery (S4) | U4, S0, S1 | #6221 health check, #2507 `step` | Tests: reject foreign health and missing/stale alias acknowledgment; reconcile on alias startup. In legacy AND slot layouts, hold the staging mutex across helper admission requests for more than 5 s AND 60 s: accepted update stays staging-pending, old host serves, no writer/update clock or effect fence starts. Publish halt/kill-switch or expire a window-only trigger during that wait: admission is refused without fencing; an explicit owner/Update all trigger bypasses the window, never halt. Halt after registration but before publication takes the safe abort path. With valid gates, release staging; observer durably registers intent before unlock/helper admission. Race a second stager before helper acquisition AND after observer death: intent makes it yield without extraction; watchdog reconciliation preserves original deadlines and completes/terminalizes within 60 s of registration. In legacy AND slot layouts, crash the coordinator immediately before/after effect fencing but before `update-txn.json` publication: durable `baseline-handoff` already exists, observer abort restores safe admission, unknown-worker fences and ambiguous-attempt latches survive. Deliver a terminated helper's queued fence to the old host AFTER abort acknowledgment and cleanup, also across host restart: its durable tombstone rejects it and safe admission stays open. Committer death before or after acknowledgment, up to `update-txn.json` publication but before `active-slot.json` publication, follows Abort handoff: old pair untouched, failure count unchanged. Committer death after pointer publication: the observer completes the switch or recovers, counting a failed switch generation exactly once. Keep the committer alive but hung after mutex acquisition before baseline persistence, before acknowledgment, immediately before pointer publication AND between publication and unlock. In legacy AND slot layouts, refuse new committer-helper admission and helper lock requests without watchdog readiness; observer abort/recovery still proceeds if watchdog readiness is lost. Crash the observer before baseline persistence: the actual watchdog relaunches it within 2 s, and durable pre-helper-lock intent enforces the same 5 s deadline; bounded handle-fenced termination, proven exit before abandoned-mutex acquisition, no concurrent writer, correct abort versus recovery, unchanged deadlines and once-only failure accounting; stale requester/helper actions and PID reuse cannot affect a newer generation. Hang the lock-owning observer too and exercise watchdog takeover. The running observer aborts on owner death/deadline, preserves a live unexpired owner, and refuses that owner's late commit after abort. Failed acknowledgment and pre-publication death replay post-baseline registrations on the old host; generation/transaction-checked acknowledgment restores registry writes AND safe effect admission before discard. Prove fresh safe send and launch progress after legacy AND slot aborts with pre-handoff spawners fenced and a complete census proving every old worker ended; separately prove unknown workers and ambiguous attempts stay held. Crash during abort replay loses or duplicates none. Crash/hang after commit recovers without 75; first-switch failure restores legacy and clears the marker. Recovery generations never repeat. Pending transactions refuse commit AND staging; race staging lock acquisition with commit/recovery and prove extraction never delays rollback. Race recovery/cleanup with a newer generation and preserve its pair, pointer and transaction. Delay handoff/checkpoint/shutdown and fail candidate health: exit/health cutoffs still reserve rollback before the original pre-fence writer-intent deadline, never 60 s after exit. All switch/recovery cases measure from that same start, including failure reporting and lock release by 60 s; failed start rolls back within it and shows the reason. Two failed activations of one release durably block further activation of that release, never last-healthy recovery. Strict health: a missing live baseline session, a changed session or instance id, or an unreplayed queued registration fails health; absence passes only with verified termination. Fail the candidate before/during replay AND after replay with a new registration while another health gate remains pending: rollback replays every registration exactly once and resumes writes before cleanup; crash/restart the rollback host during replay too. Crash the observer at each recovery boundary, including after stopping the candidate and before/after rollback pointer publication: the actual watchdog relaunches within 2 s and recovery resumes from intent, publishes once and counts once, inside the original 60 s. A late successful candidate health result after recovery intent, before and after observer relaunch, cannot clear recovery or failure accounting. Kill the candidate after health-file publication but before health commit; delay success consumption to/past its deadline: neither commits success or deletes evidence. Fail candidate AND rollback health with the relay unavailable: terminal failure and lock release by 60 s, one failure count, unchanged last-healthy/app pin, retained baseline/queue/IDs and a truthful failure. Establish two failed activations of one candidate release (first rollback healthy, second rollback fails health with relay down), locking out that release. Fail two same-slot last-healthy recovery successors while the relay stays down, then restore connectivity after 05:00 PT without owner action, Update all or a newer release: bounded backoff admits last-healthy recovery/adoption despite activation lockout, passes strict health and restores writes under all retained safety fences; recovery failures remain recorded separately once without locking out that target. Also exercise logon/manual start, or publish a newer corrective release only after terminal failure (never pre-staged): it stages inertly under the released lock, then only a fenced successor starts/adopts a host and resumes writes, preserving custody and failed-update activation lockout. Crash at archive/replacement boundaries; count each failed activation successor once in its release's set and each last-healthy recovery successor once in the separate journal; replay once and reject superseded observers' late stop/start/health actions. App launches resolve the last-healthy slot until health commits. |
| U6 | Roster freshness across the switch (S4) | U4, #6308 | `restarting` witness, heartbeat | Machine `lastSeen` advances within one heartbeat of the new host connecting. The PWA shows no gap beyond the `restarting` window (test plus a VM log check). |
| U7 | Headless staging and commit by the host (S5) | U4 | `ReleaseDiscovery`, slot types moved to a shared library, #3810/#3938/#3948 where they fit | With the app closed on a fleet VM, an owner press takes the machine from release N to N+1 through U4's switch. The app opened later relaunches into N+1. |
| U8 | App swap on next use and N-1 pipe compatibility | U4 | capability negotiation in the pipe hello | An app on N works against a host on N+1 (test). A hidden app with no prompts or unsent work relaunches into N+1; a shown window never does. Compose text and attachments, hide the app, and update the host: no app exit, loss or submission. Include in-flight attachment preparation and a draft arriving between eligibility check and exit; cancel relaunch without delaying host activation. With an app on N kept shown across two successive updates, activation of N+2 is deferred while N+2 would drop pipe support that app needs (test). With the app closed on N, reject N+2 if either host cannot serve N; when compatible, open the app during pending health and verify its N pin works with both candidate and rollback hosts. With a fake file system, interleave app starts at every boundary of transaction write, pointer publication, rollback publication and health-commit cleanup: only a validated selection starts, which is the last-healthy slot until health commits and never the candidate; every tentative lease from a retried read is released. |
| U9 | Slot retention and disk budget | U3 | lease rules of D1 | At most three managed slots plus leased slots are kept. Tests: a leased slot survives cleanup; a held lease blocks deletion; the free-space check counts leased slots, and low disk defers or refuses with `low-disk` in `UpdateState.last`. |
| U10 | Acceptance proof, then activation on | U1, U5-U9 | update-coordinator.md "acceptance proof" | U1's check/pins/catalog trigger and fake-host restart test must already pass on main. SRE runs native acceptance on a fleet VM; the owner turns `SlotActivation` on. That PR shrinks Restart now values/pins to Target. |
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

**S0** ([#6363](https://github.com/danswett/agent-bridge/issues/6363)): post the ranked 14-day census of every VM's
host/updater failures in #6362 **before implementation**. Locked files/Restart Manager map to slots,
app-closed to U7, host-start to U5; every other hit gets an eliminating slice, not just reporting.
**S1** ([#6364](https://github.com/danswett/agent-bridge/issues/6364)): post read-only two-VM check/download/install/
restart/re-adopt timings before S4/U4-U6. Measure host stop-to-serving, restore and relay connect
(`VersionSkewHeal` is the closest sample); set U4/U5 budgets from this.
Investigate VM4's 19:35 PT Dec 8 list loss before U10; cover its cause in restored-session health.
U10 needs every census failure class mapped to a fix slice; it does not defer S0/S1.

## 9. Open questions

1. **Product.** Answered (owner/Chief ruling D3a, #6841): a hidden or idle app relaunches itself
   onto the new slot, never losing typed input: its draft is saved before the relaunch and restored
   after, and it never relaunches while a send or a turn is in flight (§4, U8c).
2. **Engineering.** Track H1 in #6382's gate inventory for Phase 2; no Phase 1 signed-Resume gate.
3. **Engineering.** Where do the shared slot types go for U7: a new library, or Host.Core? The
   table check gives a new library a row automatically.
4. **SRE.** Who owns the U10 acceptance VM, and which fleet VM is it?
5. **Product.** Answered (owner, Dec 13 10:27 PT): Install between turns installs at any time; the
   02:00-05:00 PT window is no longer the default, only a person's choice.
