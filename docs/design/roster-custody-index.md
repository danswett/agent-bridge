# Roster subject-custody index

Status: design note for [issue 5696][slice], under [the roster epic][epic].
No index, wire field, router, grant, deployment or consumer cutover ships here.
This note details the existing [field and consumer contract][contract], especially
its **Role seats and subject custody** section; it does not replace that inventory.
Its types, observations, freshness profiles and disclosure gates remain canonical.
The [consumer boundary][boundary] forbids side reads to fill missing roster facts.

## Home and authority

Subject custody and seat resolution are generic product-engine mechanisms in
agent-bridge, not repo-side PR/CI interpretation or a Fleet script.
Background producers project committed custody, seat bindings and delivery
summaries into the authenticated account/project roster. Consumers read only that
projection; GitHub/ADO adapters may publish evidence but do not resolve holders.

Durable custody, seats, bindings and checkpoints live in the protected
account/project service behind the relay, never on a designated machine.
A verified reducer may run on any eligible node under existing fenced claims.
On node loss, retain seats and custody, mark the affected holder offline/unknown
from roster evidence, and let another eligible reducer resume committed revisions.
Unavailable authority means HOLD, not an empty index or reassignment.
The [engine boundary][homes] owns this placement; this note adds no authority.

## Exact keys and fields

`C.` is a custody projection, independent of live session rows. `S.` is a seat
projection. A class has several stable seats; `roleId` identifies one seat,
not the class or a process. A vacant seat does not erase its subjects.

| Custody member | Required meaning |
|---|---|
| `C.roleClass` | Registered opaque class key, matching the seat's `S.roleClass`. |
| `C.subject` | Exact typed subject: `{kind:pr/issue,provider:github/ado/other,repository:id,number:n32>0}`, or `{kind:lane,namespace:id,key:id}`. |
| `C.roleId` | Canonical v4 UUID of the owning seat; a released record retains its former seat ID. |
| `C.state` | Exactly `assigned` or `released`, from committed authorized custody. |
| `C.revision` | Nonnegative signed 64-bit committed custody revision, not a heartbeat or fetch counter. |
| `C.expiresAt` | Validated UTC RFC3339 expiry; elapsed expiry without confirmed release is unknown. |

The primary key is `(scope,C.roleClass,C.subject)`, comparing every typed subject
member. Provider, repository and PR/issue kind distinguish otherwise equal numbers.
Lane namespace/key is scope-qualified. Use canonical typed identifiers, never
display names, title regex, bare numbers, filesystem paths or private owner maps.
The projection must validate same-scope class/seat membership and canonical custody.
Conflicting assignments for one key HOLD; never select a later-arriving record.

Every member needs its contract observation and V freshness proof, alongside
`V.scope`, `V.generation`, `V.revision`, `V.complete` and revision-bound page coverage.
Known values are authorized, verified, unexpired and coherent at that view.
An absent, gated, unsupported, partial, stale or conflicting value is unknown.
Class addressing adds no project/content or delivery-summary read rights.
Never disclose contributing subject records merely because a load count is visible.
Custody needs P scope, seat bindings C, and each load comparison P plus that
candidate's D scope. Missing scope HOLDS fallback; never skip an unreadable seat,
treat it as zero or reveal a comparison the caller cannot read.

## Maintained indices and coherent updates

Maintain these indices when verified background updates commit, not by scanning
session rows or opening a provider, disk or per-machine channel during resolution:

| Index | Purpose and required coverage |
|---|---|
| `(scope,roleClass,subject)` to custody | Exact-key assignment, release or proven no-match at one view revision. |
| `(scope,roleClass)` to seat IDs | Complete class membership, including vacant, closing and closed seats. |
| `(scope,roleId)` to seat/binding | Current canonical seat binding, epoch, expiry and execution identity. |
| Per-class ordered load | Class-seat candidate order by the fallback tuple, with explicit unknown loads; never a cached eligibility grant. |

Publish membership, custody, binding and affected loads atomically in one coherent
view revision. Reassignment changes old and new seats' subject counts together.
`S.load.assignedSubjects` counts distinct assigned custody keys, excluding verified
released records; `S.load.queuedMessages` counts the current holder's queued messages.
Both are nonnegative signed 32-bit counts from complete authorized inputs at that
view revision, with their original E observations. Gated/incomplete/expired custody
or delivery inputs invalidate affected load proofs, never produce zero.

Release/reassignment requires a committed authorized transition. A terminal issue
or PR, lost holder, elapsed expiry or deleted record cannot retire custody.
Retain release revisions through outstanding snapshot/cursor horizons; reject old
assignment replay rather than resurrecting it after a release or reassignment.
Generation gaps, disconnects, revocation and scope changes invalidate dependent
coverage and decisions; resync coherently before serving them as known.
Freshness and eligibility are evaluated at decision time, including elapsed
observation/binding/tombstone expiry without a new commit. Background invalidation
must preserve unknown candidates; cached ordering never proves eligibility.

## Proving no custody match

The resolver distinguishes **assigned**, **proven no-match** and **unknown**.
Only the first two are usable decisions; a dictionary miss alone proves neither.

