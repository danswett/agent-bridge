# Merge rule capacity: why runs wait for hours, and two ways to fix it

Status: proposed, design only (R8b, Nov 23, 2026 PT). No code, workflow change, variable or deployment is made
or authorized by this document. Sensitive: the merge gate; two independent model families through Quality.

Part of https://github.com/danswett/agent-bridge/issues/4104.

Historical baseline: workflow behavior, budgets, PR states and measurements below describe the Nov 23 snapshot,
not today's main. Sources are the [workflow](https://github.com/danswett/agent-bridge/blob/b2cd638e790aee22475ecfd52d3f30e653ab9231/.github/workflows/merge-rule.yml),
[evaluator](https://github.com/danswett/agent-bridge/blob/b2cd638e790aee22475ecfd52d3f30e653ab9231/tools/AgentBridge.Quality/MergeRuleCommand.cs)
and [quality guide](https://github.com/danswett/agent-bridge/blob/b2cd638e790aee22475ecfd52d3f30e653ab9231/quality/README.md)
section 4.9 at the original proposal head, and Actions data read on Nov 23 (the runs and jobs
APIs, read only). **Measured** below means the original author read that data in the Nov 23 session. **Quoted** means the figure comes
from R8b's brief, which cites the 18eaece1 write-up (`merge-rule-triggers-proposal.md`) and P0; that file could not
be read from this session, so its figures are quoted and not re-derived.
The concurrency argument was corrected Dec 7, 2026 PT; no historical counts were remeasured.

The [Dec 9 publication-barrier design](merge-rule-publication-barrier.md) specifies
Engineering's per-SHA publication-job recovery boundary and accepted old-head
cancellation residual. It is design only, not a shipped replacement for the
global lock or new measurements of this historical baseline.

## Completed-only trigger update

The [completed-only slice](https://github.com/danswett/agent-bridge/issues/6326) deliberately
removes PR-head workflow starts, superseding this historical proposal's recommendation to
preserve rerun-start invalidation. It does **not** prove equivalent invalidation: an earlier
success may stand until completion or another admitted event/backstop. Main CI starts were
already excluded by the current workflow; completions, required-check logic and head binding
remain. The [quality guide](../../quality/README.md) records the current event-latency residual
and evidence for retaining all 11 workflow inputs and the shared writer lock. No deployed
savings, safe per-head publication fence or preservation of start-time revocation is claimed.

## What happened

Between 02:00 and 03:20 PT on Nov 23, 869 `Merge rule` runs were created: 322 skipped, 476 cancelled, 49 succeeded,
21 failed, 1 needed action (**measured**, about 650 an hour; the write-up gives 440 to 770 an hour, **quoted**). The
`evaluate` job has a job-level `timeout-minutes: 10`, which is correct, but it counts from the moment a runner
starts the job. These jobs were **queued**, not running: jobs show `created = started`, an empty runner and zero
steps for hours (run 45152169244: created 02:55:12 PT, cancelled 05:08:20 PT, never started). Others waited and then ran
for 27 to 31 seconds (run 45152099996: job created 02:00:21 PT, started 03:29:02 PT, succeeded). 122 of the 869 lasted
over 15 minutes; successful runs waited 84 to 97 minutes, the oldest cancelled run 188 (**measured**). A run
created at 01:12 PT had waited 56 minutes, so the backlog was already there.

Cause: `evaluate` sits in one concurrency group for every run, `merge-rule`, with `cancel-in-progress: false` and
`queue: max` (workflow lines 149 to 152). `queue: max` keeps up to 100 jobs waiting, in order, one served at a
time. The roughly 650 workflow creations an hour are not admitted evaluator demand: filtering, cancellation and
admission coalescing can remove work before it reaches this lock. The roughly 100 jobs an hour implied by
35 seconds each (**quoted**; queued successes finished about a minute apart, **measured**) is a service-rate
estimate, not a measured sustained capacity. The observed waits establish congestion, but these figures do not
establish that admitted demand exceeds service capacity or that the queue must keep growing. Waiting jobs can
still run after a newer event has made them obsolete. About 25 queued runs were then cancelled at
05:06 to 05:08 PT, one a second; who or what did that is not known.

Where one job's 27 to 31 seconds go (**measured**, two runs): set up and tear down about 3, checkout 4,
`setup-dotnet` 1, restore the built evaluator 0 and **Build main's evaluator 6 to 7** (the build step ran;
that alone does not establish a cache miss), mint the App token 1, **Judge and post 10 to 12**.

## What the single group protects

The workflow comment says it: one group for every writer, "no two evaluations read main's CI and post on the same
head at once, so an older read of main can never land after a newer verdict (a red main can't be overwritten by a run
that saw it green)". Concretely:

1. **An older main read never lands after a newer verdict.** The evaluator reads main's CI state once at the start
   of an evaluation (`session.Main`) and posts later. Two evaluations of the same head in parallel could post out of
   order. Before posting, the evaluator re-reads each *pull request* (labels, receipts, checks) so a newer
   pull-request-level verdict is not overwritten, but it does **not** re-read main there (`Reread` fetches the pull
   request only). So the ordering of main reads rests on the lock, not on the evaluator.
2. **Main-red sweeps against per-head runs.** A scoped run that finds main not green widens to every open pull
   request, because a run for another head may have been displaced (GitHub keeps one waiting run per group) and its
   success, posted while main was green, must not stand while main is red. Sweeps (main's CI starting and finishing,
   the 30-minute schedule, dispatch, and every run when `FLEET_MERGERULE` is `off`) judge every open pull request.
   Sweeps and per-head runs therefore write to the same heads, and share the lock.
3. **Admission already coalesces.** The workflow-level group (`merge-rule-admit-v2-...`) keys a run by pull request
   number or head sha, or `backstop`, `dispatch`, `sweep`, so duplicates collapse to one running and one waiting per
   key. A synchronize event can cancel its PR's earlier workflow, not just an unstarted admission. The job-level
   lock is the second, global stage; it does not prevent enclosing workflow cancellation.

## Option 1: per-key groups, conditional on a safe publication boundary

**Not safe as a workflow-only change.** The original candidate replaces the global job-level group with one
per admission key (PR number or head sha, plus separate sweep kinds):

```yaml
concurrency:
  group: merge-rule-judge-${{ <the expression that follows "merge-rule-admit-v2-" above, unchanged> }}
  cancel-in-progress: false
```

and **no `queue: max`**. Per key, this job-level group admits at most one running job and one waiting; a newer
arrival replaces the waiting one. Its `cancel-in-progress: false` only prevents this group from cancelling the
running job. It does not protect the enclosing workflow: in the baseline, a `pull_request_target/synchronize`
event can cancel a previous workflow in the same PR-number admission group while its judge is already posting.
A cancellation-safe admission/publication design is therefore a prerequisite, not a property of this snippet.

The copied expression creates distinct `merge-rule-judge-sweep`, `merge-rule-judge-backstop` and
`merge-rule-judge-dispatch` groups. Each serializes only its own key, not the other sweep kinds or scoped writers,
although every sweep can write every open head. Schedule and dispatch branches precede the `FLEET_MERGERULE=off`
branch, so even off-mode does not collapse all events into one group. One shared sweep key would reduce sweep
overlap, but would not serialize a scoped writer against a sweep. A PR-number key and a SHA key can also target
the same commit; an admission key is not a same-head publication lock.

Capacity: independent preparation could run in parallel and obsolete waiting jobs could be dropped. Total judge
work is not bounded only by distinct heads: separate keys, sweep fan-out and red-main widening still consume the
shared API budget. No throughput gain is established until safe publication and that work are measured together.

**What it breaks.** Removing the shared writer lock loses ordering 1. A main reread immediately before posting
does not close the gap: writer A rereads green main and pauses before its status POST; main turns red; writer B
rereads red and posts failure on head X; A resumes and posts success on X. Every reread was fresh at the time, yet
an older success overwrites the newer failure. Rechecking only when a read differs cannot detect a change after
the last read. A lock taken only when main is red also misses A, which read green.

**Required boundary before changing groups.** Every writer of a given head, including all sweep kinds, scoped
paths, widened runs and off-mode, must share serialization covering the final main read, fresh PR facts,
re-evaluation and completion of the status write. A snapshot read before acquiring that boundary is not enough.
Keep the existing global writer lock until an implementation proves this property; a per-head replacement must
identify the same commit across PR/SHA keys and make sweeps acquire the same boundary for each head. A genuinely
atomic version-fenced publisher is an alternative only with a proof that a stale POST cannot become authoritative;
a separate generation check followed by an ordinary status POST is still a check/write race.

This boundary prevents competing writers from reversing verdict order; it does not make main's CI and a GitHub
status POST one atomic operation. Do not claim instantaneous invalidation when main changes. The implementation
must also prove cancellation cannot release writer ownership while an in-flight POST can still land, or allow a
cancelled writer to publish after its successor. No new lock service, machine or persistent state is chosen here.

Before any implementation removes serialization, add deterministic fake interleaving regressions: pause A after
its final green read, let B attempt a red failure on the same head, then resume A; show B cannot publish ahead of
A and be overwritten (or that a genuinely atomic fence rejects A). Exercise scoped/scoped and scoped/sweep
writers, every sweep kind and off-mode, plus workflow cancellation during publication. These are future acceptance
tests, not tests run or behavior shipped by this documentation-only PR.

## Option 2: do less work per run, no group change

Keep the global lock and shorten what each run does. (Superseded Dec 14 by the shipped (C) below: the key is now
main's sha, by Engineering's condition.) The evaluator is already cached in `merge-rule.yml`, keyed on
the build inputs (a key on main's sha would be worse: it would miss on every merge to main). So the cache is not
the lever. R8b's figure is about 33 seconds a run, of which the **judge step is about 22 seconds** (GitHub reads
for each pull request); 205e98bd is profiling it, and its numbers are the basis for this option, not mine.

For the record, the two runs I sampled show a different split: judge 10 to 12 seconds, and a "Build main's
evaluator" step of 6 to 7 seconds that ran. Its condition is `FLEET_MERGERULE=off` OR a cache-hit output other
than `true`; off-mode skips cache restoration and builds regardless of cache state. The runs are few and the
judge time depends on how many pull requests and checks are open, so I do not set them against 205e98bd's profile;
neither the mode nor independent cache-hit evidence is established here, so neither run proves a cache miss.

**Shipped Dec 14, 2026 (the interim (C), Chief and Engineering ruling), global lock kept.** Measured that day on
12 runs: a locked job took 24 to 39 s (checkout 3 to 7, `setup-dotnet` 4 to 13, cache 0 to 2, mint 0 to 1, judge 8
to 13) while runs waited 36 to 75 minutes. The evaluate job now checks out only `quality/` from main
(sparse), and on a cache hit runs a self-contained evaluator with no .NET install; a miss checks out main's whole
tree, installs .NET and publishes it. Engineering's condition overrides the key argument above: the key is main's
exact sha plus the rules' hash, so a pull request can never change how it is judged; the cost is one build (about
20 s) per main commit. A head lock stays off until the publication barrier (A) lands
([publication barrier](merge-rule-publication-barrier.md)).

Thirty-two runs created Dec 7 have stayed `queued` since. The API refuses to cancel them (HTTP 409 "Cannot cancel a
workflow run that has not been queued yet", force-cancel too) or delete them (HTTP 403); removing them needs a
GitHub support ticket (SRE, Dec 14).

What this option can reach depends on the profile: the judge's GitHub reads are the part to cut (fewer or batched
reads, skipping heads whose inputs have not changed). A verdict cache keyed by main's sha, the newest CI run's
state and the head would touch ordering 1 too (a cached verdict is an old read of main), so it must be validated
inside the same final read/re-evaluate/write boundary described in Option 1, not trusted after a standalone
reread. 205e98bd's profile is quoted from R8b's relay, not re-derived here: the judge step is about 22 seconds.
[PR 4022](https://github.com/danswett/agent-bridge/pull/4022) estimates a reduction from about 12 to about 4
GraphQL points for a **non-widened scoped run**. At the historical 1,000-point hourly budget, about 250 such runs
an hour is an API-budget ceiling assuming no other reads, not throughput through the serial lock. Its estimated
8-second scoped-path saving was not measured wall-time improvement; `--all` and red-main widening are unchanged.
Neither that budget ceiling nor the workflow-creation rate establishes whether Option 2 can drain the queue.
Measure admitted evaluator demand after filtering/coalescing, total serial service time and the mix of scoped,
widened and full-run API costs separately. The brief's earlier 5 to 10 times is not derived here. The runs that
sat in progress for hours were runs that never started (jobs queued, no runner), as described above.

## The historical GraphQL budget: proposed limits on full judgements

The token's budget is 1,000 GraphQL points an hour for the repository, shared by every workflow. One **full**
(`--all`) judgement costs about 115 points (R8b, quoted), so at most about 8 an hour fit even if nothing else
reads. **Proposed constraint, not enacted by this note:** reserve full judgements for changes to effective main
evidence (including completion and rerun-start invalidation), changes to red-main exemptions, and the 30-minute
backstop or manual dispatch. Other events would remain **scoped** to their heads without widening; enforcing that
constraint requires separate work. Completion-only triggers are not sufficient: starting a rerun can change which
main evidence the evaluator selects, as described below. PR 4022 only makes non-widened scoped runs cheaper and
does not enact this restriction.

### Last 24 hours (Nov 22 06:28 PT to Nov 23 06:28 PT), runs API counts

#4016 (the trigger cut) merged at 06:20:10 PT on Nov 23, so this window is almost entirely **before** the cut. The
first post-cut runs had not finished when I read (0 successes created after 06:20:10 PT), so there is no post-cut
measurement yet. #4022 is open, not merged.

| Event | Executed (success + failure) | Skipped / cancelled | Scope on Nov 23 main |
|---|---|---|---|
| `pull_request_target` | 273 | 0 / 138 | scoped `--pr` |
| `status` | 195 | 2,428 / 117 | scoped `--sha` (the App's own `merge-rule` statuses skip) |
| `workflow_run` | 1,172 | 1,067 / 2,378 | scoped `--sha` for a non-main head; **full** for CI's push run on main |
| `check_suite` | 60 | 0 / 138 | scoped `--sha`; a run on main skips |
| `schedule` | 3 | 0 / 0 | full (a backstop; 3 ran against 48 timer slots, so GitHub is dropping or delaying them) |
| `workflow_dispatch` | 0 | 0 / 0 | full |

How to read it: the counts are filtered runs-API totals and the filtered totals for one event can overlap
(workflow_run skipped + cancelled + success + failure exceeds its unfiltered total, which looks capped), so treat
them as approximate. The runs API does not record the scope, and this token cannot read the job logs (they came
back as a 100-character error), so the scope column is **from the workflow code on main, not from logs**. The
run's branch field is `main` for status, check_suite and workflow_run runs whatever they judged, so it can't
split full from scoped either.

Executed runs total 1,703 in 24 hours, about 71 an hour. If every execution were a non-widened scoped run,
12 points each (R8b, quoted) would imply about 850 points an hour, or about 285 at PR 4022's estimated 4 points.
These are hypothetical all-scoped costs, not measured consumption or a forecast: the split between full,
widened and non-widened scoped executions inside those 1,703 is unmeasured, and other reads share the budget.

### Which events still start `--all` after #4016

1. **CI's push run on main, on both `in_progress` and `completed`.** The `workflow_run` list now keeps CI, and
   admission lets only CI's push run on main through for the main branch, which sweeps. CI push runs on main
   were **105** in 24 hours (4.4 an hour, exact from the workflow's runs API). Both the start and the finish
   trigger: one start and one finish per run would imply about 8.8 full judgements an hour, about **1,000 points
   an hour** at the quoted 115 points each, before coalescing and excluding rerun attempts. This is not measured
   consumption or an upper bound on demand including reruns.

   **Keep rerun-start invalidation.** The pinned evaluator's `CompletedMain` selects each named job's latest
   attempt and passes over a run with unfinished required jobs; `ReadMain` chooses the newest usable evidence.
   If the selected green run is rerun, its unfinished latest required-job attempts can make it unusable and
   expose an older red run (or leave no usable evidence, which fails closed). Dropping every `in_progress`
   trigger could leave earlier success statuses standing until completion or another event. A new unfinished
   run may leave the selected evidence unchanged, but that does not make every start redundant. Preserve the
   rerun-start trigger or prove an equivalent invalidation event before cutting any starts; `requested` is not
   equivalent because it is not emitted for reruns, as the pinned workflow notes. No 50-percent saving is
   established: savings depend on demonstrably redundant starts, rerun frequency and admission coalescing.
2. **The 30-minute cron and manual dispatch:** the cron has 2 slots an hour, about 230 points an hour at most
   (115 each); dispatch is manual.
3. **Any scoped run when main is not green.** The evaluator widens a scoped run to every open pull request when
   main's state is not success (`MergeRuleCommand.cs`, "judging every open pull request"). So while main is red
   or pending, **every** pull-request, status and check-suite event costs a full judgement, whatever the
   workflow says. This is the path by which non-main-push events still go `--all`, and it is not closed by
   #4016. PR 4022's description explicitly leaves both `--all` and red-main widening unchanged; the light-list
   optimization and roughly 4-point estimate apply only to non-widened scoped runs. Making widening cheaper
   requires separate work, not an expected benefit of PR 4022.
4. **`FLEET_MERGERULE=off`:** every event sweeps. Not the normal state.

So, yes: events other than a main CI completion still start `--all`, through items 1's start event and 3's
widening. Suppressing only starts proved redundant while preserving rerun-start invalidation, and making
widening cheaper, are separate candidate reductions; PR 4022 does neither. Before a trigger cut, deterministic
fixtures must show a selected green run rerunning over older red evidence invalidates earlier successes at start,
without waiting for completion, and distinguish a new unfinished run that leaves selected evidence unchanged.
These are future implementation tests, not tests run by this note. Fewer API points do not by themselves
establish whether API budget or serial lock throughput binds. Post-cut measurements must compare admitted demand
with measured service capacity and weighted API consumption before concluding whether Option 2 suffices or
Option 1 is needed.

## Recommendation

Prefer measured Option 2 reductions while retaining the shared global writer lock. Option 1 remains conditional
on the shared same-head publication boundary (or a proven atomic fence), cancellation safety and deterministic
interleaving tests above; a main reread alone is insufficient. Preserve rerun-start invalidation; a completion-only
trigger cut is not safe without a proven equivalent. Revalidate this historical proposal against current main
before implementing it. Do not remove `queue: max` or replace the global group on the strength of this note.
Do not use `cancel-in-progress: true` on `evaluate`: it can cancel a job after it has begun posting, and job-level
`false` alone does not protect against enclosing workflow cancellation.

## Rollback

In the baseline, `FLEET_MERGERULE=off` (a repository variable, read on every run) selects the 45-second settle,
a build of main's evaluator and every admitted run sweeping every pull request. Its shared writer serialization
comes from the existing global job lock, not the admission expression. Off-mode cannot restore a lock removed by
Option 1 and could amplify concurrent full sweeps instead. Restoring that lock requires a reviewed workflow
revert or a separately proven safe rollback design before rollout. The variable is not a capacity remedy or
authority to change settings. No variable, workflow or deployment is changed here.

## The 24 hours after the cut

Not available yet. The baseline is the measured section above. After the change, read the same way (the runs API
with a `created` window, then the jobs API): runs created an hour, skipped, cancelled and succeeded; job wait from
`created_at` to the first step; the longest queue; any run with a wait over 10 minutes; and any mass cancellation.
Also distinguish workflow creations from evaluator jobs admitted after filtering and coalescing; measure total
serial service time and API points separately for non-widened scoped runs, widened runs and full sweeps. Do not
infer admitted demand from workflow creations or lock throughput from a GraphQL-budget ceiling.
A suggested bar, to be agreed with Quality: the 95th percentile of job wait under 5 minutes.
