# Roster launch-request index

Status: design only for [issue 5698][issue], part of [the roster epic][epic].
This note specializes the launch-recovery row in [roster-contract.md][contract].
It ships no index, command, grant, permission, activation or rollout change.
The `Q.` paths below are proposed roster fields, not today's launch-status API.

## Home and authority

The product engine in agent-bridge owns generic launch state and its roster
projection; repo-side workflow policy does not own another launch ledger.
Hosts publish committed launch-journal facts in the background. The authenticated
relay/account service retains scoped projections, and eligible reducers maintain
read-only indices. A consumer reads the roster, not HA, files, consoles, provider
connections or per-machine launch-status channels to fill a missing fact.

Durable authority lives behind the relay, account/project-scoped and fenced, as
required by [the roster contract][contract]. Host journals remain their producers,
not a second consumer-facing authority. On node loss, retain the committed
request outcome within its result horizon, mark host-dependent observations
unknown/offline, and let another eligible reducer resume from durable revisions.
Unavailable authority, a stream gap or an unverified restart means HOLD.
Neither node loss nor a reducer replacement creates a new launch request.

Roster facts never authorize launch, stop, urgent delivery, answers or trust.
Existing caller/target launch-status authorization, revocation, kill switches,
grants, audit, reservations and atomic command-effect fences remain mandatory.

## Request identity before session identity

The primary index key is exactly
`(V.scope, Q.callerScopeKey, Q.machine, Q.requestId)`.
Maintain it at committed update time, independently of live-session indices.
A request with no session must still be discoverable by this key; a fleet/session
scan, a display name, a short node ID or a workspace title is not recovery.
An incomplete unrelated machine cannot veto a fully proven exact-key result.

`callerScopeKey` is an opaque authenticated scope discriminator, not a supplied
principal string. Equal request UUIDs from different caller scopes or machines
are different keys. Never drop a key component to find a convenient match.
Canonicalize validated request UUIDs; malformed identity is not a lookup miss.

When a committed journal proves a source-request alias, maintain an alias index
over the same scope, caller scope and machine with `sourceRequestId` as the UUID.
Each canonical row keeps the journal's `Request` as `Q.requestId`, including an
alias row; `SourceRequest` becomes `Q.sourceRequestId`. Never swap those fields.
Primary and source-alias lookups use explicitly separate namespaces, not an
implicit fallback. A primary lookup resolves only the exact `Q.requestId`.
The alias namespace returns its bounded canonical-request associations.
An alias-only lookup resolves one canonical row only with unique complete proof;
multiple associations require the caller's exact primary key, otherwise HOLD.
Several verified caller aliases can describe one launch effect, not new launches.
The source's primary row can coexist with alias rows without a key collision:
they occupy different namespaces. Each association must have journal proof of
the shared effect and a coherently reconciled outcome revision before use.
Publish only verified same-scope aliases; caller input alone cannot assert one.
A missing, conflicting or ambiguous alias is unknown. Never follow an alias
across scopes or machines, pick a last writer, or merge colliding requests.
Canonical and alias coverage must be coherent in the same view revision.

Until a verified execution is bound, no session-row fence is required to read
the request. After binding, actions against that execution additionally use
the contract's `(scope, machine, sessionId, activationId)` and freshness fences.
Request identity does not substitute for execution identity or command admission.

## Exact fields

Use the contract's validated types: `id` is opaque printable ASCII, at most
128 characters, never a path; `uuid` is a canonical lowercase UUID; `time` is
validated UTC RFC3339. Device IDs retain their existing validation.
Unknown is explicit field-observation quality, never a default null or false.
Closed enums below include their stated `unknown` value.

