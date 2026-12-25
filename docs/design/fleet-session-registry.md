# Fleet session registry and name lookup

**Dec 9 design amendment, not activation:** [Durable partitioned session
log](durable-partitioned-session-log.md) selects #6406's Option A for lifecycle,
fields and offline recovery behind replicated relays. It supersedes the
memory-only/republication recovery target below, not current runtime behavior,
signature requirements or action authority. The relay remains single-replica.

Status: design note (slice 3a of the Home Assistant retirement epic, #1396);
partially implemented, as recorded below.
Revised after Engineering and Trust review (PR #1422). Feeds #1400 (roster fields), #1412 (agent
list operation), #1399 (name lookup) and #1406 (one client protocol). It does not touch the
messaging cut-over (#728), which stays first.

Implementation update, November 10, 2026 (Pacific), fleet #238: the host now wires the
#1791 publisher core to each authenticated relay connection, retaining its epoch/sequence
and pending failed-put backoff across reconnects. `fleet.share` is passed explicitly; failed puts use bounded monotonic
backoff and content-free host status; invalid IDs are skipped and counted. Read replies
preserve the put path's relaxed escaping and are byte-budget tested. Records are still
unsigned; signing, name-lookup authority and the 24-hour dual run (slice 11) remain open.
This is not deployment or live-parity evidence. HA remains the explicit rollback.

Implementation update, November 11, 2026 (Pacific), #2151: name-only lookup replaces
the first-machine-pin requirement, following fleet #171/#433. A unique verified live
match returns `found`; every result carries `fleetScope`, the authenticated relay
account ID captured with that roster read. Caller-supplied scope/account fields cannot
select another fleet. Missing scope refuses explicitly. Reconnect during a read refuses.
Roster verification is unchanged: unsigned records remain unverified until `hostSign`; the messaging-only exception below does not set `Verified`.
The typed result carries optional `model` only when supplied by the authenticated
roster, never inferred from the request or name. The publisher and relay allow-list
still exclude model; this does not enable live model-checked broadcasts (#416).
The operation runs on any connected host; nodes leaving are handled by the relay's
existing liveness rules. No placement pin, persistent lookup state or new component is added.

Design update, November 12, 2026 (Pacific), #2360: Engineering approved
[explicit enrollment and signed replacement ordering](https://github.com/danswett/agent-bridge/issues/2360#issuecomment-6838324533).
This is documentation only, not an implementation or deployment claim. The four follow-on
workstreams below do not enable routing; #1776 remains the independent verification gate.

Windows App enrollment, #2519 / S-N1 Part B: local person cards now offer an
explicit public fleet label in Details, with the relay disclosure before Save.
The draft starts blank, never from session content. The existing `session.rename`
result supplies the visible duplicate warning only after success; missing or
unrecognized status from an older host is explicitly unknown. Remote, read-only,
unknown-agent and stale cards cannot save. No routing or caller authority changes.
The host CLI's existing person-only `rename` command also shows the disclosure
on stderr before submitting the label, then a saved/cleared result and duplicate
notice only after the host confirms the requested session and label. Missing,
unrecognized or non-string duplicate status means unknown. Stdout remains the
host's JSON result for existing callers; a failed or mismatched save emits no
saved result. The PWA half remains follow-up and requires its own approved
enrollment authority, not a new remote rename path here.

Source baseline for #2360: `d51108263f399fa1dc4bf81d38b30cf31ff2232e`.
Runtime evidence follows; the PR #1422 plan is historical, not shipped reader/client behavior.

Host implementation, November 16, 2026 (Pacific), #2518 / S-N2a:
`FleetPublisher` uses only discovery's `ISessionSource.ProcessOf` binding for optional
`startedAt`, floors to UTC whole seconds and omits unknown starts. A host restart
re-observes the still-live process; a replacement process supplies its own start.
The publisher fits entries before signing, reserving 105 bytes for the P-256
signature field (at most 96 base64url characters plus 9 JSON bytes). It signs the
final bounded record once and checks its serialized size against the connection's
negotiated record budget (16 KiB for a legacy relay), retaining recent state
changes and marking omissions with `truncated`/`total`. S-N2b's strict relay
allow-list/total semantics and S-N2c's vectors must precede deployment of this
publisher. This slice changes neither verification nor selection.

Own-account messaging exception (owner, Nov 20, 2026, 21:22 PT): [AP5-lite](../protocol/agent-lite.md) local `fleet.find`/`fleet.list` uses fresh present-host rows marked `trust: "own-account"` while messaging is on, even without a verified roster. `found.session.trust` and list-row `trust` authorize messaging routing only, never launches, stop, phone approval or remote manage. Off or kill refuses routing as `off`; presence and registry must stay bound to one current connection snapshot whose account still matches the host's current identity account, or the read refuses `notSameAccount`, naming both accounts by their last four characters and the `agent-bridge whoami`/`agent-bridge sign-in` fix. A reconnect to the same account is read once more, wholly from the new connection; no connection, or a second reconnect, refuses `notConnected`, except a second reconnect for another account, which refuses `notSameAccount` (#5897). The actual send still requires own account and matching channel key. Statements below forbidding unsigned routing describe the roster-governed path and future replacement selection, not this temporary exception.

Reader core, slice RC (#2462, part of #1776): `FleetRegistryReader` (`src/AgentBridge.Host/Fleet/FleetRegistryReader.cs`)
holds registry state from `registry-get` replies and `registry-changed` frames (order rule, 60 s `at` rule, purge on
`removed` and on a get that no longer lists a machine, 24 h cache on the monotonic clock). It has a verification seam for
`hostSign` and nothing is wired to `fleet.list` or `fleet.find` yet; records stay unverified.

Owner decisions (relayed by Engineering, Nov 22, 2026 Pacific): S8 is kept: Home Assistant may remain possible as an
optional Slipgates client on the normal client protocol (no side door, no extra privileges); nothing in Home Assistant
is required for Slipgates. The slice 11 dual run stays the gate before the HA connector is removed (S7). The suspension of
`hostSign` (the Nov 20 own-account messaging exception above) stays temporary; R/#1776 remains a later slice. This
replaces an earlier relayed note that S8 was dropped.

## Summary in plain English

**The problem.** Today only Home Assistant (HA) knows, in one place, which sessions exist on
which machines, what each is doing, and how long it has been doing it. The relay knows machines
only. Scripts and agents that need "which session is `SG Quality Lead`, and is it idle?" ask HA.
The goal is that nothing depends on HA.

**The idea.** Each host tells the relay a short, fixed list of facts about its own sessions. The
relay hands that list to the other devices of the same account. Every client reads it the same
way, with the same operation: the PWA, the Windows and Mac apps, iOS, Android, an agent through
the MCP tools, a future HA component, and any third-party client. There is no private path for
any of them.

**What the relay will see (new).** For each session: a stable session handle, an optional name
(at most 64 plain characters, see "Names"), a coarse state (`working`, `waiting`, `idle`,
`ending`), the time it entered that state, which machine it is on, and whether that machine is
online. The approved #2360 extension adds an optional process-start time for replacement
ordering, not transcript metadata. A session with no name that a person set on the host is listed without
one; prompt text, model-written titles and folder names are never used as a name.

**What it did not see before.** Today the relay sees machine names and last-seen times, never a
session. Session names and states have only ever travelled inside the end-to-end channel. So
this is a real new disclosure: a name such as `SG Quality Lead` and "waiting for 40 minutes"
become visible to the relay operator. It will never see prompt text, question text, paths,
repository, branch, model, transcripts or tokens, and a test pins that.

**Who can read it.** Only devices and hosts of the same account (person devices, and a person's
own hosts). An agent never connects to the relay: it asks its own host, on a credential with the
`read` scope, and gets only its own account's sessions. A client that is not a person (an HA
component, a third party) must be paired as a normal client first and gets the same read-only
view; its pairing is a separate design (S6). Another account's sessions never appear.

**What is true today, and what is not promised.** Protected `hostSign` custody landed in #1782;
registry signing and trusted reader integration remain held under #1776. Device agreement keys
cannot sign (agent-principals.md section 2); custody alone does not establish enrolled authority.
Until the signing and verification dependencies land,
**the relay can invent, change, hide or replay any record, and no client can tell.** So
an unsigned record is only a display hint, like presence is today: clients may show
it labelled "unverified"; outside the own-account messaging exception, name lookup never returns "found"
or routes a message from it. When #1776's signing and trusted readers land, a forged
or altered record is rejected. Even then the relay can still read the list, hold it back, or show
a copy up to 60 seconds old. The list is held in relay memory; Azure backends also
checkpoint it in a separate registry blob, not the machine roster. Recovered rows
remain stale until host confirmation and retain their original receipt deadline
across restarts. Session payloads never enter logs or metrics.

**Names are not trusted text.** Enrollment is person-only, but a same-user process can tamper
with host state; caller classification is a safety rail, not proof of identity. A name is
display text from an untrusted source. It never
carries an instruction to an agent: an agent that looks up a name gets back only typed fields
(session handle, machine, state, time), and sees a name itself only when it asks for names on
purpose, which marks it as having read untrusted content.

**Decisions needed** (details in "Decisions", below):

1. Owner and Trust: accept relay-visible names, coarse states and optional process `startedAt`.
2. Owner: whether each machine can switch sharing off, and the default (proposed: on for
   own-account, with a per-machine off switch).
3. #2360 confirms existing person-only `session.rename` through the Windows app backend or
   host CLI; the new app enrollment entry point and CLI disclosure belong to S-N1 below.
4. Engineering: records stay unverified until #1776's signing and trusted readers land; nothing may rely on
   them for routing before then. Confirm, and decide whether roster v2 must land before slice 2.
5. Engineering: confirm the build order, the resized slices and the numeric limits.
6. Owner: non-person client pairing (Decision 6 below).
7. Superseded by #2151: name-only lookup is canonical; verification remains required.

## What exists today (#2360 source check)

| Runtime evidence at the baseline | Checked source |
|---|---|
| Host-owned names, durable save, normalized load | `src/AgentBridge.Host/Fleet/FleetNames.cs:8-23,35-54,67-84` |
| Name delegate wired; no title import | `src/AgentBridge.Host/Program.cs:678-679`; `src/AgentBridge.Host/Fleet/FleetPublisher.cs:40-45` |
| App/HostCli-only rename; existing CLI; app control still pending | `src/AgentBridge.Host/LocalApi.cs:34-42`; `src/AgentBridge.Host/Program.cs:162-181`; [local-pipe](../protocol/local-pipe.md#person-set-fleet-names-sessionrename-1777) |
| Workspace parser ignores `user_named`; Claude titles are content | `src/AgentBridge.Host.Core/Parsing/Workspace.cs:6,33-34`; `src/AgentBridge.Host.Core/Parsing/ClaudeParser.cs:138-142` |
| Relay limits and strict current allow-list | `src/AgentBridge.Relay/RelayHub.cs:224-252,510-513`; `src/AgentBridge.Relay/RelayOptions.cs:15-16`; `src/AgentBridge.Relay/RosterFields.cs:18-27,63-80` |
| Parser reads no at/seq/epoch/sig, never sets Verified; live names unverified unless incomplete wins | `src/AgentBridge.Host/Fleet/FleetList.cs:13,50-103,185-204` |
| Both fleet ops need agent.hello/read; signing custody and roster key APIs are not enrollment | `src/AgentBridge.Host/Fleet/FleetList.cs:215-227`; `src/AgentBridge.Host/HostSignKey.cs:10-25`; `src/AgentBridge.Roster/RosterState.cs:35-42`; `src/AgentBridge.Roster/EntryBody.cs:42-45` |

## Options

**A. Host-published registry through the relay (recommended).** One small list per machine, held
by the relay in memory, delivered to the account's other devices. Gives one cheap read (a client
needs one socket, not a channel to every host), works while a machine's own channel is down, and
meets the 5 s and 60 s targets. Costs: the relay learns names and coarse states, and until
#1776's signing and trusted readers land the records are unverified.

**B. End to end only.** Every reader opens a channel to every host and calls `sessions.list`.
Nothing new leaks and everything is already authenticated by the channel. Costs: every reader,
including a script or HA component, must hold a Noise identity and reach every host; an offline
machine gives no answer at all; N machines means N channels. That is the path #1396 is moving
away from. Keep it as the fallback for full detail (`session.get`) and as the only way to get a
verified answer before #1776's signing and trusted readers land.

Recommendation: A for the registry, B unchanged for anything richer than the allow-list.

## The registry record

Target signed record after #1776 and the #2360 extension, not today's wire output.
The current publisher omits `startedAt` and `sig` (`FleetPublisher.cs:45,53-56`).
All members are required unless noted.

```json
{
  "v": 1,
  "machine": "<device id>",
  "epoch": "<16 hex>",
  "seq": 18204,
  "at": "2026-11-09T09:12:44Z",
  "truncated": false,
  "sessions": [
    { "id": "<16 hex>", "node": "agent_bridge_<16 hex>", "name": "SG Quality Lead",
      "state": "waiting", "since": "2026-11-09T08:32:10Z",
      "startedAt": "2026-11-09T08:00:00Z" }
  ],
  "sig": "<base64url>"
}
```

* **Allow-list.** Exactly `v`, `machine`, `epoch`, `seq`, `at`, `truncated`, `total` (only when
  truncated), `sessions` and `sig`, and per session `id`, `node`, `name` (optional), `state`,
  `since` today; the planned contract adds optional `startedAt`, omitted when unobservable.
  Today's relay refuses that field (`RosterFields.cs:26,68`); deploy the reviewed new
  allow-list before its publisher. Optional `sessionRole` (`one-shot` or `lead`, #4745, [roster.md](../protocol/roster.md))
  is allowed too, only toward a relay that advertises `rosterSessionRole`. Optional `displayRole`
  (`lead`, `builder`, `reviewer`, `helper`) is separately negotiated with `rosterDisplayRole`;
  see [roster.md](../protocol/roster.md). A1 evidence (`attention`, `openAsks`, `observedAt`) is separately
  negotiated with `rosterEvidence`, from existing host state only (see "Host-side evidence producer").
  Accepted optional evidence shapes do not authorize the declined composer capture. These additions do not allow arbitrary fields. No `cwd`,
  `repository`, `branch`, `model`, `question`, `title`, summaries, counts of tokens, or anything
  from a prompt or a folder.
* **name** (optional). Present only when the session has a name that came from an allowed source
  and passes the filter in "Names". Absent otherwise. At most 64 characters.
* **state.** One of `working`, `waiting`, `idle`, `ending`, the v1 session status. `since` is when
  the session entered that state (v1 `statusSince`, v1-sessions.md:1792). "Time in state" is
  `now - since`, computed by the reader, so the record does not change every second.
* **epoch and seq.** `epoch` is 16 random hex digits chosen when the host process starts; `seq`
  starts at 1 in each epoch and rises by one per snapshot. Neither needs to be stored across a
  restart (see "Freshness and replay").
* **truncated and total.** `truncated: true` when the host has more usable live session IDs than it may
  publish, or discovery is held for an agent kind. Held kinds' rows stay published (their sessions are still read each pass),
  so they remain findable, and the record says absence is unknown; `total` is absent during
  a hold because the usable count is unknown. Otherwise `total` is the usable count for count/byte
  truncation. Invalid IDs are skipped and counted in host status.
  See "Size and paging".
* **sig.** Optional in `v: 1`. Absent until #1776 implements registry signing; see "Signing".
* **machine online.** Not in the host's record: the relay adds it from its own socket knowledge
  (see "Freshness and replay").
* **machine display name.** The relay already sends the machine's `name` beside `record`.
  `fleet.list` rows and `fleet.find` machine/session/candidate objects expose it as optional
  `machineName`, independently of session-name content requests. It is trimmed display text,
  capped at 64 raw UTF-16 code units before trimming. Control, format, unpaired surrogate and
  line/paragraph separator characters (Cc, Cf, Cs, Zl, Zp) are rejected before trimming;
  ordinary Unicode and valid emoji pairs stay. Missing, non-string, empty, overlong or
  excluded-character values are omitted, never guessed.
  This adds no relay disclosure; `machine` remains the ID and optional lookup filter, not the display name.

## Size and paging

The hard limit is 65,561 bytes per WebSocket frame (`Wire.cs:17`); a bigger frame kills the
socket (`RelayHub.cs:261-264`). So no frame may ever be built from "all machines". The limits:

| Limit | Value | Why |
|---|---|---|
| Sessions per machine snapshot | At most 64, also byte-budgeted in the planned publisher | Count ceiling, not a promise that 64 named entries fit |
| One session entry (planned) | Previous 230-byte estimate + 35 bytes for `,"startedAt":"YYYY-MM-DDTHH:mm:ssZ"` = 265 | 64 x 265 = 16,960 bytes, already over 16 KiB before headers |
| One snapshot (`record`) | 16,384 bytes (16 KiB) | Budget actual UTF-8 including header/signature; with a 500-byte header estimate, 59 x 265 + 500 = 16,135 |
| One relay frame | 24,576 bytes (24 KiB), always one machine | Under 40% of 65,561 |
| Machines per account | 32 (`RelayOptions.cs:16`) | At most 32 machine frames plus one `known` frame |
| `known` frame | 32 entries of about 150 bytes, under 8 KiB | Known-machine metadata with socket liveness, no sessions |
| `registry-get` | Per socket a token bucket: burst 20, refill 10/s. Per account, across its sockets: burst 50, refill 50/s. Past either, `slow-down` (#1396; named constants in `RegistryReadLimit`) | A get returns up to 33 frames, about 512 KiB worst case, so 50/s is about 25 MB/s per account at the extreme; the old one-in-2-s rule made every send's `fleet.list` collide |

* **One machine per frame.** A `registry-get` is answered with one `registry` frame per machine,
  then one `known` frame, each tagged with the request `id` and `part` and `of`. There is no
  aggregate frame, so the account total can reach about 530 KiB over time without any single frame
  coming near the limit.
* **A put over the cap.** The relay checks size before parsing. A `registry-put` frame over
  24 KiB or a record over 16 KiB is refused with `too-large` as a text reply; the socket stays
  open and the old record stays in place. (A frame above 65,561 bytes still closes the socket,
  as today, but a conforming host never builds one.)
* **More than 64 usable sessions.** The host publishes the 64 with the most recent state change, sets
  `truncated: true` and, unless discovery is held, `total` to the usable count; planned byte fitting may publish fewer
  (59 in the estimate above), also marked truncated. Both fields are signed once signing exists. Nothing is
  silently dropped: see "Names and lookup" for how `fleet.find` reports an incomplete list.
  Hitting the cap is logged on the host as a count, never a name.
* **Planned byte truncation.** The arithmetic is a conservative estimate, not a serializer
  guarantee. S-N2a fits signed bytes, marks count/byte omissions `truncated`; S-N2b validates
  `total > published count`, not today's `total > 64` (`RosterFields.cs:52`).
  Today the publisher rejects oversized records rather than
  byte-truncating (`FleetPublisher.cs:57-60`). The 64-session cap does not rise; the record and frame caps are now negotiated ([roster.md](../protocol/roster.md#negotiated-registry-caps)).

## Relay frames

New text frames. `registry-put` is accepted only from a `host` device (`RelayHub.cs:14, 17`) for
its own machine id; a person device (`app`, `pwa`, `phone`) cannot put. The relay only ever answers
a socket from the same account, counts every frame against the frame rate
(`RelayHub.cs:257`), and never sends a registry frame to a socket that has not asked for one.

```
host  -> {"t":"registry-put","record":{…}}              full snapshot of that host (≤ 24 KiB)
any   -> {"t":"registry-get","id":3}                    reply: one "registry" frame per machine, then "known"
any   -> {"t":"registry-subscribe"}                     start receiving registry-changed (until the socket closes)
relay -> {"t":"registry","id":3,"part":1,"of":3,"machine":"…","name":"…","online":true,
          "lastSeen":"…","record":{…}}
relay -> {"t":"registry","id":3,"part":3,"of":3,"known":[{"machine":"…","name":"…","lastSeen":"…","online":false}]}
relay -> {"t":"registry-changed","machine":"…","online":true,"record":{…}}   one machine, on change
relay -> {"t":"registry-changed","machine":"…","removed":true}   machine forgotten or revoked
```

* **Opt-in, not a capability flag.** The relay `hello` carries only token, key, kind and name
  (`RelayHub.cs:216-225`), so there is no hello capability to announce. Instead a client opts in by
  sending `registry-get` or `registry-subscribe`; a client that never does is never sent a registry
  frame, so old clients are unaffected. (An earlier draft called this `fleet.registry` in `hello`;
  that does not exist.)
* The relay validates shape, allow-list and size, keeps the newest accepted record per machine in
  memory, and forwards. It does not interpret names or states.
* `known` carries same-account machine metadata, last-seen time and socket `online` state,
  with **no sessions**. A machine's registry frame takes precedence over this metadata.

## Freshness and replay (5 s and 60 s)

The relay's own received-time/sequence checks are not independent reader verification
(`RosterFields.cs:110-141`). `RelayFleetRoster.Read` now implements the order rule, the
in-memory cache, the purge of unlisted machines, and pinned-roster membership (#2643).
The relay's `registry-subscribe` and `registry-changed` (slice 2b) exist. `FleetRegistryReader` (slice RC)
applies the 60 s `at` rule, `registry-changed` frames and `removed` purges the same way; it is not yet
wired to `fleet.list`. Signature checks are still to come (#1776).
The PWA's port (slice 6) is `pwa/js/fleet-registry-view.js`, case for case except where its header says it is stricter, plus `offline()` for a dropped
socket (a held copy reads live again only once a record arrives after it) and `nextExpiry()` so a visible
fleet redraws when a copy goes stale. It shows unsigned records labelled unverified; the signature-only
`fleet-registry-reader.js` stays for roster v2. `pwa/js/connection.js` feeds it: subscribe then get, only with
`registryStreamV1`. A baseline must match its get and carry whole parts. Changes that arrive first are buffered
(256 frames, 2 MiB), and only contiguous revisions apply. A gap or new generation asks again after 1, 2, 4, 8, 16 s,
and a dropped socket marks every copy offline.

* Connections subscribe before forcing a snapshot, subject to retained failed-put backoff. Source/removal,
  discovery-clear and committed name/role/launch-offer changes wake a serialized publisher through a bounded,
  fixed 75 ms window that never slides. Observers drain during put I/O; in-flight changes recheck the newest
  view; agents held before or after the snapshot keep their rows and the record is marked truncated. Unchanged content heartbeats every 20 s; backoff survives reconnects
  and retries quiet sources. State is host-process memory; observers dispose on disconnect/cancel, with existing
  node-offline semantics. Timing starts at source observation, not filesystem discovery or live network latency.
* The relay marks a machine's held session record offline when its host socket closes, and sets `online: false`
  after at most 60 s without a heartbeat for half-open sockets. The row then shows offline within
  1 minute.
* A connected host without a registry record is online from its `known` socket state, with no
  sessions. This never overrides an expired registry frame's offline state.
* **One staleness rule, used everywhere.** A reader treats a record as live only when its `at` is
  within 60 s of the reader's own clock (earlier or later) **and** the relay says the machine is
  online. Anything else is stale: its sessions are shown as "last seen at …" and never returned as
  live by `fleet.find`. There is no separate 5-minute window.
* **Order.** Within one `epoch` a reader rejects a record whose `seq` is lower than the
  last one it accepted from that machine. Equal is accepted: the relay serves the same snapshot on
  every read until the host's next heartbeat, and `seq` rises only with a new snapshot. Once a reader
  holds an order for a machine, a record whose `epoch`, `seq` or `at` is missing or malformed is
  rejected too (#3262). A new `epoch` is accepted when its `at` is later than the
  `at` of the last record accepted from that machine. So a restarted host (new epoch, `seq` back at
  1) is accepted without any state kept on disk, and an old epoch's records are refused after a
  newer one was seen.
* **A fresh reader.** A reader with no history can be shown an old snapshot, but only one whose
  `at` is within 60 s of its own clock, so a replay is worth at most 60 s of lag. Once signing
  exists the relay cannot change `at`; before then it can show anything (see "Signing").
* **Revoked or forgotten machines.** When a machine is forgotten or removed (the roster's
  `forgotten` list, roster.md:157) the relay drops its record at once and sends every subscribed
  socket `registry-changed` with `removed: true`; a `registry-get` simply omits the machine. A
  reader that gets `removed` deletes its cache for it. It does not refuse the machine forever: a
    forgotten machine that connects again is the account's again (roster.md:128), so the reader
    accepts the next valid record of any epoch once the machine is listed again in `registry` or
    `known`: after `removed` the reader treats the machine as having no history, because a machine
    that merely reconnects keeps its epoch and a higher `seq`. A
    reader that was offline learns it from the next `registry-get`, which no longer lists the
    machine, and drops cache entries for machines not listed in `registry` or `known`.

## Connection-local registry views (supersedes #1396 single-flight)

The [host-local read contract](local-fleet-registry.md) replaces the shared `registry-get`
and 1 s reuse window. `fleet.list`, `fleet.find` and Lite roster reads project immutable
views published from the connection's registry stream and presence snapshots. Queries
do not fetch, wait for a single flight or take the writer's parse/cache lock.

* **`fresh: true` means locally fully published.** For `fleet.list`/`fleet.find`, the
  captured view must match the connection's latest registry and presence snapshots
  both at read and reply completion; an update still being published refuses.
  Only boolean `true` requests this extra check. It starts no network read and does
  not wait for publication. Without it, a same-generation published view may lag
  an update; connection/account, stream availability/generation and membership
  completion fences still apply.
* **Name/send-time fence limits.** A caller rechecking a name with `fleet.list`
  and `fresh: true` gets that local-publication guarantee, not a relay observation
  after its request arrived. A rename already received in the latest snapshots
  cannot be hidden behind an older published view in a successful fresh reply.
  A rename not yet received, or one after the check, is not covered; the check
  does not reserve a name or atomically bind a later send. Enrollment duplicate
  checks and named-launch availability checks also request local freshness, not
  a separate relay read or an account-wide uniqueness transaction.
* **Unchanged safety boundaries.** Record liveness is the 60 s `at` rule; accepted
  history is bounded to 24 h on a monotonic clock. Same-account reconnect retains
  display-only history as described below; unavailable action/fresh reads refuse
  instead of fetching on demand. Authorization,
  own-account messaging restrictions and target expected-node/discovery fences
  remain separate. Names remain display text, not `fleet.find` selectors.

**Deploy relay first:** the relay from [PR #4814](https://github.com/danswett/agent-bridge/pull/4814)
advertising `registryStreamV1` must be deployed before host activation. Without it,
`fleet.list`/`fleet.find`, Lite roster reads and registry-dependent named sends
refuse with `unsupported`; there is no per-query registry-get fallback.

## Incremental roster reducer (#6440)

Phase 1 of [6308](https://github.com/danswett/agent-bridge/issues/6308), implementing
[6440](https://github.com/danswett/agent-bridge/issues/6440). A
registry or presence change used to parse every row, reserialize every frame and
rebuild the machine index. The ENG290 baseline recorded in
[6440](https://github.com/danswett/agent-bridge/issues/6440) is 599 ms mean
(1,249 ms maximum) at 5,000 rows × 100 columns, not a p99 measurement.
The publication design touches only the rows that changed:

The implementation is split: [PR 6451](https://github.com/danswett/agent-bridge/pull/6451)
prepares the row reader and incremental indexes. [PR 6467](https://github.com/danswett/agent-bridge/pull/6467)
integrates the memo and previous index into `Refresh`, with attachment resets,
deterministic reuse/presence/freshness tests and the opt-in benchmark below.

- **Per-row memo.** Refresh keeps the last `FleetMachine` per registry row with its
  frame. A row whose frame bytes and presence fields (name, live, lastSeen) are
  unchanged reuses that machine. Within a changed row, a session whose bytes match
  the same index of the last parse keeps its `FleetSession`. If every session is
  reused, the list instance is kept, so its cached `FleetSessionIndex` is too. The
  memo is held under the cache lock. It is cleared when the relay or registry goes
  away, and kept (still byte-checked) across a refused publication. Membership is
  checked before the memo. Health is read lazily, so memoized rows stay current.
  Newly parsed sessions own session-sized JSON documents, so reused evidence,
  metadata and decisions cannot pin historical whole-machine frames.
- **No whole-frame reserialize.** A registry row is read in place with a small header (machine,
  name, online, lastSeen, stale) instead of `Frame()` re-encoding the record. Recovered
  stale rows retain sessions but no live, messaging, launch or health authority. Presence-only
  rows still use `Frame()`.
- **Incremental machine index.** `FleetMachineIndex` takes the previous
  publication's index. If the machine ids match in order and both old and new
  session lists are immutable, only machines whose list reference changed are
  re-indexed. Otherwise the index is rebuilt. Truncated online machines still join
  every lookup, so the unknown-id refusal is unchanged.
- **Cached live ids.** `FleetSessionIndex.LiveIds` is computed once per immutable
  session list.

Tests: `RosterReducerTests` (red-first p99 target, row/session reuse, presence and
freshness, rotating-session frame retention) and index equivalence in
`FleetFindTests.Indexed`. The timing
benchmark is skipped in ordinary local and CI runs. Only on an approved Azure
performance worker dedicated to this measurement, set the process-only opt-in
`AGENT_BRIDGE_AZURE_ROSTER_BENCHMARK=1` and select
`FullyQualifiedName~RosterReducerTests.A_single_field_update_at_5000_rows_and_100_columns_reads_back_under_100_ms_at_p99`
with `dotnet test tests/AgentBridge.Host.Tests --filter <selector>`. Never set the
opt-in globally, on an owner machine or on shared CI runners. Its non-parallel
xunit collection prevents same-process contention, not contention from other
processes. Deterministic reuse, presence, freshness and index-equivalence tests
remain in the default suite.

Separate historical measurements carried from [PR 6467](https://github.com/danswett/agent-bridge/pull/6467),
not the ENG290 baseline above, not rerun or claimed as new consolidation-head performance evidence:

| 5,000 × 100, one-field update | p50 | p95 | p99 | bytes/op |
|---|---|---|---|---|
| Before (build VM) | 258 ms | 344 ms | 352 ms | ~101 MB |
| After (build VM) | 10 ms | 25 ms | 31 ms | 2.3 MB |

## Native local roster projection

Preparatory slice for [4951](https://github.com/danswett/agent-bridge/issues/4951)
and [4959](https://github.com/danswett/agent-bridge/issues/4959):
`fleet.rosterSnapshot` opts a serving host into a compiled, CI-agnostic job.
It runs at startup and once per minute, single-flight, with a 30-second read
deadline and host-stop cancellation. A reader ignoring cancellation blocks
further reads until it completes; its late result is never published.
Each tick is one attempt, without immediate retries. This job can only replace
an idempotent local projection; it is not a retry engine for uncertain effects.
Missed minute slots are counted against the startup monotonic timestamp and
audited in the host log on the next wake, without catching up skipped work.
Delayed or coalesced timer notifications run at most once per minute slot;
the accounting stays aligned to startup rather than drifting after a late wake.
Slot attribution allows one second for timer-clock quantization, so a slightly
early notification is not dropped or later reported as a missed wake.
This is in-process scheduling evidence, not an off-host observer: it cannot
report a stopped host or prove that a legacy task is safe to retire.

The current host's account/membership-fenced registry supplies the rows, without
network reads or PowerShell. A same-folder flushed temporary file atomically
replaces the profile's `roster-snapshot.json` only after the completion fence,
cancellation and enable checks pass. `FLEET_BOARD=off` or the adjacent
`roster-snapshot.off` prevents reads and publication. Invalid, truncated or over-budget
views preserve the old file: at most 4 MiB, never silent truncation, and no row ceiling (#6407), so a lossless paged
roster of more than 1024 sessions still exports. An empty view publishes `rows: []` only when an online machine's
complete registry record shows no sessions; with no such machine it preserves the old file.
The legacy board allow-list is retained: short ID, sanitized role name, state,
since, minutes/idle minutes, sanitized machine label, and the model (a valid tuning
id, else null) and compactions as `fleet.list` shows them (#6398);
only `captured_at`, `rows` and `machines` appear at the root. `machines` lists every
machine from the same registry read as `{machine, online, sessions}` (the same sanitized
label, the live flag and its session count), so a live machine with no sessions still
reaches the board (#6407 R-F09). A live machine with no registry record (presence only) is
left out: its session count is unknown, not 0. Offline rows say `unknown`,
never live idle/working. Attempts, published/refused/unconfirmed writes, overlap
and cleanup failures use the host log, without row contents or exception text.

It may run on any opted-in host; when that host leaves, its local file ages out
under the board's existing two-minute freshness rule. Registry authority remains
in the relay; the file is a disposable local cache, not a second registry.
Consumer path migration, authorized disposable-Azure-VM parity evidence and
explicit task/retained-state retirement are later slices. No existing task or
publisher is disabled or replaced operationally by this preparatory change.

## Offline machines and the cache

The host's reader retains a separately labelled, same-account last-accepted display
projection through reconnect and resync (#6395). Transport still stages a bounded
baseline plus at most 256 changes / sixteen negotiated maximum frames; only complete,
validated replay replaces the accepted projection. Subscription failure reports registry
unavailability without aborting the shared messaging socket; one delayed same-socket restart is attempted, then unavailability lasts until reconnect. No unbounded replay is added.

The messaging reader checkpoints the typed display projection and per-machine accepted
order/deadline beside the profile's other state, atomically flushed/replaced, capped at
256 machines / 8 MiB, via one off-callback writer coalesced at 75 ms and drained on host shutdown. This intentionally replaces the memory-only reader design.
The file is profile-local, account-bound, not relay authority or replicated state: when
that node leaves, another reader needs its own accepted checkpoint or a full baseline.
Restore never resumes a wire cursor or skips baseline validation. It preserves original
24-hour deadlines, rejects future checkpoints, and uses monotonic aging after restore.
Read/write failures log content-free diagnostics; no payloads, paths or names are logged.

Only ordinary listing opts into this display fallback. Retained sessions keep their
last process state and are `stale: true`, `machineOnline: false`; machines separately
report `connectionUnavailable: true` and `complete: false`. They prove neither process
termination nor absence. Fresh reads, lookup, launch and sends never consume the fallback.
Current account and membership are checked again at reply completion; sign-out or a
different account cannot read it. Completed baselines, including empty ones, replace it.

An offline machine appears in the list (name, `online: false`, last seen) so a reader can say
"machine is off". Its sessions are not served as live: the relay drops them from memory when the
host goes offline. A reconnecting host can appear online before its full snapshot arrives;
no sessions are invented in that interval, and `fleet.list` marks a machine in the relay's presence `connecting: true` until its current signed
record is in (its `state` is as before: `online`, or `offline` while only cached history is shown). A machine not in presence that said how it
starts carries `start` (`boot` or `logon`) from the relay's roster. Both are for the Fleet page,
which reads the roster only (owner, Dec 15); a machine's launch offers stay on `fleet.list`
`launchOptions`.

A reader may keep its last copy of a machine's record as a **cache**, with a maximum age of 24 h
measured on a monotonic clock (then deleted; a wall-clock correction does not change it, #3262). Cached records are always marked `stale: true` and `online: false` in `fleet.list`
and are never returned as live by `fleet.find`. The cache exists for two reasons only: showing
"this session was on machine X, last seen at …", and the `ambiguous` and `offline` results in "Names and lookup".

## Names

A session name is **display text from an untrusted source**. This section says where one comes
from, who can set one, and how it is marked.

* **Where a name comes from.** Only an explicit host-owned **fleet name that a person set**
  (or the bounded generic launch rule below), for Copilot, Claude and Codex alike. Without enrollment a
  session is listed unnamed. #2359 found missing enrollment, not a duplicate/scope failure.
  Transcript/title/summary, first prompt, workspace and HA/folder labels are never sources.
  `user_named` is ignored and has no traceable person setter in the host; never infer consent.
  `FleetNames.Get` supplies publication; see the source table above.
* **Who can set it.** The person, through the existing pipe op `session.rename` (`{ "id", "name" }`,
  empty name clears it). By the pipe's caller table it is allowed only to the app
  (local-pipe.md:102, "Everything") and to the host's own command line
  (local-pipe.md:103); an agent session or any untraced process is refused like other
  acting ops (local-pipe.md:101, 104). S-N1 owns the Windows app enrollment entry
  point and disclosure/warning on the existing CLI `rename` path; legacy slice 7 consumes it,
  not a second rename implementation. The Mac and iOS apps and the PWA are not app callers
  (local-pipe.md:102) and cannot rename sessions. The launch rule accepts explicit `fleetName`
  only for a new host-created session: 1 to 64 ASCII characters from `A-Za-z0-9 _.+()-`,
  with no surrounding whitespace (`FleetNames.IsValidName` plus the untrimmed-name check).
  Generic names follow the accepted [roster-anchor R3a design row](roster-anchor.md#6-implementation-slices-dependency-order),
  not a new owner approval of names. The [18:40/18:42/18:46 PT owner decisions](../owner-decisions.md#dec-1-2026)
  record display-role admission, the routing/binding clarification and the real-time roster target;
  names and display roles confer no routing or authorization evidence. Live local/readable account matches
  are refused; in-flight names stay reserved through late registration. The host logs only name,
  new session id and caller. Agent rename/self-launch refusals remain. Fresh `fleetNames.launchRule`
  in config defaults on when absent; off/invalid/unreadable refuses (App setter: #1832). Names are stored
  beside its other settings, keyed by session id, so it is as strong as the host's state-file
  protection: a same-user process that can write that file can change it (the pipe's agent rail
  is a safety rail, not a boundary, local-pipe.md:161,196). A same-user process can tamper
  with the name store and make a newer process squat a live name after host reload.
  The warning is a label-in-use oracle for App/HostCli callers, not a new security boundary.
  Newest-wins does not authenticate rightful ownership: this lies inside the explicitly
  untrusted same-user metadata boundary, never grants credentials or send authority.
* **Across a resume.** A resumed session gets a new agent credential (local-pipe.md:196-199) and may
  get a new session id. The host carries a fleet name over only when it can link the resumed
  session to the old one by the id it already tracks; otherwise the resumed session has no name
  until a person sets one. The registry never guesses a name.
* **Filter.** The host publishes a name only if, after trimming, it is 1 to 64 characters of
  `A-Za-z0-9 _.+()-` (ASCII only; no control characters, no markup, no `|`). Otherwise the session
  is listed without a name. This keeps markup and control characters out of every client. It is
  not a defence against a sentence of plain words: **a name that passes the filter can still say
  anything in 64 plain characters.**
* **Enrollment disclosure.** Before saving, tell the person: "The relay sees this label.
  Choose a public-safe label, such as a role name. Do not include private task details,
  account names, email addresses, repository names or paths." Recommend fixed public role
  labels; never infer them. The filter excludes path separators, colon and at-sign, but
  cannot prove ordinary words are public-safe. Blank clears the host-owned setting; a
  rejected or failed durable save must not change the published name.
  S-N1 shows disclosure before App/HostCli rename. After fresh caller and id/name validation,
  the host checks live `ISessionSource.Snapshot()` IDs via `FleetNames.Get` and its private
  `IScopedFleetRoster.ReadScopedAsync()` (`Program.cs:859-861`, `FleetList.cs:40-47`), excluding
  only (`MachineInfo.Id`, target id): the service's own published device ID
  (`Program.cs:678-681`), never caller data. Match exactly. This is future work: today's handler
  only delegates save (`SessionService.cs:57-58`); no agent fleet op or new read authority.
  Bound the scoped warning read to 2 s monotonic time; deadline expiry yields `unknown`,
  cancels the read and ignores late results, with no retry. Caller cancellation during the check aborts without saving.
  The check completes **before the durable save**; an unknown check does not block that save.
  Then attempt the existing save once. Only success returns the saved result and warning;
  failed save returns its normal error, keeps the old name, and never claims it was saved.
  Complete views yield `duplicateStatus` present for a match, absent for none; unavailable,
  truncated, timed-out or older-host missing-status replies yield unknown.
  No other names/nodes. App/CLI show present/unknown with the save result, never silently absent.
  Dynamic warning is after successful save; it is no uniqueness proof, ban, credential or retry.
  Present: "Another live session uses this label; lookup may refuse or select a newer session."
* **Marked as untrusted.** Every client renders a name as plain text, never as markup or a
  template (HA's component must neutralise template markers as HA does today, `HaPayloads.cs:25-31`).
  In the agent surfaces (see "Who may read") the name is not part of the typed result; it is
  returned only on an explicit content request, which taints the reading session under
  agent-principals.md §5.8. So reading a name is
  never "non-tainting".
* **Not an identity.** A name is never a key. Routing uses `node` and `machine` only.

## Names and lookup

The stable key is `node` (`agent_bridge_<16 hex>`, [local-pipe](../protocol/local-pipe.md#agentsend-ap5-lite)),
the id used by `agent.send`.
`id` (16 hex) is the session id. Lookup is a filter over the same list, not a second source of
truth. Exact-ID lookup uses the published execution binding; fleet names are display only.
Routing uses the resolved machine/node.

```
{ "op": "fleet.find", "data": { "sessionId": "<live node, bare 16-hex or published full UUID>", "machine": "<optional device id>" } }
-> { "result": "found",      "fleetScope": "<account id>", "session": { "id", "node", "machine", "state", "since", "model"? } }
-> { "result": "ambiguous",  "fleetScope": "<account id>", "candidates": [ { "id", "node", "machine", "state", "since",
                                               "online" } … ] }
-> { "result": "offline",    "fleetScope": "<account id>", "machines": [ { "machine" } … ] }
-> { "result": "unverified", "fleetScope": "<account id>", "machines": [ { "machine", "online" } … ] }
-> { "result": "incomplete", "fleetScope": "<account id>", "machines": [ "<device id>" … ] }
-> { "result": "notFound",   "fleetScope": "<account id>", "basis": "coverage|terminal" }
```

**ID-first supersedes the legacy name/replacement rules below** ([#3607](https://github.com/danswett/agent-bridge/issues/3607), owner Nov 19, 2026, 12:10/12:12 PT). The exclusive `sessionId` resolves from live roster rows or the authenticated recent activity below; full UUIDs require a matching node binding. `name`/`machineName` selectors refuse, and `machine` pins only an exact device ID. A fresh, complete trusted registry with no live match reports `notFound` (`basis` `coverage` or `terminal`), including an ended ID; a machine offline over 24 hours is lapsed and listed instead of blocking `coverage`; unknown coverage refuses with `coverageUnknown`, a matching row that is stale, not ended or cached offline with `targetUnreachable`, a registry outage with `lookupUnavailable`, and exhausted publication lag with `registryIncomplete`. The legacy `offline` response above is historical. Trust, completeness, account, kill and final-effect fences stay unchanged. See [the current protocol](../protocol/agent-operations.md#fleetfind). Names are display only. Canonical successor-stable role-ID/presentation binding and role-addressed routing are unpaused by the [Dec 1 18:42 PT decision](../owner-decisions.md#dec-1-2026), but remain later slices, not implemented here; holder authority, grants and autonomous succession remain paused.

### Authenticated recent activity (6764, slice 1)

An accepted, authenticated incoming agent message is also local routing evidence
for its sender for **15 minutes**, measured by `RecentFleetActivity.Window` on the
monotonic clock. Scripts, receipt probes, rejected authentication and duplicate
envelopes do not create or renew this evidence. It is held in the receiving host's
memory, cleared on an observed account change, and lost on host restart; it adds
no transport, background worker, shared state or identity-bearing log lines.

An exact-ID lookup with no live registry match may use this evidence while the
sender's host remains present on the same account, even during a registry-stream
gap. Such a `found` row says `state: "unknown"`, `activity: { source: "authenticated-message", at }`
and `trust: "own-account"` ([Decision 4](roster-enrichment-decisions.md); `recentlyActive` is no longer a
state). The activity is a routing hint: it may route a send, which re-fences, but never counts in
`sessionsByState` or qualifies a decision, and a plain `unknown` row stays unroutable. It does not assert an idle input box or roster verification. Exact machine pins,
account and kill checks, fresh send rechecks and receiver delivery fences remain.
A live registry match keeps its existing fields, including execution start time.
On the same machine, a current trusted `ended`/`dead` row wins if its state
timestamp is newer than the signed message's issuance time. Both are from the
sender's clock, compared at whole-second precision; equal timestamps do not prove
order. This ordering does not use the receiver's wall clock or change the expiry.
Reordered arrivals cannot move the retained signed activity time backwards.
Once the activity expires, normal typed `notFound`, `coverageUnknown`,
`targetUnreachable` and `lookupUnavailable` rules apply; registry failure is never
converted into proof of absence. Durable lookup-pending queue admission and its
CLI/MCP integration are later slices, not implemented here.

Every `session` and candidate holds typed fields only; **the session name is never echoed back**.
Where a reply includes a machine object, session or candidate, it may also carry `machineName`
as described above. `incomplete` still lists only machine IDs. Display names do not verify a
record or alter any lookup result. Only
roster-verified live records or messaging-only own-account live matches contribute a `node`: `unverified` and `incomplete` answers
list machines and flags, never a node to route to. `model` is omitted when unavailable;
callers requiring model binding must refuse missing/mismatched values, never guess.

**Scope.** With `machine` given, only that machine's records are matched: a same-name session on
another machine does not affect that filtered lookup. Without `machine`, all live machines
in the caller account are matched. The optional machine filter is compatibility, not a
first-pin requirement. Scope comes from the authenticated connection, never request fields.

**Implemented selector precedence.** The following branches exist (`FleetList.cs:185-204`),
but production `Verified` remains false. Verified cases are fixtures/future reader inputs,
not today's roster-verified behavior. Own-account messaging uses the distinct trust exception in these branches; #2360 changes signed replacement selection only after the external reader lands:

1. `unverified`: at least one live unverified match without own-account messaging trust, whether or not a verified live match also
   exists.
2. `ambiguous`: two or more roster-verified or own-account messaging live matches, including duplicates on the same machine.
3. `found`: exactly one roster-verified or own-account messaging live ID match in scope, with or without `machine`.
   Offline/stale matches do not create a live duplicate. Truncation does not suppress observed
   matches: this proves membership, not uniqueness against omitted rows; the send still checks
   the target machine/channel ([roster scale](roster-scale.md)).
4. `incomplete`: no live ID match was observed and a live machine in scope has `truncated: true`;
   absence is unknown. A machine pin restricts this check too.
5. Otherwise return `notFound` only for authoritative absence
   from a fresh, complete trusted registry; uncertain evidence refuses as above.
   The legacy `offline` branch below remains a historical name-selector response.

* **Name-only is not identity proof.** A verified same-account machine can claim another
  session's name while the original is offline. Removing the first pin does not solve
  that limitation. Outside the messaging-only own-account exception, signature verification remains mandatory and unsigned records never
  yield `found`. The exception still verifies the send's signed envelope and channel key; signed name ownership remains separate roster-v2 work.
* **Exact match**, case-sensitive, trimmed. Never fuzzy. A caller that wants a fragment search
  filters `fleet.list` itself.
* **Callers pin.** A caller that is about to act, `agent.send` above all, passes the `machine` and
  `node` it resolved and keeps them; `agent.send` takes the machine and session explicitly
  (local-pipe.md:218-229) and does not take a name.
* Own account only. An unsigned request or another account's is refused with a readable reason.
* Current pipe ops require a connected relay; unavailable or changed connection refuses
  (`FleetList.cs:41-47`). Cached/offline lookup is future RC work, not an offline success today.

### Approved replacement contract (#2360; not implemented)

**This intentionally changes the implemented ambiguous-on-verified-live-duplicates branch,
not today's unsigned live results.** Within the
same authenticated scope and exact, trimmed, case-sensitive name, the newest verified live
process wins only when the reader can prove one strictly newest signed `startedAt`.

| Input case | Today in practice | Current selector with verified fixtures | After the dependent implementation |
|---|---|---|---|
| Live names on distinct machines, provably separated starts with the trusted bounds/gap below | `unverified` | `ambiguous` | `found` for the strictly newest process |
| Any host has multiple live matches, whatever their signed whole-second gap | `unverified` | `ambiguous` | `ambiguous` until a separate same-host evidence contract is accepted and implemented |
| Multiple live names, equal/missing/unprovable order or insufficient cross-machine gap | `unverified` | `ambiguous` | Explicit `ambiguous` refusal, no selected session |
| One live name, offline/stale predecessors | `unverified` | `found` | `found`; predecessors never compete |
| Any live unverified match beside verified matches | `unverified` | `unverified` | Unchanged; one legacy unsigned same-name machine blocks rollout selection |
| No observed live ID match; live truncated machine in scope | `incomplete` | `incomplete` | Page completeness governs absence; see [roster scale](roster-scale.md) |
| Offline/stale only, or no match | `offline`, or `notFound` | Same | Same |

`startedAt` is a proposed optional session-entry extension, not in today's relay allow-list.
It is a host-observed process-start instant, bound positively to that session's process,
stable when only the host restarts, and renewed when the session process resumes/replaces.
Unprovable observations are omitted, never invented from transcript/filesystem times.
Never order by state `since`, snapshot `at`, `seq`, epoch, relay arrival or node text.
Valid ordering metadata must pass the shared timestamp contract and signature verification;
every competing live match must have it. A single verified live match needs no tie-break.
Wire form: `YYYY-MM-DDTHH:mm:ssZ`, UTC whole seconds, floored; offsets/fractions/non-calendar
values refuse. Native precision differs
(`src/AgentBridge.Host.Core/Processes/ProcessInspector.cs:11-13,122,190`;
`src/AgentBridge.Local/ProcessChain.cs:162-173`); normalization does not invent missing time.
For different machines, require independently trusted start-time error bounds of at most
60 seconds per host and gap >122 seconds from the newest to every live candidate
(two 60-second errors plus two seconds for flooring).
At/below the gap or without proof, return `ambiguous`. A reader cannot detect a historical
same-host clock step from these timestamps. **Same-host selection is held:** if any host has
multiple live matches, S-N3 always returns `ambiguous`, including in mixed-host lookups.
A signed whole-second gap, even >122 s, is not same-host creation-order evidence. No source,
format or verifier for that evidence is defined here; unlocking it needs a separately
accepted contract, owner and tests, not an assumption from these timestamps.
The approved single-host "newest verified live process wins" rule (comment 6838324533)
is deferred because same-host duplicates remain ambiguous; the Product owner decides its successor contract.
Snapshot freshness proves no historical accuracy. Cross-host activation also waits for its
unowned clock evidence/bounds prerequisite. Start time is not exposed to agents.

This changes two distinct live sessions with the same name too: there is no inferred
replacement lineage. A signed host time is still that host's assertion; same-user name-store
tampering or malicious own-host claims are not solved by signing. Names are not exclusive identity.
Equal/missing/unprovable order remains ambiguous, never an arrival-order or lexical pick.
Callers continue pinning the selected machine/node; no retries, rate-limit bypass or paging.

Deploy the strict relay contract and shared vectors before emitting `startedAt`; older
relays refuse unknown members. Legacy records remain readable, but cannot rank duplicates.
The byte-budget/truncation contract above preserves all caps; no silent rollout fallback.

## Who may read, and how a client authenticates

The proposed [agent-readable role roster](role-roster.md) (#2378) is a read-only
projection of this registry, not a second identity store or a routing rollout.

| Reader | How it reads | Needs |
|---|---|---|
| Person device (`app`, `pwa`, `phone`) | `registry-get`, `registry-subscribe` and `registry-changed` over its relay socket | Being admitted to the account (today's pairing) |
| A person's host | Same, so a host can resolve names for `agent.send` | Same, as a `host` device |
| Agent | Pipe ops `fleet.list` and `fleet.find` on its own host | Completed `agent.hello` and read scope (`FleetList.cs:215-227`); otherwise explicit refusal |
| MCP client | Wraps the pipe ops as tools (`list_agent_sessions` gains a fleet mode) | Same as agent |
| HA component or third party | Same frames as a person's device, as a paired non-person client | Pairing from S6 (own design note); read-only; no private path |

An agent never holds a relay socket. Its host performs the connected registry read.
Both pipe fleet ops refuse callers without a completed `agent.hello`, even typed/no-name
requests (`FleetList.cs:215-227`; [local-pipe](../protocol/local-pipe.md#agent-principals-agenthello)).
`include: "content"` is not an exception to that gate. Person devices read relay frames
directly, not by using an unauthenticated fleet pipe op. Rename is a separate App/HostCli
caller-classification path (`LocalApi.cs:34-42`), not agent fleet-read authority.

The HA component is "just a client": it pairs as a non-person read-only client, opts in with
`registry-get` and `registry-subscribe`, the same frames the PWA uses. It gets no extra field and
no extra op. This is what makes HA optional: removing it changes nothing for anyone else. How a
non-person client is paired and revoked is out of scope here (S6) and is the one open dependency
for S8.

**Agent reads and taint.** [agent-principals](agent-principals.md) treats free-text titles as
content that taints a coordinator that reads them, and gives agents typed projections instead
(agent-principals.md §5.8). A session name is free text, so:

* `fleet.find` returns only typed fields (`id`, `node`, `machine`, `state`, `since`, flags). The
  caller supplied the name; it is not read back. This is a typed, non-tainting projection.
* `fleet.list` for an agent returns the same typed fields **without** `name`. Passing
  `include: "content"` adds `name`, is an explicit request, and taints the caller like the other
  content reads. The MCP tool states in its description that names are untrusted text.
  Each machine's `complete` flag is true only when online with a received, untruncated registry snapshot (which may be empty); a reader may treat a name as absent only when every machine reports `complete: true`.
* The character filter above does not change this: it removes markup, not instructions.

## Signing

**What is true today.** #1782 supplies protected key custody, not verified registry records.
Until #1776's enrollment, signing and trusted reader dependencies land,
**the relay can forge, alter, hide or replay records, and map any name to any `node`,
without any client noticing.** The only checks that exist apply to messages, not to the registry:
a receiving host accepts `agent.send` only from a pinned own machine whose key matches its device
id (agent-lite.md:11-12, 76), so a forged record can at worst misdirect a message to one of the
sender's own pinned machines. It cannot make a message reach another account or an unpinned
machine. That is the only protection, and it is not enough to rely on a name.

**What a record is worth before #1776 verification.** A display hint, equal to a machine's presence today.
Clients may show it, labelled "unverified". Outside the own-account messaging exception, `fleet.find` returns `unverified`, never `found`,
and scripts do not act on it. A person who needs a verified answer uses the end-to-end path (`sessions.list`
over the Noise channel, Option B), which does authenticate the host.

**What changes after #1776** (roster v2, agent-principals.md section 8.10):

* The host signs the canonical bytes of `record` (without `sig`), with its `hostSign` key, under a
  domain-separated registry context; name, id/node, machine, `epoch`, `seq`, `at` and any
  `startedAt` are in the signed bytes.
* The reader uses independently verified, account/generation-pinned roster state:
  `verifier.State.ActiveAdd(machine)` identifies the active host add, whose
  `verifier.Graph[add].Body.Device.HostSign` supplies the key. A key lookup alone is not
  authorization. Check active-add identity/state, key/signature, `seq`/`epoch` order and
  `at` within 60 s before `verified`; altered name/node/start, wrong key and replay must fail.
* Then, and only then, a reader may set `verified: true`, and `fleet.find` may return `found`.
* The signature gives: detection of a forged or altered record, and refusal of a replay older than
  the last `seq` or older than 60 s. It does not stop the relay withholding or delaying a record,
  or showing a reader an old complete snapshot within the 60 s window.

**Is there an interim?** The AP5-lite agent signing key (agent-lite.md:11-12) exists only on hosts
that pinned each other and is not available to the PWA, phones or the apps, so it cannot give those
clients a verified answer; using it for records would also be a new use of that key. This note
does not propose it. #2360 permits no interim key. #1776 remains held behind the person-authorized
v2 transition, enrollment interface #1825 and retained, pinned reader state #1358; custody
alone, observe mode or roster library support is not evidence those gates are deployed.

## What leaks, and the limits

| Item | Before | After | Mitigation |
|---|---|---|---|
| Machine names, last seen | Relay sees | Same | Unchanged |
| Session name | Never | Relay sees (cap 64, optional) | Only person-set names; filter; per-machine off switch (Decision 2); not logged; held in memory and, with the azure backend, in the registry snapshot blob (#6420; [at-rest controls #6406](https://github.com/danswett/agent-bridge/issues/6406)) |
| Session state and since | Never | Relay sees | Coarse enum only |
| Session role (`sessionRole`, #4745) | Never | Relay sees, only when recorded | `one-shot` or `lead`; absent means unknown |
| Process startedAt (#2360, planned) | Never | Relay sees | Optional process time only; signed before ranking |
| Session owner principal, PR number, finished flag (#2643) | Never | Relay sees, only once known | Bounded closed shapes; unknown sent as absent; not logged; held in memory and, with the azure backend, in the registry snapshot blob (#6420; [at-rest controls #6406](https://github.com/danswett/agent-bridge/issues/6406)) |
| Count of sessions per machine | Never | Relay sees | Capped at 64, `total` when more |
| Attention kind, open-ask count, observed time (owner decision A1) | Never | Relay sees, and agents with read scope through `fleet.list` | Closed shapes from existing state only; no question text, composer length or keyed hash; negotiated with `rosterEvidence` |
| Prompts, questions, paths, repo, branch, model, first message, folder | Never | Never | Allow-list test on host and relay |
| Storage | Machine blob, 30 s writes | Registry is **not** in the machine blob | Memory, with an azure-backend snapshot blob a restarted relay rehydrates as stale rows until each host puts again ([roster.md](../protocol/roster.md#session-registry-each-machines-sessions), #6420) |
| Logs and metrics | No account, device or name | Same | A test greps for a seeded name |

**Proposed durable replacement (#6406):** the [partitioned log](durable-partitioned-session-log.md#5-retention-privacy-and-bounded-failure)
persists the existing allow-listed relay-visible fields (including bounded names,
owner/PR/state) beyond the quiet minute, until authenticated end or authorized
forget/revocation/deletion. This changes data retention, not diagnostic logging or
permission to include paths/prompts. Cutover requires the documented purge,
at-rest protection and account-isolation tests; the table above describes current behavior.

## Per client change

| Client | Change |
|---|---|
| Relay (`AgentBridge.Relay`) | `RosterFields.cs` allow-list and in-memory registry; frames above, paged one machine per frame; same-account fan-out only; host-only put (#1400) |
| Host (`AgentBridge.Host`) | Publishes snapshots (name sources and filter, epoch, seq, truncation); signs through #1776; serves `fleet.list` and `fleet.find` on the pipe (#1412, #1399); adds both to the in-session allow-list (local-pipe.md:101) |
| Windows app | Replace per-host `sessions.list` fan-out for the fleet view with `registry-get`; keep channels for detail. Counts must match the registry. Shows unverified records labelled |
| PWA | `relay.js` handles `registry`/`registry-changed`; `connection.js` unchanged for detail. Mirrors the vectors |
| Apple (Mac, iOS) | Same as PWA in Swift; mirrors the vectors |
| Android | Same when the client exists; adopts the vectors first |
| MCP agent client | `list_agent_sessions` gains the fleet list (typed, no names by default); adds a name-lookup tool over `fleet.find`; stops ignoring `machine` |
| Future HA component (S8) | Pairs as a read-only non-person client; builds entities from `registry`; no private path |
| Fleet scripts | The messenger and reply-session resolve names with `fleet.find`, then `agent.send` by pinned machine and node |

## Build order and slices

Sizes follow the slice template (`.github/ISSUE_TEMPLATE/slice.yml:50-53`): S 51 to 150 changed
lines, M 151 to 250, L 251 to 400; anything over 400 is split. Sizes marked * changed from the
first draft of this note.

| # | Slice | Size | Depends on | Tests |
|---|---|---|---|---|
| 0 | This note (design slice, PR #1422) | S | none | Docs checks |
| 1 | `fleet-registry.json` vectors and the records spec in roster.md (shape, allow-list, epoch and seq, truncation, paging, error codes, signing layout) | M* | 0 | C# writes and replays vectors; PWA and Apple mirror files assert the same bytes; a README table row |
| R | **Roster v2 and `hostSign`** (#1776). Not part of this epic's slices; needed for `verified` and for `found` | L, tracked in #1776 | none | Its own suite |
| 2a | #1400 part one, relay: allow-list, host-only put, in-memory registry, `registry-get` paged one machine per frame, size and rate refusals | L* | 1 | Allow-list pin (seeded prompt, path and token never appear); other account never sees it; not in blob, log or metrics; unknown member refused; over 16 KiB refused with the socket open; a 64-machine-equivalent get never builds a frame over 24 KiB; stale `seq` and old epoch refused |
| 2b | #1400 part two, relay: `registry-subscribe` and `registry-changed`, same-account fan-out, offline within 60 s, forgotten machines dropped | M* | 2a | Offline within 60 s with the clock faked; fan-out stays in the account; count equals the host's; forgotten machine's record gone |
| 3a | Host publisher: debounce, heartbeat, epoch and seq, truncation with `total`, per-machine off switch | L* | 1 | Debounce and heartbeat timing with a fake clock; restart gives a new epoch that readers accept; 65 sessions give 64 and `truncated`; off switch sends an empty list |
| 3b | Existing host-owned setting/CLI and bounded generic new-session launch rule (1-64 ASCII `A-Za-z0-9 _.+()-`, no surrounding whitespace; `FleetNames.IsValidName`, `FleetLaunchNames.RunAsync`); new enrollment UX is S-N1, not another rename op | L* historical | 3a | Retain source/filter/caller refusals; S-N1 adds disclosure, warning and squat cases; signing remains #1776 |
| RC | **Reader core** in the host (C#) and the shared test vectors: host as a registry client (`registry-get`, `registry-subscribe`, `removed` handling), 60 s liveness, epoch/seq/at order, 24 h cache and revocation purge, signature and roster-key check once `hostSign` exists | M* | 1, 2b | Fake clock for liveness; old epoch and replayed `seq` refused; restart accepted; a forgotten machine that reconnects with its old epoch and a higher `seq` accepted after `removed`; cache purged on `removed` and on a get that omits the machine; unsigned record never `verified`; shared vectors replay the same in every client; PWA and Apple readers are in slices 6 and 8 |
| 4 | Existing agent-only `fleet.list` (`FleetList.cs:140-154,215-227`); RC cache remains future | L historical | RC, 3a, #1401 | No-hello/read-scope refusals; account isolation; names only as explicit content; audit before read |
| 5 | Existing name-only `fleet.find` (`FleetList.cs:161-204`); #2360 changes only verified duplicate selection after external RC | M* historical | 4, RC | Production live names unverified; current verified fixtures ambiguous; future provably newest found, equal/close/unprovable ambiguous; scope and incomplete/unverified precedence unchanged |
| 6 | PWA adoption, including the PWA reader (JS port of RC) | M | RC, 2b | Vector mirror passes; fleet view from one socket; offline machine shown stale; unverified label |
| 7 | Windows app fleet-view adoption; consumes S-N1 enrollment, no second rename entry point | M | RC, 2b, S-N1 | Count matches the registry; fleet view works without per-host channels; enrollment behavior is tested by S-N1 |
| 8 | Apple adoption, including the Swift reader (port of RC) | M | RC, 2b | Vector mirror passes; same view tests |
| 9 | Fleet messenger and reply-session switch (fleet repo) | S | 5, R | Resolve every name without HA; ambiguity, `unverified` and `incomplete` refused loudly; sends pin machine and node |
| 10 | Conformance cases for the registry in the shared suite (#1407) | S | 2b, RC, 5 | One suite, run against every client and the HA component |
| 11 | 24 h dual run against HA, then S8 | n/a | 2a to 9, RC | At most 5 s lag, zero missing sessions, 100% of person-set names resolved |

Slice 11's definitions (live, lag, missing, extra, person-set name), pass bar, exclusions and evidence file are in
[slipgates-fleet `docs/ha-dual-run.md`](https://github.com/danswett/slipgates-fleet/blob/main/docs/ha-dual-run.md). The sampler and the run each
need their own approval; the owner decides S7 after Quality attests the evidence.

Stuck-prompt evidence needs no new field here. `fleet.list` already returns `attention`, `openAsks`, `unsentLength`, `unsentHash`,
`observedAt` and `lastReplyAt` ([agent-operations.md](../protocol/agent-operations.md)); the fleet tools' relay roster projection
(`Get-FleetRoster`) carries them when a host publishes them (A1 now produces `attention`, `openAsks` and `observedAt` toward a compatible relay; see "Host-side evidence producer"), so the stuck-prompt shadow can read them with HA off. The read scope is unchanged and an `approval`
attention is passed through unmapped, so a reader refuses it rather than guessing.

Issues to resize when this note is accepted: #1400 splits into 2a and 2b (both L/M, was one L);
#1399 grows from S to M; #1412 stays L; the reader core RC is a new issue. The epic's seven-day
estimate for the host side is unchanged only if `hostSign` (R) is built elsewhere in parallel.

Until R lands, slices 1 to 8 still ship and the fleet view works, labelled "unverified"; outside the own-account
messaging exception, `found` cannot be returned and slice 9 cannot switch off HA name lookup before R. That makes
roster v2 a real dependency of #1399's acceptance criterion "correct with HA blocked"; see
Decision 4. #2151 removes the caller's machine requirement, not R's verification gate.

Order: 1 first; 2a and 3a in parallel; then 2b, 3b; RC; 4; 5; clients 6 to 8 any order after RC (slice 7 also after S-N1); 9
after 5 and R; 10 after 2b, RC and 5. Slices 2a, 2b, 3a, 3b (fleet-name caller policy),
RC, 4 (fleet-read
allow-list, local-pipe.md:101) and 5 touch sensitive paths: both independent receipts and a Trust
review. Android waits on its client; a Linux client follows the same vectors.

### #2360 follow-on slices (S-N1 to S-N4)

Four workstreams, **six PRs**, each <=400 lines: S-N1, S-N2a, S-N2b, S-N2c, S-N3 and S-N4.
S-N2 is pre-split; S-N IDs are distinct from legacy rows.
**No S-N slice enables routing or sets verified.** Names stay display-only pending #1776; selection needs all prerequisites below.

**Prerequisites to S-N3:** #1776 owns signing, roster-key/signature, seq/epoch/at checks and
vectors ([accepted split](https://github.com/danswett/agent-bridge/issues/1776#issuecomment-6778908679)).
Retained-roster integration (#1358 state), cache/revocation and trusted creation-order/clock-error
proof need separate accepted issues/owners; unowned here. Legacy RC is not ownership.
#1776's machine-pin text is stale against #2151; this PR neither amends nor enlarges it.

1. **S-N1 person enrollment UX.** Existing App/HostCli rename for all three agents; disclosure
   and warning above. Test save/clear publication, invalid/failed save unchanged, all forbidden
   title/workspace/HA/folder sources excluded. Squat: A live/named, B live/newer; inject B's same
   label in saved host state and reload. Rename A: assert typed present and visible warning
   (today's id/name-only result fails); labels still publish, unsigned find stays unverified.
   Agent/script rename refuses before any warning-data read.
   Assert check-before-durable-write and warning-after-success; failed write has no saved result.
   Test complete local/account views with no match: `absent`. Separately, unavailable registry,
   truncated snapshot and older-host missing `duplicateStatus` each visibly yield `unknown`.
   Stall the read: at the 2 s deadline assert `unknown`, read cancellation and one save;
   late completion cannot alter the result. Caller cancellation during the check prevents saving.
2. **S-N2, three <=400-line PRs:** S-N2a host binding/publication/restart (null omitted);
   S-N2b allow-list, `total > published count` not `total > 64` (64/59 test); S-N2c shared C#/PWA/Apple vectors.
   Test flooring/null omission, resume renewal, legacy records and byte limits; signed vectors
   coordinate with #1776, without selection activation.
3. **S-N3 signed-start decode/selection.** Test same-host live pairs with small and >122 s
   signed gaps, plus mixed-host same-host duplicates: always ambiguous under the hold above.
   After cross-host prerequisites, test newest on distinct hosts in both frame orders;
   state-change recency cannot win, offline/stale does not compete.
   Equal/missing/unprovable order, cross-host <=122 s gaps, absent bounds and reversed skew refuse ambiguous.
   Clock-step fixture lacks proof; tampered/replayed name/start fails verification; unsigned/incomplete/cross-account never route.
4. **S-N4 guidance/conformance.** Public-safe enrollment and synthetic end-to-end host/relay
   restart with still-live session. Preserve #2354 machine projection, exact lookup, content
   opt-in, authenticated scope and refusals.

**Restart acceptance:** S-N2a restarts only a disposable host, retains its live session process,
asserts identical `startedAt` despite new epoch/seq/at; replacement renews it. S-N4 additionally
checks unchanged verified-fixture selection after S-N3. Exercise restart, not a constant vector.
Hosted failing-first red proof/output; no live changes; wrapper #605 separate. Quality owns gates/merge/receipts.

## Decisions

1. **Relay-visible names, states and optional process `startedAt`** (Owner, Trust).
   Recommended: accept, for the account's own devices only, limited to the allow-list above.
2. **Per-machine off switch** (Owner). Recommended: on by default for own accounts, with a
   host setting (proposed `fleet.share`) that sends an empty list. A machine that is off shows
   as online with no sessions, not as missing.
3. **Names are untrusted display text** (Engineering, Trust). #2360 confirms: a name is published only
   if a person set it on the host on purpose (`session.rename`, app and host CLI only), or a launch-time
   `fleetName` follows the accepted roster-anchor R3a generic rule for a new host-created session:
   1-64 ASCII `A-Za-z0-9 _.+()-`, no surrounding whitespace (agents still cannot self-launch).
   Stored in host state, never read from a transcript (Claude `aiTitle` is
   model-written), `workspace.yaml` (Copilot may fill it from the first prompt), prompt or folder;
   ASCII filter; agents get typed fields from `fleet.find` and `fleet.list`, and names only on
   `include: "content"` after `agent.hello`, which taints. Existing App/HostCli backend permits
   rename; S-N1 owns app enrollment and CLI disclosure/warning, not a new authority.
4. **Signing and routing** (Engineering). #2360 confirms: records are unverified until #1776's
   roster-v2 enrollment, signing and trusted reader dependencies land; `fleet.find` returns
   `found` only for verified live records outside the own-account messaging exception. No other unsigned routing and no interim
   key; protected custody alone is insufficient.
5. **Transport shape and limits** (Engineering). Recommended: dedicated `registry-*` frames, opt-in
   by `registry-get` or `registry-subscribe`, one machine per frame, 64 sessions, 16 KiB per
   record, 24 KiB per frame, token-bucket gets (#1396: socket 20 burst + 10/s, account 50 burst + 50/s). Owner confirms the numbers.
6. **Non-person client pairing** (Owner, tracked in S6). Needed before S8, not before slices 1 to 9.
7. **Name-only lookup** (#2151, fleet #171/#433). Supersedes the first-machine-pin
   recommendation; a unique verified live name may be found within authenticated account scope.

## Host-side evidence producer (owner decision: A1 + B1 + C0)

**Status: owner decision recorded; the A1 producer is implemented.** `FleetPublisher` now produces `attention`, `openAsks` and `observedAt`
only when the relay advertises `rosterEvidence`; see the current [wire contract](../protocol/roster.md#session-registry-each-machines-sessions).
That is source evidence, not proof of deployment or live acceptance. The dated planning notes below retain the Nov 23 starting point and
the declined alternative; they grant no new capture, planner, tap or runtime change.

On Nov 23, 2026 (about 08:25 PT, relayed by the Engineering Lead) the owner chose, for
the stuck-prompt evidence of slipgates-fleet [#1191](https://github.com/danswett/slipgates-fleet/pull/1191), **A1 + B1 + C0**:

* **A1:** fields from state the host already holds only (Option A below: `attention`, `openAsks`, `observedAt`). No new capture.
* **B1:** a host-derived notice: when the host sees a trust or sign-in wait, it raises the notice to the owner itself, through the notice
  machinery it already has (a needs-you item or a push kind), under the owner's own device filters. No new agent operation and no new credential.
* **C0:** no planner. Nothing plans or sends a tap; Claude permission prompts stay answer-at-machine.

Option B below (A1b: the background composer read, the per-host HMAC key and a `lastReplyAt` source) was **not chosen**: nothing in this section
authorizes new capture, and it stays only as the record of what was declined. Part of [#1396](https://github.com/danswett/agent-bridge/issues/1396);
found by row 28 of the HA parity list. Further implementation follows the tests-first rule in separately scoped slices.

**The gap at the Nov 23 decision.** The relay allow-list and `fleet.list` already accepted the optional evidence members (`SessionEvidence`: `stale`,
`attention`, `openAsks`, `unsentLength`, `unsentHash`, `observedAt`, `lastReplyAt`, `provenance`, `senderVerified`, `owner`, `pr`,
`finished`; [agent-operations.md](../protocol/agent-operations.md#fleetlist)). At that point `FleetPublisher` produced only `owner`, `pr` and
`finished`, so the other members were absent and the stuck-prompt shadow read them as `missing-evidence`. A1 now fills only the three fields
named above. Absent still means unknown, never defaulted. Evidence does not establish signing or trust: unsigned records remain forgeable
by the relay, and a reader treats them as unverified (see "Signing"; `hostSign` is #1776). When records are signed and verified, the whole
record, evidence included, is covered.

### What the shadow needs (so that A can work)

The shadow requires, on every row: `attention`, `openAsks` and `observedAt` no older than 60 s, and it treats `stale` as an unavailable
session. Hence these rules, which apply to A and B:

* **`observedAt` is part of A.** It is the time the host last evaluated the row's evidence (no new capture). Without it nothing passes.
* **Heartbeat: the existing one.** `FleetPublisher` already republishes every 20 s even when nothing changed (`FleetPublisher.cs`, the
  identical-content check). Each such republish must recompute `observedAt` (not reuse a cached value), so an unchanged, long-waiting prompt
  stays inside the shadow's 60 s bound with no new heartbeat. `observedAt` stays out of the identical-content comparison, or every read
  would make the content differ and defeat the 20 s suppression (a publish every 2 s).
* **No `stale` from the host.** A host `stale` (the not-responding threshold) would make the shadow skip exactly the prompt that has waited
  longest. The host does not publish `stale`; the reader's own derivation for an offline machine is unchanged.
* **Attention vocabulary.** The host's pending question is a `QuestionKind` of `Form` or `Approval` (`Sessions.cs`); `permission` and `trust` are
  not `QuestionKind` values, so each needs a stated mapping (below). The shadow accepts
  `none`, `trust`, `permission`, `question` and `unknown` and refuses `approval` as invalid evidence. This note picks one resolution: the
  shadow gains `approval` as an owner-tap kind (a small fleet change in its own repository); there is no lossy mapping of approval to
  permission. Until that lands, an `approval` row is refused by the shadow, which is the safe direction.
* **Trust and permission mappings are not inferred.** `FolderTrustAnswers` was the candidate source for trust, and an approval's nature
  for permission. The current A1 producer maps forms and pending subagent asks to `question`, approvals and other attention waits to
  `unknown`, and nothing pending to `none`. Any further mapping needs a reviewed source in existing host state. C0 forbids a planner or tap
  regardless of whether a trust mapping is added.

### Option A (= A1 in #1191): fields from state the host already holds (no new capture)

| Field | Source | Notes |
|---|---|---|
| `attention {kind}` | existing pending question, subagent ask or attention state; forms and pending asks map to `question`, approvals and other waits to `unknown`, nothing pending to `none` | Trust and permission mappings need a reviewed source; never guessed. |
| `openAsks` | a pending question's `Question.Waiting` count, at least 1; otherwise a `WaitingOn` subagent wait counts as 1, and no pending source counts as 0 | A current count, not history; no other subagent rollup. |
| `observedAt` | the host's evaluation time for the row | Recomputed at each republish (the existing 20 s heartbeat); kept out of the identical-content check. |

What Option A enables: observing pending asks without reading their text. The shadow's `owner-tap-needed` class also depends on its accepted
attention vocabulary; an `unknown` kind does not prove a trust or approval wait. What A does not enable: composer cases (see B), a planner or
a tap. Cost: about 100 bytes per session (about 60 without `observedAt`, which is the
figure #1191 quotes); no new capture; no key; no screen read.

**What A leaks.** To the relay, and to agents with read scope through `fleet.list`: that a session is waiting on the person, the kind of wait, the
count of pending asks, and the time the host last looked. No question text, prompt, path or token.

### Option B (= A1b in #1191): NOT CHOSEN. A plus a background composer read, a per-host HMAC key and a `lastReplyAt` source (new capture)

Adds `unsentLength`, `unsentHash` and `provenance {source: host-observed, unsentHash}` (the two hashes must match); `observedAt` is
already in A.

* **New capture.** The host reads the composer text only during a send today (`ClaudeComposer`, `CodexComposer`, `CopilotInputBoxReader`). B
  adds a background read per session, at most once per proposed 5 s and only while the session is waiting or idle, with the same read-only
  screen read the send path uses (no focus change, no typing). The text never leaves the host: only its length and a keyed hash do.
* **New key.** `unsentHash` is HMAC-SHA256 under a dedicated per-host key, created and kept by the host, never a plain SHA-256 and never the
  answer-ledger key. Readers cannot compute or reverse it; equality across two observations shows "unchanged", nothing more.
* **Key custody, rotation, theft.** Custody is an owner decision. Proposal: the key is created by the host, kept where only the host's own account
  can read it, never sent to the relay, never logged; it rotates at each host restart, which costs one "changed" observation. A stolen key lets
  whoever also holds the hashes (the relay, or an agent with read scope) guess short unsent text offline, so a theft means rotating the key and
  treating recent hashes as exposed.
* **What the read sees.** The screen read the send path uses (`ReadScreenAsync`) returns the whole screen and the composer is then found in it, so
  a background read would see everything on screen (prompts, paths, output), in host memory. Only the composer-derived length and keyed hash may
  leave that step: the rest is discarded at once, never stored, logged or published, and a test must show it. A suggested-prompt placeholder can
  look like unsent text (`LiteDeliver.ComposerEmptyAsync` has to tell them apart for a send), so the background read applies the same rule or
  it would report unsent input that the person never typed.
* **What B leaks to the relay and to agents with read scope:** that a session has unsent text, its length, and whether it changed between
  observations.
* **Who may consume it.** `unsentHash` feeds the `unsent-composer` class, which the fleet's clear and replace actions (built, dormant) act on.
  This proposal grants no consumer: those actions stay dormant until the owner enables them separately, and the only consumer named here is
  the read-only shadow. Enabling a consumer that changes a composer is its own owner decision.
* **Still not enough for the shadow.** The shadow also needs `lastReplyAt` for composer cases, and the host has no truthful source for it
  yet (candidates: `Session.UpdatedAt` or the transcript's last reply, both unverified). B without a `lastReplyAt` source keeps composer
  cases at `missing-evidence`. It needs its own small design step.

### Never produced in either option (no source; absent, never inferred)

`stale` (above), `senderVerified` (must not be inferred from the driver principal), `provenance.sendMarker`, and `lastReplyAt` until a source
is agreed.

### Limits that hold for both

* **Size.** The Nov 23 budget was 16 KiB per record; the current producer uses the relay's negotiated record budget
  ([roster.md](../protocol/roster.md)). A costs about 100 bytes (60 without `observedAt`) and B about 300 bytes (250 without) per session.
  The existing truncation rule applies (drop the least recent, set `truncated`).
* **Publishing.** The current producer suppresses identical content for less than 20 s and refreshes `observedAt` on each republish.
  Call scheduling belongs to the connection owner; this decision introduces no new heartbeat or debounce.
* **Read gate: unchanged.** `fleet.list` needs an agent credential with a completed `agent.hello` and `read` scope, returns only the
  caller's own account, and is audited. The relay still refuses a record that carries prompt, question, path or token text.
* **Older relays.** A relay without these members refuses the whole record. The implemented `rosterEvidence` capability gates A1 emission;
  without it the host omits the three fields.
* **Acceptance cases for the producer:** a host producer test per field (including omission toward an older relay), the heartbeat
  (an unchanged attention row republishes within 20 s with a fresh `observedAt`, and `observedAt` alone never triggers a publish), the legacy
  and negotiated byte budgets, and the relay round trip. B would additionally require a test that no composer text appears in the record,
  log or metrics; it remains declined.

### Decision (owner, Nov 23, 2026)

1. **A1 only**: the host publishes `attention`, `openAsks` and `observedAt` from existing state, with the existing 20 s republish keeping
   `observedAt` fresh. The trust mapping and the `approval` kind are confirmed in review when the build is planned.
2. **B1**: the host raises the trust or sign-in notice itself. Text is built by the host and holds no session content.
3. **C0**: no planner and no tap.
4. **Declined:** A1b (composer read, HMAC key, `lastReplyAt`), and so the questions about its cadence, key custody and consumers do not arise.

At the decision, the evidence capability flag and fleet-side acceptance of `approval` were implementation questions, not new owner choices.
The former is now `rosterEvidence`; the current A1 producer emits no `approval` kind and never guesses a trust or permission mapping.

## What Trust should review

* The allow-list and its pinning test (host and relay both), including that a prompt and a folder
  name can never become a name.
* That the registry is absent from the machine blob, logs and metrics (its own snapshot blob aside, #6420).
* Same-account fan-out, host-only put, and refusal of cross-account requests.
* The name rules, the "untrusted display text" marking, that `fleet.find`'s exact-ID branch never
  echoes a session name (display-role discovery exposes names only with `include: "content"`), and
  that no agent-written title (Claude `aiTitle`, Copilot `name:`) reaches the relay.
* That name-only `found` requires one roster-verified or messaging-only own-account live match; #2360's future duplicate
  selection requires all matches verified and one provably newest signed start. Scope,
  incomplete/unverified precedence, no inferred model and name-ownership limits remain.
* That the relay's power is stated honestly: today it can forge, alter, hide and replay records and
  no client can tell; after `hostSign` it can read, withhold and replay within 60 s, not forge.
* That only the temporary own-account exception may route messaging from an unsigned record; stale/offline rows never route.

## Not in this note

The messaging cut-over (#728), the audit log (#1401), script credentials (#1402, #1414),
pairing of non-person clients (S6), roster v2 and `hostSign` (#1776) and the client protocol as a
whole (#1406, `docs/design/client-protocol.md`). This note must fit that frame: the registry is a
few ordinary frames and two ordinary ops, with the same auth for every caller.

## Native roster projection lifecycle

The [native local roster projection](#native-local-roster-projection) shares one
scheduled loop across concurrent starts. Shutdown closes cycle admission, cancels
the loop and waits for admitted cycle cleanup before releasing cancellation state;
repeated shutdown calls share that completion. Starts and cycles after shutdown
are logged as refused without creating another wake source or read.
An uncooperative roster reader is still abandoned at the cancellable wait, not
joined during shutdown or retried while pending. This does not activate the job
or retire any installed task.
