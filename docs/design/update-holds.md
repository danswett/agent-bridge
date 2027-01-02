# Every refusal and hold in the update path

Part of #8397; this list is #8419. One row per place an update of the Slipgates app or
host can refuse, hold or wait. Rule R2 says an update is never refused because the
machine is busy, and R1 says nobody ever has to act for one; each row here is either
removed or given an end that needs no person, with a time limit.

The starting rows are section B of the Dec 18 audit of main 96f264c4
(`fable/FABLE-UPDATE-AUDIT-DEC18.txt` on the slipgates-fleet `notes` branch); row
H<n> is audit row n. This file is now the list of record; the audit stays as history.

## Rules

- A change that adds a refusal, hold or wait to the update path adds a row here, with
  its exit, in the same pull request, or it is not merged. New rows take the next free
  number and never reuse one.
- Mark each site in code with a comment `// update-hold: H<n>` (or `# update-hold: H<n>`
  in scripts) when the issue that owns the row touches it. `UpdateHoldsListTests` in
  AgentBridge.Quality.Tests fails when a tag names a row that is not here, when a tag
  sits in a file its row does not name, when a row has no owning issue, or when a named
  file does not exist.
- **Issue** is the child of #8397 that removes or bounds the row. Every row has one,
  including a new row; the test fails on an empty cell or a placeholder.
- **Exit today** is the audit's: self-recovery / remote recovery / what a person must
  do. **Sev**: FE for ever, UA until someone acts, D delayed, C cosmetic.
- **Target** is filled by the owning issue: `removed`, or the self-exit and its time
  limit. #8419 is done when no row's exit needs a person or never comes.
