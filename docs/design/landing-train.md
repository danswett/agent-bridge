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
| What tests a batch | the fast ring, hosted Linux, about 4 minutes (#8759) | the same jobs main's push run would run for the batch |
| Main after a batch | still needs its own full run; can still go red on Windows-only failures | already tested as one tree |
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
3. **Test the candidate.** The push to `landing/**` starts CI on the candidate as if it were a push to main from the
   candidate's base: the same plan (`plan --main-push`), jobs, runner pools and `plan-base` record. Release, signing
   and publishing stay keyed to `refs/heads/main` and do not run.
4. **Land.** When the candidate's named jobs are green (the `main_green` list, read from the API as GitHub Actions'
   check runs at their latest attempt), the job squash-merges each member in order with `expectedHeadOid`. Before each
   merge it reads main's head and requires its tree to equal the candidate's tree at the step before. That is the
   base fence auto-arm lacks today ("no base-sha fence exists", auto-arm.yml). A member whose head moved, or a main
   that moved, stops the landing there.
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
measured. Shadow mode (section 8) measures it before `K` is raised.

Runners: the candidate's run takes the place of main's push runs, on the main pools, one at a time; it is not
added to them. Pull request runs are untouched. With one train at a time, a stale run can hold at most the train, and
the train has a deadline (section 6), so the three lanes and the hand-cancelling of stale main runs are not needed
once T8 lands.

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

- `shadow`: the train picks, builds and tests candidates and writes what it would have landed to the job summary. It
  merges nothing and deletes its branch. It measures `W`, `f`, conflicts per batch and how often main's tree after the
  real merges equals the candidate's. At least a day, and at least 30 batches.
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

- O1: Route A or Route B (section 2). Recommended: B.
- O2: a ruleset for `landing/**`: only the automation App may create, update or delete these branches. Without it the
  train stays in `shadow` at most.
- O3: `MERGE_STEP=on`. Its open preconditions are unchanged by this design: the `merge-step` environment holds no
  secret yet and the repository-level copy of the App key remains (#9097), and #8560 is unmerged.
- O4: required checks on main do not change in any phase.
- O5: #8759: hold it unmerged unless Route A is chosen.

## 10. Slices (each its own pull request; workflows and the Quality tool are sensitive, 400 soft)

| Slice | What | Needs |
| --- | --- | --- |
| T1 | this document, and the status updates in stacked-layer-ci.md | |
| T2 | `landing-plan`: picks members and order from a snapshot, pure, with the member checks from #8759; prints in `shadow` | T1 |
| T3 | the candidate builder (API only), conflict ejection, branch clean-up; `shadow` only | T2 |
| T4 | `ci.yml`: a `landing/**` push plans and runs as a main push from the candidate's base; its own concurrency group | T3 |
| T5 | the verdict, the tree fence, landing, the after-check and bisect; `on` | T4, O2, O3 |
| T6 | the batch checkpoint in `carry`; one train a run in place of one pull request a run | T5 |
| T7 | refresh of heads whose run failed on a red main (extends #8560) | #8560 |
| T8 | main accepts the candidate's run for an identical tree | Quality's written agreement (`quality/pr-result-reuse.md`) |
| T9 | runbooks and rules: waves, push-pause and the lanes retire; `quality/README.md` and AGENTS.md record the train | T5 |

## 11. Open points

- Whether a run started by an App's push to `landing/**` gets the same runner routing and caches as a main push
  without widening who can write main's caches. T4 must answer this before any code.
- Whether GitHub's squash of a stack's top always yields the tree the candidate built. Step 5 detects a mismatch; it
  does not prevent one.
- The merge call has no "expected base" argument, so the fence in step 4 is a read then a write. The window is the
  time of one API call, and step 5 catches what gets through.
- `revert-culprit` has not been checked against a run that covers several commits (ci-runners.md says so today).
