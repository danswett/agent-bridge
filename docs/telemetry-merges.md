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

This slice does not migrate Fleet callers or delete the script, change installed
tasks/OneDrive state, acquire host load/usage, enforce budgets or authorize launches.
Those migration, retirement and product-only validation gates remain open.
