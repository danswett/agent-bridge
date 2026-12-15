# Bridge PowerShell retirement inventory

Static reconciliation for [the inventory issue][i4959], part of
[beta exit][i4859]. Source cut: **December 3, 2026**, main commit
[`da54c8680445bf2e54202d68684464f874cabcb4`][cut].
This is repository evidence, not deployment, installed-copy cleanup, enablement,
permission to run a task/probe, or beta acceptance.

The [culprit workflow cutover][i5719] removes `quality/revert-culprit.ps1`
and `quality/test-revert-culprit.ps1`, migrates the workflow to the native command
and keeps native parity tests. The rows/counts below retain the pinned baseline;
retirement closure awaits this slice's merged receipt, not runtime activation.

Post-cut source retirement in this slice:
[`5567`](https://github.com/danswett/agent-bridge/issues/5567) removes
`tools/agents/wake-watch.ps1`; native Quality `wake-watch` and its parity tests
remain. No repository workflow or script calls the removed source.
The counts, path rows and states below retain their pinned snapshot; this note
does not claim a merged retirement receipt or installed-copy cleanup.
The retired source-pin parser row is omitted; its baseline counts remain unchanged and its guard/adapter are native.
The mirror retirement slice [5811](https://github.com/danswett/agent-bridge/issues/5811)
also removes `quality/nuget-mirror.ps1` after the last local runner caller moves
to the package-free native bootstrap. Native policy/output tests remain; the
pinned counts are unchanged and closure still requires the merged PR receipt.

## Scope, counts and closure

At this cut, `git ls-files` finds **100 tracked `.ps1`/`.psm1` files outside
`src/`**: `.github` 3, `build` 29, `infra` 1, `ops` 1, `quality` 52,
`spikes` 4, `tools` 10. The [issue's original tree][baseline] had 131:
**131 - 38 deleted + 7 added = 100**. Tables below retain the baseline's remaining
paths and all 38 deletions. The seven additions are not unexplained count drift:

| Added path since original tree | Introducing merged PR |
|---|---|
| `.github/actions/quality-tool/download.ps1` | [PR 5046][p5046] |
| `build/resolve-rehearsal-azure-user.ps1` | [PR 4567][p4567] |
| `build/test-app-full.ps1` | [PR 4894][p4894] |
| `quality/fixtures/watchdog-logs.ps1` | [PR 4753][p4753] |
| `quality/watchdog.ps1` | [PR 4753][p4753] |
| `quality/stage-ci-diagnostics.ps1` | [PR 4825][p4825] |
| `quality/test-ci-diagnostics.ps1` | [PR 4825][p4825] |

Separately, `.github` contains **120 explicit PowerShell shell declarations in
29 files**: 119 step declarations and one job default. That default applies to
five `run` steps in `arm64-self-test-loop.yml`; declarations are not expanded
matrix executions. Shell-less Windows steps are additional dependencies, noted
with their workflow rows; a grep count alone cannot prove shell retirement.
Task definitions/recipes and C#-generated PowerShell are separate from the
100-file count. No installed scheduler or machine was queried.

**Close a retirement row only with a merged PR link proving that row's cutover
or deletion.** A merged native command/evaluator does not retire its retained
script, shell, caller, generated payload or installed task. Deleted test sources
close only those test rows. Historical caller names below describe the retired
source's role, not a claim that the caller itself was deleted.

States are **not started**, **in flight (PR link)**, or **merged (PR link)** for
the row's remaining port/retirement work. An explicitly qualified in-flight
parity/predicate slice does not include subsequent caller or source removal.
"Not started" can coexist with a merged native primitive in the replacement
column: no in-flight remaining retirement PR was identified in this cut, not
that no native work exists. Open PR references are a December 3 read-only
snapshot, not promises of current CI or merge state.

Disposition: **PORT** preserves behavior and negative/parity tests natively,
then cuts callers over; **RETIRE** removes only after replacement/evidence gates;
**DELETE** is an obsolete-spike candidate, retaining results; **KEEP** is a
non-PowerShell boundary, not permission to retain a fleet script dependency.
Fleet-side inventory remains solely in [the issue][i4959]; this does not
reproduce or modify it.

## Native targets and ownership

These are destination responsibilities, not claims that an entire replacement
ships. Named commands below are in [the native Quality tool][quality-tool];
"planned" targets still need implementation and parity.

| Target | Responsibility and retirement owner |
|---|---|
| QB | Native repo build/release tooling and tests, planned where no command is named; [4956][i4956]. Product publication/auth decisions are not resolved here. |
| QA | Native repo quality/CI commands, orchestration and fixtures; [4956][i4956]. |
| QL | Native lab planning, provisioning, acceptance and evidence, preserving existing holds; [4956][i4956]. |
| QO | Native repo ops/provisioning/probe tooling and tests; [4956][i4956]. |
| HM | Host ID-only messaging and delivery proof, then caller removal; [4950][i4950]. |
| HW | Native wake/watch and repo automation caller removal; [4952][i4952]. |
| FP | Recorded HA parity fixtures/comparison; [4958][i4958], gated retirement, not HA-off proof. |
| FX | Obsolete scaffolding deletion with preserved results; [4958][i4958]. |
| HJ | Native host job/task lifecycle; task retirement [4951][i4951], dependent harness parity [4956][i4956]. |

CI, PR, independent review, receipt publication and merge policy stay
**repo-side**, not in the CI-agnostic engine. The issue's newer architecture
correction controls over older gap-plan wording. The product-only design's
[exit acceptance](design/beta-p0-portable-fleet.md#2-exit-acceptance-all-rows-not-a-preview)
is a separate gate; inventory closure cannot satisfy it.

## Current tracked script paths

Caller means a primary checked-in caller, test/catalog entry, or documented
manual interface, not an exhaustive runtime call graph. A test with no current
invocation found remains open; absence of a caller is not deletion evidence.
Current script rows are PORT, except FX's DELETE candidates and FP's gated
export/archive/RETIRE boundary. None of the current script rows is closed.

### Actions and build (32)

| Path | Behavior | Caller | Native replacement / remaining work | Owner | State |
|---|---|---|---|---|---|
| `.github/actions/arm64-foreground/dismiss.ps1` | Match/dismiss known popup and probe foreground | `arm64-foreground/action.yml` | QA `arm64-foreground`, proposed in linked PR | [4956][i4956] | in flight ([PR 4962][p4962]) |
| `.github/actions/arm64-foreground/test-dismiss.ps1` | Offline popup/probe boundary cases | `CiPlanTests` | Native regression tests in linked PR | [4956][i4956] | in flight ([PR 4962][p4962]) |
| `.github/actions/quality-tool/download.ps1` | Verify signed, commit-bound tool artifact | `quality-tool/action.yml`, `quality-tool.yml` | QB native delivery verifier; bootstrap/signature parity still required | [4956][i4956] | not started |
| `build/app-channels.ps1` | Architecture-specific package/feed names | Pack, publish, signing, installer input | QB shared native channel model | [4956][i4956] | not started |
| `build/app-ci-self-test.ps1` | Run one published-app attempt | `ci.yml`, `app-full.yml` | QB native attempt orchestrator, preserve retry ownership | [4956][i4956] | not started |
| `build/app-installer-input.ps1` | Bind installer files/notices to same-run input | `ci.yml`, installer-input tests | QB native provenance validator | [4956][i4956] | not started |
| `build/app-notices.ps1` | Assemble distribution notice evidence | Pack and installer-input helpers | QB native notice staging | [4956][i4956] | not started |
| `build/app-self-test-desktop.ps1` | Capture/restore desktop state across retries | `app-self-test.ps1` | QB native desktop boundary, preserve fail-closed restoration | [4956][i4956] | not started |
| `build/app-self-test-join.ps1` | Judge complete, disjoint shard results | Manual helper; its offline test | `app-self-test-join` merged [PR 5011][p5011]; native join rejects duplicate JSON property names before interpreting shard evidence; helper removal remains | [4956][i4956] | not started |
| `build/app-self-test.ps1` | Launch/wait/judge app; collect exit evidence | App CI helper, ARM64 diagnostic workflow | QB native process/evidence orchestration; trace primitive already ported | [4956][i4956] | not started |
| `build/app-signing.ps1` | Artifact Signing metadata and signature checks | Pack, publish, signed-tool downloader | QB native signer/verification boundary | [4956][i4956] | not started |
| `build/host-identity.ps1` | Read release/dev build identity | Pack, publish; CI now uses native reader | `host-build-identity` [PR 5002][p5002]; CI cutover [PR 5204][p5204], other callers remain | [4956][i4956] | not started |
| `build/pack-app.ps1` | Publish app components and Velopack packages | CI, FULL app preparation, update-gap | QB native packaging orchestration | [4956][i4956] | not started |
| `build/publish-prerelease.ps1` | Validate/publish/prune pre-releases | `ci.yml` publish and dry-run jobs | QB native release publisher; spacing-only cutover is separate | [4956][i4956] | not started |
| `build/rehearsal-azure-vmw.ps1` | Manage disposable rehearsal VMs and generated tasks | Shadow-soak harness; rehearsal operator | QL/HJ native isolated rehearsal lifecycle, preserve holds | [4956][i4956], [4951][i4951] | not started |
| `build/release-notes.ps1` | Gather commits/releases and write package notes | None; workflow callers use native gather/render | `release-notes` render [PR 5003][p5003], gather [PR 5207][p5207]; caller cutover [5729](https://github.com/danswett/agent-bridge/issues/5729), source and test callers retired [5814](https://github.com/danswett/agent-bridge/issues/5814); native byte-format goldens retained | [4956][i4956] | retired in source; merged receipt pending |
| `build/release-spacing.ps1` | Decide release age/window | `publish-prerelease.ps1` | `release-spacing` merged [PR 5008][p5008]; linked caller/removal slice | [4956][i4956] | in flight ([PR 5153][p5153]) |
| `build/resolve-rehearsal-azure-user.ps1` | Resolve explicit override or existing Azure sign-in | Shadow-soak harness | QL native explicit identity resolution, no new sign-in authority | [4956][i4956] | not started |
| `build/select-release-commit.ps1` | Select eligible FAST/FULL release candidate | Offline tests; documented release-train interface | QB native candidate policy; `release-full-run` is only a lookup primitive | [4956][i4956] | not started |
| `build/shadow-soak-vm.ps1` | Provision/drive isolated shadow soak and task payloads | Documented rehearsal interface | QL/HJ native driver and task lifecycle, not just wrapper replacement | [4956][i4956], [4951][i4951] | not started |
| `build/shadow-week.ps1` | Install/update/status/uninstall shadow comparison | Shadow-soak; documented manual interface | `shadow-task-xml` [PR 5048][p5048] only generates XML; lifecycle remains | [4956][i4956], [4951][i4951] | not started |
| `build/stage-app-self-test.ps1` | Stage selected self-test JSON/text files | Desktop offline fixtures | QB native staging; production staging also tracked below | [4956][i4956] | not started |
| `build/test-app-ci-checks.ps1` | Offline self-test CI contracts | `CiAppJobTests` | QB native regression tests | [4956][i4956] | not started |
| `build/test-app-full.ps1` | Offline FULL metadata guard fixtures | `CiAppJobTests` | QB native workflow/guard regression tests | [4956][i4956] | not started |
| `build/test-app-installer-input.ps1` | Refuse missing/foreign/altered input | Quality catalog installer-input suite | QB native provenance tests | [4956][i4956] | not started |
| `build/test-app-self-test-desktop.ps1` | Fake desktop/process reset failure cases | `CiPlanTests`, documented fixture interface | QB native desktop-boundary tests | [4956][i4956] | not started |
| `build/test-app-self-test-join.ps1` | Missing/duplicate/failed shard cases | Manual fixture interface; no external invocation found | Native join tests exist [PR 5011][p5011]; source retirement remains | [4956][i4956] | not started |
| `build/test-app-self-test-shard.ps1` | Parse/forward/judge shard contract | Manual fixture interface; no external invocation found | QB native executor parity tests | [4956][i4956] | not started |
| `build/test-publish-prerelease.ps1` | Fake publisher/pack/signing boundaries | CI and Quality catalog | QB native publisher regression tests | [4956][i4956] | not started |
| `build/test-select-release-commit.ps1` | Offline release candidate selection cases | Documented manual fixture interface | QB native candidate-policy tests | [4956][i4956] | not started |
| `build/test-shadow-week.ps1` | Failed install rollback preserves prior tasks | CI and Quality catalog | QL/HJ native lifecycle/rollback tests | [4956][i4956] | not started |
| `build/validate-halt-list.ps1` | Strict release halt-policy validation | Publisher and `halts-upload.yml` | `validate-halt-list` [PR 5180][p5180]; caller cutover/removal remain | [4956][i4956] | not started |

### Infrastructure and ops (2)

| Path | Behavior | Caller | Native replacement / remaining work | Owner | State |
|---|---|---|---|---|---|
| `infra/deploy.ps1` | Two-pass relay infrastructure/identity deployment | IaC static scan; documented deployment interface | QO native deploy orchestration with unchanged authority gates | [4956][i4956] | not started |
| `ops/tools/relay-probe.ps1` | HTTP/CORS/TLS/DNS external relay checks | `ops-probe.yml`, ops runbooks | `relay-probe` A1 [PR 5060][p5060]; A2 linked, eventual caller/deletion still separate | [4956][i4956] | in flight ([PR 5067][p5067], parity only) |

### Quality, including lab and fixtures (52)

| Path | Behavior | Caller | Native replacement / remaining work | Owner | State |
|---|---|---|---|---|---|
| `quality/ci-speed.ps1` (retired) | Collect CI timings and calculate gate/queue durations | None; native `ci-speed` is the documented measurement interface | Offline evaluator [PR 5288][p5288]; native `ci-speed` collection/command with script-captured `CiSpeedGolden` parity | [4956][i4956] | source deleted; merged receipt pending |
| `quality/efficiency-active-session.Tests.ps1` | Adapter-driven rates/cancel/viewer fixtures | `EfficiencyActiveSessionTests` | QA native adapter/parity tests | [4956][i4956] | not started |
| `quality/efficiency-active-session.ps1` | Drive active-session efficiency through adapters | Companion fixtures, efficiency recipe | QA native efficiency driver; not the retired baseline calculator | [4956][i4956] | not started |
| `quality/fixtures/product-retry-trx.ps1` | Synthesize adapter TRX evidence | `test-product-retry.ps1` | QA `adapter-trx-fixture` writes synthetic failed/passed/skipped adapter TRX offline; script and caller retirement remain | [4956][i4956] | not started (source/caller retirement) |
| `quality/fixtures/watchdog-logs.ps1` (retired) | Synthesize hang/crash/sequence evidence | None | Native `ProductTestRetryGapTests2` and `TestReportTests` build killed-vs-crashed evidence | [4956][i4956] | retired |
| `quality/lab/agent-sim.ps1` | Simulated agent transcript/hook driver | Beta acceptance and fixtures | QL native simulator, never fake product acceptance | [4956][i4956] | not started |
| `quality/lab/beta-acceptance.ps1` | Published-installer acceptance harness | `beta-acceptance.yml` | QL native harness; incomplete stages must remain NOT RUN | [4956][i4956] | not started |
| `quality/lab/nightly-verdict.ps1` | Bind both held lab roles to one cut/relay | `lab-nightly.yml` | `lab-nightly-gate --verdict`, preserve lab holds | [4956][i4956] | source deleted; native caller in this cut ([5732](https://github.com/danswett/agent-bridge/issues/5732)); no activation |
| `quality/lab/provision.ps1` | Nonexecuting clean-VM resource plan | Lab runner draft and fixtures | QL native planner, no provisioning permission implied | [4956][i4956] | not started |
| `quality/lab/release-gate.ps1` | Refuse held lab release verification | `lab-release-verify.yml` | QL native fail-closed gate | [4956][i4956] | not started |
| `quality/lab/release-verify.ps1` | Bind nightly outcome to requested release | `lab-release-verify.yml` | QL native release evidence binding | [4956][i4956] | not started |
| `quality/lab/run.ps1` | Nonexecuting runner-interface plan | `lab-nightly.yml`, offline fixtures | QL native request/plan interface, preserve nonexecution | [4956][i4956] | not started |
| `quality/lab/test-beta-acceptance.ps1` | Fake-hook and workflow safety cases | `test-scripts.ps1` | QL native acceptance harness tests | [4956][i4956] | not started |
| `quality/lab/test-nightly.ps1` | Cut-verdict and nightly fence cases | CI and Quality catalog | QL native tests; gate-only port does not replace these | [4956][i4956] | not started |
| `quality/lab/test-provision.ps1` | Resource scope/expiry/nonexecution cases | `test-scripts.ps1` | QL native planner tests | [4956][i4956] | not started |
| `quality/lab/test-release-verify.ps1` | Held gate and release binding cases | CI and Quality catalog | QL native release-verification tests | [4956][i4956] | not started |
| `quality/lab/test-run.ps1` | Draft runner refuses effects | `test-scripts.ps1` | QL native nonexecution tests | [4956][i4956] | not started |
| `quality/lab/test-scripts.ps1` | Aggregate offline lab fixtures | CI and Quality catalog | QL native test-suite entry point | [4956][i4956] | not started |
| `quality/main-red.ps1` (retired) | Read CI failure evidence and maintain main-red issue | Native caller in `main-red.yml` | Pure evaluator [PR 5188][p5188]; native legacy parity pinned in [PR 6830](https://github.com/danswett/agent-bridge/pull/6830) | [4956][i4956] | source deleted ([5808](https://github.com/danswett/agent-bridge/issues/5808) slice 2); merged receipt pending |
| `quality/merge-rule-backstop.ps1` (retired) | Detect stuck writer queue before judging | Native caller in `merge-rule.yml` | `merge-rule-backstop` [PR 5173][p5173]; workflow caller merged in [PR 6706](https://github.com/danswett/agent-bridge/pull/6706) | [4956][i4956] | source deleted in [5805](https://github.com/danswett/agent-bridge/issues/5805); merged receipt pending |
| `quality/merge-rule-sweep.ps1` | Cancel only stuck merge-rule runs | `merge-rule-sweep.yml` | QA native sweep with same bounded cancellation policy | [4956][i4956] | slices 1 (dry-run planner), 2 (cancel with verify-before-POST, ghost file) and 3 (merged, closed or superseded PR runs) landed; workflow switched Dec 15 (with the lock-holder rule); script deleted |
| `quality/nuget-mirror.ps1` | Emit restore/audit mirror configuration | `ci.yml`, `quality/run.ps1` use the package-free native bootstrap; `ab-ci-smoke.yml` uses the signed exact-commit tool | `nuget-mirror-config` [PR 5010][p5010]; native output/policy and bootstrap byte-parity tests | [4956][i4956] | source deleted in [5811](https://github.com/danswett/agent-bridge/issues/5811); merged receipt pending |
| `quality/pages-candidate.ps1` | Pick exact-set green FAST/FULL Pages cut | Legacy gate fixtures only; `pages.yml` calls native `pages-candidate` | QA native candidate selection with lazy FULL lookup and exact-set parity; retained oracle deletion is separate | [4956][i4956] | native caller cutover; script retained for fixtures |
| `quality/pages-gate.ps1` | Decide deploy/skip against live commit | `pages.yml`, offline fixtures | Native `pages-gate` and `PagesGateCommandTests`; workflow calls native evaluator | [4956][i4956] | source deleted in [PR 5998](https://github.com/danswett/agent-bridge/pull/5998); merged receipt pending |
| `quality/plan.ps1` (retired) | Project selector output into CI job outputs | Native CI planning/tests | `plan` [PR 5209][p5209]; native source pin [PR 5294][p5294]; changed-file cases and frozen legacy output/summary fingerprints replace the script oracle | [4956][i4956] | source retired |
| `quality/post-receipt.ps1` | Exact-head receipt batch publication | Approved repo-side publisher; offline CI tests | `post-receipt` [PR 4965][p4965]; approved publisher cutover is separate | [4952][i4952] | not started |
| `quality/product-test-retry.ps1` (retired) | Classify TRX and select one bounded retry | None; product shards run native `product-test-retry` | TRX primitive [PR 5112][p5112]; native `ProductTestRetryTests` | [4956][i4956] | retired |
| `quality/product-test-shards.ps1` (retired) | Execute selected shard and record outcome | None; product jobs in `ci.yml` run native `product-test-shards` | QA native shard executor and `ProductTestShardsTests` | [4956][i4956] | retired |
| `quality/red-minutes.ps1` | Fetch runs and calculate red spells | Revert helper, catalog, fixtures | `red-minutes` [PR 5004][p5004]; caller/removal remain | [4956][i4956] | not started |
| `quality/rerun-known-flakes.ps1` (retired) | Rerun once only known-flake failures | Native caller in `rerun-known-flakes.yml` | `rerun-known-flakes` [PR 5172][p5172]; workflow caller [PR 5359](https://github.com/danswett/agent-bridge/pull/5359) | [4956][i4956] | source deleted in [5808](https://github.com/danswett/agent-bridge/issues/5808); merged receipt pending |
| `quality/revert-culprit.ps1` | Open one guarded revert PR or issue | `revert-culprit.yml` | `revert-culprit` [PR 5169][p5169]; script/workflow cutover remains | [4956][i4956] | not started |
| `quality/run.ps1` | Select and execute local ring suites | Contributor workflow, CI installer-input suite | QA native ring runner; preserve suite/platform safety | [4956][i4956] | not started |
| `quality/stage-ci-diagnostics.ps1` (retired) | Rebuild public coverage/self-test artifacts | Native `stage-ci-diagnostics` in `ci.yml` and `app-full.yml` | Native `StageCiDiagnosticsCommandTests` | [4956][i4956] | source deleted ([4956][i4956]); merged receipt pending |
| `quality/stage-test-results.ps1` | Reconstruct safe public TRX, never copy raw logs | Diagnostics stager, public-results fixtures | QA native public-result reconstruction; no complete replacement claimed | [4956][i4956] | in flight ([PR 5264][p5264], predicates only) |
| `quality/test-ci-diagnostics.ps1` (retired) | Refuse unsafe coverage/self-test artifacts | Native `StageCiDiagnosticsCommandTests` | Native staging tests replace the script fixture | [4956][i4956] | source deleted ([4956][i4956]); merged receipt pending |
| `quality/test-ci-speed.ps1` (retired) | Offline timing/queue fixtures | Native `CiSpeedCommandTests` and `CiSpeedCollectionTests` | Native evaluator cases [PR 5288][p5288]; script-captured golden cases replace the script fixture | [4956][i4956] | source deleted; merged receipt pending |
| `quality/test-halts-upload.ps1` | Validate upload workflow and halt-list guard order | CI and Quality catalog | QB/QA native workflow/validator tests | [4956][i4956] | not started |
| `quality/test-main-red.ps1` (retired) | Fake GitHub main-red cases | Native `MainRed*Tests`, including `MainRedParityTests` on the kept `quality/fixtures/main-red-2026-11-23.json` | Native legacy parity tests [PR 6830](https://github.com/danswett/agent-bridge/pull/6830) replace the script fixture | [4956][i4956] | source deleted ([5808](https://github.com/danswett/agent-bridge/issues/5808) slice 2); merged receipt pending |
| `quality/test-merge-rule-backstop.ps1` (retired) | Offline queue/workflow contract cases | Native `MergeRuleBackstopCommandTests` and `MergeRuleBackstopTests` | Native fake-GitHub parity and fake-command workflow tests replace the script fixture | [4956][i4956] | source deleted in [5805](https://github.com/danswett/agent-bridge/issues/5805); merged receipt pending |
| `quality/test-merge-rule-sweep.ps1` | Fake run-list cancellation cases | CI and Quality catalog | QA native cancellation regression tests | [4956][i4956] | deleted Dec 15: `MergeRuleSweepTests` (ci.yml light-dotnet, catalog suite merge-rule-sweep) |
| `quality/test-pages-gate.ps1` | Gate/candidate/rollback decision fixtures | CI, catalog, workflow fixtures | Native gate tests [PR 5181][p5181]; candidate/rollback/workflow fixtures consolidated in `test-pages-workflow.ps1` | [4956][i4956] | source deleted in [PR 5998](https://github.com/danswett/agent-bridge/pull/5998); merged receipt pending |
| `quality/test-pages-workflow.ps1` | Enforce exact green-cut Pages wiring | CI and Quality catalog | Combined offline suite exercises native gate and rollback commands; native workflow-test retirement remains | [4956][i4956] | not started (retained) |
| `quality/test-post-receipt.ps1` | Offline argument/signature/dry-run cases | CI and Quality catalog | Native receipt tests [PR 4965][p4965]; remaining fixture removal separate | [4952][i4952] | not started |
| `quality/test-product-crash.ps1` | Assert crash/timeout diagnostic wiring | CI and Quality catalog | QA native executor/wiring tests | [4956][i4956] | not started |
| `quality/test-product-retry.ps1` (retired) | Bounded, fail-closed retry fixtures | None; CI and the catalog run `ProductTestRetryTests` and `ProductTestShardsTests` | QA native retry/adapter parity tests | [4956][i4956] | retired |
| `quality/test-product-shards.ps1` (retired) | Fake child-process shard executor cases | None | QA native `ProductTestShardsTests` | [4956][i4956] | retired |
| `quality/test-public-results.ps1` | Public-artifact allow-list and identity cases | `CiPublicResultsTests` | QA native reconstruction parity tests | [4956][i4956] | not started |
| `quality/test-red-minutes.ps1` | Offline run-list red-spell cases | CI and Quality catalog | Native red-spell tests [PR 5004][p5004]; script removal remains | [4956][i4956] | not started |
| `quality/test-rerun-known-flakes.ps1` (retired) | Fake API refuses real failures/repeated retries | Native `RerunKnownFlakesTests` | Native fake-gh tests [PR 5172][p5172], including the typed-delivery contract hold `test-product-shards.ps1` used to check | [4956][i4956] | source deleted in [5808](https://github.com/danswett/agent-bridge/issues/5808); merged receipt pending |
| `quality/test-revert-culprit.ps1` | Fake Git/API culprit and revert effects | CI and Quality catalog | Native revert tests [PR 5169][p5169]; fixture removal remains | [4956][i4956] | not started |
| `quality/watchdog.ps1` (retired) | Distinguish inactivity kill from crash evidence | None; `quality/README.md` uses native `test-report` | Native `test-report` and `product-test-retry` kill classifiers | [4956][i4956] | retired |

### Spikes and tools (14)

| Path | Behavior | Caller | Native replacement / remaining work | Owner | State |
|---|---|---|---|---|---|
| `spikes/s1-console-injection/live-copilot.ps1` | Historical real-CLI injection experiment | S1 results recipe | FX DELETE after retaining results; no live rerun implied | [4958][i4958] | not started |
| `spikes/s1-console-injection/old-injector.ps1` | Compare legacy HA injector | S1 harness/live experiment | FX DELETE with comparison evidence retained | [4958][i4958] | not started |
| `spikes/s1-console-injection/run-s1.ps1` | Start stand-in consoles and judge injection | S1 results recipe | FX DELETE or native offline regression coverage before removal | [4958][i4958] | not started |
| `spikes/s1-console-injection/target.ps1` | Stand-in CLI console reader | S1 harness | FX DELETE with harness retirement | [4958][i4958] | not started |
| `tools/agents/reply-session.ps1` | HA request-ID send and delivery proof | Legacy manual interface and fixtures | HM native ID send contract [PR 5246][p5246]; HA caller retirement not proved | [4950][i4950] | not started |
| `tools/agents/test-reply-session.ps1` | Fake-HA ID/refusal/ack fixture cases | Quality catalog | HM native delivery-negative tests before source removal | [4950][i4950] | not started |
| `tools/agents/wake-watch.ps1` | Conditional repo-event wake watch | Legacy documented agent interface | `wake-watch` [PR 4966][p4966]; script/caller retirement remains | [4952][i4952] | not started |
| `tools/ha-contract/Export-HaContract.ps1` | Record legacy daemon contract via isolated stubs | Drift checker, HA fixture regeneration | FP archive/export boundary; recorded comparison does not replace exporter | [4958][i4958] | not started |
| `tools/ha-contract/Export-HaPublication.ps1` | Record legacy publication fixture | Manual fixture regeneration | FP archive exporter or gated retirement | [4958][i4958] | not started |
| `tools/ha-contract/Publish-HaContractDrift.ps1` | Maintain one parity issue from drift outcome | `ha-contract-drift.yml` | Native `ha-contract-publish`; scheduled report keeps its issue-only credentials | [4958][i4958] | retired in source; hosted cutover proof pending |
| `tools/ha-contract/Test-HaContractDrift.ps1` | Export then compare legacy/current fixtures | `ha-contract-drift.yml` | Native `ha-contract-compare`, including exit-2 exporter failures; fixtures and exporter retained | [4958][i4958] | retired in source; hosted cutover proof pending |
| `tools/lab/forms-soak/Invoke-FormsSoak.ps1` | Isolated forms console/screen-reader rig | Forms-soak README/task recipe | QL native harness, not product acceptance or live-run permission | [4956][i4956] | not started |
| `tools/lab/forms-soak/Redaction.ps1` | Redact rig output | Forms rig, companion fixtures | QL shared native redactor | [4956][i4956] | not started |
| `tools/lab/forms-soak/Test-Redaction.ps1` | Redaction secret-shape fixtures | CI and Quality catalog | QL native redaction regression tests | [4956][i4956] | not started |

## Deleted since original tree: merged source-row retirements (38)

Each row is absent at the pinned cut; the linked merged PR is local-history
evidence for the deletion. Replacement names are Quality tool commands unless
qualified. These rows do not close retained workflow shells or other scripts.

| Deleted path | Former behavior | Historical caller | Native replacement | Owner | State |
|---|---|---|---|---|---|
| `.github/actions/install-trivy/download-db.ps1` | Download/validate scanner DB | Install-Trivy action | `trivy-db` | [4956][i4956] | merged ([PR 4967][p4967]) |
| `build/actionlint-findings.ps1` | Interpret actionlint results | Workflow lint | `actionlint-findings` | [4956][i4956] | merged ([PR 5196][p5196]) |
| `build/app-ci-sbom.ps1` | Build package SBOM | App CI | `app-ci-sbom` | [4956][i4956] | merged ([PR 5068][p5068]) |
| `build/app-self-test-trace.ps1` | Summarize recorded bounce trace | App self-test harness | `app-self-test-trace-summary` | [4956][i4956] | merged ([PR 5129][p5129]) |
| `build/measure-update-gap.ps1` | Time app update outage | Update-gap workflow | `measure-update-gap` | [4956][i4956] | merged ([PR 5001][p5001]) |
| `build/publish-pending.ps1` | Retry deferred release publication | Publish-pending workflow | `publish-pending` | [4956][i4956] | merged ([PR 5102][p5102]) |
| `build/release-manifest.ps1` | Emit public Beta download manifest | CI publish | `release-manifest` | [4956][i4956] | merged ([PR 5202][p5202]) |
| `build/test-actionlint-findings.ps1` | Lint-result fixtures | Workflow-lint fixtures | Native parser tests | [4956][i4956] | merged ([PR 5196][p5196]) |
| `build/test-app-self-test-cause.ps1` | Judge actual installed-app exit evidence | CI installer self-test | `app-self-test-cause` | [4956][i4956] | merged ([PR 5056][p5056]) |
| `build/test-release-manifest.ps1` | Manifest validation cases | Release-manifest fixtures | Native manifest tests | [4956][i4956] | merged ([PR 5202][p5202]) |
| `build/test-report.ps1` | Write coverage/timing Markdown report | Product CI | `test-report` | [4956][i4956] | merged ([PR 5043][p5043]) |
| `docs/protocol/vectors/report-payload-sizes.ps1` | Report vector payload sizes | Protocol vector maintenance | `payload-sizes` | [4956][i4956] | merged ([PR 4984][p4984]) |
| `infra/smoke-app-domain.ps1` | Smoke custom app domain | Infra/ops runbook | `smoke-app-domain` | [4956][i4956] | merged ([PR 4985][p4985]) |
| `ops/tools/Publish-ProbeResult.ps1` | Publish probe outcome | Ops-probe workflow | `publish-probe-result` | [4956][i4956] | merged ([PR 5108][p5108]) |
| `ops/tools/claude-typing-probe.ps1` | Type/read/clear synthetic console markers, never Enter | Isolated manual probe | `claude-typing-probe` | [4956][i4956] | merged ([PR 5035][p5035]) |
| `ops/tools/reply-confirm-delays.ps1` | Summarize reply confirmation delay | Ops measurement interface | `reply-confirm-delays` | [4956][i4956] | merged ([PR 4987][p4987]) |
| `ops/tools/test-logcap-alerts.ps1` | Check log-cap alert rules | Ops alert validation | `logcap-alerts` | [4956][i4956] | merged ([PR 5037][p5037]) |
| `quality/ab-ci-capacity.ps1` | Judge reserved CI pool capacity | Runner-pool CI | `ab-ci-capacity` | [4956][i4956] | merged ([PR 5084][p5084]) |
| `quality/arm64-waiver.ps1` | Apply bounded ARM64 waiver policy | CI quality gate | `arm64-waiver` | [4956][i4956] | merged ([PR 5120][p5120]) |
| `quality/dotnet-test-command.ps1` | Construct bounded test invocation | Product shard executor | `dotnet-test-command` | [4956][i4956] | merged ([PR 5121][p5121]) |
| `quality/efficiency-baseline.Tests.ps1` | Baseline regression fixtures | Efficiency suite | Native efficiency tests | [4956][i4956] | merged ([PR 4988][p4988]) |
| `quality/efficiency-baseline.ps1` | Read-only process efficiency baseline | Efficiency recipe | `efficiency-baseline` | [4956][i4956] | merged ([PR 4988][p4988]) |
| `quality/full-red.ps1` | Report failed FULL jobs | FULL red workflow | `full-red` | [4956][i4956] | merged ([PR 5210][p5210]) |
| `quality/host-shards.ps1` | Select/check host test shards | Product CI | `host-shards` | [4956][i4956] | merged ([PR 4986][p4986]) |
| `quality/lab/nightly-gate.ps1` | Refuse held nightly lab run | Lab-nightly workflow | `lab-nightly-gate` | [4956][i4956] | merged ([PR 5166][p5166]) |
| `quality/pages-rollback.ps1` | Judge rollback evidence | Pages gate | `pages-rollback` | [4956][i4956] | merged ([PR 5155][p5155]) |
| `quality/product-shard-gate.ps1` | Judge complete shard outcomes | Product gate | `product-shard-gate` | [4956][i4956] | merged ([PR 5168][p5168]) |
| `quality/publish-flakes.ps1` | Apply flake issue plan | Flake-hunt workflow | `publish-flakes` | [4956][i4956] | merged ([PR 5117][p5117]) |
| `quality/resolve-bot-threads.ps1` | Resolve verified bot review threads | Repo maintenance interface | `resolve-bot-threads` | [4952][i4952] | merged ([PR 5149][p5149]) |
| `quality/stale-pwa.ps1` | Judge served-build lag | Stale-PWA workflow | `stale-pwa` | [4956][i4956] | merged ([PR 5148][p5148]) |
| `quality/test-arm64-waiver.ps1` | Waiver policy cases | Quality gate tests | Native waiver tests | [4956][i4956] | merged ([PR 5120][p5120]) |
| `quality/test-full-red.ps1` | FULL alert fixture cases | CI light job | Native FULL-red tests | [4956][i4956] | merged ([PR 5210][p5210]) |
| `quality/test-host-shards.ps1` | Shard selection fixtures | Quality tests | Native host-shard tests | [4956][i4956] | merged ([PR 4986][p4986]) |
| `quality/test-product-shard-gate.ps1` | Incomplete/failed shard cases | Product gate tests | Native product-gate tests | [4956][i4956] | merged ([PR 5168][p5168]) |
| `quality/test-stale-pwa.ps1` | Lag/unknown build fixtures | Quality tests | Native stale-PWA tests | [4956][i4956] | merged ([PR 5148][p5148]) |
| `tools/agents/test-wake-watch.ps1` | Offline wake-watch fixtures | Quality tests | Native wake-watch tests | [4952][i4952] | merged ([PR 5167][p5167]) |
| `tools/agents/wake-watch.Tests.ps1` | Additional wake-watch cases | Quality tests | Native wake-watch tests | [4952][i4952] | merged ([PR 5167][p5167]) |
| `tools/measure-ci-waste.ps1` | Compute canceled/duplicate CI waste | CI measurement interface | `ci-waste` | [4956][i4956] | merged ([PR 5190][p5190]) |

## Workflow/action shell callers

Paths are under `.github/`. **E** counts explicit PowerShell step shells;
**D** counts PowerShell job-default declarations. Every current row is PORT:
native subprocesses inside `pwsh` do not make a workflow PowerShell-free.
Replacement is native repo tooling with argument/output/error parity and
non-PowerShell wiring; it is not migration of CI/review policy into the engine.

| Path | E / D | Behavior and caller | Native replacement / remaining work | Owner | State |
|---|---|---|---|---|---|
| `actions/arm64-foreground/action.yml` | 1 / 0 | Desktop preparation: three steps in `ci.yml`, one in `arm64-self-test-loop.yml` | Native foreground command plus non-PS action wiring | [4956][i4956] | in flight ([PR 4962][p4962]) |
| `actions/install-trivy/action.yml` | 2 / 0 | Windows binary install and native DB-command wrapper | Native bootstrap; DB script deleted [PR 4967][p4967], shells remain | [4956][i4956] | not started |
| `actions/quality-tool/action.yml` | 2 / 0 | Bind/download/verify signed Quality tool | Native bootstrap/verification; introduced [PR 5046][p5046] | [4956][i4956] | not started |
| `workflows/ab-ci-smoke.yml` | 7 / 0 | Build-state isolation, mirror, tool identity, restore/build/tests | QA native smoke orchestration; shell-less build-server shutdown on Windows also remains | [4956][i4956] | not started |
| `workflows/app-full.yml` | 6 / 0 | FAST binding, isolated build/pack, self-test and SBOM | QB native orchestration; Windows shell-less shutdown also remains | [4956][i4956] | not started |
| `workflows/arm64-self-test-loop.yml` | 0 / 1 | Five defaulted steps: validate, source record, install vpk, pack, repeat/judge | QB native diagnostic orchestrator; preserve non-gating semantics | [4956][i4956] | not started |
| `workflows/beta-acceptance.yml` | 1 / 0 | Call architecture-specific acceptance harness | QL native harness; matrix is not additional source declarations | [4956][i4956] | not started |
| `workflows/ci.yml` | 54 / 0 | Plan/pool, product retries/results, app/install/sign/publish, offline fixtures | QA/QB/QL native callers and all inline glue; Windows shell-less dotnet/vpk/shutdown steps also remain | [4956][i4956] | not started |
| `workflows/dependencies.yml` | 2 / 0 | NuGet and npm vulnerability interpretation | QA native audit/result handling | [4956][i4956] | not started |
| `workflows/flake-hunt.yml` | 7 / 0 | Select/build/repeat/classify/publish/fail hunt | QA native orchestration; publisher script deleted [PR 5117][p5117], shells remain | [4956][i4956] | not started |
| `workflows/full.yml` | 4 / 0 | Spike build, PS parse, XAML and device-key checks | QA native maintenance checks; spike source retirement separately gated | [4956][i4956], [4958][i4958] | not started |
| `workflows/ha-contract-drift.yml` | 4 / 0 | Read upstream, export/compare, judge and publish parity issue | Recorded compare/publish [PR 5201][p5201]; upstream export and shell cutover remain | [4958][i4958] | not started |
| `workflows/halts-upload.yml` | 1 / 0 | Validate then replace release halt policy | Native validator [PR 5180][p5180] plus upload/verification parity | [4956][i4956] | not started |
| `workflows/iac-scan.yml` | 2 / 0 | Install Bicep/PSRule and evaluate IaC | QO native/rules-tool replacement decision; not just a shell rename | [4956][i4956] | not started |
| `workflows/lab-nightly.yml` | 3 / 0 | Held gate, clean-VM plan/runner and cut verdict | Gate script deleted [PR 5166][p5166]; QL native remaining boundaries | [4956][i4956] | not started |
| `workflows/lab-release-verify.yml` | 2 / 0 | Held release gate and outcome binding | QL native gate/verdict wrappers, keep all holds | [4956][i4956] | not started |
| `workflows/main-red.yml` | 1 / 0 | Read/record failed main CI | QA native evidence and issue publication; evaluator-only [PR 5188][p5188] | [4956][i4956] | not started |
| `workflows/merge-rule-sweep.yml` | 1 / 0 | Cancel bounded stuck merge-rule runs | QA native sweep and caller | [4956][i4956] | not started |
| `workflows/merge-rule.yml` | 1 / 0 at baseline; 0 / 0 after cutover | Native backstop before native merge evaluator | `merge-rule-backstop` [PR 5173][p5173]; bash/native caller merged in [PR 6706](https://github.com/danswett/agent-bridge/pull/6706) | [4956][i4956] | caller cutover merged; legacy backstop scripts retired in [5805](https://github.com/danswett/agent-bridge/issues/5805) |
| `workflows/ops-probe.yml` | 3 / 0 | Probe, publish native result, propagate failure | QO probe A2 parity in linked PR; wrapper/source removal still separate | [4956][i4956] | in flight ([PR 5067][p5067], parity only) |
| `workflows/pages.yml` | 2 / 0 | Candidate/gate evaluation and manual rerun refusal | QA native candidate/gate plus caller guards | [4956][i4956] | not started |
| `workflows/perf.yml` | 2 / 0 | Native hook and microbenchmark command orchestration | QA native argument/result driver | [4956][i4956] | not started |
| `workflows/publish-pending.yml` | 1 / 0 | Call native deferred-publish command | `publish-pending` [PR 5102][p5102]; pwsh wrapper remains | [4956][i4956] | not started |
| `workflows/quality-tool.yml` | 4 / 0 | Publish/smoke/sign/verify tool and sign out | QB native signed-delivery pipeline; shell-less Windows publish verification remains | [4956][i4956] | not started |
| `workflows/rerun-known-flakes.yml` | 1 / 0 | Call bounded flake rerunner | Native command [PR 5172][p5172]; wrapper cutover remains | [4956][i4956] | not started |
| `workflows/revert-culprit.yml` | 1 / 0 | Call guarded culprit PR/issue opener | Native command [PR 5169][p5169]; wrapper cutover remains | [4956][i4956] | not started |
| `workflows/stale-pwa.yml` | 1 / 0 | Invoke native lag evaluator after bash collection | `stale-pwa` [PR 5148][p5148]; pwsh wrapper remains | [4956][i4956] | not started |
| `workflows/update-gap.yml` | 1 / 0 | Pack app before native update timing | QB native pack boundary; shell-less Windows vpk install also remains | [4956][i4956] | not started |
| `workflows/weekly-report.yml` | 2 / 0 | Report schedule/inputs and native reporter invocation | QA native schedule/output glue | [4956][i4956] | not started |

Two historical workflow shell cuts are already merged: `full-red.yml`
([PR 5210][p5210]) and `workflow-lint.yml` ([PR 5196][p5196]).
Their files/automation remain; their retired PowerShell invocation is the closed
unit, not deletion of either workflow.

After the pinned inventory cut, `rerun-known-flakes.yml` now builds and calls the
native `rerun-known-flakes` command with bash, without a PowerShell wrapper.
Its existing trigger, permissions, concurrency and workflow-token scope remain;
build and command failures still fail the job. The legacy
`quality/rerun-known-flakes.ps1` and its test are deleted in
[5808](https://github.com/danswett/agent-bridge/issues/5808); native
`RerunKnownFlakesTests` keep their cases. The snapshot counts above and source-retirement rows
remain open until reconciled with merged-PR evidence.

The `main-red.yml` caller now builds trusted main's Quality source and invokes
native `main-red` with bash. Its triggers, permissions, concurrency and event
environment are unchanged; build and command failures still fail the job.
With native legacy parity pinned in [PR 6830](https://github.com/danswett/agent-bridge/pull/6830),
the legacy `quality/main-red.ps1` and `quality/test-main-red.ps1` are deleted;
`quality/fixtures/main-red-2026-11-23.json` stays for `MainRedParityTests`.
This source cutover changes no installed automation; the
pinned snapshot counts above remain historical.

### Weekly-report caller follow-on

The weekly-report workflow now uses Bash for Pacific schedule selection and
invocation of the existing native `report` command. Fixed-date tests exercise
both DST transitions, posting fences, literal report/summary content and native
failure propagation with a fake reporter only. The historical inventory above
stays pinned to its source cut; this caller cutover does not certify installed
product operation, other script retirements or completion of beta exit.

## Repository task definitions and generated payloads

These are static source definitions or documentation recipes, **not installed
task inventories**. No task registration, execution, stop or cleanup occurred.
No tracked task XML/JSON definition files were found; definitions are generated
by the following code/recipes. Names below are literal source templates.
The `src/` C# scan finds **one inline PowerShell payload**, the update-screen
UI Automation reader below, plus the already-listed user-script task template.
These are separate from the 100 tracked script files.

| Source path / task family | Behavior | Caller | Native replacement / disposition | Owner | State |
|---|---|---|---|---|---|
| `build/shadow-week.ps1`: `AgentBridgeShadowHost_<sid>`, `AgentBridgeShadowRun_<sid>` | Per-user shadow host/comparison logon tasks; backup/rollback/status | Shadow rehearsal setup | HJ lifecycle; `shadow-task-xml` [PR 5048][p5048] is XML-only, not task retirement | [4951][i4951], [4956][i4956] | not started |
| `build/shadow-soak-vm.ps1`: `AgentBridgeSoakTunnel`, `AgentBridgeSoakDriver` | Generated PowerShell tunnel/driver tasks for disposable rehearsal | Shadow-soak setup | HJ/QL native jobs and isolated driver; RETIRE old payloads after parity | [4951][i4951], [4956][i4956] | not started |
| `build/rehearsal-azure-vmw.ps1`: `Rehearsal job <id>`, `Rehearsal Hyperloop Server` | Temporary PS job and PS-launched rehearsal server tasks | Rehearsal management interface | HJ/QL native process/job lifecycle | [4951][i4951], [4956][i4956] | not started |
| `build/rehearsal-azure-vmw.ps1`: `Rehearsal WSL Docker` | Conhost/WSL task, registered through PS | Disposable rehearsal setup | KEEP non-PS payload; port registration orchestration, not blanket task deletion | [4951][i4951], [4956][i4956] | not started |
| `tools/AgentBridge.Rehearsal/SoakDriver.cs` | Embedded pwsh restarts shadow-host task | Native rehearsal driver | QL/HJ native scheduler boundary; C# caller alone is not PS-free | [4951][i4951], [4956][i4956] | not started |
| `src/AgentBridge.App/SelfTest.UpdateCaptures.cs:282-303`: `Uia` | Inline Windows PowerShell reads raw UI Automation IDs from another process | `CaptureUpdating` at lines 236 and 256 checks the Updating screen and its restoration | QA/QB native out-of-process UI Automation reader and parity tests; preserve hidden rail/update controls, visible heading, restored rail and timeout/unreadable failure checks | [4956][i4956] | not started |
| `tools/lab/forms-soak/README.md`: `FormsSoak` | Documented logon task runs PS forms harness | Optional isolated lab recipe | QL native rig/task lifecycle or gated recipe retirement | [4951][i4951], [4956][i4956] | not started |
| `docs/design/host-transport-evidence-runbook.md`: `SG-relay-drop-revert` | Documented elevated firewall rollback dead-man using PowerShell | Separately authorized transport experiment | HJ/QO native fail-safe equivalent before recipe retirement; no execution permission | [4951][i4951], [4956][i4956] | not started |
| `src/AgentBridge.Local/ScriptTaskPlan.cs`: user-named task | Generate pinned credential launcher XML invoking PowerShell script | App's optional script-credential setup | HJ scope decision: remove fleet dependency, do not silently delete user script feature | [4951][i4951] | not started |
| `src/AgentBridge.App.Core/HostManager.cs`: `AgentBridgeHost_<profile>_<sid-hash>` | Native host autostart via executable/serve arguments | Product host manager | KEEP native autostart; already non-PS, not a retirement row to close | [4951][i4951] | not started (PS retirement not applicable) |

## How to refresh

Use an isolated checkout of freshly fetched main. Record the full SHA before
counting; do not combine counts from moving heads. These commands read source
only (PowerShell syntax shown; no repository scripts are executed):

```powershell
$env:GIT_NO_LAZY_FETCH = '1'
git rev-parse HEAD
$scripts = @(git ls-files -- '*.ps1' '*.psm1' ':!:src/**')
$scripts
$scripts.Count
git ls-files -- '.github/workflows/*.yml' '.github/workflows/*.yaml' '.github/actions/**'
git ls-files -- '*.xml' '*tasks*.json' '*.psd1' '*task*.yml' '*task*.yaml'
git grep -n -E 'shell:.*(pwsh|powershell)' HEAD -- .github
git grep -n -E 'Register-ScheduledTask|New-ScheduledTaskAction|schtasks|TaskXml|powershell.exe|pwsh.exe' HEAD -- build tools src docs .github
git grep -n -i -E 'powershell|pwsh|EncodedCommand|const string script' HEAD -- 'src/*.cs' 'src/**/*.cs'
git grep -n -E 'Process[.]Start|ProcessStartInfo|"-Command"' HEAD -- 'src/*.cs' 'src/**/*.cs'
git diff --name-status e0149544adcf84a1aae5cad26421783fa480e08e HEAD -- '*.ps1' '*.psm1' ':!:src/**'
git log --since=2026-12-01 --diff-filter=D --name-only --format='%h %s' -- '*.ps1' '*.psm1' ':!:src/**'
```

Inspect default shells, shell-less Windows/matrix steps, composite actions and
embedded/generated commands as well as grep hits. Reconcile script callers in
the workflows, catalog, tests and docs. Trace C# script strings and argument
lists to their process launch and consumers; include launches without `.exe`
and encoded payloads. Legacy migration matchers, user-script validators and
display/test strings are not additional generated payloads. Preserve the
out-of-process UI Automation checks rather than substituting in-process peers.
Link each new native implementation
separately from caller cutover/deletion. Refresh in-flight links through one
bounded authorized read, not CI polling. Preserve historical merged rows and
add new paths even when the total falls. Do not query installed tasks to update
this repository-only inventory. A future installed-copy/evidence cut is separate.

[cut]: https://github.com/danswett/agent-bridge/commit/da54c8680445bf2e54202d68684464f874cabcb4
[baseline]: https://github.com/danswett/agent-bridge/tree/e0149544adcf84a1aae5cad26421783fa480e08e
[quality-tool]: ../tools/AgentBridge.Quality
[i4859]: https://github.com/danswett/agent-bridge/issues/4859
[i4950]: https://github.com/danswett/agent-bridge/issues/4950
[i4951]: https://github.com/danswett/agent-bridge/issues/4951
[i4952]: https://github.com/danswett/agent-bridge/issues/4952
[i4956]: https://github.com/danswett/agent-bridge/issues/4956
[i4958]: https://github.com/danswett/agent-bridge/issues/4958
[i4959]: https://github.com/danswett/agent-bridge/issues/4959
[i5719]: https://github.com/danswett/agent-bridge/issues/5719
[p4567]: https://github.com/danswett/agent-bridge/pull/4567
[p4753]: https://github.com/danswett/agent-bridge/pull/4753
[p4825]: https://github.com/danswett/agent-bridge/pull/4825
[p4894]: https://github.com/danswett/agent-bridge/pull/4894
[p4962]: https://github.com/danswett/agent-bridge/pull/4962
[p4965]: https://github.com/danswett/agent-bridge/pull/4965
[p4966]: https://github.com/danswett/agent-bridge/pull/4966
[p4967]: https://github.com/danswett/agent-bridge/pull/4967
[p4984]: https://github.com/danswett/agent-bridge/pull/4984
[p4985]: https://github.com/danswett/agent-bridge/pull/4985
[p4986]: https://github.com/danswett/agent-bridge/pull/4986
[p4987]: https://github.com/danswett/agent-bridge/pull/4987
[p4988]: https://github.com/danswett/agent-bridge/pull/4988
[p5001]: https://github.com/danswett/agent-bridge/pull/5001
[p5002]: https://github.com/danswett/agent-bridge/pull/5002
[p5003]: https://github.com/danswett/agent-bridge/pull/5003
[p5004]: https://github.com/danswett/agent-bridge/pull/5004
[p5008]: https://github.com/danswett/agent-bridge/pull/5008
[p5010]: https://github.com/danswett/agent-bridge/pull/5010
[p5011]: https://github.com/danswett/agent-bridge/pull/5011
[p5035]: https://github.com/danswett/agent-bridge/pull/5035
[p5037]: https://github.com/danswett/agent-bridge/pull/5037
[p5043]: https://github.com/danswett/agent-bridge/pull/5043
[p5046]: https://github.com/danswett/agent-bridge/pull/5046
[p5048]: https://github.com/danswett/agent-bridge/pull/5048
[p5056]: https://github.com/danswett/agent-bridge/pull/5056
[p5060]: https://github.com/danswett/agent-bridge/pull/5060
[p5067]: https://github.com/danswett/agent-bridge/pull/5067
[p5068]: https://github.com/danswett/agent-bridge/pull/5068
[p5084]: https://github.com/danswett/agent-bridge/pull/5084
[p5102]: https://github.com/danswett/agent-bridge/pull/5102
[p5108]: https://github.com/danswett/agent-bridge/pull/5108
[p5112]: https://github.com/danswett/agent-bridge/pull/5112
[p5117]: https://github.com/danswett/agent-bridge/pull/5117
[p5120]: https://github.com/danswett/agent-bridge/pull/5120
[p5121]: https://github.com/danswett/agent-bridge/pull/5121
[p5129]: https://github.com/danswett/agent-bridge/pull/5129
[p5148]: https://github.com/danswett/agent-bridge/pull/5148
[p5149]: https://github.com/danswett/agent-bridge/pull/5149
[p5153]: https://github.com/danswett/agent-bridge/pull/5153
[p5155]: https://github.com/danswett/agent-bridge/pull/5155
[p5166]: https://github.com/danswett/agent-bridge/pull/5166
[p5167]: https://github.com/danswett/agent-bridge/pull/5167
[p5168]: https://github.com/danswett/agent-bridge/pull/5168
[p5169]: https://github.com/danswett/agent-bridge/pull/5169
[p5172]: https://github.com/danswett/agent-bridge/pull/5172
[p5173]: https://github.com/danswett/agent-bridge/pull/5173
[p5180]: https://github.com/danswett/agent-bridge/pull/5180
[p5181]: https://github.com/danswett/agent-bridge/pull/5181
[p5188]: https://github.com/danswett/agent-bridge/pull/5188
[p5190]: https://github.com/danswett/agent-bridge/pull/5190
[p5196]: https://github.com/danswett/agent-bridge/pull/5196
[p5201]: https://github.com/danswett/agent-bridge/pull/5201
[p5202]: https://github.com/danswett/agent-bridge/pull/5202
[p5204]: https://github.com/danswett/agent-bridge/pull/5204
[p5207]: https://github.com/danswett/agent-bridge/pull/5207
[p5209]: https://github.com/danswett/agent-bridge/pull/5209
[p5210]: https://github.com/danswett/agent-bridge/pull/5210
[p5246]: https://github.com/danswett/agent-bridge/pull/5246
[p5264]: https://github.com/danswett/agent-bridge/pull/5264
[p5288]: https://github.com/danswett/agent-bridge/pull/5288
[p5294]: https://github.com/danswett/agent-bridge/pull/5294
