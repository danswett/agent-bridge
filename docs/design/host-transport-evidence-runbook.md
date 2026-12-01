# Host transport evidence run: the runbook

Part of #3924. Docs only. This is the run plan for the launch-flip evidence run designed in
[host-transport-evidence.md](host-transport-evidence.md) (what runs, the pass bar, the receipt) and the
cutover rows in [fleet-grants.md](fleet-grants.md). The owner approved the run (owner decision relayed by the lead, about 08:35 PT):
it runs **after the G9 PRs land**, on disposable hosts SRE picks, with the owner issuing the launch grant and approving the induced
restart and reconnect **at run time**. This document grants none of those approvals and changes no host, trust, credential, key or
permission. Machine identities stay only in the private run plan/raw records, never this document or public receipt.

**Authority:** Nov 30's proportionate bar, with ONLY the HA twin comparison waived by the owner
(Chief S24 relay, about 22:24 PT). The parent design and this runbook use the same bar.
HA comparison is **NOT COVERED**, not INCONCLUSIVE under this waiver; no HA parity is claimed.
Zero HA fallbacks and zero mismatches against the Host table remain required.

## FROZEN RUN PLAN

Slice L0: these are the plan numbers, not choices to make in the receipt. SRE R6 fills only
**[ONE disposable Azure VM pair A/B; B is the drop host]** before request 1, off-repo.
Attach the completed plan and request/name manifest before sending; changing a number after request 1 voids the run.

| Item | Fixed plan |
|---|---|
| Launch denominator | N = 50 consecutive Host launches; 25 A-to-B and 25 B-to-A; no HA twins, no dropped/replacement launches |
| Refusals | 2 per refusal-table case (grant-missing and grant-expired separately); 3 warm-up requests during ONE restart's 2.5-minute warm-up, not 3 restarts |
| Same-id readback | 2 repeats: Builder 21 and 22's successful ids, within retention, retaining their names; no new session or counter increment |
| Lost response | 2 requests in ONE post-send relay-drop event; both exit 7 and are resolved with `launches status`, never resent |
| Bursts | 3 bursts, sizes 3, 3 and 2; 8 launches inside N, not extra launches |
| Long prompts | 3 inside N, at 8, 12 and 15 KiB UTF-8; prompt text never retained |
| Window | 3 hours including synthetic builders working; ONE induced host restart and ONE relay reconnect, shared with the lost-response event |
| Hosts | ONE pair tested BOTH directions; no third/spare host required |
| Live-session cap / batches | 3 per target (6 across the pair); batches at most 3 per target, ended by list before the next |
| Grant numbers / scope | Main grant on each receiver: hour 50, day 50, live 3, expiry S1 + 4 hours; pair-bound source principals, `fleet.launch`/`fleet.end`, existing approved isolated workspace, Copilot `gpt-6.1-sol`, Allow all, fixed names below. A separate A-to-B probe grant has hour/day/live 1/1/1 and the same expiry; Builder 1 consumes its 1 launch inside N |
| Launch names | A-to-B: `SG Builder 1` through `SG Builder 25`; B-to-A: `SG Worker 1` through `SG Worker 25`; bursts use Builder 23-25, Worker 23-25, Builder 21-22 (lost responses); long prompts use Worker 1-3 |
| Refusal names | 25 attempts: 2 sealed-envelope replays of Builder 21-22; warm-up Worker 26-28; offline 29-30; source credential 31-32; grant missing 33-34, expired 35-36, revoked 37-38; kill switch 39-40; scope 41-42; cap 43-44; other safety gate 45-46; untrusted peer 47-48 (all `SG Worker <n>`) |
| Double-launch checks | Before/after EVERY request and again after 5 minutes: ALL new sessions, started rows, receiver hourly/daily/live counter rise; expected 1 fresh start or 0 for refusals/repeats; account for other burst members, never hide strays |
| Kept verdict checks | 0 doubles, 0 HA fallbacks from #1401 audit evidence, 0 mismatches against the Host table; no HA-outcome comparison |
| Drop safeguards | Existing script values fixed: 20-minute dead-man, 8-minute restart timeout, 60-second hold, 3-minute reconnect timeout; ONE event, no retries |
| Refusal fixtures | Person-prepared missing/expired/revoked-grant and revoked/gone-source fixtures; person-only `launch.enabled` off/on approval; sender-only untrusted target-id fixture (no third VM contacted). Offline 29-30 run during the ONE drop's hold; warm-ups 26-28 run immediately on recovery; exhausted-grant 43-44 use the spent 1/1/1 probe grant, never exceed the live-session cap |

