# CI Windows runner reservation

Until the owner sets repository variable `AB_CI_RUNNER_POOLS` to `true`, `ci.yml` keeps
[#5177](https://github.com/danswett/agent-bridge/pull/5177)'s routing: main product pushes take
`[self-hosted, windows, x64, ab-ci]`; same-repository PR shards 3-4 join them only while
`AB_CI_PR_SHARDS` is `true`; PR shards 1-2, forks, manual runs, Linux, Arm64 and app jobs stay
hosted; `AB_CI_SELF_HOSTED` not `true` sends everything hosted.

With `AB_CI_RUNNER_POOLS` on ([the reservation issue](https://github.com/danswett/agent-bridge/issues/5034)),
those same jobs also need a disjoint pool label: `ab-ci-main` for main, `ab-ci-pr` for PR shards 3-4.
Never put both pool labels on one runner. Before turning it on, the owner/SRE must label the
reserved runners `ab-ci-main` and the rest `ab-ci-pr`, and create repository secret
`AB_CI_AUTOMATION_APP_PRIVATE_KEY` with automation App 6005029's private key (its installation
must grant administration read). This change does not alter runners, secrets or variables.

The `runner-pool` job mints a repository-scoped, administration-read installation token from that
secret and reads the runner inventory. It is its own hosted job with no checkout, no repository code
and no `GITHUB_TOKEN` permissions: the token action keeps the token in its job until the post-job
revoke, so it must never share a job with PR code. Only the shard list leaves the job.

`RunnerPoolPolicyTests` lints this boundary offline through `RunnerPoolPolicy`: the entire
four-step hosted job and its inherited workflow environment are pinned, including
credential admission, read-only token scope, bounded fail-open inventory and shards-only
output. Changes to the pool job or workflow environment deliberately update the reviewed
policy contract too; comments, mapping order and step display names
are not part of it. Mutation cases reject extra code, privileges, key references outside
the pool job, weakened admission and capacity/fallback changes. This is a regression
guard, not live runner or credential qualification.

The final step writes one summary line with eligible `ab-ci-main` and `ab-ci-pr` counts
and a fixed hosted-fallback reason. Unavailable inventory is `unknown`, not zero;
disabled pools explicitly retain legacy routing. The summary runs after skipped/failed
credential, token or inventory steps, without receiving a token or exporting new job outputs.

Only online, idle runners with every required label count. Product takes no more self-hosted shards
than that snapshot permits; the rest use `windows-latest`. A missing secret (Dependabot runs too),
token/API errors, timed-out checks, overlapping pools and zero eligible runners all select hosted,
with warnings for unavailable inventory.

This is admission from a snapshot, not an atomic runner lease: another run or a runner going offline
after the check can still cause a queue. GitHub cannot change a queued job's `runs-on`; reruns keep it
too. A new push/reopen checks again. After three days, the CI owner measures main queue p95
(<2 minutes) and verifies no PR Windows leg waited >10 minutes while hosted capacity was idle.

To take a runner out of rotation, the owner/SRE removes its `ab-ci` label with
`DELETE /repos/danswett/agent-bridge/actions/runners/{runner_id}/labels/ab-ci`.
Both the capacity check and job labels require it. Keep the pool labels disjoint
when returning a runner. No machine is hardcoded; the inventory is GitHub's.
