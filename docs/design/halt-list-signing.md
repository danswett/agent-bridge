# Halt list: real signing

Status: unapproved alternative, design only; follow-up [#3893](https://github.com/danswett/agent-bridge/issues/3893),
part of [#2225](https://github.com/danswett/agent-bridge/issues/2225); revised Dec 3, 2026 PT.
This document changes no runtime behavior, signing configuration, workflow, relay deployment or key. **It needs an owner decision on key
custody (below) before any code**, and no agent holds, generates, copies or handles a private key at any step.

**The owner's [Later hold](https://github.com/danswett/agent-bridge/pull/3934#issuecomment-7107227181) remains in force:**
the digest path and 72-hour cap stay, and no signing implementation starts. The Nov 21 existing-signer, fixed-anchor,
no-new-key decision in [halt-policy-without-github-api.md](halt-policy-without-github-api.md) remains authoritative.
This document compares that choice with a pinned-key alternative; it does not supersede it or authorize a new key.

## Earlier carry: accepted direction, not v2 admission

The [retained findings for issue 3307](halt-policy-without-github-api.md#reconciliation-of-the-earlier-signed-policy-carry)
are reconciled against the accepted existing-signer/catalog v1 mechanism.
That docs-only carry supersedes the old [design](https://github.com/danswett/agent-bridge/pull/3327)
and [verifier](https://github.com/danswett/agent-bridge/pull/3326) **in part**;
it does not carry their ES256 implementation or authorize this alternative.
Final-boundary expiry, sequence ordering, cohesive saved halt state and explicit
unavailable outcomes apply without a new policy key. Per-key slot ranking,
unknown-key predecessor barriers and key-specific recovery are **parked until
owner lifts Later / authorizes a new key**, not requirements added to catalog v1.
The saved-observation-only restart boundary stays unchanged.

## What exists, and the gap

- The halt policy is a small list of halted release versions that stops an update to a known-bad release (`HaltPolicy.cs`,
  `GitHubHaltListSource`). The app and the host verify it, and an unverified or stale policy holds installs nobody asked for.
- Its only trust root today is **GitHub**: the list's release names a `halts.json` asset with a size and a sha256 digest, and the client
  downloads that asset from `github.com` and checks the digest. `HaltPolicyReader` and `HaltPolicyStore` already implement
  catalog-verification seams, strict v1 parsing and durable freshness/rollback checks, but no signed-policy path is activated.
- #3778 and #3862 let a machine renew the policy from the **relay's copy** of the same release list when GitHub's own read fails. The relay
  is unsigned transport, so a relay-delivered list is trusted only because its carrier asset is fetched from `github.com` and matches the
  digest the list names. #3862 caps the relay's grace extensions at 72 hours since GitHub last answered, and a relay list never removes a
  known halt.
- **The gap (residual recorded in #3862):** a compromised relay can keep serving an older but digest-consistent list and hide a NEWER
  halt for up to 72 hours while GitHub's API is unreachable. Its `Age` header is outside every digested payload, so it is a staleness
  hint, not a bound. Signing would bound this replay by signed validity with an honest clock, not ensure delivery of the newest halt.

## Goals and non-goals

Goals: a list whose **origin and issue time are cryptographically proven** whatever transport carried it; rollback and replay protection;
a key lifecycle (rotation, revocation, compromise) that does not depend on the list it protects being readable; a release-train step that
no agent can influence beyond requesting it.

Non-goals: a new transport service; implementing app-package signing, which is **off pending owner provisioning**
([app-windows.md](../app-windows.md#signing)); any key handling by an agent; building anything while the hold remains.

## Threats

| Threat | What it does | Closed by |
|---|---|---|
| Compromised or stale relay/CDN | Serves an older (or edited) list; spoofs `Age` | Signature over the exact bytes including `issuedAt`; freshness from the signed time, never a header |
| Rollback | An old validly signed list replaces a newer one | Release-authorized epoch plus a persisted sequence floor within that epoch |
| Replay past expiry | A once-valid list is served long after | Signed `expiresAt`; an expired list renews nothing |
| GitHub release/account compromise | Replaces the asset and its digest together | The signature: the attacker has no private key |
| Private key compromise | The attacker signs lists, clears halts or poisons the sequence floor | Independently authorized recovery release; a trusted compromised signer can forge policy until then |
| Key loss | No one can sign: policy ages out everywhere | A manually installed, independently verified recovery release, not an online key-addition message |
| Clock skew | A client rejects good lists or accepts old ones | Future issuance and detected backwards time make protection unavailable; no skew extends expiry |
| Torn publication | An unverifiable pair clears nothing | Fail closed: unverifiable means unrenewed, never an empty list |

## Mechanism: two options, one recommendation

**Option 1: Authenticode catalog** (the existing document's candidate A). A catalog binds the JSON bytes by sha256 and is signed with
the app publisher's existing signing identity, verified with the platform's trust API against a pinned owner-identity EKU. For: no new key.
Against: the catalog signing capability with this provider is unproven (the existing document says so and requires an SRE compatibility
proof first); verification uses a **Windows-only** trust API, while the host's verification code is shared with Linux CI and a future
non-Windows host; the trust root is a vendor's certificate chain and revocation service, whose outages and policy changes we do not
control; rotation is the vendor's, not ours.

**Option 2: a pinned public key** (what #3893 names). A detached signature over the canonical envelope bytes, verified with a public key
compiled into the app and the host. For: portable (`ECDsa` P-256 with SHA-256 is in the .NET base library, and P-256 is already in
use here for the Noise handshake), no vendor service in the verification path, rotation and revocation under our control, the whole
verification is a small pure function with test vectors. Against: we own a key and its lifecycle (the custody decision).

**Unapproved alternative: Option 2, ECDSA P-256 with SHA-256, pinned keys.** It would require the owner to replace the no-new-key
decision and approve separate policy-signing custody and recovery authority. Option 1 remains the accepted direction, not a fallback
that this document may silently replace. Both require the hold to be lifted and the signing prerequisites to be proved.

## The signed envelope

Option 2 uses a **new strict schema v2**, not an extension of existing v1. One `halt-policy.json` plus
`halt-policy.sig` (base64url of the 64-byte IEEE P1363 r||s ECDSA signature). Sign the file's exact UTF-8 bytes;
there is no reserialization or implied JSON canonicalization. Illustrative v2 body (times on the wire are UTC):

```json
{ "v": 2, "purpose": "update-halt-policy", "repository": "danswett/agent-bridge",
  "keyId": "<64 lowercase hex characters: sha256 of DER SubjectPublicKeyInfo>",
  "epoch": 1, "sequence": 1042,
  "issuedAt": "2026-12-03T20:00:00Z", "expiresAt": "2026-12-04T02:00:00Z",
  "halted": ["0.1.2349"], "releases": [] }
```

`epoch` and `sequence` are positive signed 64-bit integers. `keyId` selects a compiled public key, never supplies one.
There is **no `revokedKeys`, key-addition or recovery-key operation** in a policy envelope; unknown fields are rejected.
`releases` retains v1's signed discovery projection: at most four descriptors with exactly `tag`, `channel`, `prerelease`,
`feed`, `sha256` and `size`, with the same canonical repository URLs, channels, bounds and conflicting-identity checks.
An empty projection offers no update candidate; it is not permission to fall back to unsigned discovery.

Retain v1's duplicate/unknown-field, purpose/repository, canonical version, time and depth checks, 1024-halt limit,
64 KiB streaming JSON cap, reviewed redirect origins and 10-second deadlines. Bound the signature asset to 1 KiB.
Require `0 < expiresAt - issuedAt <= 6 hours`; refuse future `issuedAt` without an allowance.
Signed time, not `Age` or a local fetch timestamp, determines freshness.

## Verification rules (client, app and host)

1. Verify the bounded exact body and signature with an allowed policy key in the installed release's trust manifest.
   The manifest supplies the epoch and allowed key IDs/public keys; a policy cannot edit it or revoke another key.
2. Require the exact installed epoch and matching purpose/repository; require `issuedAt <= now < expiresAt` and six-hour maximum validity.
3. Within that epoch require a sequence above the durably verified floor, or identical bytes at the same sequence (idempotent).
   Lower sequences and same-sequence/different-body equivocation are unavailable; neither expiry nor a key switch resets the floor.
4. Persist the epoch, body/hash, sequence, signed validity, known halts and channel floors atomically under the existing installation lock.
   Preserve observed-expiry and backwards-clock checks across restart; failed persistence never establishes freshness.
5. Only a higher verified sequence in the installed epoch may clear a known halt. A recovery transition itself clears nothing.
   At acceptance, download, install and departure, recheck freshness and halts: known halts always refuse, even a person's press.
6. Every failure is explicit unavailable/stale protection, never an empty checked list. Automatic/batch/null protection fails closed.
   Only the existing confirmed, warned, signed and audited single-machine person exception applies when policy is unavailable.

## Transport

The existing v1 catalog pair at `halt-policy-v1` must remain unchanged for v1 readers. If approved, Option 2 uses a separate fixed
`halt-policy-v2` anchor for its JSON/signature pair; this new anchor also needs owner approval. Browser downloads spend no API quota;
the relay may mirror the same bytes as plain transport. Withholding can hide a new halt for the remaining signed lifetime, at most
six hours with an honest clock, then automatic installs hold. No availability or immediate-revocation guarantee is claimed.

## Key lifecycle

- **Roles and authority.** Online keys sign policy only. The independently controlled software-release authority alone authorizes
  a compiled trust manifest `(epoch, allowed public keys)`; policy-signing custody cannot authorize software or trust-manifest releases.
  That separation must be proved before Option 2 implementation; the currently off app-signing path is not a recovery authority yet.
- **Rotation.** Ship current/next public pins before using the next key, with at least two full release cycles of overlap.
  Both are policy keys with the same epoch/floor; switching keys never permits rollback. A new release removes an old pin.
  Clients missing that release remain exposed to the old key. There is no policy-signed revocation or offline recovery key.
- **Compromise and poisoned sequence.** Even `long.MaxValue` signed by a compromised key must not block recovery forever.
  A manually installed recovery release, authenticated by the independent software-release authority, carries a strictly newer epoch
  and a manifest excluding the compromised key. Only that release transition may initialize a new epoch's sequence floor.
  No online policy, expiry, fresh timestamp or key switch may advance an epoch or reset its floor.
- **Durable transition.** Under the installation lock, atomically persist the higher epoch, its authorized manifest identity and a new
  zero sequence floor, retaining known halts, installed-version lower bounds and clock observations. Replace the old epoch's
  policy-derived discovery floors with independently release-authorized per-channel baselines in the recovery manifest, never below
  the installed version. Otherwise a compromised signer could poison a channel floor with `v0.1.9223372036854775807` too.
  Ordinary policies/key switches cannot reset either floor; same-epoch discovery floors only rise. Invalidate old policy freshness.
  Require a fresh policy signed by a remaining allowed key at the new epoch before renewing or clearing halts.
  A failed transition is unavailable; an older release/manifest cannot lower the saved epoch. Epoch exhaustion requires a new
  owner-approved protocol, never wraparound. Same-user disk rollback remains outside the existing threat boundary.
- **Loss.** The sole key-loss recovery is that manually installed, independently verified release with replacement public pins and a
  newer epoch; there is no key-addition envelope to accept. Normal known-halt checks still apply to the recovery target.
  If no eligible non-halted recovery release can be authenticated, recovery is blocked; a person's press never overrides a known halt.
  A compromised signer can halt recovery candidates too: this design preserves that refusal and makes **no guaranteed recovery
  availability claim**. The independent publisher must supply an eligible non-halted target; a hostile signer can still deny service.
- **Provisioning is not an agent task.** Key generation, storage, backup and rotation are owner/SRE operations. This design specifies
  only what the software must accept; no agent receives, derives or copies key material, and no key appears in a repository, log,
  issue or message.

## The release-train signing step

A proposed protected, current-main-only publisher job requests a signature for the new envelope: it computes
the bytes, asks a **non-exportable signing service** (a managed HSM or key vault *sign* operation, or an owner-held hardware key) to sign
them, verifies the signature against the pinned public key itself, and uploads the pair to the fixed anchor. The runner never holds the
key. Neither its environment nor a provisioned signing service is assumed to exist. Serialize publication, reread reviewed current-main
halts and allocate the next sequence from the verified generation **in the independently authorized active epoch only**.
Start at 1 for a new epoch, ignoring old-epoch sequence values; within one epoch increment without reset or wraparound.
At exhaustion, fail publication pending an independently authorized newer epoch. Delayed jobs must not overwrite newer epochs/generations.
Re-sign on every release and halt change, and **hourly with at most six-hour validity**, matching v1's freshness bound.
That leaves publication/download margin; no 24-hour expiry or six-hour cadence is proposed. Verify the uploaded pair too;
torn or failed publication renews nothing. Recovery epochs come only from the independently authorized release manifest.
This is v2-only; the sibling design's v1 publisher remains a single sequence with no epoch-reset operation.

## What it replaces, and what stays

- Nothing is retired by this document. The digest-only relay path and **72-hour cap stay under the Later hold**.
- After approved rollout, retirement needs a separate owner decision and fleet compatibility evidence; six-hour signed validity is
  enforced by the reader, never extended by a transport header or an over-long publisher expiry.
- Only an activated, verifying signed path could replace relay never-clears behavior with rule 5; unsigned relay behavior stays unchanged.

## Conditional migration slices (only after the hold and mechanism decisions)

1. **Versioned verifier/vectors.** Preserve `HaltPolicyReader` v1/catalog parsing and existing reader/store vectors unchanged.
   Add a separate v2 verifier using throwaway keys generated only in tests, including signature encoding, strict schema,
   epoch/sequence and the full signed discovery projection. No real key, wiring or changed v1 acceptance.
2. **Durable state and migration.** Extend the existing store, not a second unrelated counter. Only an independently authorized
   release may admit v2 and its epoch; carry known halts, installed-version bounds and clock/expiry evidence without inheriting freshness.
   Initialize v2 policy-derived channel floors only from the independently authorized migration/recovery manifest.
   Retain separate v1 state; an old v1 binary cannot enforce v2's epoch floor. Before opt-in, the managed install/rollback paths must
   refuse old binaries/manifests after a saved v2 epoch. Arbitrary same-user binary/state rollback is outside this guarantee.
3. **Publication and opt-in wiring.** After owner/SRE provisioning, publish v1 and v2 separately for compatible clients.
   Before a release explicitly opts into v2, retain existing behavior. After opt-in, persist signing-required mode atomically:
   missing/invalid/expired v2 never falls back to v1 or the digest path. Failure holds automatic installs, retaining known halts.
4. **Retirement.** Only after owner-confirmed compatibility evidence, remove legacy publication/acceptance as separately admitted work.

## Failure matrix to test

Required before wiring: unchanged v1 fixtures; v1 rejects v2; valid v2 with discovery descriptors; malformed/unknown/duplicate fields;
wrong key/encoding; tampered bytes; future issuance, exact expiry and over-six-hour validity; hourly publication delay inside remaining
validity; same-sequence/different-body and lower-sequence refusal; `long.MaxValue` policy followed by an independently authorized
new-epoch recovery; policy-signed epoch/reset/revocation/key addition refused; old-manifest downgrade refused after restart;
poisoned channel floor resets only to a release-authorized baseline above installed version; publisher starts new epoch at 1 despite
old-epoch `long.MaxValue`; failed atomic transition retains halts and installed-version bounds; key loss with no eligible recovery target
remains blocked; known-halted recovery
target refuses a person's press; opted-in missing/bad/torn v2 cannot downgrade to legacy; relay withholding expires protection;
signed discovery makes zero GitHub API calls. These are future implementation vectors, not tests run or behavior shipped by this PR.

## Owner decisions needed before any code

1. **Hold and mechanism:** explicitly lift Later; retain the accepted existing-signer/catalog direction with provider proof, or
   explicitly replace the no-new-key/fixed-v1-anchor decision to admit Option 2 and its separate v2 anchor.
2. **Custody and recovery authority:** provision signing only through owner/SRE; for Option 2 prove independently authorized
   software recovery, online-key isolation, backup and the manual recovery-release procedure before code starts.
3. **Publication:** approve hourly re-signing with maximum six-hour validity and serialized, post-upload verification.
4. **Migration/retirement:** approve the release-gated v2 transition and later legacy retirement; the 72-hour cap stays until decided.
