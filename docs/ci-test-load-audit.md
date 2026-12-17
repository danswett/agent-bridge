# Product CI test-load audit and proposed fast main set

**2026-12-08, Pacific Time. Proposal only; no test, workflow, gate or approval changes.**
Part of https://github.com/danswett/agent-bridge/issues/6331 and
https://github.com/danswett/agent-bridge/issues/4104.

**Result:** no current product shard has a successful-job p90 below five minutes.
Windows x64 shard 1 and the unsharded Arm64 job dominate this sample.
However, **failure attribution is incomplete, so this is not a completed
real-regression/flake/never-failed census and does not justify removing any test.**
Quality must approve each departure from the required path before implementation.

## Scope, measurement and limitations

The requested two-week window is **Nov 24 17:05 through Dec 8 17:05 PT**.
The source/configuration snapshot is
[7a97b062ae561450d69479101fc0d2b58127af8b](https://github.com/danswett/agent-bridge/commit/7a97b062ae561450d69479101fc0d2b58127af8b).
One successful paginated GraphQL measurement walked that commit's history:
79 pages, 786 distinct commits, no history pages remaining.
Results were collected during Dec 8 17:13-17:18 PT, not a reconstruction of
check conclusions exactly at 17:05. No tests, reruns or polling were initiated.

The working query selected the **first four GitHub Actions suites per commit**,
then all check runs within each returned suite (limit 40) and their annotations
(limit 10). It retained only workflow `CI`, event `push`, branch `main`.
The outer history was fully paginated; **nested suite coverage was not**.
Of 786 commits, 622 had a returned CI suite; 164 did not. Suite pagination was
truncated on 741 commits. Those missing CI suites are unknown, not passes or
presumed cancellations. The 622 observed suites comprise 203 success, 79 failure,
339 cancelled and one unfinished; 335 have no check runs.
There are 287 suites with check runs and 2,094 concrete product-job observations,
plus 14 skipped matrix-expression placeholder checks.
No returned check-run or annotation connection was truncated.

The measurement includes only the check runs exposed for the suite at read time:
579 observed CI suites report attempt 1, 40 attempt 2, two attempt 3 and one
attempt 4. Earlier failed attempts and in-job failed-case retries are not
reconstructed; 39 of the 68 observed failed product checks belong to attempt-2
suites. **A later pass is neither proof of a flake nor proof of a fix.**
PR-only regressions are outside this main-push sample.

All 2,108 product checks, including placeholders, have empty API `summary`/`text`. Of 68 failed product
checks, 53 expose only a generic nonzero exit; only 15 have additional detail.
Check results are not project TRX results. A job can fail in restore, build,
test, report/upload or shutdown; a green shard does not prove every project ran.
Consequently, no project receives a "never-failed" certification.

An initial check-name-filtered query returned zero suites and was discarded.
Larger replacement queries failed schema/resource/transport validation and
were not counted as evidence. The successful bounded query's raw-response
SHA-256 is `b89db1ef58e1d63c16966ba0dcce6aa6a4de5382f61678843cff6562d9836f78`.
The successful selection query is reproduced below; its abbreviated commit
expression resolves to the full pinned SHA above. Mutable check results and HTTP
headers mean another capture would not reproduce the raw-response hash.

```graphql
query($endCursor: String) {
  repository(owner: "danswett", name: "agent-bridge") {
    object(expression: "7a97b062a") {
      ... on Commit {
        history(first: 10, after: $endCursor, since: "2026-11-25T01:05:33Z") {
          pageInfo { hasNextPage endCursor }
          nodes {
            oid committedDate messageHeadline url
            checkSuites(first: 4, filterBy: {appId: 15368}) {
              totalCount
              pageInfo { hasNextPage }
              nodes {
                databaseId branch { name } createdAt conclusion
                workflowRun {
                  databaseId event runAttempt runNumber url createdAt
                  workflow { name }
                }
                checkRuns(first: 40) {
                  totalCount
                  pageInfo { hasNextPage }
                  nodes {
                    databaseId name conclusion startedAt completedAt detailsUrl
                    title summary text
                    annotations(first: 10) {
                      totalCount
                      pageInfo { hasNextPage }
                      nodes { annotationLevel path message title rawDetails }
                    }
                  }
                }
              }
            }
          }
        }
      }
    }
  }
  rateLimit { cost remaining limit resetAt }
}
```

This query describes the bounded sample, not a suggested repeat/polling process.
To complete the audit, Engineering needs an approved bulk export that includes
the missing CI suites, attempt history and sanitized per-project/test outcomes.
Quality must resolve this evidence gap before approving the proposed removals.

## Per-shard history and main duration

Minutes are `completedAt - startedAt`, excluding queue time. `n` counts only
successful jobs with positive duration; failures, cancellations, skips and
unfinished jobs are excluded from duration quantiles, but counted separately.
Median is the middle value/mean of the middle pair. P90 is nearest rank
`ceil(0.9*n)`. Values are rounded only for display. Selection, runner changes,
whole-ring runs and rerun attempts are mixed; these are not like-for-like
benchmarks or isolated test-step/project timings.

`B` = identified shared build regression, not a test failure; `F` = identified
schedule-dependent test-fixture failure; `I` = infrastructure/setup/upload
evidence; `H` = unattributed hang/timeout; `U` = generic failure, cause unknown.
`N(obs)` means zero failures in returned observations only, never a full-window
or project-level claim. A shard can contain several categories.

| Product job suffix | Success n | Failed | Cancelled / unfinished | Median min | P90 min | Observed failure classification |
|---|---:|---:|---:|---:|---:|---|
| ubuntu-latest, 1/4 | 213 | 2 | 0 / 0 | 5.42 | 6.60 | B1, U1 |
| ubuntu-latest, 2/4 | 214 | 1 | 0 / 0 | 4.84 | 6.42 | B1; no identified test failure |
| ubuntu-latest, 3/4 | 208 | 6 | 0 / 1 | 7.56 | 8.37 | B1, I1, U4 |
| ubuntu-latest, 4/4 | 207 | 8 | 0 / 0 | 7.15 | 9.60 | B1, F2, U5 |
| windows-latest, 1/4 | 211 | 1 | 2 / 1 | 11.78 | 18.12 | B1; no identified test failure |
| windows-latest, 2/4 | 212 | 1 | 1 / 1 | 9.21 | 13.52 | B1; no identified test failure |
| windows-latest, 3/4 | 207 | 6 | 1 / 1 | 10.63 | 13.37 | B1, U5 |
| windows-latest, 4/4 | 193 | 19 | 2 / 1 | 11.65 | 15.42 | B1, H1, U17 |
| windows-11-arm | 241 | 22 | 0 / 1 | 15.10 | 18.48 | B1, I1, H1, U19 |
| ubuntu-latest, old unsharded | 53 | 2 | 0 / 0 | 10.57 | 12.93 | U2 |
| windows-latest, old unsharded | 53 | 0 | 2 / 0 | 14.02 | 17.25 | N(obs), not flake-free proof |

The old x64 jobs end Dec 1 01:11 PT; four-way x64 jobs start Dec 1 01:13 PT.
Do not combine their quantiles: they run different partitions.
Fourteen additional product matrix-expression placeholder checks were skipped,
not executed shards; they are excluded from the table.
Across the table there are 2,012 successful, 68 failed, eight cancelled and six
unfinished jobs. Failures partition into B9 + F2 + I2 + H2 + U53 = 68.

For comparison, main successful-job median/p90 minutes are: `plan` 0.65/0.85
(n=287), `light` 3.97/5.55 (n=277), `ha-integration` 3.33/3.55 (n=190),
`app (win-x64)` 12.12/12.78 (n=236), `app (win-arm64)` 14.60/23.05 (n=225),
and `quality-gate` 0.07/0.32 (n=254).
These job quantiles must not be added or maximized as if they were measured
end-to-end quantiles.

The separately supplied Dec 8 16:16 PT measurement covered 108 main CI runs
over 24 hours: 22 success, six failure, 78 cancelled, two live; successful
push-to-CI completion median/p90 43.5/69.3 minutes, zero of 22 under five.
It attributed the long path to app -> installer -> quality-gate, with product
also taking roughly 20-26 minutes. Those are supplied baseline figures,
not recomputed from this partial two-week sample.

## Evidence distinguishing regression, flake and infrastructure

| Class | Failure evidence and subsequent change | Interpretation |
|---|---|---|
| Real test regression, source history | [MergeRuleTests repair](https://github.com/danswett/agent-bridge/commit/a08d131ac1da47260bcf18c63d8a309e77c6ce9a) changes the same assertions from 27/25 to 28/26 calls, 4 to 5 calls, and 6 to 8 calls after the added sweep-marker read/post. | Deterministic expectation/API drift; not a rerun pass. The commit explicitly records main-red causality. Generic check annotations do not independently identify which sampled failure belongs to these tests; no failed-job count is assigned. |
| Real test regression, source history | [FleetMetadataSizeTests repair](https://github.com/danswett/agent-bridge/commit/5ca42464cc5b89507aeaedcce6902429d2121084) changes the same density assertions to the legacy record/frame bounds rather than enlarged production ceilings. | Test-contract drift inferred from the assertion/constant changes, not evidence that a rerun healed it. Exact sampled failure attribution remains unconfirmed. |
| Flake / test-fixture race, F2 | [Named watchdog failure A](https://github.com/danswett/agent-bridge/actions/runs/47740915686/job/146386673863), [failure B](https://github.com/danswett/agent-bridge/actions/runs/47744254879/job/146399399862), then [same-test repair](https://github.com/danswett/agent-bridge/commit/391051408ab862f66aea27bcab9de4646fb9fd0f). | Both name `AgentLiteSenderTests.The_mode_watcher_has_finished_before_the_send_returns` in Host.Tests. The fix removes a scheduling-dependent unbounded fake-mode gate and drives the acknowledgement explicitly. This is stronger evidence than a rerun pass; it is not proof every Host.Tests failure was this flake. |
| Shared build regression, B9 | [All nine product legs in run 47427524443](https://github.com/danswett/agent-bridge/actions/runs/47427524443) annotate nullable `IScopedFleetRoster.ReadForIdAsync(id,...)`; [the repair](https://github.com/danswett/agent-bridge/commit/194b5619ca35f2674ad6af92ee0f44064fcd9188) branches a null session ID to `ReadScopedAsync` and adds regression coverage. | A real compile/code regression, not nine independent failing test projects and not a flake. Keep compilation in the required path. |
| Infrastructure/setup, I1 | [Arm64 SDK installation failure](https://github.com/danswett/agent-bridge/actions/runs/46591839966/job/142451581404). | Annotation identifies an internal CLR error during SDK installation, not an asserted test regression. |
| Infrastructure/upload, I1 | [Ubuntu shard 3 artifact finalization failure](https://github.com/danswett/agent-bridge/actions/runs/47932063111/job/147064471317). | `FinalizeArtifact`/connection-reset evidence; a second generic exit also exists, so upload is not proved to be the only cause. |
| Unresolved hang, H1 | [Arm64 watchdog](https://github.com/danswett/agent-bridge/actions/runs/47057940579/job/144086222430). | Annotation explicitly cannot name the unfinished test. Do not label it a known flake. |
| Unresolved timeout, H1 | [Windows shard 4 step timeout](https://github.com/danswett/agent-bridge/actions/runs/46768442099/job/143075640584). | Historical twenty-minute step limit; the pinned workflow now allows 35 minutes for this step. No same-test causal evidence. |

The 53 U failures remain unclassified. Neither "passes on a later SHA" nor a
nearby deflake commit proves their causes. Thus the requested exhaustive
three-way classification remains **blocked**, not silently forced into "flake".

There is useful **probable regression correlation**, not enough to promote U
to confirmed R. At [the metadata change](https://github.com/danswett/agent-bridge/commit/ca074ac67)
and [the following sampled head](https://github.com/danswett/agent-bridge/commit/9c26cd481783ae16ecf355b2b0a1ecd0a797e254),
Ubuntu/Windows shard 4 and Arm64 fail (six jobs) before the metadata repair;
the affected Host test class is in the remainder. At
[the sweep-marker change](https://github.com/danswett/agent-bridge/commit/091c2ae07b97c8d1d11d3eb4253cae0de5acaf86)
and [the next sampled cluster](https://github.com/danswett/agent-bridge/commit/d7ebbb1b),
Ubuntu/Windows shard 3 fail (four jobs) before the assertion repair, matching
Quality's `MergeRuleTests` partition. Arm64 and Windows shard 4 also fail on
those heads; the shard-4 failures cannot be assigned to shard-3 tests.
These clusters narrow the missing test-evidence investigation without turning
temporal correlation or a subsequent passing head into proof of causation.

## Every product test project

Names below omit the common `AgentBridge.` prefix and `.Tests` suffix.
The [catalog](../quality/catalog.yml), [current shard plan](../quality/test-shards.json)
and [filter implementation](../tools/AgentBridge.Quality/ShardPlanFile.cs) define
membership, not the sampled check labels. These are **current** assignments:
historical plans can differ. `1-4` means listed classes in 1-3 plus the
unlisted-class remainder in 4. An unlisted project runs wholly in 4.
Arm64 runs selected projects unsharded, not just x64 shard 1.

`R(source)` and `F(source)` are evidenced repair history, not an exhaustive
classification or a count of the generic failures. `U` means no attributable
per-project outcome in this export, not "never failed".

| Project | Current x64 shards | Evidenced history / remaining gap | Proposed destination of tests outside the fast subset |
|---|---|---|---|
| AgentEnvelope | whole 2 | U; shares aggregate jobs | Keep whole project in proposed main subset |
| App | 1-4 | F(source): [updater race repair](https://github.com/danswett/agent-bridge/commit/da1b15d6879c9718cc0af2d8360e438a35ca9035); other outcomes U | PR affected-project coverage; full nightly |
| FeedbackInbox | whole 4 | U; not explicitly listed in shard plan | PR affected-project coverage; full nightly |
| HomeAssistant | 1-4 | U; do not confuse product tests with the separate disposable-HA job | PR affected-project coverage; full nightly |
| Hooks | whole 2 | U; NativeAOT checks are additional product steps | PR affected-project coverage; packaged checks nightly/release |
| Host.Core | 1-4 | F(source): [file-holder synchronization repair](https://github.com/danswett/agent-bridge/commit/e64b4d9d0f6045070608410669e5af6c4d4be0fb); other outcomes U | PR affected-project coverage; full nightly |
| Host.Delivery | 1-4 | F(source): [injector synchronization repair](https://github.com/danswett/agent-bridge/commit/6c7bea1c6a2de98eb989e2dd25fefca5b798518b); other outcomes U | PR coverage; native console/AOT nightly/release |
| Host | 1-4 | R(source): metadata assertions; F2: named mode-watcher race; F(source): [AnswerFlow synchronization repair](https://github.com/danswett/agent-bridge/commit/6c7bea1c6a2de98eb989e2dd25fefca5b798518b); other outcomes U | Retain security subset and repaired deterministic regression cases on main; remaining process/network tests PR + nightly |
| Local | whole 1 | U; shares aggregate jobs | Keep whole project in proposed main subset |
| Protocol | whole 3 | U; shares aggregate jobs | Keep whole project in proposed main subset |
| Quality | 1-4 | R(source): sweep-marker call assertions; F(source): [fake-wait efficiency repair](https://github.com/danswett/agent-bridge/commit/a18972555e0683f5400b746ec2d9b4ee658c5fde); other outcomes U | Retain selection/completeness guards and repaired deterministic regression cases on main; remaining tests PR + nightly |
| Rehearsal | whole 3 | U; shares aggregate jobs | PR affected-project coverage; full nightly |
| Roster | 1-4 | U; signed-roster coverage is not dispensable because no test is named | Retain security subset on main; remainder PR + nightly |
| Transport | 1-4 | U; security/crypto coverage is not dispensable because no test is named | Retain security subset on main; remainder PR + nightly |

This covers all 14 product test projects in the pinned solution.
There are **no project-level median/p90 measurements** here. Shards mix projects,
and their whole-solution builds and non-test steps contribute to job time.
Do not rank individual projects by the row's shard p90.

## PROPOSED required main set and departures

**Not approved. Nothing moves until Quality records approval for each test
leaving the required path.** Unknown failure histories are reasons to withhold
approval, not reasons to call a test low-value. Preserve the existing required
path until the evidence/approval prerequisites below are satisfied.

The candidate fast required CI would contain only:

1. Catalog/completeness/selection validation and shard-plan uniqueness checks,
   plus a solution compile. The nine-leg nullable failure is direct evidence
   for retaining compilation; shard 4's remainder must not be silently dropped.
2. Whole Protocol, AgentEnvelope and Local projects; an explicitly enumerated
   in-process security subset covering signed-command parsing, caller/remote
   authorization, grant authority, roster signatures and transport crypto.
   Existing catalog security markings justify retention, not removal.
3. The repaired deterministic Host metadata and Quality sweep-marker regression
   cases above, plus the selector/catalog/completeness regression cases.
   Exact fully qualified test lists and their coverage must accompany approval;
   a category filter or a project name alone is not that list.
4. A fail-closed completeness/quality gate over exactly the approved fast set,
   including verification that every intended case actually executed.

**Under-five-minute design budget, not a measurement:** plan/admission/queue and
setup 45 s; parallel warm restore/build/test work 180 s; aggregation/gate 15 s;
reserve 45 s; total 285 s. No present whole product shard meets even a
five-minute successful-job p90, so retaining one unchanged shard is not a
credible fast-set proposal. The candidate must be measured end-to-end before
claiming success; a timeout that aborts required tests is not meeting the target.

This means a **completed required main CI run** within five minutes, not merely
an earlier green `quality-gate` while the same CI run continues publishing.
The app/installer/release split and the main-green evaluator's definition of
completed, covered CI must be addressed with the sibling work:
https://github.com/danswett/agent-bridge/issues/6325,
https://github.com/danswett/agent-bridge/issues/6326 and
https://github.com/danswett/agent-bridge/issues/6327.
This document changes neither that evaluator nor CodeQL, review, release,
signing, publishing or security requirements.

| Proposed departure from fast required main | Keep running where | Evidence and condition for Quality's decision |
|---|---|---|
| Remaining tests in each of the 14 project rows above, except the explicitly retained cases | Existing affected-project Windows/Linux PR coverage, plus every project in full nightly | Shard p90s span 6.42-18.48 min after sharding, but project attribution is incomplete. Approve only against enumerated case lists, repaired-regression retention and sanitized project/TRX evidence. This is not a recommendation to stop running them. |
| Full four-shard Windows/Linux product coverage on main | PR affected coverage and full nightly | All eight current x64 shard p90s exceed five minutes; Windows shard 1 p90 is 18.12 min. No whole-shard deletion is authorized; preserve current PR coverage and platform-only cases. |
| Full unsharded Arm64 product coverage on main's fast path | Full nightly and release/candidate platform validation | 241 successes, 22 failures, p90 18.48 min; failures include setup/build/hang/unknown. Neither the existing waiver nor those unknowns proves low test value. |
| NativeAOT injector/hook, shadow-install/publish-script stand-ins, relay-container build/scan product steps | Affected PR validation where currently required; full nightly and release/candidate validation | These add packaging/process/container work to product shard 1. No per-step duration or independent failure rate was measured, so do not claim a quantified saving or remove release/security checks. |
| Remaining non-fast `light` work and disposable-HA integration from fast main | Keep affected PR gates; full nightly | `light` p90 5.55 min already exceeds the total budget; disposable HA p90 3.55 min leaves little compile/queue budget. Exact step/case approval is still required; their green aggregate jobs do not certify every contained test as never-failed. |
| App installers, packaged self-tests, signing/publishing/attestation from the required-CI dependency chain | Separate release validation and delivery, preserving all release checks | App x64/Arm64 p90s 12.78/23.05 min and the supplied 24-hour critical-path measurement rule out the current chain. Sibling implementation and Quality approval must preserve artifact provenance and release admission. |

Before any departure: complete the missing-suite/attempt/test-outcome evidence,
have Quality approve each enumerated case, establish a nightly full run with
failure-to-issue ownership, and measure the proposed required CI's actual
merge-to-completion wall clock. Until then, all departures above remain proposals.
