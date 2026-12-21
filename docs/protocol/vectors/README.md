# Protocol vectors

These are shared test vectors for Bridge Protocol v1. They give examples of every record the
protocol defines and of every signed command. Each record has valid examples, and examples a
reader or a host must refuse. Every implementation replays the same files, so a field renamed or
a limit moved in one of them fails in the others. The specs ([v1-sessions.md](../v1-sessions.md)
and the other `v1-*.md` files) stay the contract. These files are its worked examples, and they
are generated.

`PendingMessage` and `SessionQueue` cover the opt-in host queue read. The PWA does
not request or replay them yet; its Queue view remains deferred to
https://github.com/danswett/agent-bridge/issues/4891.

`QueueDeferral` covers coarse queue-blocking diagnostics, including a confirmed
draft block within `Session`. Both C# and the PWA replay these vectors.

**#2468 coverage gap:** `sessions.json` still has the legacy reply vectors. The
new request/result `mode`, reply `stage` and interim `queued` progress are covered
by C# `ReplyModeTests`, not new shared vectors or PWA replay coverage. Adding their
shared cases requires changing `ProtocolVectors.cs`, regenerating and replaying both
implementations; it remains a #2468 follow-up, outside the doc-only correction.
Do not hand-edit `sessions.json`: the generator-equality test would reject it.

