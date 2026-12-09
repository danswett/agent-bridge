# Native open-PR telemetry

Part of [native telemetry retirement](https://github.com/danswett/agent-bridge/issues/4954).
`agent-bridge-quality telemetry-open --repo OWNER/REPO --exclude-author LOGIN`
ports the open-PR projections of Fleet `telemetry/github_kpis.ps1` into the
[repo-side blueprint pack](design/f-chain-native-retirement.md).
The excluded login is explicit caller policy, never a hard-coded person;
managed user logins containing an underscore are supported.
Authentication uses the caller's existing GitHub environment/login.
Collection is read-only GraphQL, at most three pages of 100 PRs and one label
page per PR; it reads no Actions data and writes no provider or host state.

Output includes `repo`, `generated_at_utc`, `excluded_author`, `truncated`,
`open_prs`, `open_agent_prs`, `open_agent_ready_not_held`,
`ready_with_auto_merge_armed` and `open_agent_prs_conflicting`.
Agent means any author other than the excluded login, case-insensitively.
Ready preserves the legacy definition: non-draft without a `hold` label
(case-insensitive), not merge readiness, reader admission or merge authority.
Conflict counts include drafts. Unresolved mergeability makes that count null.
Missing authors make all agent counts null. Incomplete labels make ready/armed
counts null unless the PR is already known to be draft or held.

Changing/mismatched totals, unfinished pagination or reaching 300 PRs sets
`truncated`; all counts then become null (UNKNOWN), never misleading zeroes.
A complete empty sample reports zeroes. Malformed fields, duplicate PR IDs,
foreign repositories or non-progressing pagination fail without a report.

`--snapshot FILE` replays an object with `repo`, `generated_at_utc`, boolean
`truncated`, and `pull_requests`. Rows require a unique nonempty `id`, nullable
`author` (`login` when present), boolean `isDraft`, `mergeable`
(`MERGEABLE`, `CONFLICTING`, `UNKNOWN`), nullable-object `autoMergeRequest`, and
`labels` with `nodes` (`name`) and boolean `pageInfo.hasNextPage`.
The offset-bearing collection clock must be at most five minutes old and not
future-dated; it is retained, not refreshed. `--now ISO8601` is replay-only.
Duplicate JSON properties fail. Snapshots over 300 rows fail.

This command changes no callers, scripts, tasks, OneDrive or durable state.
Host load/usage attribution, budgets, governor, API metering, CI-health KPIs
and installed-product beta qualification remain separate retirement work.
