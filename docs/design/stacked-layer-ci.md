# CI on stacked layers, and a freshness rule for every merge

Status: design only, Dec 17, 2026 PT. This changes no workflow, evaluator, ruleset, setting or
permission. It proposes the code slices and the decisions they need. Owner-ordered item: Fable's
CI audit, plan item 2.6 (CI on stacked layers), and audit finding 8.4 (freshness). The owner's
target is a five-minute merge into main. The merge-queue route was closed (owner decision B,
Dec 17 08:40 PT; GitHub offers no merge queue on a personal account's repository).

## 1. The problem, measured

- A stacked pull request (base: another pull request's branch) gets no CI at all. `ci.yml`
  runs `pull_request` only for `branches: [main]`, and merge-rule judges only pull requests into
  main (`base: main` in `quality/merge-rule.yml`). Auto-arm skips stacked pull requests too, because GitHub refuses
  to auto-merge them.
- So a layer's first CI ever runs when the layer below lands and GitHub rebases and retargets it
  onto main. That run takes about 50 minutes for a ready pull request (Fable's audit, section 1),
  and 57% of PR runs arrive in same-minute clusters of up to 13, which is the shape a stack's
  cascading rebase produces.
- A bug in an upper layer is found only at landing time, after its reviews, so it costs a fix,
  new reads and another 50-minute run.
- The reverse problem, freshness: two pull requests whose green CI was a week old merged and
  turned main red (#8291, Dec 17). The owner's policy of Nov 15 allows a PR to be "at most three
  commits behind main only with no file or same-project overlap" (quality/README.md, CI
  carry-over). It is a reviewer rule only: merge-rule and arm-check do not check it.

## 2. What must not change

- The verdict comes only from main's copy of merge-rule. Pull request code never runs with a
  privileged token.
- `quality-gate` and `merge-rule` stay required on main. Every check is read on the exact
  head, as today. Nothing posts a borrowed or copied status on a head
  (`quality/pr-result-reuse.md`, trust boundary: a changed commit with identical files does
  not inherit a result).
- Receipts stay exact-head. The existing `post-receipt --carry-from` (byte-identical layer
  patch) is the only carry, and is unchanged.
- No pull request run is cancelled to make room, and re-runs are failed-jobs-only, by LANE-CI (standing CI rules, Dec 17).

## 3. Part A: CI on stacked layers (early signal)

A1. `ci.yml`'s `pull_request` trigger drops `branches: [main]`. A same-repository pull request
into any branch runs CI on its synthetic merge with its base, which is the layer below it. Forks
keep today's behaviour (the existing same-repository guards).

A2. Cost guard: a stacked layer runs only when it is ready (not draft), as today's draft rule
already does for pull requests into main (a draft runs only the fast ring). A ready stacked
layer runs ring R0 (Linux, the plan's light ring), not the full Windows product shards. The full
PR ring still runs once, when the layer's base is main. The plan job decides from
`github.event.pull_request.base.ref`. A layer's R0 run tests the layer on top of its
parent's head, which is what it will land on, apart from main's later commits.

A3. Merge-rule does not judge a stacked layer: there is nothing to merge into main yet, and
its `base: main` rule is unchanged. A stacked layer's CI is an early signal, not a verdict.
`quality-gate` on a stacked head reports the light ring's result under its usual name, so a
red layer shows red in the stack.

What A saves: an upper layer's compile and test failures are found when it is pushed, not at
landing. It does not shorten the landing run by itself.

A4. Load (Fable's point D). R0 is the draft ring: Linux, one or two hosted jobs, about 15
job-minutes (Fable's 36-hour window: 19 draft runs, 278 job-minutes). A push that moves k ready
layers (a stack's cascading rebase) adds k R0 runs, k to 2k hosted Linux jobs: the largest
cluster measured, 13 pull requests, would hold at most 26 of the 40 hosted slots for a few
minutes, on the pool with the shortest wait (hosted Linux, median 1.6 minutes). Over the window,
116 pull requests had a base other than main; at two ready pushes each that is about 230 runs,
about 3,500 job-minutes, 4% of the window's 91,300. The existing per-PR concurrency group cancels
a layer's run overtaken by its own newer push, as for any pull request. Drafts and forks add
nothing.

## 4. Part B: the landing run, and which tree a result belongs to

B1. Which tree is tested (Fable's point A). A `pull_request` run tests GitHub's merge of the head
H into its base B as of the event, not H. The result belongs to tree(merge(H, B)). When B is an
ancestor of H (the head already contains its base, true for a layer on its parent's head and for
any pull request brought up to date), the merge is a fast-forward and the tested tree is exactly
tree(H). Otherwise the gate cannot recompute the merge's tree from the API afterwards, and a
merge sha the run reports about itself is pull request output, which the gate does not trust.

B2. The reuse rule, if reuse is ever adopted: a full-ring result on (H, B) counts for (H', main)
only when B is an ancestor of H, main's head is an ancestor of H', and tree(H) equals tree(H').
Then the tested tree equals the tree that would be tested now. Every fact comes from the API
(two compare calls, two commit reads), none from pull request output. Equal head trees are not
enough on their own: after the layer below squashes, H' keeps H's tree only if main gained
nothing else. Any gate honouring B2 moves a result to a new head, so it needs Quality's written
agreement first (`quality/pr-result-reuse.md`).

B3. What to buy (Fable's point B). Per stacked layer, from Fable's medians (full PR ring 102
job-minutes green first time; R0 about 15):

| Option | Per ready push of a layer | At landing | Early signal |
|---|---|---|---|
| 0. Today | 0 | full ring, 102 | none |
| 1. R0 on every ready layer (proposed, D1) | about 15, hosted Linux | full ring, 102 | build and Linux tests |
| 2. R0 everywhere, the full ring on the next layer to land, reuse at landing (B2) | about 15, plus 102 once its lower layer has merge-rule success | 0 if B2 holds, else 102 | Windows too, for the next layer |

Option 2 saves only when B2 holds at landing, which needs main to gain no commit between the next
layer's full run and the lower layer's merge. Main gained 175 commits in 36 hours (median gap
3.8 minutes, up to 27 in an hour) and the full run's wall is 37 minutes median, so in working
hours B2 almost never holds: Option 2 adds 102 job-minutes per layer and still runs the landing
ring. It would pay if main's push gap exceeded the full run's wall, or with a landing that merges
several layers against one tested main (another design). Proposed: Option 1 now; revisit Option
2 when M1 shows main's push gap above the full run's wall. Only full-ring results are ever
reusable; R0 never satisfies a full-ring requirement.

B4. The landing run starts as early as possible: when the layer below merges, GitHub's
server-side rebase pushes the upper layer, whose full run starts at once (`synchronize`, base
main). That already happens; nothing waits on a person. Shortening it is Fable's 1.x and 2.x
items.

B5. D2: the full ring runs on a layer only once its base is main (as now). No extra cost.

## 5. Part C: the freshness rule (finding 8.4)

C1. Where it lives: in merge-rule (`quality/merge-rule.yml` plus the evaluator), not in
`ci.yml`. The verdict must come from main's copy. A pull request can edit its own `ci.yml`,
but it cannot edit main's merge-rule. arm-check reads the same section, so an arm and a
merge agree.

C2. The fact used is the base the tested merge was built on (Fable's point C), bounded by a time
GitHub sets. The run's `created_at` is set by GitHub, not the pull request, and GitHub builds the
merge for a `pull_request` run from main's head at that event. At judgement: behind = commits on
main's first-parent history merged after `created_at`; age = hours since `created_at`. A re-run
(`gh run rerun`) keeps the run, its merge and its `created_at`, so it refreshes nothing and the
rule still refuses it. Unreadable evidence is stale (C4).
Not used, measured Dec 17: the run's `pull_requests[].base.sha` and `.head.sha` are not the
event's. They follow the pull request's stored base and current head: a run created at 16:25Z
reported base fa85a3d7 while main's head was b9cee9d5 (16:08Z), and the run on #8304's df554d7b
reported head 93e2c8c0. The merge commit's own sha reaches only the run's own output, which is
pull request output (B1).

C3. Proposed rule (strict, per the Chief's 09:24 ruling that D3 closes the #6141/#6602 hole):
- `freshness.max_behind: 3`: the head's CI ran on a main at most 3 commits behind main's head
  as read when merge-rule or arm-check judges (not when CI ran); and
- `freshness.max_age_hours: 24`: that run is at most 24 hours old at the moment of judgement.
- This is the general floor. Any carry-forward of a result (Eng Lead's 08:32 ruling for
  Fable's S-A) stays stricter: the exact base (0 behind) and an equal tree.
- Both must hold. There is no file- or project-overlap exemption: #6141 and #6602 broke main through
  tests written against behaviour main no longer had (#8291); a file-overlap check need not
  catch that. This replaces the Nov 15 policy's "more than 3 behind only with no overlap"
  clause, so it is an owner-policy change if Fable and Eng Lead agree (section 7).
- Otherwise merge-rule fails with "CI is stale: tested on main@<sha8>, <n> commits and <h> hours
  behind; ask LANE-CI R4 for a refresh (section C6)". It never starts a run itself.

C4. Fail closed: an unreadable run, an unreadable compare or a missing `created_at` reads as
stale. `fixes-main` pull requests get no exemption: a fix is judged on a fresh base like
anything else, and a fresh run is what proves it fixes the current main.

C5. Cost: one compare call per stale-candidate head (main's tip versus the tested main),
cached per run for the evaluator's pass. No new workflow, no new token, no new required check.

C6. Refreshing a stale, green head without a new head. "Update branch" makes a new head and voids
every exact-head receipt; a re-run re-tests the old merge. A refresh must be a new run of the
same head against today's main:
- R1, close and reopen the pull request (proposed). `reopened` is already a ci.yml trigger;
  GitHub builds a fresh merge with main's head, check runs land on the same head, receipts stay.
  No code. Costs: it drops auto-merge (auto-arm re-arms on its next sweep) and notifies watchers.
  Its effect on native stack membership is checked on a throwaway pull request first; it is never
  needed on a stacked layer, because freshness judges only pull requests into main.
- R2, a `workflow_dispatch` input naming the pull request, checking out `refs/pull/N/merge`.
  Rejected for now: code in the sensitive plan job, dispatch token rules instead of
  `pull_request` ones, and the tested base would come from the run's own output (B1).
- R3, a refresh label (`labeled` type). Rejected: any label would start a run in the pull
  request's concurrency group and cancel its in-progress run, and a run whose jobs skip posts a
  skipped `quality-gate`, which GitHub counts as passing.
Owner: LANE-CI R4, the one re-run owner, on merge-rule's stale refusal, only for a head whose last
CI run is complete (so nothing is cancelled). Letting main's merge-rule do R1 itself is D6.
Conditions (Eng Lead, D5): (a) before closing, check that the pull request is not the base of an
open stacked layer; if it is, refresh only the stack's bottom. (b) Reopening drops any
auto-merge arm, so LANE-CI R4 re-arms only with `--match-head-commit` at the same head, and only
once the new run is green.

## 6. Slices (each under 520 lines, each with both reviewer families: CI and quality paths are sensitive)

1. `ci.yml`: drop the `branches` filter; the plan job picks R0 for a ready stacked layer; tests in
   `CiWorkflowTests` pin the trigger and the ring choice. (Part A)
2. Merge-rule: the `freshness` section, the evaluator check and arm-check's reuse of it, with
   fixtures: 0, 3 and 4 behind; 4 behind with no overlap (still stale); older than the age
   limit; an unreadable run; a run whose `pull_requests[].base.sha` disagrees with `created_at` (ignored); a re-run of a
   stale run (still stale); a `fixes-main` head; #6141's real shape (green, a week old). Ships OFF behind `FRESHNESS_RULE=on` with a
   shadow log line (would-refuse) for one day, then Quality decides. (Part C)
3. Docs: quality/README.md section 4.9 and AGENTS.md "Pull requests" record the rule;
   the reviewer-only wording of the Nov 15 freshness policy points to the evaluator; the
   refresh (C6 R1) and its owner go in LANE-CI's runbook.

## 7. Decisions needed (Fable and Eng Lead, per the Chief; the owner only if they escalate)

- D1: Option 1 of B3, ready stacked layers run R0 only, no reuse. Eng Lead: agreed, provided the
  full ring runs on the layer's exact head once it is retargeted to main, before any read or arm
  counts. Fable: proposed Option 2; B3 shows why Option 1 for now. Fable: pending.
- D2: no full ring on the lowest layer before it is retargeted. Eng Lead: agreed. Fable: pending.
- D3 (strict): at most 3 behind and at most 24 hours old, measured at judgement, no overlap
  exemption, fail closed, a day in shadow mode. Eng Lead: agreed; replaces the Nov 15 clause,
  so it goes to the owner once Fable also agrees. Fable: pending.
- D4: no freshness exemption for `fixes-main`. Eng Lead: agreed. Fable: pending.
- D5: refresh by close and reopen (C6 R1), by LANE-CI R4 only. Eng Lead: agreed with C6's
  conditions (a) and (b). Fable and Quality: pending.
- B2 reuse rule: Eng Lead agreed as written (equal tested trees, checked only through the API).
  It stays off until Quality R8 agrees in writing; Option 1 leaves it off.
- D6: may main's merge-rule do R1 itself on a stale refusal? It starts a new run, not a re-run,
  but the standing rule says no script starts runs by itself. For the Chief.

## 8. Metrics, reported each Chief tick in Fable's one line

- Stacked layers whose landing run found a failure their R0 run had not (target: falling to near zero).
- Merge-rule refusals for staleness, per day, and the median refresh time.
- M1 (last receipt to merged on main) and M2 (push to green), from Fable's measurement script.
