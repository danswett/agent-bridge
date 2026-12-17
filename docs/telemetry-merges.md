# Native merged-PR telemetry

Part of [native telemetry retirement](https://github.com/danswett/agent-bridge/issues/4954).
`agent-bridge-quality telemetry-merges --repo OWNER/REPO [--days 2]` replaces the
read/aggregate behavior of Fleet `telemetry/github_merges.ps1`. Repository names may
start with punctuation (`.github`, `_tools`, `-tools`). It reads merged PRs once and prints JSON.
It reads no Actions runs/jobs and writes no GitHub or host state. Authentication
stays with the caller's existing GitHub environment/login; it grants no new identity.
This repo-specific KPI belongs in the blueprint pack, not the host engine.

The output preserves `generated_at_utc`, `window_days`, `repo`, `truncated` and
`merges_by_hour` (`hour_utc`, `merges`) for existing cost-analysis consumers.
The window includes both endpoints; buckets use UTC and are sorted. Missing
hours mean zero only inside a complete reported window. At the 1000-PR cap,
on a count mismatch or changing search totals, `truncated` is true: consumers
must treat derived rates as unknown, not as low counts. Invalid records,
foreign repositories, duplicate PRs or non-progressing pagination fail without a report; retry collection.

For offline replay, `--snapshot FILE` accepts an object with `repo`,
`generated_at_utc`, `window_days`, boolean `truncated`, and `pull_requests`:
an array of objects with unique nonempty `id` and offset-bearing `mergedAt`.
Its declared repo/window must match the request. The collection clock must
be at most five minutes old and not in the future; it is preserved in output,
not refreshed. `--now ISO8601` supplies an explicit evaluation clock only for
snapshot replay; live reads refuse it. Duplicate properties and malformed timestamps fail.

## Opt-in merged-PR KPIs

`--pr-kpis` also ports the merged-PR count, rate, creation latency and size
projections from Fleet `telemetry/github_kpis.ps1`. It uses the same bounded
search and collection clock, adding `createdAt`, `additions` and `deletions`
only when requested. Default hourly-only output and old snapshots are unchanged.

The added `pr_kpis` object contains `merges`, `merges_per_hour` (rounded to two
decimals over the exact window), `merges_last_24h`, `best_hour_merges`, and
`created_to_merged_min` / `pr_size_lines` with `p50` and `p90`. Percentiles match
the legacy sorted index `floor(p * (count - 1))`, rounded to one decimal
with midpoint-to-even rounding. Size is additions plus deletions, not net lines.
All projections clip to the same inclusive UTC window as the hourly buckets.
`best_hour_merges` includes partial endpoint buckets.

Incomplete collection makes the entire `pr_kpis` value JSON null (UNKNOWN).
A complete empty window has zero counts/rate and null percentiles.
`merges_last_24h` is null for windows shorter than one day, not a misleading
partial count. KPI snapshots require offset-bearing `createdAt` no later than
`mergedAt` and nonnegative integer additions/deletions on every row; missing or
invalid metadata fails before output even for truncated or out-of-window rows.

## Opt-in PR lifecycle KPIs

`--lifecycle-kpis` ports the PR lifecycle latency projections from Fleet
`telemetry/github_extra.ps1`, independently of `--pr-kpis`. The same bounded
search additionally requests creation time, the LAST ready-for-review event and
the final commit's committed date. No per-PR requests or Actions reads are added.
Default output and existing snapshots remain unchanged.

The `lifecycle_kpis` object contains `created_to_ready_min`,
`ready_to_merged_min` and `final_head_to_merged_min`, each with the same `p50` /
`p90` convention above. No ready event in a complete connection means the PR
was created ready. Repeated draft/ready transitions use the latest ready event,
not the first five events used by the legacy collector. Final-head latency is
measured from the commit timestamp, not its push time.

Replay rows additionally require offset-bearing `createdAt`, `ready` and
`commits` connections, each with a `nodes` array of at most one element and
`pageInfo.hasNextPage`. Ready nodes contain `createdAt`; commit nodes contain
`commit.committedDate`. Creation <= readiness <= merge is required. Malformed or
missing metadata fails before output, including on out-of-window rows.
`hasNextPage` asserts that no newer records were omitted: live `last:1` reads
normally return false, and replay snapshots with a partial tail return UNKNOWN.
Older records (`hasPreviousPage`) do not affect these latest-record metrics.
Truncated collection, a partial latest-record connection, a missing final commit,
or a committer-controlled date after merge for any in-window PR makes
`lifecycle_kpis` null (UNKNOWN),
not a percentile over a biased subset. Complete empty windows have null
percentiles. All three metrics use the same inclusive merge-time window.

These slices do not migrate Fleet callers or delete scripts, change installed
tasks/OneDrive state, acquire host load/usage, enforce budgets or authorize launches.
Open-PR/author KPIs, zero-hour counts and Actions/CI health remain unported.
Those migration, retirement and product-only validation gates remain open.
