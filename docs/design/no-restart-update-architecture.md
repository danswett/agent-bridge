# No-restart update architecture (#6371)

Status: design for review (Opus writes; gpt-6-astra reviews before any build slice, owner 21:07 PT Dec 8).
Epic: [#6362](https://github.com/danswett/agent-bridge/issues/6362). S4 [#6367](https://github.com/danswett/agent-bridge/issues/6367)
and S5 [#6368](https://github.com/danswett/agent-bridge/issues/6368) stay HELD for approved design and census; S4 also needs timings.
No product changes: only the §6 table check and its test selection change here.

The owner's end state (Dec 8 21:04 PT): "Update without restarting at all, unless it is REALLY a critical process; then it should be as quick as just restarting the process. Everything downloads and loads in the background."

It **builds on** [update-coordinator.md](update-coordinator.md) (#2869, slots and
the activation pointer) and [updates-fast-fleet-update.md](updates-fast-fleet-update.md) (#2225,
detection, Update all, halt policy). It does not replace either.

Citations: `main` at 20960055f. App = `AgentBridge.exe`; Host = `agent-bridge-host`;
hostw = `agent-bridge-hostw`; slot = immutable release folder (update-coordinator.md C/D).

## 1. Where updates stand

**Today one update restarts app, hostw, host and in-flight injectors.** `Platform.ApplyAndRestart`
runs Velopack `Update.exe`, replaces `...\AgentBridgeApp\current`, then relaunches app/host
(`HostManager.StopAndApplyAsync`, HostManager.cs:600; AutoUpdater.cs:1645). `UpdateWhenReady`
(Stores.cs:133) waits for the person or quiet (5 s, at most 6 h) in the 02:00-05:00 PT window (#4468).
Locked files block replacement (#3343; Restart Manager's 10/20/40/60-minute wait is a fallback);
installation requires the app (S5); restart is not session-safe. Consoles survive, with instance ids
derived from machine/session/pid/start (agent-principals.md:156, :321); §8 tracks VM4's restore/list loss.
**On main, unwired/disabled (#2869):** App.Core's `SlotPayloadRules`, `SlotPreparation`,
`HostwBundle`, `CoordinatorImage`, `CoordinatorHandoff`, `UpdateCoordinator`,
`UpdateCoordinatorRequest`, `UpdateApplyRetry` (pre-commit only). `VersionSkewHeal` is live
(AutoUpdater.cs:832-848). **Absent:** D1 pointer, D2 aliases, D3 migration/locator, `SlotActivation`
and headless updater (#3810/#3938/#3948). Existing `host.restart` exits 75; hostw restarts from
its own folder (HostLauncher/Program.cs:12, :43), with roster `restarting` (host-gone.md:353).

## 2. Shape

Background download/verify -> immutable leased slot -> gates -> atomic `active-slot.json` -> host-only
switch/re-resolve/health; other components swap on next start. Nothing live is replaced (#3343), no app
is required (S5), only slot hostw/host restarts (S4), never app/consoles/hooks/PWA. Rollback changes a pointer, not bytes (#2225 §10.2).

## 3. (a) Staging in the background

Each release is filled whole into `root\slots\<release-identity>-<package-digest>`, validated,
then immutable (update-coordinator.md C/D). Readers hold leases; in-use slots are never deleted.
The app or host stages under `UpdateCoordinator`'s single package-writer lock, reusing
`ReleaseDiscovery` (HostUpdates.cs:28). U7 shares App.Core's slot types for headless staging:
per-user LocalAppData, always-on logon-task hostw/host, no Windows service.
Trust stays: feed checksum before/after download (`VelopackUpdater.DownloadAsync`,
Platform.cs:171-189), Authenticode and `HostwBundle` validation. Halt policy gates commit,
not staging. Staging stops nothing, shows no banner and takes no session lock; Ready follows validation.
Keep active, previous rollback target until the next successful switch, and staging slots, plus
older leased slots. Delete only after the last lease ends; include leases in the pre-staging
disk budget and defer/refuse with `low-disk` (epic item 7), never fill the disk.

## 4. (b) Swap with no restart

**Each component starts from the pointer's slot at that moment; a running process keeps its
pinned slot until it ends for its own reasons (D2).** Injector calls finish on their leased slot.
Hook refreshes its serve copy at host startup (Program.cs:934-938) and spools while it is away.
The shown app stays pinned; optional self-relaunch requires tray-only, no question/approval/Needs-you
and `SettleFor` quiet; it never gates host updating. Only the tray icon re-registers; otherwise next open/sign-in.
Hosts serve **every running app generation**, known from leases, with negotiated capabilities, not a hard version match.
Before publication, BOTH candidate and rollback hosts must support every leased app AND the candidate app
that may start while health is pending; otherwise defer. Refusing a too-old app remains a counted
"Reopen Slipgates to finish updating" defect. Compatible rollback skew must not trigger `VersionSkewHeal`
back into the failed release; slot wiring must respect recovery and release lockout, changing today's heal contract.

PWA uses Pages, fills its new service-worker cache before takeover and offers Reload (pwa/sw.js).
Relay uses Azure Container Apps revision swaps/smoke rollback (docs/relay-deploy.md); hosts reconnect.
Feed/inbox are separate cloud workers; Delivery/HA run in-host; Hook/Injector are per-call.
Calls finish on old leased slots, new calls use new slots. Future workers drain/restart individually with a §6 row.

## 5. (c) Restart only the host, in seconds

The host is the one critical process: pipe, relay connection, delivery and roster; its code changes every release.
**Owner override, Dec 9 (#6362):** host updates never wait for active sessions or outstanding questions;
reattach them afterward. This replaces the older slot quiet-moment gate, not delivery's draft/question/effect fences.

**Switch sequence**:

1. **Gates.** All of these must pass before the switch starts:
   - validated slot and halt-policy permission;
   - person press, Update all or allowed window. An owner press bypasses the window (epic item 1).
   Start/find the root alias in observe-only mode, including on legacy machines; complete startup
   reconciliation before taking the commit lock. It starts no host yet.
2. **Commit.** Under the package lock:
   - fence new effects; checkpoint custody within 2 s, never waiting for effects to finish; persistence failure/timeout
     aborts before publication with a reason. Unresolved effects stay durably pending with attempt/process bindings across restart for reconciliation, never blind replay;
   - quiesce registry mutations, capture an immutable session-id/pid/start baseline, and durably
     queue registration/discovery events until the new host takes over; acknowledge only persisted
     events. Existing sessions keep serving. The baseline and replay cutoff must leave no handoff gap;
   - write a **switch transaction record** `update-txn.json` (unique transaction id, phase,
     baseline/replay reference, generation, new slot, previous
     target (slot or absent-pointer legacy `current`), release, old pair identities and exit deadline).
     Write JSON to a same-directory temporary file, flush/close, then rename for first publication
     or `File.Replace` for an existing destination (D1); never replace an absent destination;
   - require independent observer acknowledgment bound to transaction and alias pid/start,
     rechecked immediately before publication; acknowledgment cannot wait on the held writer lock.
     Startup uses that lock; unpublished transactions leave the authoritative old pair untouched;
   - publish `active-slot.json` using that first-publication/replacement protocol: the single
     commit point. Before it, the old pointer remains authoritative. No power-loss durability claim.
3. **Exit.** Release the commit lock; record departure (#2507), checkpoint `RestoreRecorder`,
   then exit 75 (`host.restart`) for slot hosts; legacy hosts instead follow the stop-marker path.
4. **Re-resolve.** Slot hostw passes 75 upward as a distinct *switch* code (value fixed in U2),
   rather than restarting from its old folder (Program.cs:12). The already-observing root alias
   (`root\agent-bridge-hostw.exe`, D2, never rewritten after bootstrap) owns the transaction;
   the code is only a wake hint. Crash/hang without 75 triggers deadline recovery.
   Confirm the old pair ended (HostJob, #420), read the pointer once, start new hostw then host.
   **Legacy first switch cannot use 75:** `HostSupervisor` would restart its old host.
   U3 writes `HostLauncherContract.StopMarker` after publication; the observer's deadline fallback
   writes it and stops only the recorded pair if needed. Both legacy processes must exit before
   the root alias starts the slot pair.
5. **Re-adopt.** The new host loads the baseline and replays durable handoff events through an
   agreed cutoff before health; later events flow through normal discovery with no gap.
   It finds consoles by pid/start with unchanged instance/session ids (agent-principals.md:156),
   reconnects with its machine identity and sends a roster heartbeat that advances
   `lastSeen` (#6308). Until then the roster shows `restarting` (host-gone.md:353), and the app
   and PWA hold the window (host-gone.md:184, :546).
6. **Health gate** (#6221, #2225 §10.2). The new host passes only when all of these hold within
   the gate time:
   - its pipe answers;
   - the relay accepts it;
   - restore finished;
   - every still-live baseline or replayed session is listed with unchanged session and
     process-instance ids; omission requires positively verified termination of that exact process.
     Failed re-adoption or unresolved discovery/liveness fails health; an error reason never passes.

   The new host writes a **health result file** bound to the transaction's generation and slot
   and to its own instance (pid plus process start time). Ignore mismatches and late candidate health
   after recovery intent, which successful-health cleanup cannot clear.
7. **Recovery** if exit/health deadlines pass, a gate fails, or a host crashes before passing.
   The **root alias** serializes recovery and commit with the same package-writer lock.
   Re-read generation under that lock before any stop, rollback or transaction cleanup.
   In EVERY recovery path, including an already-running observer, an unpublished transaction is
   discarded without host changes or failure counts. An UNRELATED newer generation wins: preserve
   its pair, pointer and transaction. Retain the lock through validation and recovery completion:
   - BEFORE stopping or publishing, persist phase `recovering`, transaction id, intended rollback
     generation (strictly newer), previous layout/slot and failed-pair identities. Bind rollback
     publication to that id; reserve its generation durably, never reuse it;
   - stop only the failed pair and await both exits; publish the recorded rollback generation.
     Legacy rollback restores absent-pointer `current`, clears its stop marker and retains
     transaction-bound generation/high-water metadata even while the pointer is absent;
   - startup recognizes this transaction's failed OR own rollback generation/layout and resumes
     recovery, not the unrelated-newer rule. Reconcile transaction-bound pid/start identities
     before starting the previous launcher; an existing matching pair is adopted, never duplicated.
     Unknown process evidence stays pending, not permission to start another;
   - atomically persist a failure ledger keyed by transaction id with its per-machine/release count,
     then idempotently project `UpdateState.last`, `step: host-start` (#2507), and plain reason (#6222).
     Replaying accounting cannot increment twice; retain accounted ids after transaction cleanup;
   - mark recovery complete and clear only its transaction after restart and accounting finish.
     After two failed switches the release is locked out until a newer release; counts survive exits.
   `UpdateApplyRetry.BeforeCommitAsync` (E, App.Core/UpdateApplyRetry.cs:29) is pre-commit only.

**Custody:** app `UpdateCoordinator` or host stager (U7) commits; the acknowledged root observer outlives
both hosts and owns post-commit health/recovery without a clean exit. Successful-health cleanup revalidates
generation and transaction identity under the same lock; clear only that transaction after matching health or completed recovery.

**Time budget:** S4 outage from old exit to new health must be under 60 s.
S1 ([#6364](https://github.com/danswett/agent-bridge/issues/6364)) must measure these targets:

| Step | Target | Source of the bound |
|---|---|---|
| Exit, re-resolve, start new host | ≤ 5 s | process start; no file copy |
| Restore, relay connect, first heartbeat | ≤ 15 s | S1 to measure |
| Health gate | ≤ 30 s | caps the outage |

Download/staging precede outage while the old host serves. The <=2 s custody checkpoint counts toward
the <60 s switch budget; no session/question-idle or 90 s usage/15 s delivery-drain wait is permitted.

**Mid-send/mid-launch restart (U5 acceptance, not implemented here).** Use today's native send/launch ids,
journals and hooks, no new vendor hooks. Sender custody persists until durable receiver acknowledgment;
transport loss retries the SAME id, never a new message or launch. The receiver durably deduplicates across
host generations, retaining admission/effect evidence before acknowledgment. A lost acknowledgment replays
a result, not an effect. Launches queue by request id and reconcile any already-created process before starting once.
The sender sees `pending: host updating`, never an update-only refusal or success claim. Target reattach is
<=20 s normally and <60 s including recovery; overdue pending names the reason and retains custody, never drops work.
Exactly-once completion is the acceptance target, NOT replay authority: [message delivery](../message-delivery.md)
and [composer recovery](interrupted-composer-recovery.md) still fence drafts, questions, process identity and uncertain
effects. Unknown stays pending for reconciliation; update completion cannot silently clear it or claim delivery.

**H1, phase-aware:** owner's 21:28 PT Dec 8 decision ([#6381](https://github.com/danswett/agent-bridge/issues/6381),
[#6382](https://github.com/danswett/agent-bridge/issues/6382)) defers messaging restrictions to Phase 2.
Phase 1 must not policy-pause for signed Resume; only own-account/owner-kill policy gates remain.
Trust stays person-only, tokens unchanged. Inventory H1 pause/Resume (agent-principals.md:1882-1897)
under #6382; re-enable only on owner go-ahead, never as an update prerequisite.

## 6. (d) Component table

Rows cover the package and external deployments. **yes** stops a running process; **no** never
does (next start/call, chosen hidden/idle self-relaunch, or off-machine); **with X** ends/starts
exactly with X, never independently (loaded libraries and job-bound launchers).
**Shrink only:** Restart now is main's truth; removals edit the row and retire its pin together.
Each column independently pins its exact yes set AND with relationships; new dependencies and
stale pins fail, including shrink-then-regrow. New rows authorize no restart. Target has only Host yes.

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

**The check** (tests/AgentBridge.Host.Core.Tests/UpdateComponentTableTests.cs) rejects missing `src/`, `pwa`
or `release-feed` rows, unknown/duplicate rows, invalid values/references, empty reasons, Target yes without
Restart now yes, differing/stale yes pins and stale/unpinned per-column dependencies. Restart now pins App/Host/HostLauncher/Injector; Target pins Host.
Design edits and `src/**` changes select host-core, including new app-only components.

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
| U1 | This doc and the table check | — | — | The check passes on main and fails on a `src/` folder with no row (test). |
| U2 | D1 pointer, plus D2 root alias with the *switch* exit code and re-resolve | U1 | update-coordinator.md D1/D2, `HostwBundle` | Tests: two prepared slots. A switch exit code makes the root alias start the other slot's hostw exactly once. An invalid pointer fails closed. A pointer replace mid-read leaves readers on one generation. |
| U3 | D3a-c migration and stable entries | U2 | `SlotMigration` design, `SlotPreparation` | Legacy `current` is intact. The first commit routes the logon task and Run entry through the root aliases (tests). The first switch on a legacy machine uses the stop marker, not 75: a test starts from a running legacy launcher and checks that both the launcher and the host exit before the root alias starts, and that the legacy launcher never restarts the old host. |
| U4 | Host-only switch (S4 core) | U3 | `host.restart`, `VersionSkewHeal`'s ask path, `RestoreRecorder` | On an authorized disposable VM with the setting on: three switches with an active session and outstanding question, without waiting for either; logs prove both reattach, session/instance ids unchanged, question correlation preserved, app not restarted, host serving within 20 s of exit. |
| U5 | Health gate and automatic recovery (S4) | U4, S0, S1 | #6221 health check, #2507 `step` | Tests: reject foreign/late health and missing/stale observer ack; startup reconciles. Unpublished commit leaves old pair/count intact; crash/hang after commit recovers without 75; first failure restores legacy/marker. Missing live sessions or unresolved discovery fail health; registrations during baseline/exit/health replay without loss. Crash observer before/after rollback publication, process start and ledger write: restart once, account once, clean up, no generation reuse, two failures lock out. Race unrelated newer commit: preserve its pair/pointer/transaction. Recovery serves <60 s with reason. Fake host drops mid-send and mid-launch with an active session and outstanding question, before/after effect and ack: switch without idle wait, checkpoint <=2 s, pending then one delivery and one launch, same ids; session/question reattach with correlation intact, custody preserved, uncertain effects stay pending, no draft/question keys or new hooks. |
| U6 | Roster freshness across the switch (S4) | U4, #6308 | `restarting` witness, heartbeat | `lastSeen` advances within one heartbeat after connection; still-live baseline/replayed sessions retain ids/list entries. Missing or unknown discovery fails health; only verified process termination permits omission. No PWA gap beyond `restarting` (test/VM log). |
| U7 | Headless staging and commit by the host (S5) | U4 | `ReleaseDiscovery`, slot types moved to a shared library, #3810/#3938/#3948 where they fit | With the app closed on a fleet VM, an owner press takes the machine from release N to N+1 through U4's switch. The app opened later relaunches into N+1. |
| U8 | App swap and bidirectional rollback compatibility | U4 | negotiated pipe hello | Tests: app N works with host N+1; a shown app stays, hidden/idle app relaunches. Defer N+2 if it drops leased app N support. Launch app N+1 after publication but before failed health: rollback host N serves it without closing it or healing back to the failed release. Missing reverse compatibility defers publication. |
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

**S0** ([#6363](https://github.com/danswett/agent-bridge/issues/6363)): ranked 14-day census of all
VM host/updater failures in #6362 **before implementation**. Locked files map to slots, app-closed
to U7, host-start to U5; every other hit needs an eliminating slice before U10, not just reporting.
**S1** ([#6364](https://github.com/danswett/agent-bridge/issues/6364)): read-only two-VM check,
download/install/restart/re-adopt, stop-to-serving, restore and relay timings before S4/U4-U6;
set U4/U5 budgets from them. Investigate VM4's 19:35 PT Dec 8 list loss before U10. No deferred S0/S1.

## 9. Open questions

1. **Product.** Hidden/idle app self-relaunch (§4), re-registering tray icon, or next open/sign-in only?
2. **Engineering.** Track H1 in #6382's gate inventory for Phase 2; no Phase 1 signed-Resume gate.
3. **Engineering.** U7 shared slot types: new library or Host.Core? A new library requires a table row.
4. **SRE.** Who owns the U10 acceptance VM, and which fleet VM is it?