The smoke, long prompts and bursts are subsets of N, never additional launches. Refusal probes/readbacks
have separate denominators; every attempt remains in the manifest, not hidden from the consecutive-launch record.
Build heads, grant ids, control identities, request UUIDs and evidence hashes are recorded facts,
not numerical choices left open. B is the only dropped host; both lost responses share the ONE event.
SRE R6 executes; Quality Q12 attests. The receipt copies these plan numbers unchanged and reports actuals;
the builder never witnesses. This plan grants no launch, induced-event, trust or permission approval.

## Roles: every step names who presses

- **SRE R6** executes the evidence and keeps the raw records; a **person** operates the elevated relay-drop session.
- **Deploys are SRE-approved** (owner decision, about 08:27 PT): the owner is never asked to approve a deploy. But the host app update installs
  through the app, and **the restart that finishes it is OWNER-only** (guard 67): the owner presses that restart on each disposable host.
- **OWNER** is live for **the launch grant (S1)**, **the restart that finishes each deploy (S-1)**,
  **the ONE induced host restart that ends the established relay connection (S5/S8)**, plus **the approvals the owner gives
  through the Chief**: the quiet-hour drain, the main run's elevated session, the go to launch, each induced event, and recovery if it is ever needed. The owner runs no terminal step.
  The only thing the owner types is **the grant digest at S1** (below); every other press is in the host's own person surface (the app) when SRE asks.
- **Quality Q12** attests the receipt against the bars; **the lead** approves the flip from the attested receipt.
- A builder who wrote the code never witnesses the run.

## Approvals: the only changes this run may make

No host, trust, credential, key, ACL or permission change is made unless it is in this table with the owner's explicit approval at run
time. Anything else is out of bounds and stops the run.

| Action | Who presses | Approved by |
|---|---|---|
| Issue and confirm the launch grant for the run | OWNER, in the app | The owner, at S1, after seeing scope and caps |
| Prepare refusal fixtures before the window; issue the bounded probe grant; revoke fixture grants/source credentials; set `launch.enabled` off for its probes, then restore on | Person only, using existing person controls; SRE only sends the named probes | Explicit person approval at run time, with scope/restore recorded; this document grants none. No agent repairs credentials, changes trust or bypasses a kill switch |
| **Drain the host pair** at the quiet hour (draining ends live sessions) | The lead who owns each host's sessions ends them by list; SRE verifies none remain | The owner, through the Chief, **on the day**, confirming the hour SRE proposes; nothing is drained before that |
| **The run's elevated session** on the drop host | Started and operated by the person the approval names (see "Who starts it") | The owner, through the Chief, once, before S0; ended after the run |
| **The owner's go to launch the run's sessions** (S2 onward) | SRE launches only the plan-named sessions under the person-issued grant | The Chief's go **and** the owner's go, through the Chief, before the first launch |
| **Recovery:** a new elevated session (or administrator access) to run the removal command, only if both the dead-man and the script failed | The person the approval names | The owner, through the Chief, when it is needed |
| Restart a disposable host (deploy completion at S-1; the ONE induced restart at S5/S8, also supplying all 3 warm-up requests) | OWNER, from that host's own control | The owner, per event, before it happens |
| Drop the **drop host's** relay connection, then restore it (ONE event, S5/S8) | The **person-operated elevated relay-drop session**, running exactly the command block below (arm the dead-man, drop, restore, disarm). Drop: outbound only, scoped to the host program AND relay addresses on TCP 443. Restore: `Remove-NetFirewallRule -Group 'SG-relay-drop'` | The owner, before the event; never an inbound rule, profile-wide/default-action change, process kill or service stop |
| Cut the response read to a disposable HA (S5) | **There is no disposable HA and the HA comparison is waived by the owner**, so the HA-side lost-response twin is not run and nothing is cut | n/a; the receipt says "no HA comparison" |
| Start and stop the sessions the run itself launches | SRE, by list, through the existing end path | Already covered by the grant and the plan |
| Deploy a build to a disposable host | SRE, approved by SRE | The gates (Quality merge, staging and smoke green, health check); never the owner |

