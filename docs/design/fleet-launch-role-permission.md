# Fleet launch role permission: buildable slices

Status: DESIGN ONLY, Part of [issue 5054][issue]. Baseline: Bridge
`73e08f0b10b58547a6dc96eaf06921fe1f88bcc4`, December 5, 2026.
This is a slicing companion to [the canonical replacement contract][contract],
not a second permission design, implementation admission or rollout instruction.
The [per-process grant design][grants] already links to that replacement.
Both existing documents are open-PR-owned; this slice changes neither.

## Decision reconciliation

The issue's December 1 decisions are cumulative: 21:35 permission, 21:40
succession, then the [21:45 class/seat correction][seats].
The original person-only restriction on *all* lead launches is superseded:
authorized successors need no new person approval. It is not permission to
create a new role class, appoint arbitrary leads or bypass launch safeguards.

- Default OFF; a person enables "Leads may launch and end builders and
  reviewers on fleet VMs", selects lead classes and sets positive bounded
  concurrent-per-machine and launches-per-caller-per-hour caps.
- Receiving hosts authenticate the live caller's recorded `coordinatorRole`,
  exact session/process and chain; never accept a requested/display role as
  authority. Source and receiver must be same-account fleet members.
- A role is a class with several stable seats, not a fleet-wide singleton.
  The stable role ID binds one seat; only one holder/pending successor per seat.
  Every admitted lead holder has bounded standing launch permission.
- A successor names its exact predecessor and seat. Any admitted lead may
  replace Chief; Chief or the outgoing holder may replace another lead.
  Ended, authoritatively fenced unreachable, or handing-over predecessors qualify;
  silence, timeout and an unknown launch/stop outcome do not prove a safe fence.
- Successors keep the seat's lead class, lanes, open-PR custody and permission;
  they receive fresh process credentials, never copied predecessor credentials.
- Chief or a later controller may open/close seats within person-set ratios
  and total-seat caps. No person is required for each bounded scaling event.
  Class routing chooses the subject-owning seat, otherwise the least-loaded seat;
  seat routing resolves its current verified holder.
- Launch/end audit shows authenticated principal and chain; succession adds
  predecessor and seat lineage, visible in app/roster. One fleet-wide switch
  revokes launch, end and successor authority, including offline/stale receivers.
- Still person-only: new role classes; enabling/disabling permission; raising
  caps/ratios; questions and replies to questions; trust/permission approvals.
  Ordinary agent messaging is not a question-answer permission.

The current machine policy/parser and `FleetRoleAuthorization` are inert
foundations. `CheckMachine` needs no seat/account policy for its pure check,
but that is NOT fleet-wide runtime kill, accounting, ingress or succession.
[PR 4433][recorded-role] supplies person-recorded coordinator provenance;
today `RoleFor` strips it on agent launches. [Fleet PR 1571][fleet-config] landed
inert ratio/seat configuration, not a scaler or Bridge enforcement.
The canonical contract's account/seat runtime gates remain required.
No older grant guard is removed until every affected ingress has its replacement.

## Implementation boundaries and OPEN rulings

These are engineering proposals, not additional owner decisions. Lead must
resolve each OPEN item before the dependent implementation is admitted:

