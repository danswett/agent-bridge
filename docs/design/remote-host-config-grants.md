# Person-issued remote host-setting grants

Status: DESIGN ONLY. Part of [issue 4834][issue] and [epic 5435][epic].
Baseline: `83e9760aa432c9f61966dbb277ab9ac04e18d6c1`.
This proposes a separately admitted agent route, not permission to change a live
host, issue a grant, weaken guard 67 or advertise a working remote editor.
Unresolved choices below require Engineering/Quality admission before wiring.

## Scope and existing ownership

The no-RDP gap is an agent's guarded `config set` refusal without a remote
host-setting route. The proposed route carries a person-issued, capped,
revocable authorization to the receiving host; it never makes an agent a person.
Current CLI ancestry/permission/trust guards remain unchanged outside it.

Reuse, do not reimplement, the merged foundations: [4849][journal] supplies the
dormant witnessed journal; [4851][fence] the cooperating config writer lease;
[4853][resource] the laneDelivery resource; [4946][acceptance-pr] the
[Phase A acceptance matrix][acceptance]. Main also documents the dormant
`HostConfigChanges` coordinator in [host config][config]. These are not an
authenticated grant receiver or product-only execution proof.

The reserved [Phase A protocol][phase-a] is **person-only**. Its
`manage.config.*` operations and two-minute person ManageCommand are not
repurposed for agents. [AP6][ap6] owns person-confirmed `agents.*` editing.
[Fleet role permission][roles] and [open design 5457][role-slices] own launch,
end, seats and succession, not settings. This document changes none of them.
[Fleet grants][fleet-grants] is historical launch/stop prior art, not a host-change
grant, issuer or enabled UI. New host-setting authority needs separate admission.

## Allowed actions and person-only boundaries

The proposed first implementation is one leaf, not a generic JSON/shell setter:

| Operation | Exact scope |
|---|---|
| Inspect | Configured/effective `agentMessaging.laneDelivery`, enforcement/capability status, current full-config revision and authorized change history only |
| Change | Exact key `agentMessaging.laneDelivery`; `set` with a boolean or `unset` without a value, including null; grant explicitly lists each permitted operation/value |
| Agent undo | Latest eligible applied ordinary change by this exact subject/grant; inverse must itself be within current grant scope and a fresh revision |
| Person undo | One-step app action with fresh person confirmation of the inverse and current revision; independent of an expired/revoked agent grant |

No prefix/wildcard keys, bulk patches, file paths or arbitrary arguments.
Unset restores absence, not a fabricated false value; the app shows its current
effective result. An inverse from false to true is a widening, not automatically
allowed because the forward change was narrowing. Inspect requires explicit
read scope; it exposes neither full config nor another subject's private history.
Enabling laneDelivery needs the current explicit messaging-on/lite-kill gates;
changing this leaf does not enable messaging or release any kill. Consumers read
it afresh; no restart is bundled, and a save cannot undo previously routed work.
**OPEN owner-act delegation:** current documentation reserves lane enablement to
a separate owner act. Decide whether exact person-confirmed grant scope can
delegate `true`, and who may issue that scope. Until admitted, `true` and any
unset/inverse that would enable the lane stay unavailable; no grant substitutes
for the owner-act rule. This gates S1 scope validation and S11 enablement.

Still excluded: `agents.*`, launch/workspace/permission settings, installs,
updates, restarts/stops, host flags/environment, sign-in, credentials or movement
from existing stores, hooks, folder/workspace trust, prompt answers, kill-switch
management and grant issue/renew/rebind/revoke. The issue's broader SRE scope is
not approval for this product route to perform those actions. Existing separately
authorized messaging remains unchanged. Roles, successor seats and child sessions
inherit no setting grant; neither a role label nor a launch permission is proof.
Additional keys/actions need a separate exact allowlist, effective-policy analysis,
person control, resource/undo adapter and negative tests before admission.

## Grant and person issuance

Proposed immutable, versioned document; strict duplicate/unknown/wrong-case field,
type, enum and bound validation. ID is a selector, never a bearer credential.
Mutable usage and revocation are separate authenticated host/account state.