`sessions.json` includes `AgentFailure` and `AutoRecovery` contract vectors, including
fail-closed unknown values. C# replays them; the PWA explicitly does not yet, because
the initial classification slice neither populates this attention metadata nor adds
its client reader or rendering ([#2127](https://github.com/danswett/agent-bridge/issues/2127)).

| File | Records |
|---|---|
| `sessions.json` | `hello`, sessions and their parts, `sessions.list`, `sessions.subscribe` and its events (`session.patch` included), answers, replies, `session.stop` |
| `delivery.json` | Local `DeliverySender`, `DeliveryHeader` and `DeliveryEntry` helpers from [message delivery](../../message-delivery.md); not channel requests or wire sender authority |
| `attachments.json` | `attachment.start`, `attachment.chunk`, `attachment.discard` and their results |
| `push.json` | `push.subscribe`, `push.unsubscribe`, `push.list` and the notice a push carries |
| `launch.json` | `launch.options`, `session.launch`, folder-trust questions and `launch.trust.answer` |
| `transfer.json` | A launch's `transfer`, the signed command's parts, `session.transfer` (host to host) |
| `manage.json` | `manage.get`, `manage.state`, `manage.restart` and `manage.hooks.repair` (#801), the held `manage.config.set` and `manage.haToken.set`, and local parsed `RemoteConfigChange` / `RemoteConfigUndo` helpers ([contract only](../v1-sessions.md#remote-lane-delivery-configuration-contract-only)) |
| `update.json` | `update.get`, `update.state`, `update.check` and `update.install`, Update now's press, `busy` and codes (#1159) included |
| `usage.json` | `usage.get`, `usage.update` and shared readings |
| `machine-load.json` | Numerical `MachineLoad`, `SessionLoad`, CPU, memory and unattributed readings, replayed by C# and the PWA's complete `load-feed.js` readers (#2158) |
| `history.json` | `session.history`: its request, pages, turns, prompts and their senders, each part (responses, reasoning, tools, delegate events, questions and approvals with their outcomes), and the `missing`, `stale` and `unavailable` results ([v1-history.md](../v1-history.md)) |
| `diagnostics.json` | `diagnostics.get`'s snapshot and its sections, and the content-free journal entries it carries (#802, #737) |
| `signed-command.json` | Fixed keys, the commands they sign with the MAC each gives, and commands the machine must refuse; among them Update now's press at its longest, the one body past 2048 characters any action takes (up to 4096, for `update.install.now` only) |
| `agent-envelope.json` | The signed agent-command envelope (#722, [agent-principals §4.3](../../design/agent-principals.md)): a `hostSign` public key, one valid envelope per action, and envelopes a verifier must refuse, each with its refusal code (a case may carry its own `hostSign`). Only the C# library replays this file so far; the PWA and other implementations do not. ECDSA signatures are not deterministic, so `EnvelopeTests.cs` in `tests/AgentBridge.AgentEnvelope.Tests` replays the committed file and rewrites it only with `UPDATE_PROTOCOL_VECTORS=1` |
| `fleet-registry-signing.json` | Fixed canonical/framed bytes and public-only hostSign signatures, signed-field mutations and refusal cases (#2370). `FleetRecordSigningTests.cs` replays it in C#; host reader #2371 and PWA #2379 consume the same oracle. The old-sequence signature is authentic but stale, not a cryptographic failure |
| `fleet-metadata-size.json` | Proposed R1 signed-size bounds, regenerated in memory and checked by `FleetMetadataSizeTests.cs`; not admitted wire records. Empty `records`/`knownDifferences` keep generic replayers compatible. The generator is authoritative; update these measured expectations deliberately when it changes. |
| `launch-slot.json` | Not records: the remote launch slot challenge and answer ([native-launcher-remote-slot.md](../../design/native-launcher-remote-slot.md), S3 row 1), with test-only keys, canonical bodies and signed refusal cases with codes. Signatures are committed; `LaunchSlotRevalidationTests.cs` replays them and rewrites them only with `UPDATE_PROTOCOL_VECTORS=1`. C# only; not wired |
| `roster-views.json` | Hand-maintained [cut-2 view/shard/manifest contract](../roster-views.md), replayed by C# `RosterViewVectorTests.cs`; not production admission. PWA/Swift replay remains later work. |
| `registry-fields.json` | Hand-maintained S-N2c fixtures: optional strict UTC-second starts, count-relative totals, ended omission/empty/drop, expiry erasure and offline metadata/replay. `RegistryFieldsVectorTests.cs` replays all sections; the PWA signed reader replays `validation` only. PWA lifecycle/stream integration is follow-up under [2969](https://github.com/danswett/agent-bridge/issues/2969); Apple has no registry harness and remains parked under [1882](https://github.com/danswett/agent-bridge/issues/1882). |
| `noise-ik-p256.json` | Not records: the channel's Noise IK handshake (#603) with fixed keys (spike S2's), each message and the transport messages after it, byte for byte. `NoiseTests.cs` in `tests/AgentBridge.Transport.Tests` writes it, and `pwa/test/unit/channels.test.mjs` replays it with WebCrypto |
| `session-patches.json` | The recorded sessions in `tests/fixtures` as a subscriber that asked for patches is sent them: the snapshot's upsert, then each `session.patch` with the session the client must then hold |
| `role-claim.json` | Not records: a role holder claim's canonical bytes, signing input and refusal codes ([role-ids.md](../../design/role-ids.md), slice 1). `RoleClaimVectorTests.cs` replays it. |
| `durable-message-claim.json` | Spec-derived claim-signing v2 frames ([durable-message-claim-bytes.md](../../design/durable-message-claim-bytes.md), #5118): C0, C1, the 1362-byte maximum and normal-message absent launch metadata, with signed presence markers, explicit null Identity, nested lengths, frame hex and SHA-256; these use synthetic host ids and Add. The `authenticated` section adds public-only test keys, leading-zero sender/target agreement, HKDF info/key, proof and .NET low-S DER signatures; `DurableMessageAdmissionTests.cs` verifies and admits each. C# and the PWA (`pwa/test/unit/durable-message-claim-bytes.test.mjs`) replay the frames and refusal categories; JavaScript crypto and Swift parity remain deferred. Empty `records`/`knownDifferences` keep generic replayers compatible. |
| `roster.json` | Not records: the signed device roster's encoding ([devices.md](../devices.md), #55): framing, keys, ids, entries and the code each refused one gets, presence assertions, enrollment values, and the v3 (capSign) genesis bytes, T3 transcript and key collisions. `RosterVectorTests.cs` in `tests/AgentBridge.Roster.Tests` writes it, and `pwa/test/unit/roster-vectors.test.mjs` replays it |
| `roster-state.json` | Not records: the roster's acceptance rule and state ([devices.md](../devices.md), #55): the §10 scenarios as entries offered in order, each verdict and refusal code, and the state a verifier then applies. `RosterStateVectorTests.cs` in `tests/AgentBridge.Roster.Tests` writes it, and `pwa/test/unit/roster-state.test.mjs` replays it through the PWA's port of the rule |
| `roster-commands.json` | Not records: the roster's vetoes, person commands and head attestations ([devices.md](../devices.md), #55): each case's parser refusal or check code against one roster, and an attestation's key, message and MAC beside a signed command's under the same key. `RosterCommandTests.cs` in `tests/AgentBridge.Roster.Tests` writes it, and `pwa/test/unit/roster-commands.test.mjs` replays it |
| `order-records.json` | Order plaintext, section 5 writer aging/fit and K2 sealed objects ([order-records.md](../order-records.md), #759 S2), replayed by `order-record.test.mjs` and `record-seal.test.mjs`. Marker codec/refusals, max-merge, ended-first fit and worst-case sealed sizing: `marker-record.test.mjs`. With `UPDATE_PROTOCOL_VECTORS=1`, only `record-seal.test.mjs` regenerates sealed, marker and writer sections in one atomic replacement, preserving the order fixture bytes and line endings. |
| `account-key.json` | Not records: [account-key.md](../account-key.md), #759 K1: epoch manifest signature, record HKDF and ephemeral-static device wrap. WebCrypto reference `pwa/test/unit/account-key.test.mjs` replays the committed bytes; only `UPDATE_PROTOCOL_VECTORS=1` regenerates them. Fixed keys are public test-only values. |
| `order-p1.json` | The roamed order record (kind `order`, id `p1`, Phase 1 grantless key) as the PWA seals it (#9081). `order-p1-vector.test.mjs` regenerates it only with `UPDATE_PROTOCOL_VECTORS=1`; C# `RecordSealTests` and Swift `OrderSealerTests` open it and re-seal it byte for byte with the fixed nonce. Test keys only. |

## Shape

Each record file holds `records`, keyed by the C# record's name:

```jsonc
"ReplyRequest": {
  "direction": "client",            // who writes it: host, client, or host-to-host
  "check": "Replies.Check",         // the host's check after reading it, if it has one
  "valid": [
    { "name": "text", "json": { … } },
    // A valid vector with "reads" is not what a writer sends (an unknown enum value, a field
    // from a newer version, a field missing or of the wrong type that a reader reads past), but a
    // reader takes it and holds what "reads" shows.
    { "name": "…", "json": { … }, "reads": { … } }
  ],
  "refused": [
    // "parse": the reader refuses the record (for a host's, a strict field missing or of the
    // wrong JSON type; for any other, any required field missing or any field of the wrong
    // type). Otherwise the check named, with its reason word for word.
    { "name": "missing-request", "json": { … }, "refusedBy": "parse" },
    { "name": "a-slash-command", "json": { … }, "refusedBy": "Replies.Check", "reason": "a reply cannot start with /, …" }
  ]
}
```

A record a host sends a client (`"direction": "host"`, but for `push.json`'s) is read as
[v1-sessions.md, Malformed records](../v1-sessions.md#malformed-records) says (#446): a field the
reader can't read is absent and a missing required one its type's default, so most `missing-…`
and `wrong-type-…` vectors of such a record are valid, with what they read as; only a strict
field refuses it. Every other record (what a client sends, one host's to another, a push) is
read as written: any required field missing or field of the wrong type refuses it.

A vector that needs more than its record names a `context`, which the file's `contexts` holds
once. For example, the question an answer answers. A vector is named `<Record>/<name>`.

`"direction": "local"` covers in-memory delivery helpers, read strictly by C# rather than as
host channel records. Their JSON examples do not expose `ReplyRequest.Sender` on the wire.
It also covers the dormant remote-config parser results in `manage.json`, not their signed
wire arguments: `unset` omits the parsed nullable `value`, while signed arguments require an
explicit `operation`. No receiver or PWA controls are enabled.

`delivery.json` also covers the local `RelayMessageCorrelation` and typed receipt helpers
([S1](../../design/relay-store-and-forward-slices.md)). These are parsed results, not
the `message-result` wire shape. The abstract `RelayMessageReceipt` uses a concrete
test-only replay carrier; production serialization is unchanged. The PWA does not yet
consume these helpers and lists that disposition in its replay table.

`knownDifferences` lists each place where an implementation does not yet do what a vector says,
with the issue that decides which side moves:

```json
{ "vector": "Session/missing-status", "issue": 446, "differs": "pwa", "step": "read", "csharp": "…", "pwa": "…" }
```

The expectations are what the C# records do, because they generate the files. That does not make
C# right. A replay checks that each known difference still differs, so fixing one fails the
replay until its entry goes.

## Who replays them

- **C#:** `tests/AgentBridge.Protocol.Tests/ProtocolVectorTests.cs`. Each valid vector reads into
  its record (a host's through `Received.Read`) and writes back as it `reads`. Each refused vector
  fails to read, or its check gives its reason. Every record in `AgentBridge.Protocol` has valid vectors.
  `tests/AgentBridge.Host.Tests/SignedCommandVectorTests.cs` verifies every signed command with
  `SignedCommands.Verify`, and `PushVectorTests.cs` there holds every valid `push.subscribe` to the
  host's own check (`PushNotifier.Problem`). `tests/AgentBridge.Host.Core.Tests/PatchReplayTests.cs`
  writes `session-patches.json` from the host's own replay of the recordings, and applies each
  patch with `SessionPatches.Apply`. Each `SessionPatch` in `sessions.json` names a context with the
  session the client holds (`session`, absent for none) and the `seq` of the event it came in, and,
  for a valid patch, the `result` applying it must give exactly; a refused one gives
  `SessionPatches.Apply`'s reason.
- **PWA:** `pwa/test/unit/protocol-vectors.test.mjs`. Each host record goes through the PWA's own
  readers (`protocol.js`, `launch.js`, `usage.js`, `update.js`, `host-client.js`, the service
  worker). A valid vector must keep every part the PWA uses, and a refused one must be dropped.
  `checkAnswer`, `checkReply` and `checkLaunch` must agree with the host's checks word for word.
  The answer, reply, stop, launch, list, attachment and usage requests are built by the PWA's own
  services and must equal their vectors. An attachment starts from a picked file prepared as the
  reply box prepares one, and a refused start a person could cause (a blank or long name, an
  empty or oversized file) must never be sent as it is. A chunk comes from a file of the size its
  context gives. The signed commands are signed again with the fixed keys and must give the same
  bytes and MAC. A record the PWA does not replay is listed there with the reason. Each `SessionPatch`
  is applied with `session-patch.js` as its check, and `session-patches.json`'s recordings go
  through it alone and through a subscription for patches, step by step.
- **Swift** (the `apple/` package): not yet. To adopt the folder, read each file as above. Each
  `host` record goes through the package's decoders: a valid vector keeps every field the app
  uses, and a refused one is dropped. Each `client` record goes through its encoders and any
  checks it mirrors. The signed commands are signed again with the fixed keys. A disagreement is
  then added as a known difference with `"differs": "swift"` and an issue, in
  `tests/AgentBridge.Protocol.Tests/KnownDifferences.cs`.

## Payload size report

Run `dotnet run --project tools\AgentBridge.Quality -- payload-sizes` from the repository root
(use `tools/AgentBridge.Quality` on Unix). The command is native .NET; it starts no PowerShell process.
The read-only report prints each record type's minimum and maximum serialized UTF-8
bytes and vector count as tab-separated columns, sorted by ordinal record name.
It measures the compact `json` payloads in both `valid` and `refused`, not the
fixture wrappers, contexts or normalized `reads`. Serialization uses the protocol's
relaxed JSON escaping. Non-record fixtures (such as Noise and roster vectors) are
not message types and are excluded. Invalid JSON or malformed record vectors fail
with the file name, before any report is printed.

Use `--vector-path <folder>` to measure another vector folder. This is measurement
only: there is no byte budget or CI gate.

## Regenerating

The C# records generate the files: `ProtocolVectors.cs` and `KnownDifferences.cs` in
`tests/AgentBridge.Protocol.Tests`, `SignedCommandVectorTests.cs` in `tests/AgentBridge.Host.Tests`,
`PatchReplayTests.cs` in `tests/AgentBridge.Host.Core.Tests`, and `NoiseTests.cs` in `tests/AgentBridge.Transport.Tests`. A test in each project fails when the committed files differ
from what they generate. After a deliberate change to a record, a limit, a check's words or the
vectors themselves, write them again:

```powershell
$env:UPDATE_PROTOCOL_VECTORS = '1'
dotnet test tests/AgentBridge.Protocol.Tests --filter "FullyQualifiedName~The_committed_vectors"
dotnet test tests/AgentBridge.Host.Tests --filter "FullyQualifiedName~The_committed_signed_command_vectors"
dotnet test tests/AgentBridge.Host.Core.Tests --filter "FullyQualifiedName~The_committed_patch_sequences"
dotnet test tests/AgentBridge.Transport.Tests --filter "FullyQualifiedName~The_IK_handshake_and_transport_messages"
Remove-Item Env:UPDATE_PROTOCOL_VECTORS
```

(`UPDATE_PROTOCOL_VECTORS=1 dotnet test …` in bash.) Then run the PWA's unit tests. Commit the
files with the change that moved them.
