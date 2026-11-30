# Host transport evidence run: the runbook

Part of #3924. Docs only. This is the run plan for the launch-flip evidence run designed in
[host-transport-evidence.md](host-transport-evidence.md) (what runs, the pass bar, the receipt) and the
cutover rows in [fleet-grants.md](fleet-grants.md). The owner approved the run (owner decision relayed by the lead, about 08:35 PT):
it runs **after the G9 PRs land**, on disposable hosts SRE picks, with the owner issuing the launch grant and approving the induced
restart and reconnect **at run time**. This document grants none of those approvals and changes no host, trust, credential, key or
permission. No machine name appears here or in any record the run keeps.

**What this runbook overrides in the parent design, for this run only.** The parent still requires, as its pass bar, 50 compared launches inside 100 compared
requests with an HA twin (items 1 and 5), 0 HA fallbacks (item 4) and 0 mismatches, against a disposable HA, and its "Person steps" give the relay drop to a person.
The owner waived the HA comparison and there is no disposable HA, and Quality R9 ruled the reduced bar. So here: **pass-bar items 1, 4 and 5 and the HA-twin cases are
superseded for this run only** (50 consecutive Host launches; the HA-fallback checks NOT COVERED; no mismatch bar; no parity claim), and the relay drop is done by the
elevated relay-drop session below. The parent design is updated in a follow-up so a reader of the parent is not misled; until then this runbook wins for this run.

## Roles: every step names who presses

- **SRE** runs the evidence, presses every control the run needs that is not listed under OWNER, and keeps the raw records.
- **Deploys are SRE-approved** (owner decision, about 08:27 PT): the owner is never asked to approve a deploy. But the host app update installs
  through the app, and **the restart that finishes it is SRE's** (the owner's message below), once on each disposable host.
- **OWNER** is live for exactly these: **the dry run's elevated-session approval (S-2)** and **the launch grant (S1)**, plus **the approvals the owner gives
  through the Chief**: the quiet-hour drain, the main run's elevated session, the go to launch, each induced event, and recovery if it is ever needed. The owner runs no terminal step.
  The only thing the owner types is **the grant digest at S1** (below), in the host's own person surface (the app).
- **Quality** attests the receipt against the bars; **the lead** approves the flip from the attested receipt.
- A builder who wrote the code never witnesses the run.

### What is SRE's and what stays a person's

A deploy is SRE's. A trust, folder-trust, bypass or permission question is a person's. Issuing or repairing a
credential, key or ACL is a person's. The F7 hand cycle is a person's because the host refuses it inside any agent
session.

**The owner's message to SRE** (2026-11-30 00:36:08 PT, transcript timestamp as read by SRE), verbatim: "You may install
host builds and restart hosts end to end, and only trust, permission, credential and hand-cycle steps stay with a person".

**SRE's in this runbook:**

- The deploy install at S-1 and the restart that finishes it.
- The restarts: the dry run's (S-2), those that end the relay connection (S5, S8), the induced restart (S8) and the 3
  warm-up restarts. Each still waits for the approval the Approvals table gives for it.
- Running S0, S2 to S4, S6, S7 and S9 to S11 (Quality attests at S11).

**Stays a person's:**

- **The launch grant (S1):** the owner reviews it, types its digest and issues it.
- **Elevation:** the owner's approval of the dry run's and the main run's elevated sessions and of recovery; starting such a
  session, with any UAC prompt or administrator credential, by the person the approval names (see "Who starts it" below);
  recovery by elevated session or administrator RDP. The relay-drop firewall block is neither an install nor a restart: only
  the approved elevated session runs it.
- **Trust or permission questions** (this run plans no trust press) **and any hand-cycle step.**
- **Not named in the message, so kept with the owner:** the quiet-hour drain approval, the go to launch and the per-event
  approvals, those before a restart or a relay drop included.

