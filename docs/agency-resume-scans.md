# Agency resume scan failures

Retired by #7526: the host no longer asks Agency for its session list, and this scan code is
left unused until its removal.

The [host launch contract](host-launch.md) retains the last good Agency session
list when `agency hub list-local-sessions --json` fails. Exit code zero alone is
not success: a missing or malformed JSON payload, or a missing/non-array
`sessions` property, is a failed scan too. Foreground resume scans and background
refreshes share this rule. The diagnostic says `returned invalid data`, never the
command output or parser exception text.

An invalid response cannot replace a held list or establish a successful empty
cache. With no prior successful scan, the next resume asks Agency again. A valid
`{"sessions":[]}` does replace the held list and is cached normally. Existing
per-item eligibility filtering, cache timing, executable-specific lists, folder
approval and running-session checks are unchanged.

This restores the existing resume contract; it adds no launch path, process,
retry timer or authority. `AgencySessionScanTests` uses only an in-memory command
runner and a fake clock.
