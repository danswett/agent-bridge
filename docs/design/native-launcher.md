# Native launcher: one reliable, fast launch path with no PowerShell

**Status: design only.** No code, setting, permission, grant or rollout changes with this note.
Answers the [Chief brief](https://github.com/danswett/agent-bridge/issues/3237#issuecomment-7399329326)
(owner direction relayed Dec 3, 2026, 18:45 PT) under the umbrella
[#5292](https://github.com/danswett/agent-bridge/issues/5292). It extends, and does not replace,
the [fleet grants CLI contract](fleet-grants-cli.md) ([#3237](https://github.com/danswett/agent-bridge/issues/3237)),
[fleet grants](fleet-grants.md) G5 to G12, the [launch queue keyed by request id](https://github.com/danswett/agent-bridge/issues/2743),
[display roles](https://github.com/danswett/agent-bridge/issues/4972) ([#5238](https://github.com/danswett/agent-bridge/pull/5238)),
the [session supervisor](session-supervisor.md) ([#4887](https://github.com/danswett/agent-bridge/issues/4887)),
[fast find](https://github.com/danswett/agent-bridge/issues/4801) and the
[ids-route, names-display decision](https://github.com/danswett/agent-bridge/issues/3607).

**Scope addition (owner plan, relayed by Chief S28 Dec 3, 2026, 20:04 PT).** One build removes both
PowerShell and HA from launch, lookup and send. This note therefore also folds in
[#2643](https://github.com/danswett/agent-bridge/issues/2643) (host-synced roster),
[#2644](https://github.com/danswett/agent-bridge/issues/2644) (complete list and live name resolver),
[#2645](https://github.com/danswett/agent-bridge/issues/2645) (lookup and reply without HA for the fleet scripts),
[#1404](https://github.com/danswett/agent-bridge/issues/1404) (agent launch scope and host enforcement) and
[#1448](https://github.com/danswett/agent-bridge/issues/1448) (fleet launch grant). Section 4.7 places each
one, and section 7 maps each to a slice. Slice caps and reader families follow the repositories'
own rules (section 7), not a blanket rule.

## 1. The goal in one paragraph

A lead or watcher session runs one native command, `agent-bridge-host fleet launch ... --wait`. It returns
only when the new session is on the roster with its node id and state, or with one named cause from a
fixed list. The host queues launches instead of refusing them for "busy", keeps the queue across a
host restart, refuses a second live session for the same claim key, and publishes the session's
display role from the first roster row. It can end the session when idle, but never while the session
awaits an answer. No PowerShell, Home Assistant (HA) slot, OneDrive claim file or shell that must
outlive its parent is in the path.

## 2. What fails today, and why

| Symptom | Cause in today's code |
|---|---|
| "Busy: another launch on this machine is still starting" | HA's single shared launch slot ([HaConnector.Launch.cs:364](../../src/AgentBridge.HomeAssistant/HaConnector.Launch.cs), 462). The fleet default transport is still HA (`launch-remote.ps1` `-Transport 'HA'`, line 8), with 5 retries 30 s apart |
| Native launches refused `busy` | The start turn is one at a time (`SemaphoreSlim starting`, [LaunchService.cs:222](../../src/AgentBridge.Host.Delivery/Launch/LaunchService.cs), 1222). `BusyReason()` refuses while a trust question is pending (up to 2 min) or discovery is held (lines 979, 1230). `fleet launch` reports that as `refused` |
| `fleet launch` exits 7 "uncertain" while the launch later succeeds | The CLI makes one pipe call with no timeout ([FleetLaunchCommands.cs:47](../../src/AgentBridge.Host/FleetLaunchCommands.cs)), so the channel's 15 s default applies ([LocalChannel.cs:82](../../src/AgentBridge.Local/LocalChannel.cs)). A launch behind another start turn, or a Copilot window that takes 20 s to show ready, outlives that wait. A sent-but-unanswered call is exit 7 (line 66) |
| `unconfirmed` outcomes | Following settles `unconfirmed` when the ready window is not seen in 20 s, a trust question appears, or nothing registers in 60 s ([host-launch.md](../host-launch.md), "In order, for every launch") |
| A host restart loses queued launches | `AgentPipeLaunch.Restore` settles every unfinished pipe request as `unconfirmed`, never launched later ([AgentPipeLaunch.cs:38](../../src/AgentBridge.Host/AgentPipeLaunch.cs)). Remote envelopes are refused for about 2.5 min after restart ([fleet-grants.md](fleet-grants.md), "Restart replay") |
| Launch helpers die mid-launch | `Start-ClaimedLaunch.ps1` runs `launch-remote.ps1` in a thread job and polls the ledger every 15 s for 8 min. `launch-readers2.ps1` must stay alive until every job ends ("children die with this process otherwise"). `-EndWhenIdle` blocks a shell for the session's lifetime |
| Duplicate builders and reviewers | Claims live in a 340 KB OneDrive `claims.json`, guarded by a `Global\` mutex that only works on one machine. A 15-minute "late registration" guess stands in for a real record. Release depends on matching refusal text. `launch-readers2.ps1` always passes `-Force`, so reviewer claims never refuse |
| Fleet counts read 0 | `PublicFleetStats` marks the whole metric unavailable when any `working` row lacks a known `displayRole` or a full id, or when the snapshot is truncated ([PublicFleetStats.cs:28-40](../../src/AgentBridge.Relay/PublicFleetStats.cs)); readers see no count. The host has the role: the grant input, provenance and publisher already carry it ([FleetGrantLaunch.cs:15](../../src/AgentBridge.Host/FleetGrantLaunch.cs), [LaunchProvenance.cs:73](../../src/AgentBridge.Host.Delivery/Launch/LaunchProvenance.cs)). But the publisher sends it only when the relay advertises the capability ([FleetPublisher.cs:64](../../src/AgentBridge.Host/Fleet/FleetPublisher.cs)), and relay ingress ([#5238](https://github.com/danswett/agent-bridge/pull/5238)) is open, blocked on 16 KiB record density |
| Reviewers ended while waiting for a lead's answer | `-EndWhenIdle` ends after 30 s of idle following observed work. It cannot see that the session sent its lead a question and awaits the reply. The supervisor's Waiting-on-question state covers only the session's own pending prompt ([session-supervisor.md](session-supervisor.md), state table) |
| `failed-unconfirmed: Launch ledger lock timed out; record saved to launched-sessions.pending` while the host had started the session (request `6cbb068b`, session `30007f5e`, reported to Chief S28 Dec 3) | The fleet keeps a second launch ledger in a local file with its own lock ([FleetLaunchLedger.psm1](https://github.com/danswett/slipgates-fleet/blob/main/tools/FleetLaunchLedger.psm1) line 22 times out; lines 72-73 write `.pending` and fail). `launch-remote.ps1` treats the ledger's lock, not the host, as the launch result (line 228). A lock timeout after a good start reports a failure and blocks a relaunch until someone reconciles it. Fix: the host's request record ([#2743](https://github.com/danswett/agent-bridge/issues/2743)) is the only ledger (section 4.1). No fleet file records launches |
| Name lookup and send still need HA | Slipgates `sessions find --name` refuses unless every online machine's registry is complete, and returns only names the host saw itself ([SessionsFindCommands.cs:59-73](../../src/AgentBridge.Host/SessionsFindCommands.cs)). `fleet.find` cannot return `found` for names until names are published and verified ([#2360](https://github.com/danswett/agent-bridge/issues/2360), [#2371](https://github.com/danswett/agent-bridge/issues/2371)). So `find-nodes.ps1` and `reply-session.ps1` fall back to `-Transport HA` for names (`Resolve-FleetSession -LegacyName`, [FleetMessenger.psm1](https://github.com/danswett/slipgates-fleet/blob/main/messenger/FleetMessenger.psm1) line 335) |
| Find and send are slow or fail during launches | `fleet.find` fetches the full registry per call (2 to 10 s). Held discovery makes sends return `sessionResolutionIncomplete` ([#4801](https://github.com/danswett/agent-bridge/issues/4801)) |

## 3. What exists, kept as is

- **Authority:** the person issues capped, audited, revocable grants (G1 to G4), and agents launch under them with an AP1 credential ([#720](https://github.com/danswett/agent-bridge/issues/720)). Remote launches and ends travel in a signed `FleetActionEnvelope v1` (G9, G10). Guard [#67](https://github.com/danswett/agent-bridge/issues/67) (host management from agent ancestry exits 4), the kill switch (`ILiteMode.On`) and the receiver order in [fleet-grants.md](fleet-grants.md) stay unchanged.
- **Request ids:** `LaunchRequestStore` binds a principal-scoped request id to one launch binding. It returns `Existing` for a repeat, `Conflict` for reuse with a different binding, and `Used` for an expired outcome. Ids are kept 30 days, up to 4096 entries; a full store refuses and never evicts (owner Nov 20, 10:23 PT).
- **Verbs:** `fleet launch|end|list|options`, `launches status|list`, `sessions find`, `send` and `sends` on `agent-bridge-host`, which is a native AOT executable. JSON receipt shapes, exit codes 0 to 7 and refusal codes are as in [fleet-grants-cli.md](fleet-grants-cli.md).
- **Process isolation:** a dedicated `conhost.exe -ForceNoHandoff` per session ([#5047](https://github.com/danswett/agent-bridge/issues/5047)), and a fresh isolated worktree per agent launch.
- **Policy stays in fleet:** names, briefs, effort floors and placement lists. Enforcement, caps, dedupe and claims become the host's ([fleet-tools-to-host.md](https://github.com/danswett/slipgates-fleet/blob/main/docs/fleet-tools-to-host.md), section 1).

## 4. Design

### 4.1 Durable host launch queue ([#2743](https://github.com/danswett/agent-bridge/issues/2743))

The `LaunchRequestStore` record becomes the queue. One record per principal-scoped request id moves through:

`queued -> starting -> following -> started | waiting-on-person | failed | refused`

- **Admission** is the receiver order in fleet-grants.md, unchanged: validate, then grant, then bind the request id under the transaction lock, then reserve caps, claim (4.4) and persist intent. A repeat of the same id and binding returns the existing record and launches nothing. Reuse with a different binding refuses `duplicate-id`.
- **Busy becomes a wait, not a refusal.** A held start turn, a pending trust question, held discovery or the per-repo isolated-worktree mutex keeps the record `queued`. Order is first in, first out per host. The CLI and `launches status` show `position` and `queuedSince`.
- **Bounded:** at most 32 queued records per host (proposed). Beyond that, refuse `queue-full`. A record still queued at its queue deadline settles `failed` with cause `queue-timeout`. The proposed deadline is 10 minutes, and the caller may set less.
- **Recheck at the slot:** when a record reaches the start turn, the host runs `Still()` again (credential live, grant, policy, kill switch) before starting anything. A failed recheck settles `refused` with that code, for example `kill-switch` or `grant-revoked`. Turning on the kill switch settles every queued record `refused kill-switch` and starts nothing.
- **Pending intent (new, protected, versioned).** Today's record keeps only a text hash, timestamps and the outcome. Readable outcomes expire after 15 minutes ([LaunchRequestStore.cs:14-35](../../src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs)), so it cannot resume a launch. Each queued record gains an intent entry in the host's protected profile folder (owner-only ACL, like the store itself). The entry holds the full launch binding, the prompt text, principal, grant id and generation, claim key, `endWhenIdle`, display role, queue deadline and following deadline. The prompt and the binding are deleted when the record reaches `starting`, and the rest at the terminal state. A damaged intent file is kept as found and refuses new launches, like the store today.
- **Retained results.** A terminal outcome stays readable for 24 hours (proposed, bounded by the existing 1024 records), not 15 minutes. After that the id is still used and answers `requestUsed`, as today.
- **Restart:** a record that never reached `starting` is re-queued in its original order, subject to the same recheck and its original deadline. Its hourly charge and live reservation are restored before any new admission (4.7). A record that reached `starting` or `following` is settled `failed restarted` and never relaunched, as today ([LaunchRequestStore.cs:70](../../src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs)). Its process may still exist, so its claim is kept (4.4). A local caller whose session has ended fails the recheck with `caller-ended`. This changes today's "never launched later" rule, so it needs an owner decision (Q1).
- **The queue is on the target host only.** An offline target still refuses with the local exit codes. The source never queues a remote launch and never falls back to HA ([fleet-grants.md](fleet-grants.md), G9 limits).
- **No polling inside the host:** the queue is driven by start-turn release and lifecycle events, not timers, apart from the deadline check.

### 4.2 Native verbs callable from any agent session

All verbs live on `agent-bridge-host`. An agent session calls them with its AP1 credential. Remote machines are reached only through the signed relay path; the CLI never opens a connection to another machine.

| Verb | Change |
|---|---|
| `fleet launch` | Adds `--prompt-file <path\|->`, `--claim <key>`, `--end-when-idle` and `--wait [<seconds>]`, plus the same fields in `--json`. `--target auto\|<node id>` is the placement; there is no new placement engine. `--display-role` is required when `--claim` is given |
| `launches status --request <uuid>` | Adds `--wait [<seconds>]`, which attaches to the same record. It works after the launching CLI, its shell or its parent session dies |
| `sessions find` | Live rows only, with no HA in the path (4.7). `--session-id` returns at most one row. `--name` is an exact match over every live session on every signed-roster machine and returns `found` (one), `notFound`, or `ambiguous` with `candidates[]` of `{sessionId, node, machine, state, displayRole}`. A name never routes, and there is no substring match ([#3607](https://github.com/danswett/agent-bridge/issues/3607)). Served from the registry stream cache ([#4801](https://github.com/danswett/agent-bridge/issues/4801)), not one full registry fetch per call |
| `send` | Ids only, as today, over the signed `agent.send` path with no HA. Returns `acknowledged` (delivered), `queued` (do not resend), `refused` with a fixed code ([#2645](https://github.com/danswett/agent-bridge/issues/2645)), or `unconfirmed` when the request was sent and the answer was lost. `unconfirmed` keeps today's "do not resend" rule ([SendCommands.cs:110-113](../../src/AgentBridge.Host/SendCommands.cs)); it is never reported as `refused` or `queued`. Adds `--expects-reply`, which returns a `correlation`, and `--reply-to <correlation>` (4.6) |
| `fleet end` | Unchanged, except that a launch made with `--end-when-idle` needs no caller to stay alive (4.6) |

The CLI reads `--prompt-file` itself, in the caller's process with the caller's own file access, and sends the text. The host never opens a caller-named path, which avoids a confused deputy and works the same remotely. The limit stays 16 KiB of UTF-8; anything larger refuses `bad-argument`.

`--wait` replaces the single 15 s call. The CLI sends the launch, gets an admission receipt (`queued` with position) within the normal timeout, then calls a new pipe op `launch.watch {request, deadline}`. That op holds one request open until the record is terminal or the deadline passes. There is no client-side polling loop. The pipe timeout is set from the deadline plus a margin. The proposed default deadline is 10 minutes, and 30 minutes when a trust question appears, matching today's following window.

**Remote continuation (new protocol).** Today a remote launch is one relay request with a 30 s answer window, after which the channel closes ([AgentLiteSender.cs:190-196](../../src/AgentBridge.Host/Lite/AgentLiteSender.cs)). An admission receipt therefore cannot later become a terminal one. The design adds:
- On the source host, a durable binding `request id -> target device, grant, subject`, written before the envelope is sent.
- On the target, a peer op `fleet.launch.status {request, waitSeconds <= 25}`, served only to the same-account, own-peer-trusted device that admitted the request, for the same subject. It answers from the target's record, so each answer is a short request with no open-ended channel.
- The source's `launch.watch` repeats that op until a terminal answer or its deadline. It reconnects after relay or host restarts and verifies that each answer names the bound request, target and subject. This is a bounded long-wait loop inside the host for one launch, not caller polling.

A target restart answers from its durable record. A source restart reloads its bindings and resumes watching.

### 4.3 A confirmed result or a named cause

With `--wait`, the CLI returns one of the following:

| Outcome | Meaning | Exit |
|---|---|---|
| `started` | The session's roster row is published with `node`, `state` and `sessionId`. For a remote launch, the target's signed receipt carries those fields | 0 |
| `waiting-on-person` | The process is up but a trust or permission question is pending. Includes `sessionId` and `node` when known. Agents never answer it | 8 (new) |
| `refused` | Nothing started. The code is from the existing list plus new `queue-full`, `claim-held` and `caller-ended` | 4, 5 or 6 as today |
| `failed` | Something started and did not become a session: `process-exited`, `not-ready-in-time`, `not-registered-in-time`, `abort-unverified` or `restarted`; or the record never started: `queue-timeout` | 9 (new) |
| `pending` | Not terminal yet, or the answer was lost in transport; see below | 7 |

`unconfirmed` is no longer a host outcome. A launched process that never shows ready, or never registers, by the following deadline is aborted by the host that started it. The abort happens only when no question is pending and before any turn has run. The record then settles `failed not-registered-in-time`, so no orphan can appear later and duplicate a claim. This needs a new **startup-abort adapter**: the grant stopper cannot do it, because it needs a committed target that still resolves through discovery ([FleetStopCommands.cs:181-188](../../src/AgentBridge.Host/FleetStopCommands.cs)). The adapter stops only the process tree the launch record started, identified by PID and start time from provenance, and verifies that it has exited. When it cannot verify the exit, the record settles `failed abort-unverified` and keeps its claim and capacity. This is an end action, so it needs Q2.

**Exit 7 (`pending`) is not a final answer, and never permission to relaunch.** It covers two cases: the wait deadline passed with the record still `queued`, `starting` or `following`, in which case the receipt names that state; and the transport was lost after the request was sent. In both cases the work stays where it is. To get the outcome, run `launches status --request <same id> --wait`, which is answerable while the result is retained (4.1). The "never retry with a fresh request id" rule in fleet-grants-cli.md is unchanged.

### 4.4 Claims on the host, not in a shared file

A claim key is an opaque caller string up to 200 characters with the fleet grammar `<repo>#<n>|<kind>[|<head8>|<family>]`. Examples are `agent-bridge#5073|builder` and `agent-bridge#4567|reviewer|923ad868|gpt`. The host does not interpret it. It is a refusal rule, never authority.

- **One live session per key.** The host keeps a durable claim index in its own state folder. At admission it binds `key -> request id`, and at `started` it binds `key -> sessionId`. A second claimed launch refuses `claim-held` with the holder's `sessionId`, `node`, `machine`, `state` and `since`.
- **Release** happens only when no session can exist:
  - the record was `refused`, or failed with `queue-timeout` before `starting`;
  - a startup abort verified the process exited;
  - the holder is verified Ended through the lifecycle path.

  `restarted`, `abort-unverified` and an offline or unknown holder all keep the claim, because unknown means keep ([session-supervisor.md](session-supervisor.md)). There is no `-Force`. To take over a claim, end the holder with `fleet end`, which releases it once the end is verified.
- **Visible on the roster:** a `claim` field on the session row, behind a relay capability like `displayRole`.
- **Account-wide uniqueness needs an atomic reservation.** A roster cross-check cannot prove uniqueness: two source hosts can both pass it within one refresh. A claimed launch therefore first takes an account-scoped relay reservation with compare-and-set on the key, the "protected account-scoped launch reservations" slot in [session-supervisor.md](session-supervisor.md). The reservation:
  - is bound to the request id and then the session id;
  - is renewed by the holder's host while the session lives;
  - is released only by the release rules above.

  An expired renewal from an offline host marks the holder unknown and keeps the claim. A relay that does not support reservations refuses claimed launches with `unavailable`.
- **Interim mode (only with owner approval, Q3).** Admission on the source host alone, which is atomic for every claimed launch made from one machine (today, the Chief watcher), plus a roster cross-check. The cross-source race is a stated limitation, not hidden.

### 4.5 Display role from the first roster row ([#4972](https://github.com/danswett/agent-bridge/issues/4972))

The host already carries `displayRole` from the grant input through provenance to the publisher. What remains:
1. Relay ingress and density ([#5238](https://github.com/danswett/agent-bridge/pull/5238)), which is the existing work.
2. The fleet callers pass `--display-role` on every launch.
3. `--claim` requires it.

Acceptance: a `builder` launch shows `displayRole: builder` on its first published row, and the public counts are non-zero while it works.

### 4.6 End when idle, but not while awaiting an answer

`--end-when-idle` records a per-launch policy on the launch record, held by the host and not by a shell. It is refused for `lead`. The host's supervisor ends the session at its first fresh Idle after observed Working, plus the existing 30 s grace, only when:

- the session is not Waiting-on-question (its own pending question or trust prompt);
- it has no **outstanding expected reply**. A send from this session with `--expects-reply` records a durable marker on the session's own host: `correlation -> sender sessionId, incarnation, addressee sessionId`. Only a send from that addressee to that sender incarnation with `--reply-to <correlation>` can clear it. Being sent or `queued` is not enough. The marker clears only once the reply is delivered into the session and the session is then observed Working: attributable consumption, which survives held queues and restarts ([BusyQueueWatcher.cs:24-36](../../src/AgentBridge.Host/Lite/BusyQueueWatcher.cs)). A person's stop also clears it. While a marker is outstanding, the session is not idle for this policy;
- every existing end gate passes: provenance, workspace, dirty work, and recheck of activity.

An outstanding reply older than 24 hours (proposed) is surfaced once to the launching lead and still not ended. Unknown evidence means keep.

This reuses the supervisor's one-shot and reviewer completion policy and adds no second reaper. The supervisor's effect adapter does not exist yet: S3b is dry-run only ([SessionReaperService.cs:83-87](../../src/AgentBridge.Host/Reaping/SessionReaperService.cs)). End-when-idle therefore waits for that adapter, which is separately reviewed under [#4887](https://github.com/danswett/agent-bridge/issues/4887) and not part of this plan. Whether the launch grant authorizes this end is Q4.

### 4.7 Lookup, send and launch permissions without HA (scope addition)

The goal is one build after which launch, lookup and send each have a native path with no PowerShell
and no HA. The parts below already have issues; this note fixes how they fit the launcher.

- **One live roster across hosts ([#2643](https://github.com/danswett/agent-bridge/issues/2643), slice A2).**
  Every host publishes its live sessions through the relay. Only peers on the signed device roster are
  accepted. A silent host is marked stale, then dropped. Machines join and leave with no names in
  source (owner Nov 17, 13:34 PT). It builds on A1 [#2642](https://github.com/danswett/agent-bridge/issues/2642),
  which is closed. Today `sessions find --name` sees only rows its own host collected, and refuses
  whenever an online registry is incomplete ([SessionsFindCommands.cs:59-62](../../src/AgentBridge.Host/SessionsFindCommands.cs)).
- **Complete list and a live name resolver ([#2644](https://github.com/danswett/agent-bridge/issues/2644), slice B).**
  `fleet.list` includes every live session and marks unnamed ones instead of omitting them. An exact name
  resolves to one node, or to an `ambiguous` error with candidates. An unsigned match is never promoted.
  This is exactly the `sessions find --name` contract in 4.2. The resolver returns ids; a name still never
  routes ([#3607](https://github.com/danswett/agent-bridge/issues/3607)), so callers then send or end by id.
  It depends on publishing names ([#2360](https://github.com/danswett/agent-bridge/issues/2360)) and on
  signed, ordered reads ([#2371](https://github.com/danswett/agent-bridge/issues/2371)), both open, and on the
  creation-order fixture contract ([#2936](https://github.com/danswett/agent-bridge/issues/2936)).
- **Fleet scripts off HA ([#2645](https://github.com/danswett/agent-bridge/issues/2645), slice C).**
  `find-nodes.ps1` prints `sessions find` results and `reply-session.ps1` calls `send`, with no `-Transport HA` path
  and no `-LegacyName` fallback. A run with HA blocked proves it. This also closes the HA-off name
  check ([#1754](https://github.com/danswett/agent-bridge/issues/1754)) for the names the fleet uses. #2645
  names signed `agent.send` (L3, L5, L6 and L5b) as its delivery path; Engineering confirms their state
  when filing the slice.
- **Agent launch scope and host enforcement ([#1404](https://github.com/danswett/agent-bridge/issues/1404)).**
  Its cut slices ([#2772](https://github.com/danswett/agent-bridge/issues/2772) to
  [#2775](https://github.com/danswett/agent-bridge/issues/2775)) are closed: unsafe shapes and prompts over
  16 KiB are refused, caller scope and the approved workspace are checked, the gate is wired into
  `LocalApi`, and the agent-started live cap and idle end are enforced ([AgentLaunchGate.cs](../../src/AgentBridge.Host/AgentLaunchGate.cs),
  [AgentLimits.cs](../../src/AgentBridge.Host/AgentLimits.cs)). The queue must not open a gap around these
  checks. They run at admission exactly as today, and the hourly caps are charged there.
  The live-session cap and the grant are checked again at the start slot (4.1 recheck), because a queued
  record may wait minutes. A live-cap refusal at admission stays a refusal with its retry hint; it is a cap,
  not "busy". Today hourly charges and live reservations are held only in memory ([AgentLimits.cs:12-28, 107-109](../../src/AgentBridge.Host/AgentLimits.cs)).
  The queue makes them durable and keyed by request id, stored with the pending intent: an admitted record
  carries its hourly charge and its live reservation. On restart the host restores the charges and
  reservations of every queued or unresolved record, and the live set of running sessions from provenance,
  before it admits anything new. The slot recheck counts the record's own reservation once and never
  charges it twice. A record settled `refused` or `failed` before `starting` releases its live reservation;
  its hourly charge stays, as today. What remains of #1404 is proof that the native path
  enforces it with HA blocked; no new slice is needed.
- **Fleet launch grant ([#1448](https://github.com/danswett/agent-bridge/issues/1448)).** Two admission
  routes exist on main:
  - the script credential's `launch:fleet` ([#2769](https://github.com/danswett/agent-bridge/issues/2769), closed; [LocalApi.cs:36](../../src/AgentBridge.Host/LocalApi.cs));
  - the person-issued, capped, audited grant (Cut H, [#3052](https://github.com/danswett/agent-bridge/issues/3052);
    G-series in [fleet-grants.md](fleet-grants.md); [FleetGrantLaunch.cs](../../src/AgentBridge.Host/FleetGrantLaunch.cs)).

  Both enter the same queue, recheck and claim rules; neither gains authority from them. Disk-low refusal
  and the idle-end exemption for fleet workers are done ([#2771](https://github.com/danswett/agent-bridge/issues/2771)).
  The fleet cap of 8 an hour and 6 live workers as owner-run settings ([#2770](https://github.com/danswett/agent-bridge/issues/2770))
  is still open. It becomes slice S14 (section 7), charged at admission like the agent caps above.

After this build, HA has no role in launch, lookup or send. The HA connector is removed later with HA
retirement ([#1396](https://github.com/danswett/agent-bridge/issues/1396)), not here.

### 4.8 Migration and retirement

Every step below is gated on Quality/SRE Host-transport evidence, as in the cutover order in [fleet-grants.md](fleet-grants.md), never on this doc alone.

0. **Default to Host.** In a separate small fleet PR, `launch-remote.ps1 -Transport` defaults to `Host` instead of `HA`, and the fleet dispatcher's FleetLaunch stops its HA calls (cutover steps 1 and 2). HA remains selectable only until step 3 below.
1. **Thin wrappers (G11 A and B, updated).** `launch-remote.ps1 -Transport Host` calls `fleet launch --wait` and passes JSON through. It writes no ledger, takes no ledger lock and never writes `launched-sessions.pending`; the host record is the result, and `launches status --request <id> --wait` is the only reconcile step. `Start-ClaimedLaunch.ps1` becomes one `fleet launch --claim ... --display-role ... --end-when-idle --wait` call, with no thread job, ledger poll, mutex or `claims.json` write. `launch-readers2.ps1` launches each reader with one call and stops passing `-Force`. `find-nodes.ps1` and `reply-session.ps1` print `sessions find` and `send` results with no HA fallback (4.7).
2. **Callers call the CLI directly.** The wrappers print a one-line notice and keep working.
3. **Retire (G12).** Delete the wrappers, `FleetLaunchLedger.psm1`, `launched-sessions.pending`, `claims.json` and the HA transport choice. The HA launch connector goes unused and is removed with HA retirement, not in this work.

## 5. Security and authority

- No new authority. Every launch still needs a person-issued grant and a live AP1 credential, and every remote launch a verified envelope. Queuing, claims, display role and `--wait` add no permission.
- No agent answers a trust, permission or `ask_user` question. A pending one is reported as `waiting-on-person` or keeps the session alive.
- The kill switch is checked at admission and again at the start slot. It refuses queued work and is never bypassed.
- Guard #67 is unchanged: host management verbs from agent ancestry exit 4.
- The CLI reads prompt files with the caller's own access. The host opens no caller-named path.
- Lookup across hosts accepts only peers on the signed device roster; an unsigned or unverified match is never promoted, and a name resolves to ids, never to a route ([#2643](https://github.com/danswett/agent-bridge/issues/2643), [#2644](https://github.com/danswett/agent-bridge/issues/2644), [#3607](https://github.com/danswett/agent-bridge/issues/3607)).
- The fleet launch cap and live-worker cap ([#2770](https://github.com/danswett/agent-bridge/issues/2770)) are set only by a person at the machine. The queue charges caps at admission and rechecks them at the slot, so waiting never lets a launch past a cap.
- Claim keys, display roles and correlation ids are labels. They may refuse or delay; they never grant, route or end anything by themselves.
- Nothing here logs prompts, tokens or credentials. Receipts carry ids, states and fixed codes only.

## 6. Non-goals

Role ids, holders and succession (paused, [#3334](https://github.com/danswett/agent-bridge/issues/3334)); PR or CI watching, receipts, arming or merging; a placement optimizer beyond `--target auto`; automatic retry with a new request id; answering questions; HA connector changes other than disuse; new credentials or host setup.

## 7. Slice plan

**Caps come from the repositories, and the repository wins** (Chief S28 correction, Dec 3, 18:50 PT):
- agent-bridge: a slice whose diff touches any `sensitive_paths` entry in
  [quality/merge-rule.yml](../../quality/merge-rule.yml) is at most 400 whole lines with two reader families.
  Every other slice may be up to 800 whole lines with one gpt-6.1-sol reader, and is not split below 800
  ([pipeline-rules.md](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md), size-cap row, trial Nov 30 to Dec 8).
- slipgates-fleet: its own [quality/merge-rule.yml](https://github.com/danswett/slipgates-fleet/blob/main/quality/merge-rule.yml)
  lists `**`, so every fleet slice is sensitive: at most 400 whole lines, two families.

The "Class" column is a forecast from the files each slice is expected to touch. The merge rule applied to the
actual diff decides. Sensitive surface (Protocol, Local, Relay, Transport, `Host.Delivery`, `LocalApi.cs`,
`Program.cs`, `HostSettings.cs`, `HostConfigFile.cs`, and names matching `**roster**`, `**lifecycle**` or
`**permission**`) is kept in small slices. Non-sensitive CLI and store work (`src/AgentBridge.Host` command files,
`src/AgentBridge.Host.Core/Launch`) is grouped into one larger slice wherever the dependencies allow.
Tests come first in every slice. Engineering files the slices as sub-issues of [#5292](https://github.com/danswett/agent-bridge/issues/5292). Slices
that already have an issue keep it. The order is the dependency order.

**agent-bridge: launch**

| # | Slice | Class | Issues | Depends on | Acceptance tests |
|---|---|---|---|---|---|
| S1 | `launch.watch` pipe op and new launch request fields (`claim`, `endWhenIdle`, `displayRole`, deadlines); `LocalApi` wiring; deadline-derived timeout in the local channel | Sensitive: Protocol, `LocalApi.cs`, `AgentBridge.Local` | #2743 | none | An op held open for 40 s returns the terminal record, not a 15 s timeout. An unknown field refuses. A watch for another principal's request gets nothing |
| C1 | Request store pending intent and 24-hour retention; CLI `--wait`, `--prompt-file`, `--claim`, `--end-when-idle`, `--display-role`, `launches status --wait`, `pending` (exit 7), exits 8 and 9 | Ordinary, up to 800: `Host.Core/Launch`, Host CLI files | #2743 | S1 | Intent round-trips; a damaged file is kept as found and refuses. The prompt is gone after `starting`. A 23-hour-old result is readable; a 25-hour-old one gives `requestUsed`. A 16 KiB file is sent; 16 KiB + 1 refuses `bad-argument`; `-` reads stdin; the host gets text, never a path. A claim without a display role refuses. A CLI killed mid-wait, then `launches status --wait`, gets the same receipt |
| S2 | Busy becomes queued: start turn, trust question, held discovery and worktree mutex wait first in, first out; `position`; `queue-full`; `queue-timeout` | Sensitive: `Host.Delivery` | #2743, #1404 | C1 | Three concurrent launches all start in order, none refused `busy`. A trust question holds the second until cleared. A full queue refuses `queue-full`. The deadline gives `failed queue-timeout` and no process. #1404 checks (scope, workspace, shape, 16 KiB, hourly caps) still refuse at admission on the queued path |
| S3 | Recheck at the slot (grant, credential, policy, live cap); kill switch settles queued records | Sensitive: `Host.Delivery` | #2743, #1404 | S2 | A grant revoked while queued gives `refused grant-revoked`. Kill switch on gives every queued record `refused kill-switch` and zero processes. A live cap reached while queued refuses `live-limit` at the slot |
| S4 | Restart resume of never-started records; in-flight records settle `restarted`; durable request-keyed hourly charges and live reservations restored before new admission (after Q1) | Sensitive if it wires `Program.cs`; otherwise ordinary | #2743 | S3 | Restart with two queued and one `following` record: the two re-queue and start in order, the third is `failed restarted` and never relaunched. An ended caller gives `caller-ended`. With two queued records, restart, then fresh admissions: hourly and live counts include the queued records, no cap is exceeded, and no record is charged twice |
| S5 | Startup-abort adapter: stop only the process tree the record started (PID and start time) and verify its exit (after Q2) | Sensitive: placed under `Host.Delivery/Launch`, because it ends processes | — | C1 | Aborts its own unregistered launch and verifies the exit. Refuses a reused PID. Never touches a process with a pending question or after a turn has run. An unverifiable exit is reported, never assumed |
| S6 | Confirmed local outcomes: `started` needs the published row; `waiting-on-person`; `failed` causes via S5; no `unconfirmed` | Sensitive: `Host.Delivery` | #2743 | S2, S5 | No `unconfirmed` is emitted. Never-ready gives `failed not-ready-in-time` and the process is gone. A trust question gives `waiting-on-person` and the process is kept. An unverifiable abort gives `abort-unverified` |
| S7 | Remote continuation: source binding, target `fleet.launch.status` peer op, verified answers, reconnect. Split at the peer-op boundary if it exceeds 400 | Sensitive: Protocol, Transport | #2743 | S4, S6 | A remote launch returns the target's node and state after 90 s. A source or target restart still reaches the same outcome. Another device or subject gets nothing. A forged or mismatched answer is rejected |
| S8 | Relay claim reservation: compare-and-set, renew, release; capability advert | Sensitive: Relay | — | [#5238](https://github.com/danswett/agent-bridge/pull/5238) density | Two simultaneous reservations from different devices for one key: exactly one wins. A non-holder's renewal is refused. An expired holder stays unknown and is not released |
| S9 | Host claim admission via S8; `claim-held` with holder; release rules; `claim` on the roster row | Sensitive: `Host.Delivery`, `LocalApi.cs` | — | S6, S8 | A second claimed launch from another machine is refused with the holder's ids. `refused` releases the claim; `restarted`, `abort-unverified` and an offline holder keep it. An old relay refuses claimed launches `unavailable` |
| S14 | Fleet cap of 8 an hour and 6 live workers as owner-run settings, charged at admission and rechecked at the slot | Sensitive: `HostSettings.cs`, `HostConfigFile.cs` | [#2770](https://github.com/danswett/agent-bridge/issues/2770) (closes #1448) | S3 | A ninth fleet launch in an hour refuses with a retry hint. A seventh live worker refuses `live-limit`. Only a person at the machine changes the values. Both admission routes in 4.7 are counted |

**agent-bridge: lookup and send without HA**

| # | Slice | Class | Issues | Depends on | Acceptance tests |
|---|---|---|---|---|---|
| S10 | Host-synced live roster across hosts, as filed | Sensitive: Relay, roster | [#2643](https://github.com/danswett/agent-bridge/issues/2643) | #2642 (closed) | As in #2643: peer rows appear; an unsigned peer is ignored; a silent host goes stale, then is dropped; join and leave need no config; a sequence gap triggers a snapshot; no machine names in source |
| S11 | Complete `fleet.list` with an unnamed marker, and the live name resolver, as filed | Sensitive: Protocol, Relay | [#2644](https://github.com/danswett/agent-bridge/issues/2644) | S10, [#2360](https://github.com/danswett/agent-bridge/issues/2360), [#2371](https://github.com/danswett/agent-bridge/issues/2371), [#2936](https://github.com/danswett/agent-bridge/issues/2936) | As in #2644: every live session listed; exact name gives one node or `ambiguous` with candidates; an unsigned match is never promoted |
| C2 | `sessions find --name` over S10 and S11 from the registry cache, with no "complete registry" refusal for a complete synced roster; `send` reports `acknowledged`, `queued`, `refused` or `unconfirmed` (sent, answer lost; do not resend) | Ordinary, up to 800: `SessionsFindCommands.cs`, `SendCommands.cs`, `FleetListCommands.cs` | #2644, #2645, [#4801](https://github.com/danswett/agent-bridge/issues/4801) | S11, #4801 | Two live rows with one name give `ambiguous` with both ids. A substring gives `notFound`. A name on another machine is found with HA blocked. Answered without a full registry fetch. A send outcome is one of the four words, never inferred. A connection dropped after the request is sent gives `unconfirmed` and the wrapper does not resend |
| S12 | `send --expects-reply` and `--reply-to`; durable reply marker bound to sender incarnation and addressee, cleared on attributable consumption | Sensitive: delivery hook in `Host.Delivery` | — | none | The marker survives a queued reply, a held queue and a restart, and clears only after delivery plus observed Working. A reply from another session, or to an older incarnation, does not clear it |
| S13 | End-when-idle policy honouring questions and markers (after Q4) | Sensitive: lifecycle | — | S6, S12, the supervisor effect adapter under [#4887](https://github.com/danswett/agent-bridge/issues/4887) | Idle with an outstanding marker is kept. After the reply is consumed and the session is idle again, it is ended through the lifecycle path. A pending question is kept. `lead` is refused at launch |

**slipgates-fleet (every slice sensitive: 400, two families)**

| # | Slice | Issues | Depends on | Acceptance tests |
|---|---|---|---|---|
| F1 | Default `-Transport Host`; dispatcher off HA (cutover steps 1 and 2). Closes the HA-blocked launch proof for #1404 and #1448 | [fleet #904](https://github.com/danswett/slipgates-fleet/issues/904), [fleet #905](https://github.com/danswett/slipgates-fleet/issues/905); [#1404](https://github.com/danswett/agent-bridge/issues/1404), [#1448](https://github.com/danswett/agent-bridge/issues/1448) | S7, S14 and Quality/SRE Host evidence | A call with no `-Transport` uses Host. No HA press is made. With HA blocked, a permitted launch starts and an over-cap one refuses |
| F2 | `find-nodes.ps1` and `reply-session.ps1` on `sessions find` and `send`; no `-Transport HA` and no `-LegacyName` path; HA-blocked proof mode | [#2645](https://github.com/danswett/agent-bridge/issues/2645), [#1754](https://github.com/danswett/agent-bridge/issues/1754) | C2 | With HA blocked, every fleet role name resolves on all four machines, and a reply reports `acknowledged`, `queued`, `refused` or `unconfirmed`, never resending after `unconfirmed`. An ambiguous name sends nothing |
| F3 | `launch-remote.ps1` passes CLI JSON through with no ledger file or lock; `Start-ClaimedLaunch` and `launch-readers2` become single calls with no `-Force` | — | S9, S13, F1 | No thread job, ledger lock or poll, `.pending` write, mutex or `claims.json` write remains. A host that started the session never yields a `failed-unconfirmed` from the wrapper. Wrapper output is the CLI JSON |
| F4 | Retire the wrappers, `FleetLaunchLedger.psm1`, `launched-sessions.pending`, `claims.json` and the HA transport choice (G12) | — | F2, F3 and one week of clean use | No caller references the removed files. Launch, lookup and send receive nothing over HA |

The display role (4.5) is C1 plus [#5238](https://github.com/danswett/agent-bridge/pull/5238). If the owner approves the interim claim mode (Q3), S9 may first ship against a source-host index with a roster cross-check, and S8 follows. S5 and the supervisor effect adapter end processes, so each stays its own small sensitive slice and is not folded into another.
## 8. Open questions for the owner

1. **Q1 (resume queued launches after a restart):** re-queue records that never started, with a full recheck (recommended), or keep today's "never launched later" rule and settle them `failed restarted`?
2. **Q2 (host stops its own never-registered launch):** stop a process it started that never showed ready or registered by the deadline, with no question pending (recommended), or leave it running and return `failed not-registered-in-time` with the process alive?
3. **Q3 (interim claim mode):** ship claimed launches only once the relay's atomic reservation lands (recommended), or allow the interim source-host-only mode first? The interim mode is atomic for one launching machine, with the cross-source race stated.
4. **Q4 (end-when-idle authority):** may the launch grant that started a session with `--end-when-idle` also authorize ending it under 4.6 (recommended), or does each end need its own `fleet end` grant?
5. **Q5 (limits):** a 10-minute queue deadline and 32 queued records per host, both as settings within the existing caps?