**A restart step may still be unable to run.** The host refuses a restart asked from inside an agent session, in the app
and on its command line ([local-pipe.md](../protocol/local-pipe.md), "Who may manage the host"; guard 67). This runbook
names no restart or install command an agent session can use, and nothing in it permits going round that guard (see the
person-guard stop condition). Until such a way is named, a restart that SRE cannot press without passing that guard waits.

## Approvals: the only changes this run may make

No host, trust, credential, key, ACL or permission change is made unless it is in this table with the owner's explicit approval at run
time. Anything else is out of bounds and stops the run.

| Action | Who presses | Approved by |
|---|---|---|
| Issue and confirm the launch grant for the run | OWNER, in the app | The owner, at S1, after seeing scope and caps |
| **Drain the three hosts** at the quiet hour (draining ends live sessions) | The lead who owns each host's sessions ends them by list; SRE verifies none remain | The owner, through the Chief, **on the day**, confirming the hour SRE proposes; nothing is drained before that |
| **The main run's elevated session** on the drop host (separate from the dry run's) | Started by the person the approval names (see "Who starts it"); used by SRE | The owner, through the Chief, once, before S0; ended after the run |
| **The owner's go to launch the run's sessions** (S2 onward) | SRE launches only the plan-named sessions under the person-issued grant | The Chief's go **and** the owner's go, through the Chief, before the first launch |
| **Recovery:** a new elevated session (or administrator access) to run the removal command, only if both the dead-man and the script failed | The person the approval names | The owner, through the Chief, when it is needed |
| Restart a disposable host (the restart that finishes each deploy at S-1, S8, the warm-up restarts, and the restart that ends the established relay connection in every relay drop at S5 and S8) | SRE, from that host's own control (see "A restart step may still be unable to run") | The owner, per event, before it happens |
| Drop the **drop host's** relay connection, then restore it (S5, S8; the one host only) | The **elevated relay-drop session** (see below), at SRE's request, running exactly the command block below per event (arm the dead-man, drop, restore, disarm) and nothing else. Drop (**outbound only**, scoped to the AgentBridge host program **and** the relay addresses on TCP 443): `New-NetFirewallRule -DisplayName 'SG-relay-drop-<event id>' -Group 'SG-relay-drop' -Direction Outbound -Action Block -Program '<AgentBridge host exe path from the frozen plan>' -Protocol TCP -RemotePort 443 -RemoteAddress <relay addresses read for this event>`. Restore, one command: `Remove-NetFirewallRule -Group 'SG-relay-drop'` | The owner, per event, before it happens. A firewall rule is a host change, so it is these commands only: never an inbound rule, never a profile-wide or default-action change, never a process kill or a service stop |
| Cut the response read to a disposable HA (S5) | **There is no disposable HA and the HA comparison is waived by the owner**, so the HA-side lost-response twin is not run and nothing is cut | n/a; the receipt says "no HA comparison" |
| Start and stop the sessions the run itself launches | SRE, by list, through the existing end path | Already covered by the grant and the plan |
| Deploy a build to a disposable host | SRE, approved by SRE | The gates (Quality merge, staging and smoke green, health check); never the owner |
| **Dry run, before the main run:** the elevated session on the **spare host** | The owner approves launching it, through the Chief, as its own approval; SRE uses it | The owner, once, before the dry run. It is ended when the dry run ends; the main run's elevated session is a separate approval |
| **Dry run:** the **Restart** press on the spare host | SRE, in the app, once per dry-run event | The owner, per event, before it happens |
| **Dry run:** run `relay-drop-event.ps1` on the spare host (the block, the proofs, the restore, the disarm) | The elevated session on the spare host, **started by the person the approval names** (see "Who starts it") | The owner, per event; the commands are exactly the script below, nothing else |

Nothing else: no trust change, no key or credential change, no ACL, no settings change, no new account, no change to the owner's real Home Assistant (there is no disposable HA: the HA-fallback checks are NOT COVERED and the HA comparison is waived by the owner).

