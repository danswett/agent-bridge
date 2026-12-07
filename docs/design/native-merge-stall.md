# Durable native merge-stall alarm

`agent-bridge-quality merge-stall --snapshot snapshot.json --state alarms.json` evaluates
one complete local snapshot: `{"Repository":"owner/repo","MergeReady":true,"LastMergeAt":null}`.
Supply the latest actual merge timestamp when known; null preserves saved history. Unknown
history starts an observation clock, not a fabricated merge. Any ready PR plus 60 minutes
without a merge claims a warning, at most once per 60 minutes, across restarts/one-shot runs.
The versioned store preserves independent repository and future per-head window keys under
an exclusive lock and atomic replacement committed to disk (Windows write-through move; elsewhere
rename then parent-directory fsync, F_FULLFSYNC on macOS; every ancestor directory link is also
committed before a claim returns); corrupt, busy or unwritable state exits 2/HOLD.
`Warn:true` is persisted before output (at-most-once claim, not delivery confirmation).
This offline evaluator does not gather GitHub evidence, run a watcher, route messages,
post receipts, arm or merge; `MergeStallAlarmTests` exercise fake clocks/stores and local disk only.

## Explicit holder notification

`agent-bridge-quality merge-stall-notify --snapshot snapshot.json --state alarms.json
--quality-session UUID --chief-session UUID` uses the same snapshot, alarm and store,
then invokes generic `agent-bridge-host send --session-id UUID --text ...` for Quality
and Chief only when a warning was durably claimed. Run this instead of the offline evaluator
for a notifying pass: evaluating first against the same state would consume its warning.
Both distinct canonical session UUIDs
are required inputs supplied by the caller from the current roster/Chief holder mapping
on each invocation, never names, cached node IDs or an owner-page target. The host resolves
the exact session and enforces the existing messaging safeguards; repo-side code owns PR policy.
It does not authenticate role ownership or discover holders.

Send exit 0 means delivered; exit 6 means queued, not delivered. A refused, uncertain or
failed send stops with HOLD/2 and preserves the claim, without retry, alternate routing
or rollback. A crash between claim and send, or a failed/queued delivery, can therefore
lose a warning inside that 60-minute window; this is at-most-once notification, not a
durable delivery outbox. The command can run on any caller node sharing the same explicit
state file; moving nodes requires preserving that file. No scheduler/caller cutover,
GitHub reads, owner paging, receipts, thread triage, arm or merge is added.
