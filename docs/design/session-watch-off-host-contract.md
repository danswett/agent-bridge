# Off-host session-watch observation boundary

**Status: unaccepted proposal, Dec 1, 2026 PT. Document/scenario review only;
no implementation, runtime defaults, activation or passing beta acceptance.**
Part of [the bounded observation issue][issue] and [product-only beta exit][beta],
under [session watch][watch-issue]. This is an additive proposal, not a second
watch engine, notifier, credential scheme or replacement for the canonical
[host-local watch design](session-watch.md).

## Decided boundary and evidence today

The beta target is the installed product alone: no Fleet checkout, PowerShell,
Home Assistant, OneDrive runtime state or recurring manual credential/grant
renewal prerequisite. The [owner correction][correction] limits the engine to
generic SESSION HEALTH; repository-specific PR/CI interpretation, failure
routing, arming and merging remain repo-side. Its generic exact-session-ID
notification boundary confers no independent authority to send.

The watch design's "When the watch itself fails" explicitly leaves the dead-host
gap to interim coordinator checks. Its S4/S5 and stale-policy authors retain
their work: [S4b missing/offer][watch-a], [S4c loop wiring][s4],
[S4d host.status heartbeat][watch-b], [S4e clean-end signal][s4e]
and [stale policy][stale].
Those PRs are custody/context, not imported code or merge prerequisites here.
The [supervisor proposal](session-supervisor.md) also preserves the interim
offline check. This note does not retire it or claim product equivalence.

Current source evidence:

| Source | What it establishes, and what it does not |
| --- | --- |
| [`SessionWatchLoop`](../../src/AgentBridge.Host.Core/Watch/SessionWatchLoop.cs), `Pass` / `LastPass` | Nullable, volatile, host-local UTC timestamp; updated after evaluation and synchronous notify return, including quiet/held passes. Not durable, not evidence that discovery was complete or a notice reached anyone. |
| [`RosterFields` / `SessionRegistry`](../../src/AgentBridge.Relay/RosterFields.cs) | Allow-listed account-scoped machine/session snapshots, epoch/sequence ordering and receipt-age expiry. Records are memory-only; the current allow-list has NO watch `LastPass`, watch-enabled or discovery-held field. Registry heartbeat is not watch progress. |
| [`RelayFleetRoster.Local`](../../src/AgentBridge.Host/Fleet/RelayFleetRoster.Local.cs) | Reconciles presence and registry; missing/unsupported streams or account changes can refuse reads. A connected host without a session record does not establish a complete session view. |

Neither a cached roster nor a returning socket closes the gap. A roster
signature authenticates its producer; it does not prove producer correctness,
current watch execution, notification delivery or session completion.

## Proposed observation contract (not an admitted wire schema)

An admitted product observer consumes native authenticated evidence only. It
does not probe, type into sessions, sample host health or install a watch.
Evaluation returns data; an existing separately authorized notification path
would decide whether a notice may be emitted.

| Logical input/output | Required invariant |
| --- | --- |
| Observation scope | Authenticated account and enrolled observed device ID; observer identity and admission checked independently. Names, role labels, message text and GitHub login are not identity or authority. |
| Membership/evidence revision | Verified current enrollment/trust revision, producer device/run incarnation, source epoch/sequence and evidence reference. Revoked, mismatched or unverifiable evidence is rejected, not a healthy/offline claim. |
| Device availability | Explicit presence/registry freshness and connectivity reason from a current native view. Missing inventory is unknown, never affirmative offline or session exit. |
| Watch progress | Whether this watch is expected/enabled, watch run incarnation and monotonically advancing successful-pass evidence, bound to its producer. Missing/disabled/unsupported stays distinct from a stale expected watch. |
| Discovery coverage | Complete versus held, truncated, resyncing or unavailable session evidence, scoped to the same observation. A successful held watch pass proves loop progress, not healthy session coverage. |
| Time/currentness | Producer timestamp plus trusted receipt age, ordering cursor and observer-local monotonic elapsed time. Cross-device wall-clock subtraction alone cannot establish freshness. |
| Delivery evidence | Exact notice/episode identity and verified/refused/unconfirmed delivery disposition, with evidence reference. Queue acceptance or notify return is not delivery. |
| Result | Scope, evidence revisions/ages, observation disposition, explicit reason, coverage and independent delivery disposition; last verified state is visibly historical when currentness is lost. |