### The elevated relay-drop session

The firewall commands need elevation, so the run uses **one elevated session, for this run only**, and it runs **on one host only**.

- **ALL relay-drop events run on ONE target host, the drop host** (SRE ruling). The frozen plan names it (one of the three disposable hosts, never in this
  repository), and the elevated session is started on that host and nowhere else: **no remoting, one approval**. The lost-response events (S5) use pairs
  whose **target is the drop host**, so the reply is the one that is lost; the induced relay reconnect and its restarts (S8) are on it too. The other two hosts
  take part in launches and the plain restarts (the warm-up restarts and the deploy restarts), which need no elevation. The relay-drop coverage is
  therefore **one host, not three**, and the receipt says so. If the run proves to need drops on several hosts, that is a **new owner decision** (remoting, or one
  session per host); it is not done here.
- **Its own approval.** It is launched later as its **own owner approval through the Chief**, not as part of any other approval here. This runbook does not
  launch it and the run does not start until it exists.
- **Exactly what it runs.** Per induced event, after the owner approves that event, it runs the command block below (arm the dead-man, drop, scope check, restore, disarm), in order, with the
  event's id in the rule name, and **nothing else**: no other rule, no other command, no process kill, no service stop, no change to
  any setting, trust, credential, key or ACL.
- **Restart after each block** (the owner's OK of about 09:20 PT had the owner press it; the later message makes it SRE's). SRE presses **Restart** in the app right after each relay-drop block is in place; that restart is what ends the
  established relay connection. **The exact control** is the app's **Settings, "Restart"** button (AutomationId `RestartHost`), or **"Restart now"** in the
  "Restart the host" bar when the app shows that a restart is required; wherever this runbook says "Restart" it means that control. **No relay-link
  restart command is added**: none is supported, and this run does not create one.
- **Who starts it, and any UAC click.** The owner's approval names the **one person who starts the elevated session** on the drop host (for the dry run, on the spare
  host), and that person, not the owner, clicks any UAC prompt or enters any administrator credential there. **The owner clicks and types nothing at that session.** If the
  session cannot be started without the owner clicking or typing, the run waits and the owner is asked; nothing is improvised.
- **The dry-run spare host.** It is **a fleet VM with no live sessions** that is **not one of the run's hosts**, so the owner's drain decision for the run does not
  cover it and none is needed. It is **named off the repository in the dry-run approval**, and SRE verifies it has no live session before S-2. A Restart press and
  a firewall block are never made on a host that has live sessions.
- **Recovery if BOTH the dead-man and the script fail.** The removal command (`Remove-NetFirewallRule -Group 'SG-relay-drop'`) needs elevation, so recovery is a
  **new owner-approved elevated session, or administrator access (administrator RDP) by the person the owner names**, on the drop host (the approval row above).
  The impact until then is limited to that host program's outbound TCP 443 to those addresses on the one drop host: RDP and everything else are untouched. The
  dead-man is registered with `StartWhenAvailable`, so a whole-machine reboot across the 20-minute mark still runs it after boot; the event is void either way.
  After a fired dead-man or a dead script, SRE removes any leftover `SG-relay-drop-revert` task before the next event (the script also registers it with `-Force`).
- **RDP safety (owner ask).** The block rule is **outbound only**, scoped to the AgentBridge host program path **and** the relay remote addresses on TCP 443,
  so a remote-desktop connection (inbound) is never touched; it is **never** an inbound rule and **never** a profile-wide or default-action change. Every
  rule is in **one named group, `SG-relay-drop`**, so removal is one command: `Remove-NetFirewallRule -Group 'SG-relay-drop'`.
- **Ended after the run.** SRE ends the session as soon as the last event is restored, and in any case at S11. SRE then confirms by a read, not through
  that session, that the group `SG-relay-drop` has no rule left on any disposable host (`Get-NetFirewallRule -Group 'SG-relay-drop'` returns none), and records the end and that read.
