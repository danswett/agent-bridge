# Roster role-seat index and successor routing

Status: design only, for [issue 5695](https://github.com/danswett/agent-bridge/issues/5695)
under [the roster epic](https://github.com/danswett/agent-bridge/issues/5040).
This note specifies the S. projection and build-slice tests; it implements no
resolver, wire member, authority, grant, succession or caller cutover.

**Phase 1 seat registry ([issue 5764](https://github.com/danswett/agent-bridge/issues/5764),
Eng ruling A, Dec 12 2026).** `src/AgentBridge.Relay/RoleSeatRegistry.cs` holds, per account,
each seat's `roleId`, `roleClass`, `state` (open/closing/closed, never reopened) and at most
one active binding (holder session and activation, `holderEpoch`, `expiresAt` within
60 seconds). A claim is compare-and-swap on the epoch the caller read: two claimants of one
epoch cannot both win, a stale epoch is refused, and a still-active binding of another holder
is held. Only the holder renews or releases; releasing advances the epoch. Expiry uses the
registry's own high-water clock and drops an expired binding at its epoch the first time it is
seen, so a clock moved backwards cannot revive it; consumers read routing through
`ActiveHolder`, never their own clock. It carries no
succession, drain, permission or grant checks (Phase 2, #6381), is in memory and unwired, and
stays dark until subject custody (#6865) and role-addressed send (#6866) consume it.

## Owning contracts and home

[Roster contract: role seats and subject custody](roster-contract.md#role-seats-and-subject-custody)
owns the routing policy; its [typed inventory](roster-contract.md#typed-field-inventory)
owns types, freshness and disclosure. [Role IDs](role-ids.md#2-published-holder-claim-and-authority)
owns canonical claims; [atomic succession](role-ids.md#3-atomic-succession-and-the-actual-send-fence)
owns adoption, drain, confirmed stop and effect fencing. This note changes none
of those contracts' authority, grant or autonomous-succession gates.
No design approval establishes deployed support or bypasses existing gates.

The generic seat registry, verified projection and resolver belong to the
agent-bridge product engine, not repo-specific PR/CI policy or a Fleet script.
Authority replicas run behind the relay; resolution runs on any authorized
connected host using its verified roster reducer. Durable seats, custody, binding
epochs, revocations and recovery checkpoints live in the protected, scoped
account/project service, never on a designated machine or in a node-map file.
If a host leaves, another authorized host resolves afresh; if a holder leaves,
the seat remains visible but unavailable. Unavailable authority means HOLD.

## Seat fields

S. is a bounded/paged index independent of session rows, keyed by
`(V.scope, S.roleId)`. A role is a class with multiple stable seats; `roleId`
identifies one seat, not exclusive ownership of its class. Names, titles and
short node locators are neither seat IDs nor evidence of binding.

| Field | Required type and invariant |
|---|---|
| `S.roleId` | Canonical lowercase UUIDv4; stable across approved successors, never recycled. |
| `S.roleClass` | Registered bounded `id`; exactly one class per seat. |
| `S.state` | Closed enum `open/closing/closed`; only open seats can route. |
| `S.roleBinding.roleId` | Same UUIDv4 as `S.roleId` and the bound session's `roleId`. |
| `S.roleBinding.holderSessionId`, `.activationId` | Execution UUID pair; both required for active/quiescing, neither for noHolder. Revoked historical pairs never route. |
| `S.roleBinding.holderEpoch` | Nonnegative signed 32-bit integer, advanced only by canonical committed authority; no wrap/reset/reuse. |
| `S.roleBinding.state` | Closed enum `active/quiescing/revoked/noHolder`; only active can route. |
| `S.roleBinding.expiresAt` | Validated UTC RFC3339 time; elapsed expiry invalidates routing immediately. |
| `S.roleBinding.proofRef` | Bounded opaque evidence ID, not a path, credential, grant or consumer fetch instruction. |
| `S.roleBinding.verified` | Boolean derived by the authenticated verifier, never trusted because a host supplied true. |
| `S.load.assignedSubjects` | Nonnegative signed 32-bit count of distinct currently assigned class-qualified custody keys. |
| `S.load.queuedMessages` | Nonnegative signed 32-bit current-holder queue count, bound to this execution and view. |

All objects are closed; absent, malformed, unsupported or conflicting members
are unknown, not defaults. `S.roleBinding` is exactly the session `roleBinding`
shape, not the canonical signed claim's wire encoding. Projection verification
consumes that claim and committed adoption/continuation evidence; it does not
create a second assignment ledger or let `proofRef` replace verification.

S. uses the common `V.scope/generation/revision/complete/page` envelope and
per-field `observations`. Seat metadata/binding uses freshness V: reconfirm the
backing revision within 60 seconds and on scope/activation changes. Claim expiry
is at most 60 seconds; renew only with fresh possession/liveness and unchanged
assignment. Reads and heartbeats never extend expiry or observation time.
Load uses E: committed changes publish within 2 seconds, re-observe within
20 seconds, invalidate after 60 seconds or disconnect/gap.

Seat/binding disclosure requires C (same-account sharing consent and explicit
content inclusion); load additionally preserves P for custody counts and D for
delivery counts. Missing scope yields unknown/HOLD, never zero or a count that
declassifies hidden records. Publish no paths, raw account identities, prompts,
message text, credentials or signing material.

## Binding, epoch and expiry checks

Validate one immutable authorized view, with exact-key coverage, in this order:

1. Require supported schema, known field observations, matching scope and complete
   coverage for the requested seat. Pin stream generation/revision and credential,
   trust and disclosure fences; a gap or change invalidates the result.
2. Verify canonical claim signatures, pinned authority delegation, claim
   account/roster generation, active enrolled host add and possession proof,
   and committed assignment/continuation under the owning authority contract.
   Stream generation, signed-roster trust generation and holder epoch are distinct;
   never compare them as one counter or take a key from the claim itself.
3. Check durable accepted epoch/assignment/revocation state for this seat.
   Reject rollback/replay; valid older signed epochs are history, not current
   contenders. Two conflicting current claims HOLD this seat, with no arrival,
   newest-time, name, machine or lexical-holder tie-break.
4. Require `S.state:open`, binding `state:active`, verified proof and unexpired
   binding/observations using the authority contract's durable clock high-water
   rules. Missing/excessive clock-skew evidence cannot prove validity.
5. Join the exact bound session and activation, enrolled machine/host and current
   session `roleId/roleBinding`. They must agree with the seat at the binding
   revision. Require fresh verified live/online, non-stale execution facts;
   absent/errored/unknown health cannot qualify default delivery.
6. Return only that verified execution and its fenced scope/seat/epoch/proof
   binding. The result is a point-in-time selection, not permission to send,
   end, launch, answer a prompt, or reuse the holder's grants.

The command path must negotiate validated fenced-role-send support; never add
ignored fields to legacy `agent.send` or downgrade to an ordinary session send.
At admission and immediately before injection, recheck scope, custody revision
when applicable, epoch, revocation, activation and ordinary authorization.
A changed binding returns stale/unknown and requires fresh explicit resolution;
never silently retarget or resend. An uncertain outcome retains its original
request and binding, not a second attempt to the successor.

## Successors and per-seat HOLD

An approved successor keeps the seat ID, class and existing subject custody,
but receives a new execution binding and strictly higher holder epoch.
No predecessor grants, command permissions or approvals transfer; authorize
each effect against the successor's own execution and current rights.
Canonical succession closes old-epoch admission, cancels unissued sends, drains
issued reservations to durable authenticated terminal outcomes, confirms the old
holder STOPPED, and only then commits the successor by compare-and-swap.
Expiry, disconnect, silence, quiescing or a timeout cannot prove STOPPED.
Publish binding, membership, custody and load invalidation coherently; old-holder
queue facts cannot become the successor's load. Persist fences across restart.
Historical stop intents and receipts retain their original activation.

| Condition | Required result |
|---|---|
| Duplicate/conflicting current claims or seat/session disagreement | HOLD that seat; no candidate address or guessed winner. |
| Quiescing, revoked, noHolder, closing/closed or elapsed binding expiry | Direct/assigned route unavailable; never cached predecessor or another seat. |
| Missing/gated/partial/stale observation, unknown liveness or incomplete exact-key proof | HOLD, not notFound, empty class or permission to repair with side reads. |
| Scope/generation/revocation change, stream gap or unavailable authority | Invalidate affected projections/cursors; HOLD until verified resync. |
| Confirmed ended/offline holder | Direct/assigned route unavailable; retained seat/custody does not disappear. |
| Unknown stop or delivery outcome | HOLD succession/affected send; never timeout takeover or blind retry. |

HOLD is per seat, not per class: a valid exact-seat route is not vetoed by an
unrelated incomplete machine or conflicting seat. Multiple valid seats in one
class are normal. A complete authorized exact-key no-match is required for
absence; removal of a session or tombstone never proves a seat was released.

Class/subject addressing first resolves the exact typed C. custody key, then
that seat. Assigned custody pointing to an unavailable seat HOLDS, never
falls through. Only proven no-match/authorized released custody, or a request
without a subject, permits fallback: select the eligible open active live seat
with smallest `(assignedSubjects, queuedMessages, roleId)` tuple.
Require complete class membership, every candidate's known eligibility and all
eligible loads at one revision. Unknowns HOLD the class selection; known
ineligible seats may be excluded under the roster contract's negative proofs.
Known offline requires fresh E relay presence; known ended requires a verified,
unexpired T tombstone for that activation. Offline-forced stale may support
exclusion, never a live route. Expired custody without authorized release is
unknown, not no-match; retain release/revocation revisions through snapshot and
replay horizons. Direct seat routing needs no unrelated custody/load reads.

## Required build-slice tests

Tests precede implementation, use fake authority/roster/transport and a fake
clock, and never launch sessions, contact a relay or change real settings.

| Fixture/change | Failing-first assertion |
|---|---|
| Two open seats of one class | Both independently resolve; duplicate holders of one seat HOLD only that seat. |
| Unknown enum, malformed UUID/count/time, extra/missing member | Explicit unknown/refusal; no default binding, zero load or address. |
| Host-only/unverified proof, wrong account/generation/key/host | No usable route; caller-supplied verified true cannot qualify. |
| Seat/session role, execution, activation or binding mismatch | HOLD; matching display name or short locator cannot repair it. |
| Expiry boundary, clock rollback, stale observation, heartbeat/replay | No expiry extension, rollback resurrection or stale success. |
| Higher committed epoch and conflicting same-epoch claims | Lower history never wins; current conflict never gets a time-based winner. |
| Scope/revocation/generation change, missing page, gap, restart | Invalidate/resync or HOLD; no mixed snapshots or cached-holder resurrection. |
| Quiescing successor with uncertain drain/stop | Cannot activate; timeout/offline/expired claim never counts as confirmed stop. |
| Successful canonical CAS, delayed old send/stop/receipt | Custody stays on seat; new execution/epoch wins; old effect cannot reach successor; predecessor grants/permissions/approvals do not transfer. |
| Binding/custody changes after lookup but before injection | Fenced refusal, no silent retarget/downgrade; uncertain request sends at most once. |
| Assigned, released, expired and absent custody; load ties | Custody-first; only proved no-match falls back; exact tuple order and release/count parity. |
| Known-ineligible versus unknown candidate; denied P/D scope | Only proven negatives exclude; unknown eligibility/load HOLDS selection. |
| Unrelated incomplete machine/seat and holder-node loss | Proven direct target still resolves; lost seat remains visible/unavailable. |

Implementation remains separately commissioned: canonical adoption verification
and coherent S./C. producers precede indexed routing and send-fence integration.
Use the roster contract's ordered cuts and existing frame/page limits; paginate,
never truncate. This note claims no latency result, runtime parity or activation.