1. **OPEN hourly identity/scope:** define the caller key across receiving hosts,
   restart and succession. Do not silently give a caller one hourly budget per VM
   or reset it by changing process/seat. S4 needs atomic cross-receiver spend
   coordination if the chosen budget is account-wide.
   [The OPEN 1 note](#open-1-proposal-hourly-launch-identity) proposes a ruling;
   it does not resolve this item.
2. **OPEN succession fence:** reconcile the issue's unreachable/handover amendment
   with [older role-ID confirmed-stop rules][role-ids] and current authority pause.
   Specify the authoritative old-epoch fence, drain and crash recovery proof.
   No timeout takeover or new authority rollout is inferred from this document.
   [The OPEN 2 note](#open-2-proposal-succession-fence) proposes the required CHANGE;
   confirmed-stop-only paths remain unchanged until separately approved.
3. **OPEN kill linearization:** specify ordering between account policy revocation,
   dispatch authorization and an already-started effect. No cached lease or
   best-effort flag fanout proves "at once"; disconnected/stale reads fail closed.
   Revoking authority does not by itself kill already-running sessions.
4. **OPEN end scope:** decide whether a lead may end any recorded worker or only
   workers in its authorized lanes/custody. Until decided, do not broaden stop
   authority beyond existing exact-process/custody safety gates.
   [The OPEN 4 note](#open-4-proposal-end-scope) proposes the worker/custody boundary;
   it is not authority to end a session.
5. **OPEN controller/routing:** select the trusted controller, ratio formula,
   load metric, tie-break, idle-close proof and custody transfer transaction.
   Fleet 1571's configured numbers are not new Bridge defaults or a scaler grant.
6. **OPEN storage/wire/visibility:** choose versioned account policy/seat/audit
   schemas, authenticated host-read/attestation route and retention/disclosure.
   Generic person-only `records.put` is not an agent/host policy-write API.
   Reuse current account admission/CAS and privacy boundaries; no new keys assumed.
7. **OPEN first-holder admission/provenance:** a newly opened seat has no
   predecessor. S6 refuses lead targets; S9/S10 authorize successors only, and
   S14/S16a supply no first-holder path. Before claiming scaling complete, specify
   separate first-holder admission and recorded provenance through those ingresses:
   authenticated caller/controller, existing class, person-set caps, atomic empty-seat
   reservation, audit and revocation. Keep authority person-issued, capped, audited
   and revocable; no new keys, grants or succession authority are authorized here.
   An empty seat is not launch permission; never fabricate a predecessor or inherit
   custody/permission from an absent holder. Missing admission remains a refusal.

Account policy and seat authority belong in authenticated relay-backed account
state; receiver effect/live-capacity accounting belongs in host-owned durable state.
Hourly spend location remains OPEN 1; its shared-budget proposal needs account
coordination, not a receiver-local substitute. Neither store belongs in a repo,
worktree, session environment or roster display claim. Roster is the verified
session-fact read model, not an alternative command/permission database.
Missing, partial, stale or conflicting observations are unknown, never zero load,
no custody, ended, permission or a free seat.

## Owner ruling proposals for OPEN 1, 2 and 4

Design-note slice for [5773](https://github.com/danswett/agent-bridge/issues/5773),
[5774](https://github.com/danswett/agent-bridge/issues/5774) and
[5775](https://github.com/danswett/agent-bridge/issues/5775), under
[5435](https://github.com/danswett/agent-bridge/issues/5435).
The original [5457](https://github.com/danswett/agent-bridge/pull/5457) is merged;
these notes extend that slicing companion, not a new canonical contract.
Each recommendation below is **PROPOSED, NOT RULED**. Chief brings the wording
to the owner; merging this text records no owner answer or implementation admission.
The owner may select another option or amend the wording.

An approved answer needs an attributable, dated owner record with its full source
URL, chosen option, exact wording and supersession scope. Chief/Quality link that
record from the corresponding OPEN item and dependent issue before admission.
Do not fill the record from a builder recommendation or a relayed agent's approval.
Only the named OPEN item can be resolved by its answer: OPEN 3/5/6/7, file custody,
implemented prerequisites and complete cutover gates remain independent.

### OPEN 1 proposal: hourly launch identity

For [5773](https://github.com/danswett/agent-bridge/issues/5773), unblocking OPEN 1
for [S4b / 5759](https://github.com/danswett/agent-bridge/issues/5759).

**Decision: which hour?**

| Option | Benefit | Cost or hazard |
|---|---|---|
| Fixed UTC clock hour, beginning at minute zero | Small durable counter; one account-wide boundary, no daylight-saving ambiguity | Up to twice the cap can be dispatched across a clock-hour boundary |
| Fixed person-local clock hour | Easy to explain alongside local time | Time-zone changes and repeated/skipped hours need extra policy; same boundary burst |
| Trailing 60 minutes | Bounds every elapsed hour without a boundary burst | Retain bounded timestamped spend and atomically expire it |

**Decision: which caller?**

| Option | Benefit | Cost or hazard |
|---|---|---|
| Session/process or credential | Easy receiver-local attribution | Restart or succession creates fresh allowance; separate receivers can overspend |
| Authenticated account plus stable seat, across all receivers | Successor keeps the same allowance; parallel same-class seats stay independent | Requires authoritative seat binding and atomic cross-receiver accounting |
| One pool for the entire account or role class | Strict aggregate bound | One busy seat starves unrelated callers; changes the existing per-caller contract |

**Decision: which launch?** Counting only a reported Started result misses a lost
reply. Counting every submitted request lets unauthenticated junk consume allowance.
RECOMMENDED: one authenticated, admitted launch intent is charged durably just
before dispatch can cause an effect; pending/uncertain charged intents count.
An admission refusal before that charge consumes no hourly spend.
Perform known policy, workspace, capacity and safety refusals before charging.
An OFF change or other dispatch-time refusal after charge still spends the attempt;
final rechecks cannot refund or authorize an effect that has become forbidden.
Once charged, the attempt is never refunded, even on a later proven no-start.
That conservative attempt definition, not "successful sessions only", needs the
owner's explicit answer. Ending releases proven live capacity, never hourly spend.

**RECOMMENDED answer:** trailing 60 minutes; caller key = authenticated account
plus stable seat; launch key = that account/seat plus canonical request ID.
All receivers share that caller's allowance, not one allowance per machine.
The seat is obtained from current verified holder provenance, never supplied by
a name, prompt or unauthenticated request field. A caller without that proof refuses;
the config-first machine foundation does not invent a seat or an account budget.

The request binding includes caller session/process generation, seat epoch,
receiving device, action, policy version and canonical payload digest.
An exact replay returns the recorded outcome without another charge or dispatch.
Changed binding with the same key refuses, including reuse by a new holder.
A verified current holder after restart reconciles an old uncertain request
without redispatch; it does not replay the old process binding as its own.
Succession requires issued work already drained; the successor may read those
recorded outcomes, never inherit an unresolved issued effect.
Using a different ID is a new charged attempt, not a retry authorization.
Existing pending-launch, collision, replay and uncertainty safeguards still apply.
No new ID permits a second effect while an earlier launch remains unresolved.

At trusted coordinator time `t`, count charged intents in `(t - 60 minutes, t]`.
An intent exactly 60 minutes old leaves that window; it does not automatically
release its still-live or uncertain receiver reservation.
Reserve and charge across simultaneous receivers atomically, including the last slot.
Restart, successor activation, policy revision, disable/re-enable and audit rotation
must not reset unexpired spend. Only approved new seats can be distinct callers;
agents cannot rename, recreate or choose a seat to replenish allowance.
Closing/reopening/replacing a seat preserves its budget lineage and unexpired spend.
OPEN 5 must constrain scaling/seat churn within the person-set budget and seat
bounds; discarding a closed seat to mint a fresh allowance is not permitted.
Use one authenticated coordinator time domain with a persisted high-water mark.
Clock rollback, untrusted time or incomplete ledger refuses new charges; a receiver
must not use its own clock, cached balance or a guessed empty ledger to proceed.
Display timestamps in the person's time zone; repository evidence remains Pacific.

**Placement, departure and state:** an authenticated account service coordinates
spend; no designated fleet machine is its home. Relay-backed account state retains
caller/request bindings and charged timestamps; receiving hosts retain their own
anchored effect/live-capacity journals. A departing receiver neither refunds nor
transfers its pending intent. Service unavailability refuses new charges; restart
recovers the same ledger. OPEN 6 still decides schema, bounds, retention and trust
route. Never prune an unexpired charge or unresolved binding to make room;
at a storage bound, refuse new work rather than reset accounting.
The proposed S4b-r below owns account spend storage/ingress; S4b's Host estimate
does not include it. Approval of OPEN 1 does not admit S4b without that implemented
service, its OPEN 3/6 contracts and C7 custody release.

**Proposed exact owner wording, NOT an owner decision:**

> For OPEN 1 I choose a trailing 60-minute window, measured by the authenticated
> account spend coordinator. One caller is one authenticated account and stable
> lead seat across all receiving machines, restarts and successors. One launch
> is one authenticated admitted intent durably charged before dispatch, keyed
> by that account, seat and canonical request ID with its exact principal,
> epoch, receiving device, policy and payload binding. Exact replay neither
> spends nor dispatches again; conflicting replay refuses. Pending or uncertain
> charged intents count; refusals before charge do not. A charged attempt is
> never refunded, including by no-start, session end or succession. Unexpired
> spend survives restart, policy changes and disable/re-enable. Closing or
> reopening a seat cannot replenish its budget lineage. Missing, stale,
> incomplete or clock-unsafe accounting refuses; no receiver-local allowance
> substitutes for account coordination. This resolves OPEN 1 only, not other
> design, admission, authority or rollout gates.

**Tests to pin the approved answer, not tests run by this docs slice:**
fake-clock last-slot competition on two receivers; exact 60-minute edge; no
double burst at a clock-hour/daylight-saving boundary; restart/successor retains
spend; policy OFF/ON retains spend; rollback/unavailable/torn ledger refuses;
exact/conflicting replay; lost Started result stays charged; no-start/end does not
refund charged spend; expired spend does not release an uncertain live reservation.
S4a remains gated by its other dependencies. S4b stays held until the owner record,
S4a, S4b-r and its remaining gates are satisfied.

### OPEN 2 proposal: succession fence

For [5774](https://github.com/danswett/agent-bridge/issues/5774), unblocking OPEN 2
for [S10 / 5765](https://github.com/danswett/agent-bridge/issues/5765).
The [replacement contract][contract] permits ended, authoritatively fenced
unreachable, or handing-over predecessors. [Older role-ID rules][role-ids]
require a confirmed stop as well as drain. Allowing a live but authority-fenced
predecessor is therefore an explicit proposed **CHANGE**, not a hidden relaxation.

| Option | Benefit | Cost or hazard |
|---|---|---|
| Confirmed exact-process stop, then drain and seat CAS | Strong physical non-overlap; preserves the older confirmed-stop rule | An unreachable old host can block succession indefinitely |
| Authoritative old-epoch fence plus complete drain, then seat CAS | Supports controlled handover and unreachable-host recovery without guessing death | Every acting ingress must enforce the same fence; safe drain can still block indefinitely |
| Heartbeat timeout or expired lease alone | Fast apparent failover | Silence proves neither death nor loss of authority; split-brain and double effects |

**RECOMMENDED answer:** authoritative per-seat epoch fence plus complete drain.
Confirmed stop is useful evidence but is not the only proof of lost acting authority
on the new role-permission path. No timeout-only or automatic succession is allowed.
Until the owner approves this CHANGE and its enforcement is wired, existing
confirmed-stop/grant and role-ID paths retain their current checks.

**Eligibility precedes fencing:** require exact-process ended proof, or a handover
authenticated by the current predecessor and bound to its seat/epoch, or
a separately recorded person-authenticated declaration of that exact predecessor
as unavailable, made before the fence transaction.
The last option supplies an independent disposition when the host cannot attest;
it is not inferred from a timeout or created by the successor's fence transaction.
A requesting lead cannot self-declare a healthy predecessor unavailable.
Normal ended/handover succession needs no per-successor person approval.
Unreachable recovery has the explicit cost of a person-authenticated unavailable
disposition; that narrowing of the earlier unresolved wording needs owner approval.
OPEN 6 must define its exact authentication and persistence before implementation.
S9p below must implement that person-only declaration, abort and recovery route;
an owner answer alone does not make these operations available.

The exact predecessor session, stable seat, old epoch and intended successor
are bound into one authenticated account transaction.
Any admitted lead may request a Chief-seat successor; only an admitted Chief or
that seat's outgoing holder may request other lead succession.
The transaction checks fresh person-authorized policy, caller/host membership,
existing class, caps and the exact current holder. It reserves one pending successor
only after that eligibility proof verifies,
and closes the old epoch's acting admission; a concurrent loser creates no holder.
Another seat of the same class is unaffected.

Closing admission is not proof that already-issued work has completed.
Cancel unissued work through the verified transition; reconcile every issued
seat-authorized launch, end, custody operation and addressed delivery to an
authenticated terminal result. Unknown or possible effects keep the drain pending.
A known refusal/no-effect is terminal only with exact request/generation proof.
Never infer drain from an empty display roster, elapsed time or an unreachable host.

Activation requires durable account proof that the old epoch is closed plus
verified enforcement at every participating acting ingress's effect boundary;
it does not require a live acknowledgement from an unreachable old host.
All such hosts must be on the separately validated fail-closed fence protocol;
unknown capability or an unfenced legacy ingress blocks migration/activation.
Every issued reservation must also have authenticated drain proof.
A disconnected receiver must fail closed, not continue on a cached lease.
The account transaction and dispatch ordering must cover effects already authorized
before the fence; a fresh read followed by an unfenced later dispatch is insufficient.
OPEN 3 owns that linearization contract, and OPEN 6 owns its authenticated records.
If either proof is unavailable, do not activate a successor.

After the drain, one CAS advances the seat epoch and activates only the bound,
authenticated successor. It has a fresh session/process credential and inherits
the seat's class, lanes, verified custody and standing permission, not a copied token.
Recheck policy, membership, caps and the same pending successor at activation.
No stale predecessor request, competing registration or old-epoch message can
restore authority, select another successor or transfer custody twice.
Ordinary session-ID messaging gains no answer, trust or approval authority.

Handover can leave the predecessor process alive but fenced and inactive.
An unreachable process may also remain alive: that is NOT a confirmed stop or
permission to kill it. Existing worker sessions are not automatically ended.
Exact process stopping is a separate authorized operation with unchanged safety.
The fence removes seat acting/routing authority, not unrelated session-ID messages
or access to GitHub or a local worktree. OPEN 5's custody handoff must separately
disposition those surviving writer capabilities; no exclusive PR custody is inferred.
A failed launch, crash or uncertain registration retains the pending transition
and old fence until authenticated reconciliation proves its outcome.
No timeout, fallback, discarded pending record or blind retry opens the seat.
Rollback cannot revive the old epoch or create a second holder.
Only a person-authenticated abort may revoke the pending successor and leave the
seat fenced/revoked, retaining every unresolved reservation and its binding.
Recovery is an explicit fresh assignment at a higher epoch, still requiring the
same eligibility, complete drain and effect proof; an abort does not free unknown
work or revive the predecessor. Until that proof exists the hold may be indefinite.
OPEN 6 owns the abort/recovery record contract, not an agent-selected escape hatch.
Even a proven no-start of the pending successor needs that explicit person abort
before a fresh recovery assignment: a stated liveness/person-cost trade-off,
not routine per-successor approval or permission for a blind retry.

**Placement, departure and state:** the relay-backed account seat ledger owns
current/pending epochs, predecessor/successor binding, drain results and custody.
Every receiving host enforces the fence and retains its exact effect journal.
No designated lead machine owns the ledger. A departing predecessor/receiver
does not free the seat; unavailable account state or incomplete effects hold it.
A recovered old host verifies current authority before acting and cannot resume
from a stale local snapshot. Roster projects verified facts, never appoints holders.

**Proposed exact owner wording, NOT an owner decision:**

> For OPEN 2 I choose an authoritative per-seat old-epoch fence plus complete
> authenticated drain before one CAS activates the exact successor at a higher
> epoch. Before fencing, require exact-process ended proof, the current holder's
> authenticated seat/epoch handover, or a person-authenticated declaration of that
> exact predecessor as unavailable. A requester cannot make its own unavailable
> declaration; normal ended/handover succession needs no new person approval.
> A confirmed exact-process stop is sufficient only together with those
> fences and drain; it is not mandatory for an unreachable or handing-over
> predecessor whose acting authority is proved fenced at every affected ingress.
> Silence, timeout, an expired lease and an unknown launch/stop/delivery outcome
> never prove the fence or drain. Unknown work or registration keeps the pending
> seat occupied and cannot trigger another successor. The successor retains the
> same seat, class, lanes, verified custody and permission with fresh credentials;
> other same-class seats stay independent. Existing requester restrictions stay:
> any admitted lead may replace Chief, only Chief or the outgoing holder may
> replace another lead. This changes the confirmed-stop requirement only for
> the separately implemented native role-permission succession path. Existing
> paths keep their guards until migration; OPEN 3/6 and all admission and rollout
> gates remain. Only a person-authenticated abort may revoke a stuck pending
> successor, retaining the old fence and all unresolved work. Recovery needs a
> fresh higher-epoch assignment with the same complete proof; an indefinite hold
> is preferable to an unknown-effect takeover. The fence does not revoke unrelated
> writer access; verified custody handoff remains required. This authorizes no
> automatic takeover or process termination.

**Tests to pin the approved answer, not tests run by this docs slice:**
fake competing successors and two same-class seats; exact predecessor/epoch
binding; authenticated handover and person-disposed unavailable predecessor;
healthy-holder/self-declared unavailable and timeout-only refusal;
issued work races the fence; incomplete drain blocks activation; disconnected
receiver cannot act on cached authority; old host recovery refuses stale epoch;
OFF/revoked membership during drain refuses activation; uncertain registration
keeps one pending successor; fresh credentials and nonzero-depth custody inheritance.
Person-only abort preserves unknown work/fence; recovery cannot revive an old epoch.
S9/S9b remain gated by their other prerequisites, including S9's fence ordering.
S10 additionally waits for S9b/S9p/S5, OPEN 5 and the approved OPEN 3/6 contracts.

### OPEN 4 proposal: end scope

For [5775](https://github.com/danswett/agent-bridge/issues/5775), unblocking OPEN 4
for [S3 / 5758](https://github.com/danswett/agent-bridge/issues/5758) and
[S8 / 5763](https://github.com/danswett/agent-bridge/issues/5763).
The decided person control covers builders AND reviewers; "own builders only"
must explicitly address reviewers, not silently remove or broaden their authority.
The [receiver core][contract] restricts targets to recorded workers; it does not
make a requested role, generic role hierarchy or sender-side judgment sufficient.

| Option | Benefit | Cost or hazard |
|---|---|---|
| Own builders only | Narrowest builder ownership boundary | Leaves reviewer ends outside the decided control; needs separate reviewer authority |
| Own builders and reviewers, by verified seat custody | Least privilege while covering both decided worker kinds; successors keep custody | Requires authenticated target ownership and explicit transfer proof |
| Any role below the lead | Easier shared worker cleanup | Ambiguous hierarchy; broad cross-lane power, accidental lead/person termination |
| Same machine only | Limits remote effects | Topology is not ownership; still needs worker/custody checks and blocks remote cleanup |

**RECOMMENDED answer:** own builders and reviewers in the current seat's verified
custody, on any authenticated same-account fleet receiver permitted by policy.
Same-machine-only is an optional narrower receiver policy, never an alternative
to ownership. This recommendation narrows the unresolved broad-worker reading;
the owner must select it explicitly before receiver authorization is changed.
No machine name or physical placement defines the role's authority.

"Own" means an exact target session/process generation has an authenticated,
durable assignment to that stable seat: its attributed Started launch record,
or a separately authorized custody transfer retaining that launch/process proof.
An authorization decision, prompt, PR claim, display name, roster label, session
age or caller statement is not a launch/ownership proof.
Record/account version and current seat epoch bind the calling holder.
A successor may end workers still assigned to its inherited seat, even if the
predecessor launched them; it cannot act as the predecessor's old credential.
Transferred workers leave the former seat's end scope. Unknown, contested or
incomplete custody refuses. OPEN 5/6 still define transfer authority and records;
until those exist, the attributed launch record is the only proposed custody basis.

Recorded builder/reviewer kind is necessary but not sufficient.
Refuse person sessions, all lead sessions (including Chief, peers, the caller and
predecessor), unknown roles, other-account targets and another seat's workers.
Do not infer "below" from a name or model. Stopping a predecessor for succession,
or ending an idle lead seat for scaling, needs its own separately authorized path;
this worker-end rule does not grant either action.
A closed seat's worker custody is not abandoned or guessed; OPEN 5 must supply
verified transfer before another seat may end those workers.
The existing person stop path is unchanged, not a way for an agent to impersonate
person authority. The present Chief-only fleet end procedure also stays in force;
this note is future product permission, not today's operational end admission.

The receiver independently verifies fresh policy/kill state, caller credential,
current seat authority, both devices' membership and target custody.
Then apply existing exact-process, audited launch proof, idle/busy, exclusion,
preservation and stop safety checks, rechecking at dispatch.
Authorized worker kind/custody does not waive busy or unpushed-work protection.
An offline/stale/unsupported receiver refuses; no HA or unchecked local fallback.
Exhausted launch caps alone do not block an otherwise authorized safe worker end.
End neither refunds hourly spend nor frees live capacity without exact exit proof.

For batch end, check every target independently under the same rule and retain
ordered per-target outcomes. One authorized worker cannot authorize the others;
one refusal does not approve a different target or fail the whole batch.
Replay binds the complete request, principal, seat epoch and ordered target payload.
An exact replay returns results; altered binding refuses. A possibly executed end
with missing result stays unconfirmed, never retried as a success-shaped cleanup.
Attribute caller/seat/target generation and result in the existing effect-audit
route; no prompt, credential, private path or copied session content is required.

**Placement, departure and state:** each receiving host owns stop verification
and its anchored launch/effect journal. Relay-backed account authority holds
policy, seat epoch and any approved custody transfer; no fixed machine owns
end authority. A target host leaving makes end unavailable, not authorized elsewhere.
Its reservation and unknown result remain until exact reconciliation.
Roster is a verified locator/projection, not a replacement custody database.
Missing account, custody or journal evidence refuses rather than guessing ownership.

**Proposed exact owner wording, NOT an owner decision:**

> For OPEN 4 I choose own builders and reviewers only, where own means the exact
> target session/process is durably assigned to the caller's authenticated
> current stable seat by an attributed Started launch record or an explicitly
> authorized custody transfer retaining that proof. A successor inherits that
> seat's verified worker custody, not the predecessor's credential. Ends may
> reach policy-permitted same-account fleet receivers; same-machine placement
> alone grants no authority and may only narrow this scope. Person sessions,
> every lead including predecessor/self, other seats' workers, foreign accounts
> and unknown or contested custody refuse. Each receiver and each batch target
> independently retains fresh policy/kill, exact process, audit, idle/busy,
> exclusion and preservation gates. Exhausted launch caps do not by themselves
> block safe authorized ends; ends never refund hourly spend. This resolves
> OPEN 4 only, grants no lead-ending or automatic termination authority and
> changes neither current operational admission nor other design/rollout gates.

**Tests to pin the approved answer, not tests run by this docs slice:**
fake own builder/reviewer on local/remote allowed receivers; another seat's worker;
successor inherits worker custody but stale holder refuses; forged target role/
ownership, wrong process generation and foreign account; missing transfer proof;
person/lead/self/predecessor refusal; busy/preservation refusal; launch-cap
exhaustion still permits safe end; OFF between prepare/dispatch; mixed batch
results, exact/conflicting replay and lost result; offline receiver stays unconfirmed
after possible effect. S3/S8 also wait for their other prerequisites and OPEN 3/6;
the owner answer does not implement or enable an end path.

## File custody and estimating

One paginated ownership measurement covered 238 distinct open Bridge PRs and
all file pages (including the 474-file PR). It is a dated snapshot, not a lock.
Before assignment, lead must confirm custody against its live register; builders
do not poll. No row authorizes concurrent edits to another PR's owned file.
Defer composition until its owners land or lead explicitly releases custody.
Proposed new names below must likewise be checked at admission.

| Gate | Open ownership at the snapshot; files this plan avoids meanwhile |
|---|---|
| C1 | [5431][rebind] owns both canonical designs, Host `AgentAuditLog.cs`, `AgentAuditRotation.cs`, and `AuditRotationTests.cs`; its follow-on accounting belongs to that lead. `AgentAuditLog.cs` also has owners [3123](https://github.com/danswett/agent-bridge/pull/3123), [3124](https://github.com/danswett/agent-bridge/pull/3124), [3173](https://github.com/danswett/agent-bridge/pull/3173), [3650](https://github.com/danswett/agent-bridge/pull/3650). |
| C2 | [5128][wide-pr] spans 474 files, including legacy grant/config/protocol docs, `AgentPolicy.cs`, `LaunchProvenance.cs`, `LaunchService.cs`, `SessionService.cs`, `RosterFields.cs`, settings and shared tests. These remain unavailable without explicit custody release, regardless of its unrelated title. |
| C3 | Launch composition/provenance also belongs to [5441][task-profile], [4517][resume-pr], [5199][end-pr], [3463][pipe-pr], [2914][roles-pr] and [3178][roles-fix]. `AgentPipeLaunch.cs` is owned by 3463; `FleetStopCommands.cs` by 5199 and [4080][stop-pr]. |
| C4 | `Program.cs` and `SessionService.cs` have many open owners, including [5191][queue-pr] and [5144][trust-pr]. Isolated helpers below are not permission to edit these composition roots. |
| C5 | App settings files belong to 5144, [5156][settings-pr], [5079][read-only-pr], [5078][workspace-pr] and [4292][launch-settings-pr]. Protocol/roster docs and host config also have multiple owners; postpone shared UI/doc wiring. |
| C6 | [3454](https://github.com/danswett/agent-bridge/pull/3454) owns `GateLaunchAudit.cs`; [4338](https://github.com/danswett/agent-bridge/pull/4338) owns `pwa\js\main.js`; [3795](https://github.com/danswett/agent-bridge/pull/3795) owns `pwa\js\fleet.js`. Audit/UI wiring waits for these releases too. |
| C7 | Lead must confirm live custody/release for relay `RelayApp.cs`/`RelayHub.cs` and `docs\owner-decisions.md` before their composition/closure slices; the snapshot above supplies no clearance for them. |

File shorthand: H = `src\AgentBridge.Host`; D =
`src\AgentBridge.Host.Delivery\Launch`; R = `src\AgentBridge.Roster`;
L = `src\AgentBridge.Relay`; P = `src\AgentBridge.Protocol`;
A = `src\AgentBridge.App.Core`; U = `src\AgentBridge.App`.
T(X) = the matching `tests\AgentBridge.<project>.Tests` project;
T(D) = Host.Delivery, T(A) = App, T(L) = Transport (existing relay test home).
`new` means proposed, absent at baseline, not a shipped API.
Each WHOLE estimate includes added + removed source, tests, wiring and docs.
All are <400; remeasure before admission and split, never omit guards/tests.
## Ordered ordinary PR slices

Each row starts with RED focused tests, then implements only that seam, then
runs the matching project/filter plus diff-check. Use fake clocks, process
observations, channels, launchers and stores: no real hosts/agents or load tests.
Enablement stays unavailable until S16b's complete controls/audit/kill proof.
Dependencies are gates, not instructions to stack or duplicate assigned work.
Numbers preserve seam names, not permission to skip a forward prerequisite.
For OPEN 1's shared-seat budget, S7 and the store-only S9/S9b must precede
S4b-r/S4b; S9 no longer depends on hourly spend. S9p also precedes S10 for
OPEN 2's recommended recovery. Each still needs its independent OPEN/custody gates.
### S1 - Versioned account permission model (260 WHOLE)
Files: new P `FleetRolePolicyRecord.cs`; new T(P) `FleetRolePolicyRecordTests.cs`.
Tests first: absent/invalid/unknown fields OFF; bounded caps/classes; changed
account/version/generation cannot reuse approval. Preserve local parser behavior.
Depends: OPEN 6. Avoids: C1-C5; reuse landed local policy, do not rewrite it.
### S2 - Person-only policy persistence and kill commit (330 WHOLE)
Files: new L `FleetRolePolicyStore.cs`; new T(L) `FleetRolePolicyStoreTests.cs`.
Tests first: agent/host write refused; competing CAS and replay; durable OFF
survives restart and refuses stale generation. Audit failure cannot commit enable.
Use a dedicated policy namespace outside generic account records; generic
person `records.put` cannot bypass this store's audit/kill checks.
Depends: S1, OPEN 3/6; existing account-admission/storage adapters, no public ingress.
Avoids: C2/C4 roots; generic `AccountRecords.cs` stays person-only.
### S2b - Authenticated policy relay ingress (340 WHOLE)
Files: L `RelayApp.cs`, `RelayHub.cs`; new L `FleetRolePolicyIngress.cs`;
new T(L) `FleetRolePolicyIngressTests.cs`.
Tests first: admitted same-account host reads versioned policy; pending/revoked/
foreign hosts refused; stale/unavailable policy fails closed; host/agent policy
writes refused; person writes require S2's CAS/audit/kill checks, and generic
record writes cannot change policy. Wire S2's store through dedicated host-read
and person-only policy-write routes; S12/S13 use the latter with existing person
authentication. Generic `records.get`/`records.put` remains person-only and
cannot address the policy namespace; no `AccountRecords.cs` kind change.
Depends: S2, OPEN 3/6, C7 custody release. No seat CAS or host launch wiring yet.
### S3 - Receiver policy and live-caller adapter (320 WHOLE)
Files: new H `FleetRoleAuthorityReader.cs`; H `FleetRoleAuthorization.cs`;
new T(H) `FleetRoleAuthorityReaderTests.cs`.
Tests first: forged role/process/chain, revoked membership and foreign receiver
refused; offline/stale/account OFF refuses; local ceiling intersects account cap.
Depends: S2b, OPEN 3/4/6. Avoids: C1-C4 roots; internal evidence is not a wire DTO.
### S4a - Receiver durable reservations (350 WHOLE)
Files: proposed H `FleetRoleAccounting.cs`; T(H) `FleetRoleAccountingTests.cs`
(reuse the C1 lead's follow-on names/work if assigned, do not create a rival store).
Tests first: concurrent last-slot admission; pending/uncertain count as live;
restart/torn state fails closed; exact Reserve replay changes no state/audit.
Depends: C1 rebind and assigned follow-on, S1, OPEN 1/6. Avoids: grant counters,
`AgentAuditLog.cs` and rotation files; reuse anchored accounting digest route.
### S4b-r - Account spend store and authenticated ingress (360 WHOLE, proposed)
Required if OPEN 1 chooses the shared caller budget; not an approved assignment.
Files: new L `FleetRoleSpendStore.cs`, `FleetRoleSpendIngress.cs`;
L `RelayApp.cs`, `RelayHub.cs`; new T(L) `FleetRoleSpendIngressTests.cs`.
Tests first: attested live account/seat caller only; concurrent cross-receiver
last-slot charge; exact/conflicting replay; durable trailing window and restart;
stale epoch/policy, foreign host, agent store write and untrusted clock refused.
Keep spend outside generic records writes; no caller can erase or refund it.
Bind authenticated receiver reservations and audited charge before possible effect.
Depends: S2b/S7/S9b, OPEN 1/3/6, C7 custody release. S9b supplies authenticated
current seat/epoch reads; no Host dispatch wiring yet.
Remeasure store/ingress together; if over cap, split into separately assigned,
disabled store and ingress slices. S4b's 330 estimate includes neither.
### S4b - Hourly spend and exact-effect reconciliation (330 WHOLE)
Files: S4a accounting/source test files; new H `FleetRoleSpendCoordinator.cs`;
new T(H) `FleetRoleSpendCoordinatorTests.cs` only if OPEN 1 requires that service.
Tests first: two receivers cannot overspend chosen caller budget; restart/clock
rollback; ending does not refund spend; identical Commit/Release is a no-op.
Depends: S4a, approved OPEN 1; shared budget also needs S4b-r and OPEN 3/6.
Exact process-generation exit/no-start proof releases live
capacity, never silence. Avoids: C1/C2 shared audit/grant/launch files.
### S5 - Attributed effect-audit and stop proof (360 WHOLE)
Files: H `FleetRoleAuthorization.cs`, `AgentAuditLog.cs`, `GateLaunchAudit.cs`;
new T(H) `FleetRoleEffectAuditTests.cs`.
Tests first: principal/chain/request/policy version bound to intent and terminal;
failed intent starts nothing; lost terminal remains unconfirmed; role stop proof
requires its exact audited process, not a fake grant ID or grant-match bypass.
Depends: C1 rebind, S3/S4b, OPEN 6, C1/C6 custody release. Extend existing ingress,
persisted role metadata and `Started` proof; preserve grant replay/stop behavior.
Avoids: these owned files until release; no parallel success log. Split if >399.
### S6 - Local worker launch/end composition (360 WHOLE)
Files: H `AgentPipeLaunch.cs`, `FleetStopCommands.cs`; new H
`FleetRoleDispatch.cs`; new T(H) `FleetRoleDispatchTests.cs`.
Tests first: recorded lead can launch/end worker without process grant; workers,
lead targets and forged target roles refused; workspace/permission/kill gates
rechecked just before effect; capped launches still allow authorized safe ends.
Depends: S3-S5, OPEN 4, C2-C4 custody release; no wired/enabled ingress yet.
Avoids: owned files until release; grants/person paths remain unchanged.
### S7 - Remote role envelope and source attestation (300 WHOLE)
Files: new P `FleetRoleAction.cs`; new H `FleetRoleRemoteAttestation.cs`;
new T(P) `FleetRoleActionTests.cs`; new T(H) `FleetRoleRemoteAttestationTests.cs`.
Tests first: source attests only live host-recorded role/chain; wrong account,
audience/action/request/payload, expired proof and caller-supplied seat refused.
Depends: S3, OPEN 6; no receiving ingress yet. Avoids: C2/C3 existing launch DTOs.
### S8 - Remote receiver and final dispatch fence (360 WHOLE)
Files: H `FleetRemoteLaunch.cs`, `FleetRemoteEnd.cs`; new H
`FleetRoleRemoteDispatch.cs`; new T(H) `FleetRoleRemoteDispatchTests.cs`.
Tests first: independently configured receiver refuses; OFF between preparation
and dispatch blocks launch/end; replay never relaunches; altered principal or
payload conflicts; disconnect after possible effect is unconfirmed, not retryable.
Depends: S6/S7, OPEN 3/4/6; composition via S16. Avoids: C2-C4 composition roots.

### S9 - Per-seat successor CAS and fencing (350 WHOLE)
Files: new L `FleetRoleSeatStore.cs`; new T(L) `FleetRoleSeatStoreTests.cs`;
reuse R `RoleClaim.cs` types without changing its authority contract.
The store owns typed ended/handover/unavailable eligibility and disposition
records, their persistence, and person abort/recovery state transitions.
Verify authenticated eligibility atomically BEFORE reserving/fencing the old epoch;
neither a caller-supplied assertion nor an ingress/Host check substitutes.
Tests first: competing successors yield one pending holder; exact predecessor/
epoch required; old authority fenced before activation; two same-class seats
independent; crash/uncertain registration keeps reservation occupied.
Add no-proof/healthy-holder/self-declared unavailable refusal; authenticated
handover/ended/person declaration; person-only abort/recovery preserving all
unknown work and the old fence. Recovery cannot bypass eligibility or drain.
Depends: S2, OPEN 2/3/6. Avoids: C2/C3 provenance, no timeout succession.
This store-only seam launches nothing and needs no hourly spend service.
S4b consumes its verified seat state via S9b; S10 still needs charged launch gates.
Use a dedicated seat namespace outside generic account records; typed seat CAS
cannot be bypassed by a generic person record write.
Store-only seam: host-requested successor CAS remains unavailable until S9b's
handler and S9p's complete mutation-route integration.

### S9b - Authenticated host seat-CAS relay ingress (340 WHOLE)
Files: L `RelayApp.cs`, `RelayHub.cs`; new L `FleetRoleSeatIngress.cs`;
new T(L) `FleetRoleSeatIngressTests.cs`.
Tests first: authenticated live lead/chain/seat/predecessor binding; foreign,
pending/revoked hosts, stale epoch and OFF refused; competing requests reserve
once; replay/uncertain response cannot appoint another holder.
Add authenticated same-account host current-seat/epoch reads, stale/unavailable
read refusal and agent/host disposition-write refusal for S4b-r's authority source.
Successor handler tests also refuse missing/forged eligibility before any seat
mutation; ended/handover/person-disposition proof reaches S9's atomic check.
Build the dedicated attested handler, never generic records writes.
Only the authenticated read route is registered here. The successor mutation
route stays UNREGISTERED, not merely policy OFF, until S9p wires the complete
store/eligibility/disposition checks; no relay deploy can expose a partial fence.
Depends: S9/S7/S2b, OPEN 2/3/6, C7 custody release. S9's pure store does not
depend on this ingress; successor effects remain unwired until S16a.

### S9p - Person succession disposition and recovery (340 WHOLE, proposed)
Required for OPEN 2's recommended unavailable/abort/recovery path, not yet assigned.
Files: new L `FleetRoleSeatDispositionIngress.cs`; L `RelayApp.cs`, `RelayHub.cs`;
L `FleetRoleSeatStore.cs` for authenticated disposition persistence/integration;
new H `FleetRoleSeatPersonCommands.cs`; H `Program.cs`;
new T(L) `FleetRoleSeatDispositionIngressTests.cs`;
new T(H) `FleetRoleSeatPersonCommandsTests.cs`.
Person-facing surface: person-only host CLI unavailable/abort/recover commands,
run by the person outside an agent session. The CLI prepares the exact request;
an enrolled person device approves/signs it through the supported person-auth route,
not the host key or ancestry guard alone. OPEN 6 must bind that signer/approval
transport; if unavailable, keep the CLI unavailable rather than invent approval.
No new key. S9's store owns the records/transitions; this slice integrates them.
Tests first: agent ancestry, host-only signature, foreign/revoked person or mismatched
predecessor/seat/epoch refused; person declaration precedes fence and is audited;
abort preserves old fence/unknown work; recovery cannot reopen old epoch or skip drain.
Typed account route cannot be bypassed by generic records writes or host seat CAS.
Wire S9b's successor mutation route only with S9's atomic eligibility proof and
these complete disposition checks. Missing records/proofs refuse before mutation;
default-off policy and S16b's full enablement gate still apply after registration.
Depends: S9b, approved OPEN 2, OPEN 3/6, C4/C7 custody release. No agent command or
successor effect enabled. Remeasure; split ingress/CLI into separately assigned,
disabled slices if needed. S12/S13 policy views are not a substitute for this route.

### S10 - Successor permission and custody continuation (350 WHOLE)
Files: H `FleetRoleAuthorization.cs`; new H `FleetRoleContinuation.cs`;
new T(H) `FleetRoleContinuationTests.cs`.
Tests first: any admitted lead replaces Chief; other class only Chief/outgoing
holder; fresh credential at nonzero depth keeps seat/class/lanes/open-PR custody
and permission; worker/forged predecessor cannot inherit; global OFF refuses.
Add person-disposed unavailable/handover eligibility and missing S9p proof refusal;
no-start/uncertain successor recovery retains the old fence and cannot blind-retry.
Depends: S9b/S9p/S5, OPEN 2/5; no runtime launch yet. Avoids: C2/C3 `RoleFor` edits.

### S11a - Bounded class-seat scaling (320 WHOLE)
Files: new L `FleetRoleSeatScaler.cs`; new T(L) `FleetRoleSeatScalerTests.cs`.
Tests first: Chief scales existing classes within ratios/total-seat cap; agent
cannot create class or raise bounds; busy/uncertain-custody seat cannot close.
Closed/reopened/replaced seat preserves unexpired spend and budget lineage.
Seat creation alone is not complete scaling: first-holder launch/provenance must
be admitted and wired under OPEN 7 before the seat can become usable.
Depends: S9/S10, OPEN 5/7; consume approved Fleet config, no config rollout.
For OPEN 1's shared budget, also depend on S4b-r's implemented spend service.
Avoids: C1-C5 and Fleet 1571 files; no unapproved timer/controller enabled.

### S11b - Class/subject routing to current seat holder (320 WHOLE)
Files: new R `FleetRoleClassResolver.cs`; new T(R)
`FleetRoleClassResolverTests.cs`; reuse `RoleResolver.cs`, no lifecycle authority.
Tests first: owning seat wins, otherwise least-loaded verified seat; incomplete
custody/load, duplicate holders and stale epochs HOLD; successor keeps seat route.
Depends: S9-S11a, OPEN 5, roster transport/verified custody producer prerequisites.
Avoids: C2 roster producer/docs; no name-derived authority or per-machine side reads.

### S12 - Desktop policy control and audit view (350 WHOLE)
Files: new A `FleetRolePermissionViewModel.cs`; new U
`FleetRolePermissionView.cs`; new T(A) `FleetRolePermissionTests.cs`.
Tests first: OFF first use; person-confirmed save/CAS failure visible; one OFF
action updates account policy; principal/chain/predecessor/seat audit displayed,
unknown records explicit; no prompts, paths, credentials or answer capability.
Depends: S2b/S5/S10, OPEN 6. Avoids: C5 settings owners; integrate page in S16.

### S13 - Phone policy control and audit view (350 WHOLE)
Files: new `pwa\js\fleet-role-permission.js`, `pwa\js\ui\fleet-role-permission-view.js`;
new `pwa\test\unit\fleet-role-permission.test.mjs`.
Tests first: authorized person toggles OFF, failed write is not success; stale
policy/audit explicit; lineage same as desktop; host/session cannot act as person.
Depends: S2b/S5/S10/S12, OPEN 6; dedicated policy writes use existing person gates.
Avoids: C6 `fleet.js`/`main.js` and shared signer/roster files until S16.

### S14 - Native no-grant CLI contract (300 WHOLE)
Files: new H `FleetRoleCommands.cs`; new T(H) `FleetRoleCommandsTests.cs`.
Tests first: strict worker/successor arguments; no role/seat self-appointment;
refused versus queued/unconfirmed distinct; no retry/HA fallback after uncertainty.
First-holder arguments stay refused until OPEN 7's distinct admission is wired.
Depends: S8/S10, OPEN 2/6/7. Avoids: C2-C4 roots; no agent command changes policy.

### S15 - Fleet Host transport adapter (300 WHOLE, separate Fleet PR)
Files: proposed new `tools\launch-role-session.ps1` and
`tools\tests\launch-role-session.Tests.ps1` in slipgates-fleet.
Tests first: native/mock receipts preserve request/principal/predecessor binding;
launch refusal/cap/trust/kill ends attempt; uncertainty never retries or falls back.
Depends: S14, OPEN transport/custody admission in Fleet; use canonical live registry,
not copied tools/login. Avoids: Fleet 1571 and all unreleased Fleet-owned files.

### S16a - Host ingress and successor provenance wiring (360 WHOLE)
Files: H `Program.cs`, `SessionService.cs`; D `LaunchProvenance.cs`,
`LaunchService.cs`; new T(H) `FleetRoleIngressTests.cs`.
Tests first: each local/remote/CLI ingress reaches receiver's dispatch fence;
only authorized successor records inherited role; script/HA/legacy paths cannot
bypass it; unknown outcome never creates another holder or grants answer/trust.
OPEN 7 must supply distinct first-holder admission/provenance, not successor
inheritance; test competing first holders and uncertain registration fail closed.
Depends: S6-S14, OPEN 2/3/7, C2-C4 release. Avoids: those files until release;
if measured wiring exceeds cap, split ingress and provenance with both disabled.

### S16b - UI/roster integration and cutover evidence (350 WHOLE)
Files: U `SettingsView.xaml.cs`; `pwa\js\main.js`; L `RosterFields.cs`;
new T(A)/T(L) `FleetRolePermissionWiringTests.cs`;
new `pwa\test\unit\fleet-role-permission-wiring.test.mjs`;
`docs\design\fleet-launch-by-role.md`, `docs\design\fleet-grants.md`,
`docs\owner-decisions.md` (the December 1 21:35/21:40/21:45 amendments,
with issue/comment provenance, supersession and no rollout claim).
Tests first: desktop/phone control reachable; authorized complete audit/seat
projection visible, unknown explicit; kill reaches every ingress and successor;
old-host capability mismatch refuses rather than silently treating config as live.
Depends: S2b/S9b/S11b-S16a, C1/C2/C5/C6/C7 release, OPEN 6.
Avoids owned files until release; the decision record counts in measured scope.
Remeasure: split UI, roster and doc closure if needed; none claims partial availability.

## Completion gate

Only the last validated slice uses `Fixes` with the full issue URL; this design
and intermediate slices use `Part of`. Verify every Done-when item and amendment:
person control/caps (S1-S4, S12/S13), every receiving host (S6-S8/S16a),
successor/seat inheritance and routing/scaling (S9-S11), visible audit (S5/S12/S13/
S16b), one fleet-wide kill (S2/S3 plus all dispatch/continuation paths), and
person-only boundaries (negative cases throughout). Scaling also requires OPEN 7's
first-holder admission/provenance wired and verified at S14/S16a, not just empty
seats. All OPEN rulings, custody releases and cross-project/Fleet prerequisites
must be resolved and recorded.
Host policy reads and successor CAS require S2b/S9b/S9p's implemented authenticated
relay routes, not only OPEN 6's wire decision. Before `Fixes`, verify S16b updates
both canonical designs and `docs\owner-decisions.md` with all three amendments.
If OPEN 1 selects the shared budget, require implemented S4b-r account spend
storage/ingress and authenticated seat reads, not a Host-only coordinator.
If OPEN 2 selects its recommended recovery, require S9p's person-authenticated
unavailable/abort/recover ingress and person-facing commands with audit and
exact seat/epoch proof. The S9 store and host-only S9b route cannot substitute.
No source, tests, host configuration, credentials, deployment or live agent
experiment is changed here. CI/independent receipts and merge judgment remain
with Quality/Chief; the mandatory author self-review is not a receipt.

[issue]: https://github.com/danswett/agent-bridge/issues/5054
[seats]: https://github.com/danswett/agent-bridge/issues/5054#issuecomment-7336111834
[contract]: fleet-launch-by-role.md
[grants]: fleet-grants.md
[role-ids]: role-ids.md
[recorded-role]: https://github.com/danswett/agent-bridge/pull/4433
[fleet-config]: https://github.com/danswett/slipgates-fleet/pull/1571
[rebind]: https://github.com/danswett/agent-bridge/pull/5431
[wide-pr]: https://github.com/danswett/agent-bridge/pull/5128
[task-profile]: https://github.com/danswett/agent-bridge/pull/5441
[resume-pr]: https://github.com/danswett/agent-bridge/pull/4517
[end-pr]: https://github.com/danswett/agent-bridge/pull/5199
[pipe-pr]: https://github.com/danswett/agent-bridge/pull/3463
[roles-pr]: https://github.com/danswett/agent-bridge/pull/2914
[roles-fix]: https://github.com/danswett/agent-bridge/pull/3178
[stop-pr]: https://github.com/danswett/agent-bridge/pull/4080
[queue-pr]: https://github.com/danswett/agent-bridge/pull/5191
[trust-pr]: https://github.com/danswett/agent-bridge/pull/5144
[settings-pr]: https://github.com/danswett/agent-bridge/pull/5156
[read-only-pr]: https://github.com/danswett/agent-bridge/pull/5079
[workspace-pr]: https://github.com/danswett/agent-bridge/pull/5078
[launch-settings-pr]: https://github.com/danswett/agent-bridge/pull/4292
