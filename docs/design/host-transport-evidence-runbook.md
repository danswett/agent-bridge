# Host transport evidence run: the runbook

Part of #3924. Docs only. This is the real-launch canary plan for the launch-default evidence in
[host-transport-evidence.md](host-transport-evidence.md) (what runs, the pass bar, the receipt) and the
cutover rows in [fleet-grants.md](fleet-grants.md). REAL work only after G9, under person-issued grants; no new/test VMs, synthetic launches or induced faults. These docs grant no runtime approval or host/trust/credential/key/permission change; host identities stay private.

**Authority:** Nov 30 amendments relayed by Quality Q12: twin waiver about 22:24 PT; real fleet canary about 22:31 PT; **"20 clean, then switch default; keep monitoring every launch with auto-rollback"** about 22:33 PT. Times are relayed, unreconciled. Chief S24's 23:23 PT Nov 30 ruling removes the soak. HA comparison is **NOT COVERED**/waived, not INCONCLUSIVE or parity proof; zero HA fallbacks and Host-table mismatches remain required.

## CANARY

Slice L0: numbers are fixed before request 1, not chosen in the receipt. SRE R6 fills only **[host pair A/B and real-work placement]** off-repo before request 1. Create no VMs.

| Item | Fixed plan |
|---|---|
| Launch denominator / placement | N = 20 CONSECUTIVE clean REAL Host launches as defined in the design; ONE pair BOTH directions: 10 A-to-B named `SG Builder 1` through `SG Builder 10`, 10 B-to-A named `SG Worker 1` through `SG Worker 10`, actual assigned work only. Then switch after their late checks; no HA twins or excluded failures |
| Live-session cap | 3 canary-launched sessions per target (6 across the pair); wait for actual work to finish, never end protected work for capacity |
| Grant / receiver policy | Requested caps: 3/hour, 20/day, 3 live; effective caps intersect existing receiver policy (`FleetGrantLaunch`, `AgentLaunchLimits`). At most 3/origin/hour and 10/machine/hour, or lower configured limits; include existing usage and wait for headroom, never raise policy. Grant actions: `launch` / `stop`, NOT wire verbs `fleet.launch` / `fleet.end` |
| Three-way / late checks | EVERY launch: tool result, host registry/session list and canonical `find-nodes`, matched by manifest name/request id; retain ALL-new-session/started-row/raw-usage reads. BEFORE equality, reconcile each usage component for independently proven exits/window expirations/refunds and other/proven-non-start admissions per the design; unknown adjustments are INCONCLUSIVE. Recheck at 5 minutes; retain raw proofs off-repo with hashes |
| After the switch / rollback | Monitor/count EVERY launch, never stop at 20. FIRST double, lost launch OR HA fallback automatically restores HA and recounts from ZERO; SRE R6 owns rollback. Other failures also require immediate rollback/reset |
| Prior induced schedule | **Not part of the canary; fake/test-suite only:** refusals 2 per kind (grant-missing/expired separately), 3 warm-ups; lost response 2; bursts 3 (3/3/2 launches); long prompts 3 (8/12/15 KiB); ONE restart + ONE reconnect on the old TEST pair BOTH directions. Never execute induced cases on live work or any fleet VM |
| Tally | ONE off-repo Chief `host-canary-tally.txt`; launching coordinator appends after each 5-minute check: PT time, request/node/host, result, three-way/late checks, running count; Quality audits/attests and records resets |

## Roles: every step names who presses

- **Deploys are SRE-approved** (owner decision, about 08:27 PT): the owner is never asked to approve a deploy. But the host app update installs
  through the app. **SRE installs host builds and restarts hosts end to end** under the Nov 30 instruction below;
  any person-only step stays with a person. A restart is never a manufactured canary event.
- **OWNER** issues/confirms the launch grant (S1) and performs any required person-only restart.
  The only thing the owner types is **the grant digest at S1** (below); every other press is in the host's own person surface (the app) when SRE asks.
- **Quality** attests the receipt against the bars; **the lead** approves the flip from the attested receipt.
- A builder who wrote the code never witnesses the run.

### What is SRE's and what stays a person's

