# PowerShell retirement execution map

Design-only companion to the [canonical per-file inventory][inventory], for
[inventory and replacement ownership][i4959] under [product-only beta exit][i4859].
The inventory owns individual paths, callers and retirement receipts; this map
owns directory-level execution boundaries and proposed slice order, not a second
status ledger. No script, task, caller, permission or runtime setting changes here.

Source verification: December 5, 2026 PT, main
[`fb2b0157a54e97e6709e454a26586d5dbdf4f3a0`][cut].
`git ls-files -- '*.ps1' '*.psm1'` returns **100 files, all `.ps1`, none
under `src/`**. Counts below retain that baseline. Embedded PowerShell,
generated tasks, workflow shells and external installations are separate debt;
a native command inside a PowerShell launcher is not retirement.

## Destination and evidence rules

Preserve the [engine boundary][boundary]: generic session health, durable state,
roster, messaging, launch/end and claims belong to the installed product.
Repository-specific CI, PR interpretation, receipts, reruns, arming and slicing
remain repo-side. The [blueprint-pack destination][pack] is workflows plus config
in agent-bridge, stampable onto other repositories, not another Fleet checkout
and not CI policy added to the generic host.

The [product-only contract][product] owns beta acceptance, not this inventory.
Its older engine-owned CI/review-planning wording does not override the newer
boundary/destination decision. No authority, grant, provider-auth or privacy
choice is made by the grouping below.

**Existing** means source is present at the pinned cut, not installed or proven
end-to-end. **Proposed** means a destination still needs a scoped implementation.
A tracking issue is not a claim that the complete replacement ships. An open PR
is only the startup file-list snapshot, not current CI or permission to take its
writer's work. Keep one implementation owner; wait for or coordinate with that
owner rather than importing an open head.

Retire each dependency only after native behavior and negative/parity tests,
caller cutover, explicit errors/exit propagation and retained-state disposition.
Delete source/tests in separate bounded cuts when their deletions would exceed
the cap. Keep signing, provenance, rollback, audit, quota, request-ID dedupe,
unknown outcomes and work-preservation gates; never replace them with wrappers.

## Tracked scripts by directory and owner area

Names within each group are relative to its stated directory. Together these
groups retain the 100-script baseline except the retired source-pin parser; the canonical inventory retains detailed
caller and per-path evidence.

### `.github/actions`: CI bootstrap and desktop preparation (3)

`arm64-foreground/dismiss.ps1`, `arm64-foreground/test-dismiss.ps1`,
`quality-tool/download.ps1`.

Owner: build/CI parity, [4956][i4956]. Native desktop preparation and regressions
are already assigned to [PR 4962][p4962]; do not duplicate that cut.
The signed-tool downloader needs a native bootstrap/verification boundary,
preserving commit binding and signatures without requiring the tool it is
supposed to download. Its action shell must also change; source removal alone
does not retire the bootstrap.

### `build`: packaging, release and app self-test (29)

Release/package group: `app-channels.ps1`, `app-installer-input.ps1`,
`app-notices.ps1`, `app-signing.ps1`, `host-identity.ps1`, `pack-app.ps1`,
`publish-prerelease.ps1`, `release-notes.ps1`, `release-spacing.ps1`,
`select-release-commit.ps1`, `validate-halt-list.ps1`.

App-evidence group: `app-ci-self-test.ps1`, `app-self-test-desktop.ps1`,
`app-self-test-join.ps1`, `app-self-test.ps1`, `stage-app-self-test.ps1`.

Isolated rehearsal group: `rehearsal-azure-vmw.ps1`,
`resolve-rehearsal-azure-user.ps1`, `shadow-soak-vm.ps1`, `shadow-week.ps1`.

Regression group: `test-app-ci-checks.ps1`, `test-app-full.ps1`,
`test-app-installer-input.ps1`, `test-app-self-test-desktop.ps1`,
`test-app-self-test-join.ps1`, `test-app-self-test-shard.ps1`,
`test-publish-prerelease.ps1`, `test-select-release-commit.ps1`,
`test-shadow-week.ps1`.

