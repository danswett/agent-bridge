# Native thread-only blocker routing

`agent-bridge-quality thread-blocked --snapshot snapshot.json --state alarms.json
--quality-session-id <current-holder-UUID>` makes one repo-side Quality triage request.
The caller supplies the current Quality role holder's session UUID on every invocation;
names, node IDs and a builder/Engineering fallback are not accepted or cached. The existing
generic host `send --session-id` resolves the live route and enforces delivery safeguards.

The complete, case-sensitive JSON snapshot requires `Repository` (`owner/repo`),
`PullRequest` (positive integer), `Head` and `EvidenceHead` (full lowercase SHA),
`Open`, `Draft`, `Held`, `Mergeable`, `CiGreen`, `MergeRuleGreen`, `QualityGateGreen`,
`CleanReceipts` (booleans), `ReceiptHeads` (one full SHA per required CLEAN receipt),
`MissingFamilies`, `OtherBlockers` (string arrays), and `UnresolvedThreads` (nonnegative integer).
Only open, ready, unheld, mergeable, fully green, receipt-complete heads with unresolved
threads and no other blocker send. Every evidence/receipt head must match `Head`.
Missing, null, duplicate or unknown fields fail closed. These are supplied observations,
not authenticated GitHub proof: the caller must gather complete fresh facts and required
independent receipts under repo policy; Quality rechecks before acting.

The existing `FileAlarmStateStore` durably claims one attempt per repository/PR/head per
30 minutes before sending, preserving restart dedupe without retaining routing IDs.
Exit 0 distinguishes delivered, suppressed and not-thread-only in JSON; 6 means queued,
not delivered; 1 means refused; 2 means HOLD. Failed/uncertain attempts consume the window:
there is no blind retry or fallback. Surface the HOLD to the invoking lead.

This one-shot command runs wherever repo automation invokes it. A missing state file initializes
a new store; the command cannot distinguish first use from lost state. The caller must preserve
the explicit state path across runs/nodes and HOLD invocation if known state is unavailable,
not substitute an empty path. It adds no watcher, activation, host PR/CI policy, thread mutations,
receipts or merge authority. Chief escalation and automated evidence collection are separate
F-chain slices. Tests use fake host sends, a fake clock and temporary state only.
