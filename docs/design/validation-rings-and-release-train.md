# Validation rings and a release train apart from merge CI

Status: Proposed, Dec 11 2026; owner rulings Dec 11: (a) to (d) decided (see
[Decisions](#6-decisions-for-the-owner)). Design only: it changes no workflow, setting or release.
Sensitive: the merge gate and the release path; each slice needs two distinct-family receipts
(`quality/README.md:825-833`). **[decision]** and **[prototype]** mark what is not settled here (§8).

Part of #6331, #2225, #4104 (S2), #2567, #6369 and #451. Citations at `origin/main` 355cb4828, Dec 11 PT. Figures come
from the Dec 11 CI audit (7 main push runs, 11:10 AM to 2:27 PM PT) and a release-pipeline read (the last 20 releases
and 7 days of tags). The samples are small. *(est)* marks an estimate, not a measurement.

Owner direction, Dec 11 PT: "CI speed prioritized... Main needs to stay green and merge fast" (2:53 PM); "multiple
validation rings... with app releases separated out. We release updates too fast right now" (3:02 PM).

## 1. Problem, measured

- **Main push to `main_green` takes about 41 min p50.** A push waits a median 12.9 min for `plan`, then the required
  set takes 28.5 min (n=6). `ci-main` (`ci.yml:43-45`) makes each push wait for the whole previous run, including
  installers, sign, publish and attest, which gate nothing. Windows x64 shard 4/4 binds at 25.0 min p50; its remainder
  holds 65% of test methods because `quality/test-shards.json` dates from Nov 24. (Since Dec 12 Windows x64 runs nine shards of
  `quality/test-shards-windows.json`; Linux keeps four.)
- **Releases run at about 17 to 21 a day** (20 in 28.4 h; about 23% of merges head one), each a full-package download
  that "Install between turns" machines install (`docs/app-windows.md:860-880`).
- **Some releases carry nothing shipped.** v0.1.12891 changed only CI and quality files, but any `ci.yml` diff forces
  the app jobs (`PlanCommand.cs:66-68`), and a green app job publishes (`ci.yml:1397-1400`): 1 of the last 10.
- **Merge to published takes about 45 min p50** (n=20); #6369, ruled c1, asks for merge to *validated* under 15.
  **Flakes are Windows ones** (58 Arm64, 42 Windows x64 and 1 Ubuntu of 100 sampled; three classes hold 39).
- **The decided split is half built** (S2, Nov 23, #4104; `quality/README.md:1412-1463`). `app-full.yml` is uncalled
  and x64-only (`app-full.yml:3`). The train (#2225) is unbuilt (`docs/app-windows.md:1602-1608`).

## 2. The rings

Each ring is a separate stage with one job: R0 fast feedback, each later ring a confidence level gating one promotion,
never a merge. R0 is README §2's ring 1; R1 and R2 split its ring 2; R3 and R4 are its rings 3 and 4. Draft PRs keep
the ring-0 fast ring (`quality/README.md:227-243`). With `AB_CI_TEST_AFTER_REVIEW` on, a ready PR keeps the fast ring
too, until both review receipts are on its head; `ci-after-review.yml` then re-runs CI in full.

| Ring | Job | Runs | Target | Its green makes a commit |
|---|---|---|---|---|
| R0 merge gate | Fast feedback | Every PR push; every main push (`ci.yml`) | ≤5 min p50 (#6331) | Mergeable; on main, `main_green` |
| R1 post-merge | Build the release bytes and test them | Every main push, beside its R0 run (`full.yml`; owner ruling A, Dec 13) | ≤25 min now; 10-15 with §6 (c)'s levers | A dev release candidate, with R0 green |
| R2 daily | R2-cert: certify a dev release. R2-drift: whole ring on main | Daily, 4:17 AM PST | not set | Eligible for beta (R2-cert only) |
| R3, R4 | Lab, PPE, ring 4 sign-off | README §6-8 | unchanged | Eligible for stable |

### R0, the PR and merge gate (required)

- **plan** runs the selector with a cached tool build (B6). On main its base becomes the last covered green R0 run.
  The release-debt term (`ci.yml:257-277`) leaves, because releasing becomes the train's.
- **Ubuntu product tests, in process.** Affected suites run with ring 0's filter, which excludes `Process`, `Network`
  and `HomeAssistantIntegration` (`RingCommand.cs:12`). Stage C runs them on 6 shards and updates the five four-shard
  pins with fixtures: `quality/pages-jobs.json`, `PagesCandidateCommand.cs:60-66`, `MergeRuleCommand.cs:1277-1278`,
  `PrResultCi.cs:15` and `CiPlan.cs:565`. Whether Pages then also requires R1's Process and Network legs is Quality's
  call **[decision]**.
- **Security-sensitive suites whole**; the typed-delivery contract is never negated. **light** (split, B11) and
  **ha-integration** when affected. **app-pack (win-x64) as a compile only** when the app is affected.
- Everything else leaves only with **Quality's recorded approval per suite**, against enumerated case lists
  (`docs/ci-test-load-audit.md:222-275`), in the audit's stages: A (≈22 to 28 min, no test moves), B (≈10 to 12), C
  (≈5 to 7) *(est)*. **No required test leaves R0 before post-merge recovery (§4.1) merges with its fixtures.** Stage
  B decides whether affected PRs keep Windows legs; any check holds a head (`quality/merge-rule.yml:90-95`).

### R1, post-merge continuous (FULL)

**Admission (owner ruling A, Dec 13, for §6 (c)).** `full.yml` runs for every push to `main`, at once, beside that push's R0
run, one at a time in a shared queued group that never cancels (a push `main` has moved past when its turn comes cancels itself; the newer push's run validates it). A commit is validated when both are green; every consumer reads R0's
result as well as R1's. Measured Dec 13 (`Chief\builder-status\CI-SPEED-20261213.txt`): with R1 following the whole CI run,
merge to validated was p50 34.5 min even with R1 at 8; R0's run alone was p50 27. The trigger names the pushed commit only when
an R0 push run exists for exactly it, and takes its number for the version. The plan below, written for R1 after R0, is
superseded for admission; the tested-SHA binding is moot, since a push's run tests its own `head_sha`.

*Superseded admission plan (R1 after R0):* `full.yml` followed each green R0 main push and cancelled by arrival.
Coalescing alone is not enough: GitHub replaces the pending run by arrival, not ancestry, and a
FAST re-run keeps its own group (`ci.yml:44`), so a late completion for an older SHA could replace a newer pending R1
run. Three parts fix this:
1. **Never cancel a running R1.** `cancel-in-progress: false`, one pending.
2. **Commit-aware trigger.** Whatever woke it, the `trigger` job picks, through the API, the newest main SHA (the tip
   or an ancestor) with a green R0 push run and no R1 run, and exports it with its FAST run ID and number. A late,
   older arrival tests that SHA or exits "nothing new".
3. **Reconciliation sweep.** A native `full-reconcile` runs every 15 min and dispatches `full.yml` on main when the
   tip is R0-green with no R1 run. Dispatch carries no SHA (`full.yml:16-17`), so an R0-red tip waits for the next
   green one. Coverage is cumulative: delayed, never lost.

**Authenticated tested-SHA binding [prototype].** A `workflow_run` run's `head_sha` can be newer than the commit it
tested (`quality/README.md:1484-1489`), and commit-aware selection makes that routine. Today `release-full-run` finds
R1 by `head_sha` (`ReleaseFullRunCommand.cs:40`), and Pages requires each FULL job's `head_sha` to equal the candidate
(`PagesCandidateCommand.cs:79-88`). The equality is replaced, not dropped:
- Before any checkout, the `trigger` job uploads a `full-tested` artifact (tested SHA, FAST run ID and number, FULL
  run ID). Artifact names are unique per run, and `FullLane.Check` already forces every checkout to the trigger's SHA.
- A consumer accepts a FULL job for candidate C only from a **trusted run** (this repository,
  `.github/workflows/full.yml`, `workflow_run` or `workflow_dispatch`, branch `main`, completed) whose `full-tested`
  names C, with C equal to or preceding the run's `head_sha` and every job's `head_sha` equal to the run's. Without
  the artifact, exact equality.
- **Order.** Slice 8a ships the binding backward-compatibly (tested SHA still equal to `head_sha`). Pages,
  `release-full-run` (and its pinned shape), the train's selector and `quality/test-pages-workflow.ps1:196` accept an
  exact match **or** a valid binding, with fixtures where the two SHAs differ (accepted with a matching binding;
  refused when it is missing, names another SHA or is untrusted). Slice 8b adds commit-aware selection behind
  `FULL_COMMIT_AWARE`, off until 8a's acceptance (one real `workflow_run` and one dispatch, read by a person) passes.

**Jobs.** Windows x64 product (stage B), Process, Network and HA legs (stage C), `app-full.yml`'s x64 build, self-test
and installer **plus an Arm64 pack and SBOM it lacks today**, the spikes, the PWA and `full-gate`. Bytes are built once
as `0.1.<FAST run number>` (`app-full.yml:55`) with `ci.yml:952`'s SDK pin (`app-full.yml:77` floats `10.0.x`). The
publish folder and installer input keep 1 day (`app-full.yml:101-105`, `:115-118`), packages and SBOMs 30
(`:129-139`): the train runs within a day, or the input keeps 7 days as #2225 assumed.

**R1 green** means `full-gate`, the x64 self-test, pack, installer and SBOM passed, and the Arm64 pack and SBOM exist;
running the app on Arm64 stays waived but recorded (#2454). Red never blocks merging (§4.1). Today's estimate is ≤25
min (Windows product about 19 after B1; app chain about 15); §6 (c) targets 10-15.

### R2, daily: two separate jobs

- **R2-cert** (new workflow, based on `beta-acceptance.yml:1-9`). Daily, it installs the newest uncertified dev
  release's **published bytes** on clean x64 and Arm64 runners, digest-checked, runs the installed-app self-test, and
  runs the whole product suite at that release tag's commit on every OS (a computed tag, never typed input). Green
  makes it eligible for beta. The whole `ci.yml` ring at a non-tip commit needs `workflow_call` or a reduced set
  **[prototype]**.
- **R2-drift** (#2567, on main since #6879): `ci.yml`'s `17 12 * * *` schedule (`:28-29`) runs the whole ring on
  main's tip with `ring-drift` (`:2098`) for runner and SDK drift; red posts to #6020. It certifies nothing.

## 3. Releases apart from CI: the release train (#2225)

### 3.1 What leaves `ci.yml`

`publish-gate`, `sign`, `publish` with the Beta manifest, and `attest` (`ci.yml:1378-1706`) move to the train;
installers (`:1269`) and self-tests to R1. `publish-pending` retires (it hard-codes `ci.yml`,
`PublishPendingCommand.cs:10`, `:60-61`). `critical-release` (`ci.yml:11-24`) becomes the fix lane. The package is
split into App and Host (§3.9, decided).

### 3.2 The train

`.github/workflows/release-train.yml` runs hourly and by `workflow_dispatch`, one run at a time. Its logic is native
C# in `tools/AgentBridge.Quality`; `build/select-release-commit.ps1` (243 lines) and its fixtures (222) are ported,
then deleted, and no `.ps1` is added. `build/publish-prerelease.ps1` still publishes until a later port, from a
checkout of **main's tip**, never the candidate's (as `ci.yml:1591` does), in `publish-prerelease`
(`ci.yml:1571-1575`).

1. **select**: the newest R1-green candidate under the selector's rules (`docs/app-windows.md:1619-1650`): relied-on
   parents green, follows the latest release, version above every release, artifacts unexpired. New rules: the
   meaningful-change gate (§3.6) and the train window (§3.7).
2. **verify**, per architecture: download R1's bytes and check them with the installer-input checks. x64 is installed
   and self-tested, strictly. Arm64 is recorded (`docs/app-windows.md:1658-1666`). When R1's x64 installer job tested
   the same digests, verify reuses that result instead of re-installing (in scope, §6 c; Quality approves the trust).
3. **sign** moves from `ci.yml`. Until then, the train refuses to run when `APP_SIGNING` is set
   (`build/select-release-commit.ps1:180-185`). Signing re-packs (`-PackOnly`), so signed digests differ from R1's.
4. **stage**, then **expose** through §3.4. `-MainHead` is main's tip **read under the lock**, not the chosen SHA,
   which would make `publish-prerelease.ps1:234-243`'s ancestry check vacuous.
5. **attest** and **provenance** (§3.3), the **Beta manifest** (§3.8), the **halt policy** (§3.4) and the CDN **purge**.
6. **summary**: the commit, the R0, R1 and train run IDs, waived Arm64 results and skip reasons. **dry_run** stops
   before publishing; a green dry run and one real release read by a person precede removing `ci.yml`'s `publish`.

### 3.3 Artifacts and provenance

| Item | Produced by | Name | Train reads it by |
|---|---|---|---|
| Version | R0 main push run (`ci.yml:52`) | `0.1.<run number>` | the R0 run ID the R1 trigger recorded |
| Packages | R1, `app-full.yml:127-132` (Arm64: to add) | `full-app-<rid>-<version>` | cross-run download: R1 run ID, `actions: read` |
| SBOMs | R1, `app-full.yml:133-139` (Arm64: to add) | `full-sbom-<rid>-<version>` | the same; today `attest` expects `sbom-*` from its own run (`ci.yml:1687-1705`) |
| Installer input | R1, `app-full.yml:113-118` | `full-installer-input-<rid>-<version>` | the same |
| Published assets | the train's publish | release assets; deltas may be rebuilt (`ci.yml:1651-1654`) | `gh release download` |

Build provenance names the workflow that calls `attest` as the builder, so the train must not attest bytes R1 built.
R1 attests the build provenance of its packages under its own identity; the train attests the published assets
(including rebuilt deltas and signed bytes) and the SBOMs, with a release predicate binding the tag, SHA, R0 run, R1
run and each digest. How `gh attestation verify --signer-workflow` treats a reusable `app-full.yml` needs a prototype
**[prototype]**. `lab-release-verify.yml` expects "ci.yml's attestation, a push to main" (`:9-10`, `:56`); a draft
today, it moves to the new identities in slice 15, before train releases are enabled (slice 17).

### 3.4 Halt policy

`publish-prerelease.ps1` uploads `ops/halts.json` from its own checkout (`:71-73`, `:400`); `halts-upload.yml`
replaces it on the newest non-draft release (`:49-73`) in group `halts-upload` (`:11-12`); clients read the newest 10
releases (`HaltPolicy.cs:20-22`). A release from an older candidate checkout could expose an older policy, and during
migration `ci.yml`'s publish and the train both publish. So **both publishers** use **one exposure protocol**, a
native `release-expose` command:
1. **Stage.** Each publisher uploads and checks its release **as a draft only**, under `publish-prerelease`:
   `publish-prerelease.ps1` up to its exposure `PATCH` (`:446-447`), split by a `-StageOnly` switch (an edit, not a
   new file) or the native port. CI's legacy `publish` changes the same way (slice 16a).
2. **Expose, in one group,** `release-exposure` (`cancel-in-progress: false`, `queue: max`), shared by CI's publish,
   the train and `halts-upload.yml` (moved from `halts-upload`). Under the lock it re-reads main's tip and the
   published releases and requires: a version above every published one; a commit following the latest release's and
   equal to or preceding main's tip; and the publisher's rule (CI's 15-minute spacing, the train's window, or a
   recorded critical, fix or force reason). Only then does it read `ops/halts.json` at main's tip, validate it, upload
   it to the draft and set `draft: false`, with no other exposure or policy write in between.
3. **Superseded or deferred.** A draft failing version or ancestry is never exposed: it is deleted, or left for the
   leftover-draft cleanup (`publish-prerelease.ps1:376`), with the reason. One failing only spacing or the window
   waits. A `halts-upload` run falls wholly before an exposure (which reads its newer tip) or wholly after (it
   replaces the asset on the now-newest release). Re-applying the policy after exposure is recovery only.
4. **Fixtures.** CI exposes a newer version between the train's staging and exposure (the train refuses and cleans
   up); CI tries an older draft after a train exposure; a policy commit lands mid-flight (the new policy ships); the
   window is still closed (the draft waits); main was rewritten past the staged commit (refused).

### 3.5 Version monotonicity

The version stays `0.1.<R0 main push run number>`, never another workflow's count; `ci.yml` keeps its name, since
renaming restarts the count (`docs/app-windows.md:1399-1402`). `publish-prerelease.ps1` refuses a version already out,
an older one, or a non-descendant commit (`:1514-1518`); a descendant numbered lower (#938) waits for the next.

### 3.6 The meaningful-change gate

A candidate X releases only if the diff from the latest release's commit L to X changes a **byte-affecting input**:
the triggers and build closures of `app-package` and `app-package-host` (`quality/catalog.yml:835-873`), including
`build/pack-app.ps1` and `build/publish-prerelease.ps1`; the `AppInputs` (`PlanCommand.cs:21`); or the **effective
build configuration** of each packaging job (`app-pack`, `sign`, the train's `publish`; `app` and `sign` in
`app-full.yml`). That configuration is the workflow-level `env` and `defaults`; the job's `env`, `defaults`,
`runs-on`, `container`, matrix values and caller `with:` inputs; each step's `uses`, `with`, `env`, `shell`,
`working-directory` and `run` (for example the SDK pin, `ci.yml:952`; vpk, `ci.yml:977`; the `pack-app.ps1` call,
`ci.yml:994`; the release-host build, `ci.yml:1014`); and, **transitively**, every referenced `./.github/actions/...`
directory (`install-trivy` at `ci.yml:1051` and `app-full.yml:122`). A difference is byte-affecting unless confined to
a step or action the catalog classifies **validation-only** (`install-trivy` scans, it does not build); anything
unclassified, renamed or missing counts, so the gate fails toward releasing, and the catalog check fails an
unclassified new step. Runner-image drift is outside any diff (R2-drift). `PlanCommand.cs:66-68` splits into "test
packaging", which R1 reads, and this release predicate.

**Force release.** A `force-release` dispatch with a required reason, open only to Quality, as `critical-release` is
today, publishes the newest R1-green candidate past the gate; the reason goes in the notes and the summary.

**Fixtures:** releases for a `Directory.Packages.props` bump, a `build/pack-app.ps1` change, a workflow-only shipping
fix (the vpk version in `app-full.yml`), a job-level `env` change in `app-pack`, a change in a local action a
packaging step references (or one that action references), and an unclassified new step. No release for docs-only,
CI-only (v0.1.12891's diff replayed), relay-only, tests-only, or a classified validation-only action.

`app-package-host` covers nearly all of `src/` outside the relay, so this gate removes only empty releases; cadence
cuts the volume. A digest comparison of published bytes needs deterministic builds and is a later option.

### 3.7 Cadence and the fix lane

| Channel | Publishes | From |
|---|---|---|
| dev pre-release | At most one per 4-hour train window (decided, §6 a). The hourly train publishes once the newest release is a window old | The newest R1-green candidate passing §3.6 |
| beta | Daily | The release R2-cert certified (§3.8) |
| stable | The owner | Ring 4; unbuilt |
| fix lane | On a Quality dispatch with a reason; skips the window | A fix-ready candidate (below) |

The window replaces the 15-minute spacing (`ReleaseSpacingCommand.cs:70`, `PublishPendingCommand.cs:107`,
`build/publish-prerelease.ps1:15-16`). That re-rules the owner's Nov 23 decision (`docs/app-windows.md:1428-1446`).

**Fix-ready predicate (separate, approved per use).** The normal selector requires `full-gate`; the fix lane takes an
explicit weaker mode: R0 green plus R1's x64 pack, SBOM, self-test and installer and the Arm64 pack and SBOM. Quality
approves each use. A fix dispatch starts R1 for main's tip in a per-SHA group, outside the coalescing queue.

**Fix-lane latency, merge to published** *(est)*: R0's main run 5 (target; today about 28 plus up to 13 queued), the
R1 app chain 15 (pack 5, then installer 10 beside the self-test), train verify 10 (like app-installer's 9.6), and
publish, attest and purge 5: **≈35 min before queues and signing** (unmeasured while off). Reusing R1's installer
result for identical digests gives ≈25. Sharding the self-test does not shorten the installer, the remaining
bottleneck; §6 (c) puts the levers toward 10-15 min R1 in scope now, none publishing before the installed self-test.

### 3.8 Beta: channel, download manifest, discovery and notes

- **Promotion** marks the certified release not pre-release: same tag, assets and digests, no rebuild. Copies with
  "Include pre-releases" off take only such releases (`docs/app-windows.md:860-866`); pruning never deletes them
  (`:1520-1522`).
- **Discovery [prototype; client change].** The updater and relay read only the first 10 releases
  (`ReleaseDiscovery.cs:51-52`, `:141`; `ReleaseHintWatcher.cs:10`), so more than 10 dev releases after a beta (fix
  bursts, missed R2-cert days) hide it from pre-releases-off clients. Proposed: they also read `releases/latest` (the
  newest non-pre-release) through a relay CDN route, tested with more than 10 intervening dev releases.
- **Download manifest.** `release-manifest` refuses a non-pre-release (`ReleaseManifestCommand.cs:94`). The site picks
  the highest complete version, including pre-releases (`docs/beta-release-manifest.md:98-103`); how it treats a
  promoted release **needs verification**. The **public download** keeps today's rule until decision (b) moves it. The
  **certified beta** gets a `--channel beta` mode accepting a promoted release; promotion regenerates and re-uploads
  its manifest with `--clobber`, so a rerun repairs it.
- **Notes.** Package notes stay immutable (the dev increment). Promotion appends a cumulative "Since the previous
  beta" section to the release body, gathered by `release-notes`. In-app cumulative notes are a later client change.

### 3.9 Separate App and Host packages (decided, §6 d)

Today one package, `AgentBridgeApp` (`build/app-channels.ps1`), publishes Host, HostLauncher, Injector, Hook and App
into one `current` folder at one version (`build/pack-app.ps1:84-88`), with `AgentBridge.exe` as its entry point
(`:166`), and `Update.exe` replaces it whole. The split touches `build/**` packaging, the updater in
`src/AgentBridge.App*` and `src/AgentBridge.Host/HostUpdates.cs`, and `docs/protocol/v1-update.md`: **the LANE-UPDATES
lane, cross-lane; coordinate with Eng and LANE-UPDATES before building.**

- **Boundary.** **Host package:** `AgentBridge.Host`, `HostLauncher` (hostw), `Injector` and `Hook`; the launcher
  restarts with the host, which serves Hook's copy and drives the Injector per call
  (`docs/design/no-restart-update-architecture.md` §6). **App package:** `AgentBridge.App`, App.Core and
  FeedbackEnvelope. Shared libraries (Protocol, Local, Transport, Roster, AgentEnvelope, Host.Core) ship in both.
- **Packs, channels, versions.** The App keeps `AgentBridgeApp`, channels `win` and `win-arm64` (installed copies find
  updates by them, `build/app-channels.ps1`) and tags `v0.1.N`. The Host gets `AgentBridgeHost` in
  `%LOCALAPPDATA%\AgentBridgeHost` (never the shared data root `%LOCALAPPDATA%\AgentBridge`), channels `host-win` and
  `host-win-arm64`, entry point `agent-bridge-hostw.exe` and tags `host-v0.1.N`. Each is `0.1.<FAST run number>` of
  its commit; §3.4's checks, pruning, `HaltPolicy.cs:20-22` and `halts-upload.yml` work per component.

**Host lifecycle owner.** Today the Host's updater (`src/AgentBridge.Host/HostUpdates.cs:23`) finds the App's install
via the default locator and restarts `AgentBridge.exe --background --profile` (`:158`, `:173`); `HealHostAsync` only
restarts installed files (`AutoUpdater.cs:855`); the App starts hostw from its own folder (`HostManager.cs:22`). Then:
- **The Host owns automatic Host updates**, headless, as the no-restart design's U7 plans. Its locator is the Host
  install's (`%LOCALAPPDATA%\AgentBridgeHost`, its own `packages` folder), and an apply restarts
  `agent-bridge-hostw.exe serve --profile <profile>` for each profile that was running, never the App: the launcher
  forwards its arguments and the host reads the first as the command (`src/AgentBridge.Host/Program.cs:110-111`), as
  `HostManager.ServeArguments` already passes (`HostManager.cs:25`). The App's
  `AutoUpdater` owns App updates and the bootstrap below; Settings' buttons ask the Host over the pipe.
- **Host path resolution.** `HostManager.LauncherExe` resolves hostw through a locator: the Host install's `current`
  when installed and healthy, else the App's bundled copy.
- **Recovery.** A Host failing health rolls back to its previous package (U5 where slots exist, else a re-apply of the
  retained previous `host-v` package) **[prototype]**; `HealHostAsync` restarts whichever host the locator picked.
- **Acceptance:** a host-only update with the App unchanged: hostw restarts for every profile, sessions re-adopt with
  the same ids, the App reconnects without restarting. A fixture first, then a fleet VM.

**Entry points and uninstall.** The App keeps its HKCU Run entry `AgentBridgeApp` (`--background`,
`Platform.cs:243-265`) and its preference. The Host package owns the logon task (written by `HostManager` today,
`HostManager.cs:28`, `:575`) and the `agent-bridge-host` PATH entry (App install hooks today,
`src/AgentBridge.App/Program.cs:44-45`). Each uninstall removes only what its package owns, never the shared data root.

**Compatibility, aligned with `no-restart-update-architecture.md` §4-5.** `VersionSkewHeal.Decide` treats any
difference as skew (`VersionSkewHeal.cs:33`); after the split, skew means *incompatible*. The pipe hello carries an
integer contract (a legacy hello without one is contract 0) and a Host declares the range it serves. Activation needs
the candidate and the retained rollback Host to serve **every running App, every leased App generation and the
last-healthy App**, else it defers. Hosts serve contract 0 until no legacy App remains. The train refuses a Host
dropping a contract any App in a channel needs, and an App needing one no Host in its channel serves.

**Per-component train decision.** §3.6's gate runs per closure over the full project graph, linked files included
(`ProjectGraph.cs:6`, `:78-86`). `AgentBridge.App.csproj:73-74` compiles Host's `DiscoveredGithubSource.cs` and
`ReleaseEligibility.cs`, and App.Core references Host.Core (`AgentBridge.App.Core.csproj:33`), so those release both
(fixtures for each linked file, an App-only UI file and a Host-only file). `app-package` (`quality/catalog.yml:835-873`)
becomes two suites.

**Migration: every path bootstraps, legacy delivery continues, independence waits for a gate.**
- **Every post-split App release** carries a Host bootstrapper, not one bridge release, because legacy copies skip
  versions, and offline machines, reinstalls and fresh installs never see a bridge. On start, when the Host package is
  absent or unhealthy, the App downloads it from the `host-win*` feed, verifies its checksum, installs it per user, and
  moves the logon task and PATH entry to it. A failure leaves the bundled host in use.
- **Legacy delivery continues:** each post-split App release still bundles the matching Host, and the train publishes
  both packages in **lockstep** (same version, same release) until the gate passes.
- **Migration-readiness gate**, a repository variable that stays off until all of these hold: fixtures upgrading
  every supported legacy version (the oldest release still in the feed, and the last pre-split one) directly to the
  newest App, plus a fresh install, a reinstall and an offline machine many releases behind, each ending on the Host
  package; the roster showing every active machine on the Host package for 14 days; and the host-only acceptance
  above. Only then does the train publish Host-only releases.
- **The App package keeps a dormant host payload for good (P6).** A legacy copy applies the new App with its shipped
  updater: `Update.exe` replaces `current` whole, and only the *old* version's pre-update hook runs
  (`src/AgentBridge.App/Program.cs:46`). No post-split code runs before the bundled host is gone, so provisioning the
  Host package first cannot be enforced on shipped clients, nor fit Velopack's fast-callback budget. Every App package
  therefore keeps hostw, host, injector and hook, used only while the Host package is absent or unhealthy; the
  bootstrapper retries, then moves the logon task. Dropping it needs a pre-split support floor **[decision, later]**.
- **Fixture:** a direct upgrade from the oldest supported legacy version, and from the last pre-split one, to a
  post-P6 App, with network access failing right after the App download. The host starts from the payload, sessions
  are served, the bootstrap retries, and once the network returns the Host package is installed and the logon task
  moves.
- **Recovery.** Each migration step (package selection, logon task, PATH entry) is journaled before it changes; a
  failure or an unhealthy Host restores them and uses the bundled host. The shared data root stays rollback-readable.

**Beta with two packages.** R2-cert certifies an explicit App/Host **pair**, installed together, recording both versions
and digests. A beta App may need only a Host contract a beta-eligible Host serves, never a pre-release-only one;
promotion promotes that Host before the App, and the beta manifest carries both versions and digests (slices 20-21,
P4). Per-component discovery (§3.8's route; the hint's `channel`, exactly `win` or `win-arm64` today,
`docs/protocol/v1-update.md:98`, gains the host channels) is **[prototype]**.

### 3.10 Interim: the release dispatch in `ci.yml` (lane CI-2, Dec 14 2026)

Until §3.2's `release-train.yml` exists, this interim moves the Arm64 app legs and publishing off each push, inside
`ci.yml`, behind the repository variable `AB_CI_RELEASE_TRAIN` (Eng and the Chief, Dec 14). It supersedes §3.2's
timing for now, not its design. With the variable unset, nothing changes.

- **A push on main**, with the variable `true`: the app-pack and app jobs build and test win-x64 only; app-installer
  runs only when an installer input changed (`PlanCommand.InstallerInput`: `ci.yml`, the arm64-foreground action,
  `build/pack-app.ps1`, `build/app-*.ps1`, `build/host-identity.ps1`, `build/notices/**`, `Directory.Packages.props`,
  the App's project files), and then with both architectures, since its Arm64 leg installs app-pack's Arm64 package;
  publish-gate, sign, publish and attest skip. The plan's base drops the release debt: the push diffs from its covered
  passed base, or the running first parent it relied on, because the release dispatch validates what it publishes.
  `relay-image-sarif` still runs per push.
- **main_green** keeps both Arm64 app legs pinned. Its `train_may_omit` lets a push run leave them out while the
  variable is `true` and their x64 siblings ran (the merge-rule workflow reads the same variable). A present leg counts
  as before, so a failed Arm64 producer still holds. Arm64 app is covered by the release dispatch and the daily whole
  ring (R2).
- **The release dispatch** (the next slice): a `workflow_dispatch` of `ci.yml` at main's head with a reason (`train`,
  `dev` or `critical`) runs the whole ring, both architectures and the installers included, and publishes through the
  same publish-gate, sign and publish jobs. It publishes only the commit it validated, re-reads main's head at publish
  and publishes nothing if main moved to an unvalidated tip, refuses a commit already released, and refuses one whose
  x64 R0 or R1 (`full.yml`) isn't green or after a red daily whole ring (a daily ring red only on the waived win-arm64
  legs, #2454, isn't red: Dec 15 one app-installer (win-arm64) failure held the train 20 hours). The daily ring is the newest completed run on main of the `schedule` or a `Ring <sha>` dispatch (`release=none`, never publishes), red or green, read by one helper (`DailyRing`) shared by the guard and `publish-pending`; one over 36 hours old waits (Dec 22: a late cron and a stale red schedule held releases 37 hours). `dev` and `critical` count against 4 a day;
  `train`, dispatched by `publish-pending` once the newest release is 4 hours old, doesn't. `publish-pending
  --release-train true` (the variable's value) dispatches it for the **newest fully green main commit**, not the head
  (Fable plan 6.1, owner P0 Dec 18, on Eng R3's Dec 17 conditions): it walks main's first-parent line from the head and
  takes the first commit whose x64 R0 and R1 are green, stopping at the latest release, at a commit more than 8 hours
  older than the head, or at a revert (a commit before a revert is never released). The candidate must follow the latest
  release (compare `ahead`), no release run is going and no train for it got past the guard (a refused one may go again
  after an hour); it wakes on its schedule and when CI or Full finishes on main. Main's pushed `full.yml` runs stand down
  for a newer head, so a busy main gives no commit both rings (no train ran Dec 19-21, #9170): with no candidate, it
  creates `train/<sha>` at the newest commit with R0 green and no R1 verdict and dispatches `full.yml` there (no job waits
  on it; that run finishing wakes `publish-pending`), counts that run as the commit's R1 (so does the plan guard), and
  deletes the ref once its FULL failed, its train ran or the walk passed it; a commit with a train ref or R1 run is never
  started twice. A train behind the head names the
  commit in the train-only `commit` input (a full commit id). The workflow and its guards still run from main's head
  and read the halts there; the code, scripts and actions are checked out at the commit. The plan guard requires the
  head to be ahead of the commit and the commit ahead of the latest release; at publish, under the lock, the commit must
  be on main's first-parent line with no `Revert` subject after it and descend from the latest release, and the head's
  own R0 and R1 aren't required. The release notes say `built from main at SHA, N commits behind main's head HEAD`.
  The train sets `use_ab_ci`, so its plan, Windows product shards, product-complete and light jobs run on the dedicated
  release pool (`ab-ci-release`, docs/design/ci-runners.md) instead of queueing behind PR and main CI; packing, signing and
  publishing stay on fresh hosted runners. With the repository variable `AB_CI_TRAIN_POOL` set to `hosted` (Dec 23) the train
  leaves `use_ab_ci` off and all of it runs on hosted runners: a Windows product shard took 6.4 minutes hosted, and the
  release pool's two Windows runners take the nine shards in turn. Delete the variable to go back to the pool.
- **One release at a time** (Dec 17; on Dec 16 run 49925559263's re-run ran beside run 49935890097, a newer commit's
  release, and published nothing, 109 minutes in all; on Dec 17 run 50029815534 was a second dispatch of one commit).
  Every release dispatch of main
  (the runs named `Release dev`, `Release train` or `Release critical`: what `publish-pending` and the release hold
  already call a release going) is in one concurrency group, `CI-release`, and nothing in it is cancelled while it
  runs. A dispatch made while a release runs **waits its turn**, holding no runner, and starts when that run ends;
  GitHub keeps one waiting run, so a third dispatch replaces the one waiting (it is of a later head, which holds the
  earlier commits). A re-run of a release run waits in the same group and replaces the one waiting too, so an old
  release isn't re-run while another waits (`queue: max` would keep them all, but can't share a group expression with a
  pull request's `cancel-in-progress`). Waiting, not refusing: a refused critical fix would need a person to come back and dispatch
  again, and `plan` could say so only after queueing for the pool the running release holds (12 minutes on Dec 17).
  Nothing cancels a running release for a newer one: it may be in `publish`, between the draft and its exposure, and
  only a person can see that. **To let a waiting critical fix go first, cancel the running release** (its commit is in
  the waiting one). When its turn comes, `plan` stops a run that would publish nothing new before the checkout: its
  commit was released after it was dispatched (the duplicate), or a later version is out (a re-run of every job of an
  overtaken run; a re-run of its failed jobs alone doesn't run `plan` again, and `publish` refuses it as before); a
  failed read stops nothing. A pull request, a main push and the daily run keep the groups they had. The
  wait has no timer of its own. **The cost:** a hung release now holds every release by hand as well (before, only the
  train waited for it) until a person cancels it, which frees the group at once, or its jobs time out. Four jobs have
  no `timeout-minutes`, so GitHub's 6 hours apply to each: `ha-integration`, `app-pack`, `app` and `publish-gate`.
  Giving them timeouts is a separate slice, since pull requests and main pushes run them too. A release replaced
  while it waited shows as **cancelled with no jobs run**; nothing else says so: dispatch it again.
- **The release ring's x64 evidence** (part E; Quality, Dec 15: option (i) strict, critical releases keep the whole
  ring). A main push's plan records `plan-ring` (`whole-ring=true|false`) beside `plan-base`. A `dev` or `train` dispatch's
  plan runs `release-evidence`: an x64 family (product's ubuntu and windows shards, light-node, light-dotnet, light-pwa,
  ha-integration) has evidence only when the commit's newest R0 run is green, every job in it is on this commit, its plan
  ran the whole ring, and every job of the family is there once and succeeded; anything else, or a failed read, gives
  none, and the release runs that family. The summary lists each family's verdict with the R0 run. Slice E1 only
  reports. Slice E2 (Dec 23), behind the repository variable `AB_CI_RELEASE_SKIP` (`true`; unset, nothing is left out),
  leaves the `product-x64` family to that evidence: the plan's `product-os` drops the two x64 systems, so a train runs
  no product leg (`product` is skipped, `product-complete` accepts no result only when the plan says so, and
  quality-gate takes that one skip) and a `dev` release runs the Arm64 leg alone. The four other families still run:
  each takes about four minutes beside the packaging jobs, which take longer, so leaving them out would save no time.
  Measured Dec 22-23: product shards were the train's longest jobs (median 7.6 minutes, p90 20.9, before queueing), and
  the one train that failed on tests failed on four Ubuntu shards R0 had passed at that commit.
- **A waived leg doesn't paint a shipped release red** (Dec 16: the train's run 49833308434 published v0.1.14443 and is
  red on `product (windows-11-arm)` alone). On a dispatch only, that leg is `continue-on-error`: its job stays red and
  writes a `waived leg failed` warning and a summary line, and the run's conclusion follows everything else. The gates
  are unchanged; `product-complete`'s shard gate takes the leg's uploaded result either way GitHub reports the job.
  The daily ring's leg, and `app (win-arm64)` and `app-installer (win-arm64)` everywhere, still fail their run.
  Since Dec 23 the train (`release=train`) does not run that leg at all: its plan's whole ring is the two x64 systems, as a
  push's is. Over Dec 22-23 the leg failed its first attempt in 6 of 9 dispatched and daily runs, and one train was still
  open after 100 minutes with it failed. A `dev` dispatch, a `Ring` run and the daily ring still run it.
- **Flip order.** The variable stays unset until the release dispatch has shipped and Quality or the Chief has read
  one dispatched release end to end, and until ACP #7218's dev pre-release has shipped through today's per-push path.

### 3.11 The PWA and the relay ship on their own gates, not the train (owner P1 #10355)

The owner's ruling: relay and PWA releases do not wait for native releases. The installed PWA must get a merged PWA fix
without a desktop release. Each artifact has its own gate, and none of them waits for the train:

| Artifact | Workflow | Gate (all on the same main commit) | After publish |
|---|---|---|---|
| PWA (Pages) | `pages.yml` | `quality/pages-jobs.json`: the full PWA Playwright suite (pwa-ui chromium 1-3 and webkit 1-6, as FULL runs them), pwa-e2e, and product (ubuntu-latest) 1-4; from the push run or that commit's FULL run. The PWA unit tests run in `light-pwa`, which Pages does not wait for, because a push that touches nothing under the ring skips it (open follow-up) | live `config.js`/`sw.js` hash check; rollback in `ops/runbooks/pwa.md` |
| Relay | `relay.yml` | `relay-tests`: the relay's full tests (all of `AgentBridge.Transport.Tests`, unfiltered) before build; then the image scan | staging RelaySmoke, then production smoke with auto-rollback |
| Native (App, Host) | the train (§3.2) | push and FULL green on one first-parent commit | §3.4 halt policy |

Neither `pages.yml` nor `relay.yml` reads a release, a tag or the train's state. A PWA fix reaches phones once its
commit's Pages gate is green, about ten minutes after that (the five-minute check, then the hash check). A red Pages
gate blocks it, as the jump-latest red did on Dec 26. The fix is to the red, not a bypass: the gate is the full suite
because a lighter gate (light-pwa) would have shipped that regression.

**A newer PWA with an older host.** The PWA ships ahead of the hosts, so it must keep working with the last released
host:

- **Protocol version.** The host's hello carries `protocol`. The PWA accepts protocol 1 with `sessions.read`; any
  other hello shows that machine as `unsupported` (`pwa/js/host-session.js`), not a crash. A breaking wire change
  bumps the protocol and needs a train, and hosts updated, before the PWA that requires it ships.
- **Feature checks, not version checks.** New behavior is keyed on a hello capability (for example `sessions.patch`,
  without which the PWA re-reads whole snapshots). It is never keyed on the host's version string. A PWA change that
  needs a new host capability must fall back when the capability is absent.
- **A pinned released-host test.** `pwa/test/unit/host-session.test.mjs` holds the hello of the last released host
  (v0.1.19349: protocol 1, with `sessions.patch`; without `sessions.attach.direct`, which a host offers only on a local
  channel, never to a remote PWA) and proves the PWA connects and lists sessions with it. When a train
  ships a new protocol or drops a capability, the train's PR updates the pin. The pin runs in the PWA unit tests
  (`light-pwa`), which is not yet a required job: neither merge nor Pages waits for it today. Adding it to
  `quality/pages-jobs.json` so a broken pin cannot ship is #10357.

The relay ships behind its own tests, the image scan, the staging RelaySmoke and the production smoke with
auto-rollback; a relay change that breaks released hosts or PWAs is caught there, not by the native train.

## 4. Keeping main green and merging fast

- **The merge rule waits only on R0.** `main_green.jobs` (`quality/merge-rule.yml:132-146`) lose `app (win-arm64)`
  (B5), then `app-pack (win-arm64)` and `app (win-x64)` (slice 19). Once the publish tail leaves, the `ci-main` queue
  shrinks and the verdict, judged on CI completion (#6326), lands at R0's end.
- **Shards are regenerated** (B1), with a guard, `shard-verify --max-remainder-share 0.4` (B2), after the Windows
  doubling is diagnosed (B3). **Deflake** LaunchPieceTests, InjectorIntegrationTests and HostManagerTests (B14a-c).
- **Flake policy.** `rerun-known-flakes.yml` re-runs once when every failing test has an open `flaky` issue, also on
  R1; a `Category=Quarantine` trait runs only in R1 and R2, refused on security or typed-delivery tests (Quality).

### 4.1 Post-merge recovery: a precondition, not a footnote

`RevertCulprit.Evaluate` acts only when exactly one non-merge commit separates the last green run from the first red
one (`RevertCulprit.cs:97-100`), needs a `main-red:` test entry per red run (`:59-69`, `:95`), and reads `ci.yml` runs
only (`RevertCulpritCommand.cs:63`). R1 coalesces many commits, and `full-red` records issues, not entries. So:
1. **FULL evidence.** `full-red` also writes `full-red: run=<id> attempt=<n> job=<name> tests=<...>` entries;
   `revert-culprit --workflow full.yml` reads the R1 runs and these entries.
2. **Isolation over a range.** (a) Drop commits whose changed paths do not reach the failing job's suites (selector);
   if one remains, revert it automatically. (b) Otherwise bisect the failing job at intermediate SHAs. That needs a
   validated-SHA bisect workflow, re-opening the CodeQL concern that removed `full.yml`'s input **[decision: Quality
   and Security]**. (c) Otherwise, one revert PR for the whole range, labelled to need approval, never auto-merged.
3. **Bounded escalation.** Stop after 2 bisect rounds, 60 min, or a range over 8 commits; file one issue naming the
   range and comment on #6020. R1 red for 4 h means no candidate, reported in the train summary.
4. **Fixtures, merged before any required test leaves R0:** one commit, a range narrowed to one, a range needing
   bisection, a range reverted whole, flaky-only, a merge commit, a revert already open, and missing evidence.

## 5. Rollout, in ordered PR slices

Each slice is ≤460 changed lines of YAML and native C#, no `.ps1` added; Quality arms every `.github/` slice. **Q**:
Quality approval. **O**: another decision (§8). **P**: prototype first.
**X**: cross-lane, coordinate with Eng and LANE-UPDATES before building.

| # | Slice | Ring | Backlog | Size *(est)* | Q | O/P |
|---|---|---|---|---:|:-:|:-:|
| 1 | Regenerate the Windows shard plan; fix `ci.yml` timing comments | R0 | B1 | ~60 | | |
| 2 | Remainder-share guard | R0 | B2 | ~150 | | |
| 3 | Diagnose, then route main's Windows legs | R0 | B3 | 0-60 | SRE | |
| 4 | Drop `app (win-arm64)` and stale `infra_steps` from the merge rule | R0 | B5 | ~30 | | |
| 5 | Cache the Quality tool in `plan` | R0 | B6 | ~80 | | |
| 6 | Retire the `app-shards` Arm64 legs: **done** (#6886) | R0 | B4 | — | | |
| 6b | Promote the x64 `app-shards` (3 legs) to replace `app (win-x64)`; retire the shadow (§6 c) | R0/R1 | B4 | ~350 | Q | |
| 7 | Arm64 product only in R2-drift (#6879 landed) | R2 | B7 | ~120 | Q | |
| 8a | Tested-SHA binding, backward-compatible; Pages, `release-full-run` and the train accept a match or a binding (§2) | R1 | new | ~400 | Q | P |
| 8b | R1 admission: no cancel, `full-reconcile`, commit-aware trigger behind `FULL_COMMIT_AWARE` (off until 8a's acceptance) | R1 | new | ~250 | Q | P |
| 9 | `full.yml` calls `app-full.yml` (shadow); add the Arm64 pack and SBOM; pin the SDK | R1 | B8 | ~300 | Q | |
| 9b | R1 critical path: Arm64 app and installer off the candidate path; installer from pack output beside the self-test; faster-installer prototype (§6 c) | R1 | new | ~250 | Q | P |
| 10 | `full-red` machine-readable entries | R1 | new | ~150 | | |
| 11 | Recovery: FULL mode, selector narrowing, range revert, escalation, fixtures (§4.1) | R1 | B10 | ~450 | Q | |
| 12 | Bisect workflow, only if §8's decision allows a SHA input | R1 | new | ~300 | Q | O |
| 13 | Native release selector: port plus §3.6 classification, check and fixtures | Train | new | ~450 | Q | |
| 14 | Delete the ported `.ps1` pair; lower the ceiling | Train | new | ≤460 | | |
| 15 | Provenance split (§3.3); move `lab-release-verify` to the new identities | R1/Train | new | ~300 | Q | P |
| 16a | Shared exposure protocol (§3.4): native `release-expose`; CI's publish stages then exposes; `halts-upload` joins `release-exposure`; interleaving fixtures | Train | new | ~450 | Q | |
| 16b | `release-train.yml` dry run: main-tip checkout, `MainHead` under lock, stage only | Train | new | ~300 | Q | |
| 16c | Train verify reuses R1's installer result for identical digests (§6 c) | Train | new | ~200 | Q | |
| 17 | The train publishes; remove publish, sign, attest and pending from `ci.yml`; force and fix lanes (two PRs) | Train | B9a | ~420 ×2 | Q | |
| 18 | Split `PlanCommand.cs:66-68`; drop the release-debt base | R0 | new | ~150 | Q | |
| 19 | App self-tests R1 only; `main_green` keeps the x64 compile (needs 11) | R0/R1 | B9b | ~250 | Q | |
| | **Checkpoint A**: 10 main SHAs, end to end | | | | | |
| 20 | R2-cert on the newest dev release's installed bytes; after P3, an App/Host pair with both digests | R2 | new | ~350 | Q | P |
| 21 | Promotion, the beta manifest mode and repair, cumulative notes; after P3, the Host before its dependent App | Train | new | ~350 | Q | |
| 22 | Client and relay: `releases/latest` beta pointer; a >10-release fixture; default to beta a week after 21 (§6 b) | client | new | ~300 | Q | P, X |
| 23 | Split `light` | R0 | B11 | ~300 | | |
| 24 | Windows x64 product to R1 (needs 11) | R0/R1 | B12 | ~250 | Q | |
| | **Package split** (§3.9): P1 now; P2, P2b and P3 after 17; P4 with 22; P5 after P2b; P6 after the readiness gate | | | | | |
| P1 | Compatibility contract: integer contract in the pipe hello, legacy hello as 0, activation against running, leased and last-healthy Apps; `VersionSkewHeal` on compatibility; fixtures | client | new | ~450 | Q | X |
| P2 | Second pack `AgentBridgeHost`, entry `agent-bridge-hostw.exe`, channels `host-win*`; R1 builds both | R1 | new | ~450 | Q | X |
| P2b | Host lifecycle: Host locator and updater, profile-preserving hostw restart, App host-path resolution, rollback; host-only-update acceptance | client | new | ~450 | Q | P, X |
| P3 | Per-component closures over the full graph (linked-file fixtures), `host-v` tags, lockstep publication; Host-only releases behind the readiness gate | Train | new | ~450 | Q | X |
| P4 | Per-component discovery and release-hint channels; pair certification and promotion metadata; `docs/protocol/v1-update.md` | client | new | ~400 | Q | P, X |
| P5 | Bootstrapper in every App release; journaled migration and recovery; Run entry stays with the App; legacy-upgrade, fresh, reinstall and offline fixtures | client | new | ~460 | Q | P, X |
| P6 | After the readiness gate: Host-only releases on; the App's bundled host becomes the dormant recovery payload; offline legacy-to-post-P6 fixture | R1 | new | ~250 | Q | X |
| | **Checkpoint B** | | | | | |
| 25 | 6 Ubuntu ring-0 shards; Process/Network legs to R1; the five shard-name pins (§2) | R0/R1 | B13 | ~400 | Q | |
| | **Checkpoint C** | | | | | |
| any | Deflake (B14a-c), the quarantine trait (Q), timeouts (B15), docs (B16) | all | | ≤300 | | |

**Checkpoints.** After stages A, B and C, measure 10 main SHAs (p50, p90): push to `plan` and to R0's verdict, R1
duration, merge to published, releases a day, flake re-runs; record them in the README (#6325). A miss stops the next.

## 6. Decisions for the owner

(a) **Dev cadence. Decided (owner, Dec 11):** one 4-hour train window, so at most 6 dev releases a day (§3.7).

(b) **Default channel. Decided (owner, Dec 11):** keep "Include pre-releases" on for now; move the default to beta
after beta promotion has run one week (slices 20-22). Only new installs pick up a new default; saved preferences
change only through a client migration.

(c) **Merge to validated. Decided (owner, Dec 11): c1.** #6369's "under 15 min" means R0 and R1 green within 15 min
of every merge. Publishing still follows (a)'s 4-hour train, and the fix lane stays on dispatch. (Publishing every
merge within 15 min, and a 15-minute window, were considered and not chosen.)
- **Queue budget.** Merge to validated counts both queues: the wait behind a running R0, R0, the wait behind a running
  R1, and R1. Today: about 13 + 28 + 25 + 25 *(est)*. Even with R0 at 5 and R1 at 10, a merge landing mid-run can wait
  about 15 more. So it remains an **unproven end-to-end target** that also needs admission and capacity changes, such
  as per-SHA R0 runs on main instead of one running plus one pending, and two or more concurrent R1 runs, with runners
  for them **[prototype]**.
- **Levers in scope now** *(est)*: promote the x64 app shards (self-test about 9 to about 5; slice 6b); rebalance and
  route the Windows product legs (B1, B3; about 19 to 12 or less); keep Arm64 app and installer off the candidate
  path, start the installer from the pack output beside the self-test, and prototype a faster installer check, the
  remaining roughly 10-minute bottleneck (9b); and cache the Quality tool (B6). Reusing R1's installer result in
  verify (16c) cuts about 10 from publication latency, not from R1.

(d) **Package split. Decided (owner, Dec 11): split App and Host now.** §3.9; slices P1-P6 and P2b, cross-lane.

## 7. Doc drift this design resolves

| # | Drift | Fixed by |
|---|---|---|
| 1 | `full.yml:6`: "the release train dispatches it". No train exists | Slice 8b rewrites it; slice 16b adds the train |
| 2 | `quality/README.md:1498`: "the release train orders releases". `ci.yml` orders them | Slice 17 |
| 3 | `quality/README.md:221`: ring 2 "blocks publishing to `dev`". Ring 1 publishes; no `dev` channel exists | Slice 17, then B16 rewrites the table as R0-R4 |
| 4 | `docs/status.md:137`, `:543`, `docs/app-windows.md:1381`: "every merge is a pre-release". About 23% are | Slice 17, B16 |
| 5 | `docs/app-windows.md:1392-1393`: unselected changes publish nothing. A `ci.yml` edit forces a release | Slices 13 and 18 |
| 6 | `quality/catalog.yml:874-887`: `app-publish` is `ring: 2`, `select: always`. It depends on app selection | Slice 17 |
| 7 | `full.yml:7`, README S2 piece 6: the app jobs "follow". `app-full.yml` is uncalled and x64-only | Slices 9 and 19 |
| 8 | `quality/README.md:37`: PowerShell ceiling 85. The file says 72 | Slice 14 |

## 8. Unchanged, and still open

Unchanged: the required contexts (`quality-gate`, `merge-rule`), squash-only merging, reviews, CodeQL, the signing
environment's trust (`ci.yml:1434-1438`), the Arm64 waiver (#2454), Pages' PWA gate and Quality's approval rule.
Decided Dec 11: (a) to (d). Still open: the admission and capacity changes merge-to-validated in 15 min needs
(§6 c); the tested-SHA binding, shipped before commit-aware selection (§2); a bisect SHA input (§4.1);
R2-cert's test set at a non-tip commit (§2); `--signer-workflow` for a reusable `app-full.yml` (§3.3); Quality's
acceptance of verify reuse (§3.2); Pages evidence under the ring-0 filter (§2); beta discovery and the site's view of a
promoted release (§3.8); the split's Host rollback, per-component discovery and bootstrap (§3.9); a faster installer
check (§6 c); and signing time.
