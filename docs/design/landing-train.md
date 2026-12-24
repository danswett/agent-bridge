# Landing at scale: a batch train in main's merge step

Status: design only, Dec 21, 2026 PT. This changes no workflow, evaluator, ruleset, variable, setting or permission.
It proposes slices and the decisions they need. Part of #4104; it answers #8282 and extends
[CI on stacked layers](stacked-layer-ci.md) (sections C and D6 there). Owner order, Dec 21 23:55 PT, through the Chief:
replace the "merge main into N pull requests, re-run, land on green" waves with a queue path that still works at 500 or
more open pull requests.

## 1. The problem, measured

Dec 21, from the Chief's brief and Fable's Dec 17 and Dec 21 measurements:

- 579 open pull requests. Quality lands about 120 a day by hand-driven waves of 15: merge main into each, wait for CI,
  land what is green.
- A pull request's CI tests GitHub's merge of its head with main as of the event. A re-run keeps that merge, so a fix
  on main reaches a failed pull request only through a new head (which voids its exact-head receipts) or a close and
  reopen (stacked-layer-ci.md, C6).
- Every merge is a push to main and starts main's own run (38 minutes median on Dec 17, about 12 of it compute). Main's
  runs share three lanes (`AB_CI_MAIN_LANES=3`); a lane is not work-conserving (ci-runners.md, "main's lanes"), and on
  Dec 21 stale in-progress runs held the lanes until they were cancelled by hand.
- A main run tests only its own diff and relies on its parent's run (`plan-base`, `relied-parent`). A cancelled or
  missing parent reads as "main is red", and then merge-rule holds every pull request (`main_green`).
