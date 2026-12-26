# Account epoch key (#759, K1)

Status: protocol and reference vectors only; **sync remains OFF** until signed-roster
enforcement, manifest verification and transactional epoch cutover are implemented,
except for the Phase 1 grantless profile in section 6, which the owner directed on Dec 16, 2026.
No host, agent, relay or GitHub credential holds or derives any of these secrets.
The [owner-approved relay direction](../design/session-order-roaming.md) is unchanged.

## 1. Scope and creation

Only an ACTIVE approved **person's** device (`app`, `pwa`, `phone`, never `host`) in
the verified signed roster may create, receive or use the key. Pending, probationary,
removed, conflicting or unverifiable admissions refuse; sign-in is not approval.
Bind the exact device id AND add-entry hash, account and roster generation throughout.
Account is the relay's exact 1-20 ASCII digits; ids/generation follow [devices.md](devices.md).
`F` is that document's length-prefixed framing; strings below are UTF-8, ids described
as raw are decoded hex, hashes are 32 raw bytes. No implicit string normalization.

The first approved device whose person enables sync draws independent CSPRNG values:
`K_epoch` = 32 bytes and `epoch` = 16 bytes. Publish only by create-if-absent manifest CAS.
A losing creator destroys its candidate and obtains the winner's wrap; absence of a
wrap or a missing/unavailable manifest is NEVER permission to create another epoch.
Keep secrets in protected client storage, never localStorage, logs or host channels.

## 2. Authenticated epoch manifest

Store at kind `manifest`, id `epoch`. Body is canonical JSON as in
[order-records.md](order-records.md) with exactly `account,by,commitment,epoch,generation,
heads,previous,v`. `v` is 1; `by` is the authorizing person's 32-hex device id; `epoch`
is 32 lowercase hex; generation is the signed roster's 32-hex generation.
`heads` is the verified roster frontier (1-4 base64url hashes, ascending raw bytes);
`previous` is the preceding manifest BODY's SHA-256, or 32 zero bytes at creation.
`commitment = SHA-256(F("agent-bridge account key commitment v1", account,
generation, rawEpoch, K_epoch))`. Hash fields use canonical unpadded base64url.

Wrapper `{body,sig,uv?}` and strict I-JSON, DER/low-S, presence and host-key-collision
rules are those of roster person commands; max 8,192 decoded content bytes, 65,536
wire bytes. Sign `F("agent-bridge account key manifest v1", bodyBytes)` with `by.sign`;
presence role is `account-key` over these body bytes, never a command/entry signature.
Verify the author at its named verified frontier through the roster's person admission
and presence rules, not a self-supplied public key; the current issuer must also remain
ACTIVE now. An arbitrary ephemeral wrap is NOT an authenticated key.