- **Proof** names the lab (#8399) or watched-run case that reaches the row and shows it
  ending by itself. Empty until that proof exists.
- **Sites** are files, without line numbers. Where a row names no file, the audit's
  own words stand.

## How long the host may be away (D8, as amended)

#8397's decision D8 bounds the time without a host: a normal update leaves the host away
for no more than 5 s. The owner amended it on #10737: a failed update may leave the host
away until the new one's 20 s proof timeout (#8403) runs out and the previous version
is started again by itself. The 20 s bound is kept; the window's own 5 s bound is
unchanged.


## Host will not move after a slot switch

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H1 | `src/AgentBridge.Host/CallerGuard.cs`, `src/AgentBridge.Host/LocalApi.cs` | Host cut before #8339, or app not the image the host accepts | Every stop/restart refused: "…which is not the Slipgates app beside this host; only the Slipgates app beside this host may stop, restart, sign in, change settings or read the relay account". The refused app cannot report either, so devices are told there is no app | No / no / kill the host process and start it | FE per release | #8403, #8405, #8418 | | |
| H2 | `src/AgentBridge.App.Core/HostManager.SlotHandover.cs` | Handover already attempted | `slot-handover.txt` is written before acting and never deleted; refuses for ever for the same host pid, or for an hour: "it was already handed over once for this release, and that did not move it". Advises `schtasks /End`, the action that just failed | Next app release only / no / kill the host | FE | #8403, #8406 | | |
| H3 | `src/AgentBridge.App.Core/HostManager.SlotHandover.cs` | Handover preconditions unmet (7 variants: app not in the active slot, host image unreadable, no sign-in task, task not pointing at this launcher…) | `NeedsYou`, and the heal is marked as said | No / no / person at machine | UA | #8403 | | |
| H4 | `src/AgentBridge.App.Core/AutoUpdater.cs`, `src/AgentBridge.App.Core/HostManager.SlotHandover.cs` | Handover ended the task and the host did not return | "the host is NOT running: its sign-in task was ended to move it onto X and it did not start again"; keepers may die with it. Start retried 3 times, then abandoned | Next sign-in / no / start the host | UA | #8403 | | |
| H5 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Slots on, some session always working or with a question | Heal waits for 5 s all-idle; nothing is logged while it waits | Only at a quiet moment / no / Settings Restart | FE on a busy box | #8403 | | |
| H6 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Heal sent once and host still old; or 3 heal failures | Latches `healSentFor`, `healFailures`, `healSaid`, in memory: "not restarting it again for this release", "giving up for this release" | App restart or new release / no / restart host | UA | #8403, #8406 | | |
| H7 | `src/AgentBridge.App.Core/AutoUpdater.cs` | A release is pending, halt policy stale, or (legacy) downloads off or outside the window | Heal returns silently | When the condition clears / device Install / press | D | #8403 | | |
| H8 | `src/AgentBridge.App.Core/AutoUpdater.cs`, `src/AgentBridge.Host/UpdateService.cs` | Host newer than app, or app in a non-active slot | No heal; devices see "the app is on X but the host is on Y; the update has not converged" | No / no / restart the app | UA | #8403, #8405 | | |
| H9 | `src/AgentBridge.HostLauncher/HostSupervisor.cs`, `src/AgentBridge.Host/Program.cs` | Restart of a host under a legacy launcher, or an unsupervised host | Restarts onto the same old release and reports success | No / no / stop and start through the root alias | UA, silent | #8403 | | |
| H10 | `src/AgentBridge.Host/HostControl.cs`, `src/AgentBridge.Host/SettledRestart.cs` | `host.restart` answered `restarting: true`, then the settled restart gives up | "restart not done: deliveries did not come to rest in 4 tries" in the log only | No / press again / — | UA | #8403 | | |
| H11 | `build/pack-app.ps1` | Shortcut, toast activation or pin targets `current\AgentBridge.exe` | Person runs the pre-slot app, which the slot's host refuses | No / no / start from the root alias | UA | #8400, #8413 | | |
| H12 | `src/AgentBridge.App.Core/CoordinatorHandoff.cs` | Old `current\` app on a slotted machine tries to update | Coordinator hand-off throws; generic failure loop (row 61). On download it sweeps the slot package | No / no / run the slot's app | UA | #8400, #8413 | | |

## Slot storage and the frozen launcher

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H13 | `src/AgentBridge.App.Core/SlotMigration.cs`, `src/AgentBridge.App.Core/SlotEntry.cs` | Velopack download sweeps `packages\slot-SHA256-….nupkg` | Launch falls to Previous, then `current\`: a silent downgrade. Only in host.log: "stable-entry fallback: no usable slot (PackageMismatchException: Slot package no longer matches its release digest.); starting legacy current\…" | No / no / reinstall | FE | #8400, #8407, #8410, #8413 | | |
| H14 | `src/AgentBridge.App.Core/SlotMigration.cs` | Same, at the next install; also the first-bootstrap slot's package, which every install re-verifies | Every slot install fails: "Slot package no longer matches its release digest." Re-bootstrap also refuses: "…Reinstall Slipgates from its installer." | No / no / reinstall | FE | #8400, #8407, #8410, #8413 | | |
| H15 | `src/AgentBridge.App.Core/SlotEntry.cs`, `src/AgentBridge.App.Core/HostManager.cs`, `src/AgentBridge.App.Core/SlotMigration.cs`, `src/AgentBridge.App.Core/SlotPrune.cs` | `update-txn.json` present | App alias pinned to Previous or legacy; slots switch refused "an update is under way; turn slots {on\|off} once it is done"; re-bootstrap and prune refused. Nothing writes or clears it | No / no / delete the file | FE | #8400, #8406, #8407, #8413 | | |
| H16 | `src/AgentBridge.HostLauncher/StableEntryMode.cs` | `update-txn.json` unreadable | Root `AgentBridge.exe` alias exits 1; app does not start from the Run key or alias | No / no / delete the file | FE | #8400, #8406, #8407, #8413 | | |
| H17 | `src/AgentBridge.App.Core/SlotMigration.cs` | Root aliases frozen at first bootstrap | Launcher fixes never reach the root. Only "Update startup files" replaces them, and it needs every host stopped and the package intact | No / no / press with hosts stopped | FE, structural | #8400, #8402, #8407, #8413 | | |
| H18 | `src/AgentBridge.App.Core/SlotPointer.cs`, `src/AgentBridge.App.Core/SlotPreparation.cs` | Newer release changes the pointer, verified-file or payload format | Frozen launcher refuses unknown JSON members and falls to legacy | No / no / reinstall | FE once a format changes | #8400, #8402, #8407, #8413 | | |
| H19 | `src/AgentBridge.App.Core/SlotMigration.cs` | Slots off, a legacy download, slots on again | Ledger slot's package swept; installs hit row 14; re-bootstrap refuses circularly: "this installation doesn't run from slots. Install the next update, then try again." | No / no / hand-delete ledger and aliases | FE | #8400, #8407, #8410, #8413 | | |
| H20 | `src/AgentBridge.App.Core/SlotMigration.cs` | Interrupted "Update startup files" | Every install fails: "Existing bootstrap/cache differs from verified provenance." | No / no / press again | UA | #8400, #8406, #8407, #8413 | | |
| H21 | `src/AgentBridge.App.Core/HostManager.cs` | Slots turned off | Pointer removed; hosts restart onto the pre-slot `current\`: an immediate downgrade | After the next legacy update / — / install | D | #8400, #8407, #8413 | | |
| H22 | `src/AgentBridge.App.Core/SlotPointer.cs` | Slots off while `current\` is missing | Setting is off but the pointer stays: "slots: failed: Legacy current is missing." | No / no / turn on again | UA | #8400, #8407, #8413 | | |
| H23 | `src/AgentBridge.Host/SlotVelopackLocator.cs` | `current\` missing or damaged on a slotted machine | Slot app cannot start at all: "Slot installation has no matching retained legacy manifest." | No / no / reinstall | FE | #8400, #8407, #8413 | | |
| H24 | `src/AgentBridge.App.Core/SlotEntry.cs`, `src/AgentBridge.App.Core/SlotPointer.cs` | Pointer damaged | Falls to `current\`, and no later install can publish | No / no / delete the pointer | FE | #8400, #8406, #8407, #8413 | | |
| H25 | `src/AgentBridge.App.Core/SlotPointer.cs` | Slot folder damaged and a file is held, or repair lock held over 30 s | Falls to Previous or legacy | Yes if the package is intact | D | #8400, #8407, #8413 | | |
| H26 | `src/AgentBridge.App.Core/SlotEntry.cs` | Root alias missing (antivirus quarantine of the single-file exe) | App can neither start nor register the host: "Stable launcher is missing after slot activation." | No / no / Update startup files | UA | #8400, #8407, #8413 | | |
| H27 | `src/AgentBridge.App.Core/SlotPreparation.cs` | Unusual ACL, foreign owner, or a reparse point in the path (redirected folders) | Every prepare and pin fails: "Slot has unsafe write custody: …" / "Slot preparation refuses reparse points: …" | No / no / none in product | FE on such machines | #8400, #8407, #8413 | | |
| H28 | `src/AgentBridge.App.Core/SlotDiskBudget.cs` | Low disk | "Not enough disk space to install the update (needs X, has Y)."; hand-off copies are written before the check | When space frees / press retries / free space | UA | #8400, #8407, #8413 | | |
| H29 | `src/AgentBridge.App.Core/CoordinatorHandoff.cs`, `src/AgentBridge.App.Core/SlotPrune.cs` | Coordinator folders, cached packages and verified files never deleted | Disk leak leading to row 28 | No | D | #8400, #8407, #8413 | | |
| H30 | `src/AgentBridge.App.Core/SlotMigration.cs` | `.migration.lock` or `.velopack_lock` held (prune, another profile, Velopack) | Non-waiting open fails the install; in the coordinator it becomes row 33 | Next retry | D | #8400, #8407, #8410, #8413 | | |
| H31 | `src/AgentBridge.App.Core/SlotMigration.cs` | Re-bootstrap while any host runs, including one the person cannot stop | "a bridge host runs or is starting from this installation. Stop the host in Settings, then try again." | No / no / stop every host | UA | #8400, #8407, #8413 | | |
| H32 | `src/AgentBridge.App.Core/SlotPointer.cs` | Two profiles install the same release | Previous becomes equal to Current; the fallback slot is lost | — | C | #8400, #8407, #8413 | | |

## Switching with no safety net

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H33 | `src/AgentBridge.App.Core/UpdateCoordinator.cs`, `src/AgentBridge.App/Platform.cs` | Coordinator ends anything but Completed (lock, 10-minute timeout, setting flipped, any throw) | The app already exited and is not restarted; the result file is never read | Next sign-in if the Run key is on / no / start the app | UA | #8403, #8404 | | |
| H34 | `src/AgentBridge.HostLauncher/HostSupervisor.cs` | New slot's host crashes at start | Retries after 3, 6 and 12 s, then: "the host crashed (exit code …) 4 times in a row; not starting it again: start it from the Slipgates app once the cause is fixed". No fallback to the previous slot | No / no / none in product | FE for a bad release | #8403 | | |
| H35 | `src/AgentBridge.HostLauncher/UpdateCoordinatorAdapter.cs` | New app fails to start | Nothing observes it; the Run key resolves the same slot | No / no / reinstall | FE for a bad release | #8403, #8404 | | |
| H36 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Update took but the host is broken | Host watch records Failed and checks every 5 min for a newer release | Only with a fixed release / no / reinstall old Setup | UA | #8403 | | |
| H37 | `docs/design/updates-fast-fleet-update.md` | Machine is on a halted release | Stays there; no downgrade exists (`AllowVersionDowngrade` appears nowhere) | When a higher release ships | UA | #8403, #8412 | | |
| H38 | `build/select-release-commit.ps1` | Arm64 package broken | Published anyway: "the Arm64 package is never optional, but its checks are" | Only if the broken app can still update | FE potentially | #8403, #8412 | | |
| H39 | `src/AgentBridge.HostLauncher/HostJob.cs` | Slot launcher killed | Job object kills the host; the root launcher exits; nothing restarts it | Next sign-in or app start | UA | #8403 | | |

## Stop gates and things the app cannot stop

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H40 | `src/AgentBridge.Host/HeadlessLauncher.cs`, `src/AgentBridge.App.Core/AutoUpdater.cs` | Legacy update while any connected keeper is mid-turn | Refused with the delivery text: "a delivery or typing is still in progress; the host was not stopped, try again later". App retries at 1, 2, 4, then 5 min for ever; banner says "of an unexpected error" | When quiet / Update now / wait | FE on a busy box | #8403, #8408 | | |
| H41 | `src/AgentBridge.Inbox/Adapters/Copilot/CopilotAcpAdapter.cs` | Copilot turn whose `session/prompt` response is lost | Turn never closes; row 40 never clears; held mail stays held | No / no / end the session | FE | #8403 | | |
| H42 | `src/AgentBridge.Host.Delivery/DeliveryGate.cs` | Any injector exception without proof of exit | `unknownWorker` set, never cleared: every planned stop, settled restart, remote restart and Update now is refused until the host exits | No / no / kill the host | FE | #8403 | | |
| H43 | `src/AgentBridge.Host.Delivery/DeliveryGate.cs` | Any delivery task exception | `uncertain` set, never cleared: remote restart, Update now and slot clearance refused ("not-quiet") | No / no / local Settings Restart | UA locally, FE remotely | #8403 | | |
| H44 | `src/AgentBridge.App.Core/HostManager.cs` | Settings Stop or Restart; host teardown takes over 20 s | "the host (pid N) did not exit after stopping; it was not forcibly ended because a delivery may still be active; …". After Restart the host ends up down with the stop marker kept | Next sign-in / no / press Start | UA | #8403 | | |
| H45 | `src/AgentBridge.App.Core/PackageProcesses.cs` | Any unreadable process named like the app, host or launcher, anywhere on the machine | "…bridge profile unknown host (pid N) runs and cannot be looked at." The Settings hint is not shown for this form | When it exits / no / end it or turn slots on | FE while it lives | #8403, #8407, #8408 | | |
| H46 | `src/AgentBridge.App.Core/AppUpdate.cs`, `src/AgentBridge.App.Core/HostManager.cs` | Another profile's host or app from the installation (legacy) | "another bridge profile is running from this installation … Turn on Install updates beside running sessions"; another relay account: "…signed in to another account than this profile's host, so nothing was stopped" | When it exits / no / stop it | UA | #8403, #8407 | | |
| H47 | `src/AgentBridge.App.Core/HostManager.cs` | Keeper running from the install root does not exit in 30 s (legacy) | Install fails; hourly retry stops the host each time: "a headless session's keeper (pid N) did not end for the update within …" | No / press retries and fails / end the keeper | FE, with an hourly host bounce | #8403, #8407 | | |
| H48 | `src/AgentBridge.App.Core/HostManager.cs` | Host hung with a live pipe | "the host's status remained unreadable after reconnecting; nothing was stopped". The force path is never reached; after 3 starts a day the app marks it down | No / no / kill the host | FE | #8403, #8407 | | |
| H49 | `src/AgentBridge.Local/LocalClient.cs`, `src/AgentBridge.App.Core/HostManager.cs` | App and host differ in elevation or account | Pipe refused; elevated app with no task will not start the host | No / no / relaunch at the right level | FE | #8407 | | |
| H50 | `src/AgentBridge.App.Core/LifecycleGuard.cs`, `src/AgentBridge.App/Platform.cs` | App's process ancestry contains an agent CLI or is unreadable | Every apply refused ("updating is for a person") and the host treats the app as not the app; no handover | No / no / start the app from the shell | UA | #8405, #8407 | | |
| H51 | `src/AgentBridge.App.Core/HostManager.InstallOwnership.cs`, `src/AgentBridge.App.Core/HostManager.cs` | `host.update.json` left behind and read from a different payload folder, or truncated | Every Start throws; every install throws "an update is already being installed". Mechanism confirmed; whether a layout change actually leaves one was not proven | No / no / delete the file | FE | #8406, #8407 | | |
| H52 | `src/AgentBridge.App.Core/HostManager.cs` | App quits or crashes between the update's stop and its apply | Host down, marker and record left | Next app start or sign-in | UA | #8407 | | |
| H53 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Host cannot answer the usage-probe hold | Treated as busy on every tick | When it answers / no / restart host | UA | #8407 | | |
| H54 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Update now on a busy machine | Waits for 5 s all-idle with no deadline; the press expires at 15 min | At a quiet moment / press again | FE on a busy box | #8403 | | |
| H55 | `src/AgentBridge.Host/LifecycleCoordinator.cs` | Committed departure, then the install fails | Host refuses deliveries; watchdog restarts it once at 2 min; with row 42 it stays fenced | 2-5 min | D, FE with row 42 | #8403 | | |
| H56 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Host link not connected | Nothing installs unasked; after 3 starts a day the app proceeds without the host | If the host returns / no / local Restart to update | UA | #8401 | | |
| H57 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Session snapshot incomplete or unsure | Automatic and device installs held: "the host's sessions are not yet read in full, so whether they are busy cannot be told" | When whole / no / local press | UA | #8403 | | |
| H58 | `src/AgentBridge.App.Core/HostManager.cs` | Sign-in task exists but is disabled | Start runs it regardless; it also keeps its old `current\` path. Whether the run throws was not verified | No / no / enable it | UA | #8407 | | |
| H59 | `src/AgentBridge.App.Core/HostManager.InstallOwnership.cs` | Failed multi-profile update | Another profile's host left down, logged only | That profile's next sign-in | UA, silent | #8407 | | |
| H60 | `src/AgentBridge.Host/HeadlessLauncher.cs` | Legacy update with headless sessions | Each suspended session has 2 min to resume, else marked never to load again | No | Session loss | #8439 | | |

## Engine loops and silent retries

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H61 | `src/AgentBridge.App.Core/UpdateBackoff.cs` | Any deterministic install failure | Backoff 10, 20, 40, 60, 60… min for ever, persisted; an automatic failure shows nothing locally. Devices: "update failed; trying again soon, or at Restart to update" | No; it loops | FE | #8406, #8408 | | |
| H62 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Internal cancellation before hand-over | Not counted as failure; retried every minute, uncapped: "the update was interrupted internally" | Only if transient | FE if deterministic | #8406 | | |
| H63 | `src/AgentBridge.App.Core/HostManager.cs`, `src/AgentBridge.App.Core/AutoUpdater.cs` | Slot or legacy apply; first start after a failed install | Whole stage runs synchronously on the caller's thread: about 8 package hashes, 2 copies, a full extraction. At start, a Restart Manager scan can block up to 2 min | Yes | D | #8401 | | |
| H64 | `src/AgentBridge.App.Core/DownloadMark.cs` | `update-downloaded.txt` missing, or shared with a profile on another pre-release choice | "no package downloaded for X from the source selected now has been checked; nothing was installed"; not re-downloaded in the same run | App restart | UA | #8406 | | |
| H65 | `src/AgentBridge.App.Core/ObservedUpdater.cs` | Release republished with different bytes under the same version | "the accepted update checksum changed; nothing was downloaded" | Next release | UA | #8406 | | |
| H66 | `src/AgentBridge.App/Platform.cs` | Feed gives no checksum | "the release feed gives no checksum for X, so its package cannot be verified" | No | FE for that release | #8412 | | |
| H67 | `src/AgentBridge.App.Core/ObservedUpdater.cs` | Download keeps failing | Hold 10 min doubling to 4 h, for ever: "The update didn't download. Slipgates will try again at T." | When the cause clears | D | #8406 | | |
| H68 | `src/AgentBridge.App.Core/AutoUpdater.cs` | Newer release found while an older one is ready | The ready one stops being offered | When the newer downloads | D | #8406 | | |
| H69 | `src/AgentBridge.App/App.xaml.cs` | Installed version unreadable at start | No updater for the whole run; devices told "this copy of the app was not installed by its updater" | Next app start | UA | #8401 | | |
| H70 | `src/AgentBridge.App.Core/AutoUpdater.cs` | A tick awaits something that never completes | Serialising semaphore held; banner stuck on "Restarting to update…". Occurrence not proven | App restart | UA | #8401 | | |
| H71 | `src/AgentBridge.App.Core/Stores.cs` | Preferences corrupt | Defaults load: failure counters and the person's update choices reset | Self-heals with altered choices | C | #8407 | | |
| H72 | `src/AgentBridge.App.Core/InPlaceHandoff.cs` | Legacy helper refused, or the app did not exit in 1 min | Nothing installed; host already stopped | Next app start | UA, rare | #8410 | | |

## Nobody at the machine

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H73 | `src/AgentBridge.Host/UpdateService.cs` | App closed, crashed, or start-at-sign-in off | No checks or installs; remote: "the Slipgates app is not running on this machine, and it is what installs updates". Nothing starts the app | Next sign-in if the Run key is on / no / open the app | UA | #8401, #8409 | | |
| H74 | `docs/protocol/v1-update.md` | Default "Restart to update" on an unattended box | Downloads, never installs by itself | No / remote Install each release / change the setting | UA, every release | #8401, #8409 | | |
| H75 | `src/AgentBridge.App.Core/HostManager.cs` | Nobody signed in, or asleep | Task is logon-triggered with no wake; no host, no app | On sign-in or wake | UA | #8401, #8409 | | |
| H76 | `build/publish-prerelease.ps1` | "Include pre-releases" off | Every release is a pre-release, so nothing is offered: "Up to date" | No / no / turn it on | FE, silent | #8409 | | |
| H77 | `docs/app-windows.md` | x64 package on an Arm PC | Stays on the x64 channel | No / no / reinstall | FE, degraded | #8412 | | |
| H78 | `src/AgentBridge.Host/HostUpdates.cs` | Home Assistant Install on a slotted machine, or with another profile's host or any keeper running anywhere under the installation root (`current` or any slot, since Velopack's apply ends them all; a root that can't be confirmed refuses too, #10505) | Always refused: "this installation updates through the app's slots; install from the app" | No / no / use the app | UA; the button is a dead end | #8411 | | |
| H79 | `src/AgentBridge.Host/UpdateService.cs`, `src/AgentBridge.Host/ManageService.cs` | Remote Install accepted but the app never takes it; remote manage off; read-only; restart cap (2 per 6 h) | Lapses silently after 10 min, or refused | Press again, or change config locally | D to UA | #8401 | | |

## Feed and halt policy

| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
|---|---|---|---|---|---|---|---|---|
| H80 | `src/AgentBridge.Host.Core/Updates/ReleaseDiscovery.cs` | GitHub API limited beyond the 24-72 h relay grace, blocked, or TLS intercepted | Checks fail; halt policy goes stale after 6 h, so unasked installs hold: "bad-release protection could not be checked on this machine; it installs once it can be" | When GitHub answers from that network | UA to FE by environment | #8412 | | |
| H81 | `src/AgentBridge.Host/ReleaseEligibility.cs` | Newest release lacks a valid `halts.json` | Policy cannot renew; unasked installs and heals hold fleet-wide | Next good publish | D, fleet-wide | #8412 | | |
| H82 | `src/AgentBridge.App.Core/ObservedUpdater.cs`, `src/AgentBridge.App.Core/AutoUpdater.cs` | Halt names the newest release; app on halted N with host on N-1 | No install; the skew never heals | When N+1 ships | D | #8412 | | |
| H83 | `src/AgentBridge.Host.Core/Updates/ReleaseDiscovery.cs` | A release is deleted from GitHub | Installed version is above the list; no downgrade | When a higher release ships | D | #8412 | | |