| Field | Proposed binding |
|---|---|
| Identity | Random nonzero UUID, version, immutable generation and canonical document digest |
| Issuer | Verified person account and issuing app device, confirmation digest and UTC issue time; no caller-set person boolean |
| Subject | One exact account/source-host/session/credential/process-generation tuple, authenticated from host records |
| Audience | Exact same-account receiving device and profile; display names never route or authorize |
| Scope | Explicit read/history/change/undo actions and exact leaf, operations and boolean values; no omitted/default widening |
| Caps | Required positive bounded total and rolling-hour mutation admissions, hourly <= total; one pending mutation per audience/profile |
| Lifetime | Explicit UTC not-before and finite expiry; no agent extension or automatic renewal |

Proposed initial UI suggestions are eight hours, 20 total and five/hour, narrowed
by person-set receiving-policy ceilings. **OPEN lifetime/cap limits:** decide the
schema maxima and whether an explicit person-selected until-revoked form is
needed. Launch-grant lifetime decisions do not silently define setting grants.
Until resolved, do not implement defaults/maxima as approved product policy.

Person app flow: select verified target/profile and live subject, permitted
values/actions, caps and expiry; inspect actual/effective values and unavailable
capabilities; confirm the exact host-derived summary/digest. Changing any field
invalidates confirmation. Cancel/dismiss/expiry submits nothing. A verified
person-device/roster/presence path signs issuance, never an agent `capSign`,
app automation, prompt text or same-account host key alone.
**OPEN person proof:** the signed-device roster binding in
[issue 55][roster-issue] and an independently admitted fresh person-presence/
confirmation producer are prerequisites, not an existing working signer.
Self-declared `app`/`pwa` kind is insufficient. S3 and all dependent UI/ingress
slices stay blocked on this proof; Phase A's missing producer is not supplied here.

The receiving host admits only the exact confirmed document under current
person authority, supported schema and narrower policy, with durable issuance
intent/terminal and a matching authenticated receipt. Only then does the app
show Active. Offline issuance stays unsent/pending, never silently active.
Scope/subject/cap/expiry changes require person revoke plus new issuance;
no delegated grant creation, successor transfer or copied credentials.

Revocation is person-only and versioned in authenticated account authority,
with receiving-host tombstones. Every new mutation requires a fresh authoritative
grant/revocation and applicable kill-policy check, not cached relay presence.
Disconnected/stale reads refuse; the app distinguishes requested revocation
from verified committed revocation. Never promise instantaneous global kill
from best-effort flag fanout. Already committed config remains visible and may
need person Undo; revocation does not silently reverse it.

**OPEN commit/revoke ordering:** define the trusted account authority and fence
that serialize revocation with the receiving host's final commit decision.
Specify the handling of an already-entered commit, crash and network partition.
Rechecking just before a filesystem replace is not proof of atomic cross-store
revocation. S6/S11 remain disabled until this protocol and its tests are admitted.

## Native request and receiving-host transaction

Proposed CLI shape, **not an installed command or fallback**:

```text
agent-bridge-host host-config change --machine <device-id> --profile <profile> --grant <id> --request <uuid> --revision <revision> --key agentMessaging.laneDelivery --operation set --value true
agent-bridge-host host-config undo --machine <device-id> --profile <profile> --grant <id> --request <uuid> --revision <revision> --change <uuid>
```

`unset` omits `--value`. Exact grammar/capability names and versioned wire/storage
schemas are **OPEN** in S1/S7; do not register these spellings prematurely.
Inspect/history are bounded native read operations, not permission to shell-read
config. No `config set`, generic `manage.config.set`, script, HA or RDP fallback.

The source host authenticates the local session credential and positively checks
its exact live process/ancestry; an environment ID is insufficient. It constructs
the subject from host records, checks current policy before/after signing and
attests only that subject over the existing authenticated same-account relay.
The remote source must differ from the receiving device; no local-agent loopback
may evade guards. Scripts/connectors/person-looking payloads are not subjects.

