# Agent operations

Operations an agent calls on the local pipe after `agent.hello`, on its own credential. Each is refused with a readable `refused: ...` reason when the connection has no agent credential or the credential's scope is too low.

| Operation | Scope | What it does |
| --- | --- | --- |
| `agent.send` | read+reply | Sends text to one session; see [local-pipe.md](local-pipe.md#agentsend-ap5-lite). |
| `agent.receipt` | agent.send caller rules; no scripts | Built (sender B, #8954). Own-send lookup without text; the CLI door is `agent-bridge-host send status --request <id>` (#6861); see [local-pipe.md](local-pipe.md#agentreceipt-ap5-lite). |
| `fleet.list` | read | Lists the sessions and online/offline machines of the agent's own account, with optional machine display names. |
| `fleet.find` | read | Looks up an exact session ID under the trust rules below, or discovers display-role candidates without routing; own-account scope only. |
| `inbox.unread` | the caller's own session, bound by ancestry as `inbox.read` | The doorbell line for the session's unread mail a read would show (held mail counts nothing), or nothing; reads and acks nothing. An elevated session, which no doorbell is typed into, waits on it with `agent-bridge-host inbox wait --session-id <id>` (exit 0 with the line, 32 on timeout), whose first request adds `prove: "reader"` to prove its reader as a read would; see [local-pipe.md](local-pipe.md#inboxunread-and-the-inbox-wait-command-9085). |

## Local session lists: CLI and native MCP

The CLI `agent-bridge-host sessions [--cursor <next>]` returns one authorized
`sessions.list` page, including its `revision`, optional `next` and structured
`discoveryHeld` (`reason`, `agents`). A non-null `next` means more pages remain.
The native MCP `list_agent_sessions` follows every cursor on the same connection,
without a session-count cutoff, and returns the combined list only after the last
page. Both doors use the host's authorization and the same absence semantics:
`discoveryHeld` means discovery is incomplete for those agents; a missing session
must not be treated as gone. MCP preserves any observed hold even if a later page
omits it.

A failed page/cursor, malformed page, repeated cursor, changed revision or conflicting
discovery hold makes the MCP call a tool error (`isError: true`), without partial
`structuredContent`. It does not silently restart on a new snapshot. Retry a read
from the beginning; for a continuously changing roster use `sessions.subscribe`.
The CLI exposes each page's revision for callers to detect changes themselves.
See [sessions.list](v1-sessions.md#sessionslist) and
[the local-pipe doors](local-pipe.md#command-line-doors).

## `fleet.list`

```json
{ "id": 3, "op": "fleet.list", "data": { "include": "content" } }
```

`include` is optional, as is `page` ([Paging](#paging)). Reply:

```text
{
  "sessions": [ { "machine", "machineName"?, "node", "state", "since", "secondsInState", "machineOnline", "name"?, "displayRole"?, "sessionRole"?, "sessionRoleTrust"? } ],
  "machines": [ { "machine", "state", "machineName"?, "lastSeen"?, "complete", "health"? } ]
}
```

- Only the caller's own account is listed; the relay sends no other account's machines, and the request carries no account or principal.
- The person in the local app may also call `fleet.list` and `fleet.find` (Chief ruling, Dec 15), read-only, for the Fleet page: the same projection, `include`, paging (its cursor is bound to that connection) and audit, written as `person:local` before the read. Any other caller without `agent.hello` is refused as before; it grants no other agent op, write or launch right.
- `displayRole` is the explicit host-recorded launcher claim (`lead`, `builder`, `reviewer`, `helper`), only on live rows. It is untrusted display metadata, independent of `sessionRole`, never inferred from names/titles or used as authority. Missing means unknown. Content-inclusive reads (including `Get-FleetList`) also retain native friendly names; neither field is scraped from agent workspaces.
- Only those fields come back: no prompt or question text, paths or tokens. `name` is a person's text, so it is returned only with `include: "content"`. The additive `machines` field does not change the existing `sessions` projection; older clients may ignore it.
- Sessions also carry optional observed evidence, following [the canonical contract](https://github.com/danswett/agent-bridge/issues/2688): `stale` (host-threshold boolean), `attention: {kind}`, `openAsks` (count), `unsentLength` (count), `unsentHash`, `observedAt`, `lastReplyAt`, `provenance`, and `senderVerified`.
- Attention kinds are `none`, `question`, `approval`, `trust`, `permission`, `unknown`. A future kind reads as `unknown`; consumers must refuse action on unknown attention. Ingress rejects unknown kinds as `bad-record`.
- Counts are integers from 0 through 2147483647. Evidence timestamps are UTC ISO-8601 instants ending in `Z`, with up to seven fractional digits; invalid timestamps fail the read. Missing evidence stays absent, never guessed or defaulted.
- Provenance is a bounded object with required `source` (`host-observed` or `relay-supplied`) and optional observed `sendMarker` (boolean) and `unsentHash`. Hashes are exactly 64 lowercase hex characters, produced only by per-host keyed HMAC-SHA256, never plain SHA256 or composer text. Supplied provenance/composer hashes must match.
- `senderVerified` is `true`, `false` or `"unknown"` only when verified or explicitly observed as unknown; provenance is emitted only when observed. Neither is inferred from `DriverPrincipal`. Malformed, duplicate, oversize or unlisted evidence is `bad-record` at ingress (the existing whole-record size cap still returns `too-large`). No producer capture is added by this projection change; legacy rows remain unchanged.
- `owner`, `pr` and `finished` carry the host roster's outcome evidence across hosts ([v1-sessions.md](v1-sessions.md), #2643): `{"state":"unknown"}`, `{"state":"known"}` with exactly `principal` (1 to 128 printable ASCII), `number` (a positive integer) or `value` (boolean) respectively, and for `pr` only `{"state":"none"}`. Hosts publish only known or none values; absent means unknown, never none or false. The relay must accept these members before any host publishes a known value, because older relays refuse unknown members.
- Optional `startedAt` preserves the publishing host's bound process start across peer reads and cached stale rows, including pages. It is exactly UTC whole seconds (`yyyy-MM-ddTHH:mm:ssZ`), unlike the fractional observation timestamps above. Missing stays absent: neither `since` nor a transcript start substitutes. Malformed values refuse the read and invalidate the local publication, without faulting the registry callback. This is display evidence, not signed-start authority or a change to lookup/completeness rules.
- Rows also keep the publisher's admitted `sessionId` (only when it matches `node`), `model`, `effort`, `contextTier`, `compactions`, `transcriptBytes` or `transcriptBytesUnavailable`, and `contextUse` (#6398; a headless session's comes from its keeper's `keeper.turn` `usage`, [inbox-contract.md](inbox-contract.md) §6, #9758). A live row also keeps `doorbell` (#8544, [roster.md](roster.md#doorbell-off)): why mail to the session rings no doorbell; older readers ignore it, and an offline machine's or `stale` row lists none. `agentKind` is kept once `rosterExecutionIdentityV1` flips. Screen proof (`screenIdle`, `mainInputReady`, `screenObservedAt`) is not listed: it is a 3-second delivery-time signal the deliverer reads at send, and a paged or cached list would show it stale. Missing stays unknown.
- `machineName` is the relay's existing machine display name, independent of `include`: at most 64 raw UTF-16 code units, then trimmed. Control, format, unpaired surrogate and line/paragraph separator characters (Cc, Cf, Cs, Zl, Zp) are rejected before trimming; ordinary Unicode and valid emoji pairs stay. Missing, non-string, empty, overlong or invalid values are omitted, never guessed. It is display text, not an identity; `machine` remains the ID.
- `machines` includes the caller's account-scoped registry and `known` machines, ordered by machine ID. Its `state` is `online` or `offline`. An expired registry record stays offline; a known-only machine uses the relay's supplied socket `online` flag, so a connected host without a record remains online, without invented sessions. A missing flag from an older relay is treated as offline. Registry liveness and supplied metadata win regardless of frame order; `known` fills only missing last-seen metadata and missing display names on machines with no sessions. A registry machine with sessions keeps its original display name, including omission, so session and lookup replies stay unchanged. `known` never overrides a registry machine's liveness.
- `complete` is true only when the machine is online and an untruncated registry snapshot has been received, including an explicitly empty snapshot. Offline, truncated and online-known-only machines report false. A reader may treat a name as absent only when every machine reports `complete: true`.
- Optional machine `sessionsByState` counts `working`, `waiting`, `idle`, `ending`, `errored` and `unknown` separately. It is omitted for incomplete, offline or stale machine snapshots, never defaulted to zero capacity. Counts use the [decision-field contract](../design/roster-contract.md), not legacy display state: missing, partial, conflicting or expired field observations mean unknown, and unsupported error evidence cannot prove idle. Legacy producers therefore count as unknown. Pages recheck against their original evidence and capture time: unknown never becomes known on a continuation. A heartbeat does not refresh it. Counts are descriptive, not authorization or proof of stop/launch eligibility. Declared `durable-v1` errors are consumed only by the native decision reader, not copied into the incompatible legacy lane-error field; legacy evidence validation otherwise remains unchanged. This adds no host publisher or relay schema admission.
- Machine `health` optionally contains `hostVersion` and `updateState`, each `{value, observedAt}`. Update values are `current`, `pending` or `failed`; absent means unknown. Only a pinned serving host's signed, matching, live record supplies health; observations and records outside the 60-second freshness window are omitted. Health may also contain `laneDelivery` `{value, since, observedAt}` while that host has stopped lane delivery; the machine then has `attention` `lane delivery stopped: <journal|worker|pump-exception> since <UTC time>`, which disappears once delivery resumes or the record goes stale. See [the machine-health wire contract](roster.md#session-registry-each-machines-sessions). It is informational only and never grants authority.
- Optional machine `lastKnown` (#6219) carries `hostVersion` and `updateState`, each `{value, observedAt}`, from the machine's last verified signed record once `health` no longer has them: the machine is offline, or its record or observations fell outside the 60-second window. Each keeps the time it was observed; an observation more than 60 seconds ahead of the reader's clock is dropped. The same pin and signature checks as `health` apply, so an unverified record or unpinned host contributes nothing, and rows rehydrated from the local cache have none. It is display evidence of the last report, never current state.
- `lastSeen` is the existing relay metadata timestamp, serialized like session `since`. Missing or null metadata omits the field; no current-time or other default is invented. Invalid timestamps fail the read explicitly. No new relay disclosure or persistence is added.
- A machine that is offline or has not reported lately has no fresh record. Its last accepted rows are kept in memory and listed with `machineOnline: false` and `stale: true` (#2643), for at most 24 hours. A refused out-of-order record also leaves them stale. They drop at once when the machine leaves the relay's `registry` and `known` lists, the signed device roster, or this host's relay connection. Once the host holds a pinned, verified device roster, only its serving hosts are read; without a pin, rows pass unverified as before. A pin that is unreadable, another account's or not yet verified refuses the read instead (#3262). `fleet.find` verification, matching and result precedence are unchanged; stale rows are never live, and a known-only machine has no session to match.
- Each accepted call invokes the `AuditFleetList` hook with the agent's principal. It records nothing until the audit log (#1401) is assigned to it.
- Reads the connection-local registry/presence view, including known-only machines, without query-triggered network I/O; see [host-local fleet reads](../design/local-fleet-registry.md) for `fresh: true` and relay-first deployment requirements. A relay without `registryStreamV1` refuses `unsupported`, not a per-query fetch fallback.

### Role roster (`view: "roles"`, dark)

```json
{ "id": 4, "op": "fleet.list", "data": { "view": "roles", "roles": ["chief", "quality"] } }
```

The agent-readable role roster ([role-roster.md](../design/role-roster.md)): one relay `seat-read` of every seat and ONE scoped
registry snapshot, never a read per role. `roles` is 1 to 64 distinct catalog role names; any other member (`include`, `page`, a
machine or account) or value refuses before any read. Reply: `{ "fleetScope", "roles": [ { "role", "roleId", "state"?, "result",
"session"? } ] }`, one row per requested role in request order. `result` is `found` (one uniquely verified live holder: `session`
is `{ "id", "node", "machine", "state", "since", "model"? }`), `noHolder`, `quiescing` (pending; never an ID), `closed` (a closing
or closed seat), `notOpen` (no seat), `offline` (the holder is not live where coverage is known) or `incomplete` (two live
matches, an unverified one, or unknown coverage). No row carries a name; only `found` carries IDs. An unreadable seat table,
no role seats on this host or a connection, account or scope change before the answer completes refuses the whole read.
Nothing is kept; the answer grants no send or other authority.

### Paging

One message holds at most 65,519 bytes, so a large fleet's unpaged reply is refused as `response too large`. A client that expects that asks for pages; a call without `page` is answered exactly as above.

```json
{ "id": 4, "op": "fleet.list", "data": { "include": "content", "page": {} } }
{ "id": 5, "op": "fleet.list", "data": { "page": { "cursor": "<page.next>" } } }
```

Each reply is `sessions`, the full `machines` list, and `"page": { "snapshot", "index", "count", "rows", "next" }`.

- `page: {}` takes one roster read and cuts it into pages in the unpaged order. A page is at most 60,000 bytes as a response; fitting machines stay whole, while oversized machines split across pages. An individually oversized session or machine-summary list is refused explicitly.
- `index` runs from 0 to `count - 1`. `rows` is the session total across all pages. `next` is the cursor for the following page, `null` on the last. An empty fleet is one page.
- The host holds that snapshot for the connection for 15 seconds from the first page, so later pages retain the first page's rows and `include` projection. Each cursor request uses its own `fresh` flag (omitted means false), not the first page's: `fresh: true` refuses if the held view no longer matches the latest local registry/presence snapshots; it never fetches a new page snapshot. A page may be asked for again while the snapshot is held.
- A cursor that is unknown, malformed, expired, from another connection or credential, or replaced by a newer `page: {}` is refused with `refused: fleet.list page ...`. So is a `page` that is not an object. A later page also fails the first read's account and messaging-mode checks, which discards the snapshot.
- Each page call is authorized, audited and counted as a call.
- A host that predates paging ignores `page` and answers unpaged: a reply with no `page` member is the whole list.
- A client uses the list only when it has every page of one snapshot: the same `snapshot`, `count` and `rows`, each `index` in turn and `rows` sessions in all. A machine may span pages; concatenate its session rows. Anything else is a failed read, not a shorter fleet.

## `fleet.find`

The table lists the exact-ID selector's results. The [own-account lite exception](agent-lite.md) allows fresh present-host ID matches to route messaging with `trust: "own-account"`, without roster verification; off or kill refuses this routing. Other unsigned ID matches stay `unverified` (or `incomplete`). Engineering approved the
[#2360 replacement contract](../design/fleet-session-registry.md#approved-replacement-contract-2360-not-implemented)
as a future change; signed replacement selection remains unimplemented.

```json
{ "id": 4, "op": "fleet.find", "data": { "sessionId": "agent_bridge_1234567890abcdef" } }
```

The exclusive `sessionId` accepts a live node, its bare 16 lowercase hex digits, or a full canonical UUID published by the roster and bound to that node. No UUID truncation, name or substring matching. Supplying `name` or `machineName` refuses, even beside a valid ID. Optional `machine` is an exact device ID (32 hex digits; publishers use canonical lowercase and comparisons are exact), never a display name. Replies retain the following trust/completeness precedence:

| `result` | Meaning | Body |
| --- | --- | --- |
| `incomplete` | No live ID match was observed and a live machine in scope published a truncated list, so absence is unknown | `machines`: ids |
| `unverified` | A live unverified match without own-account messaging trust exists, even beside a verified match | `machines`: `{ machine, online }`, no node |
| `ambiguous` | Two or more verified or own-account messaging live matches, including on one machine | `candidates`: `{ id, node, machine, state, since, online, model?, trust?, sessionRole?, sessionRoleTrust?, startedAt?, activity?, wait? }` |
| `notFound` | No live match, and either every machine in scope is fresh, complete and trusted (`basis: "coverage"`) or a current trusted row records the ID ended (`basis: "terminal"`). A machine offline for over 24 hours by `lastSeen` is lapsed and excluded from `coverage` when at least one other machine covers | `basis`; `lapsed`: machine ids, only when any was excluded; no session |
| refusal | No trusted answer; each code names the missing evidence | `refused: coverageUnknown` (no row proves the ID ended, and a machine in scope is offline but not lapsed, unrecorded or untrusted, or only lapsed machines are in scope); `refused: targetUnreachable` (a matching row that is stale, not ended or cached from an offline machine, lapsed or not); `refused: lookupUnavailable` (registry read failure); publication lag exhausts as `refused: registryIncomplete` |
| `found` | One verified live match or one own-account messaging live match, with or without a `machine` filter | `session`: `{ id, node, machine, state, since, online, model?, sessionId?, trust?, sessionRole?, sessionRoleTrust?, startedAt?, activity?, wait? }` |
| `stale` | #6577: right after this host restarts, an exact-ID read (not by role) that would exhaust as an outage finds exactly one row for the ID in this account's retained last-known history (#6395). #8965: an exact-ID read (not by role) that would answer `incomplete` because the machine this account last found the ID on is online but its list is truncated answers that last-found row, with or without `waitMs`; the row matches the ID in any spelling `find` accepts, a restarted host uses its checkpoint's row until a read finds one, and only a completed `notFound` covering that row's machine forgets it. Never live: `send` and `fleet end` refuse it (code `stale`) and send nothing; `sessions find` refuses it as `stale` (exit 5). Fresh data answers as above | `session`: `{ id, node, machine, state, since, online: false, model?, sessionId?, startedAt? }` |

- Every machine object, session and candidate above also carries optional `machineName` under the same rules as `fleet.list`; `incomplete` remains an array of IDs. A display name is never a machine pin.
- Exact-ID reads require the latest local publication through completion and retry transient read failures at 1, 2 and 4 seconds, not sends or authority/account refusals; see [bounded lookup recovery](../design/local-fleet-registry.md). Existing CLI JSON envelopes and exits remain: ID `sessions find` reports `notFound` in its refusal reason (exit 5), while `send` uses code `notFound` (exit 1). Queued/unconfirmed send exits remain 6/2. `send status --request` (#6861) keeps those exits (0 delivered, 1 refused, 2 unknown, 6 queued) and adds exit 3 for a lookup that could not be asked; `send` itself never exits 3, so 3 never describes a send. Exit codes are per command: `sessions find`, `stop` and `launch status` give 3 their own meanings. A request id the caller did not send answers exactly as an unknown one (exit 2), since the lookup is scoped to the caller's own credential.
- Optional `waitMs` (#6877) replaces that 1/2/4 s backoff for an exact-ID read with one wait bounded by `waitMs`, at most 35000 (35 s). A registry or presence publication wakes it at once; otherwise a jittered poll (1–3 s) reads again, and the last read lands on the deadline. Each read keeps the same account pin, freshness, credential-liveness and completion fences, and a client that closes its channel ends the wait. An outage or row/coverage refusal that outlasts the wait keeps its code: an unreadable registry refuses `refused: lookupUnavailable` (publication lag `registryIncomplete`), never `notFound`. An `incomplete` answer (a truncated list) is read again within the wait too (#8965), so a list that completes answers its row; one still truncated at the deadline answers `incomplete`, or `stale` for an ID this account found on that machine before. `waitMs` must be a JSON integer from 0 to 35000; anything else (over the cap, negative, fractional, a string or `null`) refuses `refused: fleet.find waitMs must be an integer from 0 to 35000` before any read, never clamps. `0` reads once without waiting. A request without `waitMs` keeps the 1/2/4 s backoff exactly. The host's own `sessions find`, and `send` on its first look (its fresh re-check reads once), send `waitMs` 30000 with a 45-second reply wait; the MCP door and `fleet end`'s target read do not yet. Display-role discovery accepts but never waits.
- After a vouched `busy`/`nothingSent` receipt, an exhausted fresh lookup retains its `coverageUnknown`, `targetUnreachable`, `lookupUnavailable` or `registryIncomplete` refusal (exit 1); a lost subsequent send remains unconfirmed (exit 2). A by-ID `send` reports the same code, echoes its `--request-id` and sends nothing.
- Optional `followSuccessor: true` (owner S54), only beside `sessionId` (with `role` or `displayRole`, or not a JSON boolean, it refuses): when a full canonical ID would answer `notFound`, the session whose roster `replaces` names it answers instead, hop by hop through ended successors (at most 8). Only non-stale rows on covering machines count, never a name or short ID; two successors of one ID answer `ambiguous`, and none, a cycle or the hop cap keep the original `notFound`. A redirected `found` adds `redirectedFrom` (the asked ID). Every refusal and non-`notFound` answer is unchanged, and a host without it ignores the field. A by-session-ID `send` (CLI and MCP) always asks with it; when redirected, it sends to and re-checks the successor's full ID; once the text went there (delivered, queued, pending or unconfirmed, never a refusal) it prints `send: redirected to <id>` to stderr and adds `redirectedTo` to its reply.
- Truncation does not suppress observed matches: `unverified` and `ambiguous` still refuse routing, while one trusted exact-ID match returns `found`. This establishes positive membership, not uniqueness against omitted rows; the send still checks the target machine/channel. V1 publication remains bounded; [roster scale](../design/roster-scale.md) specifies the follow-on page scheme.
- Sessions, `found.session` and candidates may carry `sessionRole` (`one-shot` or `lead`) with `sessionRoleTrust` (`verified` or `untrusted`; none is verified until #1776, so today it reads `untrusted`), both only from a live row whose host published a known word ([roster.md](roster.md)). Absent means unknown, never a default, and a reader must refuse unknown. A reader must use the role only to refuse: it grants nothing, and own-account trust still never authorizes a stop.
- `startedAt`, when present, is the session's process start exactly as its host published it in the live row (`YYYY-MM-DDTHH:mm:ssZ`, [fleet-registry-extension.md](fleet-registry-extension.md)); any other form is omitted. A resume as a new process under the same session ID publishes a new value unless it started in the same whole second, so `send --session-id` compares it across its two reads ([agent-lite.md](agent-lite.md)). Absent means unknown; it is not the roster's `activationId`, which no host produces yet.
- Every result carries `fleetScope`, the authenticated relay account ID captured with the roster. Request `account`/`fleetScope` fields are ignored; missing authenticated scope refuses explicitly. A reconnect during the read is read once more wholly from the new connection, or refused, never mixing scopes.
- ID-only lookup supersedes #2151/#2574's name lookup ([#3607](https://github.com/danswett/agent-bridge/issues/3607)); offline matches do not create a live duplicate. `model` is carried only when the authenticated roster supplies a string, never inferred from caller data or names. Missing model is omitted, so model-dependent callers fail closed.
- `found.session.sessionId`, when present, is the full lowercase hyphenated UUID (`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`). The publisher carries the source session ID, only to a relay whose `ready` advertises the `rosterSessionId` capability ([roster.md](roster.md)), and the finding host verifies `node == "agent_bridge_" + sessionId.Replace("-", "")[..16]` before exposing it. Missing, noncanonical or mismatched values are omitted; consumers must refuse an unverified ID, never truncate or prefix-match a caller UUID. Existing 16-hex `id` and `node` are unchanged; no role ID or name-derived value is used.
- Until #1776's signing and trusted reader integration lands no record is roster-verified. The temporary own-account exception returns `session.trust: "own-account"` (also `trust` on fresh `fleet.list` session rows) for messaging only; it never grants launches, stop or remote manage. Registry account and presence come from one connection snapshot and must still agree with the host's current identity account when the read completes; a switch refuses `notSameAccount`, naming both redacted accounts and the sign-in fix. A same-account reconnect is read once more from the new connection; no connection, or a second reconnect, refuses `notConnected`, except a second reconnect for another account, which refuses `notSameAccount`. Exact-ID lookups additionally retry signed-in connection gaps under the bounded recovery above, pinning the initial account even before a connection exists; sign-out is not retried. Actual sends still check the same account and channel key matching the device id. Other unsigned matches remain `unverified`, without a routable node.
- `activity` (`{ source: "authenticated-message", at }`) marks a row known only from recent authenticated message activity (no live registry match). Its `state` is `unknown`; the hint lets the row route a send, which re-fences, and plain `unknown` without it stays unroutable. It never counts in `sessionsByState` or qualifies a decision ([Decision 4](../design/roster-enrichment-decisions.md)).
- IDs are exact and untrimmed. A rename or successor reusing a name cannot retarget a lookup; names remain display text. Invalid selectors refuse before auditing or reading the roster. The historical role-ID pause is superseded for display-role metadata, canonical successor-stable role-ID/presentation binding and role-addressed routing by the [Dec 1 18:42 PT decision](../owner-decisions.md#dec-1-2026). A role seat's holder can be looked up ([below](#role-seat-holder-r2-6866)); relay-fenced role routing remains a later slice. Seat succession is not paused (owner, Dec 13 2026 19:27): a successor takes a seat only after its holder's host confirms that exact binding ended, or a person vacates it ([roster-seats-phase1.md](../design/roster-seats-phase1.md#succession)); grants and permissions never transfer, and nothing is inferred from silence.
- Same account, scope and refusal rules as `fleet.list`. Each accepted call invokes the same `AuditFleetList` hook.

### Role seat holder (R2, #6866)

```json
{ "id": 5, "op": "fleet.find", "data": { "role": "chief" } }
```

`role` is one catalog role name (letters, digits and hyphens, up to 64), never combined with `sessionId`, `displayRole`, `name` or `machineName`. After the caller is authorized, the host reads that role's seat from the relay's role seat store (`roleSeatsV1`, through its seat client) and, if the seat has an active holder, answers exactly as for `{ "sessionId": "<holder's full session ID>" }`, with the same `machine` pin, `fresh`, `waitMs`, trust and result rules; the holder's host comes from the registry, never from the seat. Refusals before any registry read: `refused: fleet.find role needs one catalog role name ... and no other selector`, `refused: fleet.find role: this host reads no role seats`, `refused: fleet.find role <name>: seat <code>` (for example `unavailable`, with no relay offering `roleSeatsV1`), and `refused: fleet.find role <name> has no holder`. Each lookup reads the seat afresh, so a caller's fresh re-check by role sees a seat that moved. The answer adds `seat`: `{ "roleId": "<seat id>", "epoch": <n> }`, the holding it was resolved through, which `send --role` carries on `agent.send` (R2b).

`roleId` (#6866) names the seat directly: one canonical seat ID (lowercase UUID v4, `D` form), never combined with `role`, `roleClass`, `subject`, `sessionId`, `displayRole`, `name` or `machineName`. The host reads that seat (`seat-read`) and answers exactly as for `role`, with the same `seat` member, only for a current holder of epoch 1 or more whose session the registry still lists; otherwise it refuses `refused: fleet.find roleId needs one canonical seat ID ...`, `refused: fleet.find roleId: this host reads no role seats`, `refused: fleet.find roleId <id>: seat <code>` or `refused: fleet.find roleId <id> has no holder`, never a guess. `send --role-id <seat ID>` and the MCP send tool's `role_id` use it as `send --role` uses `role`, carrying that seat on `agent.send`, and refuse a holding of any other seat as `noRoleHolder`. `send --role-class <class> --subject <subject>` (MCP `role_class` with `subject`, both or neither, the subject in the `sessions find` form below) uses `roleClass` the same way, re-asking on the fresh re-check and carrying the seat answered; it refuses `noRoleHolder` when no seat holds or can take the subject now (or the answer names no seat) and `unavailable` when custody or seat load cannot be read, never sending elsewhere.

### Claiming a role seat from inside a session

```json
{ "id": 5, "op": "fleet.seat-claim", "data": { "role": "chief" } }
```

A session that was not launched into its role (a person-started coordinator) claims that role's seat itself, as a launch into the role does once it registers: `agent-bridge-host agents claim-seat --role <catalog role>`, run inside the session. The session is the one the connection's live `session` agent credential names (at least `read+reply`; a script credential is refused), never one the caller names, and `role` must be in this host's role catalog (`fleet.roles`), whose `kind` is the seat's class. The host claims through its seat client with one activation per session and role, so claiming again while holding the seat re-adopts it, and renews the binding until the session goes. The relay applies the launch-time holder checks: `refused: fleet.seat-claim role <name>: seat held` while another session holds it, `seat not-allowed` until this host publishes the session, `seat unavailable` with no relay offering `roleSeatsV1`. The answer is `{ "role", "roleClass", "roleId", "epoch" }`.

### Claiming or releasing a committed assignment (#9062)

```json
{ "id": 6, "op": "fleet.assign", "data": { "action": "claim", "assignment": { "project": "agent-bridge", "repository": "danswett/agent-bridge", "workItems": [9062], "prs": [9663] } } }
```

`agent-bridge-host fleet assign claim --project <name> --repo <owner/name> [--item <n>]... [--pr <n>]...` or `fleet assign release`, run inside the session, changes the committed assignment of that session's own activation (roster-anchor.md B2). Only these three properties are accepted: `action`, which is `claim` with an `assignment` (ids only, as `session.launch` takes) or `release` without one, and an optional `session`. For a session, the activation is the one this host saved for the connection's live `session` agent credential's proven process (at least `read+reply`; a script credential is refused). The host never mints one here, so a session process the host has not published is refused with `has no activation on this host`. A session naming another session is refused with `a session changes only its own assignment`. The person, in the app or at the host command line outside any agent, names the session with `session` (`--session <id>`, without `agent.hello`) and writes as `person`, to the activation this host saved for the process that session runs now; a process with an unknown start, or one not yet published, is refused with `has no activation on this host` and its predecessor is never changed. Any other caller is refused. Nothing is written when the assignment store is unusable or a write to it fails (`the assignment store is unusable`). The answer is `{ "action", "session" }`.

A fleet launch (`fleet launch --json`, granted or not) can carry the same `assignment` member, only beside a `claim` and never with `resume`. A missing claim or a malformed assignment is refused with field `assignment`. The launch records it with the request, so the launched session's activation starts with that assignment. An agent's plain `session.launch` takes the member under the same rule (`LaunchProtocol.Check`: only beside a claim, ids only).

### Subject custody holder (#6865)

```json
{ "id": 7, "op": "fleet.find", "data": { "roleClass": "builder", "subject": { "kind": "pr", "provider": "github", "repository": "danswett/agent-bridge", "number": 6865 } } }
```

`roleClass` (a class name, as `role`) with a `subject` object, `{ kind: pr|issue, provider, repository, number }` or `{ kind: lane, namespace, key }`, never combined with `role`, `sessionId`, `displayRole`, `name` or `machineName`; the relay validates the subject's members. Custody first ([roster-custody-index.md](../design/roster-custody-index.md)): the host reads the subject's custody (`custody-read`, needing `subjectCustodyV1` as well as `roleSeatsV1`) and, when it is assigned, that seat's holder now (`seat-read`), then answers exactly as for that holder's `sessionId`. It never routes elsewhere: an assigned seat with no holder (`... the subject's seat has no holder now; held, never routed elsewhere`), unknown custody (`... custody unknown (expired or unconfirmed); held, never routed elsewhere`) and an unreadable store (`... custody <code>`) are refused. A proven no-match (released or never assigned, #6866) falls back to the least-loaded seat of the class: the host reads the class's seats and their `load` at one store view (`seat-read` by `roleClass`) and, of the open seats with a holder now (epoch 1 or more), takes the smallest `(assignedSubjects, queuedMessages, roleId)` tuple, `roleId` compared ordinally; `queuedMessages` counts as 0 while the relay reports it for no seat. It never guesses: an unreadable class (`... seats <code>`), a held seat whose load is unknown (`... seats load unknown; held, never guessed`) and no open seat with a holder (`... no custody for that subject and no open seat of that class has a holder now`) are refused, and a chosen holder whose session the registry does not list live fails the find rather than moving to the next seat. Finding never assigns custody: the subject stays unassigned until a holder claims it. The custody reads go on one relay connection for one account, and the registry is then read only for that account: a relay replaced during either read makes the custody unknown (`... custody unavailable`), a registry answering for another account is refused (`... the registry answered for another account than the custody; held, never routed elsewhere`), and so is a registry read once that connection has been replaced, even for the same account (`... the relay connection the custody was read on was replaced; ask again`). Every refusal starts `refused: fleet.find roleClass <class>`. The answer adds `seat` as for `role`, and `custody`: `{ "revision": <n> }`, the custody revision it was resolved at. On the command line: `sessions find --role-class builder --subject pr:github:danswett/agent-bridge:6865` (or `issue:<provider>:<repository>:<number>`, `lane:<namespace>:<key>`).

### Display-role discovery (never routing)

```json
{ "id": 6, "op": "fleet.find", "data": { "displayRole": "builder", "state": "idle", "include": "content" } }
```

`displayRole` is an exclusive, exact normalized string: `lead`, `builder`, `reviewer` or
`helper`, never trimmed, case-folded or inferred. Optional `state` is exactly `working`,
`waiting`, `idle`, `ending`, `awaitingAnswer`, `agents`, `shell`, `errored` or `parked`.
`awaitingAnswer` is an alias for `waiting` rows with a form `wait`; candidates, `fleet.list`
rows and `fleet.find` sessions report such a row as `state: "waiting"` with
`wait: { kind: "form", since }` ([Decision 4](../design/roster-enrichment-decisions.md)).
Combining this selector with `sessionId`, `machine`, `name` or `machineName`
refuses before the roster read. `include: "content"` exposes
candidate names under the same gate as `fleet.list`; otherwise `name` is omitted.

The reply is `{ result: "candidates", fleetScope, candidates, machines }`.
Each candidate is `{ node, state, displayRole, name? }`, ordered ordinally by node,
machine ID, state and name. Only online, nonstale rows in the supported states qualify.
No matches yields `candidates: []`, including an empty authenticated roster.
`machines` is the usual `fleet.list` completeness projection: an offline machine,
one without a registry record, or a truncated machine has `complete: false` and
never suppresses another machine's candidates. An empty list does not prove absence
on incomplete machines. Scope, fresh-read, audit and completion fences still apply.

Exact role and optional state lookups use a weak index of immutable per-machine
session rows; mutable custom rosters rebuild it on each read. Current online/stale
checks and completeness projection remain outside the index. This is not a holder,
class, seat or assignment resolver. Even one candidate is never `found`, verified or routing
authority. A send still requires an explicit node ID and its normal checks.
The native `agent-bridge-host fleet list --display-role <role> [--state <state>]`
adapter uses this operation, requesting `include: "content"` like ordinary CLI
listing. With `--json` it emits the descriptive reply envelope; plain output
labels candidates and retains each machine's completeness. Empty discovery exits
successfully, never `notFound`; even one candidate is not a routing result.
The legacy Fleet `Get-FleetList` adapter remains a separate follow-up.

### Historical name enrollment and replacement proposal (#2360)

The [canonical #2360 design](../design/fleet-session-registry.md) owns the complete
enrollment, disclosure, warning, ordering, dependency and failing-first test contracts.
Only explicit host-owned names publish; no inferred fallback or agent rename.
After incomplete/unverified checks, same-host live duplicates stay ambiguous; cross-host proof is specified there.
Name-based routing is superseded by ID-only lookup; this proposal grants no routing or role-claim authority. #1776 and the design's unowned reader/clock prerequisites
still gate roster verification and replacement selection: no interim key and no unsigned `found` beyond the messaging-only own-account exception above.
