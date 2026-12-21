# Native launcher: one reliable, fast launch path with no PowerShell

**Status: design with bounded receipt retention, protected pending intent, S2 start-turn queuing of agent launches and the S3a recheck while queued.**
Section 4.1 notes the implemented sub-slices; the remaining plan is not implemented by them.
No production launch route, setting, permission, grant or rollout changes with this note.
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
| Fleet counts read 0 | `PublicFleetStats` marks the whole metric unavailable when a legacy `working` row with a public role lacks a full id, or when the snapshot is truncated; a `working` row with no `displayRole` counts in no role and no longer blanks the metric (Chief S53, Dec 14) ([PublicFleetStats.cs:28-40](../../src/AgentBridge.Relay/PublicFleetStats.cs)); readers see no count. The host has the role: the grant input, provenance and publisher already carry it ([FleetGrantLaunch.cs:15](../../src/AgentBridge.Host/FleetGrantLaunch.cs), [LaunchProvenance.cs:73](../../src/AgentBridge.Host.Delivery/Launch/LaunchProvenance.cs)). But the publisher sends it only when the relay advertises the capability ([FleetPublisher.cs:64](../../src/AgentBridge.Host/Fleet/FleetPublisher.cs)), and relay ingress ([#5238](https://github.com/danswett/agent-bridge/pull/5238)) is open, blocked on 16 KiB record density |
| Reviewers ended while waiting for a lead's answer | `-EndWhenIdle` ends after 30 s of idle following observed work. It cannot see that the session sent its lead a question and awaits the reply. The supervisor's Waiting-on-question state covers only the session's own pending prompt ([session-supervisor.md](session-supervisor.md), state table) |
| `failed-unconfirmed: Launch ledger lock timed out; record saved to launched-sessions.pending` while the host had started the session (request `6cbb068b`, session `30007f5e`, reported to Chief S28 Dec 3) | The fleet keeps a second launch ledger in a local file with its own lock ([FleetLaunchLedger.psm1](https://github.com/danswett/slipgates-fleet/blob/main/tools/FleetLaunchLedger.psm1) line 22 times out; lines 72-73 write `.pending` and fail). `launch-remote.ps1` treats the ledger's lock, not the host, as the launch result (line 228). A lock timeout after a good start reports a failure and blocks a relaunch until someone reconciles it. Fix: the host's request record ([#2743](https://github.com/danswett/agent-bridge/issues/2743)) is the only ledger (section 4.1). No fleet file records launches |
| Name lookup and send still need HA | Slipgates `sessions find --name` refuses unless every online machine's registry is complete, and returns only names the host saw itself ([SessionsFindCommands.cs:59-73](../../src/AgentBridge.Host/SessionsFindCommands.cs)). `fleet.find` cannot return `found` for names until names are published and verified ([#2360](https://github.com/danswett/agent-bridge/issues/2360), [#2371](https://github.com/danswett/agent-bridge/issues/2371)). So `find-nodes.ps1` and `reply-session.ps1` fall back to `-Transport HA` for names (`Resolve-FleetSession -LegacyName`, [FleetMessenger.psm1](https://github.com/danswett/slipgates-fleet/blob/main/messenger/FleetMessenger.psm1) line 335) |
| Find and send are slow or fail during launches | `fleet.find` fetches the full registry per call (2 to 10 s). Held discovery makes sends return `sessionResolutionIncomplete` ([#4801](https://github.com/danswett/agent-bridge/issues/4801)) |

## 3. What exists, kept as is

- **Authority:** the person issues capped, audited, revocable grants (G1 to G4), and agents launch under them with an AP1 credential ([#720](https://github.com/danswett/agent-bridge/issues/720)). Remote launches and ends travel in a signed `FleetActionEnvelope v1` (G9, G10). Guard [#67](https://github.com/danswett/agent-bridge/issues/67) (host management from agent ancestry exits 4), the kill switch (`ILiteMode.On`) and the receiver order in [fleet-grants.md](fleet-grants.md) stay unchanged.
- **Request ids:** `LaunchRequestStore` binds a principal-scoped request id to one launch binding. It returns `Existing` for a repeat, `Conflict` for reuse with a different binding, and `Used` for an expired outcome. Ids are kept 30 days, up to 4096 entries. At its caps the store makes room instead of refusing (owner Dec 14, superseding Nov 20, 10:23 PT): the oldest finished outcome, then the oldest finished id, goes first, each logged; queued, launching and intent-held ids stay.
- **Verbs:** `fleet launch|end|list|options`, `launches status|list`, `sessions find`, `send` and `sends` on `agent-bridge-host`, which is a native AOT executable. JSON receipt shapes, exit codes 0 to 7 and refusal codes are as in [fleet-grants-cli.md](fleet-grants-cli.md).
- **Process isolation:** a dedicated `conhost.exe -ForceNoHandoff` per session ([#5047](https://github.com/danswett/agent-bridge/issues/5047)), and a fresh isolated worktree per agent launch.
- **Policy stays in fleet:** names, briefs, effort floors and placement lists. Enforcement, caps, dedupe and claims become the host's ([fleet-tools-to-host.md](https://github.com/danswett/slipgates-fleet/blob/main/docs/fleet-tools-to-host.md), section 1).

## 4. Design

### 4.1 Durable host launch queue ([#2743](https://github.com/danswett/agent-bridge/issues/2743))

**S2 scheduling ([#5551](https://github.com/danswett/agent-bridge/issues/5551)).**
`Host.Delivery/Launch/LaunchStartQueue.cs` is an in-memory start-turn component that
grants exclusive disposable turns in admission order, reports one-based waiting
positions and queue timestamps, and bounds waiting to 32 requests and 10 minutes
(or smaller limits). Expiration reports `queue-timeout` without granting a turn,
and overflow reports `queue-full`. `LaunchService.StartAsync` now takes a turn for
every agent launch (local pipe, MCP, fleet granted or grantless, remote, role)
before the start slot, after all admission and route gates (#1404) have passed.
Holding its turn, a launch waits out a pending trust or Bypass Permissions
question or held discovery instead of answering `busy`, so later ones stay behind
it; it then rechecks dispatch authority, agent-ha-bridge and everything else
before any effect, and releases the turn where the start slot is released. A
launch still waiting at its deadline answers `failed queue-timeout` with nothing
started; overflow answers `refused queue-full`; `AgentPipeLaunch` records both
codes, and both raise `RequestNotStarted`, so a role launch's live-cap reservation
is refunded; a fleet resume reports `failed queue-timeout`. The bounds are
`launch.queue.maxQueued` and `launch.queue.waitSeconds` (Q5, at most the caps
above), measured by both wall clock and elapsed time. The question's existing
two-minute age rule (`TrustBusyFor`) still applies, so a question left unanswered
longer stops holding queued launches. For now the hold is rechecked every
`PollInterval`, an interim deviation from the event-driven rule below
(`LaunchStartQueue.SetBlocked` is the intended event path). Queued launches hold
delivery admission, so a planned departure or restart waits up to its timeout for
them. A person's launch does not queue and is still told
`busy`. A hold that begins after an agent launch's worktree is prepared still
answers `busy`, as does a resume while discovery is held. **S3a recheck while
queued:** a waiting agent launch, queued or holding its turn behind a hold, asks
its route's dispatch check again every `PollInterval` (the same check as at
the slot: grant revoked or expired, credential, policy, launch kill switch); such
a look writes nothing when it allows, so the role route records its allowed
decisions only at admission and the slot, never once per poll; a refusal
is recorded and settles it `refused` with that reason at once, gives up its
place and raises `RequestNotStarted`, nothing started, so the kill switch turned
off settles every queued agent launch within one look. The legacy
`agents.fleetLaunch` route has no dispatch check and is rechecked only at the
slot. Not yet done: C1's
protected intent and restart re-queue (S4), S3's
remote source revalidation, the per-repository worktree mutex as a hold, and
`position`/`queuedSince` in `launches status`.

The `LaunchRequestStore` record becomes the queue. One record per principal-scoped request id moves through:

`queued -> starting -> following -> started | waiting-on-person | failed | refused`

- **Admission** preserves the applicable route's receiver order (4.7): validate, check that route's authority, then bind the request id under the transaction lock, reserve caps, claim (4.4) and persist intent. A repeat of the same id and binding returns the existing record and launches nothing. Reuse with a different binding refuses `duplicate-id`.
- **Busy becomes a wait, not a refusal.** A held start turn, a pending trust question, held discovery or the per-repo isolated-worktree mutex keeps the record `queued`. Order is first in, first out per host. The CLI and `launches status` show `position` and `queuedSince`.
- **Bounded:** the owner-approved defaults (Q5) are 32 queued records per host and a 10-minute queue deadline, both host settings within the existing caps. Beyond the queue bound, refuse `queue-full`. A record still queued at its queue deadline settles `failed` with cause `queue-timeout`. The caller may set a shorter deadline, never exceed the host setting.
- **Recheck at the slot:** when a record reaches the start turn, the host runs `Still()` again (credential live, grant, policy, kill switch) before starting anything. A failed recheck settles `refused` with that code, for example `kill-switch` or `grant-revoked`. Turning on the kill switch settles every queued record `refused kill-switch` and starts nothing.
- **Remote slot revalidation (new signed peer exchange, S3).** Today's `FleetGrantLaunch.CheckRemote()` checks target policy against the source's admission-time attestation; it cannot recheck a remote credential. At the slot, the target instead challenges the bound source over the same-account, own-peer-trusted signed relay path. The challenge and answer bind the request id, launch-binding hash, target, grant id/generation and exact subject (source host, session, credential id and process incarnation), plus a fresh single-use nonce and short expiry. The source checks that original credential and caller are still live and permitted now; it never substitutes a successor or sends the credential. The target accepts the answer only for this dispatch attempt, then rechecks its own grant, policy, caps and kill switch immediately before starting. Ended callers refuse `caller-ended`; revoked credentials refuse `policy`. Unavailable, stale, mismatched or unsupported revalidation refuses `unavailable`, with nothing started; the original envelope is never sufficient. Restarted queued work requires a new challenge, not a restored attestation.
- **Pending intent (new, protected, versioned).** Today's record keeps a text hash, timestamps, the outcome and S1's bounded launch metadata ([LaunchRequestStore.cs](../../src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs)), but not enough to resume a launch. Each queued record gains an intent entry in the host's protected profile folder (owner-only ACL, like the store itself). The entry holds the full launch binding, the prompt text, principal, grant id and generation, claim key, `endWhenIdle`, display role, queue deadline and following deadline. The prompt and prompt-bearing full binding are deleted when the record reaches `starting`; their hash and non-prompt identity/authority fields remain. C1 retains those fields beyond receipt expiry until verified no-process/exit proof or S6's durable lifecycle handoff (4.6); it never waits on the supervisor effect adapter. Only after that handoff may a possibly live process's remaining intent be deleted. Admission charges have independent retention (4.7). A damaged intent file is kept as found and refuses new launches, like the store today. C1a ([#5677](https://github.com/danswett/agent-bridge/issues/5677)) keeps the entry in the store file's `intents` list, written in the same atomic save as its record (`LaunchRequestStore.Enqueue` with a `LaunchIntent`; `Release` drops it once the launch has an outcome; a launch refused or failed before `starting` drops it whole). A used id keeps its intent past the 30-day used-id bound until released. The file is format version 2 while it holds an intent, so an older host refuses it rather than rewriting it without the intents; without intents it stays version 1. Callers start supplying intents with the queue (S4).
- **Retained results (C1a retention sub-slice, [#5642](https://github.com/danswett/agent-bridge/issues/5642)).** A terminal outcome and its existing bounded metadata stay readable for 24 hours after completion, bounded by the existing 1024 records. Both survive a store reopen and are pruned together at that boundary; the file catches up on its next write or reopen. After that the id is still used and answers `requestUsed`, as today. Queued records do not expire by age. This implements receipt retention only: protected full pending intent, prompt deletion at `starting` and non-prompt lifecycle handoff remain C1/S6 work, not implemented by this sub-slice.
- **Restart (owner-approved Q1):** a record that never reached `starting` is re-queued in its original order, subject to the full recheck and its original deadline. Admission charges and live reservations are restored before any new admission (4.7). A record that reached `starting` or `following` is settled `failed restarted` and never relaunched, as today ([LaunchRequestStore.cs:70](../../src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs)). Its process may still exist, so its claim is kept (4.4). An ended local or remote caller refuses `caller-ended`; remote callers and credentials require fresh source revalidation even after either host restarts.
- **The queue is on the target host only.** An offline target still refuses with the local exit codes. The source never queues a remote launch and never falls back to HA ([fleet-grants.md](fleet-grants.md), G9 limits).
- **No polling inside the host:** the queue is driven by start-turn release and lifecycle events, not timers, apart from the deadline check.

### 4.2 Native verbs callable from any agent session

All verbs live on `agent-bridge-host`. An agent session calls them with its AP1 credential. Remote machines are reached only through the signed relay path; the CLI never opens a connection to another machine.

**Locating the installed CLI (available today).** The direct executable is
`agent-bridge-host.exe`; a shell need not have it on `PATH` to call it.
The [beta guide](../beta-guide.md) and [tester guide](../tester-guide.md) already
document the standard Windows installation path. The
[host-hook guidance](../host-hooks.md) likewise uses the executable beside the app
when it is not on `PATH`. Use those installation instructions, not a second setup
procedure or a new command wrapper.

For a standard per-user installation, the direct command is:

```text
%LOCALAPPDATA%\AgentBridgeApp\current\agent-bridge-host.exe
```

In PowerShell, invoke the full path with the call operator and pass the native
verb and its arguments directly. For example, replace the session-id placeholder
with the intended live session id:

```powershell
& "$env:LOCALAPPDATA\AgentBridgeApp\current\agent-bridge-host.exe" sessions find --session-id '<session-id>'
```

For a custom installation, use its positively identified installation root
followed by `current\agent-bridge-host.exe`, not the default per-user root.
For a development or portable build, use the verified published directory that
contains the direct executable and its dependencies; do not assume it uses
`AgentBridgeApp\current`. [InstallLayout](../../src/AgentBridge.App.Core/HostManager.cs)
uses the application's own directory to locate the sibling host executable.

In today's installed layout, the active pathname
`root\current\agent-bridge-host.exe` stays the same across completed updates.
This is not the [slot-activation layout](update-coordinator.md), which
[#8400](https://github.com/danswett/agent-bridge/issues/8400) (owner decision D1) replaces with one layout on every machine.
Here, `current` is not a version-numbered directory that needs
another `PATH` entry for each release. The
[existing update layout](../app-windows.md#updates-velopack-one-version-for-app-and-host)
owns replacement and recovery. During replacement the executable can be temporarily
unavailable, and a failed update can leave it unavailable. A stable pathname is
not a guarantee of availability or proof that an update completed.

Use the known active installation, not an old version, updater staging directory,
host profile/data folder, recursive search result or another machine's user path.
If the executable is missing or cannot start, report that failure; do not silently
switch installations, reinstall, run the updater or modify `PATH` to recover.
This guidance adds no environment writes, aliases or installer/update hooks, and
does not change the inherited environment of an already-running shell.

Invoke the direct executable synchronously from the existing agent shell so its
arguments, stdout/stderr, exit code and caller ancestry are preserved. Do not
substitute `agent-bridge-hostw.exe`: that is the hidden restart supervisor, not a
CLI shim with the same stdio and lifecycle contract. Do not detach the command
through `Start-Process` to work around caller authentication.

Finding the executable does not issue a credential, authorize a management verb
or bypass a grant, capacity, trust, permission or kill-switch refusal. Preserve
the native command's result: an accepted/queued or unconfirmed send is not
permission to resend. This is the documented-stable-path part of
[the native messaging follow-up](https://github.com/danswett/agent-bridge/issues/5062);
it does not claim that the proposed verb changes below have shipped.

| Verb | Change |
|---|---|
| `fleet launch` | Adds `--prompt-file <path\|->`, `--claim <key>`, `--end-when-idle` and `--wait [<seconds>]`, plus the same fields in `--json`. `--target auto\|<node id>` is the placement; there is no new placement engine. `--display-role` is required when `--claim` is given |
| `launches status --request <uuid>` | Adds `--wait [<seconds>]`, which attaches to the same record. It works after the launching CLI, its shell or its parent session dies |
| `sessions find` | Live rows only, with no HA in the path (4.7). `--session-id` returns at most one row. `--name` is an exact match over every live session on every signed-roster machine and returns `found` (one), `notFound`, or `ambiguous` with `candidates[]` of `{sessionId, node, machine, state, displayRole}`. A name never routes, and there is no substring match ([#3607](https://github.com/danswett/agent-bridge/issues/3607)). Served from the registry stream cache ([#4801](https://github.com/danswett/agent-bridge/issues/4801)), not one full registry fetch per call |
| `send` | Ids only, as today, over the signed `agent.send` path with no HA. Returns `acknowledged` (delivered), `queued` (do not resend), `refused` with a fixed code ([#2645](https://github.com/danswett/agent-bridge/issues/2645)), or `unconfirmed` when the request was sent and the answer was lost. `unconfirmed` keeps today's "do not resend" rule ([SendCommands.cs:110-113](../../src/AgentBridge.Host/SendCommands.cs)); it is never reported as `refused` or `queued`. Adds `--expects-reply`, which returns a `correlation`, and `--reply-to <correlation>` (4.6) |
| `fleet end` | Unchanged, except that a launch made with `--end-when-idle` needs no caller to stay alive (4.6) |

The CLI reads `--prompt-file` itself, in the caller's process with the caller's own file access, and sends the text. The host never opens a caller-named path, which avoids a confused deputy and works the same remotely. The limit stays 16 KiB of UTF-8; anything larger refuses `bad-argument`.

`--wait` replaces the single 15 s call. The CLI sends the launch, gets an admission receipt (`queued` with position) within the normal timeout, then calls a new pipe op `launch.watch {request, deadline}`. That op holds one request open until the record is terminal or the deadline passes. There is no client-side polling loop. The pipe timeout is set from the deadline plus a margin. The proposed default CLI watch deadline is 10 minutes.

When `waiting-on-person` is recorded, `launch.watch` returns that terminal record immediately and the CLI exits 8; a trust question never extends the CLI watch deadline. The host's separate trust/follow window may remain open for up to 30 minutes ([host-launch.md](../host-launch.md), "In order, for every launch"). It keeps following the existing process under its pending-question gates, without prolonging a completed CLI watch or authorizing a new launch.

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

`unconfirmed` is no longer a host outcome. Under owner-approved Q2, a launched process that never shows ready, or never registers, by the following deadline is aborted by the host that started it. The abort happens only when no question is pending and before any turn has run. A verified abort settles `failed not-ready-in-time` or `failed not-registered-in-time`, matching the missed milestone, so no orphan can appear later and duplicate a claim. This needs a new **startup-abort adapter**: the grant stopper cannot do it, because it needs a committed target that still resolves through discovery ([FleetStopCommands.cs:181-188](../../src/AgentBridge.Host/FleetStopCommands.cs)).

**Startup identity capture is part of S5, separate from registered-session provenance.** Today's `LaunchProvenance.Preparing` writes `Process = null`, and ordinary `LaunchService.Noted` binds it only after discovery resolves the session. S5 captures the starter's exact owned process identity (PID and start time) and process-tree ownership directly at creation, before releasing the bootstrap/client to run, and durably binds it to the request without waiting for readiness, discovery or a session id. The adapter uses that startup record and retained process ownership to stop only this launch's tree, refuses a reused PID, and verifies the whole tree's exit, not just its root. If creation, durable identity capture or tree exit cannot be verified, it touches no unrelated process, reports `failed abort-unverified` and keeps the claim and live reservation. A missing process field or a starter exception alone never proves that nothing started.

**Startup reconciliation (S4 using S5's ownership/exit verifier; lifecycle wiring in S6, claims in S9).** Startup identity records survive terminal receipts and host restarts until verified tree exit. After restart and on later registration/exit events, S4 reconciles every unresolved startup record, including `restarted` and `abort-unverified`, retaining request-keyed identity/exit observations. S6 transfers the retained metadata, including `restarted` records, into lifecycle state; S9 depends on S4 and applies this reconciliation to its claim index. A later registered session that freshly matches that launch's exact process-tree identity is then bound to the held claim and lifecycle metadata without changing its failed receipt or starting anything again. Verified natural or aborted whole-tree exit releases the live reservation and, once S9 is present, the claim; positive no-process evidence permits the same. Each consumer verifies current evidence before binding or release. Missing identity, reused PID, unknown descendants or unavailable evidence keeps the hold. Reconciliation alone authorizes no stop and never infers exit from a missing roster row.

**Exit 7 (`pending`) is not a final answer, and never permission to relaunch.** It covers two cases: the wait deadline passed with the record still `queued`, `starting` or `following`, in which case the receipt names that state; and the transport was lost after the request was sent. In both cases the work stays where it is. To get the outcome, run `launches status --request <same id> --wait`, which is answerable while the result is retained (4.1). The "never retry with a fresh request id" rule in fleet-grants-cli.md is unchanged.

### 4.4 Claims on the host, not in a shared file

A claim key is an opaque caller string up to 200 characters with the fleet grammar `<repo>#<n>|<kind>[|<head8>|<family>]`. Examples are `agent-bridge#5073|builder` and `agent-bridge#4567|reviewer|923ad868|gpt`. The host does not interpret it. It is a refusal rule, never authority.

- **One live session per key.** The host keeps a durable claim index in its own state folder. At admission it binds `key -> request id`, and at `started` it binds `key -> sessionId`. A second claimed launch refuses `claim-held` with the holder's `sessionId`, `node`, `machine`, `state` and `since`.
- **Release** happens only when no session can exist:
  - the record was `refused`, or failed with `queue-timeout` before `starting`;
  - a failed start has positive starter evidence that no process was created, not merely an absent identity or exception;
  - the launch-owned process tree is verified exited before registration, whether naturally or through a startup abort;
  - the holder is verified Ended through the lifecycle path.

  `restarted`, `abort-unverified` and an offline or unknown holder all keep the claim until the relevant no-process or whole-tree exit proof exists, because unknown means keep ([session-supervisor.md](session-supervisor.md)). A naturally exited root with surviving or unknown descendants is not proof. There is no `-Force`. To take over a registered holder's claim, end it with `fleet end`, which releases it once the end is verified; an unregistered launch requires the startup reconciliation above, never a fabricated holder session.
- **Visible on the roster:** a `claim` field on the session row, behind a relay capability like `displayRole`.
- **Account-wide uniqueness needs an atomic reservation.** A roster cross-check cannot prove uniqueness: two source hosts can both pass it within one refresh. A claimed launch therefore first takes an account-scoped relay reservation with compare-and-set on the key, the "protected account-scoped launch reservations" slot in [session-supervisor.md](session-supervisor.md). The reservation:
  - is bound to the request id and then the session id;
  - is renewed by the holder's host while the session lives;
  - is released only by the release rules above.

  An expired renewal from an offline host marks the holder unknown and keeps the claim. A relay that does not support reservations refuses claimed launches with `unavailable`.
- **No interim source-host-only mode (owner decision Q3).** Claimed launches ship only after the relay's atomic reservation lands. A roster cross-check never substitutes for it.
- **Legacy holders are not an empty index.** Native claimed admission also waits for the fenced legacy handover in 4.8; an absent native reservation never proves that a legacy key is free.

**S8 relay primitive (#5556).** `launchClaimReservationsV1` advertises authenticated
host controls `claim-reserve`, `claim-renew` and `claim-release`. Each carries a positive
integer `id`, opaque `key` and canonical UUID `requestId`; renew/release also require
the relay-issued `reservation` fence. Optional `sessionId` binds once; reserve accepts
`legacy: true` for a blocking legacy import. `claim-result` echoes `id`, with `error`
and `holder` (device, requestId, reservation, sessionId, legacy, since, renewedUntil,
state). Errors are `bad-request`, `needs-device-approval`, `claim-held`, `not-holder`,
`conflict`, `claim-full` or `unavailable`. Only currently approved, enforced-roster
hosts participate; account/device identity comes from the authenticated socket.
The device-log store (no roster-age deletion) keeps at most 256 keys per account,
with shared-store ETag CAS across replicas. Renewals last five minutes; expiry
reports `unknown` and never frees either native or legacy holds. Release requires
the owning device, request and fence; its host must first verify the exit rules above.
Renewal timestamps never regress when a replica's clock is behind.
This adds no host admission, handover completion, launch rollout or authority.

### 4.5 Display role from the first roster row ([#4972](https://github.com/danswett/agent-bridge/issues/4972))

The host already carries `displayRole` from the grant input through provenance to the publisher. What remains:
1. Relay ingress and density ([#5238](https://github.com/danswett/agent-bridge/pull/5238)), which is the existing work.
2. The fleet callers pass `--display-role` on every launch.
3. `--claim` requires it.

Acceptance: a `builder` launch shows `displayRole: builder` on its first published row, and the public counts are non-zero while it works.

### 4.6 End when idle, but not while awaiting an answer

`--end-when-idle` records a per-launch policy held by the host and not by a shell. It is refused for `lead`. Under owner-approved Q4, the launch grant that started that session with this flag also authorizes its idle end under these gates, not an arbitrary session's end. Standing is the default ([#6860](https://github.com/danswett/agent-bridge/issues/6860)): an agent's record-backed `fleet end` refuses a worker without this flag (or whose launch record has expired) with `standing`; only a person ending it from the app, or the Chief (`agents.chiefRole`) with its audited `--chief-override`, ends a standing worker. The launch request record is kept 24 hours, so a one-shot (`--end-when-idle`) session that outlives it reads as standing and then also needs a person or the Chief to end it; a session with no agent-launch provenance is unchanged. When S6's protected lifecycle record ships, this read moves there.

**Durable lifecycle handoff (S6, not gated on the supervisor effect adapter).** Before deleting terminal launch intent, transfer the non-prompt request/principal, grant id/generation and authority binding, claim, display role, `endWhenIdle` policy, and startup process identity to the protected lifecycle record; bind the session id/incarnation when known. This applies to `started`, `waiting-on-person` and any failed outcome with a possibly live process. The transfer is idempotent and recoverable before cleanup; if it cannot be committed, keep C1's non-prompt intent and block effects rather than lose the policy. Lifecycle metadata survives host restarts and the 24-hour launch-receipt expiry, and remains until verified process-tree/session exit. S13 later consumes that metadata for effects; a restart must obtain fresh process, activity and authorization evidence before any end. Missing evidence means keep.

The host's supervisor ends the session at its first fresh Idle after observed Working, plus the existing 30 s grace, only when:

- the session is not Waiting-on-question (its own pending question or trust prompt);
- it has no **outstanding expected reply**. A send from this session with `--expects-reply` first records a durable provisional marker on the session's own host: `correlation -> sender sessionId, incarnation, addressee sessionId`. A definitive proven-not-sent refusal removes only that send attempt's provisional marker: no question could have arrived. `queued`, acknowledged or uncertain delivery retains it, including across restart. Once the question may have been sent, only a reply from that addressee to that sender incarnation with `--reply-to <correlation>` can satisfy it. A sent or `queued` reply is not enough: the marker clears only after reply delivery and then observed Working, proving attributable consumption across held queues and restarts ([BusyQueueWatcher.cs:24-36](../../src/AgentBridge.Host/Lite/BusyQueueWatcher.cs)). A person's stop also clears it. While a marker is outstanding, the session is not idle for this policy;
- every existing end gate passes: provenance, workspace, dirty work, and recheck of activity.

An outstanding reply older than 24 hours (proposed) is surfaced once to the launching lead and still not ended. Unknown evidence means keep.

This reuses the supervisor's one-shot and reviewer completion policy and adds no second reaper. The supervisor's effect adapter does not exist yet: S3b is dry-run only ([SessionReaperService.cs:83-87](../../src/AgentBridge.Host/Reaping/SessionReaperService.cs)). The full policy therefore waits for that adapter, which is separately reviewed under [#4887](https://github.com/danswett/agent-bridge/issues/4887) and not part of this plan. **Parity slice (shipped):** `EndWhenIdleService`, on unless `agents.endWhenIdle.enabled` is stated `false`, ends such a session at its first quiet idle after work plus the 30 s grace. It goes through StopService's agent gates and audits as `host:end-when-idle`. This matches the HA `-EndWhenIdle` watcher it replaces. The host also ends a session an agent launched with display role `reviewer` after 10 quiet minutes, without `--end-when-idle`, so one-off readers do not pile up; that end is on by default and only `agents.endWhenIdle.enabled` stated `false` stops it. Because a held session is otherwise never mentioned, `host.log` says why one is not ended ([#7512](https://github.com/danswett/agent-bridge/issues/7512)):

- `end when idle: <id> watched (grace N s)` once, when a session first qualifies;
- `held (question|attention|background work|deferred delivery)` when a session that has worked is idle or waiting under a hold, once per hold until it works or a turn passes;
- `not ended for --end-when-idle: its launch record does not bind its current process` once per session, until it binds, when the record says end-when-idle but this process's fleet launch provenance does not bind it;
- `session discovery is held; no session is ended while it lasts` once per hold, on every pass.
- `off (agents.endWhenIdle.enabled is false, or the agent settings are unreadable); no session is ended` once per off spell.
- `launch provenance refused: <reason>; no session it refuses is ended for --end-when-idle` once per reason (for example an unfinished launch with no process binding, which refuses any session its launch record would otherwise bind), said once per host run.

The expects-reply marker and the adapter above are still to come. Q4 approves the launch-grant authority binding, not activation or a waiver of existing end gates.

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
  The live-session cap and the route-specific authority are checked again at the start slot (4.1 recheck), because a queued
  record may wait minutes. A live-cap refusal at admission stays a refusal with its retry hint; it is a cap,
  not "busy". Today hourly charges and live reservations are held only in memory ([AgentLimits.cs:12-28, 107-109](../../src/AgentBridge.Host/AgentLimits.cs)).
  The queue makes admission charges durable, keyed by request id and quota scope with the original
  admission time, in a protected charge ledger independent of pending intent, launch receipts and lifecycle
  cleanup. Every unexpired charge survives regardless of outcome, including a refusal or queue timeout;
  it is removed only after its quota window expires. On restart all unexpired charges are restored
  before new admission, even for terminal records whose intent is gone. Live reservations are reconciled
  separately from queued/unresolved startup records and running-session lifecycle provenance, counting
  each request once; unknown process ownership or exit keeps the reservation. The slot recheck counts
  its own reservation once and never charges again. A proven pre-start refusal/failure or verified
  whole-tree exit releases the live reservation, never an unexpired hourly charge.
  What remains of #1404 is proof that the native path
  enforces it with HA blocked; no new slice is needed.
- **Fleet launch grant ([#1448](https://github.com/danswett/agent-bridge/issues/1448)).** Two admission
  routes exist on main:
  - the script credential's `launch:fleet` ([#2769](https://github.com/danswett/agent-bridge/issues/2769), closed; [LocalApi.cs:36](../../src/AgentBridge.Host/LocalApi.cs));
  - the person-issued, capped, audited grant (Cut H, [#3052](https://github.com/danswett/agent-bridge/issues/3052);
    G-series in [fleet-grants.md](fleet-grants.md); [FleetGrantLaunch.cs](../../src/AgentBridge.Host/FleetGrantLaunch.cs)).

  Both enter the same queue, recheck and claim rules; neither gains authority from them. Disk-low refusal
  and the idle-end exemption for fleet workers are done ([#2771](https://github.com/danswett/agent-bridge/issues/2771)).
  The fleet cap of 8 an hour and 6 live workers as owner-run settings ([#2770](https://github.com/danswett/agent-bridge/issues/2770))
  becomes slice S14 (section 7), charged at admission **only for script-authorized workers**.
  [LocalApi.cs](../../src/AgentBridge.Host/LocalApi.cs) selects `LaunchFleetAsync` for the script route;
  [SessionService.cs](../../src/AgentBridge.Host/SessionService.cs) passes `fleet: true`, and
  [LaunchProvenance.ReserveFleet](../../src/AgentBridge.Host.Delivery/Launch/LaunchProvenance.cs) counts only
  fleet-tagged origins. Agent-started sessions and coordinators are excluded, as required by
  [host-launch.md](../host-launch.md) and the coordinator-exemption regression in
  [FleetAdmissionTests.cs](../../tests/AgentBridge.Host.Delivery.Tests/FleetAdmissionTests.cs).
  Person-issued-grant launches instead retain their existing per-grant hourly/daily/live counters
  ([GrantCounters.cs](../../src/AgentBridge.Host/Fleet/Grants/GrantCounters.cs)), intersected with host policy
  by [FleetGrantLaunch.cs](../../src/AgentBridge.Host/FleetGrantLaunch.cs), and the agent per-origin,
  per-machine hourly and live limits applied by [AgentPipeLaunch.cs](../../src/AgentBridge.Host/AgentPipeLaunch.cs)
  and [AgentLimits.cs](../../src/AgentBridge.Host/AgentLimits.cs). Sharing the queue never merges these budgets.
  Durable charges and live reservations retain the original route and quota scope at restore and slot
  recheck: each applicable scope counts the request once, without recharging or moving it to another scope.
  A full script-worker budget cannot block a coordinator or an otherwise authorized agent/grant launch;
  exhausted grant/agent budgets cannot consume or block an otherwise authorized script-worker slot.

After this build, HA has no role in launch, lookup or send. The HA connector is removed later with HA
retirement ([#1396](https://github.com/danswett/agent-bridge/issues/1396)), not here.

### 4.8 Migration and retirement

Every step below is gated on Quality/SRE Host-transport evidence, as in the cutover order in [fleet-grants.md](fleet-grants.md), never on this doc alone.

**Fenced legacy handover (required before F3 or native claimed admission).** First fence every
legacy claimed-admission path account-wide, including HA and already-running wrappers; native claimed
admission stays closed. Reconcile `claims.json` with live sessions and in-flight launch records:
drain holders only with the no-process/verified whole-tree exit proof in 4.4, or migrate positively
verified holders into S8/S9 reservations for the same key with their exact request/process/session binding.
Offline, unknown and unresolved in-flight holders remain blocking; if a key cannot be reserved as
blocked, keep native claimed admission closed. Preserve the legacy evidence read-only until reconciled.
Persist the fence and reconciliation progress across restart; incomplete host acknowledgement or
handover evidence fails closed. Enable native claimed admission only after all legacy admission paths
are confirmed fenced and every holder is drained or represented by a durable blocking reservation.
Removing legacy writes or files is not proof of handover. This is a required F3 design/acceptance
contract, not an implemented migration or permission to run it.

0. **Default to Host.** In a separate small fleet PR, `launch-remote.ps1 -Transport` defaults to `Host` instead of `HA`, and the fleet dispatcher's FleetLaunch stops its HA calls (cutover steps 1 and 2). HA remains selectable only until step 3 below.
1. **Thin wrappers (G11 A and B, updated).** `launch-remote.ps1 -Transport Host` calls `fleet launch --wait` and passes JSON through. It writes no ledger, takes no ledger lock and never writes `launched-sessions.pending`; the host record is the result, and `launches status --request <id> --wait` is the only reconcile step. `Start-ClaimedLaunch.ps1` becomes one `fleet launch --claim ... --display-role ... --end-when-idle --wait` call, with no thread job, ledger poll, mutex or `claims.json` write. `launch-readers2.ps1` launches each reader with one call and stops passing `-Force`. `find-nodes.ps1` and `reply-session.ps1` print `sessions find` and `send` results with no HA fallback (4.7).
2. **Callers call the CLI directly.** The wrappers print a one-line notice and keep working.
3. **Retire (G12).** After the fenced handover is complete and no unresolved holder depends on the legacy evidence, delete the wrappers, `FleetLaunchLedger.psm1`, `launched-sessions.pending`, `claims.json` and the HA transport choice. The HA launch connector goes unused and is removed with HA retirement, not in this work.

## 5. Security and authority

- No new authority; retain the two routes in 4.7. **Agent launches** need a person-issued grant and a live AP1 credential, with fresh source revalidation for queued remote callers (4.1); every remote launch needs a verified envelope. **Script-authorized launches** retain the live script credential's `launch:fleet` scope, approved-workspace/cap checks and fresh caller-ancestry checks in `LocalApi`; agent-session ancestry is refused on that route. Scripts do not acquire AP1/grant authority, and agents cannot use the script route. Admission and dispatch recheck the selected route's existing guards. Queuing, claims, display role and `--wait` add no permission.
- No agent answers a trust, permission or `ask_user` question. A pending one is reported as `waiting-on-person` or keeps the session alive.
- The kill switch is checked at admission and again at the start slot. It refuses queued work and is never bypassed.
- Guard #67 is unchanged: host management verbs from agent ancestry exit 4.
- The CLI reads prompt files with the caller's own access. The host opens no caller-named path.
- Lookup across hosts accepts only peers on the signed device roster; an unsigned or unverified match is never promoted, and a name resolves to ids, never to a route ([#2643](https://github.com/danswett/agent-bridge/issues/2643), [#2644](https://github.com/danswett/agent-bridge/issues/2644), [#3607](https://github.com/danswett/agent-bridge/issues/3607)).
- The script fleet launch cap and live-worker cap ([#2770](https://github.com/danswett/agent-bridge/issues/2770)) are set only by a person at the machine. Admission, durable restore and slot recheck preserve the route-specific quota scopes in 4.7; waiting never lets a launch past its applicable caps or charges it to another route's budget.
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
| C1 | Request store pending intent and 24-hour receipt retention; keep non-prompt identity/authority until handoff or verified no-process/exit; CLI `--wait`, `--prompt-file`, `--claim`, `--end-when-idle`, `--display-role`, `launches status --wait`, `pending` (exit 7), exits 8 and 9 | Ordinary, up to 800: `Host.Core/Launch`, Host CLI files | #2743 | S1 | Intent round-trips; damaged files refuse. Prompt is gone after `starting`, but non-prompt metadata survives restart/receipt expiry until handoff or exit proof. Results are readable at 23 hours, `requestUsed` at 25. A 16 KiB file is sent; 16 KiB + 1 refuses; `-` reads stdin; host gets text, not a path. Claim without display role refuses. Status wait recovers the same receipt after CLI death |
| S2 | Busy becomes queued: start turn, trust question, held discovery and worktree mutex wait first in, first out; `position`; `queue-full`; `queue-timeout`; Q5 queue settings | Sensitive: `Host.Delivery`, `HostSettings.cs` | #2743, #1404 | C1 | Three concurrent launches all start in order, none refused `busy`. A trust question holds the second until cleared. Defaults are 32 queued and 10 minutes; settings remain within caps. A full queue refuses `queue-full`. The deadline gives `failed queue-timeout` and no process. #1404 checks still refuse at admission on the queued path |
| S3 | Recheck at the slot (grant, credential, policy, live cap); fresh request/subject-bound remote source revalidation; kill switch settles queued records | Sensitive: `Host.Delivery`, Protocol, Transport | #2743, #1404 | S2 | A grant revoked while queued gives `refused grant-revoked`. Ended remote caller gives `caller-ended`; revoked remote credential gives `policy`. Stale, replayed, wrong-subject or unavailable source revalidation gives `unavailable`, zero processes. Kill switch refuses all queued work; a newly reached live cap refuses `live-limit` |
| S4 | Restart resume of never-started records (Q1); in-flight records settle `restarted`; retain request-keyed startup identity/exit observations for S6/S9; restore unexpired charges and reconcile live reservations before admission | Sensitive if it wires `Program.cs`; otherwise ordinary | #2743 | S3, S5 | Queued records re-queue after full recheck; `following` fails `restarted`, never relaunched. Ended/revoked remote caller refuses; unavailable source never starts. Terminal timeout charges survive intent deletion/restart; expired charges alone drop out; reservations count once, no recharge. Later registration matches exact tree identity; verified tree exit releases live reservation, unknown descendants keep it; no stop/relaunch |
| S5 | Capture durable startup PID/start-time and tree ownership directly from the starter, separately from registered provenance; abort only that tree and verify its exit (Q2) | Sensitive: placed under `Host.Delivery/Launch`, because it ends processes | — | C1 | With discovery never resolving, capture and abort its own unregistered launch and verify whole-tree exit. Refuse reused PID, pending question or any prior turn. Missing identity, capture failure or unknown descendants gives `abort-unverified`, never assumed exit; no-process proof and verified natural tree exit are distinguishable |
| S6 | Confirmed local outcomes; durable non-prompt lifecycle handoff before terminal intent cleanup, including retained `restarted` records when S4 is present, independent of the supervisor effect adapter | Sensitive: `Host.Delivery` | #2743 | S2, S5 | No `unconfirmed`. Never-ready gives `failed not-ready-in-time` with verified exit; trust question gives `waiting-on-person`, process kept; unverifiable abort gives `abort-unverified`. Success and failed possibly-live records (including `restarted`) retain exact policy/authority and process binding through handoff, restart and receipt expiry. Failed handoff keeps non-prompt intent and blocks effects |
| S7 | Remote continuation: source binding, target `fleet.launch.status` peer op, verified answers, reconnect. Split at the peer-op boundary if it exceeds 400 | Sensitive: Protocol, Transport | #2743 | S4, S6 | A remote launch returns the target's node and state after 90 s. A source or target restart still reaches the same outcome. Another device or subject gets nothing. A forged or mismatched answer is rejected |
| S8 | Relay claim reservation: compare-and-set, renew, release; legacy-holder blocking reservations for 4.8; capability advert | Sensitive: Relay | — | [#5238](https://github.com/danswett/agent-bridge/pull/5238) density | Two simultaneous reservations from different devices for one key: exactly one wins. A legacy blocking reservation also refuses a native duplicate; unknown legacy holders cannot expire free. A non-holder's renewal is refused. An expired holder stays unknown and is not released |
| S9 | Host claim admission via S8; durable 4.8 handover gate, default-closed until F3 handover; legacy-blocker import; S4 startup reconciliation wired to claim bind/release; `claim-held` with holder; `claim` on roster | Sensitive: `Host.Delivery`, `LocalApi.cs` | — | S4, S6, S8 | Missing/incomplete handover evidence and restart keep admission closed; only complete fence/reconciliation evidence opens it. Import verified and unknown legacy holders as blocking before opening. With a completed-handover fixture, a second claimed launch refuses with holder ids. After restart, late exact-identity registration binds the held claim without changing its failed receipt. Proven no-process start failure and verified natural/aborted tree exit release it. Unknown ownership/descendants, `restarted` or `abort-unverified` without exit proof keep it. Old relay refuses `unavailable` |
| S14 | Script-worker cap of 8 an hour and 6 live workers as owner-run settings; preserve route-specific charges/reservations at admission, restore and slot recheck (4.7) | Sensitive: `HostSettings.cs`, `HostConfigFile.cs` | [#2770](https://github.com/danswett/agent-bridge/issues/2770) (closes #1448) | S3, S4 | A ninth script-worker launch in an hour refuses with a retry hint; a seventh live script worker refuses `live-limit`. With either script budget full, a coordinator and an otherwise authorized agent/person-issued-grant launch still pass their own caps. Conversely, exhausted grant/agent budgets do not block an authorized script worker within its caps. Repeat both directions after durable restore and at slot recheck; scopes stay unchanged, each request counts once per applicable scope, no recharge. Only a person at the machine changes the values |

**agent-bridge: lookup and send without HA**

| # | Slice | Class | Issues | Depends on | Acceptance tests |
|---|---|---|---|---|---|
| S10 | Host-synced live roster across hosts, as filed | Sensitive: Relay, roster | [#2643](https://github.com/danswett/agent-bridge/issues/2643) | #2642 (closed) | As in #2643: peer rows appear; an unsigned peer is ignored; a silent host goes stale, then is dropped; join and leave need no config; a sequence gap triggers a snapshot; no machine names in source |
| S11 | Complete `fleet.list` with an unnamed marker, and the live name resolver, as filed | Sensitive: Protocol, Relay | [#2644](https://github.com/danswett/agent-bridge/issues/2644) | S10, [#2360](https://github.com/danswett/agent-bridge/issues/2360), [#2371](https://github.com/danswett/agent-bridge/issues/2371), [#2936](https://github.com/danswett/agent-bridge/issues/2936) | As in #2644: every live session listed; exact name gives one node or `ambiguous` with candidates; an unsigned match is never promoted |
| C2 | `sessions find --name` over S10 and S11 from the registry cache, with no "complete registry" refusal for a complete synced roster; `send` reports `acknowledged`, `queued`, `refused` or `unconfirmed` (sent, answer lost; do not resend) | Ordinary, up to 800: `SessionsFindCommands.cs`, `SendCommands.cs`, `FleetListCommands.cs` | #2644, #2645, [#4801](https://github.com/danswett/agent-bridge/issues/4801) | S11, #4801 | Two live rows with one name give `ambiguous` with both ids. A substring gives `notFound`. A name on another machine is found with HA blocked. Answered without a full registry fetch. A send outcome is one of the four words, never inferred. A connection dropped after the request is sent gives `unconfirmed` and the wrapper does not resend |
| S12 | `send --expects-reply` and `--reply-to`; durable reply marker bound to sender incarnation and addressee, with proven-not-sent provisional cleanup | Sensitive: delivery hook in `Host.Delivery` | — | none | Proven-not-sent refusal removes only its provisional marker; queued/uncertain sends retain it through restart. Queued replies and held queues retain it until delivery plus observed Working. A different sender or old incarnation cannot clear it |
| S13 | End-when-idle effects using S6's retained launch policy/authority, honouring questions and markers (Q4) | Sensitive: lifecycle | — | S6, S12, the supervisor effect adapter under [#4887](https://github.com/danswett/agent-bridge/issues/4887) | Reloaded lifecycle metadata needs fresh evidence before effects. Fresh idle after consumed reply may end only through lifecycle gates; outstanding marker, pending question or unknown evidence keeps it. `lead` is refused at launch |

**slipgates-fleet (every slice sensitive: 400, two families)**

| # | Slice | Issues | Depends on | Acceptance tests |
|---|---|---|---|---|
| F1 | Default `-Transport Host`; dispatcher off HA (cutover steps 1 and 2). Closes the HA-blocked launch proof for #1404 and #1448 | [fleet #904](https://github.com/danswett/slipgates-fleet/issues/904), [fleet #905](https://github.com/danswett/slipgates-fleet/issues/905); [#1404](https://github.com/danswett/agent-bridge/issues/1404), [#1448](https://github.com/danswett/agent-bridge/issues/1448) | S7, S14 and Quality/SRE Host evidence | A call with no `-Transport` uses Host. No HA press is made. With HA blocked, a permitted launch starts and an over-cap one refuses |
| F2 | `find-nodes.ps1` and `reply-session.ps1` on `sessions find` and `send`; no `-Transport HA` and no `-LegacyName` path; HA-blocked proof mode | [#2645](https://github.com/danswett/agent-bridge/issues/2645), [#1754](https://github.com/danswett/agent-bridge/issues/1754) | C2 | With HA blocked, every fleet role name resolves on all four machines, and a reply reports `acknowledged`, `queued`, `refused` or `unconfirmed`, never resending after `unconfirmed`. An ambiguous name sends nothing |
| F3 | Fenced legacy handover (4.8); `launch-remote.ps1` passes CLI JSON through with no ledger file or lock; `Start-ClaimedLaunch` and `launch-readers2` become single calls with no `-Force` | — | S9, S13, F1 | Legacy live and in-flight holders block the same key until verified drain or migration; unknown/offline holders stay blocking. Restart during handover or missing fence acknowledgement keeps native admission closed. A migrated holder's reservation refuses a duplicate; verified drain permits admission only after the handover gate passes. No thread job, ledger lock or poll, `.pending` write, mutex or `claims.json` write remains. A host that started the session never yields a `failed-unconfirmed` from the wrapper. Wrapper output is the CLI JSON |
| F4 | Retire the wrappers, `FleetLaunchLedger.psm1`, `launched-sessions.pending`, `claims.json` and the HA transport choice (G12) | — | F2, F3 and one week of clean use | No caller references the removed files. Launch, lookup and send receive nothing over HA |

The display role (4.5) is C1 plus [#5238](https://github.com/danswett/agent-bridge/pull/5238). Q3 requires S8 before S9 ships; there is no interim claim mode. S5 and the supervisor effect adapter end processes, so each stays its own small sensitive slice and is not folded into another.
## 8. Owner decisions (Q1-Q5)

The [owner answers, relayed by Chief S29 on Dec 3, 2026, 22:45 PT](https://github.com/danswett/agent-bridge/issues/5292#issuecomment-7403826121), settle these questions; they approve the design, not implementation or rollout:

1. **Q1:** re-queue records that never started after a host restart, with a full recheck.
2. **Q2:** the host stops its own process that never showed ready or registered by the deadline, only when no question is pending; 4.3 also requires that no turn has run.
3. **Q3:** claimed launches ship only once the relay's atomic reservation lands; no interim single-host mode.
4. **Q4:** the launch grant that started a session with `--end-when-idle` also authorizes ending that session under 4.6.
5. **Q5:** a 10-minute queue deadline and 32 queued launches per host, both as settings within the existing caps.