- **It survives the host Restart: yes, and it is not a child of the host (from the code, `AgentStarter.cs` in `AgentBridge.Host.Delivery`).** The host
  refuses to start any session while it is itself elevated (`WindowsAgentStarter.Unavailable`: an integrity level at or above 0x3000 returns "the host is running as
  administrator ... start the host unelevated"), and the sessions it does start are unelevated. So an **elevated session cannot be one the host launched**: it is started
  separately, by the owner's own approval, and is not in the host's process tree. Even for the unelevated sessions the host starts, it uses `CreateProcessW` with
  `CREATE_NEW_CONSOLE`, closes its handles, and puts the process in **no job object**, so nothing ties the session's lifetime to the host process; the only place the
  host terminates a session is the stop path (`ProcessControl` `TerminateProcess` for an end), not shutdown or restart. A host restart therefore does not end the
  elevated session, and the dead-man scheduled task (a SYSTEM task) is independent of both. **This is read from the code, not tested; to be confirmed in the dry run.**
  **No dry run has happened yet**, and nothing here says it was confirmed. The dry run (a spare host, an owner-approved elevated session, a Restart press) is its own
  approval, in the Approvals table below, and comes before the main run.
- **Per-event record.** Each drop and restore is recorded with its event id, time, host and the owner's approval; the receipt carries no relay address.

#### The final command block (what the owner sees)

The values come from the frozen plan, except the address list: **the script reads the relay addresses itself, in its step 0, for every event** (a read, no
elevation: `Get-NetTCPConnection -OwningProcess <host process id> -RemotePort 443 -State Established | Select-Object -ExpandProperty RemoteAddress -Unique`), and uses
that event's own result for its rule; SRE's S0 read is only recorded in the plan for reference.
**The dead-man N = 20 minutes**, long enough that it cannot fire before the restart and the proofs are done; **the dead-man task name is `SG-relay-drop-revert`**,
registered with `StartWhenAvailable` and `-Force`. Nothing else is in the block.

Pre-check, reads only, recorded before the first event on each host, and the RDP access path (inbound 3389 or Azure Bastion) confirmed up:

```powershell
Get-NetFirewallProfile | Select-Object Name, DefaultInboundAction, DefaultOutboundAction          # recorded; must be unchanged after every event
Get-NetFirewallRule -Direction Inbound -Enabled True | Where-Object { ($_ | Get-NetFirewallPortFilter).LocalPort -eq 3389 }   # RDP inbound rules, recorded
```

**Each event is ONE local script that the elevated session starts itself.** Nobody can message the session while the relay is down, so nothing about an event is
done by hand mid-drop: the owner approves the event beforehand, then SRE presses **Restart** once the script has started (the script waits for it for up to 8 minutes; a restart before the block is in place is caught by the 3c proof and voids the event). In order the script: reads
this event's relay addresses (step 0), arms the dead-man, adds the block, **waits for the host process id to change** (SRE's restart) with a timeout, does the
3c read, holds, restores, disarms, and does the 4b read; **the 3c and 4b reads also check the relay hostnames from the plan, resolved again at that moment** (`Resolve-DnsName`), so a new relay IP is not missed. A **timeout is 8 minutes**, the hold is 60 seconds, so with the proofs an event ends well inside the
20-minute dead-man. Any failure restores and disarms (in `finally`), records why, and exits non-zero; the event is then void.

**Evidence stays local until the relay is back.** The script writes its log into the evidence folder **on the drop host** (`relay-drop-<event id>.log`), because
nothing can be sent while the relay is down. SRE reads and reports it **only after the 4b proof shows the relay is back**, with its sha256. **If the script itself
dies** (the session is lost, the process is killed), **the dead-man covers it**: its scheduled task deletes the `SG-relay-drop` group after 20 minutes, so the block
cannot outlive an event, and the missing 4b line in the log marks the event void.

