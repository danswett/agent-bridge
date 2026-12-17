# Remote launch slot: signed peer revalidation

**Status: proposed contract. Row 1 (codec only, not wired) is implemented in
[LaunchSlotRevalidation](../../src/AgentBridge.AgentEnvelope/LaunchSlotRevalidation.cs);
row 2's source responder is implemented in [LaunchSlotResponder](../../src/AgentBridge.Host/Lite/LaunchSlotResponder.cs),
which answers `fleet.launch.revalidate`. Row 3a, the target's start-slot hook
(`ISessionLauncher.RequireSlotProof`, run once just before the process starts), and row 3b, the target's challenger
([LaunchSlotChallenger](../../src/AgentBridge.Host/Lite/LaunchSlotChallenger.cs), registered by the remote route through
`AgentPipeLaunch.RemoteSlotProof`) are implemented, and the host sets `RemoteSlotProof` (owner, Dec 12, once every host
carried row 2): a granted remote launch from a source that cannot answer is refused `unavailable` (fail closed, section 5); an
ungranted (Phase 1) one starts without the proof (owner, Dec 14, section 5 amendment).
Row 3b holds the admitted grant generation and exact subject in memory (`FleetLaunchContext`); protected intent (parent C1/S4)
carries them across a restart in row 4. On `live` the target's own dispatch checks run inside the answer's window, and the
launcher asks that window once more just before the process starts (`SlotProof.StillFresh`), and the starter asks again after its own pipe and creation waits, just before it creates the agent (`StartSpec.StillFresh`; a lapse terminates the bootstrap and settles as the first look would). A window that passed only
through the target's own start waits (`unavailable`, queue deadline still open) is proved again once, by a fresh challenge, at
whichever of those looks first finds it so (`StartSpec.Reprove`, [#7492](https://github.com/danswett/agent-bridge/issues/7492));
that answer decides, and a second lapse, kill switch or deadline refuses. Each proof is bounded by the
remaining queue deadline, which wins (`failed queue-timeout`). Row 4 remains unimplemented.**
Completes the design note in [issue 5669](https://github.com/danswett/agent-bridge/issues/5669),
part of [native launcher 5292](https://github.com/danswett/agent-bridge/issues/5292).
Refines [native-launcher.md sections 4.1 and 7](native-launcher.md#7-slice-plan), S3.
Existing [remote grant authority](fleet-grants.md) and receiver order remain.

## 1. Boundary and ownership

The target host owns the durable queue, grant, admission charges, live reservation
and start turn. The source host alone can recheck its local AP1 credential and
the exact caller process. The relay transports authenticated same-account host
traffic; it neither vouches for a caller nor authorizes a launch. This belongs
in the product engine, not repo-side policy or a PowerShell helper.

Today [CheckRemote](../../src/AgentBridge.Host/FleetGrantLaunch.cs) rechecks target
policy against the original source attestation; it cannot recheck the remote
credential. A verified admission envelope is therefore necessary but insufficient
for queued remote dispatch. Neither its remaining lifetime nor a fresh roster row
proves that the caller is still authorized at the start slot.

Run the exchange on whichever source and target hosts the original request binds,
never a named machine, elected substitute or successor session. Queue state stays
in the target's protected launch store. The source retains non-secret forwarding
identity/binding metadata, not another queue or ledger. **Amendment (Eng ruling,
Dec 12, option C):** the source keeps it in memory only, with no new durable field
or format version; a source restart forgets it, so a later challenge is refused
`unavailable` (fail closed, never answered unbound and never reported as success).
Challenges and accepted answers are short-lived in-memory state, never authority
restored from disk. If either node leaves, nothing starts without fresh evidence.
An unavailable source refuses; another host cannot attest for it. A target restart
resumes only never-started intent under the parent design's recovery rules.

## 2. Challenge and signed fields

At its start turn the target reloads the admitted grant generation and exact
subject from protected intent. It creates one fresh attempt id and a cryptographic
256-bit nonce; neither is the launch request id or admission-envelope nonce.
The proposed peer operation is `fleet.launch.revalidate`, target to original
source, over the existing same-account, own-peer-trusted signed relay path.
It is host-peer-only, never exposed as a local agent/script operation.

Both challenge and answer are signed by their sending host's device signing key,
verified against that authenticated peer's key using existing own-peer trust.
No new roster gate, key distribution or cross-account trust is introduced.
Reusing [FleetActionEnvelope](../../src/AgentBridge.AgentEnvelope/FleetActionEnvelope.cs)
unchanged is forbidden: it admits only launch/end actions and is not this proof.
Use separate versioned signing domains, `agent-bridge launch slot challenge v1`
and `agent-bridge launch slot answer v1`, with the existing framed-body/P-256,
low-S signature primitives.

The challenge signs every field below; the answer repeats them byte-for-byte
except its distinct `kind`, and also signs `checkedAt` and one closed `result` code.

| Field | Binding |
|---|---|
| `v`, `kind` | Version 1; distinct challenge/answer kind under the matching signing domain |
| `account` | Exact account shared by the authenticated source and target |
| `sourceHost`, `targetHost` | Full device ids, not display names or shortened node prefixes |
| `requestId` | Original principal-scoped launch request id |
| `bindingSha256` | SHA-256 of the original immutable admitted launch binding, including prompt and launch options |
| `grantId`, `generation` | Grant id and generation admitted by the target, not the sender envelope's diagnostic generation |
| `subject` | Exact account, source host, session id, credential id and root process PID/start-time incarnation |
| `attemptId`, `nonce` | Target-created dispatch attempt id and single-use random challenge |
| `issuedAt`, `expiresAt` | Target-issued UTC time window; never extended by the source |

Use fixed-order canonical UTF-8 JSON with exact member sets and bounded fields,
then sign `Framing.F(domain, bodyBytes)`. The codec slice pins the field order,
subject encoding, timestamp precision and shared byte vectors before wiring.
Reject duplicates, unknown/missing fields, noncanonical encodings, unsupported
versions/kinds, invalid signatures and bodies over 2 KiB. Digests are canonical
unpadded base64url SHA-256; ids and subject use the existing grant/envelope types.
The answer's result is only `live`, `caller-ended`, `policy`, `kill-switch` or
`unavailable`; peer text is never a reason code.

Pinned by row 1. Kinds are `launch.slot.challenge` and `launch.slot.answer`. Member order:
`v`, `kind`, `account`, `sourceHost`, `targetHost`, `requestId`, `bindingSha256`, `grantId`,
`generation`, `subject`, `attemptId`, `nonce`, `issuedAt`, `expiresAt`; the answer appends
`checkedAt`, `result`. The subject mirrors the grant subject:
`{account, sourceHost, session, credential, processInstance: {pid, startedAt}}`, equal to the
top-level account and source host. `startedAt` is UTC `yyyy-MM-ddTHH:mm:ss.fffffffZ`
(100 ns ticks). `issuedAt`, `expiresAt` and `checkedAt` are integer Unix milliseconds.
Device ids are 32 lowercase hex characters. Request, grant and attempt ids are lowercase
hyphenated GUIDs; the attempt id differs from the request id. `generation` is at least 1, or 0
with the all-zero grant id for a grantless (Phase 1) launch, and the all-zero grant only with 0.
`bindingSha256` and the 256-bit `nonce` are 43-character unpadded base64url.
Session and credential ids are 1-128 of `[A-Za-z0-9._:-]`. JSON has no whitespace;
wire form is base64url body plus low-S DER signature. Shared vectors with refusal codes:
[launch-slot.json](../protocol/vectors/launch-slot.json).

The binding hash is the target's persisted admission binding, not a reconstruction
from current defaults, a claim label or a mutable roster entry: the admission
envelope's signed `payloadSha256` of the forwarded launch, which the source keeps.
Both hosts compare
it to the original request they retained. Source verification also matches target,
grant id and exact subject to the forwarded request; a challenge cannot select an
arbitrary local credential. The source echoes the target's generation but does not
become the authority for that grant. Credential ids are identifiers, not AP1 tokens.
No token, prompt, credential material or caller-named path travels in this exchange.

## 3. Freshness and source checks

**Proposed v1 window: at most 10 seconds**, shortened by the remaining queue
deadline and never renewed in place. The target starts a monotonic timer when
issuing the challenge. Source and target both require `issuedAt <= now < expiresAt`
and `0 < expiresAt - issuedAt <= 10 seconds`. No clock-skew grace extends authority:
clock disagreement fails closed. The target also requires elapsed monotonic time
below the issued duration, so wall-clock rollback cannot prolong acceptance.
The source's signed `checkedAt` must fall within that same window and not be in
the target's future. Deadline or cancellation invalidates the pending attempt.
Hold the exclusive start turn through this single bounded exchange (at most
10 seconds); no polling or automatic challenge retry extends that FIFO hold.
The one exception is section 4's fresh challenge after the target's own start
waits: a new attempt with its own nonce and 10-second window, at most once per
launch, never a resend of a lost or refused exchange.

After authenticating the target, signature and exact request binding, the source:

1. Checks its remote-launch kill gate before inspecting credentials.
2. Locates the original credential by exact id, session and process incarnation;
   never renews, adopts, replaces or substitutes a successor credential here.
3. Checks current validity, expiry, revocation, session kind, launch scope/depth
   and source policy through the existing AP1/launch checks.
4. Positively verifies the original caller process is live with the bound start
   time and not ended. PID reuse, inaccessible process evidence and unreadable
   credential/request state cannot yield `live`.
5. Rechecks credential, caller, kill gate and window before signing and again after
   the signer returns; a changed check prevents sending a signed `live` answer.

Only a verified ended original caller gives `caller-ended`; a revoked, expired
or no-longer-permitted credential gives `policy`. Unknown evidence is
`unavailable`, never inferred death or success. This is a point-in-time attestation,
not a distributed lock: a caller may end immediately after the source checks it.
The short window bounds that residual; the target still runs its own final gates.
Row 2 binds the answer to the exact process start the source observes at the
forward, which must precede the sender's own liveness check, so a PID reused after
that check is never `live`. One residual is inherited, not added: the credential's
incarnation match allows one second of start-time slack across platforms (the same
rule that binds the admission envelope's subject), so a caller that exits within
that second of starting, with its PID reused in it, is not distinguished.

## 4. Target acceptance and replay refusal

Keep one outstanding challenge per request/start turn. Correlate by the complete
signed tuple, not just request id. Require the authenticated answering peer to be
the bound source, with the expected account, target and subject. Verify the answer
domain, signature, canonical body, result and freshness against retained state.
An unsolicited answer, copied answer for another request/attempt or a replay fails.

Atomically consume the pending attempt once before dispatch; concurrent duplicate
answers cannot both pass. Expiry, cancellation, slot release or target restart
invalidates it, including an answer already verified but not dispatched.
Keep consumed nonce evidence through expiry; use a peer-keyed source replay
cache with a global bound of 4096 unexpired entries per host, refusing on exhaustion
rather than evicting live entries. A duplicate challenge cannot produce a second
`live` attestation within a source incarnation; the target's consume fence survives
source reconnects as long as that target attempt exists. Invalid traffic allocates
no queue, grant charge or process.

Under the start-turn fence, reload the request and verify it is still queued with
the same binding, subject, grant generation and live reservation. Recheck target
grant/revocations, current policy, approved workspace, effective launch options,
caps and kill switch immediately before the existing starter boundary. Recheck
the proof deadline there too. No intervening wait may reuse a consumed proof:
if another await/hold is needed, invalidate it and require a new slot challenge.
The native target does this once (#7492): when the window passed only through its
own start waits (console start, the agent created suspended), it issues one fresh
challenge before the agent is resumed; any refusal, or a second lapse, ends the
unresumed agent and starts nothing.
Count the existing reservation once and never recharge the request.

Never persist a successful answer as restored permission. After target restart,
clear all outstanding challenges and obtain a new one for never-started work.
After source restart, the forwarding binding is gone (memory only, section 1), so
the source refuses `unavailable`.
The existing admission-envelope replay warm-up remains unchanged. This challenge
does not make a `starting`/`following` record eligible for relaunch.

## 5. Outcomes and no fallback

| Evidence at dispatch | Target outcome; no process starts |
|---|---|
| Verified source reports original caller ended | `refused caller-ended` |
| Verified source reports credential/policy no longer permits launch | `refused policy` |
| Either host's kill gate is off | `refused kill-switch` when locally known or authenticated by the source |
| Source offline, missing binding, timeout, malformed/unsigned/mismatched/replayed/unsupported proof, unknown process, clock failure or full replay cache | Granted: `refused unavailable`. Ungranted (Phase 1): starts, after the target's own checks (amendment below) |
| Target grant revoked/expired, scope or live cap fails | Existing target refusal, such as `grant-revoked`, `grant-expired`, `scope` or `live-limit` |
| Target grant generation differs from admission, or grant/audit state is unreadable | Existing grant-store mapping: `refused audit-unavailable` |
| Queue deadline wins before dispatch | `failed queue-timeout`, under the parent queue contract |

Queue-deadline expiry takes precedence over proof timeout. Pre-dispatch exchange
cancellation invalidates the attempt and gives `refused unavailable`.

**Amendment (owner, Dec 14: a launch is never refused for the hosts' own bookkeeping).** For an ungranted (Phase 1, all-zero
grant) launch, `unavailable` evidence (any row-4 cause, including a window that lapsed in the target's own start waits) no longer
refuses: the target logs `fleet launch <id8>: slot proof unavailable (cause=<word>); ungranted launch admitted without it`,
runs its own final checks, and starts. Only its kill gate still refuses at the later looks. The source's own verified answers
(`caller-ended`, `policy`, `kill-switch`) and caller cancellation still refuse. A granted launch keeps the fail-closed table.
Both hosts now name the cause in their own log only; the wire still carries the one fixed code. Target causes: `no-account`,
`account-mismatch`, `same-host`, `no-signer`, `seal`, `no-answer:<exception type>`, `late`, `unreadable-answer`,
`answer-<envelope code>`, `answer-invalid`, `source-unavailable`. Source causes (`slot revalidation from <peer8> refused
unavailable`): `untrusted-peer`, `unreadable-challenge`, `not-forwarded`, `forward-expired`, `account-mismatch`,
`challenge-<envelope code>` (`challenge-lifetime` is a window or clock-skew miss), `challenge-invalid`, `nonces-full`,
`nonce-replayed`, `no-signer`, `result-changed`, `answer-outside-window`, `window-closed`; and a signed `unavailable` answer is
logged with `credentials-unreadable`, `caller-unconfirmed` or `caller-process-unobserved`.
A valid `live` answer permits only the final target checks, not a launch by itself.
Persist the terminal refusal/result through the existing request/audit path before
releasing the start turn; audit/store failure blocks effects under existing rules.
Release live reservations/claims only with the parent's proven pre-start/no-process
or verified-exit evidence; retain unexpired admission charges regardless of result.
Log only request/attempt identifiers and fixed outcomes, never proof bodies,
subject process details, prompts or credential material.

No downgrade to admission-time attestation, local credential checking of a remote
subject, HA, a replacement source or a new request id. A lost challenge reply has
no process effect and refuses; a lost launch result after dispatch is still
uncertain and must be reconciled by request status, never automatically resent.

## 6. Following code slices and acceptance

These are parts of parent S3, not implementation claimed by this note. Each needs its
own assigned issue/review and the repository's current size and safety gates.
Row 2 owns the minimal retained source binding needed here, extracted from parent
S7's continuation scope; S3 does not depend on downstream S4/S7 recovery wiring.

| Order | Native slice | Required fake-only tests before wiring |
|---|---|---|
| 1 | AgentEnvelope/Protocol codec and peer-operation contract | Shared signed byte vectors; tampering, wrong domain/key/account/audience/subject, bounds and noncanonical data refuse |
| 2 | Source Host forwarding metadata retention, credential/process revalidator and signed responder | Retain the exact non-secret forwarding binding (in memory) before the original send; absent metadata, including after a source restart, refuses; ended/revoked/expired/successor/PID-reused/unknown caller; kill/revocation during signer wait; replay/cache-full refusal |
| 3 | Target Host/Host.Delivery start-slot adapter, after parent S2, protected intent and row 2. Split: **3a** a generic slot-proof hook in `LaunchService`, awaited once after every awaited preparation (worktree, account) and immediately before the starter, so no later wait can outlive the proof; a window that passes only through the start's own waits is proved again once by a fresh challenge (#7492); a launcher that cannot run one refuses. **3b** the remote route registers the signed challenge as that proof, after protected intent (parent C1) | Valid proof starts once; duplicate/late/wrong-attempt answers start zero; grant/policy/cap/kill change and deadline after answer start zero; no recharge |
| 4 | Restart/transport composition, after parent S4 and S7 | Fresh challenge after restart; missing source metadata refuses; stale answer/reconnect/cancellation cannot relaunch; post-dispatch lost result stays uncertain |

Use fake clocks, signing peers, credential/process readers, stores and starters.
Pin 10-second boundaries, wall-clock rollback, concurrent duplicate answers,
restart invalidation and zero starter calls for every refusal. No live credentials,
host setup, process launches, load tests or rollout are authorized by this design.