Owner: native build/release and lab parity, [4956][i4956]; rehearsal scheduler
lifecycle also [4951][i4951]. Existing native primitives include
`host-build-identity`, `release-notes`, `release-spacing`, `app-self-test-join`,
`validate-halt-list` and `shadow-task-xml`; the inventory links their individual
implementation/caller cuts. [PR 5153][p5153] owns the release-spacing caller.
Proposed replacements: native packaging/publishing and process/evidence
orchestration, not a host fleet command that executes these scripts. Preserve
same-run installer inputs, desktop restoration, release selection and rollback.
XML generation is not scheduler install/update/status/uninstall parity.

### `infra` and `ops/tools`: deployment and support (2)

`infra/deploy.ps1`; `ops/tools/relay-probe.ps1`.

Owner: native ops parity, [4956][i4956]. Proposed native infrastructure
orchestration preserves the existing deployment/identity gates; it grants no
Azure or production authority. `relay-probe` exists, but its source/caller
retirement is separate; preserve HTTP, CORS, TLS, DNS and failure evidence.
Do not move repo deployment policy into the generic host.

### `quality`: repo automation, execution and regressions (37 at baseline; 26 retained)

`agent-bridge-quality main-red --run-id N --repository OWNER/REPO [--dry-run]`
applies incident plans, classification and guarded quarantine using UTF-8 body files.
Dry run writes nothing. The workflow builds trusted main's native Quality tool;
native `MainRedParityTests` pin the legacy behaviour, so the legacy `main-red.ps1`
and its test are deleted.

Native `agent-bridge-quality ci-speed` and its script-captured goldens replace
`ci-speed.ps1`, so it and `test-ci-speed.ps1` are deleted.

Automation group:
`merge-rule-sweep.ps1`, `pages-candidate.ps1`,
`post-receipt.ps1`, `red-minutes.ps1`,
`revert-culprit.ps1`.

Execution/evidence group: `efficiency-active-session.ps1`,
`nuget-mirror.ps1`, `plan.ps1`,
`product-test-retry.ps1`, `product-test-shards.ps1`, `run.ps1`,
`stage-ci-diagnostics.ps1`, `stage-test-results.ps1`, `watchdog.ps1`.

