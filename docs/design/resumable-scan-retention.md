# Resumable scan bounding and retention

Part of [issue 6230](https://github.com/danswett/agent-bridge/issues/6230).

## First slice: the Agency scan

Each serving host wraps its Agency command runner with `SessionScanCommandRunner`.
Only `hub list-local-sessions --json` is affected. Profiles, probes and other
commands retain their original directory, timeout and cancellation behavior.
No fleet node is special; the runner and its state belong to each host process.
Restarting that process discards its in-memory backoff and catalog.

A foreground catalog wait ends after four seconds; the background scan can
still finish and publish within Agency's existing twenty-second deadline.
Concurrent requests for the same executable and directory share one attempt,
but each joining wait honors its own shorter timeout. Cancelling or timing out
a waiter does not cancel the shared attempt or impose failure backoff.
Foreground and background catalog scans share coordination: a register/end
event during either queues a post-event attempt. An uncooperative command
blocks replacement attempts until it actually finishes.

Timeouts, command failures and invalid catalog payloads impose a five-minute
backoff, measured from failure. Backoff suppresses process starts, not just
waiting for their output. Suppressed attempts return a failure, never an empty
successful catalog or an older payload masquerading as a fresh scan.
`AgencyCatalog` retains its existing last-good result; a later valid empty
catalog still replaces it. The failure/backoff log contains the effective
command deadline, but no command output or session content.

## Remaining slices

This slice does **not** archive sessions or complete issue 6230. The remaining
work is automatic, move-only archival beside `session-state`, with ended-session
evidence, a default one-hour end/write safety window, count bounds, live/waiting/
open-ask protection, restoration and per-session/count logging. That needs its
own fake filesystem and fake-clock safety tests.

The direct local resumable-store scan and end-to-end `launch.options`, fleet
list and roster `lastSeen` acceptance also remain. Synthetic Agency payloads
of 1150, 2200 and 3000 entries are not evidence of filesystem scan latency or
live-host recovery. No live session directory is moved by this slice.

## Review-fix verification

The four new regressions first failed. All 35 focused fake-clock/parser cases
then passed serially. Each mutation below failed its named test and was restored;
isolated test homes left the real config fingerprint unchanged.

| Disabled invariant | Red test in `SessionScanCommandRunnerTests` |
|---|---|
| Post-event rescan | `A_refresh_during_a_foreground_scan_guarantees_a_post_event_scan` |
| Twenty-second background allowance; four-second foreground bound (separately) | `A_cold_foreground_wait_is_bounded_but_a_slower_background_scan_still_populates_the_catalog` |
| Joining caller deadline | `A_shorter_joining_timeout_does_not_cancel_or_back_off_the_shared_scan` |
| Foreground executable separation | `A_foreground_request_for_another_executable_waits_for_its_own_catalog` |
