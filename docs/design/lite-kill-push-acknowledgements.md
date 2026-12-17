# Confirming a lite kill push

Part of [L6 fleet kill propagation](https://github.com/danswett/agent-bridge/issues/1354).
The [lite protocol](../protocol/agent-lite.md#turn-it-off) owns the kill contract.

The source host remembers a successful push only when the authenticated peer's
reply is successful, has a boolean `applied`, and reports a whole numeric `epoch`
at least as high as the pushed epoch. `applied: false` is sufficient only with
that epoch: the peer may already hold this kill or a newer one.

A refusal without an epoch is not confirmation. In particular, the receiver may
temporarily lack the sender in its presence view and return only
`{ "applied": false }`. Caching that reply would leave the peer on indefinitely,
even after its presence view recovers. Missing, malformed and stale epochs
therefore take the existing logged failure path and remain eligible for the next
push round. A confirmed peer is not told again at the same epoch.

This runs in each host's existing kill-push loop; no central worker is added.
The acknowledgement cache is memory-only and is lost when that source host
leaves. The kill epoch remains in that host's profile, and a restarted host
pushes it again. No peer can enable messaging, and no trust check changes.

`LiteKillPushAcknowledgementTests` exercises the public push path through an
in-process fake relay and two fake host devices, using temporary profile folders.
It proves retry after an unconfirmed reply and no repeated push after the peer
confirms the same or a newer epoch. It is not live fleet rollout evidence.
