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

## L6b dependency note

[L6b](https://github.com/danswett/agent-bridge/issues/1388), part of
[agent messaging](https://github.com/danswett/agent-bridge/issues/728), must not
commission a second design for the account-wide push already described in
[Turn it off](../protocol/agent-lite.md#turn-it-off) and this acknowledgement
contract. Main already has `LiteKill.PushAsync` and `HandleKill`: authenticated
present same-account hosts learn a higher epoch, turn messaging off, and cannot
remotely turn it back on. Failed confirmations remain retryable.

The older L6b issue instead proposes notices for a per-machine switch, pinned
peers only, and peer resumption when that switch turns on. That is not the same
contract. The current lite protocol uses relay presence, not legacy peer pins,
for messaging and kills; after HA retirement, an off result must not trigger an
HA fallback. Reconcile L6b's scope with those decisions before commissioning
implementation. Neither this note nor source presence proves the retirement
cut-over, deployment, or completion of L6b's acceptance criteria.

Keep the pending epoch work separate:
[5325](https://github.com/danswett/agent-bridge/pull/5325) changes the lite
sender, receiver, kill tests and protocol; [5406](https://github.com/danswett/agent-bridge/pull/5406)
changes kill/settings fences and delivery. The closed
[remote-end sender PR](https://github.com/danswett/agent-bridge/pull/4080)
is not kill-push completion evidence. Any later L6b slice must reconcile these
shared paths and the retirement dependency, not replace their work.
