# Blocking watcher input health

Part of [blocking watcher guard][issue] and [daily-use reliability][epic].
**Status: proposed, Dec 5, 2026 PT; documentation only.** The issue explicitly
leaves host-side detection and safe shell interruption needing a decision.
This note proposes that remaining contract, not a new supervisor, implementation,
approved threshold, interruption permission or runtime activation.

## Existing prevention and the remaining gap

Source snapshot: [main 6e62fc9c][snapshot].

| Existing seam | What it does, and what it does not prove |
| --- | --- |
| [Native wake-watch][wake] | Without `--async`, caps polling at one minute, including startup retries, sleeps and GitHub reads. `--async` permits the longer wait; it does not itself detach the command or prove the caller used an asynchronous tool. This covers the default named watcher, not every blocking shell. |
| [SessionWatch][watch-source] | Evaluates prompt and idle episodes. A background-shell count does not distinguish a responsive async watcher from a blocked main tool call. |
| [Shared health reducer][health] | Validates identity/currentness and six supervisor states; running background work is Working. It has no watcher/input-consumption fact producer. |
| [Stale policy][stale] | Pure planning from verified reducer facts. It neither observes a blocked shell nor runs a probe, publishes a roster reason or interrupts anything. |
| [Deaf-session recovery][deaf] | Refuses recovery while a tool, background work or question is running. Ending and resuming an idle deaf session is not safe shell interruption. |