| Path | Type and meaning |
|---|---|
| `Q.callerScopeKey` | Opaque `id` derived from the authenticated caller scope; never a raw principal, account identity or credential. |
| `Q.requestId` | `uuid` identifying the canonical committed request within the exact primary key. |
| `Q.sourceRequestId` | Nullable `uuid` for a journal-verified source alias; null means a known absence of an alias only when its observation is known. |
| `Q.machine` | Exact target device ID, not its name or current connectivity. |
| `Q.outcome` | `starting/started/unconfirmed/failed/refused/busy/unknown`, from committed launch outcome evidence. |
| `Q.sessionId` | Nullable full `uuid`; never fabricate one before binding or expand a short node ID into one. |
| `Q.activationId` | Nullable host-generated `uuid` for that exact process-bound execution; never derive it from request ID, workspace or timestamp. |
| `Q.permissions` | `ask/allowAll/unknown`, describing recorded launch permissions, not granting the reader those permissions. |
| `Q.registered` | `bool` or unknown from the registration observer; true requires proof of the exact session/activation binding, not `started` alone. |
| `Q.changedAt` | Durable outcome time; changes only with a committed outcome update, not a read, heartbeat, registration sample or republish. |
| `Q.expiresAt` | Result-horizon expiry, 15 minutes after the durable outcome time; unchanged evidence never extends it. |

The committed host launch journal produces the identity, alias, outcome,
permissions and retention facts. The host registration observer separately
produces registration/execution evidence. The authenticated projection validates
scope and binding; it cannot elevate host attribution into person authority.

An unbound `starting` or `unconfirmed` request can have null execution IDs.
Partial binding stays unknown; `registered:true` requires both execution IDs.
A historical `started` outcome does not prove the execution is still live.
Known `registered:false` means no verified registration at that observation,
not that no process started, stopped or remains elsewhere.
Restart alone cannot turn an interrupted launch into `failed` or registered.
A new process, even for the same session UUID, has a new activation unless the
contract's durable same-process proof preserves the existing activation.

## Exact-key coverage and freshness

Each answer carries `V.scope`, `V.generation`, `V.revision`, `V.complete` and
revision-bound manifest/page coverage for the requested primary or alias key.
`V.complete:true` covers that requested key, not all machines or every session.
Positive uniqueness, a negative result and ambiguity must be proven against
that key's complete coverage; a returned row by itself is not uniqueness proof.
Never interpret a missing page, gated field or unsupported index as absence.

Every required `Q.` field has an `observations` entry with its exact path,
`observedAt`, producer `revision`, `source`, `quality` and `expiresAt`.
Use the contract's E profile: observe committed events, publish within the
existing two-second coalescing interval, re-observe at least every 20 seconds,
and invalidate after 60 seconds or disconnect/gap. These are target requirements,
not claims about today's hosts. Fresh observations cannot renew an old outcome.
Field-observation expiry and `Q.expiresAt` are separate fences; both apply.

Build primary/alias indices while applying contiguous stream revisions, not on
demand from disk or a provider. Subscribe before baseline, retain immutable
scoped snapshots, and resync in the background after gaps. Account change,
revocation, generation change or invalid coverage invalidates the affected view
and cursors immediately. Never combine old/new pages or alias/outcome revisions
into fake completeness. An expired or partial answer visibly says unknown/HOLD.
Respect existing signed-record, frame and reply budgets with bounded paging;
neither truncation nor a full local ledger is complete exact-key coverage.

Disclosure requires contract privacy C plus existing caller/target launch-status
authorization. New sharing defaults OFF; include gates alone do not conceal
metadata from the relay. Do not publish raw principals, secrets, credentials,
paths, prompts, tool arguments, transcript text or launch payloads.
A denied/gated read must not disclose another caller's request or its existence.

## Recovery decisions: no implicit relaunch

| Observed result | Consumer decision |
|---|---|
| Complete, fresh exact-key `starting` | The request is in progress; retain its identity and wait for committed evidence. Do not launch again. |
| `started` with verified registration and execution binding | Report the bound execution; re-fence it before any authorized action. Recovery does not issue a launch. |
| `started` with false/unknown registration or partial binding | Historical outcome is not current readiness; HOLD and report the missing proof, without relaunch. |
| `unconfirmed`, `busy` or `unknown` | Preserve uncertainty and request identity; HOLD. None is proof that no effect occurred. |
| Fresh committed `failed` or `refused` | Report that result, not success. The status read itself grants no retry, replacement request or alternate launch route. |
| Complete exact-key coverage with no retained row | Proves only that the projection has no retained result at that revision, not that the request never ran. HOLD; no relaunch. |
| Expired result or observation | No current recovery proof, even if a session disappeared; HOLD. Do not refresh the time or generate a replacement request. |
| Gated/unsupported/partial/stale view, gap, collision or alias conflict | Unknown, not absence or zero; HOLD and report the exact gap. Do not scan side sources or select a convenient candidate. |

