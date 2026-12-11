# Roster-driven batch launch and end

Design deliverable for [S1][s1], part of [batch lifecycle][epic].
**Proposal, Dec 9, 2026 PT; no implementation, approval or rollout claimed.**
Based on ENG268's Dec 8 Opus-authored proposal (`claude-opus-5.5`).
This reconciliation incorporates the ENG261 roster review, the issue's
Phase 1 correction and the epic's Dec 9 host-update recovery scenario.
Build slices remain held until the design receives the required approval.

## Scope and evidence

One native call launches or ends N sessions, returning independently progressing,
truthful per-item outcomes. Twenty independent launches take scheduling seconds
plus agent startup, not twenty registration waits. This is an acceptance target,
not measured performance. Both app and Chief use the same batch engine.

Source baseline: [main e7015c60][baseline]. Existing foundations:

| Source | What exists, and what must change |
|---|---|
| [FleetLaunchCommands][launch-cli] | Single launch; add a batch adapter, not another launcher. |
| [LaunchService][launcher] | A host-wide start-turn semaphore; it releases before registration follow. Narrow actual conflicts, not the registration wait. |
| [LaunchRequestStore][requests] | Durable request binding, change notification, 24-hour results and 30-day used-ID retention; interrupted `Launching` becomes `Failed/restarted`, not proof of no effect. |
| [FleetEndBatch][end-batch] | v1 explicit IDs, durable binding and child IDs; the compatibility executor now shares eight per-profile slots and keeps binding/result locks outside stop waits. |
| [Roster consumer boundary][boundary], [request index][q-index] | One fact surface; sessionless Q operations, exact activation and coverage. These are contracts, not proof every producer/consumer is wired. |

This note supersedes the earlier draft's per-machine status polling/probes,
app exception of N single calls, new PowerShell adapters, policy-audit gate,
fleet-worker-only end scope, 50/32-item policy ceilings and restart warm-up refusal.
Those are not Phase 1 requirements. Existing live guards are not disabled by a doc.

The [implementation foundation][implementation] preserves v1 replay identities and
safety checks. Independent single-end requests use request/session exclusion;
conflict waiters take no batch execution slot, and synchronous preparation runs
on the bounded executor. `/exit` typing stays exclusive; its queue wait has a
separate grace-sized bound that refuses before dispatch without stop intents,
recovery holds or termination. Graceful injection
and exit get a fresh grace period after the slot is acquired.
The single-end CLI allows 45 seconds for the receipt, covering the typing queue,
graceful exit and termination waits. A failed batch result write cancels pending
dispatch before diagnostic logging can block; already-dispatched stops still settle.
Batch replays return committed rows and `unproved` for missing results without
waiting for other stops or redispatching. This is not v2 admission, account-scoped
Q/watch, launch parallelism, filter end, technical-store migration or Phase 1
gate-removal completion; those remain the shared-service implementation work below.

