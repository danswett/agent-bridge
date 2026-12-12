# Host transport evidence: the gate for the launch default flip

Part of #3237 and the Home Assistant (HA) retirement (#1396). Design-first, docs only. This is the
evidence that must exist before the Fleet `launch-remote.ps1` default changes from the `HA`
transport to the `Host` transport. Dispatcher `FleetLaunch.psm1` uses native `session.launch`, not this grant-backed
`fleet.launch` path: no HA launch calls remain to migrate or restore. Separate dispatcher qualification
is still to be defined and met (inventory A7), OUT OF SCOPE for this wrapper evidence and rollback.
Wrapper cutover is described in
[fleet-grants.md](fleet-grants.md); the remote launch is described there and in [fleet-grants-cli.md](fleet-grants-cli.md)
("Remote authority", "Refusal codes", "Uncertain outcomes: never auto-retry").

**Current authority:** the Nov 30 [HA-twin waiver](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#nov-30-ha-twin-waiver),
[real-fleet canary](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#nov-30-host-canary) and later
[twenty-clean amendment](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#nov-30-host-canary-20),
also recorded in [the pipeline register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md),
supersede the earlier proportionate bar and Nov 23 run-specific waiver where they differ. The
[runbook](host-transport-evidence-runbook.md#canary) fixes the current plan; the old 50-launch threshold,
HA-pair floor and open planned-run question are no longer requirements.

## What this gate is, and is not

- It gates a **canary switch**: after 20 consecutive clean real Host launches, the launch default becomes `Host`. The HA code
  stays in place and selectable, so the switch is reversible.
- It supplies the wrapper's **E1** evidence only, not dispatcher qualification; **E2**'s HA comparison is waived, not proved (`fleet-grants-g12-inventory.md`, #3864). It is **not** slice 11
  (the 24 h session-registry dual run) and **not** E4 (the connector-removal gate). Nothing is deleted
  on the strength of this document.
- It adds no code and asks the owner for nothing in this document. The run itself needs a few **person steps at run time**,
  named in "Person steps" below, and nothing else from the owner.

## Preconditions

1. The G9 stack is merged on main: the envelope, the receiver (`fleet.launch` on a host peer) and the
   sender with its relay link.
2. Both hosts run a build that contains it, are signed in to the same account, and are own-account
   peers that trust each other (the existing own-peer trust).
3. The target host holds a receiver-side grant for the source agent session, with caps and a kill switch the run can
   read back. The grant is **person-issued** for the run; no builder or script creates, widens or reuses one. Any
   grant approval is person-only **at run time**; induced restarts/reconnects are fake/test-suite only, never on live work or any fleet VM.

## What runs

Only REAL assigned fleet work via `-Transport Host`, on SRE R6's recorded pair/placement; no new VMs or synthetic work. Retain request ids, receipts and host evidence. Quality Q12's Nov 30 amendments and the Chief's dropped-soak ruling are recorded in the runbook. No HA parity is claimed; the table classifies outcomes, not required fault-injection cases.

| Case | Expected on the Host path |
|---|---|
| Granted launch | One session starts on the target and registers; the receipt's `outcome` is `started` and `registered` is true; reconcile grant usage as below, not a raw +1 delta |
| Same request id again | The recorded outcome comes back; no second session starts |
| Replay of the sealed envelope | Refused (`policy`); nothing starts |
| First 2.5 minutes after the target restarts | Refused (`warming-up`, the warm-up); nothing starts; a fresh request after the window starts one session |
| Target offline | `target-offline` (exit 5, only when delivery provably did not happen); nothing is queued and nothing is sent to HA |
| Source credential revoked or process gone | Sender refuses before any send (`person-required`, exit 4); nothing is sent |
| Grant missing or expired | Refused `grant-missing` or `grant-expired` (exit 5); no session starts for this request |
| Grant revoked | Refused `grant-revoked` (exit 5); no session starts for this request |
| Kill switch on (`launch.enabled` off or equivalent) | Refused `kill-switch` (exit 5); never another route |
| Scope outside the grant or host policy | Refused `scope` (exit 5) |
| Cap would be exceeded | Refused `grant-exhausted` (exit 5); no session starts for this request |
| Another receiving-host safety gate (including replay) | Refused `policy` (exit 5); the restart warm-up is `warming-up` (exit 5) |
| Response lost after the send | `unconfirmed` (exit 7); resolved with `launches status --request <uuid> --json` on the target; never resent with a fresh id |
| Peer not a trusted own-account host | Contract: `peer-not-trusted` before the launch send. Live fixture NOT COVERED; fake/test-suite only, never change trust. An absent/sender-only target id yields `target-offline`, not this refusal |

### Historical HA behavior (not a comparison requirement)

For rollback context only, the HA transport of `launch-remote.ps1` behaves as follows;
the Host run is measured against the table, not this historical path:

- It checks the requested options against the target's HA `launch_options` and checks a new workspace, before it sends.
- It takes a per-target launch lock (a mutex on the sending machine) and honours an HA launch lease: it reads the lease
  and the HA server date and waits up to three minutes for a foreign lease. It writes the prompt as an HA payload (which lifts
  the 255 character limit; prompts run from short up to about 60 KB), takes a snapshot of the target's HA entities,
  and presses the target's `new_session` button once.
- It reads the result from `new_session_result`. If the host is busy it waits and resubmits, up to 5 times, 30 s apart.
- Concurrent launches to one target are serialized by that lock and lease.
- An uncertain press is reported as uncertain and is not repeated.

The Host path has no lock or lease, no payload entity and no resubmit loop: the receiver's own caps, counters, dedupe
and refusals decide. Busy maps to `refused` (exit 5, `uncertain=false`); an unconfirmed result is exit 7. Neither is automatically resent (`FleetLaunchCommands.Received`).

### Flip scope: launch only

The flip changes the **launch** default only. Under `-Transport Host` today, `-List`, `-Options`, `-Resolve`, `-EndWhenIdle`
and `-EndStaleShell` throw and send nothing, so they stay on HA (or Slipgates for `-EndStaleShell`). Plain `-End` is different: it
**runs `fleet end`** on the Host transport (`launch-remote.ps1`, the `-Transport Host` branch). A bare default flip would therefore move
ends to Host before G10 and G11 B are proven, so **the flip PR must explicitly preserve the routes of plain `-End`
and all unsupported modes** (an end keeps the HA
default until its own gate, E3). Host launches also need `-TargetNode` (omit for local), `-Grant`, and `-Permissions 'Allow all'`
(the Host branch refuses anything else), and never `-Machine`. The `HA` value stays selectable for everything not launch;
the replacement is G10 and G11 B and removal is E4.

### Host outcomes and denominators

A clean Host launch has a confirmed result, exactly one intended live session, first prompt delivered once, no double/lost/HA fallback and a clean 5-minute check. Pre-send policy refusals count neither way; same-id readback/replay earn no new launch. Never credit/resend an unconfirmed start or drop/replace a failure.

**Counting doubles.** `launches list --json` includes request ids; correlate its rows by request id (`LaunchStatusCommands`).
The store keeps one row per principal/request, so a duplicate session need not create another row. Count doubles from
**sessions**, never from rows. Every request in the run plan carries its own unique launch name. At the end of each
request, and again after the 5 minute late wait, for each target compare three counts for that launch name:

1. **every new session** that appears on the target during the request's window, read from the host's `sessions.list`
   verb before and after (each entry carries the launch name in `Title` and the start time in `StartedAt`; `fleet.list`
   carries the name only, so it is not used for the time match), not only the sessions with the request's launch name:
   attribute all new sessions by manifest/request id/name, including other known real launches, not just planned bursts.
   An unattributable session is INCONCLUSIVE pending investigation, not automatically a double or clean credit;
2. the **started rows** in `launches list --json` for the same request;
3. **reconciled grant usage** (hourly, daily and live), retaining raw before/after readings and applying the adjustments below before any start-count equality.

Grant usage is rolling admissions, not starts (`GrantCounters.Count`/`Reconcile`). At immediate AND 5-minute checks, reconstruct each component from before/after read times, receiver-owned `AdmittedAt`, states and process-instance evidence; hourly/daily membership ends exactly at 1 hour/1 day.
Before ANY equality, normalize each read interval componentwise: raw delta + proven removals (expiry, reconciled live exits, refused/failed live releases, `NotLaunched` refunds) - this interval's other-request admissions - this request's proven non-start admissions. Count each membership change once; refused/failed may still spend hourly/daily usage. Never infer no start from pending/abandoned.
Compare the request's adjusted contribution with session/status evidence: one fresh success, zero new starts for refusals/repeats (retain the original status row). More than one session start for the SAME request is a double. Unproven adjustments, unexplained residuals, unreadable data or unattributed sessions are INCONCLUSIVE, never clean credit; proven adjustments alone are not failures.

## Pass bar

All bars below must hold; the runbook's **CANARY** fixes plan numbers before request 1, never in the receipt.

1. **N = 20 consecutive clean real Host launches** as defined above, then switch after their 5-minute checks. No hidden retries or excused failures; HA twins are waived, not counted as passed. **Monitor EVERY launch afterward; FIRST double/lost/HA fallback automatically restores HA and resets to ZERO, owned by SRE R6.** Other failures require immediate rollback/reset.

2. **Every real launch** gets immediate and **5-minute-late** tool-result, registry/session-list and canonical `find-nodes` checks, plus ALL-new-session/started-row/counter reads. Failed/unconfirmed then present within 5 minutes, or success without a session, is a lost launch, not a later credited success.
3. **0 double launches**: at most one session starts per request; its session/status evidence agrees with grant usage ONLY AFTER the independently proven adjustments above, never by equating raw usage deltas with starts.
4. **0 HA fallbacks is observable without disposable HA** from #1401 `launches-*.jsonl` ([ha-gate-counters.md](ha-gate-counters.md), #3813): correlate `legacy-ha` LAUNCH intents to Host-requested canary launches by request/operation, target and manifest, even on failed actions.
   Explicit-HA requests, HA-only modes/ends and expected post-rollback HA use are not canary fallbacks. Read both targets per request/window; verify continuity and relevant `audit_write_failed` diagnostics/pending failures.
   Unreadable/unattributable evidence is INCONCLUSIVE, never zero; corroborate route attribution with tool/result logs. Historical rows cannot reconstruct HA twins: that comparison is **NOT COVERED**/waived, not automatic INCONCLUSIVE; all retained checks stand.
5. **0 mismatches**: each Host outcome, `registered` value and refusal reason matches the table, not HA.
6. No token, key, credential or prompt text appears in any receipt, log or output the run keeps.
7. Every case can be recomputed from the raw per-request records SRE keeps (see "Witness and receipt"); the 15 minute launch status store is never relied on after the run.

## Witness and receipt

- **SRE R6 executes/keeps raw records off-repo; Quality Q12 attests; the builder never witnesses.** Plan numbers stay unchanged after request 1; the lead approves a gated Fleet flip PR citing the attested receipt and supplying monitoring/automatic rollback. These docs arm nothing.
- The receipt **copies the canary numbers unchanged** (N, live cap, late check, hosts and pairs) and attaches the
  plan, then records the **actual** count and denominator against each one. It also names the source and target build heads,
  the date, each case's result and the request ids. It carries no secret, token, private URL/path, machine name or prompt text.
- **Raw records and hashes.** SRE keeps every raw per-request record off the repository (command outputs, receipts,
  session lists, counter reads, host logs). The receipt gives an **authorized evidence locator** and a sha256 for each record. The launch
  status store keeps an outcome only 15 minutes, so each `launches status` and `launches list` output is copied at request
  time, not read later.
- **Failed and INCONCLUSIVE runs are kept** with the same records and are never overwritten; a repeat run is a new run.
- **The owner decides any deletion** of the records or the receipt (G12 E4 (e)); nothing here deletes them.

## Rollback

Rollback is **HA kept**: nothing on this gate deletes HA code (deletion needs E4 in the G12 inventory, design.md P7).

- **Launch default (REQUIRED/PENDING):** SRE R6 needs a one-setting selector and automatic HA rollback on the pass-bar failures for NEW wrapper launches before this canary; no implementation/deployment is claimed here.
  The existing per-call HA override below is real; a later revert PR or manual response is not automatic rollback.
- **Dispatcher: EXCLUDED.** Its native `session.launch` route has no HA calls to restore; this receipt cannot qualify it or promise dispatcher HA settings.
- **Per-call rollback:** any single call can pass `-Transport HA` explicitly and use the unchanged HA path at once.
- This gate also covers the G11 A wrapper, which depends on the same Host launch path.
- If a Host-path request is `unconfirmed`, rolling back does not resend it: it is resolved by `launches status` first.
## Person steps

Authority/controls remain person-only; no agent substitutes. The retired relay-drop reference is fake/test-suite only, never operational instructions for live work or any fleet VM.

- **Grant:** the person who owns the hosts' account issues the grant for the canary and confirms it on the host's
  own person surface (the app), after seeing its scope and caps. Nothing issues, widens or confirms it for them.
- **No induced events:** no credential revocation, kill-switch change, restart/reconnect or relay drop on live work or any fleet VM; induced cases are fake/test-suite only.
- **What they press** is recorded per host in the run plan (the control, the host, the time); Quality/SRE writes the exact
  control names there, and the receipt records each grant/cutover/rollback press with its time. No live induced event is authorized.

## Names, and ending the sessions the run starts

A canary needs 20 consecutive clean real Host launches and no HA-twin sessions, so names and the
live count are planned, not left to chance.

- **Names.** The historical canary plan used unique `SG Builder <n>` / `SG Worker <n>` labels.
  The current name gate (`FleetLaunchNames`) accepts generic 1-64 ASCII `A-Za-z0-9 _.+()-`
  with no surrounding whitespace (`FleetNames.IsValidName` plus the launch trim check), not a fixed SG list.
  Format and collision checks still apply; the run plan assigns every name before
  the first request. A name is **held while its session is live** and is reused only after that session has ended,
  because a live name collides (`name-gate`). Replays and same-id readbacks retain their original logical request's name.
- **Cap: 3 simultaneously live canary-launched sessions per target.** Wait for actual work to finish; never end working sessions for capacity.
- **Ending.** Each batch is ended by the same operator that ran it, by list (the names in the plan), through the existing
  end path, only after the actual work is finished and the owning lead permits it.
  Never a raw kill, and never anything outside the plan's list. After the run an **end-by-list** sweep ends whatever the
  plan's names still show live and finished, with owner agreement, and records each result.
- **Check.** Never end working, held, private or open-PR sessions for capacity; the receipt records unfinished work, the cap used,
  the batch sizes, and the sweep result, with the session lists hashed as raw records.

## Out of scope

The end path (G10, G11 B), the session-registry dual run (slice 11), the load proof, the HA-off rehearsal and the parity rows
belong to E3 and E4 in the G12 inventory, not here. So does the **windowed** HA-fallback count of E4 (f), which reads the audit log
over a longer window (ha-gate-counters.md). This run only reads the fallback counter for its own Host-path requests, as defined above.

## Doc status

New file. `fleet-grants.md` and `fleet-grants-cli.md` are unchanged: they own the cutover order and the
exit codes this document relies on.