All additions above, including the watch-progress producer, signed transport,
observer admission and cross-run freshness validation, are **missing contract/
implementation work**, not fields claimed to exist. An optional exact full
session ID plus incarnation may bind an existing authorized session notice;
device failure is not expanded into guessed session targets or a new owner.

### Evidence/result table

Rows retain multiple applicable reasons; a fresh fact never masks another
dimension's uncertainty. Only a complete, verified conjunction permits healthy.
Invalid identity/currentness prevents all affirmative health classifications.

| Evidence available | Observation disposition / permitted conclusion |
| --- | --- |
| Current authenticated native view explicitly reports the enrolled device offline, with a trustworthy source/age | **Device offline (as reported)**; unreachable from this view, not proof the machine died or any session ended. Cached offline plus failed source read is unknown instead. |
| Device currently online; admitted expected-watch producer exists, but its last verified progress exceeds an accepted freshness policy | **Online, watch heartbeat stale**; watch progress missing, cause unknown. Advancing roster heartbeats cannot refresh it. |
| Watch progress absent, not yet produced, unsupported, disabled or never observed | **Watch unknown/unavailable**, retaining the exact reason; do not fabricate a last pass or apply a stale timer to an invented baseline. |
| Discovery held, truncated, resync incomplete or no session record | **Roster held/incomplete**; mark session coverage unknown even if the device and watch are live. Absence never means ended. |
| An authorized notice was submitted/queued, but final delivery is not verified | **Delivery unconfirmed**, orthogonal to health; not delivered, not a fresh incident and not permission to resend with a new ID. |
| Future/backward timestamps, old epoch, replayed/regressing sequence, unverifiable age or a reset monotonic clock without re-established baseline | **Clock-skew/unknown** or rejected replay; retain last trusted cursor. Neither extends freshness nor starts recovery. |
| Relay/source unavailable, registry stream gap or lost membership verification | **Observation unknown**; last facts are historical, not newly offline, healthy or ended. |
| Same-scope admitted device online, current advancing watch progress, complete discovery and valid currentness | **Healthy within observed scope/window** only. Report delivery separately; this is not proof every session delivered work or completed. |

No watch-stale, grace, reminder, recovery-stability or retention threshold is
accepted here. Existing roster expiry and local-watch timings are evidence of
their own behavior, not defaults for this proposal. Selecting policy and its
clock/reset semantics requires separate acceptance before runtime classification.

## Placement, protected continuity and notice deduplication

**Where it could run:** a native product service behind the relay, or any
still-admitted product observer on an enrolled device. Service placement and
availability objectives are unresolved proposals, not a deployed service or
authority for a host principal. No designated machine or machine-specific keeper.

