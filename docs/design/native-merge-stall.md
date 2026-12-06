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
This additive native F-chain slice does not gather GitHub evidence, run a watcher, route
messages, post receipts, arm or merge. Those integrations remain separate; `MergeStallAlarmTests`
exercise fake clocks/stores and local disk only.
