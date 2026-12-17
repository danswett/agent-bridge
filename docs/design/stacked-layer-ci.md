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

## 4. Part B: the landing run (what actually costs the 50 minutes)

The 50-minute landing run is the PR ring's queue and shard time (audit sections 3 and 5). It
shrinks with Fable's 1.x and 2.x items (one build of the Quality tool per run, shards no longer
rebuilding the solution, the shard throttle). It cannot be skipped by carrying a stacked
run's result to the retargeted head: by the time a layer is retargeted, main has moved, so the
tested tree and the landing tree differ. `quality/pr-result-reuse.md` refuses that by design,
and this design does not change that.

B1. To shorten the path instead, the landing run starts as early as possible: when the layer below
merges, GitHub's server-side rebase pushes the upper layer, which starts its full run at once
(`synchronize` with base main). Nothing waits on a person. This already happens today; B1 only
records it as the intended route, so no slice adds a hop.

B2. Optional, decision D2: run the full PR ring on the LOWEST open layer only. When that
layer's base is main it already does; this only matters for stacks whose bottom has merged.
No extra cost.

## 5. Part C: the freshness rule (finding 8.4)

C1. Where it lives: in merge-rule (`quality/merge-rule.yml` plus the evaluator), not in
`ci.yml`. The verdict must come from main's copy. A pull request can edit its own `ci.yml`,
but it cannot edit main's merge-rule. arm-check reads the same section, so an arm and a
merge agree.

C2. The fact used: the CI run that produced the head's `quality-gate` is a `pull_request`
run on GitHub's synthetic merge of the head with main, so main's tip when the run was created
bounds the base it tested. The run's `created_at` is set by GitHub, not by the pull request.
"Main commits since" is the number of commits on main after that time (one compare call). The
exact tested base (the merge commit's first parent) is stronger evidence; slice 2 checks whether
the run's API exposes it before choosing, and falls back to `created_at`.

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
- Otherwise merge-rule fails with "CI is stale: ran on main@<sha8>, <n> pushes and <h> hours
  behind; push a merge from main or ask LANE-CI for a refresh". It never starts a run itself.

C4. Fail closed: an unreadable run, an unreadable compare or a missing `created_at` reads as
stale. `fixes-main` pull requests get no exemption: a fix is judged on a fresh base like
anything else, and a fresh run is what proves it fixes the current main.

C5. Cost: one compare call per stale-candidate head (main's tip versus the tested main),
cached per run for the evaluator's pass. No new workflow, no new token, no new required check.

## 6. Slices (each under 520 lines, each with both reviewer families: CI and quality paths are sensitive)

1. `ci.yml`: drop the `branches` filter; the plan job picks R0 for a ready stacked layer; tests in
   `CiWorkflowTests` pin the trigger and the ring choice. (Part A)
2. Merge-rule: the `freshness` section, the evaluator check and arm-check's reuse of it, with
   fixtures: 0, 3 and 4 behind; 4 behind with no overlap (still stale); older than the age
   limit; an unreadable run; a `fixes-main` head; #6141's real shape (green, a week old). Ships OFF behind `FRESHNESS_RULE=on` with a
   shadow log line (would-refuse) for one day, then Quality decides. (Part C)
3. Docs: quality/README.md section 4.9 and AGENTS.md "Pull requests" record the rule;
   the reviewer-only wording of the Nov 15 freshness policy points to the evaluator.

## 7. Decisions needed (Fable and Eng Lead, per the Chief; the owner only if they escalate)

- D1: ready stacked layers run R0 only. Eng Lead: agreed, provided the full ring runs on the
  layer's exact head once it is retargeted to main, before any read or arm counts. Fable: pending.
- D2: no full ring on the lowest layer before it is retargeted. Eng Lead: agreed. Fable: pending.
- D3 (strict): at most 3 behind and at most 24 hours old, measured at judgement, no overlap
  exemption, fail closed, a day in shadow mode. Eng Lead: agreed; replaces the Nov 15 clause,
  so it goes to the owner once Fable also agrees. Fable: pending.
- D4: no freshness exemption for `fixes-main`. Eng Lead: agreed. Fable: pending.

## 8. Metrics, reported each Chief tick in Fable's one line

- Stacked layers whose landing run found a failure their R0 run had not (target: falling to near zero).
- Merge-rule refusals for staleness, per day, and the median refresh time.
- M1 (last receipt to merged on main) and M2 (push to green), from Fable's measurement script.
