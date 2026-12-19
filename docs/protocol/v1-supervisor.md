# Supervisor protocol, v1

The supervisor (`agent-bridge-hostw supervise`, #8401) owns updates and the hosts for one user and
one installation root. The app shows what it reports and passes on the person's choices. This page
is the contract between them. `SupervisorContract` in `AgentBridge.Local` implements it.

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
  `agent-bridge-host.exe` in the root or one of its named folders (`InstallStateFile.NamedFolders`).
  A host relays a remote press only after its own CallerGuard has passed it.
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
check has passed, until the slice that handles each op lands (#8401 S3-S5).

The host ops are handled from S3. The supervisor runs them one at a time through the same host
manager the app uses, so each profile's serve launcher keeps its own restart loop. A profile must
be a valid name with a folder on the machine. While `update-owner.json` names the supervisor, a
host takes the root's `agent-bridge-hostw.exe` as its app. It still turns that process away when an
agent is above it, and it turns it away whenever its ancestry can't be read in full.

Starting the supervisor (S3). While `update-owner.json` names the supervisor, the app registers a
logon task for each person and root. The task runs `agent-bridge-hostw.exe supervise`, and the app
also runs it when the supervisor's mutex isn't held. Task Scheduler starts the supervisor outside
any host's job, so stopping a host doesn't end it. As it starts, the supervisor starts each
profile's host that isn't running, isn't stopped by the person, and is set to start at sign-in.
`serve` does not hand off to the supervisor: the supervisor starts a host through that host's own
logon task, which runs `serve`. That is also why a host never starts twice: sign-in and the
supervisor run the same task, which is registered IgnoreNew, and the supervisor runs it only when no
instance is running, otherwise waiting for that instance's host to answer. Before the owner names
the supervisor, nothing registers or runs. No `hostw` path calls a control op, so
`SupervisorCallers` stays the app and the CLI.

Cutting over (S3c). Once `update-owner.json` names the supervisor, three things change:

- As it starts, the supervisor first strips the sign-in trigger from every profile's logon task, so
  only the supervisor's own logon task starts hosts at sign-in. The task itself stays, with its
  actions, for the supervisor to run. Enabling start at sign-in registers the task without a
  trigger. Both happen only once the supervisor's own logon task is verified registered (an
  enabled task with an enabled sign-in trigger, running the root's launcher with `supervise`); until then every
  profile's task keeps its trigger, so a failed registration never loses start at sign-in.
- A slot's `hostw` launcher no longer ties its host to its kill-on-close job. Ending a launcher, or
  replacing the supervisor, never ends a host. An untied host checks for the person's Stop itself
  and starts its own replacement on `host.restart`.
- Every `hostw serve` from a slot starts the supervisor through its logon task when its mutex isn't
  held. If that fails, the failure is logged and the host still starts.

Before the owner names the supervisor, none of this happens.

## Snapshot

```json
{ "v": 1, "current": "1.4.2", "previous": "1.4.1", "pending": "1.4.3", "hold": null,
  "phase": "ready", "percent": null, "reason": null, "nextAt": "2025-01-01T02:00:00Z",
  "when": "window 02:00-05:00",
  "hosts": [ { "profile": "work", "state": "running", "pid": 4242,
               "startedAt": "2025-01-01T00:00:00Z", "version": "1.4.2", "stoppedBy": null } ],
  "appDue": { "version": "1.4.3", "folder": "C:\\...\\1.4.3" } }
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
- A later supervisor may add members and values. It changes the meaning of none.
