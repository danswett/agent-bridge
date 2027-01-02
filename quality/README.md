# Quality: the test harness, its rings and its plan

*Proposed 2026-11-02, Pacific. Status: phase 1 under way, tracked in #357. Merged so far:
test categories (#375), CodeQL, dependency review and workflow lint (#361), coverage and
timing (#363), the selector and `quality/run.ps1` (#362), CI's plan, selected jobs and
`quality-gate` (#436), CI throughput: drafts run the fast ring, CodeQL per language, caches,
fewer jobs and a sharded PWA (#459), and the nightly flake hunt (#509). §1 describes the
starting point.*

This folder tracks every test this repository runs, where and when each one runs, and what
it costs. It also holds the plan for growing the tests into a harness we can repeat, from a
developer's inner loop to a release. [catalog.yml](catalog.yml) lists every suite, existing and
planned, and is the source of truth the tooling below reads.

The manual `update-gap.yml` measurement uses `dotnet run --project tools/AgentBridge.Quality -c Release -- measure-update-gap --publish <app publish> --work <scratch directory>`.
It packs throwaway 1.0.0/1.0.1 copies, runs five demo-only updates, prints per-run timings and medians, and fails on a missing window, wrong version or updater failure.
Defaults: `--runtime win-x64`, `--runs 5`, `--vpk vpk`. Hooks are guarded from the host unless `--real-hooks` is set; that option is only for disposable runners. Each run bounds window/updater waits at 120 seconds and process cleanup at 15 seconds; the parent uses `--waitPid`, not the app's parent-wait path.

The native quality CLI retains the host-class weights splitter:
`dotnet run --project tools/AgentBridge.Quality -- host-shards --shard 1 --of 3`.
It prints the same inclusion filter for shards 1..N-1 and exclusion filter for the last
shard; unlisted classes always reach the last shard and suffix collisions stay together.
`--weights FILE` overrides `quality/baselines/host-test-class-seconds.json`; `--of` defaults
to 3. One shard prints an empty line; invalid numbers or an empty multi-shard filter fail.
`HostShardsTests` ports the offline coverage, uniqueness, stability and balance checks
to the existing quality-tool product tests, without a PowerShell process or workflow change.

`agent-bridge-quality validate-halt-list --path ops/halts.json` validates the release halt schema offline (silent success 0, invalid/unreadable policy 1, invalid arguments 2).
`halts-upload.yml` builds and runs this command from the same current-main checkout as the policy.
The offline upload suite needs a Release Quality build and exercises that native validator with fake GitHub calls.
`build/validate-halt-list.ps1` remains for the publisher and its regression caller; this cut does not retire them.

### PowerShell retirement ratchet

`agent-bridge-quality powershell-ratchet [--base REF] [--repo DIR]` counts indexed
`.ps1` paths case-insensitively, not untracked files or `.psm1` modules.
`quality/powershell-ceiling.txt` is one integer line, currently 67. Stage script deletions and the lowered
ceiling together: both the script count and ceiling come from the Git index, so
unstaged ceiling edits or deletion do not affect the result. Counts above or below
the ceiling fail; raising both count and ceiling also fails against the merge base with `--base`
(default `origin/main`). A base without a ceiling uses its actual tracked count.
Missing/malformed evidence fails closed; exit 0 is valid, 1 is a ratchet/evidence
failure, and 2 is invalid arguments. The command only reads local git and files:
no fetch, script execution, workflow wiring or required-check change.
Each Git child enforces `GIT_NO_LAZY_FETCH=1`, so missing objects in partial/blobless
clones fail instead of being fetched implicitly, regardless of the caller's setting.

### Offline complete product-shard evidence

`agent-bridge-quality product-shard-gate-offline --context context.json --results DIR`
reuses the existing product gate with explicit input, no environment reads, network or
child processes. The context is a JSON object with exactly eight case-sensitive string
fields (including the JSON-encoded OS plan):

```json
{"GITHUB_SHA":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","GITHUB_RUN_ID":"123",
 "GITHUB_RUN_ATTEMPT":"2","PLAN_RESULT":"success","PRODUCT_SELECTED":"true",
 "WHOLE_RING":"false","PRODUCT_OS":"[\"ubuntu-latest\"]","PRODUCT_RESULT":"success"}
```

The command preserves complete-plan, exact SHA/run, positive older-or-current attempts,
ARM-only failures and aggregate-result agreement. Exit 0 accepts, 1 refuses unreadable
or invalid input/evidence (including malformed Unicode in the nested OS plan or shard
fields), and 2 rejects arguments. Refusals do not echo malformed Unicode input. This
validates supplied claims, not their provenance. The environment-driven
`product-shard-gate` and all active callers, workflow gates, selection and test execution
remain unchanged.

### Offline stale-PWA alarm

`agent-bridge-quality stale-pwa --config-path config.js --newest-path newest.json [--max-age-hours 24]`
preserves the alarm's workflow annotations, step-summary lines and 0/1 fresh/stale-or-unreadable
exit codes. It reads files only; the scheduled workflow still owns both read-only GETs.
The `stale-pwa` catalog suite runs `StalePwaCommandTests` and `StalePwaWorkflowTests`
in CI's existing product job; no separate PowerShell script or light-job test remains.

### Merge-rule freeze alarm

`agent-bridge-quality merge-rule-freeze --repository OWNER/REPO [--success-minutes 90] [--queued-minutes 30]`
reads merge-rule's runs with `gh api` (read-only) and exits 1, with `::error` lines and step-summary
lines, when no merge-rule judge job (`merge-rule-sweep-v1` or `merge-rule-scoped-v1`) succeeded in the window
(a green run whose backstop skipped the judge does not count), a run failed to start (`startup_failure`) in it,
a run has had zero jobs past the queued limit (admission held, as on Dec 17), or a run's queued, pending
or waiting job is past that limit (no runner, or held by a lock). Downstream merge-step and carry jobs are
not judged. Runs older than 6 hours are skipped as ghosts (Dec 7's zero-job runs GitHub will not cancel, Dec 17's
holder); a freeze that outlives that is still caught by the judge window. A read is retried once; a lasting failure fails closed (UNKNOWN).
`merge-rule-freeze.yml` runs it every 15 minutes on a hosted runner;
it never cancels, judges or posts. A full hosted queue delays that run too, so a fleet tick with `gh`
signed in runs the same command locally:
`dotnet run --project tools/AgentBridge.Quality -c Release -- merge-rule-freeze --repository danswett/agent-bridge`.

### Offline package release notes

`agent-bridge-quality release-notes render --snapshot input.json --commit COMMIT --out notes.md [--most N]`
renders the package Markdown locally (default: 15 bullets). The JSON object requires
`latestTag` (string or null) and `compareSubjects` (string array in GitHub's oldest-first
order, or null); `commitSubject` is an optional string or null. Use null explicitly for
unavailable sources. Empty/unavailable compares fall back to the commit subject, then
`Built from COMMIT.`, with a visible `degraded` diagnostic. Invalid input/I/O exits 2.
Only the supplied output is written, in UTF-8 without BOM, with LF between bullets and a
platform trailing newline. The renderer does not read GitHub.
`release-notes gather --repository OWNER/REPO --commit COMMIT --snapshot FILE` adds read-only `gh` gathering (inherited `GH_TOKEN`/login), preserving null/unavailable and empty results for render; failed reads degrade and snapshot I/O fails with exit 2.
`app-full.yml` and `ci.yml` build the Quality tool before gathering to `out/app/notes.snapshot.json` and rendering `out/app/notes.md`, checking both exits before packaging. The signing job builds the notes tool before Azure sign-in, never rebuilding the app. Publishing/signing admission is unchanged. `build/release-notes.ps1` is retired; native fake-read tests pin package Markdown bytes, including ordering, overflow, Unicode and degraded fallbacks, without PowerShell.

### Native Pages rollback fence

The Pages gate uses its already-built Quality tool:
`agent-bridge-quality pages-rollback --history history.json`. The local snapshot contains
GitHub's `total_count` and `workflow_runs`, or `unreadable: true` when the read failed.
The command reads no environment variables, writes no files and prints only JSON
(`held`, `fence`, `reason`, `loud`); exit 0 is a decision, exit 2 a loud held refusal.
The workflow removes its temporary snapshot and retains held refusals as skipped
deployments with their reason, as before. `PagesRollbackCommandTests` owns the native
fence cases; the shared Pages script tests still exercise the workflow adapter.

Known edge: runs are matched by exact run title. A renamed title, or a `Pages rollback`
run deleted or aged out by retention, leaves the fence open. A newer green commit past
the rollback's fence also clears it by design.

| Read | For |
|---|---|
| [catalog.yml](catalog.yml) | Every suite: kind, ring, platforms, runner, triggers, command, baseline, status |
| §1 | What exists today, and the gaps |
| §2 | The rings: what runs when |
| §3 | The kinds of test, and the plan for each |
| §4 | Choosing tests from what changed |
| §5 | Coverage, timing, flakes, and where results go |
| §6 | The lab: disposable Windows, Linux and macOS machines |
| §7 | Release channels and promotion |
| §8 | The plan, in phases |
| §9 | Decisions for the owner |

`ha-contract-compare --recorded DIR --upstream COMMIT --out-dir DIR [--fixtures DIR] [--export-exit CODE --export-log FILE]` compares the eight recorded HA artifacts offline. A failed exporter produces exit 2 and a summary with its last 40 log lines, without requiring recorded fixtures. `ha-contract-publish --code 0|1|2 --out-dir DIR --repository OWNER/REPO [--run-url URL] [--dry-run]` preserves drift-issue publishing (dry-run only reads GitHub). The workflow uses these native commands; only source-checkout recording remains in the existing exporter. The Test/Publish drift scripts are retired; committed fixtures are unchanged.

### Adding a native Quality command

`ci-waste --runs-file snapshot.json [--limit N]` replaces the offline PowerShell
CI-waste report; it never calls GitHub. The snapshot contains `workflow_runs` and
optional per-run `jobs` (the complete list, with name/status/conclusion/started_at)
and `plan` (`changed_files` and `long_jobs` arrays). Missing evidence stays UNKNOWN.
It preserves the latest-PR-run window, finish-proxy limitations and separate
cancelled, superseded and failed-then-replaced signals; no durations are rounded.

`GitPush.Push` is internal child-process support for the native revert-culprit
command, not a registered command or a caller cutover. It requires the caller's token,
appends a reset and authorization header to inherited numbered `GIT_CONFIG_*` entries only in
the push child's environment, disables tracing, and masks credentials on failures.
An empty inherited `GIT_CONFIG_COUNT` is treated as unset. Any nonempty inherited
`GIT_CONFIG_PARAMETERS` is refused before git starts, with a fixed error that never
echoes its contents: Git applies it after numbered entries, and refusing the entire
mechanism avoids duplicating Git's quoting parser. Callers must use numbered
entries for inherited configuration; empty or unset parameters remain supported.
`GitPushTests` uses the native `AgentBridge.FakeGit` executable offline; it makes no
network requests. The existing PowerShell command and workflow remain unchanged.

In the command's own file, annotate a static `int` handler taking
`IReadOnlyList<string> args, TextWriter output` with
`[QualityCommand("verb", Usage)]`, where `Usage` is its constant help text.
The registry discovers handlers once at startup and supplies arguments without the verb.
Parse new options in that file; do not edit `Program.cs` or its legacy shared option lists.
Help order is the attribute's optional numeric order (default 100), then verb ordinally;
existing commands keep their historical order. Duplicate verbs or invalid signatures fail startup.
Add focused command tests and a NEW `tests/AgentBridge.Quality.Tests/CommandPins/<verb>.json`;
do not edit a shared help snapshot, dispatch list or argument switch.
Each pin has `Order` (the command's numeric order, pinned against accidental reordering),
`Args` (use `$REPO` for the throwaway repository), `Code` (null means
`ArgumentException`), `Text` (an ordinal expected substring), and `Usage` (exact help
lines, including indentation; a final empty string pins a trailing source newline).
The registry tests discover every pin, reject missing/orphan pins, dispatch with
`MemberData`, and compare the complete help exactly in registry order. Only source
checkout line endings are adapted; LF block separators and the final newline stay pinned.

## 1. Where we are (2026-11-02)

The `arm64-foreground` composite action calls the native quality CLI's
`arm64-foreground` command through Bash using the hosted Arm64 image's installed
.NET 10 SDK, even before callers' SDK setup. The
[image inventory](https://github.com/actions/runner-images/blob/main/images/windows/Windows11-Arm64-Readme.md)
lists both tools. The action performs no SDK installation and has no setup-action
or PowerShell fallback; a missing suitable SDK fails the command. The command keeps
the known account-popup match, dismissal sequence and delays, foreground logs,
retained-popup failure and no-popup warning rule. `CiPlanTests` covers the five
popup/probe outcomes with every desktop boundary replaced and enforces the single
direct-command action chain; offline tests never send input or open a window.

The base is strong. CI already tests what ships, not just the code:

- **.NET:** 2,569 xUnit tests in 10 projects on Windows x64, Windows Arm64 and Linux. They
  take 2 min 45 s on one machine, build included. The three slowest projects take most of
  that: Host.Delivery (1 min 46 s, with real console injection), HomeAssistant (1 min 9 s)
  and Host (1 min 6 s).
  App tests keep a UI thread per test, but start only `maxParallelThreads` collections
  at once (one per core by default). #660 verified that their custom runner bypassed
  xunit's collection limit; the cause of the simultaneous CI stalls remains unproven.
- **Binaries as they ship:** the NativeAOT injector types into a real console, and the NativeAOT
  hook is started fresh for each event. The relay container runs read-only, as it ships. The
  packaged WinUI app runs its `--self-test` (UIA, every theme resource), Setup.exe installs
  silently, and the installed copy self-tests again. Each runs on x64 and Arm64.
- **Integration:** the HA connector runs against a disposable Home Assistant and Mosquitto.
  A daily job records agent-ha-bridge's contract again and reports drift.
- **PWA:** 26 Node unit files, then 22 Playwright specs in Chromium and WebKit against the
  published build's CSP, and end to end through the dev stack's relay.
- **Design:** generated files are checked against `design/`, and every theme is checked for
  contrast.
- **Relay:** smoke-tested on staging with a throwaway account, two Noise devices, push and
  blobs. Production follows staging smoke automatically on `main`, with production smoke and
  same-job digest recovery on failure; see [relay deployment](../docs/relay-deploy.md).
- **Live:** the migrate-and-rollback rehearsal on Azure VMs ([parity-checklist.md](../docs/parity-checklist.md),
  automated in part by `agent-bridge-rehearsal`), and the shadow soak on a disposable Azure VM driving real
  Copilot, Claude and Codex sessions.

The gaps this plan closes:

1. **No selection.** Every PR runs everything (CI's 11 jobs, whatever it touched). A
   docs-only PR waits for the Arm64 app package. Locally there is no command smaller than
   `dotnet test AgentBridge.slnx`.
2. **No rings.** Every merge to `main` is a pre-release that installed apps take within
   30 minutes. So PR CI is the only gate before real machines run the code. The live and
   VM checks run only by hand. The clean-VM lab (§6) has an agreed contract
   ([lab/README.md](lab/README.md)) but no run: only a provisioning draft that refuses to
   apply exists.
3. **No coverage, no timing history, no flake record.** #101, #129, #241 and #266 were each
   found and chased by hand.
4. **Security is review-only.** There's no CodeQL, dependency scanning, secret scanning,
   container or IaC scanning, or fuzzing. That's despite a threat model ([design.md §5.1](../docs/design.md))
   that names parsers fed by untrusted parties.
5. **Performance is measured once, not guarded.** The §5.9 load model, the 40 KiB upsert
   budget and the hook's latency all have numbers, but no test fails when they regress.
6. **Accessibility is partial.** Contrast and some ARIA are covered. There is no axe scan, no
   Axe.Windows scan, no keyboard-only pass and no screen-reader checklist.
7. **macOS, iOS and Linux live.** The Apple clients' SwiftPM tests (about 35 files on
   `codex/apple-*`) and the macOS tmux delivery tests have no CI. The Linux host has unit
   tests but no live run since the disposable Linux rehearsal VM was deleted.
8. **Agents drift.** Copilot CLI, Claude Code and Codex change their transcript formats in
   new releases. Today we find out on a real machine.

## 2. The rings

Each ring runs everything in the rings below it, plus its own suites. The rule is
**fast and selected near the developer; complete and real near the user.**

| Ring | When | Budget | What runs | Where | Blocks |
|---|---|---|---|---|---|
| **0 Inner loop** | On demand, and as a pre-push hook | < 60 s typical | The suites a change reaches (§4), unit and component only, on this machine's OS; secret scan of staged files; design check if `design/` changed | Developer machine or agent session | Nothing; it's advice |
| **1 PR gate** | Every push to a PR that isn't a draft, and marking one ready for review | < 15 min wall | Selected suites on every OS they declare, plus the sentinels (`protocol`, CodeQL, dependency review). Shipped-binary checks (AOT, container, package) when reached. axe for PWA changes. Diff coverage | GitHub-hosted runners | Merge (one required check: `quality-gate`) |
| **2 Main** | A merge to `main` that changes what decides selection, or whose base can't be proven, before publish; any other merge to `main` runs ring 1 for everything since that base (§4.7) | < 30 min | **Everything** hosted, on every platform: upgrade by delta, WinUI and Apple UI tests, a11y scans, benchmarks recorded, SBOM and attestation, container scan, relay staging smoke | Hosted runners and staging | Publishing to the `dev` channel |
| **3 Nightly / candidate** | Nightly on `main`'s head, and on demand for a candidate | < 3 h | Lab VMs: install the dev build on clean Windows x64 and Arm64, Linux and macOS. End to end with simulated agents, then real agents. Agent drift. Perf on quiet machines against baselines. Relay load and DAST on staging. Fuzzing | Lab (§6), staging | Promotion to `beta` |
| **4 Release** | Before promotion to `stable` | Hours to days | Migrate and roll back from the S0 snapshot. Shadow soak gate. iPhone PWA and screen-reader checklists. A release-readiness report | Lab, real devices, the owner | Promotion to `stable` |

Proposed CI rings R0 to R4 and a release train apart from merge CI: [validation rings and release train](../docs/design/validation-rings-and-release-train.md).

**Drafts run the fast ring** (#459). Runners are what every session waits for, and a work in
progress pushes often. So a push to a draft PR runs, in CI:

- ring 0's selected suites on Linux only, with ring 0's in-process test filter (no `Process`,
  `Network` or `HomeAssistantIntegration` tests);
- the catalog check (the plan job);
- the silent-revert guard (#4465), a warning-only step of that job;
- once the PR is ready (never on a draft or a main push), the merge rule's static rules in that job
  (`merge-rule-static`): `size_cap` on merge-rule's own facts (main's current `quality/merge-rule.yml`
  and GitHub's compare of main...head), which fails that step with merge-rule's own text and fails
  quality-gate's `Within the size cap` step; the plan itself goes on, so an over-cap head still gets its product
  selection and its product tests (#10412), and merge-rule, which judges the size cap itself, still blocks it. And
  `outcome_guard`, a warning only, since the description can satisfy it (a failed read warns too).
  A stack layer, a pull request into another pull request's branch, is sized on that branch...head, its own change:
  sized on main...head the whole stack under it counted, the plan failed and none of a layer's shards ran (Dec 18:
  a 294-line layer read as WHOLE=714; 142 layers open). Each layer obeys the caps by itself, and because merge-rule
  posts on no layer, a layer whose compare can't be read fails here. A layer's run tests it merged into its base
  branch, not main, so a stack is validated by its top once main is merged into its lowest layer and carried up.
  The layer's size here is a convenience, not the gate: it is measured from the base branch by name, which can move
  or be chosen to already hold most of the change, and a re-run can measure differently. The judge of a stack is
  merge-rule on its top, which sizes each layer from the lower layer's pinned commit;
- the repository guards (`repo-guards`, below), native checks of the tracked files that fail that job in seconds, on every pull request and main push;
- the machine-name scan (`machine-name-scan`, Chief rule Dec 15), a step of that job on every pull request and main
  push: a line the change adds that names a fleet machine (MachineNameScanTests' and NeutralMachineNameTests' rules)
  fails the plan with its file:line, in about a minute;
- actionlint (Workflow lint) when a workflow changes.

There's nothing on Windows, no browsers, no CodeQL and no dependency review, and the
workflows HA contract drift, IaC scan and Relay (its template build, image and staging) wait
too. A draft's result says plainly that it's partial: the plan's summary opens with it, and
`quality-gate` adds a notice. Marking the PR ready for review runs ring 1 and those workflows on
the same head, and so does every later push while it stays ready. A draft's gate reports as
`quality-gate (fast ring)`, never as the required `quality-gate`, so its green can't stand in for
ring 1's on the same head: nothing merges on the fast ring alone.
A docs-only draft runs just `plan` and the gate.

**A landing train's candidate** (docs/design/landing-train.md, slice T4; nothing opens one yet). The train will test a
batch as a pull request from `landing/NAME` into main, so the ring every pull request gets tests the batch's tree. The
plan job's `LANDING_CANDIDATE` value (an expression, no script) knows that pull request by its author and its head branch together, both from
the event: the login in the repository variable `AB_LANDING_TRAIN_LOGIN` (unset, none is a candidate; the author must be a bot, so a person's login set there matches nothing), this
repository, and a `landing/` head. No label and nothing in the tree can claim it. A candidate skips two plan steps only:
the wait for review receipts below, and the size cap above (it is several reviewed pull requests at once). Every job, gate
and runner choice is the same as for any ready pull request. A candidate is never merged: the merge rule is unchanged, so
it still requires receipts on the head and still applies the size cap (`CiMainPathTests`).

**Test after review** (owner order; off unless the repository variable `AB_CI_TEST_AFTER_REVIEW` is `true`, so it is
switched without a PR). A ready same-repo PR also runs only the fast ring until both review receipts, the
`independent-review` and `independent-review-2` statuses at `success`, are on its head. The plan's
`Review receipts on the head` step reads them and sets the `fast-ring` output, and its gate reports as
`quality-gate (fast ring)`, as a draft's does. If the step can't read the statuses, it fails open to the full ring.
When the second receipt lands, `ci-after-review.yml` (main's copy, on that `status`) re-runs the head's fast-ring
CI run in full. If the run is still going, it cancels it first. The re-run plans again, sees both receipts and runs
ring 1, so the required `quality-gate` still only ever comes from a full run. The run's own finish (`workflow_run`
of CI) is a second wakeup making the same check, so a run whose plan or cancel outlasts the status wakeup's 3-minute
wait is promoted when it finishes. Both act only on the run's current attempt, and only while the PR is still open
and ready with this commit as its head, checked again just before the cancel and the re-run: a push in between
leaves the old run alone.

Escalations within ring 1:

- **Security-sensitive paths** (`security_sensitive: true` in the catalog: Transport, Local,
  Relay, signed commands, authorization) add the security suites. They also label the PR
  `security-review`, which records AGENTS.md rule 5 rather than relying on memory.
- **Labels** let a person ask for more on a risky PR: `test:full` runs ring 2 on the PR,
  and `test:lab` runs ring 3's simulated end to end on the PR's build.
- **Unknown paths** that no rule matches run the full ring. A selector must never decide
  "nothing to test" by mistake.

## 3. The kinds of test

Each suite in the catalog has one `kind`. The plan for each kind follows.

### 3.1 Functional

`install-trivy` uses the .NET quality CLI's `trivy-db` command: try mirror.gcr.io,
then ghcr.io after any failed download; require exit zero and `db/trivy.db`.
Only after both fail may it copy main's saved database with metadata under 48 hours old.
Native `TrivyDbTests` cover this without PowerShell or registry access.

- **Unit and component** (exists). Keep the house style: names read as sentences, each test
  fails without its change, and no test is ever weakened to get green.
  - Add a `Category` trait only where a project mixes speeds: `Process` for tests that start
    real processes (InjectorIntegrationTests, HookProcessTests), `Network` for those that bind
    sockets. Ring 0 can then skip `Process` in the slow projects. Untagged means unit.
- **Contract** (partial). Records and signed commands have one set of protocol vectors under
  `docs/protocol/vectors/`: every Protocol v1 record, valid and must-refuse, and the signed
  command envelope. C# and the PWA replay them (#454), and Swift should too once `apple-core`
  exists, so a field renamed in one client fails in all of them. The Noise transcripts are still
  in `spikes/s2-noise-interop`, and the channel framing (`{id, op, data}` and its replies and
  events, in `AgentBridge.Transport`) has no vectors yet.
- **Shipped binaries** (exists). Keep testing the AOT injector, the AOT hook, the container,
  the package and the installer as they ship. Add **upgrade by delta** from the last
  published release (`app-upgrade`), since every installed copy updates that way and only a
  fresh install is tested today.
- **Integration** (exists for HA). Add `agent-drift` in ring 3: the ha-contract-drift method
  applied to the agents. Each night it installs the newest Copilot CLI, Claude Code and
  Codex in a lab VM, records a scripted session's transcripts and hook payloads, and runs
  host-core's parsers over them. It fails and opens an issue when a format moves.
- **End to end, simulated** (planned, ring 3, and ring 1 by label). Add simulated agents
  under `tests/AgentBridge.AgentSim`, growing `AgentBridge.ConsoleEcho`. Each one writes
  real-format transcripts (replayed from the recorded corpus, design.md §6.4), runs the real
  hook, and accepts typed answers. The installed app and host then run every parity
  scenario (E1–E18) on every OS with no agent account, no allowance and no nondeterminism.
- **End to end, real agents** (partial, ring 3). Generalize the shadow soak driver
  (`agent-bridge-rehearsal soak`) from "compare with agent-ha-bridge" to "run the scenario
  list and check the outcome". It runs nightly on the lab with test accounts and per-agent
  caps, as the soak already does for Codex.
- **UI**:
  - **WinUI:** grow the `--self-test` path into a UI Automation suite (`winui-ui`, FlaUI) on
    hosted runners. It covers every page, keyboard-only use, light, dark and high contrast,
    and pictures compared with a tolerance. Hyperloop on lab VMs records what a person would
    see for the release report.
  - **Apple:** XCUITest against a demo host (`apple-ui`), on hosted macOS runners and the
    iOS simulator.
  - **PWA:** Playwright, as now.

### 3.2 Performance

Hosted runners vary too much to gate on absolute numbers. So ring 2 records and ring 3
compares, on a lab machine kept for that and nothing else.

| Suite | Measures | Gate |
|---|---|---|
| `perf-hook` | The hook's start-to-reply time, cold and warm, with the host up and down. Every agent waits on it at every event | Ring 1, against a budget set from the first baseline, with generous headroom |
| `bench-micro` | BenchmarkDotNet: Noise, protocol encoding, upsert building, transcript tailing, session ordering, markdown | Ring 3: more than 10% slower than the rolling baseline, confirmed on rerun |
| `perf-host` | Replays the 449-session corpus (design.md §5.9): start time, idle and busy CPU and memory, discovery time, frames and bytes per minute, every upsert within 40 KiB | Ring 3, against §5.9's table |
| `perf-relay-load` | Simulated users at §5.9's load, scaled up (S9): connections, frames/s, p95 latency, replica memory, blobs, a rolling restart under load | Ring 3 on staging; ring 4 before a production relay change |
| `perf-clients` | PWA Lighthouse budgets and a 300-session list; WinUI and Apple cold start and scrolling 300 sessions (the Apple branch's fixtures) | Ring 3 |

Baselines live in `quality/baselines/` as small JSON files, one per suite and platform, and
change only by PR. A regression is accepted on purpose by updating the baseline in the PR
that causes it, with the reason in the PR. How to run `perf-hook` and `bench-micro`, read their
numbers and update a baseline is in [perf.md](perf.md).

### 3.3 Security

Mapped to the threat model, so each untrusted party has tests aimed at it:

| Threat (design.md §5.1) | Tests |
|---|---|
| The relay operator and network: can't read, forge, replay or reorder | Transport tests (exists). Plus a tagged `Security` suite: replayed, reordered, truncated and cross-account frames refused. Relay DAST with ZAP on staging (`relay-dast`). Fuzzing relay frames and Noise messages |
| A stolen GitHub account: can register, not act | Roster and signed-command tests (exists). Plus device approval with a matching code once #55 lands |
| Other processes of the same user | Local pipe ACL tests (exists, `local-api`). Fuzzing the pipe's framing |
| Agents (prompt-injected) | Delegate-name cleaning, bidi and invisible characters (#220, #263). The §6.3 invariants. Folder trust never answered remotely. Fuzzing transcript lines and hook stdin |
| Supply chain | CodeQL (C#, JS, Actions, later Swift). Dependency review on PRs, plus `dotnet list package --vulnerable` and `npm audit`; every npm lockfile pins its packages by SHA-512 (#650). Secret scanning with push protection and a gitleaks pre-commit hook (a leaked signing key once forced a rotation). Trivy on the relay image. PSRule on `infra/`. actionlint and zizmor on workflows. SBOM and build provenance per artifact |

Tag every test that enforces a threat-model property or a §6.3 invariant:
`[Trait("Threat", "relay")]` or `[Trait("Invariant", "6.3.12")]`. Ring 2 then generates a
traceability table (`quality/traceability.md`) showing which properties have tests and which
have none. It extends the "§6.3 invariants, by step" table in parity-checklist.md from the
manual rehearsal to the automated tests.

### 3.4 Accessibility

- **PWA** (ring 1): `@axe-core/playwright` on every view in light, dark and forced colors. It
  fails on any new serious or critical issue. Also add keyboard-only specs (every action
  reachable, focus visible and in order) and a reduced-motion spec now that U9 adds motion.
- **WinUI** (ring 2): an Axe.Windows scan of each page the self-test visits, with high
  contrast on and off (#240 showed how those transitions break).
- **Apple** (ring 2): `performAccessibilityAudit()` in each XCUITest. Dynamic Type at the
  largest size.
- **Design** (ring 0, exists): contrast for every token pair.
- **People** (ring 4): a 15-minute screen-reader checklist per release (Narrator, VoiceOver on
  Mac and iPhone) in `quality/checklists/`. Automated scans find about a third of real issues.

### 3.5 Reliability and compatibility

- **Upgrade and rollback:** install N-1 and update to N by delta, on both channels and
  architectures. Also roll the relay forward and back with live channels open, and migrate
  then roll back (exists, ring 4).
- **Chaos, in the simulated end to end:** kill the host mid-answer, restart the relay, drop
  the network, fill the disk, change the clock. Every case must hold to the §6.3 invariants
  (an answer is never typed twice, discovery holds rather than reading absence).
- **Soak:** the shadow soak (exists) becomes a standing ring-3 job on the lab, not a one-off.
- **Flakes:** the nightly flake hunt (exists, ring 3) runs every .NET test project 10 times on
  each hosted OS and files what it finds (§5).
- **Compatibility matrix:** run the product on Windows 10 22H2 and 11 (x64 and Arm64),
  Ubuntu LTS (x64 and Arm64), macOS current and previous, iOS current and previous, the
  current and previous agent CLI versions, and Chromium and WebKit. Ring 2 covers what
  hosted runners can. Ring 3's lab covers the rest.

## 4. Choosing tests from what changed

Every suite requires `validation_plan: native` or `ha-compatibility`; missing or unknown values fail the catalog check.
This reports scope only (`validationPlan` in selected/skipped suite JSON): no selection, ring, command, job or gate changes.
The five HA-only suites are `homeassistant`, `ha-integration`, `ha-contract-drift`, `ha-contract-fixtures` and `migrate-rollback`; shared rehearsal and native checks remain `native`.

One selector, `tools/AgentBridge.Quality` (`agent-bridge-quality select`), serves both ring 0 on a
laptop, through `quality/run.ps1`, and ring 1 in CI, so both agree on what a change needs. Its
`check` command is the completeness check in step 5.

1. **What changed:** `git diff --name-only <merge-base>...HEAD`, plus uncommitted and untracked
   files locally. In CI a pull request's checkout is its merge commit, so the change is
   `HEAD^1..HEAD`: what merging adds to the base, even when the branch is behind.
2. **.NET, derived from the code itself, not hand-kept:** map each changed file to the
   project that owns it. Walk the `ProjectReference` graph backwards to every test project
   that reaches it. A file a project links in from outside its folder (a shared fixture,
   `docs/protocol/examples`) belongs to that project too. A suite that ships a project rather
   than testing one names it in `builds:` (`app-package`: `src/AgentBridge.App`), and whatever
   that project's build takes in selects it the same way: the protocol's example sessions,
   embedded in App.Core for the demo the app's self-test runs, once changed the app without
   selecting its package (#487). For example, a change to
   `AgentBridge.Protocol` reaches every test project but `transport` and `hooks`. A change to
   `AgentBridge.Relay` reaches `transport`, and through it `app-core` and `host`, because
   App.Tests and Host.Tests reference Transport.Tests, which references Relay (plus the relay's
   container and staging suites). A change to `AgentBridge.App.Core` reaches `host` too, since the
   host reads a pending switch with the observer's own reader (#10556). The graph today, each project with what it references:

   ```
   Host.Core     -> Protocol, Hooks          Local     -> Protocol, Transport
   Host.Delivery -> Protocol, Host.Core      Relay     -> Transport
   HomeAssistant -> Host.Core                App.Core  -> Protocol, Local, Host.Core
   Host          -> Host.Core, Host.Delivery, Transport, Local, HomeAssistant, App.Core
   Transport.Tests -> Transport, Relay, RelaySmoke
   App.Tests     -> App.Core, Transport.Tests      Host.Tests -> Host, Transport.Tests
   ```

   Folders, references and `triggers`/`global_triggers` match in any case, as the Windows
   build does: it compiles `src/agentbridge.host/X.cs` into `AgentBridge.Host`, which an exact
   match left to `app-package`'s `src/**` trigger alone, without Host's tests. `no_test_paths`
   stay exact, since they take tests away: a path spelled otherwise is selected like any other.
3. **Everything else:** each suite's `triggers` globs in the catalog (`pwa/**`, `apple/**`,
   `infra/**`, `build/**` and so on).
4. **Always:** the sentinels (`select: always` at that ring). Everything runs on
   `global_triggers` (the solution, NuGet config, workflows and their actions, `quality/` itself,
   and the selector and its tests). When every
   file is in `no_test_paths`, only the catalog's `docs-links` suite runs; there's no hidden
   docs logic in the selector.
5. **Fail safe:** a file that no rule claims runs the full ring. A ring-1 check fails if any
   tracked file has no rule, so new folders get a rule when they're added.
6. **Output:** JSON with the suites, the OS matrix and **why**, each suite naming the files
   that pulled it in. The PR summary shows that table, so a reviewer can see what didn't
   run and why.
7. **GitHub mechanics:** ci.yml's `plan` job checks the catalog, then runs the selector through
   `agent-bridge-quality plan`: ring 1 on a pull request and on `main`, and on a draft the fast ring
   (`--fast-ring`: ring 0, Linux only, §2). Its `tiers` output and the summary's Tier column give
   each gated job's tier, blocking or post-merge, and each post-merge leg by exact name (item 9).

   Native caller: `agent-bridge-quality plan --base REF --head REF
   --jobs product,ha-integration,app-pack,app,app-installer,light-node,light-dotnet,light-pwa` preserves the wrapper's outputs and
   summary. Options are `--ring`, `--fast-ring`, `--pull-request`, `--main-push`,
   `--compare-ring1`, `--narrow` and `--exclude-platform`; output paths default to
   `GITHUB_OUTPUT` and `GITHUB_STEP_SUMMARY`. All four CI caller branches use the native
   command with the same job outputs, narrowing, platform exclusions and failure propagation.
   `quality/plan.ps1` is retired. Native changed-file and workflow tests retain its cases;
   frozen output/summary fingerprints preserve the legacy parity oracle without executing PowerShell.

   **Main: every push runs at once.** Each push to `main` has a group of its own, its run id, with
   `cancel-in-progress: false`: none waits for, replaces or cancels another (owner P0, Dec 12: the shared
   `ci-main` group made each merge wait for the whole previous run, 18 minutes). With `AB_CI_RUNNER_POOLS`,
   a Windows shard no idle `ab-ci-main` runner can take runs hosted, and a main push admits one shard fewer than there are idle runners, keeping one for the next push's `plan` (which needs `ab-ci-main`). That reduces, but does not guarantee against, a `plan` waiting: two runs whose inventory snapshots land together can still fill the pool, and a by-hand `ab-ci-smoke.yml` run can take the kept runner (docs/design/ci-runners.md). A re-run (attempt 2 on) has its own run-id group too. GitHub promises no
   order between push runs: the merge rule passes over cancelled and unfinished whole runs,
   holds main on a completed non-cancelled run that failed or lacks required work,
   and otherwise judges the newest completed product evidence (item 9).
   So a main run's change is everything since its base. For it the plan
   reads `ci.yml`'s passed push runs on `main` (the newest 100, through the
   `actions: read` token), takes the newest covered one (below) that is an ancestor of this one, fetches
   the whole history and diffs from there, so the changes of commits whose own run was replaced,
   or went red, are tested with this one. A base older than needed only tests more; none found,
   or the runs unreadable, runs the whole ring, never "no change". A docs-only push to `main`
   runs what docs select (`light-pwa`'s link check, say), not the app or the product's builds.
   Main also reads the highest-version **published** release (never drafts or orphaned tags).
   Its base is the common ancestor of that release's commit and that passed commit, with one exception: while the first parent's
   own run is still going and the release is that parent, the base is the parent, and the run records that it relied on it (below).
   Thus green CI that skipped publishing cannot erase unpaid app changes: the next main
   head builds, tests and publishes them through the existing serialized, ordered publish path.
   Missing, unreadable or non-ancestor release evidence runs the whole ring with packaging.
   Pull requests keep cancelling a superseded run. With the repository variable `AB_CI_PR_RERUN_WAITS` set to `true`, only a first attempt does: a re-run joins its pull request's group without cancelling, so re-running an older head's run waits behind the newest head's run in progress instead of cancelling it (before, that left the newest head with a cancelled CI until it was run again), and a later push still cancels the re-run. Unset is the old behaviour. CodeQL, Dependencies, Workflow lint and HA contract drift have the same one-line gap and are not changed here. A run by hand that is a release of main (`critical-release`, or
   `release` `dev` or `train`) shares the one group `CI-release`, never cancelled in progress: a second release waits for
   the first, and a third replaces the one waiting (docs/design/validation-rings-and-release-train.md §3.10, "One release
   at a time"). Any other run by hand keeps its own group, and `plan` refuses it.
   Known docs/ordinary-test-only main changes also skip `product` through its plan output.
   The selector proves test-source ownership through the project graph: files linked into or
   referenced by shipped projects, embedded protocol examples, whole-ring inputs (including the
   selector's tests), and unclassifiable paths still run product. PRs still test changed tests;
   unknown-base main runs keep the whole ring. There are no push-trigger path filters.
   Documentation-only PRs (Markdown outside `src/` and `tests/`, or images under `docs/**`) skip
   product and app/installer shards through the existing plan outputs, not trigger filters:
   `product-complete` and `quality-gate` still finish successfully for planned skips.
   Selection/build roots (including `quality/README.md`), mixed code changes, runtime data,
   files owned by a project (including embedded protocol examples), and paths whose catalog
   triggers select product or packaging (including protocol contracts) keep their existing
   selection; this shortcut never removes their tests.

   **A main run records what it relied on (#2454).** Its plan job emits the notice annotation
   `plan-base: base=<sha> relied-parent=<sha|none>`: the commit the run diffed from, and the in-flight
   parent run it counted on to test only its own change. The merge rule's main_green, the planner and the release train's
   selector (`build/select-release-commit.ps1`) read it, so a run counts green only if what it relied on is green
   too. A run with no proven base (the whole ring runs) records the first parent it diffed from without vouching for it.
   **The first-parent shortcut.** Every push now runs at once, so a parent's run (first attempt or rerun) is often still running. On main the base is the first parent, recorded as `relied-parent`, only when all three hold: that
   parent's own run is in progress (for under 2 hours), the latest published release is that parent,
   and a passed base is proven. A running main commit's run is never cancelled by a later push, so it will test the parent's change, and this
   run tests only its own diff. With `AB_CI_COALESCE` true, the parent's run must also have a product shard out of the queue: a later
   push's `coalesce` job may cancel one that hasn't ([ci-runners.md](../docs/design/ci-runners.md), "Burst coalescing"), so this run then
   diffs from the passed base and covers the parent's change itself. Otherwise the base is the common ancestor of the passed commit and the release (the whole ring if
   either is unknown) and the run relies on nothing (`relied-parent=none`): a parent that failed, was cancelled, ran past 2 hours (a
   zombie), is queued/waiting, or whose runs can't be read is not relied on, so its change carries forward. **Release debt is unchanged**, so the shortcut
   only pays once releases keep up (or the release debt is narrowed to the app jobs, a separate decision). The record came first,
   the judges next, and this shortcut last: it is armed only after the guard has a green run on main.
   The planner honours it too: a passed run is a base for the next run's diff only if every parent it relied on, back to a run that
   relied on none, passed as well (a parent that failed or was cancelled never tested its change, so that change stays in the next diff);
   an unreadable record is not proved, so an older base tests more, never less. Nor is a missing one (no record, or no `plan` job) on a
   run created at or after `main_green.reliance_record_from`, the moment the merge rule uses; the planner carries it, and a test holds
   the two together.

   **Packaging needs an app reason over a known range (#1910).** Pull requests and main pushes
   with a proven base pass
   `--narrow app-pack,app,app-installer`: a whole-ring-only workflow or quality change does not build
   packages or installers. App source and dependencies, packaging inputs, shared build roots,
   ci.yml's packaging/SBOM steps and `install-trivy` still select all three jobs. Selection covers
   the entire range since the CI/released common ancestor when that base is known, so earlier
   untested or unpaid app changes still build. If no proven ancestor is found or the evidence is
   unreadable, main runs the whole ring without narrowing: the HEAD^1 fallback cannot prove
   that earlier app changes were packaged. Main leaves the `windows-11-arm` product leg to the daily schedule (#6331 R2);
   manual whole-ring runs remain un-narrowed. A proven docs-only range skips packaging
   even when main needs the whole ring.

   **What decides selection doesn't select for itself (#487).** Before the selector is built,
   the plan job compares the change (`HEAD^1..HEAD` on a pull request; on `main`, since its
   base) with a fixed list in ci.yml: `.github/`, `quality/`,
   `tools/AgentBridge.Quality/`, `tests/AgentBridge.Quality.Tests/`, `build/`, and any
   `Directory.*.props` or `.targets`, `*.sln`/`*.slnx`, `global.json` or `nuget.config`. A ready
   pull request or a push to `main` that touches one runs the whole ring: its `whole-ring` output, written by a step
   of its own that nothing from the change runs in, makes every gated job and every
   suite-gated step run (except unselected app and installer), `product` test the whole solution
   on all main runners (pull requests leave Arm64 to main), and the plan
   select ring 2 (with ring 1's choice beside it). Otherwise a selector or catalog under change
   would choose its own tests: a bug in `ChangedFiles`, or one line moving `quality/**` into
   `no_test_paths`, could pass a gate that ran nothing. A draft keeps its fast ring, whose gate
   isn't the required check. The paths come from `git diff -z`, NUL-separated, and any path that
   still looks quoted or holds a control character counts as touched: one-per-line output quotes
   such a path, and `tools/AgentBridge.Quality/a"b.cs` once left the whole ring off.
   `.github/CODEOWNERS` asks the owner to review changes to every path on that list.
   The linked `src/AgentBridge.Transport/ProfileFolders.cs` is also covered by the fixed list, global triggers and CODEOWNERS.

   **What this doesn't close.** On `pull_request` GitHub runs the pull request's own ci.yml, so a
   change to `.github/**` can edit this list, the whole-ring step or quality-gate's checks along
   with anything else. Such a change stays under the standing rule: an independent
   workflow review, and a check that its plan ran ring 2, before it merges. The structural guard
   is #524's `merge-rule` workflow, which runs on `pull_request_target` from the base branch's
   code, so a pull request can't rewrite it.

   The check wants every job in every workflow file named
   in a suite's `where:`, so a temporary workflow (a CI loop, say) fails it, and with it the plan:
   nothing else runs and `quality-gate` fails until the catalog lists it. Loop runs belong on a
   throwaway branch with no pull request, triggered by `push` to that branch (`workflow_dispatch`,
   for reruns with `gh workflow run --ref`, fires only once the file has run or is on `main`), or
   listed in the catalog with `status: planned`. It also checks ci.yml's wiring to the plan, which
   only names hold together: every job whose `if:` reads the plan has exactly the one gate shape
   (its own output, and it runs in the whole ring whatever the plan says, except `app-pack`, `app` and
   `app-installer`, which always require their own output to be true: the whole ring alone
   brings none of these jobs to a pull request or main push, and a pull request's or main push's whole ring leaves the
   `windows-11-arm` product leg to the daily schedule, #1249 and #6331 R2; a job whose every leg is post-merge puts
   `github.event_name != 'pull_request' &&` before it, #3209); the plan
   step's `JOBS`, the jobs gated on the plan and the plan's outputs, bound to the steps that
   compute them, agree; every check job in ci.yml is in `quality-gate`'s needs except `app-pack`, `app` and
   `app-installer`, which `app-gate` checks with the same fail-closed steps and Arm64 waiver.
   The delivery jobs (`publish-gate`, `publish`, `attest`, `relay-image-sarif`, `sign`) and the schedule's report job
   (`ring-drift`, after both gates) are each
   pinned to the jobs they follow. Both gates run `if: always()`; `publish-gate` needs both and requires both successes and
   `app-gate.outputs.app == 'success'` as top-level conditions. A run that skipped packaging cannot publish.
   The existing `merge-rule` still requires every PR check, including `app-gate`, not only `quality-gate`;
   packaging is off main's required quality path, not removed from PR or release validation.
   `sign` needs `publish-gate` with exactly the condition
   `!cancelled() && needs.publish-gate.result == 'success'`, and `publish` needs `publish-gate`
   and `sign` with exactly `!cancelled() && needs.publish-gate.result == 'success' &&
   needs.sign.result == 'success'`, its concurrency exactly
   group `publish-prerelease`, `cancel-in-progress: false` and `queue: max` (item 7), and no
   other concurrency setting `queue`; the plan's suites and
   whole-ring reach steps only as `SUITES` and `WHOLE_RING`; and each step that reads the plan's
   suites names suites the catalog has, whose `where:` names that job explicitly, in the one
   condition shape that runs in the whole ring whatever the plan selected, with an
   OS guard only for an OS its job runs on (`product`'s runners are pinned to all three there).
   The plan writes the "what runs and why" table to the run's summary, and outputs:
   - a true or false per job, from the selected suites' `where:`. So the catalog, not ci.yml,
     says which suites a job runs, and moving a suite moves its trigger. On a pull request and
     on `main` a job runs only when it's true or the whole ring runs; app and installer
     always require their own output to be true;
   - the selected suites, which gate the steps inside `product` (the AOT injector and hook,
     the build scripts, the relay container) and inside the `light-*` jobs: when the whole ring runs,
     every one of those steps runs;
   - `product`'s test projects, tested through a solution filter, still under
     `dotnet-coverage` with TRX, `--blame-crash` and the existing `--blame-hang` watchdog.
     The native Quality `dotnet-test-command COMMAND` builder also adds crash blame locally.
     It returns a JSON string so callers preserve quoting and whitespace, appends the option
     only to a leading `dotnet test` without an existing standalone `--blame-crash`
     (case-insensitive), and never executes the command. Build `tools/AgentBridge.Quality`
     in Release before invoking the product retry or shard scripts directly. Transformer
     regressions live in `DotnetTestCommandTests`; the retained
     `quality/test-product-crash.ps1` checks caller integration and successfully staged public TRX uploads.
     Public crash diagnostics are the rebuilt sanitized TRX (`public-product-results/trx/`),
     never raw execution-sequence XML; private crash-dump upload is deferred.
     A test host the watchdog killed says so, since VSTest words it as a crash ("the host process
     exited unexpectedly"): when the Blame collector's "specified inactivity time" message is in the
     run, the native `test-report` reports "killed by the inactivity watchdog after 5 minutes: last
     test running: <name>", as a job annotation and at the top of the test report, on every
     `product` leg. The name comes from the sequence log that the killed host's own results file
     (TRX) lists, so another host's log is not named for it. A host killed with no test in progress
     has no such log, and the name is "unknown". When only the console shows the kill (no readable
     TRX holds the message), every log with an unfinished test is listed, each marked "not paired".
     Kills the console shows beyond those the TRX files hold are counted in one more "unknown" line.
     Only a console line or run message that starts with the collector's message counts. A test
     that prints it at the start of a console line is read as a kill too: that run stays red and is
     not retried. If the check itself fails on Windows, the step fails and says so. A hang in the
     Windows retry gets the annotation and the report line; the step's own failure does not name it.
     Windows retries only failed cases once after checking complete TRX evidence, never a killed run.
     xUnit's run-level `[FAIL]` error diagnostic is accepted only when its exact name
     matches a failed result with error details; other run errors still fail closed.
     Definitions are indexed by test ID, preserving missing/duplicate identity rejection.
     When the whole ring runs, it's
     `AgentBridge.slnx` as before. The whole solution is always built, since projects no
     test references (the benchmarks) are compiled nowhere else on a pull request;
   - `product`'s runners, from its selected suites' `platforms` (all three when the whole
     ring runs; only Linux on a draft);
   - the test filter `product` adds: ring 0's on a draft, none otherwise (ci.yml passes it
     on only for a draft pull request, whatever the plan says).

   The jobs, and what each one's for (#459):
   - `app-pack` builds unsigned packages, publish folders, installer inputs and SBOMs once per attempt; uploads overwrite retained same-run artifacts.
     `app` and `app-installer` consume them independently; `app-gate` waits for all three before signing/publishing.
     This removes self-test/installer serialization (#6369), not proof of under-15-minute publication.
   - `app`'s published-app self-test is sharded (#1755, Part of #2454): `AgentBridge.exe --self-test <result.json>
     --self-test-shard i/n` runs the common start (display, the demo's rows) and then only shard `i` of `n`'s stages. The
     stages are named and run in a fixed order (`SelfTestStages.All`: layout, launch, approve, themes, signin, progress,
     contrast, resize); n is 1, 2 or 3, each shard takes a contiguous run of them, and without the option the one run
     does them all, as before. A pure function in `AgentBridge.App.Core` assigns them, so its tests (every stage in exactly
     one shard for every n, in order) run on every pull request. The result records `shard`, the `stages` it ran and
     `stagesAll`; `build/app-self-test.ps1 -Shard i/n` passes the option, and `build/app-self-test-join.ps1` fails a run
     whose shards are missing, doubled, of another count, or whose stages do not add up to `stagesAll`, or whose
     result names a failure. Target for three shards: the `app` check from about 12 to about 7 minutes. The CI side
     (the shard matrix, the join, the pinned check names in `catalog.yml` and `merge-rule.yml`) is Quality's to push, in two
     steps: shard jobs first run beside the whole self-test, which `app` still runs and which still decides, until three main
     runs of every shard agree with it (a shard that left out state a later stage needs, such as the launched session or
     the approval, shows there, not in a merge); then `app` stops running the whole self-test and joins the shards instead.
     The names `app (win-x64)` and `app (win-arm64)`, the one `needs.app.result` that `app-gate` reads and the arm64
     waiver names do not change at either step. Live resize stays last of its shard and measures only what its shard drew (#765).
     CI now implements the first, **nonblocking shadow** step for #6369: three `app-shards` runners consume the same
     run's publish folder, each on its own desktop, on win-x64 only.
     `app-shards-join` requires all canonical stages across three successful shard results and in the unchanged whole `app` result from that run.
     `app-self-test-join --stage-out FILE` validates the exact shared stage plan before exporting only canonical stage IDs
     and anonymous check counts; raw results, check names and logs are never uploaded for this comparison.
     Missing/failed evidence cannot record agreement. The whole self-test still decides releases; shadow jobs do not join
     either required gate. Shadow errors remain visible in step outcomes, with step-level continuation so failed experiments
     do not create failed check runs. Artifacts are attempt-scoped; partial reruns cannot reuse earlier comparison evidence.
     Quality must record three main-run comparisons for both architectures before a separate promotion. Arm64 has met
     it: the win-arm64 compare step passed on six consecutive main commits (8d0749f2f, a320792cc, 16337cb96, d6b4a5462,
     c8ff97b9b, c8227e7bc; read Dec 11, 2026), so its three shard legs and its comparison were removed to free Arm64
     runners for `app-installer (win-arm64)`, which they starved. The gating `app (win-arm64)` job still runs the whole Arm64
     self-test whenever the plan selects the app (and in every whole-ring run). The x64 shadow runs only while the repository
     variable `AB_CI_APP_SHARDS_SHADOW` is `true`. It was paused on Dec 14, 2026, when shard 3 failed its high-contrast message
     picture on every main run read (7 of 7: the launched session it pictures is made by the launch stage, in shard 1). #7405
     has a shard that runs high contrast without the launch stage launch that session first, and the variable is on again.
     Count successful comparison steps, not green shadow jobs; incomplete comparisons emit a warning and summary.
     Each result records every stage's check count and time (`stageChecks`, `stageMs`), and the comparison
     (`app-self-test-join --whole`) holds each stage's count in its shard to the whole run's, so a shard that misses state an
     earlier stage leaves behind fails the comparison even when every check it made passed; it prints both stage times.
     No hosted parity, latency reduction, or under-15-minute publication is established by this wiring.
   - `app-installer` keeps its x64 and Arm64 check names and the full install, architecture,
     distribution-notice and installed-app self-test checks. It waits for `app-pack`, downloads that
     run's existing architecture/version release artifact and a small notice/identity artifact,
     and refuses missing input or a different commit, runtime, version, run or release hash
     before starting Setup. It never repacks or fetches a release from another run. The job
     uses `!cancelled()` so unavailable upstream input fails the download rather than silently
     inheriting a skipped check; the plan validator pins this condition too. The job
     summary and the separate installer-input artifact retain the input identity (the public
     self-test artifact carries only typed status fields); job duration excludes the wait
     for `app-pack`. Self-test sharding remains a separate #1755 slice.
   - The small Linux checks run on three parallel runners grouped by setup (#6331 R6): `light-node` (`design-gen`,
     `a11y-contrast`, `playwright-apt`, MCP), `light-dotnet` (the .NET and pwsh callers, and the Pages deploy gate of
     `pwa-site-csp`) and `light-pwa` (`pwa-unit` with its coverage pass, the Pages build, `docs-links`). Each step runs when its
     suite is selected, and every selected one runs even after another fails. It isn't folded
     into `plan`, since a failure there would skip every job that needs the plan.
   - In `full.yml` (the FULL lane since S2 pieces 5b and 5c, never a merge gate) `pwa-ui` runs Playwright on nine runners: three Chromium and six WebKit
     `--shard`s, with `--fully-parallel` so a shard splits by test rather than by file.
     `pwa-e2e` runs `test/e2e`, in both browsers, in the one job that builds the dev stack. The
     shards set `PWA_SKIP_E2E`, so `test/e2e` is left out of them rather than skipping itself;
     together the ten run every spec. The one PWA job these replace took a median of 15
     minutes. Each `pwa-ui` leg, `pwa-e2e` and `spikes-linux` downloads and offline-installs
     Playwright's system packages through `.github/actions/playwright-system-packages`.
     Update attempts have a 60-second bound; downloads get at most 180 seconds per attempt, on Azure and on
     Canonical alike (a connection silent for 30 seconds is dead sooner: curl's 1 kB/s floor and apt's own Acquire::http(s)::Timeout). The step as a whole has one 600-second deadline: no attempt starts after it, the first download attempt and a retry after its backoff sleep included (the deadline is checked again after the sleep), unless the package-by-package prefetch before apt's own download already fetched and verified every package; that prefetch is at most half of what is left. An Azure timeout switches to the runner's Canonical fallback,
     `https://archive.ubuntu.com` (main run 41927187905 lost a WebKit shard to that mirror at
     100 kB/s, and main run 41952998347 `pwa-e2e`). Before updating apt, a five-second Azure
     DNS probe switches immediately if lookup fails; an Azure DNS error during update or
     download also switches without backoff. An update timeout now switches rather than
     repeating the same mirror. Downloads get three attempts on Azure and six on Canonical, with 5/20/30-second backoff, and from the second attempt on Canonical apt is given the next listed mirror (the list is rotated).
     Updates get an initial attempt plus three retries with 15/30/60-second backoff for
     classified network errors and HTTP 429; this also admits transient errors from the
     runner's existing `https://packages.microsoft.com/` feed, only during updates. On GitHub-hosted
     runners the action moves the image's `microsoft-prod` source aside for its download and puts it back
     after it (main run 49821222700: its index answered 403); none of the packages comes from it.
     Exhausted throttling or Microsoft-feed errors fail closed, even with cached debs,
     without switching Ubuntu mirrors. Mixed signature, hash, lock or other fatal errors
     still fail immediately. Canonical gets the same bounded network
     retries, then fails loudly with the attempt log; it never switches back to Azure.
     Archives only: cached apt lists are never restored. Every run requires live signed
     `apt-get update` with runner keys, including Microsoft's feed where it stays (self-hosted); failed updates never install.
     On non-forced hits, apt `--print-uris` with SHA256 and an empty archive directory supplies
     authenticated sizes/hashes. Verify ALL required debs, then copy ONLY those for `apt-get install --no-download`.
     Missing/invalid archives, weak hashes or planning failure discard the cache for authenticated downloads.
     Install failure stays fatal. Successful cold downloads stage debs before install and save even on later failure.
     Keys include OS, arch, image, exact dry-run package-list hash and ref hash; restores share only image/list matches.
     PR entries stay PR-scoped; main seeds its own. Bad exact keys cannot be overwritten: `gh cache delete <key>`.
     Invalid exact-key hits still require authenticated redownloads, but use apt `-qq` to suppress
     repeated progress, not errors; one warning explains the immutable key and deletion recovery.
     Prefix-hit downloads and forced fallback proof keep their normal output.
     Fakes model the trusted Release/index/archive chain; hosted Linux cache-hit proof is still required.
     The four subsequent browser
     installs omit `--with-deps`, so they cannot trigger another apt update.
     Missing, corrupt or unrecognized errors fail at once, even alongside network errors
     (#2025; outage runs 43039845647 and 43039976393). A healthy but slow cold update
     now has less time per attempt than the old five-minute limit. Forced-proof checks
     below are unchanged.
     **Retry budget versus the 35-minute job cap:** limits apply per attempt and per mirror,
     not to the total step. Conservatively including the 30-second kill grace on every attempt,
     Canonical updates allow `4 * (60 + 30) + 15 + 30 + 60 = 465 s` (7m45s), and downloads
     allow `3 * (600 + 30) + 5 + 20 = 1915 s` (31m55s). Combined, `2380 s` (39m40s)
     already exceeds the job's `2100 s`; earlier Azure attempts and its up-to-seven-second
     DNS probe can add more. The job timeout is the final bound, not a guarantee of test
     headroom. Local planning/offline dpkg install, browser downloads, setup and tests are
     outside these network retry budgets; dpkg is deliberately not wrapped in the network
     timeout. These fakes establish bounds/branches, not hosted cold-run success.
     To prove that fallback once without waiting for a slow mirror, run it at a commit `main` already proved: FULL tests a commit only
     with a successful FAST push run on `main` at that exact commit (the `trigger` job's commit step, for a run by hand too), so a throwaway
     branch's own new commit never reaches `pwa-ui`. Take an older `main` commit, never `main`'s head, whose FAST push run succeeded
     (the newest `headSha` from `gh run list --workflow ci.yml --branch main --event push --status success --json headSha` that is not
     `main`'s head) and that is no open pull request's head; `--ref` runs that commit's own `full.yml`, so it must already have this
     input (wait for `main` to move past the commit that added it); push a throwaway branch at exactly that commit, with no commit of its own
     (`git push origin <sha>:refs/heads/<branch>`), never open a pull request from it, and run
     `gh workflow run full.yml --ref <branch> -f force-apt-fallback=true` (the run tests that branch's tip: no input names a commit;
     Pages, the release train and `full-red` read only FULL runs on `main`, so a run on the branch is none of theirs)
     (`pwa-ui` moved to `full.yml` in S2 piece 5c, #4104; `full.yml`'s dispatch takes this one boolean and no commit input, #4254). Its `trigger` job fails any
     run by hand, before a job runs, that asks for the fallback on `main` or a tag, or at `main`'s
     head or any open pull request's, or at a commit without that FAST run, and one that does not ask for it unless it is on the `main` ref: its checks, `full-gate` among them,
     land on the commit, and the merge rule reads the latest run per head, so on a pull
     request's head they would stand in for its own run. One started there by mistake still
     leaves a failed CI run on that head, and since the merge rule takes the newest run,
     re-running the pull request's older run doesn't clear it: stop and report it, and recover
     only as Quality or Engineering authorizes. Each `pwa-ui` leg then takes the Azure mirror
     off before downloading anything (the action's `force-apt-fallback`; `pwa-e2e` and
     `spikes-linux` download as before), says in its log that it was forced and not timed out,
     fails if apt still fetches a package from Azure, and counts the packages that came from
     `https://archive.ubuntu.com`. The WebKit legs are the proof: one that counts none fails;
     Chromium's, whose packages the runner may already have, only warns. Read each WebKit leg's
     count and its `Get:` lines before calling the fallback proven. Those two checks, the Azure
     fetch and the Canonical count, belong to the forced proof alone: a fallback after a real
     timeout, on any run, is the one above (#817 first proposed failing
     that one on an Azure fetch too, and dropped it). A run by hand runs every
     job (the whole ring), but is never a release except on main as `critical-release` with a reason or as a
     `release` dispatch (below; docs/app-windows.md "Spacing"); only the archives-only apt cache above may be saved. The daily `schedule`
     (12:17 UTC, #2567) is the same whole ring on main, both Arm64 legs included (the only run of `product (windows-11-arm)`, #6331 R2), to catch runner image and SDK
     drift; it never releases, signs or saves a cache, never counts toward `main_green` (push runs only), and a
     red one is a single comment on the standing ring-drift issue #6020 (`ring-drift` job, native `ring-drift`).
   - `spikes-linux` is S2's and S4's checks, on one runner since both install the same browsers;
     `spikes` is the Windows build. Both are in `full.yml`, the FULL lane, since S2 piece 4 (#4104): they never gate a merge.
   - Caches (#468): `ci.yml` saves NuGet packages for `product` and `ha-integration`, keyed by job,
     runner and every `*.csproj`, `Directory.*` file, `nuget.config`, `global.json` and the
     tool manifest, and only on `main`'s push runs; a pull request restores main's, and the
     nearest older NuGet key when its projects differ. `workflow-lint.yml` also restores the
     hosted `product` job's exact NuGet key into its job-local `NUGET_PACKAGES` before building
     Quality (#6330). It never saves, uses no prefix fallback and always builds and lints,
     including on a miss or eviction. `WorkflowLintCacheTests` uses a local fake package feed
     and real NuGet restores: a cold job needs the package source, while a fresh warm job can
     restore with that source removed. This proves package-fetch avoidance, not hosted timing;
     no build output, shipping job or test selection changes. `full.yml` (the FULL lane) only restores:
     NuGet for `spikes`, Playwright's browsers (keyed by OS, architecture and all three consumer lockfiles) for `spikes-linux`,
     `pwa-ui` and `pwa-e2e`, and the archives-only apt cache, through the restore-only `playwright-system-packages` action. It runs from a `workflow_run` in the default branch's context, so it never writes a cache (CodeQL's cache-poisoning alerts, S2 piece 4), and no job in `ci.yml` calls the `-save` action any more
      (the jobs that wrote those keys moved into FULL). **The apt archives cache is written by one workflow, `prime-playwright-cache.yml`** (S2; it lands right after this one): automatically on a push to `main` that
      changes the action or a package lock, daily, and by hand (`gh workflow run prime-playwright-cache.yml --ref main`); it reads the repository only and saves exactly the key FULL restores, once every `.deb`
      passed its signed-index check. Until it merges nothing writes that cache, so every FULL job that needs Playwright's system packages (`pwa-ui`, `pwa-e2e`, `spikes-linux`) downloads them all: slower, still correct. A pull request's cache entry cannot seed what the FULL lane restores.
     `app-pack`, `app` and `publish` restore nothing:
     the package main publishes is built from what the feeds serve.
     Browser binaries are seeded separately by `playwright-browser-cache.yml`, only on a push to `main`
     changing that workflow or a consumer lockfile. Its exact-key bundle installs Chromium and WebKit
     for `pwa`, S2 and S4, including distinct pinned revisions when their locks disagree. No restore
     prefixes cross a lockfile or OS boundary. FULL skips browser installation only on an exact hit;
     a miss installs normally, and system packages are installed either way. This adds no required
     check and does not change FAST, FULL or merge gating. Cache priming may race the first FULL run;
     a missing or evicted entry costs a download, never a skipped test. State lives in GitHub Actions
     cache storage, not on a particular runner; losing a runner loses no required state.
   - CodeQL on a pull request analyses only the languages the change reaches (`codeql.yml`
     `languages`, #464): C# for `.cs`, `.csproj`, `Directory.*` and the like; JavaScript for
     scripts, pages, npm manifests and `pwa/`; Actions for `.github/`. `main` and the weekly
     run analyse every language, one job per language. A pull request analyses its languages
     in one job (one multi-language init, P0 Dec 21: one hosted runner, not three) and uploads
     each language's SARIF under the same `/language:X` category main's jobs use. C# uses the pinned init action's dependency cache: only a
     push to `main` restores and saves (`full`); every other C# context, including fork PRs
     and the weekly run, only restores (`restore`). Other languages disable that cache.
     This caches dependencies, not a scan: every selected language still analyses the
     current commit with unchanged source scope, queries and SARIF category. Cold/warm
     savings and the four-minute CodeQL target remain unmeasured.
     CodeQL and dependency review skip drafts and run on ready for
     review; CodeQL, Dependencies, Workflow lint and Apple clients each cancel a superseded run
     of the same pull request, as ci.yml does. Only pull requests: these workflows group each
     push run on `main` by its own run id, so none is cancelled. ci.yml's push runs on `main`
     never cancel or replace a run either: each has its own run-id group (item 7). A named test job cancelled after its tests or build started holds
     merge-rule's main_green check until it succeeds; one cancelled earlier is infra-only (item 9).

   `quality-gate` and `app-gate` (`if: always()`) together need all check jobs: the latter owns
   app-pack, app and installer, the former everything else. Each fails if any of its inputs failed or was
   cancelled, or a job the plan selected didn't succeed: when the whole ring runs, that's
   every job except unselected app-pack, app and installer; otherwise, on `main` as on a pull request,
   every job the plan gave true (and a
   plan that passed must have given each job, and `whole-ring`, exactly true or false). A job the plan
   skipped is fine. `quality-gate` is the required check (on `main` since 2026-11-03, with `merge-rule` beside
   it in main's ruleset, item 9), so skipped jobs never leave a pull request waiting.
   `publish-gate` needs both gates and their successes, rather than a second copy of their lists
   (#512), so on `main` every ci.yml check job the plan selected must have run and passed before
   a release publishes, and a selection miss, or any red suite, is caught first. It also needs
   this run to have built the app (`app-gate`'s `app` output, both pinned by the catalog
   check): a main run whose change left
   the app alone publishes nothing. Release order doesn't rest on the order main's runs go in,
   which GitHub doesn't promise: `publish` runs one at a time, and inside it
   `publish-prerelease.ps1` publishes each version (the run number) once, never one older
   than any published, and never from a commit that doesn't hold the latest release's commit
   (a run number says nothing of commit order; behind it publishes nothing, and diverged or
   unreadable stops publishing). So a run publishes even after `main` has moved on, app changes
   or not (#4104), as long as main's head, read under the lock, still follows its commit (an
   unreadable or off-main head stops publishing); main's later run publishes its own higher
   version over it. When GitHub numbered a descendant's run lower, that version is refused and
   its app change waits for main's next run: delayed, not lost (#938's trade). Releases are
   spaced 15 minutes apart (owner decision; docs/app-windows.md, "Spacing"): a run inside that
   publishes nothing and says `deferred=true`; `publish-pending.yml` re-runs that publish job
   once the window opens (woken when each push run of CI on main finishes, and on a schedule), even with main idle, unless a later run publishes first. Quality, on
   an owner or Chief call, may dispatch `critical-release` with a reason. A `release=dev` or `release=train` dispatch
   of `ci.yml` on main is the release dispatch (validation-rings design §3.10): before any build, the plan job's
   guard refuses it unless that commit's `ci.yml` push run and its `Full <sha>` run (not skipped or cancelled) are
   green, the newest finished daily ring isn't red (one red only on the waived win-arm64 legs, #2454, isn't; the daily ring is the newest completed `schedule` run or `Ring <sha>` dispatch on main, red or green, and one over 36 hours old means wait), and the commit isn't already the latest release; `dev`
   is also refused once 4 `dev` or `critical` releases are running, succeeded or published (a red run whose `publish`
   job succeeded) in the last 24 hours (`critical` counts but is never refused; `train` doesn't count). Under the
   publish lock, `publish` checks again: main's head must be the commit or one whose R0 and R1 passed, and the commit
   must not have become the latest release; otherwise nothing publishes. It keeps the spacing, so a deferred one publishes nothing
   (`publish-pending` re-runs push runs only; on the release train it dispatches `release=train` instead, §3.10). Its run is titled `Release <mode> <sha>`. One reaching
   `publish` after a newer release publishes nothing. `publish` runs exactly when
   `publish-gate` succeeded (`!cancelled()`, pinned by the catalog check), since the implicit
   `success()` would carry a skipped check's skip down to it. `publish-prerelease` keeps every waiting
   publish (`queue: max`: up to 100, and one arriving to a full queue is cancelled, never one
   already waiting), since by default the next to arrive replaces the one waiting and a re-run
   of an old run could leave a newer run's app unpublished; GitHub doesn't promise the order
   waiting publishes start in, so the checks above keep the order. actionlint doesn't know
   `queue` yet: workflow-lint.yml allows only its exact publish/evaluate locations (#951, #1922). CodeQL,
   perf and the relay
   workflow run apart and don't hold a release.
   A **Ring** is a dispatch of main with `release=none` (titled `Ring <sha>`): the whole ring, which never publishes
   and stands in for the daily `schedule` run. The CI lane dispatches one when the 04:17 PT cron is late or the newest
   daily ring is over 36 hours old (owner P0, Dec 22).
8. **Keeping the selector honest:** a whole-ring run (ring 2, every gated job) also says in its
   summary which jobs ring 1 chose for the same change. For every ring-2
   failure, a nightly job asks whether ring 1's selection for that PR would have included
   the failing test. A **selection miss** is a bug in the catalog. It gets an issue, and the
   rate is a tracked metric (target: zero).
9. **Merge policy and current enforcement (#452):** main's ruleset ([`ruleset-main.json`](ruleset-main.json))
   requires `quality-gate` from GitHub Actions and `merge-rule` from the merge-rule GitHub App,
   plus resolved threads, squash merges and no force pushes or deletion. No standing
   bypass exists; only the Fleet register's bounded main-green owner exception applies.
   Copilot is optional. Quality alone gates and arms auto-merge pinned to the exact
   head; GitHub merges when required checks pass. Builders never arm or merge.
   The [single Fleet pipeline register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md)
   owns standing decisions/exceptions; this section describes Bridge operations only.
   **Reader enforcement is partial:** the evaluator requires both distinct-family
   receipts on a sensitive head and never counts Copilot as a family (#2677), but it
   checks only the poster, state and named model family.
   Before arming or permitting merge, Quality MUST manually verify authorized
   posters and that each reader posted its own receipt and status (owner decision
   2026-11-21, option A; Quality spot-checks); actual approved model/effort (or approved
   retained continuity); successful receipts backed by linked CLEAN review verdicts explicitly
   naming the PR's current full head SHA; reviewer independence/non-authorship;
   and completed required whole/security reads. Ordinary PRs need one required
   independent receipt (new single reads: `gpt-6.1-sol`); sensitive/two-family heads
   need BOTH independent, distinct-family receipts. Copilot NEVER counts.
   Green evaluator/bot credit is insufficient; missing proof holds the PR.
   Reader requirements below describe policy, not complete technical enforcement.
   - **PR size cap (machine-enforced):** `size_cap` in [`merge-rule.yml`](merge-rule.yml)
     sets sensitive soft/hard 400/520 and non-sensitive 800/920 WHOLE (owner Dec 15: sensitive
     builders target 460 and aim for 250-400; do not split below 200; grants only for
     deletion-heavy or mechanical changes).
     WHOLE is additions plus deletions against the merge base, including tests/docs/carried
     unmerged work, not per-push totals. Main-merge lines are excluded by the three-dot
     comparison; the body must separate them and readers read the own delta.
     Any `sensitive_paths` match (including a rename's old path) selects the sensitive band.
     At/below soft passes; over soft through hard passes with an exact overage note;
     the PR body and reader prompt must also state that overage. Above hard fails with
     WHOLE, class, soft, hard and full head. Incomplete counts fail closed.
     The command log and summary list every ordered reason separately from the compact
     status description, so mixed gates never hide overage notes or other blockers.
     Written Chief exceptions live in `size_cap.exceptions` as `pr`, full `head` and
     `reason`; they lift only that PR/head's hard cap, never other gates or unknown counts.
     Quality's Dec 8 band decision changes config values only, not evaluator code.
   - **Delivery outcome guard (#4791):** `outcome_guard` in [`merge-rule.yml`](merge-rule.yml)
     fails a fully read head that touches a guarded delivery file (lane scheduler, dispatch pump,
     Lite lanes, replies, submit guard) unless it also changes a test under
     `tests/AgentBridge.Host.Tests/TypedDelivery/` or its description says `no outcome change`.
     An incomplete file list fails closed. Those files are also in `sensitive_paths` and CODEOWNERS.
   - **Design line (owner order, Dec 17):** `design_line` in [`merge-rule.yml`](merge-rule.yml)
     fails a fully read pull request created at or after `enforced_from` (Dec 18, 2026, 00:00 PT)
     unless its description has a `Design:` line naming the governing doc (a `docs/design/` or
     `docs/protocol/` path or blob URL), an issue (`#123` or its URL), or `no change, <reason>`.
     A named doc must be at the head (a typo fails) and changed in the diff, unless the line also says
     `no change, <reason>`, as in `Design: docs/design/x.md - no change, <reason>`. Older pull
     requests aren't judged, so the open backlog isn't blocked; editing the description re-judges.
   - `merge-rule` is a commit status that main's copy of `.github/workflows/merge-rule.yml` posts
     on each open pull request's head, from `agent-bridge-quality merge-rule` (`MergeRule.cs`) and
     the rules in [`merge-rule.yml`](merge-rule.yml): main green, that is its newest completed
     product evidence in `ci.yml` passed the named jobs at their own latest attempts and no newer finished run holds it
     (below), unless the pull request has the
     `fixes-main` label; not a draft; no `hold` or `do-not-merge`
     label; an independent-review receipt on the head (see the standing rule below; a Copilot review is optional and an errored one is ignored, #706); CodeQL's latest run on the head green and
     code scanning's `CodeQL` check not failed; every other check run and status on the head
     passed (success, skipped or neutral), since `apple.yml`, `codeql.yml`, `relay.yml`,
     `dependencies.yml`, `workflow-lint.yml` and `perf.yml` sit outside `quality-gate`, each
     workflow counting by its latest run on the head (a run that finished cancelled never hides an older run of it that
     didn't, Dec 15; with every run cancelled, the newest counts; Copilot's own `copilot-pull-request-reviewer` run, a
     `dynamic` run only GitHub starts, is not a check, owner ruling Dec 18, so its hosted queue never holds a verdict); and, when a changed path is in
     `sensitive_paths` (or is one GitHub couldn't decode, or holds a control character), or the
     title starts with `Security` or the `security` label is on, an `independent-review` status
     on the head whose latest from a listed poster is success. The files are those of the exact
     commit judged (`compare/main...<sha>`), not the pull request's latest. Pending while
     CodeQL or a required check is on its way, failure otherwise, with the missing piece named in
     its description and the run's summary. Pull requests that
     share a head get the worst of their verdicts, since a status belongs to the commit.
   - Main must be green, since auto-merge doesn't pause while main's CI is red and would keep
     landing pull requests on a broken main, which makes the breakage hard to untangle. Each run
     walks main's `ci.yml` push runs newest first, across up to 100 runs. It does not demand
     a separate finished run for every merged commit: the newest finished usable product
     evidence decides, subject to the finished-run holds and reliance checks below. A cancelled
     whole run proves nothing and is passed over before its jobs are read. A run still going
     counts only once its own jobs alone make it green, relying on no parent and on no older run's result: its plan and every required job (below, by
     the run's own `main_green`) finished and passed, so a slow job that doesn't hold main, such
     as an Arm64 installer or `app (win-arm64)`, no longer leaves main judged by an older finished
     run (owner P0, Dec 13 2026). Any other verdict on it, a required job still running, not yet
     created or failed included, passes it over, as does a jobless tip's pending plan fallback,
     even when it has partial product evidence; cumulative
     planning carries its untested changes and unpublished app changes into a later run.
     **A completed `startup_failure` or `success` tip run with no jobs uses the newest earlier
     run with a plan within ten commits, including the tip.** Discovery reads the
     actual branch head once per evaluation and anchors history there, not at the first
     eligible jobless run. Newer commits without runs or with queued/cancelled jobless
     runs still consume the bound. Readable, empty completed job lists need no
     propagation grace; the 15-minute grace below applies only to unreadable lists. Discovery
     output names the full first completed, non-cancelled run with a plan; normal judgement
     may pass over that run if it is not product evidence. Its jobs and reliance record are judged normally: an earlier
     failure still blocks, and no plan in the window keeps `CI job list has no plan`.
     A nonempty job list missing `plan` remains malformed and errors; a relied-on parent
     with no usable evidence is never made green by this discovery fallback. A jobless run
     whose creation time is missing or invalid still errors, even with readable older CI.
     Its status must explicitly be the string `completed`; a missing, null, unknown or
     non-string status keeps `CI job list has no plan` rather than using older evidence.
     **A remaining completed run whose jobs cannot be read is passed over only after 15 minutes, and only if it is not a failure.** The API can answer 404, a 5xx,
     or an empty or cut-short body for a main run's jobs (a zombie run it never serves took every pull request's merge-rule to `error` for as
     long as it sat newest). Such a run is skipped, and the status says `skipped unreadable run <id>` (first among the alerts, and in the
     failure when nothing readable is left), only when all of these hold: it was created over 15 minutes ago (a fresh run can 404 briefly, and
     until then the judge errors as it always has); it ended `success`, `neutral`, `skipped`, `stale` or
     `action_required` (an ALLOW-list: a failure, a conclusion GitHub doesn't document, a completed run with none, and a run with no status are
     never skipped, so the unexpected fails closed); and a second read of its jobs, 3 seconds after the first, also failed. There is no memory
     between evaluations, so a run unreadable on both reads of one evaluation is skipped even if the outage was brief: that is the limit.
     A run with no creation time is never skipped. The newest readable run is then judged, so a newer readable failed run still blocks.
     The gh call itself asks once more when gh reports a truncated response ("unexpected end of JSON input") or an empty body, and a
     failure says what gh said and how often it was asked. Other transient body-read failures (HTTP 500-504/429,
     secondary rate limits, connection resets, timeouts, EOF or TLS handshakes) get at most three total attempts,
     waiting 2 then 5 seconds; Retry-After seconds or dates override that wait, capped at 30 seconds.
     A recovered read logs its attempt count. HTTP 401/403/404/422, other permanent errors and every status post
     are never retried, even when their message also mentions a transient failure. The truncated-body retry
     remains limited to one immediate retry, within the same three-attempt overall bound.
     **A run that relied on a parent is green only if that parent is (#2454, item A).** A main run's plan job records `plan-base: base=<sha>
     relied-parent=<sha|none>`; a run whose record names an in-flight parent counts green only if that parent, and the parent it relied on, back
     to a run that relied on none, is green by this same rule. A parent that failed, was cancelled, was skipped, has no CI run, or is still
     running after 2 hours (a zombie: treated as failed) keeps main red even though the child passed, and a later run whose base covers that
     change (it relies on nothing, or on a green run) clears it. A parent that main's recent runs do not hold is red too, and so is a chain
     of more than 20 parents. A parent still running within 2 hours is no verdict yet: a run that is green by its own jobs is passed over for
     an older one, like a run still going, but a run that is red by its own jobs holds main red. A run with no record relied on nothing only
     if it is older than `main_green.reliance_record_from` (unset: always); from that time on a missing record holds main red, naming the
     run whose plan job to rerun, since the annotation may not have landed. A record that is not in the shape, a second record on one run, an
     unreadable one, or a run with no `plan` job outside the jobless-tip discovery above is an error, as unreadable jobs are.
     **The record is read from the attempt that ran plan (#4780).** A failed-jobs-only re-run lists a copy of the plan
     job it didn't run again, with a new id and attempt, the same start, end and runner, and no annotations, so the judge reads the earliest
     attempt's plan job with all three the same. A plan that ran again is read for its own record. A plan job missing any of the three is
     read only as itself, and from the cutoff on a run whose record can't be traced this way is held as one with no record is.
     A run is product evidence when its plan succeeded and its product instances finished and were not all left out by the plan, with no
     named job still queued or in progress. Unfinished and cancelled whole runs are always passed over before this product-evidence
     check; the pull request's own running checks still block. **A completed, non-cancelled run that isn't product evidence is passed over
     only when it holds nothing** (#4104): its plan succeeded and every required job succeeded, was skipped by the plan, or failed
     infra-only (or as a waived arm64 job). Anything else, a failed or cancelled plan, or a failed, cancelled, unfinished or missing
     required job, holds main red and names it (outside jobless-tip discovery, a run with no plan job, or a successful plan and no product job, is an `error` instead,
     which blocks too). The required jobs are `plan` and each `main_green.jobs` name the catalog doesn't mark post-merge: today
     `product`, `ha-integration`, `light-node`, `light-dotnet`, `light-pwa`, both `app-pack` architectures and `app (win-x64)`. **A run
     still going or cancelled holds too, by what it has already failed (#10436).** It is never evidence (a run still going counts only
     when green, above), so older evidence decides past it; but when that reads green, each run newer than the evidence that is still
     going or was cancelled is read, and a required job (`plan` included) whose last real result, in any attempt, failed or was cancelled
     holds main red and names the job and run. Infra-only failures and waived arm64 jobs hold nothing, as above. So a failed-jobs re-run
     keeps the hold until the job passes: the re-run is queued or in progress, and the failure it re-runs is still the job's last real
     result. (Before #10436 the hold was on a finished run only, so re-running a red run, or a run still going with a failed shard, let
     older green evidence decide and #8248 merged onto a red main.) A finished run's hold ends when a finished
     re-run passes the job, when a newer finished run, itself passed over this way and relying on no parent, has the same job (`plan`
     included) succeed, or when a newer run with product evidence is judged instead. Passing a run over never makes it green: an older
     run with product evidence still has to be. A newer passed-over run that
     should have a plan-base record and has none clears nothing and holds main, naming it. The single
     `main_green.jobs` list pins exact display names for ha-integration,
     the three light-* jobs and app (`spikes`, `spikes-linux`, `pwa-ui` and `pwa-e2e` left it with S2 pieces 4, 5b and 5c: they are the FULL lane's), including every static shard and runtime. Product is a
     dynamic family: at least one entry must exist and every present instance must pass; runners
     omitted by the plan are not required. Entirely absent families still hold.
     Product names pin the Ubuntu/Windows shards `1/4` through `4/4` and the exact
     `product (windows-11-arm)` waiver identity; unknown legs hold. Its unevaluated name
     retains the family prefix. Only the exact legacy conditional is mapped back to
     `product`. Known pending placeholders are not evidence; a completed placeholder
     must be skipped and cannot replace older tested product evidence.
     **Each run is judged with its own commit's list** (#6961): `main_green.jobs` and `leg_families` come from
     `quality/merge-rule.yml` at the run's `head_sha` (one contents read per commit, on the App's `contents: read`), so renaming or
     splitting a job holds no run that predates the change. If that file can't be read or parsed, or names another workflow, today's
     list judges the run, as before, so a failed read never passes a run today's list would hold; the log says so. Only a good read is
     kept: a failed one is tried once more the next time that commit is judged (at most two reads per commit per evaluation). The same
     list decides whether a run is usable evidence at all, so a job required only today, still going, doesn't pass a run over to older
     evidence. This is historical policy by design: a run whose own list was shorter is judged by that list. A minimum that must apply
     retroactively (a security requirement older runs never had) would need an explicit policy epoch, which is not implemented.
     Optional `main_green.leg_families` adds lists of exact alternative check names to
     the universal `jobs`: exactly one complete family must be present and successful.
     Missing, mixed, extra or skipped legs cannot substitute for that family. An absent
     or empty families list preserves the existing `jobs` behavior. Pages' `pages-jobs.json`
     likewise accepts either its existing flat list or lists of complete alternative
     manifests; only an exact manifest whose jobs all succeeded is deployable.
     The aggregate gates are excluded: the named product/app checks determine main-green
     independently of `quality-gate` and `app-gate`. The plan job must succeed.
     Completed `skipped` siblings count as green, including GitHub's unexpanded
     matrix-family entry; a skipped product family is not product evidence. Every named job
     that ran must succeed or have an infra-only failure: a test/build failure holds main red, even beside skipped
     siblings. Missing, renamed or neutral named jobs never grant green.
     Jobs are paged across all attempts, then judged by their own latest attempt (and job id
     within an attempt), so rerunning only failed jobs can free main without discarding earlier
     successful jobs. Installer, signing and publishing results do not hold, even if red or
     pending; the evaluator prints them as non-gating jobs for Quality's main-red log.
     Owner decision Nov 18 15:05 PT: `main_green.infra_steps` lists case-sensitive infra step
     names/globs per exact job or matrix family: checkout, setup, cache and job plumbing only,
     never source-dependent installs such as `npm ci`, Playwright's pin or its system-packages
     action. Those names only locate a failure: annotations don't name their step, so a job with
     more than one failed step holds, and the job's failure annotations (one extra read) must all
     show a network or runner cause, such as exit
     code 124 or a timeout, HTTP 429/5xx, a connection reset, DNS failure or a lost runner. Unknown
     failures and missing/empty step data hold. A cancelled job in a completed, non-cancelled
     run needs evidence no test/build step started, and a step that failed before it is judged
     like any other; a never-assigned runner
     also needs a nonempty step manifest. Unfinished and cancelled main runs are not evidence:
     pass them over, regardless of their jobs, and judge the newest completed, non-cancelled
     run. No completed evidence in the bounded history fails closed.
     An infra-only failure never holds. On a first attempt it adds `ALERT infra-only` to the
     merge-rule description (after any blocking reason, compacted) and to the detailed log;
     [S2](https://github.com/danswett/agent-bridge/pull/3079) is not on main: flag `rerun needed
     (once)` rather than dispatching another rerun path. Once the rerun is used it adds
     `INFRA-PERSISTENT <job>` instead (listed first), and the F5 guardian or Quality opens the
     issue. Alerts come from the run that decides or holds: a run that is passed over adds none, and the log doesn't list its jobs.
     In a run that is judged, a test/build failure in any attempt holds until a later attempt of that job
     succeeds, even if a later attempt or newer run of that job is only infra-only or a skipped
     retry: older runs are read back to its last real result, and a success there (or earlier in the
     same run) stops the lookup. The arm64 waiver applies to that result as to the latest one.
     Unreadable history, plan or product data fails closed. The exceptions above are bounded
     discovery past a jobless tip, and a main run whose jobs stay unreadable past
     the grace and aren't a failure being skipped and named. No usable run in
     the bounded history also holds with an explicit reason. The fix itself gets the `fixes-main`
     label (`main_green.exempt_labels`) from Quality, since labels take triage
     rights: it skips this check and nothing else, the independent review included. CI finishing
     on main starts a run, so verdicts follow main to red and back.
   - Tiers (#3208): a catalog suite with `tier: post-merge` names exact ci.yml job display names
     in `tier_jobs` (Arm64 app self-tests and product's `windows-11-arm` leg, both installers; pwa-ui's WebKit shards and pwa-e2e were post-merge
      jobs here until S2 moved them to the FULL lane, which gates no merge). The merge rule reads `catalog.yml` beside its rules and counts
     only blocking jobs: on main a post-merge job never holds, alerts or keeps evidence unusable,
     and the log marks it `[post-merge]`; on a pull request's CI run a post-merge job that
     failed or is running counts as passed and the description adds `post-merge, not counted:`.
     Any other tier, a renamed job, or a missing or unreadable catalog blocks. The arm64 waiver
     applies first, so a waived job still needs its receipt. ci.yml runs post-merge jobs on main
     and manual runs only (#3209): a pull request leaves out app's post-merge legs
     (their matrix include adds them only when the event isn't `pull_request`), skips a job whose
     every leg is post-merge (`github.event_name != 'pull_request' &&` before its gate shape) and
     its gates don't count those jobs as selected (the shared check step's `PR_OFF`). The catalog
     check holds all three to the catalog's `tier_jobs` plus `schedule_after_merge`.
     The latter changes scheduling only: `app-pack (win-arm64)` stays main-only without a
     main-green exemption. Either producer's failed or missing evidence holds main; neither
     producer is added to the existing Arm64 waiver. Required checks still run on every pull
     request, so the ruleset needs no change; main's publish-gate still requires both test and packaging gates.
   - The standing rule (owner decision 2026-11-08, replacing the 2026-11-05 label of #955):
     Copilot and Codex reviews are optional extras, and the receipts are the gate. A PR needs a
     success independent-review receipt on its head from a listed poster and no Copilot review,
     with no label. A PR
     that needs that receipt (a sensitive path, a security mark, or an incomplete file list) also
     needs a second success receipt, `copilot_waiver.second_review` (`independent-review-2`), from
     a listed poster on the same head, and the two receipts' descriptions must each name a model
     whose family the other doesn't share. New reads use `claude-sonnet-5.5` medium and
     `gpt-6.1-sol`; a single read uses `gpt-6.1-sol`. Retained in-flight reviewers keep
     their model. These owner rules supersede older fallback model lists below. A sensitive
     file in `copilot_waiver.one_review_paths` (`docs/status.md`, whose row the receipt checks
     against its decision) doesn't call for the second. Copilot is optional and NEVER
     counts as a reader family; optional bots never substitute for required independent,
     model-verified exact-head receipts. A failed
     receipt from a poster blocks. The `copilot-waived` label is still accepted and changes
     nothing. Bot-only threads, which would still block the ruleset's 0-unresolved-threads
     requirement, are resolved with `dotnet run --project tools/AgentBridge.Quality -c Release -- resolve-bot-threads --pr <n>`.
   - A pull request can't loosen its own gate (#487, Finding 1): every trigger
     (`pull_request_target`, `status`, completed `workflow_run` of the verdict's inputs, `check_suite`, a
     30-minute `schedule`, `workflow_dispatch`, the `requested` start of CI's push run on main) runs main's copy of the workflow, which checks out
     and builds main and reads the pull request only through the API. Events normally judge their
     current head; main sweeps (main's CI starting sweeps at once, rather than waiting ~45 min for
     it to finish; this replaced a `push` trigger that never started, #9909) and recovery judge every open pull request. Writers serialize,
     so an older writer cannot overwrite a newer writer's verdict.
     Changing the rule means changing `quality/`, `.github/` or the tool,
     all sensitive, so it takes an independent review and only applies once merged. Reviews reach
     it through a relay workflow (`merge-rule-review.yml`), since `pull_request_review` runs the
     pull request's copy. The schedule is a backstop only, Dependabot's pull requests included.
     This slows the same timer; it adds no new timer and does not replace event-driven evaluation.
     `workflow_run` listens only for `completed`, including reruns
     ([trigger reduction](https://github.com/danswett/agent-bridge/issues/6326)).
     Removing `in_progress` removes start-triggered evaluations, not any evaluator check.
     A run starting or rerunning can leave an earlier verdict standing until completion or another
     admitted event/backstop; start-time revocation is no longer guaranteed. Completion still
     re-reads current facts and revokes a late failure. No deployed runs/hour or wait-time saving
     is claimed by this trigger change.

     The required workflow list is **not just CI's `quality-gate`**. `MergeRuleCommand.ReadChecks`
     counts every latest head workflow's result/jobs except configured `ignore_workflows`
     (`Merge rule` only); `MergeRule.Evaluate` rejects failed or pending checks and separately
     requires CodeQL. The existing event-table pins still require all these sources:

     | Workflow | Why completion can change the required verdict |
     |---|---|
     | Apple clients | `apple.yml` runs native-client checks on matching PRs; their results count outside `quality-gate`. |
     | CI | `ci.yml` supplies PR checks and the required `quality-gate`; completed pushes on main also change `main_green`. |
     | CodeQL | Explicitly required by `quality/merge-rule.yml`'s `codeql`; its scanning check also has `check_suite`. |
     | Dependencies | `dependencies.yml` runs on PRs; its check results are not ignored. |
     | HA contract drift | `ha-contract-drift.yml` runs on matching PRs; failed or pending checks block. |
     | IaC scan | `iac-scan.yml` runs on matching PRs; advisory findings do not exempt scan/tool failures. |
     | Merge rule review relay | `merge-rule-review.yml` completes after submitted/dismissed reviews, waking main's trusted evaluator. |
     | Perf | `perf.yml` is main/manual, but a dispatch on a PR branch can fail on its head. Timing numbers do not gate; broken benchmark/hook checks still do. |
     | Relay deploy | `relay.yml` runs checks on matching PRs; their results are outside `quality-gate`. |
     | Weekly quality report | `weekly-report.yml` runs PR dry-runs for reporter changes; their check results count. |
     | Workflow lint | `workflow-lint.yml` runs blocking checks on matching workflow changes. |

     Copilot Code Review is not in this workflow list; optional reviews need no new workflow
     trigger. Removing any listed input would defer its failure/review update until another event.
     Main-only and operations-only exclusions retain their separately pinned event table.
     Sweeps (cron, dispatch, main's CI finishing, and every run with `FLEET_MERGERULE=off`) keep the global
     `group: merge-rule`, `cancel-in-progress: false`, `queue: max`, and alone drain main's generations and
     checkpoints; so do label events (holds) and every run while `MERGE_RULE_HEAD_LOCK` is `off` or `MERGE_STEP` isn't
     `on` (barrier slice 4: head locks only while auto-arm.yml is the merge step). Any other
     PR/SHA-scoped run holds only `merge-rule-head-<head sha>` (same settings) and runs `--sha <that head>
     --head-lock`: it judges exactly the head it locked (never a pull request's newer one), never promotes itself
     into a drain or touches a checkpoint, and after posting a success reads main again, judging and posting again
     if main changed; after 3 judgements with main still moving it posts `pending` and leaves the head to a sweep
     (Engineering, Dec 14: never merge on a stale generation). Every coalesced writer, sweeps included, reads its pull
     requests again after posting a success and posts the newer verdict if it no longer holds. One global writer
     queued every head behind every other (35 to 75 minutes for about 30 seconds of work, Dec 14).
     Accepted residual, against the publication-barrier bar below: a re-read is not an atomic compare-and-post, so a
     success read just before main or a pull request changed can stand for one POST and one re-read (seconds) after
     a newer verdict; a writer lost in that window leaves it until the next event or sweep. Under the global lock the
     same success stood until the queued sweep ran.
     Barrier slice 2 (Engineering ruling A, Dec 14): every head verdict a run posts with `--target-url` names the main
     generation it was judged against, as `generation=<16 hex>` in the status's target_url. A success whose tag differs
     from this run's generation is posted again, never skipped as unchanged. The 3-judgement hold covers every coalesced
     scoped writer, head-locked or not; without the head lock, a moved main is usually not yet drained, so the next pass
     is a sweep under the global lock. Residual (c) above is accepted only under the global lock: it is the pre-head-lock
     baseline, bounded by the sweep main's CI finishing queues. The head lock stays off until the merge step of slice 4.
     Reading the tag (a stale-generation success counts as stale, a sweep never overwrites a newer hold, arming only on a
     current-generation success) is slice 3. No arming is added; exact-head publication, main-only
     evaluator, admission slots and kill switch are unchanged.
     The first [publication-barrier](../docs/design/merge-rule-publication-barrier.md) code stage
     extracts final revalidation and immutable-SHA publication into `MergeRulePublication.cs`.
     A cancelled POST is unacknowledged, ends the drain with failure, and cannot complete its
     generation or retry a cached verdict. The next admitted recovery reads fresh facts and
     attempts one fresh POST for a still-current head whose status needs publication.
     This is not a cancellation fence: an already submitted request can still land on its
     original SHA. The next preparatory stage, `MergeRuleManifest.cs`, defines immutable
     manifest identity over complete membership and checkpoint/run/evaluator provenance;
     it has no production caller and does not authorize publication or completion.
     `MergeRuleJoin.cs` then joins one acknowledged result per planned head; it also has no
     caller. A cancelled POST counts as unpublished, keeps the drain open and owes one fresh
     POST only to a still-current planned head; it is never redirected to a moved PR's head.
     Cross-job SHA serialization, trusted manifest transport, join wiring and safe cutover
     remain unimplemented; global serialization stays in force. No concurrency gain is claimed.
   - CodeQL is judged here, not by a `code_scanning` rule: since #464 a pull request whose
     languages CodeQL skips uploads no results, and that rule would wait for them forever.
     A CodeQL run that ended `skipped` (a pull request opened seconds before `ready_for_review`,
     say) fails closed, and stays failed until CodeQL runs again on the head: start one with
     `gh workflow run codeql.yml --ref <branch>`, or close and reopen the pull request.
   - Locally, `dotnet run --project tools/AgentBridge.Quality -c Release -- merge-rule --pr N`
     (or `--all`) prints the verdict and posts nothing; only `--post` posts. Run it from a
     freshly fetched `origin/main` checkout (`git fetch origin`, then `git switch --detach
     origin/main` in a worktree kept for it), never a pull request's worktree: it builds and
     reads that checkout's evaluator and `quality/merge-rule.yml`, so a pull request's own would
     judge it. It prints the commit they came from, and refuses unless that's `origin/main`'s
     with no local changes to them (`--allow-non-main` judges anyway, with a warning).
     Focused local tests for the builder's OWN cut on APPROVED hosts need NO SRE
     clearance. Full or hosted verification remains CI-only. ANYTHING BEYOND
     (full suites, CI-equivalent verification, serving hosts) needs a WRITTEN QUALITY
     ORDER CLEARED WITH SRE; that order does not grant local full-suite permission.
     Preserve explicit case holds.
   - A head whose facts can't be read gets `error`, which fails the required check like failure,
     so an earlier success doesn't stand; a hold label, read with the open list, still fails it.
     When the open list itself stops partway, no head gets success from that run: a held pull
     request on it could be among the unread.
   - When main's CI can't be read for a reason that passes on its own (a rate limit, primary,
     secondary or GraphQL's, or a 5xx or timeout), a head keeps its earlier merge-rule verdict
     from the workflow's poster instead of `error`, and an earlier success is held as `pending`,
     which still blocks merging. A head with no earlier verdict, or any other read failure,
     still gets `error`. The run still fails, so no generation is checkpointed.
   - Budget: `GITHUB_TOKEN` has 1,000 GraphQL points an hour for the repository. A run costs
     about one point per page of the open list (twenty-five to a page; a scoped run reads it light,
     a number and a head each, a hundred to a page) plus one per pull request that isn't already
     failing (15 points and 13 REST calls with 25 open on 2026-11-03), plus one REST call for
     main's CI, and prints what it spent. While main is red, every pull request but a
     `fixes-main` one is already failing, so a run costs less.
     Each command invocation also prints one `GitHub API calls: N.` summary: all GraphQL,
     REST and status-post attempts across its passes, including recovery probes, failures
     and gh retries. Coalesced and refused runs report their actual count, including zero;
     a later invocation starts a new counter. Existing per-pass GraphQL-point/REST diagnostics remain.
     Below 200 points left, a run warns in its log.
   - Reads are made together where they don't depend on each other: once main's newest CI run has not
     answered, the runs below it are read four at a time (the newest alone: a read is a point); and a
     sweep assesses at most four complete shared-head groups at a time. After main and the open-list
     read finish, ready groups pass to one serial posting loop without an all-head barrier. Its
     immediate reread uses the finished assessment's slot; replacement assessments start only after
     that post, keeping assessment plus revalidation reads bounded at four. Shared-head combining,
     incomplete-list failure and main-red widening are unchanged. Main's run answers still stay in
     order. The earlier parallel-read change took a roughly 110-PR sweep from 205 s to 70 s for the
     same points and calls (2026-11-23); that is not a measurement of incremental posting.
     All in-flight assessments finish before the command exits, including after a reader or writer
     failure. Drain diagnostics name each remaining failure once, without repeating the failure
     already propagating. If diagnostic output also fails, the original exception remains primary;
     its `Data` retains the drain failures and diagnostic-output exception instead of masking it.
     Output failure without an earlier exception still fails the command.
     `Timing` lines report monotonic milliseconds from command entry: main/list readiness, each head's
     assessment readiness, writer consumption, action completion and readiness-to-action delay.
     Actions distinguish posted, unchanged, dry-run, not judged, moved heads and failed posts; compare each
     eligible head's correct-status latency, not merely total job time. No new saving is measured yet.
     Before posting head verdicts, an `--all` writer reuses an unchanged authorized pending/success
     `merge-rule-generation` checkpoint, otherwise posts pending on origin/main, even under `--allow-non-main`.
     Unreadable/failed invalidation withholds head successes but permits failure/error revocations.
     The generation hashes MainFact and sorted named-gate/plan conclusions, selected-run identities,
     held results, reliance and alerts, not logs, non-gating progress or irrelevant attempt counters.
     A fresh main probe immediately precedes each success post and finishes every full drain,
     even after errors; changed evidence restarts the drain without narrowing a widened scope.
     Only a complete, error-free full drain marks the generation successful, without reposting success.
     Checkpoint histories count all posters and context casing variants against GitHub's 1,000-status limit per SHA/context.
     At 999, generation and sweep checkpoints reserve the final slot for pending and stop recording
     success. An authorized pending checkpoint is retained permanently; retired generations cannot
     suppress full drains, which keep their fresh probes without consuming further checkpoint slots.
     Already-exhausted invalidation fails visibly and withholds head successes, never revocations.
     Each writer pass reads one paginated SHA snapshot and extends it only after confirmed posts;
     failed reads/posts are not treated as durable invalidation. A new SHA has a fresh budget.
     Legacy marker-producing full drains also checkpoint completion. Probe reads count in `API`.
     Fast writers use `--coalesce`: only a matching success from the configured status App suppresses
     duplicate sweeps; scoped heads are still judged while main stays red. Changed, pending, forged or
     unreadable checkpoints promote the next writer to a full drain, giving its own shared head one
     turn first. Promoted drains use the same pending/success and failed-invalidation safeguards.
     Between heads, a 20-second probe detects changed main evidence; moved heads drain again.
     Timer/manual writers add `--force-sweep`, retaining unconditional drains and recovery probes.
     Recovery targets sub-minute fresh verdicts; runner/API latency is not a hosted guarantee.
     The workflow ignores both checkpoint states to avoid self-triggering.
     Sweep marker (`merge-rule-sweep`, on clean evaluator main): completed full judgements
     record `main=<16 hex> heads=<16 hex>`. Main reuses generation evidence; heads hash
     open PR metadata, status identities by context/creator and waivers, excluding bookkeeping.
     `--all --if-changed` starts markers and skips only matching App-owned success younger
     than an hour (not future) plus completed generation. Legacy red runs narrow only after both complete.
     Force bypasses skipping. Full drains invalidate prior/unknown evidence and refresh
     markers, including expired ones, even when main is unreadable. Pending carries no completed fingerprint; dry writes none.
     Checks/suites/reviews are not fingerprinted; the age bound repairs missed events.
     Fingerprints cap at 1,000 PRs and newest 100 head statuses; uncertainty always judges.
     Workflow cron/flag changes remain separate; the workflow already ignores this context.
   - Fast path (#1251): an event about one pull request or head judges only that head
     (`--pr N` for `pull_request_target`, `--sha` for `status`, `check_suite` and `workflow_run`),
     with no 45 second wait and no build: it checks out only main's `quality/`, and a self-contained evaluator
     is restored from a cache keyed by main's exact commit and the rules' hash, built (then saved) once per
     main commit, so no .NET install either (#7462). With `FLEET_MERGERULE`
     not `off`, `pull_request_target` admission in `.github/workflows/merge-rule.yml`
     is per pull request and other scoped events' per head. `cancel-in-progress` replaces superseded
     scoped runs even when their job is waiting for the writer lock. The running writer's `always()`
     job guard and explicit `always() && !failure()` step guards survive workflow cancellation,
     including promotion to all-head recovery; failed setup still prevents token minting/posting. Its global
     lock prevents a newer verdict from overtaking it. [GitHub's cancellation contract](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-cancellation)
     distinguishes running jobs from queued work; this also means ordinary manual cancellation
     does not interrupt an active writer (the ten-minute job timeout still bounds it).
     Main sweeps, cron and
     dispatch have slots of their own and never cancel (#1922, #2130); skipped events have unique
     admission keys, so they cancel nothing.
     Before joining the writer queue, cron checks for other queued, pending or waiting scoped
     evaluations. It yields only to a positively identified fresh scoped job; a queue at least
     30 minutes old, unreadable/incomplete API data, or an unknown queued job name lets it run
     with a warning. Versioned job display names classify scoped evaluations versus sweeps;
     this is a weak API classifier, so unknown names never suppress evaluation. Main sweeps,
     dispatch and event runs bypass this check. Cron admission cannot displace a main sweep.
     Fresh replacements cannot keep deferring cron: yielding also requires a completed cron
     writer within the last 30 minutes, established from completed schedule runs and their
     actual writer jobs. Writer success or failure counts; skipped/cancelled jobs do not.
     No such writer, or unreadable history, warns and proceeds. The age is measured at writer
     completion, not the creation time of whichever scoped job is queued now.
     This adds one short read-only job per cron, four paginated active-run lists plus job lists;
     a proposed deferral also reads one page of ten completed cron runs and at most ten job lists,
     stopping when recent writer evidence is found, otherwise warning and proceeding.
     It is not a resolver job per event. The PR dry run in
     `.github/workflows/weekly-report.yml` and the review relay in
     `.github/workflows/merge-rule-review.yml` also cancel in-progress runs per pull request
     (#2577). The run backlog (#4104: up to 30 runs queued on one head, 23 on main's tip) is cut
     three ways. Admission replaces scoped waiters without interrupting active writers; the evaluator's
     generation checkpoint coalesces duplicate sweeps and promotes recovery in the next writer. CI
     starting on main no longer sweeps (main's verdict is its newest completed evidence); finishing
     still does. A status judges again on any failure, error or pending, but on a success only for
     independent-review, independent-review-2, Copilot's and CodeQL's contexts; the accepted
     residual is an unlisted status going pending to success, which waits for the next event or sweep:
     a slower merge, never a wrong verdict.
     Actions-owned `check_suite` events also skip both admission and evaluation: their listed
     `workflow_run` completions already provide the wakeup (GitHub normally suppresses these suites).
     Unknown/external apps still evaluate, including failed, neutral and skipped completions.
     Every admitted writer still waits in the shared `merge-rule` job group with
     `cancel-in-progress: false` and `queue: max`, reading main only after taking that lock.
     `queue: max` holds at most 100 waiters: a full queue fails before runner assignment with
     `Queue is full for concurrency group 'merge-rule'`, as in [the runnerless failure](https://github.com/danswett/agent-bridge/actions/runs/48422069502).
     Scoped replacement reduces that pressure; it does not make the finite queue unbounded.
     Local workflow fixtures pin this policy, not hosted scheduler behavior; observe actual
     supersession and writer completion when validating the rollout.
     SHA-only events retain head keys, not guessed PR numbers: the evaluator must still judge
     every PR sharing that head. The off switch retains uncancellable all-head admission.
     Native cron caller: `agent-bridge-quality merge-rule-backstop --repository OWNER/REPO
     --run-id ID [--now TIME]` reads the paginated queue and bounded cron history, emits escaped
     warnings on uncertainty, and prints `proceed=true|false`. The workflow builds main's
     command before exposing its read-only token, logs warnings and exports only the verdict.
     It posts nothing. The legacy PowerShell helper and fixture script are retired; native
     fake-GitHub parity tests retain queue, pagination, uncertainty and bounded-history coverage.
     A scoped event cannot displace a sweep or another
     head; a newer sweep replaces only a pending sweep, and still judges every open PR. A scoped run that finds main not
     green judges every open pull request, as `--all` does, so a sweep displaced while main turns
     red can't leave another pull request's success standing (about 15 points, only while main is
     red; unchanged verdicts aren't posted again). A scoped run costs about 3 points
     plus one per hundred open pull requests (the light open list, which finds the pull requests
     on the head; those pull requests, each read in full; a re-read before a post); at 15 merges an hour,
     about 3 pushes each, 45 bursts of at most 6 runs is 810 points at the very worst and about
     400 at the 3 runs a burst usually folds to, plus the sweeps (6 scheduled and 15 after main's
     CI, up to 15 points each with 25 pull requests open, 315). Those are historical estimates,
     not a quota guarantee: the Nov 10 repair sweep cost 58 points and 17 REST calls. Retaining
     formerly displaced sweeps adds their existing evaluation cost, with no new job, timer,
     token permission or idle runner minutes. A burst admits at most one writer per active head
     plus one sweep (and one pending sweep), with no pending duplicate per head.
     GitHub's queue cap is 100 pending jobs: additional jobs are cancelled at that cap, not
     promised recovery. The observed 22 open PRs fit, but bursts spanning many obsolete heads
     can exceed that bound. The cron backstop remains best effort; a reliable fleet tick is a
     separate slice. Kill switch: set the repository
     variable `FLEET_MERGERULE` to `off` (`gh variable set FLEET_MERGERULE --body off`); the next
     run, which reads it, goes back to the earlier path: wait 45 seconds, build main's evaluator,
     judge every pull request, in one group. Delete the variable to turn the fast path back on.
   - Before the fast path, runs went one at a time and an event-driven run waited 45 seconds so a
     push's burst of events folded into the one run queued behind it: at about 2 minutes a run,
     at most 24 an hour, so under 400 points an hour at worst and nearer 150 usually.
   - The receipts and the status are honest-mistake guards for sessions sharing the owner's
     account, not a defence against that account: it can post any status. A workflow added by a
     same-repo pull request could, with `statuses: write`, post its own `merge-rule` from GitHub
     Actions, which the ruleset couldn't tell from main's. So auto-merge stayed off, and the merge
     coordinator merged by hand, until a GitHub App with only `statuses: write`, whose key only
     `main` can reach (an environment), posted `merge-rule` and the ruleset was pinned to that App
     ([docs/merge-rule-app.md](../docs/merge-rule-app.md)); both hold since 2026-11-04.

Later, once per-test coverage is collected (§5), selection can narrow from projects to
individual test classes in the slow projects. Project-level selection already captures most
of the benefit, because the slow projects sit at the top of the graph.

Ring 0's command, the same on Windows, Linux and macOS (PowerShell 7.4 or later):

```
pwsh quality/run.ps1            # what this change reaches, on this OS, in-process tests only
pwsh quality/run.ps1 -Ring 1    # what the PR gate would run here
pwsh quality/run.ps1 -Explain   # the selection and why, without running
pwsh quality/run.ps1 -Suite pwa-ui,host
```

Focused local tests for the builder's OWN cut on APPROVED hosts need NO SRE clearance.
Full or hosted verification remains CI-only.
ANYTHING BEYOND (full suites, CI-equivalent verification, serving hosts) needs a
WRITTEN QUALITY ORDER CLEARED WITH SRE; that order does not grant local full-suite
permission. Preserve explicit case holds.
The broad commands above illustrate tooling, not permission for full local runs.
Unavailable tools and CI-only/planned suites are reported explicitly.

**Behind a firewall that blocks api.nuget.org**, set `AGENT_BRIDGE_NUGET_SOURCE` to a NuGet
mirror's `index.json` before running it:

```
$env:AGENT_BRIDGE_NUGET_SOURCE = 'https://<mirror>/nuget/v3/index.json'
pwsh quality/run.ps1 -Explain
```

run.ps1 then uses the package-free native Quality bootstrap to write a new
`tools/AgentBridge.Quality/obj/nuget.mirror.<unique-id>.config` (git ignores `obj/`),
with the mirror as the only package source and the only audit source, and every restore it does
uses that file: the selector's build and each suite's. NuGet's vulnerability audit stays on and
reads the mirror. Overriding only the package sources (`--source`) isn't enough: audit still
tries nuget.org from `nuget.config`, and its NU1900 warning is an error here. Unset, nothing
changes, and the committed `nuget.config`, which CI uses, keeps nuget.org. The local
runner deletes its generated config on exit, including failure; native/build diagnostics
are shown on failure without leaking the source into arguments.

**Offline native generator:** `agent-bridge-quality nuget-mirror-config --out FILE
[--mode generic|ab-ci] [--source-file FILE | --source-env AGENT_BRIDGE_NUGET_SOURCE]` reads source
text verbatim from stdin, a fixture file or the allow-listed environment variable,
never a source-valued argument. It writes only a new, explicitly supplied
owned output, refusing overwrite; it does not apply settings or restore packages.
Generic mode preserves the raw absolute URI/folder as the sole package and audit source.
`ab-ci` permits only HTTPS `packagefeedproxy.microsoft.io` without userinfo, any explicit
port (including `:443`), query or fragment; it writes the normalized URI, requires the
three committed nuget.org SHA256 certificates and clears fallback folders. Errors/status
never echo input. `ab-ci-smoke.yml` uses this command in `ab-ci` mode, after the existing
Quality delivery action verifies the signed executable for the exact checked-out commit.
Source-build fallback is forbidden there: a restore cannot bootstrap the tool before its
mirror config exists. A missing/invalid signed artifact fails the smoke; it must be available
from that commit's `quality-tool.yml` main push before running the self-hosted smoke.
Hosted smoke legs are unchanged. `ci.yml` and `quality/run.ps1` use the dependency-free
`tools/AgentBridge.QualityBootstrap` project, which compiles the same native generator
before package restore. The legacy mirror script is deleted; in-process native tests
retain its package/audit/signature assertions and bootstrap byte-parity cases.

### CI: speed, runners and what gates main

Owner decisions of Nov 22 and 23, 2026 (recorded on #2454 by the Chief; Part of #2454 and #2225). The target is a pull
request and a main push **green in about 5 to 6 minutes**. The numbers below are measured from the 20 runs of Nov 22
(10 main pushes, 10 pull-request runs, read once); a projection is marked *estimate*.

**What sets the time today.**

The table below is historical (Nov 22). The Dec 8 main-path split
([tracking issue](https://github.com/danswett/agent-bridge/issues/6325)) makes
`quality-gate` wait on `plan`, `runner-pool`, `product`, `product-complete`, `ha-integration`
and the three `light-*` jobs, not `app` or `app-installer`. In parallel, `app-gate` still checks the selected
app and installer jobs on PRs and main; publish/sign/attest still require both gates, both
package architectures and the Arm64 SBOM. Required check names and the merge rule are unchanged.
`main_green`'s existing app-test checks remain unchanged too; this is not an app-test waiver.
The Dec 8 evidence measured 43.5 min median merge-to-CI-green; approximately 26 min for the
shorter quality path is a projection, not a result. Ten post-change main SHAs must measure it;
the complete workflow can still take longer while packaging and release delivery finish.

| | Pull request | Main push |
|---|---|---|
| Run wall time | 8 to 14 min (a docs-only PR 0.9 min: the catalog already skips .NET) | 26 to 35 min, one at 55 |
| Critical path | `app (win-x64)` 12.1 min (UI self-test 7.5, publish and pack 3) or `product (windows-latest)` 6 to 13 | `app` 13.6 (p90 22) then `app-installer` 8.9 then `publish` 2.6, serial; the installer starts about 23 min in |
| Queue wait before the first job | 0.6 min | 2.5 min |
| Job-minutes per run | 32 on average (58 at most) | 101 on average (160 at most) |
| Runs cancelled | 3 of 10 pull-request runs (a newer push to the same PR: by design) | **3 of 10 main runs**: a merge replaces the queued run in the one `ci-main` group |

**Status.** *Decided* (owner, relayed by Chief and Eng R8, Nov 22 and 23): the 5 to 6 minute target; main green on build and
test only; running-plus-latest-pending main concurrency; the `ab-ci` labels behind `AB_CI_SELF_HOSTED` with the fork guard; Linux, Arm64 and
the app UI self-test jobs hosted. *Proposed* (not yet recorded as decisions, marked below): the cache policy, the shards, the
path-filter extension, the reused-machine rules, the cost figures and the order of work.

**Test shards (S4, #4104; approved as option A, built in pieces; the planner is the first).** The `product` job's tests are 472 s of its 641 s, and
one project, `Host.Tests`, is 417 s of that, so shards split by **test class** inside the big projects (`Host.Tests`, `App.Tests`), each shard job building
for itself (build once and hand the output over as an artifact is decided after the artifact transfer is measured). A shard runs `dotnet test --no-build --filter`
with one `FullyQualifiedName~Class.` term per class it owns. Two things must hold or a test is dropped or run twice, and `ShardPlanner` (`tools/AgentBridge.Quality`)
is built around them: **every class is in exactly one shard**, and **a term matches only its own shard's tests**. A term `X.` also matches `FakeX.`, and VSTest's
`~` is a **case-insensitive** contains (`Foo.ATests.` is inside `Foo.aTests.`), so classes like that, by case too, are one unit and travel together (3 of Host.Tests' 175
classes, 20 pairs across all projects, in run 45303208572's TRX); the planner compares with `OrdinalIgnoreCase` and sorts ordinally. The plan is a pure function of
the classes discovered and their recorded seconds, so every shard job computes the same plan; a class with no recorded time weighs the median of those that have one, so
a new class is spread rather than piled on. **No discovery step:** a scan of the source missed a class with a custom Fact attribute and 73 of Host.Tests' 4860 tests ran
in no shard, and `dotnet test --list-tests` takes 222 s on Host.Tests alone. So `quality/test-shards.json` has shards 1 to N-1 **list** their classes per project, and
**shard N is the remainder**: it runs everything not listed, by a negated filter (`FullyQualifiedName!~Class.` for every listed class, `&`-joined), so a new, renamed or
unlisted class lands there and is never dropped. Small projects are listed whole in a shard; a project listed nowhere runs whole in the remainder.
`agent-bridge-quality shard-filter --plan FILE --project P --shard I` prints `none`, `all` or the filter, and `--check` reads the plan alone. **An empty shard prints
`none` and is skipped, never run:** `dotnet test` reads an empty `--filter` as no filter at all, so it would run every test. **What the plan must keep true, refused
when it is read:** no class in two lists, no two classes in different shards whose terms match each other's tests, case aside (they would run twice), no class name the
filter language would misread, and every filter under 24,000 characters (Windows' command line is 32 K). **The plan is generated offline, never in CI:** `agent-bridge-quality shard-plan --results DIR --shards 4 --out quality/test-shards.json` reads the TRX files of a run (download all four `coverage-windows-latest-N` artifacts, N=1..4, into separate shard directories under DIR), sums seconds per class, bin-packs each project's classes (collision units together) and gives each project's heaviest bin to the lightest shard so far, so the shards' totals even out. A project under 60 s total (`--whole-under`) is listed whole in a shard. The last bin is **not** written down: it is the remainder, so it has tests on the day and takes whatever is new. **Why grouping stays (exact matching cannot work here):** a filter term is a containment match, and it cannot be anchored at the start of a name. About 320 of the 547 test classes are in the global namespace, so their full name is the bare name and `AnswerFlowTests.` is inside `AgentAnswerFlowTests.` (the real pairs include `ReplyFlowTests`/`AgentReplyFlowTests` and `GrowthTests`/`TurnBuilderGrowthTests`). So colliding classes form one unit and land in one shard, and `shard-plan` simulates every known class against the finished plan and writes nothing unless each runs in exactly one shard. A new unlisted class that contains a listed term is not dropped: the same term that keeps it out of the remainder includes it in its own shard, once. Linux's plan (`quality/test-shards.json`, four shards), regenerated Dec 11 from main run 48884344756: 10,277 s of serial Windows test time becomes 2,489, 2,481, 2,489 and 2,819 s per shard; that run did not test HomeAssistant, Host.Core, Roster or Hooks, so their entries are kept from the first plan (run 45303208572). **Windows x64 runs its own nine-shard plan** (`quality/test-shards-windows.json`, owner P0 Dec 12: `product-test-shards --of 9 --plan quality/test-shards-windows.json`; six shards from #7095 until then), regenerated Dec 15 with `shard-plan --shards 9` from main runs 49695853555 and 49692295258 (all nine `coverage-windows-latest-N` TRX of each; every test project ran): per run, 7,127 s of serial test time becomes 796, 781, 764, 749, 923, 761, 772, 739 and 842 s per shard, where the Dec 12 plan (from run 49075774981) gave 683 to 1,067 s on the same runs. Shards 5 to 8 of those runs were self-hosted, so their classes weigh a little heavy. The heaviest shard holds classes of about 600 s (for example `PlanCommandTests`) that a plan can't split. `shard-verify` checks both plans; `CiPlan.ProductShards`, `product-shard-gate` and the matrix agree on each OS's count. **`shard-filter --of M` fails unless M is the plan's shard count**, so a CI matrix built with fewer jobs than the plan has shards fails instead of silently skipping the remainder, when it passes `--of` (it is optional: without it nothing checks). **The verify-only gate (R8c ruling, Nov 23).** `agent-bridge-quality shard-verify` runs after the build, in `product`'s first Linux shard (unprivileged: no secrets, no write token; never a `workflow_run` job; `--max-seconds`, default 120, and the step's own timeout). For each built test assembly it reads the test methods from metadata alone (`System.Reflection.MetadataLoadContext`: no type is loaded, no static initializer or test code runs; references resolve from the assembly's folder, then the .NET and ASP.NET Core shared frameworks, one file per name). A test method is a method, public or not, instance or static, of a concrete or static class, declared there or inherited from a base (an inherited one is counted under the inheriting class, as xunit reports it; a base's private method is not counted), carrying an attribute that derives from `Xunit.FactAttribute`: Fact, Theory and any custom subclass, found by base chain, not by name. The name is VSTest's `FullyQualifiedName`: the type's full name with nested types joined by `+` (`Ns.Outer+Inner.Method`), then the method name, with no generic arity and no theory arguments; the match is VSTest's `~`, a case-insensitive contains. A test compares this matcher with a real `dotnet test --list-tests --filter` over look-alike fixtures (a term inside another class's name, a different case, nested, generic and inherited methods, static and private ones, a static class, a custom Fact, an abstract class). Each method must run in exactly one shard; a new unlisted look-alike that holds terms of two shards, or any method no shard runs, fails the pull request that adds it, naming the method. It fails closed: an unreadable plan, a missing or unloadable assembly, an assembly with no tests, a plan project whose assembly was not given, no assemblies at all, or the time box running out. **The remainder guard (audit B2, #6331).** The plan rots: by Dec 11, 497 new unlisted classes had piled into the remainder (46.6% of methods), and shard 4's p90 neared the job timeout. CI passes `--max-remainder-share 0.4 --fail-remainder-share 0.6`: shard-verify counts the methods only the remainder runs, and above 40% prints a `::warning::` naming the share, the counts and the fix (regenerate the plan with `shard-plan` from a recent main run's `coverage-windows-latest-N` TRX) but passes, so drift never turns main red on an unrelated merge; only above 60%, where the remainder would outrun its timeout anyway, does it fail. Without the options nothing is checked. Automatic plan refresh remains a later piece; the shard legs and missing/skipped-shard rejection through `product-complete` and `quality-gate` are active.

**Product shards (hosted activation).** `agent-bridge-quality product-test-shards --target FILE --shard I --of N` uses the existing
`shard-filter --of` contract per selected test assembly, intersects the ring filter, and never starts a `none` choice. It runs one-project filters in
a next-free-worker queue (four hosted processes, the existing share cap self-hosted), retaining Windows' failed-case retry and Linux's single attempt. Each child
must leave complete, correctly attributed TRX and coverage; project coverage merges into the shard's report. Explicit empty shards record no work.
An empty ring/shard intersection is accepted only with complete zero-result TRX; missing or malformed evidence fails. Exception cleanup kills an owned worker's
whole process tree; a forced termination of the parent cannot run that cleanup. Each child publishes its summary on completion with synchronized appends, preserving completed retry ledgers if another worker times out. Worker output reaches the job log as it is written, so a job timeout cannot hide a failure line from main's rerun. Native `ProductTestShardsTests` cover execution and refusal parity; the legacy source/offline checks remain for a separate deletion cut. `ProductShardGateCommandTests` cover the unchanged completeness gate and exact Arm64 waiver.
**Guard classes first.** The reflection guards `QuarantineTests` (App.Tests) and `InjectorArchitectureTests` (Host.Tests) used to fail 15 to 25 minutes into a
long shard. `product`'s step "Guard classes first, where this shard runs them" calls `product-test-shards` with the main step's plan and filter plus
`--first-classes QuarantineTests,InjectorArchitectureTests`, right after the build. Membership is the plan's: for each selected project the plan runs in this shard,
it reads the built assembly's test names from metadata (as `shard-verify` does) and keeps the tests the plan routes here (`RunningShards`) whose class has one of
those simple names; no shard number is written down, and a shard holding neither is a no-op. Each holding project runs `(filter)&(plan's filter)&(FullyQualifiedName~Class.)`
once, never retried (they are guards), with TRX and coverage in `TestResults/first-classes`, its own directory (each project's TRX must be its assembly's), which the main
run merges into the shard's coverage and stage-ci-diagnostics publishes with the rest, so `shard-plan` still sees those classes. Its `test-filter` output, TEST_FILTER
`&FullyQualifiedName!~Class.` for each class found (at most 2,000 characters), is the main step's TEST_FILTER, so they don't run twice.
**The typed-delivery contract is required and never retried (#4791).** A failed `TypedDeliveryContractTests` or
`TypedDeliveryContractGuardTests` case keeps the job red with no retry, and main's known-flake rerun leaves it red
even when a flake issue names it. A failed or timed-out job whose log is unreadable, or holds a contract failure line
the parser cannot read, also stays red, even beside a known flake. The `typed-delivery-contract` catalog suite
names it, and its guard test fails if the contract class gains a Category trait or a Skip, or if a line naming it
in a workflow, or a `quality/` script or config file (never prose), holds a negated filter, a skip or a quarantine. Every negated test-name filter must
resolve, through any same-file variable, to a literal naming no part of the contract; anything unresolved fails, as does negating one of its trait keys.
A skipped guard cannot report itself, so `agent-bridge-quality check` (every PR) fails if the guard file is missing,
loses the plain, uncommented `[Fact]` on `TypedDeliveryContractIsNeverSkipped`, or gains a Skip, a Trait, a runtime skip, a block comment, `#if` or using alias,
or if a workflow or `quality/` negated test-name filter, literal or same-file variable, matches part of the guard's own name.
`ci.yml` runs four hosted shards per selected Ubuntu/Windows x64 OS; the exact legacy `product (windows-11-arm)` remains unsharded and keeps only its existing
failure waiver. Each leg still builds the whole solution; binary/container checks, shard verification and cache saves run once per OS, on shard 1.
PR runs start at most four product legs at once, rather than all eight x64 legs, to reduce hosted-runner
contention alongside main and app jobs. This is a per-run cap, not reserved capacity or a repository-wide limit:
all selected shards still run, potentially in two waves. Main pushes run all eight x64 legs in parallel (Arm64 is the daily schedule's, #6331 R2);
critical-release dispatches and the schedule retain all nine (four per x64 OS plus Arm64); their cancellation and publish rules are unchanged.
`product-complete`, required by both `quality-gate` and `main_green`, matches typed result records to every planned OS/shard and the current run/SHA.
Missing, duplicate, cancelled or failed blocking legs fail closed. Successful records from earlier attempts of the same run/SHA support failed-only reruns.
Each leg records its status after build-server cleanup and preserves cleanup failures; only artifact uploads may follow that final script.
The existing latest-job failure checks and exact Arm64 waiver remain required too; records cannot replace them.
Artifact names include the shard; existing trusted-runner routing is unchanged. The self-hosted return remains separately hygiene-gated;
no repository variable changes here.
On Windows Arm64 only, the `ShardVerifyTests` real-listing subprocess deadlock guard is ten minutes
(three minutes elsewhere); `InstallationScanTimeoutTests` handoffs allow thirty seconds (five elsewhere).
The enclosing product-test inactivity watchdog is twelve minutes on Windows Arm64 for both the
coverage attempt and any failed-method retry (five minutes elsewhere), leaving time for listing cleanup.
These are wall-clock test guards, not changes to the simulated 120/132-second installation scan budgets,
test selection, result assertions or the product's timeouts.
**Rollout:** the latest pre-activation main run lacks `product-complete`; once the new `main_green` requirement is read,
PRs HOLD until the first successful post-merge main run supplies it. Do not waive completeness to bridge this interval.

**What gates main: two lanes (decided, owner, Nov 23, S2, #4104; built in the pieces below, each marking itself done here).** `ci.yml` is to become the **FAST lane**, the only
one the merge rule, main-red and the ruleset read (through `quality-gate`): `plan`, `product` (the build and the affected tests, on Windows and on
Linux), `ha-integration`, the three `light-*` jobs, and `app (win-x64)` as a **build only** (it compiles; it neither self-tests nor packs). **No `pwa-ui` or
`pwa-e2e` is to be in it:** the owner's decision A moved WebKit and `pwa-ui` off the merge path. A second workflow, `full.yml` (built, pieces 4 and 5), is the
**FULL lane**, which never gates a merge: the x64 app self-test (sharded), `app-pack` and `app-installer` for x64 and Arm64,
`app (win-arm64)`, `product (windows-11-arm)`, `pwa-ui` and `pwa-e2e` (Chromium and WebKit), `spikes` and `spikes-linux`, and an aggregate
`full-gate` that, like `quality-gate`, fails when a job it selected was skipped (so a FULL run whose WebKit lane did not run is not a pass).
* **When FULL is to run.** For every push to `main`, at once, beside that push's FAST run (owner ruling A, Dec 13, for #6369's c1: R0 and R1 green within 15 minutes of a merge, which R1 waiting for the whole CI run, then 27 min p50, could not reach). Its `trigger` names the pushed commit only when a FAST push run on main exists for exactly it (read by commit through the API, with a few tries, since both start together; it need not have passed yet), so it packs as
  `0.1.<that run's number>` and the version stays above every release: a workflow of its own would count from 1, below them all. A commit is validated when both its FAST and its FULL run are green: Pages, `release-full-run` and the train read the FAST run's result as well as FULL's, never FULL's alone. Pushes share one group (`full-push`, `queue: max`) that never cancels: one FULL run goes at a time and every push's run waits its turn, since GitHub admits waiting runs by arrival, not commit order. A push's first attempt admitted after `main` has moved past it cancels itself in `trigger` (`actions: write`) when `main`'s head has its own pushed FULL run that is waiting, running, or finished green or red, so the queue doesn't back up: that run validates its ancestors, and the cancelled run reads as having tested nothing. The trigger names that tip in its `superseded` output one step before the cancel, and `full-gate` is skipped, never passed, only when the trigger was cancelled with that output set (#7477): a run main moved past shows a skipped `full-gate`, not a red one, while a trigger that failed, or was cancelled before naming a tip, still fails it. Every reader of a FULL run (Pages, `release-full-run`, the train, `full-red`) passes over a cancelled run, so such a commit is validated through the tip's run, never as passed itself. Otherwise it tests its commit. A re-run waits its turn and tests its commit. A group per commit (Dec 13, #7154) put about 12 hosted jobs on every push beside R0, and R0's Windows shards queued 4-7 minutes for runners. A run's name, `Full <sha>`, is the commit it tested, and Pages, the train and `full-red` attribute by it. (Until Dec 13 FULL followed each green FAST run as a `workflow_run` of `CI`, only the newest; the catalog check, `FullLane`, now allows `push` to `main` exactly, `schedule` and `workflow_dispatch`, and pins the trigger's `ok`.) To re-run it, dispatch FULL by hand on `main` while that commit is still
  main's tip: `gh workflow run full.yml --ref main` (no input: it tests the tip of `main`). A by-hand FULL run on `main` at the exact commit counts for Pages and the train (`release-full-run`: `head_branch` is `main`,
  `head_sha` is that commit), and one on any branch never counts; only people who can run workflows here (write access) can dispatch it. There is no scheduled sweep for a commit without a FULL run and the release train
  does not dispatch FULL (neither exists yet).
  **A FULL run that never starts, or is cancelled, is silent**: `full-red.yml` alerts on a red job, not on an absent run, and a Pages deploy that waits for it just waits. FULL's own run state is not watched, but the stale-PWA alarm (`stale-pwa.yml`, #4369/#4466, on main) notices the effect: it compares the served build's time with main's newest `pwa/` commit's time (not the clock), checked every four hours: it fires once that commit is dated more than 24 hours after the served build; a newest commit dated within 24 hours of the served build is not seen until a later `pwa/` commit widens the gap.
  It does not see a FULL run directly, and it is quiet when only a path Pages deploys but `pwa/` does not hold has changed. The PWA runbook (`ops/runbooks/pwa.md`) says how to unblock Pages by hand.
  **Only for a run it may follow, and on that commit** (enforced by the catalog check, `FullLane.Check`, once `full.yml` exists): every job but the
  aggregate needs the `trigger` job and runs only when `needs.trigger.outputs.ok == 'true'`; `ok` tests a run by hand, or a `workflow_run` whose
  conclusion is `success`, whose event is `push`, and whose branch is `main` (the trigger reads the run through this repository's API, so a fork's run never resolves; a pull request's or another
  branch's run never starts a job); and every checkout is `ref: ${{ needs.trigger.outputs.tested }}` (the trigger reads the CI run's commit through the API and refuses anything but 40 lowercase hex; no other job reads the event's commit) with `persist-credentials: false`.
  The trigger also exports `ci-run-id` and `ci-run-number` from that completed successful FAST push, for app artifacts and `0.1.<FAST run number>` versions.
  An unsuccessful upstream FAST push completion selects no work: the trigger skips FAST evidence validation,
  the FULL jobs stay skipped, and `full-gate` succeeds with a "nothing to test" summary, avoiding a false FULL incident.
  Selected FAST metadata rejects empty TSV fields before Bash can collapse them into apparently valid evidence.
  A by-hand run refuses to start its work without a successful FAST push to `main` for its exact commit; it never substitutes a different commit or FULL's own run number.
* **A red FULL lane opens an issue** (`full-red.yml`: **one open issue per red job**, label `full-red`, a comment on it for each later red commit) and
  **never holds a merge**: merges continue. `agent-bridge-quality full-red --run-id N --repository OWNER/REPO` implements the alert in `full-red.yml`, using the same workflow token and permissions.
  Native offline fixtures live in `FullRedCommandTests`; the legacy PowerShell implementation, its test script and their catalog triggers have been removed.
  It acts only on a Full run **of this repository, on main, started by a push to main or by hand** (or by the CI completions that started it before Dec 13): a fork's run, a
  pull request's, and a fork's branch named `main` are passed over, in the native command and again in the workflow's `if:`. It finds a job's open issue by the hidden marker
  `<!-- full-red-job:<name> -->` in its body, never by label (Quality may change labels), so a persistently red job is one issue with a comment per commit, not a
  flood; a re-run of a recorded commit adds nothing, and when the job passes again it comments once that it is green and leaves the closing to a person. FULL runs finish out of order, so the body records the newest run and attempt (`<!-- full-red-run:<id> attempt <n> -->`): an older run only comments, and a later attempt of the recorded run going green clears it. It lists
  **Blocking** red jobs (x64 anything, the Arm64 pack, any other job) apart from **Waived** ones (the Arm64 self-test, tests and installer: recorded in an issue
  though the run succeeded, publish continues). The aggregates are never a cause; a run that failed with no failed job behind it (a startup failure, a skipped or
  cancelled job) is red as `(whole run)`. Job names are cut to a safe alphabet, the only label is `full-red`, and any API error fails the run (only "the label
  already exists" is let through). The workflow queues its runs (`queue: max`) so a burst of Full completions drops no alert.
* **What is to read which.** The merge rule's `main_green.jobs` and `main-red` are to name the FAST jobs only, and the catalog is to mark the FULL
  suites `lane: full` with their `full.yml` job names (the validators then read both workflows). The ruleset keeps requiring only
  `quality-gate` and the merge-rule status. **The merge rule's side is enforced** (piece 7b, the catalog check, `Completeness`): every job
  `main_green.jobs` names is a `ci.yml` job, by job or display name, so naming a `full.yml` job (a FULL job never gates a merge) or one no workflow has is a
  problem. `main-red` reads only the `CI` workflow's runs, so it is on the FAST names by construction.
* **The release train is to gate publish on FULL** (docs/app-windows.md, "The release train"), and its selector already does
  (`build/select-release-commit.ps1`, fixtures in `build/test-select-release-commit.ps1`, piece 1 and 2): it takes the newest `main` commit whose FAST
  lane **and** FULL lane are green, and publishes FULL's packages, never rebuilding. FULL must show, all succeeded: `full-gate`; the x64 self-test, pack and installer; the
  **Arm64 pack**. **What runs the app on Arm64 is waived** (owner, #2454 and "ship now"): its self-test, its tests and its installer (which installs and
  starts the app, so it is the Arm64 self-test; #4159), **but never silently**: the train's publish summary carries a notice listing every waived Arm64 result
  (`Format-WaivedNotice`), and `full-red.yml`'s alert opens for a red Arm64 job too while publish continues. **x64 stays strict:** its self-test,
  pack, installer and SBOM are each required, and an absent, skipped or cancelled x64 job is no pass. The Arm64 package is never optional,
  and the packages, both SBOMs (the Arm64 one is what attestation needs) and both installer inputs (the train's verify downloads them; they are kept 7 days, the packages and SBOMs 30, so the train must run within 7 days of the FULL run) must be the FAST run's number, **never FULL's own run number**. FULL's run is found by the
  commit's `head_sha`, never by branch. `publish` is the train's, not `ci.yml`'s. Until the train publishes by itself, "Releases and updates" in docs/app-windows.md
  describes what runs.
* **Pages waits for FULL** (owner decision B, R8b on #4104: a Pages deploy is a release, so it never goes out on the FAST run alone. It deploys **when the
  PWA jobs passed in that commit's FULL run**; the rest of FULL being green is the app release's gate, the train's, not Pages'). `pwa-ui` (nine legs) and
  `pwa-e2e` are in `full.yml` (piece 5), and native `pages-candidate` takes them from either lane: a main commit deploys when `plan`,
  all four `product (ubuntu-latest, N/4)` shards and every job in `pages-jobs.json` passed (historical runs may instead have the exact unsharded Linux job), each in the FAST run or in the same commit's FULL run, found by the commit its title names
  with the native shared `release-full-run` command (a push, a `workflow_run` or a run by hand, on `main` exactly, for that commit, and not `skipped` or `cancelled`; a title-less `workflow_run` row never counts; the repository scoping comes from the API path, which lists this repository's `full.yml` runs, so no caller passes a repository column). An older commit's FULL run can be re-made by a **by-hand run of `full.yml` on `main`**: `gh workflow run full.yml --ref main` (it tests main's tip, so run it while that is the commit to deploy). Only people who can run workflows on this repository (write access: Quality, Engineering, the owner) can dispatch it, and a dispatch on a **branch never counts** for Pages or the train (a test proves it): no one deploys a branch's PWA by dispatching FULL on it. A FAST run that lacks the PWA jobs, with no FULL run yet,
  **never deploys**; a job in both lanes, a missing or extra shard, a running or wrong-commit job are refused; only the named jobs count, so a FULL run red
  elsewhere (spikes, Arm64) does not hold Pages. `pages.yml` gathers only requested FULL evidence and watches `Full` as well as `CI`.
  Pages builds `tools/AgentBridge.Quality` in Release with a NuGet cache before calling its DLL.
  The offline `pages-gate --head SHA [--live SHA] [--status STATUS] [--main-status STATUS] [--files [PATH ...]] [--rollback-status STATUS]` command is the workflow's deploy/skip evaluator, preserving its ordered two-line verdicts. `PagesGateCommandTests` retains the gate cases; `quality/test-pages-workflow.ps1` retains candidate, FULL-lane, rollback and workflow fixtures and propagates failures through CI. The legacy gate and duplicate test scripts are removed; `pages-candidate.ps1` remains only as the legacy fixture oracle, not a workflow caller.
  `pages-candidate --input FILE --manifest quality/pages-jobs.json` reads `{runs:[...],full:{SHA:run-or-null}}` offline.
  Its JSON `lookup` requests only the next missing FULL run; add that run with its jobs (or null if absent) and evaluate again.
  Final JSON preserves `sha`, `jobs`, and `reason`; malformed input exits 2 and the workflow fails before emitting deployment outputs.
  `release-full-run --repository OWNER/REPO --sha SHA` prints the API path of main's newest 100 FULL runs (one page);
  adding `--rows JSON` selects from a JSON array of TSV rows (id, conclusion, head_sha, event,
  head_branch, optional repository, optional display_title; Pages and the train's PowerShell selector pass the title, and an untitled `workflow_run` row tests no commit) and prints `{ "Id": "...", "Conclusion": "..." }` or `null`.
  A supplied repository column must match `--repository` exactly; malformed arguments/JSON exit 2.
  Native fixtures are `ReleaseFullRunCommandTests`; the other release-selection behavior and
  fixtures remain in PowerShell for later retirement cuts. Build the Release tool before running
  `build/test-select-release-commit.ps1`; neither native mode fetches or publishes anything.
* **Before go-live** (the train and Pages relying on FULL): a real `workflow_dispatch` of `full.yml`, and a real `workflow_run` one, prove that the run found by
  `head_sha` is the run that tested that commit (its jobs' checkouts are that sha), **and show the `head_sha` GitHub returns for a `workflow_run` run and for its
  jobs** (the train and Pages both compare it with the commit; if GitHub returns the default branch's tip there instead, they fail closed and never deploy or
  publish, which is safe but must be seen once). **It must also compare each job's actual checkout sha with the commit**, since a newer push can land before a
  `workflow_run` starts and the run can then carry the newer `head_sha` while testing the older commit: the `trigger` job's summary line records the sha it
  was given, and each job's `actions/checkout` is that sha, so a run that tested another commit than the one it is found for is visible. The first train run is read by a person.
* **Delivered in pieces** (each at most 400 whole lines, tests and this text first): (1) the selector and this text, done (#4217); (2) the selector's conditions
  (Arm64 pack, SBOMs, `full-gate`, `head_sha`) and this wording; (3) the catalog's `lane` and the validators reading both workflows, done: a suite's `lane` is `fast` (the default; its `where` names `ci.yml` jobs) or `full` (its `where` names `full.yml` jobs), `check` reports a mismatch, and once `full.yml` exists it is checked too (it may trigger only on `push` to `main`, `schedule` and `workflow_dispatch` (until Dec 13, `workflow_run` instead of `push`); its `full-gate` must need every other job, run `if: always()` (or that alone but for a trigger cancelled after naming the newer tip, #7477) and read `toJSON(needs)`); (4) `spikes` and `spikes-linux` to
  `full.yml`, done (`full.yml` now exists: a `trigger` job, the two spikes jobs and `full-gate`; the spikes also left `main_green`); (5) `pwa-ui` and `pwa-e2e`, in three parts: 5a Pages waits for FULL, done (`pages-candidate.ps1` reads the PWA jobs from either lane); 5b `pwa-e2e` to `full.yml`, done (and `pages.yml` watches `Full` and passes the FULL lookup); 5c `pwa-ui`, done: its six legs are in `full.yml`, the apt-fallback proof's trigger is `full.yml`'s dispatch with its one boolean `force-apt-fallback` (#4508; `ci.yml` keeps its `workflow_dispatch` for Quality's critical release only: `critical-release` and `critical-reason`, no `force-apt-fallback`), and the pull-request-only repeat-changed-specs step is dropped (owner decision A: flakes surface in FULL; `tools/repeat-changed-specs.mjs` stays); (6) the `app` job split into the FAST build and the FULL self-test, pack and installers, with `full-gate`;
  (7) `full-red.yml`, `main_green` and `main-red` on the FAST names, done. Quality alone pushes `ci.yml`, `full.yml` and the merge rule: from (4) on, a piece is a patch.
**Main's concurrency: every push runs at once** (owner P0, Dec 12), in its own run-id group with
`cancel-in-progress: false`; the shared `ci-main` group is gone. Untested and
unpublished changes carry into the next run's cumulative plan (section 4, item 7); the merge rule judges the
newest usable finished product evidence, not a run per commit. Pull requests keep one group per PR with `cancel-in-progress: true`. A re-run keeps its own group, as
now. Release order no longer rests on `ci.yml`: the release train orders releases.

**Where jobs run.** The Windows x64 product build-and-test jobs (`product (windows-latest, N/9)`; `N/4` before Dec 12, `N/6` from #7095) can run on
the **`ab-ci` pool**, labels `[self-hosted, windows, x64, ab-ci]`, ephemeral repo-level runners that SRE R4 registers on
SRE-owned machines (tools: git, GitHub CLI `gh`, pwsh 7, the .NET SDK from `global.json`, Node 20, Visual Studio Build Tools and the
Windows SDK). **Main has a disjoint reservation:** with `AB_CI_SELF_HOSTED=true`, main push
product legs require `ab-ci-main`, and same-repository PR Windows product shards run on hosted `windows-latest`. With `AB_CI_RUNNER_POOLS`, the shards a
same-repository PR's idle `ab-ci-pr` runners admit (lightest first, as on main; without it, shards 8-9) require `ab-ci-pr` only while the repository variable `AB_CI_PR_SHARDS` is `true` (default unset: off),
so the owner can switch that back without a workflow change. On Dec 2 (20 main and 40 same-repo PR runs), PR shards 3-4 on
`ab-ci` waited a median 13 minutes (90th percentile 37, max 52) against hosted shards 1-2's 5 (11, 13), and main's
shards queued behind them (#5034). Pool labels are now required even without inventory admission; no runner may have both.
With a runner pool key (`AB_CI_RUNNER_POOL_APP_KEY`, else `AB_CI_AUTOMATION_APP_PRIVATE_KEY`) and `AB_CI_RUNNER_POOLS=true`, each takes
only as many shards as the no-checkout `runner-pool` job saw idle; the rest run hosted
([ci-runners.md](../docs/design/ci-runners.md)). A main push with `AB_CI_MAIN_PUSH_SHARDS` (and `AB_CI_MAIN_PUSH_LINUX_SHARDS`)
set skips that hosted job and takes exactly the listed shards instead; unset is today's routing. `AB_CI_PR_STATIC_SHARDS` does the same for
every pull request (same-repository, not `fixes-main`: listed Windows shards to `ab-ci-pr`, the rest hosted). With `AB_CI_PR_LIGHT=true`, a same-repository pull request runs `plan`, `product-complete` and `quality-gate` on the reserved `ab-ci-pr-light` lane, never a main, release or Linux pool. With `AB_CI_MAIN_SPILL_AHEAD`,
a main push that finds that many earlier main-push runs unfinished runs those shards and `product-complete` hosted instead. With `AB_CI_MAIN_LANES` set to `2` or `3`, first-attempt main pushes share that many concurrency groups by the last digit of the run number, so GitHub keeps one run going and the newest waiting in each and drops superseded waiting runs without any runner; `main-spill` is off while it is set ([ci-runners.md](../docs/design/ci-runners.md), "Main's lanes"). Fork PRs use hosted runners for all shards.
With `AB_CI_MAIN_LINUX=true`, a push to main (and nothing else) runs its light jobs and its listed Ubuntu shards (never `coalesce`, whose token can write) on
`ab-ci-linux` whatever `AB_CI_LINUX_PRODUCT` says ([ci-runners.md](../docs/design/ci-runners.md#mains-linux-jobs-on-ab-ci-linux-ab_ci_main_linux)).
With `AB_CI_LINUX_LIGHT_LABEL=true` those light jobs (not the shards) ask for `ab-ci-linux-light` instead, a label SRE also gives Linux runners that take no product shard.
Only with `AB_CI_LINUX_PRODUCT=true` do Ubuntu product shards use idle `[self-hosted, linux, x64, ab-ci-linux]` capacity from that
same isolated inventory, up to three shards (2-4), independently of the Windows pool switches.
Shard 1 stays hosted so its named relay Docker container and port binding cannot leak across jobs.
The master switch and same-repository/non-draft PR guard still apply; overflow, missing
credentials and unreadable inventory stay on `ubuntu-latest`. The Linux-specific switch
defaults off pending pool qualification after PR #6703's workspace-isolation failures;
unset or non-`true` keeps all Ubuntu shards hosted without changing Windows routing.
No variable or provisioning is changed here. Windows on Arm and the entire `app` job stay hosted.

**Main control-plane priority** ([issue 6146](https://github.com/danswett/agent-bridge/issues/6146)):
main push `plan`, `quality-gate` and Merge rule's `backstop` require
`[self-hosted, windows, x64, ab-ci, ab-ci-main]` when `AB_CI_SELF_HOSTED=true`.
They do not wait for hosted PR capacity or the hosted inventory job. `quality-gate` holds only `github.token`
(Eng, Dec 14: a self-hosted job holds no secret and runs only for a push to main); before that move it queued
about 27 min behind a merge burst's hosted jobs while `main_green` waited on it. Its steps are pwsh, which both
pools have. On main's pool a failure builds the waiver in a clean workspace through the runner's NuGet mirror.
PR gates and `app-gate` stay hosted. PR planning stays hosted;
the App-key-bearing `evaluate` job also stays on a fresh GitHub-hosted `ubuntu-latest` machine.
Runner labels do not prevent same-repository PR workflows from selecting persistent runners.
Main-only checkout, workspace cleaning and the protected environment do not remove earlier job state.
The evaluator needs enforced trusted-workflow runner access or fresh-machine isolation before moving;
this reservation does not solve hosted-capacity starvation of the evaluator.
PR product work cannot take the main label, even with inventory admission off. This reserves capacity,
not scheduler preemption: main product jobs can share it, and Arm workloads still use hosted capacity.
Existing same-PR cancellation remains unchanged; main pushes run at once, and with inventory admission a main push leaves one idle `ab-ci-main` runner to the next push's `plan` (a count, not a guarantee; with admission off, main shards can still hold every `ab-ci-main` runner and a next `plan` waits for one). Merge rule admission
coalesces duplicate head events, but never cancels an active writer or drops its queued recovery sweep.
The master switch restores hosted routing for every job; missing main labels with the switch on queue,
not silently spill control jobs back into the saturated hosted queue. SRE owns labels and capacity;
this workflow change does not provision runners or enable switches.
The runner account must resolve `gh` for main planning and Merge rule backstop API calls;
`ab-ci-smoke.yml` now fails qualification when it is absent. SRE qualifies each reserved runner before enablement.
The native backstop reuses planning's job-scoped NuGet/.NET/MSBuild isolation and package-free
strict-mirror bootstrap on self-hosted runners, with `--disable-build-servers` on both build
entrypoints. Cleanup precedes the bootstrap and build, so it cannot delete the command before
the queue check; the read-only token is exposed only for that check. Hosted routing skips the
self-hosted setup and keeps its normal feeds.
Planning builds disable persistent build servers instead of shutting down all build servers under
the runner account, so a colocated job's compiler is not stopped. The cache-policy guard accepts
that alternative only for the reviewed planning scripts, fingerprinted together with their explicit
shell settings in `CachePolicy.PlanningScripts`. Those scripts disable servers on every SDK build
entrypoint and invoke only the prebuilt Quality DLL afterwards. New or modified scripts, including
variable-held executables without literal `dotnet` text, require cleanup until the whole script is
reviewed and its fingerprint deliberately updated. Line endings and outer whitespace are normalized.
`quality-gate` (a push to main) follows the same contract, with its scripts fingerprinted beside planning's.
Other reused jobs still require final cleanup.

* **The routing guard is required** (the repository is public and the runners persist). A job takes `ab-ci` only for a
  `push` or a pull request whose head is this repository:
  `vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository)`,
  and falls back to the hosted label otherwise. A fork pull request, and anything run by `pull_request_target`, never
  reaches a self-hosted runner except the trusted-main Merge rule backstop (the owner also set fork-PR approval to every external contributor). The repository
  variable `AB_CI_SELF_HOSTED` flips every leg back to hosted runners when not `true`, without a
  workflow change. The routing lint pins the main-first shard rule and its `AB_CI_PR_SHARDS` switch as well as the fork guard. **Capacity first
(proposed):** even after pending main runs are coalesced, a selected full run costs about 101 job-minutes today and about 55 once
pack, installer and `sign` are off the gate, and the pool is first-come first-served. Before `AB_CI_SELF_HOSTED` is set to
`true`, SRE R4 checks the pool's queue (runners registered against the jobs a busy hour sends it) and sets it only while jobs
start within about a minute; a queue that grows is the signal to add runners or flip it back.
  `tools/AgentBridge.Quality/RunnerRouting.cs` parses each `runs-on` (and each caller's `with:` input naming the pool) as an
  expression: the pool is reachable only through `<guard> && <self-hosted label> || <hosted label>`, other `&&` conditions
  only narrowing. A swapped or chained fallback, a negated or widened guard, a label only tested, a runner group, a bare
  self-hosted label, a runner from a variable, input or event field, an unparseable file, and a self-hosted job where
  `pull_request_target` or `workflow_run` can run all fail (`CiRunnerRoutingTests`, `CiRunnerGuardProbeTests`).
  The sole exception pins `merge-rule.yml`'s `backstop` job, exact main-ref/master-switch route,
  unconditional main-only checkout without persisted credentials or a repository override, no inline expression
  interpolation in scripts (`CiMainPriorityTests`). The privileged evaluator cannot use that exception.
  Neither job executes PR source; the existing App-token scopes, protected environment and serialized writer remain unchanged. It
  fails closed: a runner is hosted only when every value it can take is on the hosted allowlist (`ubuntu-*`,
  `windows-latest`, `windows-20xx`, `windows-11-arm`, `macos-*`), the self-hosted value is a literal, and the one runtime
  matrix allowed, `ci.yml` product's `product-os`, is pinned to that list by native `ProductOsPin`.
  `RunnerRouting.ProductOsProblems` defaults to the native `PlanCommand.cs` source. The pin uses its Roslyn dependency:
  it parses, never executes, the target; missing/unreadable source or unsupported syntax fails
  closed. It pins the native mapping, selection/fallback, output ordering, serialization and newline check before either
  append. Outside pinned statements, closed locals, identifiers and calls reject alternate writes, aliasing,
  helper replacement and exception suppression. Pattern, out and deconstruction variable bindings are also forbidden
  outside pinned statements (`ProductOsPinTests`).
  Changes to those source statements need a corresponding reviewed pin update; comments and formatting are ignored.
  The PowerShell parser, process adapter and `plan.ps1` are retired. `CiRunnerResolutionTests` checks the native
  source pin; `PlanCommandTests` compares outputs and summaries with frozen legacy fingerprints.
  Those fingerprints normalize only platform line endings and the independently checked fixture merge-base hash.
  `PlanParity.tsv` pins SHA-256(outputs + NUL + summary), captured from the unchanged script at
  [82524e6c](https://github.com/danswett/agent-bridge/commit/82524e6cdc9cb139895512388304b4ddb59f9bba).
  CI's four planner callers are native.
  The source lint catches accidents and plain-text edits, not deliberately obfuscated code by an author who can also
  edit the pin (review does). This lint passing is a precondition of setting
  `AB_CI_SELF_HOSTED` to `true`.

  **Native capacity check:** build with `dotnet build tools/AgentBridge.Quality -c Release`, then run
  `dotnet run --project tools/AgentBridge.Quality -c Release --no-build -- ab-ci-capacity --live`.
  This read-only command uses gh's existing login (repository administration read), defaults to
  `--repository danswett/agent-bridge --runs 30`, and reads at most that many queued and in-progress
  runs per status. `--max-queued 0 --max-wait 60 --min-online 1` are the capacity defaults.
  Exit 0 means the pool keeps up, 1 means capacity failed, 2 means it could not read;
  more than 100 runners or jobs in a run is refused rather than trusting a truncated page.
  Offline checks still accept `--runners FILE --jobs DIR` and optional `--now ISO-8601`.

  **The one alternative to the guard: a run by hand on main.** `(<guard>) || github.event_name == 'workflow_dispatch' &&
  github.ref == 'refs/heads/main' && inputs.use_ab_ci` may also reach the pool, to try it before `AB_CI_SELF_HOSTED` flips,
  and in `ci.yml`, so a release dispatch of main (`critical-release`, `release=dev|train`) runs its plan, every Windows product
  shard, product-complete and the light jobs on the release pool, `ab-ci-release`, instead of queueing for hosted ones (Dec 15:
  a critical release's plan and shards waited over 20 minutes for hosted runners), and, with `AB_CI_RELEASE_RUNNER` `true`,
  `quality-gate` and `app-gate` on its Linux runners; Ubuntu product shards, `publish-gate`, signing, packing
  and publishing stay hosted (docs/design/ci-runners.md, "Release pool"). There `use_ab_ci` defaults to `true`, and the 4-hour
  train's dispatch sets it; unticking it runs the release all hosted, and each release arm also checks `AB_CI_SELF_HOSTED`
  directly, so the master switch still holds. Elsewhere it defaults to `false`.
  `use_ab_ci` must be declared as a **boolean** `workflow_dispatch` input; the lint
  fails a workflow that reads it otherwise, since a string `'false'` is non-empty and so true. Only people with write
  access can dispatch, and only main's workflow file runs.
  **Fork PRs are stopped by the owner's repository setting "Require approval for all external contributors", not by this
  lint.** A fork's run uses the fork's own copy of the workflow, so a fork can edit `runs-on` and remove the guard, and
  neither the lint (which reads this repository's files) nor main's guard applies to it. A person approves each fork
  run after reading its changes; that approval is the boundary. In this repository's own files the guard's
  same-repository test sends every fork run that is approved to hosted runners.
* **A reused machine must give the same answer as a fresh one.** A job starts from a clean workspace (checkout with
  `clean: true`, then `git clean -ffdx`), keeps nothing between jobs (a cache comes back only through `actions/cache`, below), writes only under
  `RUNNER_TEMP` and the workspace, runs one job per runner process, and reads no credential that lives on the machine
  (those machines also run fleet sessions: a runner uses its own account with none of theirs, and a job that needs a secret gets
  it from the workflow, as now). Tests that bind a fixed port, a named pipe or a machine-wide mutex name must take a
  per-job name: a clash there is a bug this move exposes, not one to retry.
* **An ab-ci product test step takes a share of its machine, not all of it** (#4104). Several runners share one machine's
  cores. The legacy shard helper and native Quality `product-test-retry` command share this cap:
  on a self-hosted runner only, they set
  `DOTNET_PROCESSOR_COUNT` and `dotnet test -m` to one number N, on the first attempt and the retry: at most N test
  projects run side by side, and each .NET process they start sees N processors, so xunit's default thread count
  follows. It is not a CPU quota: up to N projects of N threads each.
  N is read from the machine: its physical cores divided by its runners, rounded down, never under 3 or over 4. The
  runners are the numbered folders beside the job's own that hold `.ab-ci-ready` (the fleet's runner installer writes
  it once a runner is verified). When the cores or the runners can't be read, N is 3. The floor is 3 because at 2 the
  whole solution's test step comes too close to its 20 minute limit. Nothing has to be set on a machine;
  `AB_TEST_THREADS` (1 to 999) overrides N, and any other value fails the step. Hosted runs are unchanged, and no other
  step of the job is capped by this.
  A self-hosted Linux runner (`ab-ci-linux`, #7594) can't read physical cores or those folders, and three projects
  at full width per runner timed out real-time test backstops there. Its shard runs one project at a time, and each
  test host gets `DOTNET_PROCESSOR_COUNT` = the CPUs .NET sees (cgroup quota and affinity applied) divided by the
  `Runner.Listener` processes on the host, never under 1 or over 4. `AB_TEST_THREADS` overrides it as on Windows.

`ProductTrx.Read` in `tools/AgentBridge.Quality` is the reusable native reader/classifier
for `product-test-retry`, now called directly by `ci.yml`'s hosted ARM leg. Sharded legs
use native `product-test-shards`; legacy source/tests remain for bounded deletion separately.
The reader preserves counters, identities,
backed xUnit diagnostics and `AllowEmpty` marker; `ProductTrxTests` uses synthetic
adapter evidence only.

* **NuGet on an ab-ci leg goes through the runner's mirror, and only nuget.org's signed bytes.** The ab-ci machines
  can't reach nuget.org. Each runner's `.env` names `AGENT_BRIDGE_NUGET_SOURCE=https://packagefeedproxy.microsoft.io/nuget/v3/index.json`
  (set, with the PATH the jobs need, by the owner's `setup/fix-abci-env.ps1`, #4104). On a self-hosted leg only,
  `ci.yml`'s product writes its restore config with native `nuget-mirror-config --mode ab-ci` (Quality bootstrap,
  `NuGetMirrorTests`, `CiNuGetMirrorTests`):
  - that host alone, https, with no user info, port or query, as the only package and audit source;
  - no fallback folder;
  - every package required to carry nuget.org's repository signature (its current and two earlier certificates).

  A missing or other mirror, a mirror that is down, or a package nuget.org didn't sign fails the leg; nothing falls
  back to another source. A hosted leg restores from nuget.org as before. Product and reserved main planning jobs can run on ab-ci. `app` is readied for it: it has the same
  per-job state and mirror steps (publish and pack restore through the mirror, vpk is installed with `--tool-path` under `RUNNER_TEMP`, never `-g`, and its
  last step stops its build servers), but its `runs-on` is unchanged, since its x64 self-test needs a desktop. A self-hosted leg's NuGet cache key carries
  an `ab-ci-` part, so it never shares packages with the hosted Windows leg.

**Warm caches (proposed).** Nothing persists on an `ab-ci` runner between jobs: each job uses its own NuGet packages folder
(`NUGET_PACKAGES` under `RUNNER_TEMP`), wiped when the job ends. Speed comes from restoring `actions/cache` entries keyed on
the lock files and the SDK version, and **only a push to `main` saves a cache**: a pull request restores, never saves, so
it cannot plant an entry a later job trusts. The `app-pack`, `app` and `publish`-side jobs (what ships) restore from the package feeds
only, never from a cache. `obj/` and `bin/` are never cached (a stale build output is cross-job state). Behind a firewall
that blocks `api.nuget.org`, restore through the internal feed: `dotnet restore --source
https://packagefeedproxy.microsoft.io/nuget/v3/index.json`, with `-p:NuGetAudit=false` on a local command only (CI keeps
the audit and `nuget.config`).

**One solution build per run and system (`AB_CI_BUILD_ONCE`, off unless the repository variable is `true`).** Every product
shard compiled the same tree: 13 builds in a pull request's run, median 148 s each on Windows and 141 s on Linux (Dec 16-17,
8,274 shard jobs), 42% of a run's step time. With the switch on, one hosted shard per system (Linux 1, Windows 2; not Windows
1, the slowest leg) tars what its build wrote (771 MB in 3,598 files; about 310 MB as an artifact, kept one day, never
overwritten) beside a manifest of the commit, the system and the tar's SHA-256. A hosted x64 shard of the same pull-request
run that starts later downloads it, unpacks it only when all three agree with its own checkout, and runs `dotnet test
--no-build` from it; pull-request shards are throttled, so most start later (in Dec 16-17's runs, a median 7 of 13 at three
shards at once and 4 at seven). No artifact yet, a failed download or a refused manifest: the shard builds as before. There
is no extra job and nothing waits. This is not the cache the paragraph above forbids: nothing outlives the run or crosses to
another, and maker and taker are shards of one run with the same code, the same read-only token and no secrets. So a
taker's tests, and what `pr-result-reuse --ci-prove` records for them, ran on another shard's build of the same commit, not on
one compiled in that shard. Each of the six steps tolerates its own failure (a warning; the shard builds), and an unpack
cut short by its timeout or a cancel is removed, file by file from the tar's own list, before the build; what they cost in
time and disk still counts against the job. `CiPlan` fails if another `ci.yml` job could download the artifact: a
`download-artifact` step with no name, or a name or pattern (`*`, `?`, sets; expressions by the strings they quote) that
could match either system's (a negated or escaped selector counts as a match), or a `gh run download`, a run naming an artifact's zip
or `archive_download_url`, a reusable workflow, or a local action outside the two it has checked for artifact access. The
product job's token reads only contents and actions, and a taker runs `dotnet restore` in place of the build, so packages
a maker's build put in its own NuGet folder, which the tar does not carry, are there for `--no-build` tests and `publish`. Main
pushes, dispatches, the daily ring, self-hosted and Arm64 legs never look for one.

#### Cache-key preparation; T2 wiring pending

For [caching slices 1-2](https://github.com/danswett/agent-bridge/issues/6330),
the native Quality helper (not another PowerShell script) computes keys offline:
`ci-cache-keys --repo DIR --project src/AgentBridge.Transport/AgentBridge.Transport.csproj --sdk-version 10.0.404`.
It emits `nugetKey` and `buildKey` JSON, never restores/saves anything or skips work.
NuGet hashes every `packages.lock.json`, `Directory.Packages.props`,
`Directory.Build.props`, `global.json` and whole `*.csproj` (conservatively including
all PackageReference content). Build keys add the selected project's source tree,
transitive ProjectReference trees, literal/glob linked file items, shared props/targets,
manifest/icon/signing/ruleset/HintPath inputs and SDK version. NuGet also includes
shared props/targets, editor configuration, nuget.config and the dotnet-tools manifest.
Paths are repo-relative, ordinally sorted;
Every input is hashed byte-exact, including source newlines embedded in raw strings,
and timestamps are not read. NuGet config filenames are matched case-insensitively;
semicolon-separated item paths trim whitespace and ignore empty entries.
Literal paths, restore filenames and inherited build filenames use platform casing;
MSBuild item/property names are case-insensitive on every platform.
`.git`, `bin`, `obj`, `node_modules` and `TestResults` are excluded directories.
Missing literal file inputs, external paths, any link in the non-excluded repository,
dynamic inspected item/reference paths and explicit imports fail with exit 2 and no
keys. Only the file item/property types listed in the helper are inspected; this is
not an evaluated MSBuild dependency manifest.

T2 wires into `ci.yml` only after
[the main-path slice](https://github.com/danswett/agent-bridge/issues/6325) and
[Linux routing](https://github.com/danswett/agent-bridge/issues/6147) merge.
The exact hosted **non-shipping** job snippet below follows checkout, SDK setup,
per-job NuGet isolation and the existing Release Quality-tool build.
Keep existing restore/build/test steps between restore and save; never condition
required checks or tests on a hit. No restore-prefix fallback or PR cache writes:

```yaml
- name: Content cache keys
  id: cache-keys
  shell: pwsh
  run: |
    $sdk = dotnet --version
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    $json = dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll ci-cache-keys --repo . --project src/AgentBridge.Transport/AgentBridge.Transport.csproj --sdk-version $sdk
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    $keys = $json | ConvertFrom-Json
    "sdk=$sdk", "nuget=$($keys.nugetKey)", "build=$($keys.buildKey)" | Add-Content $env:GITHUB_OUTPUT
- uses: actions/cache/restore@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
  id: nuget-content
  if: github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository
  with:
    path: ${{ runner.temp }}/nuget-packages
    key: trusted-main-hosted-${{ github.job }}-${{ runner.os }}-${{ runner.arch }}-${{ steps.cache-keys.outputs.sdk }}-${{ steps.cache-keys.outputs.nuget }}
# Existing restore, build and all selected tests remain here, unconditionally.
- uses: actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
  if: github.event_name == 'push' && github.ref == 'refs/heads/main' && success() && steps.nuget-content.outputs.cache-hit != 'true'
  with:
    path: ${{ runner.temp }}/nuget-packages
    key: trusted-main-hosted-${{ github.job }}-${{ runner.os }}-${{ runner.arch }}-${{ steps.cache-keys.outputs.sdk }}-${{ steps.cache-keys.outputs.nuget }}
```

Self-hosted equivalents use SRE-provisioned **pool-local** folders, partitioned by
repository, pool, OS, architecture, SDK and `trusted-main/<key>`; only successful
main builds may atomically publish entries. Restore into job-local RUNNER_TEMP,
never use a shared writable NuGet/obj/bin working directory, and never share across
forks or read PR-written entries on main/publish. Node/pool loss is a cold miss,
not loss of required state. Shipping jobs still restore from signed feeds only.
Build-output keys are preparation only: `CachePolicy` still forbids obj/bin caching.
T2 must separately review any policy change, complete evaluated MSBuild inputs
(including custom item/property types), configuration/RID namespace, per-job/matrix
partition and relocatable outputs before using `buildKey`; a key never proves a test ran.

Measure restore-step `completed_at - started_at` separately for cold/hit, hosted/pool
and SDK, retaining head, run attempt and hit evidence. A CI-owning builder makes
one paginated batched Actions read per measurement through `Invoke-FleetGhRead`;
no polling, per-job read loops or timing reads by other workers. Report sample
counts and median/p90, not an unmeasured speedup. This prep slice claims no savings.

**Shards (proposed).** *The app self-test first:* it is one process running 46 `Check...` sections in a row (7.5 min), and is the
critical path. Add `--self-test-sections <names>`, default all, so a shard runs the shared setup and only its sections; a
matrix of three covers a fixed partition by section (balanced by their timings in `result.json`), each writing its own
result file, and a final step merges them, failing if a section ran twice or not at all. A section that depends on state an
earlier one left must be fixed or kept with that one: a "each section alone" job proves it before sharding turns on.
*Product tests* shard by test project into three groups of about equal time (`dotnet test` per project, the build done once
per runner). Every shard is still a full assertion run: none is skipped or loosened to save time.
**A shard keeps the names other things read:** the required checks `app (win-x64)` and `app (win-arm64)` (the selector, `main_green`
and the release train select on them) and `product`'s matrix names stay as they are; shard jobs run under other names and the
`app` job, or an aggregate that keeps its name, waits for them.

**Path filters (proposed extension).** The catalog's selector already skips what a change cannot affect (`no_test_paths`, `triggers`): a
docs-only PR runs nothing .NET (0.9 min). Extend it so a PWA-only change runs `pwa-ui` and `pwa-e2e` only (about 6 min
against 12), and a relay-only one the relay and its image.

**Expected minutes** (*estimates*, from the one read; the warm-cache gain is not yet measured).

| Lever | Pull request | Main (build and test gate) |
|---|---|---|
| Today | 8 to 14 | about 14 (p90 22), then 12 to 20 more for installer and publish |
| Per-SHA main concurrency | none | none; no merge cancelled |
| Pack, installer, sign, attest non-required; `publish` the train's | none | the gate no longer waits for 3 + 9 + 3 min |
| Warm caches on `ab-ci` | -1.5 to -2 (build 130 s to about 50 s; no queue) | the same |
| Test shards (app self-test x3, product x3) | app 12 to about 5, product windows 6.4 to about 4.5 | the same |
| Path filters | docs-only about 1; PWA-only about 6 | the same |
| **All together** | **about 5 to 6** | **about 5 to 6**; the release train adds about 15 after the merge |

**Cost (estimate).** Hosted minutes on a public repository are free, so what is spent is machines: the `ab-ci` pool on SRE-owned
machines (SRE R4 prices extra VMs; the owner has approved adding more). Sharding spends more job-minutes to save wall time (about
6 more per run for each extra setup and build); moving pack, installer and publish out of the gate takes about 40 to 50
job-minutes off every main run. Net (estimate), main falls from 101 to about 55 job-minutes on average; a pull request stays near 35.

**Order of work (proposed).** (1) The per-SHA concurrency line, and the test that pins `ci.yml`'s concurrency (`CiPlanTests`) with it:
no risk, stops the cancelling. (2) The routing guard and its lint, with `ab-ci` off (`AB_CI_SELF_HOSTED` unset). (3) The
runners registered, then `AB_CI_SELF_HOSTED=true`, **only after these have landed** (they are what makes a reused machine
safe): per-job `NUGET_PACKAGES`, `DOTNET_CLI_HOME` and MSBuild state under `RUNNER_TEMP`; tools installed to a per-job path
(`dotnet tool install --tool-path` under `RUNNER_TEMP`, not `dotnet tool install -g vpk`, which persists on the machine); a clean
workspace each job; and the stronger routing lint of #3824. (4) The app self-test sections option, the each-section-alone job, then
the shards. (5) Product shards, the PWA filters. (6) Pack, installer, `sign` and `attest` become non-required jobs in `ci.yml`; `publish` moves to the train, and the train installing
and self-testing their bytes before it publishes is a separate proposed change (#3769, merged, is the selector only). Quality alone
pushes `ci.yml` and the merge rule: this document is the design, step (1) is written as a patch (`docs/design/proposals/ci-per-sha-main-concurrency.diff` on
branch `sg-ci-gate-diff`: `ci.yml`, the plan's pinned concurrency expression in `tools/AgentBridge.Quality/CiPlan.cs`,
`CiPlanTests` and the text that named the old group; `git apply` it, the Quality tests pass with it), and step (2)'s `runs-on` is
the CI builder's: it must have the whole shape above, which `RunnerRouting` checks; that passing gates step (3).

**App split A2 (preparation only, [CI epic](https://github.com/danswett/agent-bridge/issues/4104)).**
`build/app-ci-self-test.ps1 -Publish <folder> -Result <json> [-Arm64Retry]` runs one
existing published-app check with the same 720-second timeout and exit status; the retry
switch only records the existing warning. CI still owns retry conditions and waiver reporting.
`dotnet run --project tools/AgentBridge.Quality -c Release -- app-ci-sbom`
with `--publish <folder> --version <version> --runtime <rid> --out <folder>` scans the
existing bytes and enriches the same versioned CycloneDX file with verified licences.
FAST's job graph, packing, uploads and failure policy stay unchanged. Build-only FAST
activation is A3; FULL/release/Pages migration and merge-rule wiring remain A3/B.
No CI-minutes saving is claimed by this extraction. Native `AppCiSbomTests` uses scanner
stand-ins; `CiAppJobTests` retains the fake-app self-test fixtures. Neither runs a real
app or scanner. The self-test/desktop/crash-diagnostics port remains a separate cut.

**A3a: additive FULL graph, not complete.** `app-full.yml` is a callable-only,
currently uncalled x64 build/pack, strict self-test and SBOM definition using the
A2 helpers. It revalidates the successful main-push FAST run's exact SHA and
version counter before checkout; its artifacts have separate `full-` names.
It snapshots the published bytes before running the app. Its caller must grant
`actions: read`, `contents: read` and `id-token: write`, because a reusable workflow
cannot elevate its caller's permissions, even for an opt-in job.
Only the separate signing job requests OIDC; the app job grants no signing or release writes.
The preparatory jobs are cataloged alongside the existing FAST app entries;
FAST, `full-gate`, release and Pages contracts are unchanged. Publication and
attestation (A3c), and activation/FAST removal/gate migration (B) remain pending;
the existing three-stage self-test/join activation is not implemented by A3a.
`pwsh build/test-app-full.ps1` exercises only its guard with fake metadata.
**A3b: additive x64 installer/signing preparation.** The same uncalled workflow
now binds installer hashes/notices to the verified SHA, FAST version and producing
FULL run before installation. Channel, architecture, installed distribution and
strict startup checks are preserved; the shared sanitizer rebuilds only failure/exit
status, failed-check count and result-presence evidence for hosted diagnostic uploads.
Only the separate opt-in `APP_SIGNING` job enters the signing environment and gets
OIDC authority; it repacks the same-run published folder without building/running
the app, requires timestamped publisher signatures and uploads a separate artifact.
It cannot publish a release or attest one. Arm64/both-architecture integration
remains pending before activation; existing FAST checks and waivers are untouched.
`pwsh build/test-app-full-release.ps1` checks these boundaries without executing
an installer or signer; `build/test-app-installer-input.ps1` tests altered identities
and bytes offline. This preparation is not a completed release gate.

### The merge rule's control runner (`AB_CI_CONTROL_RUNNER`)

The judge (`merge-rule.yml`, job `evaluate`) holds the merge-rule App's key, so it ran only on a fresh hosted
machine. On Dec 17, 2026 that put every verdict behind the hosted queue: with 43 hosted jobs running and about 280
queued, the judge waited 9 to 31 minutes for a runner to do about 4 minutes of work, so the merge rule gave one verdict
every 20 to 35 minutes. With the repository variable `AB_CI_CONTROL_RUNNER` set to `true`, the judge takes
`[self-hosted, linux, x64, ab-ci-control]` instead; unset, or any other value, is `ubuntu-latest` as before.

The rule (Engineering, Dec 17): no write-capable token goes to a machine that pull-request code could have run on,
and "by convention" doesn't count. Labels don't keep a pull request away: a same-repository pull request runs its own
copy of a workflow and can name any label. So the control runner refuses for itself. Its start hook,
`quality/control-runner/job-started.sh`, takes a job only when `GITHUB_WORKFLOW_REF` is main's copy of
`merge-rule.yml` and the event is one that workflow declares (`MergeRuleControlRunnerTests` keeps the hook's list and
the workflow's `on:` equal, and runs the hook against each case). A pull request's job arrives with its own workflow
ref (`refs/pull/N/merge` or its branch) and is refused before any step runs; `pull_request_target`, `status`,
`check_suite`, `workflow_run` and `schedule` always run main's file. The runner is registered fresh, used by nothing
else, carries no other label, and is emptied after every job. The hook empties only the job's own tree: the path must
have no `..`, and once resolved must lie inside the folder a root-owned `work-root` file beside the hook names; a job
with no work tree is refused. `RunnerRouting` pins the job whole (the route, the `merge-rule` environment, one checkout
of main with no credentials kept, no expression in a script, no container or service, only the four actions it uses
today, no script that fetches a pull request) and fails any other job in any workflow that names `ab-ci-control`.

The proof comes before the switch. A draft pull request, never merged, points jobs at the label (its own workflow,
`env:` set to the values the hook wants, a container, a service, a local action) and each must be refused with the
hook's log line before `AB_CI_CONTROL_RUNNER` is set. If any job ever gets past the hook, the runner is contaminated:
delete the variable, then re-register and wipe it before it is used again.

The installed hook is a copy. A new trigger in `merge-rule.yml`, or any change to the hook, needs the hook reinstalled
on the runner BEFORE the workflow change merges, or the runner refuses the new event. The runner batch records the
installed hook's sha256, so it can be compared with main's file.

On that runner the job keeps NuGet's and .NET's folders under the job's temp folder, asks for the SDK the self-hosted
runners carry, and restores through the runner's mirror, as `ci.yml`'s self-hosted jobs do; it checks that `git`,
`gh` and `tar` are there before it starts.

The way back is the variable: delete it (or set anything but `true`) and the next run is hosted. If the control runner
is offline with a judge already queued for it, that job holds the writer's lock, so: (1) delete the variable; (2) cancel
the queued run (it is a merge-rule run, not pull-request CI; the sweep's holder rule also force-cancels a judge queued
for a runner). Only if GitHub refuses the cancel (Dec 17, run 50095311168, "waiting" on its environment for seven
hours): (3) rename BOTH groups in `merge-rule.yml` in one `fixes-main` pull request, the job-level writer group
(`merge-rule-writer-v2`, #8341) and the workflow-level admission prefix (`merge-rule-admit-v2-`, #8345). Renaming only
the first leaves every new run waiting at admission with no job. The owner or the CI owner admin-merges that pull
request, as #8341 and #8345 were, because the merge rule cannot judge its own fix. A manual dispatch has its own
admission key and gives one sweep in the meantime.

### Independent review depth

The [owner-approved #929 rule](https://github.com/danswett/agent-bridge/issues/929#issuecomment-6668478876)
sets review depth by risk, effective 2026-11-05 12:27 PT:

| What the PR touches | Required review |
|---|---|
| A `sensitive_paths` match in [`merge-rule.yml`](merge-rule.yml), a security title or label, or production auth, delivery or lifecycle code | **ENTIRE:** every resulting file, read to EOF |
| Other production code, at first review | **FULL:** the diff plus every changed file in full |
| A re-push after a CLEAN review | **Delta:** the diff since the last CLEAN head, plus a whole read of only the files touched since |
| A test-only or docs-only re-push | Delta only |

A rebase of unpublished work may retain evidence when `git range-diff` shows its
commits unchanged; published heads never rebase or force-push. Cite that proof. Otherwise,
a carried delta needs a proved previously reviewed ancestor and an explicit
review of the delta at the new head.

Reduced depth alone carries neither CI nor a commit status. Copilot and Codex
are optional everywhere; never request, wait for or depend on them.
Every head needs the required CI/checks, finding dispositions, resolved threads and
its own posted independent receipts. Retained evidence belongs in those receipts.
A reader may post an exact-head receipt while that head's CI is still pending (Chief
override, 2026-12-15 20:49 PT); only the "after CI is green" ordering is gone. The
receipt names that exact head, and a new push voids it; retained evidence can only
support a new receipt naming the new head. Merge still needs every required check
green plus merge-rule; a receipt never substitutes for CI.
Quality classifies sensitivity with the evaluator: one ordinary family, two sensitive
families; both read security-subject docs in full and verdicts name the exact head.

Owner, Nov 15, 2026, 08:05–08:55 PT: guarded CI carry-over applies to ALL PRs.
The new head must be a plain no-ff main-merge child of the previously read head and
main, with identical PR-file blobs, no overlapping main change and no resolved conflict.
Intervening changes to CI workflows, quality/merge-rule config, shared build props,
`global.json` or shared test infrastructure used by the PR prohibit carry-over.
Quality records old/new heads, parents, blob proof and the actual dependency/path
comparison. Unknown or failed proof means no carry-over and normal required CI.
This reuses approved hosted CI evidence only; it fabricates no head status and
changes no evaluator, ruleset or required checks. Review carry-over is separate.

ALL PRs may be at most three commits behind main only with no file or same-project
overlap, a fail-closed comparison and the existing exclusions: never gate, wheel,
scroll, input or reply-delivery PRs, or a missing-main window with `fixes-main`.
There is NO Nov 20 expiry on freshness. Unknown comparison fails closed.

**Superseded for freshness (owner, Dec 17, 2026, 09:40 PT):** the three-commit bound above was a process rule that no code
enforced, and main now moves about every four minutes against a 37-minute CI run, so nearly every pull request is more than
three commits behind when it is judged. Freshness is instead a TIME bound on the base the pull request's CI tested, enforced
by the evaluator, with no exemptions (`fixes-main` included). The carry-over rules above are unchanged.

#### Freshness of the tested base (`FRESHNESS_RULE`)

On Dec 17 #6141 and #6602 merged with CI that last ran on Dec 10, about seven days earlier, and broke main (reverted by #8291).
A green run says nothing about a main it never saw.

- **The rule.** A pull request into main is refused while the base its CI tested is older than `FRESHNESS_MAX_AGE_HOURS` hours
  (unset or not a finite positive number: 24). The tested base's time is the creation time of the head's CI `pull_request` run
  (a re-run keeps it, as it keeps its merge commit). If that time can't be read (no such run, or an unreadable answer) the pull
  request is refused too. Pull requests into other branches (stack layers) aren't judged by it.
- **The switch.** Repository variable `FRESHNESS_RULE`: unset or `off` does nothing; `shadow` logs one `freshness (shadow): ...`
  line per judgement in merge-rule and arm-check and changes no answer; `on` enforces, in both. To turn it off, set it to `off`
  (or delete it); the next sweep judges every head again.
- **merge-rule** adds the reason `stale: tested base <n.n> h old (max <N> h)` (or `stale: tested base age unreadable`). The age is
  worded up to the hour, and past 72 h down to the day, because merge-rule posts a status again whenever its words change. A head
  that passed while fresh turns stale at the next sweep after it crosses the bound, not at the minute it does.
- **arm-check** refuses on its own reading, so it never arms (or merges) a head that has aged past the bound since merge-rule last
  judged it. When staleness is the ONLY refusal (nothing else refused, or merge-rule's failure says the stale reason and nothing
  more) it prints one line in place of its usual ones:
  `arm: no reason=stale head=<40 hex> base=<40 hex|unknown> age-hours=<n.n> run=<id>`. `base` is the newest commit of main at or
  before the run's creation, when it is among main's last 100. Beside any other refusal, and when the age is unreadable, the
  ordinary `arm: no reason=...` lines are printed, with `freshness stale: ...` among them.
- **The refresh** (merge-step, so only with `MERGE_STEP` on). A ready pull request into main that arm-check refuses only as stale
  (its stale line, above) is closed and reopened so CI runs on a new merge with current main, with one comment saying why, when
  `FRESHNESS_REFRESH` is `on`; otherwise merge-step logs `#<n> would refresh at <head>: ...`. It never refreshes a draft, one from
  another repository, one another open pull request is based on, one that conflicts with main (`DIRTY`: GitHub runs no CI on it, so
  a refresh would only repeat), one whose CI is queued or running, one it refreshed at the same head less than
  `FRESHNESS_MAX_AGE_HOURS` ago (its comment's head marker: a reopen that starts no CI run is not closed again each run), or one
  whose suites it can't all read; anything it can't read is no refresh, logged `#<n> not refreshed at <head>: <why>`. At most `FRESHNESS_REFRESH_MAX`
  (default 2; a value that isn't a count refreshes none) a run, oldest first. Just before the close it reads the pull request again and
  judges it again: arm-check must still refuse it only as stale at the same head, and the guards and the stack-base read must
  still pass, so a push, CI run, hold or failed receipt since the snapshot is not closed; GitHub's close takes no expected head, so a push
  in the moment between that read and the close is the residual. It reopens it at once and then posts its comment; a run whose
  reopen fails (an `::error::` and a summary line) closes nothing more. A close that reports failure may still have been applied,
  so the reopen is sent then too and the run fails. The step execs merge-step, so a cancelled run's signal
  reaches it: it then judges no further pull request and starts no close, and reopens one it has closed. A runner lost between
  the close and the reopen is the residual.
  Turn it on after `FRESHNESS_RULE=on` and `MERGE_STEP=on`; to stop, set it to `off`.
  By hand, as before: close and reopen it (never one another open pull request is based on), then re-arm with
  `gh pr merge --auto --squash --match-head-commit <head>`. A re-run does not help: it tests the old merge commit again.
Neither freshness nor CI/review carry-over releases a held phase or admits a PR.
Changes to `merge-rule.yml` are themselves ENTIRE-review changes. The existing
merge rule and its other gates remain in force; this table does not change the
App, ruleset or allowed receipt posters.

### Review failover when a quota stalls

Owner standing policy, 2026-11-08 20:33 PT: a quota never stalls a review, and rigor stays the
same. The agent reviewers and their receipts are the review gate. Copilot's review bot is tied to
the owner's plan and may augment a review, but nothing waits on it (the receipts-only waiver
above). Automatic Codex reviews are off (owner, 2026-11-08 20:41 PT): nothing waits for, counts
on or is blocked by a Codex comment, and `@codex review` is used only on demand, when it is
useful. Open threads left only by a bot are resolved, with a link to the ruling, once the pull
request is otherwise reviewed.

- **What fails over is the reviewer's model quota.** Review sessions run under the
  `dswett_microsoft` (EMU) Copilot entitlement. GitHub refuses that account any write on this
  repository, so receipts post only through `independent_review.posters` (`danswett`, the
  receipts App and the reviewer App below), and the EMU account is not on that list.
- **A quota stall** is any of: a reviewer session returning a quota, rate-limit, billing, 429 or
  401 error; no receipt on a ready head 20 minutes after it was asked for. An optional Copilot
  review that hasn't completed within 20 minutes is dropped from the wait, never waited for.
- **Order of fallback.** First the cheap agent reviewer (`claude-sonnet-5.5`, EMU). On a stall,
  a reviewer of a second family (`gpt-6-luna` or `gemini-3.8-flash`) for the same head. On a
  stall there too, the same two on the `danswett` Copilot entitlement. A reviewer never waits for
  a quota to reset.
- **Rigor does not move.** A sensitive change still needs `independent-review` and
  `independent-review-2` from two different model families, the depth table above applies, and a
  security-subject document is read in full by both reviewers, whichever entitlement ran them.
  Each receipt's description names its model, so a failover is visible afterwards.
- **Codex outage: the owner waiver (owner decision, #2454, Nov 22 15:25).** While Codex is down, a second receipt
  (`independent-review-2`) whose description is **exactly** `owner-waiver (Nov 22 15:25)` (the whole description, case-sensitive; one
  that merely contains it does not count) stands in for the second model family on a sensitive change, next to a successful
  first receipt (`independent-review`) on the exact head that names a model family (a clean Sonnet FULL review). It never stands
  in for the first receipt, only an allowed poster's counts, and the merge-rule status says `One model family's review and the
  owner waiver (owner-waiver (Nov 22 15:25))` when it was used. **Off switch:** the repository variable `CODEX_WAIVER` must be
  exactly `on`; unset is off and the rule is as before (`codex_waiver` in `quality/merge-rule.yml`; `merge-rule.yml` passes the
  variable, as it does `ARM64_WAIVER`). **Revert when Codex returns:** delete the `codex_waiver` block, or unset the variable.
  The existing independence rule is unchanged: reviewer independence comes from Quality's separate reader sessions, which each
  receipt names, not from a comparison of the poster with the PR's author (every receipt and PR here is posted through `danswett`).
- **The EMU token** (`COPILOT_GITHUB_TOKEN`, a fine-grained PAT) lasts 8 days. When it expires,
  EMU reviews return 401 and the fallback above moves to the `danswett` entitlement until the
  owner renews it. Never `/login` per session: EMU sign-ins revoke each other.

### Who posts receipts

Receipts count only from `independent_review.posters` in `quality/merge-rule.yml`: `danswett`
and the receipts GitHub App `agent-bridge-receipts`, written as GraphQL names it, without REST's
`[bot]`. The App holds Commit statuses (write), Pull requests (read) and Metadata (read), and
nothing else; its key stays on the authorized receipt host. It has its own rate pool, so danswett's quota running out
doesn't stop receipts. danswett stays a poster as the fallback for when the App's machine is down,
and since 2026-11-21 (owner decision, option A) it is also the identity reviewer readers post as:
each reader posts its own receipt comment (naming its model family) and sets its own
`independent-review` or `independent-review-2` status on the exact head, through the approved
per-command route. Quality spot-checks them and alone gates, arms and merges.
Since 2026-12-19 (pipeline update, owner option B) the reviewer GitHub App `slipgates-reviewers`
is a poster too: reviewer readers post their receipt comments and statuses through it once it holds
Commit statuses (write), and danswett stays the fallback.
To roll back, revoke the App's key or suspend it in GitHub settings; nothing else depends on it.

The native publisher is `dotnet run --project tools/AgentBridge.Quality --
post-receipt --pr <N> --head <40-lowercase-hex> --comment-url <PR-comment-URL>
--receipt independent-review=<model>,independent-review-2=<model> --tier FULL|DELTA --clean
[--from <old-head>] --key-path <pinned-file>`.
Since #10089, readers never type receipt text: the command writes exactly `<model>: CLEAN FULL <head>`,
or `<model>: CLEAN DELTA <old-head>..<head>` for a DELTA (which needs `--from`; FULL refuses it).
There is no free-text `--summary`. Each model must fit its context's arm-check allowlist
(`independent-review` gpt-, `independent-review-2` claude-sonnet- or claude-opus-), and every
description is checked against arm-check's own parser before any key or network use; anything
it would not count as clean is refused. A read with findings is not a receipt: without `--clean`
the command refuses, and findings go in the PR thread.
`AGENT_BRIDGE_RECEIPTS_KEY_PATH` can supply the pin; `--dry-run` signs offline without
network access. It records approved evidence, not review or merge authorization.
Effects are never retried automatically; a transport failure is unconfirmed.
Failed token revocation fails the command even when posting succeeded.

After a stack rebase (GitHub's "Rebase stack" or an auto-retarget), `post-receipt --pr <N>
--head <new-head> --carry-from <old-head> --old-base <old-parent-head> --new-base <new-base>
[--git-dir <clone>]` carries a layer's receipts when its own diff is unchanged as `git patch-id
--verbatim` sees it (which ignores hunk line numbers and blob ids, so this is not a byte-level
comparison): the patch-id of old-base..old-head must equal new-base..new-head, both bases
must be ancestors of their heads, and the PR's base must be the new base now. The old base
must be what the old head was read against: a parent layer's head whose newest poster receipt
is success in both contexts, or the fork point of the old head and the new base. Posters come
from the clone's fetched `origin/main` merge rule, never the working tree; each git call is
pinned (submodules, prefixes, relative paths) and killed after 60 seconds. It then
re-posts the newest poster receipt in each context from the old head on the new head,
with the same comment link and " (carried from <old8>)" appended. It refuses, and posts
nothing, when any carried receipt is not success, links another PR, or the new head
already has a poster's receipt. Any change to the layer's own diff needs fresh reads.
Merge-rule and arm-check stay exact-head: they read the carried statuses like any other.
The PowerShell publisher and its script tests are retired. CI's `post-receipt`
suite runs `ReceiptCommandTests` and `ReceiptWorkflowTests` with fake HTTP and a
throwaway key; it never publishes receipts or reads an authorized host's key.

### The silent-revert guard (#4465)

PR #3968's merge of main silently reverted #4126, its code and its four tests together, and CI stayed green because the tests went with the code. `agent-bridge-quality silent-revert --base REF
[--head REF] [--pr N]` asks, for every line a change deletes against its base, which MERGED pull request last changed it: `git blame` at the base, the pull request from the trailing `(#N)` of the squash
subject, the change's own number left out. It names the deleted test methods (a public or internal method, static or not, on the line right after a deleted `[Fact]` or `[Theory]` line, in a test file, and not still declared as a method of that name in a test file of the head (a mention in a doc or a comment does not count, except a declaration-shaped line in a `.md` file under `tests/`; a same-named method in another test class does count); a `[Theory]` with `[InlineData]` lines between its attribute and its method is not named, and a moved or re-indented test is not named; **a method whose `[Fact]` or `[Theory]` line the diff keeps (renamed in place, or replaced under its kept attribute) is NOT named either: this guard does not meet that part of #4465; follow-up: find the attribute in the old file at the merge base**) and prints a job summary and a
`::warning` annotation per pull request: "this PR removes lines from #4126". **It only warns, and exits 0 once its arguments parse (an unknown option or a missing value exits 2)** (anything it cannot do, a binary or quoted-path change it cannot read, a failing git call or an unwritable `--summary`, is a note saying what was not checked, never "no lines removed"): the point is that a reader looks. The builder's own rule stays (after a merge of main, run
`git diff main...HEAD --stat` and confirm it removes nothing that is not yours); this is the automatic backstop. It is **bounded** (#4490): the step fetches only the base's last 1000 commits, a line older than that
is reported as not checked (never blamed on the shallow boundary), and a 90 s time box (read before each blame call of at most 500 lines; a git call itself has no timeout; the deleted tests are then named with one more git call, skipped with a note if the box is spent) and a 20,000-line budget stop it and say what it left (the clock is read only between blame calls and before the grep, so the only hard bound is the 5-minute step timeout, and a killed step prints no note). A local `blame.showRoot`, `diff.noprefix`, `diff.external` or `GIT_EXTERNAL_DIFF` cannot change what it reads (it passes `--no-root --no-ext-diff --no-textconv --inter-hunk-context=0` and fixed prefixes; `GIT_DIFF_OPTS` is not neutralised). On a pull request it runs as a step of `ci.yml`'s plan job (so on a draft too); through the catalog's command (`run.ps1`, Linux, ring 1) it compares only `HEAD^1` to `HEAD`, without `--pr`.

### Repository guards

`agent-bridge-quality repo-guards [--guard NAME ...] [--root DIR]` runs native checks that read only the working tree, as a gating step of `ci.yml`'s plan job, so a red guard fails in seconds instead of 15-25 minutes into a product shard. Each violation is a `::error` annotation, each clean guard prints one OK line, and any failure exits 1 (with none registered it says so and exits 0). To add a guard (or port a repo-guard xUnit test), write `tools/AgentBridge.Quality/RepoGuards/<Name>.cs` with a static method taking the repository root and returning its `RepoGuardViolation`s, mark that method `[RepoGuard("name")]` (the command discovers it), and keep the old xUnit class, under its name, as a thin backstop that calls the method and asserts no violations, with its fixture cases against the same API.
### Offline slice-form lint

`agent-bridge-quality slice-form-check --body FILE --size-lines N` checks the nine
required slice fields and returns an ordered JSON `missingFields` list. Exit 0 means
complete, 1 means missing/invalid fields, and 2 means invalid arguments/unreadable input.
N is a **caller-supplied normalized estimate**, bounded to 1..400; the body's size field
must be nonblank, but its free text is deliberately not cross-checked or normalized.
This is non-authoritative local lint, not placement, a grant, label authority or verified
future PR size. It has no GitHub, live-store or PowerShell dependency and does not replace
the existing Fleet dispatcher/feedback caller. Part of [the native form cut](https://github.com/danswett/agent-bridge/issues/5000).

### Native stack tops (`MERGE_RULE_STACK_TOPS`)

A native GitHub stack lands by its top only (owner, Dec 17, 2026: "by top only, no prefixes"), so with the repository variable
`MERGE_RULE_STACK_TOPS` set to `on` (case and spaces don't matter; unset or anything else is off, and nothing here applies)
`merge-rule` also judges the TOP of an open native stack whose base is `main`, and posts on the top's head alone:

- **What is read.** `GET repos/{owner}/{repo}/stacks?pull_request=N`: the open members, lowest first, each with the head
  commit and branch the listing gives. The chain is whole when every member under the lowest open one has merged, none above
  it is closed, and each layer is into the head branch of the one under it (the lowest into `main`); otherwise
  `Stack: chain does not link`. A stack on another base, or a pull request off a branch that is in no stack, is not judged.
- **The verdict.** The top is judged as a pull request into `main` is. If it doesn't fail, every layer under it is judged the
  same way, lowest first, at the exact head the stack listed: receipts, checks, draft, labels, main. A layer's size is its
  own change, measured from the head commit the stack listed for the layer under it (the lowest from `main`): the size limit
  is per layer, so a deep stack can exceed a single pull request's limit in total, as the stack-aware size rule (#8327) intends. The first layer that doesn't pass is the
  top's verdict (`Stack layer #N: ...`). Then the stack is read again: a head that moved, a layer added, removed or put on
  top, or a read that failed is a failure (`Stack: ...`). Success is never posted on a stack that can't be read whole.
- **Layers get no status of their own.** A layer under the top is never judged by itself; an event about one (its review, its
  checks) judges the top. The lowest layer is into `main` and keeps its own verdict, as today.
- **Fail closed.** A head the status poster judged before, whose stack can no longer be read or no longer has it on top, gets
  a failure in place of what it had. At most 40 open layers are judged; a deeper stack fails with that reason.
- **Cost.** One stacks read before and one after, and for each layer one light and one full read plus a compare, per
  judgement of a top; a layer read at a head is not read again in the same run. A scoped run about a pull request into `main`
  makes one stacks read, to learn whether it is a stack's lowest layer.
- **The sweep.** It reads `stacks?per_page=100&page=K`, closed stacks included (50 listed, 19 open on Dec 18; only open ones on `main` count), to the first EMPTY page (a short page may be the server's cap), at most 10; a page that repeats the one
  before means the listing can't be trusted, a stack fault) and judges every top. It also lists every open pull
  request not into `main` (one light query per hundred) and judges each one the status poster left a success on: a former
  top, or any of them when the stacks can't be read, fails in place of that success (`Stack: #N is now the top...`,
  `Stack: couldn't read the native stacks...`). Whatever goes wrong with the stacks, of any kind, is the stacks' alone: a
  warning in the log and the summary, never a problem of the run, so pull requests into `main` are judged, may pass and the
  sweep records its checkpoint exactly as with the rule off; a top's own `error` (a layer that can't be read) is posted on
  the top and counts for nothing else. A top, or a former top with a standing success, that can't be read gets `error` at
  the head the listing gave for it, said once. If the list of pull requests off `main` can't be read, the tops are still judged, but a former top's
  success stands until a sweep that can list them; `--check-stack` (below) refuses it meanwhile. In a sweep no pull request
  costs a stacks read of its own. Measured on the shape of Dec 18 (22 stacks, 144 members, the deepest 27), swept as the
  workflow sweeps: 552 GraphQL queries and 336 REST reads (a test pins the range); the job has 10 minutes, reads 4 heads at once.
- **The verdict names the chain.** A top's success reads `Stack <16 hex>: ...`: the fingerprint of the ordered layer heads it
  judged. **Before merging a top**, run `merge-rule --pr <top> --check-stack` and merge only on `stack-check: yes` (exit 0):
  it judges the whole stack again at that moment, every layer's reviews, checks, labels and head, and says yes only if that
  passes and the standing success names exactly this chain; any failed read is a no. The merge call pins the top's head
  alone, and the standing status reflects the last judgement, not the present: a layer pushed, held or failing since then is
  caught by this check, not by the status. What remains is the moment between the check and the merge call.
  **Nothing runs this check automatically yet**: arm-check, Auto arm and the merge step refuse a pull request that isn't into
  `main`, so merging a top is a manual step, and `--check-stack` is its gate. A top's success can be out of date in exactly
  these windows: from a layer's push, label or review change until the next judgement of the top (a listed workflow
  completing on that layer's head, a check suite or status there, or the sweep); for a former top, until the next sweep that
  can list the pull requests off `main`; and never past a `--check-stack`, which judges afresh.
- **How soon a layer's push reaches the top.** Not at the push. `pull_request_target` runs only for pull requests into
  `main`; the top is judged again when a workflow on the layer's new head COMPLETES (`workflow_run: completed` for the listed
  workflows, of which Dependencies and Workflow lint finish within a minute or two; CI later), on a `check_suite: completed`
  from another app, on a status on that head, or at the next sweep (every 30 minutes). Each of those also waits for a
  runner. Until then the top keeps its earlier verdict, which is why the check above comes before every merge.
- **A sweep that never drains.** While stack tops are judged a sweep makes at most 3 passes. One still not drained then (a
  re-read that keeps failing, with no problem to stop on) ends incomplete: a warning in the log and the summary, no
  checkpoint, a non-zero exit, as a sweep with a problem ends; the next event or the cron sweeps again. With the rule off a
  sweep repeats while main keeps changing under it, as before. With the rule on, heavy traffic on main can therefore end a
  sweep (`--all`; a scoped run keeps its own bound) after three passes with exit 1 and no checkpoint, where it used to keep
  going until main was quiet: a delay until the next sweep, not a freeze. The re-read before a post reads only that head's
  pull requests.
- **One head's lock.** A run started with `--head-lock` (`MERGE_RULE_HEAD_LOCK`) posts only on the head it locked: an event
  about a layer then leaves the top to the sweep.
- **Not yet.** `pull_request_target` still starts runs only for pull requests into `main` (it runs the base branch's copy of
  the workflow, which for a layer is another pull request's branch): a label or draft change on a layer reaches the top at the
  next status, check or sweep. Freshness (`FRESHNESS_RULE`) judges only pull requests into `main`. arm-check and Auto arm
  still refuse a pull request that isn't into `main`, so a top is merged by hand with GitHub's asynchronous merge call, which
  merges every open layer under the one named.
### Mechanical arming: arm-check, and the dormant Auto arm workflow

`agent-bridge-quality arm-check --pr-json FILE --repo DIR` decides, offline, whether a pull
request may be armed for squash auto-merge (owner, Dec 11: only a clean mechanical gate arms).
FILE is a GraphQL pull request snapshot (merge-rule's fragment with its checks and each suite's
`app { databaseId }`, plus `isCrossRepository`, `closingIssuesReferences`, `reviewThreads` with
each first comment, `files` with additions, deletions, changeType and a rename's or copy's
`previousPath`, and optionally `history`, the whole commit list oldest first with each commit's
statuses); DIR supplies
`quality/merge-rule.yml` and `quality/ruleset-main.json`. It prints `arm: yes head=<oid>` (exit 0),
the head the arming step must pass as `expectedHeadOid`, or one `arm: no reason=<code>` line per
refusal (exit 1); 2 is usage or unreadable input. A missing field or non-string title, a
collection whose `totalCount` isn't what it returned, or a receipt context whose newest status
isn't an allowed poster's (it may hide a failed receipt) refuses (`incomplete`).
It refuses unless the pull request is open, ready, same-repository and into main with every
ruleset check green on the exact head from its integration (`merge-rule` as the `status_poster`'s
status, any other as a check run of the `integration_id`'s suite); unless that `merge-rule` success is current:
its target_url's `generation=` tag must be main's current generation, the `merge-rule-generation` checkpoint on main's
head (the snapshot's `repository.main`, so FILE is the whole `data.repository` response) from the `status_poster`,
pending or success (publication barrier slice 3, Engineering ruling A, Dec 14). A missing, foreign, failed or malformed
checkpoint refuses too, so nothing arms between a main push and the sweep that judges it, and an armed pull request is
disarmed until a success tagged with the new generation lands. On a main commit whose checkpoint status budget is spent
(merge-rule warns `status budget`), the retained checkpoint no longer names the current generation, so merge-rule posts
its verdicts untagged and never as success, and nothing arms there until main moves. merge-rule posts success only on
a generation the checkpoint on main's commit names (Chief ruling, Dec 14: an armer that reads only success must be safe
too); otherwise pending, until a sweep records and judges it; with a closing reference
but no `auto_arm.last_slice_label` (`last-slice`); when either receipt present (`independent-review`,
`independent-review-2`) isn't clean, or an unresolved review thread's first comment
contains `P1`; for a new, copied or renamed-in `.ps1`, or a `.ps1` edit that adds lines; over 460
WHOLE (additions plus deletions), or 600 for a fix round (an allowed poster's receipt on an earlier
commit of `history`), each lowered to merge-rule's `size_cap` hard limit for the change's class
(520 for a sensitive change), never more; on a hold label; and, for a sensitive change (a
`sensitive_paths` match on a current or previous path, or merge-rule's security marks), unless
both receipts are clean. Clean is matched positively (fail closed): state success, a description
starting with the context's `auto_arm.receipt_prefixes` entry (only ever `gpt-` and `claude-`; `claude-` admits only `claude-sonnet-*` and `claude-opus-*`, so Haiku or any other Claude model never counts),
any version and separator, then `CLEAN FULL`, with any sha it names (`@sha` or `at sha`) a prefix of the
head, and no `NOT CLEAN`, Haiku, DELTA, REMERGE, CARRY, PARTIAL or other qualifier in any case; Copilot never counts.
A DELTA read of the head in that same form, `CLEAN DELTA` or `DELTA CLEAN` (#9875, owner A: the review tiers' "a
re-push after a CLEAN review is a Delta", applied here), is clean too, but only when it is backed by the pull
request's own complete commit list (the snapshot's `history`) in the same context, from an allowed poster, on a CLEAN
FULL pair: one earlier commit where both contexts have a clean `CLEAN FULL` receipt, any sha each names a prefix of
that commit. A DELTA that names its range (one `OLD..HEAD` after the tier, standing alone: two 7-40 hex shas joined by exactly two dots, HEAD a prefix of the head; any other `..` anywhere in a DELTA receipt, the model token included, fails it, except one `...` directly after a sha at the receipt's end or just before its `(carried from ...)` note) needs OLD to match exactly one
commit on that list, receipts or not, and that commit to be itself clean in that context: a `CLEAN FULL` read on a
paired commit, or a DELTA read of it backed the same way, so the chain back to the pair is checked. A DELTA that
names no range needs any earlier paired commit, and trusts the reader to have covered the commits since. A DELTA
with no such pair (each family's FULL on a different commit included), a base clean in the other context only, an
ambiguous base, a base or FULL on a commit outside the list (a force-pushed head), two ranges, or a history that is
missing, cut short or not ending at the head never counts,
and any qualifier beside DELTA still fails it. The list is every commit on the pull request, so a stacked pull
request's list includes its parent's commits, and a FULL read of the parent's head backs a DELTA on the child. One helper (`AutoArmConfig.Clean`) decides
this for arm-check and everything that judges through it (landing-plan, merge-step); merge-rule's own verdict
reads receipts only by state and model family, so it has no clean match to keep in step.
A sensitive change over 400 still arms, with a warning. The
native-clients lint red is merge-rule's checks' concern, not this command's. It arms nothing itself.

`.github/workflows/auto-arm.yml` ("Auto arm") arms on that verdict. On an armed pull request's event
(opened, reopened, ready, pushed, labelled, unlabelled, back to draft) it judges that pull request; an unarmed
one's event starts no job (CI congestion, Dec 18), since each such event starts a Merge rule run whose completion
sweeps. After each Merge rule run that passed or failed (a skipped or cancelled one posted no verdict), every 30 minutes and on a dispatch without a number it sweeps the open
same-repository pull requests into main (every page) that are armed or ready with merge-rule green. Per pull
request it reads one GraphQL snapshot (`quality/auto-arm-snapshot.graphql`, plus REST's
`previous_filename` for a rename or copy), runs main's arm-check on it, and acts only on `arm: yes`
for that head, pinned to it (SQUASH, `expectedHeadOid` the verdict's head). Under the owner's
ruling (A), confirmed when he set `AUTO_ARM_ENABLED`: a pull request whose `mergeStateStatus` is
`CLEAN`, or `UNSTABLE` (only checks that are not required fail), is merged at once (`mergePullRequest`),
since GitHub refuses to arm either; any other is armed (`enablePullRequestAutoMerge`) unless already
armed, and a "clean status" or "unstable status" refusal falls back to the merge, once. A stacked
pull request is skipped. A moved head makes GitHub refuse: a warning.
On anything else, an armed pull request is disarmed with
`disablePullRequestAutoMerge`. Each merge, arm or disarm is logged with the number and head.
With the repository variable `MERGE_STEP` set to `on` (publication barrier slice 4, Engineering, Dec 14), this workflow's
job never runs and merge-rule.yml's `merge` job is the merge step instead (`agent-bridge-quality merge-step`, the port of
this workflow's step): it never arms, it disarms any armed pull request (GitHub's auto-merge would merge on a success
main has since left), and it merges itself (`mergePullRequest`, SQUASH, `expectedHeadOid` the verdict's head) only on
`arm: yes` (so a success tagged with main's current generation), `mergeStateStatus` `CLEAN` or `UNSTABLE`, and main's
head and its `merge-rule-generation` checkpoint, read again in one query just before the merge, still the commit and
generation the snapshot judged (`repository.main`) and still posted by the `status_poster` (another writer's
checkpoint under that name merges nothing and is named in the summary). Its runs share one group (`merge-step`), so
its merges never race each other. Anything else merges nothing until the next Merge rule run or sweep; an unreadable main fails the step.
A candidate `arm-check` refuses, other than only as stale (the refresh tells those), is told why (#10089): one bot comment a
head, its `arm: no` reasons quoted in a fence no reason can close, marked `<!-- merge-step-refusal head=<sha> -->`. A rerun at
that head leaves a comment that says the same alone and edits one whose reasons changed; when the earlier comments can't be
read it posts nothing. A comment that fails is a warning, never a failed run (`MergeStepTests`).
`agent-bridge-quality landing-plan` (docs/design/landing-train.md, slice T2) prints the batch a landing train would take:
the merge step's candidates, judged through the merge step's own snapshot and `arm-check`, oldest first, up to `--max`
(8), all read on one main commit and generation. It only reads: it never disarms, merges, comments or writes a ref, and no
workflow runs it yet (`LandingPlanTests`).
`agent-bridge-quality landing-candidate` (slice T3) builds that batch's candidate through GitHub's API only: for each member
it has GitHub merge the exact head into a scratch branch (`landing-scratch/NAME`), then writes one single-parent commit with
the merge's tree on the candidate's tip, which is the parent and tree GitHub's squash of that member onto main will have. A
member that conflicts or adds nothing is left out; any other failure stops the build with nothing published. The scratch
branch is deleted at the end, and only `--publish on` with main unmoved creates `landing/NAME`; main is read again once that
branch exists, and a main that moved takes the branch away. A delete GitHub refuses (the scratch branch's, or that
take-back) leaves the branch, named in a warning or the error, to be deleted by hand. It never merges a pull
request or touches main, it needs a token that may write contents, and no workflow runs it yet (`LandingCandidateTests`).
`agent-bridge-quality landing-verdict` (slice T5) reads what the pull request ring said about a candidate, which is tested
as a pull request from `landing/NAME` into main. It is `green` only when that pull request is open at the candidate's tip,
main has not moved, GitHub's test merge of it has main and the tip as parents and the candidate's own tree (so the tree the
ring tested is the tree landing will put on main), every CI pull request run of the tip is finished, and the latest
attempt of each of those runs has a `quality-gate` and an `app-gate` job that succeeded: `quality-gate` leaves the app's
packaging and tests to `app-gate`, so neither alone is the ring's answer. The gates are read as the jobs of the run's latest
attempt, not as check runs on the tip, because a re-run keeps the earlier attempt's check runs in view: a run answers only for
itself and only by that attempt, so one that finished with no jobs, or a re-run cancelled before it made its gates, is `red`
whatever an earlier attempt or an older run said. While a run of the tip is unfinished the verdict is `pending` and no job is
read; the runs are read again after the jobs, and a run that changed in between is `pending` too. A test merge GitHub has not
rebuilt yet is `pending`; a gate that finished otherwise is `red`; anything that is not this candidate on this main is `void`.
An unreadable answer, a full page of runs or more jobs than it pages through included, is exit 1 and no verdict. It only
reads, and no workflow runs it yet (`LandingVerdictTests`).
`agent-bridge-quality landing-land` (slice T5b) lands a candidate: it squash-merges the members in order, each with
`expectedHeadOid`. Before the first merge it reads the candidate's commits from the tip back to main (one single-parent
commit a member, each naming that member at that head as `landing-candidate` wrote it, so the list is the order the ring
tested and it knows the tree main must have after each merge), requires `landing-verdict`'s green, judges every
member as the merge step judges its one merge (arm-check's yes at that head, not armed, `CLEAN` or `UNSTABLE`, all on the
candidate's main and one generation), and runs the merge step's own last check of main (`MergeStepCommand.MainStill`: the
commit, the checkpoint and its poster, the recomputed generation). So a batch lands only where the merge step would have
merged its first member. A member after the first is judged again just before its own merge, on its unchanged head: by then main has moved inside the batch
and the commit a squash made has no checkpoint yet, so arm-check's two objections that say only that are passed, and so is
`UNKNOWN` (GitHub still computing); any other objection, a moved head, an armed pull request or another merge state stops
the landing there (#9748). After each merge main must be exactly the commit that merge made, with the candidate's tree at
that step; at the first miss, or a refused merge, it stops and merges nothing more, and says how many landed. The merge
commit itself is judged first, whatever main is now, and three misses are said apart: made on another parent with another
tree is the race O6 counts (`raced:`); another tree on the expected parent is GitHub's squash differing from the candidate's;
and a main something else wrote after a right squash is a later write. That check
is a read after a write: it finds a main something else wrote, it does not prevent one, and what then is on main is an
ordinary untested merge that main's own run tests (docs/design/landing-train.md, section 4). After the last member the
same check is the after-check: main's tree is the tree the ring tested. No workflow runs it yet (`LandingLandTests`).
`agent-bridge-quality landing-train` (slice T5c) is the train: one step a run, with its state on GitHub only. A candidate is
an open pull request into main from this repository's `landing/NAME`, opened by the train's bot login (`--login`, which must
end in `[bot]`). With `--mode on` and none open it takes `landing-plan`'s batch, builds it with `landing-candidate --publish on`
and opens the pull request. With one open it reads `landing-verdict`: `pending` waits; `green` lands it with `landing-land`;
`red` and `void` land nothing. In every case but `pending` it then comments why, deletes the branch and closes the pull
request, in that order: a close that fails part way leaves the pull request open, and the next run does it again. Two open (a race) keeps the oldest. `--mode shadow` is a dry run to the job summary (the Chief and Engineering, Dec 22):
it plans and says which members it would build a candidate for, and stops. It writes nothing to GitHub: no branch, not even
the builder's scratch branch, and no pull request opened, closed or commented; an open candidate is left alone. So shadow
shows batch sizes only, not conflicts, how often a batch passes or how long its run takes: nothing builds or tests a batch
until `on`. What it knows of a candidate (its
main, members and tree) it reads from the candidate's own commits, never from a title or body, and `landing-land` judges
every member again, at the head the verdict was read on. It does not rebuild a failing set for ever: after a red candidate
on the same main the next batch is the first half of its members, a member that was red alone is left out until main moves
or its head changes, and a batch that was already green on this main is not tested again. The members left out are named
to `landing-plan` (`--except N@HEAD,...`), so they take no place in the batch it fills. A main's candidates are named
`landing/MAIN8-1`, `-2`, and so on, and each earlier one is asked for by that branch name until one has no pull request, so
none is forgotten however many pull requests the repository closes; a main gets at most 100 and then waits to move. Before
it builds, the train deletes a `landing/` or `landing-scratch/` branch of the next name: with no candidate open it can only
be what a run that died before opening its pull request left. A candidate still pending 90 minutes after it was opened
(`--deadline`, 10 to 1440) is closed, so one with no verdict cannot hold the only train; its CI run is not cancelled, and
its title is marked `(no verdict)`. The mark, not what CI says of that tip later, is what counts: the same members are built
once more, and members closed that way twice on one main count as red there (a batch is halved, one member is left out
until main moves or its head changes), so the train goes on to others.
A landing that stops part way
leaves the rest to the merge step's one merge a run (`LandingTrainTests`). merge-rule.yml's merge job runs it as its step
before the merge step, in that job's group (so one run acts at a time) and with that job's token, only while the repository
variable `LANDING_TRAIN` is `shadow` or `on` and `AB_LANDING_TRAIN_LOGIN` names the train's bot. Its failure is an error on the
run and never stops the merge step. With the train `on` the merge step merges
nothing (`MERGE_STEP_HOLD`, set from the two variables and not from the train's step): the train lands pull requests,
and one ordinary merge would move main under an open candidate or land a head a candidate run rejected. It still
disarms and refreshes. A candidate's branch is no candidate of the merge step or of `landing-plan`: their
list leaves out `landing/` heads (`MergeJobWorkflowTests`, `MergeStepTests`).
On is `vars.MERGE_STEP == 'on'`, the one expression both workflows read (so ignoring case, as expressions compare);
the script is handed its result, and no spelling turns head locks on without the merge step. A green pull request
GitHub won't merge (a merge state other than `CLEAN`, `UNSTABLE` or the passing `UNKNOWN`, or a refused merge) is
named with the reason in the job summary on every run, a conflict or a refusal as a warning too; the job doesn't fail.
Residuals, both accepted by Engineering on Dec 15 (00:57 PT): a merge outside the step in the second between that read
and GitHub's merge (GitHub has no base-sha fence; the expected head still fences the pull request); and main's CI
evidence changing (a run finishing red) before the sweep it starts records the new generation, as long as that sweep
takes to begin, the same exposure GitHub's auto-merge has today (that sweep re-judges, and arm-check then refuses).
The kill switch stays. After the step's first merges, the CI lane records in its status that main's CI on those
commits went green. Unset or anything else keeps the
arming above, which is the kill switch. Only with `MERGE_STEP` on do merge-rule's scoped writers take head locks (with
`MERGE_RULE_HEAD_LOCK` not off and `FLEET_MERGERULE` not off). While it is on, an armer outside this workflow (the Chief
watcher) has its arms removed on the next run; turn off the repository's "Allow auto-merge" so none is made.
It checks out and builds main only, never the pull request (it restores the evaluator merge-rule.yml caches per main
commit, under the same key, and publishes main only on a miss), refuses a fork's event before
anything runs, and mints the automation App's (6005029) token after the build with contents and pull
requests write and nothing else. merge-rule leaves out its runs by file, not name
(`ignore_workflow_paths`), and only under pull_request_target, workflow_run or schedule, which run
main's copy, since it waits on merge-rule. A workflow merely named Auto arm, a dispatch (which can
run a branch's edited copy; a sweep dispatched on main never lands on a pull request's head), or a
`pull_request` run of an edited auto-arm.yml, still counts. `AutoArmWorkflowTests`
pins all of this.

The `merge` job runs after each judgement that passed or failed (so on every trigger Merge rule has: a receipt, a
workflow finishing, a label, main's CI finishing, the 30-minute cron), on its own hosted machine, and judges every
candidate each time, about 1 GraphQL point a page of 50 open pull requests and 2 a candidate, nothing under 500 points
left. Engineering's ruling: "the merge App's key lives only in the merge-rule environment, restricted to main with
required reviewers or a branch policy. The evaluate job never holds it, and the merge job runs no repo code (no checkout
of PR content)." It is met by a separate environment for merging, `merge-step`, so the judge's environment (`merge-rule`,
which evaluate names) never contains the merge key: an environment's secrets reach every job that names it. The owner
creates `merge-step` deploying from main only, as `merge-rule` does, before putting the automation App's key there and
before this lands (GitHub creates a missing environment unprotected); the job's first step refuses any other. It checks out main's `quality/` only, restores (never saves) the evaluator evaluate caches per main
commit, building main on a miss, and mints the automation App's token after that; this workflow's job names the same
environment and reads the same key, and no other job does. Engineering allowed that (Dec 17) on two conditions, both
pinned by tests: auto-arm.yml never checks out, fetches or runs a pull request's code (it checks out main only and
reads the pull request through the API; `AutoArmWorkflowTests`), and exactly these two jobs name `merge-step`, neither
referring to the merge-rule App's key. Before `MERGE_STEP` is turned on, CI's `runner-pool` job must stop using the
automation App's key (the static-shard change) and the repository's copy of that key must be deleted: while it
exists, the key resolves outside the environment and the split protects nothing. Its timeout is 5 minutes, and `merge-rule-sweep` force-cancels a run whose merge job it has
seen queued for a runner on sweeps 10 minutes apart (a merge is atomic; the next run reads everything again).
It merges one pull request a run. A third job, `carry`, then carries main's generation checkpoint to the merge commit
(`merge-rule --carry`, docs/design/merge-rule-publication-barrier.md): in the judge's environment, with the merge-rule
App's token alone (statuses write; actions, checks and contents read), so no job holds both the power to merge and the
power to post `merge-rule`; in the global writer's group, so no sweep writes a checkpoint meanwhile. The carried status
is an event Merge rule judges nothing for; the merge job alone runs on it, and merges the next candidate.
`MergeStepTests` and `MergeJobWorkflowTests` pin this.

A sweep lists every open pull request into main (oldest first, 50 a page, every page) and judges
those armed or ready with merge-rule green. Without the merge step, runs may overlap: each pull
request's event runs in its own concurrency group (`auto-arm-<number>`, cancel-in-progress false),
and a sweep is one job judging pull requests one at a time in its own group (`auto-arm-sweep`); an
overlap is harmless, since every run re-reads the snapshot and arms only an unarmed head. With the
merge step on, every run shares `merge-step` instead: one runs, one waits, and a newer arrival
replaces the one waiting (GitHub's rule for a group without `queue: max`).

It ships dormant: every job needs the repository variable `AUTO_ARM_ENABLED` to be `true`. To turn
it on, the owner grants App 6005029 **Contents: write** and **Pull requests: write** on this
repository, then sets `AUTO_ARM_ENABLED=true`. Quality can still disarm any pull request by adding
the `hold` label: the label event disarms it and arm-check refuses it until the label goes.

### Native wake watcher

`agent-bridge-quality wake-watch --team TEAM [--prs 1,2] [--since ISO-TIMESTAMP]
[--ignore-ids 1,2] [--comment-seconds 60] [--ci-seconds 180] [--max-minutes 120]
[--async] [--state-path FILE]` is the native repo-side port of the wake watcher.
It reads through `gh`, never a PowerShell child process. Without `--async` polling
is capped at one minute, including startup retries, sleeps and gh reads; each uses
the remaining deadline budget. A tagged comment, PR close/merge/head move,
running CI finishing, or timeout exits 0; invalid arguments exit 2. Read failures
are logged and retried, not mistaken for changes. Each comment page retains its
ETag and the run's fixed inclusive `since` URL. Restart state uses the existing
version-1 per-team file under `~/.copilot/wake-watch`; an explicit `--since`
replays history. Unreadable state is left untouched, and failed saves warn once
and continue in memory. Wakes are announced before progress is saved.

Native `WakeWatchTests` in `AgentBridge.Quality.Tests` cover this behavior through
the existing `quality-tool` suite in CI's `product` job. The PowerShell watcher
source is retired under [5567](https://github.com/danswett/agent-bridge/issues/5567);
its legacy Pester tests and workflow/catalog wiring were retired earlier.
No workflow or script calls the retired source. Existing restart state is retained.
No installed watcher or registration is changed.
This is not permission to start a watcher or bypass the no-polling rule.
An event-driven replacement is follow-up design, not behavior retired by this port.

## 5. Coverage, timing, flakes and reports

`agent-bridge-quality test-report --results DIR [--coverage-summary FILE] [--title TEXT] [--slowest N]` renders the coverage/timing Markdown and watchdog stderr annotations natively, using the Quality DLL already built by `product`. Missing or malformed result files are reported without failing the report; invalid coverage JSON shapes do not hide readable TRX counts, timings or slowest tests. Native `TestReportTests` cover the retired script's report assertions.

- **Coverage** (collected since #363, no gates yet): the `dotnet-coverage` tool (Cobertura,
  pinned in `.config/dotnet-tools.json`) around `dotnet test` for .NET, with no test project
  changed. Node's built-in coverage for the PWA's unit tests, later Playwright's V8 coverage,
  and `swift test --enable-code-coverage` for Apple. ReportGenerator reports each OS and shard
  separately in the job summary; `coverage-<os>-<shard>` retains numeric totals and rebuilt TRX only.
  Nothing aggregates coverage across shards, so each report covers only its own shard.
  The baseline at #363: 86.3% of lines
  and 76.5% of branches on Windows, 83.8% and 75.1% on Linux (which skips Windows-only tests),
  and 76.4% of lines in the PWA. HostLauncher has no tests.
  - **Public diagnostic artifacts are rebuilt, never copied** (native `stage-ci-diagnostics`).
    Both known `product` runner pools may publish numeric coverage totals and sanitized TRX;
    unknown environments publish nothing. App/installed-self-test artifacts remain hosted-only,
    containing failure/exit status, failed-check count and result-presence booleans per attempt.
    Raw coverage XML/HTML, self-test JSON/logs, hang sequences, dumps and archives are never uploaded.
    One exception, and it is not a diagnostic: `product-build-<os>`, the tar of build output that a pull-request run's hosted
    product shards hand each other under `AB_CI_BUILD_ONCE` (kept one day; "One solution build per run and system"). It
    holds no log, dump or test result, and the rule above still covers everything else.
    Hang artifacts use rebuilt TRX with fixed watchdog/abort messages instead. Original local
    evidence and all test, packaging and release verdicts are unchanged; missing coverage is
    explicitly unavailable, malformed input prevents publication, and no raw-file fallback exists.
    All three staging steps are best-effort: a refusal skips their uploads without failing
    an otherwise green job or skipping later tests or packaging.
    This does not enable self-hosted routing or satisfy runner admission.
    Verify changes with `quality/test-public-results.ps1`, `quality/test-product-crash.ps1`
    and the `AgentBridge.Quality.Tests` project.
  - **Gates:** no global percentage, which mostly rewards trivial tests. Instead:
    1. **Diff coverage**: changed lines are at least 80% covered in ring 1. It's advisory for
       the first month, then required.
    2. **A per-project floor, per OS,** that only ratchets up, kept in
       `quality/coverage-floors.json`.
- **Timing:** every `product` run already records each test's duration (TRX), and the job
  summary lists per-project counts and times and the 10 slowest tests. Next, each suite's
  duration is compared with its catalog `baseline`, and one that grows more than 50% slower
  gets flagged in the PR summary.
  - The CardTests chunked large-file case includes phase evidence in its existing timeout
    (#513): attachment start, chunk bytes/count and timings, reply receipt, client-observed
    acknowledgement, and terminal UI state. The last phase distinguishes pipe progress from
    UI settlement; it does not extend the wait or replace delivered/byte assertions.
    UI settlement uses the view model's status/tone, independently of the delivery state.
- **Publishable test results** (`quality/stage-test-results.ps1`, used by `ci.yml`'s diagnostic
  staging on either runner pool). This repository's artifacts are public, so the script copies
  no file or element: it writes new `results-<n>.trx` files from an allow-list.
  A `retry-*` directory component at any depth, including `project-N/retry-X/`, places
  that attempt under `retry-results/`; the original directory names are never retained.
  - **Written:** each test's class and method without arguments, the assembly's file name,
    outcome, duration, start and end times in UTC, new test ids, the run's start and finish,
    outcome and counts, and fixed words for a watchdog kill (with its time limit) or an
    aborted run or crashed test host.
  - **Stripped:** everything else, including computer and user names, file and folder paths,
    arguments, output, error messages, stack traces, attachments and other run messages.
    Coverage reports are not part of it.
  - **Fails closed:** an empty, unreadable or linked file, one that is not a TRX, or one whose
    kept value is not in the expected form or holds, as a word of its own, this machine's,
    runner's or user's name (the accounts `runner`, `runneradmin`, `root` and `system` aside)
    or a numbered VM's, is not published. The step names it by number and reason, and a
    `not-published-<n>.trx` holding nothing takes its place, so a reader does not count that
    host as measured. With nothing to publish, the script exits 1 and leaves no output folder.
  - What `shard-plan` reads (assembly, class and duration) is among the written fields.
- **Flakes:** a test that passes and fails on the same code is flaky. It's reported, never
  silently retried to green. The one exception is the pwa-ui WebKit shards (in the FULL lane, `full.yml`), which retry a failed
  test once (Chromium none): a pass on retry is listed on the run's summary and as a
  warning by `pwa/tools/flaky-report.mjs`, so it is reported, not hidden.
  The [Fleet register's quarantine rule](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md)
  governs eligibility: a named test, ARM included, needs three failures on three
  separate runs in seven days, with the same signature and an open issue.
  Quality proposes; the owner approves. Record the issue, owner and expiry:
  at most seven days, or three days for ARM with a passes-on-rerun check.
  Tests still run and report; there is no automatic skip or quarantine.
  This guidance by itself approves no quarantine. The flake record is the `flaky`
  label and its issues, one per test, each with its run links and counts.
  - **The nightly flake hunt** (`flake-hunt`, ring 3, [flake-hunt.yml](../.github/workflows/flake-hunt.yml),
    #509) finds them before they turn a pull request or `main` red. At about 02:30 PT it runs
    every .NET test project 10 times on `ubuntu-latest`, `windows-latest` and `windows-11-arm`.
    Each run tests the whole solution at once, as `product` does, since the flakes come from CI's
    own load: a first try that ran one project at a time on a runner of its own saw none in 330
    runs, on a day CI hit five. Each run leaves a TRX file per project, and
    `agent-bridge-quality flakes` then classifies every test, per OS:
    - **flaky:** failed some runs and passed others. It gets an issue labelled `flaky` with the
      project, the test, the failures per OS, the first error and the run link. When one is
      already open (opened by the hunt and marked for the test, or filed by hand by the
      repository's owner with `Flaky` in its title and the test's `Class.Method` in it), the hunt
      comments the new counts on it and labels it `flaky`. Anyone else's issue is never taken for
      a test's record, whatever it says (#542);
    - **failing:** failed every run on some OS. That's a real failure, not a flake: it gets an
      issue labelled `bug`, and the run fails;
    - **passing:** never failed.

    A run in which a project leaves no results, or dotnet test fails with no test failed (a
    crash, or a hang that `--blame-hang` ended), also fails the hunt, and is named in its summary.
    One whose TRX holds the watchdog's message is called "killed by the inactivity watchdog", not a
    crash; the hunt keeps no sequence log, so it does not name the test.
    No more than 10 new issues are opened in one night;
    more than that is something systemic, read once in the summary. Only the `report` job may
    write issues: it runs on `main` only and executes `agent-bridge-quality publish-flakes`
    (`--plan FILE --repository OWNER/REPO`, or `--dry-run` to print writes) from `main` on
    the plan, read as data. The summary also gives the runner minutes the night cost.
  - **To confirm a fix** on every OS, run it by hand, narrowed and longer, from a branch, where it
    only says what it would file:
    `gh workflow run flake-hunt.yml --ref <branch> -f runs=50 -f projects=AgentBridge.Host.Tests -f filter="FullyQualifiedName~AnswerFlowTests"`.
  - Nothing is skipped without the owner's say-so (AGENTS.md: never weaken tests).
  - The `--blame-hang` setting stays in place.
- **Known flakes on `main` are re-run once, automatically**
  ([rerun-known-flakes.yml](../.github/workflows/rerun-known-flakes.yml), owner decision
  2026-11-08). When a push run of CI on `main` ends red, the native `rerun-known-flakes` command reads
  each failed job's log (except gates explained by a failed own dependency, and `product-complete` when a product leg failed or timed out) and re-runs the failed jobs once only if there is at least one failed
  job, every failed job shows a failed test, and every failed test is named in an open `flaky`
  issue by `danswett` or the hunt's bot. It leaves the run red when any failed test has no issue,
  a job failed without a test failure in its log (a build error, a hang), a non-Windows job timed out, the run
  is already a re-run (attempt 2 or later), or a newer push run exists on `main`. It reads up to 1,000 open
  `flaky` issues; when as many are open, the list may be cut short, so a run with failed tests stays red
  (a Windows-timeout-only run does not need the list). Each re-run is
  a comment on every flake issue it concerned, one line per test
  (`rerun-known-flakes: test=<name> run=<id> attempt=1 job=<job>`), so the flips of a test can be
  counted against the quarantine thresholds. The workflow builds and runs main's copy of the command with a
  token that can re-run workflows and comment on issues, and never runs the failed run's code.
  #2018 adds a Windows timeout path beside the existing recognized-flake rule on any OS.
  A timed-out job labelled `windows-latest` or `windows-11-arm` may be re-run once without
  inventing a flake issue. Every other failed job must still satisfy the original rule;
  unknown failures, build errors, unrecognized WinUI failures and cancellations refuse.
  Each retry records the source run, original job ids, names, attempt and per-job reasons
  in the retry run's summary, before posting issue comments. GitHub retains the next attempt
  on the source run. Attempt 2 is never re-run, so repeated timeouts or failures remain red.
  Command: `agent-bridge-quality rerun-known-flakes --run-id N --repository OWNER/REPO [--dry-run]`, with offline
  `RerunKnownFlakesTests` (catalog suite `rerun-known-flakes`). The legacy `quality/rerun-known-flakes.ps1` and its test are retired.
- **Known flakes on `main`'s Linux product shards are retried in the job** (Engineering approval
  2026-12-14), so a known flake costs one test's re-run, not a whole run's re-run after the run ends.
  On a push to `main` only, the plan job reads the open `flaky` issues once (`agent-bridge-quality
  known-flakes`, `issues: read`), keeps those by `danswett` or the hunt's bot, and passes them as its
  `known-flakes` output: each issue cut down to the dotted words of its title and body, gzipped, so a
  test name matches the list exactly where `rerun-known-flakes` would match the whole issue. The
  `ubuntu-latest` shards get it as `AB_KNOWN_FLAKES` and no token. With it set, `product-test-shards`
  runs each project through `product-test-retry`, which retries only the failed tests, once, and only
  when no more than five failed and every one (its fully qualified name) is named in a listed issue.
  The five are the shard's, shared across its projects: a project whose failures would take the
  shard past five is not retried, so the shard stays red.
  Everything `product-test-retry` already refuses stays red: a build error, a crash or abort, a hang
  the watchdog killed, an exit other than 1, missing or ambiguous TRX, and the typed-delivery
  contract tests. A retry that passes is named in the job summary, test by test with its issue
  number, and counted in a `Known-flake retry` notice on the run; one that fails again keeps the
  job red with both attempts' TRX. Pull requests, and a run whose plan could not read the issues,
  run the Linux shards once as before; `rerun-known-flakes.yml` stays the fallback. Windows legs keep
  their own retry, above. Command: `agent-bridge-quality known-flakes [--repository OWNER/REPO]`
  (writes `known-flakes=` to `GITHUB_OUTPUT`), with `RerunKnownFlakesTests`, `ProductTestRetryTests` and `ProductTestShardsTests`.
- **CI clusters: a test failing on several armed pull requests, slice C1a (summary only)**
  ([ci-cluster.yml](../.github/workflows/ci-cluster.yml), CI cluster design, Dec 15). A failed pull_request run of CI
  wakes it, with a 30-minute schedule as the backstop; it checks out main, never the run's code, and only reads
  (`contents`, `actions`, `pull-requests`, `checks` and `statuses: read`). The native `ci-cluster` command reads the open pull requests and
  their head's checks in GraphQL pages (most recently updated first, at most 5 of 100 pull requests, and 5 of 100 checks each), keeps the non-draft,
  auto-merge-armed ones' failed `product (OS, K/N)` checks completed in the last 3 hours, and names each shard's failed
  tests from its `test-hang-OS-K` artifact (a missing or expired artifact names none). A test failing on 2 or more of
  those pull requests is a cluster, classified against main's newest 10 completed ci.yml push runs, newest first. In each
  run a test's outcome is its worst across every shard: every `coverage-OS-K` TRX is read (`test-hang-OS-K` where a shard has
  no coverage), a failure kept beside a passing retry in a green run counts as non-green, and the run counts as
  incomplete when a read is capped, too large or fails, an artifact holds a TRX withheld as `NotPublished`, or a product shard the run ran (green ones too) left no artifact. **MAIN-RED**: main's newest run with the test failed it. **PR-LOCAL**: main
  passed it in a run created before the cluster's newest pull request failure whose commit is an ancestor of every
  clustered pull request's head (the compare API's `ahead` or `identical`, once per commit and head), with no newer
  non-green result. **UNKNOWN**: anything else, including a newer timeout, error or incomplete run, which is never walked
  past to an older pass. Every read is bounded: 150 API calls (downloads included), 40 downloads a side, each download's
  `gh` child killed past 2 minutes with at most 64 KB of its stderr kept, only runs a check's URL names in this
  repository, an artifact listed or downloaded over
  25 MB skipped, at most 200 zip entries, 50 MB inflated a TRX entry and 100 MB a run, and only `.trx` entries, streamed
  through `XmlReader` in memory (no DTDs, nothing extracted). What goes unread is warned about and listed as "coverage
  incomplete". It writes a table to the job summary (test, class, pull requests, main's evidence run, first seen), one
  line per cluster, and with `--out FILE` a JSON file; test names and other read text are escaped for markdown and
  stripped of line breaks, `::`, `##[` and `##vso[`, so they can't start a workflow command. Read failures warn and exit 0. Issues
  (`ci-cluster`, `fixes-main`, `pr-local`), pull request comments and the one rerun come in later slices. Command:
  `agent-bridge-quality ci-cluster [--repository OWNER/REPO] [--hours 3] [--out FILE]`, with offline `CiClusterTrxTests`,
  `CiClusterPrsTests`, `CiClusterMainTests` and `CiClusterTests` (catalog suite `ci-cluster`).
- **Native Merge rule sweep, wired Dec 15** (#4956, slices 1 to 3 of 3): `merge-rule-sweep.yml` runs it, not the script,
  on its cron and on CI's push run on main finishing (GitHub drops the cron under load). With `--holder-file` (the
  workflow passes one, cached like the ghost file), the Dec 15 rules apply: a judge seen queued for a runner, so holding
  the global lock, on sweeps `--holder-max-minutes` (10) apart is force-cancelled, the newest too (one held the lock 2.7 h
  waiting for a hosted runner); queued runs are read first; and a run that hasn't started is force-cancelled, since a
  plain cancel leaves its always() judge in the lock queue. Without it the sweep is the script's. `agent-bridge-quality merge-rule-sweep
  [--repository OWNER/REPO] [--waiting-max-minutes 30] [--running-max-minutes 15] [--ghost-file FILE]
  [--holder-file FILE] [--holder-max-minutes 10] [--dry-run]`
  ports the retired `quality/merge-rule-sweep.ps1` (deleted Dec 15 with its test) with the same listing, rate-limit stop, paging, run ages, newest-run rule, cancel and
  force-cancel (force only past twice a run's limit, by age, never after a refused cancel), HTTP 409 logged and skipped,
  the ghost file (a run GitHub says was never queued is remembered, never called again, and forgotten once
  unlisted), dead weight (a waiting run whose head's pull request is merged, closed or moved to a newer head, resolved
  from its head_sha and head_branch in one GraphQL read, is plainly cancelled at any age, the newest too, never
  forced; runs on main or a branch with no pull request never are, nor is a run live for an open pull request sharing
  its branch; a failed query or unknown pull-request data skips only this rule) and output lines, tested offline by
  `MergeRuleSweepTests`; `--dry-run` makes the same reads and no write.
  Deliberately narrower, never cancelling on missing data or a run that may be progressing: the listing only nominates
  runs; just before its write each is re-read (the run, then its attempt's jobs) and judged on that fresh data alone,
  so a run that started, began a new attempt or finished since it was listed, or cannot be re-read, is skipped. Jobs
  count only if complete (total_count matches): no jobs yet on a queued, waiting or pending run, or one judge queued,
  waiting or pending, means waiting; that judge in progress with a start means running (the `backstop` job never
  counts). A re-read costs 2 of 20 reads a sweep, so at most 10 runs are checked (the script acts on 15); the rest
  wait for the next sweep. A run with neither a pull request nor a head_sha is skipped; a listing missing workflow_runs
  or total_count refuses before any write. One short of its total_count (run 51066043747: GitHub counted pending runs
  it never listed) or past the page cap warns and sweeps what it listed, keeping the ghost and holder files whole: a run
  is not newest only beside a newer listed run, so a missing one can only keep a run. An unwritable ghost file refuses before any
  read, and a failed ghost save still prints every action and exits 1. Pull-request state comes from the sweep's single
  GraphQL snapshot, so a pull request that changes after it is a bounded race: the only write it can lead to is a plain
  cancel of a run the fresh re-read confirms still queued, waiting or pending (2 reads, as above), with that run's
  head and branch dead weight in the snapshot. Its associations must be complete (no next page, totalCount matching)
  and every one known (state OPEN, MERGED or CLOSED, an open one's head, branch, cross-repository flag); an open pull
  request at the run's head on any branch or fork keeps it, and a fork on the run's branch is never judged. Next: switching
  `merge-rule-sweep.yml` and retiring the script. An argument or listing error exits 2 (the script exits 1); an
  unreadable rate-limit header or a run that could not be stopped exits 1.
- **A red Windows test leg** is triaged
  [killed or crashed first](#triage-a-failed-windows-test-run-killed-or-crashed).
- **Main-red detection** ([issue 3074](https://github.com/danswett/agent-bridge/issues/3074)):
  `main-red.yml` builds main's trusted Quality source and invokes
  `agent-bridge-quality main-red --run-id N --repository OWNER/REPO` from bash, with no polling.
  Failure, timeout and startup failure open or update one bot-authored `main-red` issue; success
  closes it, including reruns. Every detector applies the newest decisive (red or green) attempt across
  main's recent push runs and all their attempts, whichever event started it: cancelled, skipped and
  still-running attempts are neither a verdict nor a hold, and writes only move past the newest recorded
  attempt, so every delivery order converges. The completed event preserves its attempt and verdict
  if a retry has already started; job evidence comes from that exact attempt. Duplicate evidence,
  including a recovered incident, is not reposted; a recovery whose close failed is closed on redelivery.
  An intervening successful attempt resets consecutive failures even when its event is delayed.
  Historical entries remain, and a newer red verdict keeps the incident open.
  Older-run red evidence is not backfilled across a newer decisive run; output explains this explicitly.
  A missing old-run entry still leaves automatic revert fail-safe, with no change to its evidence requirements.
  Evidence contains capped, mention-neutralised job/test names, never raw logs; unreadable logs are noted.
  Each failure has a row in its entry/step-summary table: FLAKE for trusted exact/`class-only` matches,
  NEW if unmatched, UNKNOWN for unreadable/full flaky lists, INFRA for no test evidence. `quality-gate` and
  `app-gate` are AGGREGATE only beside a failed own dependency (`plan` is shared), and `product-complete` only
  beside a failed product leg. `-REPEATED` marks previous-attempt
  failures; recurrence resets on recovery. NEW failures rank up to three suspects by test/product PR paths
  since preceding green; missing/incomplete baseline, compare or PR-file evidence, or over 20 commits, says unavailable.
  Large entries publish <=60,000-byte UTF-8 continuations before the attempt marker; retries reuse identical parts or clear changed partial payloads before replacing them.
  Summary write failures warn without suppressing incidents; green retries name the tests that passed.
  GitHub issues and the label are the only alert channel: no assignee, owner mention or phone notification.
  Tiered gating B3 ([issue 3210](https://github.com/danswett/agent-bridge/issues/3210)): a failed job named
  in a `tier: post-merge` suite's `tier_jobs` in `catalog.yml` is listed as `Job (post-merge-tier)`. When
  only such jobs failed (aggregate echoes aside), the entry says so: an alert that never feeds
  a pull request's merge verdict. The issue stays open until main's CI is green. Missing or unreadable tier data
  means blocking (an unreadable catalog warns; it never loses the alert). If a later entry has a blocking
  failure, a post-merge-only issue title is promoted to the ordinary main-red title before that entry is posted.
  Main-red never quarantines or skips a test, however often it repeats (owner ruling A,
  [issue 3073](https://github.com/danswett/agent-bridge/issues/3073)): its entries are evidence for the flake rule
  above, under which Quality proposes and the owner approves.
  Nothing here posts a status, check or label, so no merge verdict reads it.
  Offline native tests: `MainRedTests`, `MainRedEvidenceTests`, `MainRedCommandTests`, `MainRedWorkflowTests` and
  `MainRedParityTests`, which pins the retired legacy script's behaviour on
  `quality/fixtures/main-red-2026-11-23.json`. The legacy `quality/main-red.ps1` and its test are retired.
- **Culprit auto-revert** ([issue 3211](https://github.com/danswett/agent-bridge/issues/3211)):
  `agent-bridge-quality revert-culprit --repository <owner/repo>` acts once main has been red for 15 minutes
  (`RedMinutesCommand`'s rule) and the `main-red` issue's entry for the newest run names a failed test with no
  open `quarantined` issue. Main's CI runs overlap and finish out of order, so "newest", "last green" and "first red" go
  by run id, and an older run that finishes after a newer one neither clears nor restarts the red spell. Failures that name no test (infra, setup, build) do nothing. If one such test failed in
  the current attempt of every red run since the spell's first (a run with no entry leaves the culprit unknown),
  and exactly one commit, from exactly one merged PR, separates the last
  green run from that first red run, it pushes a revert to its own `revert-culprit/<sha>` branch (never main)
  and opens one PR linking the `main-red` issue and the culprit PR. Otherwise, including a revert that conflicts
  or a leftover branch with no PR, it opens one `revert-culprit` issue. Both carry the `revert-culprit` label; once
  either exists for that culprit or `main-red` issue, later runs do nothing. It refuses to revert from a shallow history. It never arms or merges: Quality gates the revert like
  any PR. It runs in a GitHub Actions job, so no machine owns it; its state is the branch, PR and issue on GitHub.
  Offline tests: `RevertCulpritTests`, `RevertCulpritCommandTests` and `GitPushTests` (catalog suite `revert-culprit`).
  The internal native `RevertCulprit` evaluator has focused offline tests in
  `RevertCulpritTests`; missing evidence requests the next read, preserving green-main
  short-circuiting. It shares pure spell calculation with `RedMinutesCommand`.
  `agent-bridge-quality revert-culprit [--repository owner/repo] [--minutes 15] [--now TIME]`
  now orchestrates those reads and effects natively; the repository defaults to
  `GITHUB_REPOSITORY`, and time to UTC now. `GH_TOKEN` is required after deduplication,
  before proof reads or any write. Before fetching or changing the checkout, both effective
  `origin` fetch and push URLs (including Git URL rewrites) must name that GitHub repository;
  HTTPS and SSH forms, case differences and an optional `.git` suffix are accepted.
  `GitPush.Push` scopes authentication to the push
  child. Result strings and artifact bodies retain legacy attribution for parity.
  `RevertCulpritCommandTests` covers offline orchestration and effect refusals.
  `revert-culprit.yml` builds main's native source and invokes the command directly;
  the legacy script, fixture and CI fixture caller are retired. Workflow tests pin
  main-only checkout, history, permissions, concurrency and failure propagation.
- **Red minutes on main** (owner target, 2026-11-09): `agent-bridge-quality red-minutes --repository danswett/agent-bridge --text` prints how long
  main's CI was red over the last 24 h, the same way the main guardian counts it (a spell runs from a
  failed push run of `ci.yml` to the next success; cancelled and running runs say nothing). Target:
  p90 of red minutes per hour at most 10 over any rolling 24 h, mean at most 3, no single spell over
  30 minutes, and every spell gets a named cause. Stable historical ranges reuse cached ETags. The Quality Lead puts its one-line result in the 08:00 digest and
  in the weekly report. A failure that went green on a re-run is invisible to it, so it undercounts.
  For an acquired run snapshot, the native offline command is
  `agent-bridge-quality red-minutes --runs-file runs.json --now 2026-11-09T08:00:00Z --hours 24`.
  Offline JSON needs no GitHub/cache writes; `--text` adds Pacific details. Repository defaults: now, 24 hours, temp `red-minutes-cache.json`.
  Acquisition reads all retained main/push history, including old reruns, before a fixed `--now` creation cutoff; `--hours` does not limit reads.
  Stable creation ranges reuse ETags (including split pages); the 1,000-result cap splits ranges, never truncates. Override defaults with `--now`, `--hours`, `--cache-file`.
  Pages get at most 30 seconds within 10 minutes overall; incomplete history, low quota or failures yield no report/cache update or stale replay. Only six run fields are retained; atomic delete-sharing cache replacement prunes stale keys and preserves the previous snapshot on failure.
  The catalog's `red-minutes` suite and CI run `RedMinutesCommandTests`, replacing
  `quality/test-red-minutes.ps1`. The [pinned runs](../tests/fixtures/red-minutes/runs.json)
  at that clock and window reproduce every field in the
  [legacy JSON report](../tests/fixtures/red-minutes/expected.json): 170 red minutes,
  p90 30, mean 7.1, longest spell 120 and three spells. Hourly totals clip the
  pre-window spell while its listed duration remains 90 minutes.
  `quality/red-minutes.ps1` is retired; native revert shares `RedMinutesCommand`'s spell calculator.
  Main's CI runs finish in any order, so the native command drops a run that finished after a newer one (by `id`), as `revert-culprit` does.
- **CI speed on main** (#4104): `agent-bridge-quality ci-speed --repo OWNER/REPO [--runs 100] [--format summary] [--csv runs.csv]
  [--days-csv days.csv]` (or `--runs-file FILE --jobs-file FILE` offline; see [ci-speed.md](ci-speed.md)) measures, for the last N
  `ci.yml` push runs on main, the merge gate's wall time **from the run's created_at** (what a merger waits, queue included) and
  **from run_started_at** (labelled apart), the full run, the longest wait of a gate job for a runner, and the red rate per Pacific
  day (labelled with the year). The gate is the jobs matching `--gate-pattern` (default `product` and `quality-gate`, which joins
  plan/runner-pool/product/product-complete/HA/light-*, not app/installer), and the summary line names the gate jobs it matched. Cancelled
  and skipped runs and runs still going are left out of every median and counted apart, other conclusions are counted as "other",
  and red is the red-minutes rule. A median is the nearest-rank (lower) one, and an empty window says "no data". **Re-runs:** a
  re-run keeps its first created_at but restarts run_started_at, so its gate-from-created figure includes the earlier attempt and
  the first failed attempt is invisible to the red rate (it undercounts, like red-minutes); re-runs are counted on the line and in
  the CSV (attempt). `--format summary` prints one summary line (median and p90); JSON is the default. Read-only (GET only), and
  **it fails closed on the rate limit**: it reads `gh api rate_limit` (free) first and checks every response's `x-ratelimit-*`
  headers; a missing or invalid header or a budget at the 10 % floor stops it with an error and no partial report. Offline tests:
  `CiSpeedCommandTests` (goldens captured from the retired `quality/ci-speed.ps1`) and `CiSpeedCollectionTests`.

- **The win-arm64 waiver** (#2564, owner decision 2026-11-13; **made permanent by the owner on Nov 22**,
  [#2454](https://github.com/danswett/agent-bridge/issues/2454#issuecomment-7091772336), applying his
  Nov 18 tiered gating): both gates count a failed needed job as success when its only failures are
  `app (win-arm64)`, `app-installer (win-arm64)` or `product (windows-11-arm)`, matched exactly (no
  pattern), on main and PRs, and every other leg of that job succeeded. There is no switch and no
  expiry: `ARM64_WAIVER` and the date are ignored. A leftover `until:` or `switch:`
  in `merge-rule.yml`'s `arm64_waiver` block fails the config load (the block takes only `jobs`). The warning and
  summary identify each waived job and
  its run. `agent-bridge-quality arm64-waiver --needs FILE --jobs FILE --out FILE --summary FILE` reads the run's jobs fetched by `ci.yml`, because a matrix is
  one result in `needs`. Any API error, any other failed job (x64, `relay-image-sarif`, `pwa-e2e`,
  any `product (ubuntu-latest, N/4)` shard), and a cancelled, timed-out or skipped Arm64 leg waive nothing, in the
  merge rule and in `main_green` alike. The Arm64 jobs still run and stay red. On a release dispatch only, `product (windows-11-arm)`
  is also `continue-on-error`, so a release that shipped isn't a red run for the one leg both gates waive: the job stays red, a
  `waived leg failed` warning and summary line name it, and `product-shard-gate` (told by `PRODUCT_ARM_NONFATAL`) accepts that
  failed leg whether GitHub then calls `product` a failure or a success, and nothing else. The release train (`release=train`)
  does not run that leg: its whole ring is the two x64 systems, as a push's is (`CiPlanTests`). The daily ring's leg and both Arm64
  app legs still turn their run red. Since `full.yml` (R1) runs beside each main push rather than after its FAST run, a waived Arm64 flake never holds R1. This change does not touch
  release inputs: `publish-gate` requires the waiver-adjusted `app-gate` output, both gates'
  successes, both architectures' package artifacts and the Arm64 SBOM. A waived red Arm64 leg
  never substitutes for those artifacts. This is not proof of Arm64 runtime correctness or landing authorization.
  **Should win-arm64 gate publishing? Yes** (B3b, #3210): a release ships and signs both architectures
  whole. Producers now upload pristine inputs before self-tests so installers can overlap them;
  that upload is not evidence the tests passed. Publishing still requires the existing gates,
  both architectures' artifacts and the Arm64 SBOM. But one self-test flake (#2026) should not
  hold a release: the smallest safe change, proposed to Quality in the B3b PR, retries only that step,
  once, on win-arm64, with a warning naming #2026. `publish-gate` is unchanged. Two failures do not block: the job
  (`app (win-arm64)` or `app-installer (win-arm64)`) ends red, the permanent waiver above has `app-gate` count that as
  success, and the Arm64 package, which `app-pack` uploaded before the self-test ran, is published with its self-test failed
  twice whenever `publish-gate`'s other requirements hold.
  A crash can leave high contrast on, so the retry would skip the contrast transition: on CI,
  `build/app-self-test.ps1` records the setting before the first attempt, and a later attempt stops
  what is left of the app, puts the setting back and refuses to run if it cannot
  (`build/test-app-self-test-desktop.ps1`, fake boundaries).
  Offline test: `dotnet test tests/AgentBridge.Quality.Tests -c Release --filter FullyQualifiedName~Arm64WaiverTests`
  (catalog suite `quality-tool`, in `ci.yml product`). Only when a needed job fails, the gate restores from the package feeds and builds the native Quality tool without caching;
  [the signed-tool delivery follow-up](https://github.com/danswett/agent-bridge/issues/4983) replaces that build later.
- **The weekly report** (`weekly-report`, [weekly-report.yml](../.github/workflows/weekly-report.yml))
  is how the flake record gets read, so flakes are fixed rather than re-run. Every Monday at 08:00
  PT, `agent-bridge-quality report` reads the past 7 days from GitHub and the workflow comments it
  on the quality epic, #357, as short tables:
  1. **Flakes:** open `flaky` issues ranked by the hunt's failures this week, with their OSes and
     when last seen; new and fixed ones; `main`'s CI runs that went red, split into flakes (green
     on a rerun of the same commit) and those still red, with how many of those the next commit's
     run turned green (most likely flakes no one reran); and the 5 tests that failed most, from the
     logs of up to 30 failed CI test jobs (half `main`'s, half pull requests', newest first) and
     the hunt's tallies.
  2. **Throughput:** pull requests open, opened, merged and closed; the median and 90th
     percentile from open to merge and from ready to merge; those open more than 7 days.
  3. **Where open pull requests are stuck:** counted by the first item `merge-rule`'s description
     names (draft, held, Copilot review, independent review, a red check, CodeQL...), passing over
     a red `main`, which it names first on every one; then, for one `merge-rule` passed,
     conflicts, unresolved threads or a red `main`; and per head-branch
     prefix (`codex/`, `perf/`, `quality/`...), the open ones, how deep they stack, and their
     merges this week, to see whether pull requests per session and stack depth slow merging.
  4. **CI health:** the median wall time of the last 50 completed pull request runs of `ci.yml`,
     and their 3 slowest jobs.

  Its cost is bounded and printed at the end: a few paginated GraphQL queries and REST lists, a
  jobs list for each earlier attempt of a run rerun to green (every such `main` run, and up to 15
  pull requests'), and at most 30 job logs. Only the `post` job may write issues,
  only on `main`. A pull request that changes the reporter or the workflow runs it as a dry run,
  and `gh workflow run weekly-report.yml --ref <branch>` (a dry run by default, and always off
  `main`) does too: either writes the report to the job summary only, and
  `dotnet run --project tools/AgentBridge.Quality -c Release -- report` prints it locally.
- **Where results go:** artifacts per run. A `quality-data` orphan branch, written only by
  `main`'s and nightly runs, keeps the time series (coverage, durations, flakes, benchmarks,
  selection misses). It's rendered at `https://danswett.github.io/agent-bridge/quality/` by
  the existing Pages workflow. Generated data never lands in `main`, so it causes no churn.
  Owner decision (Nov 15, 2026, 13:07 PT): process dumps and other dump content must
  never be published as artifacts in this public repository; derived text, such as
  stack analysis, is allowed only if size-capped and scrubbed of paths and secret-like
  strings, while private channels require a separate owner decision.
  The existing cdb crash-analysis text for #2685 is the sole dated exception to the
  size-cap and scrubbing requirements, valid until the dump-hardening follow-up to
  #2683 merges or Nov 18, 2026, 00:00 PT, whichever is first.
- **Release-readiness report:** ring 4 generates one page per candidate. It lists each
  suite's last result on that build, the lab runs, the soak gate, perf against baseline, open
  `flaky` and `security` issues, and the manual checklists signed off. It's attached to the
  release and linked from docs/status.md.

### Triage a failed Windows test run: killed or crashed?

**Ask this first**, before reading a stack or rerunning. A test host the inactivity watchdog
killed and one that crashed both end in "Test host process crashed" and "the host process exited
unexpectedly". Read the failed job's log (drop `--allow-escape-sequences` on a `gh` that does not
know it):

```powershell
gh api --allow-escape-sequences repos/danswett/agent-bridge/actions/jobs/<job-id>/logs |
  Select-String -Pattern "Data collector 'Blame' message: The specified inactivity time", 'Test host process crashed', 'test running when the crash occurred', 'Unhandled exception' -Context 0,3
```

| The log holds | Answer | Next |
|---|---|---|
| The collector's own line, `Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed` (not those words inside a failed test's message) | **Killed.** No test in that host started or ended for 5 minutes. | The job's `killed by the inactivity watchdog ... last test running:` line names the test when one was in progress and says `unknown` when none was. With several stopped hosts, a name under `The test running when the crash occurred:` may be another host's. Fix the hang; a rerun only hides it. |
| `Test host process crashed` and no such line | **Crashed.** | Read `Unhandled exception` and the stack above it. The test named under the crash line was running; it may not be the cause. |
| Neither | **Neither.** | An ordinary failed test, a build error, or the step ran into its `timeout-minutes`. |

A killed project can still print `Passed!`, counting only the tests it finished. Every test
project has its own host, so one run can hold both a kill and a crash: account for each
`Test host process crashed`.

Without the log, ask the results files (`coverage-<os>`, into an empty folder), from a checkout:

```powershell
gh run download <run-id> -R danswett/agent-bridge -n coverage-windows-latest -D <empty folder>
dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll test-report --results <that folder>
```

It reads each TRX's run messages and, when any holds the collector's message, opens the report
with a "Killed by the inactivity watchdog" section: one line per such TRX, with the project when a
test there finished; a failed test that quotes the words is not one. No such section means no
readable TRX there holds it. A TRX lists finished tests only, and the blame
sequence log that names the hung one is not uploaded today (§4, the `product` job's diagnostics),
so the name reads `unknown`.

## 6. The lab: disposable machines

Today `build/rehearsal-azure-vmw.ps1` builds and drives two
Windows VMs well: idempotent, `az vm run-command` instead of SSH, snapshots, auto-shutdown,
one secret DPAPI-protected. The lab generalizes it rather than replacing it.

The contract agreed on #357 and #736 (ownership, v1 and v2 coverage, `result.json`, outcomes,
lifecycle, evidence) and what of it exists are in [lab/README.md](lab/README.md), which wins
where this section differs. Of the pieces below, only the nonexecuting provisioning and
runner-interface drafts exist (`quality/lab/provision.ps1` and `quality/lab/run.ps1`).
They plan only and refuse execution; neither produces scenario evidence or `result.json`.

- **`quality/lab/fleet.yml`:** the machines, by role. Each image is built once and
  snapshotted as S0; every run makes its own disk from S0 and deletes it after. v1 needs
  `win-x64` and native `win-arm64` only.

  | Role | Image | Used by |
  |---|---|---|
  | `win-x64` | Windows 11 x64 | E2E, agent drift, perf, rehearsal |
  | `win-arm64` | Windows 11 Arm64 (Azure Cobalt or Ampere) | E2E |
  | `win10` | Windows 10 22H2 x64 | Compatibility |
  | `linux-x64`, `linux-arm64` | Ubuntu 24.04 | Host E2E, agent drift |
  | `ha` | Disposable Home Assistant and Mosquitto | HA E2E and soak |
  | `perf` | A fixed-size VM kept only for benchmarks | §3.2 comparisons |
  | `macos` | See §9: hosted `macos-latest`, a self-hosted Mac mini, or EC2 Mac | macOS host and app E2E |
- **`quality/lab/run.ps1 -Subscription <id> -Role <r> -Build <artifact> -Scenario <s> -Relay <staging|ppe>`:**
  the current draft validates a pinned release digest and `nightly-v1` request, returns an
  unverified plan and always refuses `-Apply`; offline checks run in `lab-scripts`.
  The full runner remains unbuilt. It will make the run's VM from S0, install the build under test, run the
  scenario, collect artifacts (logs, transcripts, Hyperloop recordings), then delete the VM.
  The subscription and relay are always named, never defaulted; arbitrary relay URLs are
  refused. It runs from a workflow
  through OIDC, like `relay.yml`, with a `lab` environment and its own principal scoped to
  `rg-agent-bridge-lab` only. Nothing in it can reach the owner's machines, Home Assistant or
  broker.
- **Held nightly gate:** `agent-bridge-quality lab-nightly-gate --root <checkout>
  --relay <staging|ppe> --event-name <schedule|workflow_dispatch> --ref refs/heads/main
  --repository danswett/agent-bridge --github-run-id <id> --run-attempt 1 [--cut v0.1.N]`
  observes dependency presence and refuses every run with exit 1; all ten prerequisites
  remain unmet in `LabNightlyGateCommand.cs`. The workflow builds the native Quality tool
  before calling it, restoring only the exact hosted `product` package cache saved by main
  into `${{ runner.temp }}/nuget-packages`, also the build's `NUGET_PACKAGES` directory.
  Contents-only permissions are unchanged. It writes neither `cleared` nor `run-id`,
  matching the held refusal path;
  activation and a success/RunId contract require a separate reviewed change. Native guard
  and workflow-output tests are `LabNightlyGateCommandTests` in `quality-tool`;
  `lab-nightly` retains the offline verdict and downstream workflow-fence checks.
  The verdict job uses `lab-nightly-gate --verdict` (see `--help`) to read only both roles'
  result.json files, emitting JSON and exit 0 only for pass; fail/invalid exit 1, bad inputs
  exit 2 without a verdict. It grants no execution clearance and ignores audio reports.
- **Accounts:** for v1, `Slipgates-lab-bot`, a dedicated, revocable GitHub account that is
  never the owner's identity, which the owner alone signs in to the relay by GitHub device
  flow on each fresh VM in every run, not on a golden image (owner decision B3, its
  credential plan superseded by Trust's choice A,
  [lab/README.md §8](lab/README.md#8-outcomes-retries-and-credentials)). No GitHub token for
  it is a `lab` environment or vault secret. S0 stays credential-free; the run's signed-in
  disk is deleted at run end or by the independent sweeper after expiry, never snapshotted
  or retained between runs. Nightly authenticated runs need the owner each time; a missing
  sign-in makes the run invalid, not a pass. For v2, test accounts for each agent, with
  per-agent caps (the soak already caps Codex). No credential is ever printed, as AGENTS.md
  requires.
- **Cost guard:** trusted inventory, independent sweeper, and cost and age fences (SRE). Every run deletes its
  resources in a `finally`, but that is best effort, so a durable sweeper deletes run-owned
  resources past their expiry (at most 4 hours) before any run may start, by exact name from
  the inventory each run is registered in before its first create
  ([lab/README.md §4](lab/README.md#4-machines-and-their-lifecycle)).
- **iOS:** the simulator on macOS runners for XCUITest. Real-device runs are the owner's
  iPhone and a checklist (`pwa-iphone`). A device cloud only if the owner wants one (§9).

## 7. Release channels and promotion

Today every merge to `main` reaches real machines within about 30 minutes, so nothing after
the PR gate can stop a regression. The rings only protect users if releases pass through them:

| Channel | Gets | Promoted when | Who runs it |
|---|---|---|---|
| `dev` | Every merge to `main` (today's behaviour) | Ring 2 green | Lab VMs, and any machine opted in |
| `beta` | The newest `dev` build with a green ring 3 | Nightly, automatically | The owner's migrated machines |
| `stable` | A `beta` build with ring 4 signed off | By the owner | Everyone else, including the publication writer once migrated |

Fleet membership comes only from the relay roster. These channel audiences are
not a hardcoded fleet list.

Velopack channels already exist per architecture (`build/app-channels.ps1`). Promotion
re-publishes the same bytes into the next channel's feed, with the same digest; it never
rebuilds. A bad build is stopped by not promoting it, and rolled back by promoting the
previous one. The relay promotes the staging-tested digest automatically, with production smoke
and same-job recovery on failure ([runbook](../docs/relay-deploy.md)); no per-deploy person approval.
The app-channel promotions proposed in this section remain separate.

## 8. The plan, in phases

Each phase is a few PRs, and each PR leaves CI green and useful on its own.

**Phase 0: see what we have (week 1)**
1. This folder: the plan and the catalog (this PR).
2. Coverage and timing collected on every run; only rebuilt public diagnostics are uploaded
   from known runner pools (§5; no coverage gates). A first coverage-floor and duration baseline.
3. CodeQL, dependency review, secret scanning with push protection, and gitleaks as an
   opt-in pre-commit hook.
4. `Category` traits on the process-level tests in Host.Delivery and Hooks.

**Phase 1: the inner loop and the PR gate (weeks 2–3)**
1. The selector (`tools/AgentBridge.Quality`) with its tests: graph walk, triggers, fail-safe, explain.
2. `quality/run.ps1` for ring 0.
3. `ci.yml` restructured: `plan`, then selected jobs, then `quality-gate` (#436), with
   `docs-links` (lychee, offline, advisory). Then branch protection moved to `quality-gate`
   alone, once the owner agrees.
4. The catalog completeness check, and diff coverage (advisory).
5. axe in the PWA's Playwright specs, with keyboard-only and reduced-motion specs.
6. actionlint and zizmor on workflows; PSRule on `infra/`.

**Phase 2: main, Apple and the slow kinds (weeks 3–5)**
1. Apple: `apple-core` and `apple-build` on `macos-latest`, once the `apple/` package lands
   on `main`. Coordinate with the contributor on the `codex/apple-*` branches; don't touch
   their branches.
2. `mac-host`: the .NET solution on macOS, including the ManagedTmux tests.
3. `app-upgrade` (delta from N-1), WinUI UIA suite, Axe.Windows, Trivy, SBOM and provenance.
4. `bench-micro` and `perf-hook` recording numbers; `quality-data` branch and the Pages report.
5. Shared protocol vectors run by C#, the PWA and Swift.
6. Threat and invariant traits, and the generated traceability table.

**Phase 3: the lab and nightly (weeks 5–8)**

State (2026-11-04): the lab's contract is agreed and written down
([lab/README.md](lab/README.md)); Engineering owns the runner and scenarios in items 1,
2 and 4. SRE owns the fleet, images, lab environment, PPE, cut and promotion they feed
(#590, #451). Built: the nightly flake hunt (item 6, #509). Partial: a
draft of item 1's provisioning step that refuses to apply, checked against a stand-in `az`
(`lab-scripts`). Unbuilt: the rest of items 1–5.
What blocks the first run is listed in [lab/README.md §10](lab/README.md#10-before-anything-runs).

1. `quality/lab/`: fleet, `run.ps1` and the `lab` OIDC environment, starting from the
   rehearsal scripts. Add Linux, Arm64 and Windows 10.
2. Simulated agents (`tests/AgentBridge.AgentSim`) and `lab-e2e-simulated` on every OS.
3. `agent-drift` nightly.
4. `lab-e2e-agents`: a scenario runner for the real agents on test accounts.
5. `perf-host` corpus replay and `perf-relay-load` on staging; `relay-dast`; fuzz targets.
6. The flake record (the nightly flake hunt, done in #509, read each Monday in the weekly
   report on #357) and the selection-miss report.

**Phase 4: releases (weeks 8–10)**

State (2026-11-04): promotion is unbuilt. SRE owns the cut, freeze and promotion (Dev to Beta,
#451) and PPE (#590). Lab results count toward Beta1 only as v2 ([lab/README.md §3](lab/README.md#3-coverage)).

1. `dev`, `beta` and `stable` channels with promotion by digest. Migrated machines move to
   `beta` with the owner.
2. The release-readiness report, and the iPhone and screen-reader checklists.
3. Ring 4 before a `stable` promotion or a relay production deploy.
4. Gates flipped from advisory to required one at a time (diff coverage, perf, axe), each
   after a clean fortnight.

**Done looks like:**
- A typical change gets an answer in under a minute locally and under 15 minutes on its PR.
- Every merge is checked on every platform before any machine takes it.
- Every night, clean machines run the installed product end to end, on every OS, with real
  agents.
- No build reaches `stable` without the rings' evidence on one page.

## 9. Decisions for the owner

1. **Channels (§7).** Should migrated machines move from "every merge" to `beta`? It's the
   only way the later rings can protect them. It also slows how fast a fix reaches them, by
   up to a day, unless promoted by hand.
2. **macOS hardware.** Hosted `macos-latest` covers builds, unit tests and the simulator, but
   has no Secure Enclave access for a signed app and no persistent agent sign-in. Options:
   - a self-hosted Mac mini runner (the existing Mac is a production machine and shouldn't
     be one);
   - EC2 Mac (24-hour minimum allocation).
3. **Agent test accounts.** Separate GitHub, Anthropic and OpenAI accounts and allowances for
   the lab, so nightly runs never spend the owner's.
4. **Third-party services.** Everything above can stay within GitHub and Azure. Codecov, a
   device cloud (BrowserStack, for iPhone Safari) and Lighthouse CI's server are optional.
   Each would see code or results from a public repository, which is fine for code but
   worth a decision for anything with tokens.
5. **Required checks.** Decided 2026-11-03 (#357, #452): `main` requires `quality-gate`, then
   also `merge-rule`, which holds the rest of the merge rule and CodeQL (§4.9), through a
   ruleset with no bypass, and sessions use auto-merge, on since 2026-11-04 00:50 PT now that the
   merge-rule App posts `merge-rule` (§4.9). Open: when each advisory gate (diff
   coverage, axe, perf) becomes required.
6. **Lab budget.** Decided 2026-11-04 (#357 B1): $75 a month for `rg-agent-bridge-lab`, with
   both Windows roles nightly. Execution and spend are not yet authorized
   ([lab/README.md §10](lab/README.md#10-before-anything-runs)).