Nothing else: no trust, key, ACL or account change, no credential/settings change outside the explicitly person-approved refusal fixtures, and no real HA. HA comparison is waived; audit-based HA-fallback checks remain covered.

### The elevated relay-drop session

The firewall commands need elevation, so the run uses **one elevated session, for this run only**, and it runs **on one host only**.

- **ONE relay-drop event runs on B, the drop host of the pair**, never named in this repository.
  Both lost-response requests target B in that event; it also supplies the ONE induced restart/reconnect
  and all 3 warm-up observations. No additional host, restart or drop is added.
- **Its own approval.** It is launched later as its **own owner approval through the Chief**, not as part of any other approval here. This runbook does not
  launch it and the run does not start until it exists.
- **Exactly what it runs.** Per induced event, after the owner approves that event, it runs the command block below (arm the dead-man, drop, scope check, restore, disarm), in order, with the
  event's id in the rule name, and **nothing else**: no other rule, no other command, no process kill, no service stop, no change to
  any setting, trust, credential, key or ACL.
- **Owner's OK (about 09:20 PT).** The owner presses **Restart** in the app right after each relay-drop block is in place; that restart is what ends the
  established relay connection. **The exact control** is the app's **Settings, "Restart"** button (AutomationId `RestartHost`), or **"Restart now"** in the
  "Restart the host" bar when the app shows that a restart is required; wherever this runbook says "Restart" for the owner it means that control. **No relay-link
  restart command is added**: none is supported, and this run does not create one.
- **Who starts it, and any UAC click.** The owner's approval names the **one person who starts and operates the elevated session** on the drop
  host, and that person, not the owner, clicks any UAC prompt or enters any administrator credential there. **The owner clicks and types nothing at that session.** If the
  session cannot be started without the owner clicking or typing, the run waits and the owner is asked; nothing is improvised.
- **Recovery if BOTH the dead-man and the script fail.** The removal command (`Remove-NetFirewallRule -Group 'SG-relay-drop'`) needs elevation, so recovery is a
  **new owner-approved elevated session, or administrator access (administrator RDP) by the person the owner names**, on the drop host (the approval row above).
  The impact until then is limited to that host program's outbound TCP 443 to those addresses on the one drop host: RDP and everything else are untouched. The
  dead-man is registered with `StartWhenAvailable`, so a whole-machine reboot across the 20-minute mark still runs it after boot; the event is void either way.
  After a fired dead-man or dead script, the person removes any leftover `SG-relay-drop-revert` task; there is no next event in this run.
- **RDP safety (owner ask).** The block rule is **outbound only**, scoped to the AgentBridge host program path **and** the relay remote addresses on TCP 443,
  so a remote-desktop connection (inbound) is never touched; it is **never** an inbound rule and **never** a profile-wide or default-action change. Every
  rule is in **one named group, `SG-relay-drop`**, so removal is one command: `Remove-NetFirewallRule -Group 'SG-relay-drop'`.
- **Ended after the run.** SRE ends the session as soon as the last event is restored, and in any case at S11. SRE then confirms by a read, not through
  that session, that the group `SG-relay-drop` has no rule left on any disposable host (`Get-NetFirewallRule -Group 'SG-relay-drop'` returns none), and records the end and that read.
