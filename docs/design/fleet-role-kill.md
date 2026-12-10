# Fleet-wide revocation of role authority

Status: DESIGN PROPOSAL for
[5588](https://github.com/danswett/agent-bridge/issues/5588), within
[5435](https://github.com/danswett/agent-bridge/issues/5435).
This note enables no ingress, policy, successor, UI or deployment.
It specifies the revocation boundary; the protocol and open choices need lead review.

## Sources and scope

- [5054](https://github.com/danswett/agent-bridge/issues/5054) decides one
  person-controlled app/phone switch, default-off role permission and bounded caps.
  Its [successor amendment](https://github.com/danswett/agent-bridge/issues/5054#issuecomment-7336050434)
  includes successor launches; the
  [seat correction](https://github.com/danswett/agent-bridge/issues/5054#issuecomment-7336111834)
  makes uniqueness per stable seat, not per role class.
- [Fleet-wide state and succession](fleet-launch-by-role.md#fleet-wide-state-and-succession)
  requires person-authorized account policy, dispatch-time version reads and
  offline/stale refusal. A receiving-machine flag or best-effort fanout is not enough.
- [3052](https://github.com/danswett/agent-bridge/issues/3052) is the earlier
  agent-principal grant design. Its local `agents.enabled` gate is not the proposed
  account-wide role kill. The
  [current switch boundaries](agent-launch-scope.md#1-scope-model)
  and [grant retirement boundary](fleet-grants.md#retirement-when-role-permission-is-live)
  remain binding until replacement admission is wired and tested.

Revocation covers standing role-authorized worker launch, worker end and lead-seat
successor launch together, on every receiving fleet device in the account.
It does not revoke unrelated messaging, change trust/permissions, end all running
sessions or migrate unrelated grant callers. Existing local safety gates still narrow
authority; a local enable cannot override account disable.

## One person action, one revocation point

Proposed mechanism: the authenticated person path commits one account-policy
transaction setting role authority disabled and advancing a monotonic authority
epoch. Launch, end and successor checks read that same disabled state/epoch;
there are not three toggles or per-device revocation writes.
Person authorization must bind the account, action and policy transition.
A same-account host key, agent credential or caller-asserted person flag cannot
authorize this write. Disabling must remain available on the trusted person path
when role acting authority is already off.

The durable commit is the **revocation linearization point** for authority.
Every authority decision after it refuses, including a request admitted earlier.
An earlier permit alone is not proof that a receiver effect crossed dispatch;
the unresolved handshake below must fence that gap. This promises one authority
transition, not simultaneous UI refresh or retroactive undo of a begun effect.
The app/phone shows revoked only on authenticated evidence of that commit.
A failed write or lost acknowledgment is pending/unconfirmed, not success;
reconciliation reads the exact transition rather than blindly repeating it.

Restarts and restored snapshots must not roll the epoch backward or resurrect
enabled authority. A later person enable uses a new epoch; old permits, queued
requests and successor reservations never become executable merely because it is on.
Persist revocation and action-binding evidence before acknowledgment; missing,
rollback-unproved or unwritable state fails closed. Retention/storage exhaustion
must refuse rather than evict evidence needed to prevent reuse.

## Dispatch freshness and ordering

Admission may reject early, but does not authorize the eventual side effect.
At the receiving host's execution slot, obtain an authenticated account-policy
decision bound to the exact account, receiver, request, payload, caller process
and recorded role/seat. Recheck membership, current holder, local policy, caps,
replay state, target/process safety and writable audit there as well.
The source's role attestation or earlier successful check cannot replace this.

A last-seen enabled value, signed but old snapshot, local version number or
unexpired cached permit is not proof of current authority. Offline, timeout,
unknown/malformed policy, stale/rollback-unproved version or unverifiable evidence
refuses dispatch. Cache reads may support display or early refusal, never an allow.
Do not fall back to HA, a legacy grant, another host or an unchecked launch/end path.

Proposed ordering: the authority serializes disable with a one-shot dispatch-start
decision that checks the current epoch and records the exact action binding.
The receiver must bind consumption to the existing launch/stop effect boundary,
not turn an earlier admission or delayed reply into a reusable start token.
An end or successor also checks this fence; successor seat CAS alone is insufficient.

**Cross-node gap:** a policy read followed by an unfenced process start is a race.
The final read/consume/side-effect handshake must define which action has already
crossed dispatch when kill commits, and prevent an old reply from starting another
effect after restart. A check then a local lock, or an eventually delivered epoch,
does not solve this. The handshake is OPEN; no finite cache TTL satisfies immediate
revocation. This note does not claim a distributed transaction with process creation.

## In-flight actions

The existing durable intent, request binding and pending capacity survive kill.
Use the exact process generation and recorded outcome, never a name or silence.

| State at the revocation point | Required handling |
|---|---|
| Queued/admitted; dispatch not crossed | Refuse launch/end/successor. Record proven no-dispatch; release live capacity only with proven no-start. |
| Permit granted before kill, but not consumed/effect not started | It cannot authorize a post-kill effect. The unresolved consume handshake must fence it; keep an unknown outcome unconfirmed, never redispatch. |
| Receiver effect provably crossed dispatch before kill; reply may be lost | It may finish as an in-flight action. Report pending/unconfirmed until exact evidence settles it; never promise undo or retry it. |
| Process launch confirmed | Leave that process running. Kill removes role acting authority, not process existence; no automatic stop is implied. |
| Launch outcome unknown after crash/disconnect | Keep intent, request binding and capacity occupied. Reconcile without redispatch, including after re-enable. |
| Successor reserved, not dispatched | Its old-epoch reservation confers no launch or seat-acting authority. Reconcile/release with proof; never create a second successor by timeout. |
| Successor receiver effect provably crossed dispatch before kill, registration uncertain | Keep its seat fenced and reservation retained. No activation under the revoked epoch and no second holder; reconcile exact lineage/process evidence. |

An end whose receiver effect provably crossed dispatch before kill may finish
stopping its exact target. Revocation does not issue a compensating end, launch or
successor, nor authorize an agent to bypass
the disabled end gate for cleanup. Person stop/emergency controls keep their own
existing authority and safety checks. When kill commits, a proposed receipt exposes
the committed epoch and known pending/in-flight/unconfirmed action identifiers, not
a false claim that no process can still appear from an earlier dispatch.

Audit the authenticated person transition and caller-attributed action/epoch/order,
including bounded refusal or unconfirmed reasons. Do not include prompts,
credentials, private host maps or raw command lines in receipts or diagnostics.

## Placement and node departure

The generic policy/fencing mechanism belongs in the product engine, behind the
relay, with durable authenticated account-scoped state; not in a repository,
worktree, environment variable or machine-specific coordinator file.
Any eligible receiving host runs its dispatch checks; no named machine owns kill.
If a receiver leaves, it dispatches nothing new and its unknown reservations stay.
If an authority node leaves, another service instance must use the same durable
ordered state; unavailable authority refuses, never elects a permissive local cache.
Receiver-local accounting and exact-process evidence retain their existing owners.

## Open choices for the lead

These are proposed implementation decisions, not additional owner rulings.

- Authoritative policy/version API, person-authorization proof and rollback anchor;
  reuse of relay-backed state and its consistency/availability contract.
- Exact one-shot read/consume/dispatch handshake, fencing across crash/restart,
  and the observable boundary for a begun but not yet visible process, including
  a permit granted before kill but not consumed or started.
  Decide whether the person receipt also waits for those effects to settle;
  uncertainty must not be presented as no-start or bypass revocation.
- Cancellation before effect start, unconfirmed-action reconciliation and who owns
  it; disposition of a predecessor already fenced when its successor is cancelled.
  Never silently restore a stale holder or grant role authority to cleanup.
- Re-enable treatment of refused old requests, seat reservations and fresh request
  IDs; retained replay outcomes must never become a second side effect.
- Epoch/audit retention bounds, receipt/UI shape and diagnostics. No TTL, lease,
  retry budget, cap value or wire schema is selected here.
- Cutover ordering across every local/CLI/remote ingress and retirement of only the
  migrated grant paths; separate acceptance and rollout authority remain required.

Future focused fake-clock/store/channel/launcher tests must cover kill racing all
three dispatch kinds, a queued enabled snapshot, offline/stale/rollback refusal,
lost kill/launch replies, restart with an unknown launch, delayed old-epoch replies,
re-enable without replay, and competing successors. No live launches, host setting
changes, load tests or new grants are validation for this documentation slice.
