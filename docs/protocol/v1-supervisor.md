# Supervisor protocol, v1

The supervisor (`agent-bridge-hostw supervise`, #8401, epic #8397) owns updates and the hosts for one
user and one installation root. The app shows what it reports and passes on the person's choices.
This page is the contract between them. `SupervisorContract` in `AgentBridge.Local` implements it.

Nothing in this contract runs until the root's `update-owner.json` names `supervisor`
(`UpdateOwner.Supervisor`). Before then a started supervisor logs why it is not running and exits,
changing nothing.

## Endpoint

- The transport is the same as the host's local pipe ([local-pipe.md](local-pipe.md)): Protocol v1
  frames, a DACL that admits only the user's own processes and denies NETWORK, and
  `FirstPipeInstance`. The client connects with `CurrentUserOnly`. The supervisor refuses a peer at a
  different elevation (`PeerPolicy`) and reads the peer's process ancestry.
- The name is per user and per root:
  `AgentBridge.Supervisor.<16 hex of SHA-256("supervisor|<user SID>|<full root path, lowercase, no
  trailing separator>")>`. Off Windows it is a socket `supervisor-<hash>.sock` in the root. It is
  never a host's pipe name.
- The running supervisor holds the mutex `Local\AgentBridge.Supervisor.<SID>.<hash>`. A second one
  started for the same user and root finds the mutex held and exits.

## Callers

| Op | Who may ask |
|---|---|
| `status`, `watch` | Any process of the user's, agents included. |
| `when.set`, `install.now`, `check.now`, `host.stop`, `host.start`, `host.restart`, `app.here` | The installed app or host only. |

- **Installed app or host.** The peer itself (`ancestry[0]`) is `AgentBridge.exe` or
  `agent-bridge-host.exe` in the root or one of the folders the install record names
  (`InstallStateFile.NamedFolders`: its current, previous and pending version folders). A host
  relays a remote press only after its own CallerGuard has passed it.
- **Agent refusal.** A control op is refused from inside an agent session, or when the ancestry
  could not be traced in full (`AgentAncestry.Inside`). The refusal names the agent.
- **Unknown op.** It is refused with "the supervisor does not know '<op>'".

Each refusal is an error reply whose text is for a person.

## Ops

| Op | Params | Result |
|---|---|---|
| `status` | none | The snapshot. |
| `watch` | none | The snapshot now. After that, a `supervisor.changed` event carrying the whole snapshot each time it changes. |
| `when.set` | `{ "when": "now" \| "window HH:MM-HH:MM" }` | The snapshot. The setting lives in `root\update-settings.json`, which only the supervisor writes. Its first value comes from the app's settings, through #8409's migration. |
| `install.now` | none | Switches to a ready version at the next idle point, whatever `when` says. |
| `check.now` | none | Checks for updates now. |
| `host.stop` / `host.start` / `host.restart` | `{ "profile": "..." }` | Acts on that profile's host. A stop is kept until a start. |
| `app.here` | `{ "version": "...", "folder": "..." }` | Records the app's version and folder. `appDue` names a newer one. |

v1 supervisors answer the control ops with "not handled by this supervisor yet", once the caller
check has passed, until the slice of #8397 that handles each op lands.

## The process

`agent-bridge-hostw supervise` (`SupervisorMode`) runs for the root its image belongs to
(`UpdateOwner.RootOf`, or its own folder for the root's copy), never elevated. Serving, it:

- reports the install record's versions and each valid profile's host: `stopped` while its Stop
  marker (`host.stopped`) is there, else `running` with the pid, start and version of this
  installation's serving host (`SupervisorHosts.Running`, by pid and exact start), else
  `notRunning`; `unknown`, never `notRunning`, when the running hosts cannot be read whole;
- refuses control under any agent CLI running now (`LifecycleGuard.Scan`; an unreadable Node or
  Bun counts as one), and every control op when they could not be listed in full;
- sends `supervisor.changed` to all watchers at once every 2 s it changes; one that has not taken
  it within 2 s is dropped and closed, so it holds up neither the others nor the stop (#8805).

It starts, stops and rewrites nothing.

## Starting it

While `update-owner.json` names the supervisor, `SupervisorStart.Ensure` keeps a sign-in task per
user and root, `AgentBridgeSupervisor_<sid hash>_<root hash>`, that runs the root's
`agent-bridge-hostw.exe supervise` as the person (interactive token, least privilege). The app at
start (from `current\` or a slot) and every `hostw serve` of that root call it beside what they
do, never delaying it: it re-registers the task unless it is exactly that (the task and a sign-in
trigger for this user enabled, the one action the root's launcher with `supervise`; one Task
Scheduler cannot read counts as wrong), even while a supervisor runs, and runs it only when the
supervisor's mutex is not held. Task Scheduler starts it outside any host's job, so ending a host
never ends it. Before the owner names the supervisor, nothing registers or runs.

## Snapshot

```json
{ "v": 1, "current": "1.4.2", "previous": "1.4.1", "pending": "1.4.3", "hold": null,
  "phase": "ready", "percent": null, "reason": null, "nextAt": "2025-01-01T02:00:00Z",
  "when": "window 02:00-05:00",
  "hosts": [ { "profile": "work", "state": "running", "pid": 4242,
               "startedAt": "2025-01-01T00:00:00Z", "version": "1.4.2", "stoppedBy": null } ],
  "appDue": { "version": "1.4.3", "folder": "C:\\...\\slots\\1.4.3-<sha256>" } }
```

- **`phase`** is one of `upToDate`, `downloading`, `preparing`, `ready`, `switching`, `updated` or
  `couldNotSwitch`. A `reason` names the cause (#8408).
- **`hosts[].state`** is one of `running`, `starting`, `stopped`, `notRunning` or `crashed`.
  `stoppedBy` is `app`, `remote` or `update` while the host stays stopped.

## Tolerance

- A reader requires `v` to be a number of 1 or more. Otherwise it treats the reply as no snapshot.
- A reader ignores members it does not know.
- An unknown `phase` or `state` reads as `unknown`.
- A host with no `profile` is dropped.
- A member of a known name with the wrong shape, a time that is not one included, makes the reply no
  snapshot.
- A later supervisor may add members and values. It changes the meaning of none.
