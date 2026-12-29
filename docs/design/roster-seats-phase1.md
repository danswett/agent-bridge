# Phase 1 role seats: kill linearization and storage, wire, visibility (OPEN 3, OPEN 6)

Status: **PROPOSED**, docs only, for Eng's ruling by exact head. Part of
[issue 5764](https://github.com/danswett/agent-bridge/issues/5764) and
[issue 6865](https://github.com/danswett/agent-bridge/issues/6865).

Scope: the Phase 1 minimal seat registry (Eng ruling A, Dec 12 2026; provisional until the
owner confirms) and its custody store, not
[S9 as specced](fleet-launch-role-permission.md#s9---per-seat-successor-cas-and-fencing-350-whole),
which stays Phase 2 ([issue 6381](https://github.com/danswett/agent-bridge/issues/6381)).
It answers [OPEN 3 and OPEN 6](fleet-launch-role-permission.md#implementation-boundaries-and-open-rulings)
only for that registry. Builds on PR 6994 (`RoleSeatRegistry`) and PR 6996
(`SubjectCustodyRegistry`), whose in-memory forms stay the test implementation. No grants,
permission checks, succession, drain or new keys.

## Storage (OPEN 6)

**Azure Table, one partition per account**, following `TableSessionLogStore`
(`src/AgentBridge.Relay/TableSessionLogStore.cs`): an HMAC-derived partition key, point reads that
return the store's response time, and entity-group transactions (at most 100 actions, all in one
partition). Rows:

| RowKey | Holds |
|---|---|
| `F` | The account **fence**: `generation` (n64, only rises), `killed` (bool) and `killEpochs` (per host device, the highest kill epoch applied from that host; each only rises). |
| `S~<roleId>` | One seat: `roleClass`, `state`, `holderEpoch`, and the binding (`holderSessionId`, `activationId`, `hostDevice`, `expiresAt`) or none, and a pending binding (`pendingSessionId`, `pendingActivationId`, `pendingEpoch`, `pendingExpiresAt`, `pendingHostDevice`, `pendingQuiesced`, `pendingEnded`: its host confirmed that binding ended) or none ([Succession](#succession)). |
| `C~<roleClass>~<subject key>` | One custody record: `subject`, `roleId`, `state`, `revision`, `expiresAt`. |

**Every mutation is one transaction that also rewrites `F` with `If-Match` on the `F` ETag read
at the start**, plus `If-Match` on each row it reads. All seat and custody changes in an account
are therefore totally ordered through `F`, across relay replicas, with no in-process lock.
A transaction that loses the race re-reads and re-decides once, then reports `busy`.

**Order inside every mutation:** capture `F` (and its ETag), then verify the caller's admission
against the current device roster, then decide and commit against the captured ETag. After a
conflict, both the admission check and the decision repeat. A preliminary pending/removed-device
gate still runs before any registry read.

**Time.** Lease checks use the store's response time from the same read (the Table `Date`
header, as `ISessionLogTable.GetAsync` returns it), never a replica clock. With no store time the
answer is unknown (HOLD), not a guess. A replica never writes an `expiresAt` earlier than the
`expiresAt` it read.

**Expiry is durable.** A replica that reads a binding past its `expiresAt` (by store time) first
commits that seat's epoch + 1 with no holder, keeping the lapsed binding as pending
([Succession](#succession)) (and an expired custody record's first observation commits `F`),
and only then reports no holder. So no other replica can renew it afterwards, whatever its clock,
and expiry advances the epoch like every other holder-removing transition.

**Bounds.** At most 64 seats and 1024 custody records per account, and the kill transaction
below fits one 100-action group (64 seats + `F`). Over a bound the request is refused
(`too-many`); nothing is evicted. Records are never deleted, so a released custody or closed seat
can never be resurrected.

## Succession

Owner, Dec 13 2026 19:27, with Eng's rules the same evening: a lapsed lease is not proof the holder stopped. A binding
that expires, or that a person quiesces (`seat-quiesce`), becomes **pending**: its epoch advances, so the old holder's
renewals, releases and custody changes are `stale`; it routes to no one and is admitted nothing; readers see its binding
`quiescing` (holder session, activation and epoch, never the host). Until the stop is proven, another holder's claim is
`held`. After a mere lapse the same execution (session and activation), from the host that claimed it, may claim the
seat again; after a quiesce it may not.

The stop proof is the host that claimed the binding confirming that exact binding ended (`seat-end` with its holder
session, activation and epoch, accepted from that admitted host though the ended session is no longer published; a
`seat-release` proves nothing), or a person vacating it (`seat-vacate` naming the quiescing session, activation and
epoch they saw: a holder that will never report, because its host is gone or it was started by hand). Removing the host
from the device roster stands as the stop proof for its held and pending bindings (they go pending, so still wait for
the lease: Eng ruling); the account kill vacates held seats as before. Nothing is inferred from silence or a timeout.
Once a confirmed end (or vacate) stands **and** the binding's lease has expired by store time, a successor (a new
activation of the same session included) claims at a strictly higher epoch, and the seat keeps its custody, which the
successor may renew as the seat's current holder; until then even the ended holder cannot take it back. No grants,
permissions or approvals transfer. A vacated binding still reads `quiescing` until then.

The host's seat client retakes a merely lapsed binding once (never after the session's end was asked for). The session's
end sends `seat-end` for the binding the relay holds for that session, at the relay's epoch, and resends until confirmed.
Its reads and its `seat-end` go on one relay connection for one account; if the connection is replaced in between, or while
the `seat-end` reply comes back, the end stays unconfirmed and is resent.

## Kill linearization (OPEN 3)

**Rule.** Every transition that removes a holder (release, end, host revocation, kill, expiry)
advances that seat's `holderEpoch` in a transaction ordered by `F`. After it commits, any
request carrying the old epoch is `stale` for good, and any request that read `F` before it
loses its `If-Match` and must re-decide against the new state.

| Event | Transaction | Guarantee |
|---|---|---|
| Holder releases | Seat: epoch + 1, no holder | Ordered by `F`; later old-epoch requests are `stale`. |
| Holder's session ends | The host sends `seat-end` with the exact holder session, activation and epoch; seat: epoch + 1, no holder | Only an exact match commits; an old report never ends a newer holder. |
| Host revoked (relay roster revocation, `RelayHub.cs` revocation path) | After the roster revocation is persisted: `generation` + 1, and every seat bound to that host device: epoch + 1, no holder, its binding pending and settled (claimable once its lease expires) | A claim that captured `F` before this transaction fails its `If-Match`; one that captures `F` after it sees the persisted revocation in its admission check and is refused. Either way the revoked host cannot claim. |
| Account kill (`seat-kill` with kill epoch `k` from host device `h`) | Only if `k` > `killEpochs[h]`: `generation` + 1, `killed = true`, `killEpochs[h] = k`, every held seat: epoch + 1, no holder | One transaction, committed before the kill is acknowledged. A claim racing it, **including on an empty seat**, fails on `F`; while `killed`, every claim and renew is refused (`killed`). Clearing `killed` is a person action (`seat-unkill`), which keeps `killEpochs`, so a delayed or retried `seat-kill` of an epoch already recorded for that host is a no-op and cannot undo the unkill (a kill not yet recorded still applies; see below). |
| Lease lapses | Durable expiry, as above: epoch + 1, the binding kept as pending | First observation commits the epoch advance; the seat waits for the stop proof ([Succession](#succession)). |
| Person quiesces (`seat-quiesce`) | Seat: epoch + 1, the active binding kept as pending, quiesced | Routing and admission close at once; the quiesced holder cannot take the seat back. |

The fleet kill switch is host-side today (`src/AgentBridge.Host/Lite/LiteKill.cs`, whose kill epochs
already make equal or older kills no-ops on that host): the host that issues a kill (`agents lite
kill` there) also sends `seat-kill` with that kill's epoch, and the relay commits the row above. A
host that only receives the kill from a peer (`RaiseEpoch`; received kills are not forwarded) does
not send it, so a kill is keyed to the one host that issued it. **Kill epochs are only
ordered per host.** LiteKill allocates a new kill as the larger of that host's clock (Unix seconds)
and its last epoch + 1, never above other hosts' epochs, so epochs from two hosts are not
comparable: with one account-wide watermark, a host whose clock is behind could send a genuinely
new kill after an unkill and have it taken for an old retry. The relay therefore keeps the last
applied epoch per host device (`killEpochs`, one entry per host that has ever sent a kill, kept
when a host is revoked so a re-approved host's old retries stay no-ops) and compares each `seat-kill` only with its own host's entry. A
retried or delayed `seat-kill` of an epoch the relay already recorded for that host is equal or
older and a no-op; a new kill from any host is newer than that host's entry and applies, whatever
other hosts' clocks say. A lost `seat-kill` is retried by the host that issued it until
acknowledged. A kill issued before an unkill but not yet recorded when the unkill commits (delayed
in flight) still applies when it arrives: the account ends up killed again, the safe direction for
a kill switch, and a person unkills again.

*Implementation note:* `TableRoleSeatStore.KillAsync` on main still compares with one account-wide
`killEpoch`. No host sends `seat-kill` yet; the store moves to the per-host rule (the relay passes
the sending host's device id) before any host does.

**Sends.** A role-addressed send (issue 6866) is admitted on the relay, and **a send is already
started once its admission commits**. End and kill do not recall it; stopping sessions stays with
the existing end and kill paths and their gates. Two options for Eng:

- **S1 (recommended): admission is a transaction.** The relay captures `F` and the seat, checks
  that the resolved binding is still active by store time, and commits an admission (rewriting
  `F` with `If-Match`) before enqueueing. Admission is then strictly ordered with end, kill and
  revocation: no send is admitted to a holder after its removal commits. Cost: one
  account-serialized write per role-addressed send.
- **S2: admission is a read.** It is cheaper, but a send whose read preceded an end may still
  enqueue after the end commits. That window is **not bounded** (a paused relay handler can
  enqueue arbitrarily late), so S2 gives no ordering guarantee between ends and sends.

**Custody is bound to the holder.** `custody-assign`, `custody-renew` and `custody-release`
carry the seat's exact `(roleId, holderEpoch, holderSessionId, activationId)`, and the
transaction includes the seat row with `If-Match`. A delayed request from an old holder fails:
its epoch is stale or its seat row has changed, even when the successor runs on the same host.
Custody itself stays with the seat across holders. It expires on its own 60-second lease unless
the current holder renews it, and expired custody reads unknown, never unowned.

## Wire (OPEN 6, additive)

New relay messages: older relays refuse them as unknown. A relay advertises `roleSeatsV1` and
answers the seat messages only when it has a seat store (`Relay:RoleSeats:Enabled`); otherwise
they stay dark. **Every message requires an admitted device** of the account, as the registry
already does (`RelayHub.cs` admission). Pending and removed devices are refused before any read.
Every message carries `t` (its name) and a positive integer `id`, echoed in the reply, plus only
the fields listed below, each once. Both sets are as built in `RoleSeatIngress.cs`. The custody messages
are answered where the relay also advertises `subjectCustodyV1` (same seat store); a relay with only
`roleSeatsV1` refuses them as unknown. A `subject` is `{kind: pr|issue, provider, repository, number}`
or `{kind: lane, namespace, key}`, exactly those members.

| Message | Admitted device kind | Fields |
|---|---|---|
| `seat-read` | Any admitted device | at most one of `roleId` or `roleClass` |
| `custody-read` | Any admitted device | `roleClass` and `subject` |
| `custody-list` | Any admitted device | optional `roleClass` (the roster projection, issue 6865) |
| `seat-claim`, `seat-renew`, `seat-release`, `seat-end` | Host, for a session it publishes; renew, release and end only from the host that claimed | `roleId`, `epoch`, `holderSessionId`, `activationId` |
| `custody-assign`, `custody-renew`, `custody-release` | Host, for a session it publishes that holds the seat now; only from the host that claimed it | `roleClass`, `subject`, and the seat's `roleId`, `epoch`, `holderSessionId`, `activationId`, plus `revision` |
| `seat-kill` | Host | `killEpoch` |
| `seat-open` | Person device (`PersonKinds`) or host (owner, Dec 12: hosts open catalog seats at launch) | `roleId`, `roleClass` |
| `seat-close` | Person device | `roleId`, `final` (boolean) |
| `seat-unkill` | Person device | none |
| `seat-quiesce` | Person device | `roleId` ([Succession](#succession)) |
| `seat-vacate` | Person device | `roleId`, and the quiescing binding's `epoch`, `holderSessionId`, `activationId` ([Succession](#succession)) |

Device kind is the connection's; where the account's signed device roster is enforced, it must
also match the device's signed kind. A `seat-result` carries `error`: null on success, or a code
(`stale`, `held`, `closed`, `conflict`, `no-holder`, `killed`, `busy`, `too-many`, `bad-request`,
`not-allowed`, `needs-device-approval`, `unknown`, `unavailable`), and the affected `seat` (or
`seats` for a read) when the store returns one; kill, unkill and early refusals carry none.
A `custody-result` carries `error` (`stale`, `held`, `seat`, `killed`, `too-many`, `bad-request`,
`not-allowed`, `needs-device-approval`, `busy`, `unknown`, `unavailable`), a read's `outcome`
(`assigned`, `noMatch` or `unknown`) and the `custody` record when there is one. A list carries `records`:
every custody record of the account (or of that class) at one store read, released ones included, in class then subject
order. A key absent from a complete list is a proven no-match at that read; an `assigned` record past `expiresAt` is unknown.
A list too big for one frame (`Wire.MaxFrame`) is refused whole as `too-many`, never cut short; narrow it by `roleClass`.
Phase 1 adds no permission checks beyond account admission and device kind.

## Visibility (OPEN 6)

A reader sees only seat state:
- seats: `roleId`, `roleClass`, `state`, `holderEpoch`, binding `state` (`active`/`noHolder`),
  `holderSessionId`, `activationId` and `expiresAt`, and `load.assignedSubjects` ([S.load](roster-seat-index.md#seat-fields):
  the seat's distinct assigned, unexpired custody keys, read in the same view; `load` is null when unknown, as when an
  assigned record has expired without a release or a custody row cannot be read, never zero; `queuedMessages` is not counted
  yet);
- custody: `roleClass`, `subject`, `roleId`, `state`, `revision` and `expiresAt`.

Never shown: `hostDevice`, host keys or tokens, connection or device credentials, process IDs,
paths, titles, prompts, message text or proofs. The holder's session and activation IDs are
routing identifiers the roster already publishes for live sessions, not secrets. Reads are
same-account only: another account's seats are never listed, counted or confirmed to exist.

## Build after the ruling

1. The Table adapter and transactions for both registries, with replica-race and expiry tests.
2. Relay messages and `roleSeatsV1` (dark): admission, `seat-end`, revocation, `seat-kill` and
   `seat-unkill`, each red-first.
3. The roster projection (issue 6865) and role-addressed send with relay admission (issue 6866).
