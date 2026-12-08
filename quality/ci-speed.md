# Native CI timings

`agent-bridge-quality ci-speed --runs-file runs.json --jobs-file jobs.json`
exposes the native timing evaluator as JSON without invoking GitHub. Both snapshot
files are required in offline mode.
`agent-bridge-quality ci-speed --repo OWNER/REPO` instead collects `ci.yml` push
runs on `main` and their observed latest-attempt jobs through read-only `gh api`.
The explicit repository opts into network reads, using gh's existing login or
process token without changing credentials. Do not mix `--repo` with snapshots.
Both modes share validation, evaluation and JSON/summary/CSV output.

Online collection is serial, at most ten pages of 100 runs (1-1000 requested)
and ten pages per measured run's jobs. It skips job reads for cancelled, skipped,
unfinished and unselected runs. Jobs are pinned to each run's observed
`run_attempt`, not combined across attempts. Each read is bounded to 30 seconds.
It reads the free `rate_limit` endpoint first and checks core budget headers on
every response; missing/invalid headers or a budget at the 10% floor stop further
reads. HTTP errors, malformed evidence and incomplete/over-limit pagination fail
without printing a partial report or writing CSV files. There is no cache,
polling, automatic retry, runner change, host start or GitHub write.
Page totals must stay consistent; short non-final pages fail even when they
contain enough runs for the requested reporting window.
This is an additive measurement slice of
[the CI epic](https://github.com/danswett/agent-bridge/issues/4104), not proof of
runner performance or a replacement for `quality/ci-speed.ps1` callers.

Runs use the retained `{"workflow_runs":[...]}` API envelope. Each run needs a
positive numeric `id`, `status` and offset-bearing `created_at`; measured completed
runs also need `run_started_at` and `updated_at`. `conclusion` may be null;
`run_attempt`, when present, must be a positive integer. Offline callers supply
the desired workflow/branch/event population and the latest-attempt jobs.

Jobs use the existing offline format: `{"123":[{"name":"quality-gate",...}]}`.
Missing or null entries mean unread evidence; an empty array means known empty.
Job clocks (`created_at`, `started_at`, `completed_at`) may be absent or null.
Supplied clocks require UTC or an explicit offset. Invalid evidence is refused,
not partially reported. Every jobs key must be a canonical positive decimal run ID
(no leading zeros); all supplied entries are validated before `--runs` selects the
reporting window.
Duplicate properties in either snapshot, including nested objects, are refused.

`--runs N` selects the newest positive N runs (default 100); `--gate-pattern REGEX`
defaults to product and quality-gate. Output preserves the evaluator's separate
created/start clocks, gate queue, nearest-rank median/p90, rerun count and Pacific
day grouping. Cancelled/skipped and unfinished runs are counted apart. Missing or
unfinished gate measurements remain null, never zero.

`--format summary` prints the script-compatible single-line summary instead of
JSON; like the script, its overall red percent formats the raw ratio while daily
and JSON percents are rounded. Numbers always use invariant-culture decimals,
matching the script under en-US culture. Optional `--csv runs.csv` and
`--days-csv days.csv` write the script's run and Pacific-day CSV columns, with
quoted fields (null cells bare, as `Export-Csv` writes them) and UTF-8 without a
BOM; empty populations produce empty files. Unlike the script, which
overwrites, each CSV destination must not already exist: an existing file, link
or alias (including a snapshot or the other CSV) is refused, never overwritten.
Invalid input is refused before writing CSV files. A refused or failed write is an
error with no report printed, though a runs CSV written before a failed days CSV
remains.

The five pinned offline cases in `CiSpeedCommandTests` compare the summary and both
CSV files against checked-in `CiSpeedGolden/*.json` outputs captured once from the
unchanged `quality/ci-speed.ps1`. The goldens are copied to the test output and
loaded in-process; these five cases require neither PowerShell nor Git. JSON
remains the default; existing script caller cutover remains separate work. This
command makes no runner reservation, performance or acceptance claim.