- **It survives the owner's Restart: yes, and it is not a child of the host (from the code, `AgentStarter.cs` in `AgentBridge.Host.Delivery`).** The host
  refuses to start any session while it is itself elevated (`WindowsAgentStarter.Unavailable`: an integrity level at or above 0x3000 returns "the host is running as
  administrator ... start the host unelevated"), and the sessions it does start are unelevated. So an **elevated session cannot be one the host launched**: it is started
  separately, by the owner's own approval, and is not in the host's process tree. Even for the unelevated sessions the host starts, it uses `CreateProcessW` with
  `CREATE_NEW_CONSOLE`, closes its handles, and puts the process in **no job object**, so nothing ties the session's lifetime to the host process; the only place the
  host terminates a session is the stop path (`ProcessControl` `TerminateProcess` for an end), not shutdown or restart. A host restart therefore does not end the
  elevated session, and the dead-man scheduled task (a SYSTEM task) is independent of both. **This is read from the code, not tested.**
  No dry run or session-survival PASS is claimed; missing proof in the run is recorded, never silently passed.
- **Per-event record.** Each drop and restore is recorded with its event id, time, host and the owner's approval; the receipt carries no relay address.

#### The final command block (what the owner sees)

The values come from the frozen plan, except the address list: **the script reads the relay addresses itself, in its step 0, for every event** (a read, no
elevation: `Get-NetTCPConnection -OwningProcess <host process id> -RemotePort 443 -State Established | Select-Object -ExpandProperty RemoteAddress -Unique`), and uses
that event's own result for its rule; SRE's S0 read is only recorded in the plan for reference.
**The dead-man N = 20 minutes**, long enough that it cannot fire before the owner's restart and the proofs are done; **the dead-man task name is `SG-relay-drop-revert`**,
registered with `StartWhenAvailable` and `-Force`. Nothing else is in the block.

Pre-check, reads only, recorded before the first event on each host, and the RDP access path (inbound 3389 or Azure Bastion) confirmed up:

```powershell
Get-NetFirewallProfile | Select-Object Name, DefaultInboundAction, DefaultOutboundAction          # recorded; must be unchanged after every event
Get-NetFirewallRule -Direction Inbound -Enabled True | Where-Object { ($_ | Get-NetFirewallPortFilter).LocalPort -eq 3389 }   # RDP inbound rules, recorded
```

**Each event is ONE local script that the elevated session starts itself.** Nobody can message the session while the relay is down, so nothing about an event is
done by hand mid-drop: the owner approves the event beforehand, then presses **Restart** once SRE tells them the script has started (the script waits for it for up to 8 minutes; a restart before the block is in place is caught by the 3c proof and voids the event). In order the script: reads
this event's relay addresses (step 0), arms the dead-man, adds the block, **waits for the host process id to change** (the owner's restart) with a timeout, does the
3c read, holds, restores, disarms, and does the 4b read; **the 3c and 4b reads also check the relay hostnames from the plan, resolved again at that moment** (`Resolve-DnsName`), so a new relay IP is not missed. A **timeout is 8 minutes**, the hold is 60 seconds, so with the proofs an event ends well inside the
20-minute dead-man. Any failure restores and disarms (in `finally`), records why, and exits non-zero; the event is then void.

**Evidence stays local until the relay is back.** The script writes its log into the evidence folder **on the drop host** (`relay-drop-<event id>.log`), because
nothing can be sent while the relay is down. SRE reads and reports it **only after the 4b proof shows the relay is back**, with its sha256. **If the script itself
dies** (the session is lost, the process is killed), **the dead-man covers it**: its scheduled task deletes the `SG-relay-drop` group after 20 minutes, so the block
cannot outlive an event, and the missing 4b line in the log marks the event void.

If the session does not survive, the dead-man restores connectivity and the event is void; do not
add an improvised scheduled-task execution path or another induced event to this frozen run.

