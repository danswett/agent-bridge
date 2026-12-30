# Bridge Protocol v1: launching

Starting a new agent session on a machine from another device, or resuming one that has
ended, as agent-ha-bridge's launch card does: machine, agent, workspace, profile, model,
effort, context, permissions, an opening prompt, or a session to resume. It adds two ops to
[v1-sessions.md](v1-sessions.md), whose rules hold here too (JSON, sizes, unknown fields and
values, request UUIDs). C# records are in `src/AgentBridge.Protocol/Launch.cs`; the PWA
mirrors them in `pwa/js/launch.js`, and the Windows app's Launch page
(`src/AgentBridge.App.Core/LaunchViewModel.cs`) uses the records directly. How a Windows host carries a launch out is
[host-launch.md](../host-launch.md); its settings are [host-config.md](../host-config.md).
Resuming here a session that ended on another of the account's machines is a launch with a
`transfer` ([v1-transfer.md](v1-transfer.md)). Its records' test vectors are in
[`vectors/launch.json`](vectors/README.md); [v1-sessions.md](v1-sessions.md#test-vectors) says
how to regenerate them.

Nothing a client sends can widen what a machine allows. A session starts only in a folder a
person approved **at that machine**, and every value is checked against what the machine
offered. The relay sees none of it.

## Capability

| Capability | Ops |
|---|---|
| `sessions.launch` | `launch.options`, `session.launch`. Left out while the machine cannot start sessions: agent-ha-bridge running for the user (as for `sessions.answer`), launching turned off in its config, a host that is elevated or not on the person's desktop, or a platform without it yet. A client then offers no Launch |
| `launch.trust` | `launch.trust.answer` ([Folder trust](#folder-trust)). Offered with `sessions.launch`, on a channel through the relay only. Whether a question can be answered is its own `answerable` |
| `launch.options.notice` | The host announces each change to what `launch.options` answers ([Change notice](#change-notice)) |

A host with `sessions.launch` and no approved workspace still offers it, so a client can say
how to approve one.

## `launch.options`

Request `data`: `{}`, or `{ "ifVersion": <int> }` to ask whether a held answer still stands ([Asking again with a version](#asking-again-with-a-version)). Result, what `session.launch` can name on this machine now:

```json
{
  "agents": [
    {
      "id": "agency", "label": "Agency", "kind": "copilot",
      "models": ["gpt-6.1-sol", "auto", "claude-opus-5.5"],
      "efforts": ["none", "minimal", "low", "medium", "high", "xhigh", "max"],
      "contexts": ["default", "long_context"],
      "profiles": ["home", "work"],
      "defaults": { "model": "gpt-6.1-sol", "profile": "home" },
      "attachments": true
    },
    { "id": "codex", "label": "Codex", "kind": "codex", "models": ["gpt-6.1-sol"], "efforts": ["low", "high"], "contexts": ["400000"], "needsPrompt": true }
  ],
  "workspaces": [ { "label": "Bridge", "path": "C:\\Users\\me\\repos\\bridge", "isolate": true } ],
  "resumable": [
    { "id": "0f3c…", "agent": "copilot", "launcher": "agency", "title": "Fix the flaky test - bridge", "cwd": "C:\\Users\\me\\repos\\wt\\bridge-20261028-131443", "workspace": "Bridge", "updatedAt": "2026-10-28T04:22:43.182Z" }
  ],
  "defaults": { "agent": "agency", "workspace": "Bridge", "permissions": "ask" },
  "busy": "Claude in Bridge is asking whether to trust its folder. New launches wait until it's answered.",
  "resumableIncomplete": { "omitted": 2, "reason": "deadline" }
}
```

| Field | Notes |
|---|---|
| `agents` | The launchers installed on the machine, in the order its `auto` default prefers: `agency` (Copilot sessions with an Agency profile), `copilot`, `claude`, `codex`. `kind` is the session's `agent` once it runs. A client reads an `id` it does not know as one it cannot launch |
| `agents[].models`, `efforts`, `contexts` | The values the launcher takes, at most 64 each. None of them is the agent's own default, which a client offers too and sends as `""` |
| `agents[].profiles` | Agency only: the profiles it lists (or the subset the machine offers) |
| `agents[].defaults` | What the machine starts it with when a launch does not say: `model`, `effort`, `context`, `profile`. Absent means the agent's own |
| `agents[].attachments` | The opening prompt can carry attachments (Copilot and Agency, with `sessions.attach`) |
| `agents[].needsPrompt` | It creates its session only on a first message (Codex), so a launch must carry a prompt |
| `agents[].oneShot` | `true` only for direct Copilot on a host supporting the opt-in non-interactive mode below. Omitted from local-agent options while that route is held. Absent means unsupported; never infer support from `kind` |
| `workspaces` | The folders approved at the machine that exist now, at most 64. `label` is what a launch names; `isolate` means each new session starts in a git worktree of its own |
| `resumable` | Sessions that can be resumed, newest first, at most 50 (12 by default): ended (never live), and only those whose folder is in an approved workspace or a worktree the host made for one. None of an agent whose discovery is held ([below](#while-discovery-is-held)). `launcher` resumes it; `title` is at most 120 characters, unique in the list. Whether a folder is approved is checked one session at a time, newest first, and the whole `launch.options` call has a budget of 60 seconds from its start: a session whose folder was not checked by then is left out, never offered unchecked, so a slow folder check (a stuck `git`) shortens this list rather than holding the answer past a client's deadline. The host logs how many were left out, and says so in `resumableIncomplete` (below). `session.launch` and a restore have no such budget |
| `resumableIncomplete` | Present only when sessions were left out of `resumable` because their folders were not checked within the budget or the host could not read who holds their input, so a client can tell a partial list from a full one; absent when every candidate was checked, so existing clients are unaffected. `omitted` is how many (an integer, at least 1; a record with 0 or fewer is read as absent) and `reason` why: `deadline` (folders not checked in time) or `unreadable: <cause>` (the host could not read which sessions are still running headless, [below](#while-discovery-is-held); `<cause>` is an exception type name, never a path). A client shows "Can't check running sessions: <cause>" for `unreadable: ` when `<cause>` is a bare type name (letters, digits and `_`), and treats any other value as `deadline`. It never carries a title, folder or path. A client shows one quiet line (for example "Some sessions are not shown yet") with a way to reload, never a count of titles |
| `resumablePending` | No longer sent: the host lists each agent's own store and never waits on Agency's list (#7526). An older host sent `true` while it had not yet finished its first scan of Agency's sessions, so `resumable` could be missing some; a client that sees it lists again later |
| `defaults` | `agent` and `workspace` a launch gets when it names none, and `permissions`, `ask` or `allowAll`. The app and PWA pick Allow all when the person has no remembered choice, and the host default becomes `allowAll` with #7711 (owner, Dec 15, Phase 1; [ui.md §6.15](../design/ui.md#615-launch-7716) rule 4) |
| `busy` | Present when a launch now would be `busy`, saying why, as what the machine is waiting on rather than as a launch turned away: the person reading it may be the one whose launch is waiting. A folder-trust or Bypass Permissions busy lasts at most two minutes from the newest such question (see `session.launch` below), and ends sooner once its agent starts (for Claude and Codex, when its session registers); a client lists again then |
| `agentLaunch` | `true` when the host's agent launch switch is on (`agents.enabled` and `agents.launch.enabled`): a client may then offer the "May start agents" tick (`agentScope` on the launch), except for Codex, whose self-chosen session id does not yet support scoped credentials. Absent otherwise (#2777) |
| `fleetNames` | Whether a launch may carry a `fleetName` on this host now: `fleetNames.launchRule`, read fresh for each answer, `false` when off or unreadable. A client hides its Fleet name box while it is `false`. Absent from older hosts, which means on (#9752) |
| `headless` | `true` when the host would admit a headless launch now: its headless path is composed and the person-set `agents.headless.copilot` is on. A client may then offer a Headless tick (`headless` on the launch) for a new `copilot` session in a workspace that is not `isolate`, ticked by default and ticked again after a launch starts (owner, Dec 15: headless by default; the app and PWA do), and hidden for an `isolate` workspace, which launches a console session; a headless launch carries no `agentScope` (the host refuses one), so a client hides its agent launch choice while Headless is ticked. Absent otherwise ([session-adoption.md](../design/session-adoption.md) section 4) |
| `headlessForms` | `false` beside `headless: true` while the person-set `agents.headless.forms` is off: a headless session launched now has its agent forms cancelled, not shown. A client may then say so under a ticked Headless tick (the app and PWA do). Absent otherwise, which a client reads as on |
| `headlessPermissions` | With `headless`, only from a host whose headless sessions cannot answer permission prompts: the permissions a headless launch needs, `allowAll` (#8558). A host whose keepers answer them (N7c2) leaves it out, and the tick is offered with either permission. A client offers the Headless tick only while these are picked, and with any other says the tick needs them; the Windows app and PWA do. A client may also hold a Codex headless launch to `allowAll` itself. Absent without `headless` |
| `bypass` | `true` when this device's yes to Claude's Bypass Permissions warning would be taken (#1008): the reply goes over the relay to a person's device (not the account's machines, not an agent), `launch.remoteFolderTrust` is on and the device is in `launch.remoteFolderTrustDevices`. A client then shows the warning word for word before a new Claude launch (not resumed, transferred or restored) with `allowAll` that is not headless, "No, exit" focused, and sends `bypass` only on "Yes, I accept"; the PWA does. Without it, Claude shows the warning at the machine. Absent on this machine's pipe |
| `trust` | Present when launched agents are waiting on a question: at most 4 folder-trust [`TrustQuestion`s](#folder-trust), newest first, then up to 16 launches [left waiting](#left-waiting-at-a-question) |

The result fits 40 KiB: a host drops the oldest resumable sessions, then the longest model
lists, until it does.

### Change notice

A host with `launch.options.notice` ([#7698](https://github.com/danswett/agent-bridge/issues/7698)) adds `version` (an integer) to the result:
it increases with each change within one host run, and a host restart may start it again, so a client reads any other value as a change.
On each change it sends the event `launch.options.changed` `{ "version": <int> }` on the channel that serves `launch.options`, only to one
whose hello asked for changes (as `hello.changed`); nothing travels on another connection. The host announces the capability from
[#7697](https://github.com/danswett/agent-bridge/issues/7697)'s last slice (not yet); a client without it keeps asking as below. While any channel watches, the host keeps its last read of agents,
workspaces and sessions and answers from it until a change is found, reading again only what changes without notice (busy, folder
trust, headless, agent launch, Agency's profiles); asks at the same moment share one read. What has no event of its own (an agent put on or taken off
PATH, git approval, input ownership) the host finds when `launch.options` is next asked, never on a timer: each ask compares what
those depend on (where each agent is found, the workspaces configured and whether each folder is there, the resumable sessions found, where git is and when it last
changed, and the input ownership of the sessions it checked) with the
kept read and reads in full when any moved. A write to its config.json (workspaces, switches) is read a second after it while any
channel watches, and so is a change in an agent's own session store or a hold on its discovery starting or ending (writes by a session
running here are left alone). Such a change is told when it is found. A read that fails or leaves sessions out changes nothing.

A client keeps the last answer per host and draws from it at once ([#7697](https://github.com/danswett/agent-bridge/issues/7697)). It asks
again only when that may be out of date: a notice naming another version (at once while it shows the choices, otherwise when it next
does), its link to the host having dropped since, or a reason of its own to look again (a launch's outcome, a trust answer, a busy
machine's wait). It also asks once each time the Launch page opens, since some of what it shows has no event (above): with
`ifVersion` naming the answer it holds when that answer came over the link it has now (after a drop or a gap it asks in full), so an
answer that still stands costs a few bytes ([below](#asking-again-with-a-version)), and the held answer is drawn while it waits. It
never asks on a timer or because other machines came and went. A host without the capability
is asked in the same way. The sessions other machines can hand on are read from the
answer kept for each one's own link in the same way; only a machine with no usable link of its own is asked over a short channel,
closed at the deadline ([v1-transfer.md](v1-transfer.md), #7708): on
the page, this machine's own are labelled by workspace and another's by machine.

### Asking again with a version

A client holding an answer with a `version` may ask `launch.options` with `{ "ifVersion": <that version> }` ([#7697](https://github.com/danswett/agent-bridge/issues/7697)).
The host answers `{ "unchanged": true, "version": <int> }` only when all of these hold, and the client then keeps the answer it holds:

- `ifVersion` is a whole JSON number, and the version of the last whole answer sent on this same link. A restart numbers versions from
  1 again, and a new link (or another device's) may hold other content under the same number. Through the relay, an answer counts once
  it was sent, and when two whole answers to one link are in flight at once neither counts, so the next ask is answered in whole. On
  this machine's pipe an answer counts when it is made, and overlapping answers are not tracked.
- What this link is offered beyond the version (whether `bypass` is offered and whether the asker is a person) is what it was offered then.
- The host's read for this ask moved nothing, and its answer is exactly the one it gave at that version.
- The answer carries no `trust` question, which is worded for each device.

Anything else gets the whole answer, with its `version`. A value that is not a whole number is ignored. A host without versions
ignores the field and answers in whole, so a client can send it to any host.

## `session.launch`

Request `data`:

```json
{
  "request": "2b6e1f0a-7c3d-4e5f-8a9b-0c1d2e3f4a5b",
  "agent": "agency",
  "workspace": "Bridge",
  "profile": "work",
  "model": "gpt-6.1-sol",
  "effort": "",
  "permissions": "ask",
  "prompt": "Read docs/design.md, then implement the next slice.",
  "attachments": [ { "id": "4c1d7e2a-9b3f-4e6a-8c5d-0f1e2d3c4b5a" } ]
}
```

| Field | Notes |
|---|---|
| `request` | A fresh UUID per press, with exactly `session.answer`'s semantics: every outcome is remembered for at least 10 minutes and returned for a repeat, which starts nothing; a repeat of a launch still starting waits for it. After `busy` or `refused`, a new press uses a new `request` |
| `agent` | A launcher `id` from `launch.options`. Absent: the machine's default; for a resume, the launcher the session lists |
| `workspace` | A workspace `label`. Absent: the machine's default. Not with `resume` |
| `resume` | A stored session's `id`, to reopen it in its own folder, instead of starting a new one. A person's explicit id is looked up even outside the newest `launch.resumeCount` picker entries (including at 0); the session must still be non-live, its launcher installed and its original folder approved. Agency Copilot picker entries use the later of catalog `updated_at` and local `events.jsonl` last-write time |
| `fleetName` | Optional generic display name: 1-64 ASCII letters, digits, space or `_.+()-`, without surrounding whitespace. Only for a new host-created session, never `resume` or `transfer`. Invalid names, live duplicates or a disabled/unreadable launch rule are refused before starting. Saved only after the exact request/session/process matches the host launch journal and the launcher proves process ownership, even if its console is not yet seen ready and the launch outcome remains unconfirmed. Capture failure is logged and returns unconfirmed, leaving the published name unknown. A person rename or clear wins over a pending initial label and is not a capture failure. Names grant no trust or routing authority; workspace and session titles are never imported. A person names one in the Windows app's or phone's Fleet name box (a new session only; blank sends none). A new Copilot or Agency session is also started with `--name=<fleetName>` (one token, so a name starting with `-` is never an option), so the CLI records it as the session's own title (`workspace.yaml` `name` with `user_named: true`) and its card shows that, not an auto title; Claude and Codex take none |
| `transfer` | With `sessions.transfer`: `{ from, session, command }`, a session from another machine of the account, brought here and resumed under a new id in `workspace`, which it then requires ([v1-transfer.md](v1-transfer.md)). Not with `resume` |
| `profile` | Agency only: one of its `profiles`. Absent: its default. The app and PWA stop offering it with #7720 (one Account picker replaces Profile, [ui.md §6.15](../design/ui.md#615-launch-7716) rule 6) and send none; it stays for other callers |
| `mcpProfiles` | Request-only Agency Fleet opt-ins: an ordered array of at most 64 task names, each at most 256 UTF-8 bytes and matching `fleet-[a-z][a-z0-9-]*`. Typed Fleet/agent provenance is required; this field never establishes it. Absent, null or `[]` applies only empty `fleet-base`. Otherwise apply base first, then one `--profile-only` per requested task in order. Refuse duplicate names, extra base, unknown names or unsupported launchers/personal requests before starting. Membership comes only from the fresh global Agency inventory in the final launch directory, never personal `launch.profiles`. When the array is supplied, ordered applied names are recorded as `launched.mcpProfiles` and in the launch ledger/initial nonempty brief; `launched.profile` remains `fleet-base`. Absent/null preserves the existing singleton profile evidence and wire shape. No role defaults, native `FleetLaunchInput` wire change, versioned support discovery, global-config revision or resume/restore opt-in persistence ships in this partial receiver cut; those remain follow-ups under the [Fleet contract](https://github.com/danswett/slipgates-fleet/blob/main/docs/design/fleet-mcp-isolation-contract.md). Personal launches without the field and direct Copilot policy stay unchanged; Agency config remains SRE-owned and read-only to the receiver. |
| `model`, `effort`, `context` | One of the agent's values, or `""` for the agent's own default over the machine's. Absent: the machine's default (`agents[].defaults`) |
| `permissions` | `ask` (permission prompts as usual) or `allowAll` (launched without them: Copilot `--allow-all`, Claude `--dangerously-skip-permissions`, Codex `--ask-for-approval never`). Absent: `defaults.permissions` |
| `role` | Coordinators only: the job a worker is started for (letters, digits and hyphens, at most 64, matched exactly). With a role, a direct `copilot` launch has every MCP server of the machine owner's own list disabled except those `launch.workerMcp` lists for that role (a role not listed keeps none; the `slipgates` messaging server is always kept) and Copilot's built-in servers off unless listed; Agency is already narrowed by its profile and is unchanged. Absent: a person's launch, which keeps their own MCP servers. A role the machine cannot narrow for (its server list cannot be read) is `refused` |
| `coordinatorRole` | A PERSON's launch only (the app's Role box): the role a coordinator session (a lead, Quality, SRE, the Chief) is recorded with, letters, digits and hyphens, at most 64, for a new session only. It narrows no MCP servers (unlike `role`) and is only recorded in the launch record, which `fleet.resume` reads (docs/design/agent-resume.md). A launch by an agent or a script that carries it is refused. When the machine lists roles in `agents.resume.roles`, a person's launch naming a role not in that list is refused as a typo, saying which roles are allowed; with no list the role is recorded and has no authority |
| `agentScope` | A PERSON's launch only (the app's "May start agents" tick): `read+reply+launch`, the only value, for a new session; the launched session's credential then carries the agent launch scope instead of `read`. Refused when the host's agent launch switch (`agents.enabled` and `agents.launch.enabled`) is off, checked again just before credential issuance, even if sent, and for any launch by an agent or a script. Not supported for Codex. The app ticks it by default on every new launch (owner ruling, Dec 14), as the PWA does with #7713 ([ui.md §6.15](../design/ui.md#615-launch-7716) rule 4) and ticks it again on `started` or `unconfirmed`; a request's retry payload keeps the scope it was sent with, and a failed send keeps the person's choice. Recorded in the launch record and on the launch audit rows, next to `coordinatorRole` |
| `sessionRole` | Optional, only for a new session (not with `resume` or `transfer`): the one value a launch may say is `one-shot` (a worker that is done after its task); anything else is refused. The fleet roster ([roster.md](roster.md)) publishes `one-shot`, or `lead` for a session whose launch record carries a coordinator role: that comes only from a person's `coordinatorRole` above, and it reads `lead` whatever else is recorded. Separate from `role`: it narrows no MCP server and no host path allows anything because of it. A session never sets or changes its own. Any launcher, an agent included, may record only `one-shot`, on its own new session. A resume, restore or transfer keeps only what this machine's own record already says for that session. **Absent means unknown, and a reader must refuse unknown**; sessions launched before this field stay unknown, unless a person gave one a coordinator role. A forgeable (same-user-writable) field can only BLOCK, never UNLOCK. See the [design](../design/session-role.md). An agent's `session.launch`, a fleet script's launch and a Home Assistant launch request may carry it; grant and remote fleet launches do not yet |
| `prompt` | The opening prompt, at most **16 KiB** of UTF-8. Optional, except for an agent with `needsPrompt` |
| `oneShot` | Optional boolean, default off. `true` requires explicit `agent: "copilot"`, a non-empty flattened prompt and a new session (no `resume` or `transfer`); `fleetName` and configured `extraArgs` are refused before starting a process. A completed turn may never be listed for naming. Runs `-p` with `--no-ask-user` instead of `-i`, so the CLI exits after its turn. Send only when that agent advertises `oneShot: true`. This launch mode is separate from the roster's `sessionRole` and grants no ending authority |
| `displayRole` | Optional explicit launcher claim: `lead`, `builder`, `reviewer` or `helper`, only on a new session (not resume/transfer). Also accepted by native `fleet.launch` grant input. Required whenever `claim` is present; without a `claim` it stays optional. This opts into relay-visible display metadata when fleet sharing is on. Same-session resume/restore keeps agreeing host-recorded metadata; no successor inherits it. Unknown/legacy sessions stay unknown. Separate from `sessionRole`, `role` and `coordinatorRole`: never grants lifecycle, routing, holder or launch authority |
| `attachments` | Optional, for an agent with `attachments`: files the same device sent with `attachment.start` and `attachment.chunk` first, at most 10, as for a reply ([Attachments](v1-sessions.md#attachments)) |
| `claim` | Optional opaque string, 1-200 characters without control characters, and only with a known `displayRole`: a `claim` without one is `refused` (`claim requires displayRole`; native grant input refuses it as `bad-argument`) before anything starts. Accepted by local agent and native grant launches (`--claim` with `--display-role`) and stored on the principal-scoped request record. Records stored before this rule keep their claim without a role. No claim reservation, uniqueness or authority is implemented yet |
| `assignment` | Optional, only with a `claim` (`assignment requires claim`): ids only, `{project, repository, workItems, prs}`, a project name, an `owner/name` repository and at most 4 distinct positive work item and PR numbers in all; anything else, such as a title, is refused (`assignment holds ids only: …`). Stored on the request record beside `claim`; it binds nothing and grants nothing yet: binding it to the launched session's activation is [roster-anchor.md](../design/roster-anchor.md) B2's next slice (#9062). The PWA never sends one |
| `headless` | Optional boolean (headless launch, [inbox-contract.md](inbox-contract.md) §6 and [session-adoption.md](../design/session-adoption.md) section 4). Unset on an agent's ungranted fleet launch, the host starts it headless whenever it could take `true` and its headless launch store has room, and typed otherwise, logging why (owner, Dec 15; [fleet-grants-cli.md](../design/fleet-grants-cli.md)). A headless start applies the `effort` and `context` the request named (never the host's defaults) through ACP `session/set_config_option` (one Copilot does not offer is logged and left at its default). Another launch can still fill the store between that check and the start, so the start can then be refused; unset on any other launch, and `false`, is typed. `true` starts the session under a keeper over ACP, its input inbox-owned from the start and its first prompt sent through the inbox, never typed. Only for a `copilot` session, new or resumed: refused with `transfer` or `oneShot`. With `resume`, it reopens an ended headless session under a new keeper ([inbox-contract.md](inbox-contract.md) §7.6, headless resume); the host refuses one that is not, naming why (`not-headless`, `session-released`, `resume-failed`, `resuming`, `keeper-unknown`, `live`, `stale-source`). Attachments (#8288 row 11) are taken only for a kind whose keeper sends them, `copilot` today: claimed from the launching device's uploads when the launch is admitted, staged privately and named in the first prompt's inbox append, released if the launch is refused or its prompt is never taken; another kind is refused `headless <kind> can't take attachments yet`, never dropped. With permissions `ask`, each permission prompt the session raises is a question a person answers through the inbox (N7c1, [inbox-contract.md](inbox-contract.md) section 11.5 row 7). A host whose keepers cannot answer them refuses an `ask` launch (#8539), since it would wait on its first prompt for good, and starts an agent's launch that leaves `headless` unset and asks typed instead. A headless request never starts a console; the host admits it only while the person-set `agents.headless.copilot` is on, and refuses it naming that setting while it is off. `launch.options` says `headless` while a launch would be admitted, including room in the headless launch store; without it the Windows app and phone hide their Headless box. Like a console session, the session gets its own agent credential (`read` scope, in the keeper's environment only, which Copilot and its MCP server inherit): issued before the keeper starts under a provisional id with 120 s to commit, bound to the keeper's process, answering nothing until the keeper names its session, then named once (only once bound to the keeper); revoked if the keeper names another session or exits (its process gone, named or not), or if its session is named but never seen registering, and an unnamed one is dropped when the host restarts. None is issued unless `agents.enabled` is on. |
| `bypass` | Optional `SignedCommand` (#1008): the person's yes to Claude's Bypass Permissions warning, which their device showed in the words of `TrustProtocol.BypassWarning`, signed for `launch.bypass:accept` with `request` and `target.session` both this launch's `request` and `target.shown` the warning's digest. Checked like a [`launch.trust.answer`](#launchtrustanswer) command, from the device that signed it, through the relay only: refused while `launch.remoteFolderTrust` is off or the device is not in `launch.remoteFolderTrustDevices`, and on this machine's pipe. A Claude launch with `allowAll` that carries a good one starts with `--settings {"skipDangerousModePermissionPrompt":true}`, for that session only, and the host logs which device said yes; with key pins off (`permissions.trustedPeers` false, the default; Phase 1) no pin is needed: a signed-in person's device of the account, approved here, with its signed yes is enough, as for folder trust. With pins on, the device also needs a current person pin at this machine, checked when the yes is taken and again when the launch starts, so one revoked or lapsed in between keeps the warning; any other launch, including an agent's, a fleet's or a restore, still shows the warning |
| `endWhenIdle` | Optional boolean, stored only on that record, where it survives a host restart. It does not enable idle ending, authorize ending or change the launch. `true` is refused with `resume`, `transfer`, `coordinatorRole` or `displayRole` `lead` on agent and native grant launches, which are the ones that store it; a person's launch ignores it |
| `queueDeadline`, `followingDeadline` | Optional complete timestamps, stored only on that record; no queue, following timeout, abort or restart behavior changes yet |
| `seatRole` | Native `fleet.launch` grant input only (never `session.launch`): a catalog role name (letters, digits and hyphens, at most 64), with its catalog kind as `displayRole`, which is then required (`bad-argument` without it). Omitted when unset, so a launch without one binds exactly as before. Once the session registers, the target host claims that role's seat for it through the host seat client (owner decision Dec 12, [#6866](https://github.com/danswett/agent-bridge/issues/6866)); a refused or unavailable claim is logged and the session runs unseated, never failing the launch. Dark: no seat client is wired yet, so nothing is claimed. A host older than this field refuses an input carrying it (`bad-argument`), so callers send it only to targets that advertise support |

Agency task-profile evidence records the profiles dispatched in argv, not an
observed runtime MCP inventory. Repeated `--profile-only` composition follows the
Fleet contract; additive runtime behavior and exact loaded servers remain
fleet-VM acceptance follow-ups. No live launch or full-compliance claim is made.
Agent-facing first and replay replies omit the profile metadata; it remains in
the host's internal dispatched result, ledger and initial nonempty brief.

These staged fields also belong to native grant input version 1; unknown fields
still refuse. Omitted fields preserve the existing binding. `displayRole` keeps its
existing display behavior and is now retained on the request record too. The store
retains metadata, never prompt text; this does not implement protected pending intent.
For waiting on a local record, see [`launch.watch`](local-pipe.md#launchwatch).

Friendly names remain in the existing host-local `fleet-names.json`, never imported
from a workspace title or `workspace.yaml`. A session with no friendly name is published
under the title a person gave it, as they renamed it (owner, Dec 13 2026 19:05): Copilot's
`workspace.yaml` `name` when `user_named: true`, or Claude's custom title, and only when that
title is itself a valid name as above. A title the agent made from the conversation is never
published, and a friendly name always wins. The published name follows a later rename; it
grants no trust or routing authority. A same-session resume retains that
stored label or absence; this is not cross-machine inheritance or roaming durability.
A committed clear fences pending initials for this host lifetime; pending launch-name
claims do not survive a host restart.

**The prompt goes whole.** A launch takes the prompt on the agent's command line, in one
message: there is no 255-character limit and no second channel. 16 KiB keeps the request
(at most 20 KiB in all) well inside a message. A longer handover goes as an attachment, which
the agent reads as a file, or as a reply once the session runs. As for a reply, every control
character, line breaks included, becomes a space (one line on a command line; an Enter would
cut it), and a prompt whose first visible base character (past white space, control and
format characters, default-ignorables such as U+3164 and marks with no base; see
`session.reply`) is `/` or `!` is `refused`, since the agent would run it as a command. A
host also refuses a prompt that does not fit the agent's command line on that machine
(Windows takes 32,767 characters, and an npm-installed agent, which runs through `cmd.exe`,
8,191), saying so.

`LaunchProtocol.Check` in C# is the validation every host applies first. Names are at most
256 bytes; `model`, `effort` and `context` must look like an agent's own values (letters,
digits, `.` `_` `-` `:` `[` `]`, not starting with `-`), since they reach a command line. A `role` is letters, digits and hyphens, not starting with a hyphen, at most 64.

Result: `{ "outcome", "reason", "code", "session", "launched" }`:

| `outcome` | Meaning | Started? |
|---|---|---|
| `started` | The session registered: it is live on the host, and `session` is its `id`. It arrives through `sessions.subscribe` as any other, normally before this result | Yes |
| `unconfirmed` | The agent's process was started, but the host cannot say its session runs: it had not registered within the host's wait (60 s; a first launch that has to sign in can take longer), or the agent is asking a question in its window that only a person at the machine answers (whether to trust the folder; Codex's hook review). `reason` says which; `session` is set when the id is known in advance (Copilot, Agency, Claude, a resume). Never retried | Only the process: it may be [waiting at a question](#left-waiting-at-a-question) with no session |
| `failed` | The host tried, and the agent did not run: it could not be started, or its process exited before its session registered | No session |
| `busy` | A session launched earlier on this machine is waiting for a person to answer whether to trust its folder, or the host's discovery is held ([below](#while-discovery-is-held)). `reason` says which. Nothing was started | No |
| `refused` | Nothing was started: an invalid request, a value the machine does not offer (`reason` lists what it does), no approved workspace, a session to resume that is not on the list or is running (one still running headless has `code` `unsupported:console-retired` and its `session`, below), its folder no longer approved, worktree isolation that failed or is at its cap, a session from another machine that could not be brought (the reason says only that, "the session couldn't be brought from the other machine"; the other machine's own words go to this host's log, #1021), a prompt too long for the command line, attachments the agent cannot take, launching off, agent-ha-bridge active for the user, an elevated host or one not on the desktop, or a platform without launching | No, except the open target `session` for a still-headless session, which is not a launch |

`reason` is present for anything but `started`. With `unconfirmed` or `busy` because a launched
agent is asking whether to trust its folder, `trust` is that [question](#folder-trust). `launched` says what was settled on, after the
machine's defaults: `{ agent, workspace, resume, cwd, worktree, profile, model, effort,
context, permissions, transfer }`, where `cwd` is where the agent starts (a new worktree for an
isolated workspace, with `worktree: true`), and `transfer`, for a session brought from another
machine, is `{ from, session, bytes }` with `resume` its new id here. A client treats an outcome it does not know as
`unconfirmed`: something may have started.

When the process starter throws, `failed` also carries an optional machine-readable
`code` alongside the human `reason`. This does not change successful launches or
their serialized result; `code` is omitted when unset. The startup codes are:

| `code` | Cause |
|---|---|
| `executableNotFound` | The starter reported a missing executable (Win32 error 2 or `FileNotFoundException`) |
| `pathNotFound` | The starter reported a missing path or invalid directory (Win32 error 3/267 or `DirectoryNotFoundException`) |
| `accessDenied` | The starter reported access denied (Win32 error 5 or `UnauthorizedAccessException`) |
| `processStartFailed` | Another startup exception, including an unsuccessful console handshake; no more specific cause is known |

On Windows the host directly creates the console bootstrap. An error creating the
agent inside that bootstrap currently reaches the host as a failed pipe handshake,
so it gets `processStartFailed`, not a reconstructed native cause. Agent-facing
replay retains its existing redaction and omits `code` as well as detailed reasons.

These codes, their human detail and the startup failure diagnostic never use
exception messages, file names, prompts or credentials. A code is not a retry
instruction. Other failures may still have no code; clients must continue to
handle their outcome and reason. This applies to the existing host launch result,
not the separate durable native launch status/replay contract being designed in
[the native launcher proposal](https://github.com/danswett/agent-bridge/pull/5313).

For `oneShot: true`, `launched.oneShot` is `true`. A fresh, readable transcript
showing this session's own activity since process start, with no open question or
permission request, proves `started` without an interactive composer. This also
covers a session that completed and exited between discovery passes. `started`
proves launch, not successful review, exit code or verdict delivery. No activity,
old activity or an open question is not proof; existing failure/unconfirmed
handling applies. The live registry is not populated with a synthetic session:
after exit it can be empty while the retained launch outcome remains `started`.
Once launch is proved, later missing or blocked transcript evidence does not
downgrade it. Transcript confirmation does not register a session; a running
undiscovered launch remains pending for discovery while it is followed.

**Trust is a person's to answer.** An agent may ask, before its session registers, whether to
trust the folder (Copilot's "Confirm folder trust", Claude's "Do you trust this folder?",
Codex's "Trust this folder?"). A host reads the agent's window to see it, says so in
`unconfirmed` with the [question](#folder-trust), and never answers it on its own. For the next
two minutes, while the question shows, other launches on that machine are `busy`, so no later
press is ever taken as its answer and nothing new starts over it, as agent-ha-bridge does.
Claude's Bypass Permissions warning (Allow all, "No, exit / Yes, I accept") makes launches
`busy` in the same way, but is not a folder-trust question: the outcome and the busy reason name
it, its result carries no `trust` question, and only a person at the machine answers it. A person answers it at the machine or, where the machine allows it, from
their phone, browser or Windows app ([Folder trust](#folder-trust)); the session then registers
and appears like any other. A person launching from such a device may instead say yes to it before the launch where `launch.options` offers `bypass` (`bypass` above), and it is then not shown.

**One start at a time.** A host starts one launch at a time (worktree, then the agent's
process); a second press waits its turn. Each launch is bound to its session by the id it was
given (Copilot, Agency and Claude take one; a resume keeps its own). Codex picks its own id,
so its launch is bound to a new Codex session that runs in the process the launch started, or
one under it. Only when that cannot be told is a session started after the launch enough, and
then only if no other Codex launch could claim it; no session is ever bound to two launches.
While a launch's agent runs, the session it was started on is not resumable: it is left out of
`resumable`, and a resume of it is `refused`, even after its launch has answered.
A session still running headless (its keeper holds its input) is likewise left out of `resumable`.
A resume of it is `refused` with `code` `unsupported:console-retired`, `session` set to its id, and
the reason "This session is still running headless. Open it instead.", so a client offers to open
it. A headless session whose keeper is gone (an app update, a crash or a reboot ended it) while the
inbox still owns its input is not opened in a console either (#10076): a resume of it, from a
person's launch or a restore, is reopened headless. A new keeper loads it, keeping its id, its
roles and the inbox's hold on its input, in the folder and with the model and permissions its launch
kept; the answer is `started` with that `session`. This needs headless on and its folder still
approved (and not excluded for an agent's resume). One that asks for permissions also needs keepers
that can answer them. A resume that carries a prompt or attachments is `refused` with "a headless
reopen carries no prompt or attachments; send them once it has started", and no `code`. Its keeper is
resumed only once it is proven gone, and only once. When the keeper may still run, or the host
cannot tell, the resume is `refused` as before with "This session runs headless, but it isn't
running now", and no `code`. A host from before this sent `unsupported:console-retired` as the reason, with no `code`, for a
stale keeper row or an unreadable store too; a client says only "Couldn't resume this session. If
it's still in the session list, open it from there." The session id is compared lowercase. While
session discovery is held, a resume of a session whose keeper holds its input is `busy` with the
held reason, as any resume then. A client reloads its choices after any refused resume. If the host
cannot read who holds a session's input, it fails closed: such sessions are left out of `resumable`
and counted in `resumableIncomplete` with reason `unreadable: <cause>`, and a resume is `refused`
with no `code` and the reason "Can't check running sessions: <cause>". When some sessions were
also not checked in time, `omitted` counts both and `reason` stays `unreadable: <cause>`; the
host's log gives each count.

## Folder trust

A pending folder-trust question, in `launch.options`' `trust` and a launch result's `trust`:

```json
{
  "id": "5d0c9f3e-2b1a-4c8d-9e7f-6a5b4c3d2e1f",
  "agent": "codex", "kind": "codex", "label": "Codex",
  "workspace": "Bridge",
  "folder": "C:\\Users\\me\\repos\\bridge\\web",
  "root": "c:\\users\\me\\repos\\bridge",
  "rootNote": "Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:",
  "warning": "Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. …",
  "askedAt": "2026-10-31T16:31:30Z",
  "answerable": false,
  "atMachine": "Answer at the machine. To answer from your devices, turn on \"Answer folder-trust questions from my devices\" in the Slipgates app's Settings on that machine, or run agent-bridge-host config set launch.remoteFolderTrust true there and restart the host."
}
```

| Field | Notes |
|---|---|
| `id` | Names this question while it waits |
| `agent`, `kind`, `label` | The launcher that started the agent, its agent, and its name |
| `workspace`, `folder` | The workspace the launch named, and the exact folder the agent was started in, which its window shows. A client shows the whole path, never shortened |
| `root`, `rootNote` | When trusting applies to an enclosing repository instead (Codex): that folder, and the agent's note saying so |
| `warning` | The agent's own words, from its window (paragraphs separated by `\n`), at most 2 KiB. Absent when its window could not be read in full |
| `askedAt` | When it was first seen |
| `wasAskingAt` | Only on a launch [left waiting](#left-waiting-at-a-question): when the host last read the question in its window |
| `answerable` | Whether `launch.trust.answer` from **this** device can answer it now. When not, `atMachine` says why, and how to change that where a person can: the machine's setting is off (the default), no device or not this one is approved there, this device is not a person's (`host`), the machine is read-only or agent-ha-bridge runs there, an answer was already typed or one is being typed, or its window could not be read in full. Always false on a host's own pipe |

A client that does not know these fields ignores them, as it ignores any; old hosts send none.

### Left waiting at a question

When the host stops following a launch (10 minutes; 30 for a folder-trust question devices may answer)
whose last readable window showed a folder-trust, Bypass Permissions or Codex hook-review question,
its process still runs and no session has registered, it stays in `launch.options`' `trust`:

- `wasAskingAt` is set, `answerable` is false and `root`, `rootNote` and `warning` are absent, as the
  window is no longer read. `atMachine` says "Waiting at a question: answer at the machine <name>",
  when and what it was asking. A client names the machine, says it "was asking at" that time in the
  viewer's local time, and offers no answer (an app where an earlier answer failed may still say try again). `launch.trust.answer` for its `id` is `refused`.
- It goes only when the process exits or the session appears (for Codex, one running in that process
  or under it), never by age. It is held in memory, so a host restart forgets it.
- At most 16 are listed, those the host stopped following first, so the list stays inside the 40 KiB.
  A further one is not dropped: the host's log says it is not listed, naming its process, the last
  entry's `label` ends "(N more waiting, not listed)", a count with no names, and it is listed once
  one of the 16 goes. A newer launch never pushes an older one off.
- It sends no notice. A launch gets at most one notice for a folder-trust question, only while followed (none if it first asks in the last two minutes of that, or passes the cap before its notice went),
  however often the question's `id` changes; a Bypass Permissions or hooks-review question gets none.
- It makes no launch `busy`, and is not a session: there is no roster row.

### `launch.trust.answer`

Only with `launch.trust`, on a channel through the relay. Request `data`:

```json
{
  "question": "5d0c9f3e-2b1a-4c8d-9e7f-6a5b4c3d2e1f",
  "choice": "trust",
  "command": { "body": "…", "by": "…", "mac": "…" }
}
```

`choice` is `trust` or `quit`. `command` is a signed command
([v1-transfer.md](v1-transfer.md#the-signed-command)) the answering device made for exactly this:
`action` `launch.trust:trust` or `launch.trust:quit` (so one choice cannot be sent as the
other), `principal` the device itself, `target.machine` this machine, `target.session` the
question's `id`, and `to` this machine. Its `request` is the press: a repeat gets the first
outcome and types nothing.

A host acts on it only if all of these hold, and otherwise answers `refused` and types nothing:

* the machine allows it: `launch.remoteFolderTrust` is on in its `config.json`, which only a
  person at the machine changes (its terminal, or the Windows app's Settings, a trusted local
  caller, §6.3 invariant 13); the machine is not read-only (`delivery.readOnly`), and
  agent-ha-bridge is not running for the user (design G5);
* it came through the relay, on a channel from the device that signed it, and the relay lists
  that device as a person's (`pwa` or `app`), not a machine. A host's own pipe (agents, the MCP
  server) and the Home Assistant connector cannot send it at all, and no Home Assistant entity,
  notification button or launch payload answers one;
* a person approved that device at the machine: its id is in `launch.remoteFolderTrustDevices`,
  set the same way as the setting. The relay's kind is what a device says it is, and anything
  holding the account's token can make a key and connect as `pwa`, so the kind alone is not
  enough. With the setting on and no device approved, nobody can answer from a device;
* the command verifies for this machine, choice and question, within its lifetime;
* the question still waits, nobody else is answering it, and no earlier answer has typed into its
  window (whatever that did is for a person at the machine to see and finish).

The setting, whether this device is still approved, read-only and agent-ha-bridge are asked again
before each key, and again once the injector holds the typing slot (another delivery may have held
it), so a change at the machine stops an answer part way: before any key it is `refused`, and
after Trust moved the highlight it is `unconfirmed` with Enter not pressed. A question is
answerable only when the agent's own warning about what trusting lets it do was read in full;
otherwise it is shown read-only, to answer at the machine.

The answer goes only into that agent's own console, by its process, as replies do. **Trust**
moves the highlight to the option that trusts (Copilot "Yes", this session only; Claude "Yes, I
trust this folder"; Codex "Trust and continue"), reads the window to see it there, and presses
Enter. **Quit** presses Esc, which each of them reads as no. Every key goes only while the
folder and every option, highlight included, still read exactly as they did, and nothing is
ever typed twice. A question whose root or words change, in full and not only the 2 KiB shown,
is another question under a new `id`, and a command for the first does not answer it.

Result: `{ "outcome", "reason", "session" }`:

| `outcome` | Meaning |
|---|---|
| `started` | Trusted: the question has gone and the session registered (for Copilot, its window ready). `session` is its id. Other launches are no longer `busy` for it |
| `declined` | Quit: the agent closed. Nothing was launched |
| `unconfirmed` | A key was typed, but its effect was not seen within the host's wait (60 s): "Not confirmed: answer at the machine. …". When Trust was followed by Claude's Bypass Permissions warning (Allow all), it says that warning is waiting in the agent's window, as soon as it is seen; that is never answered from a device. Never retried |
| `refused` | Nothing was typed. `reason` says why |

A client treats an outcome it does not know as `unconfirmed`.

### While discovery is held

A host whose last discovery pass could not account for everything says so on `sessions.list`
and `sessions.synced` (`discoveryHeld`, [v1-sessions.md](v1-sessions.md#discovery-held)). A
live session it could not see may be the one a person asks to resume, and two agents on one
transcript would corrupt it (§6.3 invariants 6 and 10), so while an agent is held:

* `launch.options` offers none of that agent's sessions in `resumable`;
* a resume of one, or of any session not on the list while anything is held, is `busy`,
  saying what holds it ("Held: session discovery is waiting on an unrecognised copilot process
  (pid 4120)…"). A press a minute or two later goes ahead once the hold has cleared;
* a new Codex session is `busy` too, since its launch is bound to the first new Codex session
  to appear, which could be one that was running unseen;
* no worktree is reclaimed before an isolated launch: the launch goes on to the cap as if
  nothing were finished. The reclaimer asks again after reading which trees are in use, so a
  hold that begins during that read keeps them too.

The hold is checked again just before the agent is started, after any worktree has been made,
so one that began in those seconds is `busy` as well; the worktree's reservation and any staged
attachments are released.

A new session of any other kind decides nothing from an absence, and starts as usual.
agent-ha-bridge refused every launch while discovery was incomplete, which kept machines
from launching anything for a day at a time. Here the unaccounted-process grace keeps holds
short ([v1-sessions.md](v1-sessions.md#discovery-held)), and the decisions held are only those
that read an absence.