**Fallback if the session does not survive the host restart.** The answer above is read from the code and is not yet confirmed. If the dry run shows otherwise (the session dies with the host),
the event is run by a **scheduled task the session registers before the block** instead: `Register-ScheduledTask -TaskName 'SG-relay-drop-event' -Action
(New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -File "<script path>" -EventId "<event id>" -HostExe "<host exe path>" -HostPid <host pid> -Evidence "<evidence folder>" -RelayHostsCsv "<relay hostnames, comma-separated>"')
-Trigger (New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(10)) -User 'SYSTEM' -RunLevel Highest`, started by `Start-ScheduledTask`, and removed with
`Unregister-ScheduledTask -TaskName 'SG-relay-drop-event' -Confirm:$false -ErrorAction SilentlyContinue` afterwards. It runs the same script and nothing else. Its arguments are quoted and the hostnames are one comma-separated string, because a `[string[]]` cannot be passed through `-File`; **this fallback command is not tested**, and the dry run tests it only if the session does not survive the restart.

```powershell
# relay-drop-event.ps1: run by the elevated session on the drop host, one event per run. No secrets are logged.
param(
  [Parameter(Mandatory)][string]$EventId,
  [Parameter(Mandatory)][string]$HostExe,      # AgentBridge host exe path from the frozen plan
  [Parameter(Mandatory)][int]$HostPid,         # host process id before the restart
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
  Note '2-3 block in place, scope checked; waiting for SRE to press Restart'
  # 3b. Wait for the host process id to change: the Restart ends the established connection; the new process must set up a NEW one, which is blocked.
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
2. **Hosts (owner answer, about 09:00 PT).** **A disposable host is a fleet VM with no live sessions.** The run uses **three hosts the owner approved
   draining**: two named by the owner and one more, drained **at a quiet hour at run time**. SRE proposes the hour and the owner confirms it through the Chief
   on the day; draining stops live sessions, so nothing is drained before that confirmation. The lead who owns a host's sessions ends them (by list) first. The
   host names are written only in the frozen plan, kept off the repository, never in this runbook or any record the receipt carries. The 3 source-target
   pairs run in both directions. SRE verifies each host shows no live session that is not the run's own; a host with any other live session is not disposable.
3. **No disposable HA (owner answer, about 09:00 PT): the HA-fallback checks are SKIPPED and are NOT COVERED.** Pass bar item 4, the HA fallback counter
   reads in S0 to S11, and the stop condition on an HA fallback cannot be observed without one. The evidence and the receipt say **NOT COVERED** for each,
   in those words, so the lead's approval of the flip reads it. Nothing is improvised and the real Home Assistant is never used. **The HA twin comparison is
   WAIVED by the owner (about 09:10 PT).** With no HA there is nothing to compare against, so the run proves the **Slipgates launch path on its own bars** and
   claims no parity with HA: the receipt says **"no HA comparison"**, makes **no parity claim**, and no compared pairs, no 100-pair count and no mismatch bar are claimed. **Quality R9 ruled this reduced bar** (HA comparison waived by the owner): the run is judged on the Slipgates launch path alone and makes no parity claim.
4. The launch grant is person-issued at S1; no script or builder creates, widens or reuses one.
5. **The run plan is frozen before request 1** (it names the drop host) and attached to the receipt: **50 consecutive Host launches** (the HA comparison is waived: no "compared" launches and no pairs),
   every coverage floor, the live-session cap, the unique launch names (from the fixed `SG Builder <n>` / `SG Worker <n>` list), the batch
   sizes, the window, and the exact controls named per host. A number chosen or changed after a request is sent voids the run.
6. An evidence folder exists **off the repository**, with a sha256 recorded for every raw record, and no name, token, URL, path or
   machine name in anything the receipt carries.
7. Load baseline taken (see "Load rule").

## Load rule

Before **and after** every phase SRE records, per host: run queue per core and CPU. A phase starts only if the run queue is at most 1 per
core and CPU is under 50%. A reading above either limit before a phase means wait and re-read (the wait is recorded and counts against the
time box); a reading above either limit after a phase marks that phase's results INCONCLUSIVE and the phase repeats from its start. A load
reading that cannot be taken is INCONCLUSIVE, never a pass.

The numbers come from **each disposable VM's own counters**: CPU percent and run queue per core, sampled every **15 seconds**, never from the
real Home Assistant or any other fleet host. The samples (not just the summary) are kept in the evidence folder with a sha256.

## Time box

The whole run, S2 to S11, completes within **24 hours** of S2 starting, and no single step takes longer than the limit the frozen plan
sets for it. Running over, on either limit, ends the run INCONCLUSIVE; a repeat is a new run from S0. The window floor (6 hours across at
least 4 distinct hours) sits inside the time box.

**If the owner is unreachable for an approval, the run pauses.** Every owner step (the grant at S1 and each approval, those before a restart
or a relay drop included) waits for the owner. The wait counts against the time box. The run never proceeds without the approval and never skips the
step; if the wait carries it past the time box, the run ends INCONCLUSIVE.

## Steps

Each step records its raw outputs (command output, receipts, session lists, counter reads, host logs) into the evidence folder with a
sha256, and the load readings before and after.

| Step | Who | What | Evidence recorded |
|---|---|---|---|
| **S-2** | **SRE**, the restart included | **Dry run** of `relay-drop-event.ps1` on a **spare host** (not a disposable host of the run), before anything else. It checks that the elevated session survives the host restart, the scope check, both proofs, the restore and the disarm, and that the profile defaults and the RDP rules are unchanged. **It sends no launch, so the S5 timing was NOT rehearsed**: the dry run has no grant, no grant row, no source host and no session name, and it must never put a live session on the spare host; it proves only session survival, the block, the restart, the proofs, the restore and the disarm. **Not started until the three dry-run approvals in the table above are given; no dry run has happened.** A failure stops the run until it is fixed and the dry run is repeated | The dry run's log with its sha256, the process ids before and after, and the result |
| **S-1** | **SRE approves, installs and restarts** | **Deploy** the G9 build to each disposable host. Deploys never need the owner (owner decision, about 08:27 PT): SRE approves each one after the gates pass, namely the Quality merge, staging and smoke green, and a health check, with rollback by the deploy runbook. The update installs through the app; **SRE presses the restart** on each host, once | Each host's build head, the restart press and its time, the gate results, the health check, and the approving SRE |
| **S0** | SRE | Freeze the run plan (Preconditions 5) and take the baseline: build heads, session lists on every host (empty), the receiver counters, load (the HA fallback counter is NOT COVERED: no disposable HA) | The plan, the baseline reads |
| **S1** | **OWNER** (SRE asks) | The owner issues the launch grant in the app page **Fleet > Grants > New grant**: the grant document from the frozen plan is in the "Grant document" box, the owner presses **"Review grant"**, checks the receiver-verified summary, scope, caps and expiry, **types the displayed SHA-256 digest into "Type the exact digest to confirm"**, and presses **"Issue grant"** (AutomationIds `GrantPrepare`, `GrantPersonDigest`, `GrantConfirm`) | The grant id, scope and caps (no secret) |
| **S2** | SRE | **Smoke:** one Host launch on one pair (no HA twin: the comparison is waived by the owner). Stop if it does not start and register exactly once | The receipt, the three double-launch counts |
| **S3** | SRE | **Main Host launches** (the HA comparison is waived by the owner, so these are Slipgates-path launches on their own bars, not compared pairs; no parity claim), in batches no larger than the cap, each batch ended by list before the next | Per launch: the receipt and exit code, `sessions.list`, `launches list`, the counter rise |
| **S4** | SRE | **Host-only refusals:** 5 of each Host-only case, 3 for the warm-up case (the warm-up needs a restart: S8) | Per case: the receipt, the refusal code, the unchanged counters |
| **S5** | **SRE**, including the host restart that ends the established relay connection in each drop, on the drop host, after the owner approves that event | **Lost response x3**, by the S5 sequence below: the launch is sent while the block is in place and SRE restarts the drop host at once (no HA-side twin: the comparison is waived); each is resolved with `launches status` | The fault time, the receipt, the resolving read |
| **S6** | SRE | **Concurrent bursts x3** inside the cap | The invariants: sessions equal accepted requests, one session per request, counter rise equal, no double |
| **S7** | SRE | **Long prompts x5**, one near 60 KB | Receipts, and that the prompt text is not kept in any record |
| **S8** | **SRE** presses each restart, each after the owner approves that event, including the one that ends the established relay connection in each drop; the elevated relay-drop session adds and removes the block at SRE's request | **Window:** at least 6 hours across at least 4 distinct hours with one induced host restart and one relay reconnect, and the 3 warm-up restarts. The owner approves each event before it happens | Each event, its time, who pressed, the approval, and the receipts around it |
| **S9** | SRE | **Late second session:** after each launch, wait 5 minutes and confirm no second session for that request | The late reads |
| **S10** | SRE | **End-by-list sweep:** end whatever the plan's names still show live, by the ends rule below (two idle reads, name check, end only, worktrees stay), never a raw kill; confirm none of the plan's names remains on any disposable host | The sweep results and the final session lists |
| **S11** | SRE, then Quality | Assemble the receipt (the frozen plan, actual counts and denominators per floor, every record with its sha256, the evidence path, failed and INCONCLUSIVE runs kept); Quality attests against the bars | The receipt |

**The S5 sequence (lost response).** It is **not rehearsed in the dry run** (which sends no launch); its send timing is **first exercised as the first S5 event of the main run, under the S1 grant**. (1) The script's block is in place and scope-checked, which **SRE sees from the script's own evidence line** (`2-3 block in place, scope checked; waiting for SRE to press Restart` in `relay-drop-<event id>.log` on the drop host); it only stops **new** connections, so the established
one still carries traffic. (2) **SRE sends** one Host-path launch from the source host to the drop host. (3) **SRE presses Restart on the
drop host at once**, which kills the connection mid-flight. (4) The source host sees the connection die: the receipt is **unconfirmed (exit 7)** if the request reached the
drop host, or a `policy` or `target-offline` refusal if it did not. **Only an exit 7 counts toward the 3**; any other result is recorded and the case is repeated, **each repeat being a new event with its own event id, its own script run and its own approval from the owner**, up to
a limit the frozen plan sets, after which S5 is INCONCLUSIVE. Each exit 7 is resolved with `launches status` on the drop host once it is back, and the 2.5 minute warm-up
after its restart applies to any launch made in that window.

**The first S5 event of the main run is a rehearsal in effect.** Because the dry run sends no launch, the first S5 event is the first time this timing runs. **Any
unexpected result there stops the run:** a result that is not exit 7, a session that appears on the wrong host, or the dead-man firing. On any of those SRE restores
(the script's `finally` and the group and task reads), **does not repeat the event**, and the run stays stopped **until SRE and the Chief have looked** and the lead
decides how to go on. The "repeat up to a limit" rule above applies only after that first event has gone as expected.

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
- any HA fallback press on a Host-path request (NOT COVERED: no disposable HA, so this cannot be observed; the receipt says so);
- any launch whose outcome does not match what the receiver's own records show (there is no HA twin to compare: waived by the owner);
- a launch that lands on the wrong target;
- a person-guard bypass (any action that needed a person and happened without one);
- a counter, session list or load reading that cannot be read;
- a change outside the Approvals table, or any sign of a token, key, credential or prompt text in a kept record;
- the time box exceeded, or the live-session cap reached.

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

New file. `host-transport-evidence.md` and `fleet-grants.md` are unchanged: they own the pass bar, the receipt and the cutover order this
runbook follows.
