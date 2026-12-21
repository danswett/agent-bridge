# Protocol v1: diagnostics (`diagnostics.get`)

"Diagnose this machine" (#802): a person's phone or browser asks one of their machines how it is,
reads the answer and copies it (for example, into an issue they are writing) only after they have
reviewed it. The host answers with its content-free journal (#737) and a closed snapshot of its
health. Nothing is sent anywhere else: there is no automatic upload, issue, telemetry or inbox.

The read is served by `RemoteDiagnostics` (src/AgentBridge.Host). The wire records are in
`src/AgentBridge.Protocol/Diagnostics.cs`, and the journal's entry records are in
`src/AgentBridge.Protocol/Journal.cs`.

## Who may ask

| Rule | Why |
|---|---|
| Only through the relay's end-to-end channel (a Noise channel), never on the machine's own pipe | Agents, the MCP server and the Home Assistant connector use the pipe |
| Only a device pinned at this machine with the `person` role (`RemoteAuthorization.IsPinnedPerson`) | The role is the locally pinned grant. It is never the kind the relay lists, the device's introduction, or anything in the request. A service, connector, host or agent pin gets neither the capability nor the read. Revoking the pin closes the channel |
| Not while trusted-peer pins are off | Then only the relay's word for a device's kind would remain, which is not enough for this |
| The request names `maxEntries` only | Any other property is refused rather than ignored. That includes a principal, origin or role a device might claim |

It is read-only. It reads in-memory state and the journal's bounded in-memory snapshot. It runs no
command, and it reads no setting, credential, environment or log file. It never restarts or
repairs anything.

## Capability

hello's `capabilities` include `diagnostics` only on a channel this host would serve it to.

A client with no `diagnostics` from a host does not ask or retry. A host with a diagnostics
service adds optional `hello.machine.diagnosticsReason` when it does not offer that capability:

| Code | Meaning |
|---|---|
| `pinning-off` | Trusted-peer enforcement is off at this host; no device is a pinned person |
| `no-person-lease` | This channel has no current locally pinned person grant |
| `not-offered` | Diagnostics are otherwise not offered on this channel (including the local pipe) |

The reason is per channel, not the machine's health. It is absent when diagnostics are offered,
when no diagnostics service exists, and on older hosts. Older PWAs ignore this optional field.
It conveys no authority: the capability
and every read still require `RemoteAuthorization.IsPinnedPerson`, unchanged. A change to this
reason participates in `hello.changed`, as `machine.restore` does.

## `diagnostics.get`

Request `data`: `{}` or `{ "maxEntries": n }`. `n` is a whole number from 1. It is clamped to 200,
and the default is 100. The request is at most 256 bytes.

Result: a `DiagnosticsSnapshot`, written in camelCase with enum names in camelCase.

| Field | What |
|---|---|
| `schema` | `1` |
| `at` | When it was read |
| `host` | `version` and `dev`: a validated version, or `null` with `versionMissing`. Also `startedAt` and `uptimeSeconds` |
| `lastRestart` | `at` is this process's start. `cause` is why, when the host that left recorded it: `app` (a client's `host.restart` said a person asked, with `{ "asked": true }`; the Windows app sends that only when it cannot start the host itself, and its Restart button on an installed machine stops the host and starts it again, which records nothing), `device` (asked from a person's device) or `watchdog` (the departure watchdog); a client reads any other value as `unknown`. A `host.restart` that does not say so (the restart after an app update, `migrate`, `rollback`), an update, a stop and start, a crash and a reboot record nothing, so `cause` is `null` with `causeMissing: "notRecorded"`. The record is a one-shot `last-restart.json` in this machine's profile folder, written when the host commits to such a restart, and read and removed by the next host there if no more than ten minutes old; so if the replacement ends before reading it, a later start within that time reports it. The file is not authenticated: any process of the same user that can write the folder can forge it |
| `relay` | `state` is one of `off`, `signedOut`, `connecting`, `connected` or `refused`, plus `since`. The relay's address and detail are never included |
| `holds` | `readOnly` is one of `none`, `configReadOnly`, `configProblem`, `agentHaBridge` or `other`. `discoveryHeld` lists the agent kinds whose sessions are being held. Reason text stays on the machine. Whether agent-ha-bridge is running comes from the last check something else made (a hello, the hello watch every 10 seconds, or an action). A read never makes a check of its own and never waits on one. With no check in the last 30 seconds, and no read-only setting, `readOnly` is `null` with `readOnlyMissing: "notStarted"`, never `none`. When the last check could not tell, it is `null` with `readOnlyMissing: "failed"`, never `agentHaBridge` |
| `readiness` | `checkedAt`, and up to 8 `agents`. Each has an `id` (`copilot`, `claude`, `codex` or `other`), a validated `version`, the states of `installation`, `versionCheck`, `hooks`, `authentication` and `activation`, and `lastHookHandledAt`. `omitted` counts any agents beyond 8. Labels, folders, executables and details are never included |
| `journal` | See below |
| `roster` | Optional; absent from an older host and until the roster's figures are bound. The roster's own figures since `since` (host start), which the roster itself never carries (it carries the band word only): `reads` and `readMisses`, `listCalls`, `listFailed` and `listSlow`, `findCalls`, `refused` (launch refusals the roster caused), `published`, each with its p95 in milliseconds (`readP95Ms`, `listP95Ms`, `findP95Ms`, `publishP95Ms`), and `machines`, `online` and `staleMaxS` (seconds) from the roster as last published. Every member is sent; a figure with nothing measured, or no roster yet, is `null`. Counts only: miss causes, find outcomes and refusal causes are summed, and no machine, session or account is included |

`host.pathState` is optional (absent on older hosts): `clear`, `overflow`,
`unavailable` or `unknown`. It reports the startup PATH check, not a new environment
read during diagnostics. `overflow` means a process/registry-built PATH over 30,000
characters or foreign `.dotnet\tools` entries. No PATH value or home directory is sent.

Every field in the table is always sent. One with no value (a `version`, `since`, `checkedAt`,
`lastHookHandledAt`, `discoveryHeld`, `readOnly`, or `lastRestart`'s `at`, `cause` or `causeMissing`) is `null`,
never left out, and a client may refuse a snapshot that leaves one out. The exception is `cause`: a host
older than the field leaves it out, and a client reads that as not recorded. The `missing` codes below
are left out when there is nothing missing.

Missing information is never filled in with a healthy default. A part the host does not have is
given with `missing` (or `versionMissing`, `causeMissing`, `discoveryMissing` or `readOnlyMissing`) set to one of these codes:

- `notRecorded`: the host keeps no record of it.
- `notStarted`: the source has not started or reported yet.
- `notConfigured`: the host runs without it.
- `invalid`: it failed validation and is withheld.
- `failed`: reading it failed.

A client reads a code it does not know as `unknown`.

### `journal`

`entries` holds the journal's entries, newest first, each in `JournalCodec`'s canonical JSON form
(Journal.cs). Their enum names are as declared in Journal.cs, not camelCase.

Before an entry is sent, the host writes it and reads it back strictly with `JournalCodec.TryRead`,
which is the journal's one sanitizer. An entry that does not read back is dropped and counted in
`invalid`.

Each entry carries:

- Closed codes and numbers: family, kind, outcome, code, duration and stages.
- A numeric version.
- An exception type and frames, taken only from the journal's closed, trusted sets, or
  `<unrecognized>` / `<external>` otherwise.
- An `omitted` flag set for anything it had to leave out. An entry whose exception type reads as
  `<unrecognized>` always has `ExceptionTypeUnrecognized` set, however it arrived.

Entries never hold a message, prompt, title, path, account, URL, token or stack text.

The counters say what is not shown, so a short list never reads as a quiet machine:

- `omittedByLimit`: entries beyond the request's limit or the journal's byte limit.
- `omittedBySize`: entries the reply's size limit left out.
- The journal's own counters: `evictedByCount`, `evictedByAge`, `evictedByBytes`, `rejectedOversized`,
  `rejectedMalformed`, `droppedOnLoad`, `loadFailed` and `persistFailures`.

What the journal covers is only what its producers record into the host's own journal file. The
relay's connection is one producer (#737 S2). Each record is only an outcome, a code and a duration;
never the relay's address, a token or an exception's message:

| Kind | Outcome | Code | Duration |
|---|---|---|---|
| `RelayConnected` | `Ok` | none | How long the connect took |
| `RelayConnectFailed` | `Refused` when the relay refused: the code is its close code, with no exception. `Cancelled` when the attempt was cancelled. `Failed` for any other error: no code, and the exception's type and frames only | The close code if refused | How long the attempt took |
| `RelayClosed` | `Ok` for close status 1000, `Refused` for a status in 4000-4999, otherwise `Unavailable` | The relay's close status, or none | How long the connection was up |

No new code is added, so `vectors/diagnostics.json` is unchanged.

The host also records `HostStarted` (with its release, just before it starts serving) and
`HostStopped` (when its serve loop ends: `ok` on a normal stop, `cancelled` or `failed` with the
exception's type and frames, never its message, when something escaped). These are produced now
(#1270, #737). Its hook intake records `HookFailed` (family `Crash`, outcome `Failed`) for each note
a failed hook run left it (#742): the hook's release and the exception's type only, with no frames.

The host also records `LaunchRequested` once for each launch or resume request that finishes (#1271,
#737). The outcome is `Ok` for started, `TimedOut` for unconfirmed, `Unavailable` for busy,
`Refused` for refused and `Failed` for anything else. The code is the agent's 1-based place in the
launcher list (agency 1, copilot 2, claude 3, codex 4), or none for an unknown agent. There is no
duration. A repeat of a request answered from the remembered outcome adds nothing, and neither does
a request that is invalid or blocked before it runs. The journal never records the workspace, the
prompt, the reason or an exception.

The host also records each live message delivery step its delivery journal makes durable (#737 S3):
`DeliveryStage` for progress and `DeliveryRefused` when a message stops. The code is the lane times
100 plus a closed reason: lane 1 is typed into the session, 2 is a mailbox, 3 is a mailbox's doorbell.

| Recorded | Kind, stage | Outcome |
| --- | --- | --- |
| Queued (typed queue or mailbox) | `DeliveryStage`, `Queued` | `Ok` |
| Typed into the session | `DeliveryStage`, `Typed` | `Ok` |
| Delivered, or the mailbox read | `DeliveryStage`, `Confirmed` | `Ok` |
| Not confirmed in time | `DeliveryStage`, `Confirmed` | `TimedOut` |
| Refused when offered (lane 2 when the mailbox store refused it, otherwise lane 1) | `DeliveryRefused` | `Refused` |
| Given up (dropped) | `DeliveryRefused` | `Cancelled` |
| Delivery journal could not write, on any lane | `DeliveryRefused` | `Failed` (reason 2); a typed message already handed to the session is instead `Confirmed`, `TimedOut` with reason 2 |
| Doorbell rung, settled | `DeliveryStage`, `Typed`, `Confirmed` | `Ok` (a re-ring for still-unread mail an earlier ring announced is reason 18, stale retry) |
| Doorbell retired | `DeliveryStage`, `Handled` (lane clear, reason 19), or `DeliveryRefused` | `Ok` or `Cancelled` |

Reasons: 0 none, 1 unconfirmed, 2 journal unavailable, 3 expired, 4 superseded, 5 target ended,
6 revoked, 7 payload unavailable, 8 invalid body, 9 no dispatcher, 10 authority changed, 11 lane
stopped, 12 invalid durable binding, 13 queue unavailable, 14 priority refused, 15 too large to
verify, 16 purged, 17 account changed, 18 stale retry, 19 lane clear, 20 not typed, 21 low disk,
22 store full, 23 mailbox unavailable, 99 other. Typed
and mailbox records have the time since the message was accepted; doorbell records have none.
Replay after a restart records nothing. Repeats are capped: at most 3 of the same kind, outcome,
code and stage, 12 `Ok` records and 12 others in any 10 minutes, so routine progress never crowds
out a failure; the rest are dropped. The
journal never records the session, the sender, the request, the reason's wording or the message.

The Windows app's crash records go to the app's own journal file, which is not part of this snapshot.
The same file holds `UpdateStep` records from the app's updater (#737 S5), one for each step:

| Code | Step | Recorded |
| --- | --- | --- |
| 1 | Check | `Ok` with the release found (none when nothing newer), `Refused` when the feed held checks back for its rate limit, `Failed` or `Cancelled` with the exception's type and frames |
| 2 | Download | `Ok` or `Failed` with the exception's type and frames, for the release downloaded |
| 3 | Install | `Ok` when it is handed to the installer (a real handoff ends the app, so nothing after it is recorded), `Refused` when the package changed or the conditions failed while it was being prepared, `Failed` with the exception's type and frames |
| 4 | Host restart | `Ok` or `Failed` when the app restarts an older host onto its installed files, for the app's release |

Each has its duration. A wait (for quiet, a usage probe, a delivery or the host's status) is not a step and adds nothing.
The journal never records the feed, a path or an exception's message.
It also holds one `SignInEnded` record (family `SignIn`, #7608) for each device-flow sign-in the app saw its host run:
`Ok` when it signed in; `Unavailable` when the relay did not answer; `Refused` with the relay's HTTP status as the code
when it answered with an error, or with no code when the device flow was refused (GitHub's or the relay's answer to the code);
`TimedOut` when the code ran out; `Cancelled` when the person cancelled or the host's 20 minutes ran out; `Failed` for
anything else. The host classifies the failure (`signIn.failure` and `signIn.httpStatus` on its status); the journal never
records the code, the account, the relay or the error's text.
Send feedback carries that file's records instead, in the bundle's `diagnostics` item ([feedback-bundle.md](../feedback-bundle.md)).

## Bounds

| Bound | Value |
|---|---|
| Journal entries | At most 200 (the default is 100) |
| Journal bytes | 32 KiB of canonical entries |
| Whole reply | 40 KiB, within one channel message without compression. The oldest entries are dropped first and counted in `omittedBySize` |
| Readiness agents | 8 |
| Concurrent reads | One per host. Another read at the same time is refused |
| Per device | One read every 2 seconds. Asking sooner gets a refusal, never another read |
| Time | 5 seconds on the host, whatever the client waits. A read is also given up when its channel has closed or its caller cancels |

The read is in memory, with no file or network work. Its only wait is for the journal, while a
producer appends to the journal file. That wait is cancelled at the deadline, so a given-up read
leaves nothing running and frees the one read slot at once. A channel that closes is noticed
between the read's steps, so within the same 5 seconds. A given-up read still counts as that
device's read for the 2-second limit. The relay's state is the last one published, never one
waited for behind the host's status (which reads its settings and looks at agent-ha-bridge). The
host's own log line for a read (its size, and the journal failure's type, never its text) is
written only after the reply is sent, since the log waits on a console and a file; reads given
up are counted and that count goes in the next served read's line.

Refusals:

- `diagnostics are for a person's device approved at this machine, through the relay`
- `diagnostics were read moments ago; try again shortly`
- `diagnostics could not be read in time; try again shortly`

## In the clients

The PWA and the Windows app show it the same way (ui.md §6.6).

- A machine whose hello offers `diagnostics` has a quiet, secondary **Diagnose** in its row.
  Without it, there is no button or request. The #1921 client slice replaces the old "Can't be
  diagnosed" line: a healthy machine, or a host sending no reason, shows no diagnosis line.
  Only a machine needing diagnosis with a known reason gets one quiet line naming what prevents
  the read and who clears it. Missing or unknown reasons never imply an update is needed.
- The snapshot is shown as plain text (the PWA wraps it on a narrow screen; the app's box
  scrolls). It starts with
  "Slipgates diagnostics · <machine> · <time>". Times are shown in Pacific time, with PST or
  PDT; on the wire they stay UTC.
- The person ticks "I have read this and it is fine to share". Until then **Copy** is disabled and
  copies nothing. **Copy** puts the text on the clipboard and nothing else. Attaching it to an
  issue is the person's own paste; nothing is submitted for them.
- **Close**, or Escape in the report or on its **Copy** or **Close**, closes it and puts focus back
  on **Diagnose**.
- A refusal is said in the person's words, never the host's:

  | Host's reason | Shown |
  |---|---|
  | Not a person's device approved here | "Approve this device at <machine> to diagnose it" |
  | Read moments ago | "Diagnosed moments ago · try again shortly" |
  | Not read in time | "<machine> didn't answer in time · try again" |
  | Anything else, or no answer | "<machine> couldn't be reached · try again" |

- A reply is read strictly. A missing section or field, a wrong type, a `null` where the contract
  has none (an agent in `agents`, say) or a time that does not parse makes the whole reply
  unreadable: the row says "<machine> sent diagnostics this app can't read", shows nothing of it,
  and Diagnose can be pressed again. A version is shown only if it passes the journal's version
  rule (numbers, and a prerelease label of `alpha`, `beta`, `rc`, `preview`, `dev` or `ci`).
- An entry that does not read (a malformed time or sequence) is counted as unreadable and not
  shown.

In the PWA, an exception type is shown only if it is on the journal's closed list of runtime
exceptions (`JournalIdentifiers.RuntimeExceptions`), else `<unrecognized>`. Its frames are given
only as a count, because the product's frames can be checked only against its assemblies.

## In the Windows app

Another machine's row on the Machines page has **Diagnose** when that machine is connected and
offers it. This machine's row has none, because its host is reached over the local pipe, which
never serves `diagnostics.get`.

The app reads each entry with `JournalCodec.TryReadFromAnotherProcess`. That read is as strict as
`TryRead`, with one difference: an exception type or frame that this app's trusted assemblies do
not list reads as `<unrecognized>` or `<external>`, with `ExceptionTypeUnrecognized` or
`FrameUnrecognized` set, instead of losing the whole entry. Such a name is never shown. Any other
field outside the contract (a version, code, stage, omission bit or unknown property) still makes
the entry unreadable, counted and not shown. The host captures its own executable's frames as
`<external>`, so the shared Host.Core and Hooks frames are the ones both sides keep.
