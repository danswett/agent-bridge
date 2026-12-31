# Roster: the account's machines, online or not

The relay remembers each account's hosts, so a device can list a machine that is offline,
with when it was last seen, and a person can forget one that is gone (#50; agent-ha-bridge's
status card did both through Home Assistant). Implemented by `AgentBridge.Relay`
(`MachineRoster`, `RelayHub`), `AgentBridge.Transport` (`RelayClient.Known`,
`RelayClient.ForgetAsync`), the app (`Fleet`, `OfflineMachineViewModel`) and the PWA
(`js/relay.js`, `js/connection.js`, `js/forget.js`, `renderMachines`).

Everything here is relay text control messages, outside any channel, as for the blob store
([blobs.md](blobs.md)). Nothing about a session is in it.

## Sealed account records

`AccountRecordService` reuses `IRosterStore` at `records/<account>/<kind>/<id>`.
The authenticated account id is 1-20 ASCII digits; kind is `order`, `marker`, `keywrap`,
`manifest`, or `fleet` (reserved for Fleet); id is `[a-z0-9-]{1,32}`.
The opaque body is at most 65536 bytes. A 24-byte relay header precedes it: ASCII `ABR1`,
big-endian version (int64), size (int32), and UTC Unix milliseconds (int64).
Version 0 means absent; a successful ETag compare-and-set increments it. A lost race
returns `conflict` and the current version; storage/corrupt metadata returns `unavailable`,
never a partial body. Oversize returns `too-large`; invalid names return `bad-request`.
[`records.get` and `records.put`](devices.md#sealed-record-client-operations) require an active served person in the signed roster and relay mode `enforce`; quota and rate limits follow in later slices. The sealed-body
schema remains separate: [roaming design, S2](../design/session-order-roaming.md#10-slices).
Logs contain byte counts only, never record/account/device ids, body bytes or storage errors.

## What is recorded, and by whom

* **Hosts only.** When a socket of kind `host` is admitted, the relay records the device id
  it proved and the name it gave in `hello` (control characters dropped, at most 64
  characters), the `start` it declared there if it is `boot` or `logon`, and when it was seen. When its last socket ends, the relay records that time
  as when it was last seen. While it stays connected, the relay refreshes that time in
  storage every 10 minutes.
* **Nothing else adds or changes an entry.** No message names a machine to record: a host
  records itself, by being admitted, and nothing more. Apps, PWAs, phones and test devices are
  never recorded.
* **One account.** The account is always the one the socket's token proved. A device reads
  only its own account's roster, in its own presence, and a forget only ever touches its own
  account's roster. Another account's machine is "not found", the same as one that never
  existed.
* **Bounded.** At most 64 machines per account; past that, the offline machine seen longest
  ago goes. An account's roster is written at most once every 30 seconds, however often its
  hosts come and go, plus once when the relay stops (after it has drained, awaited within the
  shutdown timeout). A device that only reads, such as a phone opening the app, writes nothing.

## `presence`: `known`

A relay with a roster adds `known` to every `presence` message: the account's machines that
are **not** connected now, most recently seen first.

```json
{
  "t": "presence",
  "devices": [{ "id": "…", "name": "Desk", "kind": "host", "since": "2026-10-31T17:02:11Z" }],
  "known": [{ "id": "3f9a…", "name": "Travel laptop", "kind": "host", "lastSeen": "2026-10-28T08:15:40Z", "start": "logon" }]
}
```

| Field | Meaning |
|---|---|
| `id` | The machine's device id, 32 lowercase hex characters |
| `name` | What it called itself when it last connected |
| `kind` | Always `host` |
| `lastSeen` | When it was last connected (ISO 8601, UTC) |
| `start` | Optional. How the host said it starts, in `hello`: `boot` (a VM that starts with no one signed in) or `logon` (a laptop that starts only when a person signs in). Absent when it never said. Any other value is dropped by the relay |

A client reads `start` only to word an offline machine plainly: `boot` is "Signed out: waiting
for sign-in", `logon` is "Logon only: starts when you sign in", and absent is "Offline". The
Windows app, the PWA and the alert text use the same words. `start` is not a promise that the
machine will come back, and says nothing about the machine's load, which goes stale as before.

## `presence`: `caps`

A host may list in `hello` what it answers: `"caps": ["receipt"]` (#9133). The relay keeps, for a
`host` socket only, the known names among the first 8 entries (today only `receipt`: it answers an
agent-lite receipt probe, [agent-lite.md](agent-lite.md#receipt-lookup-for-an-unconfirmed-send-slices-1-to-3));
anything else is dropped, and another kind's list is ignored. It repeats them on that host's
`devices` entry, `"caps": ["receipt"]`, and leaves the field out when none is left, but only in
the presence sent to a `host` socket whose own `hello` carried a `caps` array: every other reader
(an app, or a host that sent none) gets the frame exactly as before, with no `caps` member on any
entry. A reader keeps only the names it knows too. Absent means the host answers none: an older
host or relay sends no `caps`, so a sender asks it nothing. A host leaves `caps` out of `hello`
when it lists none, and a relay ignores `hello` members it does not know (`start` and `registry`
reached older relays the same way), so a relay from before `caps` admits the hello and lists
nothing. Once #9133's host slice lands, the host lists `receipt` only on its serving connection, whose receiver answers a probe
(refused while the mode is off) rather than dropping the link.

Proposed, not implemented: #805's draft ([#815](https://github.com/danswett/agent-bridge/pull/815))
adds an optional `offline` object saying how and why the machine went, and #970 adds `gone`
inside it once the relay judges that the machine's host has stopped ([host-gone.md](host-gone.md)).
A client that doesn't know them ignores them.

A relay without a roster (an older one, or one configured with `Relay:Roster:Backend` `off`)
sends no `known`, and a client then lists only what is online and offers no Forget. Nor does a
relay that has not yet read the account's stored roster (the store was down when the device
connected): `known` is absent, never an empty list a client would take as every offline machine
forgotten, and arrives in a later `presence` once read. A client infers that a machine was
forgotten (from another device) only from two `known` lists in a row. A client that predates the
roster reads `devices` and ignores `known`.

Each `presence` is the account as the relay saw it at one moment, and a device never receives
one older than a `presence` it already has: the relay drops an older one rather than send it
after a newer one. So the last `presence` a device has received is the account as it now is, and
two in a row are in the order things happened. (Before #151 they could arrive out of order, and an
older one arriving last listed a machine forgotten a moment earlier until the next change.)

The relay captures `devices` under the account's devices lock, but the roster has its own
lock. Disconnect bookkeeping therefore happens before removing the device slot, under
the devices lock; Forget uses the same lock order. Admission publishes the new slot before
recording the host, so the device remains visible during roster loading. `known` excludes
the captured device slots, not the roster's separate online counts: a replaced socket
can still be finishing after its replacement leaves. Closing or kicking a socket uses
the same disconnect path. A host is thus visible in at least one list across these transitions.
Admission also confirms its announcement, since the roster cap can remove an offline
machine when a new one joins.

The .NET transport publishes both lists together as `RelayClient.Snapshot`. Membership
readers capture it once rather than combine separate reads across messages (#206).
Captured snapshots stay unchanged. `Previous` holds exactly the preceding wire message,
with no older history. Host usage sharing retains any machine present in either list of
either snapshot: only two consecutive roster-bearing messages omitting it confirm
forgetting. Repeated polls of one snapshot do not count twice, and an intervening valid
message breaks the omission even if a poll skipped it. This protects cached readings
from an older relay's disconnect window. Missing `known` remains null and breaks that
confirmation; a relay without a roster never causes cached usage to be forgotten.
Each host connection also receives two consecutive copies of its first complete
roster, under its send lock. This confirms forgets it missed while offline without
requiring another account change. If the roster store was unavailable at admission,
the first loaded roster is announced even when empty, then confirmed for that host.
On an older relay that sends only one snapshot for a real forget, cached usage can
conservatively linger until another presence change confirms it or the readings expire.

## `forget` and `forget-result`

```json
{ "t": "forget", "id": 7, "machine": "3f9a…" }
{ "t": "forget-result", "id": 7, "machine": "3f9a…" }
{ "t": "forget-result", "id": 7, "machine": "3f9a…", "error": "online" }
```

`id` is the device's own request number, echoed back. On success the relay sends two
consecutive `presence` broadcasts to the account: the update followed immediately by
a confirmation, each capturing the current membership. With no intervening return,
both omit the forgotten machine. This confirms host cache deletion on an otherwise
quiet account without a timer, background task or unrelated membership change. The
confirmation is an ordinary presence message, with no new wire field; older clients
can process both normally. An unsuccessful forget sends no confirmation.
The same confirmation path is used when a roster reload learns a removal from another
replica, both during a periodic reread and after a write conflict. Already-connected
hosts therefore clear such cached readings without waiting for unrelated activity.
Writer pruning also announces a changed offline list through that path, including
when online hosts exceeded the cap and a departing host only becomes eligible later.

| `error` | Why |
|---|---|
| `not-allowed` | The device is not a person's: only kinds `app`, `pwa` and `phone` may forget a machine. A host is where an agent acts, so a host never can, and neither can a test device or any kind added later until it is put on that list |
| `online` | The machine is connected now. It can only be forgotten while it is gone |
| `not-found` | The account has no such machine (or it was already forgotten, or it is another account's) |
| `bad-request` | `machine` is not a device id |
| `rate-limited` | More than 10 forget requests in a minute on the account, from all its devices together, however often they reconnect |
| `unavailable` | The relay has not been able to read the account's stored roster yet |
| `disabled` | The relay keeps no roster |

A forgotten machine that connects again is the account's again, and is listed as offline the
next time it leaves, as agent-ha-bridge's Forget behaved.

Clients ask for a forget only after **two presses**: the first arms that machine's Forget for
5 seconds (the button reads "Press again to forget"), the second sends it. An arm lapses (checked
at the second press too, not only by a timer), and goes when the machine leaves the offline list
(back online, or forgotten from another device), when its `lastSeen` changes (back and gone again
between two lists), and when the list is another account's; on the PWA, pressing another
machine's Forget moves the arm there. Once forgotten, the PWA also drops what it had learnt
about the machine (its status line and usage, including any look at it still on its way),
leaves it if it was the one being viewed, and closes the notifications it had shown from it;
it does the same for a machine forgotten from another of the account's devices (one that leaves
`known` without coming online). Push subscriptions are kept by each host, so a
forgotten machine holds its own until it is uninstalled; if it ever connects again, it is
listed again and its notifications resume.

## Session registry: each machine's sessions

**Future contract amendment, Dec 9:** [Durable partitioned session
log](../design/durable-partitioned-session-log.md) specifies #6406's chosen
service-side lifecycle/field history and offline recovery. It replaces the
memory-only recovery target, not the wire/runtime rules below: existing Azure
snapshots remain best effort until durable-commit admission and negotiated
cursors land. This docs-only change enables nothing; serving stays single-replica.

A host also tells the relay its sessions so one read gives an agent the whole account's picture
(design: [fleet-session-registry.md](../design/fleet-session-registry.md)).

### Per-field observation times

Relays advertise `rosterFieldObservedAt`. Only that connection's negotiated
publishers add session `fieldObservedAt`, a closed object with required `state`
and optional `name`, `sessionRole`, `displayRole` timestamps, each exactly
`YYYY-MM-DDTHH:mm:ss.fffZ`. Each optional stamp requires its corresponding value.
Malformed, duplicate, unknown or unbound fields reject the whole record.
Legacy rows without the object remain readable, with unknown field observation times.

Times identify the host's first snapshot observation of the current value/binding,
not its publication heartbeat or the source event's time. State also tracks `since` and an open form.
Unchanged fields retain their own times; clears remove optional values and stamps,
and a changed process binding resets them. A failed put retains the measurement for
retry. Source/name/role commits use the existing fixed 75 ms publication window.
`fleet.list` preserves the stamps, with name's content gate and live-role gates.
Legacy `observedAt` keeps its existing attention publication-time meaning.
This bounded stamp slice does not implement the inventory's full revision/source/
expiry envelopes, per-field merging, consumer cutover or clock verification.
Whole-record signatures and `(epoch,seq,at)` ordering remain authoritative; times
alone never override omission, stale/offline status, scope, or a clock discontinuity.
Deploy reader hosts before enabling publishers; strict older readers may refuse
the added field. No rollout or new action authority is claimed.

**Widened stamps (#6397, Decision 1 in design/roster-enrichment-decisions.md).** Relays also advertise
`rosterFieldObservedAtV2` and admit `fieldObservedAt` keyed by any session catalog member the row carries
(`RosterFieldCatalog`), except `id`, `node` and `fieldObservedAt`; `state` stays required and the four
original names keep their rules. Unknown, absent-member, malformed and duplicate stamps still reject the
whole record. A publisher negotiating V2 stamps every member it re-read for that publish with the publish
time, on each publish, while `since` stays the time the value last changed; stamps go only on what is sent,
not on the content compared for the 20 s republish. A member the host could not re-read is absent, and so
is its stamp. Readers accept widened stamps (`RosterFieldObservedAt.Others`). A row with no `observations` envelope and no
`stale` member has one synthesized for the decision members (#6646): `quality: known`, `revision` the record `seq`,
`source` and lifetime from the field catalog (E/V 60 s, S 3 s, L 30 s, U 5 min, T 15 min after the stamp), so a fresh
durable-v1 row counts in `sessionsByState` as its state; a missing or expired stamp stays unknown. **A host publishes V2 whenever its relay advertises it** (Eng flip), now that every online machine that
reads the roster runs #6947 or later (v0.1.13043; host floors met per the owner, Dec 12 2026): an older reader would reject widened stamps, including those
for `activationId` and `errorSupport`, and fail its whole read. Without the capability the V1 change-based stamps stay.

### Durable errors

Relays advertise `rosterDurableErrorV1` (#6398, Decision 3; design/roster-contract.md "Closed state, error recovery")
and admit session `activationId` (32 lowercase hex) with `errorSupport` (`durable-v1` or `unknown`), together or not
at all. With `errorSupport`, `error` is no longer the lane shape: under `durable-v1` it is an explicit `null` (no error
known) or `{kind, category, code, since, provider?, retryAt?}` from the contract's closed enums, `code` being the kind,
or for kind `error` its category; under `unknown` it is absent. Anything else rejects the whole record. A publisher on
such a relay mints the session's activation (`FleetActivations`) and commits its durable record
(`DurableSessionErrors`) before publishing. Only a structured error or sign-in attention that began at or after the
process's start records it (a repeat keeps `since`); older attention is the previous execution's and is never
inherited. An explicit no-error-known is committed only when the activation has no record and one coherent source
snapshot shows the same process, its transcript read and no attention at all; until then the row publishes `unknown`. Recovery is the
model seen answering (the #800 rule: its own text or a tool it asked for, never the CLI's turn-error notice) strictly
after the error began, in the same activation; it clears the record once. Attention that merely disappears, an answer at
or before the error, or a parser that records no answer (only Copilot's does today) leaves it standing, and attention the
model has since answered past is not recorded again. Not-responding comes from inactivity and is not recorded. A row with no process carries no durable
members; one with an unknown start, or whose store fails, publishes `unknown`.
The record survives a host restart for the same live process; a new process inherits nothing. The error store carries a
generation (new whenever its file is lost or unusable); an activation minted under another generation never gets an initial
no-error-known. The host constructs both stores in its profile folder; they write nothing until used. **A host publishes these
whenever its relay advertises `rosterDurableErrorV1`** (Eng flip, #6398); readers have tolerated the members since #6092,
and without the capability the old path is unchanged. With the widened stamps also on, readers synthesize their decisions
(`sessionsByState`) from them.

### Execution identity (roster cut 7, dark)

Relays advertise `rosterExecutionIdentityV1` (#6122; design/roster-contract.md "Exact fields"). Only on that connection, and
only once a host floor is confirmed (it is passed as off today, since hosts before it refuse shard rows with members their
catalog lacks), does a host add optional session `agentKind` (`copilot`, `claude`, `codex` or `unknown`) and `hostVersion`
(the host's version as machine health reads it), and for a Copilot execution `cliVersion`: its transcript's `session.start`
`copilotVersion`, only when that start belongs to this execution (it began no earlier than two minutes before the process
did; a resumed session's start is an earlier process's, so it publishes none), read once per session and process binding and
again a minute after an unknown result. Other agents publish no `cliVersion` yet. A version is printable ASCII of at most 64 characters; anything else is left out, never guessed, and an unknown kind or
a malformed version rejects the record.

### Draft-held lanes

Relays advertise `rosterLaneHoldV1`. Only on that connection does a host add optional session
`laneHold: { kind: "draft", since }` while messages wait on a lane whose input box has read non-empty for 2 minutes
(`since` is when that reading began); it clears when the box reads empty, and a parked lane (delivery deferral
`lane-parked`) carries none. Where the row also carries the lane error (a non-parked draft reads `composer-unverified`),
both describe the same draft. `kind` is closed and the object has exactly those two members; anything else rejects the record.
It is display only: it never grants or refuses delivery, and it is never stamped in `fieldObservedAt` (older readers refuse
a stamp outside their catalog). `fleet list --json` carries it on the row, and the text
output adds a trailing `held: input box not empty` column. Host readers other than the dark shard reader ignore a member
they lack, so it publishes live; the shard flip's reader floor must include this member.

### Latest tool call

Relays advertise `rosterLastToolV1`. Only on that connection does a host add optional session
`lastTool: { kind, state, startedAt, endedAt? }` from the session's latest tool call (roster cut 14, #5728). `kind` is a
closed category of the tool's name (`shell`, `read`, `edit`, `search`, `web`, `agent`, `other`), never its arguments or
summary; `state` is `running`, `done` or `failed`; `endedAt` is present only on a finished call whose end the host saw, and
never before `startedAt`. Anything else rejects the record. No tool seen is absent, which readers treat as unknown. It is
evidence only and grants nothing, and like `laneHold` it is never stamped in `fieldObservedAt`. `fleet list --json` carries it
on the row. Host readers other than the dark shard reader ignore a member they lack, so it publishes live; the shard flip's
reader floor must include this member.

### Latest turn

Relays advertise `rosterTurnV1`. Only on that connection does a host add optional session
`turn: { id, startedAt, running }` for the session's latest turn (roster cut 14, #5728). `id` is `activity.turn`, the
16-character id of the record that started it ([v1-history.md](v1-history.md)), never its text; `startedAt` is that record's
own time; `running` is whether the session is working. A turn whose id or start the host cannot read is absent, which readers
treat as unknown. The object has exactly those three members; anything else rejects the record. It is evidence only and grants
nothing, and like `laneHold` it is never stamped in `fieldObservedAt`. `fleet list --json` carries it on the row. Host readers
other than the dark shard reader ignore a member they lack, so it publishes live; the shard flip's reader floor must include
this member.

### Mail held behind a turn

Relays advertise `rosterTurnHoldV1`. Only on that connection does a host add optional session
`turnHold: { since, held, urgent }` while a headless session's keeper holds mail behind its open turn (FABLE-TURNS-REVIEW
step 2). `since` is when that turn began, `held` how many messages wait (at least 1) and `urgent` how many of them are urgent
(0 to `held`). It comes from the keeper's turn report and is absent when nothing is held or the report is more than five
minutes old, which readers treat as none or unknown. The object has exactly those three members; anything else rejects the
record. Counts only: no sender, text or id, and it grants nothing. It is never stamped in `fieldObservedAt`. `fleet list`
adds a trailing `held: N behind a turn since HH:MM` column (local time, with `(U urgent)` when any are, and `, may be looping` once the turn has been open 10 minutes), and `--json`
carries it on the row. Host readers other than the dark shard reader ignore a member they lack.

### Replaced session

Relays advertise `rosterReplacesV1`. Only on that connection does a host add optional session `replaces`: the canonical full
session id the launcher said this launch replaces (`fleet launch --replaces`, MCP `replaces`), recorded with the launch and
published for the process that launch started; a seat launch without one names the seat's verified holder. It is never a name, never guessed and never inherited by a resume; anything
other than a canonical session id rejects the record. A by-id send follows it (`fleet.find` `followSuccessor`, see
[agent-operations](agent-operations.md)); nothing else acts on it yet. Each row carries one `replaces` id and a removed
session leaves the published snapshot, so in X→Y→Z, once Y is removed a send to X answers `notFound` even while Z is live
(Y still reaches Z); the follow-up `replacesChain` (slice D) carries the lineage on Z's row. Like `turn` it is never stamped in
`fieldObservedAt`, `fleet list --json` carries it on the row, and it publishes live; the shard flip's reader floor must
include this member.

### Stop intent (roster cut 16a, dark)

Relays advertise `rosterStopIntentV1` (#5743; design/roster-contract.md "View, identity and lifecycle"). Only on that
connection, and only once the same host floor as cut 7 is confirmed (passed as off today), does a host add optional session
`stopIntent`, from the same verified stop journal the session reaper reads (`SessionReaperStopIntents`), read at most every 30
seconds. A session with no recorded stop is `{"state":"none"}`, explicitly. Otherwise it is `{state, id, revision}`: the
state of that session's latest `session.stop` row (by journal sequence; `ended` applied, `attempted` started, `unconfirmed`
for a failed or unconfirmed attempt, `reserved` for an intent written or awaiting confirmation, and for a refused or busy
stop, whose reservation is never released, so it is never read as free to stop again), the stop operation's id and that
sequence. A journal the host cannot verify leaves the member out (unknown, never none). The row, and its intent, go when the
session ends. It grants nothing and authorizes no stop; any other shape rejects the record.

### Activity times

Relays advertise `rosterActivityTimesV1`. Only on that connection does a host add optional session times
`lastActivityAt` and `lastProgressAt` (roster cut 14, #5728), each the transcript's own event time, never the host's read time
or a file's modified time. `lastActivityAt` is the newest record of the session's own work: a prompt, a reply or a tool result.
`lastProgressAt` is the newest time the agent itself answered: its own text, or a tool it asked for (a turn-error notice is not
one). Either is absent where the host cannot say (an agent whose transcript does not mark its answers leaves `lastProgressAt`
out), which readers treat as unknown; a malformed time rejects the record. They are evidence only and grant nothing, and like
`laneHold` they are never stamped in `fieldObservedAt`. `fleet list --json` carries them on the row. Host readers other than
the dark shard reader ignore members they lack, so they publish live; the shard flip's reader floor must include them.

### Doorbell off

Relays advertise `rosterDoorbellV1`. Only on that connection does a host add optional session
`doorbell: "doorbellOff:readerUnproven"` (#8544) while mail to the session would ring no doorbell because its reader is not
proven (the code a send receipt already gives, #8536). It is absent when the reader is proven, when mailbox delivery is off or
does not cover the session, and when the host cannot tell. That one value is the only one; anything else rejects the record.
A Codex session never carries it (mailbox delivery never covers Codex); a reader says it has no doorbell at all from
`agentKind`, which stays behind `rosterExecutionIdentityV1` and so appears only after that flip. It is display only, never grants
or refuses delivery, and is never stamped in `fieldObservedAt`. `fleet list --json` carries it on a live row only (not an
offline machine's or a `stale` row); the shard flip's reader floor must include this member.

### Screen and composer proof

Relays advertise `rosterScreenProofV1`. Only on that connection does a host add
optional session `screenIdle` and `mainInputReady` booleans with the required
`screenObservedAt` (`YYYY-MM-DDTHH:mm:ss.fffZ`, when the host's screen read began).
`screenIdle` is the lane screen reader's idle reading; `mainInputReady` means it
accepted one complete, empty main input box outside shell or vim-normal mode.
An absent reading is unknown; a reading without its time, a time without a reading,
a non-boolean or another time format rejects the whole record, so before signing the host checks
each row's proof with the relay's reader and omits only a failing one. The host publishes
only its lane's own reads that are at most 3 seconds old and still match the
row's exact PID/start-time binding. A resumed or unbound process has unknown proof
until its own screen is read. A read whose reading
changed, or whose last wake is a second old, wakes the fixed 75 ms publication
window, and no new screen reads are made for the roster. Readers treat proof more
than 3 seconds from their own clock as unknown (`RosterScreenProof.Fresh`). The
proof grants nothing: a deliverer still reads the screen itself before typing.

* **`registry-put`** (host only): `{ t, id, record }`. The reply is `registry-result` with
  `error` null, or `too-large` (over 96 KiB, or legacy `pages` over 32), `bad-record`, `stale` (a sequence not above the
  one held or arriving; a new `epoch` needs a later `at`), `conflict` (a page that disagrees with its set) or
  `backpressure` (the arriving set would pass the machine's 3 MiB cap; see [roster-views.md](roster-views.md#cut-3-envelope-first-carrier)).
  The socket stays open on every refusal.
  The transport raises a typed `RegistryPublicationRefusedException` for a refused put.
  Its reason and message retain only `not-allowed`, `too-large`, `bad-record`, `stale`,
  `conflict` or `backpressure`; any other text becomes `unknown`. Host publication status and logs report
  `refused:<reason>`, never raw relay text or record contents, with the existing retry backoff.
* **Page sets** (#6127, `registryPagesV1` in `ready.capabilities`). A host whose rows do not fit
  one record sends a set: each page is a whole signed record of one revision (`epoch`, `seq`,
  same `at`) carrying `page` (0-based) and `pages` (1 to 32), together or not at all. The
  relay stages pages per account and machine and shows none of them until every page has
  arrived, then replaces the machine's set at once; a newer revision discards a set still
  arriving, and an older page never joins it. A page that repeats another with different bytes,
  `at` or `pages`, or a whole record at the revision of a set still arriving, is a `conflict`; a
  retry of a committed revision is `stale`, like any record. `pages` is a memory bound, not a row ceiling.
  **Dual view (#6394):** the one exception is the set's legacy companion. The host sends it after page 0: a whole
  signed record of the same `epoch,seq,at`, `truncated: true`, at most the legacy 16 KiB record, holding the newest
  fitting rows (at most 64) with `total`, health and, if it fits, launch offers. The relay keeps it beside the
  arriving set (an identical retry is accepted; any other is a `conflict`), commits it with the set, and drops it
  with the set; it is not stored for restart recovery, and the next publish replaces it. The relay never re-signs.
  So that every revision over the legacy record cap has one, a paging host sends such a revision as a set even when it
  would fit one negotiated record (split in two).
  A page-aware read past the reader's budget (256 frames including the terminal one, 8 MiB) reads paged machines as
  their companion instead of their set, in machine id order, until it fits, so every machine reads, truncated
  (`registryIncomplete`), rather than the whole read failing.
  Partial sets expire 60 seconds after their first page is received, without retries extending that
  deadline. Reads, sweeps and later puts erase expired payloads but retain the revision watermark;
  that revision cannot resume, even after clock rollback. Whole records also obey the staged watermark.
  The host signature covers `page` and `pages`; the relay checks only its shape, as for every record. A reader
  that assembles sets says `registry: { pages: true }` in `hello` (#6394): its `registry` read gets one frame per
  page, in page order, and a committed set reaches its stream as one `registry-changed` frame per page, on
  consecutive revisions. It keeps the machine's previous row until the last page arrives, then replaces it with one
  record of every page's rows; a gap, reorder or mixed revision resyncs. Any other reader (the PWA, older hosts) reads
  a paged machine as its legacy companion (Dual view), and its stream gets the companion on each of the set's
  consecutive revisions, so its revisions never gap. A multi-page set without a companion (one
  recovered after a relay restart) reads offline to that reader until the host's next publish brings one; it is never shown one page. **A host
  publishes page sets only when the relay advertises both `registryPagesV1` and `registryDualViewV1`** (#6394): an older
  relay refuses the companion as a `conflict`. With either missing, the host keeps the newest fitting
  subset, at most 64 rows, with `truncated`/`total`; over-cap inventories do not refuse or stop heartbeats. The page publisher retains all usable rows and fields,
  packs by actual UTF-8 bytes, reserves signature/counter space, and signs finalized pages once.
  All pages share `epoch,seq,at`; success is cached only after every put succeeds, and retries use
  a newer revision. Unrepresentable headers/rows fail explicitly. Over 32 pages the host sends no page, and no trimmed
  set, but one signed heartbeat-only whole record: `sessions: []`, `truncated: true`, `total` (absent during a
  discovery hold), health and launch offers as for the legacy record. It counts as a successful heartbeat, so
  the machine stays online and readers report its registry incomplete (#6394). Discovery has no fixed 250-session ceiling; unreadable-discovery holds and persisted
  legacy resume guards remain. Field-group producers, unchanged-heartbeat
  optimization and load measurement remain follow-ups; this does not activate the cut-3 shard carrier.
  The signed PWA reader likewise has no fixed row ceiling within its existing 16 KiB record /
  24 KiB frame budgets; it accepts signed `page:0,pages:1`, but not multi-page sets or larger frames.
  The PWA's connection now subscribes to the registry (`pwa/js/connection.js`, #7658) without `registry.pages`, so it is
  served companions, never pages; #6394 dropped its `registry.pages` slice. To read pages, it must first become
  page-aware: send `registry.pages`, assemble sets and verify each page's signature.
  **Shard companion (`registryShardsV1`).** The same rule covers the shard carrier ([roster-views.md](roster-views.md)):
  a host puts each shard revision's signed legacy companion (as above: same `epoch,seq,at`, `truncated: true`, at most
  16 KiB and 64 rows) just before its shard set. Where no shard view is held the companion commits as an ordinary
  record, and its set at the same revision replaces it and keeps it; where one is held it is staged for its set and
  never shown alone, so a legacy record still cannot replace a held shard view. A reader without `registry.shards`
  reads and streams a sharded machine as that companion, never `update-needed`; with no companion it reads offline
  (a stream is refused only then). The relay advertises `registryShardsV1`; a host publishes shards only with it.
* **`registry-get`** (any device): `{ t, id }`, a token bucket per socket (burst 20, refill
  10 a second) and one per account (burst 50, refill 50 a second); past either the reply is `slow-down` (#1396). The reply is one `registry` frame per machine holding a record (per page for a page-set reader), `{ machine,
  name, online, lastSeen, record, part, of }`, then one `{ known: [{ machine, name, lastSeen, online }] }`
  frame listing every machine of the account, online or not, so a count matches the app's.
  A known-only machine uses this socket `online` flag even before it publishes; a held
  record's liveness still takes precedence. Older relays can omit the flag. A reader opts into
  recovered records with `registry: { stale: true }` in `hello`; the relay advertises support
  with `registry.stale: true` in `ready`. For such readers, a record rehydrated after a relay
  restart and not yet confirmed by its host reads `online: true` with `stale: true` (#6420),
  for display only. Other readers receive `online: false` and `record: null` until the host
  publishes again, even if it is already present. A missing, false, malformed or duplicate
  stale capability never opts in. This prevents older hosts that ignore `stale` from
  promoting unconfirmed sessions or launch metadata during a mixed-version rollout.
* **Allow-list.** A record is `v, machine, epoch, seq, at, truncated, total, sessions, sig, launch, health`,
  optionally `page, pages`; a
  session is `id, node, name, state, since`, with optional `fieldObservedAt` and screen proof as above (`state`: `working`, `waiting`, `idle`, `ending`, `errored`, `awaitingAnswer`;
  name at most 64 printable ASCII characters; the row count is bounded by record size, not a fixed 64). Any other member, such as
  a prompt, a question, a path or a token, refuses the whole record. Time in state is now minus
  `since`.
  A pending question form publishes `awaitingAnswer`, with `since` equal to its `askedAt`,
  only when this connection's `ready.capabilities` includes `rosterAwaitingAnswer`.
  Older relays receive `waiting`, never `working` or `idle` for that pending form.
  Ending retains precedence; ordinary states and approval waits are unchanged.
  Answering the form restores the underlying session state on the next publication.
  No question text, fields or answers are included. Display-role discovery accepts the
  same closed state vocabulary, including exact `awaitingAnswer` filtering.
  ID/name matching also treats it as live, and optional roster snapshots preserve it.
  Upgrade reader hosts before deploying a publisher/relay pair that enables this state:
  older reader hosts can omit unfamiliar states from their ID/name matching.
  **Wait axis (Decision 4, #6397).** Under `rosterWaitV1` a pending form instead publishes
  `state: "waiting"` with `wait: { kind: "form", since }` (`since` equal to `askedAt`), and
  `awaitingAnswer` stays a legacy alias for exactly that. `wait` is valid only on a `waiting`
  row, has exactly `kind` and `since`, and `kind` is closed (`form`); anything else refuses the
  whole record. Reader hosts normalize a legacy `awaitingAnswer` row to `waiting` plus a form
  wait, so `fleet.list`, `fleet.find` and discovery candidates report six states with an
  optional `wait`; the discovery filter `awaitingAnswer` matches a form wait, and the roster
  snapshot keeps printing `awaitingAnswer` for it. Hosts publish it whenever the relay advertises
  `rosterWaitV1`; that flip waited until every reader host normalized the wait axis (v0.1.13138),
  since an older reader would treat a form wait as plain `waiting`.
  `errored` remains a valid published state, but a host publishes it only to a relay advertising `registryLaneErrors`; otherwise it is published as `waiting`. A parked delivery lane never produces `errored` (#6566): the session publishes its actual state, and a relay advertising `registryLaneErrors` additionally receives the independent `error: {kind:"not-responding",code:"lane-parked",reason:"composer-unverified"|"foreign-draft"}` metadata. A relay without that capability receives the actual state and no error. Lane error metadata is delivery evidence only: it never implies the session failed or grants input authority.
  Optional `sessionId` carries the full lowercase hyphenated 36-character session UUID.
  Older publishers omit it; hosts publish it only when it binds to `node` and verify that
  binding again before returning `fleet.find`'s `found.session.sessionId`
  ([agent-operations.md](agent-operations.md#fleetfind)). An older relay that lacks this
  allow-list entry refuses the whole record, so a host sends `sessionId` only on a connection
  whose relay's `ready` lists `"rosterSessionId"` in its optional `capabilities` string array.
  The host reads that on each connection and forgets it on reconnect; a missing, malformed or
  unknown capability means omit. Relay and host may therefore deploy in either order.
  The same rule holds for the evidence members: a host sends `attention`, `openAsks` and `observedAt` (the stuck-prompt evidence the host
  derives from state it already holds) only when `ready` lists `"rosterEvidence"`. `attention.kind` is a closed set carrying no question text; `observedAt`
  is the publish time, refreshed by the existing 20 s republish and never the reason for a publish.
  Optional `sessionRole` is `one-shot` or `lead` (any other value refuses the record): what the session was launched as
  ([v1-launch.md](v1-launch.md)). The host sends it only from its own launch record of the process that runs now, and only
  to a relay whose `ready` lists `"rosterSessionRole"`, so the relay deploys first. `fleet.list` and `fleet.find` pass it on
  from a live row with `sessionRoleTrust`: `verified`, or `untrusted` for a machine whose record is not roster-verified.
  **None is verified until #1776**, so today every role reads `untrusted`. Absent means unknown, and a reader must refuse unknown.
  A session never sets its own. The launch record is writable by any process of the same user and an unverified row is
  unsigned: untrusted information. A forgeable (same-user-writable) field can only BLOCK, never UNLOCK. A reader must use it only to refuse
  ([design](../design/session-role.md)).
  Optional `displayRole` is the separate, untrusted launcher claim `lead`, `builder`, `reviewer` or `helper`.
  Unknown words, nonstrings and duplicate members refuse the record. Hosts send it only when this connection's
  `ready` advertises `rosterDisplayRole`; older peers omit it. It follows existing whole-record stream replacement,
  sharing, byte/session caps and publish cadence; it grants no authority. `name` remains content-gated at read time.
  Optional `model` is an agent option ID of 1..64 ASCII characters, using the existing
  launch-tuning ID grammar. Optional `contextUse` is a closed object with all four members:
  `windowTokens` and `usedTokens` (nonnegative signed 64-bit integers), `percent` (finite
  0..100), and `coverage` (`complete`, `partial`, or `unknown`). Unknown values are omitted,
  not replaced with zeros. Malformed, duplicate, oversized or unknown members reject the
  record. Hosts send these fields only when this connection advertises `rosterModelContextV1`;
  reconnecting to an older relay omits them. Existing sharing and whole-record byte caps apply.
  Context use comes only from structured host measurement; a context-tier option or
  transcript byte count is never converted into token use. This slice adds the optional
  host measurement seam, not a token-measurement producer, full per-field freshness envelopes
  or fleet-list projection. With no measurement producer, context use remains absent.
  The signed PWA registry reader accepts these bounded fields without requiring display support;
  shared signing vectors retain fractional percentages verbatim across native and browser readers.
  `rosterSessionHealthV1` separately admits `compactions` (nonnegative signed 32-bit integer),
  `transcriptBytes` (nonnegative signed 64-bit integer), `transcriptBytesUnavailable`
  (`path-unavailable`, `not-a-file`, `not-found`, `access-denied`, `io-error`, `invalid-path`),
  and `effort`/`contextTier` (the same 1..64 option-ID grammar). Bytes and unavailable reason
  are mutually exclusive. Missing values stay absent, including unknown counters; measured
  zeros remain zero. Malformed or duplicate fields reject the record. Hosts omit these
  fields unless this connection advertises the capability; reconnects renegotiate it.
  This capability also admits `model`; its previous capability remains supported.
  `fleet.list` and `fleet list --json` expose these bounded fields without extra content
  access or transcript/path/stat reads. Offline rows remain explicitly stale. No
  context-use producer or per-field observation envelope is added.
  Optional `claim` is a claimed launch's opaque key, such as `agent-bridge#5073|builder`
  ([native launcher](../design/native-launcher.md#44-claims-on-the-host-not-in-a-shared-file)): 1 to 200
  printable ASCII characters with no space. A nonstring, empty, longer or other value refuses the record; the
  relay checks only that shape, never the key's grammar. Hosts send it only when this connection's `ready`
  advertises `rosterClaimV1`, and omit a key that does not fit. It is a label that may refuse a duplicate
  launch; it never grants, routes or ends anything. A representative fixture of 64 rows with the longest
  claims, names and roles fits the 96 KiB record cap, but no fit is guaranteed: the cap counts the record's
  serialized UTF-8 JSON as sent, escapes included (a default-encoded `<` is `\u003C`, six bytes), and
  `SessionRegistry.Put` refuses a record over it as `too-large`. This slice is relay ingress only; hosts
  start publishing it with claimed admission (native launcher S9).
  Session `metadata` admits `o` and the advertised groups from
  [the extension contract](fleet-registry-extension.md#encoding-observations-and-rejection).
  `ready` advertises `rosterMetadataV1` and every group capability (`displayRole`, `name`,
  `lifecycle`, `launch`, `assignment`, `queue`, `usage`, `machine`; #4969 R2), so relay ingress
  admits each group; a group the relay does not name still refuses the record
  ([roster-r2-transport.md](../design/roster-r2-transport.md)). No producer publishes R2 groups
  until reader negotiation and relay-side omission for old readers land (#8996).
  A signed record that carries metadata (any session `metadata` or `machineMetadata`) signs `sig` over
  its base, the record without that metadata or `msig`, and carries `msig` over the whole record minus
  both signatures under the context `agent-bridge fleet registry metadata v1`, so a relay can serve the
  base unchanged to a reader that did not take every group it carries. Ingress refuses signed metadata
  without `msig`, and `msig` without `sig` or metadata (shard views carry none); unsigned metadata
  carries neither. A reader lists the groups it takes whole in `hello.registry.metadata`, an array of
  at most 16 unique strings drawn from the group names above; unknown names are ignored and anything
  malformed counts as none. The relay does not project and no host advertises yet (#8996 N2, N3).
  `o` holds 1..7 `untrusted` observations, each used by at
  least one group; only `usage` takes a `partial` one. `displayRole` needs a person or
  launcher claim and a known value `{role,roleId?}` (including `manual`, with a canonical
  lowercase v4 UUID when present); `name` needs a person, launcher or host-observed claim,
  a known `{source}` of `person`/`launcher`/`import`, and the row's top-level `name`, or a person's
  clear: a person claim with `{source:"person",cleared:true}` on a row with no top-level `name`
  (`cleared` is only ever `true`);
  `lifecycle` needs a launcher claim and a known
  `{class,policyRef,protected,keepAlive,endWhenIdle}`; `launch` needs a launcher claim or
  host observation and lowercase UUIDs, with each session/activation pair whole and no launcher
  pair for a person; `assignment` needs any of the three claims, ids (the repository may be an
  `owner/name` label), a sha `head` (on a ref, only
  a PR's), at most 4 refs and a branch label that is never a path; `queue` and `usage` are host
  observations only: `queue` is `{depth,oldestAt}` with `oldestAt` null exactly when depth is 0 and
  otherwise no later than the observation; `usage` is `{buckets,coverage}` with at most 4 buckets of
  `{provider,unit,used,scale,windowId}` (tokens/credits, scale 0..9), `partial` coverage exactly when
  the observation is partial, and no buckets only when coverage is complete. Unknown is null.
  Every value names its source in its observation; a reader that sees a host observation and a claim
  disagree takes the observation. No claim authorizes, routes or seats anything. Seat, holder,
  binding and custody stay out of metadata. Duplicate/unknown members,
  malformed tuples, wrong types, other enrichment groups and over-budget
  metadata refuse the whole record. The enclosing `metadata` key must be
  unescaped. Its budget charges 12 bytes for the canonical key/colon/comma
  plus the raw value's UTF-8 bytes, including value whitespace; surrounding
  formatting whitespace is excluded, but still counts against the raw record cap.
  Record-level `machineMetadata` uses the same envelope with 1..4 observations and
  the `identity`, `load`, `connectivity` and `counts` groups: `identity` is a person
  claim `{role,hostVersion}` (`general`/`agents`/`coordinators`/`ci-only`/`control-plane`,
  1..64 of `[A-Za-z0-9_.+-]`); the rest are host observations: `load`
  `{cpuPercent 0..100,cores 1..65535,availableMemoryMiB,totalMemoryMiB}` with available
  no more than total, `connectivity` `{hostOnline,relayOnline,lastSeen}` with lastSeen no
  later than the observation, and `counts` `{working,waiting,idle,ending,complete}`. The
  unescaped key is charged 19 bytes against a 512-byte budget. Machine metadata never
  overrides relay presence or decides placement. `ready` advertises `rosterMetadataMachineV1`.
  Existing displayRole/sessionRole stay independent; negotiated readers follow
  the extension's legacy/metadata role conflict rule. No metadata establishes
  routing, holder, grant or action authority.
  This ingress slice preserves metadata internally, but does not publish or
  expose it to legacy consumers. A host retains every session and machine group it
  validates, untrusted, on its internal rows; malformed metadata in a baseline or
  delta refuses that publication until a valid replacement, which never merges an
  omitted group back from an earlier revision. A group the host does not know (a newer
  relay's) keeps the publication: the host drops that group, and any observation only it used, from its row and
  never shows it, where the relay refuses it. Shard-carrier rows are read the same way. A host re-reading a record it
  has re-encoded measures each metadata budget on the shortest encoding, never more than the relay measured.
  Negotiated record/frame/session limits are unchanged.
  The signed size test measures even 64 nameless rows with the shortest role
  and a canonical role ID at 17,787 bytes (96-character signature reserve);
  maximum names/roles need 23,099. Neither fits the legacy 16 KiB budget.
  The negotiated 96 KiB cap does not itself enable metadata publication/projection.
  Optional machine `health` is sent only when this connection's `ready` advertises
  `rosterMachineHealthV1` and sharing is on. `hostVersion` and `updateState` each contain
  only `value` and `observedAt` (ISO 8601). Version is a bounded numeric release version;
  update state is `current`, `pending` or `failed`, from the locally reporting updater,
  never its diagnostic text. Unknown fields are absent. Health the relay's reader would refuse is
  omitted before signing, not the whole record. Both observations refresh on
  the existing heartbeat without causing extra publishes; update state observes the
  last local report only while that app channel is open. This timestamp is the host's
  reading of held state, not the app report's time. The PWA's signed registry reader
  accepts health without exposing it in its session projection. `fleet.list` includes health in its per-machine projection
  (paged or unpaged) only from a matching machine record signed by its pinned, serving,
  noncolliding roster hostSign key with AcceptHostSign enabled. Offline, replayed or
  older-than-60-second records and observations are omitted; an observation more than
  60 seconds ahead is omitted too. Authority and age are rechecked on every page; health is informational, never authorization.
  Optional `laneDelivery` is `{value, since, observedAt}` while the host has stopped lane delivery (messaging audit item 5):
  `value` is `journal`, `worker` or `pump-exception`, `since` is when it stopped, and the member is absent once delivery
  resumes. The host sends it only when `ready` also advertises `rosterLaneDeliveryV1`, because older relays refuse an
  unknown health member; extra members or other values reject the record. `fleet.list` shows it as the machine's
  `attention`, `lane delivery stopped: <value> since <UTC time>`, under the same 60-second freshness rule.
  Optional `devBoxKeepAwake` is `{value: "may-hibernate", observedAt}` after a failed/blocked
  keep-awake pass or an uncertain stand-back, while keep-awake is enabled. It requires
  `rosterDevBoxKeepAwakeV1` in `ready`; other values or extra fields reject the record.
  It refreshes on the existing heartbeat and uses the same signature/age checks. `fleet.list`
  appends `Dev Box may hibernate` to machine `attention` without replacing a lane warning.
  Success clears it; a busy pass or diagnostic dry run does not. No account or diagnostic text is sent.
  Optional `hostChannel` (`release` or `dev`, the host's build) and `hostArch` (`x64`, `arm64` or `x86`, its process
  architecture) are `{value, observedAt}` beside `hostVersion`, on every heartbeat (owner, Dec 15: the fleet view shows each
  machine's version, channel and architecture from the roster only). They require `rosterHostBuildV1` in `ready`; other values
  or extra fields reject the record. A reader from before them drops the whole health block, so hosts read them from v0.1.14320
  and publish them (`MachineHealth.PublishHostBuild`) only in a release after every host reads them. `fleet.list`
  carries them in `health`, and its text line appends `<channel>/<arch>` after `minimum=` when the roster has either.
  Optional `viewOnly` (`{value, observedAt}`) says why the host takes no answers, replies or launches from other devices, as
  one fixed code: `config` (`readOnly` in its config), `config-problem` (its config could not be read) or
  `agent-ha-bridge` (agent-ha-bridge runs beside it), as its hello's `readOnly`; absent when it does. Optional
  `discoveryHeld` (`{value: "held", since, observedAt}`) says its session discovery has been held since `since`, never why
  (the host's reasons name processes). Both are for the Fleet page; they require `rosterHostStateV1` and are published
  (`MachineHealth.PublishHostState`) like `hostChannel`.
  Optional `rosterStats` (`{value, observedAt}`) is the host's own roster performance as a band word only: `ok`,
  `degraded` or `poor` (owner, Dec 15). The figures behind it (read misses, latency percentiles, staleness) never ride the
  roster; they go over E2E only. A band change wakes a publication; its observation time does not. It requires
  `rosterStatsV1` and is published dark (`MachineHealth.PublishRosterStats`) until every host reads it, like `hostChannel`.
  Optional `load` (`{value, state, measuredAt?, observedAt}`) is the host's health band ([ui.md](../design/ui.md) §6.6.1):
  `value` is `healthy`, `tight`, `full` or `not-measured`; `state` is the load reading's `fresh`, `partial`, `stale` or
  `unavailable`, always `not-measured` when stale or unavailable; `measuredAt` is when it was sampled, absent only when
  unavailable. Never a figure: CPU, memory and the heaviest sessions stay on the end-to-end load channel
  ([v1-machine-load.md](v1-machine-load.md); owner, Dec 15). Absent while the host's load sharing (`load.enabled`) is off.
  It requires `rosterLoadBandV1` and is published (`MachineHealth.PublishLoadBand`) like `viewOnly`; hosts read it from v0.1.14553.
  The publisher reserves signature room before signing once, retaining health inside
  its 16 KiB record budget while truncating least-recent sessions if needed.
  Optional session evidence is `stale, attention, openAsks, unsentLength, unsentHash,
  observedAt, lastReplyAt, provenance, senderVerified, owner, pr, finished, startedAt`, with the bounded types and
  rejection rules in [agent-operations.md](agent-operations.md#fleetlist).
  `startedAt` is the publishing host's bound process start, UTC whole seconds only;
  it remains absent when unknown and is preserved by host peer reads, including stale cached rows.
* **Same account only.** Records are never logged, never in the roster blob, and
  are dropped when the host's socket closes. `online` is false, and `record` null, when the host
  is gone or has sent nothing for 60 seconds.
  With the `azure` backend the relay also keeps a snapshot (`registry/v1.json` in the roster
  container, written at most every `FlushEvery` when changed, never while draining) of the
  last host-confirmed records still within their quiet minute, including recovered rows
  awaiting confirmation. Each stored row retains its original relay receipt time (`seen`);
  flushes and repeated restarts never renew it. Legacy rows without `seen` receive one
  recovery deadline, persisted on the first flush. A restarted relay loads it before it listens and holds
  each row as stale: shown at once, replaced by the host's next put whatever its order, and
  gone after 60 quiet seconds since that receipt like any record. Fleet readers retain recovered sessions as
  offline, non-actionable history until confirmed; expiry is persisted even without subscribers.
  Forgetting the machine drops it, and public
  counts skip it until confirmed. A failed read starts empty, a failed write
  retries, and neither blocks a put; memory and off backends keep the registry volatile. The
  blob holds account ids and records at rest; at-rest controls are
  [#6406](https://github.com/danswett/agent-bridge/issues/6406).
  This is today's best-effort recovery; the [durable-log amendment](../design/durable-partitioned-session-log.md#3-projection-freshness-and-replica-failover)
  replaces quiet-minute session loss only after its cutover gates.
  On an expired read or sweep, relay memory erases session JSON but retains ordering,
  last-seen and completeness metadata; an internal `truncated`-only projection keeps public
  counts conservative. Erased records stay offline until replaced; projections never go on wire.
  An erased record's pending offline announcement remains due even if UTC rolls back before the sweep.

* **`registry-subscribe`** (any device, no reply): from then until the socket closes, the relay sends that
  socket one `registry-changed` frame per change, for its own account only. A client that wants the
  current state sends `registry-get` after it: the reply proves the subscription is already in place.
  * `{ t, machine, online: true, record }` for each accepted `registry-put`; refused puts send nothing.
  * `{ t, machine, online: false, record: null }` when the host's socket closes, or when a held record
    has had no new snapshot for 60 seconds (checked every second, so within about a minute).
  * `{ t, machine, removed: true }` when a person's device forgets the machine.
  A device that never subscribes is never sent one. Frames are sent in order, one at a time, with the same
  10-second send limit as every other control frame. A subscriber that stops reading is bounded: at most
  32 queued frames or 4 MiB (plus one in-flight frame), after which the relay closes that socket with 1013 (try again later) and the
  subscription ends; it resyncs with `registry-get` after reconnecting. A `registry-get` reply and
  `registry-changed` frames are not ordered against each other, so a reader applies the epoch, `seq` and
  `at` order rule to both.

* **Revisioned registry stream (`ready.capabilities`: `registryStreamV1`).** Every successful
  `registry-get` frame, including the final `known` frame, additionally carries `generation`
  (16 lowercase hexadecimal characters) and `revision` (a nonnegative Int64). All frames in one
  response describe one atomic snapshot and carry the same watermark. The relay captures records,
  online/known metadata and watermark under the account's change gate, then releases it before any
  socket write. Existing `part`/`of` fields and the terminal `known` array still delimit completeness.
  Every `registry-changed` adds that generation and its next revision, including offline and removed
  events. Refused puts and reads do not increment the revision; changes advance it even without
  subscribers. Generations belong to in-memory account stream state and change when it is replaced.
  They are unrelated to a publishing machine's record `epoch`/`seq`.
  A revisioned reader subscribes before fetching its baseline, buffers concurrent changes, and
  bounds that bootstrap buffer at 256 changes or 2 MiB (sixteen maximum registry frames).
  It discards same-generation changes at or below the complete baseline's watermark. Only contiguous
  subsequent revisions may advance its published view. A gap, changed generation, incomplete
  baseline or disconnect invalidates that view; resync before answering from it. Old connections'
  callbacks cannot republish into a replacement connection. Full fetches are for connect/resync,
  not local queries; local parallel read/cache wiring is a separate host change.
  This is additive for old clients. A new revisioned reader requires the advertised capability,
  rather than silently treating an older relay's unordered events as a complete stream.
  These process-local cursors remain current until the [durable-log cursor contract](../design/durable-partitioned-session-log.md#3-projection-freshness-and-replica-failover)
  and separately negotiated capability are implemented and activated.

The host subscribes to source events before its first snapshot on each authenticated connection,
then coalesces source-observed changes, removals, discovery clear and committed host-name/launch-role
changes within a fixed 75 ms window (failed saves do not wake publication),
with a 20-second unchanged-content heartbeat. Pending failed-put backoff is retained across
reconnects before that first publication; retries wake at their deadline even if the source is quiet.
A discovery hold still publishes and heartbeats: held agents' rows stay published (their sessions are still read each pass,
so an exact-ID find of one is found during the hold) and the record is marked `truncated` without `total`, so readers treat it as partial, never as absence; `fleet.share=false` explicitly
publishes an empty list. Invalid session IDs are skipped and counted in `host.status`.
Failed puts back off to 30 seconds and report closed diagnostics codes, never session content.
On legacy truncation, `total` counts usable IDs; it stays absent during a discovery hold. Skipped-invalid-ID counts remain separate in host status.
Registry reads use relaxed JSON escaping to keep 64 maximum-length plus names within the
128 KiB registry-frame budget (legacy readers: see below). Other control messages and the put encoding are unchanged.
Records remain unsigned display hints; `fleet.find` remains fail-closed.

### Negotiated registry caps

The relay's `ready` advertises `registry` as
`{"maxRecordBytes":98304,"maxFrameBytes":131072}`, beside `blobs` and `feedback`.
Only `registry-put` ingress and `registry`/`registry-changed` frames gain the
128 KiB whole-frame budget; binary, handshake and other control limits do not change.
The dependent host-budget slice (R2) requires both advertised caps before using a
signed-record budget above 16 KiB, clamped to its own 96 KiB ceiling. Until that slice,
hosts keep the 16 KiB budget. Absent or malformed advertising must mean exactly 16 KiB,
read afresh on every connection. R2 adds `RegistryStreamProtocol.RecordBudget` as the shared
enrichment-selection seam: full enrichment only at the negotiated budget and role-only
to older relays, never trimming an enriched list to fit. The R1 representative full-enrichment
vector needs 73,417 signed bytes for 64 rows at maximum signature width,
so all 64 rows fit under 96 KiB.

A reader advertises the largest registry frame it takes in its `hello`, as
`registry: { maxFrameBytes }` (this client sends 131072). A reader that does not
advertise keeps the legacy 65,561-byte frame, and the relay never sends it a larger
or trimmed registry frame:

* its `registry-get` is answered by one `{ t: "registry", id, error: "too-large-for-client-update-needed" }`
  whenever any reply frame would exceed its frame, with no machine frames;
* a `registry-changed` frame that would exceed it closes the subscribed socket once with 1012
  and reason `too-large-for-client-update-needed`, invalidating deployed readers' cached views;
* `ready.capabilities` omits `registryStreamV1` while any held record encoded with the reply's
  JSON encoder could exceed its frame (less a 1 KiB envelope reserve), so an older client reports
  the stream unsupported instead of failing its baseline read and reconnecting in a loop. If records outgrow an offered stream before
  subscription, the socket closes once as above; otherwise an unoffered subscription is ignored
  while records still exceed the frame. Explicit reads return update-needed without another close.
## Storage

In memory by default, so a restart forgets every offline machine (online ones are recorded
again as they reconnect). With `Relay:Roster:Backend` `azure` the relay keeps one JSON blob
per account in its own storage account (`infra/modules/roster-store.bicep`; see
[relay-deploy.md](../relay-deploy.md#machine-roster)), reached by the app's managed identity
with no key.

This machine-roster storage is distinct from the proposed [durable session log](../design/durable-partitioned-session-log.md);
the amendment does not change this backend's current defaults or restart behavior.

* **Names.** `v1/<hex>.json`, where `<hex>` is an HMAC-SHA256 of the account id under a key
  derived from `Relay:TokenKey`, so a name says nothing about whose roster it is. A stored
  roster requires the token key: a per-process key could not find it again after a restart.
  Rotating the token key (which signs everyone out anyway) orphans every roster; they then age
  out under the lifecycle rule.
* **Contents.** `{ "v": 1, "machines": [{ "id", "name", "kind", "lastSeen", "start"? }], "forgotten": { "<id>": "<when>" } }`.
* **Two relays at once.** Writes are conditional on the blob's ETag, so a draining relay and
  its replacement cannot lose each other's changes: a write against a copy that has changed is
  refused, and the writer reads, merges and writes again. The merge is three-way, against the
  copy the writer last read or wrote: a machine both have keeps its latest sighting; one only
  storage has is added unless this relay let it go since; one only this relay has is kept unless
  storage has dropped it (forgotten or capped by the other relay) and this relay has not seen it
  since. So a relay holding an old copy never brings back a machine forgotten elsewhere. A relay
  also reads each account's roster again a minute after first reading it (after a relay handing
  over has written its last) and every 10 minutes after that while any of the account's devices
  is connected, and sends them `presence` if what they are told has changed. Forgets
  are also stored, at most 256 per account for a day, to settle a forget on one relay against
  the same machine seen on the other at the same moment: a machine shows only if seen after it
  was last forgotten.
* **Ageing out.** A roster whose hosts have all been offline for 180 days is deleted by the
  storage account's lifecycle rule. A roster left with no machines and no forgets is deleted
  by the relay when it next writes it.
* **When the store is down.** Admission waits at most 5 seconds for an account's roster, then
  goes on without it. The writer reads it again every few seconds while any of the account's
  devices is connected, and sends them `presence` once it has it; and it reads it before
  writing anything, so a roster is never overwritten by what one relay happened to see.

Logs and metrics carry no account, device, name or blob name: `relay.roster` counts loads,
writes and forgets by outcome only.