Native `stage-ci-diagnostics` rebuilds coverage/TRX and self-test evidence for
`ci.yml`, reusing `trx-sanitize`. The staging scripts and regression remain for
`app-full.yml`; that caller cutover and deletion are tracked in
[6299](https://github.com/danswett/agent-bridge/issues/6299).

Regression group: `efficiency-active-session.Tests.ps1`,
`test-ci-diagnostics.ps1`, `test-halts-upload.ps1`,
`test-merge-rule-sweep.ps1`,
`test-pages-workflow.ps1`, `test-post-receipt.ps1`,
`test-product-crash.ps1`, `test-product-retry.ps1`,
`test-product-shards.ps1`, `test-public-results.ps1`,
`test-red-minutes.ps1`,
`test-revert-culprit.ps1`.

Owner: native quality/CI parity, [4956][i4956]; approved receipt publisher
cutover also [4952][i4952]. Reuse the existing self-registering
[Quality commands][quality-tool], including `nuget-mirror-config`, `plan`,
`post-receipt`, `red-minutes`, `rerun-known-flakes`, `revert-culprit`,
`merge-rule-backstop` and `pages-gate`.
The `merge-rule.yml` cron backstop builds main's Quality tool before exposing its
read-only token to `merge-rule-backstop`. It logs warnings and exports only the
`proceed=true/false` verdict. With the native caller merged in
[PR 6706](https://github.com/danswett/agent-bridge/pull/6706), the legacy backstop
helper and fixture script are deleted in [5805](https://github.com/danswett/agent-bridge/issues/5805).
Native fake-GitHub tests retain queue, pagination, uncertainty and bounded-history
parity; workflow tests execute the bash step with fake command output and failures.
Pure evaluators are not whole gather/publish/execute parity.
The [Pages cutover](https://github.com/danswett/agent-bridge/pull/5998) removes
`pages-gate.ps1` and `test-pages-gate.ps1`; the workflow uses native `pages-gate`,
with native gate tests and combined candidate/rollback/workflow fixtures in `test-pages-workflow.ps1`.
The two `ci.yml` mirror callers use the dependency-free Quality bootstrap,
which compiles the same `NugetMirrorConfigCommand` source as Quality. It can
generate the strict, byte-identical config before package restore without
downloading a tool or weakening package/audit/signature policy. The local `quality/run.ps1` caller uses the same package-free bootstrap in generic
mode before selector restore. `quality/nuget-mirror.ps1` is deleted; native tests
retain its configuration/signature assertions and Quality/bootstrap byte parity.
The signed-tool delivery boundary is unchanged.
The allow-listed environment input keeps the source in memory and avoids stdin
encoding/newline changes; its value is never a command-line argument.
[PR 5359][p5359] owns the known-flake workflow caller; the retained script and
its test are deleted in [5808](https://github.com/danswett/agent-bridge/issues/5808). [PR 5264][p5264] owns preparatory public-result predicates,
not the whole stager. Proposed remaining work: native runners, adapters,
allow-listed artifact reconstruction and fixtures; preserve crash/timeout
classification and refusal of incomplete evidence. Receipt ownership and
publication authority do not change with a command port.

### `quality/fixtures` and `quality/lab`: isolated verification (15)

Fixtures (2): `product-retry-trx.ps1`, `watchdog-logs.ps1`.

Lab (13): `agent-sim.ps1`, `beta-acceptance.ps1`, `nightly-verdict.ps1`,
`provision.ps1`, `release-gate.ps1`, `release-verify.ps1`, `run.ps1`,
`test-beta-acceptance.ps1`, `test-nightly.ps1`, `test-provision.ps1`,
`test-release-verify.ps1`, `test-run.ps1`, `test-scripts.ps1`.

Owner: native quality/lab parity, [4956][i4956]. Proposed native fixture
builders and lab planning/evidence harnesses must preserve nonexecution,
resource ownership/expiry, exact-release binding and existing lab holds.
Simulated hooks/transcripts never count as installed-product beta acceptance.
Native admission gates alone do not replace the harness or its negative tests.

### `tools/agents`: messaging and wake callers (3)

At the pinned cut: `reply-session.ps1`, `test-reply-session.ps1`, `wake-watch.ps1`.
The wake script is removed in [5567](https://github.com/danswett/agent-bridge/issues/5567);
native Quality `wake-watch` and its parity tests remain.

The first two paths and their catalog caller are retired by [5568](https://github.com/danswett/agent-bridge/issues/5568);
the counts above remain the pinned December 5 inventory, not current installed state.

Owner: native ID messaging caller cutover [4950][i4950]; repo-event wake
retirement [4952][i4952]. Existing surfaces are host `send --session-id`,
`sessions find --session-id`, and Quality `wake-watch`.
The retired reply helper was an HA path: do not confuse it with a native send
or the canonical interim Fleet sender. Preserve correlated uncertainty,
no blind resend and composer protection. [Native launcher][launcher] and
[3237][i3237] own launch/find/send integration; no names-as-message-identity
or new launch/grant authority is introduced here.

### `tools/ha-contract`: legacy parity boundary (4)

`Export-HaContract.ps1`, `Export-HaPublication.ps1` remain.
`Publish-HaContractDrift.ps1` and `Test-HaContractDrift.ps1` are retired.

Owner: gated scaffolding/HA retirement, [4958][i4958]. Existing native
`ha-contract-compare` / `ha-contract-publish` handle recorded comparison and
publication, including exporter-failure summaries (exit 2), not upstream export.
The workflow calls those native commands and retains the approved fixtures.
Proposed disposition for the two remaining exporters: preserve approved
recorded fixtures and native comparison, then retire obsolete exporter/caller
paths only after the HA evidence gates. No legacy installation is changed.

### `tools/lab/forms-soak`: optional isolated support rig (3)

`Invoke-FormsSoak.ps1`, `Redaction.ps1`, `Test-Redaction.ps1`.

This slice, [5739](https://github.com/danswett/agent-bridge/issues/5739), removes scripts, stub and
CI/catalog callers; README/task recipe is archived and first-run evidence retained, not a merged receipt.
The counts above remain the pinned December 5 inventory, not current installed state.

Owner: native lab/support parity, [4956][i4956]; task recipe [4951][i4951].
Native replacement and installed-task cleanup remain separate work. The optional
recipe is historical; no live rig run, load test or test-session launch follows.

### `spikes/s1-console-injection`: historical experiment (4)

`live-copilot.ps1`, `old-injector.ps1`, `run-s1.ps1`, `target.ps1`.

Owner: scaffolding retirement, [4958][i4958]. Proposed **delete**, retaining
the S1 results and native injector regressions. They are historical spike
interfaces, not proof of safe deletion from an external installation.
Do not rerun the live experiment to justify retirement.

## Scheduled tasks and hidden PowerShell

Owner: task/job retirement [4951][i4951], with the parity owner named above.
These are checked-in definitions/recipes, not observations of installed tasks.
The [inventory's task/payload rows][tasks] are the canonical detailed evidence.

| Source / task family | Replacement boundary or disposition |
|---|---|
| `build/shadow-week.ps1`: `AgentBridgeShadowHost_<sid>`, `AgentBridgeShadowRun_<sid>` | Native isolated job lifecycle; preserve backup, failure rollback and prior task state. |
| `build/shadow-soak-vm.ps1`: `AgentBridgeSoakTunnel`, `AgentBridgeSoakDriver` | Native owned tunnel/driver jobs, then retire generated PS payloads. |
| `build/rehearsal-azure-vmw.ps1`: `Rehearsal job <id>`, `Rehearsal Hyperloop Server` | Native bounded rehearsal process/jobs, with expiry, outcomes and cleanup ownership. |
| Same file: `Rehearsal WSL Docker` | Keep needed non-PS payload; replace PS registration orchestration, not blanket deletion. |
| `tools/AgentBridge.Rehearsal/SoakDriver.cs` | Remove embedded pwsh task restart through a native scheduler boundary; a C# driver alone is not PS-free. |
| `tools/lab/forms-soak/README.md`: `FormsSoak` | Historical recipe; existing tasks are not inspected or removed and need separate authorized cleanup. |
| `host-transport-evidence-runbook.md`: `SG-relay-drop-revert` | Native fail-safe rollback before removing the elevated firewall dead-man recipe. |
| `src/AgentBridge.Local/ScriptTaskPlan.cs`: user-named task in `\Slipgates\` | Open product-scope question: remove fleet dependence without silently deleting the person's optional script-credential feature. |
| `src/AgentBridge.App.Core/HostManager.cs`: `AgentBridgeHost_<profile>_<sid-hash>` | Preserve existing native executable autostart; it is not PS debt. |
| `src/AgentBridge.App/SelfTest.UpdateCaptures.cs`: `Uia` | Native out-of-process UI Automation helper, preserving raw-tree visibility, restored rail and timeout/unreadable checks; no in-process substitute. |

Legacy `AgentBridgeDaemon_<id>` / `AgentBridgeDevBoxKeepAwake_<id>` task names
in host migration code identify external agent-ha-bridge installations, not
new task definitions owned by this repo. Preserve the existing
[migration and rollback contract](../parity-checklist.md); this doc authorizes
no task stop/deletion and no third-party/vendor task change.
Fleet/external installed tasks and copy trees remain in [4959][i4959], not a
second machine-specific inventory here. A future authorized installed-state
cut must reconcile exact identities, generated PS and VBS/CMD launcher chains.

Every `.github` workflow/action PowerShell declaration, job default and
shell-less Windows `run` block is a separate caller boundary. Native commands
inside `pwsh` do not close it. Use the [canonical shell table][shells]; do not
carry its historical counts forward as a current measurement.

## Proposed slice order

This is dependency order, not a new Product rank or permission to launch.
Apply the [standing size rule][caps]: each proposed implementation slice below
targets **at most 380 WHOLE**, below the sensitive soft cap, including code,
tests, docs and deletions; these are planning budgets, not measured promises. Split
before editing if measured scope would exceed it. Never cram a whole directory
into one PR or inherit another head's exception.

| Order / repeatable slice | Deliverable and prerequisite |
|---|---|
| 1. One already-native caller | Finish owned caller work first: 4962 desktop action, 5359 known-flake workflow, 5153 release spacing. Each remains its owner's cut; no duplicate implementation. |
| 2. One self-contained evaluator/test pair | Retire a retained pure helper only when its native command covers its negative cases; update that helper's direct callers and catalog references. |
| 3. One runner/adapter boundary | Port one remaining quality/build/ops gather, execution or publication seam with fake adapters and explicit failure propagation. Predicates alone cannot close the source row. |
| 4. One workflow caller | Cut one workflow file's script/inline glue to a native invocation and non-PS shell; preserve outputs and step/job failure. Follow [native-port caller rules][ports], including the interim Quality build in no-build jobs. |
| 5. One package/evidence seam | Migrate signing/bootstrap, package provenance, desktop restoration or UI Automation independently, retaining its security and evidence tests. |
| 6. One task-family planner, then adapter | First native pure task/rollback plan and tests; next native authorized lifecycle adapter; next caller/recipe cut. Split these rather than deleting protections for size. |
| 7. One obsolete source/test deletion | After caller/parity closure, remove one bounded group, preserving historical evidence and required tests; large legacy scripts need several retirement slices. |
| 8. Product-only exit evidence | Separately commissioned Quality/SRE acceptance on disposable Azure VMs; verify no Fleet/HA/PS dependency, recurring repair or hidden launcher. Inventory closure is not beta PASS. |

Where do replacements run? Generic effects remain on the target product host;
repo-side policy runs in repository automation, never a designated coordinator
machine. On node loss, unresolved effects stay unknown and reconciliation
precedes retry; do not launch a replacement based on absence alone.
State lives in the product-owned durable coordination boundary or the existing
repo-provider evidence records, as specified by the owning design. No new
OneDrive ledger, scheduled writer, secret store or machine-specific home is
proposed. Task-local process state cannot be the sole authority for repo claims.

Follow-ups, not blockers for this design-only slice: resolve the optional
user-script feature boundary under [4951][i4951]; confirm each signed-tool
bootstrap and native lifecycle adapter's actual parity before its cutover;
reconcile installed copies/tasks only through separately authorized work.
Keep provider-auth and broader beta authority questions with their canonical
contracts, not an inventory-driven decision.

[inventory]: ../beta-exit-powershell-inventory.md
[tasks]: ../beta-exit-powershell-inventory.md#repository-task-definitions-and-generated-payloads
[shells]: ../beta-exit-powershell-inventory.md#workflowaction-shell-callers
[product]: beta-p0-portable-fleet.md
[launcher]: native-launcher.md
[quality-tool]: ../../tools/AgentBridge.Quality
[cut]: https://github.com/danswett/agent-bridge/commit/fb2b0157a54e97e6709e454a26586d5dbdf4f3a0
[boundary]: https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349
[pack]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-engine-boundary-blueprint-pack
[caps]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md
[ports]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md
[i3237]: https://github.com/danswett/agent-bridge/issues/3237
[i4859]: https://github.com/danswett/agent-bridge/issues/4859
[i4950]: https://github.com/danswett/agent-bridge/issues/4950
[i4951]: https://github.com/danswett/agent-bridge/issues/4951
[i4952]: https://github.com/danswett/agent-bridge/issues/4952
[i4956]: https://github.com/danswett/agent-bridge/issues/4956
[i4958]: https://github.com/danswett/agent-bridge/issues/4958
[i4959]: https://github.com/danswett/agent-bridge/issues/4959
[p4962]: https://github.com/danswett/agent-bridge/pull/4962
[p5153]: https://github.com/danswett/agent-bridge/pull/5153
[p5264]: https://github.com/danswett/agent-bridge/pull/5264
[p5359]: https://github.com/danswett/agent-bridge/pull/5359
