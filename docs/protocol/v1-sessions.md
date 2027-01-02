# Bridge Protocol v1: sessions

The contract between a **Bridge Host** and its clients: the PWA now, and later the
WinUI 3 and SwiftUI apps and the native phone apps. It is how a client sees a machine's
agent sessions, answers their questions and replies to them. It travels inside the end-to-end Noise
channel from spike S4, so the relay never sees any of it. C# records matching this
document are in `src/AgentBridge.Protocol/Sessions.cs`, and the PWA mirrors them in
JavaScript.

Scope so far: a host reports sessions, their activity and their pending questions
(`sessions.read`), can take an answer to a question (`sessions.answer`), can take a
reply: a prompt typed into a session (`sessions.reply`), with files and images sent ahead
of it (`sessions.attach`, see [Attachments](#attachments)), can end a session
(`sessions.stop`), and notifies a client's devices when a session asks or finishes, even
with the app closed (`push`, see [Notifications](#notifications)). It can also launch or
resume a session (`sessions.launch`, in [v1-launch.md](v1-launch.md)). Files too large for
the channel go through the relay's blob store (`sessions.attach.blob`, in
[blobs.md](blobs.md)). A session's earlier turns are paged back with `session.history`
(`sessions.history`, in [v1-history.md](v1-history.md)).
History cursors can become stale as new turns push them outside the current newest-500 window;
clients restart paging without `before` and merge by turn id.

## Rules for every message

* JSON, UTF-8, `camelCase` names. A field that is absent and one that is `null` mean
  the same thing. Text in the Basic Multilingual Plane, accented letters and CJK
  included, is sent as raw UTF-8, not as `\u` escapes. Characters outside it, which are
  most emoji, **are** escaped as a surrogate pair (`\uD83D\uDE00`): 12 bytes of JSON for 4
  bytes of text. Clients must read both forms.
* **Clients ignore fields and enum values they don't know.** An unknown value reads as:
  `agent` → `unknown` (shown generically), `status` → `idle`, tool `status` → `done`,
  question `kind` → `form`, field `type` → `text`, `driver` → `person`,
  answer/reply `outcome` → `unconfirmed`, reply result `mode` → `steer`, reply result
  `stage` → `typed`; an unknown `class` reads as absent. Unknown progress stages are
  ignored. Request `mode` is strict, not subject to these result-side fallbacks.
  Hosts never remove or rename a field within a protocol version.
* Times are UTC with milliseconds and a `Z`, always in this exact form:
  `2026-10-28T04:22:43.182Z`. Clients can compare them as strings.
* **Sizes are UTF-8 bytes of the JSON as sent.** No single message exceeds **48 KiB**, so
  it always fits one Noise transport message (65,535 bytes) with room to spare. **Every
  `Session` as sent fits 40 KiB**: in a list page, an event or `session.get`. Each type
  below gives per-field limits, which count the UTF-8 bytes of the text itself, not its
  JSON form. Those limits alone can't promise the budget: escaping makes the JSON larger
  than the text (an emoji triples, and quotes and control characters grow too), and
  question options and history have no total. So a host finishes with the trimming
  order in [Session budget](#session-budget), which measures the JSON as sent. Long text
  is cut and flagged, never mid-character.
* Text is Markdown where the type says so (agent responses, questions), otherwise plain.
  Clients render Markdown without raw HTML.
* **A record a client can't fully read is read as below** ([Malformed records](#malformed-records)),
  never by failing the whole connection.

## Malformed records

A host that is broken, older than its spec or hostile may leave a required field out or send a
value of the wrong JSON type (a number where a string belongs, a string where a boolean or number
belongs, an object where a list belongs). A string holding half a surrogate pair (`"\uD800"`) is
not text a client can rely on reading, and counts as the wrong type. Absent and `null` already mean the same thing. A client
reads every host record (results and event data alike) by these rules (#446):

1. **A field of the wrong type reads as absent.** A required one, missing or unreadable, takes its
   type's default: `""`, `0`, `false`, `[]`, an empty record, the time
   `0001-01-01T00:00:00.000Z`, or for an enum the value an unknown one reads as (above), never
   its first. An enum value has to be a string; an unknown string reads as the table above says.
2. **An entry of a list that can't be read** (`null`, the wrong type, or a record refused under 3)
   **is left out**, and the list is kept.
3. **A record is refused, never defaulted, when a strict field is missing (where required) or of
   the wrong type.** These are the fields it is filed or acted on under (*identity*), and the
   ones a person decides on or that prove who asked (*security*). A strict list is refused whole
   if any entry can't be read, an entry of a list within it included: a question is never shown
   with a choice left out, and an escaped approval's mark `[5, null, 6]` is never read as `[5, 6]`.
4. A refused record held by another record's field reads as that field absent: a session whose
   question is refused is kept, without a question. A refused record in a list is left out
   (rule 2). Only a refused **top-level** record refuses its message: the client drops that one
   result or event, logs it (once for each kind of message is enough), and carries on reading
   the channel. One bad message never ends a client's event stream.

Strict fields (`required` where the record requires them; any other is refused only when present
with the wrong type):

| Record | Identity | Security |
|---|---|---|
| `HelloResult` | `protocol` | |
| `MachineInfo` | `id` | |
| `Session` | `id`, `machine` | |
| `PendingMessage` | `request` | `sender` |
| `SessionLoad` ([v1-machine-load.md](v1-machine-load.md)) | `session` | |
| `PausedSession` | `id` | |
| `Subagent` | `id` | |
| `ToolCall` | `id` | |
| `Activity` | | `source`, `userMessageFrom` |
| `ActivitySource` | | `response`, `reasoning` |
| `Question` | | `id`, `kind`, `message`, `fields` (whole), `agent`, `answerAtMachine`, `truncated`, `escaped`, `input` |
| `EscapedText` | | `shown`, `marks` (whole), `approve` |
| `Field` | `name` | `type`, `title`, `description`, `options` (whole), `allowOther` |
| `Option` | | `value`, `label` |
| `DiscoveryHeld` | `reason` | `agents` (whole) |
| `SessionList`, `SessionsSynced`, `DiscoveryChanged` | | `discoveryHeld` |
| `SessionsSynced` | `live`, `handles` (each whole) | |
| `RestoreRunResult` | `sessions` (whole) | |
| `SessionPatch` | `id`, `handle`, `base`, `set`, `append`, `subagents` | |
| `SubagentsPatch` | `set`, `remove`, `order` (each whole) | |
| `session.remove` data | `id` | |
| `UsageWindow` ([v1-usage.md](v1-usage.md)) | `percent` | |
| `UsageReader` | `id` | |
| `AgentUsage` | `readBy` | |
| `LaunchAgent` ([v1-launch.md](v1-launch.md)) | `id` | |
| `LaunchWorkspace` | `label` | |
| `ResumableSession` | `id`, `launcher` | |
| `RestoreSession`, `RestoreRunSession` | `id` | |
| `LaunchDefaults`, `LaunchedWith` | | `permissions` |
| `LaunchRequest`, `LaunchedWith` | | `mcpProfiles` (whole) |
| `LaunchRequest` | | `bypass` (whole) |
| `LaunchedTransfer` | `from` | |
| `TrustQuestion` | | `id`, `agent`, `kind`, `folder`, `root`, `rootNote`, `warning`, `answerable` |
| `SignedCommand` ([v1-transfer.md](v1-transfer.md)) | | `body`, `by`, `mac` |
| `TransferResult` | | `blob`, `size`, `sha256`, `agent`, `launcher`, `files` |
| `ManageCommand` (#801) | | `command` |
| `ManageHaTokenRequest` (#801, held until #55) | | `command`, `secret` |
| `UpdateCommand` ([v1-update.md](v1-update.md), #1159) | | `now` |
| `HistoryResult` ([v1-history.md](v1-history.md)) | `before`, `start` | |
| `HistoryTurn` | `id` | `prompt` |
| `HistoryPrompt` | | `from` |
| `HistoryPart` | `id` | `outcome` |
| `DelegateEvent` | `agent` | |
| `ReplyAttachmentBinding` | `id`, `ref` | |

So, for example, a session with no `status` reads as `idle`, one whose `title` is a number has
no title, and a `ToolCall` with no `id` is left out of `history`. A question whose `message` is a
number, or one of whose options has no `value` or a `label` that is not text, is not shown at
all, while its session is: a choice is never shown without the words it was asked with, or under
its bare value instead. A field or option with no `title`, `description` or `label` at all is
read as usual. Launch
options whose `defaults.permissions` can't be read are refused whole, so nothing is launched with
a permission mode the client guessed. A session whose `activity.source` or `activity.userMessageFrom` can't be
read keeps an empty `activity` (rule 4: the required field takes its default): read as absent, a
delegate's text would be shown as the main agent's, or a scheduled or agent-sent prompt as the
person's own words.

The shared vectors ([vectors/](vectors/README.md)) work these rules through for every record a
host sends: each `missing-…` and `wrong-type-…` vector is either valid, with what it reads as, or
refused because a strict field is involved. A `sessions.synced` or `discovery.changed` whose
`discoveryHeld` can't be read is refused whole: read as absent, a hold the host still has would
read as lifted. Every part of a `session.patch` is strict, and `live` is: a patch read past a part
it could not read would leave the client's session silently unlike the host's, and a `live` read
with an id left out would drop a session that is still running.

This is how clients read what hosts send. Hosts read what clients send (`session.answer`,
`session.reply`, `session.launch`, `launch.trust.answer`, a signed command's body) strictly, as
before: a request with a required field missing or of the wrong type is refused. The machine's
own management records on the local pipe (`host.status` and the like,
[local-pipe.md](local-pipe.md)) are read strictly too; the app refuses such a message the same
way, without ending its stream. C#: `Received.Read<T>` and `[Strict]` in
`src/AgentBridge.Protocol/Received.cs`.

## Test vectors

External read-only connectors can start with the versioned
[connector read profile](connector-read.md), its machine-readable operation index
and disposable stdio mock. This is an application-contract test tool, not enrolled
connector delivery or permission to connect a production service.

Valid and refused examples of every record in this protocol, and of the signed command, are in
[`vectors/`](vectors/README.md), as JSON that the C# records generate. The C# tests and the PWA's
unit tests replay the same files, so a field renamed or a limit moved in one implementation fails
in the other. Where they disagree today, the files list it as a known difference with its issue.
After a deliberate change, regenerate them with `UPDATE_PROTOCOL_VECTORS=1` as
[vectors/README.md](vectors/README.md#regenerating) says, and commit them with the change.

**Proposed for #970 slice 1b (not generated yet):** the relay's `presence` (roster.md) gets
vectors of its own, `vectors/presence.json`, so older clients' fallback is tested. `known[]`
entries with `offline.outcome` set to each value a relay may send, `closed`, `reset`,
`timeout`, `rate-limited`, `too-large`, `relay-restarting` and `unknown`, and to #815's older
`dropped` and an unknown future value. A client that predates a value reads it as lost
connection (`reads`: no reason shown, "Offline" as today). They include an entry with
`offline.gone` (`since`, `evidence`, `alert`) and one whose `gone.v` is unknown (read as
absent), so an unknown field never makes a client claim the bridge stopped
([host-gone.md](host-gone.md)).

## Channel framing

Inside a channel, as in S4:

| Direction | Shape | Meaning |
|---|---|---|
| client → host | `{"id": 7, "op": "sessions.list", "data": {...}}` | A request. `id` is a positive integer unique on this channel |
| host → client | `{"re": 7, "ok": true, "result": {...}}` | Its response |
| host → client | `{"re": 7, "ok": false, "error": "unknown op"}` | A failed request |
| host → client | `{"re": 7, "progress": {...}}` | How far a request that asked for progress has got, before its response. It has `re` and no `ok`, and never ends the request ([Progress](#progress)) |
| host → client | `{"ev": "session.upsert", "seq": 42, "data": {...}}` | **New:** an event the client subscribed to. It has no `id` or `re` |

`seq` belongs to the channel, not to a subscription. It goes up by one for each event the
host sends on that channel, starting at 1, and a later subscribe continues from where it is
rather than restarting. So a client expects 1 first and then one more each time, after
subscribing again too: a first event above 1, or any other jump, is a gap (#427; a client
that took its first event, or the first after subscribing again, as the baseline missed
events lost just then). If it sees a gap (it shouldn't, since Noise is ordered),
it calls `sessions.subscribe` again.

### Opening a channel: XX, or IK

A channel's frames inside the relay's data frames are `[kind:1][channel id:8][body]`. Kinds 1, 2 and 3
are `Noise_XX_P256_AESGCM_SHA256`'s three handshake messages, 4 a transport message, 5 a close. The
prologue binds both device ids and the channel id. Each side's handshake payload introduces it,
`{"name": "…", "kind": "host"}`, and the key that answers must hash to the device id it was reached at.

**IK (#603).** XX takes a round trip and a half, and the client's `hello` another round trip after it.
An opener that already holds the responder's static key can use `Noise_IK_P256_AESGCM_SHA256`
instead (same suite, pattern `<- s … -> e, es, s, ss` then `<- e, ee, se`): kind 6 is its first
message, kind 7 the reply, and the channel is open after one round trip.

* A responder that takes IK says so in each introduction it gives (XX's second message, IK's reply):
  `"ik": ["hello"]`, listing the ops it answers from an IK first message (possibly none). An opener
  keeps that responder's key, which the XX proved and which hashes to its id, and opens its next
  channel to it with IK. An introduction without `ik` makes it forget the key.
* An opener's first message may carry the request it will make first:
  `{"name": …, "kind": …, "early": {"op": "hello", "data": {}}}`. Only an op the responder listed
  goes in it. The reply then carries the answer, as a response without `re`:
  `"early": {"ok": true, "result": {…}}`. The channel's first request, if it is exactly that op
  with that data, takes that answer without going to the host. Any other first request is sent,
  and the answer is dropped.
* An IK first message is encrypted only to the responder's static key, and a relay can replay it.
  So a responder answers from it only the ops it listed (a host lists `hello`, which reads), after
  the same authorization as any request. Anything else is asked again once the channel is open,
  never run from it. Everything after the first message is forward-secret, as in XX.
* A responder that cannot read an IK first message closes the channel (kind 5). An opener whose IK
  gets that, or no reply within 5 s (an older responder ignores kinds it does not know), forgets
  the key and opens with XX. An older opener never sends IK, so older peers see nothing new beyond
  the `ik` field in an introduction.

Round trips from an open relay connection to the answer of the first request: 2 with XX (the
first time, or to an older host), 1 with IK. `ChannelTests` in `tests/AgentBridge.Transport.Tests`
and `pwa/test/unit/channels.test.mjs` count them. Interop vectors: [`vectors/noise-ik-p256.json`](vectors/README.md).

### Deflate

Each message above is one Noise transport message whose plaintext is its JSON. From #603 one
may go deflated instead: the byte `0x01`, then the JSON as raw DEFLATE (RFC 1951, no
zlib header; `CompressionStream("deflate-raw")` in a browser). It is compressed first and then
encrypted, each message on its own with no dictionary carried over from another. Session JSON
deflates to well under half.

* A peer says it inflates in its handshake introduction, `"deflate": true`, beside `name` and
  `kind`. A message goes deflated only to a peer that said so. Older peers say nothing, and get
  JSON as before.
* A sender deflates only messages of 150 bytes or more (#2171; previously 512), and sends the
  deflated form, including its marker, only when it is smaller. Smaller messages stay plain.
* The limit on a message is unchanged: its JSON must fit one transport message, deflated or not.
  A receiver refuses one that inflates past that. It also refuses one that does not inflate at
  all, and either ends the channel, as a frame that fails to decrypt does.

Round trips are unchanged. Fewer bytes cross, which matters most for the first snapshot over a
slow link.

## Ops

### `session.rename` (local pipe only)

| Request data | Result | Caller |
|---|---|---|
| `{ "id": "<listed session id>", "name": "<fleet name>" }` | `{ "id", "name" }`; empty/blank clears | Local Windows app or host CLI; fresh classification; never agents, MCP children or relay channels |

This changes only the host-owned fleet-name setting, not `Session.title`.
See [local-pipe.md](local-pipe.md#person-set-fleet-names-sessionrename-1777) for the exact CLI
commands, ASCII filter, storage and remaining #1777 work. No registry name is published by this slice.

### `session.title`

`{ "id": "<listed session id>", "title": "<display title>" }` sets a host-held display title;
empty/blank clears it. Result: `{ "id", "displayTitle" }` (`displayTitle: null` when cleared).
The local app or person-invoked host CLI may call it, with fresh caller classification,
as may a relay device of the owner's account: with pin enforcement on (`permissions.trustedPeers`),
one with a current person pin; with it off (the default, and pins have no app path), one the relay
lists as a person app (`app`, `pwa` or `phone`), whatever its pin (#6361). A host on the account,
and so the fleet tools on it, is refused. The relay holds a device to the kind it signed in with;
that is not a boundary against a hostile client on the account, which pins provide (#6381).
Agents, MCP children and script principals cannot.
A refusal is plain words that say where to rename instead.
After a durable save in `session-titles.json` beside `fleet-names.json`, `updatedAt` advances and
normal session upserts/patches reach every subscriber; `sessions.list` includes it after reconnect
or host restart. It is never read from agent files or published to the fleet registry:
the fleet name and the display title are separate.

### `hello`

Request `data`: `{}`, or `{ "changes": true }` to be told when what hello says changes (below). Result:

```json
{
  "protocol": 1,
  "machine": { "id": "53d1997f…", "name": "Laptop", "os": "windows", "hostVersion": "0.1.0" },
  "capabilities": ["sessions.read"]
}
```

`machine.id` is the host's device id (S4). `os` is `windows`, `macos` or `linux`. `machine` also carries `dev` and `sessions`, for a status line ([v1-usage.md](v1-usage.md#machine-status)), and `readOnly` while the machine takes nothing from other devices: because its config makes it read-only (`delivery.readOnly`, [host-config.md](../host-config.md)), or because agent-ha-bridge runs there for the same user (design G5). It is the reason, in words, which a client shows on the machine's status line and on its read-only questions. Absent otherwise. The `readOnly` agent-ha-bridge gives and the capabilities it takes away (below) come from one look at it, at most 2 s old, shared by hellos in that time (#607). Nothing is acted on from that look: an answer, reply, stop, launch or update looks again immediately before it acts, and is refused with the reason if agent-ha-bridge started meanwhile. `machine.instance`, when present, names this run of the host: it is new each time the host starts and the same on every connection to that run, so a client can tell a reconnect from a restart before sending a request again that only the first run remembers (a reply or a launch, `session.launch`, whose outcome was lost). Answer outcomes are also remembered across restarts as described below. `machine.fleetFlags` (#6873, [fleet-flags.md](../design/fleet-flags.md)), from a host that keeps fleet flags, is that host's own read of its record as it enforces it now: `{ "state": "set"|"unset"|"unreadable", "version", "messaging": "on"|"off", "relay": "on"|"off", "origin"? }` (`unset`: no record ever, both on, version 0; `unreadable`: both off, version 0). A client shows a switch on only when `state` is `set` or `unset` and it says `on`; anything else is off. Absent from a host before it.

**What went (`machine.restore`).** A host that offers `sessions.restore` keeps a record of the sessions it sees live (#780, [host-launch.md](../host-launch.md#restoring-after-a-reboot-or-a-crash)), and when it starts again says in `machine.restore` what a machine reboot, a crash of the host, or its clean restart took with it, for this run of the host and at most 24 hours:

```json
"restore": { "at": "2026-11-04T16:02:11.000Z", "cause": "reboot", "since": "2026-11-04T15:58:40.512Z", "restored": 0, "loops": 0, "waiting": 0, "why": "pending",
  "offered": [ { "id": "0f3c…", "agent": "copilot", "title": "Pick the session store", "midTurn": true }, { "id": "7a21…", "agent": "claude", "questionLost": true } ] }
```

| Field | Notes |
|---|---|
| `at` | When this run of the host started and compared |
| `cause` | `reboot` (the machine started again, or the person signed out, so every agent went with it), `crash` (the host stopped without saying so, on the same boot) or `restart` (it stopped cleanly, on the same boot, and sessions went while it was away). `crash` is a legacy wire name, not a diagnosis: an external stop or launcher job close leaves the same record. A client reads a cause it doesn't know as `crash`; Continue uses neutral wording, "the host stopping unexpectedly", rather than claiming a crash |
| `since` | When the earlier run last wrote down what was live: about when the sessions went |
| `restored`, `loops` | Sessions restored, idle, through the resume path, and seen ready, and those not restored again because they died again within 10 minutes of a restore (offered, and among `offered`) |
| `waiting` | Sessions still being judged: their agent's discovery is held ([Discovery held](#discovery-held)), or its hooks' endings are not yet taken in, so whether they still run, or ended, cannot be told yet. They are never read as gone; once judged, `restore` changes and `hello.changed` says so |
| `why` | Why the sessions in `offered` are offered rather than restored: `pending` (kept for a person to resume from Launch: the restore was refused or failed, or it died again too soon), `readOnly` (the machine takes no launches now, for example beside agent-ha-bridge, design G5; kept until it does) or `off` (`sessions.restoreOnStart` is off, [host-config.md](../host-config.md); only said). A client reads a value it doesn't know as `pending` |
| `offered` | The sessions that died, newest first, at most 20: `id`, `agent`, `title`, `midTurn: true` if a turn was running when it went, `questionLost: true` if a question or approval was waiting in it, which went with it. Never the question's words, a prompt or a response. The notice stays within 8 KiB as JSON: past that, titles are shortened (to 60 bytes), then dropped, then the last names are left out and counted in `offeredMore`; the counts, `cause` and the times are never trimmed. The `restored` notification is made from the same notice |
| `offeredMore` | How many more died than `offered` names: past 20, or left out to keep the notice within 8 KiB. Absent when none |

Absent when nothing went, or once the run is 24 hours old. Nothing is started from it: a session in `offered` is resumed by a person from Launch (`session.launch` with `resume`, [v1-launch.md](v1-launch.md)), with every rule a resume has. **Proposed, not built (#948):** a person's device may also restore every session the notice names in one confirmed press, `restore.run` ([restore-run.md](restore-run.md)), through the same path a start-up restore takes. A client that does not know `restore` ignores it. It names sessions, so a peer that may not read them (one pinned as a `host`, [trusted peers](../host-config.md#trusted-peers-disposable-host-foundation)) is not told it.

**Changes (`hello.changed`).** What hello says changes without a new connection: agent-ha-bridge starting or stopping (G5) takes answering, replying, stopping and launching away or gives them back, with `readOnly`; `update` comes and goes. A client used to ask hello again every 10 s to see it, on every connection: about 36 hellos a minute at a host from the account's other machines' Windows apps (#640). Of a host that offers `hello.changed`, a client asks `{ "changes": true }` in its hello, and from then on, for as long as that channel is open, the host sends the event

```json
{"ev": "hello.changed", "seq": 12, "data": {}}
```

once whenever `machine.readOnly`, `machine.restore`, `machine.fleetFlags` or `capabilities` would differ from what it last told that channel, and the client asks hello again (with `changes` again, which is what it was last told from then on). The event carries nothing more on purpose: what a channel's hello says depends on who is asking (a pinned peer's role, an agent on the pipe), and only hello itself says it. For the same reason what is compared is what that channel's hello would say, after its role or caller kind has shaped it, so a channel hears only of a change it could see: a `service` peer, whose hello offers only `sessions.read`, hears nothing when `update` comes or goes (#651). The host looks every 10 s, as often as clients asked before; other `machine` fields (`sessions`, say) changing alone send nothing. A client that asked still asks hello again now and then (the Windows app: every 5 min of another machine's host; its own host, which it also asks `host.status`, every 10 s over the pipe as before), in case it missed a change; one that did not ask, or a host that does not offer `hello.changed` (which ignores `changes`), is asked as before. Like every event it is numbered in the channel's `seq`. Nothing is acted on from it: every op is checked afresh when it arrives.

`capabilities` lists what this host supports, and a client hides anything missing:

| Capability | Ops |
|---|---|
| `sessions.read` | `sessions.list`, `session.get`, `sessions.subscribe` |
| `sessions.history` | `session.history`: a session's earlier turns, a page at a time, for the conversation pane ([v1-history.md](v1-history.md)). Offered to a person's devices and the app; never to the HA connector or an agent on the pipe |
| `sessions.attach.thumbnail` | `session.attachment.thumbnail`: a small picture of an image sent into the session, from the host's staged copy ([Sent images](#sent-images-sessionattachmentthumbnail)). Same audience as `sessions.history` |
| `sessions.patch` | `sessions.subscribe` takes `patch` and `since`: live changes as `session.patch`, only what changed ([Patches](#patches-sessionpatch)), and a reconnect to the same run of the host sent only the sessions that changed meanwhile ([Resuming](#resuming-without-a-snapshot)). Without it, or without asking, a client gets whole upserts and whole snapshots as before |
| `sessions.handles` | With `patch: true`, `sessions.subscribe` also takes `handles: true`: the snapshot assigns small session handles and live patches can omit `id` |
| `hello.changed` | `hello` takes `{ "changes": true }`, and the host then sends `hello.changed` on that channel when its `readOnly` or capabilities change ([Changes](#hello)). Without it, a client asks hello again to see a change |
| `sessions.focus` | `sessions.focus`: the client says whether it is on screen and which session it shows. Live changes to the others then come together at most every 12 s, and a device on screen is not notified of finished turns ([sessions.focus](#sessionsfocus)). With `openQuestion` and `idleMs` it also says which question's card it shows and how long since the person's last input, and while the person uses a device the host holds back some pushes ([While the person uses a device](#while-the-person-uses-a-device-1190)). Without it, or until a client says, every change goes at once |
| `sessions.answer` | `session.answer`. A host leaves it out when it cannot answer at all, for example while agent-ha-bridge's daemon runs for the same user, or on a platform without delivery yet. A client then shows questions read-only and says to answer at the machine |
| `sessions.reply` | `session.reply`. Left out on the same terms as `sessions.answer`. A client then offers no reply box. With `sessions.reply.queue`, the host honours reply `mode` and reports the mode actually used; offered only with `sessions.reply`, once queue delivery is implemented (#2468 slice 2) |
| `sessions.progress` | `session.reply` and `session.answer` take `"progress": true`, and then report `received` and `typed` before their result, which carries `timings` ([Progress](#progress)). Offered with `sessions.reply` or `sessions.answer` |
| `sessions.attach` | `attachment.start`, `attachment.chunk`, `attachment.discard`, and `attachments` on `session.reply` ([Attachments](#attachments)). Offered only with `sessions.reply`, by a host that can stage files for the agent. Without it a client offers no way to attach |
| `sessions.attach.blob` | `attachment.start` takes a `blob`: files over 256 KiB, up to 100 MiB, through the relay's blob store ([Large files](#large-files-through-the-blob-store)). Offered with `sessions.attach` on a channel through a relay, while the host is connected to one that has a blob store. Without it a client keeps to 256 KiB |
| `sessions.answer.attach` | `session.answer` takes `attachments` ([Files with an answer](#files-with-an-answer)). Offered with `sessions.answer` by a host with an attachment store |
| `sessions.attach.direct` | `attachment.chunk` takes files up to 100 MiB, not only 256 KiB. Offered with `sessions.attach` on the local pipe only ([local-pipe.md](local-pipe.md)), where the bytes cost the relay nothing |
| `sessions.stop` | `session.stop`. Left out on the same terms as `sessions.answer`. A client then offers no End session |
| `sessions.window.show` | `session.window.show`: show a session's console for person takeover ([Show window](#sessionwindowshow)). On the pipe, offered only to the unscoped local app; through the relay, only to a currently pinned person device |
| `sessions.input.clear` | `session.input.clear`: clear a Copilot session's input box ([Clear input](#sessioninputclear)). Offered on Windows hosts on the same terms as `sessions.window.show` |
| `sessions.queue.discard` | `session.queue.action` with `action: "discard"`: drop one queued message ([Queue actions](#sessionqueueaction)). Offered on the same terms as `sessions.window.show` wherever the host wires its delivery lanes, even with lane delivery off; the action is then refused (`the delivery lane is not running`) |
| `sessions.queue.promote` | `session.queue.action` with `action: "promote"`: move one queued message to the urgent lane ([Queue actions](#sessionqueueaction)). Offered on the same terms as `sessions.queue.discard` |
| `sessions.queue.deliver` | `session.queue.action` with `action: "deliver"`: deliver one queued message and every one listed before it now ([Queue actions](#sessionqueueaction)). Offered on the same terms as `sessions.queue.discard` |
| `sessions.to-headless` | `session.to-headless`: move a typed Copilot session off its console into a keeper ([Convert to headless](#sessionto-headless)). Offered on Windows hosts on the same terms as `sessions.window.show` |
| `inbox.person` | `inbox.person`: a session's mailbox verbs `show`, `spill`, `purge` and `ring` ([design §6](../design/doorbell-mailbox-delivery.md#6-person-only-inbox-commands)). Through the relay, offered and served only to a currently pinned person device, once the mailbox is active (#5865); each call the host's handler receives writes a host-log row |
| `sessions.approve` | Copilot permission prompts are approved or denied with `session.answer` ([Copilot permission prompts](#copilot-permission-prompts)). Offered only with `sessions.answer`, by a host whose `permissions.remoteApproval` is on (the default). Without it, every Copilot permission prompt is `answerAtMachine`, and a client says approving from the phone is turned off on that machine |
| `sessions.approveInput` | This host takes Approve on an approval with `input` only with `inputShown` naming it (`session.answer`). Offered with `sessions.approve`. A client that does not show `input` offers Deny only for such an approval |
| `sessions.approveEscaped` | Approve on an approval with `escaped` may go from this device, as a two-step confirmation ([Escaped approvals](#escaped-approvals)). Offered with `sessions.answer` on a channel through the relay from a person's device (the PWA or the Windows app) that this machine approved, while its `permissions.escapedApproval` is `confirm`. Advisory: every answer is checked again. Without it, a client offers Deny only for such an approval and says why |
| `sessions.replyClear` | A reply refused for a full Copilot input box may carry `clear`, the command this person's device signed to clear the box it was shown (#804). Offered on a channel through the relay from a person's device that this machine approved, while `replies.clearAndSend` is `confirm` (default `off`). Advisory: every reply is checked again. The host acts on a `clear` only through the relay, as the guarded clear of #804. |
| `push` | `push.subscribe`, `push.unsubscribe`, `push.list`: Web Push notifications of questions, finished turns and sessions that need sign-in ([Notifications](#notifications)). Left out by a host whose `push.enabled` is off ([host-config.md](../host-config.md)): it then fails `push.subscribe` saying it doesn't send notifications, removes nothing on `push.unsubscribe` and lists no devices |
| `usage` | `usage.get`, `usage.subscribe`: how much of each agent's allowance is gone ([v1-usage.md](v1-usage.md)) |
| `usage.shared` | `usage.get` and `usage.subscribe` take `{ "shared": true }` and add the readings this host keeps from the account's other machines, each with `readBy` ([v1-usage.md](v1-usage.md#shared-readings)). Without asking, a client gets the host's own report as before |
| `sessions.launch` | `launch.options`, `session.launch`: starting or resuming a session in a workspace approved at the machine ([v1-launch.md](v1-launch.md)) |
| `sessions.transfer` | `session.launch` takes a `transfer`: a session that ended on another of the account's machines, brought here and resumed as a copy ([v1-transfer.md](v1-transfer.md)). Through a relay with a blob store only |
| `sessions.transfer.serve` | `session.transfer`, host to host: this machine hands its ended sessions to the account's other machines on a command a person's device signed ([v1-transfer.md](v1-transfer.md)). Through a relay with a blob store only |
| `sessions.restore` | `hello`'s `machine.restore`: what a reboot or a crash took, offered to resume ([What went](#hello)), and the `restored` notification ([Notifications](#notifications)). Without it, a client says nothing of sessions that went
| `sessions.restore.run` | **Proposed, not built (#948).** `restore.run`: a person's device restores the sessions `machine.restore` offers, after a confirmation ([restore-run.md](restore-run.md)). Offered with `sessions.restore` and `sessions.launch`, only to a person's device (through the relay as `pwa` or `app`, or the app on the pipe), and never on a read-only machine (G5). Without it, a client says the sessions can be restored at the machine |
| `update` | `update.get`, `update.subscribe`, `update.check`, `update.install`: the machine's updates, seen and asked for from a person's other devices, installed by its Windows app ([v1-update.md](v1-update.md)). Through the relay only, and never by a read-only machine |
| `manage` | `manage.get`, `manage.subscribe`, `manage.restart`: a person's device restarts this host, each press a command it signed for this machine, leaving only through #805's quiet lease ([host-lifecycle.md](../host-lifecycle.md)); with `manage.hooks`, `manage.hooks.repair` repairs the hooks of an agent this installation set up (#801). Through the relay only, to a `pwa` or `app` device that is not this machine's own app, never by a read-only machine or one with `permissions.remoteManage` off. `manage.stop`, `manage.config.*` and `manage.haToken.set` are defined but refused `needs-roster` until the signed device roster (#55), and their capabilities are never offered. See [Managing a machine](#managing-a-machine) |
| `diagnostics` | `diagnostics.get`: "Diagnose this machine", the content-free journal and a closed health snapshot, reviewed before it is copied ([v1-diagnostics.md](v1-diagnostics.md)). Through the relay only, and only to a device pinned here as a person |

### `sessions.list`

Request `data`: `{}` for the first page, then `{ "cursor": "<next>" }`. Result:
`{ "sessions": [Session…], "revision": 118, "next": "<cursor>", "discoveryHeld": {…} }`. It
lists live sessions only, most recently updated first, as many as fit in one message (always
at least one). `next` is absent on the last page. `discoveryHeld` is present while the host's
discovery is held ([below](#discovery-held)). Each `Session` here **omits
`activity.history`**; `session.get` includes it.

`revision` is the host's change counter. It changes whenever any session changes. If it
changes between pages, the pages may overlap or miss a session; a client that needs a
consistent list uses `sessions.subscribe`.

### `session.get`

Request `data`: `{ "id": "<session id>" }`. Result: the full `Session`, or
`{ "missing": true }` once the session has ended and been dropped.

With `"include": "queue"`, a person's read also returns `queue` on the `Session`.
It describes the host lane's authenticated pending journal records with loaded payloads,
not the agent terminal's own queue. Agent callers on the local pipe are refused this content-bearing read.
With trusted-peer enforcement enabled, only a relay peer pinned as `person` may
request it; `service` (including the HA connector) and `host` roles are refused.
With enforcement off (legacy mode), every relay peer can request it.
Without this opt-in, lists, subscriptions and ordinary gets are unchanged.
`queue` has `available`, `durable`, `count`, `messages`, `truncated` and optional `next`.
`durable: true` means every pending entry has protected recoverable payload evidence
and the journal is certain. Memory-only offers or pending journal records without
loaded authenticated payloads make it false; those unavailable payloads are excluded
from `count` and `messages`. Normal lane startup
recovers eligible never-handed-off entries after a host restart; reads do not initiate recovery.
Unavailable means the lane is disabled or not yet built; its zero count is not
proof that no messages exist elsewhere. Reading never opens a journal or enables a lane.
Messages carry `request`, `sender` (the envelope's display provenance, not verified
identity), optional `owner: true` (set by the host only for an entry its lane accepted as the
owner's own message, so a client may label that sender verified; absent for every other entry), `queuedAt`, nonnegative `ageSeconds`, `priority` (`normal`, `fyi`, `urgent`),
`sizeBytes` (the normalized delivery body's UTF-8 bytes), and `preview` (normalized
first line of the offered body, possibly empty, at most 160 UTF-8 bytes). Sender display is capped
at 192 UTF-8 bytes. After restart, original line boundaries are unavailable:
recovered previews use the first 160 UTF-8 bytes of the saved normalized body.
Entries are listed in lane order: urgent entries by delivery precedence, then the queueable lane in its delivery order. This is the order a deliver action follows.
At most 20 messages and 8 KiB of queue JSON are returned; `count` is the complete
pending count. Send optional `queueCursor` from `next` to continue; `truncated`
means more entries follow. Cursors are opaque and bound to the session and pending
order/priority snapshot. Invalid or stale cursors fail the request; restart without
a cursor when the queue changes. There is no retained paging snapshot. The host reserves space
for this snapshot before fitting the other session fields to 40 KiB. A handoff
removes the entry before typing; it is no longer pending, not proof of delivery.
For one pending message only, send `queueRequest: "<request UUID>"` together with
`include: "queue"` and without `queueCursor`. The result has one message with `text`
(the complete normalized delivery body), no `next`, and `truncated: false`; `count`
still describes the complete pending list. Missing/nonpending UUIDs and full text
whose queue JSON exceeds 8 KiB fail explicitly, never return silently cut text.
`queueRequest` and `queueCursor` must be nonempty strings of at most 256 characters.
Text is never included in queue pages, lists, subscriptions or ordinary gets.
A person acts on one entry with [`session.queue.action`](#sessionqueueaction) (`discard`, `promote` or `deliver`). No push updates are offered.
An older host ignores `include`; absent `queue` means unsupported, not empty.
Hosts predating paging/full-text ignore those options: clients must not infer completeness
without `next`/`truncated`, or treat a preview without `text` as the full message.
The `agent` sub-agent read takes precedence and does not include `queue`.

With `"agent": "<sub-agent id>"` as well, the result is that one entry of the session's
`subagents` in full: the [Subagent](#subagent) with its own `response` (at most 16 KiB, the end
kept, `responseTruncated` set when cut), `reasoning` (at most 4 KiB) and `history` (its latest
50 tool calls, oldest first), within the session budget (oldest tools go first, then
`reasoning`, then `response` to its last 4 KiB). `{ "missing": true }` when the session has
gone or has no sub-agent by that id. Lists never carry these fields. A host before
sub-agents ignores `agent` and returns the session, so a client asks only of a host whose
sessions carry `subagents`.

### `sessions.subscribe`

Request `data`: `{}`. Of a host that offers `sessions.patch`, a client may also ask for
patches, to resume, or both:

```json
{ "patch": true, "since": { "instance": "9a8b7c6d5e4f30211203f4e5d6c7b8a9", "revision": 118 } }
```

A host without `sessions.patch` ignores both. Result: `{ "revision": 118, "count": 3 }`, with
`"resumed": true` when the host resumes ([Resuming](#resuming-without-a-snapshot)). Then the
host sends:

1. **The snapshot:** one `session.upsert` for each of the `count` live sessions (resuming: for
   each that changed), then `sessions.synced` with `{ "revision": …, "discoveryHeld": {…} }`
   (resuming: and `live`). On `sessions.synced` a
   client replaces its list with the sessions it received since subscribing, which drops any
   it had from before that no longer exist, and takes `discoveryHeld` (absent: nothing holds
   discovery) as the host's hold.
2. **Live changes, until the channel closes:**
   * `session.upsert`, with a full `Session` (without `activity.history`), whenever
     anything a client shows changes. Hosts coalesce bursts to at most one upsert per
     session every 250 ms, and the latest state always arrives. A client that asked for
     `patch` gets a `session.patch` instead ([Patches](#patches-sessionpatch)), and never a
     live `session.upsert`.
   * `session.remove`, with `{ "id": "…" }` (to a client that asked for `patch`, with the
     `revision` a patch carries too), when a session ends and is dropped. A session
     a host is ending (`session.stop`) is first upserted with `status: "ending"`, then
     removed once its process has gone.
   * `discovery.changed`, with `{ "discoveryHeld": {…} }` when the host's discovery becomes
     held or what holds it changes, and `{}` when it clears. Sent once per change.

These reads use the host's in-memory live source, also used by its fleet registry
publisher, without Home Assistant reads or a separate roster store. Every `Session`
is scoped to `hello.machine.id`. Discovery has no fixed session-count ceiling;
unreadable processes still hold discovery. Persisted legacy overflow entries retain
their process resume guards, including undated guards; new overflow entries are no longer created.
`owner`, `pr` and `finished` carry explicit evidence:
unknown is not confirmed none or false. Idle does not mean work-finished. Removal bypasses
upsert coalescing and quiet-session holding once discovery drops a row; list/get and new
subscriptions then exclude it. Missing rows are retained while their agent's discovery
is held, but positive ended evidence removes a session immediately, even during a hold.
A discovery hold alone is not evidence that a session ended.

This cut emits `owner`, `pr` and `finished` as `{ "state": "unknown" }` on every
host-bound row; discovering known values or confirmed none/false is out of scope.
It does not complete the all-fields Done-when for
[the host roster issue](https://github.com/danswett/agent-bridge/issues/2642).

A session can change while the snapshot is being sent; its upsert then simply arrives
again. When a channel closes, the client subscribes again on the new channel.

A channel has at most one subscription. Calling `sessions.subscribe` again on the same
channel replaces the existing one: the host answers with a new `{revision, count}`, sends
a complete snapshot ending in `sessions.synced`, then carries on with live changes. It
never runs two subscriptions side by side, so each change arrives once. This is how a
client recovers from a gap. Live upserts sent before the new response are covered by
the snapshot. Until its `sessions.synced` the client's list may be missing changes, so the
PWA sends that machine nothing meanwhile, and the Windows app no answer, reply or stop for
another machine's sessions, as with a new channel's first snapshot (#427).

Which `sessions.synced` ends a snapshot (#427): only one received after the response to the
latest `sessions.subscribe`, with no gap in `seq` since that response. The host stops the old
subscription before it answers, so a `sessions.synced` received before the response is the old
subscription's (its snapshot may still have been under way when the gap was seen), and taking
it would end the new snapshot with only some of its sessions. A gap after the response,
including one that `sessions.synced` itself reveals, means that snapshot can't be whole: the
client subscribes again rather than taking it. Likewise only upserts received after the
response count towards the new snapshot: an earlier subscription's upsert of a session that
ended before the new snapshot was taken would otherwise keep it on the list.

#### Patches (`session.patch`)

**Negotiated handles (#2323).** A client asks for `"handles": true` alongside `"patch": true` only when hello offers `sessions.handles`.
For that subscriber, `sessions.synced` adds `"handles": { "<session id>": 1, ... }`, including unchanged live sessions on a resumed subscribe.
Handles are distinct positive 32-bit integers, valid only on this subscription on this channel; each snapshot replaces the map. A map over the message budget is empty, with handles introduced on first whole patches instead.
A patch then carries `"handle": 1` instead of `id`. A newly discovered session's first whole patch carries both `id` and `handle`,
introducing the binding only after successful application; later patches omit `id`. A known handle must never name another id.
An unknown handle without that whole-session introduction is dropped whole and the client subscribes again in full, as for a wrong `base`.
Invalid or duplicate snapshot handles require a full subscribe. Old clients (including an old worker cache) never ask and keep ids; new clients against an old host never ask. No worker change is needed.

A whole upsert is 1 to 40 KiB, sent again for any change: a sub-agent's status, a new
`updatedAt`. Measured on 2026-11-03 (#597), a session idle for 40 s was upserted three times at
21.7 KB, 16.6 KB of it `subagents` that had not changed. So a client that asked for `patch` gets
each live change as only what changed:

```json
{
  "id": "4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b",
  "base": 41,
  "revision": 131,
  "set": { "status": "idle", "statusSince": "2026-10-28T04:26:13.182Z", "updatedAt": "2026-10-28T04:26:13.182Z", "activity": { "turnCount": 5, "currentTool": null } },
  "subagents": { "set": [{ "id": "agent-1", "status": "ended", "outcome": "done", "endedAt": "2026-10-28T04:26:13.182Z", "shells": 0, "currentTool": null }], "remove": ["agent-2"], "order": ["agent-3", "agent-1"] },
  "append": { "activity": { "response": " The docs build too." } }
}
```

| Field | Notes |
|---|---|
| `id` | The session; may be omitted when a negotiated `handle` names it |
| `handle` | Optional negotiated session handle, scoped and introduced as above |
| `base` | The `seq` of the event on this channel that last gave the client this session: an upsert of the snapshot, or an earlier patch. **Absent: the patch is the whole session**, applied to nothing, and it replaces whatever the client holds of it as an upsert would. A host sends the whole session when it has sent none of it on this subscription, and whenever that is smaller |
| `revision` | Every change the host had made up to this revision has now been sent on this channel ([Resuming](#resuming-without-a-snapshot)). At most the host's `revision`, and lower while another session's change waits out its 250 ms. Absent from a host that cannot say |
| `set` | A JSON merge patch ([RFC 7396](https://www.rfc-editor.org/rfc/rfc7396)) of the session as an upsert carries it: an object merges into the field's object member by member, `null` removes a field, and anything else (a list included) replaces the field whole. Holds `subagents` only whole, or `null` |
| `subagents` | Entries of `subagents`, by `id`, so a change to one does not resend the other nineteen: `remove` drops the ids it names; each entry of `set` merges (RFC 7396) into the entry with its `id`, or is added at the end if there is none; then `order`, when present, is every id in the order the list now has. A list left empty is absent |
| `append` | Text that grew: the shape of `set`, each leaf a string added to the end of the string the field holds. Never inside `subagents` |

A client applies `set`, then `subagents`, then `append`, to the session as it last **received**
it (the JSON, not what it made of it), and then reads the result exactly as it reads an upsert
([Malformed records](#malformed-records)). A patch therefore gives exactly the session that an
upsert of the same moment would. The shared vectors check this for C# and the PWA:
`SessionPatch` in [vectors/sessions.json](vectors/sessions.json) for each rule, and
[vectors/session-patches.json](vectors/session-patches.json) for the recorded Copilot, Claude and
Codex sessions in `tests/fixtures`, patched as a host sends them. C#: `SessionPatches.Diff` and
`Apply` in `src/AgentBridge.Protocol/SessionPatches.cs`; the PWA: `applyPatch` in
`pwa/js/session-patch.js`.

**A patch the client cannot apply** is dropped whole, never applied in part, and the client
subscribes again, as after a gap in `seq`: one whose `base` is not the `seq` it holds that session
from on this channel (it holds the session from another event, holds none, or holds it from an
earlier subscription), a `set` or `append` that is not an object, text appended to a field that is
not text, a `subagents` applied to a list that is not entries with distinct text ids, an entry of
`subagents.set` without one, or an `order` that does not name each entry once. Its list is not whole
again until that subscription's `sessions.synced`, as #427 says above. A client also subscribes
again when it cannot read a patch at all (a strict field below). That `base` names an event, and
not a version of the session, is what lets a client find out: it learns nothing of a session from
a patch whose upsert it dropped as unreadable (Malformed records, rule 4), and applying the next
patch to what it had before would have shown a session the host never had.

A host sends nothing for a change that leaves the session as an upsert carries it unchanged (only
its tool history moved, say). An `append` is used only where the old text is all still there at the
start of the new: a `response` cut to its last 16 KiB has moved, and is `set`. Hosts choose
freely between a patch and a whole session; a client applies either.

**Measured wire cost (#1334, #2171, #2323).** `WireBytesTests` replays 40 s of changes through the real host to a
subscriber that asked for `patch` and `handles`, sent `sessions.focus` and negotiated deflate: one focused
session changing every second and four quiet ones changing every 250 ms. It counts each event as
the `MessageDeflate.Pack` length of its `{ev, seq, data}` envelope plus 42 bytes (16 AEAD tag, 9
channel header, 17 relay data frame). With the 150-byte deflate floor, the result is **10,155
bytes**, all 53 events `session.patch` (none a whole upsert). Lowering only the floor from 512
bytes saves **2,985 bytes** from #1334's 13,140-byte baseline, closing 37.2% of the 8,020-byte gap
to #597's 5,120-byte goal. The goal is **not met**: 5,035 bytes remain. The workload and patch
JSON are unchanged. The test's budget drops from 14,500 to **11,200 bytes** (1,045 bytes, or
10.3%, of margin). Negotiated handles lower the unchanged workload further to **9,606 bytes**
(549 saved, 4,486 above the goal), still 53 patches and no whole upserts. The budget is now
**10,600 bytes**, 994 bytes (10.3%) of margin. #3581's per-reply `responseId` then raised the measured total to 10,983..11,012 bytes, so the budget is now **11,400 bytes**. Snapshot maps and subscribe/focus requests are not counted; 5 KB is not met.

#### Resuming without a snapshot

A reconnect took a whole snapshot, and #427 holds everything a client sends that machine until it
ends. A client that held the list whole on an earlier channel to the same run of the host asks for
only what changed since, with `since`:

| Field | Notes |
|---|---|
| `instance` | The `machine.instance` of the `hello` the list came from |
| `revision` | The latest revision the client's whole list is at: the `revision` of the `sessions.synced` that made it whole, then of each `session.patch` and `session.remove` received after that `sessions.synced` with no gap in `seq` since. A gap stops it moving: what came before the gap still all arrived, so the revision held then is still true |

The host **resumes** when `instance` is this run's and `revision` is no later than its own. It
answers `resumed: true` and a `count` of the sessions that follow: one `session.upsert` for each
live session whose state is not what it was at that revision (one that started since included),
then `sessions.synced` with `live`, the id of every live session, those not sent included:

```json
{ "revision": 131, "live": ["4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b", "b7e1c2d3-0000-4000-8000-000000000001"] }
```

Anything else gets the full snapshot, as without `since`, and no `resumed`: another instance (the
host restarted, and its revisions started again from 0), a revision it has not reached, or a `live`
of more than 32 KiB. A run's revisions only go up, and its sessions are all in memory, so a host
needs no history to resume: a session that changed since has a later revision, and one that ended
is missing from `live`.

**When the list is whole again.** Which `sessions.synced` ends the snapshot is exactly as above
(#427): only one received after the response to the latest `sessions.subscribe`, with no gap in
`seq` since that response. On the one that ends a resumed snapshot, the client's list becomes, for
each id in `live`, the session as upserted since the response, or else as it held it before; a
session it held that is not in `live` has ended and is dropped. Until then the PWA sends that
machine nothing, and the Windows app no answer, reply or stop for its sessions, as for any snapshot.
If an id in `live` is one the client neither holds nor was sent, or `live` cannot be read, the list
can't be whole, and the client subscribes again without `since`.

A client gives `since` only for a list that is whole: never after it dropped a `session.upsert` or a
`session.patch` it could not read, or could not apply a patch, until a full snapshot has made its
list whole again; and only while it has `instance` and a `revision` from this run of the host. The
patches that follow a resumed snapshot are on its upserts, or whole (no `base`): a host remembers
nothing of what it sent on an earlier channel.

### `sessions.focus`

Each live change woke a phone's radio: while a session works, its upsert or patch goes every 250 ms
to 4 s, and with the app open the radio barely rested (#610: the largest battery cost, estimated at
50 to 100 mAh an hour). Most of those were of sessions nobody had open. Of a host that offers
`sessions.focus`, a client says what it shows, and says it again whenever that changes:

```json
{ "visible": true, "open": "4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b", "openQuestion": "toolu_01Hx7", "idleMs": 4200 }
```

| Field | Notes |
|---|---|
| `visible` | Required. Whether the app is on screen now (the page is visible, the window not minimised) |
| `open` | The session it shows, if any. Absent or `null` on the list, or another machine's session |
| `openQuestion` | Optional string: the id of the question the card of the `open` session shows, if it has one on screen. Absent means none, or unknown, and is never read as "every question". Only with `open`. A host holding a question push for that id may treat it as read, and must not treat any other question's as read |
| `idleMs` | Optional integer ≥ 0: milliseconds since the person's last input in the app (pointer, key, touch, wheel), measured when the request is sent. An age, not a time, so the clocks of phone and host need not agree: the host keeps `receivedAt - idleMs`. Absent means unknown, and a host must treat it as **not active**, never as 0 |

A client sends the focus when its page's visibility, open session or `openQuestion` changes (once with `"visible": false` when it goes out of sight), and after every `sessions.subscribe`. While `visible` it also says it again on the first input after a spell without any, and about once a minute while input goes on, so a host's window of recent input stays fresh; never more than once in 2 s on input alone, and nothing periodic while idle or hidden (#1190).

Result: `{}`. A request without `visible`, or with a field of the wrong type, fails as a request, as does one past 20 on a channel in 10 s: a client says it when its page or session changes, not more.
It is for a person's devices: a pinned `service` or `host` peer is neither offered nor allowed it.
What it says holds for the channel, across `sessions.subscribe` on it, until it is said again or
the channel closes; a new channel starts with nothing said, and a client says it again after
subscribing (it may send both at once). Until a channel has said anything, nothing below applies
and every live change goes at once, as without the capability.

**How a host reads `openQuestion` and `idleMs` (#1190).** `idleMs` is a whole number of
milliseconds; the host takes 0 to 86,400,000 (a day), and reads any other whole number, negative or
larger, as unknown. One that is not a whole number (`1.5`) fails the whole request, as any
field of the wrong type does, and nothing of it is kept: `sessions.focus needs visible, open and
openQuestion only as strings, and idleMs only as a whole number`. `openQuestion` without `open` is
ignored. The host uses the two only to hold back pushes from a person using one of their devices
([While the person uses a device](#while-the-person-uses-a-device-1190)); what it says about the
channel's live changes is as above. On the local pipe, a process inside an agent session is refused
`sessions.focus` ([local-pipe.md](local-pipe.md#who-may-manage-the-host)), so it cannot hold back
the person's pushes; over the relay only the person's paired devices reach it.

**The open session at once, the rest together.** A live `session.upsert` or `session.patch` of the
`open` session, while `visible`, goes at once. Of every other session (all of them while not
`visible`), the first live change after a quiet spell goes at once too; the ones that follow within
12 s of it wait for the end of those 12 s and go together, only each session's latest state, and
the next 12 s start then. A session that becomes `open` has its waiting change sent at once. A change a person must see is never held, open or not, visible or not: compared with what the channel was last sent of that session, a `question` that appeared, went or changed (its `id`, what it asks, its `decision` choices, `answerAtMachine`), a `status` entering `waiting` or `ending`, or a new `waitingOn`; and the first change of a session not yet sent on this subscription (a resumed snapshot leaves out what the client already holds, a pending question included). It goes at once and replaces anything held of the session (#697).
`session.remove`, `discovery.changed` and the snapshot are never held; a removal drops the change
held for that session. So a client is told of every session at most every 12 s, and of the one it
shows as before.

**Patches and resuming still hold.** A held change is only the latest state, sent as any other:
a patch's `base` is the event that last gave the client that session, as always. While a change is
held, no `session.patch` or `session.remove` says a `revision` past it, so a client that resumes
from the revision it holds is still sent that session ([Resuming](#resuming-without-a-snapshot));
the last held change to go says the revision of everything read since.

**Notifications.** A device with a subscription on a channel that last said `"visible": true` is
on screen and sees a turn finish: it is not sent `finished` for it ([Notifications](#notifications)).

A client that hides should still close its subscription after a while, and rely on notifications
(#610); `"visible": false` covers the time before that.

### Discovery held

```json
"discoveryHeld": { "reason": "an unrecognised copilot process (pid 4120)", "agents": ["copilot"] }
```

A host finds sessions by looking at the agents' processes, lock files and registrations. When
a pass cannot account for everything it looked at, a session missing from it may be one it
could not see rather than one that ended, so the host **holds** whatever it would decide from
an absence, and never reads the failed look as "every session ended" (design §6.3 invariant 6;
agent-ha-bridge's "session discovery uncertain … absence-based work is held"). While an agent
in `agents` is held:

* its sessions are not removed merely for being missing, and those the host has go on
  updating; positive ended evidence removes a session immediately, even during a hold;
* none of them is offered for resume, a resume is `busy`, and no worktree is reclaimed
  ([v1-launch.md](v1-launch.md#while-discovery-is-held));
* the Home Assistant connector retires no session's entities, of any agent
  ([ha-connector.md](../ha-connector.md#lifecycle)).

Host-bound roster membership is memory-only: each row requires fresh live discovery,
never disk membership to fill in an incomplete pass. `sessions-listed.json` keeps only
resume guards: a previously known unreadable runtime (dated, or one the 250 limit omitted)
holds its agent across passes and restarts, without supplying a row. A positively exited or replaced
process releases that guard. Native discovery supersedes an ended registration only with a
process born after its last update, the row staying listed until the successor replaces it.
If either timestamp is unavailable, the native candidate is not admitted and its agent is
held: removing the ended row must not allow a duplicate resume. The hold lasts until fresh
evidence proves the successor, the registration changes, or the candidate process exits.
Registration session ids are compared ordinally, including across registration roots;
case-distinct ids remain distinct.

Sessions of the other agents are removed and resumed as usual. `reason` says what holds it, in
words for a person, at most 512 bytes; a client shows it as it is ("discovery held: …", as the
Home Assistant status line did).

Native Copilot or VS Code shim startup launched by this host is accounted for, not
a discovery hold (#118):
the launch service publishes its actual root PID and exact creation time before any
await, under the same lock its discovery callback reads after observing processes.
Until registration or the existing follow deadline (including its folder-trust
extension), that root generation and its single proved VS Code shim/real-CLI child
are accounted for. The existing shim-child rule still requires matching arguments,
known creation times and a parent no newer than its child; ambiguous children are
not startup-accounted. A missing record, unknown creation time, reused PID, exited
or closed launch, or expired follow receives no exemption. This creates no session,
does not exempt unrelated descendants or in-place CLI restarts, and does not change
worktree usage/reclaim protection. Other incomplete-discovery reasons still hold.

An agent is held when:

| | `reason` says |
|---|---|
| Its processes could not be listed at all | `the copilot processes could not be listed` |
| The runtime (`node`, `bun`) a live session ran in could not be read this time, by pid and start time; or a Copilot lock or a registration names a runtime that could not be read and was written by it, not by an earlier process with its pid | `a copilot process that could not be read (pid 4120)` |
| An agent process no session or registration accounts for, for its first 2 minutes. A registration accounts only for the process that wrote it, not a later one given its pid. A session registers within seconds, so one still unaccounted for after that is not a session: the host carries on without it and logs that once. One whose start time cannot be read is never carried on without, since a new session given its pid could not be told from it. A process that only starts the agent's own executable and waits on it is counted as that executable, not as one more, while the executable runs: npm's node loader (`npm-loader.js`, `codex.js`), and VS Code's copilot shim (which Agency runs), known by its program's folder, `copilot-shim\copilot.exe`, when its child is the real CLI, given the same arguments, and the shim started no later than that child. A real CLI that starts another is never taken for a launcher. The one exception is a CLI restarted in place (`/restart`, #7432, #919), counted as one session with its child: a real CLI with exactly one Copilot child, both start times known and the parent's no later, when both name the same `--session-id`, or, when the parent names none, both name the same `--log-dir` (ids that differ under one log folder stay two sessions). The child keeps the old process's environment (#800), so a changed variable needs a fresh launch. Scout's embedded `copilot --headless`, Codex's `app-server`, a host's Claude usage probe, and the `claude auth status` this host started before one ([v1-usage.md](v1-usage.md)) are nobody's session and never hold, except that on macOS discovery cannot tell the host started that `auth status`, so there it holds as any unaccounted process does. Nor does an invocation that cannot open a session (#3933): the program, or a runtime and its script, with exactly one argument that only prints information or runs a management command. Claude: `--version`, `-v`, `--help`, `-h`, `update`, `doctor`, `install`. Copilot: `--version`, `--help`, `login`. Codex: `--version`, `-V`, `--help`, `-h`, `login`. Anything else, a prompt, print mode, `exec`, a resume, a model, a second argument, a word after an option, another case, or a command line that cannot be read, is not exempt by this rule and holds as before: an unfamiliar shape fails open to a hold, never to a missed session. Nor, on the conditions that follow, does a process shaped like Claude Code's search (#3933): Claude Code 2.1.330 runs ripgrep by starting its own executable again as `rg`, which is listed as one more Claude process. It holds nothing only if all of these are true: its image is `claude` (outside Windows a process named `claude.exe` is also listed, and is not exempt); its program (the first argument) is exactly `rg` and the next argument exactly `--no-config` (what follows is not read); its direct parent is any process listed for Claude (one with the `claude` image, or outside Windows `claude.exe`, or a `node` or `bun` one whose command line names `@anthropic-ai/claude-code` or has an argument ending in `/claude` or `/claude.js`) whose command line was read and does not itself have this shape; and both start times are known, the parent's no later. The parent need not be genuine Claude Code, a session or accounted for, and image and arguments are whatever the process's creator chose, so none of this proves a search. A process of this shape that fails any condition holds as any unaccounted process does. This rule does not exempt a search whose direct parent is a shell, nor one of another shape, as a later Claude Code may run (no version is checked). On macOS discovery cannot read a process's parent (the host reads parents there only for other checks), so this exemption never applies there; the shape has been seen only on Windows. Worktree reclaim still counts a search. Not held for, inside the trust boundary: a process of the same user given this image, these arguments and such a parent. A search that exits before its command line is read can still hold for about one pass. This is not a general rule that Claude-shaped processes are fine: any proposal to widen it goes to the Chief. One such widening (#9142, the Chief's ruling): Claude Code 2.x also runs its own executable as `rg --ant-search-server`, so a process with the `claude` image whose command line was read and whose direct parent is a listed Claude session's own process, both start times known and the parent's no later, is that session's helper and holds nothing, whatever its arguments, unless it is a session itself. Only a direct child: a helper's own child is judged by the rules above | `an unrecognised copilot process (pid 4120)` |
| A registration (Claude, Codex) that cannot be read (its details included), is a link, is not named for its own session, names no process, or changed while it was read | `a claude registration changed while it was read` |
| An unended Codex registration that names no process (its hooks fired before they could tell which Codex was theirs) holds for 2 minutes after its `Updated` (the file's write time when it has none) and while the Codex processes cannot be listed. Exception (#3644, Codex 0.172, whose hooks name no process at all): one that is the session of a Codex this host launched and still follows is that session, bound to the launch's process, and holds nothing. The host lists Codex processes by image: `codex`, a vendored `codex-<arch>-<vendor>-<os>-<abi>` binary (never Codex's helper programs), and the node and bun runtimes; a launch whose image it did not list was never bound. While a launch stays unbound the host logs once per launch and reason the first condition it fails (not listed, start times apart, accounted for, no terminal, folder differs with both folders, another Codex that could have written it, or more than one fit). The launch's process must be listed with the start time the launch recorded (2 seconds of slack), be no server, and be named by no other registration; the registration must have been written no earlier than one second before that start, and name the folder the launch was asked to run in (compared without separators, a trailing separator or the extended-length prefix, and without case on Windows); no other launch fits the registration, nor other registration the launch; and no other running Codex could have written it (HoldForPidless's test: nothing accounts for it, it is interactive or unread, and it started no later than a second after the write), or none is bound. The binding runs after the thread locks, so a session they already list, with its true process, is never pointed at a launch, and a terminal they account for is not a rival writer. The binding is kept while that process (pid and start time) runs, since the launch stops being followed once it has confirmed and the hook goes on writing the file with no process, and is taken again at a host restart from what the host listed when it last ran (the process must still run with that start time); the session carries the registration, so its status and approvals show. Trust model: nothing authenticates the registration except its folder, its write time and uniqueness, and processes of the same user are inside the trust boundary; two fits bind nothing, which is a denial of the card, never a hijack. Availability: while any other interactive Codex that started no later than a second after the write runs on the machine and nothing accounts for it (the thread locks do not see Codex 0.172 terminals until their helper holders are counted), the launched Codex stays unlisted: it fails safe, never wrong, and appears, within the launch's follow window (10 minutes, 30 with a trust question), once the others exit or are accounted for; past it the launch stays unlisted. The restart re-take refuses a server, a process whose command line cannot be read and one whose start time cannot be read; a state file of the same user can still name another running interactive Codex (the trust boundary of a pid-named registration). Otherwise, past that, it holds only while a Codex process nothing accounts for could be its session and have written it, and for at most an hour after its `Updated`. Such a process is an interactive one by its subcommand (none, a prompt, `resume` or `fork`; a server's name as a prompt or an option's value does not count, nor does a node or bun preload named codex; under npx or bunx the first argument named codex or naming `@openai/codex` at any version is Codex, as is the command in npx's `-c`), or one whose command line could not be read, never a server (`app-server`, `mcp-server`) or `exec` run; it is no launcher (npx, bunx, `pnpm dlx`, a version manager's shim: a `codex` whose own folder is `shims`, or Volta's `bin`; not a Codex that started another through its shell tool) of an interactive Codex executable it started, which is the session if any is and is counted itself (what started what is read up the executable's ancestry only as far as each process started no later than the one below it, so a reused parent pid ends it, and a process whose start time cannot be read launched nothing); and it started no later than one second after the registration's `Updated` (the slack the host allows elsewhere for start times the OS rounds; a wall clock stepped back by more than that between the Codex starting and its hook firing can let the grace end while it still waits), or its start time cannot be read. The reason then names that process, and the host logs once that it holds for it. Past both, no running Codex is taken for its session (one that exited before its `SessionEnd` left it behind): the host carries on without it and logs that once, naming why each running Codex was excluded (accounted for, a launcher, started after the write, not interactive). A session left waiting on its hooks-trust question for more than the hour is carried on without too. A Claude registration that names no process holds as above | `a codex registration names no process`, or past the grace `a codex registration names no process (codex pid 960 could have written it)` |
| Claude Code's own `sessions/<pid>.json` for a running Claude process (of its generation) that cannot be read whole, unless that process is a host's usage probe known by its exact options, which is set aside before its file is read. One that says the run is not interactive (SDK, print mode), or whose process is a host's usage probe (which Claude Code 2.1.316 records as interactive), accounts for its process as nobody's session | `a claude session file could not be read (pid 4120)` |
| A session discovery found running whose transcript could not be read when it was first found, until it can | `a claude session that could not be read` |
| A session, registration or Codex thread-lock folder that is there but cannot be read or listed, or is a link (a thread lock only while a Codex terminal runs). Only the OS saying a folder is not there is absence | `copilot's session folders could not be listed` |

An agent's own search helper can make the host hold, and so refuse sends: Claude Code 2.1.330's search, listed as one more Claude nothing accounted for, held Claude discovery while it ran (up to the 2-minute grace), and a send by node id to a Claude session was then refused `sessionResolutionIncomplete` ([agent-lite.md](agent-lite.md)). By inference, not yet measured, the busier a machine's agents are, the more they search and the more such refusals there are. A search that meets every condition above no longer holds; that rule exempts no other.

The next complete pass clears the hold with no restart, and removes what has really gone. A hold is said as soon as it begins, and said to clear (or to let an agent go) only once the sessions that pass found are listed, so a client never sees a session neither listed nor held; a pass that does both names the new agent at once and keeps the old one until then. An
agent that is not installed (no registration folder, and for Claude no `sessions` folder) is never held.

### `session.answer`

Answers a session's pending question. Request `data`:

```json
{
  "id": "<session id>",
  "question": "<question id>",
  "request": "6f1c2a9e-4b7d-4f0a-9b8e-2d1c3e4f5a6b",
  "fields": { "answer": "s6" }
}
```

| Field | Notes |
|---|---|
| `id` | The session |
| `question` | The `question.id` the client was shown. The host answers only that question: if the session is no longer asking it, nothing is typed |
| `request` | A fresh UUID per answer the person gives. A host remembers the outcome of each request, **whatever it was** (`stale`, `busy` and `refused` included), for 15 minutes, across host restarts, and returns it again for a repeat, typing nothing more. A repeat that arrives while the first copy is still being delivered waits for it and gets the same outcome, never `busy`. A client resending after a lost response or a reconnect therefore never answers twice. After `busy` or `refused`, a client that tries again uses a new `request` |
| `fields` | One value per field, by `name` (below). Omit a field to leave it unanswered; `required` fields must be present |
| `text` | Instead of `fields`, for a question with no fields: the free-text answer |
| `progress` | Optional, `true` from a client that saw `sessions.progress`: it hears the answer's progress before its result ([Progress](#progress)). Absent, nothing changes |
| `confirm` | With `{ "decision": "approve" }` on a question with `escaped`, and nowhere else: the command the person's device signed when they pressed the confirmation ([Escaped approvals](#escaped-approvals)) |
| `inputShown` | With `{ "decision": "approve" }` on a question with `input`: the lower-case hex SHA-256 of the UTF-8 bytes of `input` exactly as the host sent it (the JSON string decoded, with no Unicode normalisation, trimming or line-ending change). Approve on such a question without it (every client before this) is refused with `refused` and the reason "…which this app does not show: deny it, update the app, or answer at the machine", which the client shows on the question; with another digest, including upper-case hex, it is refused as changed, checked again before any key. Deny needs none, and so does a question without `input` (none was produced, or a restart lost it), whatever `inputShown` says. No client sends it yet: the App, PWA and CLI take it up in P9a. A client computes it as `QuestionInputs.Shown` does, which is tested against these vectors: `git push --force origin main` → `d20c97f7d0825f2f93cb4052cd7e62799a2f731d5cecc35b5e6e21910362d940`; `rm -rf ./café` with U+00E9 → `d965088457130f3543b16c2c4b5558399499ba6a1577ae4ca5d30afd0919d567`; the same with `e` + U+0301 → `cb8e8990ed5fd80898c0d79a0cf1c62d132dc1d61e1348cb8141f8711d0cc21d` |
| `attachments` | Optional, only to a host offering `sessions.answer.attach`: files the person sent with this answer, as a reply's `attachments` ([Attachments](#attachments)), at most 10. See [Files with an answer](#files-with-an-answer) |
| `whole` | Optional: the `digest` from [`session.question`](#sessionquestion) for a question listed `truncated`. When it matches the question as the agent asked it, the host checks the answer against that whole question instead of refusing it as truncated |

A field's value, by type:

| `type` | Value |
|---|---|
| `choice` | One option's `value`, or `{ "other": "<text>" }` when `allowOther` |
| `multi` | An array of option values, which may also hold one `{ "other": "<text>" }` when `allowOther` |
| `boolean` | `true` or `false` |
| `text` | A string |
| `number` | A number |

Free text, in `text` or `other`, is at most 16 KiB of UTF-8 (`Limits.AnswerText`, the same as a reply's); the whole request is at most
17 KiB (`Limits.AnswerRequest`: that text plus `Limits.AnswerEnvelope`, 1 KiB, for the ids and flags around it). A host from before this (4 KiB) refuses a longer answer as "longer than 4 KiB" and never truncates it. A host collapses control characters and line breaks to spaces before typing.
Free text of nothing but what shows as nothing (white space, control and format characters,
default-ignorables such as U+3164, marks with no base; see `session.reply`) is empty, and
`refused` as such.
A field's `constraints` (below) are checked too: a value outside them is `refused`, with why.
An empty or blank value for a `required` `text` field is `refused` as needing an answer: `""`,
or text that is empty once its control characters (Cc) are made spaces, as a host types them,
and JavaScript's `trim()` is applied (so `"   "`, `"\u0085"` and `"\u001b "` alike). Typing
nothing records no answer, and blank text might be recorded trimmed to nothing.
An empty array for a `required` `multi` is `refused` as needing an answer: a required multi-select needs at least one
choice, for every agent (owner decision, Nov 23). An optional `multi` may be empty, where its `minItems` allows it.
`Answers.Check` in C# is the validation every host applies before typing anything.

#### Files with an answer

A host offering `sessions.answer.attach` takes `attachments` on a written answer, uploaded first as a reply's are. It checks the
answer as above, then claims and stages the files exactly as a reply's, and appends one line per file, in order, after the
person's words: a line break, then `Attached: <path>`, the staged file's full path. That text is what the host types, so the
answer is checked again with the lines in it. Line breaks are typed as spaces, so in a one-line box the lines follow the words
on one line. The words go in the question's one free-text place: `text` for a question with no fields, or the value of the
form's only `text` field, a string when given. Words may be left out: files alone are named by their lines. Any other question (an approval, a form with no `text` field or
with more than one) is `refused` with "files go only with a written answer, and this question has no one box to write in;
send them with a reply", and its files stay held for a reply. A file another device sent, or one already sent, is `refused`
as for a reply. Files are used up only by a `delivered`, `unconfirmed` or `queued` answer; any other outcome leaves them for another
try. A repeat under the same `request` from the same device, for the same session, question and files types the same text and
claims nothing again, waiting for the first when it is still going; anything else under that `request` is `refused`. An answer
naming `whole` has its files checked against the whole question that digest names. A host from before this ignores `attachments` and types the answer without the files, so a client sends them
only to a host that offers `sessions.answer.attach`, and a host without an attachment store refuses an answer that has them.

Result: `{ "outcome": "<outcome>", "reason": "<text>", "stage": "<stage>", "code": "<code>" }`,
with `reason` present for anything but `delivered`, `stage` only on `unconfirmed` (below),
`code` only on a `refused` whose reason is one of the [answer reasons](#answer-reasons), or on a
`stale` from a part-answered form the host reset (`formReset`), and
`timings` for a request that asked for progress ([Progress](#progress)):

| `outcome` | Meaning | Typed? |
|---|---|---|
| `delivered` | The host typed the answer and the agent's transcript recorded it | Yes |
| `unconfirmed` | The host typed it, or may have done so before stopping, but could not confirm the agent recorded it. It never retries on its own; the client says to check the conversation | Yes or unknown |
| `stale` | The session is no longer asking that question: answered at the machine or by another device, or gone | No |
| `busy` | Another answer or a reply to this session is being delivered | No |
| `refused` | The host will not type it: an invalid answer, a question the client should not answer remotely (`truncated`, unless the answer's `whole` matches the whole question from [`session.question`](#sessionquestion), or `answerAtMachine`), a prompt the host has already typed an answer into once, an elevated or otherwise unreachable session, an agent or platform without delivery, or agent-ha-bridge active for this user | No |

A client treats an outcome it doesn't know as `unconfirmed`, never as `delivered`. A question
still visible after its prompt was claimed is listed `answerAtMachine`, not answerable remotely.

An `unconfirmed` answer also carries `stage`, how far it is known to have got
([#467](https://github.com/danswett/agent-bridge/issues/467)):

| `stage` | Meaning |
|---|---|
| `typed` | The keys were typed into the prompt, or may have been before the host stopped, and the session has recorded nothing for that question since. It may not have been submitted: Copilot's form once took an answer's last Enter as a new line in its text field |
| `recorded` | The session recorded an answer to that very question, but not the one typed (or the call ended in an error) |

### `session.question`

Fetches the whole of a pending question that a host listed `truncated` only because it cut the
session to fit its budget ([#1010](https://github.com/danswett/agent-bridge/issues/1010)), so the
person can answer it from their device instead of at the machine. Offered as the capability
`sessions.question`, alongside `sessions.answer`; a client sends it only when the host advertises
it (an older host answers an unknown op with `ok: false` and keeps the connection). It is a
person's read, like `session.history`: a local agent caller and the HA connector are refused.

Request `data`: `{ "id": "<session id>", "question": "<question id>" }` (ids at most 64 and 256
bytes; anything else is malformed). Result, one of:

| Result | Meaning |
|---|---|
| `{ "question": {...}, "digest": "<hex>" }` | The whole question, never `truncated`, and the SHA-256 of its JSON without `answerAtMachine`. Send `digest` as `whole` with the answer. A reader that isn't the person gets a question that has an `input` without it, and then no `digest`: the answer is checked against the question with its `input`, so no digest of the stripped one could match |
| `{ "outcome": "not-asking" }` | The session is gone or no longer asking that question |
| `{ "outcome": "cut" }` | The agent's own question is too large to send whole; it stays answerable only at the machine |
| `{ "outcome": "too-large", "bytes": n, "maxBytes": m }` | The whole question is `n` bytes, over the `m` a response can carry. Never cut silently |

### Answer reasons

Some reasons a client says in fixed words of its own, the same in every client: on a field, as
`otherUnavailable`, and on a refusal, as its `code` beside a `reason` that is the same
sentence (so a client that knows neither still says why). `formReset` is said only on a
`stale` answer, beside a `reason` that is the host's own account of it, never on a field. A
client that doesn't know a code reads it as absent: no disabled Other, and the `reason` as usual.

| Code | Sentence | A client shows |
|---|---|---|
| `otherNotSendable` | "Your own answer can't be sent from here yet. Pick an option, or answer at the machine." | On a field: Other, its label unchanged, disabled, and the sentence as one muted line under the choices and as their accessible description. On a refusal: "Not sent · " and the sentence |
| `formReset` | "The session moved on from this question. Your answer was not delivered." | On a `stale` answer only: the host had left the form part answered, cancelled it (one Esc), and the session asked something else or nothing again, so none of the answer reached the agent ([#1123](https://github.com/danswett/agent-bridge/issues/1123)). "Not sent: " and the sentence, never "answered elsewhere" |
| `inputNotShown` | "this approval carries the call it lets run, which this app does not show: deny it, update the app, or answer at the machine" | On a `refused` Approve of a question with `input` sent without `inputShown`. Until a client knows it, the refusal as any other, its `reason` on the question |
| `inputChanged` | "the call this approval lets run reads differently now from what was shown; read it again" | On a `refused` Approve whose `inputShown` does not name the question's `input` as it now stands. Until a client knows it, the refusal as any other, its `reason` on the question |

`otherNotSendable` is a **temporary exception to #876** ("offer Other exactly when the CLI
does"), decided by Product for #510: Copilot CLI 1.0.105 offers Other on a lone option list,
but the host cannot yet prove that its pinned input box is empty. The read-only preparation
in [#908](https://github.com/danswett/agent-bridge/issues/908) does not remove this exception
or enable typing ([host answers](../host-answers.md)).

Accepted by the session is `delivered`, never a stage. A stage a client does not know reads as
`typed`; an older host sends none. In the same host run, and after a restart while the host
still keeps the answer's words ([host answers](../host-answers.md), step 6: at most a day), a
repeat of a request whose outcome was `unconfirmed`
reads the session's record of that same question again, typing nothing: an answer recorded
since (submitted at the machine, or recorded late) comes back `delivered`, and from then on
stays so, and one recorded differently comes back `recorded`. It never answers a newer
question. A client may therefore send the same request again after a reconnect, within the
15 minutes the host remembers it, to learn what came of a `typed` answer.

Typing into a live session is a single writer's job, and the host serializes it: one
answer or reply per session at a time (`busy` otherwise), checked against the transcript
immediately before typing and confirmed by identity, never by clock, after.

**One attempt per prompt.** Once a host has typed any key into a prompt, it never types
into that prompt again, whatever the request and across restarts: nobody can say what a
half-typed prompt holds, and a second answer would land on top of the first. Only an
attempt that typed nothing (the session's console could not be reached) leaves the prompt
answerable. A host records the attempt and request before the first key, and refuses when it cannot.
If it restarts with a claim but no recorded outcome, a resend within 15 minutes by the request's
own sender is `unconfirmed`, not `refused`; the question is listed `answerAtMachine`. A planned host stop excludes new
deliveries and waits up to 15 seconds for typing and confirmation; on timeout the host stays
running rather than leaving a worker to type after it exits.

The same answer sent again for such a prompt under a different request UUID by the **same
sender** (a phone that was reloaded keeps its UUIDs in memory only) is that request sent
again, not a second attempt: while the host still keeps the first answer (as long as the
prompt's claim, across restarts), it gets the
first outcome and nothing is typed. An `unconfirmed` one is read again from the session as
above, however long after, so it becomes `delivered` once the session has recorded it; while
nothing is recorded it stays `unconfirmed`, with a reason that says only that nothing was
typed again because the request repeats an answer already typed once; that holds for every
repeat of an unconfirmed answer, under its own UUID or another, and whatever its stage (which
still says how far the first got). A request UUID belongs to the sender, session and question it
was first admitted for: replayed by another sender, or under another question, it is a request
of its own, and nothing of the first's outcome or progress is given. Only a *different* answer, or the same words from **another sender**,
is `refused` for a prompt already typed into, and the two are refused alike, so that no
sender can learn what a first answer said by guessing it. A sender is the channel's peer (a
device); the host has no person-level identity, so a second device of the same person gets the
plain refusal. A host keeps the first answer's sender, hash and outcome with its record of
attempts, so all of this holds across a restart as before it: a known request UUID replayed
after a restart by another sender, or under another session or question, gets exactly what an
unknown UUID with the same answer would (the plain refusal, or `stale`), never the first's
outcome. While an answer is `unconfirmed` the host keeps its words, privately, to read the
session again; when it cannot keep them safely (it already keeps as many as it may, or its
private folder could be read by others) it refuses the answer before typing anything, with the
reason "the machine can't keep this answer safely until it's confirmed, so nothing was typed;
answer at the machine" (no `code`; a client shows the reason as it shows any refusal's).

What a host answers, by agent. agent-ha-bridge is the baseline; answering Copilot
permission prompts goes beyond it, at the user's request:

| Agent | Prompt | `kind` | Answered | `delivered` when |
|---|---|---|---|---|
| Copilot CLI | `ask_user`: free text, or a form of `choice`, `multi`, `boolean`, `text` and `number` fields | `form` | Yes, for a form the host can read on screen; free text, and a form it cannot, is `answerAtMachine` ([host answers](../host-answers.md)). Not with Other words for now: a lone list has `otherUnavailable` (`otherNotSendable`, a temporary exception to #876), since the host cannot yet prove its pinned box empty | Its `human_response.recorded` (or, for free text, its completion) holds the answer typed |
| Copilot CLI | Permission request for a shell command, path access, a file edit or read, a URL, an MCP tool or a custom tool | `approval` | Yes, with `sessions.approve`: approve once or deny, nothing that grants more | Its `permission.completed` for that request records `approved` (approve), or `denied-interactively-by-user` with no message or `cancelled` followed by the session's abort of the turn (deny) |
| Copilot CLI | Any other permission request (hooks, memory, workflows, extensions), a request to run outside the sandbox, one whose details cannot be read, or any on a host with `permissions.remoteApproval` off | `approval` | No: `answerAtMachine` | |
| Claude Code | `AskUserQuestion`: one to four questions, each a `choice` or a `multi` of its options | `form` | Yes. Free text in one question asked by itself, or in each question of a form whose questions all have a header, a `choice` or a `multi` (beside its ticks, without a comma; #42), whose field has `allowOther` (up to 64 one-cell characters; #7947); a form with a question without a header has none, and a `multi` needs at least one option | The `tool_result` for its `tool_use` id records every question's answer as typed |
| Claude Code | Permission prompt (from agent-ha-bridge's hook) | `approval` | No: `answerAtMachine` | |
| Codex | Approval recorded by its `PermissionRequest` hook (agent-ha-bridge's, or this host's intake) | `approval`: `Allow **<tool>**?` and the whole command in a fence longer than any run of backticks inside it. One whose marker holds only the hook's 300-character preview, or whose command is past 16,384 characters, is `truncated` (#209). Its `id` is `<DecisionId>#<digest>`: the marker's generation and 16 lowercase hex digits of a digest of what is shown (tool, whole command, whether it was cut, the hook's preview line, the message, and whether it is `truncated` or answered at the machine), so a generation Codex lists again with another command is another question (#958) | Yes, unless `truncated`; the host rebuilds the question from the marker as it reads immediately before typing and types nothing unless its id is still the one answered | Never: Codex records nothing that says how an approval was answered, so a typed one is `unconfirmed` |
| Codex | Approval seen only in the rollout, or one agent-ha-bridge already typed into | `approval` | No: `answerAtMachine` | |
| Codex | `request_user_input` (its blocking question, offered in Plan mode): one `choice` field per question, named by the question's `id` | `form` | No: `answerAtMachine` for now (#7947). Listed so the session shows as waiting on a person. Its non-blocking `request_user_input_async` is not a prompt and lists nothing: the person answers with an ordinary reply | |

#### Copilot permission prompts

A Copilot permission prompt's `message` carries in full what it would allow: the command,
the path or paths, the file and its diff (or, without one, its whole new contents; an edit
showing neither is `answerAtMachine`), the URL, or the tool with its arguments, and the
intention Copilot gave. One too large to send whole is `truncated`, and refused like any
truncated question (but see [`session.question`](#sessionquestion)). The intention, and an MCP tool's title or a custom tool's description, are
the agent's own words, sent as literal text (#212): every character that would start Markdown
(code, emphasis, a link, an image or an address made a link, raw HTML, an entity, a table, a
heading, quote, list or rule at a line's start) is backslash-escaped and a line's leading
whitespace dropped, so they render as the words they are and can never open a fence that the
command's own fence would then close. What is approved is always in fenced code after them, the
fence longer than any run of backticks inside it; a custom tool with no arguments has its
description, all it shows of what runs, in that block as written instead (shared vectors:
`tests/fixtures/approvals/literal-intentions.json`). Its `id` is `<requestId>#<digest>`: Copilot's request id and a hash of
the message as built from Copilot's own words, before anything in it is escaped for display.
An answer is bound to both, so the host refuses (`stale`) if that request is
no longer waiting or now reads differently from what the client was shown.

What a person reads must be what runs (#220). In the `message`, every character that is not
drawn where it runs is a visible escape (`\u202E`, or `\u{E0041}` past the first plane): format
characters such as bidi controls and zero-width spaces and joiners, controls other than newline
and tab, private-use and unassigned code points, unpaired surrogates, U+2028 and U+2029, and
every default-ignorable code point; so is every right-to-left letter (`\u05D0`), which reorders
what is drawn around it without any control. Approve is still offered for such a prompt, as the
owner's "escape and allow" rule has it (#253, decision 3), now only through the escaped-command
confirmation ([Escaped approvals](#escaped-approvals), #803), and not while other permission
requests wait, when the listed one is `answerAtMachine` (below, #690). The digest stays over the original text
(and over a tool's name as written, where it held such a character or right-to-left letters, and
over whether the prompt is held at the machine for a reason the request itself gives: a kind no
host drives, details that cannot be read, or a request to run outside the sandbox). It is not over
`answerAtMachine` set for any other reason, `permissions.remoteApproval` off or another request
waiting that it cannot be told from (#690), which can clear under the same `id`. So a prompt holding a real U+202E and
one holding the six characters `\u202E` never share an id. An ordinary prompt's digest is a hash of
`<kind>\n<message>`; one with more to it, or with a NUL in its message, is hashed in a
length-prefixed form starting with a NUL, so no message can spell another prompt's identity (a
custom tool described as `run\n\0at-machine` is not one described as `run` run outside the
sandbox). A message over the size limit is escaped only as far as it is sent, and is `truncated`.
A tool's arguments, written as JSON, give a carriage return, a backspace and a form feed as
`\u000D`, `\u0008` and `\u000C`, never JSON's `\r`, `\b` and `\f`, so a client reads them as the
characters they are; and a client reads a pair of surrogate escapes (`\uD83D\uDE00`, as JSON writes
a character past the first plane) as the one character it is, an emoji not hidden, a tag still
hidden. These rules hold for every agent's
`approval`, and a client escapes an older host's approval that still carries such a character.
Every card draws an approval as its source: the PWA's and the Windows app's exactly as written
(#429, #323), Home Assistant's in one code block nothing in it can close
([ha-connector.md](../ha-connector.md)). Home Assistant's and the app's cards still answer in the
terminal one with a character reference such as `&#x202E;` that a Markdown renderer would decode
to such a character (with or without a semicolon, with any number of leading zeros, or an HTML5
name such as `&ZeroWidthSpace;`, or `&nbsp;` and the other spaces' names since #546 hid them). The
Needs you lane
never offers one inline, its escapes included, and a card says what its escapes stand for
("Contains hidden characters", "Contains right-to-left text") above it. Those two cards also hold
at the machine an approval Markdown would not draw as written (the agent's own words closing the
command's fence, a link, an image or HTML, text after a block, or a line in a block shaped as a
fence; `ApprovalShape`), and both say a `truncated` approval is cut before they judge its shape,
since one cut usually ends inside its block. These rules cover characters only, not Markdown:
whether an approval's prose can be drawn as Markdown (a link or image hiding what runs) is #212
for Copilot's intention, and #209 for a Codex approval's command, which a host now sends whole in a
fence longer than any run of backticks inside it. An older host sent it as Markdown prose
(`Needs approval: <command>`), the hook's 300-character preview cut to 297 characters and `...`
with nothing marking it `truncated`, so every client answers a Codex approval not in the new form
(`ApprovalShape.IsFencedCommand`) at the machine: the PWA draws it exactly as written, and the app
and Home Assistant cards show it as its source.

The answer is `{ "decision": "approve" }` or `{ "decision": "deny" }`, nothing else.
Approve is the prompt's plain "Yes", once: no option that grants more ("don't ask again",
"remember this path", "approve for the session", read-only directory access) can ever be
chosen remotely. Deny is the prompt's "No" with no message to Copilot, taken by Escape as at
the machine, which also **stops Copilot's turn**: the command does not run, and Copilot does
not go on to try something else unattended. The session is then idle, and a reply can tell
it what to do instead. A deny takes no text, so nothing can be typed into the prompt's
message box.

Copilot can have several permission requests waiting at once, one for each of a batch of
parallel tool calls, and draws one of them at a time. The host lists the earliest still
waiting, with `waiting` saying how many there are, and the next as a new question once it is
answered. Immediately before typing, the host checks the transcript (that request still
waiting and reading as shown, and no `ask_user` waiting beside it), then reads the session's
screen and finds the option by its label, never by its position, under rows showing what the
prompt is for, and checks the transcript again. While others wait, the screen, not the order
asked, says which request is shown, identified positively as Copilot CLI 1.0.105 draws it:
no waiting request holds a line-drawing character, a tab or a character drawn other than as
it runs, in a value or a property name (an argument's name included); the options are inside one round frame whose top edge is on screen; every row in it
above the options is this request's dialog (its title, the rule, each part of its body, a
box's lines one to a row exactly as given, and its question) and nothing else; and the
request is the earliest still waiting, with no other waiting request that would be drawn the
same once all white space is gone. Only shell and path prompts are identified so. Copilot
draws a waiting shell or other request first, then a hook's, then a path request, then a URL
request, each in the order asked, so the earliest is drawn only when nothing waiting draws
ahead of it: a path request asked before a shell one is `answerAtMachine` until the shell one
is answered. A listed prompt that cannot be told apart so is `answerAtMachine` while that holds:
another waiting request is drawn ahead of it, its kind is not shell or path, its own text has a
run of spaces that can wrap onto a blank row, any waiting request's text (its own included)
holds a line-drawing character, a tab, or a character a host shows escaped or a reference to
one (`&#x202E;`), another waiting
request has nothing drawn to check the screen against (a read naming no path), or another
would be drawn the same. So an approval listed with `escaped` while others wait is
`answerAtMachine`, Deny included, until it waits alone (unless its only escapes are in a path
request's access kind, which its dialog never draws as written): the confirmation below is not
offered for it. It is answerable again under the same `id` once it can be told apart. Otherwise
the answer is `refused`, naming the other where its dialog is the one drawn ("the machine is
showing a different permission (path access, request ed05e9d7)"), and the key is held from
the frame's top edge. It is never retargeted to the request on screen. The key goes
only if those rows and the options, and which is highlighted, still read the same at the
moment it is typed.
`permissions.remoteApproval` in the host's own settings turns this off on a machine
([host-answers.md](../host-answers.md)).

#### Escaped approvals

An approval holding a character a host shows as an escape (a bidi control, a zero-width or other
hidden character, a control but newline and tab, a right-to-left letter; #220) carries
`escaped`, set by the host from what it actually escaped (#803). Clients never infer it from
`\u` text, which an agent can write itself.

A Copilot permission prompt listed with `escaped` while other permission requests wait is
`answerAtMachine` until it waits alone, since the host cannot tell such text apart on the
session's screen, unless its only escapes are in a path request's access kind
([Copilot permission prompts](#copilot-permission-prompts), #690): everything
below gives way to that, so no client offers the confirmation or Deny for it, Home Assistant's
Deny included, and a `session.answer` for it is `refused`.

```json
"escaped": { "shown": "<64 hex>", "marks": [[12, 6], [40, 6]], "approve": "confirm" }
```

| Field | Meaning |
|---|---|
| `shown` | SHA-256, lower-case hex, of the question's `message` as sent, in UTF-8. The question id binds what the agent asked (a Copilot permission prompt's `<requestId>#<digest>`, a Codex approval's `<DecisionId>#<digest>`); `shown` binds what the person read |
| `marks` | The host's own escapes in `message`: `[start, length]` in UTF-16 code units, in order, **one mark for each escape** (`\uXXXX` with four upper-case hex digits, or `\u{XXXXX}` past the first plane), adjacent ones too, and nothing else in it. Text an agent wrote itself is never in one. A client checks each mark against that grammar and draws every character of the message; a question whose marks don't check is held at the machine for Approve, as a malformed `escaped` is. At most 512; a question with more carries the first 512 and `approve` `tooMany`, and is not `truncated` for it, so Deny still goes |
| `approve` | `confirm`: Approve takes the confirmation below. `machine`: this machine's `permissions.escapedApproval` keeps Approve at the machine. `tooMany`: more escapes than `marks` carries, so what a person reads is not described exactly and Approve is taken only at the machine, whatever the policy; Deny goes as for any approval. A client that reads any other value holds Approve at the machine |

**Deny** goes as for any approval, from every surface, Home Assistant included.

**Approve** is `{ "decision": "approve" }` plus `confirm`, a [signed command](v1-transfer.md#the-signed-command)
the device signs when the person presses the sheet's own button, never before:

```json
{ "v": 1, "action": "session.approve:escaped", "request": "<the answer's request>",
  "principal": { "kind": "user", "device": "<signer device id>" },
  "target": { "machine": "<this machine>", "session": "<session id>",
              "question": "<question id>", "shown": "<escaped.shown>" },
  "to": "<this machine>", "issuedAt": 0, "expiresAt": 0 }
```

A host takes it only:
* through the relay, on a channel from the device that signed it. Never its pipe, which agents
  and the MCP server reach, nor its Home Assistant connector, whose users include agents;
* from a device the relay lists now as a person's (the PWA or the Windows app), not the machine
  itself, and one this machine approved: `permissions.escapedApprovalDevices`, or while that is
  absent `launch.remoteFolderTrustDevices` while `launch.remoteFolderTrust` is on ([host-config.md](../host-config.md));
* with a MAC for this machine, `action` `session.approve:escaped`, `to` and `target.machine` this
  machine, `target.session` and `target.question` the answer's (the question's `id` as listed: for
  a Codex approval `<DecisionId>#<digest>`, never the bare `DecisionId`, #958), `request` the answer's own,
  `target.shown` equal to `escaped.shown` and to the digest of the message the host would send
  now, computed again, and a lifetime of at most 5 minutes;
* while `escaped.approve` is `confirm`, and never for a `truncated` question, except that a question the listing cut to fit its budget is answered as the whole one when the answer's `whole` matches it ([`session.question`](#sessionquestion)): both checks, when the answer arrives and at its turn to type, are of that whole question.

It checks all of this when the answer arrives and again once the answer's turn to type has come,
so a device removed from the list, or a confirmation past its lifetime, meanwhile stops it before
any key. A command changed meanwhile is another question, with another id: a Codex approval is
rebuilt from its marker as it reads immediately before typing, never from the session's listing,
and one that no longer rebuilds to the id answered is `stale` (#958). A `confirm` is good only for
the escaped message it was signed for: an Approve carrying one is `refused` when the question it
answers has no `escaped`, as when its digest differs.
Everything else about the approval is as above. A resend of the same answer carries the same
command and gets the first outcome; a new press is a new request and a new command. Anything
missing or wrong is `refused` with the reason, nothing typed: an older client's Approve with no
`confirm` is refused saying the approval needs the escaped-command confirmation, and Deny still
goes from it.

A budget that has to cut the message keeps `escaped` with it: the marks still inside, `shown`
of what is now sent, and the question `truncated`, which is never confirmed unless the answer's
`whole` names the whole question fetched with [`session.question`](#sessionquestion).

### `session.reply`

Sends a session a prompt, typed into the agent's own input as if at the machine, whether
the session is idle or still working. Request `data`:

```json
{
  "id": "<session id>",
  "request": "0b7e3c1d-5f2a-4c6e-8d9b-1a2b3c4d5e6f",
  "text": "Looks good. Open the pull request."
}
```

| Field | Notes |
|---|---|
| `id` | The session |
| `request` | A fresh UUID per reply the person sends, with exactly `session.answer`'s semantics: every outcome is remembered for 15 minutes and returned for a repeat, which types nothing; a repeat of a reply still being delivered waits for it |
| `text` | The prompt: at most 16 KiB of UTF-8. Not blank, unless the reply has attachments. The apps send no reply as too long: to a session that takes files, longer text goes whole as an attachment, `reply.md` (`text/markdown`), up to the attachment limit (256 KiB, or 100 MiB through the blob store), with a short note naming it as `text` |
| `attachments` | Optional. Files and images for the agent, in order: `[{ "id": "<attachment>" }]`, at most 10, each sent whole by **this device** with `attachment.start` and `attachment.chunk` first ([Attachments](#attachments)). Absent, `null` and `[]` mean none. A host without `sessions.attach` refuses a reply that has any |
| `mode` | Optional: `queue` (a new turn after the running one) or `steer` (join the running turn). Absent or `null` means `steer`, today's behaviour; an unknown value or wrong type is a request error (`ok: false`, nothing typed), never defaulted. Agent senders using the extension below explicitly send `queue` unless marked urgent, then `steer`. A person's app or PWA reply stays `steer` by leaving it absent |
| `progress` | Optional, as for `session.answer` ([Progress](#progress)) |

**Person reply history (#6411).** New hosts additionally retain authenticated person
reply claims for 24 hours across restarts, bound to the sender, session and body.
A matching delivered claim returns `delivered` without typing (and without the original
attachment bindings, which are not persisted); an acquired or
uncertain claim returns `unconfirmed` without retrying keys. Reusing the UUID with
another sender or body is refused. No reply text or cleared draft is persisted.
See [the durable claim contract](../design/reply-deduplication.md#person-replies-6411).
Older hosts retain only their in-memory reply outcomes; existing client restart
fences remain unchanged.

**Compatibility (#2468).** These fields are additive within v1. A sender asks `hello`
first. Without `sessions.reply.queue` it still sends `mode: "queue"` rather than lose
the prompt, but reports "sent, not queued: this host steers" and records
`honoured: false` locally; that record is not a wire field. It never claims `queued`
from a working session alone. Older hosts ignore `mode`; older clients omit it.
The result's `mode` is the mode actually used, not an echo: absent reads as `steer`,
even if hello was stale. A host implementing queue delivery supplies it on every result.
Slice 1 defines the contract and models only; hosts must not advertise queue support
until the delivery path implements it.

**Owner normal and urgent (#6850).** On the host's owner reply lane, `mode: "queue"` is
the owner's normal priority: the reply never joins the running turn; it takes an agent's
normal send's path. A working Copilot gets it at once through its native queue (Ctrl+Q),
which runs it after the turn, whatever `agentMessaging.copilotBusyQueue` says (#6805,
owner Dec 11, 2026); the key is chosen after the paste, so a session that is idle then gets
Enter. Other agents still wait for the session to be idle. `steer`, or `mode` absent, is urgent and joins
the running turn, as before. A normal reply offered again under a fresh id (nothing
typed, or a cut-off paste taken back out) stays normal. The lane's result `mode` is the lane the
reply was saved in (`queue` or `steer`); a retry or replay with another `mode` reports the
original. Paths outside the lane (direct typing, the person mailbox, non-Copilot
sessions) leave the result `mode` absent, which reads as `steer`. The host still does
not advertise `sessions.reply.queue`; clients send `queue` for normal regardless, so an
older host that ignores `mode` keeps steering.

**Host-owned intent (#2568 A-i).** `ReplyRequest.Intent` is an in-process carrier,
not a wire field or the requested `mode`. It defaults to `Unknown`. Only the host's
current local App/HostCli classification or a current pinned-person relay lease
produces `Steer`; disabled pinning is not person proof. The carrier rechecks that
same ingress when read, so a revoked lease cannot be replaced by a later grant.
Unclassified ingress and both HA reply adapters retain `Unknown`. Text, sender or
driver labels, `pri=urgent`, a claimed role and `RequireIdle` cannot grant intent;
neither the carrier nor its source delegate is serialized or accepted from JSON.
This producer-only slice changes no key behavior and offers no queue capability.
Capability qualification and the fail-closed submit consumer are separate slices.

**Agent-sender version boundary.** Queue-reply extension **v1** (protocol 1 with
`sessions.reply.queue`, [#2468](https://github.com/danswett/agent-bridge/issues/2468))
supersedes the base-v1 agent rule "nothing queued; working-session reply refused
`notIdle`" in [agent-principals §5.2 and Q35](../design/agent-principals.md#52-allowed-actions).
This applies to authorized agent senders using the mode-capable `session.reply` path;
all other agent guards remain. Hosts without that capability retain the old rule and
may refuse `notIdle`; a sender reports that refusal, not delivery. AP5-lite (#1353)
is a separate profile: its no-queue/no-retry contract is unchanged, and it stays idle-only; the Copilot
[background-only wait](agent-lite.md#copilot-background-only-wait) is not idle (#6307).

Some shipped clients still label `typed` plus `working` as Queued. That legacy UI
is not queue evidence; updating those receipts belongs to later #2468 client work.

**Line breaks become spaces.** Every control character, line breaks and tabs included,
and the Unicode line and paragraph separators are typed as spaces, so a reply always
reaches the agent as one line. This is agent-ha-bridge's behaviour, kept exactly: its
reply path (`Get-CopilotInjectableText`) replaces every control character with a space,
because an Enter inside the words would submit part of the reply. A client may let the
person type several lines, and says they will arrive as one.

A reply whose first visible base character is `/` or `!` is `refused`: Copilot CLI and
Claude Code would run it as a slash command or a shell command on the machine, not give it
to the agent, and nothing could confirm it. Whatever shows as nothing in front of it is
passed over first (`Invisible` in C#, `INVISIBLE` in the PWA): white space, control
characters, format characters (Cf: U+FEFF, U+200B to U+200D, U+2060, bidi marks, tags),
default-ignorable code points (Hangul fillers such as U+3164, variation selectors, U+034F),
combining marks, unassigned code points and U+2800. Agents drop these: Copilot CLI trims its
input with JavaScript's `trim()`, which removes U+FEFF, so `"\uFEFF/clear"` ran as `/clear`,
and Claude Code strips the zero-width, filler, variation-selector and tag characters before it
sends ([#448](https://github.com/danswett/agent-bridge/issues/448)). A reply of nothing but
those characters, with no attachments, is `refused` as empty.

Result: `{ "outcome", "reason", "mode", "stage"? }`, the outcomes of `session.answer`,
with `timings` for a request that asked for progress, and optional `attachments`.
An authenticated person's Copilot text reply may also return `outcome: "queued"`:
its protected payload and journal are durable, but no typing is claimed. It waits
in the existing typed lane for a verified-empty safe point and survives a host restart;
the same UUID returns its current queue outcome without a second send.
This is distinct from `stage: "queued"` (keys already sent to a CLI's native queue).
The app and PWA show `queued, will type when the session is ready`, without a
delivered check or an error. The host sends no word when a queued reply types, so the
app and PWA ask again with the same `request` and words each time the session's status changes
(for up to an hour from the first send, and only of the host process that queued it; the PWA,
only on the channel it was sent on, and also once on each reconnect while it still holds the
request, which the host's journal answers without a second send),
and show the later outcome in place of the queued line. A reply to an inbox-owned (headless) session is never
typed: the host appends it to the session's inbox and answers `queued` with a
`reason` starting `inbox:` (`inbox:queued`, `inbox:provider-admitted`), and the app
and PWA show `queued, delivered to its inbox` instead. They remove only the accepted draft, preserving later
edits; queued acceptance is not permission to resend it. Older clients read this
outcome as `unconfirmed`. Attachments and signed clears keep their existing direct path.
A headless session's reply takes the same attachments, under the same limits and checks (uploaded with
`attachment.start`, from the same device): the host stages private copies and names them in the inbox
append, and the session's keeper hands them to the agent with the words (over ACP, an image inline when the
agent declares `promptCapabilities.image`, any other file as a `resource_link` to its staged copy). They go
with the reply once it is queued or delivered; a busy, refused or stale reply leaves them for another try.
A retry of the same request within an hour reuses the same staged copies, so it reports the first outcome.
The staged copies are deleted 24 hours after staging, so a reply still waiting then reaches the agent with links
to files that are gone. A signed clear is still refused there (`unsupported:clear`).
Optional `refusal` distinguishes `occupied` (a pre-existing Copilot draft), `asking`,
`composerUnverified`, or `busy`. Absent or unknown means `other`; older clients ignore
the field and still show `reason`. It never authorizes retrying the same request.
`mode` is `queue` or `steer` (absent or unknown reads as `steer`).
Hosts emit `stage` only on `unconfirmed`: `typed`, `recorded`, `queued` or `mailboxed` below;
unknown reads as `typed`, never as delivery. Tolerant records may retain a stage on
another outcome; clients ignore it there rather than override the outcome.

The [guarded-clear foundation](../host-replies.md#guarded-clear-foundation-804)
adds optional `cleared: { text, marks, truncated }`: text that a clear attempt may
have deleted, escaped with host-only `[start, length]` marks in UTF-16 units.
It is returned even if the reply is later refused, and is never logged. This cut
refuses before keys unless the complete single-row draft fits 500 escaped characters;
it therefore always returns `truncated: false`. The wired signed relay path uses the
screen-derived draft described in [host replies](../host-replies.md#clear-and-send-is-wired-804-slice-3b),
accepting loss of outer ASCII spaces only; the foundation's host-only path requires lossless evidence.
Replay binds the original sender, session, signed wire request and person-pin generation, not
per-dispatch callback identity. Current authority is revalidated before lookup and disclosure;
foreign or revoked replay receives no escrow. Signed relay `clear`, policy and `sessions.replyClear`
are wired; the Mac, iPhone and iPad app presents it (#865: the box, then a sheet naming what is deleted
and sent, signed only when the shown box's digest is the host's); the PWA follows separately.

A reply refused because a Copilot box holds words also carries optional `input: { text, marks, truncated, mode, digest, clearable }`: the box escaped as the host shows it (host `[start, length]` marks), at most 500 characters, `digest` the SHA-256 of the whole escaped box, `mode` `"text"`, and `clearable` true only for a one-row box a person's approved device could clear while `replies.clearAndSend` is `confirm` (see [host replies](../host-replies.md)). Sent only to a reply the host classified as a person's; absent for agents, MCP children, Lite and any other refusal, whose `reason` carries only the draft's length. Clients that ignore it behave as before.

`attachments: [{ "id": "<client attachment UUID>", "ref": "@<staged absolute path>" }]`
binds each attachment to exactly the reference token in the recorded prompt, in the
request's attachment order. It is returned only for **delivered Copilot and Claude**
replies with attachments, never for refused, unconfirmed, busy or stale replies.
Same-named files have distinct randomly staged references. A repeated request returns
the same bindings without typing again.

**Codex omits `attachments`:** its image placeholders are not stable references.
Clients must not infer a binding from a filename or placeholder; without a binding,
the later sender-thumbnail view keeps the chip. Absent, `null` or empty means no
binding, also when the host predates this field. This is additive within protocol v1:
under [Rules for every message](#rules-for-every-message), older clients ignore the
field. No new operation, permission or capability is introduced. References already
appear in the transcript; this field carries no file bytes or fetch authority.

| `outcome` | Meaning | Typed? |
|---|---|---|
| `delivered` | On the typed path, the host typed the reply, and the agent's transcript then recorded a prompt from the person (not a subagent's, a scheduled one or any with another source) whose text is the reply as typed, whitespace runs aside, **with every attachment attached**. A person's reply to Claude Code typed after words its input box already showed also counts when the prompt is exactly those words then the reply's, whitespace aside (Claude takes them as one prompt). Each recorded prompt confirms one reply only. On the mailboxed path, the session's committed read confirms delivery | Yes for typed replies; no for mailboxed replies |
| `unconfirmed` | On the typed path, the host typed it but saw no such prompt: the agent recorded something else, or the reply without all its files, the session ended, or nothing came within the wait below. At stage `mailboxed`, the reply is filed but unread. Never automatically retried | Yes for typed replies; no for mailboxed replies |
| `stale` | The session has ended, or its process has | No |
| `busy` | An answer or another reply to this session is being typed. A person's reply first waits up to 30 seconds for an agent's message being typed into the session, and no agent message starts while it waits | No |
| `refused` | The host will not type it: an invalid reply (above), **a question or permission prompt pending in the session** (the words would answer it, and Enter accept it; answer it first, at the machine for one marked `answerAtMachine`), a transcript the host cannot read to rule that out, an attachment the host does not hold (expired, removed, sent by another device, still arriving, or gone with an earlier reply) or cannot hand over, an elevated or otherwise unreachable session, an agent or platform without delivery yet, or agent-ha-bridge active for this user | No |

#### Reply stages

These are reply diagnostics (`ReplyStage`), not answer stages (`AnswerStage`).
They never confirm delivery or authorize another typing attempt.

| Unconfirmed `stage` | Evidence reached | May next reach, on the same admitted reply |
|---|---|---|
| `typed` | Keys went; no matching recorded prompt or queued screen hint yet | `queued`, `recorded`, or `delivered` |
| `recorded` | The matching prompt is recorded, but not every required attachment is confirmed | `delivered` |
| `queued` | Copilot's queued screen hint was seen, but the matching transcript record is still missing | `recorded` or `delivered` |
| `mailboxed` | Nothing was typed: the reply was filed as `owner` mail for the session's proven reader ([doorbell mailbox](../design/doorbell-mailbox-delivery.md), Q1) and is unread | `delivered` once the session reads it; `refused` if it is dropped |

Once hosts wire it (#5865; none do yet), a person's reply (the app, the host CLI or a current person pin) with no attachments or clear is filed
this way only where the lane would not type it: the mailbox is chosen, or the shared store refuses (`refused`).
Its `delivered` is the session's committed read. A repeat from the same device with the same words answers from the
mailbox; a repeat with other words or from anyone else is `refused`, and none is typed. Where lane delivery is wired but
cannot choose a route (refused, stopped, or its journal in doubt), or the host is read-only, the reply is `refused` and nothing
is typed. If the route turns typed just before filing, the lane types the words itself and the answer carries no `mailboxed` stage.
Every other reply keeps the typed path above.

A stage may stay unchanged. `typed` may go directly to `delivered`, including when
Copilot takes the prompt before a queued row is seen. `recorded` never regresses to
`queued`. For typed replies, only transcript confirmation (and all attachments) makes the outcome
`delivered`; a repeat rechecks evidence without typing again.

Copilot CLI, Claude Code and Codex sessions take replies. A Claude Code or Codex reply is
typed only into the agent's input box as its screen shows it, since without
agent-ha-bridge's hooks a host cannot otherwise see their permission prompts and questions;
it is `refused` when that box is not on screen, or for Codex already has words in it. Codex takes only
images as attachments; a Codex reply with any other file is `refused`.

**Startup readiness (#3634).** Activity recorded in the session's **own transcript after
launch began** releases its startup reply hold, even for an `unconfirmed` launch:
any `user.message` (any source), `assistant.turn_start`, tool execution or subagent
activity recorded there counts. `session.resume` alone, old or other-session activity,
and turn counts do not. Without a readable transcript or qualifying activity an unready
launch stays refused, with no timeout release. Visible trust/startup questions and open
transcript `ask_user`, `permission.requested` or trust questions still refuse replies.
See [the owner-approved decision and readiness checks](../host-replies.md#before-and-after-typing).

**Queue confirmation contract (#2468 slice 2).** On a working Copilot session,
`queue` types the text then Ctrl+Q under every existing input-box check, including
the 80-column rule; `steer`
keeps Enter. An idle session gets Enter and result `mode: "steer"`, with transcript
`delivery: "idle"`. A working Claude Code session already queues on Enter and reports
`mode: "queue"`; an idle Claude session reports `steer`. Its delivery path is
unchanged. Codex keeps Enter and reports `mode: "steer"` even when `queue` was
requested; a sender says it was not queued.

For Copilot, a queued prompt seen in the turn row within 5 s of Ctrl+Q
(`CopilotInputBox.TurnSigns`) permits interim `queued` progress. Its absence only
withholds that progress: it never ends the transcript wait or decides the result.
There is **no Enter fallback**. Only the matching transcript `user.message` with
`delivery: "queued"` confirms a queued reply, with its attachments as above.
Copilot may take it within those 5 s and yield `delivered` without a queued screen
row; that rapid case still requires transcript `delivery: "queued"` and result
`mode: "queue"`.

The request's `mode` alone never proves which path was used:

| Copilot path actually used | Matching transcript `delivery` | Result `mode` |
|---|---|---|
| Queue while working | `queued` | `queue` |
| Enter while idle, including a request for `queue` | `idle` | `steer` |
| Enter steering a working session | `steering` | `steer` |

Only the first row confirms queueing. The other rows can confirm a reply on the
actual `steer` path, never a selected queue path; `steering` never proves queued.

The confirmation wait is 60 s from typing, extended while **the same turn that was
running at typing** still runs, with a hard cap of 15 minutes from typing. A later
turn does not extend it. A prompt recorded after 60 s within that wait is `delivered`,
not `unconfirmed` just because the original turn ran long. At the cap, a queued screen
hint without the matching transcript record gives `unconfirmed`, `stage: "queued"`;
otherwise the evidence selects `typed` or `recorded` as in the reply stage table.
`queued` is never a final outcome. A repeat of that unconfirmed request reads the
transcript again, typing nothing, and becomes `delivered` when recorded, as for an
unconfirmed answer, within the request-memory window. A final outcome or stage a
client does not know is handled conservatively: unknown outcome is `unconfirmed`,
unknown stage is `typed`; neither proves delivery.

The confirmation cap starts at typing. The separate 15-minute request-memory
window starts when the first outcome settles (including `unconfirmed`), not when
typing starts. An in-flight request is not forgotten by that settled-outcome
window; a repeat waits for the same attempt. Read-only rechecks do not restart
the memory window. A full 15-minute confirmation wait therefore does not consume
the 15-minute window for asking what came of it.

A reply is never typed while the session is asking anything, which a host checks both in
what it reports and, immediately before typing, in the transcript itself. The per-session
serialization is shared with answers, but it ends once the reply's keys have gone: a
question the agent asks while the host waits for its prompt to be recorded can be answered
at once.

### Progress

A reply to a working session can take time to settle, and a client that hears nothing
until then can only say "sending" ([#598](https://github.com/danswett/agent-bridge/issues/598)).
So a host that offers `sessions.progress` reports how far a `session.reply` or
`session.answer` has got, to a client that adds `"progress": true` to its `data`. Without
it, nothing about the exchange changes: one response, with the result as above.

With it, the host sends zero or more frames on the channel **before** the response, each
with the request's `re`, a `progress` object and **no `ok`**:

```json
{"re": 7, "progress": {"stage": "received"}}
{"re": 7, "progress": {"stage": "typed", "working": true}}
{"re": 7, "ok": true, "result": {"outcome": "delivered", "timings": {"typed": 352, "recorded": 1190, "confirmed": 1361}}}
```

| `stage` | When | A client shows |
|---|---|---|
| `received` | As soon as the host has the request, before any check (so a request refused at once still hears it) | Sent |
| `typed` | Every key has gone, so the outcome will be `delivered` or `unconfirmed`. `working` is `true` when the session was working; this alone proves no queueing | Typed |
| `queued` | The host saw Copilot's turn row show the prompt queued after Ctrl+Q. Interim progress only, never the final outcome | Queued |

A client ignores a `stage` it doesn't know, and a progress frame never completes its
request, whatever else it holds. A request refused before any key went hears only
`received`. A repeat of a request still being delivered (the same `request` UUID) hears its
own `received`, then the stages the first one has reached, at once, and the rest as they come;
one sent after the outcome hears `received` and, if the keys went, `typed`, then
`queued` if that evidence was reached. Nothing follows the response.

`timings` in the result: milliseconds after the host received the request, by the host's
clock. Absent fields were not reached, or are not known. For a repeat, they count from the
repeat's own arrival, and a stage already reached by then reads `0`.

| Field | When |
|---|---|
| `typed` | The last key went |
| `recorded` | The agent's own timestamp for the prompt or answer it recorded, where its transcript has one (Copilot replies and `ask_user` answers, Claude Code and Codex replies) |
| `confirmed` | The host matched that record to the request: only for `delivered` |

The same framing runs on the local pipe ([local-pipe.md](local-pipe.md)). The host also logs
every reply and answer's stages in milliseconds, progress asked for or not
([host-replies.md](../host-replies.md#timings)).

### Attachments

Files and images go with a reply, as they can be pasted or attached at the machine. A
client sends each file to the host first, in small chunks inside the channel, then names
them in `session.reply`. Each file is at most **256 KiB** this way (100 MiB on the local
pipe, `sessions.attach.direct`). A larger one, up to **100 MiB**, goes through the relay's
blob store where the host offers `sessions.attach.blob`
([Large files](#large-files-through-the-blob-store)); a reply names it the same way, by `id`.

**What the agent is given (Copilot).** The host writes each file into a private folder
(below) and types the reply as agent-ha-bridge does: `@<path>` for each file, in order,
then the text, one line, then the submit key chosen by `mode`: `@C:\…\attachments\9f2c…-screenshot.png What do you
see?`. Copilot CLI attaches a file a prompt mentions that way. A path can't hold
whitespace (nothing quotes it), so a host whose folder has a space in its path stages
under the folder's 8.3 short name, and refuses replies with attachments only when the
volume gives it none. Inbox mail names its files in a JSON file, so it keeps the
folder's own name. The text rules above apply to the text alone, so a reply of
files only is allowed, and one whose text starts with `/` or `!` is still refused.

**Names and types.** Any file is accepted. A host keeps a safe form of the name: the
last path segment, letters, digits, `.`, `-` and `_` (anything else becomes `-`), a stem
of at most 48 characters, and an extension only if it is 1 to 12 letters or digits.
Copilot decides how to read a file from its extension, so for PNG, JPEG, GIF, WebP,
HEIC/HEIF and PDF the host goes by the file's own bytes: it gives them the matching
extension (a pasted `image` becomes `image.png`), and refuses a reply whose file is named
as one of these formats but is not one. `type` is informational only.

#### `attachment.start`

Request `data`:

```json
{
  "attachment": "4c1d7e2a-9b3f-4e6a-8c5d-0f1e2d3c4b5a",
  "name": "Screenshot 2026-10-28.png",
  "type": "image/png",
  "size": 183204,
  "sha256": "n4bQgYhMfWWaL-qgxVrQFaO_TxsrC4Is0V1sFbDwCgg"
}
```

| Field | Notes |
|---|---|
| `attachment` | A fresh UUID for this file, the client's. Starting again with the same id and the same `name`, `size` and `sha256` resumes it (after a reconnect, say) |
| `name` | 1 to 255 bytes of UTF-8. A pasted image with no name is sent as `image.png` or similar |
| `type` | Optional MIME type, at most 127 bytes |
| `size` | Bytes, 1 to 262,144; up to 104,857,600 with `blob`, or on the local pipe |
| `sha256` | The SHA-256 of the whole file, base64url without padding (43 characters) |
| `blob` | Optional, with `sessions.attach.blob`: `{ "id": "<ticket>", "key": "<32 bytes, base64url>" }`, a file already sealed and uploaded for this host ([Large files](#large-files-through-the-blob-store)). Absent: the file comes in chunks |

Result: `{ "received": 0, "complete": false }`: how many bytes the host has, and whether
that is the whole file. A file a typed reply has already used reads as complete, so a
client resending after a lost response sends nothing again. A host holds at most 32
attachments at once across devices; one more fails.

#### `attachment.chunk`

Request `data`: `{ "attachment": "<id>", "offset": 11264, "data": "<base64>" }`. `data` is
standard base64 of at most **11 KiB** (11,264 bytes), which keeps the request under 16 KiB
as sent: a chunk never holds an answer or a reply back by more than one small record. A
client sends one chunk at a time per file, each at the `received` the host last gave, and
waits for its response. A chunk the host already has (a resend) changes nothing; one at
any other offset fails, saying the offset expected.

Result: `{ "received": 22528, "complete": false }`. When the last byte arrives, the host
checks the size and SHA-256: `complete: true` if they match. If they don't, the request
fails and the host drops the file; the client starts it again with a new id.

#### `attachment.discard`

Request `data`: `{ "attachment": "<id>" }`. Result: `{ "discarded": true }`, or `false` for
an id the host does not hold for this device. A client sends it when the person removes a
file before sending, so the host frees it at once rather than when it expires.

**Failures.** `attachment.*` requests that fail a check (a field out of range, a wrong
offset, a hash mismatch, too many held) fail as requests (`ok: false`) with the reason, as
`push.*` do. A host without `sessions.attach` answers them `unknown op`.

#### Lifetime and privacy

* **One device's.** An attachment belongs to the device that sent it (the channel's peer).
  Another device can neither add to it, use it, see it nor remove it.
* **Held until used.** A host keeps a file in memory while it arrives and until a reply
  uses it; one over 256 KiB (from the blob store, or on the local pipe) is written instead,
  as it arrives, to `incoming/` in the private folder below, never a shared temporary
  folder. A host holds at most 1 GiB of those at once. One no reply uses within
  **15 minutes** of its last chunk (or of the last `attachment.start` that asked about it)
  is dropped, and its file deleted.
* **Staged only to be typed.** Just before typing, the host writes the reply's files into a
  folder of its own profile that only the user can open: on Windows a DACL that inherits
  nothing and grants only the user, as owner; elsewhere mode `0700`, files `0600`. Names
  start with a random 128-bit prefix, so nothing is ever overwritten. A folder that can't be
  made private, or is a link, is never written to and the reply is `refused`.
* **Gone after use.** Once the reply is typed (`delivered` or `unconfirmed`), its files leave
  the host's memory and `incoming/` and cannot be used again. The staged copies stay **24 hours**, since a
  working session reads the file only when it takes the prompt, then are deleted by a sweep
  that also runs when the host starts. A reply that types nothing (`refused`, `busy`,
  `stale`) deletes its staged copies at once and leaves the files held, so the person can
  send again with a new request.
* **Never in the clear outside the two ends.** Chunks travel inside the end-to-end channel,
  so the relay sees only frames of about 15 KiB. A host never logs names or contents, only
  counts and sizes.

A client sends a reply's files before the reply, and again (from what the host has) on
every resend of it, so a reply resent after the host restarted still finds them.

#### Large files through the blob store

With `sessions.attach.blob`, a file over 256 KiB goes through the relay's blob store
([blobs.md](blobs.md)) instead of in chunks:

1. The client asks its relay for a slot for the host's device (`blob-put`, the sealed and
   padded size), seals the file with a fresh key bound to the ticket's id, and uploads it
   straight to the URL it was given. It never passes through the relay.
2. It sends `attachment.start` with `blob: { id, key }`, and the file's `name`, `size`,
   `type` and `sha256` as for any attachment. The key travels only here.
3. The host fetches the blob itself, on its own relay connection (only it, the device the
   blob was put for, can), opens it as it arrives into `incoming/`, and checks the size and
   SHA-256. It then deletes the blob from the store, whether it was right or not.
4. The client sends `attachment.start` again, unchanged, until it reads `complete: true`
   (or fails), then names the attachment in `session.reply` as usual. `received` counts the
   bytes the host has opened, for progress.

A blob that does not open, does not match its SHA-256 or cannot be fetched fails the next
`attachment.start` for it once, with a fixed safe reason, and is dropped; the client seals
and uploads it again under a new id. A reply naming the failed attachment is refused
with that same safe reason, never blob-fetch exception text, paths or URLs.
A host that has no relay with a blob store just then
fails `attachment.start` with a `blob` and stops offering `sessions.attach.blob`.
`attachment.chunk` for an attachment started with a `blob` fails.

#### Sent images (`session.attachment.thumbnail`)

With `sessions.attach.thumbnail`, a device can show a small picture of an image some device
sent into the session, read from the host's staged copy
([design](../design/sent-image-thumbnails.md)). Same audience as `session.history`: a
person's devices and the app, never the HA connector or an agent on the pipe.

```json
{ "op": "session.attachment.thumbnail", "session": "<id>", "ref": "@<staged path>" }
```

`ref` is the `@path` exactly as the session's history shows it (at most 1024 bytes). The
host answers with a picture only when all hold:

* the path is fully qualified, sits directly in its staging folder and has a name it issues;
* a prompt in the session's kept history names that `@path` as a whole word;
* the file is there, neither it nor the folder is a link, it is at most 100 MiB, and its
  bytes are the image its extension says.

The reply is `{ width, height, type, data }`: `width` and `height` are the original's, so a
client sizes the picture's box before it loads; `type` is `image/png` or `image/jpeg`, its
longest side at most 240 px, `data` the picture in base64 (at most 32 KiB before encoding),
so every reply fits the 48 KiB message cap. Metadata is never carried over. Otherwise it is
`{ outcome }`, one of:

| outcome | meaning |
|---|---|
| `not-found` | any check above failed, the file is gone (past the 24-hour sweep) or does not decode. Never says which |
| `too-large` | the picture would not fit in 32 KiB, is over 32 megapixels, or was not made within 10 seconds (remembered, so it is not tried again) |
| `busy` | the host is already making 4; ask again later. A decode past 10 seconds keeps its place until it ends |

A malformed request (a bad session id, or a `ref` without `@` or too long) fails. A host
keeps the last 64 pictures, keyed by file, size and time written.

Only a Windows host offers it: the picture is made with the Windows Imaging Component, from the
formats staging takes (PNG, JPEG, GIF always; WebP or HEIC only with the system codec, else
`not-found`), preferring Microsoft's codecs; a file another codec claims is `not-found`. An image
over 32 megapixels is `too-large` without being decoded. Transparent parts of a JPEG picture are
white. EXIF orientation is not applied, so a rotated phone photo shows as stored. The
file is checked again on the opened handle: a link of any kind (symbolic, junction or a second
hard link) is `not-found`, and so is a file whose real folder (as the open handle names it) is
not the attachments folder, which is held open meanwhile and must not itself be a link.

### `session.stop`

Ends a session, as agent-ha-bridge's End session button does. Request `data`:

```json
{
  "id": "<session id>",
  "request": "3d5e7f90-1a2b-4c3d-8e4f-5a6b7c8d9e0f",
  "confirm": "q2vU3dJ7n0x-AbC_9zYw1A"
}
```

| Field | Notes |
|---|---|
| `id` | The session |
| `request` | A fresh UUID per press, with exactly `session.answer`'s semantics: every outcome is remembered for 15 minutes and returned for a repeat, which does nothing more; a repeat of a press still being acted on waits for it |
| `confirm` | Only on a second press: the token the first press's `confirm` outcome gave. At most 64 characters of `A–Z a–z 0–9 - _` |

**Two presses when the session is not safely idle, enforced by the host.** A session that is
`working`, `waiting`, or `idle` with `activity.background` (delegating) has a turn or work in
flight that ending it would throw away. An idle-reported session also needs two presses
when its Copilot transcript cannot be read, its launch has not been seen ready, or an open
question is seen only in the transcript (#2411, Product ruling 2 on #2396).
The first press only arms: the host answers `confirm` with a token, and ends nothing.
A second press within the window (10 s, measured on
the host from when it armed) carrying that token ends it, if the session's process is still
the very one the first press saw, by id and start time. Anything short of that (no token, a
lapsed or unknown one, one from another session, a process that has been replaced) is
another first press: a new `confirm` and token, and nothing ended. Every device and client
can send `session.stop`, so this is the host's rule, never only a client's. An `idle` session
with nothing in the background and none of those edge states ends on one press; a token
sent for one is ignored. The host checks the session again immediately before it acts,
and one that has started working or
asking since the press arrived needs a second press after all (`confirm`). Several
first presses can be waiting at once (two devices); any one confirms, and confirming spends
them all.

Result: `{ "outcome": "<outcome>", "reason": "<text>" }`, with `reason` present for
anything but `ended`, and:

| `outcome` | Meaning | Also |
|---|---|---|
| `ended` | The session's process has exited. The host removes the session (`session.remove`) as soon as it sees that, normally before this result arrives | `forced: true` when it did not exit on its own and the host terminated it |
| `confirm` | Press again to end it. `reason` says what a second press interrupts ("this session is still working; the confirmation lapses in 10 s"), led by why an earlier press did not confirm, if one was sent | `confirm` (the token) and `confirmSeconds` (the window) |
| `stale` | The session, or its process, had already gone | |
| `busy` | An answer or a reply to this session is being typed, or another press is ending it already | |
| `refused` | The host will not end it: an invalid request, an elevated session or another user's, a process whose start time it cannot read (so cannot tell from a later one with the same id), the host itself, a platform without it yet, or agent-ha-bridge active for this user. Refused on the first press, before anything is armed | |
| `failed` | The host tried, and the session's process is still running (it could not be terminated, or agent-ha-bridge started meanwhile) | |

A client treats an outcome it doesn't know as `failed`, never as `ended` or `confirm`; a
`confirm` without a token it can send back is `failed` too.

**How a host ends it.** Gracefully first, as agent-ha-bridge does: `/exit` typed into the
agent's own input, so the CLI writes its transcript and releases its lock, and the session
stays resumable. If it has not exited within 12 s, the agent's process alone (never its
tree) is terminated. A session asking anything, in what the host reports or in its
transcript, is terminated without `/exit`, which would land in the question's input.
An unreadable Copilot transcript or a launch not ready is treated as possibly asking:
after the confirmed second press, the host terminates without typing `/exit`.
From the moment it starts until the outcome, the session is upserted as `ending`, and the host
holds it against answers and replies (`busy`), which share the per-session serialization.
The terminal window or tab the agent ran in is left open: the person may have other work in
it.

### `session.pause` and `session.paused` (Relieve)

`session.pause` frees a session's memory and keeps it resumable (ui.md 6.6.1 rule 7). Its
request, outcomes, two-press rule, refusals and graceful `/exit` are exactly `session.stop`'s,
and so is its audit row, whose action reads `session.stop`. Offered with the capability
`sessions.pause`, to the app and persons, never to an agent's own session. It is refused
when the host could not resume the session: no known agent, no working folder, or no process.
On `ended`, the host also records the session as paused, in its own folder, so it survives
a restart.

`session.paused` (no `data`) lists them, newest first, at most 64:
`{ "sessions": [{ "id", "agent", "title"?, "cwd"?, "pausedAt" }] }`. A session leaves the list
as soon as it is live again. There is no resume op: resume is `session.launch` with `resume`
set to the id, with that op's gate and audit.

### `session.window.show`

Shows a session's existing Windows console for a person to take over at the keyboard.
Request `data` is `{ "id": "<session id>" }` (`ShowWindowRequest`): a nonempty id of at
most 256 characters. The host resolves its current observed process id and creation
time; it never trusts a caller-supplied PID or attaches the serving host to a console.
Only the unscoped local app on the actual local pipe, or a relay device with a current
person pin, may call it. Disabling general remote pin enforcement does not allow it.
Agents, scoped credentials, the host CLI and other local callers are refused.
The same caller-specific capability shaping applies to `hello.changed` comparisons.

Result is `{ "outcome": "shown", "reason": "<optional text>" }`
(`ShowWindowResult`). `shown` means the console is visible; a `reason` may explain
that Windows kept another window in front. `refused` means no verified current
console can be shown or the host does not support it; `failed` means the attempt
failed or its bounded helper did not answer. Both carry a reason. Unknown outcomes
read as `failed`. This changes no keystroke delivery and launches no new session.

### `session.queue.action`

A person acts on one message waiting in a session's host lane (#4891). Request `data` is
`{ "id": "<session id>", "request": "<request UUID>", "action": "<action>", "reason": "<why>" }`
(`QueueActionRequest`). Each action has its own capability: `discard` (`sessions.queue.discard`),
`promote` (`sessions.queue.promote`) and `deliver` (`sessions.queue.deliver`). `reason` is at most
200 characters, required and nonblank for `discard`, optional otherwise; the audit row's reason is
capped at 200 characters including the `<action>: ` prefix, so a reason near the limit is cut short there. Callers are those of
`session.window.show`: the unscoped local app, or a relay peer with a current `person` pin; an
agent is always refused.

Two refusals come first and write no audit row: a host that cannot act on queued messages, and a
session it does not know. Otherwise the host appends an audit row (`principal` `person:local` or `person:<device id>`, `request`,
`target` the session, `reason` "<action>" or "<action>: <why>", outcome `attempted`) before the
lane sees the request, and a second row with the result. An `attempted` row that cannot be written
refuses the action. The result row is written after the action has happened, so failing to write it
does not change the outcome; an `attempted` row with no result row shows that gap. An entry being handed off now is refused, one no longer waiting is `gone`, and every
action is refused while the delivery journal is uncertain.

- `discard` drops the entry. The sender's status then reads `Dropped` with code `discarded`, and its
  lane notice says `reason=discarded by the person`; the person's reason never reaches the sender
  or the target, and the target's typed drop summary does not count it.
- `promote` moves the entry to the urgent lane. That does not mean typed next: urgent entries go by
  sender class (owner, then system, then agent), in arrival order within a class, so an urgent entry
  of the same class already waiting, or one of a higher class at any time, goes first. It stays urgent
  across a host restart; an entry already urgent is `done`.
- `deliver` promotes the named entry and every entry waiting before it, in lane order, skipping any
  being handed off now. A named entry already urgent is `done` at once, and the entries before it
  are not promoted. Later arrivals stay queued, though later urgent work of a higher class still
  goes first, as for `promote`.

`done` for `promote` and `deliver` means promoted, not delivered: delivery follows on the lane as usual.

Result is `{ "outcome", "reason"? }` (`QueueActionResult`): `done`, `gone`, `refused` (nothing
changed) or `failed` (the action could not be recorded; read the queue again). Unknown outcomes read as `failed`.

### `session.input.clear`

Clears a Copilot session's input box from afar, for a box a parked doorbell or stray
typing has left full (owner P0, Dec 14). Request `data` is `{ "id": "<session id>",
"confirm": "<optional digest>" }` (`ClearInputRequest`); callers are those of
`session.window.show`. The host holds the session's delivery claim and the one typing
slot, reads the box fresh, and types Ctrl+End then Ctrl+U through the composer guard,
only while the session is idle with nothing asking, its box on the main screen in an
insert mode, and the incarnation unchanged up to the keys. It never sends Esc, which
can cancel or rewind a turn. Claude Code and Codex sessions, and a box of more than one
row (Ctrl+U takes only the cursor's line), are refused.

A box that holds exactly one row naming this session's own doorbell or probe is cleared
at once. Any other text is not touched: the result is `confirm`, with `confirm`, a digest
of this incarnation's box as read, and `chars`, its length. The box's words are never
sent. Repeating the request with that digest clears the box only if it still reads the
same; otherwise the answer is `confirm` again, with a reason and the new digest.

Result is `{ "outcome", "reason"?, "confirm"?, "chars"? }` (`ClearInputResult`):
`cleared` (read empty twice afterwards), `empty`, `confirm`, `refused` (nothing typed)
or `failed` (keys may have gone; look at the session). Unknown outcomes read as
`failed`. The host log records the session's short id, the outcome and the count, never
the words. A parked doorbell retires once the box stays empty and the lane rings again.

### `session.to-headless`

Moves a typed Copilot session off its console into a keeper this host runs, so it keeps
working with no console window ([inbox-contract §7.6](inbox-contract.md)). Request `data`
is `{ "id": "<session id>" }` (`ToHeadlessRequest`); callers are those of
`session.window.show`, and on the pipe also the person's own terminal
(`agent-bridge-host fleet headless <session> [--profile <name>]`; JSON result, exit 0
converted, 4 refused, 1 result unavailable, 2 invalid arguments). The host refuses unless headless launches are on, launching is on
(`kill-switch`), the session's
folder is known, the account check passes, and the session is idle and ready with nothing
asking. It then types `/exit`, waits up to 30 s for the console to exit, adopts the session
as a launch and resumes it headless in the same folder with the same model. Allow all
carries over only if this host launched the session with it. A session that asks (one started by
hand included) resumes asking, and a person answers each permission prompt through the inbox (N7c2); a host whose
keepers cannot answer them refuses it before `/exit` (#8539).
It also refuses while mail already accepted for the console still waits ("the session still has N message(s) waiting for its
console; try again once they are delivered"), or when that cannot be read, since the exit would drop it as `target-ended`;
from that check until the adopt settles, new lane mail to the session is refused `busy` with no record, so its retry is admitted after.

Result is `{ "outcome", "reason"? }` (`ToHeadlessResult`): `converted` once the keeper
loaded the session, or `refused` with a reason. A reason from before `/exit` (such as
`in-turn`, `asking` or `headless-unavailable`) means the session is untouched; one saying
its console exited means it has ended and is resumed at the machine. Unknown outcomes read
as `refused`.

### `push.subscribe`

Registers this device for notifications from this host. A client sends it on every
channel it opens to a host while notifications are on, so a host that dropped the
subscription, or a browser that renewed it, is brought up to date. Request `data`:

```json
{
  "endpoint": "https://web.push.apple.com/QGuQyavXutnMhZ…",
  "keys": { "p256dh": "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV…", "auth": "BTBZMqHH6r4Tts7J_aSIgg" },
  "app": "https://danswett.github.io/agent-bridge/app/",
  "device": "iPhone · Slipgates",
  "notify": { "questions": true, "pinned": true, "all": false, "deliveryFailures": false,
              "pinnedSessions": ["3f9c0a52-1d7e-4b8a-9c11-0a5e7d2b6f40"] }
}
```

| Field | Notes |
|---|---|
| `endpoint`, `keys` | Exactly what the browser's `PushSubscription.toJSON()` gives, for a subscription made with the relay's VAPID key (`GET /v1/push/key`). `endpoint` is https; `p256dh` is a base64url P-256 point, `auth` 16 base64url bytes |
| `app` | The client's own URL (https): where a tap on a notification opens it |
| `device` | Optional. How `push.list` names this device; the channel's peer name otherwise |
| `notify` | Optional. This device's notification filters (below). Absent means no filtering: question and finished-turn notices as before |

Result: `{ "subscribed": true, "count": 2 }`, `count` being how many devices the host now
notifies. A host keeps **one subscription per device** (the channel's peer id) and per
`endpoint`: subscribing again replaces the device's own, and an endpoint registered by a
new device id (a reinstalled app) replaces the old one. It keeps at most 16, dropping the
oldest. A request that fails the checks above fails as a request (`ok: false`) with the
reason.

**Only devices of the host's own account.** A push goes straight to a device, around the
relay's account-scoped routing, so the host keeps the account boundary itself: it takes
`push.*` only on a channel whose relay connection is signed in to the host's account and
lists the peer among that account's devices, and refuses anything else. It saves
subscriptions with the account they belong to, and drops them all if the profile signs
in as another account.

**Notification filters (`notify`).** Decided by the owner (option a, relayed by the Engineering Lead,
Nov 22 2026, #1396). Four booleans and a set, kept **with this device's subscription**, so the
**host filters when it sends**; the service worker never drops a push, because a browser requires a
visible notification for every push it receives. A flag left out takes its default shown here.

| Field | Default | Effect |
|---|---|---|
| `questions` | true | `question` notices (a session waiting on an answer). `resolved` follows the question it withdraws and is not filtered separately |
| `pinned` | true | `finished` notices for the sessions in `pinnedSessions` |
| `all` | false | `finished` notices for every session; it covers `pinned` |
| `deliveryFailures` | false | A count-only notice, debounced to one per 60 s and always visible, for messages a lane could not deliver. A host that does not send it ignores the flag |
| `pinnedSessions` | `[]` | The device's pinned session ids on this host: a **set**, not an order, at most 300 ids of 1 to 128 characters each; a request with more, or with an empty or longer id, fails as a request. An id the host does not know is ignored |

A client sends `push.subscribe` again, with the whole current `notify`, whenever a flag or a
pin changes while notifications are on; the host replaces the device's filters. The pinned set
leaves the device only in this request, only to hosts of the account (the rule above), is
stored with the subscription and removed with it, and is not returned by `push.list`. Only `failures` is decided by its own flag (`deliveryFailures`, off for a device that sent no `notify`); sign-in
and the other notice kinds are not filtered. An older host that does not know `notify` ignores it
and keeps sending everything. A request with a `notify` of the wrong shape fails as a request.
A launched agent that waits on a folder-trust answer for two minutes (`TrustWaitAfter`, documented here, not a setting) is told to the owner by the host
itself, once per launch, however often the question's `id` changes (it does when its words change, and on every look while its window can't be read in full): the `question` kind in the `needsYou` class, with host-built words (the agent's name, the machine's name, and "A launched session is
waiting for a folder-trust answer"), nothing the agent said and no folder, opening the machine's Needs you. It is not a new kind and not a planner: nothing
sends a tap, and a question answered or gone before any device was sent it is forgotten without a notice. No other startup question is notified, and a launch that first asks in its last two minutes of being followed, or is past the [listed cap](v1-launch.md#left-waiting-at-a-question) before its notice went, gets none. It follows the device's own `notify` filters for the `question` kind.
A device that filters a session's finished turns is still told when a question it was shown is no longer waiting: the host sends it the `resolved` notice, and drops a question not yet sent, when the turn ends.
A session watch digest (the `question` kind, `needsYou` class) is filtered **per notice** (#10081): a session waiting at a prompt counts as that session's `question`; a session idle with work, missing, or finished counts as that session's `finished` turn; a host notice keeps the digest's own `question` check. Each device's digest is built from only the notices it wants, so two devices can get different digests from one pass; a device that wants none of them gets no digest, and one already queued is dropped. A queued digest is rebuilt against the same filters before it goes. A passive digest (#10326: only finished or idle-with-work notices, no host notice) goes as the `finished` kind in the `done` class, silent, at normal urgency, titled "N sessions finished/idle"; any prompt, missing or host notice keeps it `question`/`needsYou`.

### `push.unsubscribe`

Request `data`: `{}` or `{ "endpoint": "…" }`. Removes this device's subscription, and the
one with `endpoint` if given (whoever holds an endpoint can already send to it). Result:
`{ "removed": true }`. A host that is offline when a device turns notifications off
learns it from the push service instead: it drops a subscription the service answers
404 or 410 for.

### `push.list`

Request `data`: `{}`. Result: the devices this host notifies, oldest first:

```json
{ "devices": [ { "device": "4f0e…", "name": "iPhone · Slipgates", "service": "web.push.apple.com", "since": "2026-10-28T04:22:43.182Z", "current": true } ] }
```

`current` marks the calling device. Endpoints are never sent back: one is a capability to
notify that device.

### `agent.lite.send` (own-agents messaging, #1351)

A credentialed agent on one host sends a signed own-agent envelope to another host on the
same account. Request `data`: `{ "envelope": "<base64url>", "text": "…", "killEpoch": 0 }`;
the envelope's `dataSha256` binds the exact UTF-8 text, which is at most 4096 characters. Result:
`{ "status": "delivered" | "refused", "code": "…", "request": "<uuid>", "killEpoch": 0 }`.
A receiver whose host has stopped lane delivery adds an optional `attention`, `lane delivery stopped: <journal|worker|pump-exception> since <UTC time>`,
to the acknowledgement of a request it judged; the outcome and `code` are unchanged. The sender keeps only that exact form, with `yyyy-MM-ddTHH:mm:ssZ`,
and passes it on as `attention` in the `agent.send` reply. Older senders ignore it.
A delivered acknowledgement may also carry `at`, the journal's terminal delivery time
as a UTC ISO 8601 timestamp. The sender preserves it in the local `agent.send` reply,
and `send` prints it in its single JSON result line. Reoffers keep the original journal
time, including after receiver restart; it is not the acknowledgement or retry time.
Non-delivered outcomes omit `at`. Older hosts and deliveries without a recorded time
omit it too: absence remains unknown, never replaced with the current time. Older
consumers ignore this additive field.
The sender turns that into exactly one outcome:

| Outcome | When |
|---|---|
| `delivered` | The receiver acknowledged delivery into the session. |
| `refused` | The receiver (or the sender, before signing) said no; `code` carries the reason, for example `notPeer`, `composerNotEmpty`, `malformed`. A failed credential is refused before anything is signed. |
| `undeliverable` | The relay reports the peer offline, or it is absent from relay presence. Text: "that machine is offline; nothing was queued". |
| `unconfirmed` | No acknowledgement within 10 s, the channel was lost, or the mode was switched off mid-send ("mode switched off"). The message may or may not have arrived. |
| `off` | Messaging is off or killed. No channel is opened. |

Each attempt uses a fresh request id. A resend is a new message and is never automatic.

### `agent.fleet.flags` (fleet flags propagation, #6873)

Host to host only, like `agent.lite.kill`: a present same-account host whose channel key hashes to its id, else `{ "applied": false }`.
Request `data`: the whole v1 fleet flags record, `{ "v": 1, "version": N, "messaging": "on"|"off", "relay": "on"|"off", "setAt": "…", "origin": "<32-hex device id>" }`;
anything else is an error and changes nothing. Result: `{ "applied": bool, "version": N, "origin": "…" }`, the receiver's record after.
Applied only when newer (higher `version`, then greater `origin`); never forwarded as such, and never lifts a kill
([fleet-flags.md](../design/fleet-flags.md#propagation-slice-1b)).

### Managing a machine

#### Remote lane-delivery configuration: contract only

The first protocol slice of [the no-RDP route](https://github.com/danswett/agent-bridge/issues/4834)
adds `RemoteConfigProtocol` argument validation only. **No receiver, capability,
config write, audit producer or client UI is enabled by this slice.** Existing
`manage.config.get/set` remain held, and the local pipe and LifecycleGuard
refusals are unchanged. The later route is a person's action, not an agent grant.

The reserved capability is `manage.config.laneDelivery`; operations are
`manage.config.read`, `manage.config.change`, `manage.config.undo` and
`manage.config.history`. Before implementing their receiver, require the existing
device-signed person-command verification over the relay, current remote-management
and read-only gates, bounded replay records, durable host audit and app-visible
one-step undo. Same-account presence, a role name or a valid argument shape alone
is never authority. Windows and PWA clients must show verified outcomes, not infer
success from submission.

Change and undo carry a `ManageCommand`; all inputs are inside its signed body's
`args`, with no `contentSha256` or session/question/shown target. The signed
`action` must match the operation. Parsers refuse duplicate, unknown and wrong-case
argument names. `revision` is a receiver-produced 64-character lowercase hex
SHA-256 revision of the configuration snapshot, checked again before commit.

| Action | Exact signed arguments |
|---|---|
| `manage.config.change`, set | `{ "key": "agentMessaging.laneDelivery", "revision": "<revision>", "operation": "set", "value": true }` (`false` is also valid) |
| `manage.config.change`, unset | `{ "key": "agentMessaging.laneDelivery", "revision": "<revision>", "operation": "unset" }` (no `value`, including JSON null) |
| `manage.config.undo` | `{ "change": "<nonzero canonical lowercase hyphenated UUID>", "revision": "<current revision>" }` |

Only the exact lane-delivery key is admitted. No prefixes, wildcards, arbitrary
values, trust settings, kill switches or grant changes are delegated.
`RemoteConfigChange.Value == null` means remove the explicit setting, not write
JSON null. A parsed change/undo is not a committed change or an authorization
receipt; storage, conflict handling and audit/undo execution are later slices.

#### Existing person management

**New (#801 slice A).** A person's phone, browser or Windows app restarts a machine's host, or
repairs the hooks of an agent that machine's installation set up, so nobody has to sign in to
it for either. The design record, with the open and answered questions, is draft
[#821](https://github.com/danswett/agent-bridge/pull/821); this section is the contract.

| Op | Request `data` | Result |
|---|---|---|
| `manage.get` | `{}` | `ManageState` |
| `manage.subscribe` | `{}` | `ManageState`, then a `manage.state` event with the `ManageState` whenever it changes |
| `manage.restart` | `ManageCommand` | `ManageResult` |
| `manage.hooks.repair` | `ManageCommand`; its body's `args` is `{ "agent": "copilot" \| "claude" \| "codex" \| "agency" }` | `ManageResult` |
| `manage.agents.set` | `ManageCommand`; its body's `args` names one or more of `enabled`, `launch`, `endWhenIdle`, `allowAllLaunch` (each `true` or `false`), `chiefRole` (a role name, or `null` to remove it), `chiefSession` (a session id to seat as the Chief, or `null` to clear the seat; [#10503](https://github.com/danswett/agent-bridge/issues/10503)) and `rolesSha256`; with `rolesSha256`, `data` also carries `roles`, the role catalog as JSON text | `ManageResult` |
| `manage.stop`, `manage.config.get`, `manage.config.set` | `ManageCommand` | `ManageResult`, always refused `needs-roster` until #55 |
| `manage.haToken.set` | `ManageHaTokenRequest`: `{ "command", "secret" }` | The same; the request is refused before it is read, so the secret is never parsed |

`ManageCommand` is `{ "command": SignedCommand }`: the [signed command](v1-transfer.md) a
person's device made for this machine, whose body's `action` is the op. It lives at most
**2 minutes** from `issuedAt` (a transfer's lives 10). The body's `args` and `contentSha256`
are signed with the rest (the MAC covers the whole body; the vector
`a-hook-repair-with-args` in [signed-command.json](vectors/signed-command.json)), and are
optional, so a transfer's bytes are unchanged. An action takes only the arguments it defines
(Connection, Q-C4 on #886): a restart none, a repair `agent` alone, neither a
`contentSha256`. Anything else is refused `bad-args`.

**Authorization.** Through the relay only: every `manage.*` op is refused on the local pipe,
whoever asks ([local-pipe.md](local-pipe.md)), so the #67 guard on `host.restart` is
untouched. The signer must be the device sending it, connected now, of kind `pwa` or `app`
(Connection, Q-C1 on #886), and not this machine's own app (the device id the app gave in
`host.relay.account`), which is refused `local-device` and may not read `manage.get` either.
**Until #55**, that kind is the one the device declared to the relay in its presence (as
`update.*` and folder trust read it; Connection, Q-C7): any device signed in to the account
can claim `pwa`. #55's roster binding replaces it with the kind the owner approved; the
bounds below are what hold until then. A machine with `permissions.remoteManage` off
([host-config.md](../host-config.md)), or read-only, offers none of it and refuses all of it,
reads included; the switch and read-only are looked at again just before a repair runs and
before a restart commits.

**Agent switches (Phase 1, [#6382](https://github.com/danswett/agent-bridge/issues/6382)).** So the
person sets every host in one tap instead of editing each `config.json`, a client sends
`manage.agents.set` to each machine, which writes only the keys named into its own file:
`enabled` to `agents.enabled`, `launch` to `agents.launch.enabled`, `endWhenIdle` to
`agents.endWhenIdle.enabled`, `allowAllLaunch` to `agents.inbound.local.launch.allowAllLaunch` (an absent
launch grant is made as `{ "workspaces": "approved", "permissions": "ask", "allowAllLaunch": true }`;
`false` with no grant writes nothing), and `chiefRole` to `agents.chiefRole` (`null` removes it), `chiefSession` to `chief-seat.json` beside `config.json` (the session's launch-recorded process this host seats as the Chief for `agents.chiefRole`, or a live session in an approved workspace whose launch record was lost, recorded as it is seated, never a one-shot or non-lead role (owner Dec 31, 2026 22:05 PT), audited `manage.chief.seat` before anything is written; `null` clears it), and `rolesSha256` to `fleet.roles`: the whole role catalog
travels beside the command as `data.roles`, JSON text of at most 48 KiB, and the signed `rolesSha256` (the SHA-256 of
its UTF-8 bytes, 64 lowercase hex) binds it to the press. A catalog without the hash, the hash without a catalog, or a
catalog that is not the one signed is `bad-args`; one that would not load as `fleet.roles` (`agent-bridge-host fleet roles`) is
`invalid-value`, and nothing is written. A
host offers `manage.agents` only while its agents section reads cleanly and `agents.restrictions` is
off; under its config lock it checks both again and refuses `unavailable` or `needs-roster`, writing
nothing. Unknown, repeated or missing arguments are `bad-args`, a wrong value `invalid-value`, and a
change that would add a problem to the file is `invalid-value` with that problem. Nothing to change
is `unchanged`. Done is told to the owner's other devices (Q-O3). It is a press like a repair:
the same signer, kind, `remoteManage`, read-only and rate rules, and the same Until-#55 bound
(Phase 1 already lets any device of the account launch, reply and stop). With restrictions on
(Phase 2, #6381) these settings stay at the machine.

**A restart** leaves only through #805's quiet lease ([host-lifecycle.md](../host-lifecycle.md)):
`TryAcquireQuiet`, then `AnnouncePlanned`, then `CommitDeparture`; refused at once
(`not-quiet`, `busy`, `announce-failed`, `changed`) when any step fails, never forced or
carried out later. It is refused `changed` when its quiet lease ran out before the commit (#885), and
while the #800 agent sign-in entrypoint is on,
since a restart cancels a pending sign-in (Connection, Q-C8). The owner's 2026-11-07 decision on
#1159 ("I need a way to force updates to happen from my phone ... I want to be able to accept the
temporary downtime of an update") supersedes "never carried out later" for an update a person
presses **Update now** for, and for nothing else: that press waits for its download and up to a
minute for the same lease, checks consent before durable acceptance and does not defer for
later session activity within its 15-minute consent window (#6513); after that it is kept but
leaves only a quiet machine (#6507), is still never forced past the lease, and has its own
allowance of 1 restart in 6 hours (owner, #1161), spent first, then counts against the same cap
below ([v1-update.md](v1-update.md#update-now-1159); the host's half built, the app's not yet).
At most **2 committed restarts
every 6 hours** per machine until #55 (`rate-limited`), and 3 presses of each kind per device
every 10 minutes. Once committed, the result is `accepted` with the planned-state
`transition`; the host settles its usage probes (#238), then hands over to its replacement
(#239); a stop that comes meanwhile wins, and no replacement is started. The new host reports `done` (with `tookSeconds`) or `failed` in `last`; a restart a stop won over is `failed` (`changed`), however soon the host is started again.

**A repair** runs only for an agent whose hook ownership record names this profile (else
`unavailable`), and is only ever Settings' Set up / Repair, never a removal. `done` or
`failed`, with `restartRequired`.

The owner's other devices get a quiet notice of each restart and repair (Q-O3): a `finished`
push of class `done`, silent, kept in the tray, naming the machine, what, and which device;
never a value. A restart waits up to 3 s for it to be sent before it leaves.

`ManageResult`: `{ "request"?, "outcome": "accepted" | "done" | "unchanged" | "refused" | "failed",
"reason"?, "detail"?, "restartRequired"?, "transition"?, "state"?: ManageState }`. An unknown
outcome reads as `failed`, an unknown reason as a refusal with its `detail`. A press sent again
gets its first answer and is never acted on twice. A refusal before the press is verified as a
person's carries no `state`.

`ManageState`: `{ "phase": "idle" | "restarting" | "repairing", "pending"?: { "request", "kind",
"by", "at", "transition"? }, "restarts": { "left", "nextAt"? }, "last"?: { "request", "kind",
"outcome", "by", "at", "reason"?, "tookSeconds"? } }`. `by` is the device's kind and short id
(`pwa 1a2b3c4d`). Vectors: [manage.json](vectors/manage.json).

## Notifications

A host with `push` notifies every subscribed device when one of its sessions needs the
person or has something to say, whether or not the app is open, the same moments
agent-ha-bridge notifies a phone through Home Assistant. While the person uses one of their
devices, it holds back a finished turn, and a question whose card a device in use shows
([While the person uses a device](#while-the-person-uses-a-device-1190)).

### Notification class (#913)

**New (#913).** One notification policy for every client: the host decides which tier each
session is in, and the Windows app, the PWA and Home Assistant follow it rather than rules of
their own (#253, #610, #754 and #764 were each one client's). The session carries its tier in
`class`, and each push the tier of what it says in `data.class` ([The payload](#the-payload)).

| `class` | Tier | The host sets it when (first match wins) |
|---|---|---|
| `fyi` | | `status` is `ending`: the person asked for the session to end |
| `needsYou` | Needs you: interrupts | a `question` is pending, the session's own or a delegate's (`waitingOn`), a form or an approval alike, one marked `answerAtMachine` included; or `attention` is present: `signInNeeded`, `error` (an errored turn) or `notResponding`; or `restored` is present with `cause` `crash` and nobody has acted on the session since its restore (no prompt since it, and no turn started after it). `restored` after a reboot or a host restart gives no class: those sessions are `needsYou` only through their own state |
| `done` | Done: waits | `status` is `idle` with a non-empty response of the main agent's own: `own.response` while `source.response` names a delegate, `response` otherwise (the same text a `finished` push quotes). Delegates still running in the `background` do not change it, as they do not hold back a `finished` push |
| `fyi` | FYI: never notifies | anything else: working, or idle (delegating or not) with nothing of the main agent's own said |

**A session restored after a crash (#780)** is `needsYou` from its restore (`classSince` is
`restored.at`) until the person acts on it: a prompt arrives after the restore (Continue, any reply,
or one typed at the machine), or a turn starts after it. It is also no longer `needsYou` for it once
`restored` goes (after 24 hours). After a reboot or a host restart its
`restored` gives it no class (Product on #975): its `class` comes from `status`, `question` and
`attention` like any other session's, and it is restored idle, so `done` if its last turn left an
answer of the main agent's own, else `fyi`. Neither changes the Needs you list, its count or the
badge, which follow ui.md; `class` is the notification tier only.

The wire names are the owner's tier names from #913 in this protocol's camelCase, as
`signInNeeded` is, so the spec, the code and ui.md say each tier with one word. They are short
because every session carries one.

`classSince` says when the session entered its present tier, the start of the episode, for the
reminder to count from; no client shows it. While `class` stays the same, `classSince` stays
what the host last sent, whatever changes under it: a delegate's question arriving beside the
session's own, one question answered as the next is asked, working and idle within `fyi`. It is
never worked out again per question, so a new question while the session is already `needsYou`
does not restart the reminder. When `class` changes, or the host sends a session for the first
time (after the host starts, or when it finds the session), it is taken from the fields that
put the session in the tier: for `needsYou` the earliest of `question.askedAt`,
`attention.since` and, for a restore after a crash, `restored.at` that are present, the oldest
thing waiting on the person; for `done` and
`fyi` it is `statusSince` (for `ending`, when the end was asked for). A snapshot, a list or a
resumed subscription carries the same `classSince` the host last sent; only a restart of the
host can start the episode again from those fields.

* **A state, not an event.** `class` says which tier the session is in now. A client alerts
  for a change it sees live: a session entering `needsYou`, or a new reason within it (another
  question `id`, another `attention.kind`), and entering `done` with a new `turnCount`. What a
  snapshot, a list or a resumed subscription gives it is not news, as a session already idle
  when the host starts is not. A push is decided by the host's rules below (once per question,
  once per finished turn, the 10-minute collapse) and carries its tier in `data.class`.
* **Delegates roll up.** A delegate never has a class of its own and never notifies on its own.
  Its question is its parent session's (`question` with `agent`, and `waitingOn`), so the parent
  is `needsYou`, and its notice keeps the session's tag and is titled
  "Delegate *name* asks · *title*", as now. A delegate's progress, its words, its error and its
  finishing never change the parent's class: only the main agent's own answer makes a session
  `done`, and an error in the parent's own turn makes it `needsYou`.
* **One notification per session, replaced in place, withdrawn when answered.** Every notice
  about a session shares its tag, `<machine id>:<session id>`
  ([Replacing and collapsing](#replacing-and-collapsing)), so a device shows at most one per
  session, the newer replacing the older, never stacked. When a session leaves `needsYou`
  because its question was answered (on any device, or at the machine) or its attention went, a
  client withdraws that session's notification. For a push, the host sends `resolved` to the
  devices that were shown the question, which replaces it silently ("no longer waiting"): Web
  Push must show something. A session ended with its question pending is `fyi`, and its
  question's notice is withdrawn the same way, with "· session ended".
* **The class is not the delivery rules.** Watch and Mute, the device in use, grouping a burst,
  the reminder after 15 minutes and agent-driven turns (#489's `userMessageFrom`, and `driver`)
  decide who is alerted for a tier, and how (ui.md §7.0). They never change the tier: a Muted
  session's question is still `needsYou`, and a turn an agent drove is still `done` (only its
  push is stopped). Mute still lets every approval and sign-in through, an approval marked
  `answerAtMachine` included: the person has to act, and its notice keeps "waiting at the
  machine". A host groups a burst of questions and sends the reminder in its pushes
  ([Bursts and the reminder](#bursts-and-the-reminder-913)); the rest is later #913 work.
* **Done is silent everywhere** (the owner's answer B), older clients and Home Assistant
  included. The host sends every `finished` push with `silent: true`, and a client also keeps a
  `done` notice silent whatever `silent` says, as a second safeguard. A Done notice still shows
  (on the lock screen, for a Watched session); it never interrupts.
* **The reminder** (ui.md §7.0 rule 5): once per session and episode, 15 minutes after its
  `needsYou` alert, and never repeated. A new question while the session is already `needsYou`
  replaces its notification in place and does not restart the reminder; answering everything
  ends the episode and cancels it. For a question, the host sends it as a push
  ([Bursts and the reminder](#bursts-and-the-reminder-913)). A client times its own only for
  what it alerts for itself from the session (a toast while the app runs, or `attention`, which
  has no push yet), counted from `classSince`, and adds none to a push.
* **Additive and optional.** An older client ignores `class`, `classSince` and `data.class`, as
  any field it does not know. A newer client reading a session or a push without them (an older
  host) keeps today's behaviour: the rules in [When a host notifies](#when-a-host-notifies), and
  its own. A `class` value it does not know, or one of the wrong type, reads as absent, so it
  keeps today's behaviour then too: read as `needsYou`, a newer host could interrupt people with
  something an older client can't explain. `class` changes only with the fields it comes from, and `classSince` only with `class`, so
  they never move `updatedAt` or send an upsert on their own, and the
  [session budget](#session-budget) never trims them.

**What a host classes today:** every session it sends, a session restored after a crash
included, and its `question`, `finished` and `signIn` pushes, and a `restored` push after a crash
(and, proposed, any `restored` that replaces a `hostGone`, [Host gone](#host-gone-970)).
Not by the host:
* **A machine offline unexpectedly (#805)**, which its host cannot say. Each client classes it
  `needsYou` from the relay's presence, once #269's grace period has passed, so a short drop
  never is. #805 owns the threshold.
* **A machine whose host is gone (#970, proposed)**, which its host cannot say either. The
  relay decides it ([host-gone.md](host-gone.md)): only after a departure the host didn't
  announce, with evidence the bridge stopped, and 5 minutes for #805 to heal it first. The
  relay then sends the host's pre-sealed `hostGone` notice if one was armed
  ([Host gone](#host-gone-970)), and clients show the machine's state (ui.md §6.14).

  **How the two sit side by side.** Neither replaces the other; each governs its own signal,
  and #970 changes nothing of #805's, its threshold included:
  * A machine **with `offline.gone`** is #970's. Its alert is the one `hostGone` notice (or
    `gone.alert`'s toast), at the `needsYou` tier: it interrupts, with the question sound, once
    per episode. A client doesn't class that machine again under #805's rule, so one departure
    never alerts twice, and the shared caps count it once. It is **not counted** in Needs you's N,
    its filter or the app badge, which count questions and approvals only (owner decision,
    2026-11-05; Product, #1022); its banner and its row line are how it shows.
  * Every other machine that is offline unexpectedly is #805's, as above: one that was lost
    without evidence the bridge stopped (a `timeout`, a machine switched off or asleep), and
    one whose planned reboot, restart or update didn't return (#805's no-return push,
    which #970 never sends). #970's pending window sends and shows nothing, and takes nothing
    from #805's rule while it runs. To keep "never alerts twice" true, #805's threshold for a
    machine lost with no plan is to be no shorter than `HostGoneAfter`; until SRE confirms that
    on #805, a machine #805 alerted before it became gone is the one open overlap.
  * A machine whose host announced its departure (#805's plan) is never #970's.

  `needsYou` here is the tier, the alert's strength, in both rules; neither makes a machine a
  member of Needs you's N. If #805 meant its classing to count a machine in N or the badge, that
  conflicts with the 2026-11-05 owner decision for every machine, and is for SRE to settle on #805.

`signInNeeded` pushes as the `signIn` notice of #800, at most once an hour per machine, agent
and account (ui.md §6.13). The rest of `attention` has no push of its own yet. Being `needsYou`,
it will push: an errored turn once per turn, its body's first line "`<machine>` · stopped: *reason*", a rate limit
or quota included. `notResponding` alerts **once per episode**: an episode is a stretch in which
the session is `needsYou`, beginning at `classSince`. If the session recovers and stops
responding again within 2 minutes, that is the same episode: its notification is replaced
silently, not alerted again. A recurrence after more than 2 minutes is a new episode and may
alert. Each episode gets the one reminder at 15 minutes, never repeated. Telling episodes apart,
and the reminder for `attention`, are the clients' to time; the host only sends `attention` and
`classSince`, and neither reminds nor groups what it does not push.
Home Assistant's notifications are to follow `class` too, `done` only for a Watched session, and
silently (ui.md §7.0; later #913 work).

### When a host notifies

| `kind` | When | Once per |
|---|---|---|
| `question` | A session has a pending `question`, still pending 2 s later. A question already pending when the host starts is notified too, as agent-ha-bridge's daemon does after a restart. Within a burst it goes in the `group` instead. Still pending 15 minutes after the session's first question notice of the episode, it goes once more with `data.reminder` ([Bursts and the reminder](#bursts-and-the-reminder-913)) | Question `id`, for the life of the session: further upserts, or the question briefly reading as pending again after an answer is typed, do not repeat it. The reminder: once per episode |
| `finished` | A session went from `working` or `waiting` to `idle` with a non-empty response of the main agent's own (a delegate's latest text does not count), and is still idle 3 s later. Not to a device that is on screen now, subscribed to the host on a channel whose [`sessions.focus`](#sessionsfocus) last said `"visible": true`, unless a question notice of that session is still on it (the `finished` replaces it). Nor, while the person uses any of their devices, to any of them, with the same exception ([While the person uses a device](#while-the-person-uses-a-device-1190)). Waiting on a sub-agent's question (`waitingOn`) counts if the main agent's turn was running when that wait began, or its own response changed from before the wait (for a session the host found already waiting, from what it read at startup): answering a delegate while the main agent stayed idle ends no turn. A turn that carries on within that (the person is at the machine) is not notified. A session already idle when the host starts is not news. A sub-agent finishing is never notified. Nor is a turn that ended on an error or a failed sign-in (`attention` `error` or `signInNeeded`): it is idle with the previous turn's answer still beside it, which a `finished` would quote as the new one's; one already due or held for the session is withdrawn while that attention lasts. A `finished` that would have replaced an answered question and does not go (withdrawn so, or refused by a device) sends that question's `resolved` instead to the devices still showing it, unless it is asked again | Finished turn: the same `turnCount` and response seen ending again is not repeated |
| `restored` | With `sessions.restore`: the host started again after a reboot or a crash took sessions with it ([What went](#hello)). Sent once every session it saw live is judged and those that died are restored, or 10 minutes after it started if some are still being judged then; not at all if none of them died. It says how many were restored and counts those offered, naming only the sessions that went mid-turn or with a question waiting and leaving the rest to Launch; sessions an earlier start already offered stay in `machine.restore` but are not notified again. To every subscribed device | Start of the host
| `resolved` | A question that was notified is no longer pending: answered anywhere, or the session ended. Sent only to devices that were shown the question, and not to the device that answered it with `session.answer` (it was there). A `finished` that follows within 2 s is sent instead. Also withdraws a `group` once none of its questions is pending | Question |
| `group` | **New (#913 rule 3).** A question of another session comes due within 30 s of one that went as itself, while that one (or one already grouped) is still pending: see [Bursts and the reminder](#bursts-and-the-reminder-913) | Burst |
| `failures` | **New (S2b of the push filters).** The machine's delivery lane dropped messages, or could not confirm a handoff, in the last 60 s window: `data.failures` is how many. One per machine per window, a count only (never a session, id or text), sent at the end of the window and only to a device whose `notify.deliveryFailures` is on, always alerting (a device in use is told too, and a count still waiting for a device is replaced by the next; a window no device wants leaves no count behind). It opens the machine; an older client reads it as a question and does the same | Delivery lane |
| `signIn` | **New (#800).** Sessions of the machine need sign-in: `attention` `signInNeeded`, except while its `recovery` is `pending` (signed in, waiting for the session to show it). Sent as soon as the first of them does, with no delay, to every subscribed device, on screen or not: a turn that ended on a 401 is `idle` with the previous turn's answer beside it, and nothing else tells the person every one of those sessions has stopped. Then again each hour while any still does, counted from when one reached a device, a restart of the host included (one that never went is made again by the next host). Once none does, one still waiting to be sent is withdrawn, and the next failure is notified at once. Never one per session, and never for an `error` or `notResponding` (ui.md §6.13): the row says those | Machine, agent and account, per hour |

A device is sent at most one `finished` per session every 10 minutes. One that follows sooner
waits until the 10 minutes are up, a newer one replacing it, and is sent only if the session is
still idle with no question then and the device is not on screen; a `question` or `resolved`
replaces it at once, as always. Answering or replying to the session from a device (with
`session.answer` or `session.reply`) ends this wait for that device: the person is waiting for the
turn they started. Agents that finish turn after turn on their own sent 88% of all pushes (#610).

#### While the person uses a device (#1190)

A device is in use while a channel of it subscribed
to the host last said in [`sessions.focus`](#sessionsfocus) that it is `visible`, with an `idleMs`
that puts its last input (the host's clock when it was received, less `idleMs`) under 2 minutes
before the push would go. Then:

- a `finished` goes to none of the person's devices, the one in use or any other, unless it
  replaces a question notice still on that device;
- a `question` (its reminder too) still goes, since the person may be in another session, unless
  a device in use shows its very card (`open` is its session and `openQuestion` its id): then it
  goes to none of them but a device still showing an earlier question's notice of that session,
  which it replaces. Its reminder still comes due 15 minutes on and is judged the same way;
- `resolved`, `group`, `signIn`, `restored` and `failures` go as before.

This is judged as each push goes, not when it was made, and no delay is added to wait for a
`sessions.focus`: one that reaches the host first wins. A device that never said, gave no
`idleMs`, or is hidden, is not in use, and is sent what it was before. Nothing already shown is
withdrawn for this. The host's log names each push held back so: `dropped=in-use`,
`dropped=card-on-screen`, or with `-elsewhere by=<device>` when another device was the one in use
([Notifications in the log](../host-config.md#notifications-in-the-log)).

A question answered before its 2 s are up is never notified. A notice that cannot be sent
because the host's relay connection is down is sent when it is back; a newer notice about
the same session replaces it first, so a device gets only the latest. A host sends at
most 20 pushes a minute (the relay allows 30 per account, across all its hosts) and holds
the rest, keeping only the latest per device and session, until there is room. A push
service answering 429 or 5xx is retried with backoff; 404 or 410 means the subscription
is gone, and the host drops it.

### Bursts and the reminder (#913)

**New (#913 host slice 2, rules 3 and 5).** Only questions and approvals (a delegate's included):
the items the Needs you list shows (ui.md). A `signIn` push is never grouped and keeps its own
hourly repeat; `error` and `notResponding` have no push yet, so a host neither groups nor reminds
them, and the `restored` notice is its own.

* **A burst groups** (rule 3). The first question goes as itself, after its usual 2 s and no
  later: nothing waits for a window. It opens a **30 s** window. A question of another session
  that comes due while the window is open, and while the first or one already grouped is still
  pending, does not go as itself: it joins the machine's one `group` notice, made when the second
  arrives (alerting, as a question does) and replaced in place, silently, as more join within the
  window or as they are answered. A device whose alerting group had not reached it when it was
  replaced (the relay down, the rate limit, a retry) gets the replacement alerting instead: each
  device hears a burst once. The first question keeps its own notice, which the group does
  not replace: it carries the approve or answer controls, and its session's later notices
  (`resolved`, `finished`, its next question) replace whatever its tag shows. A session whose own
  question notice is on devices is not grouped either: its next question replaces that. A
  question alone in its window, or one after it closed, goes as itself. The group counts the
  first question and those grouped while they are pending. Once none is, a `resolved` withdraws it
  from the devices it reached. A later burst while it is still out replaces it, and alerts.
* **One reminder** (rule 5). A session's first question notice of a `needsYou` episode, as
  itself or in a group, arms its reminder for **15 minutes** later. If the session is still
  `needsYou` then, with a question pending that was notified, that question's own notice goes
  once more, with `data.reminder: true`: the same title, body, tag, topic and `navigate`,
  alerting. It goes to the devices the first notice went to, each still subscribed under the same
  pairing; it is not grouped. It is cancelled when the session leaves `needsYou` (its question
  answered on any device or at the machine, or withdrawn) or ends, a reminder still on its way to
  other devices included: each is checked again as it goes. Never repeated: a further
  question in the same episode brings no second. Rule 4 (only the device in use alerts) narrows
  it later.
* **A restart of the host** loses a reminder still to come and an open window. The host notifies
  a question already pending when it starts, as always, which counts a new 15 minutes. Each goes
  as itself, never grouped, under its session's tag, so its answer withdraws it as any question's
  does, and none opens a window: they are not a burst, and the next live question goes as itself
  too. A group out before the restart is not withdrawn by the next host, and is replaced by the
  next burst.
* **An older client** reads `group` as `question`, an unknown kind. It names no session or
  question and opens the machine, so it shows the words and nothing to answer. It ignores
  `reminder` and shows the reminder as the question's notice again, replacing it in place.

### Host gone (#970)

**Proposed, not implemented.** The one notice a host writes for after it has gone. A host that
has stopped can't send anything, so while any agent in its sessions, a delegate included, is working or waiting it keeps a
sealed `hostGone` notice armed with the relay (`host-gone-arm`, [host-gone.md](host-gone.md#arming-the-notice-slice-3)),
one per subscribed device, and disarms it within 5 s of none being so. The relay sends it,
unread, only if the host goes without announcing it and isn't back within 5 minutes
([host-gone.md](host-gone.md#the-window-805-goes-first)). The relay never learns what the
sessions were doing; the host never claims more than it saw when it sealed the notice.

| `kind` | When | Once per |
|---|---|---|
| `hostGone` | Sent by the **relay**, sealed by the host in advance: the host went, unannounced, with any agent in its sessions working or waiting by its last arm (a delegate included, [host-gone.md](host-gone.md#arming-the-notice-slice-3)), and wasn't back 5 minutes later. Never for a machine that was simply off with nothing in flight, nor for a departure the host announced (#805's), nor while #805 is still restarting it | Episode. At most one alert an hour per machine and three a day per account, shared with #805's no-return notice: an episode counts as one alert when at least one of its notices was sent or its `gone.alert` was set, never when the caps suppressed it |
| `hostBack` | Sent by the **host**, live, once it has been back for 2 minutes and #780 has finished judging with nothing to restore, to the devices the relay said were sent `hostGone` (`host-gone-sent`), silently, replacing the `hostGone` in place. **Only if no `restored` notice went in this episode:** a return's `restored`, of any cause, replaces the `hostGone` instead (below), so the person gets one notice on return, never two | Episode |

* **Tag** `<machine id>:host`, and **topic** the first 24 bytes of SHA-256 of
  `agent-bridge-push|<machine id>|host`, base64url: a `hostBack` replaces the `hostGone`, and a
  phone that was offline gets the latest of the two.
* **One notice on return** (Creative and Connection, #1022). The relay sends `host-gone-sent`
  (`since`, `targets`, and the gone `tag` and `topic`) as soon as the host reconnects, with empty
  `targets` when its episode wasn't alerted; the host holds any `restored` push until it has it
  (at most 10 s). A `restored` notice of any cause ([When a host notifies](#when-a-host-notifies)),
  even one decided after the episode ended, then goes to each device in `targets` on the gone tag
  and topic, replacing the alert in place, and to every other device on `<machine id>:~restore`
  as today; no `hostBack` follows. On the gone tag it alerts at Needs you, never silently
  (`silent` absent, `data.class` `needsYou`, whatever its cause). Withdrawing it uses whichever
  tag it went on, which the host remembers per device until it is withdrawn; after that, nothing
  about the `hostGone` comes back ([host-gone.md](host-gone.md)).
* **TTL and urgency:** `hostGone` 6 h, `high`; `hostBack` 6 h, `normal`.
* **Payload:** `title` "*machine*'s bridge isn't running" (`hostBack`: "*machine*'s bridge is
  running again"); `body` "It stopped while sessions there were working or waiting on you."
  (`hostBack`: "You can reach its sessions again."), the words of ui.md §6.14. Sealed before the
  host went, so never a time, a count, a session's title or any agent's words. `navigate`: the
  subscription's `app` with `host` only, which opens that machine's tab. `silent`: absent on
  `hostGone`, which has the question sound; `true` on `hostBack`. `data.class` `needsYou` on
  `hostGone`, absent on `hostBack` (it withdraws rather than notifies). `data.machine` the
  machine's id; no `data.session` or `data.question`. `data.at` is when the host sealed it, not
  when it went: a client shows the notification's own time.
* **A client that doesn't know the kinds** reads them as `question`: with no session or question
  in `navigate`, it opens the machine with nothing to answer, as for `restored`.

### Replacing and collapsing

Every notice about one session on one machine shares:

* a **tag**, `<machine id>:<session id>`: the device replaces the session's notification
  in place. A `resolved` notice turns a stale question into "no longer waiting"; a
  `finished` one replaces the question it followed. A `signIn` notice's is
  `<machine id>:signin:<agent>:<first 8 hex of SHA-256 of the account>` (of the empty string when
  the host does not know the account), one per machine, agent and account, so its hourly repeat
  replaces it. A `group` notice's, and its withdrawal's, is `<machine id>:~needsyou`, one per
  machine. A `failures` notice's is `<machine id>:~failures`, one per machine, so each window's count replaces the last.
* a **topic** (RFC 8030 `Topic`), the first 24 bytes of SHA-256 of
  `agent-bridge-push|<machine id>|<session id>` (for `signIn`, `group` and `failures`, the tag's part after the
  machine id in place of the session id), base64url (32 characters; Apple refuses
  other lengths, spike S5 finding 6): the push service replaces an undelivered push with
  the newer one, so a phone that was offline gets one notice per session, not a backlog.

| `kind` | TTL | Urgency |
|---|---|---|
| `question`, `resolved` | 24 h | `high`, `normal` |
| `finished` | 6 h | `normal` |
| `signIn` | 6 h | `high` |
| `restored` | 24 h | `normal` |
| `group` | 24 h | `high`; `normal` when it changes silently or is withdrawn |
| `failures` | 6 h | `normal` |
| `hostGone` (#970, proposed) | 6 h | `high` |
| `hostBack` (#970, proposed) | 6 h | `normal` |

### The payload

What the host encrypts is a [Declarative Web Push](https://webkit.org/blog/16535/meet-declarative-web-push/)
message, which Safari 18.4+ shows without running the service worker, and which a client's
service worker shows from the same fields everywhere else:

```json
{
  "web_push": 8030,
  "notification": {
    "title": "Pick the session store",
    "body": "Laptop · waiting on you\nWhich database should the session store use?",
    "navigate": "https://danswett.github.io/agent-bridge/app/?host=53d1997f…&session=0f3c…&question=toolu_01",
    "tag": "53d1997f…:0f3c…",
    "lang": "en",
    "data": { "v": 1, "kind": "question", "machine": "53d1997f…", "session": "0f3c…", "question": "toolu_01", "at": "2026-10-28T04:22:43.182Z" }
  }
}
```

| Field | Notes |
|---|---|
| `title` | The session's `title`, or "Copilot session" (by agent) without one. A sub-agent's question (Question `agent`) is titled "Delegate *name* asks · *title*", with the sub-agent's `name` from `subagents` (cleaned as in [Subagent](#subagent); "A delegate asks · *title*" without one); it keeps the session's tag, so the newer of the session's and its sub-agents' questions replaces the older. `signIn`: "*Agent* on *machine* needs sign-in" (ui.md §6.13). `group`: "Needs you", never changed by its updates, and its withdrawal's too. At most 120 bytes `failures`: "Messages not delivered" (the machine is named in the body). |
| `body` | A first line naming the machine and what happened, then the text. `question`: "`<machine>` · waiting on you" ("waiting for your approval" for an `approval`, "waiting at the machine" for one marked `answerAtMachine`), then the question's `message` ("This session is waiting for an answer." if empty). `finished`: "`<machine>` · finished", then the first 880 characters of the main agent's own response (`own.response` while `source.response` names a sub-agent, else `response`), as agent-ha-bridge's preview, "…" if cut. `resolved`: "`<machine>` · no longer waiting", or "· session ended". `signIn`: "*n* sessions affected" ("1 session affected"); the title names the machine. `group`: "`<machine>` · *n* sessions waiting on you" ("1 session waiting on you" once the rest are answered); its withdrawal "`<machine>` · no longer waiting". Creative owns these words (#913, 6690989275). Never the account, a code, a URL or any of the agent's words. Whitespace runs are collapsed to one space for a lock screen. At most 1 KiB `failures`: "`<machine>` · *N* messages not delivered" ("1 message not delivered" for one): the count only, never a session, id or message text. |
| `navigate` | The subscription's `app` with `host`, `session` and, for `question` and `resolved`, `question`. `signIn`: `host` and `signin=<agent>` only, never `session` or `question` (#800 6646515428): an older client, which reads the kind as `question`, opens the machine and no question view or answer controls. `group` and its withdrawal: `host` and `needsyou=1`, built as `restored`'s (any `host`, `session` and `question` in `app` replaced), opening Needs you; an older client opens the machine. A client opens that machine and session, and the question ready to answer `failures`: the machine only, as for `restored` (`host`, never `session` or `question`). |
| `silent` | `true` for `resolved`, which replaces a question without alerting again, for a `group` changed in place after its first push, and for `finished`: Done never alerts (#913), so a client that predates `data.class`, and Safari's Declarative Web Push, which shows without the service worker, play nothing for it. Absent for `signIn`, which has the question sound (owner, 2026-11-04, ui.md §6.13) |
| `data.kind` | `question`, `finished`, `resolved`, `signIn`, `restored`, `group` (**new, #913**) or `failures` (**new, S2b**) (and, proposed, `hostGone` and `hostBack`: [Host gone](#host-gone-970)). A client reads a kind it doesn't know as `question`. A `group` has no approve or answer controls (#253) and no agent text (#263): `data.session` is empty, `data.question` absent, `data.sessions` its count; its withdrawal is a `resolved` with its tag, `data.session` empty. A `restored` notice is titled `<machine> restarted` (a reboot) or `<machine> · the bridge stopped` (Creative, #1022: "bridge", never "host", in copy; the built string changes in #970 slice 3), its body counts the sessions that went and names those mid-turn or with a question lost; its `navigate` has only `host` (the subscription's `app` with any `host`, `session` and `question` it carried replaced, not appended to; the rest of its query kept), its tag is `<machine id>:~restore` (proposed, #970: to a device that was sent a `hostGone` in this episode, the gone notice's tag and topic instead, [Host gone](#host-gone-970)), and its `data.session` is empty and `data.question` absent, so an app that reads it as a question (one from before `restored`, whose service worker adds no actions) shows these words and opens the machine, with nothing to answer |
| `data.machine`, `data.session`, `data.question` | The machine's device id, the session's `id`, the question's `id` (not for `finished`). Neither `session` nor `question` for `signIn`, which is about the machine |
| `data.agent`, `data.sessions` | `signIn`: whose sign-in it is (`copilot`, `claude`, `codex`), and how many of the machine's sessions need it. `group`: `sessions` only, how many sessions it stands for |
| `data.failures` | `failures` only: how many messages the machine's delivery lane could not deliver in the window, a whole number of 1 or more. Never a session, id or text |
| `data.class` | **New (#913).** The notice's [notification class](#notification-class-913): `needsYou` for `question`, `group` and `signIn`, and for `restored` after a crash; `done` for `finished`, never `needsYou` (a turn that ends with a question pending sends that question as its own `question` notice). Absent on `resolved`, which withdraws a notice rather than being one, on a `restored` after a reboot or a restart of the host (proposed, #970: except one that replaces a `hostGone` on its tag, which is `needsYou` whatever its cause), and from an older host, whose push a client handles as today. Unknown reads as absent |
| `data.reminder` | **New (#913 rule 5).** `true` on a question's one reminder ([Bursts and the reminder](#bursts-and-the-reminder-913)); absent otherwise. A client may word or sound it as a reminder; one that ignores it shows the question again |
| `data.at` | When the host sent it |

The JSON as encrypted is at most **3 KiB**: under RFC 8291's one 4096-byte record (3993
bytes of plaintext) and Apple's 4 KiB cap. The host cuts the body, then the title, never
mid-character, until it fits (`PushNotice.Fit` in C#). A client must show something for
any push, even an unreadable one: iOS revokes notifications from an app whose push shows
nothing.

### Privacy

Nothing a notice says reaches the relay or the push service (Apple, Google, Mozilla,
Microsoft) in plaintext. The host encrypts each push to the subscribing browser's own key
(RFC 8291, aes128gcm); the relay only adds its VAPID signature and forwards the
ciphertext to an allowlisted push service. They learn that a push of some size went to an
endpoint at some time, and the push's `Topic`, `TTL` and `Urgency` headers: the topic is a
hash, which names no session. The subscription's keys reach only the host, over the
end-to-end channel. The device shows the notice on its lock screen.

A relay is not trusted to tell the truth about who is in an account. In legacy mode,
a hostile one could present its own device as the account's, register a subscription
or open a channel and read `sessions.list`. This is a baseline exposure, not a safe
authorization model for scoped clients.

The default-off [trusted-peer floor](../host-config.md#trusted-peers-disposable-host-foundation)
also authorizes standing push access. Enforcing mode binds subscriptions to a full
person key, trust epoch and grant generation, and rechecks at enqueue, delivery and
retry. Revocation, expiry and reset remove unauthorized subscriptions and queued
notices; old subscriptions cannot be revived by reapproval. Enforcing startup drops
legacy subscriptions without that binding, requiring authorized re-registration.
A push already handed to its sender cannot be recalled. This host-only foundation
is for disposable evaluation, not production service enrollment.

## Types

### Session

| Field | Type | Notes |
|---|---|---|
| `id` | string | The agent's own session id: the Copilot session-state folder name, or the Claude or Codex session id |
| `machine` | string? | This host's `hello.machine.id`; absent from older hosts |
| `owner` | object? | `{"state":"unknown"}` until known; otherwise `{"state":"known","principal":"..."}`. Not inferred from the current driver |
| `pr` | object? | `{"state":"unknown"}`, confirmed `{"state":"none"}`, or `{"state":"known","number":...}` |
| `finished` | object? | `{"state":"unknown"}` until known; otherwise `{"state":"known","value":true\|false}`. Idle, merged PRs and closed-unmerged PRs do not establish this evidence |
| `agent` | `"copilot"` \| `"claude"` \| `"codex"` | Hosts send only these. A client reads anything else as `unknown` |
| `title` | string? | The session's name if it has one: Copilot's `workspace.yaml` `name` (a multi-line one, as an ACP session's whole first prompt, is a YAML block scalar read whole, never its `|-` header); for Claude, the session's set name (the last non-blank `custom-title` read: a person's rename, but a hook or a branch can write it too; the host cannot tell who wrote it. Past the skim byte limit a name in unread bytes is not found, and an older one can show), else Claude's own title (the latest `ai-title`; before any, the first `summary` record), which never replaces a set name; sidechain records name nothing. Otherwise the first user message. Cut to 240 bytes. Display text only: it is never the session's name in the fleet roster |
| `displayTitle` | string? | Person-set host-held display text, 1 to 120 UTF-16 code units; spaces allowed, otherwise no `Invisible.Is` characters. Invalid/non-string reads as absent. Clients show `displayTitle ?? title`; `title` is unchanged. Clearing removes the override. No transfer/resume carry or notification-text change in this slice |
| `cwd` | string? | Working directory |
| `repository` | string? | `owner/name`, if known |
| `branch` | string? | |
| `model` | string? | The model used for the latest turn, e.g. `claude-opus-5.5` |
| `effort` | string? | The agent's own effort option id for the running session (as in `v1-launch.md` `efforts`), when the host knows it: at most 64 characters, plain text. Absent rather than empty or too long; older hosts send none, and older clients ignore it (#1327). Absent means unknown, never a guess; a host with nothing to report leaves it out, and a patch changing only `effort` is a normal `session.patch` |
| `context` | string? | The agent's own context option id (as in `v1-launch.md` `contexts`, e.g. `1000000` or `long_context`), under the same rules as `effort`. Clients show it in Details after Model; a bare number is left out of the row, and a size such as `1M` reads `1M tokens` |
| `status` | `"working"` \| `"waiting"` \| `"idle"` \| `"ending"` \| `"errored"` | `waiting` exactly when `question` is present, unless `ending`. A lane error never changes session status or creates terminal-fault attention: unreadable, stale or nonempty composer evidence is not proof the session failed (#6566). `queueDeferral.laneError` retains the separate delivery problem for clients and stop recovery; delivery guards retain the underlying session state. Existing transcript error attention is preserved. `ending`: the host is ending the session (`session.stop`); it is removed once its process has gone, or shows its own status again if that fails. Unknown statuses read as `idle` |
| `statusSince` | time | When `status` last changed |
| `startedAt` | time? | Omitted when the host cannot prove the session start. Process birth, workspace creation, `statusSince` and subscription cursors are not substitutes, including across resumes and host restarts |
| `updatedAt` | time | When something a client shows last changed. Events that change nothing visible (hook runs, usage records, model internals) do **not** move it, so they never cause an upsert |
| `processId` | number? | The agent's process, when known |
| `transcript_bytes` | integer? | Session event-log file length in bytes, obtained from filesystem metadata only (#2739), never transcript contents or process memory. A measured empty file is zero; absence is unknown, never zero. Read on every pass and sent with any other change; a change of size alone is sent only once the file shrank or grew 1 MiB or more since the size last sent (#7703 P14), so it is never more than 1 MiB behind, and `transcript_observation` dates the size sent |
| `transcript_bytes_unavailable` | string? | Instead of a size when metadata cannot be read: `path-unavailable`, `not-found`, `not-a-file`, `access-denied`, `io-error` or `invalid-path`. No local path or exception text |
| `transcript_observation` | object? | With either result: `observed_at` (UTC time), `source: "file-size"`, `host_id` (this host's public machine id). Bound to this session's `id`. Optional for older hosts and identity-free local readers; clients may ignore all three fields |
| `activity` | Activity | |
| `question` | Question? | The question the agent is waiting on, if any |
| `driver` | `"person"` \| `"agent"`? | Who drives the current turn ([Driver](#driver)). Absent means `person`, and a host sends it only as `agent`. A client that does not know a value reads it as `person` |
| `driverPrincipal` | string? | With `driver` `agent`, which agent, when the host knows: at most 128 bytes, plain text, shown as secondary detail only. Absent otherwise |
| `subagents` | [Subagent](#subagent)[]? | The sub-agents the session started, at any depth ([design/subagents.md](../design/subagents.md)): running ones (`working`, `waiting`) first, newest start first, then the most recently finished. At most 20, and fewer if the [session budget](#session-budget) trims them. Absent when there are none. Finished ones stay until the session ends. Only Copilot sends them so far |
| `subagentsMore` | number? | Entries left out of `subagents`, by the host's limit or the budget. Absent when none are |
| `restored` | object? | Set on a session its host restored, idle, after a reboot or a crash (#780), once its window has been seen ready (never on one that may be asking whether to trust its folder), for that run of the host and at most 24 hours: `at`, `cause`, `midTurn` (it went while working, and no prompt has arrived since the restore), `questionLost` (a question was waiting in it) and, with `midTurn` only, `continue`: the words a client offers to send as an ordinary `session.reply` when a person presses Continue, with no more trust than any reply; the host never sends that reply itself. Hosts set `restored` on each session they restore ([What went](#hello)); after a crash, it makes the session `needsYou` until the person acts on it, and after a reboot or a host restart it does not change the session's `class` ([Notification class](#notification-class-913)). `midTurn` and `continue` go once a prompt arrives after the restore. A question the interrupted run left waiting is not shown as `question` (`questionLost` says it went) |
| `waitingOn` | string? | Status precedence rule 2: the id of the sub-agent whose question is `question`, while the session has none of its own. Absent otherwise |
| `attention` | [Attention](#attention)? | **New (#800).** What is wrong with the session that `status` cannot say: its agent needs signing in again, its turn ended on an error, or it stopped responding. Absent when nothing is |
| `queueDeferral` | object? | Host lane screen deferral: `reason` (`busy`, `composerNotEmpty`, `other`, `composer-unverified`, `foreign-draft`, `doorbell-parked`, `doorbell-width`), `since`, `oldestPendingAt`, `oldestAgeSeconds` at the last diagnostic update (at least once/minute while retrying), and `draftBlocked` after two continuous minutes of draft blocking. It also covers filed mailbox mail whose doorbell cannot ring yet, with `pendingCount` the unread mail; `doorbell-width` is an idle, empty box too narrow for the pointer (#10113). Optional `laneError` is `composer-unverified` or `foreign-draft`; `pendingCount` counts queued UUIDs and is omitted at zero; while parked, `oldestPendingAt` is the oldest remaining queued item and `oldestAgeSeconds` counts whole minutes. A parked error survives while the composer cannot be read and ends at the first positive empty observation, busy or idle, without waiting for the backlog to drain (#6806). Absent without pending deferred work or when the lane is disabled. Read-only; no input text or action authority. |
| `mailboxStuck` | object? | The host's mailbox hold standing past its stuck time (10 minutes, [doorbell-mailbox-delivery.md](../design/doorbell-mailbox-delivery.md)) while it holds this session's agent or system mail, untyped: `reason` (`reader-unproven`, `probe-unfit`, `mailbox-unfiled`, `doorbell-unrung`: filed mail whose doorbell a box that is not busy, but unreadable, holding text or too narrow for the pointer, has kept from ringing (#10113); another is shown without words), `held` (that mail now, at least 1), `since` (the hold's start). Absent otherwise, and from a host without the mailbox. Clients show it as Details' "Mail stuck" row, not while the machine is away. Host-local: the fleet roster does not carry it |
| `compactionCap` | object? | **New (#10391).** The host saw this session's transcript reach its compaction cap (15) while the session was listed and not ending: `count` (the compactions counted now, at least `cap`), `cap`, `action` (the last step the host has done: `reached`, flagged; `told`, an agent-driven session was sent host mail to write its handover and stop (a session a person drives is never told); `alerted`, the sessions holding a role `agents.compactionCapAlert` lists were sent host mail about it, on this host or through the role's relay seat on another; `alert-unrouted`, no session anywhere holds one, and the host log says which roles; later hosts may add more, and another is shown without words), `at` (when it first saw the cap) and `told` (an agent-driven session only: `false` while the tell has not been taken, and the lead is alerted anyway, saying so; `true` once it is; absent otherwise). The tell is retried until it lands. Kept by the host across restarts, so it is never recorded or acted on twice; a session first seen past the cap while ending is not flagged. Absent otherwise, and from an older host. Host-local: the fleet roster does not carry it |
| `class` | `"needsYou"` \| `"done"` \| `"fyi"`? | **New (#913).** The session's notification tier, which every client follows instead of its own rules: [Notification class](#notification-class-913). Absent from an older host; a client then keeps today's behaviour. A client that does not know a value reads it as absent |
| `classSince` | time? | **New (#913).** When the session entered its present tier, the episode's start, which the 15-minute reminder counts from. Kept while `class` is unchanged (a further question does not move it); on a change of `class`, for `needsYou` the earliest of `question.askedAt`, `attention.since` and, after a crash, `restored.at`, otherwise `statusSince` ([Notification class](#notification-class-913)). Present with `class`. Never shown |

A `doorbell-parked` deferral may include optional `blocker`, the first missing retirement proof
at the latest settlement check: `binding-unknown`, `idle-unknown`, `not-idle`, `composer-unknown`,
`composer-not-empty`, `transcript-unknown`, `sighting-unconfirmed` or `clear-window`.
Before a check it is `handoff-unconfirmed`; if the mailbox cannot open it is `mailbox-unavailable`.
`journal-uncertain` or `journal-damaged` overrides an older observation. Blocker changes preserve
`since`, release no input fence and are not delivery or retirement evidence. Unknown values
are diagnostic only. This detail is host-local; the fleet registry still uses its closed lane error.

The serving host samples transcript metadata on normal refreshes, resolving file links to their
target metadata. Size, availability or path changes publish a new observation, including partial
final lines and truncation. An unchanged result retains its last published observation time to avoid
timestamp-only event churn. This adds no content reads, cap enforcement or census policy.

**Status precedence** with sub-agents (first match wins): the session's own question
(`waiting`); a sub-agent's question (`waiting`, with `waitingOn`); the main agent's turn
running (`working`); the main agent idle with background agents or commands still running
(`idle` with `background`, shown as delegating); otherwise `idle`. Only the second is new,
and it was already `waiting` for a sub-agent's permission prompt before hosts said whose it
was.

An `unconfirmed` launch does not pin an active session's status: once its own transcript
has qualifying activity after launch began, the ordinary precedence above applies.
Startup readiness and its remaining reply refusals are defined under [`session.reply`](#sessionreply);
this is not a timeout or a change to launch/reply delivery confirmation.

### Phone sign-in (#800 slice 2, enabled per machine by #972)

`sessions.signin` is **off by default** and turned on **per machine**, by the machine's own
`config.json`: `permissions.phoneSignIn: true` ([host-config.md](../host-config.md#phone-sign-in)),
set from the Windows app's Settings ("Let my devices sign Copilot in on this machine", a
`host.settings` change over the local pipe, which an agent session may not make) or by
`agent-bridge-host config set permissions.phoneSignIn true` at the machine. It is read when the host
starts. A host advertises `sessions.signin`, and says `signIn: "phone"` on a session's
`signInNeeded` attention, only while it is on **and** the host has an adapter that can run for
that agent: today Copilot alone, on Windows alone, with Copilot's `.exe` found when the host
started. Off, or for another agent, `signin.start` and
`signin.cancel` return `refused` and no attention says `phone`. Devices cannot change the setting
yet; that waits for #801's settings path. The capability is offered only to a channel the
person authority below accepts: a device the machine's **device roster pins as a person's**. And
no attention says `phone` while the roster pins nobody (#972 slice 2), so no client offers a Sign
in every device would be refused; a client still offers it only with the capability.

**The person pin (#972 slice 2).** The pin is #55's signed roster entry
([device-approval.md](../design/device-approval.md)), read from the machine's verified copy of
the account's roster through one interface, `IPersonDeviceRoster`: `State` (`None`, `Ready`
or `Unreadable`), `Find(key, account)`, `Pinned(account)`, `StillPinned(device)` and
`Changed`. Trust's #55 slice A implements it on its verifier; until then the host's is
`NoPersonRoster`, which pins nobody, so **no device is offered sign-in on any machine yet**. A
device is pinned only when all of these hold (Trust's conditions on #972, 6700902097):

* the roster is `Ready`. `None` and `Unreadable` both pin nobody, and `StillPinned` is false on
  any doubt, a stale roster (device-approval.md §6.3) included;
* `Find` matches the channel's full static key and relay account, and its device id is that
  key's. The roster's own kind (`app`, `pwa` or `phone`, `RosterKinds.IsPerson`) and presence
  (`key` or `webauthn`) decide; **the channel's self-declared kind is never an input**;
* the device is past probation and confirmed (§3.4): one that isn't is not returned at all;
* the machine is not read-only, and, where `trustedPeers` enforcement is on, the channel's
  trusted-peer role is `person`. **A #402 trusted-peer `person` pin no longer opens sign-in**:
  it is still needed there for the channel to act at all, and never enough.

A grant is bound to the roster entry's `generation` and `add` hash, which change when the
device is removed or added again. `Changed` fires on every change, a removal heard from another
host included, and the host looks at every flow at once, as well as every 250 ms: a flow whose
device is no longer pinned ends `cancelled` and its code is purged, and a re-added device is a
new grant that never joins the old flow.

* `signin.devices {}` (capability `signin.devices`, **new**) returns who can sign an agent in on
  this machine, read-only: `{state: "none" | "ready" | "unreadable", devices: [{name, kind,
  platform, thisDevice?}]}`, from the same roster and the same rules, `thisDevice: true` on the
  asking device's own entry. Never a device id, key, generation or presence; the name and
  platform are the roster's (the enrollee's words), with control characters removed. Offered
  through the relay only, wherever `sessions.signin` itself is turned on (whether or not the
  asking device is pinned), and only to a `person` role where `trustedPeers` enforcement is on:
  `service` and `host` peers are refused it. A device shows it on its Machines page (ui.md §6.6);
  the app beside the host has the same in its status (`signInDevices`,
  [local-pipe.md](local-pipe.md)). Nothing adds or removes a device here: adding is #55's
  enrollment, and removing a single device waits for #55's Remove.

Copilot's adapter (`CopilotSignInAdapter`) runs the CLI's own `copilot login --device-code`,
unpatched, under Engineering's conditional approval (#800 6648319937): **the machine opens a
browser and copies the code**. There is no replacement OAuth client and no installed-CLI patch.
It runs `copilot login --device-code --host https://github.com --log-level none` (the CLI's
supported option, so login never writes its default debug log), with the host-resolved absolute
`.exe` (never a `.cmd` shim, which would need a shell), `COPILOT_HOME` set to the host's own
Copilot home, standard input closed (so the CLI's plaintext-storage question is answered no and
its keychain persistence and organization-policy checks stand), inherited token variables and
`COPILOT_DEBUG*` overrides removed by name without examining their values, and the process and
anything it starts in a Windows job that ends them together (a browser the login started fresh
closes when the flow ends). Both output streams stay in the
host process: standard error is drained and discarded by the runner, and standard output is
read only by the adapter, which turns the CLI's own lines into the private runner's frames:

| CLI line (1.0.105), in this order and nothing else | Frame |
|---|---|
| `To authenticate, visit <verificationUri> and enter code <userCode>` | `code`, with the URL and code checked as below |
| `Waiting for authorization...` | none |
| `Signed in successfully as <account>.` (printed only once the credential is stored and the organization policy allows it) | `done`, `persisted` and `policyAllowed` true; the account text is discarded |

Any other line, a line out of order or one over the runner's limits ends the flow `refused`,
without saying what it was; a nonzero exit is `failed`. The CLI prints no expiry, so the code's
`expiresAt` is the host's own 10-minute flow deadline, shorter than GitHub's 15-minute device
codes. Upstream follow-up for a no-browser, no-clipboard mode:
[github/copilot-cli#5358](https://github.com/github/copilot-cli/issues/5358).

The request/event contract is:

`account`, `signIn` and `recovery` are structured host metadata, never copied or inferred
from CLI prose, messages or displayed account strings. An account with no structured
identity remains absent. A requester can select a known identity but cannot supply one
to publish. The private adapter accepts no account/sign-in/recovery fields; unexpected
fields fail closed. Recovery values come only from the host's typed lifecycle.

* `signin.start {request: UUID, agent: "copilot", account?: string}` returns
  `{outcome: "started" | "busy" | "refused", flow?: UUID, reason?: string}`.
  The host resolves the effective credential-store identity from its own state,
  serializes that store, binds UUID receipts to target and authenticated device generation,
  and starts only after returning the response. A matching explicit request can reattach
  the same person key/generation and replay its unexpired code; a reconnect alone cannot.
  Terminal receipts precede active-failure validation, so the original requester can
  retrieve `signin.done` after real model proof clears attention.
  A nonterminal retry that can no longer attach (for example after a newer auth error)
  is refused immediately, not acknowledged as busy with no later event.
* `signin.code {flow, agent, userCode, verificationUri, expiresAt}` is sent only to
  explicit, still-authorized participants over their encrypted channels, never the
  session feed, hello, push, HA, transcript, log or a prompt. The code is uppercase ASCII
  `XXXX-XXXX` (letters/digits), and the URL must equal
  `https://github.com/login/device` byte for byte. No browser link supplied by a peer
  or near-match URL is accepted. A queued private event rechecks authorization at
  encryption, before spending a nonce.
* `signin.cancel {flow}` is accepted only from a participating person binding.
  `signin.done {flow, outcome, resumed, continue}` has constant outcomes
  `signedIn | expired | cancelled | failed | refused` and never carries private output.
  Cancel, expiry, revocation/G5 and shutdown purge the retained code and abort the
  contained helper. Slots/receipts, participants, output, waits and cleanup are bounded.
  Launch authorization is checked after source-state waits and again by the factory
  at the actual launch, including after any queue.
  Terminal overlay updates are best-effort and bounded: a stalled source cannot hold
  cancellation or cleanup hostage. A timed-out process cleanup stays quarantined until
  disposal actually succeeds.
  Send deadlines cancel the underlying encrypted send as well as its wait, including
  terminal delivery and receipt replay. Lifetime expiry reports `expired` whether the
  worker or sweep observes it first; explicit cancellation before expiry stays `cancelled`.
* A current roster **person** pin (above) is required, and, where trusted-peer enforcement is
  on, a `person` role too. A self-claimed kind is never an input. Service/host roles,
  removed/re-added roster entries, a roster that is absent, unreadable or stale, read-only G5
  machines and unapproved/default configurations get no capability.

The private runner accepts **adapter frames, not guessed Copilot console fixtures**:
one strict JSON line with exactly `kind: "code"`, `userCode`, `verificationUri`,
`expiresAt`, then a `done` line with exactly `kind`, `outcome: "signedIn"`,
`persisted: true`, `policyAllowed: true`, and successful process exit. Duplicate,
unknown, malformed/invalid-UTF-8, trailing or oversized output fails closed. The
adapter supplies `expiresAt` (above) and the runner caps it at the host deadline.
Stdout/stderr never enter the generic command runner or a logger; errors expose only
constant outcomes. The only concrete process factory is Copilot's adapter above.

`signin.done signedIn` sets **pending**, not recovered: `signInNeeded` remains until
the existing parser sees real main-agent model output after the latest auth failure.
Prompts, turn boundaries, CLI error notices and login/resume acknowledgements do not
clear it. An old callback cannot overwrite a newer flow/failure. Host-owned silent
recovery has the same checking → pending → model-proof contract and initiates no
device flow or approval. Its injectable evidence source is unavailable by default
and may accept **positive main-model evidence only**, for the same host-resolved
credential scope. There is no status provider, credential-file inspection or auth
probe. Even proof from another matching session only makes this session pending:
its own real main-model reply is required to clear its attention.
Dead-session resume/reload is an interface dependency on **#780 Host B**; the supplied
stub starts/types nothing and claims no resumed session ids, so `signin.done` lists none in
`resumed` or `continue` yet. No signed-in push is emitted. Ordinary "finished" pushes on an
auth failure are already suppressed (#845, with #841).

### Attention

**New (#800).** What is wrong with a session that its `status` cannot say, shown over the
status rather than instead of it.

```json
"attention": {
  "kind": "signInNeeded",
  "since": "2026-11-04T23:45:05.000Z",
  "agent": "copilot",
  "provider": "github",
  "message": "Copilot needs you to sign in again (401)."
}
```

| Field | Type | Notes |
|---|---|---|
| `kind` | `"signInNeeded"` \| `"error"` \| `"notResponding"` | A client reads an unknown kind as `error` |
| `since` | time | When it began: the error's time, or for `notResponding` the last event's |
| `agent` | `"copilot"` \| `"claude"` \| `"codex"`? | The session's agent, repeated so the per-machine roll-up and the push read the same way |
| `provider` | string? | `signInNeeded`: whose sign-in it is, `github`, `anthropic` or `openai` |
| `account` | string? | `signInNeeded`: the account, when the host knows it from metadata (the login the CLI reports), never from a token. Absent when unknown |
| `message` | string? | One plain-text sentence the **host composes** from `kind`, `errorClass`, `statusCode` and `provider` alone, at most 300 bytes: "Copilot needs you to sign in again (401).", "Copilot hit a rate limit (429).", "Copilot stopped with an error." **No part of the agent's own error text is ever in it** (#841): redacting arbitrary text never closed, and this field reaches every client and HA. A client may show it in Details, as text and never as a link; its row words come from `kind` and `errorClass` (ui.md §6.13) |
| `errorClass` | `"auth"` \| `"rate"` \| `"quota"` \| `"model"` \| `"network"` \| `"other"`? | `error`: what sort, from the agent's structured fields, never its wording. Unknown reads as `other` |
| `errorType` | `"query"` \| `"execution"` \| `"authorization"` \| `"session"` \| `"other"`? | Optional (#1844): the structured Copilot turn-error type, closed to these values; unknown reads as `other`, never raw text. Older hosts omit it; older readers ignore it. Display only, not a retry instruction |
| `retryAt` | time? | `error`: when the agent said it can be tried again (a rate limit, a quota) |
| `signIn` | `"phone"` \| `"machine"` \| `"unknown"`? | `signInNeeded`: `phone` when this host can relay the agent's own device-code sign-in to a person's device; `machine` only when the host knows it can be signed in nowhere else. Absent while not known; a host never sends `unknown`. A value a client does not know reads as `unknown`, which claims nothing: no sign-in from the phone is offered on it, and it is not said to be the machine's only |
| `recovery` | `"checking"` \| `"signingIn"` \| `"pending"` \| `"failed"`? | `signInNeeded`: the host is checking for a still-valid stored credential, a person has started signing in, the agent is signed in again and the host is waiting for the session to show it (`pending`), or the check found none (`failed`). Absent otherwise. Unknown reads as `failed` |
| `failure` | object? | Optional closed classification: `cause` and derived `disposition` (`transient` only for `emptyResponse`, otherwise `critical`). Causes: `unknown`, `emptyResponse`, `auth`, `quota`, `context`, `hostWedge`, `repeated`, `crashLoop`, `noProgress`, `unconfirmed`, `audit`, `exhausted`, `interrupted`, `cancelled`, `unavailable`. Unknown causes are `unknown`/`critical`, never arbitrary agent text. Display metadata, not permission to send |
| `autoRecovery` | object? | Optional, separate from sign-in `recovery`: `state` (`scheduled`, `sending`, `awaitingProgress`, `recovered`, `stopped`; unknown means `stopped`), `attempt` (integer; not range-checked by this contract), optional `nextAt`, `lastAt` and `stopCause` (the same closed causes). Older hosts omit both fields; readers ignore unknown fields. Copilot main turn-ending errors populate `failure`; automatic recovery runtime wiring remains a follow-up |
| `lastEventAt` | time? | The transcript's last event, including while `error` or `signInNeeded` is present (#1844); not `updatedAt`, which can change without an agent event. Older hosts may omit it |

* **`status` stays truthful.** A turn that ended on an error or a sign-in failure has ended, so
  the session is `idle` (or `waiting` if a question is pending), with `attention` beside it. A
  prompt sent while it still needs sign-in shows `working`, still with `signInNeeded`, until the
  agent answers or fails again. `notResponding` is a session still `working`. A client shows
  "Needs sign-in", the error's words or "Not responding" over the status, ranks it with the
  sessions that need the person, and never shows it as plain idle or with a stale age.
* **It goes**, and `session.patch` carries `"attention": null`:
  * `error`: when the next turn starts: a prompt or a turn start, not context the CLI adds within
    a turn (memory, a skill) or its own notice of the error.
  * `signInNeeded`: only when the model is seen answering, in a message of its own words or a
    tool it asked for, dated after the latest sign-in failure. A prompt, a turn starting or
    ending, a hook and anything the bridge typed are written whether the agent can reach its
    model or not, so none of them clears it: in #800's sample a session ended a turn between two
    sign-in failures 51 ms apart. A sign-in alone never clears it: once one finishes
    (`signin.done` `signedIn`, when `sessions.signin` comes) or a still-valid credential is found,
    it stays `signInNeeded` with `recovery` `pending` until that same evidence, and no newer
    failure, shows the session can reach its model. A host that did not read part of a long
    transcript (past its skim budget) keeps a failure it read before that part: bytes never read
    are no evidence. Only what it does read after them clears it, by the same evidence, and a
    newer failure there moves `since`.
* A change to it moves `updatedAt`. It is a few hundred bytes and never trimmed by the
  [session budget](#session-budget).
* **Older clients** ignore it and read the status, so a signed-out session reads as idle to them.
  The [`signIn` push](#when-a-host-notifies) reaches them all the same: they read its kind as
  `question`.

**What a host sends today.** Copilot only, from the `session.error` record that ends a turn,
read by its structured fields (#800's sign-in failures carry all three):

* `signInNeeded` (provider `github`) when `remediation` is `"sign_in"`, `errorType` is
  `"authorization"` or `statusCode` is 401;
* `error` for any other, with `errorClass` `auth` for status 403, `rate` for 429 and `other`
  otherwise, except while the session needs sign-in, which another error does not replace;
* nothing for an `errorType` of `"model_call"`, which the CLI retries within the turn, or
  `"hook"`, which ends nothing. A delegate's error is its own, not the session's.

`notResponding`, for any agent's session, from the host's own watchdog (#800 P0, part C): the
session is `working` and its transcript has had no event of any kind (a model call, a hook or a
delegate's tool counts) for **10 minutes**, or **30 minutes** while a tool, a delegate or a
background shell is running. A Claude Code or Codex delegate that is still working writes its own
transcript instead (Claude's beside the session's, Codex's a rollout of its own thread): its last
event there, read by its timestamp and never the file's write time, counts too, and one the host
cannot check (its transcript not found or unread, or more working than are listed) means the
session is never called not responding. `since` and `lastEventAt` are the time of the session's own last event. Not over a
question pending (the session is `waiting`) or another `attention`. It goes with the next event.
Copilot's sign-in failure is written as `assistant.turn_end`, then `session.error` a few
milliseconds later; read between the two, the session is briefly `idle` with no `attention`, which
is why a `finished` push waits 3 s and is withdrawn once the `attention` comes.

`message` comes from one table (`AgentErrors.Template`), with the agent's name and the status
code when it is an HTTP status (100 to 599):

| `kind` / `errorClass` | `message` |
|---|---|
| `signInNeeded` | "*Agent* needs you to sign in again (*status*)." |
| `error` / `auth` | "*Agent* was not authorised (*status*)." |
| `error` / `rate` | "*Agent* hit a rate limit (*status*)." |
| `error` / `quota` | "*Agent* has used up its quota (*status*)." |
| `error` / `model` | "*Agent*'s model returned an error (*status*)." |
| `error` / `network` | "*Agent* couldn't reach its service (*status*)." |
| `error` / `other` | "*Agent* stopped with an error (*status*)." |
| `notResponding` | "*Agent* isn't responding." |

For exactly `errorType: "query"` and the complete message
`"No response was returned. Send your message again to retry."`, the host recognises an empty
response only when `CopilotTurnErrors.CanRetry` accepts the data: property names must be unique,
and the only other fields allowed are `statusCode`, `remediation`, `code`, `status`, `error`,
`retryable` and `retryAfter`, each absent or null. Only then does it send its fixed template:
"Copilot returned no response. Sending your message again usually fixes it."
Any non-null extra signal (including `retryable: false`), unknown field (even null), or duplicate
property keeps the class template instead. Other errors also keep their class template;
no arbitrary agent text is copied.
Details shows optional Error type, Message and Last activity age. The new rows appear only for errors.

Copilot CLI follows the error that ends a turn with a notice of its own, an `assistant.message`
that starts "⚠️ Turn error:" and quotes the error's words. Those words can hold a credential, a
path or an address, so the host never shows them (#846). In `activity.response` (or
`own.response`) the notice reads "⚠️ Turn error: " followed by the same sentence as `message` for
that turn's error, or "Copilot stopped with an error." when no error was read before it in the
turn. Clients, HA and a `finished` push therefore never carry any of the agent's error text.

Claude Code and Codex send none yet: their records are read only once a real, redacted sample of
each has been captured. `recovery`, `signIn` (`phone`, [above](#phone-sign-in-800-slice-2-enabled-per-machine-by-972)),
the `signIn` notice and the `sessions.signin` capability are in place for Copilot; `account`, the
per-machine roll-up in `hello` and the `signedIn` notice follow in later slices of
#800; their shape is in [#800](https://github.com/danswett/agent-bridge/issues/800#issuecomment-6646501884),
and this section grows with each.
### Driver

Whether a person or an agent is driving the session: agent-ha-bridge's purple edge, drawn in
this project's clients as the violet diamond (ui.md §2.2 rule 7). A client keeps the session's
status glyph and words, adds the `driven-badge` diamond to the glyph, turns the glyph's active
colour (working, delegating) to the agent role, and puts the status words in agent colour, so a
session left under an agent's control still says so while it is idle. It says so in words too
("Driven by an agent"), never by colour or shape alone.

* **A turn is a prompt started.** An agent's turn finishing is not a new turn, so a session left
  with an agent stays the agent's while it is idle. A prompt that starts with nobody's input waiting
  for it, or after that input's 600 s lapsed, was typed at the machine, and is the person's.
* **A reply or a launch** made through the host shows the session as its sender's at once, and the
  next prompt to start within 600 s (for a launch, its opening prompt) is theirs.
* **An answer** continues the turn it was asked in: that turn is the answerer's from the moment it
  is delivered, and nothing is left waiting for the next prompt, which is whoever's it is. An
  answer typed at the machine is not seen as input, so it takes nothing back until the person's
  next prompt, as on agent-ha-bridge (#134).
* **Taken back** by the person: an answer or reply from any of the person's devices (or a press by a
  person on the Home Assistant card) shows the session as the person's at once. Each request does
  so once: a resend, which the host answers from the outcome it remembers without typing anything,
  takes nothing back, and nor does an answer or reply confirmed only after an agent's input
  arrived meanwhile, which came later.
* **Who is an agent.** Agents have no principal of their own on the pipe or relay yet (design
  §5.5; the pipe refuses them anything but reading, #44), so today the only agent principal a host
  sees is a press, answer, reply or launch on its Home Assistant cards made by an account listed
  in `homeAssistant.agentUserIds` ([ha-connector.md](../ha-connector.md)), or a reply-card publish
  that names `driver: agent`. `driverPrincipal` is `homeassistant:<user id>` for the account,
  or the publish's cleaned, unverified `sender` display label (not proof of identity). Once agents
  have their own principal (#45), it is set from theirs the same way.
* It is kept in memory, as agent-ha-bridge keeps it: a host that restarts, and a session that goes
  and comes back, starts again as the person's.
* A change of driver is something a client shows, so it moves `updatedAt` and sends an upsert. It
  is never trimmed by the session budget.

### Activity

**Turn attribution (#2145).** `kind` optionally marks the current prompt as `user` or
`scheduled`. `notice` optionally carries the latest system-notification turn in the
[history Turn format](v1-history.md#turn), with its own `id`, `kind: notification`,
prompt and latest nonempty response part. Its text never replaces `response`,
`own.response` or `responseTurn`. Empty/tool-only messages leave notice text intact.
A queued owner prompt changes `turn`, but the assistant cycle already running keeps
its reply target until the next `assistant.turn_start`. Older clients ignore these
additions. If the session budget cannot carry notice text, it retains the notice's
id, time and kind with `truncated: true`; clients fetch that turn from stored history.
After unread transcript bytes, an unattributed reply is carried separately as
`notice.kind: unknown`, with its own record id and `truncated: true`, never guessed
to be the owner's answer. The next known assistant cycle reestablishes attribution.

| Field | Type | Notes |
|---|---|---|
| `response` | string? (Markdown) | The latest assistant text, at most 16 KiB. When it's longer, the **end** is kept and `responseTruncated` is true. It may be a subagent's, including a background agent's while the session itself is idle, as on agent-ha-bridge's card; `source.response` then names it. `status`, `userMessage` and `model` are always the session's own |
| `responseTruncated` | bool? | |
| `reasoning` | string? | The latest reasoning text, at most 4 KiB (the end is kept). Like `response`, it may be a subagent's; `source.reasoning` then names it |
| `currentTool` | ToolCall? | The tool running now, while `working` |
| `history` | ToolCall[]? | Only in `session.get`: the latest 50 tool calls, oldest first |
| `userMessage` | string? | The latest user message, at most 2 KiB |
| `userMessageFrom` | `"person"` \| `"schedule"` \| `"agent"` \| `"other"`? | **New (#489).** Who wrote `userMessage` when it was not the person typing: `schedule`, a prompt the agent's own scheduler sent; `agent`, one another agent sent, including a reply an agent sent through the bridge (`driver: agent` for the turn it started); `other`, anything else that is not someone typing. Absent means the person, and so does `person`. An unknown value reads as `other`, never as the person's. Absent whenever `userMessage` is |
| `userMessageLabel` | string? | **New (#489).** A short plain-text label for a `userMessageFrom` that is not the person's, at most 64 bytes: a schedule's number (`"4"`, shown as "Scheduled prompt · #4"). Absent whenever `userMessage` is. A relay message from an agent (#1365) is typed into the session behind a line `[Slipgates · from an agent on <machine> · session <id> · request <id> · not typed by your user]`. A host that verified the sender sends it as `agent` with the sender's label, and a client takes the attribution from `userMessageFrom` and `userMessageLabel` alone: a header typed by a person stays that person's text, never an agent's. Only when a host sends neither field and the text begins with exactly that line, a client draws a neutral "Unverified sender" disclosure with the full text kept, never as the agent's ([agent-principals.md](../design/agent-principals.md)) |
| `turn` | string? | **New (#292).** The id of the latest turn, which `userMessage`, `reasoning`, `currentTool` and `question` belong to: the same id [`session.history`](v1-history.md#live-turns-and-history) gives it, so a client merging live activity with history pages draws it once. Absent before the first prompt, when the host could not read where the latest turn began, and after a record that may have started a turn but could not be read, until the next readable prompt. Never trimmed by the session budget |
| `responseTurn` | string? | **New (#292).** The id of the turn the main agent's own latest reply (`own.response`, else `response`) was written in: `turn` once the latest turn has replied, an earlier turn's until then, so a client never draws the last turn's reply under a new prompt ([v1-history.md](v1-history.md#live-turns-and-history)). Absent with no such reply or when its turn is not known. Never trimmed |
| `responseId` | string? | Optional (#2667, #3649), Copilot and unambiguous Claude/Codex replies: the latest main reply's `session.history` response-part id (record hash plus part index). Different ids retain successive replies within one turn; the same id updates one streaming slot. Stored parts replace that slot by id, without duplicating it. A Claude reply whose text grew across a thinking block, a tool or a notice (one message) keeps its first part's id. Absent with no known reply or ambiguous identity, such as the first message of a window that opens mid-turn ([rules](v1-history.md#live-turns-and-history)); unidentified Codex records and older hosts keep the legacy single-live-reply fallback, which updates only an id-less last part: a reply with no id after an identified one starts a new part on the client and never rewrites that one (#3649). Older clients ignore this field and keep reading `response`/`own.response` unchanged |
| `responseRef` | string? | Optional (#4245; #2667, #3649), Claude: an opaque token derived from the latest main reply's message identity, so a host restart or bounded reread inside a composite gives the same ref even when its first record is outside the window. Without a message identity, it is derived from the record alone, independent of tool/question deduplication and history-part indices. Its form is a 16-character base64url hash (only `A-Z a-z 0-9 - _`), or, when neither identity is available, a random 32-character hex token that is not stable across a host restart (the same reply could then show twice, never be lost). A client treats it as opaque and compares it for equality only. It is equal only across updates of one reply (one that grew across a thinking block, a tool or a notice keeps its first ref) and different for the next reply, **whether or not `responseId` is present**: the host cannot always say which history part a reply is (an unreadable record, a skipped head, the first message of a window that opens mid-turn) and then sends no `responseId`. A client with no `responseId` uses it only to tell a new reply (a new live part) from an update of the last one (that part, in place); it reads nothing else in it and never infers a boundary from the text (#2667). Equality only. An id always wins. A client that sees no `responseRef` (an older host, or an agent that does not send one) keeps the legacy single-live-reply fallback exactly as described for `responseId`; older clients ignore the field |
| `turnCount` | number? | User prompts whose turn has finished: the prompts sent, less one while a turn is still in progress (`working` or `waiting`). Not the agent's own model rounds: Copilot writes `assistant.turn_end` after every round of tool calls, and those are not counted |
| `compactions` | number? | Context compactions so far |
| `background` | Background? | Work the session started that is still running after its own turn. Absent when there is none |
| `source` | `{ "response"?: string, "reasoning"?: string }`? | Which sub-agent wrote the top-level `response` and `reasoning`, each on its own, by its `subagents` id: a main-agent reply can sit beside a delegate's reasoning. A field left out is the main agent's own. Absent while both are. Older clients ignore it and keep the last-writer-wins text |
| `own` | `{ "response"?, "responseTruncated"?, "reasoning"?, "at"? }`? | The main agent's own text for each field whose top-level text is not it: one `source` names a sub-agent for, or one that is absent while the host has the main agent's from the part of the transcript it only skimmed (a host starting after delegates filled what it parses). 16 KiB and 4 KiB, the end kept, as above; `at` is when the main agent last wrote either. A field `source` names but `own` lacks means the main agent has none, unless `own.responseTruncated` is set, which means the [session budget](#session-budget) dropped its response. So a newer client shows, for each of `response` and `reasoning`, `own`'s when `source` names an agent for it, otherwise the top-level one, or `own`'s when that is absent; and never shows a delegate's words as the main agent's. Absent when it would be empty |

### Background

`{ "agents": 2, "shells": 1 }`. Present only while at least one is above zero, and then
both are sent.

| Field | Type | Notes |
|---|---|---|
| `agents` | number | Background agents still working: Copilot `task` agents started in background mode, including one woken again by a later message, at any depth. One between runs (a `subagents` entry `idle`) is not counted, except that a run which ended while its starter has not yet taken its end notice (Copilot `agent_idle`) still counts for up to 2 minutes (`Limits.BackgroundNoticeOwed`), so the session does not read `idle` between its agent finishing and the starter taking the result |
| `shells` | number | Background shell commands still running: started async, or started sync and left running in the background. A shell counts from its latest start or "still running" mark, from the session's current process only, and stops counting once that mark is 4 hours old. Copilot refreshes a mark each time it says the command is "still running"; **Claude Code writes no such mark, so a Claude command is never refreshed and stops counting 4 hours after its start, running or not** (`Limits.BackgroundShellStale`): one whose end the transcript never shows would otherwise keep a finished session out of `idle` for ever, and a stuck reader still clears the same day (#1108, #1396). The host drops it only when both clocks agree: the wall clock against the mark, and the host's own monotonic clock against when it first saw that mark, so a clock step (a resumed VM, a time sync) can never end a running shell and a host that starts late counts it until it has watched the limit pass itself; nothing is written to the transcript. **Risk, accepted:** a command that runs silently for more than 4 hours, with no new start or "still running" mark, stops counting and its session reads `idle`. The host adds no process check (a transcript holds no shell process id), and an agent's End still needs the launcher's or Quality's attestation; what a person's End then stops is the person's decision. **What stays unaged:** the shown, relayed and busy-checked `background` is aged, but an AGENT's End (`StopService`, the `person-required` rule) still reads the host-only, never-sent `Session.BackgroundUnaged` and refuses a session holding a shell that merely aged out, so a command that still runs is never ended by an agent as idle |

**`status` is unchanged by it.** A session whose own turn has ended is `idle`, truthfully;
`background` says why it is not finished. A client shows a session that is `idle` with
`background` as **delegating**: the `delegating` glyph, and the status text of
[ui.md](../design/ui.md) §2.2 rules 4, 5 and 8 ("Delegating to 2 agents", "1 background
command"). An older client ignores the field and shows `idle`, as before. A change in
either count is something a client shows, so it moves `updatedAt` and sends an upsert.
Counts are never trimmed by the session budget.

### Subagent

One agent the session started, from `subagents` ([design/subagents.md](../design/subagents.md)
§2). The UI calls it a *delegate*.

| Field | Type | Notes |
|---|---|---|
| `id` | string | The agent's own id (Copilot's `agentId`) |
| `parent` | string? | The `id` of the sub-agent that started it; absent when the main agent did. A client lists it under its parent |
| `kind` | `"background"` \| `"task"` | `background` runs past its starter's turn and can be woken by a message; `task` is part of its starter's turn. Unknown reads as `task` |
| `name` | string? | Its label: the starter's description of the job, else its display name, else its agent type. An agent chooses it, so the host cleans it ([design/subagents.md](../design/subagents.md) §6): no control, bidi, format (zero-width, BOM, tags) or other default-ignorable characters, whitespace collapsed to single spaces, at most 60 characters and 120 bytes (cut with `…`), and `Delegate “<name>”` for one that reads as "Main agent". Absent when nothing is left. Clients still clean it themselves |
| `task` | string? | The prompt it was given, at most 512 bytes, the **start** kept |
| `model` | string? | Its own model, never the session's |
| `status` | `"working"` \| `"idle"` \| `"waiting"` \| `"ended"` | `waiting`: a question of its own is pending. `idle`: a background agent between runs, which a message can wake. `ended`: it can never run again (a task agent done, its own abort or failure, or the session's CLI exiting). Unknown reads as `idle` |
| `outcome` | `"done"` \| `"failed"`? | With `idle` and `ended` only: how its latest run went, for the `done` and `failed` glyphs (ui.md §2.1). Absent when the host never saw it end (only its start was read, or its CLI was replaced). Unknown reads as `done` |
| `startedAt` | time? | When it first started |
| `endedAt` | time? | With `idle` and `ended`: when its latest run ended |
| `line` | string? | Its latest response or reasoning, whitespace collapsed, at most 300 bytes, the **end** kept. A `line` changing alone does not move the session's `updatedAt` or send an upsert; the latest arrives with the next change, or from `session.get` |
| `currentTool` | ToolCall? | Its running tool, while `working` or `waiting` |
| `shells` | number | Background commands it started that are still running, while it runs. They count here and never in the session's `background.shells` (agent-ha-bridge#261) |
| `response`, `responseTruncated`, `reasoning`, `history` | | `session.get { id, agent }` only |

An entry starting, ending, or changing `status` or `outcome` moves the session's `updatedAt`.
A woken agent is the same entry working again, never a new one.

### ToolCall

| Field | Type | Notes |
|---|---|---|
| `id` | string | The agent's tool call id |
| `name` | string | Tool name, e.g. `powershell`, `edit`, `Bash`. A headless session's call (read over ACP) has no tool name, so it is the call's ACP `kind`, e.g. `execute`, `read`, `edit` |
| `summary` | string? | One line for display: the tool's `description` argument if it has one, else a short form of its main argument. At most 200 bytes. In history it is never a shell command (#10512); a headless session's call has one only from its `description` argument (#10499) |
| `status` | `"running"` \| `"done"` \| `"failed"` | |
| `startedAt` | time | |
| `endedAt` | time? | |

Tool arguments and results are **not** sent in this slice. They can be large and
sensitive, and no client view needs them yet.

### Question

What an agent is waiting for. The forms from all three agents map onto this one shape.

| Field | Type | Notes |
|---|---|---|
| `id` | string | The id of the tool call that asked it, or for a Copilot permission prompt `<requestId>#<digest>` ([Copilot permission prompts](#copilot-permission-prompts)), or for a Codex approval its hook recorded `<DecisionId>#<digest>` (#958). Either digest covers what the question shows, so different content is a different id. Clients treat every id as opaque. It stays the same while the question is pending |
| `kind` | `"form"` \| `"approval"` | `approval` is a permission prompt with fixed choices (Codex approvals, Copilot and Claude permission prompts). It always has exactly one `choice` field, named `decision`, with the options `approve` ("Approve once") and `deny`, so a client can style them. An answer to one is `{ "decision": "approve" }` or `{ "decision": "deny" }` |
| `message` | string (Markdown) | What the agent wrote, at most 8 KiB |
| `input` | string? | **Sensitive.** For an `approval`, the call it would run, as the agent wrote it (a command line, a file edit), at most 8 KiB. Additive: absent on older hosts and on every question no host fills it for yet. Only the person on their own surfaces gets it: the app and the host CLI on the machine without an agent credential, and the person's own app, PWA or phone over the relay. Home Assistant, notifications and logs never do; the host strips it, and printing a question shows only its length. Agents, credentialed or untraced callers, another host or the fleet tools and agents on it, and a service device never get it. It is never written to disk (no session store, snapshot, journal, diagnostics, crash or feedback report, or debug dump), so after a restart it is absent: a client says the input is not available, and the approval still waits for the person. A client that cannot show all of it offers no Approve. A non-string `input` drops the question (strict). When the budget cuts `message` it drops `input` too and sets `truncated`; so does a client that reads one over 8 KiB |
| `fields` | Field[] | In order. Empty for a plain message |
| `askedAt` | time | |
| `truncated` | bool? | The host had to cut `message` (and drop `input`) or drop `fields` to fit the budget. A client shows what it has and says to answer at the machine, or, when the host offers `sessions.question`, fetches it whole with [`session.question`](#sessionquestion) and answers it naming its `digest` as `whole` |
| `answerAtMachine` | bool? | No host can answer this prompt from another device: a Copilot permission request of a kind no host drives (or any, on a host without `sessions.approve`), a Claude permission prompt, a Codex approval seen only in its rollout or already typed into once, or a Copilot permission request listed while others wait that the host cannot tell from them on the session's screen ([Copilot permission prompts](#copilot-permission-prompts)). That last can clear under the same `id` once it can be told apart, so a client reads the flag afresh on every update rather than once per question. It still has its fields, so a client can say what it asks, but a client shows no controls for it, says to answer it at the machine ("Waiting on you · answer at the machine", ui.md §2.2), and a `session.answer` for it is `refused` |
| `answerAtMachineReason` | string? | Optional, display-only reason, not an answering capability. `"shape"` accompanies `answerAtMachine: true` only for a Copilot `ask_user` with no fields after reading its schema, or with a present, non-null `choices` (the legacy format, including an empty list or blank string beside a valid schema). PWA and Windows cards then show "Answer at the machine · *machine*" followed by "This kind of question can only be answered at the machine.", both in Needs you's text colour and accessible reading order, without a live region. Absent, malformed or unknown reasons keep the client's existing single line; clients never infer a reason from fields. Read afresh on every update, even with the same question `id`. Row status, attention, HA wording, `otherUnavailable`, delivery refusals and answer guards are unchanged |
| `escaped` | object? | An approval the host showed any character of as an escape: `shown`, `marks` and `approve` ([Escaped approvals](#escaped-approvals)). Approve on it takes the escaped-command confirmation; Deny does not. Neither goes when it is also `answerAtMachine`, as one listed while other Copilot permissions wait usually is ([Copilot permission prompts](#copilot-permission-prompts), #690). Absent when nothing was escaped |
| `agent` | string? | The sub-agent that asked, by its `subagents` id, when it is not the session's own question (`waitingOn` names it too). A Copilot permission prompt is the CLI's one dialog whoever asked, and is answered the same way. A sub-agent's `ask_user` is always `answerAtMachine`: delivery types only into the main agent's, so nothing proves where the keys would land. And while a permission prompt or a sub-agent's question waits beside it, the session's own Copilot `ask_user` is `answerAtMachine` too, since the CLI may be showing the other one; a host also checks the transcript for a pending permission prompt just before typing an answer |
| `waiting` | int? | How many permission prompts the session has waiting, this one included, when more than one is (#690). Copilot asks one for each of a batch of parallel tool calls and shows them one at a time; the host lists the earliest still waiting, so this is always the first of them. A client says so ("1 of 4 permissions waiting"). The next comes as a new question with its own `id` once this one is answered, so an answer to this one never reaches it. Absent with one |

### Field

| Field | Type | Notes |
|---|---|---|
| `name` | string | The key an answer will use |
| `title` | string? | |
| `description` | string? | |
| `type` | `"choice"` \| `"multi"` \| `"boolean"` \| `"text"` \| `"number"` | `choice` takes one of `options`, `multi` any number of them |
| `options` | Option[]? | For `choice` and `multi` |
| `allowOther` | bool? | `choice` and `multi` also accept free text |
| `otherUnavailable` | string? | A reason code: the agent offers Other here and this machine can't send it yet ([Answer reasons](#answer-reasons)). Only where `allowOther` is not `true`. Display only: a client shows Other disabled, with the reason's sentence; it never enables Other or changes what an answer may hold |
| `default` | any? | |
| `required` | bool? | |
| `constraints` | FieldConstraints? | What the agent's schema allows of the value (#766). Absent when it says nothing a host checks |

### FieldConstraints

A Copilot `ask_user` field's JSON Schema constraints, for the input it draws: bounds for a
`number`, length, pattern and format for `text`, how many may be ticked for a `multi`. Copilot
CLI checks none of them on that form and records whatever is typed, so a host checks the answer
against them (`Answers.Check`, and again on what it would type) and `refused`s one outside
them before any key. A client may check them first; one that cannot read them sends the answer
and lets the host refuse it. Not strict: a reader that cannot read them reads the field without.

| Field | Type | Notes |
|---|---|---|
| `minimum`, `maximum` | number? | Inclusive bounds |
| `exclusiveMinimum`, `exclusiveMaximum` | number? | Exclusive bounds |
| `multipleOf` | number? | Greater than 0 |
| `integer` | bool? | The value is a whole number (the schema's `"type": "integer"`) |
| `minLength`, `maxLength` | int? | In UTF-16 code units, as JavaScript counts them |
| `pattern` | string? | An ECMAScript pattern, as `new RegExp(pattern)` reads it: no flags, unanchored. At most 1,024 characters |
| `format` | string? | `email`, `uri`, `date` or `date-time`, checked as Copilot CLI does (`^[^\s@]+@[^\s@]+\.[^\s@]+$`; `^https?://.+`; `YYYY-MM-DD`; `YYYY-MM-DDTHH:MM` with optional seconds, fraction and offset `Z`, `z`, `±HH:MM` or `±HHMM`), dates as real dates. Other formats are not carried |
| `minItems`, `maxItems` | int? | How many options a `multi` takes |

Numbers are compared exactly as written, never as doubles; a host carries only bounds a
JavaScript client holds exactly. Text is checked unless it is empty (`""`, no answer); text of
only white space is checked like any other. It is checked both as typed and as trimmed with
JavaScript's `trim()`, and refused if either form breaks a length, `pattern` or `format` limit:
Copilot CLI's form passes text on as typed, but a trim where it is recorded is not ruled out,
and `"  ab"` is 4 characters typed and 2 trimmed. A host checks the text it would type, line
breaks flattened. A field whose constraints a host cannot check exactly (a bound JavaScript would
hold as another number, a length that is not a whole number, a pattern it cannot read as
JavaScript does, or patterns past the 250 ms one question's patterns share), or whose pre-filled
default breaks them (checked so too), makes its question `answerAtMachine`. So does a `text`
field, required or not, whose pre-filled default is blank (non-empty, but blank as above, or
nothing but what shows as nothing, as free text is judged: `"\u200B"`, `"\u2800"`, `"\u0301"`):
that default is the only answer it can be given from another device, a client leaves blank text
out of an answer, and a required field's is refused as blank. A default with something visible
in it, such as `"a\u200Bb"`, is answered as usual. So does a `text` or `number` field
whose pre-filled default no answer can match: a `text` field's that is not a string, holds half
a surrogate pair (a client sends it as U+FFFD) or is longer than `text` takes (16 KiB), a
`number` field's that is `null`, not plainly a number, or one JavaScript would hold as another
number; a form whose smallest answer exceeds 17 KiB in the largest envelope a host takes (a
256-character session id, a request id, `progress`), counting each pre-filled `text` or `number`
default (a number as the number it holds, written the longer of the ways JavaScript and .NET
write it), and every other default and every required field
at its smallest (a required `number` at 0, or at the number nearest 0 that its bounds,
`multipleOf` and `integer` allow, past an exclusive bound; a required `text`
at its `minLength`, which past 16 KiB no answer can meet); and a form with
half a surrogate pair anywhere in its schema, which a host cannot read. Required `text` that
must match a `pattern` or `format` is counted at its `minLength` (or one character): a host
does not solve a pattern for its shortest match, so such a form may be offered and its answer
refused as larger than 16 KiB, before any key. So does a
`choice` whose schema, or a `multi` whose `items`, has text constraints. A client checking a
`pattern` reads it as JavaScript does, without flags: `\d` and `\w` are ASCII.

### Option

`{ "value": "s6", "label": "S6: TPM-backed device keys (Recommended)" }`. `label` is what
to show; if it's absent, show `value`.

## Session budget

After applying the field limits, a host checks the size of each `Session` it sends. If
it is over 40 KiB, the host trims in this order until it fits, which loses the least for
a reader (`SessionBudget.Fit` in C#). Everything a client that predates sub-agents ignores
goes first, so such a client, and the HA connector, never sees less of a session because
of fields it doesn't read:

1. `subagents`: finished entries (`idle` and `ended`), then every `line`, then every
   `task`, then all but the first 8; each entry dropped is counted in `subagentsMore`.
2. `own.reasoning`.
3. `own.response`, to its last 4 KiB (`own.responseTruncated` set), then the whole of it,
   keeping `own.responseTruncated`.
4. Every entry's `currentTool`.
5. The remaining entries, counted in `subagentsMore`.

Then the session's older fields, trimmed exactly as for the same session without any of
the above, and further only if the few ids and flags left (`source`, `waitingOn`,
`subagentsMore`, a question's `agent`) still overflow:

6. Tool history, oldest first.
7. `reasoning`.
8. `userMessage`, with `userMessageFrom` and `userMessageLabel`.
9. `response`, to its last 4 KiB (`responseTruncated` set).
10. The question's `message`, to its first 2 KiB (`truncated` set).
11. The question's `fields` (`truncated` set).
12. `response` and `currentTool`.

`own` cannot simply stay whole: 16 KiB of emoji is 48 KiB of JSON on its own. A field
`source` names with `own.responseTruncated` set but no `own.response` was the main agent's,
dropped for the budget.

A list page holds as many sessions as fit in 48 KiB, and always at least one, since every
session is at most 40 KiB.

## Where a host gets each field

| Agent | Sessions | Activity and status | Question |
|---|---|---|---|
| Copilot CLI | `~/.copilot/session-state/<id>/` with a live `inuse.<pid>.lock`, plus `workspace.yaml` | From `events.jsonl`: `user.message`, `assistant.message` (`content`, `toolRequests`), `tool.execution_start` and `_complete`, `assistant.turn_start` and `_end`, `session.compaction_complete`, `session.model_change`, and `session.error` for [`attention`](#attention) | A `tool.execution_start` with `toolName: "ask_user"`, using its `arguments.message` and `arguments.requestedSchema`. Pending until a `human_response.recorded` or `tool.execution_complete` with the same `toolCallId`. A `permission.requested` (its `promptRequest`, else its `permissionRequest`) is an `approval`, pending until the `permission.completed` with the same `requestId` |
| Claude Code | The bridge's registration files, else Claude Code's own `~/.claude/sessions/<pid>.json` (an interactive CLI, its pid running, written no earlier than that process started); and `~/.claude/projects/<slug>/<id>.jsonl` | Transcript `assistant` entries (`text`, `thinking`, `tool_use`) and `user` entries | A `tool_use` named `AskUserQuestion`, pending until a `tool_result` with its id. Claude Code 2.1.312 writes that `tool_use` only once the question is answered, so without agent-ha-bridge's `PreToolUse` hook a waiting question is not seen. A permission prompt, which only agent-ha-bridge's hook reports (its status `waiting`, newer than the transcript, over a running tool), is an `approval` with that tool's id, `answerAtMachine` |
| Codex | The bridge's registration files, else (Windows) `~/.codex/thread-writer-locks/<id>.lock`, as the Restart Manager reports who holds it open. The lock must be held by exactly one running Codex (image `codex`, or the vendored `codex-<arch>-<vendor>-<os>-<abi>` binary WinGet installs; #3644), and that one must be an interactive terminal: its command line read, with no subcommand (a prompt at most), `resume` or `fork`, and no `app-server` or `mcp-server` argument. That is a Codex run with `--no-daemon`, not `exec`, `review`, `migrate-rollouts` and the like. A lock shared with the daemon or with an unreadable Codex names nobody. A Codex helper program holding it (Codex 0.172's `codex-code-mode-host.exe` or `codex-windows-sandbox-setup.exe`, found by its image name; #3644) counts as the nearest listed Codex above it, whose parents are read only as far as each started no later than the one below: a helper of a terminal is that terminal, of the daemon is the daemon, and one with no listed Codex above it is no holder. Each decision is checked again after 30 s. A terminal holding several locks is the session of the one whose rollout `session_meta` is its own top-level thread (`id` and `session_id` equal, `thread_source` "user") with an event since it started, else of none. A lone lock whose rollout names another thread (a sub-agent's) is not a session either. A registration agent-ha-bridge marked ended keeps its thread from being found this way; and `~/.codex/sessions/…/rollout-*.jsonl` | Rollout `event_msg` payloads | An approval agent-ha-bridge's hook recorded in `<id>.approval.json` beside the registration: an `approval` whose `id` is the marker's `DecisionId` (its generation), `#`, and a digest of what it shows (#958), `answerAtMachine` once the marker records agent-ha-bridge's own attempt (`DeliveryAttempted`). An `exec_approval_request` or `apply_patch_approval_request` in the rollout with no marker is an `approval` keyed by its `call_id`, `answerAtMachine` |

Copilot, Claude Code and Codex report `background` and `subagents`, each from what its own
transcript says (below, and [design/subagents.md](../design/subagents.md) §3). A host
older than `subagents` sends counts alone.

On a machine that still runs agent-ha-bridge, a shadow host **only reads**. It never
opens the hook spool, never writes into a session folder, and never deletes or locks
anything another process uses.

### Background work (Copilot)

Read from the same `events.jsonl`. Every rule below was checked against real transcripts
(85 background agents and 535 background shells; the evidence is in the pull request
that added `background`).

* **Agents are tracked by id, never counted.** One starts with `subagent.started` whose
  `executionMode` is `background`; its own events carry its `agentId` at the top level.
  It is working until its own turn bookkeeping says it has stopped: an
  `assistant.turn_end` stamped with its `agentId` whose turn's **latest** reply asked for
  no tools (a reply asking for tools, their results, then a final reply with nothing to run
  is a turn that ends the run, #84). A later `user.message` stamped with its `agentId` (a
  message sent to it) makes it work again.
  Its own `abort` or `session.shutdown` (stamped with its `agentId`) ends its run and
  nothing else. `subagent.completed` (by `toolCallId`) and a `system.notification` of kind
  `agent_idle` (by `kind.agentId`) also end a run, but neither is enough alone:
  `subagent.completed` is written once, after the first run only, and again for every
  agent at shutdown (only the first counts); `agent_idle` arrives when the parent next
  takes notifications, which was up to 90 minutes late, and for 3 of 44 later runs never.
  A late one can arrive after a message has woken the agent again, so each is spent on a
  run that already ended without one, and only a notice no run is owed ends the current
  run.
* **Shells, likewise by id.** A main-agent `tool.execution_complete` whose whole result is
  `<command started in background with shellId: X>` or `<command with shellId: X moved to
  background by the user…>`, or whose last line is `<command with shellId: X is still
  running…>`, starts one. A last line `<shellId: X completed with exit code N>`, a whole
  result `<command with id: X stopped>`, or a `system.notification` of kind
  `shell_completed` with `kind.shellId` ends it. Markers anywhere else in a result are
  quoted text (a command printing a transcript, say) and are ignored. Detached shells
  (`started in detached background`) are services meant to outlive the session and are
  not counted. A subagent's shells are its own work, covered by its agent, and do not
  report their ends to the session. A shell whose latest start or "still running" mark is `Limits.BackgroundShellStale` (4 h) old stops counting in what is shown (see `background` above); an agent's End still sees it.
* **Nothing outlives its CLI process.** `session.shutdown` ends everything, and work
  that began before the session's current process started is dropped: a CLI that was
  replaced can never report back what it started.
* **Sub-agent entries** (`subagents`) come from the same events, for every agent, `task`
  (sync) ones included. Checked against the CLI 1.0.105 transcripts on one machine; the
  recorded shapes are in `tests/fixtures/copilot/subagents.jsonl`.
  * `subagent.started` is stamped with the new agent's `agentId` and carries `toolCallId`,
    `executionMode`, `agentDisplayName`, `agentType`, `model`, and `parentId`: the
    `agentId` of the sub-agent that started it, absent for the main agent's. A `task`
    tool call stamped with an `agentId` says the same.
  * `name` is the starting `task` call's `description` argument, else
    `agentDisplayName`, else the agent type. `task` is its `prompt` argument, else the first
    `user.message` stamped with the agent's id, which is that prompt.
  * `model` is `subagent.started`'s, then its own `subagent.configured`,
    `session.model_change` and `assistant.message` (#73: never the session's).
  * The starting `task` call, the first stamped `user.message`, `subagent.started` and the
    model events are read from the skimmed part of the transcript too, so an agent started
    before the parsed window keeps its name, task, parent and model. A model is dropped
    when the host could not read everything before the window, as the session's is. The
    latest 64 sub-agent tool calls are read there too, so a permission prompt in the window
    for one whose call is not is still that agent's.
  * An agent of a CLI process that has since been replaced is `ended`: mid-run with no
    `outcome` or `endedAt`, since nothing will say how it went; between runs keeping both.
  * A run ends as for background agents above, with outcome `done`. A run whose start
    the host only skimmed still gets the `outcome` and `endedAt` of the event in the window
    that ends it (a `task` call completing, `subagent.completed`, a late `agent_idle`). A task agent is
    `ended` when its run ends, or when its `task` call completes (`failed` if the call
    failed), or when the main agent's turn is aborted (`failed`) while it was that turn's:
    a task agent the main agent's `task` started, or one nested only under such agents. One a
    background agent started belongs to that agent's run, and the main agent's abort leaves
    it alone. `subagent.failed` or the
    agent's own `abort` ends it `failed`, even when no run of it was seen going, and clears
    any question of its still pending; the task agents it was itself waiting on (down to a
    background one) end `failed` with it, as does a failed `task` call's, with their
    questions. Its own
    `session.shutdown` ends it, `failed` only if mid-run. The session's
    `session.shutdown` ends every entry: `failed` if it was mid-run.
  * Its shells are read from its own tool results with the same markers, skimmed ones
    included, and count on its entry while it runs; their ends come back only in its own
    results (never a `shell_completed` notification to the session).
  * The main agent's own text (`own`) is read from the skimmed part of the transcript too, so
    a host starting after delegates filled the parsed window still has it.
  * **Questions:** a sub-agent's `permission.requested` is written unstamped, naming the tool
    call it gates; that call's `agentId` says whose it is. A `tool.execution_start` of
    `ask_user` stamped with an `agentId` would be that agent's question, but Copilot gives
    its sub-agents no `ask_user`: none of 33,966 sub-agent tool calls in two months of
    transcripts on that machine was one.

### Background work (Claude Code)

Read from the session's own transcript, and for a nested delegate from the files beside it.
Checked against a Claude Code 2.1.316 recording (two delegates, one nested, and a background
command); the shapes are in `tests/fixtures/claude`.

* **Delegates.** A `user` entry whose `toolUseResult` has `status: "async_launched"` and an
  `agentId` (an `Agent` call's result) starts one: `kind` `background`, `name` and `task`
  its `description` and `prompt`, `model` its `resolvedModel`. 2.1.316 launches every
  `Agent` call that way; a result of any other shape lists nothing.
* **Background commands.** A `toolUseResult.backgroundTaskId` (a `Bash` call with
  `run_in_background`) starts one, counted in `background.shells`. Claude writes no "still running" mark, so it is never refreshed: it stops counting 4 h (`Limits.BackgroundShellStale`) after its start, and a command that runs longer shows as idle there. An agent's End still refuses a session holding it (host-only `Session.BackgroundUnaged`, never sent).
* **Ends.** A `<task-notification>` naming the agent or command by its `<task-id>`, once
  Claude has delivered it: a `user` entry whose content is one and which Claude marks as its own
  (`origin.kind` `task-notification` or `turnOrigin` `task_notification`), or the queue's
  `remove` with `reason` `delivered_to_agent` (for one delivered to a sub-agent) of a notice
  queued earlier. The person can type the same text, and a prompt typed while the agent works
  is queued the same way: a `user` entry not so marked is their prompt, and a `queue-operation`
  `enqueue` (written the moment the agent stops, with no mark of who wrote it) ends nothing by
  itself, but dates the end its delivery confirms. One delivered after a message woke the agent
  since it was queued is of the run before, and the agent is still working. An agent's run ends `done` for `<status>completed</status>` and
  `failed` for any other, and it is `idle`; any run still going under it ends `done` too,
  since Claude notifies an agent only once none of its own is live. A `SendMessage` `tool_use`
  whose `input.to` is an agent's id wakes it, a nested one whose record is read only later
  too. A notice delivered to the main agent starts a
  turn of the main agent's (`working`), but is neither `userMessage` nor a prompt counted in
  `turnCount`, and the delegate's result in it is not the session's text.
* **Nested delegates.** Only `<session id>/subagents/agent-<agentId>.meta.json` says one
  exists and who started it (`parentAgentId`, `description`, `agentType`, `toolUseId`,
  `requestShape`); the first entry of `agent-<agentId>.jsonl` beside it says when it started
  and its prompt. Read once a delegate is known, each again only when it changes, at most
  256 of them (the first by name), and listed only under a delegate that is listed. It ends as above (its notice
  is queued in the session's transcript too), or when the delegate above it ends. One that
  started before the delegate above it began its current run belongs to an earlier run, which
  was notified only once it had stopped: with its end not read, it is listed with no `outcome`
  and not counted. A message
  the delegate above it sends it is in that delegate's own transcript, which is not read (and
  was not recorded): one woken that way stays listed as it stopped.
* Starts and ends are read from the skimmed part of the transcript too. Where the host could
  not read everything before the window, a run the skim saw start is listed with no
  `outcome` and not counted, since its end may be in what was not read, and no delivery is
  taken as owed across what was not read. Nothing a delegate
  writes is in the session's transcript, so `activity.source` is never set.

### Background work (Codex)

Read from the session's own rollout. Checked against a Codex CLI 0.166.0 recording
(`multi_agent` v1, one sub-agent thread); the shapes are in `tests/fixtures/codex`.

* **Sub-agents.** An `item_completed` event whose item is a `CollabAgentToolCall` with
  `tool: "spawn_agent"` starts one per `receiver_thread_ids` entry: `kind` `background`,
  `name` its `receiver_agents[].agent_nickname`, `task` and `model` the item's `prompt` and
  `model`. A `sender_thread_id` other than the session's own thread names its `parent`.
* **States.** Every such item's `agents_states` says how each thread stood:
  `pending_init` and `running` working; `{"completed": text}` ends the run `done`, the text its
  `line`; `{"errored": text}` and `interrupted` end it `failed`; it is then `idle`, open for
  more input. `shutdown` and `not_found` end it. A `user` message
  `<subagent_notification>{"agent_path", "status"}</subagent_notification>`, marked by its
  `internal_chat_message_metadata_passthrough.content_item_kinds`
  `multi_agent.subagent_notification`, says the same (the same text without that mark is the
  person's); after
  a `wait` that already said so it is spent on that run, never ending one input has started
  since.
  `send_input`, `resume_agent`, `send_message` and `followup_task` wake their receivers;
  `close_agent` ends them.
* Read from the skimmed part of the rollout too, with the same rule as Claude's where not
  everything before the window was read. A sub-agent's own words and its own
  sub-agents are only in its own rollout, which the host does not read: what it says never
  reaches the session's text, and its sub-agents are neither listed nor counted.
