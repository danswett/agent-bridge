# Merge rule: per-SHA publication-job recovery barrier

Status: design only, Dec 9, 2026 PT. No workflow, evaluator, setting, permission,
credential or deployment changes. This note specifies the concurrency code slice;
it does not authorize rollout or claim that the barrier exists.

Part of https://github.com/danswett/agent-bridge/issues/6326 and
https://github.com/danswett/agent-bridge/issues/4104.

Source baseline: [f7efb3a51a784cb5f60005e1d104d25364cb9c3a](https://github.com/danswett/agent-bridge/commit/f7efb3a51a784cb5f60005e1d104d25364cb9c3a).

## Scope and current behavior

The [completed-only trigger slice](https://github.com/danswett/agent-bridge/pull/6333)
landed separately. Retain all required workflow inputs, current eligibility filters,
admission coalescing, main-only checkout/build, App-only status publication,
required checks and worst-verdict aggregation. Earlier success can stand until a
workflow completes or another admitted event/backstop runs; this design does not
restore start-time invalidation or claim measured trigger savings.

Today [merge-rule.yml](../../.github/workflows/merge-rule.yml) holds the global
`merge-rule` job lock throughout evaluation. In
[MergeRuleCommand](../../tools/AgentBridge.Quality/MergeRuleCommand.cs), a scoped
writer can promote itself into an all-head recovery drain. Generation invalidation
and sweep markers are shared state; its final main probe, PR revalidation and
status POST are not an atomic operation. A PR-number key and a SHA key can name
the same commit. Giving each admission key a lock therefore does not exclude
competing recovery writers, even when both reread main immediately before posting.
See the [earlier capacity analysis](merge-rule-capacity.md#option-1-per-key-groups-conditional-on-a-safe-publication-boundary).

Engineering's bounded ruling accepts one publication-job barrier per SHA,
including promoted recovery writers. Unrelated SHAs may evaluate and publish in
parallel. Global ordering remains for shared generation/sweep bookkeeping, not
for all head assessment. The accepted cancellation residual is described below.
This is not a new grants, pins or restriction-gate design.

## Required boundaries

Split execution into planning, publication, and completion. These are proposed
phase names, not shipped command-line options.

| Phase | Serialization | May write |
|---|---|---|
| Plan/invalidate | Existing global `merge-rule` group | Main's generation and sweep checkpoints |
| Assess and publish a head | One repository-wide job group derived from the exact normalized SHA | That SHA's `merge-rule` status only |
| Complete/reconcile | The same global group as planning | Main's completion checkpoints only |

Never hold the global job while waiting for publication jobs which themselves
need it. Never hold multiple SHA locks in one job. All lock groups use
`cancel-in-progress: false` and `queue: max` (or a proved non-displacing equivalent).
False alone still replaces an older pending job with a newer arrival. Queue max
retains up to 100 waiting jobs; an arrival at a full queue is cancelled, not an
already waiting job. Treat that cancellation as an incomplete publication/join,
leave recovery pending and report it; never count a dropped job as completed.
Admission is not the publication lock.
The SHA group must be identical across PR events, SHA events, every sweep kind,
promoted scoped recovery and off-mode, regardless of workflow/job/PR name.

### 1. Plan and invalidate under global ordering

Read current main evidence, authorized checkpoint history, and the complete open
head set using main's unmodified evaluator/config. Preserve the existing
generation hash, checkpoint authentication, history-budget rules, conservative
recovery on incomplete/unreadable checkpoints, and pending-before-success rule.
This isolates the [shared-state decisions](https://github.com/danswett/agent-bridge/blob/f7efb3a51a784cb5f60005e1d104d25364cb9c3a/tools/AgentBridge.Quality/MergeRuleCommand.cs#L491-L553);
do not replace them with per-head checkpoint writes.

Produce a main-owned manifest containing evaluator/config identity, main commit,
generation, observed authorized checkpoint status ID/state, complete membership
digest, run/attempt identity, mode, and deduplicated full target SHAs.
Read the status ID from GitHub after invalidation; today's synthetic in-process
`RecordCheckpoint` entry has no ID and is not cross-job evidence.
A PR number is discovery input,
never a mutable destination in the manifest. A scoped writer discovering pending,
changed, or unreadable generation state plans the complete recovery set, including
all PRs sharing its own SHA. Prefer its own head for scheduling, without imposing
own-head completion as a barrier to unrelated heads' network reads/publication.

Reuse authorized generation checkpoints as today; do not add a per-plan status
or change the bare generation-hash description. Plans reusing one pending status
share its ID; that ID does not distinguish their run/attempts. Their complete
manifests, actual results and final membership/generation checks still do.
A changed checkpoint ID invalidates a delayed finalizer even if its hash recurs
after a main-evidence A-to-B-to-A change. Never rely on the hash alone.

Confirm durable invalidation under the existing checkpoint reuse rules before
any publisher may post success. Unknown invalidation is not an acknowledgement.
Missing pages or incomplete
counts cannot produce a complete manifest or a successful completion checkpoint.
Keep existing conservative failure reporting; never turn a failed plan into an
empty successful recovery.

### 2. Publish only through the exact-SHA job

Expand every manifest target through the same publication-job definition. Do not
invoke the existing widening `--pr`/`--sha --coalesce` path inside a SHA job:
it can write other SHAs while holding only this SHA's lock.

After acquiring the job lock, establish a new evaluation session. Do not reuse a
pre-lock main read, cached PR verdict, or mutable PR-number target. Read current
main and every currently open PR sharing the manifest SHA, including their
current labels, receipts, checks, files and completeness evidence. Recompute the
worst verdict for the shared head, retaining all existing gates and error behavior.
Keep the final-main-probe-before-PR-reread order currently around
[publication revalidation](https://github.com/danswett/agent-bridge/blob/f7efb3a51a784cb5f60005e1d104d25364cb9c3a/tools/AgentBridge.Quality/MergeRuleCommand.cs#L632-L675),
then finish or report the status POST before releasing
this job's SHA barrier. A main change detected before publication requires fresh
evaluation, not reuse of an old success. The lock orders competing writers; it
does not make main changes atomic with a GitHub POST.

If a PR moves, never follow it to its new SHA while holding the old SHA's lock.
Reconcile membership on the original SHA; report changed membership to completion
so recovery can rediscover moved/new heads. A publisher cannot mutate generation
or sweep checkpoints, expand its write set, or mark a whole drain complete.
An unreadable checkpoint cannot enable success. Preserve current transient-read,
unchanged-status, partial-list and failed-post behavior; failure/error statuses
are not successful drain acknowledgements when publication itself failed.

Each result identifies the manifest/run/attempt, generation actually evaluated,
target SHA, final membership, and publication outcome. Main-produced results are
data, never executable input. A missing, cancelled, failed, malformed, mismatched,
or ambiguously posted result is not proof of completion. No credentials enter
manifests, results, caches, artifacts or job outputs.

### 3. Complete under the global group

Join the whole planned publication set, then reacquire the planning group's lock.
Validate result provenance and completeness, reread main evidence and the open
membership digest, and verify the observed authorized checkpoint ID/state.
The membership digest covers sorted PR-number-to-SHA pairs only, from the complete
paged list: not labels, receipts, timestamps or check/status contents. The existing
`ReadHeadsFingerprint` content digest stays solely for sweep-marker behavior.
Ordinary label/receipt/check changes keep their existing admitted events and
fresh publication revalidation; they must not force every active drain to restart.
A delayed finalizer cannot complete over another plan's newer invalidation,
even if a separate read once matched its generation.

Only a complete, error-free drain with matching current generation, membership
and checkpoint may record success, preserving existing sweep-marker and status-
budget behavior. Main changes, moved/new heads, missing results or publication
errors leave recovery incomplete and report why. The next admitted event/backstop
must promote recovery rather than coalesce it away. Do not add a dispatch loop,
timer, permission, or success-shaped fallback to hide an incomplete drain.
Completion never publishes a head verdict outside that head's publication job.
At the status budget, preserve permanently pending checkpoints and conservative
full drains. `RetainPendingCheckpoint(..., "success", ...) == true` is a no-op,
not a recorded success. Do not turn it into a completed-generation/sweep
acknowledgement; distinguish an error-free drain from durable completion evidence.

## Ordering and cancellation

For two non-cancelled publishers of SHA X, the same job group encloses the final
fresh reads and the whole publication. If A pauses after reading green, B cannot
publish red on X and then be overwritten by A. Once A finishes, B acquires the
group and reads current evidence. A publisher of SHA Y need not wait for X.
This applies equally when either writer originated as a sweep or was promoted
from a scoped event. Global checkpoint serialization alone cannot provide it.

**Accepted baseline-cancellation residual:** cancellation cannot recall an
already submitted status POST, and GitHub can terminate a job while that request
is in flight. A cancelled old-head job may leave or finish an old-head verdict.
Its target remains the immutable old SHA; it must never publish on the PR's newer
head. No atomic cancellation fence, instantaneous revocation, or guarantee that
a cancelled request cannot finish after lock release is claimed. Document this
same residual in the code PR, with a deterministic regression proving that
cancellation and a PR head move never redirect an old job to the new SHA.

**Unresolved code-slice boundary:** an in-flight cancelled POST could also finish
after a successor's POST while the SHA is still the current PR head. The accepted
old-head ruling is not assumed to approve that wider current-head race. Before
activating concurrent publication, prove ownership outlives that in-flight write
or obtain an explicit Engineering disposition covering this exact interleaving.
The no-new-head cancellation test alone does not establish same-head safety.

## Generation tags (slices 2 and 3, Engineering ruling A, Dec 14)

Engineering chose option A over a further lock: each head verdict carries the main generation it was judged against, in
its status target_url only (`generation=` plus the first 16 hex characters of the generation), and the run compares that
tag before and after its POST. Slice 2 writes the tag, re-posts a success whose tag differs from the run's generation
instead of skipping it as unchanged, and holds a head `pending` after 3 judgements while main moves, for every coalesced
scoped writer. Slice 3 reads the tag: a stale-generation success counts as stale wherever read, a sweep never overwrites
a newer hold, and the fleet loop and auto-arm arm only on a current-generation success and disarm otherwise.
Auto-arm gets this from `arm-check`, which reads main head's `merge-rule-generation` checkpoint as the current
generation. For an armer that reads only `success` (the Chief watcher, which won't change; Chief ruling, Dec 14),
merge-rule itself never posts `success` on a generation the checkpoint on main's commit doesn't name (or a retained
one): it posts `pending` ("Judged on a main generation not recorded yet") instead, and the next sweep records and judges
it. A head-locked writer, which never checkpoints, so posts success only on a generation a sweep has already recorded.
A sweep never overwrites a hold without first probing main: if main moved since the sweep judged, it posts nothing and
judges again.
Residual (c), a success read just before main moved standing for one POST and re-read, is accepted only under the
global lock, where it equals the pre-head-lock baseline and is bounded by the sweep main's CI finishing queues.
`MERGE_RULE_HEAD_LOCK` stays off; slice 4 (the merge step itself) is decided after the evaluator-cache measurements.

Slice 4 (Engineering, Dec 14: yes, after the (C) measurement showed global-lock waits of 1-3 h): `auto-arm.yml`, with
`MERGE_STEP` on, is our own merge step. GitHub's auto-merge is never used (it merges on whatever success stands, stale
or not); the step merges through the API pinned to the verdict's head, only on arm-check's yes (a success tagged with
the generation main's head checkpoint names) and only while main's head and that checkpoint, read again just before the
merge, are still the commit and generation the snapshot judged and the checkpoint is still the status poster's own
(review, Dec 17: another status writer could post a superseded generation back under the same name), and otherwise merges nothing (fail closed). Its runs
are serialized in one group, so main moves under it only by a merge outside the step, in the second between that read
and the merge (GitHub offers no base-sha fence). Main's CI evidence can also change (a run finishing red) before the sweep
it starts records the new generation; until then the checkpoint still names the old one. Engineering accepted both
residuals on Dec 15 (00:57 PT): the first is no worse than GitHub's auto-merge and the expected head still fences the
pull request; for the second, the next sweep re-judges and arm-check refuses a success not on the current generation.
Conditions: the kill switch stays, a post-merge check that main stayed green is recorded after the step's first merges,
and the head lock returns only once this slice is live. `MERGE_STEP` unset is the kill switch (back to arming). merge-rule's scoped
writers take head locks only while `MERGE_STEP` is on, so the head lock can't return without the merge step. Rollout:
this slice and slices 2-3 on main, a sweep re-tags every success, the Chief turns off "Allow auto-merge", `MERGE_STEP=on`,
the CI lane records that main's CI stayed green on the step's first merges, then `FLEET_MERGERULE` and
`MERGE_RULE_HEAD_LOCK` unset.

Carrying the checkpoint (S-A; Engineering, Dec 17: "S-A carries under conditions 2 to 5, i.e. exactly when a sweep would
record the same generation, and the status says carried."). A squash onto main M makes commit C with no checkpoint, so
until a sweep recorded one nothing else merged, and with head locks no writer would. The generation hashes main's CI
evidence, not its head, so a merge alone does not change it. `merge-rule --sha C --carry M,PR,GENERATION --post` records
it on C, in a job of its own that holds the status poster's token and no merging one ("No job may hold both 'can merge'
and 'can post merge-rule'"), under the global writer's lock, so no sweep writes a checkpoint while it runs. What it is
handed is untrusted text; it re-derives the rest. It posts only when: main's evidence, read as a sweep reads it, hashes
to GENERATION; C's only parent is M and C is still main's head; what C changed against M (the commit as GitHub stores
it, every page, each name and previous name, never the pull request's own file list, which follows its head) touches no
rule input (`sensitive_paths` and the catalog's `global_triggers`, one definition, `RuleInputs`); M's checkpoint, by
the status poster, names GENERATION; and, read last, C has no checkpoint of the status poster's at all: one already
there is a sweep's and newer, and posting over it could put back a generation main has left. The status is `pending`,
its description the bare generation (what arm-check and every writer match), its target_url
`carried-from=M&pr=N&generation=`; the pull request's number is only named there. It is never a verdict on main's CI:
when main's CI says something new the generation changes, nothing more is carried, and the sweep that follows records
the new one. Between that last read and the post, only a writer outside the lock could write C's checkpoint: a
cancelled writer's request still in flight, or a post made by hand. That is an OPEN residual, awaiting Engineering's
disposition, and not the accepted one above: that acceptance covers an obsolete verdict on a head that has moved, while
a late C/G1 post landing after C/G2 is a checkpoint on a commit that is still main's head. What such a post can do is
bounded twice (Eng Lead, Dec 18, the late-carry recompute): just before merging, the merge step hashes main's evidence
again, as a sweep does, with the merge job's own GITHUB_TOKEN (actions, checks and statuses: read; never the App's), and
merges nothing unless that hash, the checkpoint's generation and the snapshot's are one ("superseded" otherwise, and no
merge when it can't be read); the carry, re-hashing before it posts, refuses with "superseded" too; and a sweep that
finds main's checkpoint naming any generation but the one it hashes restores its own, logging "restoring generation".
## Code slice and activation boundary

The safe implementation is not a concurrency-expression-only edit. Moving the
existing generation and publication regions already counts both deletions and
additions, before adding phase/manifest validation, workflow fan-out and joins,
compatibility handling, documentation and red-first fake ordering tests. The
whole safe protocol does not fit the assigned 460-WHOLE change; this PR takes
the authorized docs-only carve instead of leaving a partially wired barrier.

Stage extraction and fake tests first, retaining today's global writer lock.
The preparatory `MergeRuleManifest.cs` identity primitive binds canonical complete
PR-to-SHA membership, deduplicated full targets, evaluator/config/main/generation,
an observed authorized checkpoint ID/state, and run/attempt/mode. It rejects
incomplete membership and synthetic checkpoints. It has no production caller:
trusted main-owned planning, artifact transport/provenance, invalidation readback,
publication admission and completion joins still need wiring and tests.
The next primitive, `MergeRuleJoin.cs`, also has no production caller. It completes
only with exactly one acknowledged (posted or unchanged) result per planned head
from this manifest's run, attempt and generation, while membership, generation and
the pending checkpoint ID are unchanged. The 12-09 fail-closed lead disposition of
the still-current late POST above is applied: a cancelled delayed POST on a
still-current SHA is treated as unpublished, keeps the barrier closed, and owes
exactly one fresh POST; duplicates are ambiguous, never double-publish, and a
moved PR is never redirected to its new head. It does not fence in-flight writes.
**Slice 1, plan (Dec 14, Engineering's three-slice plan):** `merge-rule --all --plan FILE` judges every open head
against the main generation it read, writes each verdict with that generation, and the manifest above when this
generation's authorized checkpoint carries a durable status ID, under this run's identity; otherwise it says why.
It posts no status, checkpoint or marker, and nothing calls it yet. Slice 2 (publish with compare-and-set on the
generation) and slice 3 (complete, and a merge only on the current generation) follow; until slice 3 every writer
keeps the global lock (`MERGE_RULE_HEAD_LOCK=off`).
Then wire the job boundaries and remove global head serialization only when every
writer path uses the common SHA publisher. Each code PR stays within its own cap;
an intermediate merge must retain the existing safe behavior, not activate half
the protocol. Update workflow, backstop/routing pins, the workflow-lint exact
`queue: max` exception locations, and quality-guide claims
together with the behavior they describe. Do not weaken existing safety tests.

The code slice must handle the complete fan-out, including GitHub matrix/output
limits, without truncating recovery or checkpointing an incomplete batch. Prove
that scheduling cannot drop an admitted publisher/result. Retain the current
path until that mechanism is implemented and tested; this note supplies no
silent fixed-head-count assumption.

Existing queued/running monolithic writers do not acquire a SHA lock. Quality's
reviewed cutover must finish/account for those attempts before new concurrent
publication starts; merely merging a workflow or changing a variable is not that
proof. Off-mode must retain wait/build/all-head selection through the common SHA
publisher once activated, not revive an overlapping monolithic writer. A rollback
must similarly prevent old/new publication protocols overlapping. No activation,
workflow cancellation, setting change or rollout is performed by this design.

The assigned follow-on carries remain separate:
https://github.com/danswett/agent-bridge/pull/6200,
https://github.com/danswett/agent-bridge/pull/3892 and
https://github.com/danswett/agent-bridge/pull/3214 follow the code change.

## Required red-first evidence for the code PR

Use xUnit with fake GitHub, fake/stepped time, and explicit handoff signals; no
network, real host, load, sleeps-as-ordering, or live evaluator invocation.
Keep an independent bounded deadlock guard. Prove against the actual phase and
workflow-routing implementation, not a standalone toy lock:

1. Pause green A after its final main read; attempt red B on the same SHA.
   B cannot post before A completes. Run scoped/scoped, scoped/sweep, promoted
   recovery, cron/dispatch/main-completion and off-mode variants.
2. Block X's publication and show Y evaluates and posts without releasing X.
   Two PRs sharing X still use one barrier and the worst current verdict.
3. Change main, add a hold, fail a receipt, split a shared head, and move a PR
   between planning, assessment and final revalidation. No stale success or
   cross-SHA write; incomplete recovery cannot record successful completion.
4. Cancel before POST and during an in-flight old-SHA POST, then advance the
   PR to a different SHA. No old job publishes on the new SHA; cancellation
   never supplies a successful join result. Also exercise the still-current-SHA
   late-POST interleaving; do not claim it safe without resolving the boundary
   above. Preserve the accepted old-head residual.
5. Interleave planners/finalizers across generations and attempts; fail or
   exhaust checkpoint reads/posts, drop a result, and cross fan-out limits.
   No stale finalizer completes another plan or skips the needed recovery.

Pin completed-only triggers, eligible event/admission keys, immutable SHA job
grouping, non-cancellation, main-only source/token boundary and all writer modes.
The sensitive mutation list must name each disabled invariant's red test and its
restoration. These are future acceptance tests, not tests run by this docs PR.

## Execution, state and measurement

Jobs run on eligible GitHub Actions runners, with no machine-specific owner.
If a runner leaves, its job/result is incomplete; the next admitted recovery
reconstructs from GitHub facts and cannot trust a missing acknowledgement.
Durable authority remains App-authored GitHub checkpoint/head statuses;
main-owned per-run manifests/results are transport evidence, not a new service
or local lock store. No host configuration or credential store is introduced.

After implementation, the authorized CI owner measures workflow creations/hour,
admitted scoped/promoted/sweep jobs, queue wait and service time, failed/cancelled
publications and API cost separately. Compare the issue's >=70% runs/hour reduction
and <5-minute PR wait median against the stated baseline; parallel publication
does not itself reduce workflow creations or establish either target.
This design ships no concurrency improvement and leaves the issue open.