| Exact-key read | Result |
|---|---|
| One verified fresh assigned record, with valid same-scope seat/class membership | Assigned to that seat; resolve its holder, never fall through. |
| Verified fresh committed released record at the current revision, with retained release fence | Proven no-match; exclude its assignment count and do not consult its former holder. |
| No record, with authenticated complete coverage of the exact class/subject key at this snapshot/revision | Proven no-match; the key coverage, not omission, is the evidence. |
| Missing record without that coverage, or gated/partial/unsupported/conflicting/expired custody | Unknown: HOLD; no fallback or zero count. |

Coverage is scoped to the key or class being decided, not all machines.
Page manifests and continuations must establish the complete requested coverage
at one immutable snapshot, generation, revision and authorization scope.
An empty filtered page, rejected record, missing shard, expired cursor or mixed
revision cannot establish absence. Unrelated incomplete machines need not veto a
separately proven exact key; omitted potentially matching custody still HOLDS.
This proof is projection completeness under the existing authenticated service
contract, not a new guarantee against relay withholding.

## Custody-first routing and least-loaded fallback

1. Validate the requested scope, registered class and optional exact typed subject.
   With a subject, resolve its custody key before considering load.
2. Assigned custody resolves only its seat's current verified active holder.
   Ineligible/unavailable seat, unknown holder or conflicting binding means HOLD,
   even if another seat is idle. Custody never migrates as a routing fallback.
3. Only proven no-match, or a class message with no subject, permits fallback.
   Require complete class membership, known eligibility of every candidate and
   complete fresh authorized loads for every eligible seat at the same view.
4. Among eligible open seats, choose the smallest lexicographic tuple
   `(S.load.assignedSubjects,S.load.queuedMessages,S.roleId)`.
   Compare canonical seat UUID strings ordinally for the stable final tie-break.
   Unknown load/eligibility HOLDS the decision, not just that candidate.
5. With complete proof that no eligible seat exists, return no eligible target;
   missing coverage remains HOLD, never a successful empty route.

Eligibility uses `S.state`, `S.roleBinding` and the bound session's `roleId`,
`roleBinding`, execution fence, `ended`, `machineOnline` and `stale`.
Seat/session projections must agree on seat ID, holder session/activation,
binding revision, epoch and verified current authority.
Positive eligibility requires an open seat, active verified unexpired binding,
matching current execution, explicit known-live `ended`, fresh
`machineOnline:true` and `stale:false`. Not provably ineligible is not eligible.
Known closing/closed seats, quiescing/revoked/noHolder bindings or bindings with
verified elapsed expiry are ineligible for fallback.
Known-ended holders require a verified unexpired T tombstone for the bound
activation; known-offline requires fresh E relay presence with
`machineOnline:false` at the current view. These negative proofs permit exclusion
despite offline-forced session stale, never qualification of a live target.
Otherwise missing/expired/conflicting liveness or stale live-target evidence HOLDS.
Excluded seats need no load comparison; their exclusion proof must remain known.

Direct seat addressing requires that seat's exact-key/binding proof, not unrelated
seats' custody/load. A found holder is a point-in-time routing result, not permission
to deliver, queue, launch, stop, answer or approve; existing health/readiness,
authorization, grants, trust, capacity and kill-switch guards still apply.
Before send, recheck view/scope, custody revision (including a no-match proof),
class/fallback selection and binding epoch/revocation/activation. Changed selection
requires fresh resolution, not silent retargeting or retry after uncertain delivery.
Successor adoption rebinds the same seat and preserves custody, but never inherits
grants or creates autonomous succession authority.

## Acceptance for later implementation cuts

Use fakes and deterministic clock/revision fixtures; this note adds no test code.

| Case | Required result |
|---|---|
| Equal numbers across provider/repository/kind or different lane namespaces | Distinct scoped keys; no cross-subject assignment. |
| Assigned subject on a busier seat | Custody wins over load; unavailable assigned holder HOLDS. |
| Released or completely covered absent key | Fallback allowed; former assignment excluded from load. |
| Missing/gated shard or expired/conflicting custody | HOLD, never no-match or zero load. |
| Several open active seats with equal subject counts | Queue count then canonical seat ID breaks ties deterministically. |
| Unknown eligibility/load beside a known idle seat | HOLD; partial information cannot bias selection. |
| Missing P or a candidate's D read scope | HOLD; no skipped candidate, zero load or unauthorized comparison. |
| Proven closed/vacant/offline/ended candidate | Exclude with valid negative proof; stale evidence alone cannot exclude. |
| Release/reassignment, old replay or mixed pages | Coherent counts and retained revision fences; no resurrection. |
| Node loss or successor adoption | Seat/custody retained; only the verified current execution may resolve. |
| Scope/revocation/epoch/activation/selection changes before send | Re-fence/refuse; no old-holder effect or uncertain retry. |

Left out: DTOs/capability negotiation, producer/store/index implementation, host
and client adapters, receipt policy, seat scaling, grant changes and performance
measurements. Existing wire budgets and migration dependencies remain unchanged.

[slice]: https://github.com/danswett/agent-bridge/issues/5696
[epic]: https://github.com/danswett/agent-bridge/issues/5040
[contract]: roster-contract.md
[boundary]: roster-consumer-boundary.md
[homes]: https://github.com/danswett/slipgates-fleet/blob/main/docs/design/f-lane-engine-map.md#the-two-homes