**Activation prerequisite: retained manifest history (not implemented).** In addition
to the current `manifest/epoch` singleton, retain EVERY signed manifest wrapper as an
immutable epoch-history record: kind `manifest`, id
`hex(SHA-256(bodyBytes)[0..15])` (32 lowercase hex, within order-records.md's id limit).
Use the body hash, not the key's epoch id: a successor may retain the key/id but still
needs its own history record. The body and signed wrapper shape above do not change.
Create history records only if absent; an existing record must verify and have the
same full body hash, otherwise refuse, never overwrite. The shortened id is a locator,
not the authenticated hash. Retain all predecessors for the life of the account key,
including history across key rotations; ordinary record aging/eviction cannot remove
them. Initial publication and EVERY successor (addition or removal) MUST atomically
retain the signed history record alongside the singleton, wraps and any replacement
records, using section 5's staging/cutover contract. This grants no quota exemption:
if retention or atomic publication cannot fit, refuse publication, never prune history.

**Pending owner decision: history budget.** The fail-closed proposed ceiling is
65,536 bytes per account for ALL retained history wrappers combined, measured as
their stored UTF-8 wire bytes plus any charged storage overhead. Rotations do not
reset it. This is part of, not extra to, the 1 MiB account quota; the singleton,
wraps, records and staged replacements must also fit that quota before cutover.
No compaction, checkpoint, eviction or fresh genesis may bypass a retained pin.
At either limit, fence sync writes, keep cache/edits and show "Not fully synced";
roster removals themselves MUST NOT be blocked by sync storage exhaustion.
Activation stays OFF until the owner accepts this ceiling or a reviewed replacement.

Persist the accepted manifest hash/chain, roster frontier and generation durably.
Accept only the current verified frontier and a chain extending the pinned manifest;
same body is idempotent, a rollback, fork or different genesis refuses. A new device
gets the current manifest hash from an approving peer that is a current key holder
over their authenticated enrollment channel; otherwise use section 2.1 after approval.
The relay alone cannot choose its first trust anchor.
Before accepting a newer manifest, walk its `previous` links through the immutable
history records until the exact pinned body hash is reached. Derive each predecessor's
locator from the decoded `previous` hash as above, check its FULL SHA-256 body hash
against that link, and verify every manifest signature and presence assertion against
its named verified historical roster frontier. Historical issuers need authority at
that frontier; the current issuer still must be ACTIVE now. Thus a device pinned at
M0 can verify M2 through retained M1 even while the publishing device is offline.
Successive links MUST have non-regressing roster frontiers: in the independently
verified roster DAG, every predecessor head must equal or be an ancestor of a
successor head, within the same account/generation. Equal frontiers are allowed.
Check EVERY adjacent link, including the link from the protected pin's retained
frontier, not just historical heads' membership in the latest DAG. Missing ancestry,
an incomparable branch or a regression refuses; relay ordering is not ancestry.
Adjacent-frontier enforcement remains an unimplemented activation prerequisite.
A missing, unavailable or invalid predecessor, a cycle, or reaching genesis before
the pin fails closed to roster re-verification in [devices.md](devices.md):
keep the pin, authenticated cache and pending edits, show "Not fully synced", and
accept no newer manifest. Never silently re-pin or let the relay supply a new anchor.
The quiet state is defined in [session-order-roaming.md section 6](../design/session-order-roaming.md#6-quiet-states-s2-to-s4-with-sync).
After a roster change, reconcile its verified history and authorize a successor manifest
at the new frontier. Additions may retain the key/id; ANY removal requires section 5.
Relay versions/timestamps alone prove neither authenticity nor freshness. Withholding
or an unprovable frontier keeps the cache/pending edits and shows "Not fully synced".

### 2.1 Post-enrollment first pin

An already-approved person device without an accepted manifest pin (including a
pre-sync device or a losing initial creator) obtains its FIRST pin from a current
ACTIVE person key holder, not by re-enrollment. Its protected pin state must be
readable and confirm no pin for this account/generation; unreadable state is not absence.
Open a fresh end-to-end Noise channel. Each side verifies the other's handshake
static `dh` against its exact ACTIVE person admission in the independently verified
signed roster, never a relay-supplied key or self-declared holder. Bind the exchange
to the handshake hash, account, generation, both device ids/add-entry hashes and the
same current verified roster frontier; any mismatch or unverifiable admission refuses.

The holder sends its durably accepted current manifest wrapper and full body hash
over that channel, and supplies the recipient's section 4 wrap for that manifest.
The recipient verifies the hash, manifest signature/presence and current frontier
under section 2, then the wrap and key commitment under section 4. Only after all
checks pass, atomically persist the first pin, frontier/generation and key, conditional
on the pin STILL being absent. An existing or concurrently installed pin is NEVER
replaced: use the normal pinned-chain checks instead. A relay record, a valid wrap
alone or a replay from another channel cannot establish a pin. No available holder:
keep local edits and "Waiting for another of your devices"; invalid or unprovable
state keeps "Not fully synced". This exchange and its durable no-replacement guard
are activation prerequisites, not implemented or proved by the primitive vectors.
Recheck both exact ACTIVE admissions, the channel binding and current frontier at
commit after any asynchronous work; a changed roster/channel restarts the exchange.

## 3. Record keys

For `order` or `marker`, derive 32 bytes with HKDF-SHA256:
IKM = `K_epoch`, salt = raw 16-byte epoch id,
info = `F("agent-bridge account record key v1", account, generation, kind, id)`.
Use only as the AES-256-GCM key for that exact account/generation/epoch/kind/id.
The sealed-record header/AAD remains [order-records.md section 2](order-records.md#2-the-sealed-object).
Use fresh random 12-byte nonces, never counters as nonces; retries resend identical
sealed bytes. Rotate before 2^20 seals per record key across all devices (durable
budget required before activation); wrap, record, channel and command keys are separate.

### 3.1 Shared seal accounting (activation prerequisite)

For each exact account/generation/epoch/kind/id, keep durable per-writer reservation
high-waters `C[w]`, keyed by device id AND add-entry hash, initially zero. Reserve
the next positive counter durably BEFORE every AES-GCM encryption attempt. Crashes,
abandoned ciphertexts and losing CAS attempts consume reservations; resending identical
sealed bytes does not. Header counter (order-records.md section 2) is that reservation,
not the number of successful relay puts. Merge authenticated observations by per-writer
maximum; `S = sum(C[w])`, including departed writers, never the latest header alone.
Floors never decrease on rollback, restore, deletion or a successor retaining the key.

The retained sealed-record counter floors have this SAME epoch scope. A fresh
independently authorized key/id starts a new reservation high-water and reader floor
at zero, so its first seal has header counter 1; never compare it with another
epoch's floor. Retain the old epoch's floors under their old scope, never clear or
reuse them. For example, with writer floor 10 in epoch A, the first seal in epoch B
at counter 1 is not backward; an A object at counter 9 still refuses against A's
floor 10 even under A's key. Equal-counter rereads in the primitive are unchanged;
section 5's epoch-admission fence rejects ALL old-epoch objects as current state
after cutover, including a replay at counter 10. Floors alone do not admit an epoch.

**Pending owner decision: conservative offline allocation.** Freeze the `N > 0`
exact ACTIVE person admissions at the verified frontier of the manifest introducing
the epoch. Each gets at most `B = floor((2^20 - 1) / N)` reservations for each record
key, so even unseen concurrent reservations total at most `N * B < 2^20`.
An added admission may read but cannot seal under that epoch; rotate to include it.
Never redistribute an unused/departed share. Counter/storage loss or uncertain
reservation state fences that writer until a fresh epoch; no reset under the same key.
Before exceeding a share, rotate via section 5 (also for budget-only rotation).
Known maxima alone cannot authorize an offline seal without its fixed share.

These are conforming-writer bounds, not protection against a malicious key holder:
the shared AES key lets it seal without reporting or forge another writer's header.
An observed counter/share violation fences sync and requires fresh-key cutover; it
does not prove earlier unseen usage was bounded. Activation remains OFF pending
owner acceptance of the allocation/read-only-addition policy AND this threat limit,
or a separately reviewed stronger scheme. No primitive or relay CAS enforces it today.

## 4. Per-device wrap

A current key holder, not necessarily the creator, wraps to every remaining ACTIVE
person device, including itself, using that exact admission's P-256 `dh` (65-byte
uncompressed SEC1, validated per devices.md). Generate a fresh ephemeral P-256 pair
and random 12-byte nonce for EACH wrap; erase the ephemeral private key after sealing.
ECDH(ephemeral private, recipient `dh`) produces its 32-byte, zero-padded X coordinate.
HKDF-SHA256 gives a 32-byte AES-256-GCM KEK:
salt = `SHA-256(F("agent-bridge account key wrap salt v1", account, generation, rawEpoch))`;
info = `F("agent-bridge account key wrap v1", rawRecipientId, recipientAddHash, ephemeralPublic)`.
Neither static-static command keys nor enrollment codes are input.

The relay record is kind `keywrap`, id = recipient's 32 lowercase hex device id.
Its binary body is EXACTLY 163 bytes, integers/fields concatenated in this order:
`ABKW` (4), version `01` (1), reserved `00` (1), epoch (16), recipient id (16),
ephemeral public point (65), nonce (12), ciphertext (32), GCM tag (16).
AAD = `F("agent-bridge account key wrap aad v1", account, generation,
acceptedManifestBodyHash, recipientAddHash, header[0..102])` (inclusive).
Thus account, generation, epoch, recipient, its exact admission, manifest and ephemeral
point are bound. Encrypt only `K_epoch`, with a 128-bit tag. CAS replaces this device's
wrap; never accumulate wraps under invented record ids. The creator prepares wraps
for ALL already-ACTIVE person devices at initial publication. On EVERY successor
manifest, including an addition retaining the key/id, a holder refreshes ALL remaining
wraps against the NEW manifest hash. Use section 5's atomic staging/cutover contract
also for additions; old wraps cannot authenticate under the successor's hash.

Before using ANY decrypted bytes verify current manifest/signature/presence, exact
ACTIVE admission, size/version/reserved/point, expected epoch and recipient, GCM tag,
then the manifest key commitment. Refuse the entire object on any failure.
A newly approved device's approver (or any other current ACTIVE person key holder)
does this after full mutual enrollment. No valid wrap: keep local edits and the quiet
state **"Waiting for another of your devices"**, never generate a replacement key.

## 5. Removal and cutover (required, not implemented here)

Removal immediately fences writes against the changed verified roster frontier.
A remaining approved person's device creates independent random key/id, never derived
from the old key, authorizes a successor manifest, wraps ONLY to remaining ACTIVE person
admissions and reseals ALL retained order/marker records with fresh nonces. Preserve
merge counters and queued edits; decrypt the current accepted state before resealing.
Competing rotators CAS the same prior manifest/frontier; only one wins.
Stage durably and atomically publish the manifest, replacement records and wraps;
crashes resume staging, never expose a mixed epoch or reopen old-epoch writes.
Until complete, reads use the last authenticated cache, edits queue, writes stay fenced.
The relay admission/cutover contract MUST reject old-epoch puts, including in-flight
ones, at commit; clients independently reject old epochs and removed writers. At the
atomic cutover, select fresh counter floors for the verified winning epoch while
retaining every old epoch's floors in its own scope (section 3.1); never reset floors
on a successor retaining the key/id. Preserve the last authenticated sealed-object
hash across cutover as the predecessor of its replacement, not a zero predecessor.
Maintain this counter/predecessor state durably and rebase pending edits only onto
the winner. Epoch-scoped floor selection and its transactional storage remain
unimplemented activation prerequisites; the RecordSeal primitives accept only
caller-supplied per-writer maps, not an epoch transition.
AccountRecords.cs currently has only per-object CAS: it does NOT implement this fence,
transaction or authentication. Their wire/storage slice is a hard activation prerequisite.

Deleting old wraps/ciphertexts is best effort. Removal cannot erase a retained old key
or plaintext, nor prevent colluding still-approved devices from sharing future keys.
The relay learns account, kinds/ids (including recipient ids), epoch/header metadata,
sizes, versions, times and traffic patterns, never group names, order or secret keys.
No recovery/escrow/export in the first release: loss of every key holder loses access
to sealed preferences; preserve local data, never silently reset. Account purge remains
the design's open owner question; no new recovery or automatic purge decision is made.

## 6. Phase 1 grantless profile (K2, owner direction Dec 16, 2026)

The owner directed that order, pins and groups roam now, without waiting for signed-roster
enforcement or device approval. This profile is the only Phase 1 keying. Sections 1-5
remain the Phase 2 target, and nothing here weakens them once Phase 2 is active.

**Trust.** Admission is the relay's same-account person admission for account records
(the grantless owner-records path): an admitted `app`, `pwa` or `phone` socket on the
account. A host, agent, connector or another account is never a holder, a recipient or a
reader. The relay operator could present an extra device and so obtain a wrap; Phase 1
accepts that, and it is the hook Phase 2 closes by requiring ACTIVE roster admission before
every wrap. The relay still never sees a key, a group name or an order.

**Records.** Manifest: kind `manifest`, id `p1`, canonical JSON, never sealed:
`{"v":"p1","account","epoch","commitment","holders":[id...],"pending":[{"id","dh"}...]}`.
`epoch` is 32 lowercase hex characters, `commitment` is the base64url section 3 commitment,
ids are 32-hex device ids, and `dh` is the base64url 65-byte point whose SHA-256 prefix is
`id` (self-certifying; refuse otherwise). Holders are capped at 64 and pending at 16.
Wraps use section 4's format at kind `keywrap`, id = recipient id, with
`generation` = 32 zeros, recipient add hash = `SHA-256(F("agent-bridge account p1 add v1", dh))`,
and manifest hash = `SHA-256(F("agent-bridge account p1 manifest v1", account, epoch, commitment))`,
which covers only the immutable fields, so a holders/pending edit needs no rewrap.
In both, `dh` is the raw 65-byte point, `account` its UTF-8 digits, and `epoch` and
`commitment` their raw 16 and 32 bytes. Reference: `pwa/js/account-keyring.js`; the Windows
port is `src/AgentBridge.App.Core/AccountKeyring.cs`, tested against rows the PWA wrote.
Order records use section 3's record key with kind `order`, id `p1`, sealed per
order-records.md §2; the writer is the device id, and counters persist with the key.
A counter is spent before its object is sealed, and is never below the device's reservation,
its last seen own counter or the current time in milliseconds. Turning sync off keeps the
reservation, so off and on never reuses a counter. If storage itself is lost, only the clock
and a read of its own latest object recover it: a clock set back below an earlier counter can
leave peers refusing that device's objects until the clock passes it. Per-writer floors rise
only from opened objects, and every floor update runs under one Web Lock per account; without
Web Locks it is refused. Turning sync off fences every start, engine and sealer of the account,
waits for kept-key writes already begun, and clears floors under that same lock.
Reference: `pwa/js/order-roam.js`.

**Flow.** A device turns sync on from its own Settings toggle; it is off by default.
1. Read the manifest. If it is absent, draw `K_epoch` and `epoch`, then create it with CAS
   at version 0, listing only itself as a holder. A device that loses the CAS discards its
   candidate.
2. If it is present and this device is neither a holder nor pending, CAS-append
   `{id, dh}` to `pending`. Then show "Waiting for another of your devices" and never draw
   a key.
3. Every holder, on each pull, wraps to each valid pending entry, puts that wrap, and then
   moves the id from `pending` to `holders` by CAS. A refused entry is dropped from `pending`.
4. A pending device reads `keywrap/<its id>`, unwraps it with its identity key, checks the
   commitment against the manifest, stores the key, and starts syncing. If it is still listed
   as pending, it moves itself to `holders` by CAS, within the cap, retrying on a later pull.

**Storage.** `K_epoch` and the counters live in this device's IndexedDB, never in
localStorage, logs or any host channel. Turning sync off deletes this device's copy and
keeps its local order.

**Not in Phase 1.** There is no removal or rotation: a lost device keeps the key until
Phase 2 rotation. There is no recovery. There is no host-side reader.

**Cutover.** Once a verified signed manifest (section 2) exists, clients stop reading and
writing `p1` and re-merge their local order into the Phase 2 epoch. Merge counters carry
over; `p1` records are then deleted as a best effort.

## 7. Reference evidence

[vectors/account-key.json](vectors/account-key.json) uses PUBLIC TEST-ONLY fixed
scalars/key/entropy, never production randomness. `pwa/test/unit/account-key.test.mjs`
replays derivation, manifest signature and wrap bytes using WebCrypto; negative cases
cover context substitution, label separation, corruption, sizes and commitment.
The successor example retains the key/id but changes frontier/hash and refreshes the
wrap; the old wrap fails under the successor. Presence challenge and a `presence=key`
wrapper are included; WebAuthn assertion verification remains the roster suite's job.
The read-only primitive replay uses [pwa/js/account-key.js](../../pwa/js/account-key.js);
all pre-existing vectors stay unchanged.
The additive `activation` vectors use the test-local generator in
`pwa/test/unit/account-key-activation-fixture.mjs`, replayed by account-key.test.mjs
(`UPDATE_PROTOCOL_VECTORS=1` appends only that section). They cover history locators,
an M0-to-M2 walk and first-pin reference transitions. The reference transitions
consume already-authenticated channel/roster inputs; they do not prove transport,
protected storage, ancestry enforcement or sync integration in production.
Roster policy, transactional cutover, storage protection and nonce budgets are NOT
proved by these primitive vectors; each needs implementation tests before activation.
