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
With optional `--chief-session-id <current-holder-UUID>`, Quality gets the initial request
and a re-raise after 30 minutes; at 60 minutes the same blocked head escalates to the
current Chief instead, then no sooner than hourly. The Chief threshold is measured from
the durable first eligible observation, not the last Quality attempt, so a missed or late
30-minute run cannot postpone escalation. Each run rereads both holder arguments; they
must be distinct nonempty session UUIDs. No holder is stored in the alarm state.
A new head gets its own fresh observation clock; other PRs/heads retain their windows.
In escalation mode, an ineligible head without a window leaves the stored document unchanged
or absent. An observed loss of eligibility durably marks an existing window inactive;
the next eligible observation restarts its blocked-age clock while preserving the last
attempt timestamp, so a quick eligibility flap cannot release a recent attempt's dedupe.
Existing state without the optional `Inactive` field remains readable as active.
Clock rollback cannot repeat an attempt. Supply the Chief option consistently for this
mode; omitting it preserves the original Quality-only, 30-minute request behavior.
Exit 0 distinguishes delivered, suppressed and not-thread-only in JSON; 6 means queued,
not delivered; 1 means refused; 2 means HOLD. Failed/uncertain attempts consume the window:
there is no blind retry or fallback. Surface the HOLD to the invoking lead.

This one-shot command runs wherever repo automation invokes it. A missing state file initializes
a new store; the command cannot distinguish first use from lost state. The caller must preserve
the explicit state path across runs/nodes and HOLD invocation if known state is unavailable,
not substitute an empty path. It adds no watcher, activation, host PR/CI policy, thread mutations,
receipts or merge authority. Automated evidence collection, current-role-holder discovery
and caller/watcher cutover remain separate F-chain integration work. The caller must resolve
the current role holders before each run, never reuse cached routing IDs. Failed, queued or
crashed sends may lose an alert for its window: these are at-most-once attempts, not guaranteed
delivery. Tests use fake host sends, a fake clock and temporary state only.