A dedicated agent envelope binds version/account/source/subject/audience/profile,
grant ID/generation, request ID, action, canonical payload digest, nonce and short
expiry (proposal: at most 120 seconds). Authentication and operation authority
remain distinct. Receiver verifies device/account admission, authenticated source
attestation, audience, freshness and replay; it cannot inspect a remote PID and
must not treat a wire `isLive` boolean as evidence. Membership/attestation freshness
and nonce persistence/restart semantics require explicit S7 admission.

Every receiving host executes its own gate, never a designated coordinator VM:

1. Authenticate and strictly parse; validate supported leaf/action and exact
   subject/grant generation against fresh authority. Missing evidence refuses.
2. Under the existing cooperating writer lease, load verified grant usage,
   tombstones and witnessed journal; reconcile pending evidence or refuse.
   Bind request to subject/audience/grant/action/payload. Exact recorded outcomes
   never execute again; changed bindings conflict. Reads require fresh current
   disclosure authority: an expired/revoked grant gives an agent no history
   access. An independently authenticated person may inspect authorized history.
3. Read the host's actual before-state and exact-byte full-config revision;
   compare the supplied revision. Reuse absence identity, UTF-8/BOM handling,
   1 MiB bounds, duplicate/full-schema validation and unrelated-setting
   preservation from the resource. Never repair a malformed baseline by default.
4. Check current grant scope/caps/time/policy and persist a witnessed admission
   intent, before/after leaf states, request binding and quota spend before an
   effect. New mutation admissions, including no-ops, failures and unknown
   outcomes, spend total/hourly quota; replay spends nothing. Pre-admission
   refusals use a separate bounded attempt limiter. Undo is another admission.
5. At execution, recheck the live authorization fence, expiry, policy and actual
   revision under the same lease, then use the existing checked atomic resource
   commit. No authorization or revision check is queued for later.
6. Verify displaced bytes/readback and durably witness the terminal outcome
   before returning Applied. Audit/receipt failure after a possible effect is
   Unconfirmed; pending/unconfirmed occupies the one mutation slot until verified
   reconciliation, never a reset, a new baseline or automatic repeat.

One durable transaction identity must bind quota and journal recovery: no
independent counter file that can refund spend after a committed config write.
Persist a monotonic observed-time watermark; rollback refuses new admissions,
forward jumps expire authority. Restart retains spend, tombstones and request
bindings. Full retention refuses new admissions rather than evicting live replay
coverage; exact bounds/pruning proof belong to S4. Never auto-resubmit an unknown
outcome with either the same or a new ID; explicitly inspect authorized history.

Resolution is a trusted receiving-host evidence-reconciliation path, surfaced
through person-authenticated app history, not agent repair or a person overriding
a missing witness. Only matching verified terminal evidence or independently
proved no-effect can settle a pending slot; config leaf equality alone cannot
prove which operation ran. Settlement is audited and preserves admission spend.
Ambiguous/missing evidence stays Unconfirmed and occupied, including for person
Phase A; no reset, forced close, automatic reapply or new baseline.
**OPEN reconciliation contract:** S4/S6 must specify the host recovery API,
acceptable proof and person-visible outcomes before integration. Expired/revoked
agents escalate to the person/lead rather than accessing history without authority.

## Audit, visibility and undo

Extend the existing host-setting journal/witness, not a parallel success log.
Record version/sequence/time; verified person issuer and agent subject/chain;
source/receiver/profile; grant ID/generation/digest; request/action/payload binding;
old/new leaf presence and boolean, before/after revisions; quota decision/spend;
prepared/applied/failed/unconfirmed outcome and fixed reason; inverse change ID.
No tokens, environment dumps, credentials, prompt bodies, raw config or arbitrary
peer text. Authorized app history shows old/new/who/grant and effective-policy
status, including absence, no-op, partial/unknown and offline/stale readings.

Durable intent precedes mutation; terminal evidence follows verified readback.
MACed bounded storage and an independent witness detect inconsistent loss/rollback.
Existing profile-local witness evidence does **not** detect restoration/deletion
of every matching file together. Account revocation/usage anchoring needs its own
approved failure model; no claim of administrator/same-user malware containment
or whole-profile anti-rollback without that independent authority proof.
Verified refusals use bounded sanitized audit rows; unauthenticated junk is
rate-limited without opening a grant store or filling attributed history.
Audit unavailable refuses before effect, otherwise remains Unconfirmed.

