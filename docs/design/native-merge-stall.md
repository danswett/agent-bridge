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

## Blocker detail snapshot

Both commands accept an optional `PullRequests` array containing the caller's complete
current open, non-draft PR set for `Repository`. Each entry requires every field:

```json
{
  "Number": 42,
  "Head": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "UnresolvedThreads": 0,
  "MissingFamilies": [],
  "CiRed": false,
  "Conflicts": false,
  "Held": false,
  "MergeReady": true,
  "Armed": false
}
```

Alarm text counts **PRs** in each overlapping blocker class: threads, missing receipt
family, CI red, conflicts and hold. Multiple threads or missing families on one PR count
once per class. It also names only `MergeReady && !Armed` PRs as `number@full-head`,
ordered numerically, or `none`. Offline JSON adds the same text as `Details`.
Per-PR `MergeReady` is supplied eligibility across **all** gates, not inferred from
these five classes; it may be false for other reasons. Top-level `MergeReady` must
equal whether any entry is ready, including already-armed ready work.

Nonpositive/duplicate numbers, invalid heads, negative thread counts, null/blank family
entries, missing required fields, duplicate JSON properties and contradictory readiness
are HOLD before any state claim/send. Unknown fields inside PR entries are refused;
top-level collector metadata remains tolerated for legacy compatibility. Omitted/null
`PullRequests` preserves legacy boolean-only behavior but explicitly reports details
unavailable, never fabricated zero counts. An empty array is known-empty, not unavailable.
The caller supplies current same-head evidence and evaluates required receipt families;
this formatter authenticates neither provenance nor completeness. No GitHub collector,
scheduler/watcher caller cutover, role discovery or new merge authority is introduced.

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

All messages are constructed and checked against the host send limit of 4,096 UTF-16
characters **before** claiming the warning. A fitting alarm remains one unchanged message.
Oversized alarms become numbered parts; every part repeats the repository, alarm and
not-merge-authority warning. The first carries blocker counts, and the complete ordered
`number@full-head` list spans all parts without splitting identities or truncating entries.
All parts are required: a partial batch is not complete evidence. If fixed context or one
entry cannot fit, HOLD precedes any claim or send. Each holder receives the same parts,
Quality first, with per-role `Part`, `Parts` and `Outcome` in the output.

The host allows six attempts per caller/session pair per minute. A batch needing more
than six parts per holder is a **capacity HOLD/2 before any state claim or send**,
not delivered or queued evidence; identities are never truncated to fit. This does not
reserve remaining host budget: earlier/concurrent sends may still cause refusal.
No state is updated during capacity HOLD, even when no warning would be due.
No pacing, limiter bypass or retry of possibly delivered parts is introduced.

Send exit 0 means delivered; exit 6 means queued, not delivered. A refused, uncertain or
failed send stops with HOLD/2 and preserves the claim, without retry, alternate routing
or rollback, even after earlier parts reached either holder; later parts/holders are not
attempted. A crash between claim and send, or a failed/queued delivery, can therefore
lose a warning inside that 60-minute window; this is at-most-once notification, not a
durable delivery outbox. The command can run on any caller node sharing the same explicit
state file; moving nodes requires preserving that file. No scheduler/caller cutover,
GitHub reads, owner paging, receipts, thread triage, arm or merge is added.