- Nothing tests the combination before it is on main. Two pull requests that are each green can turn main red
  (#8291), and then everything waits for a fix and another wave.

What does not scale is the per-pull-request work on the main side: one push, one main run, one checkpoint and one
sweep of every open pull request for each merge, and a wave of new heads each time main moves under a red run.

## 2. GitHub's merge queue is not available here

`danswett/agent-bridge` is a public repository owned by a personal account. GitHub offers its merge queue (the
`merge_group` event and the "Require merge queue" rule) to organization-owned repositories only; the availability
statement Fable could find is GitHub's general-availability note of July 12, 2023, and GitHub's current documentation
pages state no plan or owner limit either way. The fleet checked this on the repository itself on Dec 17 (the Chief's
state, 08:42 PT: "merge queue unavailable on personal repo"), and the owner ruled "B (no queue)" then and on Dec 13.

So #8759 (slices 1 and 2 of #8282: the fast ring on `merge_group`, and the `merge-group` verdict) cannot be switched
on as the repository stands. Two routes are left, and the owner chooses (section 9, O1):

| | Route A: move the repository to an organization, finish #8282 | Route B: a landing train in main's merge step (this document) |
| --- | --- | --- |
| Works on this repository today | no | yes |
| What tests a batch | the fast ring, hosted Linux, about 4 minutes (#8759) | the pull request ring, on the batch as one tree on today's main (section 4, step 3) |
| Main after a batch | still needs its own full run; can still go red on Windows-only failures | already tested as one tree on the pull request ring; main's own run still follows until T8 |
| Cost outside CI | 350 files name `danswett/agent-bridge` (16 under `src/`) and 29 name its Pages host; both Apps and every self-hosted runner registration must be checked or redone; hosted concurrency follows the organization's plan, not the owner's | one ruleset for the train's branches; the merge step switched on |
| Built so far | slices 1 and 2, unmerged | the merge step, late carry, test-after-review and main borrowing runners are on main |
| Bisecting a red batch | GitHub's | ours (section 6) |

Recommendation: Route B. It needs no repository move, it tests what main will actually become, and it uses the merge
step that already holds the only merge token. Route A stays possible later; the `merge-group` command's member checks
in #8759 are the same checks the train needs, so slice T2 takes them from there. Until O1 is decided, #8759 should not
land: it adds a trigger and a verdict path nothing can exercise.

## 3. What must not change

- The verdict comes only from main's copy of merge-rule. Pull request code is never checked out, built or run by a job
  that holds a write token.
- `quality-gate` and `merge-rule` stay required on main, each on the pull request's exact head. Nothing posts a
  borrowed or copied status on a head (`quality/pr-result-reuse.md`).
- Receipts stay exact-head; `post-receipt --carry-from` is the only carry.
- "No job may hold both 'can merge' and 'can post merge-rule'" (merge-rule.yml). The train merges in the `merge` job
  and its checkpoint is posted by the `carry` job, as today.
- No pull request run is cancelled to make room. Re-runs are failed-jobs-only.

## 4. The train

One train runs at a time, in the merge step (`merge-step-v1`, environment `merge-step`, main's code, group
`merge-step`). Its state is on GitHub only: a branch, check runs and one comment per member.

1. **Pick.** Members are what the merge step picks today: open, into main, same repository, not a draft, `arm-check`
   says yes at an exact head. Oldest first, up to `K` (start at 8). A stack is one unit, entered by its top. Two parts
   of today's check move from the member to the train: main green (the train's own run answers it) and freshness (the
   batch is tested on today's main, so the age of a member's own run no longer matters).
2. **Build the candidate, through the API only.** For each member in order, the job asks GitHub to merge the member's
   exact head into a scratch ref at the candidate's tip, then writes a single-parent commit with that merge's tree and
   moves `landing/<main8>-<n>` to it. Each step therefore has the same parent and the same tree that GitHub's squash
   of that member onto main will produce. A member that conflicts is left out with a comment, and the batch goes on
   without it. No checkout, no build.
3. **Test the candidate.** The train opens a pull request from `landing/<name>` into main and the ordinary pull
   request ring tests it (ruled Dec 22 by the Chief and Engineering, in place of a run that imitates a push to main:
   `ci.yml` has about 60 conditions keyed to a push to main). `ci.yml` knows the candidate by its branch and the
   train's bot author together, never by a label, and skips only the wait for review receipts and the merge rule's
   static rules for it: its members already passed both at their own heads. `merge-rule` stays required and never
   succeeds on it, so it cannot be merged; the train closes it after the verdict. It is left out of the counts, the
   merge-rule sweeps and "pull request zero". Release, signing and publishing do not run for a pull request.

   What the candidate's run trusts: as for any same-repository pull request, its workflow files come from the
   tested merge, so a member that changes `.github/workflows` changes the run that tests its batch. That is the
   exposure the member's own pull request run already has, and less: a member is here only after both reviews and
   `merge-rule` passed at its head, and workflows are sensitive paths. The run holds a pull request's token and
   secrets, not the merge token. The verdict is read and acted on by main's code in the merge step, never by the
   candidate's. Main's own push run still follows each batch (below); T8, which would drop it, must not apply to
   a batch that changes a workflow, an action or the Quality tool.
4. **Land.** When the candidate's pull request is green (`landing-verdict`), the job squash-merges each member in
   order with `expectedHeadOid`. Green is the result the merge rule requires of any pull request, read for the
   candidate: every `ci.yml` pull request run of the candidate's tip is finished, and both of that workflow's summing
   checks, `quality-gate` and `app-gate`, succeeded in those runs. `quality-gate` does not cover the app's packaging
   and tests (the `app-pack` and `app` jobs of the `main_green` list); `app-gate` does, with the plan's selection and
   the Arm64 waiver, so neither alone is green. The result is bound to the run, not to "the latest check": a re-run
   keeps the earlier attempt's gates in view until the new attempt makes its own, so while any run of the tip is
   unfinished the verdict is pending, every run must have made both gates itself (a run that finished with no jobs is
   red whatever an older run's gates say), and the runs are read
   again after the gates (a run or attempt that changed in between is pending). Before each
   merge it reads main's head and requires its tree to equal the candidate's tree at the step before. That is the
   base fence auto-arm lacks today ("no base-sha fence exists", auto-arm.yml). A member whose head moved, or a main
   that moved, stops the landing there. Before the first merge it also requires the tree the ring tested (the
   candidate pull request's merge with main) to equal the candidate's tip tree; if main moved, the batch is tested
   again.

   This fence is a read and then a write, not one atomic step: GitHub's merge call takes an expected head, not an
   expected base. So the train does not prevent main moving in that window; it narrows it and detects it. The merge
   step is the only automation that merges into main and runs one at a time (group `merge-step`), which leaves an
   admin merge or a direct push by the owner as the only writer that can race it.

   What that race does: a member can land on a main the candidate was not built on, so main then holds a
   combination nothing tested. That is already on main when step 5 sees it. The train then stops and records no
   checkpoint for the batch, and main's own push run tests that tree after the fact, exactly as it tests every
   merge today. So with squash landing the train's claim is this and no more: a batch that lands with no outside
   write in the window is the tree that was tested; one that was raced is found and is treated as an ordinary,
   untested merge. It is not a guarantee that main never holds an untested tree. Only a fast-forward of main to the
   candidate's tip gives that, because GitHub refuses it unless main is still the candidate's base; that is a
   ruleset change and a different record on each pull request, and is the owner's choice (O6). T8 (main accepting
   the candidate's run) depends on this: it may rely on the candidate only where step 5 found the trees equal.
5. **Check.** After the last merge, main's tree must equal the candidate's. If it does, the `carry` job posts the
   checkpoint for the batch's last commit and the next train starts. If it does not (an admin merge raced it, or a
   landing stopped part way), main is left to its ordinary push run, exactly as today, and the train waits for that.
6. **Clean up.** The branch is deleted. A comment on each member names the batch, the candidate and the run.

Main's own push runs: a batch lands inside a minute, so burst coalescing leaves one run for it. Phase 1 lets that run
go ahead as the proof that the train's result matches. Slice T8 lets main accept the candidate's run for an identical
tree, under the existing trust boundary and only with Quality's written agreement.

Runs on a main that was red: a member whose own CI failed only because main was red still needs a green
`quality-gate` on its head. Slice T7 has the merge step do the close-and-reopen refresh of #8560 for those heads (same
head, receipts kept), a bounded number in flight. That is the automatic form of today's waves, with no new heads.

## 5. Numbers

`W` is the candidate run's wall time, `K` the batch size, one train at a time.

| | Today | Train, W = 38 min (Dec 17 main median) | Train, W = 15 min (compute plus a short queue) |
| --- | --- | --- | --- |
| Batches a day | none | about 36 | about 90 |
| Merges a day at K = 8 | about 120 | about 290 | about 720 |
| Merges a day at K = 15 | | about 540 | about 1,350 |
| Main-side runs per merge | 1 push run (about half are coalesced) | 1/K | 1/K |
| Wait from "ready to land" to merged, median | minutes when main is green; hours when it is red or a wave is needed | about 1.5 W, about an hour | about 25 minutes |

This does not reach five-minute merges: a merge now waits for a run that tests the batch. It trades the best-case wait
for a bounded one and takes main's red spells out of the path. The five-minute target needs `W` near five minutes,
which is the rings work (validation-rings-and-release-train.md), not this document.

A batch fails if any member breaks the combination or a job flakes. With an independent failure chance `f` per member,
a batch of `K` passes with chance `(1-f)^K`: at `f` = 2%, 85% for 8 and 74% for 15; at 5%, 66% and 46%. `f` is not
measured. Shadow mode does not measure it, since it tests nothing (section 8); it is read from the first batches under
`on`, at a small `K`, before `K` is raised.

Runners: the candidate's run is one more pull request run on the pull request pools, one at a time. Main's push runs
drop from one per merge to one per batch, on the main pools. Until T8 that run still follows each batch, so `W` for a
merge is the candidate's run alone, but main's lanes are still used once per batch. With one train at a time a stale
run can hold at most the train, and the train has a deadline (section 6), so the three lanes and the hand-cancelling
of stale main runs are not needed once T8 lands.

## 6. Failure and bisect

- **A job fails.** The train re-runs the failed jobs once (failed-only). If that is green, it lands.
- **Still red.** The batch is split in two halves in the same order; the first half becomes the next candidate. A red
  single member is ejected with a comment naming the run, and is not picked again until its head or main changes.
  Worst case is about log2(K) extra runs per bad member.
- **Main moves under the train** (an admin merge, or a `fixes-main` landing ahead of it). The candidate is void. The
  train cancels its own candidate run (not a pull request's run) and rebuilds.
- **A member's head moves, or it loses merge-rule success.** That member is dropped. A drop before the test starts
  rebuilds the candidate. A drop after it stops the landing at that member (step 4).
- **No verdict by the deadline** (start at 90 minutes). The candidate is void, the run is cancelled, and the same
  members are retried once before the train reports itself stuck.
- **GitHub cannot be read, or a merge call fails.** Fail closed: nothing more is merged, and the branch stays for the
  next run to resume or delete.
- **Main is red anyway** (a flake the candidate did not hit, or an outside dependency such as the Dec 21 package
  advisory). `revert-culprit` works as today, with the batch as the culprit set. A train does not start on a red main
  unless every member is labelled `fixes-main`.

## 7. Where it runs, what happens when that node leaves, where its state lives

It runs in GitHub Actions, in main's merge job, on hosted runners. A runner lost in the middle of a train leaves a
`landing/**` branch and possibly a partly landed batch. The next run reads the branch, main's head and each member's
state from GitHub and either resumes (the trees still line up) or deletes the branch and starts again. No fleet
machine, script or session holds state, and no fleet `.ps1` is added or changed.

## 8. Rollout and the off switch

One repository variable, `LANDING_TRAIN`, read on every run and set by the Chief: unset or `off` (today's behaviour,
nothing built), `shadow`, `on`.

- `shadow`: a dry run (the Chief and Engineering, Dec 22). The train only plans: it writes the batch it would build
  to the job summary, and names any open candidate without touching it. It writes nothing to GitHub: no branch, not
  even the scratch branch, no pull request opened or closed, no merge, and it fetches nothing in the merge job. So it
  shows batch sizes and who would be in them, and nothing else: `W`, `f`, conflicts per batch and tree equality are
  first seen under `on`. Naming members of one batch that change the same paths is a later slice.
- `on`: requires `MERGE_STEP=on` (auto-arm already stands down then). `K` and the deadline are variables.
- Off again: set `LANDING_TRAIN=off`. A train in flight finishes its current merge call and stops, the branch is
  deleted on the next run, and the merge step returns to one pull request a run.

What stops when it is on:

- Quality's lead stops the merge-main waves, the hand landing of green pull requests, and re-arming after refreshes.
  Quality keeps the reads, the receipts and the rulings.
- The Chief's watcher stops the push-pause calls, the "waves of 15 every 10 minutes" pacing, watching main's lanes and
  cancelling stale main runs. It keeps reporting runner numbers.
- The freshness rule stays unset (`FRESHNESS_RULE`): the train tests on the main it lands on, which is the strict end
  that stacked-layer-ci.md, D3, said needed "a serial lane or a merge queue".

## 9. Decisions for the owner (nothing here is changed by a slice)

- O1: Route A or Route B (section 2). DECIDED, owner, Dec 22 00:04 PT, relayed by the Chief: Route B only, no move to an
  organization.
- O2: a ruleset for `landing/**`: only the automation App may create, update or delete these branches. Without it the
  train stays in `shadow` at most.
- O3: `MERGE_STEP=on`. Its open preconditions are unchanged by this design: the `merge-step` environment holds no
  secret yet and the repository-level copy of the App key remains (#9097). #8560 has merged (Dec 22).
- O4: required checks on main do not change in any phase.
- O5: #8759: hold it unmerged unless Route A is chosen.
- O6: how much `on` must guarantee. DECIDED, owner, Dec 22 08:38 PT, relayed by the Chief: squash landing is
  accepted for `on`. With squash landing, an admin merge or the owner's direct push
  in the window of one call can put an untested combination on main; it is found afterwards and tested by main's own
  run, as every merge is today (section 4, step 4). To rule that out, land a batch by fast-forwarding main to the
  tested candidate: the only atomic form. It needs the automation App allowed to update main without a pull request,
  and members would show as closed with a comment naming their commit, not as merged. The fast-forward stays an
  option, to be decided from two counts under `on`, kept apart: landings that stopped before a merge because main had
  moved (nothing untested reached main), and races: a squash whose own commit, as GitHub returned it, has both a
  parent that is not the expected one (main as the candidate was built on, or the squash before it) and a tree that
  is not the candidate's at that step (an untested tree did reach main). The second is the race this decision is
  about. Two other misses stop the train and are reported apart from both counts: a squash on the expected parent
  whose tree is not the candidate's (GitHub's squash differs from the candidate's, section 11; no outside write), and
  a main that some other write advanced after a squash that did land the expected tree, found by the same check on
  live main.
- For the Chief, not the owner: the variable `AB_LANDING_TRAIN_LOGIN` (#9377) names the train's bot login. It must be
  the automation App's bot, never a person's login.

## 10. Slices (each its own pull request; workflows and the Quality tool are sensitive, 400 soft)

| Slice | What | Needs |
| --- | --- | --- |
| T1 | this document, and the status updates in stacked-layer-ci.md | |
| T2 | `landing-plan`: picks members and order from a snapshot, pure, with the member checks from #8759; prints in `shadow` | T1 |
| T3 | the candidate builder (API only), conflict ejection, branch clean-up. It writes a scratch branch even without publishing, so `shadow` never runs it: that mode stops at `landing-plan` | T2 |
| T4 | `ci.yml`: the candidate's pull request (branch `landing/**` and the train's bot author) skips the receipt wait and the merge rule's static rules (#9377) | T3 |
| T5a | `landing-verdict`: the ring's answer for a candidate (#9493) | T4 |
| T5b | `landing-land`: both tree checks, landing, the after-check; in two pull requests, the first a no-change extraction from the merge step | T5a |
| T5c | `landing-train`: the candidate's pull request opened and closed, halving after a red batch; then the merge job's step for it and candidates left out of the merge step's list. The step can run in `shadow` from here | T5b |
| T5d | the deadline, comments on members, candidates left out of sweeps and counts. `on` waits for this slice as well as O2 and O3: without the deadline a candidate with no verdict holds the only train (section 6), and live candidates would be in the ordinary sweeps and counts | T5c |
| T6 | the batch checkpoint in `carry`; one train a run in place of one pull request a run | T5d |
| T7 | refresh of heads whose run failed on a red main. #8560 (merged) refreshes only heads refused for staleness alone, and only when `FRESHNESS_RULE` and `FRESHNESS_REFRESH` are both `on`; section 8 leaves `FRESHNESS_RULE` unset. T7 can reuse its mechanism but needs its own trigger: a run that failed because main was red | #8560 |
| T8 | main accepts the candidate's run for an identical tree | Quality's written agreement (`quality/pr-result-reuse.md`) |
| T9 | runbooks and rules: waves, push-pause and the lanes retire; `quality/README.md` and AGENTS.md record the train | T5d |

## 11. Open points

- Answered Dec 22: the candidate is not run as a push to main, so it gets the pull request ring's runner routing
  and caches, and nothing about who can write main's caches changes. The cost is that main's own push run still
  follows every batch until T8.
- Whether GitHub's squash of a stack's top always yields the tree the candidate built. Step 5 detects a mismatch; it
  does not prevent one.
- The merge call has no "expected base" argument, so the fence in step 4 is a read then a write (step 4 and O6).
  A landing that stops there says so in the job summary; shadow mode cannot count it.
- `revert-culprit` has not been checked against a run that covers several commits (ci-runners.md says so today).