App Applied requires an authenticated exact-request receiver receipt, durable
terminal and readback, not submission or a success-shaped local toast.
Offer one-step Undo on eligible applied ordinary changes; the person reviews
and confirms the exact inverse/current baseline. Agent Undo additionally needs
fresh live subject/grant authority and allowed inverse scope. Reuse coordinator
eligibility: latest applied ordinary change, current leaf still matches and fresh
full-config revision; preserve unrelated edits. Missing before-state, unresolved
history or overlapping/newer leaf changes refuse, never restore the entire file.
Undo cannot reset counters, grant state, credentials, trust or routed work.

Receiver config/journal/usage live in its private host profile, never a repository,
session environment, shared worktree or another VM. Person authority/revocation
and approved anchors live in authenticated account state. A departing host makes
no changes; its spent/pending allocations remain, not transferred or recreated.
App closure loses no received transaction; source departure before dispatch
invalidates live-subject evidence. After possible effect, departure is Unconfirmed.
Re-enrollment/profile replacement requires new person admission, not copied state.

## Fixed refusals and honest outcomes

Proposed codes/text, pending S7 schema admission; local exit numbers are not
invented here. Receipts contain fixed fields, never unsanitized peer messages.
Exact operation replays carry `replayed: true` with the recorded outcome and
request binding, not a new success or admission. Fresh unauthenticated/malformed/
expired-envelope refusals spend no mutation quota; applicable transport and
authenticated attempt limits still apply. No refusal refunds an existing admission.

| Code | Person/agent-visible text |
|---|---|
| `person-required` | This action requires a person in the app; a setting grant cannot authorize it. |
| `bad-args` | The request arguments are malformed or unsupported; no change was admitted. |
| `envelope-invalid` | The envelope authentication, freshness or nonce check failed; no change was admitted. |
| `unsupported` | This host does not support this exact setting grant/action. No change was made. |
| `subject-invalid` | The live session/process authorization could not be verified. |
| `grant-unusable` | The grant is missing, expired, revoked or bound to another subject/target. |
| `scope` | This key, operation, value or inverse is outside the grant. |
| `policy` | Current host/account policy refuses this change; no bypass is available. |
| `authority-unavailable` | Current authority or revocation state is unavailable; no new change was admitted. |
| `capacity` | The mutation budget is exhausted or an earlier change remains unresolved. |
| `conflict` | The revision or request binding changed; inspect with current authority, or have a person inspect, before making a new request. |
| `invalid-config` | The baseline or candidate config is invalid; no repair was attempted. |
| `audit-unavailable` | Verified durable audit/accounting is unavailable; no new change was admitted. |
| `offline` | The target was unavailable before submission; nothing was submitted. |
| `unconfirmed` | A change may have occurred. Inspect verified history with current authority, or have a person inspect; do not resend. |

Queued/pending is not Applied. After send/intent/possible effect, cancellation,
disconnect or unknown receipt never becomes an offline/no-change refusal.
Pre-effect refused outcomes must be provably no-effect; otherwise Unconfirmed.

## Buildable ordinary slices and completion gates

Proposed WHOLE bands include added plus removed source/tests/wiring/docs.
Security-sensitive implementation targets the current 400 soft/460 hard band,
with each planned slice below 400; remeasure against its authorized base and
current repository rules. This document grants no file custody or stacking/launch
authority. Lead checks live ownership before assigning shared files; names below
are proposed seams, not permission to duplicate open owners. Every slice starts
with focused failing tests, uses fake clocks/stores/channels/process observations
and stays dormant until final integration. No live hosts/agents or load tests.