```powershell
# relay-drop-event.ps1: run by the elevated session on the drop host, one event per run. No secrets are logged.
param(
  [Parameter(Mandatory)][string]$EventId,
  [Parameter(Mandatory)][string]$HostExe,      # AgentBridge host exe path from the frozen plan
  [Parameter(Mandatory)][int]$HostPid,         # host process id before the owner's restart
  [Parameter(Mandatory)][string]$Evidence,     # evidence folder (off the repository)
  [Parameter(Mandatory)][string]$RelayHostsCsv, # relay hostnames from the frozen plan, comma-separated (resolved again at each proof read)
  [int]$RestartTimeoutMinutes = 8, [int]$HoldSeconds = 60)
$ErrorActionPreference = 'Stop'
$ok = $false
function Note($m) { Add-Content -Path (Join-Path $Evidence "relay-drop-$EventId.log") -Value ("{0:o} {1}" -f (Get-Date), $m) }
function Relays($p) { @(Get-NetTCPConnection -OwningProcess $p -RemotePort 443 -State Established -ErrorAction SilentlyContinue | Select-Object -ExpandProperty RemoteAddress -Unique) }
# The relay set at the moment of a read: this event's addresses plus the hostnames resolved NOW, so a new relay IP is not missed.
function RelayNow { @($addr) + @(($RelayHostsCsv -split ',') | ForEach-Object { Resolve-DnsName -Name $_ -ErrorAction SilentlyContinue } | Where-Object { $_.IPAddress } | Select-Object -ExpandProperty IPAddress) | Select-Object -Unique }
function Defaults { Get-NetFirewallProfile | Select-Object Name, DefaultInboundAction, DefaultOutboundAction | ConvertTo-Json -Compress }
$addr = Relays $HostPid                                  # 0. this event's relay addresses (a read)
if (-not $addr) { throw 'no established relay connection to drop' }
$defaultsBefore = Defaults; Note "0 relay addresses: $($addr -join ',')"
try {
  # 1. Arm the dead-man FIRST: it deletes the whole group after 20 minutes whatever happens to this session.
  $act = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -Command Remove-NetFirewallRule -Group 'SG-relay-drop'"
  Register-ScheduledTask -TaskName 'SG-relay-drop-revert' -Action $act -Trigger (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(20)) -Settings (New-ScheduledTaskSettingsSet -StartWhenAvailable) -User 'SYSTEM' -RunLevel Highest -Force | Out-Null
  Note '1 dead-man armed (20 min)'
  # 2. Drop: outbound only, the host program AND this event's relay addresses on TCP 443, in the one group.
  New-NetFirewallRule -DisplayName "SG-relay-drop-$EventId" -Group 'SG-relay-drop' -Direction Outbound -Action Block -Program $HostExe -Protocol TCP -RemotePort 443 -RemoteAddress $addr | Out-Null
  # 3. Scope check (a read): only Outbound, the host program, TCP 443, and never 3389.
  foreach ($r in Get-NetFirewallRule -Group 'SG-relay-drop') {
    $pf = $r | Get-NetFirewallPortFilter; $af = $r | Get-NetFirewallAddressFilter
    if ($r.Direction -ne 'Outbound' -or $r.Action -ne 'Block' -or @(Compare-Object @($af.RemoteAddress) @($addr)).Count -or ($r | Get-NetFirewallApplicationFilter).Program -ne $HostExe -or $pf.RemotePort -ne '443' -or $pf.LocalPort -eq '3389') { throw 'rule scope is not outbound, Block, host program, this event addresses, 443' }
  }
  Note '2-3 block in place, scope checked; waiting for the owner to press Restart'
  # 3b. Wait for the host process id to change: the owner's Restart ends the established connection; the new process must set up a NEW one, which is blocked.
  $deadline = (Get-Date).AddMinutes($RestartTimeoutMinutes); $newPid = $null
  while (-not $newPid -and (Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    $newPid = (Get-Process | Where-Object { $_.Path -eq $HostExe -and $_.Id -ne $HostPid } | Select-Object -First 1).Id
  }
  if (-not $newPid) { throw "the host process id did not change within $RestartTimeoutMinutes minutes: no restart, so no drop" }
  Note "3b new host pid $newPid"
  # 3c. PROOF the drop happened: no Established connection from the host to a relay address, now and again after the hold.
  Start-Sleep -Seconds 15
  if (@(Relays $newPid | Where-Object { $_ -in (RelayNow) }).Count) { throw 'drop did not happen: an Established relay connection exists' }
  Note '3c proof: no Established relay connection'; Start-Sleep -Seconds $HoldSeconds
  if (@(Relays $newPid | Where-Object { $_ -in (RelayNow) }).Count) { throw 'drop did not hold' }
  Note '3c proof held'
  $ok = $true
} catch { Note "FAILED: $($_.Exception.Message)" }
finally {
  # 4 and 5. Restore and disarm, each tolerant of the dead-man having already fired.
  Remove-NetFirewallRule -Group 'SG-relay-drop' -ErrorAction SilentlyContinue
  Unregister-ScheduledTask -TaskName 'SG-relay-drop-revert' -Confirm:$false -ErrorAction SilentlyContinue
  $gone = -not (Get-NetFirewallRule -Group 'SG-relay-drop' -ErrorAction SilentlyContinue) -and -not (Get-ScheduledTask -TaskName 'SG-relay-drop-revert' -ErrorAction SilentlyContinue)
  Note "4-5 restored and disarmed; group and task gone: $gone"
}
if ($ok) {
  # 4b. PROOF of the reconnect: the host sets up a new connection by itself (it reconnects with backoff).
  $deadline = (Get-Date).AddMinutes(3)
  while (-not (@(Relays $newPid | Where-Object { $_ -in (RelayNow) }).Count) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 5 }
  $back = [bool](@(Relays $newPid | Where-Object { $_ -in (RelayNow) }).Count)
  Note "4b reconnect proof: $back"
  if (-not $back) { $ok = $false }
}
if ((Defaults) -ne $defaultsBefore) { Note 'FAILED: firewall profile defaults changed'; $ok = $false }
if (-not $gone) { $ok = $false }
exit ([int](-not $ok))
```

