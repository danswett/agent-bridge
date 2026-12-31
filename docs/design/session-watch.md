# Host-native session watch (#4262)

Part of the fleet-tools-into-Slipgates work (#1232, #1238). Cites
[fleet-tools-to-host.md](https://github.com/danswett/slipgates-fleet/blob/main/docs/fleet-tools-to-host.md)
(rule 5: "anything on a timer is a candidate to be run by the host"; security section: closed refusal codes, role limits in the host) and
[fleet-tools-migration-plan.md](https://github.com/danswett/slipgates-fleet/blob/main/docs/fleet-tools-migration-plan.md)
(no HA fallback, one opt-in flag per tool, a cutover step, no tokens in moved tools).
**Status: S1 runs R1 and R4 (person only) in the host.** When `sessionWatch.enabled` and push are on, a 60-second loop notifies the person about prompts waiting at least 5 minutes and offers delivered sessions idle at least 30 minutes for ending, with the existing dedupe and episode caps. It reads the roster only and ends nothing. R2, R3, R5, owner-agent delivery, the owner record and the remaining persistence/cutover work below are not activated by S1.
With `sessionWatch.ownerRules` on (off by default, #6584), the same loop also raises R2 and R3 to the person, never to an agent, for sessions
whose exact process has an owner record.
Since #6579 the same pass also runs R5 (host CPU, an update left pending, unconfirmed replies) and adds its lines to the same digest, for the person only.

The later [session supervisor proposal](session-supervisor.md) places this
notification-only work alongside role lifecycle policies, with the dry-run
reaper first. It grants no automatic-end authority to this watch design.

## Summary in plain English

Today each coordinator runs its own 5-minute script that sweeps the roster and messages people. When nobody ran one, a lead sat 1 h 45 min
at a hidden prompt (#4241), builders idled 90-203 min, and about 150 finished sessions overloaded a VM (#4248). The host already knows the
signals. Each host watches its own sessions and tells the person (app and phone) and, when allowed, the agent that launched the session
(native relay `agent.send`). It never answers a prompt, never ends a session, and never touches Home Assistant.

## Placement

- One `SessionWatch` loop per host, a hand-rolled `PeriodicTimer` like `ProcessLoadSampler` (`Host.Core/Load/ProcessLoad.cs`). It reads
  `ISessionSource.Snapshot()`: `Status`, `StatusSince`, `Question`, `Activity.Response`. It subscribes to `Changed`; the timer (60 s) covers
  time passing. It judges a session only while `ISessionSource.Held` is false (discovery held means absence decides nothing).
- Each host watches only its own sessions. No component is tied to a machine (owner rule, 2026-11-09): any host runs the watch, state lives
  on the host that owns the sessions, no VM is named as a home, and when a node leaves the others keep watching theirs (see failure below).
- The decision is a pure `Evaluate(snapshot, now)` so it is tested without timers or a relay. Notice text carries durations, never
  timestamps, so clock skew between hosts does not matter.
- State comes from the roster (`Status`, `StatusSince`, `Question`), never from a transcript file's modification time. Just before
  sending, the host re-reads the session: same question id and still `Waiting` (R1), still `Idle` (R2), or the notice is dropped.
  After a host restart `StatusSince` restarts at the restore time; the ledger below keeps the first-seen time of an episode so a stall is
  not hidden for another N minutes.

## Who owns a session (durable owner record)

`RestoreLaunch.Launcher` is the agent CLI type, and `LaunchStatusLedger` keeps the launching principal only 15 min / 128 rows, so neither can
say who owns a session after 20 minutes. **New:** at launch the host writes one owner record from the AUTHENTICATED principal of the launch call
(the connection credential, never a message body, so a peer cannot forge it): `{session id, launcher DEVICE id and session id, launched-at, grant id}` (`AgentLiteSender` needs an exact device id).
The session id is known only at `SessionStarted`, so S1b plumbs the principal from `LaunchService.StartAsync` and writes the record at
`SessionStarted`. The file is MAC-protected with the device key like `LiteLaunchLog`, so a JSON edit cannot invent an owner, and a record is
removed 7 days after the session ends. A script or person launcher (the dispatcher, the app) leaves no agent owner: person only.
If the record is missing (hand-started session, older launch, unreadable file) the session has **no owner**: R2 and R3 do not fire for it,
and R1, R4 and R5 go to the person only. The watch never guesses an owner.
`OwnerRecordStore` supplies the bounded, device-key-MAC reader/writer and explicit
`Ended`/`Prune` retention operations. `LaunchServiceOptions.RecordOwner` receives the
authenticated principal and process-start time once registration identifies the session,
before `SessionStarted` listeners run. Phase 1 has no grant admission: the stored grant
id is nullable and is never inferred from request content. Resuming the same session
id replaces its previous agent owner, launch time and grant, clearing any previous
end time. A resume without an authenticated agent launcher (person, script or
host-internal restore/recovery) removes the previous owner record instead: the new
run never inherits old ownership or an old end time.
`Read` and `Ended` require the actual process-start timestamp from trusted discovery,
not a timestamp copied from the owner file. They accept only that exact incarnation,
so a failed clear/replacement cannot make a previous run authoritative, even after
reopening the store. A caller without that trusted timestamp has no owner to use.
The writer uses discovery's session-process start when available (including handoffs),
otherwise the starter's timestamp; reads never relax the equality check.
S1b does not wire the new store, end observations or pruning in `Program.cs`, replace the legacy
`LaunchOwnerLog`, or enable owner-directed notices. #6584 wires the store, its `Ended` and a start-up `Prune` behind
`sessionWatch.ownerRules`; off, nothing is recorded or read.
An observation without an owner record discards R3 tracking, even while the session is live. Restoring the record alone does not
re-arm R3: the watch must see the session live with an owner again. Any live observation ends its previous missing episode.

## The five rules

| # | Rule | Fires when | Goes to | Default |
|---|---|---|---|---|
| R1 | At a prompt | `Status == Waiting` (a `Question` is pending) for N min | person; owner agent if any | 5 min |
| R2 | Idle with work | `Status == Idle` for N min, session has an owner record, and it has NOT delivered (see below) | owner | 20 min |
| R3 | Missing | an owner record exists, the session is absent from the snapshot, `Held` is false, and no end source explains it (below) | owner | next pass |
| R4 | Finished and idle | the session has DELIVERED (see below), has no owner and was not launched by an agent (#10326: a fleet session between tasks is not finished; fleet membership comes from the always-on launch owner log, so this holds with `sessionWatch.ownerRules` off) and has been idle past the limit | person and owner (offer only) | 30 min |
| R5 | Host health | CPU over a limit, an update pending, or online-but-not-receiving | person | CPU 85% for 5 min; update pending 60 min |

`Attention` (for example a sign-in need) is not R1: it does not set `Waiting`, and it already has its own notice.
The watch never types into a session and never answers or approves a prompt (#1003 is the separate app path).

**R3 end sources.** A session that leaves the snapshot is explained, and not "missing", by a host end of that exact process (`StopService`
reports the pid and start of every session it ended, whoever asked: person, Home Assistant, `fleet end` or end-when-idle) or by the agent's
own clean exit (`ISessionEnds`, as the restore record reads it). An end of another incarnation of the same id explains nothing. An explained
end closes the owner record (`Ended`). A vanish with none of these is R3, to the person only until agent delivery exists; a kill outside the
host reads as R3. A session gone while discovery is held raises nothing.

### "Delivered": the signal that exists

The roster's `Finished` evidence has no producer today (`SessionTracker` sets `Finished = new()`, state Unknown), so the watch does NOT use it.
A session has **delivered** when `Status` goes from `Working` or `Waiting` to `Idle` with a non-empty MAIN agent response (never delegate text),
without `Error` or `SignInNeeded` attention. As in `PushNotifier`, a delegate wait preserves the main-turn baseline: resolving it counts only
if the main turn was running before the wait or its own answer changed. First seeing a delegate wait is not evidence that the main turn ran.
Delivery belongs to that `StatusSince` idle episode. A new idle episode between samples needs a changed main answer; until one arrives in
that episode, delivery is pending. Working or failed-turn attention clears delivery; removing attention alone does not restore it.
So R4 fires only for delivered sessions, and R2 only for sessions that never delivered (a launched builder that never started
or stalled). After a host restart the flag is unknown until the next transition, and while it is unknown NEITHER R2 nor R4 fires (a restart
must not alarm on 150 finished sessions). Test: a session with `Finished` Unknown and a delivered turn is R4, never R2. A later slice may add
a real `Finished` producer; nothing here depends on it.

### R4 is offer-only

The host never ends anything. For a finished-idle session: the **person** gets a notice that opens the app's existing stop path, which shows
its own confirm; the person confirms there. The **owner agent** is told (in the digest below) and ends the session itself with
`fleet end` under its own session credential and grant (`fleet-grants-cli.md`). The watch adds no new way to stop a session and spends
no agent's grant.

### R5

- CPU: `ProcessLoadSampler` (`CpuPercent`, `RunQueue`, `AvailableMemoryMiB`); limits mirror `docs/fleet-load-limits.json`.
- Pending update: `IHostUpdates` (`Host.Core/Updates`); one notice per pending version.
- Online but not receiving (#4248): no host-level signal exists today (only session-level `DeafSessionWatch`). **Default taken:** notify when
  the host's own delivery counters (`PushNotifier.NoteDeliveryFailure`, `ReplyService.Measured`) show 3 unconfirmed replies in 10 min (S5).
- Wiring (#6579): HostHealthNotices runs both decisions in the watch pass and returns person-only WatchRule.Host notices; the digest puts
  their text after the session part, and a queued digest keeps each only while its condition (cpu, update, receive) still held at the last pass, so a host that recovered while the relay was down sends no stale warning on reconnect. While the watch runs it is a sampling consumer, so samples stay at the 5 s cadence it needs (it treats one older than 30 s as unknown). The pending release comes from
  UpdateChecks: the pass starts `IHostUpdates.CheckAsync` every 30 min without waiting on it, one in flight, with no Home Assistant
  dependency; a failed check means unknown (never a notice), and stopping the host cancels it. The reply counts come from
  ReplyService.Measured only.

## Delivery

**Person:** `PushNotifier`, as ONE digest per machine per pass (the `Group` and `Failures` notices are the precedent): rule, count, the first
10 names or node ids, "and N more", one tag per machine so the next replaces it. 150 finished sessions send one push, not 150. S2 reuses an
existing `NoticeKind` in the `NeedsYou` notification class with watch text instead of a new wire enum (`Protocol/Push.cs`, a sensitive path);
S2 names the exact kind and class pair, and old clients need no change. The existing question notice (2 s) and 15 min reminder stay;
R1 adds the "waiting 5+ min" escalation and replaces neither. Person notices are on by default.
The R1/R4 outbox retains each session id, question id and `StatusSince`. Before each send (including reconnects, rate-limit waits and retries),
it re-reads discovery and rebuilds the digest with only the same, still-waiting prompt episodes or still-idle delivered episodes. An empty digest or held discovery is
dropped, even if subsequent watch passes were quiet. Error/sign-in attention or a pending question also withdraws a finished offer on every retry.
An observed failure invalidates its idle episode even after attention clears, including offers already retrying.
A finished or mixed digest opens its first still-current finished session through the existing session link, clearing search and Needs you
filters that hide it, with the existing Details > End session control and confirmation unchanged. Its link replaces subscription routing,
including Needs-you and sign-in flags. Prompt-only digests still open Needs you.
A passive digest (#10326: every notice finished or idle with work, and no host notice) is titled "N sessions finished/idle" without "(end them?)", and goes silent, class done, kind inished, urgency normal, on first send and on every rebuild. A digest with any prompt, missing or host notice keeps the Needs-you title, sound and high urgency.
A digest carries no session, so the app's stale-question cleanup on a roster update leaves it shown: it is no one session's question.
The separate "Session watch stopped" notice is not tied to a prompt.

**Owner agent:** `AgentLiteSender` needs a live session or script credential, and a receiver refuses a launcher it did not launch
(`notReplyTarget`). So there is **no new "host principal" kind** (that would change the signed envelope, a protocol and owner
decision, not taken here). **Default taken:** the watch sends under a person-issued script credential named `watch` (read+reply, `agent.send` only,
`script-credentials.md`). Until a person issues it in the app, agent delivery is off and the person alone is notified. The audit shows
`script:<machine>/watch`. The watch inherits the messaging switch, `RemoteEnabled` and the kill epoch: off, revoked or killed means no agent send.
S3 adds one in-process accessor in `AgentCredentials` (a sensitive file), limited to the name `watch`, because no accessor returns a script
record today. An expired or revoked credential falls back to the person with a one-time "watch credential expired" notice.
**Owner step, to be decided before S3 turns agent delivery on:** the owner presses Add in Settings > Script credentials once per machine, and
the credential expires after 30 days by default, so agent delivery lapses monthly unless it is renewed. That needs a recorded owner decision in
the fleet register (renewal or a longer life); this note records the need, not a decision.

**Person fallback:** a refusal (`notReplyTarget`, `off`), a launcher gone, or `busy` and `rate` still unresolved after the retries below
sends the notice to the person instead, saying why. No HA fallback, ever.

**Digest, caps and retry (storm control):** one message per owner per pass, listing session names or node ids and rule and duration, at most 10
lines then "and N more". The agent path is capped at 4 sends a minute per target (under `LiteDeliver.MaxPerMinute` 6; the receiver has no per-pair
rate refusal since #6402); `busy` and `rate` retry after 60 s, up to 3 times, then fall back to the person. A minimum gap of 2 minutes between digests to one owner keeps
the pair under 60 an hour (4 a minute alone would be 240); overflow goes to the person, never silent. Text uses the launch name or node id only,
never a hand-started session's title (it can come from prompt text).

## Deduplication

- Key `(rule, session id, episode start)`. One notice per episode, then the same key waits at least 30 min (the #4262 rule).
- A still-open episode repeats every 30 min, at most 3 notices, then ONE final "still stuck, no further reminders" notice with the total
  duration, and then silence until the state changes. A new prompt is a new episode.
- The ledger (episode start, last sent, count) is in memory plus a small file in the host data folder. If the file is unreadable the watch
  starts empty and sends once; a duplicate beats a missed stall.
- The person path is one digest per machine per pass, inside `PushOptions.MaxPerMinute` (20); the agent path has its own caps above.

## When the watch itself fails

A loop that throws is restarted once per hour; a second failure raises ONE person notice "session watch stopped" and the loop stays down until the
host restarts. The loop writes a last-pass time into host health, so the app shows a stale watch. The watch is host-local, so a dead or
wedged host (#4248) is seen by nobody on that host. **The coordinator scripts were the only off-host observer; they are not removed for that
case:** until a relay-side probe exists, each coordinator keeps one tiny check, "a machine in the relay roster is offline or has missing
sessions", and nothing else. If a node leaves, other nodes keep watching their own sessions; the leaving node's sessions are covered by that check. That check sees an offline machine but not "watch stopped on an online host":
S4 adds the last-pass time to the roster record if it can carry it; otherwise the one person notice is accepted as the only signal.

## What it replaces, and the cutover

Replaces the per-coordinator roster watcher scripts (template `watch-template.ps1`, kept on one machine only) and the disabled stall alarm
(slipgates-fleet #190, #197, #204, #744). **Departure from the fleet doc**, now an owner direction (Nov 23 about 18:00 PT, relayed by Chief S18 and
Engineering R10): `fleet-tools-to-host.md` lists `alarm/` as "Stays"; fleet PR #1306 moves that row to "Moves". Fleet-policy alarms
(budgets, PR stalls) stay in fleet.
**Cutover (no double wake-ups):** `sessionWatch.enabled` covers person notices (default on); `sessionWatch.agentDelivery` is a second flag, default
**off**. Scripts keep running until S3 evidence shows the digest reaching a launcher; then agent delivery is turned on per machine and that
machine's coordinator script is reduced to the offline check above, by a fleet change that Engineering owns. The scripts message coordinator
agents, not the phone, so host person notices do not double a ping; double agent alarms are avoided because agent delivery stays off until
the script is reduced. Making agent delivery default-on is a fleet-register decision for Engineering, not taken here.

## Tests first (each fails before the change)

Pure `Evaluate` tests as sentences: a prompt under 5 min raises nothing; at 5 min one notice, none again within 30 min; a new prompt is a new
notice; after the cap one final notice then silence; idle with an owner notifies the owner, idle with no owner raises nothing;
a delivered session with `Finished` Unknown is R4, never R2; unknown delivery after a restart fires neither; 150 finished sessions send ONE
person digest; S1b: a launcher named in a message body is ignored, an unreadable or edited owner file means no owner, a record is removed
after 7 days; a session gone while `Held` raises nothing, gone with no end record raises R3, ended on purpose does
not; a queue-line or stale state is re-checked and dropped; a disabled flag sends nothing; the watch never calls a reply or answer API; ledger
corrupt starts empty; a restart keeps the episode start. Delivery tests with fake `IPushSender` and `ILiteSender`: 50 stalls under one owner
send one digest within the cap; `busy`, `rate` and `notReplyTarget` fall back to the person; agent delivery off or kill epoch set sends none.
**Mutation list per slice** (each mutant must fail a test): S1 threshold off by one, dedupe key without episode start, owner guessed when
missing, `Finished` evidence used instead of delivered; S1b principal read from a body, file unsigned; S2 text includes a title, one push per
session; S3 cap raised, fallback removed, 2 min gap dropped; S4 end called by the host; S5 counter window changed.

## Slices (each 400 whole lines or fewer, target 250)

| Slice | Content |
|---|---|
| S1 | Pure `Evaluate`, ledger, dedupe, R1 and R2, settings and flag |
| S1b | Durable owner record plumbed from `LaunchService.StartAsync`, written at `SessionStarted`, MAC-protected, and its reader |
| S2 | One person digest per machine through `PushNotifier` (`NeedsYou` class) |
| S3a | `watch` credential accessor in `AgentCredentials`, expiry fallback |
| S3b | Agent digest over `agent.send`: caps, 2 min gap, retry, person fallback |
| S4 | R3 missing and R4 offer, loop failure notice and heartbeat |
| #6584 | R2 and R3 to the person behind `sessionWatch.ownerRules`: owner store wired, host-end and clean-exit end sources |
| S5 | R5 host health (#6579 wires it into the watch pass and the one digest) |

## Defaults taken, and the owner decision still needed

Defaults taken: thresholds above; offer-only R4; person notices on and agent delivery off; no new principal kind (a person-issued script
credential instead); owner record written by the host at `SessionStarted`; digests and caps; the `NeedsYou` notification class; coordinators
keep an offline check until a relay probe exists.

**Owner decision to record before S3 (plainly):** the `watch` credential needs a PERSON press of Add in Settings > Script credentials on EACH
machine, and it expires in 30 days by default. Until the owner (or the person at that machine) presses it, agent delivery stays off and only the
person is notified; after 30 days it lapses unless renewed. Whether to renew monthly or allow a longer life is the owner's call and goes in the
fleet register. Nothing in this note makes that decision, and no agent may press it.

## Not in this note

Answering prompts from the app (#1003); ending sessions by the host; a new principal kind; a relay-side host probe; fleet policy alarms.