Status retention is not command deduplication retention. Expiring or removing
a result does not release a launch reservation, erase an effect fence, prove
process absence or renew a grant. Reuse of an expired request ID or creation of
a different ID to bypass uncertainty is not a recovery operation.
Any separately authorized retry must still satisfy the existing command,
deduplication and uncertainty rules; this note adds no retry permission.

## Implementation (Eng grant, Dec 13 2026)

Cuts, dark behind `launchIndexV1`: L1a store, L1b relay messages, L2 host publisher, L3 reader. Phase 1 indexes
host-originated remote launches only (others are out; a miss is HOLD). The launch travels host to host end to end, so
the caller's host opens the row and the relay derives `Q.callerScopeKey` (HMAC of the account, the socket's device and
the host's agent principal, never returned). The target updates only its own machine's row, naming the caller device and
signed principal; any mismatch answers exactly as no row, so a target never creates or chooses a scope.

L1a (`TableRoleSeatStore.LaunchIndex.cs`): `L~` and alias `A~` rows on the seat table under the account fence `F`. Opens
are idempotent and never overwrite (expired rows included), capped per opener device and per account; long-expired rows
and their aliases are pruned by later writes. Updates need the current revision; terminal outcomes and a row's alias
never change. `changedAt` is the journal's outcome time, kept within (the row's last outcome time, store time];
`Q.expiresAt` is `changedAt` + 15 minutes, an expiry once seen is committed, and kill and admission fence every write.

L1b (`LaunchIndexIngress.cs`, `Relay:RoleSeats:LaunchIndex`): `launch-index-open {machine, requestId, principal?}` from
the caller host for another machine; `launch-index-put {machine, callerDevice, principal?, requestId, revision, outcome,
changedAt?, sessionId?, activationId?, permissions?, registered?, sourceRequestId?}` from the target for its own
machine; `launch-index-get {machine, requestId | sourceRequestId, principal?}` for the sender's own scope, answering
`answer`, `view {generation, revision, complete, at}` and per-`Q.` path observations (60-second life).

L2 (`LaunchIndexPublisher`) and L3 (`launch.index`, [local-pipe.md](../protocol/local-pipe.md)): the caller opens the
row before the envelope goes (best effort, 2 s, kill rechecked); the target puts each remote launch from its journal,
with its outcome time, on change and every 20 s; a row opened but refused stays `starting` until it expires (HOLD).
`Q.registered` is true only with the activation the fleet publisher bound (under `rosterDurableErrorV1`) to a process
started no later than the launch reported started. The caller's read gets the recovery decision by its exact key, judged
on relay store time; only a fresh, registered, bound `started` row is `started`, every gap is `hold`, and there is no
relaunch path.

## Acceptance cases (bounded fakes, not live hosts or load tests)

- Recover an unbound request by its full key with no session row; an incomplete unrelated machine does not block a
  complete answer.
- Equal UUIDs in different caller scopes/machines do not collide or leak; verified aliases resolve one outcome, and
  conflicting aliases HOLD.
- Missing/gated pages, mixed revisions, expired observations, stream gaps and unsupported peers never yield complete
  absence or an authorized relaunch.
- `started` alone and a short node ID cannot establish registration; a changed activation or host restart cannot reuse
  an old execution binding.
- At the 15-minute boundary the result expires; reads, heartbeats and registration samples do not extend it, and expiry
  never admits a second launch.
- Node loss/reducer recovery preserves committed uncertainty and identity; journal/projection failure never becomes
  proof that no launch happened.

[issue]: https://github.com/danswett/agent-bridge/issues/5698
[epic]: https://github.com/danswett/agent-bridge/issues/5040
[contract]: roster-contract.md
