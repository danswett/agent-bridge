# Fleet grants: CLI contract

**Status: proposed contract only, brief 263, November 21, 2026 (Pacific Time).**
Docs only. It enables no code, grant or rollout. It fixes one
surface so the fleet wrappers and slices G5, G6, G9 and G10 of
[fleet-grants.md](fleet-grants.md) can be built in parallel. fleet-grants.md owns
authority, caps and storage; this file owns names, shapes, exit codes and refusal
codes. Tracking: https://github.com/danswett/agent-bridge/issues/3237.

## Owner decisions recorded here

- **Nov 21, 2026, 12:47 PT:** grants may launch Allow-all sessions, policy-bounded (`allowAllLaunch`, default false).
- **Nov 21, 2026, 12:50 PT:** own-account remote launch/stop use a signed fleet-action
  envelope (`FleetActionEnvelope v1`) under the existing own-peer trust; the receiver-side grant is the authority; no
  separate roster requirement; the account-wide kill switch stays.

## Verbs

All verbs are `agent-bridge-host` subcommands and take `[--profile <name>]`, which
is always the **host profile** on every verb. The `grants` and `fleet` verbs read
JSON (`--json`) and write exactly one JSON object to stdout on every exit, including
bad-argument (2) and unavailable (6) exits, which carry a `reason`; human text also
goes to stderr. `launches status|list` are unchanged and keep their own output
(see [Status read](#status-read)).

| Verb | Caller | Purpose |
|---|---|---|
| `grants issue --file <path>` / `--stdin` | Person only | Issue the grant document (fleet-grants.md, "Grant shape"); returns the receiver receipt |
| `grants revoke <id>` | Person only | Revoke with a durable tombstone |
| `grants list [--json] [--machine <node id>]` | Person, or the agent for its own subject | Receiver-side counters and state; read only, never acts |
| `fleet launch --grant <id> [--target <node id>] --request <uuid> ...` | Agent subject | Launch under a grant, local or remote |
| `fleet launch --request <uuid> --agent <id> --resume <session id> [--target <node id>] ...` | Agent subject | Reopen a stored session in its own folder, local or remote (no grant, no `--workspace`; owner, Dec 15) |
| `fleet launch ... --replaces <session id>` | Agent subject | Record on the roster the exact session (canonical id, never a name) this new launch replaces; refused with `--resume` ([roster.md](../protocol/roster.md), Replaced session) |
| `fleet end [--grant <id>] --session <session-id> [--target <node id>] --request <uuid> [--force] [--chief-override]` | Agent subject | Stop any session on this or another host of the account (no `--grant`; `--force` for a working one), or under a grant |
| `fleet launch --help` / `fleet end --help` (`-h`) | Anyone | Print the usage on stdout and exit 0; nothing is sent ([#9072](https://github.com/danswett/agent-bridge/issues/9072)) |
| `launches status --request <uuid> --json` | Same user | Existing read of an outcome ([host-launch.md](../host-launch.md), #3533); wrappers always pass `--json` |

**Phase 1 (owner Dec 8, [#6381](https://github.com/danswett/agent-bridge/issues/6381); [#6384](https://github.com/danswett/agent-bridge/issues/6384)):** `fleet launch --grant 00000000-0000-0000-0000-000000000000` (the all-zero id) needs no issued grant, and is what `fleet launch` sends when `--grant` is left out. `--request`, `--name`, `--workspace` and `--agent` are required; a missing one is refused `bad-argument` with `fleet launch: missing --<flag>` on stderr, before anything is sent. It runs the ordinary agent launch pipeline under the launching agent's own principal, local or remote (the remote receiver checks the signed own-account subject). It needs no grant store, counters or caps. It is refused with `kill-switch` when `launch.enabled`, `agents.enabled` or `agents.launch.enabled` is off or the host is read-only. It is refused with `scope` for an excluded session or workspace, or, only while `agents.restrictions` is on, for `allowAll` without `agents.inbound.local.launch.allowAllLaunch` (owner u74, [#9067](https://github.com/danswett/agent-bridge/issues/9067): with restrictions off, neither that opt-in nor an Agency profile's opt-in is enforced, stated or missing). It is refused `account` when the launching host or the stated subject is not of this host's account, and `settings` when this host's agent settings are unreadable or invalid. The `policy` and `diskLow` refusals also apply. These are rechecked at dispatch. A launch that started always says started ([#7524](https://github.com/danswett/agent-bridge/issues/7524)): if the target cannot read the launch's audit proof after its session started (the terminal `session.launch` row, its process, or the audit itself), the receipt is still `started` and registered, exits 0, and carries `"audit": "pending"` (MCP: `audit: "pending"`); the target logs which check failed, and does not end or relaunch the session. A launch whose audit cannot be read or whose intent cannot be written is not refused for it (owner, Dec 14, 2026: never for the host's own bookkeeping): the host logs `agent launch unaudited` and it reports `"audit": "pending"`; a grant-backed launch keeps needing its proof and is refused `audit-unavailable` (exit 6). `--resume <session id>` (owner, Dec 15) reopens a stored session in its own folder instead of starting a new one, on this host or the `--target` one: no `--workspace` (refused `bad-argument` with one), `--name` optional and not a fleet name, and no display role, `--end-when-idle` or claim yet; with `--headless` it reopens an ended headless session under a new keeper ([inbox-contract.md](../protocol/inbox-contract.md) §7.6, headless resume). The session's folder must be an approved workspace there, and a live session is refused; no launch record, role or provenance is asked for. `fleet end --grant 00000000-0000-0000-0000-000000000000` ([#6409](https://github.com/danswett/agent-bridge/issues/6409)) ends by the host's own launch record ([host-launch.md](../host-launch.md), Stopping), single or batch, and is what `fleet end` sends when `--grant` is left out (owner, Dec 13: Phase 1 is grantless); it needs canonical session ids, and a 16-hex id exits 2 `bad-argument` before anything is sent. Every argument refusal names the argument on stderr as `fleet end: <reason>` (for example `fleet end: missing --request`), like `fleet launch: missing --<flag>` ([#9072](https://github.com/danswett/agent-bridge/issues/9072)). `--force` with exactly one `--session-id` is the same single end as `--session` (JSON receipt); with more than one it is refused `bad-argument`. `--target` may name this host (its device id or node id) or another host of the account, which is sent the end by this host and applies the same rule (owner, Dec 15; [#7565](https://github.com/danswett/agent-bridge/issues/7565); [fleet-grants.md](fleet-grants.md), Remote targets). Owner (Dec 15, Phase 1): this end takes any session on the host whose process the host knows, whoever started it; no launch record, end-when-idle, role, standing, workspace or provenance check, and unpushed work does not refuse it ([host-launch.md](../host-launch.md), Stopping). The only guard: a working (mid-turn) session is refused `working` (exit 5; in its own batch row, the others proceed) unless `--force` (one session, all-zero grant only; sent as `force: true`) is given. A forced end, and one of a waiting, asking or otherwise busy session, types nothing into it. `--chief-override` is still accepted and changes nothing. A grant-backed end and a person's end are unchanged.
With `agents.restrictions` off, live session credentials, including fleet-issued `read+reply` depth-1 credentials, can launch and watch without grant scope/depth gates; real-grant validation is unchanged. An ungranted launch's `--workspace` may name a `launch.workspaces` entry, which resolves to its path, or give the full path of any existing folder, which launches there even outside the list (owner u74, [#9067](https://github.com/danswett/agent-bridge/issues/9067)); only a name that is not listed, or a path that does not exist, is refused `workspace-unknown`. A listed entry need not appear in the grant's inbound allowlist. The remote account and any explicit Agency profile's machine allowlist are rechecked at dispatch too. Hourly, attempt and live-session limits do not meter all-zero-grant launches; durable request-id deduplication still applies. An all-zero-grant launch is registered once its session starts, including a late start a `--wait` confirms: the process-bound terminal audit row is checked and its failure logged, and without it the receipt says `"audit": "pending"` ([#7524](https://github.com/danswett/agent-bridge/issues/7524)). A real grant's registration still requires that evidence.
The grantless follow-up watch reads the launching principal's existing request, never a new launch admission, and cancels when its requesting channel closes. Remote watches travel to the selected host as a signed `watchUntil` read; they use the CLI deadline rather than the ordinary 30-second relay request timeout.
`grants issue` and `grants revoke` keep guard 67 and the person confirmation path:
an agent or script credential, or untraceable ancestry, exits 4 before any signing
or mutation. A grant cannot call either. Phone issuance is a later slice.

`fleet launch` and `fleet end` omit `--target` for the local host. `--target` is an
exact node (device) id, never a machine name; the local node id counts as local.
They do not replace the person `stop <session> [--confirm <token>]` verb, which is
unchanged. They supersede the `launch --grant` and `stop --grant` forms in
fleet-grants.md for agent use. `--target` is never ignored: a `fleet launch`, with
or without `--target` (the local node id or `auto` included), whose caller the host
does not see as an agent with a live session credential is refused `scope`, and
nothing starts locally. `fleet end` calls pipe op `fleet.end` with the agent's own session credential only (a script, app or other caller is refused, `person-required` is surfaced, and no grant is created or bypassed); `still-running` may accompany exit 7.

Explicit remote launches refresh the same account-scoped native roster used by
`fleet list` before sending. An offline or missing machine refuses `target-offline`;
an unavailable or invalidated roster refuses `unavailable`, with no cached-presence
fallback. The source rechecks its account, credential, kill switch and current host
presence after the read; the native peer request then checks the live connection.
No Home Assistant sensor or connection participates in availability. Existing
receiver-side launch admission, trust and uncertainty handling remain unchanged.

For an Error or Not responding session, recovery requires both a person-issued
grant and the host's exact-process launch record (fleet origin or explicit persisted
agent origin). Phase 1 (#6381; Chief S52, Dec 12 2026): the all-zero grant may also recover a fleet worker
on that launch record alone (a session with no record is ended as a forced end instead, owner Dec 15);
its tree is held in the launch record only (`LaunchProvenance` `RecoveryPending`), there being no grant counters. Credential depth alone is not origin evidence: a person resuming a session
without a record keeps conservative depth one but cannot recover it as agent-started.
Resumes preserve only proven origin; older non-fleet records without that evidence refuse.
The host holds the discovered tree before asking it to exit, waits at most 12 seconds,
then terminates its safely bound members and waits at most 5 seconds. Exit also requires
a successful rescan with no newly discovered descendants or possible orphans. Without
launch-time containment, any other process with a new or unreadable creation time
prevents proof, even if unrelated; normal Windows hosts commonly cannot prove `ended`.
Unproven exit is audited
`unconfirmed` (`still-running`, exit 7); both live caps retain a durable recovery hold
across reconciliation and host restarts, released only after proven tree exit in that
operation. Root-only exit never clears a hold; unresolved holds can persist indefinitely.
Recovery also persists an exact-target hold for reservations not yet bound to a process;
late registration or commit cannot let root-only reconciliation release their live quota.
Without held-handle exit proof, losing the root from discovery during the graceful wait
or final tree check remains unconfirmed and never authorizes termination after a failed fence.
Grant, provenance,
process identity, exclusions and question/trust protections are rechecked before
termination. Healthy working sessions still require a person; this adds no confirm
token and never recovers a person-started session. A held handle proving the root
exited permits child cleanup after discovery removes it, but only after rechecking
the original identity, grant, provenance, workspace, exclusions and safety fences.
Once the recovery intent is durable, any later denial is unconfirmed and retains
the holds, even if a final fence suppresses all typing. Holds may then persist
without a process action; they are not rolled back because an earlier uncertain
recovery may already depend on them.

Errored sessions with error/not-responding attention and locally lane-parked idle
or working sessions use this same recovery gate. Stop reads include the live local
lane error without replacing discovered questions or changing delivery eligibility;
clearing that error fences further recovery immediately. Roster `errored` and
`parked` states remain discoverable, but roster state alone never authorizes an end.
Recovery never types `/exit` into a parked lane; it uses the safely bound tree path
instead. A lane error arriving at the injector fence suppresses typing and leaves
the operation unconfirmed with its recovery holds retained.
The same injector fence also refuses an ordinary idle end if a lane error appears
after its initial safety read; it does not submit that draft or escalate to recovery.
If the typing wait times out instead, the pre-termination check refuses that lane
error too, so an ordinary end never terminates a parked lane.

## Request ids

- `--request` is a UUID the **caller generates fresh for each new operation**.
  Required; a missing or non-UUID value exits 2.
- Never reuse an id for a different payload; the receiver binds id to caller, grant,
  generation, action and normalized payload. A changed binding refuses `duplicate-id`.
- The only reason to resend an id is to ask again about the **same** operation
  (see [Uncertain outcomes](#uncertain-outcomes-never-auto-retry)). The same id with
  the same binding returns the recorded outcome and acts at most once.
- A grant's Started evidence binds the process generation observed at the first
  accepted registration, before readiness. Missing or changed identity cannot be
  upgraded by a later discovery read; the grant remains unconfirmed.
- A legacy Started record without a cap snapshot still replays its recorded
  session and permissions, including null permissions, with `reason: policy`.
  Caps remain null; current policy supplies no replacements and replay never
  launches again, including after revocation. `fleet launch` shows a registered
  replay as `started` (exit 0) with `reason` null and no `remaining`; a registered
  receipt without caps and without that marker stays invalid (exit 7).
  If recorded permissions are null, the replay stays unregistered: `fleet launch`
  retains `sessionId` but reports `unconfirmed` (exit 7), without filling in
  permissions or `remaining`.
  Failed/refused/unconfirmed records retain their outcomes.
- Dedupe memory is bounded per owner: **30 days and 4096 ids** (owner decision,
  Nov 20, 2026; https://github.com/danswett/agent-bridge/issues/2743). A full grant counter store
  refuses new admissions `duplicate-store-full`; it never evicts an unexpired binding. The host's
  launch request store (`launch-requests.json`, ungranted and auto-placed launches) never refuses for
  being full (owner, Dec 14, 2026: a launch is never refused for the host's own bookkeeping). At its
  caps (1024 requests, 4096 ids) it keeps the newest: the oldest finished outcome becomes a used id early,
  then the oldest finished id is forgotten, each with a host log line, and the launch goes ahead. A
  forgotten id sent again would launch again. Queued or launching requests, and ids holding a kept
  intent, are never dropped.
- Remote envelopes differ: each carries a fresh nonce and short expiry, and a replay
  is refused even if the request id is remembered. A retry uses a new envelope with
  the same request id. Stop bindings last through grant expiry plus the envelope window.

## Input shapes

`fleet launch` takes flags, or `--json <path|->` with the same fields. Unknown
fields, enum values and versions exit 2. An empty or syntactically invalid `--json` path also
emits a structured `bad-argument` refusal (exit 2) without contacting the host.
A `--json` launch takes the same defaults as flags: no `version` is 1 and no `grant` is the
all-zero (grantless) grant. A `bad-argument` refusal names its first offending JSON field or
flag when one is known, as `"field"` in the object and a `fleet launch: bad field <name>` line on
stderr; a field that breaks a `resume` or `headless` rule is reported as `resume` or `headless`.
A serializer's own message is never shown.

With flags, `--prompt-file <path|->` supplies the opening prompt instead of
`--prompt`; `-` reads stdin. It cannot be combined with `--prompt` or `--json`.
The CLI reads the text with the caller's file access and sends the whole prompt,
never the path. Input must be UTF-8, with an optional BOM that is not prompt text.
Invalid UTF-8 or more than 16 KiB of prompt text refuses `bad-argument` (exit 2) before
contacting the host or staging a request. The existing request-size and host
safety gates still apply; see [native-launcher.md section 4.2](native-launcher.md#42-native-verbs-callable-from-any-agent-session).

`--end-when-idle` (`"endWhenIdle": true` in `--json`) takes no value and is
stored on the host's request record. The target host ends the session at its first
quiet idle after work, plus 30 s, unless its `agents.endWhenIdle.enabled` is stated
`false` ([host-config.md](../host-config.md); on by default, and then its log says
`end when idle: off (...)` once), while its launch
record is kept (24 hours), and only within the `fleet end` gates: an approved launch
workspace and no unpushed or uncommitted work; otherwise its log says
`end when idle: <id> kept (<reason>)`. With display role
`lead` it refuses `bad-argument` (exit 2) before contacting the host; given twice it
also exits 2.

Headless is the default (owner, Dec 15): a grantless launch that names neither `--headless` nor `--typed` is
started headless by the host whenever it can take it (Copilot, a new session in a plain workspace, no worker role,
agent scope, attachments, or launch profile, permissions `allowAll` or a headless path whose keepers answer permission prompts (#8539, N7c2: on one that cannot, an `ask` launch runs typed), the headless path composed,
`agents.headless.copilot` on, the host signed in and its headless launch store with room), and typed otherwise, with the
reason in the host's log. All of it is checked before anything is persisted or started, so it is not refused for being
headless (only a store filled by another launch in between still refuses). The keeper sets the launch's model, effort and
context through ACP `session/set_config_option` once its session starts (one Copilot
does not offer is logged and left at Copilot's default), and keeps them for a resume after an app update (#8288). Effort and
context are set only as asked for (the host's defaults for them are not forwarded); an omitted `--model` is not left to
Copilot: as for a typed launch, it is the host's configured default model, when one is set. The headless launch store holds 128 launch rows; at the cap it prunes its oldest finished one (a session ended or
moved back to the console, or a start given up) to make room, so only a host with 128 live headless launches starts these launches typed. `--typed` (`"headless": false` in `--json`) starts a typed session, on any route. An older host refuses `--typed`
`bad-argument`; it launches typed anyway, so leave the flag off there.
`--headless` (`"headless": true` in `--json`) takes no value and asks for a headless
Copilot session: it runs under a keeper over ACP and its input is inbox-owned
([session-adoption.md section 4](session-adoption.md)). It needs the all-zero grant,
`--agent copilot` and no `--isolated`; otherwise, or given with `--typed` or twice, it refuses `bad-argument` (exit 2)
before contacting the host. The host still
refuses it unless `agents.headless.copilot` is on and its headless path is composed,
the workspace is a plain approved one, and no worker `role` (launch.workerMcp) or
agent scope is asked for. A remote (`--target`) headless launch runs its source's
signed slot proof once before anything is prepared or started, as a console launch does,
and asks it again just before the keeper is spawned: refused or stale, nothing starts.
The first prompt of an agent's headless launch keeps the launching agent's origin. `--role` picks
model, effort, context and brief from the
role catalog, and the keeper's ACP runtime applies all three. Without the flag nothing
changes: the field is omitted and the request binds as before.

```json
{
  "version": 1,
  "request": "3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10",
  "grant": "b7e5a0de-4f3c-4a52-8e1f-2d9c6a1b7c33",
  "target": "<node id, optional>",
  "name": "SG Builder 263",
  "workspace": "<approved workspace identity or label>",
  "agent": "<agent id>",
  "model": "<launch-tuning id, e.g. opus[1m]>",
  "launchProfile": "<launch profile>",
  "effort": "<optional>",
  "context": "<optional>",
  "permissions": "ask",
  "isolated": false,
  "prompt": "<text, sent whole, never truncated>"
}
```

- The launch profile is `--launch-profile` / `launchProfile`; `--profile` is never
  the launch profile (it is the host profile on every verb).
- Omitted `model`, `launchProfile`, `effort`, `context` resolve only to the grant's
  recorded snapshot. Omitted `permissions` resolves to `ask` only if `ask` is inside
  the grant-policy intersection (as the Fleet/Grants evaluator computes it), else it
  refuses `scope`; it never resolves to `allowAll` unless
  [allowAllLaunch](#allowalllaunch) permits it.
- `name` passes the generic name gate (`FleetLaunchNames`): 1-64 ASCII `A-Za-z0-9 _.+()-`,
  no surrounding whitespace (`FleetNames.IsValidName` plus the launch trim check), and
  no pending/live collision. This is not identity proof. Resume, restore and transfer are out of version 1.

`fleet end`:

```json
{ "version": 1, "request": "<uuid>", "grant": "<uuid>",
  "target": "<node id, optional>",   "session": "<full session id or 16 lowercase hex>" }
```

  `session` is resolved **only among sessions launched under the same `grant`** (the
  receiver's own launch records, G3). Either form matches; an id outside that set,
  including a live session of another grant or none, refuses `scope`.

For a new single or batch end, the authenticated pipe adapter resolves each target
through `fleet.find` with `fresh:true`, pinned to the command host. A unique live
own-account row must match the requested ID and publish its full session identity.
Ambiguous, missing (including retained ended targets), offline, incomplete or
unverified answers refuse that target with `scope` before any stop effect. An
unavailable or malformed roster reply refuses it with `unavailable`, with no
consumer fallback. The roster adapter's existing bounded read retries remain.
Absence is never end proof. Durable replay is checked before target resolution:
same-ID retries return the recorded outcome even after the session leaves the
roster, and one unresolved batch target does not prevent the others from ending.
The original command IDs, target pin and request identity are preserved for
command-side authorization and durable replay; roster presence grants no authority.
This target-resolution cut does not migrate the command service's safety guards,
add remote batch routing, or complete the remaining End input gaps in
[the consumer boundary](roster-consumer-boundary.md).

## Batch end payload contract and CLI

[Batch contract slice](https://github.com/danswett/agent-bridge/issues/5582),
under [native batch end](https://github.com/danswett/agent-bridge/issues/5511):
`FleetEndBatchRequest` strictly reads `{"sessions":["<id>", "..."]}`.
There must be 1 to 200 targets in order, each a nonzero canonical lowercase UUID
or nonzero 16-lowercase-hex short identity accepted by the single-end CLI.
Duplicates, full/short aliases and colliding short prefixes refuse with a clear
reason. Unknown, duplicate or wrong-case properties and non-string IDs refuse.
The immutable parsed request owns its target snapshot.

Each `FleetEndBatchResult` strictly carries `session`, `outcome` and, only for
`refused`, a required `reason`: a 1-64-character lowercase kebab-case code.
The only outcomes are `ended`, `already-ended`, `refused` and `unproved`.
Uncertainty is never converted to proof; malformed or unknown results refuse
parsing. A collection may mix all four states without hiding a refused target.

`fleet end [--grant <uuid>] --request <uuid>` also accepts repeated
`--session-id <id>` OR `--session-ids-file <path>`, never both or `--session`.
The UTF-8 file contains one ID per line, no blank lines, at most 16 KiB.
`--profile` and `--target` retain their existing meanings. The CLI authenticates
once and sends one `fleet.end.batch` envelope with `request`, `grant`, `sessions`
and optional `target`; the local adapter requires the same live agent credential
as single-end. Each target uses the existing idle/protection, provenance, grant,
audit and kill checks. Parsing grants no authority or confirmation.
The batch waits for the full serial result rather than the pipe's default
15-second call timeout; handshake and legacy single-end timeouts are unchanged.

Batch stdout is one line per target (`<id>: ended`, `already-ended`,
`refused:<reason>` or `unproved[:<reason>]`); `--json` returns one version-1 object
with ordered `results`, `outcome: "completed"` and `uncertain` when any target
is unproved. A complete mixed batch exits 0, even with refused or unproved
targets. Only a whole-request failure exits nonzero; malformed or lost replies
are unconfirmed (7) and are never retried. Legacy `--session` keeps its existing
JSON and exit mapping. Cross-machine batch routing is not added here.

## Output shapes

Legacy single-session commands emit one JSON object on stdout for every exit,
including refusals. Batch end uses the text/`--json` shapes above.

```json
{
  "version": 1,
  "request": "<uuid>",
  "action": "launch",
  "grant": "<uuid>",
  "generation": 1,
  "target": "<node id or local>",
  "outcome": "started",
  "session": "<16 lowercase hex or null>",
  "sessionId": "<full session id or null>",
  "permissions": "ask",
  "registered": false,
  "reason": null,
  "uncertain": false,
  "remaining": { "hour": 7, "day": 40, "live": 3 },
  "time": "2026-11-21T20:55:00Z"
}
```

- `outcome`: `started`, `accepted` (queued, unconfirmed), `ended`, `refused`, `failed`
  or `unconfirmed`.
- `registered` (launch only, else false) is true once the receiver's launch record
  shows the session registered; confirmed means `started` and `registered` true.
- `sessionId` is the full id from the receiver's own launch record, next to the
  16-hex `session`; both are null until started. `fleet end` takes either.
- Exits 2 and 6 emit the same object with `outcome` `refused` or `failed` and a
  `reason` (for example `bad-argument`, `unavailable`); fields unknown at that point
  are null.
- `reason` is null on success, else one refusal code below.
- `uncertain` is true exactly when `outcome` is `accepted` or `unconfirmed`.
- `remaining` comes from the receiver's durable counters, never the caller's. It is
  absent when the grant was not resolved.
- A launch receipt missing `result.outcome`, or supplying incomplete usage counters
  (`hourly`, `daily`, `live`), is unconfirmed (exit 7), with no `remaining`.
  Raw peer fields are checked before the sender normalizes a remote receipt.
  Invalid non-null caps are unconfirmed; a registered granted legacy receipt with no caps
  must already carry the exact `policy` reason before normalization. Grantless
  receipts carry neither caps nor a reason.
  Receipt field names are case-insensitive, but duplicate names differing only in case are rejected in the receipt root, `result` and `usage` objects.
  Submission may already have acted; the CLI does not retry.
- Prompt text, tokens, secrets and raw command lines never appear in output or audit.

`grants list --json` returns `{ "version": 1, "grants": [ { "id", "generation",
"state", "expiresAt", "actions", "subject", "caps", "spent": { "hour", "day" },
"live", "pending", "lastOutcome", "stale" } ] }`. `state` is `active`, `expired`,
`revoked` or `revocation-pending`; an offline receiver's counters set `stale: true`.

## Exit codes

They extend the host CLI's existing launch-status exits so one wrapper can map both.

| Exit | Meaning |
|---|---|
| 0 | `ended`, or a launch whose outcome is `started` **and** `registered` is true; list/read succeeded |
| 2 | Bad arguments, missing or non-UUID `--request`, unknown field |
| 3 | Unknown: no record for this request (status read only) |
| 4 | Guard 67 / caller classification: person-only verb or untraceable ancestry |
| 5 | Refused or failed, with a refusal `reason`; no side effect |
| 6 | Unavailable or invalid: pipe, host, audit or state not usable (stderr stage/reason) |
| 7 | **Uncertain**: accepted or unconfirmed; a side effect may have begun |

## Refusal codes

Refusals exit 5 unless noted. Each is a stable lowercase kebab-case string.

| `reason` | When |
|---|---|
| `grant-missing` | No grant with that id for this subject, audience and generation |
| `grant-expired` | Past `expiresAt`, before `notBefore`, or the clock moved backwards |
| `grant-revoked` | A tombstone exists |
| `grant-exhausted` | Hourly, daily or live cap (including reservations) would be exceeded |
| `scope` | Workspace, agent, model, launch profile, effort, context, permission, stop target or action outside the grant or narrowed by host policy |
| `name-gate` | The generic name gate refused: invalid or colliding name |
| `duplicate-id` | Same request id with a different binding |
| `duplicate-store-full` | The 4096-id store is full of unexpired bindings |
| `target-offline` | The target node is unreachable (`fleet launch` and a remote `fleet end`); nothing was sent that could have acted |
| `kill-switch` | Account-wide kill switch, `launch.enabled` off or equivalent off state |
| `diskLow` | Under 1 GiB free on the profile's disk; nothing was started (free space that cannot be read does not refuse). Written camelCase as agent-launch-scope.md names it; a CLI older than this change rejects an unknown reason as an invalid receipt |
| `peer-not-trusted` | The target is not a trusted own peer (same-account relay presence bound to the device key), for a launch or a remote `fleet end`; the sender refuses before anything is sent |
| `target-not-found`, `target-ambiguous`, `target-stale`, `roster-incomplete` | Local `fleet end` (#9129): the fleet roster has no live row for the session, more than one, a stale one (still stale, not ended, or cached from an offline machine after `fleet.find`'s retries), or was cut short; nothing was sent. These used to be `scope`. On stderr, and in the MCP `end_agent_session` answer's `next` field, a line says what to check; a batch, which exits 0 once completed, prints one such line per refused session, prefixed with that session. The target host also refuses `target-not-found` for an id it neither lists nor launched, with no discovery hold (#10751; it was `scope`). A session it lists or launched whose process is gone ends as already gone: a plain `ended` (owner, Dec 31, 2026; [fleet-grants.md](fleet-grants.md), "Remote targets"). A `scope` a target sends stays `scope` on the wire; its host log names the check that refused it (`no-process` for a bound process not proven exited, `process-changed`, `discovery-held`, `self`, `not-local`). A discovery hold (an unrecognised agent process) refuses only a target the host cannot place; a session whose process the host already knows still ends, a hung or errored one recovered as without a hold |
| `person-required` | The existing stopper needs person confirmation; the agent never obtains `--confirm` |
| `standing` | No longer sent (owner, Dec 15); an older host's `fleet end` of a worker not launched with `--end-when-idle` |
| `working` | `fleet end` by the host's record (all-zero grant) of a working (mid-turn) session without `--force`; nothing was sent to it |
| `audit-unavailable` | Exit 6. A granted launch's audit intent could not be written or its audit read; no action taken. A Phase 1 (all-zero grant) launch is never refused for its audit (owner, Dec 14, 2026: never for the host's own bookkeeping): the host logs `agent launch unaudited` and starts it, and it reports `"audit": "pending"` (above). A refusal whose own audit row cannot be written keeps its real reason |
| `roster-unavailable` | Exit 6. Only from an older host: the sending host could not read the fleet roster to check the target, twice within 30 s, and sent nothing. Retry with the same request id; with `--target auto`, use a new one (the auto request has already settled). A current host never refuses for this (owner, Dec 14, 2026: never for its own bookkeeping). A sending host still publishing its own registry update, or whose registry is not yet ready (just restarted or updated), is waited out, a read every 250 ms within the same 30 s, not counted as a failure. A roster still unread after that is logged (`fleet remote launch: … roster unread cause=<word>; sent without the availability precheck`) and the launch is sent; a target that relay presence does not name is still `target-offline`. The cause is one fixed word: `roster-off` (own-account messaging off or killed on the sending host), `roster-notConnected` or `roster-disconnected` (no relay connection), `roster-notSameAccount`, `roster-connectionChanged`, `roster-accountChanged`, `roster-publicationPending` or `roster-registryUnavailable` (still so at the 30 s deadline), `roster-membershipChanged`, `roster-retainedChanged`, else the exception's type |
| `warming-up` | The target host started in the last 2.5 minutes and its restart replay warm-up refuses every verified launch envelope ([fleet-grants.md](fleet-grants.md), "Restart replay"); nothing was started. The sending host retries it automatically with fresh envelopes and the same request id for up to 180 s, so a caller sees it only if the target was still warming up when that budget ran out. Retry with the same request id after the window. A host older than this change reports it as `policy` |
| `busy` | The target held the launch: its session discovery is waiting, it is waiting on another launch's question, or it is preparing a departure; nothing was started; try again in a minute or two |
| `start-failed` | The target's launch service could not start the session (its console runtime is unavailable, its process could not be started, or the session closed before it started); nothing is running |
| `credential` | The target could not issue the worker credential the session needs; nothing was started |
| `workspace` | The workspace is not approved, or no longer matches, at the target, or its isolation or worktree could not be made |
| `workspace-unknown` | An ungranted launch named a workspace that is neither a `launch.workspaces` entry nor the full path of an existing folder at the target |
| `account` | The receiving host is not signed in to the launch's account, or the stated subject is not of this host's account ([#9067](https://github.com/danswett/agent-bridge/issues/9067)) |
| `copilot-account` | The target's Copilot account check refused a Copilot or Agency launch: its `COPILOT_GITHUB_TOKEN` or the Copilot CLI's sign-in was rejected by GitHub (401/403), its account is not the pinned one, or the identity check could not run; nothing was started. The quota read never refuses: no subscription (404), none left or unreadable is logged and the launch goes ahead. The receipt's text names the credential, the machine and GitHub's answer, never the token; the CLI shows it as detail beside the code, and `launch_agent_session` returns it as `detail` (at most 300 characters on one line, dropped if anything in it is shaped like a token; a granted launch carries it on its first answer, and a repeat of the same request is told the code only, as the grant store keeps codes only). The target logs `refused reason=copilot-account cause=<that text>` ([#9088](https://github.com/danswett/agent-bridge/issues/9088)). A host older than this change reports it as `policy`; a CLI older than it rejects it as an invalid receipt |
| `settings` | The receiving host's agent settings are unreadable or invalid, so agent launch is off (with `agents.restrictions` off, only a fatal problem refuses; an unknown key or a missing opt-in does not). A host older than this change reports `account` and `settings` as `policy`; a CLI older than it rejects them as an invalid receipt |
| `unavailable` | The receiving host's fleet configuration could not be read; nothing was started |
| `policy` | Another receiving-host launch safety gate refused |
| `target-not-ready` | Exit 7, not a refusal: the session started and registered, but its window was not seen ready within the target's ready wait (20 s), so whether a question is waiting there is not known; check its window |
| `target-not-registered` | Exit 7, not a refusal: the agent's process started, but no session appeared within the target's registration wait; it may still be starting |
| `starting` | Exit 7, not a refusal (#7799): the target host is still queueing or starting this request id, so it is not launched again. Without `--wait`, an ungranted `fleet launch` keeps following it in 90 s watches, up to 20 minutes, while the target says `starting`; if it is still starting then, it says so on stderr. Send the same request id again to follow it, never a new one, which would start a second session. The MCP `launch_agent_session` says so in its `reason`. A target that has restarted since reads the launch failed (`restarted`), never `starting` |
| `unconfirmed` | Exit 7, not a refusal: any other unconfirmed result, including a remote reply that was lost. `policy` is only ever a refusal |

The target's launch service sets the fixed code on its own refusal, so a receipt carries it in place of the free text: `start-failed` and `credential` as above, `busy` for any busy result, `kill-switch` when `launch.enabled` or `agents.launch.enabled` is off at the start, `workspace` when the isolation or worktree fails or the agent worktree check refuses (an unrecorded refusal stays `audit-unavailable`), and `bad-argument` (exit 2) for a prompt too long to start the agent with on that machine. A host older than these reports them as `policy`, and a CLI older than `busy`, `start-failed` and `credential` rejects one from its own host as an invalid receipt. A repeat of a refused request is told the same code from the request's record, whatever the first refusal's code was.

A host older than the three exit-7 codes reports them as `policy`; one older than `starting` says `unconfirmed` for a request still starting. A CLI older than them rejects one from its own host as an invalid receipt, as it does `diskLow`. A remote sender passes any code it does not know on as `unconfirmed` for an unconfirmed result, and as `policy` for anything else.

`target-offline` is returned only when delivery provably did not happen; if the
envelope may have arrived, the result is exit 7. `kill-switch` and `peer-not-trusted`
never fall back to another route.

## Uncertain outcomes: never auto-retry

Exit 7 (`accepted`, `unconfirmed`, or a lost response on a remote call) means the
launch or stop may have happened. `fleet launch` without `--wait` waits up to 12 minutes
for the host's own answer on every target, this host and `auto` included (not the
pipe's 15-second default), so a slow start or a late refusal is reported as itself. If that answer is still
lost after the launch was sent (the pipe broke, or no answer came within the bound or the `--wait` deadline), the CLI
itself asks once by request id, reconnecting if the pipe closed: the grantless `fleet.launch.watch` or the granted
`launch.watch`, which never launch. It reports the recorded outcome (`started`, a recorded refusal or failure); a
request the host does not keep, or a read that fails too, stays exit 7 with reason `unconfirmed` or `unavailable`.
A lost `--target auto` answer is not resolved this way (the chosen machine came only in that answer) and stays
exit 7 `unavailable`. An ungranted launch without `--wait` that the host answers `unconfirmed`, or whose answer is lost, is
followed the same way for up to 90 seconds (Chief, Dec 15): a late registration, such as a host that has just restarted or a
headless keeper warming up, reports `started` (exit 0), and one still unknown stays exit 7 `unconfirmed`. MCP
`launch_agent_session` does the same, local or pinned to a machine: it holds for the host's answer as long as the CLI does,
then follows an `unconfirmed` result by its request id.
The reservation stays held and consumes hour and
day capacity. Rules:

1. **Never retry automatically** and never retry with a fresh request id: a fresh id
   is a new operation and can start a second session.
2. Resolve with `launches status --request <uuid>` (on the target host for remote);
   a launch is confirmed only when it reports outcome `started` **and** `registered`
   true. Wrappers always pass `--json`.
3. `unknown` (exit 3) never authorizes a relaunch. Only a person or a lead issues a
   new operation with a new id.
4. Resending the **same** id only learns the recorded outcome; it never acts twice.

## Status read

Launch outcomes are read through the existing, read-only `agent-bridge-host launches status --request <guid> --json` and `launches list --json`
([host-launch.md](../host-launch.md), #3533). Unlike the fleet verbs they keep their
own output: without `--json` they print human text, `launches list --json` returns a
JSON **array**, and bad-argument or unavailable exits are stderr only. Wrappers must
pass `--json` and handle the array. Fields `request`, `outcome`, `session`,
`permissions`, `registered`, `time`; exits 0, 3, 5, 6, 7 unchanged. The fleet verbs add
no second status path. That store keeps outcomes 15 minutes; the 30-day grant dedupe
record still returns the recorded outcome for a resend. Stop has no status read in
version 1: resend the same id.

## allowAllLaunch

Owner decision, Nov 21, 2026, 12:47 PT: grants may launch Allow-all sessions.

- The grant document has `allowAllLaunch`, a boolean, **default false**. Absent means
  false. It is part of the person-confirmed digest and shown in the app summary.
- A request may use `permissions: "allowAll"` only if the grant has
  `allowAllLaunch: true` **and** the receiving host's current policy permits Allow-all
  for that origin. Either one false refuses `scope`.
- Policy bounds the grant, never the reverse: a grant cannot reinterpret `ask` limits
  or exceed agent launch ceilings. The owner approved grants launching Allow-all
  (12:47 PT); the Allow-all policy extension is in scope of G5 (brief 266). Before G5
  lands, host policy refuses Allow-all even with the flag set; after G5, the grant
  flag AND receiver policy are both required.
- With the flag false or policy off, omitted permissions resolve to `ask` only if
  `ask` is inside the grant-policy intersection, else `scope`; the result
  reports the `permissions` actually used.

## Remote authority

Owner decision, Nov 21, 2026, 12:50 PT.

- Remote `fleet launch` / `fleet end` with `--target <node id>` use a **new signed
  envelope, `FleetActionEnvelope v1`** (EnvelopeBody v1 cannot carry these fields).
  It carries account, source device, subject instance, receiver audience, action
  (`fleet.launch` or `fleet.end`; stop is included), grant id, generation, request
  id, nonce, short expiry and canonical payload hash. A v1 messaging envelope is
  **never accepted** for fleet actions. G9 (brief 269) implements launch with this
  envelope and G10 (brief 270) adds `fleet.end`.
- The receiver applies **exactly the trust gate agent messaging applies today**:
  same-account relay presence bound to the device key, plus the signed envelope.
  "Pinned own peers" (owner, Nov 21, 12:50 PT) means this existing own-peer trust;
  there is no new pin step (owner, Nov 19, 22:05 PT).
- The **receiver-side grant is the authority.** The receiver runs its own grant gate
  in the order of fleet-grants.md, "Receiver order"; the sender never decides
  caps, scope or stop targets.
- **No separate roster requirement** applies to own-account grant-authorized remote
  launch or stop. This supersedes the earlier prerequisite in fleet-grants.md ("remote
  agent/roster authentication") for these two actions only. Issuing grants remotely
  keeps its person-device and roster gates; lite presence alone still authorizes
  nothing beyond the existing messaging trust above.
- The **account-wide kill switch is kept** and refuses `kill-switch` at the sender
  and again at the receiver.
- Own account only: no cross-account federation, no HA fallback or HA press. An
  unknown or untrusted peer refuses `peer-not-trusted`. Envelope replay is refused; a
  retry carries a new envelope and the same request id.

## Wrapper mapping

Fleet wrappers become thin, policy-only callers of these verbs.

| Fleet wrapper | Becomes |
|---|---|
| `launch-remote.ps1` | `fleet launch --target <node id>` (omit `--target` for local) |
| `end-one.ps1` | `fleet end --session <id>` |
| `end-many.ps1`, `end-sessions.ps1` | One `fleet end` per session, each with its own fresh `--request`; never one request id for many sessions |

Wrapper rules, all mandatory:

- Policy only: the wrapper chooses grant, target and name; the receiver enforces caps, counters and duplicates.
- **Never an HA fallback** on any refusal, offline, unavailable or exit 7.
- **Never synthesize a grant**, forge a subject or reuse a person's grant; a missing
  grant goes to the lead.
- **Never click, replay or fabricate a person confirmation**, including `--confirm`.
  `person-required` is surfaced, not bypassed.
- Never retry exit 7 automatically or with a fresh id; surface the request id.
- Pass the exit code and JSON through unchanged. Multi-session wrappers report each
  result; one refusal neither stops nor retries the others.

### G11 slices

G11 lands the mapping above as two separate, plain PRs (each at most 250 lines, tests first,
sensitive). Neither removes a wrapper or its HA path: removal is G12, after cutover evidence.

| Slice | Wrapper | Waits for |
|---|---|---|
| A | `launch-remote.ps1` local and remote launch call `fleet launch` (`--target` for remote); the wrapper keeps only policy: grant, target, name, explicit permissions | The remote launch op (G9c2) and Quality/SRE Host-transport evidence for the default flip |
| B | `end-one.ps1`, `end-many.ps1`, `end-sessions.ps1` call `fleet end`, one verb and one fresh `--request` per session | Remote stop (G10) |

Each slice's tests prove the wrapper rules: a refusal, offline, unavailable or exit 7 never reaches
HA; no grant is created or reused from a person; `--confirm` is never passed; exit 7 is surfaced with
its request id and never retried; the wrapper's exit code and JSON equal the verb's. Until a slice
lands, its wrapper is unchanged.