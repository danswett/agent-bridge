# Bridge Protocol v1: machine load and session move (contract)

Status: **load records, vectors, relay handlers and authenticated local reads implemented; session move remains a contract.** It settles what #1150 (host measures
session process trees and headroom) must publish, what a session move carries and records
(#1146, fleet #22), and where #1142 (real launch options) already stands. Same channel, framing
and rules as [v1-sessions.md](v1-sessions.md). Load records live in
`src/AgentBridge.Protocol/MachineLoad.cs`; `vectors/machine-load.json` is generated through
`ProtocolVectors.cs`, as for the other files ([vectors/README.md](vectors/README.md)).
`Host.Core/Load/MachineLoadMapper.cs` maps sampler reports to these records, including
Windows/Linux physical memory totals, writer-domain checks and the 64 KiB limit.
Unknown agent kinds are `other`; handles and unattributed counts remain absent because
the sampler does not measure them. `LoadService` maps the current shared sampler report on get,
subscribe and session/process-change events, with a 15-second stale limit, one subscription per connection,
response-before-update ordering and at most one update per second. Unsubscribe or channel close ends it.

Counts and sizes only. Nothing here carries a path, command line, PID, prompt, transcript or
credential. Numerical machine totals and per-session figures were
[cleared by the owner, #1150 comment 6787433188](https://github.com/danswett/agent-bridge/issues/1150#issuecomment-6787433188),
for the relay channel, and later for the user's own agents over the end-to-end channel ([`load.read`](#loadread-the-users-agents-read_machine_load)).
This does not clear process names or change the Home Assistant path.

## 1. `machine.load` (#1150)

`hello`'s `capabilities` includes `load` when the host offers `load.get` and `load.subscribe`.
`load.get` takes `{}` and answers a [MachineLoad](#machineload); `load.subscribe` answers the same,
then sends `load.update` with the whole record each time a sample is taken for an event (a session
typed into, launched, or a process change, per owner rule #1511). It never sends more than one
update per second. Nothing waits, refuses or recovers because an interval elapsed. A background
sampler is measurement only: it keeps a short in-memory ring so an event's record can show the
minutes before it, and a last-resort timer is a documented alarm reported as a fault, never a
trigger. `load.get` also works on the OS-authenticated local pipe for launch admission
([#2982](https://github.com/danswett/agent-bridge/issues/2982)), but there it answers only four figures ([below](#the-local-pipes-load)), never this record. Subscriptions, updates and the
`load` capability remain relay-only; a connection may hold one subscription, and
`load.unsubscribe` `{}` ends it. `seq` is the channel's.

### The local pipe's load

`load.get` on the OS-authenticated local pipe answers a `MachineLoadFigures` ([#2982](https://github.com/danswett/agent-bridge/issues/2982)),
for launch admission and nothing more, from the same sampler and the same host freshness as the relay's record:

| Field | Type | Meaning |
|---|---|---|
| `state` | `unavailable`, `fresh`, `partial` or `stale` | As in [MachineLoad](#machineload) |
| `ageMs` | number? | The sample's age, host-computed; absent with no sample |
| `runQueueAvg` | number? | The mean run queue; absent for a stale or unavailable sample, never a 0 |
| `staleAfterMs` | number? | The host's stale limit for a sample |

There is no `sessions`, nothing per session, no `cpu`, `memory`, `sampledAt` or `unattributed`. The owner's clearance for load
(#1150) is for the relay channel; the local pipe is not a widening of it, which is why the reply is cut to these figures. Every
caller the pipe admits gets exactly them (the app, the host's command line, a process inside an agent session, anything else of the
user's); a script credential is refused `load.get`, as it is every op but `fleet.list`, `fleet.find`, `agent.send` and the fleet
launch. It is served only when `load.enabled` is on; `load.subscribe` and `load.unsubscribe` are refused on the pipe.

### `load.read`: the user's agents (read_machine_load)

The owner widened the clearance to the user's own agents (Chief S54, Dec 15, relaying the owner's GO): `load.read` on the local
pipe answers the whole [MachineLoad](#machineload), as the Fleet cards get it, to any caller the pipe admits (agents included; a
script credential is refused it), and the MCP tool `read_machine_load` is that op.
`{}` (or this machine's own device id as `machine`) reads this machine, while its `load.enabled` is on; `{"machine": "<device id>"}`
reads another host of the account **only over the end-to-end channel**: this host opens a channel to that host (online, a host in
presence, pinned as a host when pins are enforced), checks its `hello` names that machine and offers `load`, and asks `load.get`
once. That host answers a pinned host's `load.get` as it answers the person's devices, only while its own `load.enabled` is on;
a host may not subscribe. Never the roster or the relay's store. The answer is `{ "machine", "load": MachineLoad }`; refusals are
fixed words (`refused: ...` for a machine that is not an online host of the account, is not pinned, does not share its load or is
too old to; `unavailable: ...` when it cannot be reached or does not answer in time).
### MachineLoad

| Field | Type | Notes |
|---|---|---|
| `sampledAt` | time | When the snapshot was taken |
| `ageMs` | number | Host clock age when sent, so a client need not trust the two clocks to agree |
| `runQueueAvg` | number? | Native processor run-queue mean over the sampler's last two readings (normally 10 seconds). Finite, 0 to 2147483647; not divided by core count. Absent when unknown, invalid, stale or unavailable; a measured zero is `0`, never a fallback |
| `state` | `"fresh"` \| `"partial"` \| `"stale"` \| `"unavailable"` | `partial`: some fields or sessions could not be read. `stale`: the figures are older than the host's own stale limit (`staleAfterMs`, in the record, so a client never guesses). `unavailable`: the sampler is not running or the OS gives nothing. Unknown is never sent as `0` |
| `staleAfterMs` | number | How old `sampledAt` may be before the host calls it `stale` |
| `cpu` | `{ percent, cores }`? | `percent` 0 to 100, **of the whole machine**: the counter delta over the interval divided by (cores x interval). `cores` are logical cores. Absent on the first sample or after a counter reset |
| `memory` | `{ totalBytes, availableBytes, committedPercent, usedPercent }`? | `availableBytes` is what the OS says can be given out now. This, not the session sum, is headroom. `committedPercent` is the commit charge as a share of the commit limit, 0 to 100, on Windows only (absent elsewhere: Linux's `CommitLimit` binds only under strict overcommit); `usedPercent` is physical memory used, 0 to 100 |
| `sessions` | SessionLoad[] | One per discovered session, at most 200. Over 200, keep the 200 with the most working set. The cap changes only `fresh` to `partial`; it preserves `partial`, `stale` and `unavailable`, including an unknown or missing state's `unavailable` fallback. Anything published beyond the channel is machine totals only: the Compliance clearance (#1150) covers totals, so `sessions` stays on the channel |
| `unattributed` | `{ processes, workingSetBytes }`? | Processes the host started under a session root that no session now owns (for example children of an exited root) |

Disk is not in this record: SRE ruled it out of this slice. A later contract adds it.

The host derives optional `memory.usedPercent` once from the **same sample's validated**
`totalBytes` and `availableBytes`: `(totalBytes - availableBytes) / totalBytes * 100`.
It is present only when total is positive and available is between zero and total inclusive.
Missing, invalid, zero-total or inverted byte pairs omit it, never substitute zero or
`committedPercent`. Genuine all-free memory emits `0`; none-free emits `100`.
The value retains binary64 precision without display rounding. Raw bytes, CPU, host freshness,
session ordering, record caps and response/event envelope budgets are unchanged.

This is an additive optional member: old readers ignore it, and old-shaped payloads still
read without inventing it. Consumers adopting it use the host figure, with words-only output
when absent and no client-side percentage fallback. Native/PWA consumer changes are separate
bounded work; this producer extension does not change existing client rendering or feeds.

### SessionLoad

| Field | Type | Notes |
|---|---|---|
| `session` | string | The session id as in [v1-sessions.md](v1-sessions.md), the existing identity; no new key |
| `agent` | string | The agent kind, as the launcher names it (`agency` or `direct` for Copilot) |
| `processes` | number | Processes in the whole tree, helpers and descendants included |
| `cpuPercent` | number? | Of the whole machine, same normalisation. Absent on a first sample |
| `workingSetBytes` | number? | The **sum of working sets** of the tree. It double-counts shared pages, so it is labelled so and is never a headroom figure |
| `handles` | number? | Windows handles, or open descriptors on macOS and Linux |
| `handleKind` | `"handles"` \| `"fds"`? | Says which `handles` is. Present with `handles` |
| `state` | `"fresh"` \| `"partial"` \| `"unavailable"` | `partial`: a process of the tree exited or could not be read mid-sample |
| `pausable` | boolean? | `true` when the host offers `session.pause` for it now (see [v1-sessions.md](v1-sessions.md)): a resumable agent session whose process it can end. Absent otherwise; never `false` |

Not in v1: `SessionLoad.processNames`, `MachineLoad.topProcesses`, and `SessionLoad.cliVersion`.
Adding names later requires a separate owner decision. The only string fields are `session`,
`agent`, `state`, `handleKind`, and `sampledAt` (an ISO 8601 UTC timestamp); `pausable` is the only boolean.
Missing numerical fields, including fields within `cpu` or `memory`, remain absent, never zero.
An unknown state reads as `unavailable`; an unknown agent or handle kind reads as `other`.

### Numerical wire policy

Writers send finite percentages from 0 to 100 inclusive: `cpu.percent`, `cpuPercent`,
`committedPercent` and `memory.usedPercent`. Session CPU is a share of the whole machine, not a per-core percentage.
Percentages retain binary64 measurement precision, with no extra wire rounding; clients may
format them for display without changing the reading.
`processes` and `handles` are integers from 0 to 2147483647; `cores` is 1 to 2147483647.
`ageMs`, `staleAfterMs` and every byte count are integers from 0 to 9007199254740991 inclusive
(the largest exactly interoperable JavaScript integer). Fractional ages, counts and bytes are
not sent. Unknown, nonfinite or out-of-domain figures are omitted, never clamped or zeroed.
Record decoding checks representation and finiteness only, not these domain limits;
the host mapper enforces this writer policy before serialization.

The PWA record reader receives already-parsed JavaScript numbers. Beyond the writer's
interoperable integer range, distinct Int64 tokens may become the same Number, and a
value accepted by C# may be omitted by the PWA's representation guard. Lossless ingress
is separate work; this slice does not relax that guard or alter the writer policy.

Also not in v1 of this record: disk growth per session. Process I/O write bytes are not retained disk
size and a recursive workspace scan per tick is not allowed, so the field is absent until a
metadata-only measure is agreed (a later change adds `workspaceBytes`, sampled at most once a
minute, with `measuredAt`). A client never infers it.

### Attribution rules

1. The root is `ISessionSource.ProcessOf`'s PID plus start time. A PID whose start time differs
   is a different process: its tree is dropped and the session reads `partial` until rebound.
2. One process snapshot per tick is shared by all sessions; no per-session scan and no second
   discovery loop.
3. A descendant belongs to the nearest registered session root above it. A nested session
   registered on its own owns its subtree; the outer session does **not** count it. A process
   counts once.
4. A root that exits mid-sample: the session reads `unavailable` for that tick, its last figures
   are not repeated. If its children outlive it they go to `unattributed` until the host rebinds.
5. An unknown parent (it exited, its PID was reused) ends the walk there. The process is
   `unattributed`, never attached to a guess.
6. Overlapping trees (two roots claiming one process): the process goes to the root that started
   first; equal start times go to the lower session id.
7. CPU is a counter delta between two snapshots. A counter that went backwards, a start-time
   change, or the first sample omits the figure for that tick.
8. Sampling runs at low priority, can be cancelled, keeps at most one previous snapshot, and a
   sample still running when the next event arrives is not queued: the event reuses the last one.

### Limits and refusals

A record is at most 64 KiB as sent. A client that sees `state: "stale"` or `unavailable` shows
"no figure", not zero. The relay channel is cleared by the owner as linked above. The host offers
the relay `load` capability and local `load.get` when `load.enabled` is true (boolean, default `true`, beside
`launch.transfer.serve` in [host-config.md](../host-config.md), per the
[owner-approved default-on amendment](https://github.com/danswett/agent-bridge/issues/1871#issuecomment-6790914065)).
A person can turn it off; disabled requests and local-pipe subscriptions remain unsupported.
No new sampling loop, HA dependency or client-side age calculation is introduced.

## 2. Session move (#1146, fleet #22)

v1 is **handoff, then fork and resume on another machine**. Only an **ended** session may be
forked: idle, paused and working sessions are refused (`session-running`), and a live move is a
later phase. It extends
[v1-transfer.md](v1-transfer.md): same signed `session.transfer`, same sealed blob, same new
session id. The original is left untouched (ui.md 6.6.2 rule 3 says it "stops taking answers": Creative's
amend slice below must drop that); a move that the person wants as a move ends the original
afterwards, which the app asks and the host does not decide.

### What is signed

The target is an untrusted carrier, so the source acts only on the signed command body
([v1-transfer.md](v1-transfer.md)). This note adds two optional fields to that body, after
`to`, in this order: `moveId` (the manifest's) and `withWorkspace` (`true` only when the person
asked). The person's device signs them. The source adds the workspace part only when the verified
body says `withWorkspace: true`, and takes `moveId` for the manifest and the telemetry from the
same body. Any `moveId` or `withWorkspace` the launch request carries is advisory: the target takes `moveId` from the manifest and refuses with `manifest-mismatch` when the launch request's `moveId` differs. The manifest has no `withWorkspace`: the part exists exactly when `workspaceChanges` is present, so `withWorkspace: true` with no `workspaceChanges` (not a git repository) is not a mismatch and the launch says `workspace: "none"`, while `withWorkspace: false` with a patch present is a `manifest-mismatch`. The target checks this after it unpacks the manifest and before it starts anything. A body without them is today's command and gets no workspace part. They count toward
the 2048-byte body bound.

### Handoff package

The blob stays a zip. It gains a first entry `handoff.json` (a [HandoffManifest](#handoffmanifest))
and, optionally, a second part. The installer's entry allow-list in v1-transfer.md gains
`handoff.json` and `workspace.patch` and nothing else; P2 changes it. An older target refuses
the unknown entries and the move is `refused`, never half-applied.

1. **Session files (always, as today):** the agent's own session folder or transcript. No
   credentials, ever.
2. **Workspace changes (optional, second):** `workspace.patch` only; its description is the
   manifest's `workspaceChanges`, there is no separate `workspace.json`. Only when the signed
   command says `withWorkspace: true` and the workspace is a git repository.

### HandoffManifest

| Field | Type | Notes |
|---|---|---|
| `version` | `1` | |
| `moveId` | string | 16 random bytes, hex. Ties the steps in [§ Telemetry](#telemetry) together |
| `agent` | string | The session's kind, as the launcher names it |
| `model` | string? | As the agent reports it; the target may not offer it and then says so (`refused`) |
| `session` | string | The source session's id |
| `workspace` | string? | The workspace *name* (never the path) |
| `files`, `bytes`, `sha256` | number, number, string | Of the **session files only**, not of the zip (a zip cannot hold its own hash): the entry count, their total uncompressed bytes, and the SHA-256 (base64url, no padding) over the entries in name order, each as its name, a zero byte, then its content. `session.transfer`'s own `size` and `sha256` still describe the sealed zip |
| `workspaceChanges` | object? | Present when the person asked and the workspace is a git repository, even if the patch was dropped (then `truncated` is `true`, `patchBytes` is absent and there is no `workspace.patch`): `{ branch, baseCommit, patchBytes, untracked, skipped, truncated }`. `branch` and `baseCommit` are names and hashes; `untracked` and `skipped` count files, and an untracked file's body is in the patch as an added file. A count that is not known is absent, never `0`. `baseCommit` is the commit the diff is against, even when it was never pushed (then the target cannot have it and the part is `not-applied`). Symlinks are recorded as the link and never followed; submodules appear as their commit hash only |

### Workspace changes

* `workspace.patch` is `git diff --binary` of the tracked changes, plus untracked files that are
  not ignored, against `baseCommit`. At most **5 MiB uncompressed**; over that the part is dropped whole and
  `truncated` is `true`, never cut mid-file.
* A file the host would not put in a transcript is not put here: ignored files, `.env*`,
  `*.pem`, `*.key`, anything under `.git`, and any file the host's secret scan flags. The host
  names how many it left out in `workspaceChanges.skipped` (count only).
* The target applies it in a fresh worktree on the named branch only if it already has
  `baseCommit`; otherwise it does not apply it and the launch says `workspace: "not-applied"` with the reason
  code. If the named branch already exists on the target, the worktree uses a new branch name
  and says so in the reason; an existing branch is never overwritten. The session starts either
  way.
* Never pushed to a remote by the host.

### Outcomes

As a launch's, plus on `launched`: `transfer.workspace` is `"applied"`, `"not-applied"` or
`"none"` (one spelling everywhere). `workspace-base-missing` and `workspace-too-large` are never
refusals: they are the `reason` beside `"not-applied"`, and the session still starts.

Every refusal carries a stable `code` beside the plain words (the words stay, and the UI's words
in ui.md 6.6.2 map from the code):

| `code` | Means | ui.md word |
|---|---|---|
| `session-not-resumable` | The source cannot resume that session (no files, wrong agent) | |
| `session-running` | The session is not ended (idle, paused or working) | |
| `session-changed-while-packing` | Its files changed while the source packed them | |
| `too-large` | Over the size limit; see v1-transfer.md | |
| `busy` | Two other packs are already running | |
| `no-matching-agent` | The target has no launcher for the agent | "No agent" |
| `workspace-required` | The launch named no workspace | "No workspace here" |
| `hash-mismatch` | The blob's hash did not match | |
| `manifest-mismatch` | The launch request's `moveId` or `withWorkspace` disagrees with the manifest | |
| `blob-expired` | The relay store dropped the blob | |
| `target-full` | Afterwards only: the target is at its session limit | "Can't take more" |
| `timeout` | A step did not finish in time | |

A blank ui.md word is Creative's to fill in the amend slice.

## Telemetry

One record per move. The **target** host is the record of truth: it writes steps 1, 4 and 5,
and the source returns steps 2 and 3 (their `at` and `ms` on the source's clock) in the
`session.transfer` result as an optional `steps` list, which the target merges. The source keeps
no record beyond its `host.log` line. The target keeps the merged record for 30 days and sends
it, content-free, over the relay channel to the signing person's device (`by` in the command)
and, if the owner set `telemetry.collect` to `true` in host settings (default `false`, beside `load.enabled`), to the SRE collector. No other device is sent it or may ask for it.

### MoveTelemetry

| Field | Type | Notes |
|---|---|---|
| `moveId` | string | As in the manifest |
| `from`, `to` | string | Device ids (32 hex) |
| `session` | string | Source session id |
| `outcome` | `"launched"` \| `"online"` \| `"refused"` \| `"failed"` \| `"timeout"` | `online` is the last step reached |
| `reason` | string? | `refused`: the refusal `code` from the table above. `failed`: `blob-expired`, `hash-mismatch`, `session-changed-while-packing` or `launch-failed` (the target's launch did not start). `timeout`: `timeout`. Absent for `launched` and `online` |
| `steps` | Step[] | In the order below; a step not reached is absent |
| `bytes` | `{ session, workspace }` | Bytes pushed |

A **Step** is `{ name, at, ms }`: `at` the time on the host's clock, `ms` the time since the
previous step (0 for the first). The five names, in order:

| `name` | Taken by | Means |
|---|---|---|
| `handoffRequested` | target | The command to hand off was sent to the source |
| `handoffConfirmed` | source | The source accepted, and finished packing |
| `artifactsPushed` | source | The blob is in the relay store |
| `newLaunched` | target | The new session's process started |
| `newOnline` | target | The new session answered its first `sessions.list` entry |

The total is `newOnline.at` minus `handoffRequested.at`, **both from the target's clock**; the
source's `at` values are for display and its `ms` values are what the source measured. A client
does not subtract across hosts.

Targets for the first release (not claims): `handoffRequested` to `handoffConfirmed` under 30 s;
`artifactsPushed` under 2 min per 100 MiB.

## 3. #1142: launch options

Already offered: `launch.options` ([v1-launch.md](v1-launch.md#launchoptions)) returns, per
launcher the host really has, the models, efforts and contexts it accepts. The gap #1142 names is
on the Home Assistant side only: the `select` entities show the selected agent's list. This
contract changes nothing in `launch.options`. A builder who wants the HA sensor reads
`launch.options` and publishes `{ agent: { models, efforts, contexts } }`, refreshed when `launch.options` changes and at host start, not on a timer; whether HA is still the surface is for #1587.

## Owners and slices

| Slice | Owner | Needs |
|---|---|---|
| Contract (this note) | Engineering | |
| P1 sampler and `load.get` | A new builder SRE places | This note and `vectors/machine-load.json` |
| P2 manifest, workspace part, step timestamps | The same builder, after P1 | §2 |
| Placement trigger from the load feed (fleet #205) | Migration | P1 |
| Amend ui.md 6.6.2 to a copy | Creative | §2 |
| Collector for telemetry | SRE | `MoveTelemetry` |