**Where state must live:** protected account-scoped product state behind the
relay, independent of observer machines. The session registry, including the
[staged Azure recovery checkpoint](../protocol/roster.md#session-registry-each-machines-sessions),
is NOT that store: it retains bounded session records, not incident/dedupe state.
The checkpoint is a pending design, not shipped by this docs-only slice.
Local caches cannot be the authoritative incident/dedupe
ledger; OneDrive, shared folders and a Fleet checkout cannot substitute.

**When an observer leaves:** another still-admitted observer must be able to
resume from verified protected state, rechecking current enrollment, source
currentness and notification permission. This resumes observation only, never
role ownership, session custody or lifecycle actions. With no admitted observer
or available service there is a coverage gap, not an assurance of monitoring.

Proposed minimum state reuses the watch's episode/digest idea: account/device,
condition, durable incident generation, accepted source cursor/run, last verified
evidence, open/recovered status, notice ID and submitted/confirmed/refused/unknown
outcome. Observer ID is audit provenance, NOT part of incident identity.
Observer restart or roster reconnect must not create a fresh episode.

Before any authorized notice, atomically compare-and-set the incident revision
and persist its notice intent. Concurrent observers share that incident and
notice ID; losers reload rather than publish another digest. An expiring claim
alone never clears an uncertain submitted intent. Recovery closes the incident
only on fresh authenticated progress/coverage under separately accepted policy;
it does not delete notice history or immediately rearm on a reconnect.

Protected-state integrity, access isolation, anti-rollback cursors, atomic
updates, bounded retention and any delivery-side idempotency/reconciliation
remain explicit gaps. Do not promise exactly-once delivery: after response loss,
hold an unconfirmed intent and reconcile the same notice ID if an admitted
delivery contract supports it; otherwise no automatic resend. State unavailable,
corrupt or rolled back means **HOLD notification**, show unknown coverage in the
product, and never start an empty ledger that floods duplicate notices.
No accepted protected dedupe or notification contract means no runtime cutover.

## Scenario review (design expectations, NOT RUN)

| Scenario | Expected result and continuation boundary |
| --- | --- |
| Observing host dies before notice intent | Another admitted observer reloads protected incident/cursor state and fresh evidence; one CAS winner may propose a notice. No machine assignment or successor launch. |
| Observing host dies after submit, before acknowledgement | Successor retains the same unconfirmed intent/notice ID; reconcile, never create a fresh send. No duplicate notice storm or claimed delivery. |
| Observed host dies | A current native offline report yields reported-offline, or failed evidence yields unknown. Existing session identities remain unresolved; no auto-end, replacement or guessed owner. |
| Host stays online while watch stops | Only a previously admitted watch-progress producer and accepted expiry can establish stale. With today's missing transport the result is watch unknown, not detection claimed complete. |
| Relay unavailable, or stream resumes with a gap | Currentness is lost; display unknown and historical evidence. Hold publishing if protected state/authority cannot be verified; resync before classification. |
| Old/replayed heartbeat; clock jumps; producer restarts | Reject regression/replay without moving freshness; uncertain time is unknown. A new run needs authenticated anti-rollback/currentness validation, not a timestamp-based reset of the incident. |
| Two observers resume together | Shared incident identity plus protected CAS admits one notice intent; neither a different observer nor lease expiry duplicates a pending send. |
| Genuine recovery, then another outage | Fresh validated evidence under an accepted recovery policy closes the first incident once; a later independently established outage opens the next generation. A cached heartbeat or one reconnect is not recovery. |
| Protected state or observer admission is lost | HOLD notices; coverage unknown. Removal/revocation is not permission for another principal to inherit action rights; restoration requires independently valid admission and retained state. |

## Authority, custody and remaining acceptance

Notification-only. No prompt answering, trust/permission confirmation, automatic
end/restart, agent-error recovery, credential accessor/provisioning, new host
principal, role-ID/holder/succession code, repository CI/PR loop or self-authorized
agent send. Existing enrollment, lite-trust, person/grant gates, switches and kill
epochs remain mandatory and independent of observation success. Nothing here
borrows a person, agent or script credential or changes a poster list.

An agent-directed notice needs a separately admitted exact-session-ID delivery
boundary with its existing authority, caps and audit. This proposal grants none.
Person delivery also needs an accepted product notification/admission path; no
new pager or generic notifier implementation is specified. The old design's
per-machine `watch` credential/monthly renewal is not adopted as the beta answer.
Original S4/S5, stale-policy and notification authors retain their cuts.

Acceptance still needs approved producer/transport and observer admission,
protected durable dedupe and uncertain-delivery handling, clock/recovery policy,
placement/availability and privacy/retention decisions, plus separately authorized
isolated product acceptance evidence. Authoring/merging this document satisfies
none of those runtime gates and does not complete the beta exit criterion.
Only this new document changes; existing watch/design/code and interim checks
remain untouched. Validation is document/scenario review and `git diff --check`;
no probes, watch process, host-health sampling, live machine tests or load tests.

[issue]: https://github.com/danswett/agent-bridge/issues/4930
[beta]: https://github.com/danswett/agent-bridge/issues/4859
[watch-issue]: https://github.com/danswett/agent-bridge/issues/4262
[correction]: https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349
[s4]: https://github.com/danswett/agent-bridge/pull/4367
[s4e]: https://github.com/danswett/agent-bridge/pull/4378
[watch-a]: https://github.com/danswett/agent-bridge/pull/4355
[watch-b]: https://github.com/danswett/agent-bridge/pull/4371
[stale]: https://github.com/danswett/agent-bridge/pull/4909
