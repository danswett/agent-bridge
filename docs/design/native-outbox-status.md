# Outbox status and drain on the native path (#5414)

Answers [issue 5414](https://github.com/danswett/agent-bridge/issues/5414), part of
[epic 728](https://github.com/danswett/agent-bridge/issues/728): the retired fleet scripts
`FleetOutbox.ps1`, `drain-outbox.ps1` and `Get-OutboxStatus.ps1` let a person or agent see and drain
messages waiting to send. This note maps each one to the native host and explains why no new
outbox status verb or drain verb is added. Inspected main
[b7585626](https://github.com/danswett/agent-bridge/commit/b75856264) on December 7, 2026, 02:30 PT.

## Answer

- The native `send` has **no sender-side outbox**, so a sender has nothing to read or drain.
- Messages that wait do so in the **receiving host's lane** (the mailbox, once activated, is the
  other receiver-side store). The host drains them itself, and native reads for them already exist
  (table below).
- A sender-driven drain would be a resend, which the native contract forbids. A forced drain at the
  receiver would skip the fences that keep a person's draft safe. Neither is added.

## What the retired scripts did

With `FLEET_SENDER_OUTBOX=on`, `reply-session.ps1` saved each Home Assistant (HA) send to
`%LOCALAPPDATA%\slipgates-fleet\outbox\<rid>.json` (`FleetOutbox.ps1`) before sending it, removed
it once the host confirmed or refused it, and left it there with exit 3 when it could not send yet.
`drain-outbox.ps1` replayed each saved item through `reply-session.ps1 -Transport HA`.
`Get-OutboxStatus.ps1` was a read-only count (`EMPTY`, `QUEUED`, `ABSENT`,
`UNREADABLE`) used as gate 7 of the HA send removal: anything still queued would be stranded
once HA sending was gone. All three are in
[slipgates-fleet `tools/`](https://github.com/danswett/slipgates-fleet/tree/main/tools) and serve
only the HA route.

## Why the native path has none

[`agent-bridge-host send`](../protocol/agent-lite.md#product-send-command) calls `agent.send` at
most once and prints one JSON line. The `--session-id` form first resolves the target with
`fleet.find`, which may retry that lookup once; the explicit-machine form does no lookup. There is
no HA path, fallback, send retry or automatic replay on any outcome, and nothing is kept to send
later. Exit 3, the script outbox's
code, is reserved and never produced. A receiver's `queued` or `pending` exits 6: the **receiving
host** accepted the message and holds it; the sending machine holds nothing.

- `queued`: the receiver flushed a protected payload and its journal record first. After a
  restart, never-handed-off items recover in journal order once the account, process and
  launch/grant checks pass again.
- `pending`: memory only, because the target had no verified process binding. A receiver restart
  drops it by design; no verb on either machine could recover it without inventing durability.

Nothing on the native path writes the script outbox folder, so a native read of that folder would
only ever report what the retired HA route left behind.

## Native reads that replace "outbox status"

| Question | Native read | Who |
|---|---|---|
| What did my sends become, as acknowledged? | [`sends list`](../host-config.md#the-agent-audit-log): per-outcome counts and request metadata from the `agent.send` audit records; never text | The sending machine |
| Is a session's lane holding messages, and why? | `queueDeferral` on session list, get and subscriptions: reason, since, oldest pending time and age, pending count, and a lane error such as `composer-unverified` (fleet entries can carry it as `lane-parked`; [message delivery](../message-delivery.md)) | Any reader of the session |
| Which messages are pending, and what do they say? | `session.get` with `include: "queue"`: pages of sender, age, priority, size and preview; `queueRequest` for one full text ([read contract](../protocol/v1-sessions.md#sessionget)). The Windows app shows only the pending count | A person only; agents are refused |
| What is in a session's mailbox? | `inbox read` for the session's own agent; [`inbox show`](doorbell-mailbox-delivery.md#6-person-only-inbox-commands) for a person. Both are refused or unavailable until the mailbox is activated ([issue 5865](https://github.com/danswett/agent-bridge/issues/5865)) | As named |
| Did my `unconfirmed` send arrive? | The receiver's journal and probe have landed; the sender lookup is not built ([receipt lookup](../protocol/agent-lite.md#receipt-lookup-for-an-unconfirmed-send-slices-1-to-3)) | Separate work |

## Why there is no drain verb

1. **The lane drains itself.** The host hands off at each safe point: a positively idle session
   (never Copilot's background-only wait, #6307) with a positively empty input box, in one fenced,
   journaled batch. There is no backlog that waits for an operator.
2. **A parked lane is never pushed through.** A lane parked `composer-unverified` or
   `foreign-draft` may hold text that is not the host's in the input box. The host recovers on its
   own only when it can prove the box holds exactly its own typed words (one fenced Enter, claimed
   once), and releases the lane once a positively empty box is read. Otherwise the fix is "clear the
   input box at the machine". A verb that pushed the queue through would type over, or submit, text
   that is not the host's.
3. **Resending is forbidden.** `queued`, `pending` and `unconfirmed` never permit a resend or an HA
   fallback, and a same-ID reoffer only queries existing state. A sender-side drain is exactly that
   resend.
4. **The mailbox has person verbs.** `inbox ring` types a doorbell now under all normal fences;
   `inbox spill` and `inbox purge` handle what a session will not read. All are person-only and are
   refused until the mailbox is activated.
5. **Queue actions are a separate decision.** The pending-queue read offers no actions. Discarding
   or reordering a lane item would be a new person-only, sensitive capability that needs its own
   owner-scoped issue; nothing here asks for it.

## What would change this answer

The relay store-and-forward plan names a durable **sender** outbox
([slice S4](relay-store-and-forward-slices.md), not built). If it lands, the sender will hold
messages again, and that slice owns their status read. Until then the reads above are complete.
