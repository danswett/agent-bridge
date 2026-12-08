# Relay send uncertainty: offline boundary coverage

Part of [issue 2818](https://github.com/danswett/agent-bridge/issues/2818).
This test-only slice checks existing behavior; it adds no transport or fallback.
The [messaging runbook](../protocol/agent-lite.md) owns the product contract.

`UnconfirmedSendBoundaryTests` connects the real `SendCommands`,
`LiteAgentSend`, `AgentLiteSender` and `LiteReceiver`, using temporary
credentials and audit files, an in-memory link and a recording delivery adapter.
After the receiver accepts the signed message, a timeout, channel loss or
messaging-mode cancellation must reach the CLI as `unconfirmed` (exit 2),
with the same request ID and reason. A lost local-pipe reply must instead
report conservative uncertainty and the explicit next step, `do not resend`.
Each lost-ack or lost-pipe case permits exactly one send and one delivery.

An absent peer and a link known offline before its request remain distinct
non-delivery outcomes (exit 1), with no delivery or extra `agent.send` call.
The tests also check the source host's terminal audit outcome.

This is an offline application-boundary test, not a real relay, named-pipe,
terminal-key or Home Assistant integration test. It does not qualify shared
duplicate memory or authorize any retry, HA fallback, host change or rollout.