**RDP is unaffected** because the rule is outbound only and scoped to the host program and the relay addresses: nothing inbound and no other program is
blocked, and the profile defaults are untouched. SRE re-reads the profile defaults and the RDP inbound rules after every event and they must match the
pre-check, otherwise the run stops. **The exact rollback**, if anything looks wrong at any point, is the same single command
`Remove-NetFirewallRule -Group 'SG-relay-drop'`, then `Unregister-ScheduledTask -TaskName 'SG-relay-drop-revert' -Confirm:$false`; even if the session is lost,
the dead-man task runs that removal after N minutes.

## Preconditions (SRE checks, records each)

1. The G9 stack is merged on main and every disposable host runs a build that contains it, deployed at S-1 (SRE-approved, never the owner). Record each host's build head.
2. **Hosts:** ONE pair of disposable Azure VMs with no unrelated live sessions, drained
   **at a quiet hour at run time**. SRE proposes the hour and the owner confirms it through the Chief
   on the day; draining stops live sessions, so nothing is drained before that confirmation. The lead who owns a host's sessions ends them (by list) first. The
   host names stay in the off-repo plan. The pair runs BOTH directions. A host with unrelated live sessions is not disposable.
3. **No disposable HA:** HA comparison is **NOT COVERED**, explicitly waived, not a reason for INCONCLUSIVE.
   Zero HA fallbacks ARE observable from #1401 `legacy-ha` dispatch rows without running HA; read both hosts'
   audit streams and continuity plus `audit_write_failed` diagnostics, including pending failures before restart/verdict.
   Historical rows lack the HA outcome/registration twin; they are not comparison evidence. No twins are excluded
   from the zero-fallback count. Missing retained audit evidence remains INCONCLUSIVE; a fallback fails.
4. The grants are person-issued at S1 with the frozen caps/scope/expiry; fixtures and their approvals
   are recorded before request 1. No script or builder creates/widens a grant, revokes credentials or toggles a kill switch.
5. **The FROZEN RUN PLAN above is completed before request 1** and attached to the receipt: **50 consecutive Host launches** (no HA comparison pairs),
   every coverage floor, the live-session cap, the unique launch names (from the fixed `SG Builder <n>` / `SG Worker <n>` list), the batch
   sizes, the window, and the exact controls named per host. A number chosen or changed after a request is sent voids the run.
6. An evidence folder exists **off the repository**, with a sha256 recorded for every raw record.
   The receipt uses an authorized evidence locator, never private host names, URLs/paths, tokens or prompt text.
7. Load baseline taken (see "Load observations").

## Load observations

Before **and after** every phase SRE records, per host, run queue per core and CPU.
The window includes synthetic builders working inside the cap, not an idle-only run or CPU burners.
No new load threshold or repeat-until-pass exception is added to the owner's bar.

