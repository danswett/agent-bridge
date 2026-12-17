# A GitHub merge queue for main

Status: Proposed, Dec 17 2026. Owner order, Dec 17 05:10 PT: "GitHub merge queue for main: batch approved PRs,
main CI once per batch; keep merge-rule and quality-gate required; auto-arm feeds the queue; stacks land by their
top." Target: **five-minute merges** (enqueue to merged, p50). Slices 1-5 are built (§6); the ruleset rule is not
applied yet. Each slice below changes a workflow or the merge gate, so it is sensitive and needs two distinct-family
receipts (`quality/README.md:825-833`).
**[decision]** marks a choice still open; §9 records the owner's decisions (Dec 17 07:02 PT) and what remains open.

Builds on [validation rings](validation-rings-and-release-train.md) (R0 is the merge gate, R1 `full.yml` runs
post-merge), [the publication barrier](merge-rule-publication-barrier.md) (auto-arm arms only on a current-generation
`merge-rule` success), [merge-rule capacity](merge-rule-capacity.md),
[native merge stall](native-merge-stall.md) and [native armed-blocked](native-armed-blocked.md).

## 1. Problem

- **Each PR lands alone.** Auto-arm (`.github/workflows/auto-arm.yml:96-121`) merges a CLEAN or UNSTABLE PR at
  once with `mergePullRequest`, or arms GitHub auto-merge. Each squash is one push to main, and each push starts its
  own CI run and R1 run. Main push to `main_green` takes about 41 min p50
  (`validation-rings-and-release-train.md:17-19`). Pushes queue behind each other, so a burst of merges multiplies
  main CI load without adding confidence.
- **Merging waits on main's newest evidence.** `merge-rule` fails every PR except `fixes-main` while main is red
  (`quality/README.md:877-966`). A merge that breaks main stops every other merge until revert-culprit or a fix lands.
- **Stacks need a person.** GitHub never auto-merged a stacked PR, so auto-arm skips stacks
  (`auto-arm.yml:101-103`).
- **Nothing tests the PR against the main it lands on.** The ruleset is not strict (no up-to-date requirement), so
  a PR is judged on its own head, built against an older main. Two PRs that each pass can break main together.

## 2. What GitHub's merge queue provides

