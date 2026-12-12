# Resumable scan bounding and retention

Part of [issue 6230](https://github.com/danswett/agent-bridge/issues/6230).

## First slice: the Agency scan

Each serving host wraps its Agency runner with `SessionScanCommandRunner`; only
`hub list-local-sessions --json` is affected, and its state is per host process.
Each foreground caller waits at most four seconds for the shared scan (the gate
is released before waiting); the scan can still publish within twenty seconds.
Joining waits keep their own shorter deadline, and cancelling one never cancels
or backs off the shared attempt. A register/end event during any scan queues a
post-event scan. An undecorated runner keeps the plain foreground scan.

Timeouts, failures and invalid payloads impose a five-minute backoff that
suppresses process starts and never returns an empty success. The last-good
list is held through it and rescanned once it ends; a valid empty catalog still
replaces it. Logs carry the deadline, never command output or session content.

## Remaining slices

Not done here: move-only archival beside `session-state` (ended-session
evidence, one-hour safety window, count bounds, live/open-ask protection,
restoration, logging, fake filesystem/clock tests), the direct local store scan,
and end-to-end `launch.options`/roster acceptance. Synthetic 1150-3000 entry
payloads are not filesystem latency evidence; no session directory is moved.