The numbers come from **each disposable VM's own counters**: CPU percent and run queue per core, sampled every **15 seconds**, never from the
real Home Assistant or any other fleet host. The samples (not just the summary) are kept in the evidence folder with a sha256.

## Time box

The evidence window is **3 hours**, including builders working and the ONE induced restart/reconnect.
Every request's 5-minute late observation is retained, including the last request; fewer than 3 hours is INCONCLUSIVE.

**If the owner is unreachable for an approval, the run pauses.** Every owner step (the grant at S1, a deploy restart at S-1, each induced
restart or reconnect) waits for the owner. The wait counts against the time box. The run never proceeds without the approval and never skips the
step or rewrite the frozen numbers to fit an approval delay.

## Steps

Each step records its raw outputs (command output, receipts, session lists, counter reads, host logs) into the evidence folder with a
sha256, and the load readings before and after.

| Step | Who | What | Evidence recorded |
|---|---|---|---|
| **S-1** | **SRE approves and installs; OWNER presses the restart** | **Deploy** the G9 build to each disposable host. Deploys never need the owner (owner decision, about 08:27 PT): SRE approves each one after the gates pass, namely the Quality merge, staging and smoke green, and a health check, with rollback by the deploy runbook. The update installs through the app; **the OWNER presses the restart** on each host, once, when SRE asks | Each host's build head, the owner's restart press and its time, the gate results, the health check, and the approving SRE |
| **S0** | SRE R6 | Complete the frozen plan and take the baseline: build heads, empty session lists, receiver counters, load and #1401 audit continuity/fallback evidence on both hosts | The plan, the baseline reads |
| **S1** | **OWNER** (SRE asks) | The owner issues the launch grant in the app page **Fleet > Grants > New grant**: the grant document from the frozen plan is in the "Grant document" box, the owner presses **"Review grant"**, checks the receiver-verified summary, scope, caps and expiry, **types the displayed SHA-256 digest into "Type the exact digest to confirm"**, and presses **"Issue grant"** (AutomationIds `GrantPrepare`, `GrantPersonDigest`, `GrantConfirm`) | The grant id, scope and caps (no secret) |
| **S2** | SRE | **Smoke:** one Host launch on one pair (no HA twin: the comparison is waived by the owner). Stop if it does not start and register exactly once | The receipt, the three double-launch counts |
| **S3** | SRE | **Main Host launches** (the HA comparison is waived by the owner, so these are Slipgates-path launches on their own bars, not compared pairs; no parity claim), in batches no larger than the cap, each batch ended by list before the next | Per launch: the receipt and exit code, `sessions.list`, `launches list`, the counter rise |
| **S4** | SRE | **Refusals:** 2 per refusal-table case, 3 warm-up requests during the ONE restart's warm-up | Per case: receipt, refusal code, unchanged counters, immediate/late three-way reads |
| **S5** | SRE sends; person operates the relay-drop session; **OWNER presses Restart** | **Lost response x2**, together in the ONE event below, resolved with `launches status` | Fault/send ordering, receipts and resolving reads |
| **S6** | SRE | **Concurrent bursts x3** inside the cap | The invariants: sessions equal accepted requests, one session per request, counter rise equal, no double |
| **S7** | SRE | **Long prompts x3**, at the frozen sizes inside N | Receipts without prompt text |
| **S8** | Person controls as in S5 | **Window:** 3 hours including builders working; S5 supplies the ONE induced restart and ONE reconnect, not extra events | Event, time, person press/approval, builder-work evidence |
| **S9** | SRE | After EVERY request, wait 5 minutes and repeat ALL-new-session / started-row / receiver-counter checks | The three immediate and late counts, reconciled across burst members |
| **S10** | SRE | **End-by-list sweep:** end whatever the plan's names still show live, by the ends rule below (two idle reads, name check, end only, worktrees stay), never a raw kill; confirm none of the plan's names remains on any disposable host | The sweep results and the final session lists |
| **S11** | SRE R6, then Quality Q12 | Receipt copies frozen numbers unchanged, reports actuals/denominators and table mismatches, audit-based zero fallbacks, HA comparison NOT COVERED/waived, raw-record hashes and evidence locator; retain failed/INCONCLUSIVE runs | Q12 attestation, never builder witness |

