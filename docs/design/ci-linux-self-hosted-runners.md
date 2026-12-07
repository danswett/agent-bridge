# Self-hosted Linux runners for the PWA's browser legs (design)

Part of https://github.com/danswett/agent-bridge/issues/2454. **Design only**: this changes no workflow, registers no runner and builds no machine.
The owner decided "Windows now, Linux later" (relayed by the Chief). This is the "later", for the owner to accept or decline, and for SRE and Quality to read first.
It follows the [Windows pool's design](../../quality/README.md#ci-speed-runners-and-what-gates-main) and [SRE's install guidance](https://github.com/danswett/slipgates-fleet/blob/main/setup/README-ab-ci-runners.md) ([Fleet issue](https://github.com/danswett/slipgates-fleet/issues/1110)). It grants no registration, workload, repository-setting or routing approval.

## Why

Historical sizing from the jobs API, 23 main runs after [per-commit concurrency](https://github.com/danswett/agent-bridge/pull/3855) landed, Nov 23 (not current FULL-lane capacity evidence):

- A main run uses **16 Linux jobs, 80 job-minutes**. The PWA's browser legs are **52** of them: WebKit 32.5 and Chromium 19.2.
- Linux jobs wait **4.3 min median, 12.9 min p90** for a hosted runner. Before #3855 they waited 0.
- For scale, the three Windows on Arm legs (`app (win-arm64)`, `app-installer (win-arm64)`, `product (windows-11-arm)`) use **~38 job-minutes a run** on hosted Arm runners. That pool is separate and this design does not change it.
- Main starts up to ~12 runs an hour, with a median of 6 in flight at once. At 80 Linux job-minutes a run that is about 16 Linux runners busy on average, against the account's hosted concurrency cap, which Windows shares.

Moving the browser legs takes ~52 job-minutes a run off the hosted pool. Hosted Linux falls to about 28 job-minutes a run. *Estimate:* with Windows x64 on `ab-ci` as well, the hosted queue should fall back towards 0 to 1 min. Measure after, as for Windows.

## Scope

- **On these runners:** `pwa-ui`'s Chromium and WebKit legs only. They need no Docker, no secrets and no service of their own, only npm, Playwright and its browsers.
- **Stay hosted:** `product (ubuntu-latest)`, `ha-integration` and `pwa-e2e` (Docker, dev stack), `light`, `plan`, the gate and delivery jobs, and everything that ships. A job that needs a secret never runs here.

## Machines

- **Dedicated Linux VMs, not WSL on VM7.**
  - WSL shares VM7's CPU with its 8 Windows `ab-ci` runners, so both pools slow each other down.
  - By default WSL mounts the Windows drives (`/mnt/c`) and can start Windows programs. On a machine that also runs fleet sessions, a job could read their files and credentials. `/etc/wsl.conf` can turn both off (`[automount] enabled=false`, `[interop] enabled=false`), but that is a setting one edit away from undone. A separate VM is a boundary.
- **Spec, per VM:** Ubuntu 24.04 LTS (the image `ubuntu-24.04` jobs expect), x64, 16 vCPU, 32 GB RAM, 128 GB SSD. An Azure size such as `Standard_D16s_v5` is an example; SRE prices and picks it.
- **Count:** 3 VMs × 4 runners = **12 runners**. Each runner has 4 vCPU and 8 GB, as a hosted `ubuntu-24.04` runner has. The current [Playwright CI configuration](../../pwa/playwright.config.mjs) runs 3 workers for Chromium and 2 for WebKit; a third made WebKit slower on 4 CPUs.
  - At the measured peak (12 runs/h × 52 job-min) that is ~10 runners busy on average, so 12 leaves a little headroom.
  - Add a VM when the capacity check below starts failing. Don't add one by guess.
- **These VMs run nothing else:** no fleet sessions, no other runners, no credentials of the fleet's.
- **Localhost-isolation prerequisite:** accounts on one VM share its network namespace. Reserve a distinct, valid `PWA_TEST_PORT` per runner (for example 8791 through 8794 on each VM), with one job at a time per runner. The reviewed job setup must export that runner's assigned port to every test and render step after the per-job wipe; [renders inherit the base configuration](../../pwa/playwright.renders.config.mjs). The current FULL jobs set no port and all default to 8790 with server reuse disabled in CI, so they cannot run concurrently on a shared VM unchanged. Missing assignments, duplicate reservations or an occupied port must fail, not reuse another job's server. Complete this setup and its propagation/conflict tests before the correctness smokes or overlapping qualification.

## Image (built by SRE, read-only to jobs)

Baked into the VM image, owned by root, not writable by any runner account:

- git, curl, ca-certificates, and Node 22 (jobs still run `actions/setup-node`, which then hits its tool cache).
- **Playwright's system packages for Chromium and WebKit**, at the Playwright version `pwa/package-lock.json` pins. Jobs then download no apt packages, which takes about 0.5 min a leg today. The runner account has **no sudo**, so a job *cannot* install system packages.
- **Playwright's browsers** for that pinned version, in `/opt/ms-playwright` (root-owned, read-only). Jobs set `PLAYWRIGHT_BROWSERS_PATH=/opt/ms-playwright`.
  - **Browser-selection prerequisite:** after `npm ci`, explicitly check the installed pinned package's platform-specific expected revisions and executable paths for every browser component the selected project needs (including Chromium's headless shell and FFmpeg when required). The check must only read the image, not invoke the installer. An image hit requires all those executables to be present and executable; retain the image path for tests and renders and **skip `npx playwright install` entirely**. Playwright's installer writes `__dirlock` and `.links` in its selected browser directory even when browsers are already installed, so FULL's current unconditional install step is incompatible with this read-only path.
  - On an image miss, explicitly select a new writable per-job directory under `RUNNER_TEMP`, export that `PLAYWRIGHT_BROWSERS_PATH` to installation, tests and renders, then install the selected project's browsers there and warn until SRE rebuilds the image. Playwright does **not** automatically fall back to `RUNNER_TEMP`. Unreadable selection, failed installation or incompatible image system packages must fail the job; no sudo or system-package fallback. The reviewed implementation must test image hits without metadata writes and misses with consistent writable-path propagation before the correctness smokes.
- **No Docker engine and no Docker socket.**

## Runners and accounts

- **Repo-level, persistent runners with a per-job wipe**, as on Windows (SRE's reasoning holds: an ephemeral runner needs something that holds a registration token to re-register it).
- **One local account per runner** (`abci-linux-1` … `abci-linux-4`). This is stronger than Windows, where all runners on a VM share one account. Linux accounts are cheap, and it means a job can't read another runner's `.runner` or `.credentials`.
  - Each account is non-login, has no sudo, and is a member of no group with write access outside its own runner folder and home.
  - Keep persistent runner control state (registration files, listener configuration and binaries) outside the job-writable home and other reset trees; the wipe must not need a home-file allowlist to preserve the runner.
- **Labels:** `self-hosted, linux, x64, ab-ci-linux`. These are distinct from Windows' `ab-ci`, so neither pool can take the other's jobs.
- **Per-job wipe**, by the runner's job hooks (`ACTIONS_RUNNER_HOOK_JOB_STARTED` and `ACTIONS_RUNNER_HOOK_JOB_COMPLETED`), before and after every job, in this order:
  - terminate leftover job processes using a tracked job process tree or job-only cgroup, including descendants that outlive their parent; never kill every process owned by the account;
  - preserve the persistent runner listener, the active worker needed to finish the job, and the current cleanup hook; keep those control processes outside the job-only cleanup scope;
  - empty `_work` (except the tool cache) and `RUNNER_TEMP`;
  - reset the **entire job-writable home** to a fixed, root-owned skeleton, including all dotfiles and arbitrary previous-job files, not a deletion list or an overlay copy. Remove entries without following job-created symlinks outside the reset tree; restore the expected ownership and modes. In particular, a previous job's `~/.npmrc` must not affect the next job's `npm ci`;
  - if job-process termination or the wipe fails, report failure and keep the runner unavailable for another job. Termination must finish before wiping paths that a leftover process could recreate.
  - **Cleanup implementation prerequisite:** before reuse qualification, add regression tests that seed `~/.npmrc`, an unlisted nested file and a modified skeleton file, then require a skeleton-only home and no previous npm user configuration before the next job starts. Cover symlink-safe removal, surviving job descendants and wipe/termination failure refusing the next job while runner control state remains intact. These are required tests for the future hooks, not tests implemented by this design.
  - The hooks are root-owned and read-only to the account. This is a proposed hygiene lifecycle, not an implemented containment boundary.
- **Runner updates:** registered with `--disableupdate`, since the account can't write the runner binaries. SRE refreshes them as for Windows.

## Routing guard and its lint

- **FULL-lane prerequisite, not resolved by this proposal:** `pwa-ui` now lives in [`.github/workflows/full.yml`](../../.github/workflows/full.yml). Its automatic trigger is `workflow_run` after CI, not `push` or `pull_request`; its manual trigger declares no `use_ab_ci` input. The Windows push/same-repository-PR guard cannot route its automatic runs. `RunnerRouting.cs` currently refuses self-hosted jobs anywhere in a workflow with `workflow_run`, including its manual runs.
- **Separate design and policy review required before any FULL routing:** a FULL-specific event/guard and lint change must preserve the hosted `trigger` job's proof of a completed, successful FAST (`ci.yml`) push to main in this repository. Read and validate that run through this repository's API, retain run-ID/SHA matching, check out only `needs.trigger.outputs.tested`, and retain `persist-credentials: false`. A fork or PR run, failed FAST run, different repository/workflow/branch, or unproved SHA must never qualify. Do not simply allow arbitrary `workflow_run` self-hosted execution. Until that narrow policy and its negative tests are reviewed and implemented, FULL stays hosted; this document supplies no ready-to-use automatic guard.
- **Proposed Linux routing after that prerequisite:** use `AB_CI_LINUX_SELF_HOSTED` independently of the Windows switch, with one literal `["self-hosted","linux","x64","ab-ci-linux"]` pool and one hosted `ubuntu-24.04` fallback. With the Linux switch unset, automatic runs must remain hosted.
- **Manual qualification after the same prerequisite:** declare `use_ab_ci` as a `workflow_dispatch` input with `type: boolean` and `default: false`. Only `github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && inputs.use_ab_ci` may opt in before the Linux switch is set. Keep FULL's successful same-repository FAST-push proof for the dispatched `github.sha`; add no arbitrary SHA input. The current workflow cannot be used for this proof unchanged.
- **Lint change ([`RunnerRouting.cs`](../../tools/AgentBridge.Quality/RunnerRouting.cs))**, written tests first:
  - pair each switch/guard with its own OS and pool: Windows with `ab-ci` and `windows`, Linux with `ab-ci-linux` and `linux`. A crossed guard/pool is a violation.
  - retain exact guards, literal pools, one hosted fallback, runner-group refusal and fail-closed unknown labels. Retain the `pull_request_target` prohibition and the existing `workflow_run` prohibition unless a separately reviewed, narrowly pinned FULL exception implements the proof above; reject all other `workflow_run` self-hosted routes.
  - test the manual boolean declaration, main-only dispatch, hosted fallback, switch independence and all rejected trigger/provenance cases. Neither switch nor manual input may bypass the trusted-trigger proof.
- **Cache rule change (`tools/AgentBridge.Quality/CachePolicy.cs`):** a job that may land on `ab-ci-linux` must:
  - set `npm_config_cache` and any download cache under `RUNNER_TEMP`;
  - set `PLAYWRIGHT_BROWSERS_PATH` to `/opt/ms-playwright` or under `RUNNER_TEMP`;
  - implement the explicit image-hit/install-skip and writable image-miss selection above, preserving the selected path in tests and renders; this is a pending workflow/cache-policy change, not behavior the current installer supplies;
  - run `git clean -ffdx` before it installs;
  - skip the Playwright system-packages download (no sudo, and the image already has them);
  - cache only from `${{ runner.temp }}`, as on Windows.
- **Fork approval is the boundary, not the guard or source lint.** Exposure of this public repository starts at runner registration, even while the Linux switch is unset:
  - require the owner-controlled "Require approval for all external contributors" setting to read exactly `all_external_contributors` before the first registration and again before every later runner. Missing, unreadable or different values must refuse registration; this proposal makes no claim about the live setting.
  - a person must inspect fork changes, especially workflow changes and self-hosted routing, before approving each run. A fork can edit its workflow to remove the guard and request `ab-ci-linux` directly; approval does not force that run onto hosted runners.
  - the guard and lint are defense in depth for repository-controlled workflows, not an unconditional exclusion of fork code from persistent repo-level runners. Never approve untrusted code onto them, or route a privileged trigger's checkout of untrusted code here. Follow the [existing fork-boundary guidance](../../quality/README.md#ci-speed-runners-and-what-gates-main) and [registration prerequisites](https://github.com/danswett/slipgates-fleet/blob/main/setup/README-ab-ci-runners.md#fork-prs-must-never-run-on-these-runners-required-before-registering).

## Capacity check and rollout

These are proposed future steps, each subject to its own authorization; no workload or live capacity read is requested here.

1. Complete the separate FULL event-policy review above before landing any routing. SRE may provision only after the proposal is accepted and registration is authorized: build the image and 3 VMs and register 12 runners with an install script following SRE's guidance. Require a dry run, the fail-closed fork-policy check before every runner, idempotent target count and removal. **Ordinary jobs remain hosted, but registration already creates fork exposure.**
2. Engineering lands the reviewed FULL-specific lint, guard, manual boolean input and cache changes, including the localhost-isolation and browser-selection prerequisites above and their tests. Leave `AB_CI_LINUX_SELF_HOSTED` unset; only an explicitly opted-in, validated main dispatch may use Linux.
3. **Correctness smoke, not capacity proof:** after authorization, dispatch FULL on main with `use_ab_ci=true`, twice sequentially; wait for the first run to finish before dispatching the second:
   - the browser legs show an `ab-ci-linux` runner, everything else stays hosted, and both runs are green;
   - VM reuse alone does not qualify the wipe: six browser legs across twelve runner accounts can use disjoint accounts in the two runs. Retain each job's run/job ID, runner ID/name, VM instance, account UID and job-process scope; require confirmed reuse of the **same runner and account**, not just the same VM;
   - separately arrange authorized, bounded reuse probes so **every runner/account proposed for activation** runs a first job and then a second job on that exact runner/account. The first leaves identifiable home/work/temp markers (including `~/.npmrc` and an unlisted file) and a job-only descendant that outlives its parent. Retain pre-workload evidence for the second job that the home matches the skeleton, prior npm user configuration and work/temp state are absent, and no first-job process survives; only the declared tool cache and runner control state persist. Validate the completion hook and next-start hook boundaries. Missing same-account reuse, missing cleanup evidence or any surviving state/process means correctness is not qualified, even if both FULL runs are green.
4. **Native capacity tooling prerequisite:** extend [`AbCiCapacity.cs`](../../tools/AgentBridge.Quality/AbCiCapacity.cs)'s `ab-ci-capacity` command with a reviewed/tested `--label` selector, defaulting to `ab-ci` so Windows checks are unchanged. The current native command hardcodes `ab-ci` and rejects `--label`; there is no `quality/ab-ci-capacity.ps1` to extend. Filter runners AND jobs by the selected label and test mixed-pool fixtures: online Windows runners must not satisfy Linux's minimum, queued Windows jobs must not affect Linux's queue, and Linux queues/waits must still fail their limits.
5. **Capacity qualification, separately authorized:** while the switch stays unset, route a representative overlapping browser workload through the main-only manual override. Agree its arrival rate, overlap and observation window from current FULL demand before running it; the historical 12-runner estimate is not proof. Retain actual job arrivals, starts, completions, selected labels, runner occupancy and per-job queue waits, including completed jobs no longer visible in a queue snapshot. An idle online pool with no matching work passes the current evaluator and cannot qualify capacity.
   - **Qualification concurrency prerequisite:** FULL currently groups manual dispatches by `full-<sha>` with `cancel-in-progress: true`; repeated dispatches at one main SHA cancel their predecessors, so they cannot supply this overlap. Separately review and implement a qualification-only concurrency path with distinct run-ID-based groups for opted-in, validated main dispatches and explicit workload bounds. Preserve the main-only override and successful same-repository FAST run-ID/SHA proof; retain the existing cancellation groups for all other runs. Until that mechanism lands and the bounded workload is authorized, this overlapping qualification is not executable.
   - After the label extension lands, the planned offline invocation is `dotnet run --project tools/AgentBridge.Quality -c Release --no-build -- ab-ci-capacity --label ab-ci-linux --runners <runners.json> --jobs <jobs-directory> --now <snapshot-time>`.
   - Use authorized, bounded evidence capture during that workload, not worker polling. The selected pool must pass the capacity check (at least 1 online, no queued jobs, none waiting over 60 s at the qualification snapshot), and the retained workload must demonstrate starts within 60 s without a growing backlog across the agreed window. An empty snapshot after two smokes proves neither. Insufficient arrivals or missing wait evidence means not qualified.
6. Only after correctness, capacity evidence and the existing approval gates pass may the owner set `AB_CI_LINUX_SELF_HOSTED=true`. Validate actual Linux workload in the next authorized busy-hour measurement; failed qualification means stay or return hosted.

## Rollback

- **Stop new routing:** delete `AB_CI_LINUX_SELF_HOSTED` (or set it to anything but `true`). Fresh automatic runs take hosted `ubuntu-24.04`, with no workflow change. Stop opting manual dispatches and qualification work into `use_ab_ci` too; that explicit override is independent of the switch. Already queued **and** running jobs retain their self-hosted routing; changing the switch does not move them.
- **Drain or cancel before removal:** the authorized CI owner records affected run/job IDs, including queued jobs targeting `ab-ci-linux`. Keep the runners online until those jobs finish, or cancel the affected runs and confirm their queued/running jobs have reached terminal states. Do not remove machines while any such work remains. For cancelled or still-required work, start **fresh hosted FULL runs** with `use_ab_ci=false` and the Linux switch off, through the reviewed successful-FAST/main-SHA validation path. Rerunning an existing run retains its old routing and is not a hosted replacement; see [runner reservation](ci-runners.md).
- **Machines:** only after the drain/cancellation check confirms no queued or running work targets the pool may SRE's script `-Remove` unregister the runners and remove the accounts. The VMs can then be deallocated. This ordering and the fresh-run replacement path need reviewed regression coverage before rollout.

## What this does NOT protect (for the owner to accept)

- Runners persist, so a job from a trusted contributor can leave something behind that a later job on the **same runner** reads: anything outside the wiped paths that the account can write. With one account per runner and no sudo, that is little: the account's home is reset, and the image and hooks are read-only.
- A job can reach the network the VM can reach. Give the VMs a network with no route to the fleet's other machines.
- The per-job wipe is hygiene, not isolation. The controls that matter are: the fail-closed fork-PR approval prerequisite and a person's inspection before approving a run, trusted repository-controlled routing with its guard/lint defense in depth, no secrets routed here, and the read-only image.

## Open items for the owner

- **Cost:** 3 VMs of the size above, always on (or on a schedule for busy hours, which SRE could script).
- **Ephemeral registration alone does not remove persistence:** it deregisters a runner after one job but does not erase the VM, writable state or surviving processes. The upgrade path requires one-job disposable VMs, or destroying/reimaging the entire execution environment from a clean image before re-registration, with no job-writable state carried forward. A token-holding re-registration service must stay outside the job environment; never re-register a used environment until its destruction or reimage is verified.
- **Order:** this goes after the Windows pool is on and measured, and after the cheaper Linux cuts (fewer re-tested commits on main; WebKit off the push path, item B). Those may make it unnecessary.