Sources: [managing a merge queue](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/configuring-pull-request-merges/managing-a-merge-queue),
[`merge_group` event](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#merge_group),
[ruleset `merge_queue` rule](https://docs.github.com/en/rest/repos/rules#create-a-repository-ruleset),
[stacked PRs GA](https://blog.github.com/changelog/2026-10-06-stacked-pull-requests-generally-available/).

- A PR enters the queue only when it meets the ruleset (required checks green on its head, threads resolved).
  GitHub then builds a temporary commit on `gh-readonly-queue/main/pr-<N>-<base sha>`: main plus the queued PRs in
  order. It asks for the required checks again **on that commit** (`merge_group` / `checks_requested`).
- Required checks may be check runs or commit statuses. A required check with an `integration_id` must come from that
  App on the group commit too. The docs do not show an App-posted *status* on a group commit, so slice 1 proves it
  (§8).
- On green, GitHub fast-forwards main to the group commit. That is **one push per group** however many PRs it
  carries, and `on: push` workflows run once for it. With `SQUASH` each PR stays one commit on main.
- On a failure or timeout, GitHub removes the failing PR and rebuilds the group behind it without that PR.
- `enqueuePullRequest(expectedHeadOid)` enqueues now. `enablePullRequestAutoMerge` enqueues when the PR becomes
  ready. `mergePullRequest` is refused unless the caller can bypass the rule.
- Native stacks are supported: enqueueing a PR lands the contiguous stack below it, in order, as one group. A group
  may exceed `max_entries_to_merge` by up to 50% to keep a stack together. Stack auto-merge is still rolling out
  **[prototype]**.

## 3. The design

### 3.1 The ruleset rule

Ruleset 26510567 "main: the merge rule" keeps everything it has: required `quality-gate` (Actions) and `merge-rule`
(the merge-rule App), squash only, resolved threads, extra approval for unattributed changes (its bypass: §5). We
add one `merge_queue` rule:

| Parameter | Value | Why |
|---|---|---|
| `merge_method` | `SQUASH` | Matches the ruleset and keeps one commit per PR (revert-culprit, §3.6) |
| `grouping_strategy` | `HEADGREEN` | Only the group's head commit is checked: one group CI run per batch, not one per PR. `ALLGREEN` checks each prefix and costs N runs (decided: `HEADGREEN`, §9) |
| `max_entries_to_merge` | 5 | Large enough to batch a burst, small enough that a red batch has a short culprit list |
| `min_entries_to_merge` | 1 | Never hold a lone PR back |
| `min_entries_to_merge_wait_minutes` | 0 | No waiting: batches form only when PRs arrive while a group is building |
| `max_entries_to_build` | 2 | One group building plus one behind it. GitHub rebuilds speculative groups on any failure, so more just spends slots |
| `check_response_timeout_minutes` | 15 | Three times the five-minute target. A stuck check removes the PR instead of holding the queue |

Only the owner or an admin edits the ruleset. Slice 4 asks for this through the Chief, as the exact JSON to append
(`GET` the ruleset, add the rule, `PUT` it back unchanged otherwise). Built: `quality/rulesets/main-merge-queue.json`
is `quality/ruleset-main.json` plus this rule; a test pins that, and that `quality-gate` (integration 15368) and
`merge-rule` (App 5607979) stay required. The owner applies it (`PUT repos/{o}/{r}/rulesets/26510567`).

### 3.2 `quality-gate` on the group: R0-light

`ci.yml` gains `merge_group: types: [checks_requested]`. Every PR in a group already passed R0 (ring 1, affected
suites) on its own head. The group run therefore checks only what merging can break, and must take about 4 minutes
to meet the target:

- `plan` selects **ring 0** for `merge_group`, the same fast ring a draft PR gets (`quality/README.md:227-243`), over
  the files changed between `merge_group.base_sha` and `merge_group.head_sha`. It builds the whole solution (a
  compile catches most semantic conflicts) and runs the affected in-process suites and the `light` jobs.
- It runs hosted, never on the main pool: group commits contain unmerged code. `ci.yml`'s runner selection
  (`ci.yml:91`) picks self-hosted only for a push to `refs/heads/main` or a same-repository `pull_request`, so a
  `merge_group` run already falls to `ubuntu-latest`. Hosted runners also skip the main pool's queue (§8). A test
  pins this.
- `quality-gate` judges ring 0's selected set exactly as it does for a draft PR.
- No release, publish, sign, packaging or coalesce job runs for `merge_group`. Most such gates test
  `github.event_name == 'push'`, but several are negative: `APP_RELEASE`, `APP_SIGNING` (`ci.yml:70,75`), the
  Arm64 installer leg (`:1325`), `app-installer` (`:1673`) and the publish job and its environment (`:1799,1837`)
  test `event_name != 'pull_request' && != 'schedule'`, so a `merge_group` run would count as a release. Slice 1
  adds `merge_group` to each negative gate (or treats it as `pull_request` there), and a test asserts that no
  release, signing or publish job, step or environment is selected for `merge_group`.
- `full.yml` keeps no `merge_group` trigger. R1 stays post-merge (`full.yml:5`; ruling A, Dec 13).

Main CI then runs **once per batch**, on the push GitHub makes, as today. R1 follows that push. A batch is
"validated" when both are green.

### 3.3 `merge-rule` on the group, posted by main's workflow

`merge-rule` is the App's status. Its key lives in the `merge-rule` environment, which only `main` may deploy from
(`docs/merge-rule-app.md`). A `merge_group` workflow runs the **group's** copy of the workflow, so it must not mint
that token. Instead, main's `merge-rule.yml` posts the group verdict from `workflow_run`, which always runs the
default branch's copy:

1. CI's `merge_group` run completes. `merge-rule.yml` already wakes on `workflow_run` of CI, with
   `head_branch = gh-readonly-queue/main/...`. Today that path takes the scoped `--sha` route and finds no open PR on
   that head, so it posts nothing.
2. A new evaluator mode, `merge-rule --merge-group <head sha> --ref <head_branch>`, runs only for a `workflow_run` of
   CI whose event is `merge_group`, in this repository, on a `gh-readonly-queue/main/pr-<n>-<base sha>` branch. The
   branch name only routes the run; it never grants anything. Authority comes only from the merge queue API:
   - it reads `repository.mergeQueue(branch: "main").entries` (state, position, PR, headCommit, headRefOid);
   - an entry's `headCommit` must be this head, and that entry's PR must be the ref's `pr-<n>`;
   - its group is that entry and every entry ahead of it;
   - it posts `success` on the group head **only when** every one of those PRs is still open, not unmergeable in the
     queue, and its current head has a current-generation `merge-rule` success (the same check `arm-check` makes);
   - otherwise it posts `failure` naming the reason. It **fails closed**: no current generation, no queue, an empty
     entry set, no entry built on this head (for example, a PR head pushed to a branch named like a queue branch), a
     PR that differs from the ref's, or an entry count that differs from the entries read all post `failure`.
     Fixtures pin each case.

   It does not judge `main_green` again: each PR's own verdict already carried it when the PR entered. A main that
   goes red after enqueue reaches the group through the PRs' own re-judged verdicts on main's CI completion. A group
   run grants no waiver of its own: the flake and Arm64 waivers count only through each PR's own verdict. A red
   group run removes the group, as GitHub does.
3. To get under five minutes, the verdict could skip waiting on the group's CI by adding `requested` to
   the CI `workflow_run` types for `merge_group` runs only (the #4104 objection was a sweep per start, and this is one
   head), or accept about one extra minute after CI completes. Decided (§9): wait for completion; one more minute,
   no trigger change.
4. Concurrency: the group head gets its own `merge-rule-head-<sha>` lock, like any scoped head
   (`merge-rule.yml` evaluate `concurrency`).

Slice 2 as built (`MergeRuleGroupCommand.cs`) settles what step 2 left open:

- **Which entries a group covers.** Each queue entry's `headCommit` is its speculative merge commit, built on every
  entry ahead of it. The group for head X is therefore the entry whose `headCommit.oid` is X, plus every entry at an
  earlier `position`. That entry's PR must be the `pr-N` the ref names. The SHA in the ref is checked for shape only.
- **Green** means arm-check's bar, read in the same single GraphQL call:
  - the PR is `OPEN` and its entry isn't `UNMERGEABLE`;
  - its newest commit is its `headRefOid`;
  - that commit's newest `merge-rule` status is a `SUCCESS` from `status_poster`;
  - that status's `generation=` tag equals main's `merge-rule-generation` checkpoint.
- **Anything unprovable posts `failure`**: no checkpoint, more than 100 entries, no entry on X, or a read failure. A
  failure only drops the group; the queue rebuilds it, and nothing waits on a missing status.
- The route requires `workflow_run.name == CI`, `event == merge_group`, the same repository and a ref matching
  `^gh-readonly-queue/main/pr-[0-9]+-[0-9a-f]{40}$`. It overrides the head-lock `--sha` route.

Live-only facts are unproven until the first watched enqueue (§8):

- the entry/`headCommit` semantics;
- `workflow_run.head_branch` for `merge_group`;
- an App commit status satisfying the queue's required check.

`merge-rule` keeps its meaning: "this exact commit's PRs passed the merge rule." `quality-gate` keeps its meaning:
"this exact commit passed R0's selected set."

### 3.4 Auto-arm feeds the queue

`auto-arm.yml` `act()` changes only its last step. `arm-check` stays the authority, with the same head pin and
disarming:

- CLEAN or UNSTABLE: `enqueuePullRequest(pullRequestId, expectedHeadOid)` in place of `mergePullRequest`. The switch
  is the snapshot's `mergeQueue(branch: "main")`, never an error message: when it is null (the rule is off), auto-arm
  merges as today; when it exists, an enqueue error is a warning and nothing merges directly. The ruleset is then the
  only switch.
- Otherwise: `enablePullRequestAutoMerge` as today. With a queue it means "enqueue when ready".
- On disarm: if `isInMergeQueue`, `dequeuePullRequest(id)` as well as `disablePullRequestAutoMerge`.
- The sweep query adds `isInMergeQueue` so queued PRs are re-checked, and are dequeued if a hold label lands.

### 3.5 Stacks land by their top

A native stack lands when its **top** PR is enqueued: GitHub queues the whole contiguous stack as one group.

- `arm-check` gains a stack mode. It is `yes` for the top only when every PR from the stack's base to the top passes
  `arm-check` on its own head, and only the last slice carries `Fixes <url>` (`quality/merge-rule.yml`
  `last-slice`). PRs below the top are never enqueued on their own.
- Auto-arm then enqueues the top. When `enqueuePullRequest` is refused for a stack (stack auto-merge still rolling
  out), it warns and leaves the stack for a person, who lands it by its top through the stack merge endpoint.
- The `"not supported for stacked pull requests"` branch stays only as the fallback when the rule is off.

Slice 3 as built (`auto-arm.yml`, `ArmCheckCommand.cs`, `quality/auto-arm-snapshot.graphql`) settles §3.4-3.5:

- **Queue signal.** The snapshot reads `repository.mergeQueue(branch: "main")`. Null (no queue) runs exactly
  today's flow: no stack read, no enqueue, no dequeue. Non-null: CLEAN or UNSTABLE enqueues with `expectedHeadOid`;
  any other state arms (enqueue when ready); a refused enqueue of a lone PR falls back to the merge once.
- **Queued PRs.** The snapshot and the sweep read `isInMergeQueue`. A queued PR on `yes` is left alone; on `no` it
  is dequeued, then disarmed if armed.
- **Stacks.** With a queue, `GET repos/{o}/{r}/stacks?pull_request=N`; if the PR's stack has more than one open
  member, each is snapshotted and `arm-check --stack-json` judges them together (`stack #N <reason>` refusals): the
  snapshots must be exactly the open members of one stack on main, each passes on the stack's head and is based on
  the member below, and only the top closes an issue. Only the top is acted on; a lower member is never enqueued.
  An unreadable stack is judged alone (and is then refused, being stacked).
- **Deviation.** A refused enqueue of a stack's top warns and fails the run instead of the REST stack merge: a
  stack lands only through the queue until that endpoint is proven live.
- **Gap (resolved in slice 4).** `merge-rule.yml` and auto-arm trigger on `branches: [main]`. GitHub starts those
  for every native stack member as if into the stack's base, so no trigger widens. The evaluator, which judged only
  base `main`, now judges an open PR whose base is the head of another open PR whose chain ends at main
  (`MergeRule.StackBase`), on its own diff, and no other non-main base. The auto-arm sweep reads every open PR (up to
  100) and keeps base `main` or queued ones, so a stack is still judged from any member through `stacks?`.
- **Live-only.** `mergeQueue` null with no rule; the App token accepted by enqueue and dequeue; the stacks
  `?pull_request=` filter and shape. Batch culprits (§3.6) did not fit; slice 5 builds the ownership
  intersection.

### 3.6 When the batch turns main red

`RevertCulprit.cs:98-107` refuses to name a culprit when more than one commit landed between green and red. With
batches that becomes the normal case. Slice 5 teaches it a batch:

- Within one batch push, read each squash commit's PR. If exactly one PR's changed files intersect the failing
  suite's ownership (`quality/catalog.yml`), that PR is the culprit.
- Otherwise dispatch R0 on each prefix of the batch, at most 5, and name the first red one.
- Batch size 5 bounds the dispatch. A main red also stops every PR's `merge-rule` (`main_green`), and so stops the
  queue, exactly as today.

**Slice 5 as built.** When 2 to 5 non-merge commits sit between the last green SHA and the first red one,
`RevertCulprit.Evaluate` maps each commit to its one merged main PR, takes the suites whose `FullyQualifiedName~`
filter names a failing test, and matches each PR's files (`pulls/{n}/files`) against those suites' triggers. One
match is reverted exactly as a single culprit, its own parent checked; zero or several open the usual issue listing
the batch and the matching PRs, and nothing is reverted. One commit is unchanged; more than 5, or a merge commit, is
the old issue. Deferred: prefix R0 dispatch (it needs write effects and did not fit); suites without a test filter
own nothing.

### 3.7 Measures (every Chief tick, one line)

`agent-bridge-quality merge-queue-report --since <iso>` reads Actions runs and PR timelines:

- **Hosted slots per PR.** Hosted runner jobs across the PR's runs, its share of the group run, and its share of the
  batch's main push run, divided across the batch. Today a PR pays for one main run alone; at batch size k it pays
  1/k.
- **Receipts-to-green wait.** The last clean receipt on a head, to the first `merge-rule` success on that head.
- **Merge-to-validated.** Group merged (main push), to both R0 (`main_green`) and R1 green on that push's SHA.
- **Enqueue-to-merged.** This is the five-minute target: p50 and p90.

The line reads: `MQ <tick>: slots/PR h=<n>; receipts->green p50 <m>m; enqueue->merged p50 <m>m p90 <m>m; merge->validated p50 <m>m; batches <n> (avg <k>)`.
Until slice 4 is live, the report covers the same measures for direct merges, so the baseline is on record.

**Slice 4 as built.** `merge-queue-report --pulls FILE --runs FILE --since TIMESTAMP` is a pure function over saved
`gh api` output (merged PRs with `mergedAt`, `mergeCommit`, `enqueuedAt` or arm time and `receiptAt`/`greenAt`; Actions
runs with a `jobs` count). It counts main's `ci.yml` push and `merge_group` jobs, groups PRs into batches by the
main push whose head is a PR's squash commit, and prints the line above as `MQ <since>: ...; prs <n>`.
Deviations: merge->validated is R0 only (the first green `ci.yml` push); R1 is deferred. No scheduled workflow: the
Chief tick runs it.

## 4. Why not the alternatives

- **Strict (up-to-date) branches.** Every merge forces each waiting PR to rebase and run R0 again: N runs per
  merge, not 1 per batch.
- **Our own queue bot.** Re-implements grouping, speculative builds and removal, and still cannot stop direct pushes
  around it. The native rule is enforced by GitHub.
- **Posting `merge-rule` from the group's own workflow.** That would put the App key in a run of unmerged workflow
  code. `workflow_run` keeps it on main's copy (§3.3).

## 5. Safety

- Group code runs only with `GITHUB_TOKEN` read scopes, on the PR pool, as for any same-repository PR.
  `merge_group` needs no `pull_request_target` and no secrets.
- `merge-rule` on a group commit is posted only by main's workflow with the App key, judging that commit's PRs. A PR
  whose head moved after enqueue is removed by GitHub (the head no longer matches the entry), and the evaluator
  refuses a moved head too.
- Bypass: the owner keeps the live ruleset's repository admin role bypass in `pull_request` mode (decided, §9 item
  4), so `quality/rulesets/main-merge-queue.json` lists that one bypass actor and applying the file preserves it. This
  is the owner's exception to `quality/README.md` decision 5 (§4.9), for emergency reverts such as #8291. No
  session or workflow ever bypasses. A bypassing merge would skip the queue, and is visible on the PR timeline and in
  the report.
- The ruleset rule is the kill switch. Removing it restores today's flow, since auto-arm's fallback is the old merge.

## 6. Slices (native stack, each under 520 changed lines; the last says `Fixes <issue>`)

1. **`merge_group` R0-light.** `ci.yml` trigger and plan ring 0 for `merge_group`; jobs gated off; PR pool. Plus
   tests pinning triggers, ring and pool. Dormant until the rule exists. A `merge_group` run never happens without a
   queue.
2. **`merge-rule --merge-group`.** The evaluator mode and a `merge-rule.yml` route for CI runs whose event is
   `merge_group`; the branch name only routes, and authority comes only from the merge queue API (§3.3). It never
   posts `success` on an open PR's own head. Fixtures: entries green, one stale head, a missing PR, a moved head, and
   fail-closed cases (a zero-entry queue, a short entry read, a PR head pushed to a queue-named branch). Built (§3.3,
   "Slice 2 as built").
3. **Auto-arm enqueue and stack top.** `act()` enqueue (with a queue, an enqueue error never falls back to a direct
   merge, §3.4), dequeue on disarm, `arm-check` stack mode, and the snapshot query fields. Built (§3.5, "Slice 3 as
   built"). Revert-culprit batches (§3.6) moved to slice 5.
4. **Report, stack coverage and switch-on.** `merge-queue-report`, merge-rule for stack members, and the ruleset
   JSON for the owner. Built (§3.1, §3.5, §3.7). Status stays Proposed until the owner applies the rule.
   Switch-on order: slices 1-4 merged and green; owner adds the rule; first enqueue watched by the lane (see §8);
   the report runs from the next Chief tick on.
5. **Batch-aware revert-culprit** (§3.6): ownership intersection. Built (§3.6, "Slice 5 as built"); R0 on
   prefixes is a follow-up.

## 7. What changes for people

- Builders: nothing. Reads, receipts and `merge-rule` work as before. A PR shows "Queued" instead of "Merged" for
  up to about 5 minutes.
- Quality: arming is unchanged. "Merge now" becomes "enqueue now" (GitHub's "Merge when ready" button).
- Stacks: put `Fixes <url>` on the top slice. Auto-arm lands the whole stack when every slice is green.

## 8. Open risks and how slice 4 checks them

- **An App status on a group commit satisfies a required check with `integration_id`.** The docs imply it but show
  no example. On the first enqueue, if `merge-rule` posts on the group commit and the queue still waits, the lane
  dequeues within the 15-minute timeout and reports it. The fallback is to post a `merge-rule` check run from the same
  App, which needs `checks: write` on the App.
- **R0-light misses a semantic conflict** that R0 on main then catches. Main goes red, and §3.6 names the batch PR.
  The report counts batches that went red to measure it.
- **Group CI waits for runners.** Group runs are hosted (§3.2), so they avoid the main pool's 12.9 min p50 plan queue,
  but they spend hosted slots: about one R0-light run per batch. If hosted queueing exceeds a minute, give
  `merge_group` its own small self-hosted PR-pool label (decided, §9; slice 4's report measures the trigger).

## 9. Decisions for the owner

Decided by the owner, Dec 17 07:02 PT (items 1-3) and 08:25 PT (item 4):

1. **Decided: `HEADGREEN`** (one run per batch), not `ALLGREEN` (one per PR, culprit known at once).
2. **Decided: wait** for group CI to complete before posting `merge-rule` (+1 min), rather than answer on CI
   `requested` (§3.3).
3. **Decided: yes.** A dedicated self-hosted pool label for `merge_group` runs once hosted queueing exceeds 1 minute
   (§8). Slice 4's report measures hosted queueing; the label lands as its own change when the report crosses that.
4. **Decided: keep** the live ruleset's admin `pull_request` bypass when applying the queue rule (§5). It is
   needed today for emergency reverts (#8291). The ruleset JSON keeps it, as an owner exception to
   `quality/README.md` §4.9. No session or workflow uses it.

Open (Dec 17 08:24 PT): GitHub merge queue is available only on organization-owned repositories, and this repository
is owned by a personal account (GraphQL `mergeQueue(branch: "main")` returns null). The slices are paused until the
owner transfers the repository to an organization or drops the queue.