The [owner's phase update][phase] controls: own signed-in account and the existing
owner kill switch are the only authorization gates. Grants, pins, role restrictions,
policy quotas and policy-audit availability belong to Phase 2. Technical identity,
input validity, durable replay, trust prompts and work preservation still matter.
Answering, replying and trust-prompt responses retain their existing person boundary;
this design adds no automated prompt-answering authority.

## Engine home, state and node loss

Generic lifecycle belongs in the agent-bridge product engine: host execution
services plus the account-scoped durable service/projection behind the relay.
Native repo-side queue/reaper policy belongs in `tools/AgentBridge.Quality` and the
blueprint pack. Neither belongs in new slipgates-fleet PowerShell.

The durable batch manifest, routing, item bindings and result revisions live in
the product operation store behind the roster API. Host request journals remain
the producers of execution facts and effect fences, not a second consumer API.
The submitting host keeps a durable outbound payload until target admission;
the target keeps admitted launch intents until execution is reconciled.
Prompts stay in protected payload custody, never public roster/audit fields.
Reuse the native request/outbox stores and their atomic commits; do not introduce
an independent batch journal that can disagree with single-item execution.

Executors run on the chosen owning hosts; no coordinator or named VM is required.
Losing the submitting node does not erase the committed manifest. A surviving
native consumer can observe it through the same account-scoped operation view.
Payload dispatch resumes only from durable payload custody, not roster metadata.
Losing the target leaves its items pending/uncertain; it never reallocates an
already bound launch to another machine. Permanent loss needs explicit resolution,
not a speculative replacement. Unrelated machines continue.

## Proposed native API

These are proposed versioned entry points, not commands shipped by this PR:

```text
agent-bridge-host fleet launch-batch --file items.json --request <uuid> [--wait <seconds>]
agent-bridge-host fleet end-batch --file targets.json --request <uuid> [--wait <seconds>]
agent-bridge-host fleet end-batch --filter <expression> --request <uuid> [--dry-run]
agent-bridge-host fleet batch-status --request <uuid> [--watch] [--cursor <cursor>]
agent-bridge-host fleet batch-cancel --request <uuid> --items <keys> --expected-revision <revision>
agent-bridge-host fleet batch-resolve --request <uuid> --file evidence.json
```

Pipe/host operations are `fleet.launch.batch`, `fleet.end.batch` and
`fleet.batch.watch`; app and MCP adapters call the same engine, not N single verbs.
Recovery operations are `fleet.batch.cancel` and `fleet.batch.resolve`.
Preserve today's single-end CLI as an adapter. Version the new manifest rather
than silently extending the existing v1 end request/result schema.
Person-authenticated app calls preserve their person provenance; agent calls use
the authenticated session principal. Never trust a principal supplied in JSON.

```json
{
  "version": 2,
  "request": "11111111-1111-4111-8111-111111111111",
  "items": [
    { "item": "review-a", "target": "auto",
      "launch": { "agent": "copilot", "name": "Review A",
                  "model": "gpt-6.1-sol", "effort": "high",
                  "workspace": "<approved workspace>", "isolated": true,
                  "prompt": "<private launch prompt>" } }
  ]
}
```

Launch fields reuse the single-launch validator, including unsupported
`endWhenIdle` refusal; never silently drop an option. A CLI-local `promptFile`
is read before submission; no remote filesystem path is interpreted as a prompt.
Explicit end items carry `{item, machine, sessionId, activationId, expectedRevision}`.
Filters use typed conjunctions over machine, state, idle duration, descriptive
role and verified work-completion facts. Unknown fields/duplicate item keys are
bad input. Names and display roles select candidates, never establish authority.

The caller persists the request UUID before sending; omitted IDs are generated,
persisted and printed before dispatch. Item keys are stable, unique printable
ASCII identifiers of at most 64 bytes. One batch mixes machines, names, agents,
models, efforts and prompts. Missing per-item technical inputs produce explicit
item outcomes, never silent omission.

Admission seals the complete manifest before dispatch and returns promptly with
every item accounted for; it does not wait for startup, registration or stop.
Reply: `{version, request, cursor, results, counts, pending, uncertain}`.
Each result includes item key, resolved machine, child request, state, fixed
reason, revision and any proven session/activation. Large replies are paged under
one snapshot/cursor, never truncated and labeled complete.
Exit 0 means every item has a known terminal outcome, not that every item succeeded;
2 means invalid input, 4 whole-request refusal before effects, 7 pending/uncertain.
Partial refusals and failures remain visible in the rows and summary.
Wait expiry returns current rows and cursor; it never cancels or renews the request.

### Wire and event delivery

One logical call may stream bounded manifest/payload chunks. Group transport by
machine; include batch/item IDs, manifest digest, chunk ordinal/digest and final
seal. Receivers verify complete coverage/digest before exposing admission.
Bound encoded bytes, parser depth and in-flight buffers; drain/backpressure rather
than imposing a semantic session-count ceiling. Existing v1 end's 200-ID bound
stays a compatibility limit; the new adapter chunks internally.
Respect [SecureChannel][channel]'s 65,519-byte plaintext bound; target at most
60 KiB for the complete encoded frame, including envelope overhead. Reject an
indivisible oversized item explicitly; never truncate prompts or split identity.

Reuse authenticated transport and signed envelopes bound to account, peer,
audience, action and canonical payload hash. Extend action domains for versioned
batch launch/end. The source host attests the actual caller; no grant-derived
subject in Phase 1. Authenticated own-account transport is not a new pin ceremony.
Fresh envelopes/nonces may carry the SAME durable item after reconnect.
Keep replay integrity, but replace blanket restart warm-up/RateCap policy refusal
with request dedupe and truthful pending transport recovery. An unprovable frame
never authorizes an effect.

Producers publish item transitions into roster Q/operation facts, even before a
session exists. One resumable batch subscription supplies all machines' results;
CLI `--wait`, app and Chief consume that stream. No per-item/per-machine polling,
timer-based status loops, HA reads or private launch-ledger joins.
Use durable cursors: subscribe/baseline coherently, replay after disconnect,
dedupe revisions and signal coverage gaps. A gap keeps last-known rows explicitly
stale/pending until background resync; it never produces a successful empty batch.
Single-shot status reads inspect the same projection, not host status side APIs.

## Identity, concurrency and effect fences

Reserve `(account, batch UUID)` once, recording the authenticated original caller
as immutable provenance, not a caller-specific namespace for new effects.
Bind each item key to a canonical digest of operation, resolved target and effect
arguments. Once chosen, `auto` placement is recorded; replay never recomputes it.
Canonicalization, UUID byte order and child-ID vectors belong in the protocol slice.
Use domain-separated child UUIDs from account, batch UUID, item key and operation
version. A different principal cannot rekey the same account/batch into new work.
End v2 additionally binds the exact activation; retain v1's existing ID algorithm
when replaying old records. Policy snapshot changes do not create a new effect ID.
Same identity/same binding returns current evidence; changed binding conflicts.
Any authenticated same-account successor may watch, replay, cancel or resolve the
saved batch under Phase 1's existing gates. Replay preserves original provenance
and exact bindings; it neither impersonates that caller nor gains person-only
prompt/trust authority. Other-account access fails; no grant/role service is needed.

One roster snapshot supplies machine offers/load (including zero-session hosts),
pending reservations and end candidates. Placement assigns lowest projected
resource load with stable device-ID tie-breaks and accounts for earlier items in
the batch. Per-machine reservation CAS prevents concurrent batches overbooking
actual resources. No HA or per-host placement probes repair missing roster facts.
Unknown eligibility is pending with its cause, not empty capacity or a policy veto.
Incomplete unrelated coverage need not block an exact proven target.

For filter end, freeze the selected activation set, filter and relevant roster
revision in the manifest. Incomplete filter coverage cannot silently select a
partial set; dry-run shows the snapshot and sends nothing. Sessions becoming idle
later never join an already admitted batch. Missing verified `workComplete` means
unknown, not finished; publish it from the owning producer or omit that candidate.
Reaper may supply explicit fenced targets selected from the same roster facts.

Independent items run concurrently across and within machines. Use brief
reservation/binding CAS commits and per-activation end gates; never hold a
fleet-wide, batch-wide or journal-file lock across I/O, process creation,
registration or a stop wait. Existing global start-turn serialization must be
split into actual resource/correlation domains before claiming within-host
parallel launch. Pre-stage independent worktrees outside the effect fence.

Qualify each adapter: shared console sizing, the same resume transcript/worktree,
and ambiguous provider-assigned session IDs are real conflicts. Existing exact
process-tree correlation may resolve them; elapsed-time guesses do not.
Serialize only the unresolved conflict domain, queue its items explicitly, and
let independent domains proceed. A Q row alone does not prove process correlation.
End concurrency has a bounded executor (initial proposal: 8 per host); excess
items queue rather than fail a cap. Performance acceptance covers a second
independent item starting while the first registration or stop remains blocked.

Immediately before each process start or `/exit`, recheck the account epoch,
existing owner kill switch, exact execution/reservation and technical safety.
Stop must preserve active background work, pending questions/unsent input and
dirty/unpublished/unmerged work. Unknown protection evidence is not permission.
These are deny-only safety checks, not role/grant/pin/`IsFleetWorker` restrictions.
A resumed UUID with another activation gets `changed`, never stops the new process.
Only exact owning-host exit proof yields `ended`/`already-ended`; roster absence
cannot. A switch flip prevents unstarted items, without relabeling earlier effects.

## Truthful outcomes and recovery

| Per-item state | Meaning and caller action |
|---|---|
| `queued` | Durable intent, not dispatched; fixed reason `host-updating`, backpressure or unresolved technical conflict. Preserve IDs. |
| `starting` / `stopping` | Effect admitted/in flight; no replacement or new ID. |
| `started` | Exact session/activation registered; readiness is a separate observed fact. |
| `ended` / `already-ended` | Owning host proved that exact activation exited. |
| `refused` | Proven no effect for this item, with fixed cause such as account, kill-switch, invalid input or changed target. |
| `failed` | Proven failure before process creation/stop effect, not a missing acknowledgment. |
| `unconfirmed` | Exact process creation or `/exit` dispatch proved; registration or process exit not yet proved. |
| `unproved` | Missing/corrupt evidence or interrupted effect; never means nothing happened. |

Pending and uncertain rows can refine on later committed evidence; they are not
terminal success/failure. `pending` counts queued/in-flight items; `uncertain`
flags `unconfirmed`/`unproved`. Known refusals/failures are terminal for this
submission. Any corrected new submission requires proved no effect; the engine
never automatically substitutes a new ID.
An offline/updating target is pending with original timestamps, not a refusal.
Distinguish proven `not-found` from `lookup-unavailable`; missing/expired Q rows
prove neither that a process ended nor that a launch never ran.

Commit in order: sealed technical intent/binding; a durable per-item dispatch-intent
marker before invoking the starter/stopper; exact effect proof; outcome revision
before acknowledgment. Commit the marker with the same CAS that admits execution.
Only a queued item proved to have no marker may resume dispatch after restart.
An execution-correlated, durably committed adapter result proving no effect yields
terminal `failed`/`refused`, even after the marker; an exception alone is not proof.
A marker with neither exact effect proof nor that negative proof is `unproved`.
Reconcile evidence, never redispatch because a reply/process row is missing.
Same-ID resend reaches this same state machine.

| Existing evidence | v2 interpretation |
|---|---|
| Launch `Failed/restarted` | `unproved`, reason `restarted`; not retryable `failed`. |
| v1 end result `unproved` (including receipt `unconfirmed`) | Keep `unproved`; never infer exact dispatch or exit from the old label. |
| Exact process-created or stop-sent proof, no registration/exit proof | `unconfirmed`; never `started`/`ended` merely from sending. |

Cancellation CASes a proved unmarked queued item to `refused`, reason `cancelled`,
and releases its reservation atomically against dispatch admission. An unreachable
executor with unknown marker state cannot be cancelled by guessing from stale Q.
Resolution accepts exact owned process/exit or no-dispatch evidence through the
same engine and publishes the resulting revision. No-dispatch means an owning
executor's atomic proof of an unmarked item, or its committed correlated no-effect
result; absence of a process, row or reply never qualifies. Operator assertion cannot
turn `unproved` into no effect or authorize a replacement. Permanently lost ambiguous
execution remains explicitly unresolved, not a forever-held global execution lock.
Do not prune unsettled items to meet a retention bound. Keep settled results and
used-ID horizons at least the existing request-store guarantees. For v2 keep compact
spent-ID tombstones for the account lifetime; future GC needs a non-reusable epoch
protocol first. UUIDs alone cannot distinguish expired commands from new ones.
Projection expiry is independent of dedupe retention. Lost cursor/history
requires explicit resync/uncertainty, never a new command.

If technical binding persistence fails before dispatch, report unavailable with
no effect. If a result commit fails after an effect, report `unproved`, preserve
the intent and reconcile; never return a misleading whole-batch refusal.
Optional policy audit/telemetry failure does not block Phase 1 actions.
Migrate the current end audit binding into the technical request store atomically,
including old replay identities; do not discard it when disabling policy audit.

### Required host-update/restart scenario

An updating/restarting host cannot accept new work immediately. The native
sender retains message payloads and launch intents in durable custody, reports
fixed pending cause `host-updating` without regressing admitted item states, and
reconnects through transport/roster events. No caller polling, HA fallback,
new request ID or guessed refusal.
After reattach, resend the same message ID/binding or launch child ID/binding;
receiver inbox dedupe/execution fencing and launch dedupe settle the originals.
Read acknowledgments from their committed operation/receipt facts.

Target healthy-update interruption: at most **10 seconds** to reattach and resume
dispatch, then the adapter's separately reported startup/registration budget.
Pending should become visible within **2 seconds** of detected disconnection.
These are proposed measurable bounds, not a promise during unbounded outage;
past 10 seconds keep pending/overdue with cause and custody, never drop or relaunch.
Unchanged `acceptedAt`/effect deadlines cannot be renewed by retry.
Use today's hooks and the existing inbox/single-effect path; no vendor hooks,
second injector, synthetic Enter or automatic answer/trust action.

Distinguish acknowledgment loss from the process-creation crash window. With
durable effect evidence, recovery returns one delivery/one launch under the
original IDs. If a crash loses exact process proof after possible creation,
exactly-once completion cannot be promised: retain `unproved`, reconcile, and
never create a speculative second process. That case must not pass acceptance
by suppressing the second launch while falsely claiming the first was confirmed.
Messaging implementation stays with [sender custody][sender] and the existing
[delivery design][delivery]; this note specifies integration tests, not a rival path.

## Consumers, Phase 2 and migration

Windows app and PWA provide multi-select end and a launch-rows/copies editor.
Each user gesture submits ONE manifest, renders all row transitions and retains
the batch UUID across reconnect. Person confirmations bind exact selected
activations/revisions; changed rows require a new confirmation, not blanket reuse.
Agent end needs no person-only permission in Phase 1, but cannot bypass actual
work-preservation/trust checks or answer a prompt.

Chief queue/reaper make one native batch submission per tick for newly eligible
items. Pending items remain attached to their existing subscription/request;
another tick never creates replacement IDs. Launch outcomes exist before sessions.
Repo policy consumes roster completion/protection facts, not transcript/file scans.
Move callers into the native blueprint/Quality home; delete `launch-remote.ps1`
and `end-one.ps1` usage only after parity. No new script wrappers, mutexes,
30-second spacing, registration sleeps or silent single-launch/HA fallback.

Phase 2 may add person-issued, bounded, revocable grants, per-item counter
reservations and policy audit behind [the phase switch][switch]. A grant can
limit call/window size; these are not Phase 1 defaults or transport limits.
Capture policy generation/decision separately from immutable request identity.
Recheck revocation at each not-yet-executed item's fence without a global lock;
never charge an idempotent replay twice. Record batch intent, per-item decision
and outcome plus summary when enabled. Audit contains IDs/digests/fixed reasons,
not prompts, credentials, raw principal strings or private workspace paths.
No grant provisioning, flag flip, new permission or live rollout is authorized here.

Implementation order, with no build admission supplied by this document:

| Cut and canonical issue | Deliverable/dependencies |
|---|---|
| [S0 measurement][s0] | Read-only existing timings plus bounded fakes: isolate start-turn, registration, stop and conflict-domain costs. No live stress run. |
| [S2 launch][s2] | Versioned manifest/IDs/vectors, durable admission/replay, Q producer/watch, parallel executor, app/CLI boundary and reconnect. Coordinate [roster][roster] and [gate removal][switch]; no second store/API for facts. |
| [S3 end][s3] | Preserve old replay bindings, concurrent exact-activation end, filter snapshots, remote fan-out/watch; depends on shared manifest/Q seam. |
| [S4 app][s4] | Windows/PWA ONE-call consumers after S2/S3; same IDs, person provenance and truthful row outcomes. |
| [S5 tools][s5] | Native queue/reaper once per tick, then retire script callers/HA paths after proven parity. |

Each implementation cut includes focused fake tests and measures its full diff
against the current pipeline cap. Engineering sizes/assigns actual cuts; the
earlier draft's 18 estimates are not binding admission or a request to split.
No new broker/actor runtime is required: reuse .NET host/relay, authenticated
transport, request stores and the common roster operation model. Storage schema
and deployment follow the roster owner's durable-service work, not a new VM home.

## Acceptance before build slices can close

Fakes only: fake time, roster, transport, starter/stopper, journals and inbox.
No live hosts, settings changes, test-agent launches, load/soak/stress or traces.
Any separately commissioned timing qualification runs only on disposable Azure VMs.
This docs slice adds no executable behavior and claims none of these tests ran.

1. Twenty items across four hosts and twenty independent items on one host enter
   concurrently; block first registration/stop and prove independent progress.
   Record elapsed fake time and adapter-specific exact-correlation evidence.
2. One submission/event stream, zero HA/provider/file/placement side reads from
   consumers. Publish Q before session registration; gap/reconnect replays cursors
   without missing/duplicating transitions or mixing account/revision snapshots.
3. Different chunking gives identical child IDs. Cover frame overhead, oversized
   single item, duplicate/unknown fields, changed binding and partial admission;
   no missing rows or effect before the complete manifest seal.
4. Concurrent reservations cannot overbook real capacity; excess work queues.
   Filter membership freezes; incomplete coverage is not empty success.
   A resumed activation, busy session, pending input, background process or
   dirty/unpublished/unmerged work cannot be stopped through stale evidence.
5. Same-ID replay before/after acknowledgment loss gives one starter/stopper call.
   Exercise crash before admission, queued intent, possible effect before result
   commit, committed effect before lost reply, corrupt store and used-ID expiry.
   Only proved unmarked intent resumes; ambiguous creation stays `unproved`.
   Committed adapter no-effect proof after admission settles `failed`/`refused`.
   Same-account successor/app-to-CLI replay preserves child IDs and provenance;
   changed bindings conflict, foreign-account recovery fails, no effects duplicate.
6. REQUIRED restart matrix: drop mid-send before admission or after durable inbox
   effect proof; resend the same ID after reattach and prove one inbox delivery.
   For launch, restart before dispatch-intent (one creation after reattach), after
   dispatch-intent with exact durable process proof (adopt it, no new creation),
   and after dispatch-intent without proof (`unproved`, no redispatch or false
   confirmation). Hide registration/receipts and advance fake time in each case.
   Assert pending cause `host-updating` without regressing admitted states, durable
   custody, unchanged IDs/deadlines and eventual truthful receipt/Q evidence where
   provable. Repeat with source restart; beyond 10 seconds retain overdue pending.
   Race cancel against dispatch: exactly one wins; stale/unknown evidence cannot
   cancel or resolve uncertain effects. No loss, replacement or false refusal.
7. Phase 1 succeeds without grant/pin/role service/caps/policy audit; foreign
   account and existing owner kill switch still prevent new effects. Failure of
   technical dedupe storage is explicit, never a policy-audit dependency.
   Phase 2 fakes cover per-item revocation/caps, partial exhaustion and replay.
8. App, PWA, CLI and queue/reaper entry-point fakes each submit once, preserve
   person/agent provenance and pending IDs, and render every partial outcome.
   Unsupported options/old peers fail explicitly before claiming batch parity.

[s1]: https://github.com/danswett/agent-bridge/issues/6376
[implementation]: https://github.com/danswett/agent-bridge/issues/6408
[epic]: https://github.com/danswett/agent-bridge/issues/6374
[s0]: https://github.com/danswett/agent-bridge/issues/6375
[s2]: https://github.com/danswett/agent-bridge/issues/6377
[s3]: https://github.com/danswett/agent-bridge/issues/6378
[s4]: https://github.com/danswett/agent-bridge/issues/6379
[s5]: https://github.com/danswett/agent-bridge/issues/6380
[phase]: https://github.com/danswett/agent-bridge/issues/6381
[switch]: https://github.com/danswett/agent-bridge/issues/6382
[roster]: https://github.com/danswett/agent-bridge/issues/6308
[sender]: https://github.com/danswett/agent-bridge/issues/6399
[baseline]: https://github.com/danswett/agent-bridge/commit/e7015c60e1ef8e772d9dd567403c5de733a19159
[launch-cli]: ../../src/AgentBridge.Host/FleetLaunchCommands.cs
[launcher]: ../../src/AgentBridge.Host.Delivery/Launch/LaunchService.cs
[requests]: ../../src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs
[end-batch]: ../../src/AgentBridge.Host/FleetEndBatch.cs
[channel]: ../../src/AgentBridge.Transport/SecureChannel.cs
[boundary]: roster-consumer-boundary.md
[q-index]: roster-launch-request-index.md
[delivery]: doorbell-mailbox-delivery.md
