# Local API: the host's pipe

How a desktop app on the same machine talks to its Bridge Host: the
[v1 sessions](v1-sessions.md) and [v1 usage](v1-usage.md) protocol, unchanged, over a
local connection instead of a relay channel, plus a few management ops only this
connection reaches. Implemented by `AgentBridge.Local` (server and client) and
`AgentBridge.Host` (`LocalApi`, `HostControl`). Why it looks like this:
[app-windows.md](../app-windows.md#local-api-a-named-pipe-owned-by-the-host).

## Command-line doors

`agent-bridge-host sessions [--cursor <next>]`, `get <id>`, `watch [--json]`,
`usage`, `history <id> [--before <cursor>] [--limit <1..50>]` and
`reply <id> <request-uuid> "<text>"` take `--profile <name>` (default `default`).
They say `hello`, then use `sessions.list`, `session.get`, `sessions.subscribe`,
`usage.get`, `session.history` and `session.reply` on that profile's pipe.
Reads print the host's JSON (`--compact` for one line); list/history return one page.
Watch keeps its event-per-line output and exits nonzero on disconnect or an event gap.
Reply returns 0 only for `delivered`, 4 for refused/stale/busy, and 3 for unconfirmed;
retain the request UUID when checking an uncertain reply, never retry with a new UUID.
The host still enforces caller permissions; agent sessions cannot reply or read history.

Only when no host is listening do sessions/get/watch/usage retain their offline readers.
Agent-home overrides apply only there; a running host owns its roots and usage refresh.
Explicit `--read-root` remains an isolated offline sessions/get read; other verbs refuse
it. History, reply, and cursor continuation require the host. A refusal or a
connection lost after connecting never falls back to local transcript reads.

## Endpoint

One per host profile.

| OS | Endpoint |
|---|---|
| Windows | Named pipe `\\.\pipe\AgentBridge.Host.<h>`, where `<h>` is the first 16 hex digits of SHA-256 of `<user SID>|<profile folder, lower case>` |
| macOS, Linux | Unix socket `<profile folder>/host.sock` (the folder is `0700`). If that path is too long for a socket address (over 103 bytes), `agent-bridge-<h>.sock` in `$XDG_RUNTIME_DIR`, or `$TMPDIR` on macOS (both the user's alone), where `<h>` is 16 hex digits of SHA-256 of the profile folder. If neither fits, the host runs without its local API and says so in its log |

The profile folder is `%LOCALAPPDATA%\AgentBridge\<profile>` on Windows and
`~/.agent-bridge/<profile>` elsewhere. An app finds its host from the same profile name;
nothing is advertised.

The name is not a secret. What keeps others out:

* The pipe's DACL allows the current user only and denies `NETWORK` (S-1-5-2). Its owner
  is the host's token owner: the user, or Administrators when an administrator runs it
  elevated.
* The host creates the first instance with `FILE_FLAG_FIRST_PIPE_INSTANCE`. If something
  already holds the name, the host exits rather than share it.
* The client connects, then reads the process serving the pipe
  (`GetNamedPipeServerProcessId`) and talks to it only if it runs as the client's own user,
  elevated or not (#9085). Not `CurrentUserOnly`: it compares the pipe's owner with the
  token's owner, which is Administrators in an elevated shell. While no host is listening it looks for the pipe again every
  25 ms until its timeout, holding no thread in between (`ConnectAsync` would spin on a
  thread-pool thread for the whole wait).
* For each connection the host reads the client's process (`GetNamedPipeClientProcessId`)
  and refuses it unless the process runs as the same user. An elevated process of that user
  is served; an unelevated one is refused by an elevated host. A process it cannot identify
  is refused.
* Every refusal is typed (#9085): `unverified` (the process could not be identified),
  `other-user`, `elevation-mismatch` (an unelevated process against an elevated host) and, client-side,
  `pipe-owner` (the pipe is served by another user, the serving user could not be read, or
  the connect was denied, as when an unelevated command line meets an elevated host). `send` prints
  `send: not sent; refused <code>: <reason>`; nothing left the caller.

One host runs per profile: `serve` holds `<profile>/host.lock`, and a second one exits
with code 3. On macOS and Linux a stopping host removes its socket file before it stops
listening, never after, so it cannot remove the file of a host started just after it.

If the TPM provider returns `NTE_DEVICE_NOT_READY`, `serve` keeps that lock and retries
the original key after 1, 2, 4, 8, 16, then at most 30 seconds, without replacing it
or choosing software storage. While waiting, the pipe answers every request (including
`hello` and `host.status`) with `ok: false`, `error: "TPM not ready (0x80090030)"`.
The app's existing connection state displays this error; Start sees the host as alive,
while Stop/update explicitly refuse until readiness rather than claiming it stopped.
No identity, capabilities, credentials or actions are offered. The relay roster cannot
be authenticated until the original key opens; the host remains offline there.
Recovery closes the startup pipe and continues normal serving in the same process,
without a manual restart.
For a fresh TPM key, its reference is saved immediately after native creation, before
public-key export or secondary provider initialization; a not-ready retry reopens it.

## Framing

Each message is a 4-byte little-endian length, then that many bytes of UTF-8 JSON. A
message is at most 65,519 bytes, the plaintext limit of one Noise transport message, so
every op fits either transport unchanged. A larger length, or JSON that is not one of the
shapes below, closes the connection.

There is no Noise handshake: both ends are on one machine and checked by the OS, and
anything that could read the pipe as this user could read the device key and the
transcripts directly.

## Messages

The same shapes as a relay channel (v1-sessions.md, Channel framing):

```json
{ "id": 7, "op": "session.answer", "data": { ... } }
{ "re": 7, "progress": { "stage": "received" } }
{ "re": 7, "ok": true, "result": { ... } }
{ "re": 7, "ok": false, "error": "why" }
{ "ev": "session.upsert", "seq": 12, "data": { ... } }
```

An error response may also carry `inTurn`, the ids of the sessions whose turns refused the request (#9044;
today only a refused `host.stop` for an update). It is additive and optional: `error` is the same with or
without it, and an older app reads only `error`. Session ids only, never titles. A client reads it whole or
not at all: absent, empty, or holding anything but non-empty strings, it is unknown, never "no session in a turn".

A progress frame (`re` and `progress`, no `ok`) comes only for a `session.reply` or
`session.answer` that asked for it with `"progress": true`, always before its response, and
never completes the request ([v1-sessions.md, Progress](v1-sessions.md#progress)). In C#,
`CallAsync` and `RequestAsync` take a `progress` listener for them. The listener is let go as its response arrives, so a progress frame that comes after the response (from a host that breaks the rule above) reaches nobody, on the pipe and on a relay channel alike.

The first request must be `hello`. Every v1 op and event works as on a relay channel,
served by the same `SessionService` and `UsageService`, except `push.*`: Web Push is for
devices that reach the host through the relay (`push` is not in hello's capabilities
here). Hello's capabilities on the pipe add `host.manage` for the app, and are cut to
reading for a process inside an agent session ([below](#who-may-manage-the-host)); every caller's also lists `agent.send.attachments` (#7679).

`load.get` `{}` answers only what launch admission reads (#2982): `state`, `ageMs`, `runQueueAvg` and `staleAfterMs` ([MachineLoadFigures](v1-machine-load.md#the-local-pipes-load)). No session list, nothing per session, no CPU or memory totals and no sample time: the full [MachineLoad](v1-machine-load.md#machineload) stays on the relay, where the owner cleared it (#1150). A stale or unavailable sample has no `runQueueAvg`, never a 0. It is read-only, like `sessions.list`, and is served only when `load.enabled` is on. Every caller the pipe admits gets exactly these figures (the app, the host's command line, a process inside an agent session, and anything else of the user's); a script credential is refused it, as it is every op but `fleet.list`, `fleet.find`, `agent.send` and the fleet launch. `load.subscribe`,
`load.unsubscribe`, `load.update` and the `load` capability remain relay-only.

Attachments differ in size only. The pipe is a direct path (design §4.6): its bytes cost
the relay nothing, so hello offers `sessions.attach.direct` with `sessions.attach`, and
`attachment.chunk` takes files up to 100 MiB, not 256 KiB. The host writes one over
256 KiB to its private `incoming/` folder as it arrives rather than holding it in memory.
`sessions.attach.blob` is never offered here: the relay's blob store is for devices that
reach the host through it.

A refused client receives one event, then an error response to its first request, then
the connection closes:

```json
{ "ev": "local.refused", "seq": 1, "data": { "reason": "the host runs as administrator and this process does not; ...", "code": "elevation-mismatch" } }
```

## Who may manage the host

`host.launchFolder` (also its capability) is local-App-only, with fresh caller checks.
`{}` previews `{ "path", "baseline" }` without writing. Exactly those fields plus
`"confirmed": true` and a request UUID approve the configured worktree parent as the
live default workspace and open Copilot there in `ask` mode. Changed settings,
roots, aliases and links are refused; permission defaults and CLI config stay unchanged.
The person then answers the CLI's question on Launch: the local-only `"remember"`
choice of `launch.trust.answer` selects Copilot's persistent option, with the same
full-screen and fresh-authority checks. Ordinary Trust remains session-only.

`host.agents.fleetRoleLaunch` reads with exactly `{}` or sets with exactly
`{ "value": { "enabled": bool, "livePerMachine": 1..60,
"launchesPerCallerPerHour": 1..60, "leadRoles": ["Chief"] } }`.
The result is `{ "value": <current policy> }`, read afresh from
`agents.fleetRoleLaunch` in the receiving profile. Absent means off with caps 6/3
and no lead roles; malformed configuration is refused, not reported as a default.
All four fields are required for a write, with 1..16 unique valid role names.
Only a freshly classified local App connection without any agent/script credential
may set it. A local Agent connection with a live session read credential may read
only; revoked credentials never become person authority. Person authorization
is checked again immediately before writing. Scripts, the host CLI,
unknown callers and remote channels are refused. Changes preserve other settings
and log the local-app action. No UI, remote setting route or launch/end ingress
is added; reading or setting this foundation grants no launch authority.

`host.agents.switches` (Phase 1, #6382) sets this machine's agent switches and, optionally, its role catalog for the
Windows app's Settings > Agents on every host, as `manage.agents.set` does from another device
([v1-sessions.md](v1-sessions.md), "Agent switches"): data `{ "args": <that press's args>, "roles"?: "<catalog JSON text>" }`,
the same parse, catalog binding (`rolesSha256`), Phase 1 gate and write, answering `{ outcome, reason, detail }`. Only a freshly
classified local App connection without any agent or script credential may call it, checked again just before writing.

`host.fleet.roles` (#6862 N8b) reads the [role catalog](../host-config.md#role-catalog-fleetroles) with exactly
`{}` or replaces it whole with exactly `{ "roles": { "<class>": { "kind", "agent", "models", "handover", "brief" } } }`.
The result is `{ "roles": <fleet.roles as config.json holds it, {} when absent>, "problem": <why it would not load, or null> }`.
A set is checked by the rules the host loads the catalog with; an invalid catalog is refused with that
reason (`refused: fleet.roles: ...`) and nothing is written. A valid one is written under the
`config.json.lock` lease, beside and moved over, keeping every other setting, and one host-log line
records the change. Only a freshly classified local App connection without any agent or script
credential may read or set it, and that is checked again just before writing; agents, the host CLI and
other callers are refused with `person-only`, and script credentials and remote channels are refused too. The Windows app's
Settings > Role catalog uses it.

`launches.status`: exactly `{ "request": "<guid>" }`; `launches.list`: optional
`{ "since": <minutes> }` (default 15; integer 0-43200). Pipe-only reads, agents included;
script-credential restrictions are unchanged. Result: one row or at most 128 rows with
`request`, `outcome` (`started`, `starting`, `unconfirmed`, `failed`, `refused`, `busy`,
`unknown`), `session` (16 lowercase hex or null), `permissions` (`ask`, `allowAll` or null),
`registered` (ordinal live full-ID match only), `time` (UTC ISO). No launch, stop or approval.
A UUID retained for multiple principals reads unknown, never another principal's first match.
See [host CLI status](../host-launch.md#host-cli-read-launch-status).

`host.meter` (B1, [#7696](https://github.com/danswett/agent-bridge/issues/7696)): exactly `{}`. A pipe-only read, agents included,
never offered over the relay. The result is counts since this host run started, never content:
`{ "schema": 1, "since", "at" (UTC ISO), "elapsed" (seconds since this host run started, on its monotonic clock), "allocatedBytes", "collections": [gen0, gen1, gen2],
"calls": [{ "verb", "count" }], "timers": [{ "owner", "created", "fired" }] }`. `calls` counts every op on the local pipe and
the relay by its name; a name that is not an op's shape, or past 256 distinct names, counts as `other`. `timers` counts the timers
made on the clocks the host composition hands out (more components are moved onto it as efficiency slices land), by the owner
name the composition gives. `agent-bridge-host meter [--profile <name>]` prints it as one JSON line (exit 6 when the host does not
answer). With `--window <seconds>` (1-86400) it reads it at the start and end of the window and prints rates instead:
`{ "schema": 1, "from", "to", "windowSeconds", "calls": [{ "verb", "perHour" }], "timers": [{ "owner", "createdPerMinute",
"firedPerMinute" }], "allocatedBytesPerSecond", "collectionsPerMinute": [gen0, gen1, gen2] }`, each over the window's `elapsed` and
only names that grew, less the end read's own `hello` and `host.meter` (or `other`, where the name cap put them); a host restart, or its wall clock moving more than 2 s or 5% against `elapsed`, during the window, or a `to` not after `from`, gives no rates (exit 6). A host from before `elapsed` omits it: the
one-shot read prints it without, and `--window` exits 6 at once, before waiting, asking for a host update. Run it beside quality's `efficiency-baseline` over
the same window for a slice's before and after numbers.

`host.workspace.fleetWorkers` reads or changes the stored fleet-worker tick for one
approved workspace. Its data is `{ "workspace": "<approved absolute path>" }`, with
optional `"fleetWorkers": true` or `false` to set it. No other keys are accepted.
The result is `{ "workspace": "<expanded path>", "value": false, "defaultValue": false }`.
The default is off; the boolean is stored as `fleetWorkers` on that entry in
`launch.workspaces` in `config.json`, preserving other settings. A string entry is
converted to an object only when changed. Each actual change writes one host-log
audit line naming the workspace index, old and new values and local-app caller.
Every call requires a freshly classified local app on the pipe, without an agent
credential. Agents, other processes (including the host CLI) and remote channels
are refused with a reason. This slice adds no app view or launch-policy enforcement.

`host.workspace.add` approves a folder for launching, so the app needs no terminal; it is the
same check as `agent-bridge-host workspace add` (`WorkspaceApproval`). Its data is exactly
`{ "path": "<absolute path>", "label": "<optional>" }`: the exact folder only. The result is
`{ "result": "added", "label", "path", "restartRequired": true }` or `{ "result": "refused", "code" }`,
the code one of `not-a-path`, `missing`, `system-folder`, `not-git`, `already-approved`,
`label-in-use`, `too-many`, `unwritable`, `not-local` (a network share, or a drive that is not a
fixed one of this machine), `busy` (the config file was being changed elsewhere for 10 seconds; try
again), `invalid-request` or `config-unreadable`; no text from the
request comes back. Workspaces are read when the host starts, so a new one applies after a restart.
It is a person's act: a freshly classified local app without an agent credential. An agent, another
process (the host CLI included), a script credential or a remote channel is refused with
`person-only`. Every outcome writes one host-log audit line. Capability `host.workspaces`, in hello for the app only.

`host.workspace.list` and `host.workspace.remove` (#2694, the host half of the Settings launch-folder editor) let the person see the approved
folders and remove one. `host.workspace.list` takes no data and answers `{ "result": "listed", "workspaces": [{ "path", "label", "isolate" }], "baseline" }`:
the folders as `config.json` holds them (one that has gone away is still listed) and a `baseline`, a hash of that whole list, so any added, removed
or changed entry changes it. `host.workspace.remove` takes exactly `{ "path": "<absolute path>", "baseline": "<the baseline the person saw>" }`: the
exact folder only, never one below it. The result is `{ "result": "removed", "label", "path", "baseline": "<the new one>", "restartRequired": true }` or
`{ "result": "refused", "code" }`, the code one of `stale` (the list changed since the person looked: nothing is written, and the person's draft is kept
for them to review), `not-approved` (the folder is not on the list), `not-a-path`, `unwritable`, `busy`, `invalid-request` or `config-unreadable`. A
removal keeps every other setting and folder as written. Nothing is approved, trusted, restarted or launched; a removal applies after a restart. Both are
a person's act, refused with `person-only` as `host.workspace.add` is, and every `remove` outcome writes one host-log audit line. Capability `host.workspaces`, in hello for the app only.

`launch.trust.answer` is App-only: `{ "request": UUID, "question": id, "choice": "trust" | "remember" | "quit" }`.
It needs fresh App ancestry with no agent/script credential before every key, never a CLI or agent
claim. It needs no relay or remote-trust setting; read-only and exact-screen verification remain.
Only that caller is offered `launch.trust`; see [folder trust](v1-launch.md#folder-trust).

`host.roster.pin` (#3450, same-PC trust) takes exactly `{ "account", "generation",
"genesis", "heads", "device" }` from the signed-in app's own verified roster and answers
`{ "state": "pinned" }` or a closed refusal code (`pin-exists`, `account-mismatch`,
`genesis-mismatch`, `heads-missing`, `not-person-device`, ...). Null values and malformed shapes
return `invalid-request` before any fetch. The same caller rule applies: a freshly classified
App on a LocalChannel without agent or script credentials; everything else is refused before any read.
An existing pin refuses before the relay is asked. Account replacement invalidates pending handoffs
and shares a gate with the final account check and pin commit. In observe mode, success immediately
populates the serving reader from the fetched, verified roster without a restart; in off mode,
it writes the pin without feeding the reader or activating roster-based fleet membership. A failed observe-mode
readback returns `pin-readback`, including later handoffs while the reader's latest pin verification
remains failed. The writer's capSign gate still applies.

Design §6.3 invariant 13: no session the bridge launched, nor any agent process, may stop or
restart its host. On 2026-10-15 an agent ran `agent-ha-bridge restart`. The new daemon took
that agent for an unaccounted process, held discovery, and every resumable session vanished
from the phone. The pipe admits any process of the user's at the host's elevation, so the
host also asks *which* process each request comes from, op by op:

| The caller | How the host tells | May |
|---|---|---|
| **Inside an agent session** | The connecting process, or any process it descends from, is a live session's own process (by id and start time, so a reused id does not count), one a launch started, any agent CLI found running (Copilot, Claude, Codex, including under Node or Bun), or an executable named `copilot`, `claude`, `codex` or `agency` | Read: `hello` (offering only `sessions.read` and `usage`), `sessions.list`, `session.get`, `sessions.subscribe`, `usage.*`, `launch.options`, `load.get` (the four figures only, [v1-machine-load.md](v1-machine-load.md#the-local-pipes-load)), `load.read` (a machine's whole load record, [v1-machine-load.md](v1-machine-load.md#loadread-the-users-agents-read_machine_load)), `host.status`, `host.subscribe`, `host.roster.stats`, `host.proof` (where answered). Everything else is refused: `refused: this connection is from pid 4120, inside the copilot session 1a2b3c4d (pid 3112); …`. That includes `session.history` (`…; reading a session's history is for the person, from the app or a phone`, [v1-history.md](v1-history.md#security-and-authorization)) and `sessions.focus` (`…; telling the host the person is using the app is for the person, from the app or a phone`): a device in use holds back the person's pushes ([v1-sessions.md](v1-sessions.md#while-the-person-uses-a-device-1190)) |
| **The app** | Not inside an agent session, its whole ancestry read, and its executable is, outside an installation, `AgentBridge.exe` (the app) in the host's own folder, which is how the app ships; in an installation, only the app of a folder the installation names ([below](#the-app-in-an-installation-that-uses-slots)), not the one beside the host as such, and none when it names none | Everything, `host.manage` included; the script credential ops (`scripts.add`, `scripts.revoke`, `scripts.grant-fleet`, `scripts.revoke-fleet`, `scripts.list`, `scripts.confirm`) only with the confirmation `scripts.confirm` issued on this connection (below) |
| **The host's command line** | Not inside an agent session, its whole ancestry read, and its executable is this host's own (`agent-bridge-host`, as `migrate` and `rollback` run it) | What anything else may, `session.launch`, `session.rename`, `session.title`, `agent.adopt`, `agent.revoke`, `scripts.list` (read only; it no longer changes script credentials), and `host.restart`, which a migration and a rollback need to hand the hook spool over and back ([migration.md](../migration.md)). Nothing else the app may |
| **Anything else of the user's** | Neither, a process that could not be traced, or one whose ancestry could be read only in part (an agent may be above what was read) | The sessions ops as before except `session.rename`, `session.title` and `session.launch`; `load.get` (the four figures only); `load.read`; `host.status`, `host.subscribe`, `host.roster.stats` and `host.proof` (where answered); not the other management ops (`only the Slipgates app beside this host may stop, restart, sign in, change settings or read the relay account`) |

#### The app in an installation that uses slots

Both the caller classification above and the reporter exception below take "the app" to be
`AgentBridge.exe` of any folder the slot pointer names (`SlotLayout.NamedEntries`): its Current
slot unless a kept verification there does not match it (a Current with no kept verification is
accepted, and the host logs it), and its Previous slot once verified, so the app of the slot just
switched away from is still the app. When the pointer is damaged or unreadable, names no usable
folder, or cannot be read with certainty, it is the app the launcher falls back to,
`current\AgentBridge.exe` (not a link), and the host logs one line saying why. The exception:
when Current is refused because its kept verification does not match and no Previous is usable,
no app is trusted, since the launcher verifies that slot again in full and starts `current\`
only if that and a repair fail; once the slot is verified again it is trusted.

The `host.agents.fleetRoleLaunch` read exception above also applies to a live
session read credential; it never permits an agent to change settings.

`host.update.report` has a reporter-only exception: the canonical `AgentBridge.exe`
beside this host may report over its own local connection even with agent ancestors
or an incomplete parent chain. The pipe's same-user and same-elevation checks still
apply, and the connecting process's own full executable path must be known and match; an app
somewhere above another executable does not qualify. This never changes the caller's
person classification or permits `host.update.depart`, management or Install presses.
In an installation that uses slots, "the canonical `AgentBridge.exe`" is the app as
[the app in an installation that uses slots](#the-app-in-an-installation-that-uses-slots) defines it;
only the ancestry exception here is the reporter's own.

`session.launch` checks caller classification afresh. An untraceable caller is refused
with `untraceableCaller` and audited as `unknown:local`, without trusting identity fields
in the request. These records share the bounded refusal-audit window; if the audit
cannot be written, the launch stays refused with `auditUnwritable`.

The ancestry is read when the connection is accepted (`GetNamedPipeClientProcessId`, then one
process snapshot for every parent and its executable's name, with start times checked so a
parent id given to a later process ends the chain). A parent that has gone ends it as well, at
its natural end; one that is there but cannot be read leaves it incomplete, and what was read
still counts. It is matched against the agents the host knows: afresh for every management op,
so a session found after the app connected counts, and at most every 5 seconds for the sessions
ops, which an attachment upload sends thousands of in a row. Each refusal is logged.

`agent-bridge-host`'s own commands that change its config or its Home Assistant token, sign it
in, or migrate the machine or roll it back (not a dry run), refuse in the same case, from their own ancestry: on Windows the snapshot, on Linux
`/proc`, on macOS one `ps` listing. They refuse as well when that ancestry cannot be read in
full (fail closed). Every session a launch starts has `AGENT_BRIDGE_SESSION` in its environment
too, which survives a process started detached from its parent
([host-config.md](../host-config.md#approving-a-workspace-at-the-machine)).
Script credential changes are app-only: the host refuses `scripts.add|revoke|grant-fleet|revoke-fleet` from a command-line caller.

The app does not go round this. Asked to stop or restart a host that answers no, it reports the
refusal and ends nothing (it ends a host only when the host does not answer at all). Its install,
update and uninstall hooks, which Velopack runs for whoever starts `AgentBridge.exe` with their
arguments, leave the host, its logon task and the app's registrations alone inside an agent
session or an ancestry that cannot be read in full, and say so in the app's log.

**What this is not.** Every process here runs as the same user, so this is not a security
boundary, only a safety rail, like agent-ha-bridge's (an agent token and an instruction not to
restart the bridge). Anything running as the user can read the device key and `config.json`,
write the file directly, end the host from Task Manager, copy a program to the app's name, or
start one through Explorer or a scheduled task so that it descends from nothing an agent
runs. What it stops is the obvious door: an agent following an instruction to restart its
host, or doing so by mistake. An agent that is determined to get past it, or malware, is not
stopped. Sessions acting as an agent rather than as the person (design §5.5) are #45 and #46.
On macOS and Linux the host cannot trace a socket client yet, so nothing there manages the
host, and there is no app there to do it.

**A lost parent is an accepted residual ([#8488](https://github.com/danswett/agent-bridge/issues/8488)).**
A parent that has gone, or whose id a later process holds, ends the ancestry complete, so a
process an agent started detached, whose agent-side parents have all exited, reads as started
from nothing. If it is the app beside the host, or the host's own program, it is classified as
the app or the command line. Reaching that takes the same user at the same elevation, and an
executable the check accepts staged where it accepts it. What still holds: a known agent, by id
and start time, or an agent CLI anywhere in what was read is an agent; an ancestry read only in
part is never the app or the command line; and `AGENT_BRIDGE_SESSION`, which survives
detaching, still refuses the host's own commands and the app's install hooks, which read it in
their own process (the pipe cannot read a caller's environment). So invariant 13
is not proved for detached callers. Denying every vanished parent would refuse installers,
aliases, the updater and desktop or service launches without a matrix of them, so it is not
done here. A future fail-closed or positive-person check (C1) is not waived by this note
([verdict](https://github.com/danswett/agent-bridge/issues/8488#issuecomment-7869287662)).
Tests pin the current behaviour: `LocalPipeTests` and `CallerGuardTests`.

**The restart exception: the host's own command line may restart it.** `agent-bridge-host migrate`
and `rollback` must restart the host to hand agent-ha-bridge's hook spool over and back
([migration.md](../migration.md)), and they are run by a person, from a terminal of their own.
So a caller that is this host's own executable, beside it, with its whole ancestry read and no
agent in it, may call `host.restart`, `session.rename`, `session.title`, `agent.adopt`, `agent.revoke` (below),
but no other app-only op. It is the same rail as the
app's: the same ancestry check refuses it inside an agent session, and the commands themselves
refuse first, with exit 4, before reading anything. A copy of the program elsewhere, or one whose
ancestry is read only in part, is anything else of the user's; so is the runtime copy session consoles
and headless keepers run from ([host-launch.md](../host-launch.md)), which gains no app-only op. An agent that starts the program
detached from itself gets past this as it could past the app's check; restarting is the only
host-management op it gains.

**The switch exception: the installation's update observer may restart it for a switch.** The root
observer of a no-restart update ([no-restart-update-architecture.md](../design/no-restart-update-architecture.md),
section 5 step 3) is the installation's own root launcher, `agent-bridge-hostw.exe` beside `Update.exe`. With its whole
ancestry read and no agent in it, it may call `host.restart` carrying `switch` (`{"transaction","generation"}`) and
read `host.proof` (below, #8403), and nothing else. The host still leaves only once it has written that switch's baseline, which it writes only for the
installation's own pending transaction (`update-txn.json`: that id and generation, pending health).

## Person-set display titles (`session.title`)

The local app and person-invoked host CLI may send `{ "id", "title" }` to `session.title`;
blank clears. The result is `{ "id", "displayTitle" }`, with `displayTitle: null` when cleared.
Fresh caller classification refuses agents, MCP children and credentialed script principals.
Unlike `session.rename`, a relay device of the owner's account may also call it:
with pin enforcement on, it needs a current person pin; with pins off, the relay must
list it as a person app (`app`, `pwa` or `phone`). While `agents.restrictions` is `off`
(#9067), another machine of the account may set one too: with pins on it needs a current
host pin, with pins off the relay must list it as a `host`. The service role and `test`
devices stay refused, and an unreadable setting counts as on.
See [the session-title contract](v1-sessions.md#sessiontitle) for validation, durable storage and
cross-device snapshots: the fleet name and the display title are separate.

## Person-set fleet names (`session.rename`, #1777)

| Op | Data | Result |
|---|---|---|
| `session.rename` | `{ "id": "<listed session id>", "name": "<fleet name>" }` | `{ "id", "name", "duplicateStatus": "present" \| "absent" \| "unknown" }`, after saving; empty/blank name clears |

Pipe only, local Windows app or host CLI only, with fresh caller classification on every call.
Agents (including their MCP children), untraced/partial-ancestry processes and relay channels
cannot rename. Missing sessions, missing/wrong-type fields and invalid names fail without writing.
After trimming, nonempty names must be 1 to 64 ASCII characters of `A-Za-z0-9 space _.+()-`.
The host durably saves `fleet-names.json` in its profile, keyed by session id; unreadable state
is an error, never an empty store. Titles, transcripts, `workspace.yaml` and folders are not sources.
This is the same-user host-state safety rail, not tamper-proof identity.
A headless (inbox-owned) session that its agent never named (an ACP Copilot takes no `--name`)
is listed with its fleet name as its `title`, so it never reads as its first prompt; the title a
person sets (`displayTitle`) still wins in clients, and other sessions keep their own `title`.

After caller and input validation, the host privately checks live local host-owned names and
its account-scoped registry before one durable save. Only its own machine/session pair is
excluded; normalized names match exactly and case-sensitively. A match is `present`; complete
views without a match are `absent`. Missing scope/registry, truncated live records, held local
discovery or an unreadable/timed-out check give `unknown`, never false absence. A known match
still gives `present`. The registry read has a monotonic two-second deadline, is cancelled
on timeout or caller disconnect, and late completion cannot change the result. Disconnect
during the check prevents saving. `unknown` does not prevent saving, but a failed save returns
the normal error, not a saved result or warning. No other session's name or identity is returned.
Older hosts omit `duplicateStatus`; clients must show that as unknown, not absent.
The Windows App Details control (#2519) discloses relay visibility before saving
an explicit public fleet label and shows the typed duplicate result after success.
Its draft starts blank; failed saves show no saved result. Missing or unrecognized
`duplicateStatus` reads as unknown. Host CLI disclosure remains separate;
lookup remains unverified.

At the Windows machine, open your own terminal (not an agent session), use
`agent-bridge-host sessions --compact` to find the running session's full id, then run:

```powershell
agent-bridge-host rename <session-id> "SG Quality Lead" --profile default
agent-bridge-host rename <session-id> "" --profile default
```

The second command clears it. The host must already be running; no restart is needed.
**Windows app steps:** on a current local session, open Details, read the public-label
disclosure, enter a public-safe fleet label and press Save label. Blank clears it.
Remote, read-only, unknown-agent or stale cards cannot save. The label is separate
from the session title; the host still classifies the caller afresh for the pipe op.
Registry publication, launch-time `fleetName` and host-linked resume carry-over are also follow-ons;
setting a name here does not yet make it discoverable through `fleet.find`.

## Fleet flags (`fleet.flags.set`, #6873)

`{ "messaging": "on"|"off", "relay": "on"|"off" }` replaces the profile's fleet flags record with the next version and answers it
(`{ "v": 1, "version", "messaging", "relay", "setAt", "origin" }`). Person-only: the app, or the host command line confirmed as the
person (`agent-bridge-host fleet flags set`); an agent, a script, a credentialed or a remote caller is refused `person-only`. Peers
learn it through `agent.fleet.flags` ([fleet-flags.md](../design/fleet-flags.md)). The app sets it from Settings > Fleet flags and
shows each host's own read from that host's hello, `machine.fleetFlags` ([v1-sessions.md](v1-sessions.md)); no read op is added.

## Script credential management (`scripts.add`, `scripts.revoke`, `scripts.grant-fleet`, `scripts.revoke-fleet`, `scripts.list`, `scripts.confirm`)

The local app only, with fresh ancestry checks and the host's confirmation; a same-user safety rail, not a security boundary.
The host command line is refused (it may only read `scripts.list`). An agent or credentialed connection, including a revoked one,
is never person authority. `scripts.add|revoke|grant-fleet|revoke-fleet` take `{ "name": "<script name>" }` and `"confirm"`, the value
`scripts.confirm` (`{ "op", "name" }`) returned on the same connection: random, used once, good for two minutes on the monotonic clock,
one outstanding per script, voided by any change to the script's credentials (see
[script-credentials.md](../design/script-credentials.md) section 5). `scripts.list` returns each script's name, scope, latest expiry,
live count, `launch:fleet` tick and, when it has authenticated since the host started, `lastUse`; never a token, hash, path or id.
`scripts.add` from the app may also carry `"task"` (such as `\Slipgates\dispatcher`), `"files"` (the extra files to pin) and `"shown"` (every file the person was shown, in pin order: the launcher,
the program, its script, then the extras): the host pins through the task reader and refuses unless the files it reads now are exactly `"shown"` (a task press with no
`"shown"` is refused). The host command line cannot bind a task. See [script-credentials-run.md](../design/script-credentials-run.md) sections 4 and 8.
See [host-config.md](../host-config.md#script-credentials-at-the-machine) for names, limits and exit codes. Add returns
`{ "id", "principal", "scope", "expiresAt", "path" }`, never a token. Revoke returns `{ "name", "revoked": true }` after removing both
rotations from the running and persisted store; an unknown name is an error. An `attempted` audit entry precedes each accepted press;
an audit failure refuses it. None of these ops is offered over relay.

## Agent principals: `agent.hello`

Windows only, pipe only; other hosts refuse it. An agent session holds a credential the host
issued for it (`abat1_` and 32 random bytes in base64url, 49 characters). The host stores only
the token's SHA-256 with what it is bound to (session, root process id and start time, scope,
expiry), in `agent-credentials.json` in the profile folder, so credentials survive a host
restart. A file that exists but can't be read stops the host issuing or accepting any: unreadable
is not empty.

```json
{ "id": 1, "op": "agent.hello", "data": { "token": "abat1_..." } }
```

It is accepted only when the token matches a live credential (compared in constant time), the
caller's ancestry was read in full, and the credential's root process, with the same start time,
is among the caller's ancestors. Anything else is refused, and a token presented from outside its
session is logged as `credential presented from outside its session`. `AGENT_BRIDGE_SESSION` is
never proof. The reply is
`{ "principal": "agent:<machine>/<session>", "scope": "read", "expiresAt": "<time>" }`; `expiresAt` is when this credential
stops being accepted unless renewed, below (additive: an older host sends none).

A token no live record holds is refused `refused: no live credential matches that token`, the same words whether the host
never knew it or knows how it ended: a caller learns nothing more. The host log line for that refusal adds the caller's chain
(pids and image file names) and, when known, how the record ended (expired, replaced at a resume, relaunch, adoption or
rotation, its process had ended, or revoked), its time, credential id and principal, never the token or its hash. Those
endings are the newest 256, kept in `agent-credentials-ended.json` beside the store: it admits nothing, and the store carries
on if it fails. If it can't be read at host start the list starts empty, so a refusal for an earlier ending logs the shorter
line. If it can't be written, new endings stay in memory and are logged in full; a later write that succeeds saves the whole
list (still the newest 256), and what no write has saved is lost when the host restarts. When the token's session record is
still held and unexpired and its bound session process has ended, a hello that passes the ancestry check is refused
`...: the session's process has ended` and the record removed. An expired record is removed first, and a record may already
be gone (issuing a session credential removes those whose process has ended, as does the next request on that session's open
connection that checks its credential): the answer is then `refused: no live credential matches that token`. A hello whose
bound session process the host only cannot read is refused `...: the session's process could not be read` and the record kept.

A script credential (`kind` `script`) refuses an agent in its caller's ancestry. Unbound, it needs
that ancestry read in full, so a scheduled task (SYSTEM service host) is refused. The app's
confirmed `scripts.add` press can bind one with `task`, `files` and `shown`, as above; the host
command line cannot bind a task. The Windows host uses `WindowsScriptTaskReader` to pin an
administratively locked, `InteractiveToken` task and its files, refusing if the pinned list
differs from what the person was shown. A bound credential is accepted only with the
Scheduler-reported engine of a running instance of that task (same pid and start) among the
ancestors, read in full up to it, and the task and files unchanged and writable only elevated.
Those checks and the ancestry read run again at `agent.hello`, not just at connect
([design/script-credentials.md §6](../design/script-credentials.md#6-limits-and-what-holds-them), rule 3).

This is a safety rail, not a boundary: a same-user process that spoofs its parent or joins the
session's Job object gets through (design/agent-principals.md §3.4). A new credential for a
session replaces its old one, so a resumed session's old token is dead. This slice only proves who
holds a credential; what each scope may do, and minting at launch, follow in later slices. Until
then an agent connection is refused the acting ops exactly as before.

### Without a token: attribution by ancestry (#7427)

A host that does this advertises `agent.hello.ancestry` in plain `hello` to agent callers; an older host never gets a
tokenless hello. `{ "op": "agent.hello", "data": {} }` (no `token`) is for a Copilot session the host did not launch: one
started at a terminal, resumed, or running from before an update. Nothing the caller sends is read. The caller must class
as an agent, and its ancestry, read in full by the host, must hold exactly one live Copilot session the host discovered,
by that session's own process id and start time (within 1 s, as the mailbox binding). The reply is the same
`{ "principal", "scope", "expiresAt" }`: Phase 1 is grantless, so `read+reply+launch` at depth 0. The host records an
ordinary session credential bound to that process, with a random hash no token matches (`launchId` `ancestry`). It
expires, ends with its process, is replaced when the session resumes under a new process, and is revoked by
`agent.revoke` like any other. A credential already bound to a process in the chain (the session's own, or the launcher or
keeper it runs under) is the one the caller gets, with its own scope, depth and expiry, never a wider one. A launched or
adopted credential bound to a process outside the chain is never replaced: the hello is refused `outside-session`. One
that expires while its process runs blocks attribution of the session until that process ends or a person adopts it. An adoption waiting to be claimed sets the
terms: its scope, `launchId` `adopted`, for its process only. A new record writes one audit row (`agent.hello`,
`accepted`, `attributed by process ancestry`) before it is saved or used; if the row cannot be written nothing is saved
and the hello is refused `audit-unavailable`.

Refusals: `ancestry-unreadable` (the walk stopped early, or a session's pid in it has no readable start),
`ancestry-ambiguous` (two sessions' processes in the chain), `outside-session` (not an agent caller, no discovered Copilot
session's process in the chain, a reused pid with another start, or a Claude or Codex session), `revoked`, and
`store-unavailable`. `revoked`: after a person's `agent.revoke`, the session's process at that time (and any process its
credential was bound to) is not attributed again until it ends or the session resumes under a new process, or the person
adopts it. That list is kept in `agent-credentials-revoked.json`, and a file that exists but can't be read refuses every
tokenless hello `revoked`. A revoke whose block can't be saved still ends the credential and blocks the process for this run,
but is answered with an error saying it holds only until the host restarts. A Copilot CLI (`copilot` image) in the chain whose session the host has not discovered yet, or a
launch whose process is not bound yet, or a Copilot CLI nearer the caller than the one session that matched (a wrapper
holding a lock in another session's folder must not lend the caller that session; once both are discovered it is
`ancestry-ambiguous`), gets `{ "retryAfterMs": 2000, "pending": true }` and nothing is granted.

The MCP server (`agent-bridge-host mcp`) with no `AGENT_BRIDGE_TOKEN` sends this hello when the host advertises it. A
refusal leaves it unattributed as before. On `pending` it serves the unattributed tools, asks again on the same connection
as told (at most 60 times), and once attributed sends `notifications/tools/list_changed` (it declares `tools.listChanged`).
It always lists `read_attribution_status` (no arguments, no pipe call; listed even with no host, then alone). Attributed, it
answers `{ "attributed": true }`; otherwise `{ "attributed": false, "reason": ... }` with one fixed code: `pending`,
`host-unavailable` (no host connection), a refusal code above (`outside-session`, `ancestry-unreadable`, `ancestry-ambiguous`,
`revoked`, `store-unavailable`, `audit-unavailable`), `refused` for any other refusal, `not-offered` when the host does not
advertise the hello, or `unknown`. No message text, path or secret is passed on (#7429; Eng ruling in its issue comment 8080451703).

### Renewing: `agent.renew`

`{ "id": 3, "op": "agent.renew", "data": {} }` after `agent.hello` replies `{ "principal", "scope", "expiresAt", "renewed" }`,
never a token; `data` is not read (any shape, nothing widened). Rules: design/agent-principals.md §3.3. `renewed` is `false`,
nothing written, when there is too little to gain. Refused with nothing changed: `this connection has no agent credential`,
`this scope is not renewable`, `the credential is no longer live`, `the credential store is unavailable`, `the caller could not
be read again`, the `agent.hello` binding reasons, `the session's process has ended or could not be read`, `the renewal policy
could not be read`, `the renewal could not be saved`, or an unwritable audit log. It removes no ended record; an older host
refuses the op. host.log records a renewal (id, principal, old and new expiry) and a refusal (reason, id, principal); the audit
log gets `attempted` before the store is written, then `accepted`, or `refused` on a connection that said hello. A script never
reaches the op: the script scope gate answers first, `refused: script credentials have read+reply scope: only fleet.list,
fleet.find and agent.send are allowed; a script cannot raise its own scope`, with host.log `refused script.operation from
<principal>: ...` and a refused `script.operation` audit row.
### Adopting a session the host did not launch

Windows only, local pipe only: none of these ops is served or offered over the relay.
The app's hello offers `agent.adopt` when the host has a credential store.

| Op | Data | Result |
|---|---|---|
| `agent.adopt` | `{ "session": "<session id>", "scope": "read" }` | `{ "session", "scope", "expiresAt" }` |
| `agent.revoke` | `{ "session": "<session id>" }` | `{ "session", "revoked" }` |
| `agent.credential` | `{}` | `{ "token", "principal", "scope", "expiresAt" }` |

Adopt and revoke require the local app or this host's own CLI, with fresh caller classification.
An authenticated agent or script connection never becomes a person, even after its credential is
revoked or expires and even if its process later classifies as the app or CLI.
Agents, untraced callers and partial ancestry cannot authorize either. Adopt requires the host's
discovered process id and start time, never a caller-supplied process. Scope defaults to `read`;
the person may pick `read+reply` or `read+reply+launch` (#10155: an adopted Chief launches and ends sessions; depth stays 0, and resume and `CaptureLocal` still refuse an adopted caller). Host-launched sessions cannot be adopted.
The provenance check and adoption use the same captured process, even if discovery changes.
The profile keeps their registered process ids and exact start times in `launch-provenance.json`,
independently of credentials, so a surviving process remains ineligible after a host restart,
including after revocation or a launcher handing the session to a child process. Reused process
ids do not inherit that provenance. An intent is flushed before starting each agent and bound
when it registers; unreadable or unfinished provenance refuses adoption rather than guessing.
The file is local to this host profile, contains no credential, and is bounded to 4 MiB; an
unreadable or unwritable file (including the size limit) refuses further launches.
An adoption waits in memory for 10 minutes; a host restart lapses it.

`agent.credential` issues once, only when complete pipe ancestry covers exactly one pending
adoption's still-live process (id and start time). `AGENT_BRIDGE_SESSION` never proves this.
Outside the window or after a claim: `refused: no adopted session covers this caller`.
An authenticated connection gets `refused: this connection already has an agent credential`.
Partial, ambiguous and ended-process claims return the store's refusal without a token.
The token is returned only to this caller and is never logged.
Failed credential persistence faults the store; adopt and revoke report refusal, not success.

In a person's terminal at the machine, use `agent-bridge-host agents adopt <session>`
(`--scope read|read+reply` optional) or `agents revoke <session>`; both refuse inside an agent
session (exit 4). Inside the adopted session, `agent-bridge-host agents credential` prints
only the token to stdout, with metadata on stderr. All accept `--profile <name>` and exit
nonzero on refusal. The host must already be running; these commands create no identity.
An explicit `--profile` requires one valid value; missing values or repeated flags are rejected before
the person guard or pipe connection, never silently replaced with `default`.

Repeating an app adoption for the same process (id and exact start time) and scope preserves a
live pending window or an issued, unexpired credential. It returns that window's or credential's
existing `expiresAt`; it never extends the window, renews the credential, or opens another claim.
An expired window needs a new person action. An explicit CLI re-adoption, an app adoption with
a different process or scope, or revocation ends the earlier credential and its open connections at once.
Adoption alone never makes a manual session a reply target. Known gap: a session nested inside
an adopted one is covered by the same adoption and can claim it during the window.

The session-card two-press opt-in and its result rendering remain a following AP3c slice
([tracking issue](https://github.com/danswett/agent-bridge/issues/1299)); this host gate does not add that UI.

### `launch.status` (#3237)

After `agent.hello`, `launch.status` `{ "request": UUID }` reads the outcome of the caller's own pipe
`session.launch` by its `request` id: `{ request, state (queued|launching|launched|refused|failed),
session, code, queuedAt, changedAt, keptUntil }`. `launched` is a started session; `queued` and
`launching` are pending. A finished record and its bounded launch metadata are kept 24 hours
after completion (`keptUntil`). It needs a live
credential with `read+reply+launch` scope; otherwise, a request id that is not a UUID, a damaged or
unavailable launch request record, or an id this caller has no kept record of (another caller's id,
one never sent) is refused. The caller's own id whose outcome has expired is refused `requestUsed`;
it is never launched again. A pipe launch that was launching when the host stopped
is `failed` with code `restarted`, and one still queued is `failed` with code `unconfirmed`
(`AgentPipeLaunch.Restore`, at host start), so neither is ever launched again.

While the launcher follows an unconfirmed start, its record stays pending and its live slot
stays reserved. When following ends without registration or proven failure, the record finishes
as `failed` / `unconfirmed` without claiming the process exited. Its slot is released unless a
session was observed: an observed session whose window was never seen ready stays charged until
removal. A removed session releases its slot even when removal precedes registration binding.
Neither settlement allows the same request to launch again. A refused id likewise remains refused throughout
retention (currently 24 hours, not the original 15-minute window); changing its payload is not a retry.

Remaining #3421 follow-up: exclude pipe-originated records from the HA recent-launch sensor
and card restore/sweep path; record the lifecycle prerequisite on #2769 before adding issuance.

### `launch.watch`

After `agent.hello`, `{ "request": UUID, "deadline": timestamp }` waits on the same
principal-scoped local record until terminal or the deadline, then returns the
`launch.status` shape (possibly still pending). The live-session and scope rules,
retention and refusal behavior are identical. Unknown, duplicate or malformed fields
refuse. The host waits on durable record changes, not polling; disconnect cancels
the wait and liveness is checked again before returning. Local clients derive the
default timeout from the absolute deadline plus five seconds, not 15 seconds;
an explicit timeout still wins. Expiry never cancels or repeats the launch.
Remote continuation and new queue states are not implemented by this slice.

The credentialed CLI door is `agent-bridge-host launches watch --request <UUID> --deadline <timestamp>`
with optional `--profile <name>` and `--json` (output is always the wire JSON).
It calls `launch.watch` once, not `launches.status`, and never polls. Exit 0 means `launched`,
5 means `refused`/`failed`, 7 means still `queued`/`launching`, 2 invalid arguments,
4 credential/caller refusal, and 6 unavailable. Its own `AGENT_BRIDGE_TOKEN` is required;
it never claims app/person authority. A deadline expiring does not cancel the launch.

### `fleet.resume` (#4318)

**On HOLD:** a person's supported ticked launch can mint the required depth-0 `read+reply+launch` credential, but
`agents.resume.roles` must stay unset/empty until trusted own-lane enforcement exists; the tick grants no lane isolation.
No enabling step is authorized. See [agent-resume.md](../design/agent-resume.md).

`{ "version": 1, "request": "<uuid>", "session": "<full session id>" }`, only from a live agent session credential (not a script, the
app or the CLI), at depth 0 and not adopted, whose own recorded launch role is listed in `agents.resume.roles`. It resumes an ended
fleet worker in place with its recorded launch settings; a running session is refused, never restarted. Receipt:
`{ request, outcome, reason?, sessionId? }`, `outcome` being `resumed`, `refused` or `unconfirmed`. Reasons:

| Reason | When |
|---|---|
| `bad-argument` | The request is not that shape |
| `policy` | The caller fails the credential or role check, the host settings are unreadable or have problems, there are no recorded launch settings, or the launcher refused |
| `kill-switch` | `delivery.readOnly` is set, or `agents.enabled` or `launch.enabled` is off. A host held because agent-ha-bridge is active answers `policy` |
| `scope` | The caller's own session; a caller or session excluded by its id; an excluded workspace; a workspace not approved; or not a fleet-launched session |
| `running` | The session is running |
| `busy` | The launcher is busy; a repeat of the same request id is tried again |
| `failed` | With `unconfirmed`: the launcher did not confirm the start |
| `audit-unavailable` | With `unconfirmed`: the audit row or a file could not be written or read |

A repeat of a request id returns the remembered first answer (the host keeps the last 256) and writes no new audit row. A `busy`
or `bad-argument` answer is not remembered. If the first reply was `audit-unavailable` because the audit row could not be written,
the repeat returns the outcome the resume really had. A refusal is returned even if its audit row cannot be written.

`agent-bridge-host fleet resume --request <nonzero UUID> --session <full canonical UUID>`
is an agent-side CLI wrapper, with optional `--profile <name>` and `--json`.
It authenticates with its own `AGENT_BRIDGE_TOKEN`, sends `version:1` and those two IDs once,
and prints the unchanged wire receipt. Exit 0 means `resumed`, 5 `refused`, 7 `unconfirmed`,
2 bad arguments, 4 credential/caller refusal, and 6 unavailable before submission.
A lost or invalid answer after submission is `unconfirmed`/`unavailable` (exit 7), never
retried automatically. This adds no person-CLI authority and does not lift the HOLD above.

### `fleet.list` and `fleet.find`

Reads of the account's cross-machine session list, on a connection that has passed `agent.hello` with at least the `read` scope, or by the person in the local app (a local connection the host classifies as the app, carrying no agent or script credential; Chief ruling, Dec 15) for the Fleet page. The person's read is read-only, with the same projection, `include`, paging and audit (principal `person:local`), and brings no other agent op, write or launch right. Described in [agent-operations.md](agent-operations.md).

### `agent.send` (AP5-lite)

Windows only, pipe only, and only on a connection that has passed `agent.hello`. Any other
caller (a plain pipe client, a connector, the HTTP MCP server, an unauthenticated script) is refused with
`refused: agent.send is for an agent connection that has passed agent.hello`. An authenticated
script credential may use this op as `script:<machine>/<name>` with `read+reply` scope.
Its only other allowed ops are `fleet.list` and `fleet.find`; direct `session.reply`,
answers, settings changes, credential/scope changes and unknown ops are refused with a reason.
Launch still requires the separate explicit fleet grant. A script cannot authorize its own grant,
reauthenticate to widen scope, or fall back to person authority after expiry or revocation.
The sender is always the connection's credential (a non-Windows host, or one without agent credentials, answers
`refused: agent.send isn't available on this host`; with the mode off or no sender wired, an agent
connection gets the `off` outcome below): any `principal` or other extra field in the request is
ignored. Optional `priority: "urgent"` requires a nonblank `reason` of at most 256
characters without controls; absent priority means normal. These fields are
forwarded, never trusted as authority. See the [product send command](agent-lite.md#product-send-command-partial-urgent-slice).

```json
{ "id": 2, "op": "agent.send", "data": { "machine": "<device ID>", "session": "<session node>", "text": "..." } }
```

All three are required strings, checked before anything is sent; a bad request is refused with a
code in the message:

| Field | Rule | Code |
|---|---|---|
| `machine` | exact present host device ID: 32 hex digits, canonical publishers lowercase, ordinal comparison; never a display name or fragment | `badMachine` |
| `session` | the receiver's roster node id: `agent_bridge_` and exactly 16 lowercase hex digits | `badSession` |
| `text` | not empty, not blank, no control characters except tab, CR and LF | `badText` |
| `text` | at most 4096 characters (UTF-16 code units, not bytes); CLI `send` and MCP `send_to_agent_session` send longer text whole as an attached `message.md` instead (below) | `textTooLong` |
| `roleId`, `epoch` | optional, together (send `--role`, `--role-id` or `--role-class` with `--subject`, R2b): a lowercase role seat id and an epoch from 1, from `fleet.find`'s `seat`, with `sessionId` the holder's full session id for `session`; not authority, only what the relay route asks the relay to admit the put by | `badRoleSeat` |

A body that isn't an object is refused with `badRequest`. Unknown or offline device IDs return
`refused` with `noSuchMachine`, naming the ID, before signing or opening a channel. Invalid
machine diagnostics are escaped and bounded. Neither selector retries, resolves a name or falls
back to HA. There is no sender-side session-roster acquisition in this cut; receiver session-ID
and final-effect fences are unchanged. The host hands the request to the AP5-lite
sender, which answers
`{ "outcome", "code", "request" }`:

| `outcome` | Meaning | Legacy fleet caller policy (not implemented by the host) |
|---|---|---|
| `delivered` | the target host typed it into the session | done |
| `refused` | the target or device selector refused; identity diagnostics name the ID, other receiver reasons include `notReplyTarget`, `busy`, `composerNotEmpty`, `noSuchSession`, `rate`, ... | identity or rate refusal is final, no HA fallback; legacy fallback on `notReplyTarget` or `busy` only |
| `undeliverable` | no channel to the target and not held; **the message was not queued anywhere** and is never retried | fall back to Home Assistant |
| `pending` with code `held: ...` | an agent's send whose target host is offline, or absent but seen by this sender within 24 h: the sending host holds it and sends it again, same request id, when that host is back (docs/message-delivery.md, "Hold (#6952 slice 2)") | wait; never resend or fall back |
| `pending` with code `pending: host-updating` | e-s (inbox-contract §7.2): the absent target's update supervisor answered a matching open update generation; held and resent the same way. Optional `retryAfter` is the supervisor's deadline in whole seconds (rounded up, at most 120), a hint only and never acceptance; it appears on no other outcome. No production supervisor answers yet | wait; never resend or fall back |
| `unconfirmed` | sent, but no acknowledgement; it may or may not have arrived, and a queued prompt may still be taken later | terminal: never resent, no Home Assistant fallback (docs/message-delivery.md, "Busy sends to Claude") |
| `off` | the mode is off, killed, or no sender is wired; no channel was opened | legacy fallback to Home Assistant |

`refused` with `laneStopped` means the enabled lane's pump is stopped or globally
faulted and this call accepted no new offer, whether cold or already built. The receiver
forwards this code unchanged. It is final: never retry or fall back to Home
Assistant, which would bypass the stopped lane. An already built lane preserves
authenticated prior UUID outcomes; a cold stopped lane does not open history,
so its refusal says nothing about an earlier attempt.

A script's credential is checked against the host's stable machine ID even while the
relay is detached. A live, correctly bound script sending to a pinned peer then receives
`undeliverable`, not `refused/credential`; expired, revoked or misbound credentials remain refused.

`request` is the sender's request id.

The CLI `send` and MCP `send_to_agent_session` share a typed send operation.
The CLI alone projects its result to the [four CLI outcomes and exits](../host-replies.md#native-send-outcomes).
CLI `--priority normal|urgent` (legacy `--urgent` remains),
`--reason`, `--expects-reply`, `--session-id` and `--role` correspond to MCP `priority`,
`reason`, `expects_reply`, `session_id` and `role` (exactly one of `session_id` and `role`); CLI `--attach <path>` (repeatable,
resolved to a full path) corresponds to MCP `attachments` and the pipe's `attachments` array of full paths, at most 10
([attachments](agent-lite.md#attachments-additive-no-version-change)). CLI `--request-id` and `--reply-to` correspond to
MCP `request_id` and `reply_to` (each a lowercase nonzero UUID; anything else is refused `invalidArgument` with nothing sent).
MCP's optional `machine` is an exact
device-id pin. UUID/short-id and reply-requested sends resolve and freshly
recheck the target through `fleet.find`; legacy machine-plus-node sends stay direct.
Both preserve `correlation`, `nothingSent`, `attention` and the request id.
MCP adds `exit_code`: delivered 0; refused/off/undeliverable 1;
unconfirmed/discarded 2; pending/queued 6.
MCP legacy-selector argument errors also use 2; that pre-dispatch refusal does not
imply a possible delivery. CLI argument refusals and `busyExhausted` instead exit 1.
Unknown/malformed replies, missing reply markers and unvouched reply-requested
refusals fail closed; an exception after dispatch is unconfirmed, not proof
that nothing was sent, even when it carries an advisory refusal code.
CLI busy retries require structured `nothingSent: true` and remain bounded
with fresh-target fences. MCP remains single-attempt and returns vouched busy
immediately, never leaving a background retry after a caller timeout.

After caller and input validation, the host must append one audit **attempt** before calling
the sender. An absent audit log, a false append or a thrown append raises the fixed error
`refused: auditUnwritable: the agent audit log could not be written; nothing was sent`.
The sender is not called, and nothing is queued or retried. Early caller/input refusals are not
audited in this slice. The record's `attempted` outcome is not delivery confirmation; its local
attempt id is distinct from the sender's relay request id. Only text hash and byte length are
recorded, never the text.

Before replying, the host appends the terminal `delivered`, `refused`, `undeliverable`,
`unconfirmed` or `off` outcome with the same local attempt id, credential attribution,
target and text hash/byte length. Free-form sender codes are not logged. If this append
returns false or throws, the caller receives
`refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent`,
not a successful reply; the host does not resend. A sender exception or cancellation
is recorded as `unconfirmed` before being rethrown, without logging exception text:
delivery cannot be established. If that terminal append fails, `auditUnwritable`
takes precedence over the sender error.
See [the audit log](../host-config.md#the-agent-audit-log).

### `agent.receipt` (AP5-lite)

Pipe foundation A and sender B (#8954) are built. Lookup failure codes are `lookup:off`, `lookup:timeout`,
`lookup:unsupported` (the target is not known to answer a probe; nothing sent), `lookup:refused` (it refused the probe),
`lookup:bad-answer`, `lookup:mismatch` (another text's hash), `lookup:channel` and `lookup:unavailable`.
The lookup/result contract below specifies the separate sender slice, not rollout clearance.

Windows only, pipe only, after `agent.hello` with a live session credential;
script credentials are refused. The connection alone selects the principal:
extra body fields cannot select a caller, target or text. Missing credentials,
receipt support or Windows support refuses `agent.receipt isn't available on this host`;
a connection without a live hello credential is refused before lookup.

```json
{ "id": 3, "op": "agent.receipt", "data": { "request": "<agent.send request UUID>" } }
```

`request` must be a canonical lowercase hyphenated GUID, else `refused: badRequest`.
Sender B must look up only this credential's still-retained unconfirmed send; an
unknown, expired or other credential's id is refused locally as `refused: unknownRequest`.
No text may be retained or resent. Reply: `{ "outcome", "code", "request" }`, with
`delivered`, `refused` (the recorded nonempty refusal code), `pending`, `queued`,
`unconfirmed`, `in-flight` or `unknown`. A lookup failure must return `unknown` with
`lookup:<reason>`; a receiver with no record returns `unknown` without a code.
Neither is a recorded refusal, proof of non-delivery or permission to resend,
reoffer or fall back to Home Assistant. See [receipt semantics](agent-lite.md#receipt-lookup-for-an-unconfirmed-send-slices-1-to-3).

With receipt support supplied, after caller/input validation an `attempted` audit
must succeed before lookup. A terminal audit records the reply outcome, `refused`
for no own record, or `unknown` before rethrowing an exception/cancellation.
Both use the same local attempt id and connection principal; neither stores text.
An unwritable attempt or terminal audit fails closed as `refused: auditUnwritable`,
never a successful receipt. Older hosts with no op also fail closed; absence of
support learns nothing about delivery. Fleet-tool slice 3 remains **DEFERRED**.

**From the command line (#6861).** `agent-bridge-host send status --request <id> [--profile <name>]`
asks this op with the session credential in `AGENT_BRIDGE_TOKEN`, so it can only read the caller's own
sends, and prints one line `{ "outcome", "code", "request" }`. It sends no text and nothing it prints
permits a resend. Exits match `send`: 0 `delivered`; 6 `queued` (a `pending` or `queued` receipt);
1 `refused`, only for a recorded nonempty refusal code; 2 `unknown` (`in-flight`, `unconfirmed`, no
record, `unknownRequest`, any `lookup:*` code, or an unreadable answer). Exit 3 is outcome `error`:
the lookup itself could not be asked (`invalidArgument`, `credentialMissing`, `hostUnavailable`, or
the host's refusal code such as `auditUnwritable`), which says nothing about the send.

**From an agent's MCP tools (#6861).** `read_send_receipt` takes only `request` (the send's
canonical lowercase UUID, refused before any pipe call otherwise), asks this same op over the
session's already-proven connection, and answers the same `{ outcome, code, request }` with the
command line's exit as `exit_code`. It is read-only and sends nothing.

### `inbox.read` and `inbox.commit` (#5918)

The host side of the mailbox read path ([design §3](../design/doorbell-mailbox-delivery.md#3-the-read-path)).
The host does not wire a mailbox yet (activation is #5865), so every call is refused `unavailable`.
The `inbox read` command (#5919, [below](#the-inbox-read-command)) and MCP `read_inbox` (#5920) are the doors that use these ops.
Pipe only. A script credential is refused, as it is for every op except `fleet.list`, `fleet.find`,
`agent.send` and the fleet launch.

```json
{ "id": 4, "op": "inbox.read", "data": { "session": "<id>", "through": "m122" } }
{ "id": 5, "op": "inbox.read", "data": { "session": "<id>", "page": "<token>|last" } }
{ "id": 6, "op": "inbox.commit", "data": { "session": "<id>", "page": "<token>" } }
```

**Who can read.** The named `session` and the caller's process ancestry must resolve to the same live
session. A read without `session` (#6669) resolves the one live session in the caller's ancestry, and only when every
process from the caller up to that session runs as the host's user at the host's integrity level; otherwise it is refused
`ancestry-foreign` (a step differs), `ancestry-unreadable` (a step's user, level or start time, or the host's own token,
could not be read, or no session matches) or `ancestry-ambiguous`. It only resolves: its reply is `{ "session": "<id>" }`, and it serves and pins
nothing (#8847), so the page is served by the read by that id the CLI makes under the session's ingest lock. A replay
(`page`) or commit without `session` is refused `request`.

**Reading.** `inbox.read` without `page` serves the next page of unread messages, up to `through`.
With `page` it replays that earlier page instead. Either way it commits nothing.

**Committing.** `inbox.commit` is the ack: it marks that page's messages as `read`. Commit only after
the page has been printed.

**Ingest log (#6400).** The host serves a page again until its commit lands, so a lost commit would show the same bodies twice. Both reader doors (`inbox read` and the MCP `read_inbox`) therefore keep
a consumer-side log at `<profile>\inbox-ingest\<hash of session>.log`. Before showing a page they durably sync `i` (ingested) records, including recovered ones, keyed by message id and part; file-name
publication and new parent links must also be durable, and a failed barrier shows and commits nothing. An `o` (emit intent) record is synced before output; only after writing and flushing the output do they write an `e` (emitted) record, then commit.
A frame already emitted, or a part whose whole message was emitted, is left out of a page served again. A frame ingested but not emitted stays on its uncommitted page and is shown when the host
serves that page again. An intent without emission confirmation replays with the same id and `|replay=true` in the frame header: a crash window may duplicate output, never discard an unprinted body (Phase 1 at-least-once, no recipient ACK). If the emitted record cannot be written, the door does not commit. One reader of a session holds the log at a time, from before it requests
the page until it commits; a second concurrent read waits about a second, then is refused as unavailable without requesting a page. MCP `read_inbox` is unavailable when `AGENT_BRIDGE_PROFILE` names no profile folder.
The log, in a folder private to the user, holds bodies only while the host may serve them: a confirmed commit rewrites it without that page's frames, and records past 7 days are dropped. A read only loads
the keys, and deletes another session's log, and any rewrite temp a crash left, idle that long. The states stay distinct: the host's claim (served, not committed), the door's ingested and emitted
records, and the host's `read` (committed). Whether the model processed a body is not proven by any of them.

**The reply.** Every reply is `{ text, page, through, more }`, or `{ page }` for a commit, or only
`{ refused }`. A refusal reason is one of: `unavailable`, `request`, `session-mismatch`,
`ancestry-unreadable`, `ancestry-ambiguous`, `ancestry-foreign`, `through`, `uncertain`, `pageBudget` or `page`.
`request` means the data was malformed: a field other than `session`, `through` or `page`, a field
that isn't a string, `through` sent with `page`, a commit without a page, or a replay or commit without `session`. A commit for `last` is
refused `page`. A refusal returns no messages and commits nothing. Its log line holds ids and the
reason only, never a body or a sender.

**Page text.** `text` holds the host-headed `owner`, `system` and `agent` sections. An empty mailbox
reads `No unread messages.`. Expired messages appear only as per-sender counts. Unread messages the
host could not verify are never shown; they are counted by closed reason (`unloadable`, `mismatch`,
`incarnation`, `authority`) in one line, `[ab:held=<n>|<reason>=<k>...] Unread messages the host could
not verify: not shown, still unread.`, after the sections. A page of only held messages starts with
that line instead of `No unread messages.` Bodies cannot forge it (the body escape turns any `[` before
`ab:` into `(`), and a committed page replayed after a restart omits it. The text always ends
with `end page=<token> through=m<N> more=<bool>`. The whole reply fits in one pipe message (48 KiB).

#### The `inbox read` command

`agent-bridge-host inbox read [--session-id <id>] [--through m<N> | --page <token>|last] [--profile <name>]`
sends `hello`, then `inbox.read`. Before printing, it records each new frame in its local ingest log
(see below) and drops frames it already printed. It then prints the text to stdout, flushes stdout,
and only then sends `inbox.commit` for the page it served. If the ingest log cannot be written, it
prints nothing, commits nothing and exits 20. If printing fails, it commits nothing. A `--page`
replay is printed as it is, is not logged and commits nothing. `--session-id` is never taken from the environment. Without it (the compact doorbell pointer, #6669), the command first asks the host to resolve the caller's session, then reads again by that id, so the ingest log is still keyed and locked per session; a refusal adds a line naming `--session-id`. `--page` needs `--session-id`. It takes the full id or the 16-hex short id fleet tools print (its first 16 hex digits); the host binds either to the caller's own session, and the ingest log is keyed by the short id, so both forms share one log. `inbox show`, `spill`, `purge` and `ring` take either form too: a short id names the one session with mail it prefixes, and refuses `session-ambiguous` if two do. stderr carries
fixed words only: never a body, a sender or host error text. Exit codes:

| Code | Meaning |
|---|---|
| 0 | messages printed and committed (or a replay printed) |
| 2 | usage: `--page` without `--session-id`, `--through` with `--page`, an unknown or repeated option, a value over 256 characters; nothing is sent |
| 10 | no unread messages |
| 11 | no unread messages, only expired counts |
| 12 | no readable messages: only held ones the host could not verify (the page starts with `[ab:held=`) |
| 20 | refused `unavailable`, or the host could not be reached or answered something unexpected |
| 21–28 | refused `request`, `session-mismatch`, `ancestry-unreadable`, `ancestry-ambiguous`, `through`, `uncertain`, `pageBudget`, `page` |
| 29 | refused for a reason this command does not know |
| 30 | printed, but not confirmed: the commit was refused or its reply was lost, or the ingest log could not record the print so nothing was committed; a later read serves the page again if it is still unread |
| 31 | the page could not be printed (including to a pipe whose reader has closed, or to a redirected stdout with no usable handle) and was not committed |
| 32 | refused `ancestry-foreign`: a read without `--session-id` crossed another user or integrity level |

### `inbox.unread` and the `inbox wait` command (#9085)

No doorbell is typed into an elevated session: the host refuses to type into it, so it never tries one, and the sender's
status reads `Mailbox: queued; no doorbell: <the refusal>.` Such a session waits on its own mailbox
instead. `inbox.unread` takes only `session` and binds it to the caller's ancestry as `inbox.read` does:

```json
{ "id": 7, "op": "inbox.unread", "data": { "session": "<id>" } }
```

It replies `{ text }`: the exact line a doorbell would type for the session's unread messages, with `r=0` because no ring is
recorded (`[ab:inbox r=0 n=<n> seq=m<first>-m<last> run: agent-bridge-host inbox read --session-id <short id> --through m<last>]`),
or `""` when nothing is unread. Like the doorbell (docs/design/doorbell-mailbox-delivery.md), `n` and the `seq` range count
only the unread messages the next read would show: held ones, which that read only tallies, are left out, so held mail
alone gives `""`. It reads, expires, commits and proves nothing, so it is not reader proof. Refusals are those of
`inbox.read`; `page` or `through` is refused `request`.

`session` may be omitted from `inbox.unread` only (#9085 S3b-2): the host then binds the caller by its ancestry alone, with
the same fail-closed checks (`ancestry-unreadable`, `ancestry-ambiguous`, and `session-mismatch` when no live session is in
it), and answers only for that session. After printing its result, `agent-bridge-host send` asks this way (2 seconds to
connect and 2 for the reply) and prints any line on stderr, so a sender sees its own unread mail; a refusal or failure prints nothing, and the
send's stdout and exit code are unchanged.

`agent-bridge-host inbox wait --session-id <id> [--timeout <seconds>] [--profile <name>]` sends `hello`, then asks
`inbox.unread` every 2 seconds. Once readable mail is unread it prints that line to stdout and exits 0; the agent then runs the
`inbox read` the line names. The timeout defaults to 600 seconds (1 to 86400) and bounds each request too: a reply after it is not acted on. Exit codes are those of `inbox read`
(2 usage, 20–29 refusals, 31 print failed), plus:

| Code | Meaning |
|---|---|
| 32 | no unread messages before the timeout; nothing printed |

### `keeper.register` (headless launch, L1a-2b)

How a headless keeper ([inbox-contract.md](inbox-contract.md) §6 and §7.6, launch once) registers for the launch the host spawned it for:

```json
{ "id": 1, "op": "keeper.register", "data": { "request": "<launch request id>", "nonce": "<one-shot nonce>", "version": 1 } }
```

No credential is asked for: the keeper's identity is the pipe client's process id and start time, read by the host from the pipe, never
anything in the request or its executable's path (a keeper usually runs from the runtime copy outside the installation, [host-launch.md](../host-launch.md)). The host admits only the process it spawned for that request and nonce, or, after a host restart, an ack replay
from the process the launch row already holds. `version` is the keeper protocol version; any other than the host's is refused
`version` (Engineering's L5 condition 3: refused, never half-served). The reply is
`{ "result": "registered", "account", "store", "copilot", "forms" }` (the account id, the store root and the Copilot executable the keeper runs; nothing
secret, the launch's account is put in the keeper's environment at spawn) or `{ "result": "refused", "reason", "message" }`.
`forms` (boolean) is the person's `agents.headless.forms`, read at each registration: when `false` the keeper offers the runtime no forms. It
is additive, with no `version` change: a keeper reads an ack without it as `true`, and any other type as a bad ack.
The switch `agents.headless.copilot` admits new launches only: an admitted keeper registers, and replays its ack, while it is off.
Reasons: `version` (also for a keeper that sends no `version`), `headless-off` (the headless launch path is not composed on this host and `agents.headless.copilot` is off; the message
names it), `unavailable` (the path is not composed and the switch is on), `bad-argument` (anything but exactly a `request` and a `nonce`, each
a UUID, and a numeric `version`), `keeper-not-spawned` (not the process this host spawned, or the client process could not be read; checked
before `unavailable` from a composed path), and the launch row's own `unknown-request`, `given-up` (the row was still starting when the host
restarted and was given up; see [inbox-contract.md](inbox-contract.md) §7.6), `suspended` or `resume-failed` (an app update's suspended launch; same section), `stale-nonce`, `wrong-keeper` or `invalid-keeper` (an identity
the row cannot hold). Windows only.

A keeper reconnecting after a host restart (its connection closed) registers again and, once its session is named, names it again
(`keeper.session`). It retries no connection, and `unavailable` from a host whose headless path is not composed yet, with backoff (1 s
doubling to 30 s) for as long as it runs, draining on its timer meanwhile; any other refusal ends it.

The keeper keeps that connection open. The host's events to it there are `keeper.wake` (its session has new work; a hint, since the keeper also
drains on a timer and on reconnect) and `keeper.end` (end the runtime). A closed connection does not end the keeper.

### `keeper.session` (headless launch, L3)

After ACP `session/new`, and before any prompt, the keeper names the session it started (agreed with MESSAGING, Dec 13):

```json
{ "id": 2, "op": "keeper.session", "data": { "request": "<launch request id>", "session": "<lowercase session UUID>" } }
```

The host takes it only from the keeper registered for that request, identified by the pipe exactly as for `keeper.register`, and persists the
session's input as inbox-owned before it acks; the first prompt is then an ordinary inbox append, never typed. The reply is
`{ "result": "committed" }` or `{ "result": "refused", "reason", "message" }`. Reasons: `headless-off`, `unavailable`, `bad-argument`,
`keeper-not-spawned` (the client process could not be read), `unknown-request`, `given-up`, `not-registered`, `wrong-keeper`, `bad-session`,
`session-named` (this launch already named another session), `session-owned` (the session is already inbox-owned by something else),
`session-released` (this launch's session is no longer inbox-owned: ended or moved back to the console; a late replay never re-owns it),
`session-named-elsewhere` (another launch named this session, so a launch is found by its session unambiguously), and the sessions gate's
`backpressure: sessions`. The launch row records the named session in the same transaction, so the same keeper naming the same session again,
after a lost ack or a host restart (reattach), is acked again while the session is inbox-owned. `agents.headless.copilot` admits new launches
only: an admitted keeper names its session while it is off; `headless-off` means the path is not composed and the switch is off. On a refusal
the keeper ends its runtime. Windows only.

### `keeper.attention` (headless launch, #7646 follow-up)

When its runtime's prompts keep failing or stall, the keeper raises an Error attention on the session it named, and clears it once a prompt
completes again:

```json
{ "id": 4, "op": "keeper.attention", "data": { "request": "<launch request id>", "code": "acp-prompt-failed" } }
```

`code` is `acp-prompt-failed`, `acp-prompt-stalled`, `acp-turn-silent` (#8493: a turn whose runtime has shown no activity for a while,
cleared by its next activity or its end; a prompt fault outranks it) or `claude-request-unshown` (#8493: a Claude turn waits on requests
the adapter could not show as questions, cleared when none remain or the adapter goes down (`unknown`); its attention names the Claude agent and says to cancel the turn; both of the others outrank it); leaving it out clears the attention. The host takes it only from the keeper that named
the launch's session (identified by the pipe as for `keeper.register`). It shows the session with an Error attention, code `keeper:<code>`,
in fixed host-written text (never the agent's), so the session reads as needing you. Attention the transcript itself names wins. The reply is
`{ "result": "recorded" }` or `{ "result": "refused", "reason", "message" }`. Reasons: `unavailable`, `bad-argument`, `keeper-not-spawned`,
`not-named` (no session this keeper named for that request), and `session-released` (the session is no longer inbox-owned). The host
holds it in memory only and shows it only while the session is inbox-owned. It goes when the connection that raised it closes, and the keeper
sends its latest code again over each new connection, so a host restart shows it again. Only a `recorded` reply counts as sent: after a
timeout or `unavailable` the keeper tries again 30 s later, and after any unacked send a later clear is still sent. Windows only.

### `keeper.question` (headless ask_user, Q3)

When its runtime opens a question (an `ask_user` form, or a permission request), the keeper reports it to the host so a person's answer can
be addressed to it:

```json
{ "id": 3, "op": "keeper.question", "data": { "request": "<launch request id>", "session": "<session id>", "question": "<bridge question UUID>", "epoch": "<runtime epoch UUID>", "turn": "<turn id>" } }
```

The host takes it only from the keeper registered for that request, identified by the pipe exactly as for `keeper.register`, whose launch
named that session and whose session is still inbox-owned. The reply is `{ "result": "recorded" }` or `{ "result": "refused", "reason",
"message" }`. Reasons: `unavailable` (the headless path is not composed), `bad-argument` (exactly those five fields: UUIDs for request,
question and epoch, a turn of 1 to 128 characters), `keeper-not-spawned` and `wrong-keeper`. The host keeps the latest report per session and
question in memory only (at most 1024, the oldest evicted first; a report again replaces it) and never hears a question close. A failed
report is tried again each second while the question is open, and a keeper that names its session again on a new connection (a host restart)
reports every question still open there. `session.answer` to an inbox-owned session reads the report: it appends one Answer fenced on the
reported epoch and turn and wakes the keeper ([inbox-contract.md](inbox-contract.md), Copilot ACP adapter), and a form not reported is busy
(`inbox:question-not-open`). An answer to a question the session no longer shows is stale before anything is appended; one that crosses the
form closing on the runtime is still appended, since the entry outlives the form, and the keeper's fence settles it `stale:question`. Windows
only.

**What a question asks: the keeper's sending side only.** The host's side (saying it takes this, accepting the member, showing the question)
is not in this slice: the host above refuses a sixth member `bad-argument`, and never says it takes one. A keeper whose adapter can say what
its questions ask (`IQuestionSource`, [inbox-contract.md](inbox-contract.md) §6) reads the `keeper.session` ack of each connection it names
its session on. Only an ack carrying `"questionContent": true` (JSON true; absent, false or any other kind is a host that does not take it)
makes the keeper add one optional member to the reports it sends on that connection, until it names its session again:

```json
"asked": { "nativeId": "<1 to 256 printable characters>", "kind": "form" | "approval", "message": "<at most 8 KiB of UTF-8>", "fields": [ { "name": "<non-empty>", "title": "<string>", "description": "<string>", "type": "choice" | "multi" | "text", "options": [ { "value": "<non-empty>", "description": "<string>" } ], "allowOther": false } ], "input": "<at most 16 KiB of UTF-8>" }
```

`title`, `description` and `input` are absent when there is none, never null. There are 1 to 8 fields with distinct names and 0 to 16 options
a field; `input` is present exactly when `kind` is `approval`, which is the one field `decision` of type `choice` with the options `Allow` and
`Deny` and `allowOther` false. The content is read from the adapter once, when the question opens, and that same content is sent again on
every later connection whose ack says the host takes it. A question whose content is absent, cannot be shown whole
(`AskedQuestion.Invalid()`), is over a cap, or is larger than one message once escaped is reported with the five members only, never cut to
fit, with one log line naming the question and the reason and nothing of the content. On a connection whose ack did not say so the keeper
sends exactly the five members. A refusal of a report with `asked`, `bad-argument` included, is logged and not retried: the keeper never
sends the question again without its content, because a version difference is told by the ack, not guessed from a refusal.

**Closes: the keeper's sending side only.** On a connection whose ack said `"questionContent": true`, and on no other, the keeper also tells
the host when a question closes or resolves on the runtime, with the five members as it reported them and one flag, never with `asked`:

```json
{ "id": 4, "op": "keeper.question", "data": { "request": "<launch request id>", "session": "<session id>", "question": "<bridge question UUID>", "epoch": "<runtime epoch UUID>", "turn": "<turn id>", "closed": true } }
```

It is sent once, only for a question whose open that same connection answered `recorded`, and never before that answer: a question that
closes while its open is still being tried is sent nothing, and if an open already on its way is then answered `recorded` the close follows
it. A failed close is tried again each second while that connection is the one the session is named on; a refusal is logged and not retried.
The keeper cannot tell a reconnect to the same host from one to another host process, so once its session is named on another connection
nothing is taken as recorded until that connection records the replayed open: a close not yet answered, and the close of a question that
closed while disconnected, are dropped, not sent to a host that may never have had the open.

### `inbox.register` (#6156)

How the bridge MCP server proves its session's reader ([design §5](../design/doorbell-mailbox-delivery.md#5-fallback-and-migration), proven reader).
Right after an accepted `agent.hello` that gives it `inbox.read`, the MCP server sends:

```json
{ "id": 3, "op": "inbox.register", "data": { "session": "<id>", "reader": "inbox-reader v1", "verbs": ["read"] } }
```

The reply is `{ "registered": true }` or only `{ refused }`. The host records the proof only when the
connection's live agent credential is for `session` and the caller's ancestry binds to that session's live
incarnation, exactly as for `inbox.read`. The proof belongs to that incarnation and ends when the last pipe
that registered it closes; messages already in the mailbox stay there. Refusal reasons: `unavailable` (no
mailbox wired; activation is #5865), `request` (a field other than `session`, `reader` or `verbs`, a non-string
`session` or `reader`, or `verbs` not an array of at most 8 strings), `reader` (not `inbox-reader v1` with
`read`), `unattributed` (no live agent credential), `session-mismatch`, `ancestry-unreadable` or
`ancestry-ambiguous`. A closed pipe is never acknowledged. Re-registering the same live pipe reconciles its
bound incarnation and re-advertises its proof; when that incarnation is still proven, it answers
`{ "registered": true }` without resolving ancestry again or writing a log line (#7699). The MCP server
requires an explicit `registered: true`; a refusal or an older host's error leaves the session typed, not
permanently abandoned.

A host whose hello capabilities include `inbox.register.signal` (#7699, given to agent and plain callers
when a mailbox is wired) tells the pipe when to register again with the pipe event
`inbox.register`, which carries no data. It sends that event to a registered pipe that is not
proven, either because it was refused for a transient reason (`unavailable`, `ancestry-unreadable`,
`ancestry-ambiguous`) or because its proof was dropped while the process was briefly unknown. It sends it
when the mailbox opens or the proofs settle, and only once the pipe's ancestry binds to the session's live
incarnation, so an ambiguity that clears without a new incarnation is still signalled. It sends it at most
once per incarnation, and again after the next register or refusal. A permanent refusal or a closed pipe
is never signalled. Against such a host the MCP server
registers once per connection, registers again only when it drains that event, and reconciles after a
same-pipe inbox read only while unacknowledged. Against an older host it retries after 1, 2, 4, 8, 16, then
at most 30 seconds, and renews acknowledged registrations every 30 seconds until the pipe closes, and a
successful same-pipe inbox read reconciles registration immediately. Neither path creates CLI proof.

### The MCP server (`mcp/`)

An agent reaches this pipe through `agent-bridge-host mcp` (.NET) or the legacy
`mcp/src/server.mjs` (Node), an MCP server it starts as a stdio child of its own session,
so its ancestry includes the credential's root process. Both keep agent-ha-bridge's read
and launch tool names: `list_agent_sessions` maps to `sessions.list`, `read_agent_session`
to `session.get`, `launch_agent_session` to `session.launch` (in the .NET server an optional
exact device-id `machine` becomes the launch `target`, the grantless remote route of
`fleet launch --target`), `read_launch_result` reads
the server's launch ledger, and `get_launch_options` maps to `launch.options`;
`end_agent_session` maps to `fleet.end` with no grant (mcp/README.md), its optional `machine` as `target` and `force` as `force` (owner, Dec 15). The .NET
server no longer lists or dispatches `reply_to_agent_session` (#6401): agents message only through
`send_to_agent_session` below; only the legacy Node server still maps `reply_to_agent_session`
to `session.reply`. Each server finds the host from `AGENT_BRIDGE_PIPE` (the rule that follows is the .NET MCP server's (`McpEndpoint`); the Node server `mcp/src/server.mjs`, until it is retired, still accepts any name or path; on Windows one local pipe name, or `\\.\pipe\` plus one, with no separator, colon, `..` or trailing dot; elsewhere an absolute socket path with no `..` or control character) or, on
Windows, as above from the user's SID and the profile folder (`AGENT_BRIDGE_ROOT`, then
`AGENT_BRIDGE_PROFILE`, default `default`). `AGENT_BRIDGE_TOKEN` is the credential, sent in
`agent.hello`. The Node server lists only the tools whose capability `hello` names. The .NET
server also derives tools from the accepted session principal and scope: `read`, `read+reply`
and `read+reply+launch` expose `read_inbox`, `get_launch_options`, `list_fleet_sessions`
and `find_fleet_session`; only `read+reply+launch` additionally exposes `launch_agent_session`,
`end_agent_session`, `read_launch_result`, `resume_agent_session` and `wait_for_launch`. Since
#10155 `end_agent_session`, `resume_agent_session` and `wait_for_launch` are also listed for any
scope granting `session.launch`; listing is not authorization (an under-scoped end is refused `policy`).
`find_fleet_session` with `name` (and optionally `machine`, nothing else) is the
`sessions find --name` lookup: every `fleet.list` page of one snapshot, exact native names,
live current rows only, answering `found`, `ambiguous` or `notFound`; names never route.
A script or malformed principal, or missing, unknown or `none` scope, adds none of these tools.
This discovery changes neither plain `hello` nor the host's per-operation authorization.
Both servers list none when no host answers, so an agent falls back to whatever else it has. A reply or launch the host refuses is
returned as `outcome: "refused"` with the host's reason. Without an `agent.hello` principal (no
token) it offers and dispatches the read tools only. Every request has a 15 s timeout; arguments
are checked (types, 16 KiB text; 100 MiB for `send_to_agent_session`) before any pipe call. This machine only: `machine` arguments
are ignored, except by the .NET server's `send_to_agent_session` (#5882). With an `agent.hello`
principal (no capability is needed) it takes `machine`, `session_id` and `text` and asks this host
for [`agent.send`](#agentsend-ap5-lite) with them, so the host signs, judges (same person) and
audits the send. Text has no length limit (owner rule): over 4096 characters, the shared send
(CLI `send` too, except that to a session on this host it goes as a saved file: agent-lite.md) writes it whole to a private `message.md`, adds it to `attachments` and sends
the note "This message is N KiB, too long to send as text, so it is attached whole as message.md.
Read it in full." as the text; the file is deleted once the host has read it. It then goes only where
attachments go, and with ten attachments already it is refused `textTooLong` before any
pipe call; to a host whose hello lacks `agent.send.attachments` (#7679) it is refused `unsupported`, nothing sent. It returns the host's `outcome`, `code` and `request` unchanged, including the lane's
`queued` and `pending` (accepted, may still arrive: never resent). A host error starting
`refused:` is `refused`, with its code when the words carry one; the terminal `auditUnwritable`
("may have been sent"), any other host error, a timeout (45 s here) or a closed pipe is
`unconfirmed`, never resent.

The .NET fleet-read tools are explicit `fleet.list`/`fleet.find` pipe pass-throughs:
the same argument names, pages, completeness, trust, outcomes and errors, with no local
fallback or name-based routing. Names remain untrusted display text; only `include:"content"`
requests session names. `list_agent_sessions` stays local and unchanged.
`resume_agent_session` takes the exact `fleet.resume` object (`version`, `request`, `session`);
`wait_for_launch` takes the exact `launch.watch` object (`request`, `deadline`) and returns
the host record, not `read_launch_result`'s process-local ledger. It uses the deadline-derived
pipe timeout instead of 15 seconds. Neither door retries, changes policy or lifts resume's HOLD.
A lost or invalid resume answer is `unconfirmed`/`unavailable` with the original request,
as on the CLI. A wait blocks the sequential MCP stdio connection (including inbox reads)
until it returns; choose a short deadline. Longer pipe deadlines remain valid.
`cancel_turn` (any accepted session principal; #8972) takes `session_id` and an optional
`request_id` (a fresh UUID when absent) and sends `turn.cancel`; the host's lead gate decides.
Every answer names the `request`; a lost one is `unconfirmed`/`unavailable`: resend that key.


Local only: a relay channel answers each of these with `unknown op`. All but `host.status`,
`host.subscribe` and the rows that say they are read-only are the app's alone ([above](#who-may-manage-the-host)).

| Op | Data | Result |
|---|---|---|
| `host.status` | none | `HostStatus` |
| `host.subscribe` | none | `HostStatus`, then a `host.status` event with the whole status whenever it changes |
| `host.roster.stats` | none | This host's roster counters since `since` (`agent-bridge-host roster stats [--json]`): `reads` (misses by fixed cause code, p50/p95), `fleetList` and `fleetFind` (counts, outcomes, p50/p95), launch `refusals` by cause, `publication` delay and `records` (machine counts and record staleness). Counts, fixed codes and durations only: no machine, session or account names. Read-only, like `host.status`: every caller the pipe admits may read it, an agent session included. `this host keeps no roster stats yet` before the host has started its roster |
| `host.agents.refresh` | none | `AgentReadinessReport` (below). Advertised as `host.agents` in the app's local hello only. Requests a fresh, read-only scan; overlapping requests share a scan. App-only despite not saving settings: version checks can start CLI processes |
| `host.agents.setup` | `{ "agent": "copilot" \| "agency" \| "claude" \| "codex", "action": "install" \| "remove", "registerMcp"?: bool }` | `{ "completed": bool, "detail": string, "restartRequired": bool, "mcpRegistration"?: { "configPath": string, "backupPath": string \| null, "migrated": bool } }`. Advertised as `host.agents.setup` only to the local App on Windows when available; MCP opt-in requires `host.agents.setup.mcp` for Copilot/Agency and `host.agents.setup.mcp.multi-agent` for Claude/Codex. `registerMcp` defaults false (legacy/remote hooks-only repair stays hooks-only); on install, person-confirmed Settings sends true after disclosing user-wide local reads, private backup and migration. Older hosts must not receive unsupported opt-ins. The structured notice identifies an actual registration/migration, not parsed log text; no-op repair returns no notice. `install` also repairs; Agency shares Copilot hooks and MCP config. Uses the owned standalone backend, refuses read-only/legacy/migrated/foreign configuration, and serializes operations with a three-minute deadline and host-shutdown cancellation. Unknown agents/actions are rejected without writes. Expected setup failures return `completed: false` with explicit incomplete-work details, not readiness. Cancellation and unexpected failures are protocol errors. Never restarts, accepts trust, installs a CLI, or signs in |
| `host.agents.install` | `{ "agent": "copilot" \| "claude" \| "codex", "acceptAgreements": true }` | `AgentInstallResult`: `{ "completed": bool, "detail": string, "executable"?: string }`. Windows local App only, advertised as `host.agents.install`; fresh caller classification is required. Uses fixed WinGet package IDs/sources, explicit source/package/runtime consent, a ten-minute deadline and host-shutdown cancellation. Reuses existing executables without upgrades; missing configured paths and read-only/ownership/legacy conflicts are refused. Checks fresh executable discovery before success, never implies sign-in or readiness, never returns installer output. Settings allows eleven minutes for the operation plus a separate one-minute readiness refresh |
| `host.agents.install.cancel` | none | `{ "cancellationRequested": bool }`. Same App-only authorization; requests cancellation without ending serialization until the installer has stopped. Cancellation/deadline returns `completed: false`; external installers may already have changed the machine, so no rollback or automatic uninstall is promised. Shutdown cancellation is a protocol error |
| `host.agents.verify` | `{ "request": UUID, "agent": "copilot" \| "agency" \| "claude" \| "codex", "workspace": approved label, "confirmed": true, "profile"?: Agency profile }` | Starts a new explicitly consented test and returns `AgentVerificationReport` immediately; subsequent progress is in `host.status`. Advertised as `host.agents.verify` to the Windows local App only. Requires current launch configuration, active intake and complete discovery. Repeating the same UUID and selections returns the same run (retained for 25 minutes); a different selection needs a new UUID. One test runs at a time |
| `host.agents.verify.cancel` | `{ "request": UUID }` | Stops observation and returns its report. Does not undo a committed launch, close any session, or answer trust/sign-in questions |
| `host.agents.signIn` | `{ "agent": "copilot" \| "claude" \| "codex", "confirmed": true }` | `{ "opened": bool, "detail": string }`. Windows local App only, advertised as `host.agents.signIn`, with fresh caller classification and explicit person confirmation. Refuses read-only/legacy/ownership conflicts, missing configured executables and unavailable interactive desktops. A bounded, contained `--help` probe must list the standalone command before opening `copilot login`, `claude auth login` or `codex login` in a visible terminal. Serializes window creation and reuses a still-running window for that CLI. Uses the same recorded homes, Claude configuration mode and refreshed child PATH as session launch, but no session marker, model, bypass or extra arguments. The person completes/cancels in the terminal/browser; the window is not killed when the host stops. `opened` is not authentication, online validity or entitlement evidence. No credentials or raw CLI output are returned, no trust accepted and no hook/relay account changed. The app allows thirty seconds for the bounded opening request |
| `host.signIn` | `{ "relay"?: "https://…" }` | `SignInStatus`: GitHub's device flow started through that relay (or the profile's), with `userCode` and `verificationUri` once GitHub gives them. The host finishes on its own and starts using the relay; progress arrives as `host.status` events |
| `host.signIn.cancel` | none | `SignInStatus` as it is; the flow then ends, reported by a `host.status` event |
| `host.settings` | `{ "remoteApproval"?: bool, "remoteFolderTrust"?: bool, "remoteFolderTrustDevices"?: [device id], "remoteFolderTrustDevicesWas"?: [device id], "devBoxKeepAwake"?: bool, "phoneSignIn"?: bool, "name"?: string }` (`remoteFolderTrust`, `remoteFolderTrustDevices`, which replaces the whole list, and `devBoxKeepAwake` (`devBox.keepAwake`, on a Dev Box) apply at once; the rest at the next start). A `devBoxKeepAwake` change is refused, leaving the file as it was, when the saved `config.json` would not read back with it (another setting the host rejects reads as keep-awake off). `remoteFolderTrustDevicesWas` is the list the new one was made from. If the saved list differs (as a set), because another app or a person's terminal changed it in the meantime, nothing in the request is changed and `conflict` is true. A device revoked elsewhere is therefore never approved again from a list read before. On a conflict, read the list again and make the change from that | `{ "settings": HostSettingsView, "restartRequired": bool, "conflict"?: bool, "mcpProblem"?: string }` (`mcpProblem`: everything asked for was saved, but an existing MCP entry could not be brought up to date; the text says what was found. Only a registration asked for with `registerMcp` fails the call). Written to the profile's `config.json`; read when the host starts. `name: ""` removes the name |
| `host.restart` | none | `{ "restarting": true }`, then the host stops, and once it has finished (every disposal done, the profile's lock let go, however long that takes) is replaced and exits. Started any earlier, the replacement could give up waiting for the lock and leave no host at all (#239). A host run by the logon task's launcher (`agent-bridge-hostw`) exits with code 75 and the launcher starts the replacement, which it keeps watching for crashes (#106); any other host starts its own replacement |
| `host.stop` | `{ "abandonUsageProbes"?: bool, "plannedReplacement"?: bool }` (both default false) | `{ "stopping": true }`, then the host exits. Only an update sets `abandonUsageProbes`: after the delivery/typing stop lease is acquired, shutdown skips waiting for standalone usage probes. Ordinary Stop retains its drain. Older hosts ignore this field and can still exceed the app's 10 s exit timeout while a probe drains. `plannedReplacement` (an update whose host the app starts again) has the host hand its hook-intake cursor to the replacement ([v1-update.md](v1-update.md)); with a withdrawal pending, a handled event undeleted, an intake gap or a stale heartbeat no handover is written, so its Codex approvals stay fail-closed (answered at the machine); the stop itself goes ahead, and older hosts ignore the field. An update's stop refused because headless sessions are in a turn names them in `inTurn` on the error ([Messages](#messages), #9044) |
| `host.probes.hold` | none | `{ "busy": bool, "why"?: string }`. For the next 15 minutes, extended by each call, the host starts no usage probe whose process goes with it (Codex's standalone app-server), and `busy` says whether one is still answering or within its grace after the last answer. Ordinary Stop, Restart and unverified-owner installs wait until it is not; a failed or refused call, or a host still busy after 11 minutes, is not stopped at all. Only `unknown op` (an older host, which runs no such probe) lets that stop go on. Installs, including local Restart to update, skip this call and other profiles' probe holds only with verified installation ownership (#6482); missing, stale or mixed ownership retains the live hold. Older hosts' shutdown drain can still make an install fail and retry ([app-windows.md](../app-windows.md)). Refused to anything but the app |
| `host.crashes` | none | `{ "records": [...] }`: the host's newest crash records (#742), at most 3 and none older than 7 days, newest first, each exactly as `JournalCodec` writes it ([v1-diagnostics.md](v1-diagnostics.md)): an `UnhandledException` the host's handler kept, or a `HostStopped` that failed. Closed fields only: no message, path or argument. The app offers the newest one it has not offered before on its next launch ([crash-reports.md](../design/crash-reports.md)). The host reads its journal for this at most once per 30 s; a call inside that answers what the last read found. An older host answers `unknown op`, and nothing is offered. Refused to anything but the app |
| `host.relay.account` | `{ "device"?: device id }`: the app's own relay device id, so the host never accepts a management command from the app beside it (#801); an older app sends nothing | `{ "relay", "token", "accountId", "login" }`: the account this host signed in to, and the relay that issued it, so the app can reach the account's other machines through the relay as a device of its own (kind `app`, with its own key) without a second sign-in. `token` is a bearer credential for that relay only. Fails with `this host is not signed in to the relay` before a sign-in, and on a `--local-only` host |
| `manage.*` | any | Refused to every caller, the app included: `managing a machine from another device goes through the relay; on this machine, use the app's Settings`. Managing a machine from another device ([v1-sessions.md](v1-sessions.md#managing-a-machine)) is through the relay only, so the #67 guard on `host.restart` and `host.stop` gains no way around it |
| `host.update.report` | `{ "state": UpdateState, "taken"?: [request], "carriesUpdateNow"?: bool }`: what the app's updater is doing, the presses in `updateAsks` it has taken on, and whether it can carry out an Update now (#1159; absent from an older app, whose machine then offers none, `updateNowWhy` `old-app`) ([v1-update.md](v1-update.md)) | `{ "ok": true }`. The host serves the state to the account's other devices (`update.*`) until the app's connection closes, then says the app is not running, and drops the presses taken from `updateAsks`. `canUpdateNow`, `updateNowWhy`, `updateNowAt` and `busy` are the host's own, and dropped from what the app reports. Refused to anything but the app: `only the Slipgates app beside this host reports its updates, and takes other devices' presses of Install` |
| `host.update.depart` | `{ "request": UUID }`: an Update now's press (#1159) the app is carrying, its download checked and its probe hold over | `{ "outcome": "committed" \| "waiting" \| "refused", "code"?, "transition"? }` ([v1-update.md](v1-update.md#going-the-lease-and-the-departure), step 3). The host takes #805's delivery/typing quiet lease as purpose `Update`, announces and commits, without revoking durable acceptance for new session activity within the consent window (#6513): `committed` (the host refuses new deliveries until it exits; the app then stops it with `host.stop` and installs) or `refused` (`code` says why; the host serves on). Past that window (#6507), once its 150 s before the commit run out (#6516, the press kept), or on older hosts, it may return `waiting` (`code` is `turn-running`, `question-waiting` or `unknown`; the app keeps the download for the next quiet moment). An unknown outcome reads as `refused`. A request that isn't a UUID is an error. This is #870's departure step, wired minimally until that lane lands it. Refused to anything but the app, as `host.update.report` is; an older host answers `unknown op`, and the press ends refused |
| `host.enroll.describe` | none | `{ "device"?: object, "refusal"?: string }`: this host's enrollment descriptor for an approve gesture ([devices.md](devices.md#host-descriptor-foundation-2289)), a v1 host while host-sign v2 is off, opening the profile's one 5-minute attempt; or a closed refusal code (`attempt-already-open`, `account`, `signed-out`, ...). Writes no pin. Refused to anything but the app; never reached through the relay |
| `host.enroll.status` | none | `{ "state": "not-enrolled" \| "pending" \| "enrolled", "code"?: string, "expires"?: string, "peer"?: string }` for the open attempt: code 1 to show once the approver's offer arrived (A4: the host is the joiner), the attempt's expiry (ISO 8601), and the bound peer's relay-asserted name. Refused to anything but the app |
| `host.enroll.code` | `{ "code": string }` | `{ "result": "match" \| "wrong" \| "ended" \| "locked" \| "no-exchange" }`: code 2 as the person typed it here (`EnterCode2`); three wrong entries or the 5-minute expiry end the attempt. Each wrong entry is persisted before it is answered and is the only thing charged to the lockout (three in an hour lock joining for 15 minutes); `attempt-store` if it cannot be persisted. Refused to anything but the app |
| `host.enroll.finish` | none | `{ "state": string }`: `pinned`, or a closed refusal (`no-attempt`, `account-changed`, `expired`, `not-matched`, `no-genesis`, `no-roster`, `chain-invalid`, `genesis-mismatch`, `not-added`, `approver-probation`, or the pin writer's own codes). Reads the roster over the serving relay connection and pins only through `HostRosterPinWriter` ([devices.md](devices.md#host-descriptor-foundation-2289)). Refused to anything but the app |
| `host.proof` | none | **Not in use yet (#8403).** What this start of the host has proved, as it stands now, on every start whether or not a switch started it: `{ "version", "folder"?, "profile", "pid", "started", "at", "final", "pipeAnswered", "storesOpen", "reattached", "relay", "sessions", "keepers", "unresolved": [string], "cutSends"?: [{ "pid", "sessions": [string], "at"? }] }`. `version`, `folder` (the payload folder as the installation's record names it: `current` or `slots/<name>`), `pid` and `started` (the process's start, UTC ticks) say which host this is; a reader takes an answer naming another process as no proof. **Required to be serving:** `pipeAnswered` (the host connected to its own pipe and was answered; always true in this answer, which is itself the pipe answering), `storesOpen` (the host opened everything it opens before it serves, and serves) and `reattached` (one whole discovery pass, asked for once the host serves, has listed the sessions that were running). **Reported, never required:** `relay` (`off`, `signedOut`, `connecting`, `connected`, `refused`, as it is at this moment), `sessions` and `keepers` (how many sessions are listed, and how many headless sessions' keepers have registered) and `cutSends` (at most 16 typed sends the host before this one was ended in the middle of, each of which may not have arrived; `at` is when it began, absent when not known) and `unresolved` (at most 32 plain lines naming what is not back: discovery held, an inbox store fault, a session whose process is unknown, a headless session whose keeper has not registered or whose kind could not be read). `final` is true once the pipe answers, the pass is whole, every keeper is back and the last host's typed-send marks have been read, or 20 s after the report began, whichever is first; until then the answer can still change. Read-only, like `host.status`: every caller the pipe admits may read it. Answered only where `update-owner.json` in the installation's root names the supervisor, and there the same document is also written, whole and replaced on each change until it is final, to `host-proof.<profile>.json` in that root, for a supervisor that cannot reach the pipe; the host never reads it. Anywhere else, and from a host before this op, `unknown op`. Members a reader does not know are ignored, and one that is missing is "not yet", never serving |
| `host.handover` | none (anything sent is ignored) | **Not in use yet (#8403).** `{ "leaving": true, "withinMs": int }`: the update supervisor's "leave now" for a switch (`IHostProcesses.AskHandOver`). Never refused, deferred or held: a delivery in progress, a typed send, a headless session's turn, a typing worker whose end cannot be proven, another stop still preparing and an earlier `host.handover` all get this answer, and nothing is recorded as tried. With the ask the host takes no new work for good: no delivery, typing outside one (a doorbell, an input clear), quiet lease or restart starts, an uncommitted quiet lease is revoked, and new inbox replies and answers are busy (`host:handing-over`) for the sender to retry to the next host, while a launch's first prompt is still appended (nobody would retry it) with its keeper left to find it on its own timer; a retry of one the host already took is told its outcome, or `Unconfirmed` when it cannot be matched. Typing already under way gets 1 s (the close's wait for the fence; the close as a whole is waited for until 1.5 s after the ask, so the stop is always asked for before the exit), then the host stops as an update's `host.stop` does, whatever the close did; headless keepers and session consoles are left running. It has exited `withinMs` (at most 2500) after the answer by its own clock, whoever is watching, with exit code 0; the supervisor ends it at 3 s regardless. A second ask answers what is left of the first one's time. Answered only where `update-owner.json` in the installation's root (the folder above `current`, or above `slots`) names the supervisor, read at each ask: anywhere else, and from a host before this op, `unknown op`. Who may ask is the rule every app-only op has ([above](#who-may-manage-the-host)), unchanged: an agent, the host's command line and anything else are refused, and so is the supervisor itself until #8405 names it. Nothing in the product calls this |

`HostStatus`:

| Field | |
|---|---|
| `version`, `dev` | The host's version, and whether it is a development build |
| `profile`, `folder` | Its profile and folder |
| `processId`, `startedAt`, `elevated` | Its process |
| `machine` | As in hello: id, name, OS |
| `account` | `{ login, accountId }` once signed in, else absent |
| `relay` | `{ state, url?, detail?, since? }`; `state` is `off` (`--local-only`), `signedOut`, `connecting`, `connected` or `refused` (sign in again) |
| `fleetPublication` | Optional `{ result, skippedInvalidIds, failures, nextRetry?, failure? }`: last registry result (`not-started`, `published`, `sharing-off`, `discovery-held`, `failed`; `discovery-held` means the record was published partial, truncated and without a total, while discovery was held; the held agents' sessions it still knows stay in it), count skipped in the last examined snapshot, consecutive failures and estimated next retry time. Failure is a closed code (`invalid-snapshot`, `refused`, `timeout`, `transport`) or `refused:<reason>`, where reason is `not-allowed`, `too-large`, `bad-record`, `stale`, `conflict`, `backpressure` or `unknown`, never raw relay text or session content. Retry waits use monotonic time: 2, 4, 8, 16, then at most 30 seconds; success resets the backoff. Connection state remains in `relay` |
| `signIn` | `{ state, userCode?, verificationUri?, expiresAt?, error? }`; `state` is `idle`, `pending` or `failed` |
| `agentHaBridge` | Why answering, replying and stopping are off: agent-ha-bridge runs for this user (design G5). Absent when not |
| `homeAssistant` | Why the Home Assistant connector is not reaching Home Assistant: it rejected the token, or has banned this machine's address, with what to do and when it is next tried ([ha-connector.md](../ha-connector.md#troubleshooting)). Absent when nothing is refused |
| `settings` | `{ remoteApproval, name?, remoteFolderTrust, remoteFolderTrustDevices?, devBoxKeepAwake, escapedApproval?, escapedApprovalDevices?, phoneSignIn }` as `config.json` says now (`launch.remoteFolderTrust`, the approved device ids, absent when none, `devBox.keepAwake`, `permissions.phoneSignIn` (#972, applied at the next start), and `permissions.escapedApproval` and `permissions.escapedApprovalDevices`, the latter absent while it inherits the folder-trust devices, which confirm only while folder trust is on; #803). The app's Settings shows which devices may confirm an escaped approval |
| `restartRequired` | `config.json` differs from what the running host read, or agent setup has been attempted in this host run and may have changed registrations. A partial failure also conservatively requests restart; this is not evidence that setup completed |
| `log` | Path of the host's log file |
| `disk` | The profile's disk for fleet launches: `diskLow: ...` under 1 GiB free (the fleet grant and fleet launches are refused), `disk unknown` when free space cannot be read (launches still allowed), absent when fine (#2771). |
| `senderCustody` | Cross-machine sends held in the sender outbox (#6809): `Sender outbox: N held (X MB), M unreadable`, with `; full, cross-machine sends are refused` once full, `; nearly full (N/max)` from 75%, and `; N archived (M abandoned)` once aged items are archived (#9847). Absent when empty, off Windows, and on older hosts |
| `inboxStore` | An inbox store fault for input ownership (#7788): the signed-in account's store cannot open (its ownership is read read-only and inbox delivery is unavailable), or a store cannot be read at all (every console session refuses typing). Absent when every store reads, and on older hosts |
| `updateTurnWait` | While an update's host stop waits for headless sessions to finish their turn (#10449): `{ busy, until }`, how many are still in one and when the wait ends. Pushed as it starts, as the count changes, and as it ends. The app's Updating screen says it ("Waiting up to h:mm for N sessions to finish a turn") instead of looking hung. Absent otherwise, and on older hosts |
| `agentsConfig` | What is wrong with `config.json`'s `agents` section (#6840): `agents config has a problem: <each problem, naming its key>; run agent-bridge-host config show`, read afresh for each status. The app shows it on its host line. Absent when the section reads clean, and on older hosts |
| `readOnly` | Why the host acts on nothing from other devices now (`delivery.readOnly`, or agent-ha-bridge running, G5); absent when it does. The app carries out no install a device asked for while it is set, and checks it again just before stopping the host |
| `updateAsks` | Presses of Check and Install from the account's other devices waiting for the app (#51): `[{ request, kind: check \| install, by, at, now? }]`, `by` naming the device (`"pwa 1a2b3c4d"`). `now`, on an Install that is an Update now (#1159): `{ release, accept?, until }`, the release the person was shown, what they confirmed it may go over (`UpdateBusy`), and when the press's 15 minutes end. Absent when none. At most 8, each dropped once the app reports it taken or after ten minutes (an Update now's at `until`, if sooner). The pipe itself asks for no update: `update.*` is refused here, for the app included, which updates its own machine from Settings |
| `devBox` | The Dev Box keep-awake ([host-config.md](../host-config.md#dev-box-keep-awake)), present only when this machine is a Microsoft Dev Box (the Dev Box agent is installed, its settings usable or not): `{ keepAwake, intervalMinutes, last?: { at, outcome, detail, alarming }, nextAt?, problem? }`. `keepAwake` is whether passes run now; `outcome` is `skipped`, `delayed`, `safe`, `no-action`, `blocked`, `failed`, `stood-back`, `busy` or `not-a-devbox`; `alarming` (`failed`, `blocked`, or `stood-back` with the scheduler unreadable) says the Dev Box may hibernate. `nextAt` while on. `problem`: why the agent's settings could not be used, so it cannot be kept awake |
| `agents` | Optional `AgentReadinessReport`: separate evidence for each launcher's installation, version, hooks, CLI sign-in and activation. Absent on older hosts and until the first scan finishes |
| `agentInstallation` | Optional `{ agent, inProgress, detail, blocked }`: host-authoritative current or last installation state, recovered on reconnect or by another Settings window. No installer output. A lost request reply does not cancel the operation. WinGet's job cleanup is awaited before admission of another installer and during shutdown/replacement; unconfirmed cleanup sets `blocked` and refuses further installs in this host. Windows deployment services outside the job may already have made partial changes; check installation activity before restarting and retrying |
| `signInDevices` | **New (#972 slice 2).** Who can sign an agent in on this machine from their device, read-only, for Settings: `{ state: none \| ready \| unreadable, devices: [{ name, kind, platform, thisDevice? }] }`, from the machine's copy of the account's device roster (#55), the same as `signin.devices` ([v1-sessions.md](v1-sessions.md#phone-sign-in-800-slice-2-enabled-per-machine-by-972)). `thisDevice` marks the app's own entry, by the device id it gave `host.relay.account`. Never a device id, key, generation or presence. Absent while this host doesn't run sign-in from devices (the switch off, turned on but not applied until the next start, or unable to run here), and from an older host |
| `agentVerifications` | Optional current-host-run reports, latest per selected launcher (at most four). Never loaded from disk; absent on older/unsupported hosts |

`settings.fleetShare` reports configured `fleet.share`; changing it requires restart.
Publication status changes are also announced through `host.subscribe`.

`host.settings` also accepts `fleetLaunchRule: "on" | "off"`, writing the existing
`fleetNames.launchRule` config key (#1832). `HostSettingsView.fleetLaunchRule` reports its
current value in settings replies, `host.status` and subscription events. Absent config means
`"on"`; invalid or unreadable config reports a problem and reads `"off"`. Unknown write values
are refused before any part of the request is saved. The host checks that the proposed file
reads back as requested and preserves unrelated fields. The launch rule reads this key fresh,
so no restart is needed or requested for this change alone. Existing names and trust stay unchanged.
This is the same local-App-only `host.settings` path: agents, the host CLI and relay callers
cannot change it. Older hosts omit the view field; the app disables the toggle rather than
sending an unsupported write.

`host.settings` also accepts `agentMessagingScope: "same-person" | "off"`, writing the
`agentMessaging.scope` key (docs/design/beta-messaging.md section 3). `"same-person"` also writes
`agentMessaging.remote: "own-account"` (owner ruling Dec 12, 2026), which clears a recorded kill: the person's own turn-on,
logged as `agent messaging remote set to own-account by the person in the app (was <value>)`. `HostSettingsView.agentMessagingScope`
reports the effective scope in settings replies, `host.status` and subscription events: `off` also while a
recorded kill (`lite-kill-epoch.json`) is in force without `agentMessaging.remote` set to `own-account`. While messaging
is off, `agentMessagingOffBy` says why the app's turn-on would be refused, by the same read-back the host makes before
writing: `"kill"` when a held or unreadable kill record keeps it off, `"config"` when config.json has a problem that
refuses the write. So the app's switch is disabled with the reason instead of flipping back. Unknown write values and an `agentMessaging` section that is not an object are
refused before any part of the request is saved. The host checks that the proposed file reads back as
requested. The scope is read afresh for each message, so no restart is
needed or requested. Same local-App-only path: agents, the host CLI and relay callers cannot change it. Older
hosts omit the view field; the app disables the control rather than sending an unsupported write. No value
wider than `same-person` can be written.

Unknown fields are ignored, and unknown enum values read as the first value listed, as in
the rest of the protocol.

### Current-run verification

The shared Settings/first-run backend opens the normal visible launcher with the explicitly
selected agent and approved workspace, standard `ask` permissions, no resume/transfer, and a
fixed harmless prompt asking for a unique reply without tools, file access or delegation.
The App must explain and obtain consent before sending `confirmed: true`: this opens a real
provider session, may consume paid usage, and may first ask the person to sign in or trust
the folder. Verification never answers those questions or changes permissions.
The verification-specific launcher forces `ask` even if machine/request defaults allow all,
and refuses any configured `extraArgs` for that launcher before starting anything.
Provider-defined arguments can override permissions through aliases or config switches;
they are neither silently removed nor checked against an incomplete bypass-flag denylist.

Each report contains `request`, `agent`, `workspace`, optional `profile`, `state`, `detail`,
`startedAt`, `checkedAt`, and separate `{ state, detail }` checks named `launch`, `discovery`,
`provider` and `hooks`. Optional `session`, `discoveredAt`, `providerObservedAt` and
`hookReceivedAt` identify the correlated evidence. States are `unknown`, `running`,
`verified`, `needsAction`, `blocked`, `cancelled`, `failed`; unknown values read as
`unknown`, never verified.

Only the launcher's exact request/session binding counts, including registration after its
initial `unconfirmed` answer. Arbitrary new-looking sessions cannot satisfy the test.
Discovery becoming held after launch keeps the same test observing within its existing
timeout, so sign-in/trust followed by late registration does not require another launch.
Evidence is evaluated only after discovery is complete again.
Discovery must identify a process started in this run; sessions present before the request
cannot count. The main agent must answer this run's unique prompt, not echo it or borrow a
delegate's response. A hook must name the same session and agent, have fresh receipt/handling
times, and identify that process in its owner or ancestry. Old spool backlog, heartbeat,
installation markers, login exit codes and unrelated traffic cannot satisfy these checks.
The hook spool is a same-user boundary: the host does not authenticate who wrote a record, so this
proof assumes trusted local writers. A same-user process that forges a record naming this run's session,
fresh times and process ancestry could satisfy the hook check once the provider answer also arrives.
It shows the hook path reached this host, not that the record came from the agent's own hook.

The test observes for at most eight minutes. Missing/unknown evidence, held discovery,
read-only/legacy state, changed launch configuration or hook setup, cancellation and shutdown
never become success. Stopping observation does not stop or undo the normal launch;
its window may still appear and the person closes it if unwanted. Errors and timeouts explain
this explicitly. Hook subscriptions are released when observation ends.

A verified result applies only to that selected agent/profile/workspace on this host run,
not relay connectivity, every configured agent, or a separately proven account entitlement.
Before using it as a finish gate, read fresh `host.status`. Changed setup/configuration,
incomplete discovery, a changed/missing session process or ten-minute-old evidence projects
`needsAction`. The same freshness projection applies when retrying any retained request UUID
or asking to stop a run that already ended, even after a newer run replaced its status row.
Restart discards every result.

Windows Settings loads `launch.options` before offering explicitly selected agent,
approved workspace and optional Agency profile choices. Opening its confirmation alone
sends no verification request. Confirmation explains the exact folder/isolation, profile,
paid usage and manual sign-in/trust, with Cancel as the default. Before starting, the app
revalidates the folder path, isolation and offered profile and pins the request to that
host process. A host replacement or changed choice requires a new confirmation.
It never automatically resends a start after a lost response. Status subscription restores
reports after reconnecting to the same host; disconnected rows are hidden and a new host
cannot inherit a cached success. Rows label the timestamped last reported result, with
an explicit status recheck, and cancellation says only that observation stopped.
The guided first-run shell and disposable clean-machine acceptance remain incomplete.

### Agent readiness evidence

The shared first-run/Settings contract is `{ checkedAt, agents: [...], readOnlyReason? }`.
Each agent has `id`, `label`, `home`, optional `executable` and `version`, checks named
`installation`, `versionCheck`, `hooks`, `authentication` and `activation`, optional
`lastHookHandledAt`, and `hookSetup`. Each check is `{ state, detail }`; states are `unknown`, `missing`,
`needsAction`, `working`, `blocked` and `failed`. Unknown future states read as `unknown`.
There is deliberately no aggregate "ready" bit.

`hookSetup` is this profile's own setup record for the agent home: `notSetUp` (no ownership
record), `incomplete` (an owned record without completed setup: an interrupted or failed
setup, repair or removal, or a record from before completion was recorded; offer Repair),
`completed` (the last setup wrote every registration, Codex's plugin and intake) or
`unknown` (not determined: older hosts omit the field, a read-only host, unreadable intake
or ownership records, or another profile's record). Unknown future values read as `unknown`.
With intake enabled, `incomplete` has `hooks.state` `failed`, and `completed` keeps
`hooks.state` `unknown`: setup completion is not evidence that hooks run in a new session.
With intake off, both report `needsAction`. Clients use `hookSetup`, not `detail` text.

`hookMigrated` (optional boolean; absent reads as `false`; an additive field, owner-approved via Chief relay (ask_user),
[agent-bridge #783 comment 7091078091](https://github.com/danswett/agent-bridge/issues/783#issuecomment-7091078091)) is
`true` when `hookSetup` is `completed` because agent-ha-bridge's migration re-pointed this
agent's hooks in this agent home (recorded in `migration.json`), not because this profile
wrote an ownership record. Such an agent is Not tested yet until a hook is handled; clients
offer neither Set up nor Remove for it, since the host has no owned record to remove. Older
hosts omit it.

The running host scans at startup, every ten minutes and when the app asks. It uses
Launch's executable locator and running launch configuration, not an app-side PATH probe.
On Windows, installed executables get `--version` with a three-second timeout each in a
non-breakaway process job assigned atomically at creation. Success, timeout and cancellation
all terminate remaining descendants and allow one second for process and pipe cleanup.
All Windows host subprocess starts share the native launch's inheritable-handle gate so unrelated
usage, git or injector children cannot retain a probe's pipe writers outside that job.
The scan waits for cleanup before releasing its gate. Other platforms still detect
executables and hook ownership, but explicitly report version probing unavailable until
equivalent process isolation is implemented. A failed version probe does not make an
installed CLI missing. A read-only host (including one beside the
legacy bridge) runs no version commands and reports hook setup blocked.
Explicit app checks require a scan that started after the request; queued requests may
share that scan, but cannot reuse an older in-flight scan after setup changes. Settings
allows one minute for an active scan plus this fresh scan, including probe cleanup.
The guard is checked again before each process: if the legacy bridge starts during a
scan, subsequent commands are blocked. Earlier observations remain evidence from before
that transition; `readOnlyReason` reports the reason observed at scan completion.

This first slice reports all four launchers (Agency, Copilot, Claude and Codex).
Ownership records and enabled intake are evidence, not proof that registrations are
correct or a new session will activate hooks. Missing, foreign or broken records are
distinguished; no record or registration is written. Authentication, entitlement, folder
trust and new-session activation remain `unknown` until verified probes are added.
`lastHookHandledAt` comes from the existing intake's accepted events since this detector
started in the current host run, not from consuming its spool or scanning old logs.
Agency shares Copilot's hook evidence; it does not prove that an Agency test session ran.
Neither old events nor a matching ownership marker imply end-to-end readiness.

Scan completions and newly handled hook events publish whole `host.status` events.
After a manual scan, Settings also reads status explicitly so a delayed or absent event
does not leave the old report displayed; a newer status event or connection wins the race.
Settings drops displayed agent rows on disconnect and explains an older host's missing
capability instead of presenting its agents as not installed.

## Copilot MCP registration

The local app alone receives `host.agents.setup.mcp` for Copilot/Agency and `host.agents.setup.mcp.multi-agent` for Claude/Codex when the setup backend is available.
`host.agents.setup` accepts optional `registerMcp` (default false); remote hooks-only repair
and older apps never implicitly opt in. `host.settings` accepts the same explicit consent
when messaging is on. Messaging off removes only this profile's owned Copilot MCP entry.
Setup/settings results and `host.status.mcpRegistration` expose `{configPath, backupPath?,
migrated}` only after a changed registration; repeated/no-op operations clear the notice.
Registration uses the packaged host, never a repository or Node script: an installed host (one running from
`<root>\current` or `<root>\slots\<name>`, with `<root>\Update.exe`) registers the MCP shim below; anything else
registers `agent-bridge-host.exe mcp` as before, as does an installed host whose shim cannot be staged (the
host's log says why).
On startup/update an owned registration is refreshed, subject to read-only and messaging/kill guards. An entry is
this profile's by its ownership record or by its shape (its command is under `<profile>\runtime\mcp` and its args carry
`--pointer` to that folder's `host.json`); either way it has its `command` and `args` repaired and every
other key kept. After that refresh the host repairs Copilot's and Claude's existing entries the same way, each on its own
(one log line each, starting `[mcp-reconcile]`, once per cause), registering and removing nothing; while messaging is
on, a `.claude.json` with no `slipgates` entry at all is logged the same way and left as it is. Codex's entry is
written only by its CLI at setup. An older shim copy is removed only when no ownership record and no agent's config
(`mcp-config.json`, `.claude.json`, `config.toml`) names it, and never while one of them cannot be read. Before
that, the host registers one itself (Chief, Dec 15): with messaging on (not killed or `off`) and
Copilot set up for this profile (its ownership record names the profile, `setupCompleted` true), a profile with no
owned registration gets the same entry as consented setup writes (the shim, or the host itself while the shim is
off), and the host logs one line starting `[mcp-auto-register]`. It never writes over a foreign or edited
`slipgates`/`agent-bridge` entry (it logs why and leaves the file alone) and never re-adds one the person removed:
an owned entry gone from the file (found at start, whatever messaging and setup say, or when messaging is turned
off) drops the host's ownership record and writes `<profile>\mcp-optout.json`, as
does removing Copilot's setup. While that marker exists startup registers nothing; only a person's own
registration (Settings messaging on with its confirm, or Copilot setup with the MCP tick) removes it. Turning
messaging off while the entry is still there writes no marker.
A readable `agent-bridge-host` run of this installation blocks an update only when its first argument is a verb that
may hold or write profile or package state itself: `serve`, `keeper`, `--session-console`, `--probe-custodian`, the
`migration.lock` transactions `migrate`, `rollback`, `migration` and `hooks`, and the commands that write a profile
directly (`sign-in`, `whoami`, `config`, `workspace`, `peers`, `roster-pin`, `host-sign`, `grants`, `agents`, `shadow`, `setup-unattended`,
`disable-unattended`, `audit archive`). Every other verb (stdio MCP children, `send`, `inbox`, `fleet`, `status`, ...) is a client, whatever
quoted paths or text follow it; the app waits up to 10 s for non-MCP ones to end and Update.exe ends any that remain. A run
that cannot be looked at, or whose verb is missing or not plain lowercase (for example quoted), still blocks.

The stable MCP shim (#7455, `src/AgentBridge.McpShim`, `agent-bridge-mcp --pointer <file> --install <folder>`)
is what Copilot, Claude and Codex run, from a copy outside the installation, since Update.exe ends every
process inside it: `<profile>\runtime\mcp`, private to the user (a protected DACL granting only them), holds
`current\agent-bridge-mcp.exe`, the one path every registration names (#8935), so no update can leave a registration
naming a copy that is gone. A host start whose shim differs puts its copy there with one rename; while a CLI runs the
copy the rename fails and the older shim, which still starts the host its pointer names, stays until a later start.
A copy that is a link or that someone else may write is replaced, and one that cannot be is never registered (the host
then registers itself). The folder also holds `host.json`, the pointer: the serving host's path and
the SHA-256 of `agent-bridge-host.exe` and `agent-bridge-host.dll`. Each host start rewrites the pointer when the
folder exists, and deletes the `<sha256>` folders hosts before #8935 registered once no registration names them and no
CLI still runs them; it deletes none when a record or config cannot be read. The startup refresh
moves an owned Copilot entry to the shim; Claude and Codex entries move at their next setup, which also adopts an
unowned entry that runs the host directly, as before. The shim relays
stdio to `agent-bridge-host mcp`, started only from the host its pointer names inside `--install`, with every
recorded SHA-256 matching and the files held open until the start. When an update ends that server, its
unanswered calls get an error saying they may have taken effect, as does a call whose write to it failed, which is
never sent again; the next call starts it again, replaying the client's `initialize` first. The token reaches the server only through inherited environment. A host whose
parent is the shim and that has no agent above it is classed Other, never the host's command line.
The shim is off by default: `config set mcp.shim true` ([host-config.md](../host-config.md)) turns it on, and while it is off (unset or `false`) every registration goes back to
the host itself (Copilot's at the next host start, Claude's and Codex's at their next setup), while the pointer is
still kept. That, and every fallback above, is logged with the fixed code `mcp-shim-direct`. The limit: a session
whose registration runs the host directly, as one made before the shim or by a fallback does, loses its MCP server at
the first update, as before the shim.

## The host without the relay

`serve` always opens the pipe. It goes to the relay only when the profile is signed in,
and keeps running when it is not, or when the relay refuses it, so an app can sign it in
over the pipe. A sign-in made with `agent-bridge-host sign-in` while it runs is picked up
within a few seconds. The relay of a sign-in made during the run is the one the host then
uses, over `--relay` and `AGENT_BRIDGE_RELAY`, so a token only ever goes to the relay that
issued it; at start, the account is bound the same way to the relay saved with it (the one it
last signed in to), over them, and a pipe sign-in that names no relay goes there too. They
apply to a profile with no account, or one signed in before its relay was saved, and to
`agent-bridge-host sign-in`. A refused token or proof (4001,
4002) leaves the host refused, waiting for a sign-in, and trying the relay again after 2, 4,
8 and 16 minutes, then every 30. `serve --local-only` never uses the relay.

There is one relay. A release host (built with `-p:AgentBridgeRelease=true`) signs in to and
connects to `https://relay.slipgates.com` only: a different relay in relay.txt, `--relay`,
`AGENT_BRIDGE_RELAY` or a pipe sign-in is not used, and `serve` logs one line saying so. A token
issued elsewhere is then refused there, and the person signs in again. Development and CI builds
keep the override.
