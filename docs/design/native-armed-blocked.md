# Armed PRs blocked after merge-rule success

`agent-bridge-quality armed-blocked --snapshot snapshot.json --state alarms.json
--quality-session <current-holder-UUID>` performs one repo-side pass for
[5845](https://github.com/danswett/agent-bridge/issues/5845) under
[5837](https://github.com/danswett/agent-bridge/issues/5837), sharing the
[durable alarm store](native-merge-stall.md), not host PR policy.

The complete, caller-supplied snapshot has required fields:
`Repository` (`owner/repo`), `PullRequest` (positive integer), `Head` (40 lowercase hex),
`Armed` (boolean), `MergeStateStatus` (GitHub merge state), `MergeRuleHead` (40 lowercase hex),
`MergeRuleState` (`SUCCESS`, `FAILURE`, `PENDING`, `ERROR`, `UNKNOWN`),
`MergeRuleSucceededAt` (timestamp, or explicit null without success), and
`BlockingReasons` (array of `threads`, `conflict`, `required-check`, `hold`).
The caller supplies complete, current, exact-head evidence; no GitHub reader is added here.

An armed, BLOCKED PR with same-head SUCCESS is flagged after 30 minutes from that
success, including the first pass if already overdue. Observed recovery, disarming,
non-success or a head mismatch restarts the observation floor. Each repo/PR/head has
its own durable warning window, repeated no sooner than 30 minutes; clock rollback
cannot duplicate a warning. The message names the PR URL, full head and blocker classes.

Supply the current Quality holder's session UUID on every invocation. No owner,
display-name, node-ID or cached-holder fallback exists. The command invokes only the
generic `agent-bridge-host send --session-id` surface, whose live lookup, permissions
and kill switches remain authoritative. There are no retries. The warning claim is
committed before notification: exit 0 means no warning or host-confirmed delivery;
exit 6 means queued, not delivered; refusal/uncertainty or invalid/unavailable
evidence/state yields explicit exit 2/HOLD. An interrupted or uncertain attempt may
consume the current claim window; neither a claim nor output proves delivery.

State stays at the caller's explicit path and must transfer before moving nodes;
this is not shared relay state or transparent failover. Watcher/provider cutover,
shared-state transport, Chief escalation and owner paging are not implemented.
No activation, deployment, watcher retirement, comments, receipts, arming or merging
is authorized. Tests use fake clocks/notification and scratch disk.
