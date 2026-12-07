# Offline native CI timings

`agent-bridge-quality ci-speed --runs-file runs.json --jobs-file jobs.json`
exposes the existing native timing evaluator as JSON. Both files are required;
it never invokes GitHub, starts a host, writes a cache or changes runner settings.
This is an additive measurement slice of
[the CI epic](https://github.com/danswett/agent-bridge/issues/4104), not proof of
runner performance or a replacement for `quality/ci-speed.ps1` callers.

Runs use the retained `{"workflow_runs":[...]}` API envelope. Each run needs a
positive numeric `id`, `status` and offset-bearing `created_at`; measured completed
runs also need `run_started_at` and `updated_at`. `conclusion` may be null;
`run_attempt`, when present, must be a positive integer. The caller supplies only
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

The pinned offline fixture in `CiSpeedCommandTests` compares the summary and both
CSV files directly against the unchanged `quality/ci-speed.ps1`. JSON remains the
default; native collection and caller cutover remain separate work. This command
makes no online quota, runner reservation or acceptance claim.
