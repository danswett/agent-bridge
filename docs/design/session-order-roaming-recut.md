# Host read-marker re-cut for the v2 boundary

Status: design-only proposal, Dec 5, 2026, Pacific. No source/test change,
mark operation, notification consumption, pruning or sync is enabled here.
Authority remains [session-order-roaming section 16](session-order-roaming.md#16-main-text-read-boundary-approved-staged-successor);
this note neither changes it nor records a new owner decision.
Part of [roaming order/read state](https://github.com/danswett/agent-bridge/issues/759);
notification integration serves [the send-time rule](https://github.com/danswett/agent-bridge/issues/1190).

## Evidence and present boundary

Compared [PR 5222](https://github.com/danswett/agent-bridge/pull/5222) at
[afd2d64c70621a8b670eabb54988caeac0951d2e](https://github.com/danswett/agent-bridge/commit/afd2d64c70621a8b670eabb54988caeac0951d2e)
with main snapshot
[73e08f0b10b58547a6dc96eaf06921fe1f88bcc4](https://github.com/danswett/agent-bridge/commit/73e08f0b10b58547a6dc96eaf06921fe1f88bcc4).
The [recorded hold](https://github.com/danswett/agent-bridge/pull/5222#issuecomment-7399190261)
does not authorize this builder to release, retarget or mutate that PR.
Its claimed validation is historical evidence, not validation of these future cuts.

Main already has internal producer provenance, `MainTextReadIssuer` and an optional
`SessionTracker.MainTextEnvelope` seam. `SessionSource.NewTracker` does not inject
the issuer, and `Program` does not compose it. There is no account-qualified
Source capture, wire read boundary, marker handler or read-based push suppression.
Existing `ResponseId`, `ResponseTurn`, `Activity.TurnCount`, history,
`sessions.read` and `connector-read-v1.json` retain their existing meaning.

The future `session.markRead` value is
`{"version":2,"generation":"0123456789abcdef0123456789abcdef","sequence":1}`
under the separate person-only `sessions.markRead` capability. Generation is an
opaque equality fence: exactly 32 lowercase ASCII hex characters, never ordered.
Sequence is an integral JSON number in 1..9007199254740991; integral numeric
spellings such as `1.0` are accepted. Numeric legacy turns are never converted.
Only within the same issued generation can a forward-only acknowledgement cover
a notice. Missing/stale/unproved boundaries never suppress; refuse with sanitized
diagnostics and preserve committed memory/disk on failed requests or persistence.

Equal text, equal native IDs, display counts and parser epochs do not identify a
replay. New complete main-text publications reserve before exposing exact text;
questions, approvals, delegates, tools and status-only echoes are not publications.
All three native providers' cold/reset witnesses remain UNKNOWN. Qualified
unchanged checkpoint replay may preserve acknowledgement; UNKNOWN reconstruction
requires conservative durable rotation, not a fabricated proof from matching bytes.

## What PR 5222 delivers, and what survives

The 367-WHOLE proposal adds `SessionReadMarkers` and tests; numeric protocol
constants/docs; remote dispatch and hello advertisement; universal local-pipe
refusal; `SessionService`/`Program` composition; and final-send finished filtering.
Its host-local v1 file holds account plus a session-to-`int` map, capped at
1500 entries and 1 MiB. It advances a maximum, saves through a private temporary
file/flush/replacement, checks admission again before replacement, and removes
markers when sessions disappear. `Outgoing.Turn` captures the display turn count.

Survive as requirements/test patterns, not as an unchanged cherry-pick:

- Separate write authority from read-only `sessions.read`; admit only a current
  same-account paired person over an open encrypted relay channel, rechecked at
  commit. Pins-off, revoked, unpaired, other-account, host/service/connector and
  every pipe caller remain refused, including the local app and agent descendants.
- Host-local ownership without an account key, relay marker route or sync enablement.
  Keep bounded private persistence, commit-before-ack, idempotence within one
  generation, refusal without eviction, sanitized errors and account isolation.
- Check at final send, including reconnect/retry/collapse, with no extra network
  wait or delay. Restrict suppression to finished notices; reading never answers
  or suppresses questions, approvals or reminders or withdraws a shown Web Push.
- Reuse the failed-save, lost-admission, account-switch, capacity and fake-clock
  test scenarios, rewritten to issued generation/sequence captures.

## Conflicts that prevent landing the old cut unchanged

| Area in PR 5222 | Conflict and re-cut disposition |
|---|---|
| `RemoteAuthorization.cs` | Parses `turn` with `TryGetInt32`, dispatches immediately and filters an already-offered capability. Replace with strict v2 object validation and current account/session/issued-generation admission; keep dispatch and advertisement dormant until a separate activation ruling. |
| `Program.cs` | Constructs the numeric store after Source starts, assigns `push.ReadTurn`, and installs `SessionService.ReadMarkers`, making consumption live. Do not copy these hooks; future composition must bind the issuer before eligible publication and activate nothing by default. |
| `PushNotifier.cs` | Captures `Activity.TurnCount` and compares `ReadTurn >= turn`. Display counts cannot distinguish equal-text occurrences, restarts or generations. Capture the immutable exact-text boundary and account/session binding when forming the notice; compare only same-generation acknowledgement at final send. |
| `SessionReadMarkers.cs` | `Dictionary<string,int>`, v1 persistence and display-count range checks cannot prove issued main text. Its separate file must not become a competing issuance/ack authority. Extend the existing v2 ledger transaction instead. In-memory prune-before-save also violates refusal-preserves-state; retirement needs its own transactional cut. |
| `SessionService.cs`, `LocalApi.cs`, `Sessions.cs` and docs | Operation/capability spelling and pipe refusal survive; offering the operation now and describing numeric requests/`dropped=read` as live do not. Update executable contracts with their implementing cuts, not section 16. |
| Tests | Existing admission/persistence/filtering tests are useful seeds, but their numeric fixtures cannot qualify v2. Add wrong-generation, future-sequence, malformed-object, provenance-loss and account/capture-race cases. |

## Ordered buildable cuts

Each maximum below is additions plus deletions, including ALL files, tests and docs,
strictly below 400 WHOLE. Budgets are proposals, not measured changes or launch
grants. Land prerequisites first, then branch each new cut from fresh main;
split again before exceeding its cap. Add the named failing tests before source.
All pre-activation APIs are explicit dormant seams exercised only by fixtures.
No slice changes section 16, enables sync or claims provider cold-witness proof.

1. **RC1: immutable account/session/main-text capture (max 300).**
   Depends on existing S2a issuer and S2bA Tracker seam.
   Files: `src/AgentBridge.Host.Core/MainTextReadIssuer.cs`, `SessionTracker.cs`,
   a proposed `MainTextReadCapture.cs`;
   `tests/AgentBridge.Host.Core.Tests/MainTextReadIssuerTests.cs`, `MainTextTests.cs`.
   Tests first: exact text accompanies its committed boundary; failed issuance,
   partial/gapped reads and account changes before commit yield no eligible capture;
   equal-text and A/B/A publications remain separate; cold replay stays UNKNOWN.
   The issuer returns the account/session binding committed with the text/boundary,
   under its transaction lock; Tracker never resamples an account to attach it.
   Expose a narrow immutable Core type, not raw ledger entries or a Protocol field.

2. **RC2: Source snapshot/cache invalidation (max 360).**
   Depends on RC1. Files: `src/AgentBridge.Host.Core/SessionSource.cs`,
   `MainTextReadCapture.cs`, `tests/AgentBridge.Host.Core.Tests/SourceTests.cs`.
   Tests first: stale capture invalidated on catch/remove/keepRow replacement,
   transcript change and account switch; coalesced/cached/equal JSON cannot reuse
   the old boundary; capture/save races never pair new text with an old boundary.
   Fixture-only issuer injection; production Source/serve remain unconfigured.
   Bound repeat diagnostics, and retain normal session reads on capture failure.
   `MainTextReadCapture.cs` defines the narrow Core capture-provider delegate;
   Source exposes its coherent current lookup, independently of `ISessionSource`.
   Keep `ISessionSource` and all existing implementers/fakes unchanged. RC5/RC6
   inject that provider separately; RC8 alone supplies production composition.

3. **RC3: strict request/value validator (max 260).**
   Depends on existing v2 contract; may build independently of RC1/RC2.
   Files: proposed `src/AgentBridge.Host/SessionReadRequest.cs`,
   `tests/AgentBridge.Host.Tests/SessionReadRequestTests.cs`,
   `docs/protocol/v1-sessions.md` (future contract only).
   Tests first: section 16's entire numeric/generation matrix, including `1.0`,
   safe maximum, fractions and rounded out-of-range values; malformed/duplicate
   fields refuse. Parse without dispatch, issuance, advertisement or conversion.

4. **RC4: transactional v2 acknowledgement (max 340).**
   Depends on RC1 and RC3. Files: `src/AgentBridge.Host.Core/MainTextReadIssuer.cs`,
   `MainTextReadCapture.cs`, `tests/AgentBridge.Host.Core.Tests/MainTextReadIssuerTests.cs`.
   Tests first: same-generation lower/equal requests are no-ops, future/out-of-issued
   requests and stale captures refuse, and other generations never cover each other.
   Flush/replace failure, account change and admission loss before commit leave
   ack/checkpoint/memory/disk unchanged. Share the issuer's lock/ledger transaction;
   no second marker file, numeric import, memory-first commit or runtime caller.

5. **RC5: dormant paired-person handler and pipe fence (max 350).**
   Depends on RC2/RC3/RC4. Files: `src/AgentBridge.Host/RemoteAuthorization.cs`,
   `SessionService.cs`, `LocalApi.cs`, `src/AgentBridge.Protocol/Sessions.cs`;
   `tests/AgentBridge.Host.Tests/RemoteAuthorizationTests.cs`, `LocalApiTests.cs`.
   Tests first: paired-person matrix, pins-off and existing-channel revocation,
   account switch at commit, all pipe caller kinds and unconfigured refusal.
   Explicitly injected capture-provider/ack fixtures may call the handler;
   default hello never offers it. `sessions.read`/connector operations are
   unchanged. No `Program` wiring.

6. **RC6: dormant captured-boundary notification consumer (max 350).**
   Depends on RC2/RC4. Files: `src/AgentBridge.Host/PushNotifier.cs`,
   `tests/AgentBridge.Host.Tests/PushNotifierTests.cs`.
   Tests first: final-send/retry/reconnect/collapse use the queued exact capture;
   same-generation covered finished notice drops, but B/1 is not covered by A/7.
   New equal-text publications, missing/stale capture, read failure, account switch
   and persistence refusal send normally; questions/approvals/reminders still push.
   Inject the RC2 capture-provider and RC4 acknowledgement lookup independently
   of `ISessionSource`. Preserve scheduling/presence; no runtime delegate assignment.

7. **RC7: transactional retirement/pruning (max 280).**
   Depends on RC2/RC4. Files: `src/AgentBridge.Host.Core/MainTextReadIssuer.cs`,
   `SessionSource.cs`, `tests/AgentBridge.Host.Core.Tests/MainTextReadIssuerTests.cs`,
   `SourceTests.cs`. Tests first: failed retirement preserves ledger and quota;
   remove/re-add/replacement cannot revive an old generation or acknowledgement.
   Fixture-only seam; no automatic eviction of another live session's state.
   This does not implement or waive the separate Source capacity fix.

8. **RC8: negotiated serving/composition, held for lead ruling (max 360).**
   Depends on RC1-RC7 and resolved OPEN choices below.
   Files: `src/AgentBridge.Host/Program.cs`, `SessionService.cs`,
   `src/AgentBridge.Protocol/Sessions.cs`, `docs/protocol/v1-sessions.md`,
   `docs/host-config.md`; proposed `tests/AgentBridge.Host.Tests/ReadBoundaryCompositionTests.cs`.
   Tests first: default-off offers/issues/consumes nothing; explicitly admitted
   fixture composition serves exact text/boundary before accepting a mark;
   unqualified/mixed clients cannot activate it; account/reset/revocation fail safe.
   Reuse one issuer/ack owner and existing lifecycle. Wire-field, client negotiation
   and activation are not granted here; split serving from activation if needed.

## OPEN for the lead; deployment and privacy

**OPEN:** the specific person admission/activation evidence beyond today's pin
checks; wire location/negotiation and mixed-client behavior; whether/when RC8 may
enable serving, marking, consumption or pruning. The capability/operation name
and v2 value are already fixed by section 16, not reopened design choices.
**OPEN:** legacy-file disposition/reset consent and the separate capacity/throughput
cut before production composition. Never silently import numeric acknowledgements,
erase corrupt evidence, fabricate a cold witness or claim bounded fsync latency.

Future issuance/ack state runs with the owning host's sessions, not a named machine
or fleet coordinator. Its private, account-bound capped ledger holds generation,
sequence, acknowledgement, checkpoint and a text hash, not prompts/history/text.
When that host leaves, its sessions have no fresh eligible boundary: clients keep
their existing local state and notifications never wait for another host.
Cross-host marker transfer, encrypted offline-marker sync and account-key work
remain separate roaming slices; this re-cut supplies no distributed authority.
