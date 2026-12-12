# Durable message claim signing bytes

Part of [canonical claim bytes](https://github.com/danswett/agent-bridge/issues/5118),
under [relay custody](https://github.com/danswett/agent-bridge/issues/5062) and
[agent messaging](https://github.com/danswett/agent-bridge/issues/728).

**Status, Dec 8, 2026 PT: unwired .NET and PWA v2 codecs, signing, proof and strict logical readers, and the unwired Swift codec, implemented.**
This note specifies the language-independent replacement for serializer-dependent
signing. It enables no capability, key discovery or authority.
The issue remains incomplete until shared vectors and all three implementations
cross-verify. This is the single proposed claim-byte contract, not another inbox,
receipt or delivery design. Slices 1 (.NET codec), 2 (.NET v2 signature and
device proof in `DurableMessageAdmission`), 3 (the unwired JavaScript codec,
`pwa/js/durable-message-claim-bytes.js`, replaying the shared fixture in
`pwa/test/unit/durable-message-claim-bytes.test.mjs`) and 4 (unwired JavaScript
signing and device proof, `pwa/js/durable-message-claim-proof.js`, whose
WebCrypto-produced artifact both runtimes verify) are built; the table below
records the pre-slice source. Slice 7's unwired .NET logical reader is also built;
it depends only on slice 2, not Swift parity. Slice 8's unwired JavaScript logical
reader, `pwa/js/durable-message-claim-reader.js`, now replays the same wrapper
corpus and golden frames in `pwa/test/unit/durable-message-claim-reader.test.mjs`.
`pwa/test/durable-message-claim-reader.spec.mjs` replays the golden frames and the
shared `invalidValues` corpus in the browser. Slice 5's unwired Swift codec,
`apple/Sources/AgentBridgeAppleCore/DurableMessageClaimBytes.swift`, replays the
same fixture in `apple/Tests/AgentBridgeAppleCoreTests/DurableMessageClaimBytesTests.swift`.
Slice 6's unwired Swift signing and device proof,
`apple/Sources/AgentBridgeAppleCore/DurableMessageClaimProof.swift`, verifies every
published artifact; committing a CryptoKit-produced artifact (from the Apple CI
log) and the Swift strict wrapper remain incomplete.

## Existing implementation and boundaries

Inspected source:
[main 730c8426968e561b801fdd264cf8df53460a06b4](https://github.com/danswett/agent-bridge/commit/730c8426968e561b801fdd264cf8df53460a06b4).
The [current message-delivery reference](../message-delivery.md#relay-custody-foundation-unwired)
describes the inert admission profile using this v2 codec.

| Built foundation | Missing for this issue |
|---|---|
| [DurableMessageAdmission](../../src/AgentBridge.AgentEnvelope/DurableMessageAdmission.cs) signs default System.Text.Json claim output under the admission-v1 label. It verifies low-S host signatures, device proof, body hash, binding and current authority. | An explicit cross-language byte codec, bounded decoding, shared golden vectors and JavaScript/Swift parity. Default escaping/member order is not normative. |
| [DurableMessageBinding](../../src/AgentBridge.Transport/DurableMessageCapsule.cs) binds account, both hosts, sender principal, exact target session/incarnation, request and capsule version. | Its capsule AAD also uses default JSON. Claim-byte parity alone does not make capsule encryption interoperable. Canonical capsule AAD is a separate pre-integration dependency. |
| [AgentPrincipal](../../src/AgentBridge.AgentEnvelope/EnvelopeBody.cs) carries agent identity and a computed SenderId. | A precise distinction between signed fields, the computed property and unsupported script identities. |
| [Existing admission tests](../../tests/AgentBridge.Transport.Tests/DurableMessageAdmissionTests.cs) cover fixed refusals and mutable-body isolation. | Frozen byte/hash/signature/proof fixtures consumed independently by .NET, JavaScript and Swift. |
| [Relay custody and key foundations](relay-store-and-forward.md#independent-encryption-not-replayed-noise) retain immutable capsules; inert key records/composition already exist. | Production key discovery, admission/evidence adapters and runtime integration are not completed by this note. |

The byte encoder/decoder runs in any participating client or receiving host.
It has no daemon, cache, machine-specific home or persistent state. When a node
leaves, no codec state transfers. Existing relay custody and protected host-lane
state keep their own owners; this contract adds no replay store.

## Version and compatibility

**Proposed CHANGE:** replace claim-signing version 1's serializer output with
claim-signing version 2. The admission domain is exactly the ASCII text
`agent-bridge durable message admission v2`; the device-proof HKDF domain is
exactly `agent-bridge durable message device proof v2`.
Neither label has a trailing NUL, newline or byte-order mark.

The future authenticated evidence wrapper must explicitly select
`ClaimSigningVersion` as integer 2 before parsing the bounded frame. That selector
is enforced by the selected signed domain, not accepted as an unsigned override.
An absent, null, non-integer or unknown selector refuses; never infer it from a
signature failure, serializer behavior or capsule version.
`Binding.Version` remains integer 1, the existing capsule-binding version:
claim-signing v2 does not change the ABMC header or advertise store-and-forward.

New writers emit only v2. A v2 verifier never tries v1 after failure.
Existing v1 foundations remain inert until their owning integration cut explicitly
replaces them; this proposal claims no deployed-v1 migration requirement.
Any later legacy reader requires separately approved, version-selected handling,
never dual verification, downgrade fallback, re-signing, resealing or changing a
retained request. Before v2 ships, this contract includes signed presence markers
for Credential and Launcher to preserve normal-message eligibility. Afterward,
change the domain/version for any change to fields, order, encoding, validation
or meaning; do not extend v2 with more optional fields.

## Exact byte layout

Reuse [roster framing](../../src/AgentBridge.Roster/Framing.cs):
each part is its byte length as an unsigned four-byte big-endian integer,
followed immediately by those bytes. A frame is the ordered concatenation of
these length-prefixed parts. There is no part count, delimiter, alignment,
terminator or padding. Nested frames are themselves one length-prefixed part.
All lengths count bytes, never characters. Reject truncated prefixes, overlong
lengths, extra parts and trailing bytes; do not allocate from an unchecked length.

Every text part is UTF-8 without BOM. All permitted text here is ASCII, so its
UTF-8 representation is exactly one byte per character. There is no JSON inside
the signing frame: no field-name bytes, braces, quoting or escaping.
The names below identify logical fields and their exact positions.

The entire signing frame has exactly five parts:

| Position | Bytes |
|---|---|
| 1 | Admission-v2 domain, exactly 41 bytes. |
| 2 | Binding frame, exactly the eight parts below. |
| 3 | Principal frame, exactly the nine parts below. |
| 4 | Claim.DataSha256, canonical unpadded base64url text, exactly 43 bytes. |
| 5 | Claim.Action, exactly `session.reply`, 13 bytes. |

Binding frame order:

| Position | Logical field | Representation and bound |
|---|---|---|
| 1 | Binding.Account | 1-20 ASCII decimal digits, no leading zero except `0`. This is text, not a platform integer. |
| 2 | Binding.SenderHost | Exactly 32 lowercase hexadecimal characters, existing device ID. |
| 3 | Binding.SenderPrincipal | 1-256 printable non-space ASCII characters; exactly `agent:` followed by Principal.Machine, `/`, then Principal.Session. |
| 4 | Binding.TargetHost | Exactly 32 lowercase hexadecimal characters, existing device ID. |
| 5 | Binding.TargetSession | 1-256 printable non-space ASCII characters, opaque and case-sensitive. |
| 6 | Binding.TargetInstance | 1-256 printable non-space ASCII characters, opaque and case-sensitive. |
| 7 | Binding.Request | Nonzero UUID, exactly 36 lowercase ASCII characters in 8-4-4-4-12 hyphenated form. No braces, URN, uppercase or platform-endian GUID byte array. |
| 8 | Binding.Version | Exactly the one ASCII byte `1`, representing integer 1. No numeric formatting, exponent, sign or leading zero. |

Principal frame order:

| Position | Logical field | Representation and bound |
|---|---|---|
| 1 | Principal.Machine | Exactly Binding.SenderHost. |
| 2 | Principal.Add | Canonical unpadded base64url of SHA-256 of the approved sender's 65-byte uncompressed SEC1 ECDH public point; 43 ASCII bytes. |
| 3 | Principal.Session | 1-128 printable non-space ASCII characters. It remains opaque; do not require a new GUID or friendly name. |
| 4 | Principal.Instance | Canonical unpadded base64url of exactly 12 bytes; 16 ASCII bytes. |
| 5 | Principal.Credential | One presence byte followed, when nonempty, by canonical unpadded base64url of exactly 16 bytes (22 ASCII bytes). See below. |
| 6 | Principal.Agent | 1-64 printable non-space ASCII characters. |
| 7 | Principal.Launcher | One presence byte followed by 0-64 printable non-space ASCII characters. See below. |
| 8 | Principal.Kind | Exactly `agent`, five ASCII bytes. |
| 9 | Principal.Identity | Exactly one byte of value zero, the null marker; its length prefix is 1. This is not an empty string, omitted part, ASCII `0` or four-byte zero length. Non-null identities are unsupported. |

Principal.SenderId is computed as Principal.Session for this agent-only profile.
It is not a separately encoded or caller-controlled field. Its value cannot
override Session, and no serializer-generated computed property is signed.

Credential and Launcher each retain their existing length-prefixed part. Its
payload is exactly `00` for absent (logical null), or `01` followed by the ASCII
value for present. Thus empty is exactly `01`, never absent; `00` with trailing
bytes, any other marker and an empty part refuse `principal`. Nonempty values
keep their existing bounds. The legacy launch/grant admission path requires both
nonempty and well formed; `DurableMessageEligibility` admits normal messages
with either absent or empty. Both paths sign/prove the same canonical frame:
presence is authenticated, not synthesized from launch history or permissions.

Printable non-space ASCII means byte values 33 through 126 inclusive.
`<`, `>`, `&`, apostrophe, quote and backslash are permitted in those text fields
and remain literal bytes; never HTML-escape or JSON-escape them.
Except the two presence-marked empty values, reject empty strings, spaces,
controls, DEL, Unicode, malformed UTF-8, lone surrogates and replacement characters.
Do not trim, normalize, case-fold or
replace invalid input. The existing ASCII/length bounds are not widened.

Base64url uses only ASCII letters, digits, hyphen and underscore, without padding.
Decode to the required length and re-encode; exact equality is required, including
zero unused bits in the final character. Reject standard-base64 aliases, padding
and noncanonical spellings. Hashes are encoded text in these frames, not raw
32-byte parts. Body bytes themselves are not placed in the signing frame.

Only Credential and Launcher may be logically absent, encoded as above.
Binding, Principal, DataSha256 and Action must be present and non-null.
Identity must be explicitly null, represented by its marker.
Future structured transport parsers must reject duplicate/unknown members and
missing fields, including defaulted Action, Kind and Binding.Version, before
constructing records whose constructors supply defaults. JSON object order and
equivalent legal JSON escapes may vary only in an outer representation:
they decode to the same complete logical values, never become signing bytes.
An omitted Identity is invalid, not silently equivalent to explicit null.
Future wrappers require Credential/Launcher members too: null means absent,
and must never default to empty.

Independent field bounds sum to 1451 bytes; exact SenderPrincipal derivation
reduces the reachable maximum to 1362 bytes. Enforce 1362 as the whole-frame
pre-allocation ceiling, as well as every field and nested-frame bound and equality.
Check these before hashing, signing, agreement or allocation. Invalid input returns
a fixed codec refusal, never bytes for a partially filled/default claim.
The implementation cut must bind codec refusals to the existing fixed binding,
principal, action or body-hash categories; unsupported signing version is explicit.

## Strict logical wrapper

The v2 logical import is one UTF-8 JSON object with exactly two required members:
`{"claimSigningVersion":2,"claim":{...}}`. The claim object has exactly
`binding`, `principal`, `dataSha256` and `action`. Binding and principal use
exactly the lower-camel-case field names in the layout tables above, including
`version`, `kind`, `identity`, `credential` and `launcher`; all are required.
`senderId` and every other unknown member refuse. Names are case-sensitive.

The selector must be the JSON number token `2`, and binding version the token
`1`: strings, fractions, exponents, signs, nulls and other values refuse.
The request must retain its exact lowercase hyphenated UUID spelling before
conversion to a platform UUID. Identity is explicit null; only credential and
launcher additionally allow null, distinct from their permitted empty strings.
All remaining strings and relationships retain the byte codec's existing bounds.

`DurableMessageClaimReader.Parse` and JavaScript `parseClaim` implement this import
without registering a wire caller. Before JSON parsing each limits the entire input, including whitespace,
to 16,384 bytes; this accommodates maximum claims with all ASCII characters and
member names written as six-byte Unicode escapes, without widening logical bounds.
It reuses the strict envelope JSON parser: valid UTF-8, no BOM, lone surrogates,
comments, trailing commas/data or duplicate decoded member names, depth at most 16.
Member order, insignificant whitespace and equivalent legal escapes may differ;
only the decoded logical claim enters the unchanged v2 byte codec.

JSON/schema refusals use `EnvelopeException` codes `too-large`, `json`,
`duplicate-member`, `unknown-member`, `missing-member` and `wrong-type`.
JavaScript maps roster parser `type` refusals to `wrong-type` in `ClaimReaderError`;
other JSON/schema refusals keep their codes. Its existing `ClaimBytesError`
propagates semantic codec refusals, including `signing-version`.
Missing or unsupported selectors refuse `signing-version`; semantic codec refusals
retain their fixed `CapsuleException` categories. No refusal retries v1.
The shared [wrapper corpus](../protocol/vectors/durable-message-claim-reader.json)
defines required-member deletion cases and replacement-value rejection cases
against C0, replayed by .NET and JavaScript alongside the byte vectors.
Each `invalidValues` entry replaces its dotted `path` with `value`, or instead
with the complete JSON token in the `rawValue` string. Insert `rawValue` verbatim,
without numeric parsing or reserialization, so ordinary fixture parsing preserves
invalid spellings such as `2.0`, `2e0` and `1.0`. Empty `records` and
`knownDifferences` keep the corpus compatible with generic protocol replayers.
This is not signature verification, current authorization or a wire-format rollout.

## What is authenticated, and by whom

The sender host's approved roster hostSign key signs the entire five-part frame
using ECDSA P-256 with SHA-256, exactly one SHA-256 operation at the signature
primitive. Sign the frame, not its printable hash or a serializer's JSON.
Signatures on the evidence seam are strict ASN.1 DER with canonical positive
integers, no trailing bytes, and low S. Normalize the sender's S; reject high S
at verification. WebCrypto raw signatures require the existing raw/DER
conversion, not an alternative on-wire representation.

The sender host also proves possession of its approved static ECDH key to the
target's static ECDH key. Shared secret means the P-256 ECDH x-coordinate,
32 bytes, big-endian with leading zeros retained. The claim nonce is the raw
32-byte SHA-256 of the complete admission-v2 signing frame.
HKDF-SHA256 takes that shared secret as input key material, the claim nonce as
salt, and outputs 32 bytes. Its info is a four-part roster frame containing,
in order, the device-proof-v2 domain, Binding.Account, Binding.SenderHost and
Binding.TargetHost. These three values use exactly the same UTF-8 bytes as above.

Keep the existing [Wire.ProofMac](../../src/AgentBridge.Transport/Wire.cs) primitive:
HMAC-SHA256 under the derived 32-byte key over the concatenation of ASCII
`agent-bridge-s4-relay-proof`, the raw claim nonce, and ASCII Binding.Account.
That concatenation is not roster-framed. Its fixed label and fixed nonce length
make the boundary unambiguous; the separately framed/versioned HKDF info prevents
a relay-connect challenge from minting a durable claim proof.
The receiver recomputes it from its target static key and trusted sender point.
The proof is exactly 32 raw bytes and comparison is constant-time.
The PWA snapshots the frame, HKDF info and MAC account bytes before its first
await so caller mutation cannot mix values from different claims.

The approved signing point and sender ECDH point come from trusted current
account/roster evidence, never claim-supplied keys. Principal.Add and both host
IDs must match those points. The sender agent neither supplies an independent
host key nor grants itself authority. The relay carries ciphertext and custody;
it neither signs this claim nor learns plaintext from this contract.
Neither host signature nor device proof substitutes for the other.

Claim.DataSha256 hashes the exact 1-4096 body bytes admitted after decryption:
no newline, Unicode or display normalization. Verify the opened capsule's entire
binding equals the signed binding, then preserve all existing current account,
device approval, kill and exact-incarnation checks. The legacy launch/grant path
also requires its unexpired/unrevoked grant; normal eligibility instead requires
current live sender and target snapshots, never launch records or tool permissions.
The codec adds no priority, prompt-answer, launch, renewal or person authority.

## Replay and ambiguity rules

A valid claim has no issued-at or expiry field. Do not import the lite envelope's
120-second lifetime or invent a timestamp on this codec. Where the legacy
launch/grant profile applies, current grant expiry still gates admission and
dispatch. Historical signature verification is not
current authorization.

Repeated verification of identical bytes is allowed; the pure admission profile
is deliberately stateless. Exactly-once acceptance/handoff belongs to the existing
[relay request binding](relay-store-and-forward.md#wire-and-host-lane-acknowledgement)
and protected host lane, not to signature verification.
Retain original request, binding, body digest, signing version and authenticated
evidence. A retained request reused with a changed principal, account, target,
incarnation, body or version is a conflict, never an overwrite or renewed grant.
Identical reoffers return existing custody, not another enqueue or key attempt.
After an uncertain handoff, store loss, retention expiry or target change, absence
of a receipt does not prove non-delivery; do not generate a fresh ID or replay keys.

All frame parts and nested boundaries must be consumed exactly. Two adjacent
field values cannot trade characters across a boundary. Opaque session strings
are not split on punctuation except when checking the exact derived
SenderPrincipal string. No alternate field order, host casing, UUID spelling,
null representation or base64 spelling identifies the same v2 byte frame.

## Golden vectors and tests to add

The following are **encoding-only** fixtures. Their deliberately synthetic host
IDs and all-zero digest Add are not an authenticated key binding or admission
success. They test byte construction independently of keys. A production signer
must still enforce trusted identity and authority; never ship these as keys.

For C0, Account is `7`; SenderHost and Principal.Machine are 32 `a` characters;
TargetHost is 32 `b` characters; Principal.Session is `sender-session`;
SenderPrincipal is their exact `agent:`/machine/session concatenation.
TargetSession is `target-session`; TargetInstance is `incarnation-a`;
Request is `00112233-4455-6677-8899-aabbccddeeff`; Binding.Version is 1.
Principal.Add is 43 `A` characters; Instance is 16 `A` characters;
Credential is 22 `A` characters; Agent is `copilot`; Launcher is `terminal`;
Kind is `agent`; Identity is explicit null. Action is `session.reply`.
Body is the five ASCII bytes of `hello`; DataSha256 is
`LPJNul-wow4m6DsqxbninhsWHlwfp0JecwQzYpOLmCQ`.

C1 changes only Principal.Session to the seven literal characters
`s<>&'"\` and recomputes SenderPrincipal with that same session.
The final backslash is one byte, not an escape introducer.

| Vector | Entire frame length | SHA-256 of entire frame, lowercase hexadecimal |
|---|---|---|
| C0 | 517 bytes | `a724eb97f40cc229d6ce645425b169fea798435c171766bf72aca73385873c8a` |
| C1 | 503 bytes | `5346ec2f069c61b5086cb0cf83386eda5cb3aaf76da0a4464d89701fd055d5c4` |
| normal (C0 with both launch fields null) | 487 bytes | `a23b34ff8a5577227305823e0dc5fc321a30521aec3fe75f3d055c4b88bce547` |

All begin with the four bytes `00 00 00 29`, then the 41 admission-label bytes.
The Principal.Identity part always ends its nested frame with
`00 00 00 01 00`. Shared fixtures reproduce these checks in .NET; they are not
evidence of shipped JavaScript/Swift parity.

Add one shared fixture file under the existing protocol-vector directory,
including full expected frame hex, hash, nested lengths and explicit null.
Keep vectors source-controlled, static and common to all languages:

1. C0 and C1 and different logical-field construction orders reproduce exactly
   the expected bytes. Later strict-wrapper slices also test reordered
   outer/nested JSON and equivalent JSON escape spellings against those vectors.
   Serialize-default implementations must fail the golden comparison.
2. Boundary values for every bounded field, the reachable 1362-byte frame,
   and one-byte overages; non-ASCII, whitespace, malformed UTF-8 and invalid
   logical null/empty values refuse. Strict-wrapper slices own
   missing/duplicate/unknown JSON members and omitted defaulted/null fields.
3. Exact UUID/account/version/base64 formats; nonzero UUID required, opaque
   non-GUID sessions accepted, nonzero base64 unused bits rejected.
   Truncated/overflowed prefixes, reordered parts and appended bytes refuse.
4. Separate authenticated fixtures use public, clearly test-only P-256 keys with
   correct host IDs and Add. Publish complete low-S DER signature, frame hash,
   leading-zero ECDH secret case, HKDF info/key and final claim-derived proof.
   Each implementation generates one test signature/proof artifact through its
   own signer, commits it with producer/version provenance to the shared fixture,
   and independently verifies every producer's committed artifact. Generic
   fixture consumers include later producers without a live cross-runtime harness.
   ECDSA randomness means producer signatures need not be byte-identical; their
   common frame/hash/proof must match. This is recorded fixture cross-verification,
   not evidence of a continuously running interoperability service.
5. Single-field tampering, wrong signing key, high S, malformed DER, raw-signature
   aliases, altered proof/account/domain, relay-proof substitution and v1/v2
   downgrade refuse. Changed body bytes fail even with unchanged text rendering.
6. Repeat admission remains stateless; integration tests prove immutable request
   conflicts, existing custody and current grant/kill/incarnation fences without
   claiming that these codec tests implement the queue or durable replay ledger.

## Small buildable slices and overlaps

Estimates below are proposed WHOLE additions plus deletions, including docs/tests,
not measured allowances. Each is under the sensitive 400-line soft cap; 460 is the
review-fix hard cap, not a target. Split again rather than exceed it.
New filenames are proposals. Each behavioral cut starts with focused failing
tests; no runtime integration before all parity and capsule-AAD dependencies pass.

1. **Canonical codec and byte fixtures, target 300.** Proposed
   `src/AgentBridge.AgentEnvelope/DurableMessageClaimBytes.cs`,
   `tests/AgentBridge.Transport.Tests/DurableMessageClaimBytesTests.cs` and
   `docs/protocol/vectors/durable-message-claim.json`.
   Implement bounded v2 encoding/decoding and C0/C1 without changing the inert
   v1 caller. Test framing, exact field order, null marker, ASCII/base64 bounds
   and computed SenderId exclusion. No external key lookup or transport parser.
2. **.NET signature/proof profile, target 350; depends on 1.**
   `src/AgentBridge.AgentEnvelope/DurableMessageAdmission.cs`,
   existing `tests/AgentBridge.Transport.Tests/DurableMessageAdmissionTests.cs`,
   and the shared fixture. Add explicit v2 selection, strict signing/proof
   processing and .NET-produced authenticated vectors. Generic fixture tests
   verify every producer artifact. Test wrong domains, low-S/DER,
   leading-zero agreement, current authority and visible codec refusals.
   No registration, capsule version change, key discovery or queue adapter.
3. **JavaScript codec parity, target 300; depends on 1.** Proposed
   `pwa/js/durable-message-claim-bytes.js` and
   `pwa/test/durable-message-claim-bytes.test.mjs`; consume the shared fixture.
   Test byte/hash equality, logical construction order, literal punctuation,
   null values and bounded binary parsing. No structured transport parser yet.
   It is an unwired pure module, not a new service.
4. **JavaScript crypto parity, target 350; depends on 2 and 3.** Proposed
   `pwa/js/durable-message-claim-proof.js` and
   `pwa/test/durable-message-claim-proof.test.mjs`; reuse existing crypto helpers.
   Add JavaScript-produced artifacts to the shared fixture; both consumers verify
   them through their generic fixture tests. Test DER/raw conversion, signature
   verification, HKDF and proof. No sender wiring or cross-runtime CI harness.
5. **Swift codec parity, target 300; depends on 1.** Proposed
   `apple/Sources/AgentBridgeAppleCore/DurableMessageClaimBytes.swift` and
   `apple/Tests/AgentBridgeAppleCoreTests/DurableMessageClaimBytesTests.swift`.
   Consume the same fixtures; test exact bytes/hash, ASCII, lengths, null/missing
   logical inputs, no UUID endianness conversion and opaque session preservation.
   No structured transport parser yet.
6. **Swift crypto and three-way proof, target 350; depends on 2, 4 and 5.**
   Proposed corresponding `DurableMessageClaimProof.swift` and
   `DurableMessageClaimProofTests.swift` in those same source/test directories.
   Commit Swift-produced artifacts; run all three generic fixture consumers
   over the final corpus to prove every producer-to-other-two verification,
   malformed/high-S signatures and wrong key/domain. Use isolated test keys;
   Apple execution belongs to approved disposable CI, not a live user's machine.
7. **Strict .NET logical wrapper, target 300; depends on 2.** Proposed
   `src/AgentBridge.AgentEnvelope/DurableMessageClaimReader.cs` and
   `tests/AgentBridge.Transport.Tests/DurableMessageClaimReaderTests.cs`.
   Specify the full member allowlist, explicit ClaimSigningVersion selector,
   required null Identity and bounded JSON import to the existing codec.
   Test reordered/escaped C0/C1, duplicate/unknown/missing members, constructor
   defaults, version refusal and no computed SenderId override. No wire caller.
8. **Strict JavaScript wrapper, target 300; depends on 4 and 7.** Proposed
   `pwa/js/durable-message-claim-reader.js` and its corresponding
   `pwa/test/durable-message-claim-reader.test.mjs`. Consume the same wrapper
   schema/negative fixtures; detect duplicates before normal JSON object
   construction loses them. No sender service or capability advertisement.
9. **Strict Swift wrapper, target 300; depends on 6 and 7.** Proposed
   `apple/Sources/AgentBridgeAppleCore/DurableMessageClaimReader.swift` and
   its matching `apple/Tests/AgentBridgeAppleCoreTests` test file.
   Test the same schema/order/escape/duplicate/missing/version corpus before
   defaulting record construction. No runtime ingress registration.
10. **Normative reconciliation and integration boundary, target 250;
   depends on 7-9 and complete three-producer evidence.** This note, `docs/message-delivery.md`,
   `docs/design/relay-store-and-forward.md`, and the owning future evidence/wire
   spec. Record actual parity evidence and replace serializer-v1 descriptions
   only when their caller changes. Bind the strict wrapper/parser, canonical
   capsule-AAD dependency and existing adapter ownership before scheduling
   key-discovery/wire integration. No capability or runtime activation in this cut.

Canonical capsule AAD remains a separate
[5062](https://github.com/danswett/agent-bridge/issues/5062) capsule/wire cut.
Engineering must assign its writer, version, files and test budget before
integration; slices 1-9 can remain inert without it. Neither successful claim
vectors nor slice 10 waive that prerequisite or silently rewrite ABMC-v1 AAD.

The one startup batch found no replacement contract in the complete open
durable-PR subset; broad claim/receipt keyword results were not exhaustive.
Protected overlaps are
[5110](https://github.com/danswett/agent-bridge/pull/5110)
(relay receipt handler, relay-custody doc and message-delivery),
[3891](https://github.com/danswett/agent-bridge/pull/3891)
(host sender receipt code/tests),
[5301](https://github.com/danswett/agent-bridge/pull/5301)
(host lane/delivery, message-delivery, host and lite specs),
[5462](https://github.com/danswett/agent-bridge/pull/5462)
(busy-session design), and
[R-WIRE 5483](https://github.com/danswett/agent-bridge/pull/5483)
(reply-ingress design). Their existing files stay untouched in this PR.
Later shared-doc/profile/wire cuts require released writer windows and a fresh
overlap check; this proposal reserves no other builder's source or phase.

Run the shipped offline Markdown link/fragment check on this one new note and
whitespace validation. Mandatory other-family self-review is author validation,
not an independent receipt. No runtime tests, mutation proof, deployed parity,
CI success, receipt, host change or security approval is claimed by this document.
