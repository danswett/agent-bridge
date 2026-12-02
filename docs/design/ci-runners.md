# CI Windows runner reservation

For [the reservation issue](https://github.com/danswett/agent-bridge/issues/5034),
`ci.yml` requires `[self-hosted, windows, x64, ab-ci]` plus a disjoint pool label:
`ab-ci-main` for main product pushes, `ab-ci-pr` for same-repository PR shards 3-4.
PR shards 1-2, forks, manual runs, Linux, Arm64 and app jobs remain hosted.
Never put both pool labels on one runner. The shared `ab-ci` label alone is not a reservation.

The hosted plan job checks the repository runners before checkout. It mints a
repository-scoped, administration-read installation token for automation App
6005029 using repository secret `AB_CI_AUTOMATION_APP_PRIVATE_KEY`. No such repo
secret existed at implementation time: the owner must create it with that App's
private key and ensure its installation grants administration read. SRE/owner
must label only non-reserved runners `ab-ci-pr`; reserved runners already carry
`ab-ci-main`. This change does not alter runners, secrets or repository variables.

Only online, idle runners with every required label count. The plan assigns no
more self-hosted shards than that snapshot permits; the rest use `windows-latest`.
Missing credentials, token/API errors, timed-out checks, overlapping pools and
zero eligible runners all select hosted, with warnings for unavailable inventory.
`AB_CI_SELF_HOSTED` not equal to `true` also selects hosted.

This is admission from a snapshot, not an atomic runner lease: another run or a
runner going offline after planning can still cause a queue. GitHub cannot change
a queued job's `runs-on`; reruns keep it too. A new push/reopen creates a new plan.
After three days, the CI owner measures main queue p95 (<2 minutes) and verifies
no PR Windows leg waited >10 minutes while hosted capacity was idle.

To take a runner out of rotation, the owner/SRE removes its `ab-ci` label with
`DELETE /repos/danswett/agent-bridge/actions/runners/{runner_id}/labels/ab-ci`.
Both the capacity check and job labels require it. Keep the pool labels disjoint
when returning a runner. No machine is hardcoded; the inventory is GitHub's.