**S5, ONE event, not previously rehearsed:** the person starts the script; SRE observes its block/scope-check
line locally before sending Builder 21-22 together over the established connection. After BOTH sends, the
owner presses Restart once to end that connection before replies return. Send offline probes 29-30 during
the hold, before the script restores connectivity once.
Only 2 exit-7 results, resolved from target records, meet the lost-response floor; a refusal is not a lost
response. Timing is evidence to capture, not a promise the script makes. An unexpected outcome, wrong target
or dead-man firing stops the run; preserve records and restore connectivity, never retry the event in this run.
Send all 3 warm-up probes immediately on relay recovery, within 2.5 minutes of host start, not of recovery.
The fixed hold/backoff may leave too little time: record a missed warm-up floor as INCONCLUSIVE,
not a retry, an extra restart or an unexpected successful launch counted toward N.

## Launching and ending the run's sessions

- **Launches:** SRE launches **only the sessions the frozen plan names**, under the person-issued grant, and only with the **Chief's go and the owner's go, through the Chief**, for
  the run. No other launch, name or target is used.
- **Ends use SRE's rule:** a session is ended only after **two idle reads**, with a **name check** that it is one of the plan's names, and the
  **end only**: its worktree stays. Never a raw kill, never a name outside the plan. This applies to the batch ends in S3 and the sweep in S10.
- **No prompt text in the evidence:** nothing from a host log that carries prompt text is kept; records keep ids, outcomes, counts, times and
  sha256 values only.

## Stop conditions

Any of these **stops the run at once**, fails or marks it INCONCLUSIVE as stated in the pass bar, and is never retried with a fresh id or
excused as load:

- a double launch, or any new session on a target in a request's window that the request does not explain;
- any HA fallback dispatch in the audit evidence, or an `audit_write_failed` HA action;
- any outcome, registration or refusal reason that mismatches the Host table or receiver records (HA comparison alone is waived);
- a launch that lands on the wrong target;
- a person-guard bypass (any action that needed a person and happened without one);
- a counter, session list or load reading that cannot be read;
- a change outside the Approvals table, or any sign of a token, key, credential or prompt text in a kept record;
- an attempted batch that would exceed the live-session cap; reaching the cap itself is allowed.

The lead decides which of these also triggers the rollback below; the receipt records which condition fired.

## The flip and the rollback: the exact commands

The flip is **not** part of this run. It is two separate small Fleet PRs (the launch default and the dispatcher switch), each citing the
attested receipt, and it happens only after the lead approves the receipt.

- **Flip, launch:** a launch that gives `-Grant` or `-TargetNode` and no `-Transport` goes to Host. A Host launch looks like
  `launch-remote.ps1 -Grant <grant id> -TargetNode <node id> -Name 'SG Worker <n>' -Workspace <label> -Prompt <text> -Permissions 'Allow all'`.
  A `-Machine` launch with no `-Grant`/`-TargetNode` keeps HA and logs an explicit-HA call. Plain `-End` and the HA-only modes stay on HA.
- **Flip, dispatcher:** set the dispatcher config `launchGrant` to the grant id and `hostTargets` per VM at run time; with no grant it is unchanged.
- **Rollback, per call:** add `-Transport HA` to the call, for example `launch-remote.ps1 -Transport HA -Machine <machine> -Name <name> -Prompt <text>`.
- **Rollback, dispatcher:** set the dispatcher config `launchTransport` to `HA`; the HA calls are still in the code.
- **Rollback, default:** revert the flip PR (a new PR that reverts its merge commit). No HA code is removed before E4, so a revert restores the
  previous behavior exactly.

An `unconfirmed` request is never resent by a rollback: it is resolved with `launches status --request <uuid> --json` first.

## Doc status

Reconciled with `host-transport-evidence.md` to the Nov 30 bar and the about-22:24 PT twin-only waiver.
Docs only: no execution, runtime PASS, flip, deletion or approval is claimed.