The [issue's earlier engineering slice][earlier] already specifies the script's
one-minute default and async flag. Do not repeat that slice or change its owner.
The remaining symptom is an attributable input left unconsumed while a blocking
shell owns the main call. A queued message alone is not evidence of this:
it may still await a safe intake point, or have an uncertain handoff.

Use the [session supervisor][supervisor] for placement, evidence identity,
episodes, bounded work and action authority. Use the [roster contract][roster]
for projection/currentness and [busy-session delivery][busy] for queue, handoff
and consumption boundaries. Those contracts are not replaced by this note.

## Options requiring a decision

| Option | Benefit | Limitation and prerequisite |
| --- | --- | --- |
| A. Prove async execution before allowing a long watcher | Prevents this known call pattern at its source. | Requires a trustworthy caller/provider execution-mode signal; an `--async` argument or command-name match is not proof. Does not cover arbitrary long tools. |
| B. Observe blocked input and publish a reason, without effects | Makes the remaining failure visible while preserving ongoing work. | Needs correlated input-consumption and main-call evidence; thresholds and legacy/unsupported behavior must be agreed. |
| C. Offer person-confirmed cancellation of one shell operation | Could recover without ending the session. | Needs a provider-qualified operation-specific cancel adapter and same-incarnation fencing. No such safe adapter is established here. |

**Recommended sequence, not an approved behavior change:** B first, then A where
the provider supplies positive async proof. Consider C separately only after its
adapter and consent contract are decided. Never infer cancellation from the
existing End button or replace it with blind Ctrl+C, Escape or process killing.
Unknown adapter support must visibly refuse, not fall back to End.

## Proposed observation-only rule

Proposed named reason: `blockingWatcherInputUnconsumed`. It is a diagnostic,
not a new lifecycle state, an error-clear operation or destructive authority.
Keep the existing Working/background classification and state-age semantics.
Do not force Unresponsive into the shared reducer while it has conflicting
positive running-work evidence.

The owning host may propose that reason only when all these facts are current,
complete and bound to the same profile, host/source run, full session/activation,
process PID/start time, main turn, tool invocation and input episode:

- A provider proves this is a **blocking main shell call**, not an async shell,
  delegate, build or generic long-running tool. Watcher classification comes from
  structured, admitted operation metadata, not substring matching a command.
- One input was verifiably handed to that exact main session after the call
  began, with a request/provider receipt and consumption boundary. Mere queue
  acceptance, an unread draft, identical later text or an uncertain send is
  insufficient. Do not inject a diagnostic prompt to manufacture this evidence.
- The provider proves that input remains unconsumed and the main call has not
  yielded. This is the only main activity preventing intake; background agents
  or unrelated work must not be blamed by a shell-count heuristic.
- No protected question, approval, trust/permission prompt or person-owned
  composer explains the wait. Missing, stale, contradictory or unsupported
  evidence yields unknown, not a watcher accusation or a healthy result.
- The same continuously verified input/call episode has crossed the configured
  bound. A heartbeat, repeated poll or unchanged old response cannot reset it.

**Timing remains OPEN:** propose a five-minute verified blocked-input threshold,
with an evaluation/publication budget that reports within the issue's ten-minute
target. Define the starting event as verified handoff, not send preparation or
queue acceptance. The ten-minute reporting promise can apply only when the host
and evidence producers are available; source gaps/offline hosts instead surface
unknown/stale supervision. Timer cadence, missed-pass behavior and end-to-end
visibility must be qualified before claiming that target.

Clear the diagnostic only on positive, same-episode consumption or verified
main-call completion/yield. A different input, call or activation starts a new
episode; an old completion cannot clear it. Evidence expiry preserves the last
diagnostic as stale, not current. Host/source restart and clock rollback require
re-established continuity; never fabricate a fresh duration.

## Placement, persistence and visibility

Run observation in the owning host's existing shared supervisor boundary, never
inside a blocking agent shell or another coordinator/GitHub poller. One session's
provider read must not block other sessions' evaluation; cap per-pass work and
provider deadlines. This does not start a second timer or the current pure policy.

The host keeps bounded episode metadata in the supervisor's proposed private
journal, using its integrity/currentness rules. Persist opaque invocation/input
references, original episode time, diagnostic and observation revision only:
no prompt body, raw command, transcript, path, token or copied composer hash.
No new store format or integrity implementation is claimed. Corrupt/missing
continuity is unknown and cannot restart a verified ten-minute promise.

Publish the reason, episode/evidence age and current/stale/unknown qualification
through a separately versioned roster health projection. Do not overload
`state`, `error.code`, `since` or `secondsInState`; existing clients and reducers
must keep their meanings. Unknown fields on legacy producers remain unknown.
An app exception may display "Input not consumed while a blocking watcher runs",
not "safe to end" or "safe to interrupt".

When a host leaves, other hosts continue observing their own sessions. Its
projection becomes offline/stale; peers neither take over its shell nor release
its occupied capacity. The existing off-host supervision gap remains visible;
this host-local detector cannot diagnose a wedged or disconnected host by itself.

After visibility is qualified, a separate slice may send one deduplicated
exception to the authenticated, currently verified lead under existing delivery
authority and supervisor budgets. Missing ownership or refused/uncertain
delivery stays a visible blocker; no guessed recipient, borrowed credential,
HA fallback, owner paging or automatic successor launch.

## Numbered slices and fake-first acceptance

Each future implementation slice includes its tests and related contract edits,
targets at most 400 WHOLE lines, and must split rather than exceed its admitted
cap. These are proposals, not new work/launch grants.

1. **Verified facts and pure diagnostic.** Bind provider-supported blocking-call
   and input-consumption observations to the existing health identity; decide
   the threshold and unavailable-reason vocabulary first. Fake time/provider
   RED then GREEN: a blocked watcher crosses the bound exactly once, an async
   watcher stays clear, a long build/delegate stays clear, queued-only and
   uncertain inputs stay unknown, protected prompts suppress classification,
   and stale/gapped/mismatched facts cannot accuse or clear another episode.
   No observer timer, send or cancellation effect.
2. **Shared supervisor integration and roster visibility.** Reuse the common
   scheduler and integrity/currentness journal once available. Version the
   optional projection with the roster owner. Fake RED then GREEN: within-budget
   publication, fair evaluation despite one stalled provider, bounded episodes,
   restart/rollback uncertainty, source/activation replacement and legacy
   projection compatibility. Prove the proposed ten-minute observable bound
   without sleeps, a real shell, live host or network.
3. **Exception delivery.** Reuse the authorized supervisor notifier after
   authentic lead resolution exists. Fake RED then GREEN: one notice per
   episode, bounded repeats, no send on unknown ownership or kill/refusal,
   uncertain sends never replay, and consumption/completion clears only the
   matching diagnostic. No owner pager, End or replacement launch.
4. **Operation-specific person interruption, separately decided.** Before
   implementation, specify supported providers, exact cancellation target,
   consent, protected-work handling and uncertain-outcome reconciliation.
   Fake RED then GREEN: cancel only the bound operation, never the session or
   terminal; changed identity, unsupported adapter, protected input, revocation
   or uncertain prior cancellation refuses without fallback or retry.

## Ownership and completion

This is the remaining watcher-specific proposal, not another generic supervisor
or roster design. Keep implementation out of [Session watch S4b][s4b]'s evaluator
and digest files, [stale planning][stale-pr]'s policy/tests/supervisor doc and
[reaper dry-run composition][compose]'s held integration.
Their open PRs are overlap evidence, not proof of runtime activation.

The issue remains open: no new input-health producer, roster reason, notice,
safe interruption, async-call enforcement or simulated-shell test ships here.
Decision owners must settle the proposed observation evidence/threshold,
projection admission and interruption contract before the corresponding slice.

[issue]: https://github.com/danswett/agent-bridge/issues/1109
[epic]: https://github.com/danswett/agent-bridge/issues/750
[snapshot]: https://github.com/danswett/agent-bridge/commit/6e62fc9cb3d8c5b315e202dc2666f640e5456b48
[earlier]: https://github.com/danswett/agent-bridge/issues/1109#issuecomment-6811971126
[wake]: ../../tools/AgentBridge.Quality/WakeWatchCommand.cs
[watch-source]: ../../src/AgentBridge.Host.Core/Watch/SessionWatch.cs
[health]: ../../src/AgentBridge.Host/Supervision/SessionHealthState.cs
[stale]: ../../src/AgentBridge.Host/Supervision/StaleSessionPolicy.cs
[deaf]: ../../src/AgentBridge.Host.Delivery/DeafSessionWatch.cs
[supervisor]: session-supervisor.md
[roster]: roster-contract.md
[busy]: busy-session-delivery.md
[s4b]: https://github.com/danswett/agent-bridge/pull/4355
[stale-pr]: https://github.com/danswett/agent-bridge/pull/4909
[compose]: https://github.com/danswett/agent-bridge/pull/5128