**The owner's Nov 30 message to SRE**, quoted in the [owner-decision record](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#nov-30)
(day only; no verified time): "You may install host builds and restart hosts end to end, and only trust,
permission, credential and hand-cycle steps stay with a person".

- **SRE's active canary steps:** S0's plan and baseline, S2's real launches, keeping evidence with the launching
  coordinator at S3, and continuous monitoring/automatic rollback at S5. S4 remains Quality's attestation followed
  by normal cutover authority. The install/restart assignment adds no induced event or canary prerequisite.
- **Person-only:** S1's grant review, exact digest and issue; trust, folder-trust, bypass or permission questions;
  credentials, keys and ACLs; elevation/UAC or administrator credentials; and any hand-cycle step, including F7.
  A deploy is SRE's, not permission to answer any of those questions.
- **No wider approval:** the install/restart instruction grants no enforcement-flag, kill-switch, repository-setting
  or variable change. The Chief's and owner's go to launch below remains required. No drain, dry run, elevated
  relay-drop session or induced restart/reconnect is part of this canary; the retired reference below stays retired.

**A restart step may still be unable to run.** The host refuses a restart requested from inside an agent session,
in the app and on its command line ([local-pipe.md](../protocol/local-pipe.md#who-may-manage-the-host), guard 67).
This runbook names no install/restart command an agent can use to bypass that guard. A refused action waits;
SRE's assignment neither bypasses the guard nor transfers a person-only press to an agent.

## Retired relay-drop reference (fake/test-suite only, NOT CANARY)

All inherited approvals, commands, S-labels and gates below are **retired fake/test-suite reference only**: they authorize nothing and never gate the canary. Never execute them on live work or any fleet VM; preserve person-only/restore contracts with test doubles, not real restarts, relay/firewall changes, elevated sessions or tasks. Active canary steps are in the Steps table below.

### Historical approvals and controls

No host, trust, credential, key, ACL or permission change is made unless it is in this table with the owner's explicit approval at run
time. Anything else is out of bounds and stops the run.

| Action | Who presses | Approved by |
|---|---|---|
| Issue and confirm the launch grant for the run | OWNER, in the app | The owner, at S1, after seeing scope and caps |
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

Pre-check, reads only, recorded before the first event on each host, and the existing person-approved remote-desktop access path confirmed up:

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

## Canary preconditions (SRE checks, records each)

1. The G9 stack is merged on main; record both builds. REQUIRED/PENDING before request 1: a gated wrapper launch-default selector and automatic HA rollback under SRE R6; these docs do not implement or verify either.
2. HA twins are **NOT COVERED**/waived, not INCONCLUSIVE. #1401 `legacy-ha` LAUNCH intents correlated to Host-requested canary requests can observe fallbacks without disposable HA, but cannot reconstruct twins.
   Exclude explicit HA, HA-only modes/ends and expected post-rollback HA use. Verify continuity/relevant audit failures; unreadable/unattributable retained evidence is INCONCLUSIVE, never zero; a fallback fails.

## Steps

| Step | Who | What | Evidence recorded |
|---|---|---|---|
| **S0** | SRE R6 | Complete CANARY; capture existing sessions, raw grant usage, receiver admission/state records with actual `AdmittedAt`/read times, process-instance reconciliation and #1401 continuity/fallback evidence | Plan and baseline proofs; no assumed removals |
| **S1** | **OWNER** (SRE asks) | In **Fleet > Grants > New grant**, review `launch`/`stop` actions (not `fleet.launch`/`fleet.end`), scope/caps/expiry; type the SHA-256 digest and press **Issue grant** (`GrantPrepare`, `GrantPersonDigest`, `GrantConfirm`) | Grant id, scope, requested/effective caps; no secret |
| **S2** | SRE R6 | Route REAL fleet launches via `-Transport Host`, inside the cap; record every attempt, no replacement of failures | Receipt/exit, all new sessions, started rows, raw usage and attributable admissions/state changes |
| **S3** | Launching coordinator; SRE R6 keeps evidence | EVERY launch: immediate/5-minute-late three-way/lost/fallback checks; independently reconcile exits/window expirations/refunds/non-start and other admissions BEFORE counter equality, then tally only clean launches | Raw reads/hashes and adjustment proofs; first-prompt-once proof; unknown is INCONCLUSIVE, not assumed zero |
| **S4** | Quality Q12, then normal cutover authority | Attest 20 consecutive clean launches and their 5-minute late checks, then switch the default to Host | Receipt copies fixed numbers unchanged; continuous monitoring/automatic rollback; no builder witness |
| **S5** | SRE R6 owns rollback; Quality records reset | Keep counting EVERY launch; FIRST double/lost/HA fallback automatically restores HA and resets to ZERO; seeing coordinator stops Host launches, records failure and alerts SRE R6/Quality | Automatic rollback is required; the message/manual procedure is not a substitute; preserve setting/time/evidence |

## Launching and ending the run's sessions

- **Launches:** SRE launches **only real assigned work that CANARY names**, under the person-issued grant, and only with the **Chief's go and the owner's go, through the Chief**, for
  the run. No other launch, name or target is used.
- **Ends use SRE's rule:** a session is ended only after **two idle reads**, with a **name check** that it is one of the plan's names, and the
  **end only**: its worktree stays. Never a raw kill, never a name outside the plan; only finished work with its owning lead's agreement.
  Working, held, private and open-PR sessions are never drained or ended for this canary.
- **No prompt text in the evidence:** nothing from a host log that carries prompt text is kept; records keep ids, outcomes, counts, times and
  sha256 values only.

## Stop conditions

Confirmed failures below require immediate rollback/reset. Unreadable/unattributable counter/session/audit evidence is INCONCLUSIVE and pauses qualification without clean credit, not a confirmed failure. Never retry with a fresh id or excuse a failure as load:

- more than one session for the SAME request; first attribute other known real launches from the manifest/baseline;
- a correlated HA dispatch/failure for a Host-requested canary launch, never explicit-HA/HA-only/expected post-rollback traffic;
- any outcome, registration or refusal reason that mismatches the Host table or receiver records (HA comparison alone is waived);
- a launch that lands on the wrong target;
- a person-guard bypass (any action that needed a person and happened without one);
- a lost launch;
- an unapproved person-only action, or any sign of a token, key, credential or prompt text in a kept record;
- an attempted batch that would exceed the live-session cap; reaching the cap itself is allowed.

## Required wrapper flip and rollback (pending, not shipped here)

After 20 consecutive clean launches and their late checks, switch the launch default to Host through the
normal gated Fleet change, with monitoring/automatic rollback in place. Dispatcher `FleetLaunch.psm1` already uses
native `session.launch` and is EXCLUDED: no HA launch calls or `launchGrant`/`hostTargets`/`launchTransport` rollback settings exist there.
Separate dispatcher qualification is still to be defined and met (inventory A7); this wrapper canary cannot supply it.

- **Today:** the wrapper defaults to HA; `-Grant`/`-TargetNode` alone do NOT select Host. Canary calls use `launch-remote.ps1 -Transport Host -Grant <grant id> -TargetNode <node id> -Name 'SG Worker <n>' -Workspace <label> -Prompt <text> -Permissions 'Allow all'`.
- **Required flip:** change the default for launches only after qualification; preserve plain `-End` and unsupported-mode HA routes. Implement the one-setting selector/automatic rollback before request 1; this is a prerequisite, not a shipped feature claim.
- **Rollback, per call:** add `-Transport HA` to the call, for example `launch-remote.ps1 -Transport HA -Machine <machine> -Name <name> -Prompt <text>`.
- **Rollback, default:** SRE R6 owns automatic restoration of HA on the FIRST double, lost launch or HA fallback;
  route NEW wrapper launches through the existing `-Transport HA -Machine <target>` path, reset to ZERO and preserve evidence. Record the HA target mapping with SRE's pair/placement. A later revert PR is not instant rollback.

An `unconfirmed` request is never resent by a rollback: it is resolved with `launches status --request <uuid> --json` first.

## Doc status

Docs only: no execution, runtime PASS, flip, deletion or approval is claimed.
