# Session reaper receipt path checks

The reaper remains dry-run: every session is kept, with live-mode gates and stop
authority unchanged. Before creating receipt directories, writing a temporary receipt
or retaining JSON, the writer refuses existing links/junctions at the supplied
profile root, `reaper` and `receipts`. It rechecks all three after directory creation.
Refusal logs the sanitized receipt-unavailable outcome and publishes no `Completed`
event.

These are best-effort path checks, not handle-based protection against concurrent
path swaps; ancestors above the supplied profile root are not validated.
JSON retention is unchanged: 256 files, 16 MiB, seven days, preserving the approved
receipt and refusing unsafe deletion when approval/settings are unknown.
No orphan-temp sweeping or other filesystem cleanup is added.

This completes [issue 4933](https://github.com/danswett/agent-bridge/issues/4933).
It supplements the [dry-run lifecycle note](../host-lifecycle.md#session-reaper-dry-run-fault-boundaries);
the canonical mixed follow-ups remain open for their other findings.
