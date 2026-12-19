# Merge queue for main (#8282)

Status: slice 1 built; slices 2–4 to follow. The queue stays **dark** until the owner adds the `merge_queue` ruleset rule
through the Chief. No slice changes repository settings, variables or rulesets.

Approved design: <https://github.com/danswett/agent-bridge/issues/8282#issuecomment-7872866637> (Eng R7b GO, with
the ruling that `merge-rule` stays required on group commits).

## Why

Every merge is a push to main, so every PR's merge starts a full main CI run. The 3-lane `AB_CI_MAIN_LANES` and publish
spacing work around this cost. A queue batches merges, so main's full run happens once per batch, not once per PR.

## Slices

| Slice | What | Sensitive |
| --- | --- | --- |
| 1 | `ci.yml` runs on `merge_group` and plans the fast ring (this document) | yes (`ci.yml`) |
| 2 | `agent-bridge-quality merge-group`: the verdict on a group commit | yes (merge-rule) |
| 3 | auto-arm enqueues and dequeues; `revert-culprit` names a batch's culprit | after 1 and 2 land |
| 4 | the ruleset JSON for the owner, and the merge-queue report on each Chief tick | via the Chief |

Slices 1 and 2 land back to back. Without slice 2, a queue would wait forever on `merge-rule`, which GitHub requires on
the group commit.

## 1. CI on a group commit

`ci.yml` has `merge_group: types: [checks_requested]`. On a group commit:

- `plan` diffs from `github.event.merge_group.base_sha` (a 40-hex check, else the plan fails), with the full history
  fetched as on main (`blob:none`), because the base may be several queued commits back.
- `whole-ring` is always false. The PRs in the group each passed their own full run, and main's push run after the merge
  runs the full ring as today.
- `select` runs the fast ring, the same as a draft's: `plan --pull-request --fast-ring`, so ring 0 on `ubuntu-latest`
  only, with ring 0's test filter. App, installer, Windows and Arm64 legs are not selected.
- `runner-pool` is skipped, so nothing routes to self-hosted runners. A self-hosted outage cannot stall the queue.
- Concurrency falls to the run id, and `cancel-in-progress` is false, so a group run is never cancelled by CI. GitHub retires a
  stale group itself.
- `quality-gate` keeps its name, so the required check reports on the group commit unchanged.
- Release, signing, publishing and `publish-gate` need `refs/heads/main`, and `coalesce` is push-only, so none of them run.
- The `workflow_run` consumers of CI (`main-red`, `merge-rule-sweep`, `pages`, `pr-result-attest`, `publish-pending`,
  `rerun-known-flakes`) filter on `push`, `pull_request` or `main`, so a group run doesn't feed them.

`PlanScriptTests.A_merge_group_runs_the_fast_ring_from_the_groups_base` pins all of this and runs the plan scripts
against a scratch repository.

## 2. merge-rule on the group commit (slice 2)

`merge-rule.yml` already runs on CI's `workflow_run`. When that run's branch is `gh-readonly-queue/main/*` in this
repository, the judge step runs `agent-bridge-quality merge-group --sha <group> --ref <branch> --post` instead of
`merge-rule`, and posts `merge-rule` on the group commit as the merge-rule App. The group's pull requests are the
commits from the queue's base to the group commit, each named by the `(#N)` GitHub puts at the end of a queued
squash's title; the last one must be the ref's `pr-<N>`. It is **success** only when:

1. every commit from the base to the group commit was made and signed by GitHub (`web-flow`, verified), so nobody
   else's commit can pose as a queued squash;
2. every PR in the group is open into `main`, not a draft, carries no hold label, and is in the merge queue now with
   the head the group read, and the group's squash of it is no older than its queue entry. A push dequeues a PR and a
   re-enqueue makes a newer entry, so a group built from an obsolete head fails instead of passing on a later green
   head. This relies on GitHub's queue metadata and fails closed when it doesn't match;
3. every PR passes merge-rule **now**: the same evaluator merge-rule runs (Copilot review, CodeQL, every check, the
   sensitive-path receipts, sensitivity and family, and main) judges each member at its current head. A cached
   `merge-rule` success is never trusted, and a head that moves while it is judged fails the group;
4. the group commit's own `quality-gate` check (latest, from GitHub Actions) completed with success.

A failure names the first failing PR, so the queue ejects the group. If GitHub can't be read the command exits 1 and
posts nothing; the next CI completion or GitHub's queue timeout retries. With the merge-rule kill switch off
(`FLEET_MERGERULE=off`) a run sweeps every pull request as before and judges no group, so the group waits unjudged.
`MergeGroupCommandTests` pins each rule against a fake GitHub, and the workflow gate against `merge-rule.yml`.

## 3. Auto-arm (slice 3)

With the queue on, auto-arm acts on arm-check's verdict, pinned to the judged head. Nothing in it merges:

- On a yes, a `CLEAN` or `UNSTABLE` head is enqueued (`enqueuePullRequest`). Any other head is armed
  (`enablePullRequestAutoMerge`), and GitHub enqueues it once it is green. A head already queued is left alone.
- On a no, the pull request is dequeued (`dequeuePullRequest`) and disarmed.
- A refused mutation fails the step.

`MERGE_STEP` must be off; merge-rule's merge job refuses to run while the ruleset has `merge_queue`.

GitHub's queue takes a native stack whole: enqueueing the top adds every layer, and ejecting a layer ejects all above it.
So auto-arm reads each pull request's stacks (`repos/{repo}/stacks?pull_request=N`) and hands them to arm-check
(`--stacks-json`):

- A whole stack's top is judged into its layer. merge-rule judged it with every layer.
- A layer is judged on arm-check's own guards, not on merge-rule or required checks, which only the top gets.
  One that passes exits 3, and its top acts for it. One that fails exits 4 naming its top, and auto-arm dequeues and disarms that top; nothing else.
- A broken stack (a layer closed unmerged), one over 40 open layers, or an unreadable answer is refused.
- Outside a stack, the base must be `main`.

The sweep covers every base.

`revert-culprit` never reverts a merge-queue batch. When 2 to 20 single-parent commits landed between the last green run
and the first red run, it reads each commit's pull requests and opens one issue naming them all, oldest first (`#N`, or the
commit when no single merged pull request matches). A person reverts them one at a time.

## 4. Batch size and the 5-minute target (slice 4)

Ruleset rule for the owner: squash, `max_entries_to_build: 5`, `min_entries_to_merge: 1`, `max_entries_to_merge: 5`,
`min_entries_to_merge_wait_minutes: 1`, `grouping_strategy: ALLGREEN`, `check_response_timeout_minutes: 15`.

Target: enqueued to merged in 5 minutes. That is a 1-minute wait plus about 4 minutes of the hosted fast ring.

## Rollout

Turning the queue on is one tick, via the Chief: the owner's ruleset rule, `MERGE_STEP` off, and auto-arm switched.
