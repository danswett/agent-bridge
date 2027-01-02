# The host's config.json

What a host may do on its machine is set by the person who runs it, in `config.json` in the
profile's folder, beside the device key: `%LOCALAPPDATA%\AgentBridge\<profile>\config.json`
on Windows, `~/.agent-bridge/<profile>/config.json` elsewhere (`default` unless
`--profile` says otherwise). `agent-bridge-host serve` reads it when it starts; a change
takes a restart unless noted below ([what is read again](#what-is-read-at-start-and-what-is-read-again)).
Nothing another device sends can change it, except the agent switches a person's signed `manage.agents.set` press sets while `agents.restrictions` is off (`permissions.remoteManage` below).

Meant for tests and diagnostics: `AGENT_BRIDGE_PROFILE_ROOT` (an absolute folder) replaces
the folder the profiles live in, for a host, app or launcher process that has it in its
environment. Do not use `LOCALAPPDATA` for this: Windows' own folder lookup ignores it. A
relative value is never read as the default: the host and the launcher say one fixed line
and exit 2, with no profile read or written. The app does not make that check (#4520).

Local Windows Settings controls and the host's commands edit this file at the machine;
remaining settings are hand-edited by the person. This page is their shared schema.
The operational agent-launch policy keys remain hand-edit only; `config set` accepts
`agents.fleetRoleLaunch` as a foundation-only exception, not launch admission.
That whole policy also has a [local pipe read/set operation](protocol/local-pipe.md#who-may-manage-the-host):
only the person in the local app may set it; a live session read credential may
read it. No UI or remote setting operation is provided by this slice.
The proposed remote app flow below is not available.

## Person-confirmed remote agent policy (proposed, not enabled)

The canonical [AP6 person app-policy contract](design/agent-principals.md#511-person-confirmed-remote-app-policy-contract-proposed)
specifies field classes, person proof, target/profile and baseline/generation binding,
old/new/who audit, explicit confirmation (Cancel by default), verified completion,
Undo and refusal scenarios. It is a design-only beta-exit cut for
[issue 4915](https://github.com/danswett/agent-bridge/issues/4915), not a command,
capability, endpoint, app feature or config change. The schema below remains the
source for what is actually enforced today; parsed-but-unenforced fields must not
be presented as working controls.

No agent may invoke that person path, and no `agents.*` key is added to the Phase A
No-RDP laneDelivery-only allowlist. LifecycleGuard and existing local/remote
refusals remain unchanged. Live editing needs separately accepted receiver/person
authorization, verified reads and atomic baseline/audit/undo integration.
Policy editing does not issue grants, accept workspace/hook trust, manage credentials
or repair kill switches. G7b production verified-reader/adapter integration is still
open: this proposal neither enables **New grant** nor supplies an unverified reader
in its place ([grant contract](design/fleet-grants.md)).

## Remote-change journal foundation (not enabled)

`HostConfigJournal` is a dormant laneDelivery-only storage seam, not a remote
config endpoint or authorization service. In the profile's `host-config-changes`
folder it keeps private, device-MACed `journal.bin` and `head.bin` files, with
atomic flushed writes, bounded history, request/payload/person binding, explicit
prepared/applied/failed/unconfirmed phases and protected before-state for undo.
An unresolved intent, unverifiable file, partial write or mismatched journal/head
refuses further changes; evidence is never silently truncated to make room.
The pair detects corruption, missing sides and rollback of either side alone;
it cannot alone detect restoration or deletion of the entire matching pair.
The production constructor therefore requires a separate private, device-MACed
`host-config-audit\witness.bin` ledger. Each snapshot is reserved there before its
files change and recorded there afterward; preparation succeeds only after all
three files are durable. Missing, stale, corrupt or unresolved witness evidence
refuses further operations, and unwitnessed snapshots are never adopted.
This catches loss or rollback of the complete snapshot pair, or of the witness
alone; it does not prove against restoration or deletion of all matching profile
evidence together. Receiver integration still requires authenticated person
commands, durable request replay checks and actual-config revision/undo conflict
checks. No receiver uses this seam yet, and no existing config-write or
agent-session guard changes.

Cooperating config writers take a profile-local exclusive `config.json.lock`
file lease before reading and keep it through replacement: CLI set/unset and
workspace changes, local-app patches, and migration/rollback config commits.
Workspace admission retains its existing named mutex as well. The file lease
also covers processes in different Windows sessions; contention refuses rather
than reading an old file and later overwriting another person's choices.
The future audited laneDelivery writer must hold this same lease across its
snapshot, journal intent, config commit and terminal fact. This lease supplies
serialization, not person authority, and does not change any caller guard.

The dormant laneDelivery resource seam reads only plain UTF-8 config files
(optional BOM), at most 1 MiB, and refuses duplicate properties, invalid sections
and future schemas. Each open-file read captures and bounds one length before
allocating; a trailing-byte check refuses growth beyond that snapshot.
Revisions hash exact bytes; absence has a distinct revision.
Only the boolean leaf changes. Restoring an absent parent/file removes it only
when empty, never discarding unrelated choices saved later. Unchanged leaf state
does not reformat the file. Checked replace/remove uses a plain-file-only policy on
migration's flushed, displaced-file-verified commit primitive, with bounded comparisons
including restoration. Reads open without following a leaf link and validate the
opened handle before reading. Comparison I/O or access failures count as conflicts,
taking the existing displaced-save restoration and second-save retention paths
instead of cleanup. Retained save locations are reported; direct read/plan
failures still propagate. Links and oversized
racing saves refuse without following the link or discarding the save.
No config contents are exposed through resource
snapshot/plan serialization.
This is not yet a receiver or a complete audited apply/undo transaction.

The dormant transaction coordinator holds the shared lease through live
authorization, host-captured before-state, witnessed durable intent, another
current-authorization check, checked config commit and witnessed terminal fact.
An exact request replay returns its recorded outcome, never reapplies; changed
device/payload/revision/value/action refuses. Previously prepared or unconfirmed
requests stay unconfirmed without retry. A commit without durable terminal proof
never reports success. Undo targets only the latest applied, not-yet-undone
ordinary change, checks the current leaf still matches it, and requires the
person's fresh current revision. Later unrelated config is kept.
The adapter must still verify the existing signed-person proof and current
receiver policy. No relay handler, agent route or capability is registered.

## What is read at start, and what is read again

A setting is read **once, when `serve` starts**, unless it is listed below. Editing it, breaking `config.json` or deleting
the file changes nothing for that setting until the host restarts. In particular the launcher keeps the `launch` settings it
started with, except `launch.workspaces` (below): after `launch.enabled` is turned off or the file stops being readable, a
running host still launches for a person's devices as before (Home Assistant no longer launches, #7686). A launch that asks for a fleet name reads only
`fleetNames.launchRule` again: it is refused if the file is there but cannot be read or parsed, or `fleetNames` is bad or its
rule `off`; not for `launch.enabled` off or a deleted file. **Restart the host to apply such a change.**
The same holds for `permissions.*`, `push`, `delivery.readOnly`, `sessions`, `fleet.share`, `fleet.machineRole`, `load`, `homeAssistant.*`,
`usage`, `security.roster`, `messageDelivery.mailbox`, `messageDelivery.ttlMinutes`, `replies.clearAndSend` and `relayMessages.enabled`.

Read again while the host runs:

- `launch.workspaces`, by the launcher, whenever `config.json` has changed: a folder approved (`workspace add`, the app's
  **Add folder...**) or removed applies to the next launch and to launch choices, with no restart. Entries are read as at
  start (one with a problem is skipped). A file that is deleted or cannot be read or parsed, or whose `launch` section
  cannot be read, keeps the last list read (the start list at first).
- `agentMessaging.*`, for each message.
- `agents.*`, by the checks the `agents.enabled` row lists, by `agent.renew` and for a person's launch
  that names a `coordinatorRole`. Several of these read the whole file, `launch` included, and refuse
  on what it says now. A launch they allow is still started by the launcher with its start-time
  `launch` settings (its workspaces read again, as above).
- `agents.roster.shareMetadata`, for each roster publish.
- `agents.chiefWake`, at each minute's check.
- `fleetNames.launchRule`, for each named launch.
- Hook setup, CLI installation, CLI sign-in and agent verification started on the running host
  check the file's `launch` settings again.
- What the Windows app's Settings changes and applies at once: `launch.remoteFolderTrust`,
  `launch.remoteFolderTrustDevices` and `devBox.keepAwake`. Set by `config set` or by hand, they
  wait for a restart.
- Commands run at the machine, such as `config show`, read the file as it is.

## Finding a live session

`agent-bridge-host sessions find --session-id <ID> [--machine <device-ID>] [--json]`
uses this machine's local host pipe and the session's `AGENT_BRIDGE_TOKEN`, with
the same own-account lite identity, off and kill gates as `fleet.find`; no HA fallback.
IDs are exact live `agent_bridge_` nodes, bare 16 lowercase hex digits, or full canonical
UUIDs explicitly published and bound to the node by the roster. ID selectors still refuse
names, fragments and normalization; lookup recovery never changes or retargets the requested ID.
Only idle, working, waiting, agents and shell sessions on online machines qualify.
`--machine` pins an exact device ID (32 hex digits), never a displayed machine name.
The CLI validates every returned candidate against the requested ID and pin.
Each match has `node`, `machine` (display label when available), `state`; JSON has `result` and `matches`.
The CLI reports absent, stale or offline IDs as loud refusals naming the ID,
including `notFound` replies; its refusal envelope is distinct from the host's lookup outcome.
Exits: 0 one live match; 2 invalid selector/usage; 4 ambiguous (all candidate machines shown);
5 refused with reason; 6 unreachable/invalid host response with stage and reason.
Fleet scripts will call this command in S5; this change does not update those scripts.

**Exact-ID lookup:** the [exact-ID lookup design](protocol/agent-operations.md#fleetfind)
distinguishes authoritative `notFound` (a fresh, complete trusted registry lacks the
live ID, including an ended session) from `coverageUnknown`, `targetUnreachable`,
`lookupUnavailable` and `registryIncomplete` when evidence is uncertain.
The ID CLI's refusal envelope and exit 5 remain unchanged.

`agent-bridge-host fleet list [--json] [--profile <name>]` reads the existing
paged `fleet.list` snapshot, including native fleet names, offline machines and
machines without sessions. JSONL has one `{machine, sessions}` object per machine;
plain output lists each machine followed by its sessions. Nothing is changed.

`sessions find --name <exact> [--machine <device-ID>] [--json] [--profile <name>]`
discovers exact, case-sensitive native roster names, not session titles or HA names.
It reads every page before producing output and refuses incomplete online registries.
Only live, non-stale matches qualify. `--json` emits one object: `{"result":"found","session":{...}}`
for one match, `{"result":"notFound"}` for none, or `{"result":"ambiguous","candidates":[...]}`
for multiple matches. Session objects retain the roster fields, including the exact
machine ID and published session ID and display role when available. Plain output
still lists one roster session per candidate. Exit 3 means no match; exit 4 refuses
ambiguity and lists every candidate. A device-ID pin can disambiguate. This is discovery only:
names do not route actions. Only `fleet.find`'s exact-ID branch can route; its
[display-role branch](protocol/agent-operations.md#display-role-discovery-never-routing)
returns discovery candidates, with names only under `include: "content"`.

## Host enrollment descriptor (dormant)

`agent-bridge-host devices descriptor` is reserved for a person at the machine.
It currently exits 3 with only `no-switch` on stderr, before opening identity or
hostSign custody. There is no config setting, environment override, automatic
enrollment, scheduled task or deployment. #2367 and verified-reader host wiring
are follow-ups; enabling the switch alone will not activate this verb.
HostSign key provisioning is separate:

## Explicit hostSign key initialization

On Windows, a person at the machine runs `agent-bridge-host host-sign init [--profile <name>]`.
This creates protected hostSign custody once. Repeating it reports `existing` with the same
`keyId`, without rotating or rewriting the key. Output contains only `state` (`created`,
`existing` or `missing-key`) and `keyId` when available. Agent/script credentials and
non-person callers are refused. Damaged or incomplete custody is not repaired: it stays
`missing-key` and unsigned. Creating the key does **not** enable signing or acceptance
of hostSign; enabling remains gated by #2366/#2367. Status, enrollment and publishing
never create the key.

## Schema, version 1

### Local roster projection

`fleet.rosterSnapshot` is an opt-in boolean, default false, read before each cycle
and publication. A person edits it in the profile config; `config set` does not
accept this key yet. Invalid/unreadable config refuses the projection.
The [native projection lifecycle](design/fleet-session-registry.md#native-local-roster-projection)
writes `<profile-folder>\roster-snapshot.json`. This adds no live configuration,
scheduled-task retirement, public publisher identity or rollout permission.

### Machine role (`fleet.machineRole`)

`fleet.machineRole` is the person's own claim of what this machine is for: one of
`general`, `agents`, `coordinators`, `ci-only` or `control-plane`
([#4974](https://github.com/danswett/agent-bridge/issues/4974)). Set it with
`agent-bridge-host config set fleet.machineRole <role>`, which refuses inside an agent
session and refuses any other value unwritten; restart serve to apply it. Unset or null
means unknown. Any other value (another word, wrong case, empty, a number, an array or
an object) is a config problem. It is read, not yet published: nothing sends the
machine's `machineMetadata` until reader negotiation and relay-side omission land
([#8996](https://github.com/danswett/agent-bridge/issues/8996) N3). It is untrusted
evidence and grants no placement, launch or routing right.

### Role catalog (`fleet.roles`)

`fleet.roles` holds the definition of each role class ([#6862](https://github.com/danswett/agent-bridge/issues/6862)):
what a session of the role launches with and the brief it is given. It is the native home for
Fleet's `tools/role-settings.json` and `briefs/`. Keys are role-class names (letters, digits and
hyphens, at most 64; at most 64 roles), the same names launch `role` takes. Each value has:

- `kind` (required): `lead`, `builder`, `reviewer` or `helper`.
- `agent`: `agency`, `copilot`, `claude` or `codex`.
- `models` (required): 1 to 4 `{ "model", "effort", "context" }` options, in preference order;
  a reviewer class lists one option per model family. A model is named once.
- `handover`: `{ "transcriptMB": 1-1024, "compactions": 1-1000, "tokens": 1-10000000 }`, at least one.
- `brief`: text of at most 16 KB; no control characters but line breaks and tabs.
- `briefRole`: `builder`, `reviewer`, `lead`, `quality` or `helper`, the standing launch brief the class
  launches with ([shared launch brief](design/shared-launch-brief.md)). A class has `brief` or
  `briefRole`, never both.

Unknown and repeated fields are refused. One bad entry makes the whole catalog unavailable (never a
partial catalog) and leaves every other setting as it is. `agent-bridge-host fleet roles
[--json] [--profile <name>]` prints the catalog, or the problem with exit 1. Role IDs, seats
and routing to the current holder belong to the [roster contract](design/roster-contract.md).
`fleet launch --role <class>` and MCP `launch_agent_session` `role` take the class's model,
effort, context and kind (as display role) from it, and put its `brief` ahead of the caller's prompt;
a conflicting stated value, an unknown class, a brief and prompt over the prompt limit together, or
an unavailable catalog refuses the launch ([details](design/fleet-launch-by-role.md#launch-settings-from-the-role-catalog-6862-n8c)).
A class with a `briefRole` launches with that brief: `fleet launch --role <class> --provider github|ado`
composes it once ahead of the prompt. An explicit `--brief-role` must match the class's; a class with no
`briefRole` takes `--brief-role` or no brief. The provider is always stated, never taken from the
repository; MCP `launch_agent_session` takes the same `brief_role` and `provider`. A review-claim relaunch
of a reader class with a `briefRole` composes it too, with the provider of the claim's repository form
(`owner/repo` is GitHub, `org/project/repo` is ADO); any other form is refused and logged.

The person edits the catalog in the Windows app: **Settings > Role catalog** lists the role classes,
shows the selected class's definition as JSON, adds and removes classes, and saves the whole catalog
through the person-only local pipe op [`host.fleet.roles`](protocol/local-pipe.md#who-may-manage-the-host).
The host checks it by the same rules as above and writes it under the `config.json.lock` lease only
when it would load as sent; a refusal names the problem and writes nothing. Agents, scripts and the
host CLI cannot read or change it there. Save is refused until the page has read the catalog, and the whole catalog travels
in one local pipe message (about 64 KB), so a larger one is edited in the file. The Apple apps have no editor yet (follow-up).

### Session reaper

The host's compiled reaper uses Fleet's lifecycle policy, with one idle reviewer
kept on each machine. `reaper.live` defaults to false. `reaper.machineId` must
match this host, with explicit `isVm: true` and `ownerLaptop: false`; unknown
classification never permits ending. Keep the actual IDs and the `protectedIds`
list in this private profile config, never in the repository.
The policy decides by ID only ([#4745](https://github.com/danswett/agent-bridge/issues/4745)):
a session's name never protects it, ends it or gives it a role. A row needs a whole
session id (8-4-4-4-12 hex, either case) and a recorded builder or reviewer role,
which the adapter still to be built must take from the host's launch record for that
id. To keep a session, list its id in `protectedIds`. Every session is kept when the
protected ids, `protectedNames` or the recorded stop intents were not read, when an
entry of `protectedIds` or of the stop intents is not a whole session id, or when
`protectedNames` has any entry: move those to `protectedIds`.
`approvedReceipt` and `approvedSha256` bind SRE approval to a first dry-run receipt.
Missing tool, custody, completion or PR evidence means KEEP, not a safe default.
The dry-run adapter reads the host's untrimmed stop-safety session form for
questions, errors, current tools and background work, including unaged shells.
Missing process bindings or failed or incomplete transcript reads leave tool/question
evidence unknown, even when cached idle state remains. A skimmed prefix can retain shell
starts but omits pending questions; skipped bytes or oversized lines also leave gaps.
Completeness stays unknown through unchanged and appended reads until a restart parses
the entire transcript. Sessions, transcript-read outcomes, completeness and
process bindings are acquired together; a generation fences the entire discovery
and tailing pass, including process-only changes that do not move presentation
revisions. In-progress updates, held discovery, changed generations or revisions
invalidate the read; its timestamp starts before refresh so a slow read cannot
renew stale evidence.
These observations grant no stop authority. Roles, custody, completion, git/PR
state, verdicts and durable stop intents remain unproved; every native session is kept.
Builders require clean, unstashed, non-operation git state and HEAD contained in
the fresh same-name origin branch; no tracking upstream is required. Reviewers
need explicit CLEAN, or NOT CLEAN at least 60 minutes old, and 60 idle minutes.
The host runs one dry-run cycle when serving; shutdown cancels it. After a
settled cycle the next one runs when a session changes, when the earliest idle
or verdict threshold falls due, or after 15 minutes at most, for config, git and
PR state that raise no event. Cycles never run more than once a minute; a failed
or partial cycle, or `stalePolicy`, keeps the one-minute pass. This does not yet
meet the [session supervisor](https://github.com/danswett/agent-bridge/issues/4887)'s
within-minutes target. The 30-minute builder/60-minute reviewer idle thresholds
and one-local-reviewer reserve are unchanged.
It ships with the host, without a separate task or machine-specific
deployment. Config and snapshot acquisition share a two-minute deadline on a
background worker. A stalled read prevents another read until it finishes;
late results are discarded, and shutdown never awaits that reader.
Each completed cycle atomically writes `<profile>/reaper/receipts/<run-id>.json`
with schema 1, run ID, machine, UTC time, mode, `ended`, and `kept` with reasons.
Unavailable evidence writes a sanitized `problem`, not an empty success.
Filesystem receipt failures are logged, do not report a successful cycle, and
do not fault later timer ticks or host shutdown.
GUID-named receipts are retained for seven days, capped at 256 files and 16 MiB,
including the next receipt. Oldest unpinned receipts go first; unrelated files
and links are not pruned. `approvedReceipt` pins its receipt by run ID, filename
or path, even beyond the age limit. If evidence acquisition cannot establish
the approval setting, nothing is pruned. A full budget (including pinned bytes)
refuses new receipts with a logged failure rather than deleting approval
evidence or growing without limit; later timer ticks still run.
Receipts live in that host's private profile; no central scheduler or durable
fleet ownership is introduced. If the host leaves, its cycles stop.
This slice has no stop adapter: even `live: true` remains dry-run, and `ended`
is always empty. Native launch roles, custody/completion/git/verdict evidence and
recorded stop intents remain unproved by the host adapter, so it keeps every
session. Live approval validation and canary activation are later slices; nothing
here enables them. Stuck Agent-error and idle-reader stops
([#2910](https://github.com/danswett/agent-bridge/issues/2910)) still require the
same native evidence and verified host-enforced stop path in a later slice;
display state alone never authorizes ending.
`reaper.stalePolicy` (default false; any non-boolean value is refused) composes
the shared stale planner into each reaper cycle at a 15-minute threshold on the
reaper's own one-minute pass, with no second timer. When on, the receipt adds `stale`
(the planner's proposed intents per session, with state, revision and entry time)
and a sanitized `staleProblem` for rejected health observations, retaining valid
sessions' proposals; when off, the receipt is unchanged. It never probes, marks,
notifies or ends a session, even with `live: true`. The host has no verified
native health producer yet, so cycles record `staleProblem` and no intents.
Unavailable or unverified evidence, duplicate session ids (including dashed/undashed
GUID aliases), a cycle without a written
receipt or turning the policy off forgets the prior health states, so no state age
survives an evidence gap.

`reaper.supervisorActions` defaults to false and accepts only a boolean. It gates
the supervisor's audited action adapter, not `reaper.live` or stale planning.
Disabled actions are refused and host-logged, without shared audit writes.
Even when enabled, no action is possible
without a separately implemented native authorization/lifecycle boundary; none is
wired here. Intent-audit failure refuses dispatch, outcome-audit failure stays
unknown, and requested is never treated as verified. This adds no live activation.

```jsonc
{
  "version": 1,
  "permissions": {
    "remoteApproval": true,
    "trustedPeers": false,
    "escapedApproval": "confirm",
    "escapedApprovalDevices": null,
    "phoneSignIn": false
  },
  "push": { "enabled": true },
  "delivery": { "readOnly": false },
  "sessions": { "restoreOnStart": true },
  "fleet": { "share": true },
  "fleetNames": { "launchRule": "on" },
  "load": { "enabled": true },
  "mcp": { "shim": true },
  "launch": {
    "enabled": true,
    "workspaces": [
      { "path": "C:\\Users\\me\\repos\\bridge", "label": "Bridge", "isolate": true },
      "C:\\Users\\me\\notes"
    ],
    "defaultWorkspace": "Bridge",
    "defaultAgent": "auto",
    "permissions": "ask",
    "worktrees": { "root": "~/repos/wt", "limit": 10, "idleHours": 12 },
    "profiles": [],
    "defaultProfile": null,
    "resumeCount": 12,
    "agents": {
      "copilot": {
        "path": null,
        "model": "gpt-6.1-sol", "effort": null, "context": null,
        "models": [], "efforts": [], "contexts": [],
        "extraArgs": []
      },
      "agency": { "path": null, "extraArgs": [] },
      "claude": { "model": "opus" },
      "codex": { }
    },
    "transfer": { "serve": true, "receive": true, "maxBytes": 26214400, "maxSourceBytes": null },
    "remoteFolderTrust": false,
    "remoteFolderTrustDevices": []
  },
  "homeAssistant": {
    "enabled": false,
    "baseUrl": "http://homeassistant.local:8123",
    "dashboardUrlPath": "agent-decisions",
    "detailedActivity": true,
    "machineName": null,
    "disposable": false,
    "agentUserIds": [],
    "updates": { "checkForUpdates": true, "checkHours": 0.5 }
  },
  "usage": {
    "publish": true,
    "intervalSeconds": 120,
    "idleIntervalSeconds": 900,
    "copilotAccounts": ["dswett_microsoft"]
  },
  "devBox": { "keepAwake": false, "intervalMinutes": 15 },
  "agentMessaging": { "remote": "own-account", "allowAllTargets": false, "allowAllTargetSessions": [] }
}
```

Comments and trailing commas are allowed. Absent and `null` mean the default,
except an explicit `null` for `fleet` or `fleet.share` disables sharing with a problem,
and `fleetNames` or `fleetNames.launchRule` set to `null` disables named launches with a problem,
and `agentMessaging.allowAllLaunchedTargets` set to `null` turns that grant off with a problem (only absent is its on default).

| Key | Default | Meaning |
|---|---|---|
| `version` | `1` | The schema. A file with a higher version, written by a newer Slipgates host, is not guessed at: remote approval and launching are both off until the host is updated |
| `permissions.remoteApproval` | `true` | Copilot permission prompts may be approved or denied from another device ([host-answers.md](host-answers.md)) |
| `permissions.escapedApproval` | `confirm` | How Approve is given for an approval holding characters the host shows as escapes (bidi controls, hidden characters, right-to-left letters; #803). `confirm`: a two-step confirmation from a person's phone, browser or Windows app this machine approved ([v1-sessions.md](protocol/v1-sessions.md#escaped-approvals)). `machine`: only at the machine. Deny goes from anywhere either way. A value that is neither is read as `machine` and said in the log. Applies when the host restarts |
| `replies.clearAndSend` | `off` | Whether a person's device may clear what is typed in a session's input box and send its reply ("Clear and send", #804). Only the exact word `confirm` turns it on; anything else, or no setting, is `off`. It uses the same approved devices as `permissions.escapedApprovalDevices`. It decides whether `sessions.replyClear` is offered and whether a signed `clear` is acted on. |
| `relayMessages.enabled` | `false` | Composes relay store-and-forward messaging on this host ([slices](design/relay-store-and-forward-slices.md), X2, #5671): the sender's relay route, the receiving relay message lane and a `message-subscribe` on each relay connection. Only a JSON `true` turns it on; anything else is off and nothing of it is built. Read at start. Not ready for use: no host key client exists yet, so with it on every plain cross-machine agent send is refused `keyUnavailable` instead of using the lite path; no host verifies a sender's claim yet (O1), so every incoming relay message stays queued at the relay unopened; and nothing is advertised. Set by editing this file; `config set` does not offer it. |
| `permissions.escapedApprovalDevices` | absent | The devices, by device id, that may confirm one. Absent or `null`: the devices approved for folder trust (`launch.remoteFolderTrustDevices`, as the Windows app's Settings changes them), and only while `launch.remoteFolderTrust` is on, so a device approved there needs no second visit and turning folder trust off (for a lost phone, say) takes Approve from them too. A list, even an empty one, replaces that. Invalid ids are ignored with a problem; a value that is not a list approves none. At most 64. Applies when the host restarts |
| `permissions.remoteManage` | `true` | A person's other device (a phone or browser, or the app on another machine; never this machine's app, an agent or Home Assistant) may restart this host, repair the hooks of an agent this installation set up and, while `agents.restrictions` is off (Phase 1), set its agent switches (`manage.agents.set`: `agents.enabled`, `agents.launch.enabled`, `agents.endWhenIdle.enabled`, the `allowAllLaunch` opt-in, `agents.chiefRole` and the `fleet.roles` catalog; [v1-sessions.md](protocol/v1-sessions.md)), through the relay, each press signed by that device (#801). Restarts are capped at 2 in 6 hours and wait for the host to be quiet; a read-only host never offers it. Read when the host starts |
| `permissions.trustedPeers` | `false` | Transitional full-key remote authorization floor (#402), for disposable-host evaluation only. Restart-only; requires explicitly seeded pins. See [trusted peers](#trusted-peers-disposable-host-foundation) |
| `permissions.phoneSignIn` | `false` | Signing Copilot in again from a person's device (`sessions.signin`, #972): the host runs Copilot's own `copilot login --device-code` and shows the one-time code on that device only. While it runs, **the machine opens a browser and copies the code**. Only a device #55's device roster pins as a person's is offered it (none until that roster ships), and only on Windows. A value that is not `true` or `false` turns everything off, as `remoteApproval`'s does. Applies when the host restarts. See [phone sign-in](#phone-sign-in) |
| `permissions.claudeApproval` | `false` | Holding a Claude Code permission prompt for a person's answer (#1003, [design](design/claude-approval-channel.md)): Claude's `PermissionRequest` hook waits on the host (`approval.wait`), and the prompt is listed as the session's approval under an id new for that prompt, with the exact text shown. Only an answer from a person's device through the relay settles it, and an approval of text the host escaped needs the signed confirmation; an answer on this machine's pipe, from Home Assistant, a timeout or no answer never allows, and Claude shows its own prompt at the machine. Nothing is typed. Windows only, never on a read-only host. A value that is not `true` or `false` turns everything off, as `phoneSignIn`'s does. Applies when the host restarts; run `agent-bridge-host hooks install claude` again after changing it, which registers the hook, or removes it once off (add `--profile <name>` on a host running a profile other than `default`; a setup migrated from agent-ha-bridge refuses `hooks install`, and its hooks come from migration) |
| `delivery.readOnly` | `false` | A host that only shows sessions: it takes no answer, reply, stop, launch, permission approval or transfer from any device, whatever agent-ha-bridge is doing, and says so in `hello` (`machine.readOnly`, "this is a read-only comparison host"), refusing each with that reason. The shadow host beside agent-ha-bridge sets it ([host-shadow.md](host-shadow.md)), so a daemon restart never leaves it acting. Without it, a host is held only while agent-ha-bridge runs (design G5). The signed roster's machine health says why a host is view only as a fixed code (`health.viewOnly`: `config`, `config-problem` or `agent-ha-bridge`) and since when its discovery is held (`health.discoveryHeld`), never the reasons; only relays advertising `rosterHostStateV1` receive them (`MachineHealth.PublishHostState`; [roster.md](protocol/roster.md)) |
| `sessions.restoreOnStart` | `true` | After a reboot or a crash of the host, the sessions that died with it are restored, idle, through the resume path, one at a time, and what cannot be is offered to resume ([host-launch.md](host-launch.md#restoring-after-a-reboot-or-a-crash)). Nothing is ever typed into them. `false` restores nothing, only says what went, in `hello` and one notification, and keeps nothing waiting. A value that is not `true` or `false`, or a file that cannot be read, turns it off, but keeps what died offered (the person may have meant it on). Per machine
| `push.enabled` | `true` | Notifications (Web Push) to the account's phones. `false` sends none and takes no subscription: `hello` leaves `push` out, and `push.subscribe` fails saying the machine doesn't send notifications. For a machine that should be seen but not heard from, as the shadow host beside agent-ha-bridge ([host-shadow.md](host-shadow.md#on-the-phone--relay)) |
| `sessionWatch.enabled` | `true` | Watch this host's sessions for a prompt waiting at least 5 minutes (R1 only), notifying the person through Web Push. Starts nothing when this or `push.enabled` is false; a non-boolean value fails config load. Read when the host starts. No agent delivery, typing, answering or ending sessions. See [session watch](design/session-watch.md) |
| `sessionWatch.ownerRules` | `false` | Also notify the person when a session an agent launched sits idle 20 minutes without delivering (R2) or vanishes with no host end or clean exit (R3). Records each agent launch's owner under `owner-records`. A non-boolean value fails config load. Read when the host starts. |
| `fleet.share` | `true` | Share this host's allow-listed session registry with its own account through the relay. `false` publishes an empty list: online with no sessions. Invalid or unreadable configuration disables sharing and reports a configuration problem. Restart-only; change through the existing `config set fleet.share false` command. Names come only from the host-owned fleet-name setting, never titles, prompts or folders |
| `fleet.machineRole` | unset | The person's claim of this machine's role: `general`, `agents`, `coordinators`, `ci-only` or `control-plane`; unset or null is unknown, anything else a configuration problem. Restart-only; `config set fleet.machineRole <role>`. Read, not yet published ([machine role](#machine-role-fleetmachinerole)) |
| `fleetNames.launchRule` | `"on"` | `"on"` allows explicit fleet names for new sessions: 1-64 ASCII `A-Za-z0-9 _.+()-` with no surrounding whitespace (`FleetNames.IsValidName` plus the launch trim check; [roster-anchor R3a](design/roster-anchor.md#6-implementation-slices-dependency-order)); `"off"` refuses named launches. Absent means on; any other value or an unreadable file fails closed. In the Windows app, Settings > **Allow fleet names for new sessions** saves this same key through the person-only local settings path. Agent sessions cannot change it. Applies to the next launch without restart; existing names, self-rename refusals and trust are unchanged |
| `launch.enabled` | `true` | Launching from other devices at all. `false` leaves `sessions.launch` out of `hello` |
| `launch.hiddenConsole` | `true` | Hide host-launched Windows consoles; a person at the machine can select visible consoles with `agent-bridge-host config set launch.hiddenConsole false`. Restart the host to apply; CLI sign-in stays visible |
| `launch.workspaces` | `[]` | **The approved folders.** A new session starts only in one of these, and a session is resumed only if it ran in one of these folders itself (or in a worktree this host or agent-ha-bridge made for an isolated one, or in its `.agent-bridge-workspace` start folder, [host-launch.md](host-launch.md)), as agent-ha-bridge has it: not in a folder below one. Each is a path, or `{ "path", "label", "isolate" }`. `path` is absolute (`~` is the home folder); `label` defaults to the folder's name, and is what a client names; `isolate: true` starts each new session in a git worktree of its own ([host-launch.md](host-launch.md#isolation)). A folder that does not exist, or a system folder (Windows, Program Files, ProgramData, temp, a drive root), is not offered. At most 64 |
| `launch.defaultWorkspace` | first | The label a launch gets when it names none |
| `launch.defaultAgent` | `auto` | `auto` (the first installed of Agency, Copilot, Claude, Codex) or one of `agency`, `copilot`, `claude`, `codex` |
| `launch.permissions` | `allowAll` | What a launch that does not say gets: `allowAll` launches without permission prompts; `ask` keeps them. A client may choose either per launch, and its Launch form starts at Allow all unless Ask was picked there ([ui.md §6.15](design/ui.md#615-launch-7716) rule 4). Phase 1 default (#7711, owner, Dec 15): it changes only the prompt mode, not approved folders, capability checks or person-only checks. An agent's fleet launch that does not say still asks, and agent verification runs always do |
| `launch.worktrees.root` | `~/repos/wt` | Where isolated sessions' worktrees go. Shared with agent-ha-bridge and every other session: this host only ever adds its own there |
| `launch.worktrees.limit` | `10` | Worktrees this host made, per repository, before isolated launches there are refused, counted after finished ones are removed. `0` is no cap |
| `launch.worktrees.idleHours` | `12` | How long after this host made a worktree it may be removed once finished: clean (no uncommitted, untracked or ignored files but two named build outputs), detached, nothing ahead of its base, unlocked, and no live session in it ([host-launch.md](host-launch.md#reclaiming-finished-worktrees)). `0` removes a finished one at the next isolated launch |
| `launch.profiles` | `[]` | Agency profiles to offer: empty offers every one Agency lists; otherwise those of them named here (all, if none of them is listed) |
| `launch.defaultProfile` | first | The profile a launch gets when it names none |
| `launch.resumeCount` | `12` | How many resumable sessions to offer, up to 50; `0` offers none |
| `launch.resumableKeep` | `0` | How many of the newest Copilot sessions stay resumable; every 6 hours the host moves older ones, never deletes them, to `session-state-archive` beside `session-state`, and never a live, waiting, launched, suspended or inbox-owned headless, or recently active session, nor one any host process or keeper on the machine holds: a resume or keeper shares `<copilotHome>/agent-bridge-holds/<session>.hold`, and a move needs it alone. A resume or keeper start that cannot take its hold within 5 seconds is refused, saying why, rather than run unheld. A session archived by hand is moved back when it is resumed. Each move forgets the cached resume list, and a resume re-checks the session's folder first. Until `launch.resumableArchive` is `true` it is a dry run: the host only logs how many it would move. `0` turns it off; otherwise at least `50`, or it is ignored with a problem |
| `launch.resumableArchive` | `false` | `true` makes `resumableKeep` move the sessions its dry run counted; not `true` or `false`, it is ignored with a problem |
| `launch.resumableMinAgeDays` | `14` | How many days a session past `resumableKeep` must have been quiet before it is moved; at least `1`, or it is ignored with a problem. `config set` refuses to write an invalid `resumableKeep` or `resumableMinAgeDays`; one already in the file only warns when `config set` or `workspace remove` changes another setting; an app workspace approval refuses over it |
| `launch.queue.maxQueued`, `launch.queue.waitSeconds` | `32`, `600` | Agent launches only: how many may wait, first in, first out, for their start turn (1 to 32), and how long one waits (1 to 600 s) while a launch ahead of it or a startup question or held discovery holds it. Beyond the bound a launch is `refused queue-full`; at the deadline it is `failed queue-timeout`, with nothing started. A person's launch is still `busy` |
| `launch.agents.<id>.path` | found | The agent's executable, when it is not where it is usually found (PATH, then its installer's folder). A path that does not exist means the agent is not installed |
| `launch.agents.<id>.model`, `effort`, `context` | none | What a launch that does not say is started with. None means the agent's own default. `agency` uses `copilot`'s |
| `launch.agents.<id>.models`, `efforts`, `contexts` | built in | The values to offer, replacing the built-in lists (and, for models, those the machine's sessions are using). At most 64 each |
| `launch.agents.<id>.extraArgs` | `[]` | Arguments added to every launch of that agent, as written |
| `launch.agents.<id>.account` | absent | Which account the agent's launches use ([design/agent-accounts.md](design/agent-accounts.md)): exactly `{"source":"login"}` or `{"source":"token","name":"<name>"}`. Absent keeps today's behaviour (`launch.copilotAccount`). `login`: the agent's own stored login; for `copilot` and `agency` no check is made and the child gets `COPILOT_GITHUB_TOKEN`, `GH_TOKEN` and `GITHUB_TOKEN` cleared (the child only), so Copilot and the session's `gh` use their own logins. `token`: in this release only for `copilot` and `agency` (Agency wraps the Copilot CLI); the name must be listed for `copilot` or `agency` in `launch.tokens`, or the launch is refused before any worktree or process. Its value is read from this user's credential store when the launch starts, checked like `launch.copilotAccount` against the token's `expectedLogin` (else `launch.copilotAccount`, for `copilot` and `agency` alike: a profile is not an account), and handed to the child as `COPILOT_GITHUB_TOKEN`. Not saved, no credential store (off Windows), the wrong login or a check that cannot finish is refused with a reason naming the token, never its value. `claude` and `codex` refuse a token source (login-only) |
| `launch.transfer.serve` | `true` | Hand this machine's ended sessions to the account's other machines, each on a command a person's device signed for it ([host-transfer.md](host-transfer.md)). `false` leaves `sessions.transfer.serve` out |
| `load.enabled` | `true` | Share machine totals and per-session load numbers through the relay to the owner's devices ([owner clearance, #1150](https://github.com/danswett/agent-bridge/issues/1150#issuecomment-6787433188); [default-on amendment, #1871](https://github.com/danswett/agent-bridge/issues/1871#issuecomment-6790914065)). Also permits `load.get` on the OS-authenticated local pipe, which answers only `state`, `ageMs`, `runQueueAvg` and `staleAfterMs` for launch admission ([#2982](https://github.com/danswett/agent-bridge/issues/2982)): no per-session or per-machine totals, and not widening the owner's relay clearance. Subscriptions and the `load` capability remain relay-only. No names, paths, command lines, PIDs, titles or prompts. `false` leaves `load` out of `hello` and disables all load requests on both channels. Config-only, no environment fallback; read at startup. `config show` and the startup log say whether load sharing is on or off. While on, the signed roster also carries the host's health band (`health.load`: the word and measurement state only, never a figure; [roster.md](protocol/roster.md)), only to relays advertising `rosterLoadBandV1` (`MachineHealth.PublishLoadBand`); `false` leaves it out. A person can opt out with `agent-bridge-host config set load.enabled false`; agents cannot change it. |
| `mcp.shim` | `false` | The switch for the MCP shim (#7455; [local-pipe.md](protocol/local-pipe.md#copilot-mcp-registration)). Off by default: the shim ships off until it is proven on a fleet machine (#7559), as pre-releases reach outside testers. `true` registers the shim as every agent's MCP server; unset or `false` registers the host itself: the owned Copilot entry at the next host start, Claude and Codex at their next setup. The shim's pointer is still kept current for any entry not yet moved. The host logs each such registration with the fixed code `mcp-shim-direct`, as it does when the shim cannot be staged. A session on a direct registration loses its MCP server at the next update. |
| `launch.transfer.receive` | `true` | Bring sessions here from the account's other machines (`sessions.transfer`) |
| `launch.transfer.maxBytes` | `26214400` (25 MiB) | The largest session bundle, compressed, this machine sends or takes: 1 MiB to 200 MiB. A transfer needs it on both machines |
| `launch.transfer.maxSourceBytes` | 10 × `maxBytes` | The most read from disk to pack one, and unpacked to install one: from `maxBytes` to 20 GiB |
| `launch.remoteFolderTrust` | `false` | A person may answer a launched agent's folder-trust question (Trust or Quit) from their phone, browser or Windows app, with a command that device signs ([v1-launch.md](protocol/v1-launch.md#folder-trust)). Off: the question is shown on those devices read-only, to answer at the machine. Set it here, with `agent-bridge-host config set launch.remoteFolderTrust true` (applies when the host restarts), or in the Windows app's Settings (applies at once, so a question already waiting can then be answered); never from another device. Trusting a folder lets the agent run what is in it |
| `launch.workerMcp` | `{}` | For each `role` a coordinator may pass on a launch, the MCP servers (by name, as in the owner's `<Copilot home>/mcp-config.json`) a worker started for that role keeps, e.g. `{"default":[],"review":[],"github":["github-mcp-server"],"workiq":["workiq"]}`. A role not listed keeps none, except the product's own messaging server: `slipgates` (or its pre-rename name `agent-bridge`) is never disabled, so every worker can send and reply. The coordinator MCP tool supplies `default` for an omitted role; configure `launch.workerMcp.default` to list what it keeps. Coordinators needing more must pass an explicit listed role. Null or blank roles are rejected by the tool. Applies only to a direct `copilot` launch that carries a role, never to a person-started launch without one, Claude or Codex; Agency still uses `--profile-only` when a profile is set. This is a cost/context control, not a security boundary or grant to launch. The host reads the server names from the owner's file at every launch (never cached) and passes `--disable-mcp-server <name>` for each one not listed, and `--disable-builtin-mcps` unless `github-mcp-server` or `githubiq` is listed. The log says counts only, never a name. A file that cannot be read refuses the launch. A server added between the host's read and Copilot's own read of the file (milliseconds) would load. Role names are letters, digits and hyphens, matched exactly |
| `launch.copilotAccount` | absent | The GitHub login a Copilot or Agency launch must run as. Every such launch (new, resume, restore) gets `COPILOT_GITHUB_TOKEN`, read from the user-level environment when the launch starts, and the host checks it first with its own two calls (`/user`, then `/copilot_internal/user`) before any worktree or process exists. Absent: any valid token passes; set: the token's login must match (case-insensitive). Refused with a plain reason when the token is unset or invalid, the login differs, or the identity check cannot complete ("could not check the account"). Quota never refuses (owner, Dec 13): zero premium interactions, an unreadable quota or none reported is logged and the launch goes ahead. Agency wraps the Copilot CLI, so it is checked and handed the same token; a profile is not an account and never picks or implies one (owner, Dec 13 19:33). `GH_TOKEN` and `GITHUB_TOKEN` in the session are left alone. On the Copilot CLI's own sign-in (`launch.copilotAuth`) that sign-in's stored token is checked and handed over instead. `launch.agents.copilot.account` and `launch.agents.agency.account` replace this with a login or named-token source |
| `launch.copilotAuth` | `auto` | Which credential a Copilot or Agency launch spends (#6893). `auto`: `COPILOT_GITHUB_TOKEN` when it is set, else the Copilot CLI's own `/login`; a token that is set but fails is refused, never swapped for the sign-in. `pat`: only the token. `cli`: only the sign-in, even with a token set. On the sign-in the host refuses unless `lastLoggedInUser` in `<Copilot home>/config.json` is there, names `https://github.com` as its host (a GHE sign-in, or one with no host, is refused) and matches `launch.copilotAccount` when set (the fix: `copilot`, then `/login` as that account on github.com). It then reads the token that `/login` stored for that login (Windows Credential Manager), checks with `/user` that GitHub says it is that login's, and hands it to the child as `COPILOT_GITHUB_TOKEN`, like the PAT; a missing or rejected one refuses, never falling back to `GH_TOKEN`, `gh` or a PAT. Any other value turns launching off. The log names the mode and the login, never a token |
| `launch.tokens` | `[]` | Named tokens a launch may use, names only: each `{"name", "agent", "expectedLogin"?, "note"?}` (the note is a person's own label), nothing else. A name is 1–64 of `A-Za-z0-9._-`, starting with a letter or digit, and is used once; `agent` is a launcher id; `expectedLogin`, when given, is a GitHub login (1–39 of `A-Za-z0-9-`), never a token value. The value is never in settings: it is the current user's Windows generic credential `AgentBridge/agent-token/<name>`. A list or entry that is not exactly this turns launching off with the reason |
| `launch.remoteFolderTrustDevices` | `[]` | The devices, by device id (32 hex), a person approved here to answer folder-trust questions from. The relay's kind for a device is self-declared, so this list is what lets one answer: with `launch.remoteFolderTrust` on and none approved, nobody can answer from a device. Approve a device in the Windows app's Settings (applies at once), or with `agent-bridge-host config set launch.remoteFolderTrustDevices '["<id>"]'`; a device that may not answer is told its short id. At most 64; invalid ids are ignored with a problem |
| `homeAssistant.enabled` | `false` | The Home Assistant connector ([ha-connector.md](ha-connector.md)): this machine's sessions on the existing agent-ha-bridge dashboard. Runs only while agent-ha-bridge does not, and only with a token (`agent-bridge-host ha token set`, kept protected beside the device key, never in this file). For the audited, person-only rehearsal control use `agent-bridge-host ha off` or `agent-bridge-host ha on`, then restart the host once; neither command uninstalls anything or removes credentials |
| `homeAssistant.baseUrl` | none | The Home Assistant, `http` or `https`, with no credentials in it. Required when enabled |
| `homeAssistant.dashboardUrlPath` | `agent-decisions` | The dashboard agent-ha-bridge's writer generates. Only read, to know when an ended session's card has gone |
| `homeAssistant.detailedActivity` | `true` | What cards carry when this machine has no Detailed activity switch in Home Assistant: the connector creates one when it is missing, so only while it cannot (docs/ha-connector.md, stage 7) |
| `homeAssistant.machineName` | the computer's | The name the entities are keyed on (`agent_bridge_<slug>`). Only for a rehearsal posing as another machine on a disposable Home Assistant |
| `homeAssistant.disposable` | `false` | Says `baseUrl` is a disposable Home Assistant. A development build writes to no other |
| `homeAssistant.agentUserIds` | `[]` | Home Assistant user ids whose presses are an agent's, as agent-ha-bridge's own setting: an answer or reply they send makes the next turn agent-driven (the card's purple edge). A list of strings; `migrate` carries agent-ha-bridge's ([migration.md](migration.md)) |
| `homeAssistant.agentTokenEnvVar` | none | Legacy variable-name metadata carried by `migrate`. The native launcher does not resolve it or inject an HA token; ordinary inherited environment is not managed token propagation. Not the proposed native agent credential (#519); see [ha-connector.md](ha-connector.md#credentials-agent-attribution-and-notifications) |
| `homeAssistant.notifications.enabled` | `false` | The pushes agent-ha-bridge's hooks sent (a question, a permission prompt, a blocked Claude, a finished turn), sent by the connector (stage 5b) |
| `homeAssistant.notifications.service` | `notify.notify` | The notify-style service they go to (`notify.mobile_app_<phone>`, `ticker.notify`) |
| `homeAssistant.notifications.tickerCategory` | `""` | The category a `ticker.*` service is given |
| `homeAssistant.answerButtons.enabled` | `true` | A waiting question's options as buttons on the phones below, answered by a tap |
| `homeAssistant.answerButtons.services` | `[]` | The `notify.mobile_app_*` services to send them to. None: nothing is sent |
| `homeAssistant.answerButtons.maxButtons` | `6` | Buttons per notification, besides "Type an answer" |
| `homeAssistant.answerButtons.icon`, `iconColor`, `color`, `interruptionLevel` | `mdi:chat-question`, `#FFFFFF`, `#FF9F0A`, `time-sensitive` | The notification's styling; an empty `icon` or `interruptionLevel` leaves it out |
| `homeAssistant.updates.checkForUpdates` | `true` | Whether the machine's update entity looks for this host's own releases and serves its Install and Check buttons (stage 6), as agent-ha-bridge's `updates.checkForUpdates`. Only on a copy its updater installed |
| `homeAssistant.updates.checkHours` | `0.5` | How often, in hours (0.1 to 168), as agent-ha-bridge's `updates.checkHours`; a press of Check looks at once |
| `security.roster` | `"off"` | What this host does with the account's signed device roster ([protocol/devices.md](protocol/devices.md)). `"off"`: the host reads the roster from the relay once per connection, verifies it, explicitly reports `unpinned`, and enforces nothing; it never feeds the pin reader. `"observe"`: the host also feeds the relay's roster to its pinned reader on connect and about every five minutes while connected, so a host with a `roster-pin.json` can supply roster-gated operations its verified roster ([observe mode](protocol/devices.md#observe-mode)); it never creates, writes or advances the pin and enforces nothing else. Accepted heads persist separately in owner-only `roster-frontier.json` before membership advances, preventing relay rollback across restarts; write failure reports `frontier-store` and preserves prior membership. Neither mode nor a missing/unreadable pin gates own-account lite messaging or its local fleet routing, whose fresh present host rows carry messaging-only `trust: "own-account"` while `agentMessaging.remote` is on; off or kill refuses that routing as `off`. Separately, the signed-in same-PC app may supply its verified genesis through `host.roster.pin` ([bootstrap](design/roster-v2-transition.md)); the single pin writer's capSign gate still applies and existing pins refuse. Pin read-back also records the frontier in off mode without feeding the serving reader. In observe mode, success feeds the serving reader immediately without a restart; in off mode, it writes the pin without feeding the reader or activating roster-based fleet membership. `"enforce"` (#1359, R3b): everything `"observe"` does, and every request a device makes over a relay channel (an IK first message's early request included) is first checked against the pinned, verified roster ([enforce mode](protocol/devices.md#enforce-mode-the-channel-gate)); a device it does not approve is told `approve this machine` and nothing runs. With no pin or no verified roster every relay device is refused. Never the default and never set by an upgrade: only `config set security.roster enforce` run at this machine by a person, which an agent session cannot do (#67). Any other value is reported in the log and read as `"off"` |
| `messageDelivery.mailbox` | `"all"` | Which Copilot CLI and Claude Code sessions may get messages through their mailbox behind a short doorbell instead of typed in ([design](design/doorbell-mailbox-delivery.md), section 5): `"off"` none, `"fleet"` only fleet-launched sessions, `"all"` every such session. Even then only a session whose current process advertised `inbox-reader v1` with the read verb (or ran `inbox read`) is mailboxed; Codex sessions always get typed delivery, and only Copilot CLI sessions get the one-time probe asking for a read. The default is `"all"` (#6344), so a release update alone turns the doorbell on; a person who wants typed delivery only sets `"off"`. Under `"fleet"` or `"all"`, a new fleet launch of a Copilot CLI session with a prompt already opens with its session id, one `agent-bridge-host inbox read --session-id <id>` to run at start (with `--profile <name>` when this host serves a named profile), and a note that the `owner` section is its user's own words (#5942); a person's launch, a restore, an empty prompt and Claude or Codex launches get no such line. Only `config set messageDelivery.mailbox` run at this machine by a person sets it, which an agent session cannot do. Any other value, a section that is not an object or an unknown key in it is reported in the log and read as `"off"`, as is a config.json the host cannot read or one written by a newer version. `agent-bridge-host inbox readiness [--profile <name>]` (#5943) says whether this host could turn it on: build, setting, whether a mailbox route is wired and the reader ops answer (a probe the host refuses before reading or committing anything), profile routing (only the default profile is mailboxed, so a named profile with it on reads `inert`), and proven readers (none reported in this build); verdict and exit code `ready` 0, `off` 10, `inert` 11 (on, but no route wired, or a named profile), `update-first` 12 (no reader ops) or `unreadable` 20 |
| `messageDelivery.ttlMinutes` | `60` | The longest an unread agent fyi notice waits in a mailbox before it expires and is dropped (a notice's own TTL is 30 minutes, so only a lower value changes it): a whole number of minutes from 1 to 10080 (7 days, how long a closed message is kept). Owner and system words and an agent's normal and urgent messages never expire (#6415). Only `config set messageDelivery.ttlMinutes` run at this machine by a person sets it, which an agent session cannot do. A value that is not a whole number in that range is reported in the log, and the whole section reads as `mailbox` `"off"` and 60 minutes |
| `usage.publish` | `true` | Reading the agents' allowances at all ([v1-usage.md](protocol/v1-usage.md)). `false` asks no vendor anything: `hello` leaves `usage` out, the host neither asks the account's other hosts for their readings nor keeps them (#172), and the Home Assistant connector withdraws this machine's usage sensors rather than leave their last readings with nothing to refresh them (agent-ha-bridge leaves them) |
| `usage.intervalSeconds` | `120` | How often an agent's allowance is read while a session of that agent is open here, from 30 to 86400. While agent-ha-bridge runs for this user the host reads only at `idleIntervalSeconds`, since that bridge is already asking |
| `usage.idleIntervalSeconds` | `900` | How often it is read while none is, from 30 to 86400, and never more often than `intervalSeconds` |
| `usage.copilotAccounts` | `[]` | Further GitHub logins whose Copilot allowance this machine reports beside the account Copilot is signed in as, as agent-ha-bridge's own setting: up to three, each its own row on the phone and the app, under its login, and on the Home Assistant connector's `usage_copilot_2`, `_3` or `_4` by its place in the list. Each is read with the token `gh` holds for exactly that login (`gh auth token --user <login>`) and nothing else, at the idle pace, one at a time; a reading that answers for another login is refused. So `gh auth login` as that account is all the setup there is. Logins only, never tokens |
| `devBox.keepAwake` | `false` | On a Microsoft Dev Box, keep the machine from hibernating on disconnect while the host runs ([below](#dev-box-keep-awake)), as agent-ha-bridge's own setting. Set it in the Windows app's Settings (shown on a Dev Box only; applies at once) or here (applies when the host restarts). `migrate` carries agent-ha-bridge's. Nothing happens on a machine that is not a Dev Box |
| `devBox.intervalMinutes` | `15` | How often a pass runs, from 1 to 30. More than 30 is read as 30 and said, and `config set` refuses it: a pass less often than the pool's grace period (never under 60 minutes) can miss the pending stop entirely |
| `agentMessaging.remote` | `"own-account"` | The temporary AP5-lite mode (#728): `"own-account"` or `"off"`, for the owner's own agents on the owner's own account, ahead of the signed roster (#55), which still gates everything beyond it. The runbook is [protocol/agent-lite.md](protocol/agent-lite.md). On by default (owner decision, Nov 19, 2026, 22:07 PT), but it acts only for a host signed in to the account, with a present same-account peer whose channel key matches its device id ([trust rule](https://github.com/danswett/agent-bridge/pull/3384)), or this host's own exact device id for local delivery; a host with no signed-in account sends and receives nothing. An explicit `"off"`, which `agents lite kill` writes, always stays off, and after a kill recorded in `lite-kill-epoch.json` only an explicit `"own-account"` turns it on again. Read afresh for each message, so changing it needs no restart and switching it to `"off"` holds from the next message. The legacy connector has its own Home Assistant fallback; `agent.send` never falls back to it. An install or upgrade never writes it. `agentMessaging.scope` below is the same switch under the name a person sees: `"off"` in either key wins, and after a recorded kill only this key set to `"own-account"` turns messaging back on |
| `agentMessaging.scope` | `"same-person"` | [beta-messaging.md](design/beta-messaging.md): whom agents may message, `"same-person"` (the same signed-in account, on any of its machines) or `"off"`; replaces `remote` as what a person sees. Read afresh for each message; `"off"` here or in `remote` wins, an unknown value is off and reported, and an explicit `"same-person"` counts as the explicit on that `allowAll*` and `laneDelivery` need. Set by a person in local Windows Settings with **Let my agents message each other across my machines**, or with `config set`, never from an agent session. The Settings change applies immediately. With it on and Copilot set up, `serve` registers slipgates as Copilot's MCP server at start, never over a foreign entry and never again after the person removed it ([local-pipe.md](protocol/local-pipe.md#copilot-mcp-registration)). After a recorded kill only a person setting `agentMessaging.remote` to `own-account` turns messaging back on: turning the Settings toggle on does that too (owner ruling Dec 12, 2026), writing `remote: "own-account"` with `scope` and logging it, while `scope` written any other way, an absent key and `config unset agentMessaging.remote` never do. The toggle is disabled, with the reason, only when its write would be refused (a held or unreadable kill record, or a config.json problem) |
| `agentMessaging.allowAllTargets` | `false` | Counts only while messaging is explicitly on in this file (`agentMessaging.remote` is `"own-account"` or `agentMessaging.scope` is `"same-person"`); the default never opens allow-all. Master switch for the existing exact-list path: a target also needs its exact session id in `agentMessaging.allowAllTargetSessions`. Independent of the all-launched switch below |
| `agentMessaging.allowAllTargetSessions` | `[]` | Exact session ids allowed to receive own-agent text while `allowAllTargets` is true, only if this host launched the session (in `ask` or allow-all mode) and its recorded pid and process start time still match. Launch records survive host restarts in the host-owned, device-key-authenticated `lite-launches.bin` beside this file; dead or changed processes are pruned, and an unreadable or tampered record loads empty. Even listed sessions started by hand are refused as `notReplyTarget`; names and wildcards never grant access. Read afresh for each message |
| `agentMessaging.laneDelivery` | `true` | Switch for the production Copilot, Claude and Codex host queue ([message-delivery.md](message-delivery.md#phase-1-path-owner-decisions-nov-22-2026-1413-and-1414-pt)); Phase 1 S1-S6 are merged. On when absent, so a fresh install and an upgraded one behave the same ([#6160](https://github.com/danswett/agent-bridge/issues/6160)): nothing is written on upgrade, and an existing file's absent key reads on. A person's explicit `false` stays off. `LaneComposition` reads it with messaging on (`remote`/`scope` not `"off"`, and no problem in a section that names neither) and `liteKill.On`; it needs no explicit on, unlike the allow-all grants. Invalid/non-boolean values or an unreadable file are false. Read afresh, no restart. A fresh install also writes it ([#5883](https://github.com/danswett/agent-bridge/issues/5883)): when `serve` starts the default profile and finds no `config.json`, `key.json`, `device-key.json`, `device-key.dpapi`, `account.json`, `lite-kill-epoch.json`, `intake.json` or `migration.json`, it creates this file, create-only, with `"scope": "same-person"` and `"laneDelivery": true`, before the device key is made. An added profile or one first touched by `migrate` or another command that loads the identity is never written, and a failure to write leaves no file; either reads on unless the person set it false. `agents lite kill` still turns it off, and after a kill neither the seeded `scope` nor the absent default turns it back on; `config set agentMessaging.laneDelivery false` turns it off too. Authorized busy sends with a verified process binding become node-bound durable `queued` after protected-payload and journal flush (sender exit 6, never resend or HA fallback); otherwise only memory-only `pending`. Delivery waits for a positively idle session (a Copilot turn in the [background-only wait](protocol/agent-lite.md#copilot-background-only-wait) is held until it ends, #6307) and an empty input box. Startup recovers never-handed-off queued payloads through current account/process/grant fences; any prior handoff is never replayed. Native Ctrl+Q and Tab remain unqualified and disabled, except Copilot's Ctrl+Q while `agentMessaging.copilotBusyQueue` (next row) is on. The failed-stop pump limitation remains documented in message-delivery.md. Fleet flag registry: [#651](https://github.com/danswett/slipgates-fleet/issues/651) |
| `agentMessaging.copilotBusyQueue` | `false` | Opt-in busy delivery of agent messages to a working Copilot (#6154, [busy-session-delivery.md](design/busy-session-delivery.md)): normal sends type, wait 300 ms, then Ctrl+Q; an urgent handoff (lane priority `urgent`, which still needs the person-issued agent-priority grant and its 3/hour cap) additionally uses Enter at most once per session per 60 s and otherwise Ctrl+Q; idle sends use Enter. The key is chosen from the screen after the paste. Confirmed only by the matching transcript `user.message` (a Ctrl+Q send needs `delivery: "queued"`) within the lane's fixed 60 s. Counts only with an explicit on (`remote: "own-account"` or `scope: "same-person"`) and `liteKill.On`. Invalid/non-boolean values or unreadable settings are false. Read afresh per send, no restart. The person's own normal message to a working Copilot uses Ctrl+Q with this off too (#6805). |
| `agentMessaging.claudeBusyQueue` | `false` | Legacy-only opt-in for typing once into a working Claude so Claude Code queues the message ([message-delivery.md](message-delivery.md#busy-sends-to-claude-let-claude-code-queue-part-of-2568-proposed-owner-decision-pending), #3828). Counts only with an explicit on (`remote: "own-account"` or `scope: "same-person"`), `liteKill.On`, and `laneDelivery` off. Invalid/non-boolean values or unreadable settings are false. Read afresh, no restart. Historical implementation prerequisites and the separate owner-approved qualification/activation requirement remain in the linked legacy design. With `laneDelivery` on, normal Claude sends always use the strict host-held queue until idle, regardless of this flag; the former option-2 coexistence behavior is superseded. No flag is enabled by an upgrade, apart from the absent `laneDelivery` default above (#6160). |
| `agentMessaging.allowAllLaunchedTargets` | `true` when absent | Per-machine boolean messaging switch: only with an explicit on (`remote: "own-account"` or `scope: "same-person"`, which a fresh install seeds), every live session recorded as launched by this host (`ask` or allow-all, #6159) can receive without a per-id list or the existing list-path master switch. On when absent ([#5884](https://github.com/danswett/agent-bridge/issues/5884)), so launched sessions receive by default; a person sets it `false` to withdraw that. The existing `allowAllTargets` plus exact-list path is unchanged. Hand-started sessions never qualify, permission mode never decides receipt, and off and kill still refuse everything. Invalid/non-boolean values are false. The launch file is atomic and same-user-only. No remote launch authority or new trust level. Read afresh for each message |
| `agents.enabled` | `true` (Phase 1) | Phase 1 (owner, Dec 13): on unless stated `false`. With `agents.restrictions` `on`, an unstated switch is off (a stated `true` stands); a stated `"agents": null` is off. The agents policy (#720, [design](design/agent-principals.md), "The per-machine policy"). While it is off these are refused: agent grant launches (a `session.launch` with a `grant` on the local pipe; checked by the host that receives it, one sent from another machine included); script fleet launches and `scripts grant-fleet`; `agent-bridge-host grants issue` (`grants list` and `grants revoke` still work); `fleet.end` and `fleet.resume`. An agent's `launch.options` offers nothing to launch while it is off. A broken `agents` section turns the policy off, so the same things are refused (`launch.options` too), while `agent.send` carries on (see below the table). With the other fleet launch settings already in place, turning it on admits script fleet launches. An agent's pipe launch with no grant is refused while `agents.restrictions` is `on` (below); grant launches also need a `read+reply+launch` credential, now issued by a person's supported ticked launch (#4460; next rows). Home Assistant no longer launches (HA retirement H3, #7686), so no HA press reads this boolean; this repository's .NET MCP server uses the native Phase 1 grantless `session.launch` path with restrictions off, retaining account, workspace and kill-switch checks. A host that sends a grant launch to another machine does not read it either. **It is not a switch for agent messaging:** `agent.send` does not read it; it follows `agentMessaging.remote` and `agentMessaging.scope` above, on by default. Turning it off changes no credential's scope. **Several `agents.*` keys below are parsed but not read yet; their rows say so. An invalid value in one of them is still a section problem, which refuses what this row lists.** **Changed only at the machine, by editing this file:** `agent-bridge-host config set` refuses `agents.enabled` and these operational launch-policy keys (`agents.fleetRoleLaunch` below is a foundation-only exception); no agent changes this switch, and no other device does except a person's signed `manage.agents.set` press while `agents.restrictions` is off (Phase 1, `permissions.remoteManage`). Those checks read it afresh, no restart. Absent section (or no config.json): agents and agent launch are on (Phase 1), every grant below is off, and the limits are the defaults. To turn agents off, state `"enabled": false` |
| `agents.credentialDays` | `7` | From 1 to 7: how far `agent.renew` may extend a session credential. **Issue does not read it:** a session's credential is issued for 7 days whatever valid value this has, and a lower value never shortens one. Any problem reported for the `agents` section refuses every renewal; `agents.enabled` and `agents.issue.*` do not stop one |
| `agents.issue.launched`, `agents.issue.adopted` | `none` | The scope a credential gets at issue: `none`, `read`, `read+reply` or `read+reply+launch`. **Not read yet:** on Windows a launched session is issued `read` and a fleet worker `read+reply`, with the default `none` too. **Built (#4460):** a person's new supported launch with the app's "May start agents" tick (ticked by default on every new launch, owner ruling Dec 14; the person may untick it) sends `agentScope: read+reply+launch`; after the combined `agents.enabled` / `agents.launch.enabled` check, `AgentCredentials.PrepareScoped` mints it at depth 0. A new Codex session gets no credential because its id is not known yet (agent/fleet Codex launches refuse); its tick is hidden. An adoption gets `read`, `read+reply` or `read+reply+launch` (#10155), as the person chose. macOS and Linux hosts issue none |
| `agents.launch.enabled` | `true` (Phase 1) | On unless stated `false` (owner, Dec 13); with `agents.restrictions` `on`, unstated is off (a stated `true` stands). The agent launch policy switch, read afresh with `agents.enabled` by agent grant launches, `grants issue` and the launch gate; also checked for a person's scoped launch and the `launch.options.agentLaunch` offer. Agent grant launches are wired; an agent's pipe launch with no grant is refused while `agents.restrictions` is `on`. Script fleet launches, `fleet.end` and `fleet.resume` do not read it. B2 (#2172) added in-process hourly caps and request memory, which apply to agent grant launches only |
| `agents.outbound.remote` | `false` | Whether this machine's agents may reach other machines. **Not read yet:** `false` does not stop `agent.send` reaching the account's other machines; `agentMessaging.*` above governs that |
| `agents.outbound.allowAgentLaunchedToLaunch` | `false` | Whether a session an agent launched may itself launch. **Not read yet:** no valid value changes anything; a value that is not true or false is a section problem |
| `agents.inbound.local.*`, `agents.inbound.remote.*` | all off | Agents on this machine, and on the account's other machines. `read`: `any`, `agent-launched` or `none` (`none`). `reply`: `forced-ask`, `agent-launched` or `none` (`none`). `gate`: `off`, `quiet` or `push` (`off`). `allowAllTargets`: `false` or `{ "workspaces": "same" or "any" }` (`false`). `coordinationGroups`: `false` or `{ "maxHours": 4 to 24, "perMemberPerDay", "perGroupPerMinute" }` (`false`). `launch`: `false` or `{ "workspaces": "approved" or [labels], "permissions": "ask", "agents": [ids], "profiles": [names], "allowAllLaunch": true or false }`, with `permissions` stated (`false`); `allowAllLaunch` (`false`) lets a grant permit `allowAll`. `inbound.remote.fromMachines`: `"any"` or a list; none by default. **Only `inbound.local.launch` is read** (by agent grant launches, `grants issue` and an agent's `launch.options`). No other key here is read yet, so `none`, `false` or an empty `fromMachines` does not stop `agent.send` |
| `agents.resume.roles` | `[]` | **Leave unset/empty: resume is on HOLD until trusted own-lane enforcement exists** ([agent-resume.md](design/agent-resume.md)). Role names (letters, digits and hyphens, up to 64) whose recorded launch role may call `fleet.resume`; empty means off. A person's ticked launch can now mint the required depth-0 `read+reply+launch` credential, but the tick grants no lane isolation and the owner's own-lane limit is not enforced. No enabling instructions are authorized. A non-empty list also refuses a person's launch that names a `coordinatorRole` not on it |
| `agents.chiefRole` | unset | The coordinator role name (letters, digits and hyphens, up to 64; exact case) whose sessions are the Chief ([#6860](https://github.com/danswett/agent-bridge/issues/6860)): the one session in `chief-seat.json` beside this file when it names that role, as the process it seated (its launch-recorded incarnation, never a one-shot; a resumed session is not the Chief until it is seated again, unless this host itself resumed or re-bound it, when the seat follows; owner Dec 31, 2026 22:05 PT), else a session a person launched with that `coordinatorRole`, whose live process is a lead, may end any session of the account by record at any scope, restrictions on or off, each end audited ([#10503](https://github.com/danswett/agent-bridge/issues/10503); [host-launch.md](host-launch.md)); `fleet end --chief-override` from anyone else is refused. The seat holds one session at a time: the person's **Make Chief** tap in the app (a signed `manage.agents.set` `chiefSession`; `null` clears it) puts a session in it, and the Chief hands it to the session it launches with `--role` set to this role, audited `fleet.chief.handoff`; an unreadable seat means nobody is the Chief. Set only by the person: at the machine (guard #67), or with a signed `manage.agents.set` press from their other device while `agents.restrictions` is off (`permissions.remoteManage`). Unset means nobody is the Chief; an invalid value also means nobody is, and is a section problem, which refuses what the `agents.enabled` row lists. It moves to the account-wide `FleetRoleAccountPolicy.ChiefRole` when the account store ships |
| `agents.chiefWake` | unset (off) | Minutes, a whole number from 5 to 120, between the host's own wakes of the Chief (owner decision, Jan 1, 2027 15:05 PT: the Chief has no timer of its own, and loops in its session or scheduled tasks could not keep one). Every that many minutes from host start, the session in `chief-seat.json` gets one short host mail (sender `agent-bridge-host`, as the compaction-cap alert), `WAKE HH:mm PT (host chiefWake every N min): check releases, open PRs, reviewers, host health; update the owner.`, queued like any other mail: it waits for a running turn, and after the host's hold may be steered into a long-running one, as other queued mail is; wakes alone held behind an open turn (every one still queued, counted from the inbox, wherever the seat has gone) never make it eligible for the automatic stuck-turn cancel (`agents.headless.cancelStuckTurns`), though other held mail still does; `host.log` says `chief wake -> <first 8 of the session id>` for each. Only while the seat names the role `agents.chiefRole` names and its holder is live here as the incarnation seated (or the one this host's resume moved the seat to); read again at each wake, so a handoff or resume is followed. Nobody seated, or a holder not live, gets nothing. While a session's last wake is unread (queued, or admitted and not yet final; a settled steer is final), no other is added, but a wake left unread more than one interval holds nothing back, so a stuck receipt costs at most one wake (kept in memory, so a restart may add one). If the host cannot tell whether it was read, it says so once in `host.log` and wakes anyway. Absent, `null` or `0` is off; any other value turns only the wake off, said in `host.log` and by `config show`, never a section problem (nothing else in `agents` is refused for it); `config set agents.chiefWake` refuses it, but it never blocks a change to another key. Set only by the person: `agent-bridge-host config set agents.chiefWake 15` at the machine (refused inside an agent session) or by hand; `manage.agents.set` does not take it. It takes effect within a minute; no restart is needed |
| `agents.compactionCapAlert` | `[]` | Role names (letters, digits and hyphens, up to 64; the role catalog's ids, e.g. `["chief", "engineering-lead"]`) whose sessions on this host get host mail when a session reaches the compaction cap of 15 ([#10391](https://github.com/danswett/agent-bridge/issues/10391); `session.compactionCap` in [v1-sessions.md](protocol/v1-sessions.md)). An agent-driven session at the cap is first told to write its handover and stop; a person's is never told. A role is matched by the launch role recorded for a live session here; a role no session here holds is sent through its relay role seat to the holder on another host, as `fleet.find { role }` routes it, from the host's read+reply principal `agent:<machine>/host:compaction-cap` (never the owner, so no keeper is woken), and retried every 5 minutes until that host takes it ([#10434](https://github.com/danswett/agent-bridge/issues/10434)). A role held nowhere (or only by the capped session), or an empty list, marks the alert `alert-unrouted` and logs why. An invalid list alerts nobody and is a section problem. Read at each alert |
| `agents.inbound.exclude` | `{ "sessions": [], "workspaces": [] }` | What agent grant launches, `grants issue`, `fleet.end` and `fleet.resume` refuse to act on or for: a session, selected by its id, as caller or target, and a workspace, by its label. **Read only by** those four. `agent.send`, an agent's `launch.options` and script launches do not read it, so an excluded session can still be sent messages. Every entry is kept, however long the list. `sessions` takes session ids only (lowercase UUIDs, 8-4-4-4-12; a title, fleet name or node id is not one): any other entry, or a value that is not a list, turns the policy off and is said, and what the `agents.enabled` row lists is then refused |
| `agents.limits.*` | `maxDepth` 3, `conversationMessages` 20, `conversationMinutes` 60, `perPairPerMinute` 6, `perTargetPerMinute` 12 | Each can only be lowered: the default is also the ceiling, and zero, a negative, or a larger number is read as the default and said. **Not read yet:** no valid value changes anything, but zero, a negative or a larger number is a section problem, which refuses what the `agents.enabled` row lists |
| `agents.limits.launchesPerOriginPerHour`, `launchesPerMachinePerHour`, `liveAgentLaunched`, `agentLaunchedIdleHours` | `3`, `10`, `6`, `2` | Person-set whole numbers from 1 to respective hard ceilings `60`, `60`, `60`, `24`; defaults unchanged. All four must be stated when `agents.launch.enabled` is true and `agents.restrictions` is `on`; with restrictions off (the Phase 1 default, [#6382](https://github.com/danswett/agent-bridge/issues/6382)) a missing one is its default. Invalid or null values, and missing required ones, are reported at load and refuse what the `agents.enabled` row lists; they are never read as unlimited. Changes apply on the next gate check without restarting the agent or clearing existing hits. **The hourly caps and `liveAgentLaunched` apply to agent grant launches only,** local or received. Script fleet launches are neither counted against them nor refused by them. The launch gate counts in memory. It refuses before the grant reserves a slot, so a launch the gate refuses takes no hourly or live slot and nothing from the grant's counts below, but a live-limit or hourly refusal spends one launch attempt (`launchAttemptsPerOriginPerHour`, 20 an hour by default). A launch refused or failed after the grant's reservation still counts against the grant's hourly and daily limits. The caller of a launch the gate refuses is told `policy` (or `audit-unavailable`), not the gate's reason: `rate-limited` with its retry seconds, and `live-limit`, appear on the gate's audit row. The gate's counts reset on restart. Each grant also keeps its own counts on disk, capped at no more than these values (hourly: the lower of the two hourly caps; live: `liveAgentLaunched`) and refused as `grant-exhausted`; they count per grant, not across the machine. Raising host policy never widens existing grants. `agentLaunchedIdleHours` is not read by anything that runs: nothing ends an idle agent-launched session by it (an invalid value is still a section problem); launched reviewers are ended after 10 quiet minutes unless `agents.endWhenIdle.enabled` is stated `false`. Time-boxed overrides of these four are a later slice |
| `agents.fleet.workspaces` | `[]` | Workspace labels script fleet launches may use. Each must also be in `launch.workspaces` with `isolate: true`. Read by script fleet launches, afresh for each |
| `agents.fleetLaunch.enabled` | `false` | The fleet route (a script credential with the `launch:fleet` grant, the F7 dispatcher's way to start workers). Off until the owner sets it here; never read from a wire request, and no operation an agent can call writes it. See [host-launch.md](host-launch.md), "Fleet launch caps". |
| `agents.headless.copilot` | `true` | The person's switch that admits new headless Copilot launches and adoptions on this host ([session-adoption.md](design/session-adoption.md) section 4). Unstated, it follows `agents.enabled` (owner, Dec 15: headless is the default), so it is on wherever agents are on and off on a host whose agents are off (`agents.enabled` `false`, `agents.restrictions` `on` with `enabled` unstated, or a stated `null` `agents` section); a stated value always stands. `config set` refuses any `agents.*` key while `agents` is stated `null`. A person sets it with `agent-bridge-host config set agents.headless.copilot false` (or `unset` for the default), read fresh with no restart. Turning it off refuses only new headless launches and adoptions, never an inbox-owned or adopting session. A keeper this host already spawned, or one replaying its acknowledgement after a host restart, still registers while it is off; before the headless path is composed, `keeper.register` is refused `headless-off`, naming this setting. |
| `agents.headless.claude` | `false` | The person's switch for headless Claude launches on this host (a keeper running `claude -p` over stream-json; [inbox-contract.md](protocol/inbox-contract.md)). **Off unless stated `true`**, whatever `agents.enabled` says, and independent of `agents.headless.copilot`: stating one leaves the other as it was. Not yet read by any launch path: no headless Claude session is admitted while the keeper wiring is inert, so setting it changes nothing today. A headless Claude keeper is ask-only: it is never started with a flag that approves tools without the person. Set with `agent-bridge-host config set agents.headless.claude true` (or `unset`); read fresh, with no restart. |
| `agents.headless.forms` | `true` | The person's switch for the forms (ask_user) a headless session's agent may open on this host. On unless stated `false` or `null` (as with the other switches, a stated `null` turns it off); a config the host cannot read counts as off. A person sets it with `agent-bridge-host config set agents.headless.forms false` (or `unset` for the default); it is never set by `manage.agents.set` or any agent. It is read at each keeper registration and sent on the `keeper.register` ack, so it applies from the next launch with no restart. |
| `agents.headless.cancelStuckTurns` | `true` | The host's automatic cancel of a stuck headless turn (FABLE-TURNS-REVIEW step 9, on by default by the owner's decision): a turn its keeper reports open with mail held behind it, while the session has shown nothing running (no background agent or shell, no question, not working) for 10 minutes, is cancelled once as the host, exactly as `turn.cancel` would ([inbox-contract.md](protocol/inbox-contract.md)). A turn whose agent is still doing anything, a looping one included, is never cancelled by this; that stays a lead's call. A stated `false` or `null` turns it off. A person sets it with `agent-bridge-host config set agents.headless.cancelStuckTurns false` (or `unset` for the default), read fresh with no restart. |
| `agents.roster.shareMetadata` | `false` | The person's consent to publish this host's session metadata groups on the roster ([#4972](https://github.com/danswett/agent-bridge/issues/4972); [fleet-registry-extension.md](protocol/fleet-registry-extension.md), negotiation and consent). Off unless stated `true`, whatever `agents.restrictions` says; absent, `null`, `false`, or a malformed value or `agents.roster` section shares nothing. A person sets it at the machine with `agent-bridge-host config set agents.roster.shareMetadata true` (or `unset` to turn it off), read fresh for each publish with no restart, so turning it off stops the next one. It gates the launch group (which request launched each session, and whether a person or an agent asked), sent only to a relay offering `rosterMetadataV1` and `rosterMetadataLaunchV1`, and held back by every host until readers negotiate the groups they take ([#8996](https://github.com/danswett/agent-bridge/issues/8996)); a session with no launch record carries none. It also gates the assignment group (that the session's activation holds a committed assignment, and whether the launch, a person or the session itself wrote it), held back the same way; it names no repository, issue, PR or provider yet, so it is published as unknown, and a released or absent assignment carries none. `config set` refuses to run inside an agent session, and `manage.agents.set` does not take it, so no agent or remote press can turn it on. |
| `agents.endWhenIdle.enabled` | unset (on) | The host ends a session an agent launched with `--end-when-idle` ([#5650](https://github.com/danswett/agent-bridge/issues/5650), parity slice). It ends at the session's first quiet idle after work, held 30 s. Quiet means no question, attention, background agent or shell (an agent whose end notice is still owed counts) and no deferred delivery. Only the launched process qualifies: a resumed session never does. The end applies `fleet end`'s own rules (approved workspace, exclusions, no uncommitted or unpushed work), rechecks all of this just before any effect, goes through the same agent gates as `fleet end`, and is audited as `host:end-when-idle`. A refused end waits for new work; a busy one is tried again. This end is on by default, with no person press and without `agents.enabled` (Chief S54, Dec 16: hosts that never set the old opt-in kept every `--end-when-idle` headless session running); with this key stated `false`, or stated `null` (read as `false`, with no load problem), neither end runs and the host log says `end when idle: off (...)` once; removing the key from this file restores the default (`config set` and `config unset` do not take it). The host also ends a session an agent launched with display role `reviewer` (never a resume or a lead), without `--end-when-idle`, once it has been quiet for 10 minutes after work, under the same rules, so one-off readers do not pile up; a reviewer launched with `endWhenIdle` stated `false` is never ended this way. A reviewer whose last turn ended on an agent error (its attention is an error, such as a provider decline or a model failure; never a sign-in wait or a session not responding) counts as quiet for this end only, held the same 10 minutes with no new turn, and is ended the same way, logged `ended (agent error)` ([#6783](https://github.com/danswett/agent-bridge/issues/6783)). That end is on by default, with no person press and without `agents.enabled`; only this key stated `false` (or `null`) turns it off. |
| `agents.fleetRoleLaunch` | off | **Not an enabled native launch path.** Receiver-local ceiling for [standing role launch](design/fleet-launch-by-role.md). When present, requires all four fields: `enabled` (boolean), `livePerMachine` and `launchesPerCallerPerHour` (integers 1..60), and `leadRoles` (1..16 unique coordinator-role names). Invalid, missing, duplicate or unknown fields report a policy problem and leave native policy off. Unlike operational agent-launch keys, this whole object is accepted by person-only local `config set`. Home Assistant no longer launches (HA retirement H3, #7686), so it no longer reads this setting. This setting alone grants no session authority; account-policy/kill, caller authentication and dispatch wiring remain prerequisites. |
| `agents.limits.fleetPerHour`, `liveFleetWorkers` | `8`, `6` | Fleet launches an hour and fleet workers running at once on this machine. The owner can raise them; a number above the hard ceiling of 60 is read as 60 (one too large for a 32-bit integer is read as the default), and zero, a negative or a non-number is read as the default, never unlimited. Read afresh for each launch. |
| `agents.limits.launchAttemptsPerOriginPerHour` | `20` | Applies to agent grant launches only. Optional: absent means 20, never read as unlimited. Person-set whole numbers from 1 to 120; malformed, null, non-integer or out-of-range values fail closed at load. Raise explicitly when more than 20 launches per origin per hour are intended. Read afresh each gate check. Distinct requests that reach the launch gate spend this separate hourly attempt budget, live-limit and hourly refusals included. A grant launch that reuses a request id with different content does not reach the gate: it answers `duplicate-id` (once the grant holds a reservation for that id) or `policy`, and spends no attempt and no launch cap. For one hour, the same principal, request id and hash returns `Duplicate` without launch permission or either counter hit. Request memory and counters are in process only and reset on restart |
| `agents.label` | `prefix` | `prefix` or `none`. **Not read yet** |
| `agents.restrictions` | `off` | Phase 1 ([#6382](https://github.com/danswett/agent-bridge/issues/6382), [native launch contract](design/fleet-grants-cli.md)): `off` or `on`. **Off** (the default). **Current behavior:** an agent's all-zero-grant `fleet launch` needs only a live session credential, including fleet-issued `read+reply` at depth 1, for local and signed own-account remote launches. It keeps approved `launch.workspaces` and process-bound registration evidence; since the owner's Dec 13 16:24 ruling a plain (non-isolated) approved workspace is allowed too, started in place with no worktree, as a person's launch is (a grant's launch still needs an isolated one, and the published fleet offers still list isolated ones only), but no grant workspace allowlist, hourly, attempt or live-session quota. It remains recorded as a fleet worker for provenance-based stop/resume. `allowAll` and explicit Agency profiles still need the machine's opt-in. An agent's `launch.options` offers every offered agent and each approved workspace not excluded, plain or isolated, whatever `inbound.local.launch` lists; `agent.send` reaches any session, not only agent-launched ones; and a live agent credential may set a local display title, and another machine of the account may set one over the relay (with pins on, only with a current host pin) ([#9067](https://github.com/danswett/agent-bridge/issues/9067); the read-only service role never may). A workspace the running launcher no longer has as approved refuses (code `workspace`). **After the Dec 20 code change** (owner decision, Dec 20, 2026, [owner-decisions.md](owner-decisions.md); not shipped yet): the approved `launch.workspaces` requirement (with its code `workspace` refusal), the `allowAll`/Agency opt-in and the current pin a remote title needs with pins on become Phase 2 and stop applying while this is `off`. **In both:** kill switches, account boundaries, exclusions, low disk, malformed settings and configured extra arguments still refuse. **On** (Phase 2) restores grant and target checks. A typo never turns them back on ([#6840](https://github.com/danswett/agent-bridge/issues/6840)): any other value reads as `off` and is said, and an unknown `agents` key or a value read the narrower way leaves this `off`; host.log names each `agents` problem at startup with whether restrictions are on. An unreadable `config.json`, or an `agents` problem that turns the agents policy or agent launch off, keeps the last valid setting this host read (the default `off` if none): a parse problem never turns restrictions on, while the kill switches and the refusals listed above still apply |
| `agents.links` | `[]` | Must be empty in this version |

Reading `agents` fails closed for most of what reads it; the exceptions are below. A section that is not an
object, or a nested object (`issue`, `outbound`, `inbound`, `inbound.local`, `inbound.remote`,
`inbound.exclude`, `limits`, `fleet`, `fleetLaunch`, `launch`, `resume`) that is not one, turns the policy off,
as does an `inbound.exclude.sessions` that is not a list of session ids,
and is said: what the `agents.enabled` row lists is then refused. It does **not** stop `agent.send`, which carries on (Home Assistant no longer launches, #7686). Any problem reported for the section, an ignored unknown key included, also
refuses what that row lists until it is fixed. A value of the wrong type or out of range takes that key's
default and is said, except `fleetPerHour`, `liveFleetWorkers` and the `raise` values, which fall back with
nothing said. An explicit `null` in a boolean, choice or whole-number key (the launch limits aside) is taken as
its default with nothing said, except that `allowAllLaunch: null` turns the whole `inbound.local.launch` grant
off, also with nothing said. An unknown key is ignored and said (one inside an `allowAllTargets` object is not
said). The lists that grant keep their first 64 distinct
entries and drop the rest with nothing said: a name past that grants nothing. The `inbound.exclude` lists keep
every entry. The check of a person launch's `coordinatorRole`
does not apply when the section is broken, a `resume.roles` entry is invalid, or a running host cannot read,
parse or accept the version of `config.json`; a follow-up is tracked (`fleet.resume` is refused while the
problem stands). A `config.json` that cannot be read or parsed leaves agents off, and agent messaging with it.
Each problem is listed with the other section problems in the log, `config show` and `config set`'s check. Other
sections still load.

How a file that is wrong is read: one that cannot be read or parsed turns remote approval,
launching, notifications and agent usage off and makes the host read-only ("this host's config.json has a
problem"); a `permissions.remoteApproval`, `permissions.remoteManage`, `push.enabled` or `delivery.readOnly` that is not
`true` or `false` does too. An unreadable, invalid or newer-schema file also enables
trusted-peer enforcement rather than silently downgrading it; a malformed
`permissions.trustedPeers` does the same. In `usage`, a `publish` that is not `true` or `false`, or a `usage` that is
not an object, turns usage off; a pace that is not a number in range keeps its default; and an entry of
`copilotAccounts` that is not a login, repeats one, or is past the third is left out and keeps its place,
so the logins after it keep their rows and sensors. An empty string (`""`) is a place kept unused on
purpose, and is not a problem: `["", "second-login"]` reports `second-login` second. Each is said in the log by its place, never repeated:
one shaped like a token is refused. In `launch`, a workspace entry that is wrong (no path, a relative path, an `isolate`
that is not `true` or `false`) is left out and said in the log, and any other value that is
wrong turns launching off. In `homeAssistant`, any value that is wrong turns the connector off
and is said in the log. In `devBox`, a `keepAwake` that is not `true` or `false`, or a `devBox` that
is not an object, leaves keep-awake off; an interval that is not a whole number from 1 is 15. In
`agentMessaging`, a `remote` that is not exactly `"off"` or `"own-account"`, a `scope` that is not exactly `"off"` or `"same-person"` (read as off, and reported), an `agentMessaging`
that is not an object, or a section without `remote` or `scope` that has any problem, is off (never the default
on), and an `allowAllTargets` that is not `true` or `false` is `false`.
An `allowAllTargetSessions` that is not a list admits no session through the list (the separate
`allowAllLaunchedTargets` grant, on when absent, still applies unless set `false`); invalid entries are
ignored and said. `config set` refuses to write any of these values. By these rules a setting someone may have meant
as off is not read as on; a misspelt or misplaced name is caught only as far as the next paragraphs say.

A misspelt key or section turns messaging off, and every `agentMessaging` flag with it, whatever
else the file says, and is reported:

- a key in `agentMessaging` other than the seven `agentMessaging.*` keys in the table above
  (names are case-sensitive: `enabled` and `Remote` are unknown);
- any other top-level name that, ignoring case, spaces and punctuation, contains `messag` or is at
  most two single-character edits from `agentMessaging`, even beside a correct section.

A top-level name further from it than that is ignored without a report, and one nested in another section leaves messaging on
(`agents.agentMessaging` is only reported as an unknown `agents` key). A newer host's new key reads as off on an older one. While
such a name is in the file, `config set` and `unset`, `workspace add` and `remove` and `ha on` and `off` write nothing; grant
and script fleet launches, `grants issue`, `fleet.end` and `fleet.resume` are refused (`scripts grant-fleet` is not); a lite
kill is [held](protocol/agent-lite.md#turn-it-off); and the app's off writes nothing, as the scope already reads off. Fix by hand, then set off if meant.

An unreadable, invalid or newer-schema file also turns relay load sharing off. A `load` that
is not an object, or `load.enabled` that is neither boolean nor null, reports a configuration
problem and turns sharing off, never defaulting it on. An `mcp` that is not an object, or `mcp.shim` that is
neither boolean nor null, is the same configuration problem.

## Script credentials at the machine

Script credentials are managed in the Slipgates app (Settings > Script credentials). `agent-bridge-host scripts add|revoke|grant-fleet|revoke-fleet <name> [--profile <name>]` changes nothing and produces no stdout: outside agent sessions it writes an app-only notice to stderr and exits 4, or a usage message and exit 2 for invalid arguments; inside an agent session it refuses first with exit 4.
The app needs a host of the same user serving the same profile, and not an elevated host if the app is not elevated. Agent sessions, credentialed
connections, the relay and other local programs cannot manage script credentials. This is a
same-user safety rail, not a security boundary ([local pipe](protocol/local-pipe.md#who-may-manage-the-host)).
Names are 1 to 64 ASCII letters, digits, `.`, `_` or `-`, excluding `.` and `..`.

Add grants `read+reply` for 30 days, at most two live rotations per name, with an owner-only DPAPI-protected file.
Its local-pipe JSON reply contains only id, principal, scope, expiry and file path, never a token.
Revoke removes both rotations from the running store and persisted hashes and returns the local-pipe reply
`{ "name": "...", "revoked": true }`; the protected file may remain but no longer authenticates.
Unknown names fail revoke. Each admitted add/revoke audits `attempted` before mutation; an unwritable audit refuses it.

## Trusted peers: disposable-host foundation

`permissions.trustedPeers` is **off by default** and read only at startup. This
transitional host-only floor (#402) is for disposable-host evaluation, not production
enrollment or authorization to migrate a live machine. Disabled mode retains the
legacy relay-admission authority model and is not suitable for scoped services.

In enforcing mode, relay presence, names, intro kinds and short routing IDs grant
no authority. Every relay channel, in either handshake direction, needs a locally
pinned full Noise static public key. Every request is checked again:

| Local role | Allowed remote operations |
|---|---|
| `service` | `hello`, `sessions.list`, `session.get`, `sessions.subscribe` |
| `host` | `hello`, `usage.get` (including shared readings), `session.transfer` |
| `person` | Existing explicitly registered person operations, except `session.transfer` |
| Unpinned | None |

Unknown operations are denied. `hello` advertises only the intersection of role and
host capabilities. All existing read-only, folder approval, MAC and replay checks
still apply. Transfer carriers and outbound usage/transfer peers need host pins;
transfer and folder-trust signers independently need person pins at the machine
whose authority they request. A person's approval at another host is insufficient.
Historical usage from devices without current host pins is discarded.
This boundary covers relay channels, not the existing HA MQTT connector or local
pipe: those retain their own caller and command authorization checks.

Pins are kept in version-1 `trusted-peers.json`, bound to this host's full key and
signed-in account. Each has a full canonical SEC1 base64url key, role, monotonically
increasing generation, explicit future expiry and revocation state. There are at most
256 pins. Missing, invalid, truncated or newer-schema state denies all authority
until an explicit reset. Before each mutation, including reset, a separate
`trusted-peers.blocked` marker is durably written. Only a successful commit clears
it (a blocked store keeps it). A failed or interrupted mutation therefore denies
all authority across restart, even when the previous grant file remains intact.
Recovery requires the guarded owner reset, which creates an empty new trust epoch;
do not delete the marker by hand. If even the marker cannot be written, the API and
log explicitly report **"revocation NOT durable; do not restart"**: the process
denies access, but restart safety cannot be promised until a successful owner reset
after repairing storage. The mode switch is in `config.json`, not the trust store:
deleting the trust store cannot turn enforcement off.

Pin management is currently an API-only developer foundation through the fresh,
guarded **app-only local pipe**, not a CLI bypass, remote operation, enrollment UI
or import from relay presence:

| Operation | Data |
|---|---|
| `host.peers.status` | None; returns mode, any store problem and pins |
| `host.peers.reset` | None; explicit empty trust epoch for the signed-in account |
| `host.peers.put` | `{publicKey, role, expiresAt}`; full key and explicit UTC expiry |
| `host.peers.revoke` | `{publicKey}`; full key already pinned here |

Missing or wrongly typed key, role or expiry fields return a field-specific error
before the requested mutation. Store validation still checks the full curve key,
known role and future expiry. Expiry timestamps must include `Z` or a numeric UTC
offset; offset-less timestamps and bare dates are rejected, not interpreted in the
host's local time zone.

The owner must transfer each full key over an independently authenticated,
owner-controlled path, including host keys. A key learned from the relay or a
short fingerprint is not approval. Reset invalidates every old lease. Reapproval
creates a new generation and requires a new channel; it cannot upgrade an old one.

Open channels and feeds are revalidated on pin-management changes and every 250 ms;
incoming frames, dispatch and outgoing encrypted sends also check the lease. Active
expiry has a monotonic deadline. This deliberately strict pilot latches deny-all on
any observed backward wall-clock movement, including clock corrections, until an
owner reset. Trust-file edits are not live-reloaded: use the guarded API, not file
deletion/editing, for revocation. A restarted host reloads and validates the store.

After restart, rollback is detected only relative to the last saved trust mutation
or recorded expiry, not the most recent access. Ordinary access does not persist
the clock watermark, even on active hosts. A clock rollback plus restart can
therefore extend wall-clock expiry without restoring any files; use revocation to
end access durably. No periodic durable clock checkpoint is implemented.

Saved push subscriptions bind the full person key, trust epoch and generation.
Enforcing startup drops legacy/unbound subscriptions; an authorized person must
register again. Enqueue, delivery and retry paths recheck the grant; revocation,
expiry or reset removes unauthorized subscriptions and queued notices. Reapproval
cannot revive an old subscription or queue. A push already handed to the sender
cannot be recalled, nor can a completed action be undone; revalidation does not
promise transactional cancellation of work already admitted.

This is not a boundary against arbitrary processes running as the same OS user,
which can read/change that user's files. Full-store or whole-machine rollback
cannot be detected from those rolled-back files alone. Restoring a backup requires
owner-controlled reset and reapproval, not automatic old-grant activation. Signed
account rosters, relay credentials/revocation anchors, HA key storage, recovery,
enrollment and production enablement remain separately gated.

## Phone sign-in

`permissions.phoneSignIn` (#972) lets a person sign Copilot in again from their own device when
its sessions on this machine need it, without going to the machine
([v1-sessions.md](protocol/v1-sessions.md#phone-sign-in-800-slice-2-enabled-per-machine-by-972)).
It is **off by default** and set on each machine separately. What it runs is Copilot's own
`copilot login --device-code`, unpatched: the one-time code goes only to the device that asked,
over its encrypted channel, and **this machine opens a browser and copies the code** while it
runs (accepted by Engineering, #800); a browser the login started is closed when the flow ends. Nothing is typed into a session, and the code never reaches
a log, a notification, Home Assistant or a transcript.

It is offered to a device only when all of these hold:

- `permissions.phoneSignIn` is `true`, and the host has restarted since;
- the machine runs Windows, and when the host started it found Copilot as an `.exe` the way
  launching does (`launch.agents.copilot.path`, else `PATH`; a `.cmd` shim is never run);
- the device is **pinned as a person's** by this machine's copy of the account's device roster
  (#55, [device-approval.md](design/device-approval.md)): an approved device of kind `app`, `pwa`
  or `phone`, with a presence-proven key (`key` or `webauthn`), past probation and confirmed,
  found by its full key and relay account. The kind a device says it is counts for nothing. Being
  signed in to the account is not enough;
- the machine is not read-only (`delivery.readOnly`, or agent-ha-bridge running for this user).

**Until #55's roster ships, nobody is pinned, so no device is offered sign-in on any machine**,
with the switch on or off (#972 slice 2): the host's roster is `NoPersonRoster`, which pins no one.
**A #402 trusted-peer `person` pin (`host.peers.put`) no longer opens sign-in.** Where
`trustedPeers` enforcement is on, a channel still needs that pin to act at all, but it is never
enough. While nobody is pinned no session's `signInNeeded` attention says `signIn: "phone"`
either, so no device shows a Sign in that would be refused. A roster that can't be read, or is
stale, pins nobody; a device removed from it loses a sign-in under way at once.

The sign-in scheduler (#2297) is disarmed when there are no live flows or retained
request receipts. Retained receipts use a one-shot expiry, not an idle polling loop.
Live flows keep the existing 250 ms safety check for predicates without change events
(including G5), alongside immediate roster and session-change checks. Flow limits,
reattachment grace and receipt retention use elapsed time, so UTC changes cannot
extend them. Codes still expire against their advertised UTC deadline.

The app's Settings lists, under the switch and only while the running host has it on (a change
applies at the next start, and until then the devices listed can still sign in), **Devices that can sign
Copilot in**: each by name, with its kind and platform, read-only. It reads "No devices can sign
Copilot in here yet." until the roster lists someone, and "Can't read the device list on this
machine." when the roster can't be read. A device's Machines page shows the same in that
machine's row. Neither adds nor removes a device: adding is #55's enrollment, and removing one
device waits for #55's single Remove; to stop them all, turn the switch off.
**To turn it on for one machine** (the owner, at that machine or over RDP; an agent session is
refused, #67):

1. Open the Slipgates app → **Settings**, and turn on **Let my devices sign Copilot in on this
   machine**. Or, in a terminal that is not inside an agent session:
   `agent-bridge-host config set permissions.phoneSignIn true`
2. Restart the host: **Restart** in Settings (shown once a change needs it).
3. Check the host log (Settings → the log, or `logs\host.log` in the profile folder) for
   `sign-in from devices is on for Copilot (permissions.phoneSignIn)`. "is set ... but off" means
   the host is not on Windows or did not find Copilot's `.exe`; "is off" means the setting did not take.
4. On a pinned device (once #55's roster lists one), a session needing sign-in on that machine shows **Sign in** in its banner. Press it,
   open `https://github.com/login/device` and enter the code shown. The session then reads "Signed in ·
   waiting for the session to confirm" until its next reply clears it.

**To turn it off:** the same switch off (or `config set permissions.phoneSignIn false`), then
Restart. A value that is not `true` or `false` turns every permission off and is said in the log.
Devices cannot change it yet; that waits for #801's settings path.

## Machine and session load in the log

So a saturated machine is visible (#1150), the host takes one shared snapshot of the machine's
processes every 5 seconds while sessions, relay load sharing or the HA connector need it, and
writes a line to `logs\host.log` at most once a minute. With no sessions or feeds it samples
every 60 seconds for that log alone. `load.enabled=false` disables relay sharing, not HA or local
session collection. A newly active consumer gets a fresh baseline immediately; CPU stays
unknown until the next sample, rather than reusing the idle interval as a fresh load window:

```
load: machine cpu 92% of 8 cores, 310 MiB memory available; sessions: 3f2a9c1d cpu 41% working set 880 MiB 6 procs; 9be0aa12 cpu 7% working set 420 MiB 3 procs
```

- Each session's figure covers its process and everything below it, found through the process
  the host already records for the session (id plus start time, so a reused id is not counted).
- `cpu` is the processor time used between two snapshots, as a share of the whole machine, so
  it is a rate over the sampling interval (5 seconds active, 60 seconds idle), not a point reading. The first snapshot has no earlier
  one, so it reads `unknown`.
- `working set` is the memory resident in RAM. Pages shared between processes count once per
  process, so the sum can overstate.
- `unknown` means the host could not read it (for example a process it may not open); it is never
  shown as 0. A session marked `partial` or `unavailable` is missing some or all of its processes.
- No paths or command lines are read or written. Session ids are cut to 8 characters in the log.
- The per-session figures can also ride the sessions sensor under a `load` attribute, keyed by
  node. That stays off: it needs both `HaConnectorOptions.PublishLoad` and
  `HaConnectorOptions.PublishSessionLoad`, and the host sets only the first.

### Fleet load feed (machine totals only)

The owner cleared `HaConnectorOptions.PublishLoad` for machine totals only (17:39 PT, Nov 9; recorded
on #1150). With it on, the connector publishes one extra per-machine sensor,
`sensor.agent_bridge_<machine>_fleet_load`, every 10 seconds (#1587). With it off, nothing is
published. Its state is `observedAt` (the sample time); its attributes are this record, version 1:

| Field | Meaning |
|-------|---------|
| `version` | always `1` |
| `machine` | the machine's name |
| `observedAt` | when the sample was taken |
| `cpuPercent` | mean of the last 10 s (two 5 s samples) |
| `cpuPeakPercent` | highest single sample in that window |
| `cores` | processor count |
| `availableMemoryMiB` | memory available |
| `sessions` | the host's live-session count |
| `runQueue` | Processor Queue Length, latest sample |
| `runQueueAvg`, `runQueueMax` | mean and highest over the window |

Every number is `null` when unknown, never 0. There are no process names, paths, session ids,
titles or per-session rows. A record is stale when `observedAt` is more than 30 s old; nothing else
is used to judge it.

`docs/fleet-load-limits.json` holds the limits the fleet judges the record against:
`maxCpuPercent` (1-100), `minAvailableMemoryMiB` (above 0), `maxRunQueuePerCore` (0 or more),
`maxAgeSeconds` (above 0) and `nullFails` (true or false; true means an unknown figure fails). A
test rejects a file with any value out of range or missing. Launch pacing for the fleet governor's
slot check (slipgates-fleet, F8): `maxLaunchesPerReading` (launches granted on one machine's current record)
and `maxLaunchesPerMachinePerHour`. The host does not read these two; the governor refuses every launch while
either is missing.

## Notifications in the log

Each push the host makes leaves one line in `logs\host.log` for each try, so the time a
notification takes can be split between the host and the push service (#1190):

```
push question session=3f2a9c1d device=a1b2c3d4 queued=2026-11-08T00:47:55.165Z decided=+2003ms sent=+2004ms response=+2391ms status=201 attempt=1 outcome=delivered
```

- `queued`: when the host first saw what the notice says (the question asked, the turn finished,
  the answer given), in UTC. The other times are milliseconds after it.
- `decided`: when the host made the notice. It waits on purpose: 2 s for a question and its
  answer (`QuestionDelay`), 3 s for a finished turn (`FinishedDelay`).
- `sent`: when it was handed to the relay. Later than `decided` while the relay was down, the
  limit of 20 a minute was reached, or a retry waited.
- `response`: when the relay said how the push service took it; `status` is the push service's
  HTTP status (0: the relay's own, such as unreachable). `outcome` is `delivered`, `retrying`,
  `gone` (the subscription ended), `refused`, `not-allowed` (the device lost its grant meanwhile),
  or `relay-down` (kept for the next connection).

A notice that waits or never goes says so on a line of its own: `held=collapse until=+…ms` for a
finished turn held back because the device had one for that session in the last 10 minutes
(`FinishedCollapse`), and `dropped=…` with `at=+…ms` for one that will not go: `on-screen` (the
device has the app open and sees it), `collapse-moved-on`, `turn-failed`, `answered`,
`signed-in`, `expired`, `unsubscribed`, `not-allowed` or `unencryptable`. While the person uses a
device (#1190; the rule is in [v1-sessions.md](protocol/v1-sessions.md#when-a-host-notifies)), a
finished turn is `dropped=in-use`, and a question whose card a device in use shows
`dropped=card-on-screen`; on the other devices the same reason ends in `-elsewhere by=` and the
device in use.

Sessions and devices are named by the first 8 characters of their ids; the grouped, sign-in,
restore and machine notices by their own keys. No line has the notice's text, an endpoint or a
whole id.

## The agent audit log

Read the retained audit metadata locally with `agent-bridge-host audit [--profile <name>]`
and optional `--action <action>`, `--outcome <outcome>` and
`--since <ISO timestamp with explicit offset or Z>`, for example
`audit --action session.launch --outcome started --since 2026-11-10T16:00:00-08:00`.
Filters combine and include both streams across UTC day boundaries. Output is JSON lines
with Pacific timestamps and only known audit fields; unknown fields are never echoed.
The command does not create profiles or load identity, configuration or session data.
It is a metadata read, **not a chain-integrity verdict**. A malformed complete record,
unsupported major version or read failure returns nonzero with a content-free error;
earlier output may be partial. An incomplete final JSON prefix is ignored with a warning.

`agent-bridge-host doctor [--json]` (#1528) reads this machine's scheduled tasks, without changing anything, and
reports every Slipgates, Fleet or agent-bridge task (named `Slipgates*`, `Fleet-*`, `SG-*` or `AgentBridge*`) that can
open a console window. That is an enabled task with any action that starts a program other than a windowless launcher:
`wscript.exe`, `pythonw.exe`, `agent-bridge-hostw.exe`, or `conhost.exe` with `--headless` among its own options. A program it does not know counts,
since Windows Terminal opens a window for a console program even when the task asks for a hidden one. It also reports
the old agent-ha-bridge tasks (`AgentBridgeDaemon*`, `AgentBridgeDevBoxKeepAwake*`), enabled or not, and an owned task
whose definition cannot be read (one such task never stops the rest being checked). Folders other than Windows' own `\Microsoft` are read, hidden tasks included. Each
finding is one line (`visible`, `leftover` or `unreadable`, with the task's path and program), then a summary;
`--json` gives `{ "checked", "findings": [{ "kind", "task", "program" }] }`. It exits 0 when clean, 1 on any finding,
and 2 when the tasks cannot be read or off Windows.

`agent-bridge-host sends list [--since <ISO timestamp with explicit offset or Z>]
[--json] [--profile <name>]` reports retained `agent.send` records, per-outcome
counts and per sender-receiver pair history through the same read-only audit reader.
The start time is inclusive.
Counts are audit records, not unique messages: an attempt and its terminal outcome
can share a request ID. Records expose only Pacific time, direction, request,
principal, target and outcome, never message text, reasons or unknown fields.
Each pair (`principal` and `target`; a refusal recorded before the target was read
has a null target) gives its own per-outcome counts (`attempted`, `delivered`,
`queued`, `refused` and so on) and its `first` and `last` record times in Pacific,
replacing the retired `Get-SendLog*` per-pair reports (#5413).
Each `hours` entry gives the start of a Pacific clock hour (`hour`, with its offset)
and that hour's per-outcome counts, oldest first, replacing the retired hourly
report; the fall-back hour that happens twice is two entries.
Text output shows counts, then one `pair` JSON line per pair, then one `hour` JSON
line per hour, then JSON metadata lines; `--json` returns one object with
`complete`, `counts`, `pairs`, `hours` and `records`. Missing profiles give empty results
without creating anything. Malformed files fail without a report; incomplete-log
warnings mark the report incomplete and return exit 1. This is not a
chain-integrity verdict or proof of delivery beyond the recorded outcomes.
Settings > Agent send history starts collapsed with 24h pair/send-attempt/refusal totals.
Expand for 25 pairs/page, newest first, at most 360px high; sender/receiver/refused-only filters stay local.
Roster names cover sessions, unambiguous routing aliases and script machines; absent entries are labelled unknown.
Retained local sessions keep their machine identity while disconnected; known offline PCs keep their names even after their session cards expire.
Blank titles use the session cards' fallback. Each filter draw shares one indexed roster snapshot with its row labels.
Raw identities stay in tooltips; refusals are bold. For this PC's profile the bundled host runs
`sends list --json --since <24h ago>` on Settings open/Refresh; a failed read shows a
fixed notice and never the host's output (#5413). The child reads the app manager's
data root, including the scratch root in demo/self-test mode. Refresh keeps keyboard
focus while reading, and completion notices are announced to screen readers,
including the pair count for nonempty history, through the stable header even when collapsed.
Settings lists keep their page and viewport on background refresh; navigation, filters and expansion reset the viewport.
Archive, durable chain heads and pruning changes remain separate #1401 A6 slices.
Optional `gate` metadata is versioned and allow-listed by the same reader. Its host-only
ids, sequence, route, actor kind and bounded reason code contain no action text or hashes. A person's `session.launch` rows may also carry `coordinatorRole`, the plain role name the person gave the session (agent-resume.md); no other row can.
The internal per-run projection reports observed totals and incomplete evidence, never
a qualifying run or retirement verdict; it creates no profile, writer or lock.
An unterminated final record also warns on stderr. A malformed record stops the read:
later evidence is not projected, and control rows do not yet apply run lifecycle state.
Any append that supplies a missing LF retains `previousTailIncomplete` in the audit metadata.
Detected gaps or parse faults give INCOMPLETE. Pruning the newest sequence-bearing agents
files can reuse numbers and escape detection; tail-derived allocation permits new writes,
not recovery proof or a new run. Durable high-water protection remains deferred to A6.
Recovered-tail flags keep every profile projection INCOMPLETE until A6's control-aware replay.
Gate-free streams may be rescanned under lock on each append (up to 64 MiB for agents).
Retrying a terminal refusal uses a fresh host operation; successful logical identities
receive credit once. Conflicting terminals, or a successful claim by a second operation
for an already-successful identity, invalidate the run.
Durable high-water anchors/cache and the broader cross-run, missing-approval-question and
writer-refusal regression matrix are deferred to #1401 A6; no qualifying run before that work.

What agents did on this machine is written one JSON line per event to
`<profile>\audit\agents-YYYY-MM-DD.jsonl` (#1296, design/agent-principals.md §5.6). The folder
and files are readable by this user alone, like `agent-credentials.json`. Each line has `at`,
`direction` (`out`, `in` or `local`), `request`, `principal` (for agent rows: `agent:<machine>/<session>`, never
the owner), `chain`, `action`, `target`, `outcome`, `reason`, and, when the event carried text,
`dataSha256` and `textLength`. An `agent.send` that carries files also has `files`, one `{ "name" }` per
file: its name, never its path. The terminal row adds each file's `size` and `sha256` (base64url, as sent) once the host has read
it; the array's length is the count. The text itself is never written; a reason is cut at 200
characters, every other field at 256, and the chain at 16 entries.
Person host-CLI management actions use `person:local` with direction `local` in this same stream.

The agents payload budget is 64 MiB across all days, including future days, archives and
retired copies. A device-key authenticated coverage checkpoint can compact optional `agent.send`, `agent.reply`,
`send`, `fleet.list`, `fleet.find` (read lookups, no longer written: #10743), `agent.renew` and `lookup` rows without gate, grant or role-authorization metadata;
all control, grant, batch and unknown records retain their order and sequences.
A compaction also retires the oldest retirable days until the payload is at most three quarters of the budget, so the
appends after it do not compact again at once; one that frees nothing is not tried again until the files, the day or the
room needed change.
Compaction keeps the original root, signs the source digest and new prefix, and uses a
durable recovery plan. Interrupted replacement refuses readers until recovery completes;
changed recovery images and stale plans refuse recovery. Orphan images are removed on
the next write. Two fixed working-image paths (`compaction.image` and its `.new`) can temporarily
add twice the agents budget. No compaction bypasses broken or unverifiable evidence.
Closed days still target 30 days; unknown actions, incomplete rows and active-run evidence
are not expired. Optional messaging/read/renewal and known stop/answer/gate-control, push,
audit-failure, fleet resume/limit, script-management and grant-control days are classified for deletion,
subject to active-run and batch-evidence holds. Held-day classification
is cached until its length or write time changes. Each unresolved gate intent reserves space
for its terminal in its own stream. Admission first tries eligible age retirement
under pressure, preserving a successor as the anchored root and never expiring recent days.
Under continued quota pressure, closed settled prior days retire through the authenticated
recovery plan, including when only one old day remains. An incoming grant row protects the
gated history it needs. Retiring grant-control coverage causes grant operations to refuse with
`AuditIncomplete`. Explicit archive still moves evidence unchanged; archived bytes do not become
quota credit.
If retained evidence plus reservations cannot fit, appending refuses the audited action
instead of growing past the budget. Sticky `audit-incomplete` still refuses launches.
Age pruning does not trust a clock jump; unreadable oldest evidence is held. A torn line is not joined to
the next event. An unwritable log (a read-only folder, a full disk) refuses the action being
audited, as the #1401 row in design/agent-launch-scope.md requires. The host log records
the exception message and HResult for each failed IO append-open attempt and final IO refusal;
other failures are reported once until writing resumes. Opening the daily append stream retries
only sharing/lock contention, at most three attempts with two 25 ms waits (50 ms total).
Writes, flushes and head updates are never retried: an IO failure may follow durable bytes.
Audit readers hold the folder's shared lock only while they snapshot it, so a slow read never
makes an append wait out its 2 s lock deadline (design/agent-launch-scope.md).
The host log reports recovery, and the caller must refuse and release any slot when the write
returns false. No message text, prompt text or credential is included in these diagnostics.

At the machine, a person can run `agent-bridge-host audit archive [--profile <name>]`.
It holds the audit folder's exclusive lock, verifies both streams and their durable heads,
and refuses incomplete or broken evidence before moving anything. It moves only expired,
closed `agents-*.jsonl` days unchanged into the owner-only `<profile>\audit\archive\`,
using automatic retention's 30-day cutoff, clock-jump safeguard and durable head advancement.
It never changes today's file or overwrites an archive; it prints the number moved.
Unlike automatic size pruning, it does not retire recent days just to meet the byte quota.
Launch files remain untouched: launch-evidence pruning is still deferred as described below.
An archive is not an evidence repair; later retained-tail truncation still reports a coverage break.
Agent sessions are refused by the host CLI.

`session.launch` records use a separate owner-only file,
`<profile>\audit\launches-YYYY-MM-DD.jsonl` (#1998, #1401 A2), with the same record shape
and privacy rules. All launch files, including archive/retired copies, share a 16 MiB quota: existing bytes,
the new UTF-8 line and any separator after a torn line must fit. Exact fit is allowed;
an over-quota append changes no file, returns false and uses the same host-log warning
described above, without prompt text or paths. The caller must refuse the action on false.
The date and record timestamp use one UTC clock read. Send retention cannot delete launch
evidence; launch pruning and launch-handler wiring remain in later #1401 slices.

Priority run journals share a 4 MiB payload budget, 8 KiB recovery headroom and 128 run
directories. Active leases, unknown files, malformed or uncertain history and unresolved
delivery dependencies prevent retirement. Settled runs use an authenticated retirement
marker before deletion so interruption can resume without trusting partially deleted history.
Authenticated mailbox read/drop outcomes settle matching priority dependencies too;
acceptance alone, damaged history and mismatched sender/target evidence do not.
If protected evidence fills either cap, new lane delivery is refused for that host
run; it does not fall back to unaudited messaging or delete uncertain evidence.
Opening the shared run lock retries only sharing/lock contention for up to 30 seconds.
Writes and flushes are never retried; exhausted contention still fails closed.

`agent.send` now writes one outbound `agent.send` attempt after caller and input validation,
before invoking the sender (#1985, #1401 A1). Its principal and chain come from the credential,
not the request. The outcome is `attempted`, never proof of delivery, and `request` is a local
attempt id, not the relay request id returned by the sender. A second record persists the terminal
`delivered`, `refused`, `undeliverable`, `unconfirmed` or `off` outcome with the same attempt id,
credential attribution, target and text hash/byte length, never plaintext or free-form sender codes.
Sender exceptions and cancellation append `unconfirmed` without exception text, then rethrow.
An absent log, a false append or a thrown append before dispatch refuses the send with
`auditUnwritable`; nothing is sent or queued. A failed terminal append also raises `auditUnwritable`
(taking precedence over a sender error), but the message may have been sent; the host never resends.
Early caller/input refusals write no record in A1.
Authenticated agent `session.answer` calls write one local `refused` record and still cannot
answer (#2011, #1401 A5). The target is a normalized session UUID, or `unknown` for malformed
input. `fleet.find` and `fleet.list` are read-only roster lookups and write no record (owner
decision Dec 31, 2026, 13:15 PT, [#10743](https://github.com/danswett/agent-bridge/issues/10743):
one row per lookup made the audit lock the host's bottleneck); their scope and refusal checks
are unchanged, and lookup names and answer fields are never logged or hashed.
The `session.answer` records use the credential's principal and chain and a fresh local attempt UUID.
An absent log, false append or thrown append returns `auditUnwritable`, with no answer
dispatch. Unauthenticated refusals write no record. Person app/host-CLI
`session.answer` calls now write an intent before typing and a terminal on confirmed
delivery in `agents-*.jsonl` (#2522); an unwritable audit log refuses before typing.
Other action wiring remains in later #1401 slices.

## Approving a workspace at the machine

```
agent-bridge-host workspace list
agent-bridge-host workspace add C:\Users\me\repos\bridge --label Bridge --isolate
agent-bridge-host workspace remove Bridge
```

`add` refuses a folder that does not exist, a system folder, one already approved, a label in
use, a 65th folder, a folder not on one of this machine's fixed drives (Windows: a network
share, a removable or optical drive; folders approved before this are not removed), and `--isolate` outside a git repository. The check is one function
(`WorkspaceApproval`) with one closed code per refusal, so a later in-app Add folder can ask the
same check. Every command takes `--profile <name>`.

`workspace add` and `remove`, `config set` and `unset`, `ha off` and `ha on`, `ha token set` and `clear`,
`sign-in` and `host-sign init` are for a person. They refuse to run
(exit code 4) inside an agent session: when
anything they run inside is an agent CLI (`copilot`, `claude`, `codex`, `agency`, or Node or Bun
running one), or when `AGENT_BRIDGE_SESSION` is set, as it is in every session the host
launches. They refuse too when the process tree they run in cannot be read in full (an
ancestor `/proc` will not show, or `ps` failing on macOS), since an agent could be above what
was read. Run them in a terminal of your own. `list`, `show` and `ha status` work anywhere. Why, and what this does not stop:
[local-pipe.md](protocol/local-pipe.md#who-may-manage-the-host).

The rest of the file:

```
agent-bridge-host config show
agent-bridge-host config set launch.defaultAgent copilot
agent-bridge-host config set launch.permissions ask
agent-bridge-host config set launch.agents.copilot.models '["gpt-6.1-sol","claude-opus-5.5"]'
agent-bridge-host config unset launch.permissions
```

A value is read as JSON when it is JSON (`true`, `12`, `["a","b"]`), and as text otherwise.
Only the keys above can be set. Each change is read back as `serve` would read it first, and
one that would leave a problem is not written; the file is replaced in one step. The
commands rewrite the file without its comments.

Then restart `serve`. It logs `launching sessions is on: 1 workspace(s) approved (Bridge
[worktrees])`, or why launching is off.

## Dev Box keep-awake

A Microsoft Dev Box pool commonly has **stop-on-disconnect** on: the Dev Box agent hibernates
the machine a grace period after the last RDP or tunnel session goes, however busy it is, since
idleness there is counted in sessions, not load. The host stops mid-turn and its machine reads as
offline with nothing saying why. With `devBox.keepAwake` on, the host does what agent-ha-bridge's
`AgentBridgeDevBoxKeepAwake_<id>` task did (design §6.1, `Host.DevBox`, #47), inside the host
instead of as a task of its own:

* **Which Dev Box.** Read from the Dev Box agent's own settings
  (`C:\Program Files\Microsoft Dev Box Agent\…\appsettings.Production.json`): its Dev Center, project
  and name, afresh for every pass, so a reprovision is followed. A machine without the Dev Box
  agent is not a Dev Box (`not-a-devbox`, said once), and nothing is done. A Dev Center address
  that is not `https://<name>.devcenter.azure.com` is not followed, since the user's token would go
  there. Settings that are there but cannot be used (not JSON, a shape not known, such an address,
  or the agent installed with no settings file found or searchable under it) are a Dev Box that
  cannot be kept awake: with keep-awake on, every pass is `failed` and says so, and the app keeps
  showing the section with the alarm.
* **As whom.** Only the tenant and owning user in the agent's `devBoxDataplaneId`. Each pass first
  asks `az account get-access-token --tenant <owning tenant> --resource https://devcenter.azure.com`
  and accepts it only when its `tid` and `oid` match that identity (one CLI call); the default
  account may belong to another directory, so it is not asked.
  An encrypted token (five parts, as az 2.94 can print) has no readable `tid` or `oid`; the same
  selection's `--resource https://management.azure.com/` token is checked instead, before and after
  a fresh Dev Center token, so a single switch of az's account between calls fails the pass; logged
  as `owner check` (#6836). Dev Center itself binds the token: every call is under `users/me`, so a
  token that is not the owner's cannot act on this Dev Box.
  A `parse-error` (output that is no readable token) stops the pass at once without trying other
  subscriptions, and says it is not a login problem, so `az login` will not fix it.
  Otherwise it reads `az account list --all` and tries at most five distinct non-default cached
  subscriptions in the owning tenant with explicit `--subscription`, checking each token again.
  Failures name the step, the CLI's exit code and a class (`az-error`, `no-token`, `parse-error`,
  `tenant-mismatch`, `timeout`, `not-started`) and expected/found tenant and owner object IDs only,
  never token bytes, the CLI's own text or other claim text. A different user's or directory's
  object ID cannot match the owner, and a mismatch says plainly that it never will;
  a guest login must have the owning directory's object ID. The host's per-user logon task inherits
  that user's Azure CLI profile (`AZURE_CONFIG_DIR`, or `USERPROFILE\.azure`), not another
  Windows user's sign-in. There is no `az account set`, login or account change. `--subscription` selects both account
  and tenant; the CLI refuses combining it with `--tenant`. Run with no window (`az.cmd` through
  `cmd.exe`). Dev Center's
  developer API under `users/me` is the only scope that lets a user skip or delay their own Dev
  Box's actions; nothing on the Dev Box agent is reconfigured. The token is never logged.
  One overall **60-second deadline** covers token lookup and all Dev Center requests, including
  `devbox dry-run`; expiry logs `failed` with the current step, releases the pass lock and leaves
  later scheduled passes free to retry.
* **What a pass does.** It lists this Dev Box's actions (`api-version=2024-02-01`) and, for each
  `Stop` action with an occurrence scheduled, asks to **skip** it; if that is refused, to
  **delay** it by 8, 6, 4, 2 or 1 hours, largest first (a delay may not land more than 8 hours past
  where the occurrence first was, and the service never says where that was). A stop more than
  **24 hours** away cannot be moved and need not be: that is `safe`, and only the list is read.
  Nothing else is ever read or moved: no other action, no other Dev Box, nothing of the pool's.
* **When.** A first pass 30 seconds after the host starts (a Dev Box nobody is connected to may
  have a stop already pending), then every `devBox.intervalMinutes`. The occurrence exists only from
  the last session leaving until one grace period later, and the grace is never under 60 minutes,
  so a pass every 15 minutes sees it four times; 30 is the most that still sees it twice. Turned on
  from the app, a pass runs at once. No scheduler or timer runs while keep-awake is off or on a
  machine without the Dev Box agent. Turning it off releases the pending wait; turning it back
  on starts a pass immediately. Unusable settings on an installed Dev Box still get scheduled
  retries. The scheduler awaits its timer, re-checks the due time after it fires, and cancels
  promptly at host shutdown; normal clock movement never recreates timers.
* **One at a time.** A pass takes `%LOCALAPPDATA%\AgentBridge\devbox-keepawake.lock` without
  waiting, so two profiles' hosts never move the schedule together, and holds the mutex each of
  agent-ha-bridge's keep-awake passes takes (`Local\<its task name>`) for every such task registered
  here, so a pass of that task started meanwhile (a rollback enables and starts it) exits without
  a cloud call. A pass that finds either taken is `busy` and calls nothing; one that cannot read
  Task Scheduler to tell is `failed`, not a quiet `busy`.
* **Never beside agent-ha-bridge's own.** Before every pass, the host looks for agent-ha-bridge's
  `AgentBridgeDevBoxKeepAwake[_<id>]` tasks and the mutex each of its passes holds. While any is
  enabled or running, or the scheduler cannot be read, the host stands back (`stood-back`): two
  writers to one schedule is the problem G5 exists for. Standing back only because the scheduler
  could not be read is alarming, since nothing is then known to keep the Dev Box awake. This
  holds for every host, read-only (`delivery.readOnly`) or not. `migrate` disables that task and
  carries `devBox.*`, so the host takes over; `rollback` enables it again, and the host stands
  back from its next pass.
* **What it says.** Every pass is a line in the host's log, beginning `keep-awake:` and its
  outcome: `skipped`, `delayed`, `safe`, `no-action` (nothing scheduled: the normal state while
  anyone is connected), `blocked` (a stop the service would not move, or levers that never reached
  it), `failed` (no `az login`, Dev Center unreachable or refusing, the lock file unusable, the
  Dev Box agent's settings unusable), `stood-back` or `busy`. `failed`, `blocked` and a
  `stood-back` with the scheduler unreadable add `THIS DEV BOX MAY HIBERNATE WHEN DISCONNECTED`,
  on every pass. The app's Settings shows the switch on a Dev Box only, with the last pass and the
  next, and those in red (`devBox` in the host's status, [local-pipe.md](protocol/local-pipe.md)).
  Failed or blocked passes also publish `health.devBoxKeepAwake` (`may-hibernate`) through the
  existing signed machine-health envelope, so `fleet.list` shows **Dev Box may hibernate** even
  with no sessions. No diagnostics, account IDs or token bytes enter that warning. It is refreshed
  at each roster heartbeat and expires with the existing 60-second health window. Only relays
  advertising `rosterDevBoxKeepAwakeV1` receive the new member; older relays still get the
  original health fields and the app's local alarm is unchanged. A later successful pass clears
  it; a busy lock or diagnostic dry run cannot. Disabling keep-awake stops publishing it.

```
agent-bridge-host devbox status
agent-bridge-host devbox dry-run
```

`status` reads only this machine: whether it is a Dev Box, the profile's `devBox` settings, and
whether agent-ha-bridge's keep-awake is on here. `dry-run` is agent-ha-bridge's `-DryRun`: one
pass that signs in with `az`, lists this Dev Box's actions and says what it would clear,
changing nothing (exit 1 when it failed). There is no pass by hand that moves the schedule:
`serve` runs those.

This is a reprieve per occurrence, not a policy change, and a Dev Box kept awake keeps costing
money, so it is off unless turned on. The durable fix is for whoever runs the pool to raise its
`stopOnDisconnect.gracePeriodMinutes` or turn stop-on-disconnect off.