| Slice / WHOLE band | Bounded deliverable and tests that must fail without it | Dependencies |
|---|---|---|
| S1 / 240-320 | Protocol grant/request types and strict validator; exact leaf/value/subject binding, duplicate/unknown fields and expiry/cap bounds | OPEN schema, lifetime/caps, owner-act delegation |
| S2 / 260-350 | Authenticated account-authority store adapter and revocation versioning; person-only writes, CAS, stale/offline/tombstone restart refusal | S1; OPEN authority/commit fence |
| S3 / 260-350 | Person issuance core/verified receiver adapter, no UI wiring; changed confirmation, fake person, stale target and missing durable issuance receipt never Active | S1/S2; admitted roster/person-proof producer and custody release |
| S4 / 280-380 | Host quota/replay recovery seam bound to journal/witness; concurrent last admission, restart/clock rollback, full store, failed/no-op/unknown spend, altered replay | S1/S2; OPEN retention/independent anchor/reconciliation |
| S5 / 240-330 | Source live-subject attestation adapter; forged role/PID/env/script, process departure and revoked membership refuse signing | S1/S2; existing session/device auth |
| S6 / 280-380 | Dormant grant authorization around `HostConfigChanges`; stale revision, inverse outside scope, competing writers, revoke/kill during commit and torn terminal | S2/S4/S5; admitted atomic commit fence/reconciliation; resource/journal custody |
| S7 / 260-350 | Dedicated remote envelope/receiver adapter; wrong account/audience/profile, stale attestation, restart replay and unsupported capability; no person-protocol fallback | S1/S5/S6; OPEN wire/freshness/nonce rules |
| S8 / 240-330 | Native CLI source adapter, no root registration; strict change/unset/undo, fixed receipts, refused versus unknown and no retry/fallback | S7; CLI file custody |
| S9 / 260-350 | Desktop grant controls/audit/Undo core and view, not navigation wiring; person cancel/reconfirm, fake Active, stale history and narrowing inverse warning | S3/S4/S6; verified read/disclosure adapter and app custody |
| S10 / 260-350 | Phone equivalent through admitted roster/person-proof producer; cancelled/expired confirmation, unauthorized reads, offline revoke and unconfirmed Undo | S3/S7/S9; phone custody |
| S11a / 260-380 | Host/relay/CLI registration with default-off capability gate; every ingress reaches the same authority fence, legacy guards intact, older host refuses | S6-S8; all OPEN rulings and composition-root release |
| S11b / 260-380 | App/phone navigation, verified audit projection and acceptance doc; exact-head product-only mocked scenario proof, no partial availability claims | S9-S11a; UI/doc custody; final security/privacy/test gates |

If a row exceeds its band/cap, split its disabled seam and integration rather
than omit guards/tests. These are implementation estimates, not claims of current
ownership or receipts. The existing Phase A matrix stays unchanged and NOT RUN;
new grant scenarios require separate execution evidence.

Completion means person-controlled issuance/revoke and app-visible old/new/who/
grant/Undo; exact receiving-host authority and cap/replay enforcement through
native product transport; preserved person/trust/kill boundaries; admitted
revocation/partition/rollback semantics and all negative/unknown cases verified.
Only the last validated issue slice uses `Fixes` with the full issue URL;
this design and earlier slices use `Part of`. Independent exact-head review and
merge judgment remain Quality/Chief; author self-review is not a receipt.

[issue]: https://github.com/danswett/agent-bridge/issues/4834
[epic]: https://github.com/danswett/agent-bridge/issues/5435
[journal]: https://github.com/danswett/agent-bridge/pull/4849
[fence]: https://github.com/danswett/agent-bridge/pull/4851
[resource]: https://github.com/danswett/agent-bridge/pull/4853
[acceptance-pr]: https://github.com/danswett/agent-bridge/pull/4946
[acceptance]: remote-config-phase-a-acceptance.md
[config]: ../host-config.md
[phase-a]: ../protocol/v1-sessions.md#remote-lane-delivery-configuration-contract-only
[ap6]: agent-principals.md#511-person-confirmed-remote-app-policy-contract-proposed
[roles]: fleet-launch-by-role.md
[role-slices]: https://github.com/danswett/agent-bridge/pull/5457
[fleet-grants]: fleet-grants.md
[roster-issue]: https://github.com/danswett/agent-bridge/issues/55
