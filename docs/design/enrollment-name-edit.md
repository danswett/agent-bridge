# Enrollment after a display-name edit

**Design proposal; choice OPEN for the lead.** Recommend B: agree before freeze; restart after a later edit.
This note changes no implementation, authority, protocol, rollout or owner decision.
Part of [device approval](https://github.com/danswett/agent-bridge/issues/55).

## Evidence and exact failure

Baseline: [73e08f0b10b58547a6dc96eaf06921fe1f88bcc4](https://github.com/danswett/agent-bridge/commit/73e08f0b10b58547a6dc96eaf06921fe1f88bcc4).
The [review thread](https://github.com/danswett/agent-bridge/pull/4143#discussion_r4794740556) describes retained codes/transcript after `setName()`.
The v3 concern and existing v1 host failure are distinct. That PR's approving
models are absent here; join models/v3 primitives do not prove a wired ceremony.

In [EnrollmentExchange.cs](../../src/AgentBridge.Roster/EnrollmentExchange.cs),
`EnrollmentJoiner.Accepts` requires code2 matched, an unexpired attempt, an add by
the confirmed approver, method `code`, the matching transcript and `SameDevice`.
`SameDevice` compares `Name` as well as `Id`, `Platform`, `Kind`, `Presence`,
DH/signing keys, algorithms, host/capability key proofs and WebAuthn fields.
It compares key bytes, not array-reference equality.

[HostEnrollment.Describe](../../src/AgentBridge.Host/HostEnrollment.cs) captures `Attempt.Own`.
Suppose its name is `Desk`, both codes match, and the approver signs an otherwise identical add named `Office`.
Even with a valid verified chain and matching transcript, `SameDevice` is false.
`Status` therefore stays `pending` while the attempt exists; `Finish` refuses
with `not-added` before pinning. Expiry/cancellation may then end that attempt.
Neither outcome means the name edit changed a key or broke a signature.
A later rename entry does not affect acceptance: it examines the active add's
signed descriptor, not its subsequently renamed display label.

The v1 transcript in [Enrollment.cs](../../src/AgentBridge.Roster/Enrollment.cs)
binds account, channel handshake hash and both nonces, **not the descriptor/name**.
The roster signature still binds the add's name. The v2 host path retains its
host-key/proof and version-switch checks; it is not permission to accept v3.

The [v3 transcript contract](../protocol/devices.md) is stricter: both parties
agree on sanitized complete descriptor bytes `D` before commitment/nonce choice.
`T3` binds account, generation, channel, nonces and `D`; the add carries `D`
verbatim. `AcceptsCapSignAdd` already checks those exact bytes in C# and
[PWA enrollment.js](../../pwa/js/roster/enrollment.js).
An edit or re-encoding after freeze must restart; removing a name comparison
from v3 would violate that contract, even if the resulting JSON means the same thing.

## Invariants shared by all options

[Device approval](device-approval.md) sections 3/4 and [pairing and transfer](pairing-and-transfer.md) remain authoritative.
Name is display data, never identity, presence, a capability or grant.
Keep exact ID/DH/signing-key/algorithm/proof, kind, presence and platform checks.
Platform informs presence assessment, not independent authority. Never upgrade `presence: none`.
Changing one of these security-relevant fields requires its own enrollment,
not a name-edit exception.

Keep commit-before-offer, both personally entered codes, account/genesis
confirmation, an active unheld/non-probationary approver and fresh qualifying
person presence. Display-name editing cannot authorize signing.
Names are sanitized before signing under the existing hidden/control-character
rules and 64-scalar/256-UTF-8-byte bounds. Verification refuses invalid signed
names; it never repairs or re-encodes a signed descriptor.
Keep existing throttles, lockout history, expiry and version/rollout gates.
An unsupported negotiation must refuse explicitly, not silently downgrade.

## Options

### A. Do not compare the editable name

For v1 (and only explicitly supported v2), exclude **only** `Name` from the
enrollment identity comparison. Keep every other comparison above and all
verification/ceremony gates. The signed add's sanitized name becomes the label.
This matches the existing v1 UX allowing edits after code1 and resolves the
illustrated mismatch with the smallest implementation change and no new wire step.

Trade-off: the joiner can accept a label different from what it displayed.
That does not change keys, kind or presence, but can confuse a person's device
selection. Clarify the returned label without treating it as proof of identity.
This must be a version-scoped comparison, never a general relaxation of v3's
byte-exact acceptance. Supporting different name rules across versions costs tests.

### B. Compare the frozen descriptor; restart after an edit

Agree on the sanitized name on the same authenticated enrollment channel before
freezing. Preserve ID, platform, keys, kind and presence from the joiner's own
descriptor; a name proposal cannot replace those fields.
For v1/v2 compare the agreed frozen descriptor's fields at acceptance;
for v3 freeze exact `D` before commitment and keep byte-exact acceptance.
Do not update the expected descriptor by copying the returned signed add.

For a host, show the sanitized proposal in its local joining client;
require the joining person's explicit acceptance before commitment.
No client/acceptance means no changed-name agreement, not automatic acceptance.
The host derives a new immutable snapshot from its own security fields plus
that locally accepted name; it replaces the pre-commit attempt snapshot under
its lock, not the signed add or configured machine name. This local UX/seam is
**new proposed work**, not an existing host ability or an approving signature.

A pre-freeze name edit changes the proposal; it cannot produce a commitment
until both ends agree. A post-freeze edit ends the old exchange and requires
an explicitly started new one, fresh nonces, both code checks and fresh person
approval. Clear old codes, transcript, matched/ok flags, genesis confirmation
and pending signing/presence results. Stale asynchronous results cannot sign,
pin, or mutate the new attempt; key them to the attempt and frozen descriptor.
Preserve lockout history and existing throttles, and do not extend the current
attempt's deadline. A genuinely new attempt uses the existing admission rules.

Trade-off: more state/wire coordination and another ceremony after an edit;
v1's post-code1 edit UX changes and needs an explicit approved design delta.
It keeps the name visible to both parties consistent without weakening
keys/kind/presence, and follows the existing v3 rule rather than inventing one.

### C. Freeze name edits after code1

Disable name edits after code1, retaining full descriptor comparison.
Enforce in the model/host, including late callbacks/alternate callers, not just the text box.
To choose a different name, cancel/re-enroll or use the separately authorized
signed rename operation after successful enrollment. Never rewrite an old add.

Trade-off: simpler UI/state than B, but no late correction within the ceremony.
Keys/kind/presence stay unchanged, yet locking after code1 alone does not ensure
the joiner and approver agreed on earlier edits. It is also **too late for v3**,
which freezes before commitment. Making C safe needs earlier agreement/freeze
plus strict locking, and changes the documented v1 editable-name UX.

## Recommendation and placement

Recommend **B**, OPEN for the lead, because it gives both sides one agreed label
and preserves v3's existing exact-descriptor rule. A is a defensible smaller
v1-only fix if the lead prioritizes compatibility; it must not be applied to v3.
No option is implementation admission or a new person-presence mechanism.

The host owns its local attempt; enrolling/approving Windows/PWA own their UI/ceremony state.
No particular machine is a fleet enrollment authority. Losing either endpoint
ends that attempt; other nodes continue operating. A replacement endpoint starts
fresh, never resumes cached codes or accepts a machine/name as authority.
Ephemeral transcripts/proposals remain private attempt state, not telemetry.
Existing protected lockout storage survives restart; accepted signed roster
entries remain in the relay and independently verified device copies.

## Proposed ordered buildable slices

**The following plan applies only if B is selected** and remains blocked on
the lead's choice and existing ceremony/presence dependencies.
Budgets below are planning targets for additions + deletions across the WHOLE PR,
including tests/docs; every actual slice must stay **under 400**, or split again.
In each slice write the focused failing behavior tests first, then the matching
small implementation; publish a buildable green pair, never a deliberately red PR.
Preparatory APIs stay unwired until their callers and protocol are authorized.

1. **Name agreement value (target 260 WHOLE).** Tests first: new
   `tests/AgentBridge.Roster.Tests/EnrollmentDescriptorTests.cs`: sanitized
   agreement, over-limit refusal, mismatched proposals, and rejection of
   changed ID/keys/platform/kind/presence. Add a bounded immutable selection
   helper in new `src/AgentBridge.Roster/EnrollmentDescriptor.cs`, reusing the
   existing sanitizer/descriptor rules. No signing or live caller yet.
2. **Freeze/restart lifecycle (target 320).** Tests first:
   `tests/AgentBridge.Roster.Tests/EnrollmentExchangeTests.cs` for a changed
   frozen name, explicit fresh exchange, stale transcript/result rejection,
   preserved counters/deadline and unchanged security-field refusals;
   Add existing-behavior guards in `RosterCapSignTests.cs` for changed name/
   re-encoded `D` rejection; those guards need not fail the current primitives.
   Add the lifecycle seam in `EnrollmentExchange.cs`, using the selection
   helper and existing `Enrollment.cs` primitives, without altering v1/T3 domains.
3. **Host attempt binding (target 340).** Tests first:
   `tests/AgentBridge.Host.Tests/HostEnrollmentTests.cs` reproduces `pending`/
   `not-added`, then succeeds only with the agreed descriptor and fresh codes;
   local confirmation is required; stale `FinishAsync`, another channel/
   approver, expiry and lockout still refuse.
   Implement the internal pre-commit agreement/restart seam in
   `src/AgentBridge.Host/HostEnrollment.cs`; keep existing public/wire defaults.
4. **Host wire/local contract (target 340).** Tests first:
   `HostEnrollmentTests.cs` covers bounded proposals, local acceptance before
   commit, same-channel binding and unsupported-peer refusal. Wire the seam
   through `HostEnrollment.Remote` and the existing `HostControl.cs`/
   `AgentBridge.Local/HostOps.cs` boundary; document new operations in
   `docs/protocol/devices.md` and `docs/protocol/local-pipe.md`.
   Keep existing nonce bounds; do not silently reuse/widen their decoder.
5. **Windows coordinator, still unwired (target 280).** Tests first:
   `tests/AgentBridge.App.Tests/DeviceApprovalTests.cs`: local proposal acceptance,
   agreement before freeze, stale agreement/result rejection, and off/no-presence
   still creates no approving path. Add a small pure coordinator
   under `src/AgentBridge.App.Core/DeviceApproval/EnrollmentNameSelection.cs`
   with test adapters only. Do not integrate the existing `JoinViewModel.cs`:
   it owns no name editor, and the approver is the actor editing the name.
6. **PWA coordinator parity, still unwired (target 300).** Tests first:
   `pwa/test/unit/device-approval.test.mjs` for the same agreement/edit/order
   events through test adapters; `roster-state.test.mjs` adds exact-D guards.
   Add `pwa/js/enrollment-name-selection.js`, without changing `join-view-model.js`,
   and reuse `roster/enrollment.js`; preserve off/no-presence and no downgrade.
7. **Approver/editor adapters, one endpoint per cut (each target 360).**
   After the missing approving model/transport and presence dependencies are
   admitted, tests first in `DeviceApprovalTests.cs`, then separately
   `device-approval.test.mjs`: the actual editor's late change invalidates both
   endpoints' codes/results, fresh agreement succeeds, and stale signing fails.
   Wire each coordinator into the corresponding newly admitted approving model
   (`DeviceApproval/ApproveViewModel.cs` or `pwa/js/approve-view-model.js`)
   and its join adapter; include the approved `device-approval.md` UX delta.
   Split further if needed. The PR4143 editor regression cannot be exercised
   against a real approving model until that missing prerequisite exists.

Future cuts select named .NET/PWA tests and focused Playwright for wired screens on approved disposable hosts.
This docs-only cut needs scope/line/link checks, not live enrollment, whole suites, stress tests or `security.roster` changes.
