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
2. **OPEN succession fence:** reconcile the issue's unreachable/handover amendment
   with [older role-ID confirmed-stop rules][role-ids] and current authority pause.
   Specify the authoritative old-epoch fence, drain and crash recovery proof.
   No timeout takeover or new authority rollout is inferred from this document.
3. **OPEN kill linearization:** specify ordering between account policy revocation,
   dispatch authorization and an already-started effect. No cached lease or
   best-effort flag fanout proves "at once"; disconnected/stale reads fail closed.
   Revoking authority does not by itself kill already-running sessions.
4. **OPEN end scope:** decide whether a lead may end any recorded worker or only
   workers in its authorized lanes/custody. Until decided, do not broaden stop
   authority beyond existing exact-process/custody safety gates.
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
state; receiver accounting belongs in host-owned durable state, never a repo,
worktree, session environment or roster display claim. Roster is the verified
session-fact read model, not an alternative command/permission database.
Missing, partial, stale or conflicting observations are unknown, never zero load,
no custody, ended, permission or a free seat.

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
Depends: S2b, OPEN 3/6. Avoids: C1-C4 roots; internal evidence is not a wire DTO.
### S4a - Receiver durable reservations (350 WHOLE)
Files: proposed H `FleetRoleAccounting.cs`; T(H) `FleetRoleAccountingTests.cs`
(reuse the C1 lead's follow-on names/work if assigned, do not create a rival store).
Tests first: concurrent last-slot admission; pending/uncertain count as live;
restart/torn state fails closed; exact Reserve replay changes no state/audit.
Depends: C1 rebind and assigned follow-on, S1, OPEN 1/6. Avoids: grant counters,
`AgentAuditLog.cs` and rotation files; reuse anchored accounting digest route.
### S4b - Hourly spend and exact-effect reconciliation (330 WHOLE)
Files: S4a accounting/source test files; new H `FleetRoleSpendCoordinator.cs`;
new T(H) `FleetRoleSpendCoordinatorTests.cs` only if OPEN 1 requires that service.
Tests first: two receivers cannot overspend chosen caller budget; restart/clock
rollback; ending does not refund spend; identical Commit/Release is a no-op.
Depends: S4a, OPEN 1; exact process-generation exit/no-start proof releases live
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
Depends: S6/S7, OPEN 3/6; composition via S16. Avoids: C2-C4 composition roots.

### S9 - Per-seat successor CAS and fencing (350 WHOLE)
Files: new L `FleetRoleSeatStore.cs`; new T(L) `FleetRoleSeatStoreTests.cs`;
reuse R `RoleClaim.cs` types without changing its authority contract.
Tests first: competing successors yield one pending holder; exact predecessor/
epoch required; old authority fenced before activation; two same-class seats
independent; crash/uncertain registration keeps reservation occupied.
Depends: S2/S4b, OPEN 2/6. Avoids: C2/C3 provenance, no timeout succession.
Use a dedicated seat namespace outside generic account records; typed seat CAS
cannot be bypassed by a generic person record write.
Store-only seam: host-requested successor CAS remains unavailable until S9b.

### S9b - Authenticated host seat-CAS relay ingress (340 WHOLE)
Files: L `RelayApp.cs`, `RelayHub.cs`; new L `FleetRoleSeatIngress.cs`;
new T(L) `FleetRoleSeatIngressTests.cs`.
Tests first: authenticated live lead/chain/seat/predecessor binding; foreign,
pending/revoked hosts, stale epoch and OFF refused; competing requests reserve
once; replay/uncertain response cannot appoint another holder.
Wire S9's store through the dedicated attested route, never generic records writes.
Depends: S9/S7/S2b, OPEN 2/3/6, C7 custody release. S9's pure store does not
depend on this ingress; successor effects remain unwired until S16a.

### S10 - Successor permission and custody continuation (350 WHOLE)
Files: H `FleetRoleAuthorization.cs`; new H `FleetRoleContinuation.cs`;
new T(H) `FleetRoleContinuationTests.cs`.
Tests first: any admitted lead replaces Chief; other class only Chief/outgoing
holder; fresh credential at nonzero depth keeps seat/class/lanes/open-PR custody
and permission; worker/forged predecessor cannot inherit; global OFF refuses.
Depends: S9b/S5, OPEN 2/5; no runtime launch yet. Avoids: C2/C3 `RoleFor` edits.

### S11a - Bounded class-seat scaling (320 WHOLE)
Files: new L `FleetRoleSeatScaler.cs`; new T(L) `FleetRoleSeatScalerTests.cs`.
Tests first: Chief scales existing classes within ratios/total-seat cap; agent
cannot create class or raise bounds; busy/uncertain-custody seat cannot close.
Seat creation alone is not complete scaling: first-holder launch/provenance must
be admitted and wired under OPEN 7 before the seat can become usable.
Depends: S9/S10, OPEN 5/7; consume approved Fleet config, no config rollout.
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
Host policy reads and successor CAS require S2b/S9b's implemented authenticated
relay routes, not only OPEN 6's wire decision. Before `Fixes`, verify S16b updates
both canonical designs and `docs\owner-decisions.md` with all three amendments.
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
