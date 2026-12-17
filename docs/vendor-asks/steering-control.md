# Optional vendor improvements for steering control

Bridge works with today's best-effort integrations; none of these asks is a
dependency or blocker. They would tighten guarantees around stopping the intended
work and delivering complete messages. We do not assume vendors will add them.
API shapes below are proposals, not existing methods or supported strict guarantees.

For cancellation, `target` means `{runtimeEpoch, expectedTurnId, expectedOwnerRevision}`:
the runtime incarnation, intended turn and revision of who owns that work.
Please expose those values and compare them atomically where cancellation takes effect,
including against concurrent native-client starts. Return a durable result keyed by
`operationId`: `cancelled`, `alreadyCompleted` or `stale`; never cancel a successor.

## GitHub Copilot CLI / SDK

**Optional improvement:** add expected-turn fencing to `session.abort()`.
Today it sends only `sessionId`, and its promise acknowledges the request rather
than proving that a particular turn stopped.
**Benefit:** a delayed Bridge stop could be rejected after the intended turn ends,
rather than risking the person's newer work; this strengthens best-effort targeting.
**Minimal shape:** `session.abort({target, operationId}) -> cancellationResult`,
using the atomic comparison and correlated result above.
**Current-behavior source:** [SDK `session.ts:3478-3502`, pinned revision](https://github.com/microsoft/copilot-sdk/blob/67f6efd7da86747f2abbe2c2f5f816a40b19d02c/nodejs/src/session.ts#L3478-L3502).

## Anthropic Claude Code

**Optional improvements:** expected-turn fencing for `interrupt()` and `stop_task()`,
plus whole-message delivery at a hook safe point above 10,000 characters.
Today `interrupt()` takes no target; `stop_task(task_id)` names a background task,
not an expected turn. Oversized hook context becomes a file path plus a preview;
Claude is not instructed to read the file. This is not whole-body consumption.
**Benefit:** strengthen best-effort stop targeting and let Bridge deliver a complete
message without relying on the model choosing to open a spilled file.
**Minimal shapes:** `interrupt({target, operationId})` and
`stop_task({taskId, target, operationId}) -> cancellationResult`.
Add `inject_context({messageId, body})` for the same running session: include the
whole body at a declared safe point before the next model request, then acknowledge
`applied(messageId)`. Report `held` while waiting or `tooLarge` at a documented
limit; neither acceptance nor a file preview means applied.
**Current-behavior sources:** [SDK client signatures and task-stop semantics](https://code.claude.com/docs/en/agent-sdk/python#claudesdkclient);
[hook output cap and spill behavior](https://code.claude.com/docs/en/hooks#json-output).

## OpenAI Codex CLI

**Optional improvements:** effect-time expected-turn interrupt and an atomic
next-turn-only mode for `turn/start`.
Today `turn/interrupt` validates `turnId`, releases its state lock, then awaits
bookkeeping before submitting untargeted `Op::Interrupt`; core selects the active
task. This is a source-visible gap, not a reproduced mis-cancellation.
`turn/steer` instead compares the expected turn under the active-turn lock.
`turn/start` calls `start_or_steer_turn`: observing idle first cannot reserve it.
**Benefit:** strengthen best-effort targeting so a delayed stop cannot affect a
successor, and queued mail cannot become steering of the person's concurrent turn.
**Minimal shapes:** `turn/interrupt({threadId, target, operationId}) -> cancellationResult`,
carrying the target through core dispatch to the atomic effect-time comparison;
`turn/start({threadId, input, mode:"startIfIdle", operationId}) -> started | busy`.
The latter must atomically start only if idle, otherwise leave input unconsumed.
Bridge retains queued mail on `busy`; this mode must never fall back to steering.
**Current-behavior sources:** [interrupt precheck and dispatch](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L1693-L1781),
[core interrupt effect](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/core/src/session/handlers.rs#L163-L165),
[atomic steer check](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/core/src/session/turn_input.rs#L1089-L1136),
[start-or-steer call](https://github.com/openai/codex/blob/4e8df8d58161997ccf46374e5537efa0ec9a0e7d/codex-rs/app-server/src/request_processors/turn_processor.rs#L805-L825).
