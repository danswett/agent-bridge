# Pairing without a person at the machine (non-person principals)

**Status: Part B direction APPROVED by the owner for script credentials only; its build is gated on Part A. Part B
is not built or in force; Part A is partly built (section 4).** Owner decision of November 23, 2026, about 08:25 PT, relayed by the Engineering Lead (no direct
owner link exists): the direction of Part B is approved **for script credentials only**, and it is to be built **only
after Part A exists**: the in-app press and device approval (section 4). Approving the direction is not approving code, a
credential, a policy change or a rollout: the grant's fields, lifetimes and defaults below remain a proposal, and each
build slice is designed, reviewed and gated on its own. Part A records the rules already decided, each with its build
status, not a claim of completed end-to-end acceptance. **Part B also waits for the unresolved replay/recovery design in sections 5
and 9; local backup detection does not establish single-use authority.** Written November 22, 2026 (Pacific Time) for the Home Assistant retirement
(epic #1396), parity row 20 (agent credential
distribution) and row 11 (pairing).

Sources, all read in this repository: [device-approval.md](device-approval.md) (#55),
[roster-v2-transition.md](roster-v2-transition.md) (#1825), [agent-principals.md](agent-principals.md) (#519),
[script-credentials.md](script-credentials.md) (#1402, #1414), [fleet-grants.md](fleet-grants.md) (#3237),
[client-protocol.md](client-protocol.md) (row 20), and the release-gate harness #736 and enforcement #1359 as the
issues that gate acceptance. Where this note says something exists, it names the implementation; it did not re-run the code.
Older build-status snapshots in the sources do not supersede the implementation references in section 4.

## 1. The question

A new machine joins the fleet, or a script or agent on it needs to call the host, with no Home Assistant token
pasted on the machine and no HA present. Who is a person here, what proves a thing that is not a person, and what
is refused? The old way (a per-VM `AGENT_HA_AGENT_TOKEN`, set by the owner pasting it at a prompt) is the thing
being replaced (parity row 20 and row 34).

## 2. The principals that are not people

| Principal | What it is | Has a key? | What proves it today |
|---|---|---|---|
| **Host** | The Slipgates host on a machine; a device of kind `host` in the account's roster | Yes: the device key, and a `hostSign` key | The host key, and (once roster v2 is on) a roster entry a person approved. `hostSign` proves only that the host holds its key |
| **Agent session** | One live agent session on one machine | No. "It is not a device: it has no key, never joins a roster and never opens a channel" (agent-principals.md 3.1) | An `abat1_` token bound to the session's process tree, presented on the local pipe, plus the host's claim |
| **Script** | A named, long-lived caller (a scheduled task) on one machine, `script:<machine>/<name>` | No | A per-machine credential file, owner-only, minted on that machine (script-credentials.md 2, 7) |
| **Connector (HA component, S8)** | A service principal that pairs as a client over the relay | Yes, its own | **Designed, not built** (S8 is not built; agent-principals.md 9.2): a roster `add` of kind `connector`, approved by the mutual code exchange |

## 3. What does not change, in either part

* **Only a person authorizes.** Only an active, non-probationary, non-held person's device in the pinned roster
  may authorize the **roster v2 transition**, using its recorded presence mechanism. Other roster actions retain
  device-approval.md 3.4's action-specific rules: a probationary device may remove junior devices immediately.
  Its kind and `sign` key come from the
  verified roster, "never the relay's hello kind, a display name, a bearer token, or an agent's credential"
  (roster-v2-transition.md, Who authorizes). Presence is enforced outside the app (device-approval.md 4.6).
* **A host cannot consent.** "A host's `hostSign` key proves only host-key possession. It cannot authorize the
  transition, sign an entry as `by` or `cosigner`, sign a person command, or veto" (roster-v2-transition.md).
* **An agent or a script never mints, revokes or rotates a credential**, and never creates consent
  (script-credentials.md 5; agent-principals.md 3.5).
* **No secret crosses the relay and none is synced.** A credential works only on the host that minted it; the
  relay never holds one (script-credentials.md 7).
* **No fallback to HA, a bearer token, or the relay's own label** when a check cannot be made: it refuses.

## 4. Part A: rules decided (build status below)

Each rule is decided; component implementation and end-to-end acceptance are distinguished below.

1. **A new machine's host joins by a person's approval.** A pending device shows a six-digit code; an approved
   person's device types it, shows a second code, and the person types that on the new device; the approver signs
   the roster `add` with a presence proof (device-approval.md 4.1 to 4.2). A machine with an app and a host
   enrols both with two signed entries (4.7). **Build status: partly built.** Host-side enrolment exists in
   `HostEnrollment.cs`, wired to local control and remote enrolment steps in `Program.cs`. The pin reader
   and pin writer are built (`HostRosterPin.cs`, `HostRosterPinWriter.cs`). The v2 transition has
   replay/clock persistence foundations in `HostRosterTransition.cs`, not a working positive transition:
   `CheckAcceptHostSign` returns `unsupported-verifier` even after valid checks, and loading persisted
   `AcceptHostSign = true` is refused. Enabling v2 still needs implementation, not just acceptance or rollout.
   The enforcement gate (#1359) exists in `HostRosterGate.cs`, wired to `ChannelHub.RosterGate` in `Program.cs`
   for `security.roster: enforce`. These components do not establish complete person-approval/presence flows,
   an enabled rollout or passing row 11 acceptance; those require their own end-to-end evidence.
2. **A script credential is minted only by a person's press in the Slipgates app, on that machine's own host.**
   "Never an agent, never a script, never a remote device" (script-credentials.md 5; Q3 closed by the owner:
   "there is no remote mint at all"). **Build status: the local app press is built** in `ScriptCredentialsView.cs`
   and `ScriptCredentialsModel.cs`, with host-side confirmation in `ScriptCredentialCommands.Handle`.
   The retired host CLI mutations (`scripts add|revoke|grant-fleet|revoke-fleet`) now refuse valid requests with
   exit 4 before opening a store (`ScriptCredentialCommands.RunAsync`); they are not an issuance path.
   Rollout is one press per script per machine (script-credentials.md 7), not evidence supplied by this note.
3. **An agent session's credential is minted by the host at launch**, bound to the process, or adopted by a person
   at the machine (agent-principals.md 3.3 to 3.5; client-protocol.md row 20). Launch minting supplies `read`
   normally, `read+reply` with depth 1 for a fleet child, or `read+reply+launch` with depth 0 for a person's launch
   with **May start agents** ticked (the app's default on a new launch; the person may untick it) and the machine's agent-launch switch enabled.
   **Build status: the launch minting and the adoption ops are built** (`AgentCredentials.Prepare`,
   `PrepareFleet` and `PrepareScoped` in `AgentCredentials.cs`; `LaunchService.cs` selects the scoped path
   only when requested and enabled).

**What Part A must demonstrate for row 20:** a fresh machine gets its agent
and script credentials with no HA token step and no pasted token, but a person must be at that machine for each
script credential press, and someone with the approving device reads the new machine's code.
The app issuance, host enrolment and gate implementations alone do not prove this acceptance or full device approval;
this note records no passing row 20 evidence.

## 5. Part B: approved direction for script credentials only (build gated on Part A; not built)

**The owner's decision (about 08:25 PT, November 23, 2026; relayed, see the status above):** the direction is approved for
**script credentials only** (not agent sessions, fleet children, hosts or connectors) and is built **only after Part A exists**:
the in-app press (4.2) and device approval (4.1). The app press and host-side components exist, but Part B stays
unbuilt until Part A's full path and acceptance are established, as well as the recovery gate below.

**What it would change:** the rule in 4.2, "only a person's press at the machine, never a remote device". It would
allow one more way to authorize a script credential on an unattended machine: a **provisioning grant**, issued by a
person from an already-trusted device, that the machine's host consumes to mint the credential **locally**.

**What it does not change:** everything in section 3. In particular the host still mints and keeps the secret
itself, no token is carried anywhere, and an agent, a script and the relay still cannot authorize anything.

**The grant** borrows the receiver-side authority pattern from fleet-grants.md. G9's remote launch path is
already implemented by `FleetRemoteLaunch` and `FleetRemoteLaunchSender`, both wired in `Program.cs`:
a source host signs a `FleetActionEnvelope` requesting use of a grant already held by the receiving host.
That host-signed action is neither remote person issuance nor a person-signed provisioning grant.
Part B proposes the latter for script credentials only. Its fields (proposed):

| Field | Meaning |
|---|---|
| grant id | Unique; durably recorded before minting to prevent reuse while replay state is intact; recovery remains gated below |
| machine | The target host's device id: a grant for one machine is refused on another |
| principal | A `script` and its name (`script:<machine>/<name>`) only |
| scope | At most `read+reply`. Never `launch`: fleet launch stays its own person-set flag per credential (script-credentials.md 2) |
| issuedAt | When the person signed it, in the signed bytes. The host refuses a grant with no `issuedAt`, one dated beyond a small clock skew in the future, or one whose expiry is more than the longest lifetime (24 hours) after `issuedAt` |
| expiry | Short (proposed: at most 24 hours after `issuedAt`) |
| signer | A presence-proven person device, resolved from the verified roster |
| account, roster generation | The account id and pinned roster generation, binding the grant to its account and the signer's authority in the receiving host's applied roster; not proof that no removal was withheld |

The signature covers every field above. The host verifies it against the signer's entry in the **verified roster**,
and checks again **at consumption** that the signer is still an active, non-probationary, non-held person device
in the receiving host's applied roster. A signer removal **applied by that host** after signing makes the grant
refused. Preserve device-approval.md 6.3's freshness checks, including restart/clock-discontinuity handling,
and removal acknowledgements: a machine confirms removal only when its attestation lists the exact revoked add
in its applied state. A verified roster alone does not prove that the relay delivered every removal. A
relay-maintained partition can keep a removed signer apparently active there; freshness does not bound that
residual, and that host does not confirm the removal. This note adds no stronger global-removal guarantee.

**Part B covers script credentials only, and nothing wider.** A `script` is a named, long-lived caller
(`script:<machine>/<name>`, script-credentials.md). A provisioning grant cannot name an agent session, a fleet child,
a host or a connector, and cannot carry `launch`: an agent session's credential stays minted by the host at launch
(`AgentCredentials.Prepare`, `PrepareFleet` and `PrepareScoped`), including the person-selected launch scope in
section 4.3. Nothing in Part B changes that authority or grants launch scope to a script provisioning grant.

**Default: off.** A host accepts provisioning grants only if a person turned that on in that host's app. Approving this
design changes nothing on any machine by itself; rolling it out is a separate decision. Turning it on again is not
recovery of missing replay evidence and cannot bypass the recovery/build gate below.

**What a stolen or intercepted grant can do (proposed; intact replay state).** A grant carries no secret and the credential is never
sent anywhere: the host mints it on its own disk, in an owner-only file, protected for the user the script runs as
(script-credentials.md 7). A **remote grant holder without access as that local user** does not thereby gain the
credential. Owner-only permissions and Windows CurrentUser DPAPI are **not a boundary against same-user code**:
code running as that user can read the credential (script-credentials.md 6). The limits below concern a remote
holder without that local access, not a compromised local user.

| Attempt | Why it fails |
|---|---|
| Use it on another machine | Bound to one target machine's device id; any other host refuses it |
| Change the name, scope, expiry or machine | The signature covers them; the host verifies it against the roster |
| Use it twice | With intact replay state, the id is recorded as consumed before minting; whole-state rollback is unresolved below |
| Use it later | With trustworthy host time, expires within 24 hours; clock-rollback recovery remains gated below |
| Present it from outside the account | The host must verify the authenticated sender belongs to its own account, as for `push.*`; relay routing is not authorization (G9's implemented action envelope also binds the account) |
| Use it after this host applied the person's removal | The signer is re-checked in the applied roster at consumption; a withheld removal remains subject to the partition residual above |
| Read the minted credential remotely | The grant contains no token and the host returns none; owner-only, user-bound storage does not protect it from code running as the same local user |

With intact replay state and no access as the local user, the worst case left is that a remote holder gets there first and the host mints, once, the very credential the person
meant for that named script on that machine; the person can then revoke that credential with the existing person
revoke (script-credentials.md 5). A grant for one name cannot mint a different name's.

**Revoking an unconsumed grant (proposed).**

* **Who cancels.** Any active, non-probationary person device of the account, from a presence-proven action,
  not only the issuer (the one who notices a theft may not be the one who signed). Never a host, an agent or a
  script.
* **How.** A signed **revoke** naming the grant id, sent over the same account-scoped channel to the target host,
  which records the id as revoked. A revoke for an id the host has not seen yet is recorded all the same, so a
  revoke that overtakes the grant still wins.
* **How fast.** Effective only when the target host **durably records the revoke before consumption**, serialized
  with that consumption. A durably received revoke wins even if the grant arrives later. There is no reconnect
  ordering guarantee: the untrusted relay can withhold a revoke and deliver a valid grant first. The current relay
  has no offline delivery queue (`RelayHub.cs` returns `undeliverable` for an absent target), so an offline revoke
  can be lost; reconnecting does not prove that all revokes arrived. Without a durable receipt, the grant may still
  be consumed. Cancellation cannot undo an already-minted credential; that needs the credential's person revoke.
  Delivery is best effort and **expiry is the bound while receiver time is trustworthy**: a grant is dead at its expiry
  (at most 24 hours; the owner may choose a shorter one, question 2). Clock-rollback recovery remains gated below.
* **What a person sees.** On the issuing device and any other person device, each grant is listed as **issued**,
  **consumed** (the host confirmed), **revoked**, or **expired**. Revoking shows "revoking" until the host's signed
  acknowledgement arrives (it proves the host key, not consent), then "revoked"; if none arrives it says "not yet
  confirmed by the machine, expires at <time>". Neither shows a token, because none exists. The host writes an audit
  line for issue, consumption and revoke (the id, never anything secret).

**Consumed-id store (proposed).**

* **Where.** On the target host, beside its credential store in the profile folder (owner-only, never synced and never
  on the relay), in its own file (proposed name `provisioning-grants.json`). It follows the fleet grant store
  (fleet-grants.md, `GrantStore`): bounded, with each consumption or revoke written, with its audit record, **before** the
  credential is minted or the answer sent.
* **How long.** A consumed id is kept at least until its expiry plus a day for clock skew, never pruned earlier.
  Pruning also needs the reviewed clock high-water/rollback rule below; a wall-clock reading alone is insufficient.
  At its size bound the store refuses new grants rather than evicting an id (fails closed). A revoke for an unseen
  id has no known expiry; its bounded retention and full-store handling must be designed before the build.
* **Lost, unreadable, incomplete, or detectably stale.** Refuse provisioning and turn it off; never automatically
  replace the store and accept grants against a new timestamp. The credential store would record each credential's
  grant id, so newer credential or audit evidence could expose a replay store restored alone. This is only a
  consistency check: an empty or internally consistent store is not proof that no grant was used or revoked.
  First enablement and recovery both need the reviewed protocol below, not just another enable press.
* **Whole-state rollback: OPEN.** Restoring an enabled profile/VM snapshot can restore the replay store,
  credential records, audit, local generation and enable flag together. A still-valid grant consumed or revoked
  after that snapshot can then appear unused. There is no newer local evidence with which to detect the restore,
  so this note cannot promise that provisioning turns off or that the grant stays single use. Expiry plus a day of
  retention does not protect records that were rolled back away. As in [roster-v2-transition.md](roster-v2-transition.md),
  local copies and owner-only files are not an independently protected anti-rollback anchor.
* **Clock-skew reset: OPEN.** A reset-time floor (`notBefore` = the reset time) plus a lifetime cutoff is not a
  recovery fence either. For example,
  with 60 seconds of permitted future skew, a grant issued at 10:00:30 PT and expiring 24 hours later can be used at
  10:00:01 PT. A lost-store reset at 10:00:02 PT leaves both `issuedAt >= notBefore` and
  `expiry > notBefore + 24 hours` true: the already-used grant passes both cutoffs. Any positive future skew admits
  such a case. Simply re-signing a grant or waiting the skew interval does not repair whole-state rollback.
* **Recovery/build gate.** Part B stays unbuilt until a reviewed design fences old grants across loss and
  whole-state restore, for example with independently protected replay/epoch evidence, or an explicit fresh-person
  recovery protocol bound to a new epoch that old local snapshots cannot reinstate. It must quantify permitted
  future skew, define host-time high-water/clock-rollback behavior and bounded revoke retention, and pass the
  recovery cases in section 7. These mechanisms are unresolved design work, not capabilities supplied by this note.

**Flow (proposed):** the person signs the grant on their device; it reaches the host over the existing
account-scoped channel. With provisioning enabled and the recovery gate satisfied, the host serializes current
account/roster/signer/presence, machine, principal, scope, `issuedAt`/expiry, revoke/replay and store-capacity checks
with consumption, so an effective revoke cannot race past them. It durably records consumption and its audit line
**before minting** the credential on its own disk (owner-only file, the platform's user-bound protection,
script-credentials.md 7). Failed or uncertain persistence refuses minting; a crash or lost response after consumption
never permits another mint with that id. The script's local account binding and file-path discovery must follow the
separately reviewed script-credentials.md design. The relay sees the signed grant at most, never a credential.

**Why propose it at all:** Part A needs a person at each machine. For machines nobody sits at, that makes
"provision a fresh VM" a manual step per script. Part B removes that step; it does not remove the person.

**Cost and risk:** it adds a remote authorization path for a credential, which the owner has ruled out once
("never a remote device"); the grant must therefore be verifiably the person's. Host enrolment and enforcement
components exist (section 4), but Part B still needs completed Part A acceptance and a pinned, verified roster
with the signer's current authority. If those checks cannot be made, the host refuses (section 6).
Rolling it out is a separate decision from approving it.

## 6. Refusals

Refusals are **action-specific**, not blanket requirements for both parts. Neither part falls back to HA,
a bearer token or the relay's kind. The local Part A script press uses the exact installed app, fresh
caller/ancestry checks excluding agents, a non-credentialed connection, and the host's single-use confirmation
bound to the connection, account/profile, script, action and credential generation (script-credentials.md 5;
`ScriptCredentialCommands.Handle`). It needs **no roster signature or enabled roster enforcement**.
The host consumes that confirmation and requires a successful audit attempt before changing the credential.

| Action | Condition | Refusal |
|---|---|---|
| Part A local script press | Caller is an agent, script, unknown caller, credentialed connection or host CLI | refused; only the person's installed app may mutate |
| Part A local script press | Host confirmation absent, wrong, expired, used or bound to other action/state/connection | refused; no credential change |
| Part A local script press | Credential service unavailable or audit attempt cannot be written | refused; no credential change |
| Part A v2 transition; Part B provisioning | Missing person signature, ineligible signer in the applied verified roster, or no recorded presence proof for this action | not authorized |
| Part A v2 transition; Part B provisioning | A host's `hostSign`, agent/script credential or relay-listed kind offered as person authority | refused (a non-person never authorizes) |
| Part A v2 transition | Missing pin, unverified/stale roster or missing transition support/replay evidence | refused under roster-v2-transition.md; ordinary enforcement being off is not itself a refusal |
| Part B provisioning | Roster unverified, unpinned or stale, or required provisioning verification/enforcement inactive | cannot verify: refused, never assumed |
| Part B provisioning | Grant expired | expired |
| Part B provisioning | Grant id already consumed (a replay), or durably revoked before consumption | already used or revoked |
| Part B provisioning | Replay evidence lost or detectably restored, even if a replacement store is readable | refused; provisioning off, recovery required |
| Part B provisioning | Recovery/anti-rollback design not established, including whole-state restore | Part B build blocked; local cutoffs are not proof of recovery |
| Part B provisioning | Grant with no `issuedAt`, one beyond the permitted future skew, or an expiry more than 24 hours after it | refused |
| Part B provisioning | Signer ineligible in this host's applied roster at consumption, or any signed field altered | not authorized; withheld removals retain the section 5 residual |
| Part B provisioning | Grant delivered from outside the host's own account | refused |
| Part B provisioning | Consumed-id store missing, unreadable or incomplete | refused, fails closed |
| Part B provisioning | Grant names a non-script principal (agent session, fleet child, host or connector) | refused |
| Part B provisioning | Provisioning grants not enabled on this host (the default) | refused |
| Part B provisioning | Grant names another machine | wrong machine |
| Part B provisioning | Scope above `read+reply`, or a launch scope requested | refused (launch is a separate person-set flag) |
| Script mint/rotation in either part | Principal kind/name not allowed, or name already holding 2 live credentials | refused (existing rotation limit) |
| Script mint/rotation in either part | Credential store at its limit | refused, fails closed (existing behaviour) |
| Script credential mutation in either part | Credential store unreadable | refused, fails closed (existing behaviour) |
| Script credential use | Credential presented on a machine other than the one that minted it | refused |
| Credential mutation in either part | Agent or script asks to mint, revoke or rotate | refused (never an agent, never a script) |

## 7. Acceptance for rows 20 and 11

Evidence is recorded in the epic (#1396) per row, every client the parity rule requires, 3 times per machine:

* **Part A (required end-to-end evidence, not implied by the built app press or host components).** A fresh machine, with no HA present and no token pasted: its host is enrolled by a person's approval
  with the matching code; one app press per script mints its credential; the script then calls `fleet.list` and
  `agent.send` with it; a credential from another machine is refused; a revoked one is refused; the refusals in
  section 6 that apply to Part A each return their reason. The local script press succeeds with its app-caller
  and bound-confirmation guards even with ordinary roster enforcement off and no roster signature.
  The future positive v2 transition must pass its own signed-command checks even while ordinary enforcement is off.
* **Part B (approved for script credentials only; checked only once Part A exists).** All of Part A, and: a provisioning grant consumed once mints the credential with no
  person at the machine and no HA present; replaying it, an expired one and one for another machine are each
  refused; a grant whose revoke was durably recorded before consumption (including before grant arrival) is refused.
  A lost offline revoke or one withheld until after consumption must not be presented as confirmed cancellation;
  test both orderings and require the host's durable acknowledgement before showing "revoked". Missing, unreadable,
  incomplete or detectably restored replay evidence disables provisioning; replacing the store or turning it on
  again alone must not recover authority. Every applicable section 6 refusal has a test returning its stated reason.
  Tests must show durable consumption before any mint, no mint after failed/uncertain persistence, no second mint
  after a crash/lost response, and serialized revoke/consumption behavior.
  A signer removal applied by the receiving host refuses a later consumption. Withholding that removal must not
  be presented as confirmed revocation: retain section 5's freshness, applied-state acknowledgement and partition cases.
* **Part B recovery prerequisite (not met by this note).** Before its build starts, the reviewed recovery mechanism
  must demonstrate that a whole-state restore (including the enabled flag, audit, credentials, replay/clock state
  and local generations) cannot revive a consumed or revoked, still-valid grant. Also exercise a lost-store reset
  straddling a grant's permitted positive future skew, at the exact skew/lifetime boundaries and with a short
  lifetime. Each old grant stays refused after recovery; a fresh person-authorized grant under the new authority
  can succeed. Restoring only the replay store and rolling back the host clock are separate cases. Without that
  evidence Part B remains gated, not a passed acceptance or a claimed automatic disable after undetectable restore.
* **Row 11, the pairing itself** (a new machine joins only after a matching code is approved) is the device-approval
  build (#55), checked in the clean-VM release-gate harness (#736); this note adds no step to it.

## 8. The owner's decision and what is still open

**Decided (about 08:25 PT, November 23, 2026, relayed by the Engineering Lead):** Part B is approved as a direction for
script credentials only, to be built only after Part A (the in-app press and device approval) exists. That answers question
1 below. If the owner says nothing further, Part A stays as decided and Part B is not built.

1. **Keep Part A as it is, or approve Part B?** **Answered: Part B approved, script credentials only, gated on Part A.**
   Part A meets row 20's "no HA token step" only with end-to-end evidence of device approval and the local app press,
   with a person's press per script per machine. The app press and host components are built, but this note supplies
   no completed acceptance or rollout evidence. Part B removes the need for a person at the
   machine, and reverses "never a remote device" for script credentials; the owner has now approved that direction.
2. **If B is built:** the grant's longest lifetime, and whether provisioning is off by default on every host. **Not yet
   answered.** The stated defaults apply until the owner says otherwise: 24 hours at most, and off on every host until a
   person turns it on for that host. Principals are `script` only, as decided.
3. **Confirm the HA component (S8) pairs as a connector principal** with its own key, approved by the mutual code
   exchange (agent-principals.md 9.2), rather than carrying any shared secret. **Not yet answered.** Default: as designed in
   agent-principals.md 9.2, which Part B does not touch.

## 9. What the build waits on

Two stages, in order. **Part A** completes the end-to-end device-approval and credential path and records the row 11/20
acceptance in the #736 harness. Its built app press, host enrolment, pin reader/writer and #1359 enforcement
components are inputs, not proof of a completed rollout. The v2 transition remains foundation-only (section 4):
the positive transition, durable authorization and enabling the verifier still need implementation.
**Part B**, approved for script credentials only, starts only after Part A exists with that evidence,
and then as its own designed and reviewed slices (the grant, the revoke, the consumed-id
store). **Before any Part B implementation slice starts, the unresolved anti-rollback/recovery and clock/retention
design in section 5 must also be completed and reviewed against section 7.** Approving Part B's direction does not
waive that gate. No Part B implementation is authorized before its prerequisites are met.
