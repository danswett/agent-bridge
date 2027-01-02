# CI runner reservation and Linux overflow

Windows main product pushes require `[self-hosted, windows, x64, ab-ci, ab-ci-main]`;
same-repository PR Windows shards require the disjoint `ab-ci-pr` label only while
`AB_CI_PR_SHARDS` is `true`: with `AB_CI_RUNNER_POOLS` on, whichever shards the PR pool's idle runners
admit, lightest first like a push; with it off, shards 8-9 (of nine). A release dispatch of main with `use_ab_ci`
(on by default) takes the [release pool](#release-pool-ab-ci-release) instead. Other PR shards, forks, other manual runs, Arm64 and app jobs stay hosted;
`AB_CI_SELF_HOSTED` not `true` sends everything hosted.

Main push planning and Merge rule's main-sourced backstop also use `ab-ci-main`
([control-plane priority](https://github.com/danswett/agent-bridge/issues/6146)), independently of
`AB_CI_RUNNER_POOLS`, so hosted PR jobs cannot starve their admission. See
[Quality's priority and trusted-main guard](../../quality/README.md#4-choosing-tests-from-what-changed).
This does not preempt main product jobs or move Arm workloads. With `AB_CI_RUNNER_POOLS` on, a main push admits
one shard fewer than `ab-ci-main` has idle runners, keeping one for the next push's planning (main pushes overlap, #7081);
the shard that leaves runs hosted. This is a reservation by count, not a dedicated runner: two runs whose
inventory snapshots land together can still fill the pool, and a by-hand `ab-ci-smoke.yml` run (generic `ab-ci` label) can take the kept runner.
The privileged evaluator stays on fresh GitHub-hosted Ubuntu machines: pool labels are scheduling
selectors, not access restrictions, so same-repository PR workflows can select the persistent runners.
Main-only checkout and environment protection do not remove state left by an earlier job.
Moving the evaluator requires enforced trusted-workflow runner access or fresh-machine isolation;
its hosted-capacity starvation remains outside this reservation.
Each reserved runner account must have GitHub CLI `gh` on PATH for planning/backstop API calls.
The [smoke workflow](../../.github/workflows/ab-ci-smoke.yml) requires it; SRE qualifies the runners before enablement.
Both control jobs isolate NuGet/.NET/MSBuild state under `RUNNER_TEMP` and bootstrap the
existing strict self-hosted mirror before building. The native backstop keeps cleanup before
the build, disables build servers, and exposes its read-only token only to the built command.

With `AB_CI_RUNNER_POOLS` on ([the reservation issue](https://github.com/danswett/agent-bridge/issues/5034)),
product also checks idle capacity before admission. Never put both pool labels on one runner.
Before enabling self-hosted routing, the owner/SRE must label the
reserved runners `ab-ci-main` and the rest `ab-ci-pr`. Inventory admission additionally requires repository secret
`AB_CI_RUNNER_POOL_APP_KEY` with the private key of an App whose installation grants administration
read and nothing else, and variable `AB_CI_RUNNER_POOL_APP_ID` with its id. Set both together: the key
alone makes the job sign for App 6005029 with the wrong key, so shards stay hosted. Until that secret is set,
the job falls back to `AB_CI_AUTOMATION_APP_PRIVATE_KEY` (automation App 6005029, whose installation
must then grant administration read). The merge step needs that merge-capable key only in its `merge-step`
environment, so the pool's own key is what lets the owner delete it as a repository secret. This change does
not alter runners, secrets or variables.

The `runner-pool` job mints a repository-scoped, administration-read installation token from that
secret and reads the runner inventory. It is its own hosted job with no checkout, no repository code
and no `GITHUB_TOKEN` permission but `actions: read`, used only on a push to read which runner this run's
own `plan` job holds (run data the public repository already shows): the token action keeps the token in its job until the post-job
revoke, so it must never share a job with PR code. Only shard lists leave the job.
Only with repository variable `AB_CI_LINUX_PRODUCT=true` does the same isolated inventory admit Ubuntu product shards to idle
`[self-hosted, linux, x64, ab-ci-linux]` runners (#6147), independently of the Windows
pool switches. It uses the existing master switch, same-repository/non-draft PR admission,
and at most three idle runners for shards 2-4; overflow and unavailable inventory use `ubuntu-latest`.
Shard 1 stays hosted because its relay-container checks leave a named Docker container
and port binding behind; that state must not survive on a reused Linux host.
The Linux switch defaults off: unset or any value other than `true` keeps every Ubuntu
product shard hosted, without changing Windows routing. PR #6703's first routed Linux
jobs failed during workspace isolation, so Linux routing is deferred behind this switch
until SRE qualifies the pool. This source change does not set the variable, repair
runners, provision credentials or enable routing. To roll Linux back, unset the variable
or set it to `false`; already queued jobs retain their selected runner.

### Light jobs on ab-ci-linux

On a push to main, with `AB_CI_SELF_HOSTED` `true` and `AB_CI_LINUX_PRODUCT` or `AB_CI_MAIN_LINUX` (below) `true`, `light-node`, `light-dotnet` and
`light-pwa` run on `[self-hosted, linux, x64, ab-ci-linux]` (Engineering ruling, Dec 14). They sat up to 26 minutes in
the hosted queue during a merge burst, on R0's path. Every pull request, fork and dispatched run keeps them on
`ubuntu-latest` (a release dispatch with `use_ab_ci` takes the release pool, below), and `ha-integration` always stays hosted: it runs Docker, which these runners don't offer.
They hold no secret beyond the read-only `github.token` and run only main's code.
Each sets npm's, NuGet's and .NET's folders under `RUNNER_TEMP` and cleans its workspace first, restores NuGet through
the runner's mirror and stops its build servers last, as product's self-hosted legs do (`CachePolicy`).
`light-dotnet` also sets up node 22 there: the runners' own node is Ubuntu's 18, which has no global Web Crypto, and the
lab's PWA driver checks need it (main red on every push, Dec 15).

Unlike product shards, they are not admitted from the idle inventory: that check is the hosted `runner pool` job, which
waited in the same queue (27.5 minutes, Dec 14). So there is no automatic hosted fallback, and a dead or saturated
Linux pool stalls every main push's gate. **Noticing:** nobody is paged. A light job that sits queued for more than
15 minutes is visible in the run's job list, and `runner pool`'s summary line reads `ab-ci-linux=0` (or `unknown`);
main_green stays pending, which the CI lane's merge-to-validated measurements show. **Kill switch:** the CI lane
(CI-1 or CI-2) or the Chief sets `AB_CI_MAIN_LINUX` to `false` (and `AB_CI_LINUX_PRODUCT`, if that is `true`) when main pushes' light jobs wait on ab-ci-linux longer
than 15 minutes, or its runners are offline. That also returns the Ubuntu product shards to hosted. Queued jobs keep their
runner, and so does a rerun: cancel the stuck run, and the next main push validates main on hosted.

**`ab-ci-linux-light` (`AB_CI_LINUX_LIGHT_LABEL`, Dec 21).** With that repository variable exactly `true`, the same three jobs, in
the same cases, ask for `[self-hosted, linux, x64, ab-ci-linux-light]` instead of `ab-ci-linux`. SRE gives that label to Linux
runners that must take no product shard (WSL runners, whose Ubuntu shards timed out) as well as to the `ab-ci-linux` ones, so
the light jobs spread over both while product shards stay where they were. Set it only after a runner carries the label: until then
a main push's light jobs would wait for one. Unset or any other value is the routing above; the kill switch above still applies.

### Main's Linux jobs on ab-ci-linux (AB_CI_MAIN_LINUX)

`AB_CI_LINUX_PRODUCT` was one switch for two things: pull requests' Ubuntu shards on this pool, and a main push's use of
it. It went to `false` for the first (#7594: the pool failed 35% of pull requests' Ubuntu product shards on Host.Tests
timer timeouts), which also sent main's light jobs and listed Ubuntu shards back to hosted. On Dec 17 those
queued 10-25 minutes each there behind pull-request jobs while `ab-ci-linux` sat idle; the release was 5 hours old.

The repository variable `AB_CI_MAIN_LINUX` is a main push's own switch for the pool. Exactly `true`, with
`AB_CI_SELF_HOSTED` `true`, on a push to `refs/heads/main` and nothing else:

- the three light jobs run there, as above;
- the Ubuntu shards listed in `AB_CI_MAIN_PUSH_LINUX_SHARDS` run there; the list still needs
  `AB_CI_MAIN_PUSH_SHARDS` set and never takes shard 1 (static main-push admission, below). #7594's timeouts were on these runners, so an
  empty list moves only the light jobs;
- nothing else: `coalesce` stays hosted (below).

Unset or any other value is the routing before it. It admits nothing for a pull request, same-repository or fork:
`runner-pool`'s `ubuntu-product` admission, a pull request's only way onto the pool, still needs `AB_CI_LINUX_PRODUCT`
alone. A release dispatch reads neither. The Chief or the owner sets it to `true`; the kill switch above (the same people,
the same 15 minutes) sets it to `false`.

**`coalesce` stays hosted.** Its token is `actions: write`: it can cancel, re-run and delete workflow runs and dispatch a
workflow, a release dispatch of main included. A write token never runs on a reused machine that has run pull-request code,
and `ab-ci-linux` has (pull requests' Ubuntu shards, until #7594); turning `AB_CI_LINUX_PRODUCT` off cleans no history and
pool labels are selectors, not access restrictions (above). So `AB_CI_MAIN_LINUX` moves only jobs whose token is read-only.

`RunnerPoolPolicyTests` lints this boundary offline through `RunnerPoolPolicy`: the entire
four-step hosted job and its inherited workflow environment are pinned, including
credential admission, read-only token scope, bounded fail-open inventory and shard-list
output. Changes to the pool job or workflow environment deliberately update the reviewed
policy contract too; comments, mapping order and step display names
are not part of it. Mutation cases reject extra code, privileges, key references outside
the pool job, weakened admission and capacity/fallback changes. This is a regression
guard, not live runner or credential qualification.

The final step writes separate Windows and Linux summary lines with eligible runner counts
and fixed hosted-fallback reasons. Unavailable inventory is `unknown`, not zero.
Disabling Windows inventory admission retains its pool labels without the idle snapshot
("legacy routing" in the summary); Linux still requires an idle snapshot. The summary runs after skipped/failed
credential, token or inventory steps, without receiving a token or exporting new job outputs.

Only online, idle runners with every required label count. Product takes no more self-hosted shards
than that snapshot permits; the rest keep their hosted OS. A missing secret (Dependabot runs too),
token/API errors, timed-out checks, overlapping pools and zero eligible runners all select hosted,
with warnings for unavailable inventory.

Each VM takes at most `AB_CI_PER_VM_CAP` (default 3, 1-16) CI jobs at once, Windows and Linux together. The check admits,
per VM named in a Windows runner's name (`ab-ci-vmN-*`), at most the cap minus that VM's busy runners of any pool, Linux
(`ab-ci-linux-vmN-*`) and release (`ab-ci-rel-vmN-*`, `ab-ci-rel-linux-vmN-*`) included; Linux shards then take only what the VM has left after those busy runners and the Windows
shards just admitted (#7594: one VM's Linux runners timed out Host.Tests beside its Windows runners). A main push with static
shard lists skips this check (#7498), so a pull request's Linux shards cannot shut a push out. Above about 3 jobs on
one VM, a shard took about twice as long as hosted (Dec 14, 683 shards: `Chief\builder-status\CI-SPEED-20261213.txt`).
GitHub picks which idle runner takes a job, so the cap per VM is approximate; the total admitted is exact. The
summary's fallback reason is then `per-VM cap (N)`. A runner whose name names no VM is not capped. On a push, this
run's own `plan` runner is not counted busy: plan runs beside the check and frees its runner before any shard starts
(Dec 14: a main plan on a VM cut that VM's admission by one). If that read fails, the runner counts as before.

**Release hold.** While a release of main (a `ci.yml` dispatch of `main` run-named `Release dev`, `Release train` or
`Release critical`, started or re-run in the last 3 hours) is queued or running,
a pull request's Windows shards all wait for `ab-ci-pr` instead of taking hosted runners the release needs (Pro's cap is 40
hosted jobs). The check holds only with at least 3 `ab-ci-pr` runners online and only when the per-VM cap admitted every idle
`ab-ci-pr` runner (one it held back would take a waiting shard at once and overload its VM), reads the 100 newest dispatches
with the run token, and holds nothing when that read fails. A dispatch the plan job refuses (`Release none`) holds nothing. The summary's fallback reason is then `none (a release is in flight: every Windows shard waits
for ab-ci-pr)`. Pushes are unchanged.

**Pool wait (`AB_CI_PR_POOL_WAIT`).** Set to `true`, the same hold applies with no release in flight: under the same guards
(3 `ab-ci-pr` runners online, the cap admitting every idle one) a pull request's Windows shards all wait for `ab-ci-pr`
rather than spill to hosted `windows-latest`, whose queue can run an hour while `ab-ci-pr` turns over in minutes. It skips the
dispatch read; the fallback reason is `none (AB_CI_PR_POOL_WAIT: every Windows shard waits for ab-ci-pr)`. Only exactly `true` (case-sensitive) turns it on; unset or any
other value, `TRUE` included, is off. Revert: unset it.

**Pull-request product parallelism (`AB_CI_PR_MAX_PARALLEL`).** A pull request runs at most 7 product shards at once, self-hosted
and hosted together; a push runs all 13. The repository variable `AB_CI_PR_MAX_PARALLEL` (a whole number, 1-13) replaces the 7
for pull requests; unset, 7 holds, and every selected shard still runs. It sheds hosted load in a burst: on Dec 15, 41
hosted jobs (Pro's cap is 40) from about eight overlapping pull-request runs held Merge rule's hosted evaluate queued.
While a release of main is in flight (the release hold's test, read by the `plan` job's `Release of main in flight` step
with the run token), `AB_CI_PR_RELEASE_MAX_PARALLEL` (1-13; unset, 3) replaces it, so the release's hosted jobs aren't
queued behind a pull-request burst (Dec 16: release 49731133829's hosted Ubuntu shards waited 35+ minutes). A failed read
changes nothing. The cap admits legs in matrix order, and a leg queued for a hosted runner still holds its slot, so the product
matrix lists `shard` before `os` and starts at shard 5 (`[5, 6, 7, 8, 9, 1, 2, 3, 4]`). Ubuntu 5-9 don't exist, so Windows 5-9
come first. Before Dec 17 the order was `os` then shards 1-9: each pull request's 3 slots went to hosted Ubuntu 1-3, which waited
about two hours in a full hosted queue, while 179 `ab-ci-pr` jobs queued behind them and all seven online runners sat idle.

**Main fixes (`fixes-main`).** A pull request that carries the `fixes-main` label when its run starts skips the queue: the
`runner-pool` job's `shards` output is empty for it (release hold included), so every Windows shard runs hosted at once, and it has no
`max-parallel` cap, like a push. On Dec 16 two main fixes waited over an hour behind other pull requests for `ab-ci-pr`. A re-run
keeps the original event's labels, so add the label before the push it should cover.

**Static main-push admission (`AB_CI_MAIN_PUSH_SHARDS`, Eng ruling Dec 14).** The check above runs hosted, because it
holds the App key, so a main push's product waited for a hosted runner before any shard could start (Dec 14 burst: 17
minutes queued for a 20-second job). With the repository variable `AB_CI_MAIN_PUSH_SHARDS` set to a comma-separated
Windows shard list without spaces (for example `7,5,6,8`), a push to main skips `runner-pool` and sends exactly those
shards to `ab-ci-main`; the rest run hosted. `AB_CI_MAIN_PUSH_LINUX_SHARDS` (for example `2,3`) does the same for
Ubuntu shards 2-4 on `ab-ci-linux` (shard 1 stays hosted) while `AB_CI_LINUX_PRODUCT` or `AB_CI_MAIN_LINUX` is `true`; unset, a static main push runs every Ubuntu shard hosted.
There is no idle snapshot and no per-VM cap: a listed shard queues for its pool rather than going hosted, so size the
Windows list to fewer than the `ab-ci-main` runners online (leave one for the next push's `plan`) and lead with shard 7,
the self-hosted NuGet cache writer. The list bounds Windows admission only while `AB_CI_RUNNER_POOLS` is `true`;
without it every main-push Windows shard goes to `ab-ci-main` as before, and the variable only drops the hosted check.
Pull requests and other events are unchanged. With the repository variable `AB_CI_MAIN_SHARD_LABEL` also `true`, those
Windows shards need one more label, `ab-ci-main-shard`, which SRE adds to all but at least one `ab-ci-main` runner (the
same labels API as below). A runner without it is left to `plan`, `product-complete` and `quality-gate`, so a burst's shards
can't hold every runner while plans queue behind them (Dec 16: six of six ran shards while seven plans queued 8-33 minutes,
and `main-spill` decides only once a plan runs). Size the list to fewer than the labelled runners online. With no runner
labelled, the listed shards wait: clear the variable. It has no effect without the Windows list, because `runner-pool`'s
admission counts every `ab-ci-main` runner. `AB_CI_MAIN_PUSH_SHARDS` unset or empty is the one kill switch: `runner-pool`
runs and admits from inventory as above, and the Linux list is ignored. A value that names no shard admits no Windows
shard, so they run hosted; `quality-gate` accepts the skipped `runner-pool`, whole ring or not.

**Static pull-request admission (`AB_CI_PR_STATIC_SHARDS`, Dec 17).** A same-repository pull request's `runner-pool` check
also runs hosted, so when the hosted queue is full no pull-request shard reaches an idle `ab-ci-pr` runner until a hosted
runner frees up for that 20-second job, and the job holds the automation App key, which must never move to a machine that
runs pull-request code. With the repository variable `AB_CI_PR_STATIC_SHARDS` set to a comma-separated Windows shard list
without spaces (for example `5,6,7,8,9`), every pull request skips `runner-pool`, and a same-repository pull request without
`fixes-main` sends exactly the listed Windows shards to `ab-ci-pr` (while `AB_CI_SELF_HOSTED` and `AB_CI_PR_SHARDS` are
`true`); its other Windows shards and all its Ubuntu shards (`AB_CI_LINUX_PRODUCT`'s admission included) run hosted, whatever
`AB_CI_RUNNER_POOLS` says. Fork pull requests stay hosted, and a `fixes-main` pull request still runs every shard hosted. Pushes,
releases and dispatches are unchanged. The cost is the idle snapshot: a listed shard queues for `ab-ci-pr` when the pool is busy
instead of going hosted. Size the list from the online `ab-ci-pr` runners and `AB_CI_PR_MAX_PARALLEL` (3): with seven runners,
two or three concurrent pull requests fill the pool, so list the shards that gain most from the warm cache and leave the rest
hosted. List shards from the front of the matrix order (5 onward); a listed shard behind hosted legs waits for them under the
cap. Unset or empty is the kill switch: `runner-pool` runs and admits from inventory as above. `quality-gate` accepts the
skipped `runner-pool`, as on a static main push.

**Light lane for pull requests (`AB_CI_PR_LIGHT`, Dec 17).** Every pull request's `plan`, `product-complete` and
`quality-gate` run hosted, so a full hosted queue holds the whole run while the self-hosted pools sit idle. With the repository
variable `AB_CI_PR_LIGHT=true` (and `AB_CI_SELF_HOSTED=true`), a same-repository pull request runs those three jobs on
`[self-hosted, windows, x64, ab-ci-pr-light]`, a lane reserved on the pull-request machines. They check out and build
pull-request code, so they never go to `ab-ci-main`, `ab-ci-release` or `ab-ci-linux` (the pull-request arm comes first in each
`runs-on`, whatever `plan` read about a release); fork pull requests stay hosted. The lane's runners carry only the label
`ab-ci-pr-light` (no `ab-ci`, no `ab-ci-pr`), so no shard, smoke job or `runner-pool` inventory admission takes them, and they
need what an `ab-ci-pr` runner has (Git for Windows, `gh`, .NET, PowerShell, `AGENT_BRIDGE_NUGET_SOURCE`). The three jobs hold
read-only tokens and no secret (CiRunnerRoutingTests pins it, and that no job naming a secret can self-host); `runner-pool` and
its App key stay hosted (see `AB_CI_PR_STATIC_SHARDS` above). Their steps follow the reused-machine rules above; their bash
steps get Git's bash first. Kill rule: `plan`'s summary names the light runner and how long the run waited for it; over 10
minutes it warns, and the CI lane or the Chief sets `AB_CI_PR_LIGHT` to anything but `true`. Unset is today's routing; set it
only once the `ab-ci-pr-light` runners are online.
**Burst spill (`AB_CI_MAIN_SPILL_AHEAD`, Dec 15).** A main push puts `plan`, its listed shards and `product-complete` on
`ab-ci-main`, and GitHub hands a pool's queued jobs out in no promised order. In a merge burst every run's jobs
interleave and none finishes: on Dec 15, 17 merges in two minutes put about 85 jobs on six runners, and the oldest
run's `product-complete` queued 74 minutes while newer runs' shards ran. With the repository variable
`AB_CI_MAIN_SPILL_AHEAD` set to a whole number (1-20), `plan` on a main push counts the earlier main-push `ci.yml`
runs that still hold the pool (one page of 100 runs, read with `github.token`, then each unfinished run's latest jobs,
newest first, stopping at the threshold). A run holds the pool until its `plan` finishes and while any job labelled
`ab-ci-main` is unfinished. A run that didn't spill also holds it while its unfinished product shards have all started,
since its `product-complete` runs there (`if: always()`, so a cancelled run's too) and isn't listed until the shards finish.
A shard still waiting for a runner doesn't hold it: on Dec 16, with hosted runners saturated, such runs kept the count
at the threshold, so every newer run spilled onto that same hosted queue while `ab-ci-main` sat idle. Plan's `Main spilled this run hosted` step, which runs only on a spill, is how a later run tells whether an earlier one spilled. A run whose plan
ran hosted never counts. A run whose pool work is done doesn't count: a cancelled run draining its hosted
`if: always()` jobs, or a run in its hosted tail. After one burst, 21 cancelled runs still read unfinished
while their `quality-gate` jobs drained, and spilled the next run's shards to a 10-14 minute hosted queue while
`ab-ci-main` sat idle. A jobs read that fails, and any candidate past the 40th (twice the largest threshold, inside the step's one-minute timeout), counts as holding. At the threshold or
more it outputs `main-spill=true`,
and this run's Windows shards and `product-complete` go hosted, whether the static list, `runner-pool`'s admission or an unset `AB_CI_RUNNER_POOLS` would have
placed them (`plan` itself,
already running, stays; `product-complete` takes the release pool instead while no release is in flight and `AB_CI_COMPLETE_ON_RELEASE` is `true`, below). Unset or empty is
the kill switch. A failed or malformed runs-page read writes nothing, which keeps the run on the pool. The Linux list and pull
requests are unchanged.

**Main borrows idle PR runners (`AB_CI_MAIN_BORROW_PR`, owner ruling Dec 18).** With the repository variable
`AB_CI_MAIN_BORROW_PR` set to `true`, a main push with static lists runs `runner-pool` again, for one output: `borrow`.
Only when the inventory shows no idle `ab-ci-main` runner (this run's `plan` holds one busy) does it list the push's
static Windows shards, in the order 5, 6, 8, 9, 3, 4, 2, 1, up to the idle `ab-ci-pr` runners the per-VM cap admits.
Those shards queue for `ab-ci-pr` instead of `ab-ci-main` or, under `main-spill`, hosted. It admits nothing else (`shards`
and `ubuntu-product` stay empty on such a push). SRE's conditions (notes `ci-vms/SRE-CI-PR-LIGHT.txt`) map as follows:
- **C1:** shard 7, main's self-hosted NuGet cache writer, is never borrowed. Product's save step also skips a borrowed
  self-hosted shard.
- **C2:** borrowing happens only behind the variable, and only while every `ab-ci-main` runner is busy or offline.
- **C3:** only product test shards borrow. They carry no secret, no `id-token` and only the workflow's read-only token.
  A release dispatch skips `runner-pool` and keeps `ab-ci-release`, and pack, sign, release and write-token jobs never
  read the list.
- **C4:** the run summary names the borrowed shards ("Borrowed PR runners: …").

A failed inventory read borrows nothing. A failed `runner-pool` job does not stop main either (SRE read of #8456): on a
main push with static lists, product also runs after `runner-pool` ends `failure`, and reads `borrow` only from a job that
ended `success` (a job that failed after its pool step still carries the output), so every shard
takes its static runner, and quality-gate reports that failure as a warning rather than a failure. A running job that
hangs hits its 5-minute timeout and falls back the same way. Elsewhere a failed `runner-pool` still stops product and fails
the gate, since there it routes the shards.

Borrowing has a cost no `if` can bound: each main push waits for a hosted `runner-pool` pickup before product, which on
Dec 14 took up to 17 minutes. That cost lasts only while the variable is on, and unset is the kill switch. **Kill
trigger:** unset `AB_CI_MAIN_BORROW_PR` when a main push's `runner-pool` waits more than 10 minutes for a hosted pickup.

**Burst coalescing (`AB_CI_COALESCE`, Dec 15).** Spilling still runs every burst commit's shards, though the newest
run's diff covers them all. With the repository variable `AB_CI_COALESCE` set to `true`, two things change on a main
push. First, `plan`'s whole-ring step relies on the first parent's run only once one of that run's product shards has
left the queue (a jobs read; unreadable means not relied on), so a run whose parent hasn't started diffs from the
passed base and tests the parent's change itself. Second, once the base is known, `plan`'s `main-coalesce` step lists
the earlier runs this run covers: first-attempt main-push `ci.yml` runs, unfinished, with no product shard out of the
queue, on a commit after this run's base (`git rev-list --parents base..HEAD`). A run relies on nothing or on its first
parent's run, so a run stays off the list while any run on its child commit, finished or not, relied on it, even one
that is listed too (it may start, or its cancel fail, first). A `plan-base` record that is missing, malformed or not yet
written counts as relying on it, as does a child commit with no run on the page. Any failed read lists
nothing. The separate `coalesce` job (`needs: plan`, always hosted; `actions: write` only, so `plan`'s token stays read-only)
reads each listed run again and cancels it only if it is still a first-attempt main push with no product shard
started. It is outside `quality-gate`'s needs and only warns on failure. A cancelled run is ignored by the merge rule,
and `main-red`, `full-red` and `revert-culprit` act only on failures. Unset is the kill switch. Pull requests,
releases and re-runs are unchanged.

**Main's lanes (`AB_CI_MAIN_LANES`, Dec 18).** Coalescing needs runners to remove runs: the newer run's `plan` must
finish, on the main pool, and the `coalesce` job must then get a hosted runner. On Dec 17-18 the hosted queue was full
(40 running, up to 280 queued), so both waited behind the work they were meant to cancel: 36 main-push runs were open at
once, and `main-coalesce` run by hand selected only 4 of 23, because by then the others had started or were relied on.
With the repository variable `AB_CI_MAIN_LANES` set to `2` or `3`, a first-attempt push to main joins one of that many
concurrency groups (`CI-main-a`, `-b`, `-c`), chosen by the last digit of its run number, with nothing cancelled while it
runs. GitHub then keeps one run going and one waiting in each lane and replaces the waiting run when a later push
arrives in that lane, with no runner involved: a replaced run shows as cancelled with no jobs. At most that many main
runs are in progress and as many waiting, whatever the burst. A run waiting for its lane has not planned, so nothing
relies on it (plan relies only on a parent whose run is in progress), and the run that replaces it plans from the last
commit main's CI passed on and so covers its change, as a coalesced run's successor does. Re-runs, releases, dispatches,
the schedule and pull requests keep their groups. While lanes are on, `main-spill` does not run: a waiting run has no
`plan` job, which the spill count reads as holding the pool, and on Dec 18 spilled runs put 79 Windows jobs in the hosted
queue while all five `ab-ci-main` runners sat idle. `coalesce` keeps working inside the lanes and has less to do.
Costs, each to be watched after the switch: a lane is not work-conserving (a push can wait behind its lane's run while
another lane is free; median main run 50 minutes on Dec 17, queueing included); GitHub admits a lane's waiting run by
arrival, not commit order, so if an older commit's run arrives after a newer one's it replaces it and the newest commit
waits for the next push or the daily run to be tested; and fewer commits get a run of their own, so a red run names a
range (`revert-culprit` is unchanged; whether it names the right commit when one run covers several was not checked for this change, as with coalescing). One lane is deliberately not offered: one shared group
made each merge wait for the whole previous run (owner P0, Dec 12). Unset, empty or any other value is the kill switch.

**Lane yield (`AB_CI_LANE_YIELD`, Dec 18).** A lane's running run whose jobs wait in the hosted queue holds the lane
while a newer run on a later commit waits behind it: twice on Dec 18 (run 50432696265 held main-b about 30 minutes for
hosted Ubuntu pickups and was cancelled by hand). `coalesce` can't free it: it is hosted too, and it leaves a run alone
once a product shard has started. `main-lane-yield.yml` runs main's `main-lane-yield` command every 10 minutes on a
hosted `ubuntu-latest` runner. It holds `actions: write`, and labels are not access controls, so it stays off the
reused `ab-ci-main` pool like `coalesce`'s write token. The cost: it waits in the same hosted queue it works around,
so in a hosted backlog a tick may start late or be replaced by the next one, and the lane stays held until one runs. It cancels a
lane's running first-attempt run only when the lane's newest waiting run is on a commit ahead of it (so that run's diff
covers its change), one of its jobs has waited at least 10 minutes for a non-self-hosted runner, none of its release
jobs (`publish-gate`, `sign`, `publish`, `attest`) is listed unskipped (a hosted job that gates nothing, such as
`relay-image-sarif`, can wait while the run publishes, and release dispatch needs the commit's run green), it hasn't
finished or been re-run, main's run list hasn't gained or re-run a run since the tick read it, the waiting run still
waits on its commit unre-run, and no run on a child of its commit in the compare to the waiting run, whatever its id,
relied on it (a run relies only on its first parent's run; a missing, unfinished or unreadable `plan-base` record
counts as relying, as does a child commit other than the waiting run's with no run among the newest 100 listed, and a
compare listing fewer commits than it counts fails the read). Any failed read cancels nothing. Residual: with
`AB_CI_MAIN_PUSH_LINUX_SHARDS` unset main's Ubuntu shards are hosted, which is what jams
lanes in the first place. Off unless the variable is `true`; anything else is the kill switch.

GitHub lists at most 100 runners per page, so the check reads every page
([#5532](https://github.com/danswett/agent-bridge/issues/5532)). It counts the inventory only
when every page reports the same `total_count` and the runners read add up to it. A failed,
malformed or missing page selects hosted instead of a partial count. A complete zero-runner
inventory reports known zero counts and `no eligible runners`, not unavailable inventory.

This is admission from a snapshot, not an atomic runner lease: another run or a runner going offline
after the check can still cause a queue. GitHub cannot change a queued job's `runs-on`; reruns keep it
too. A new push/reopen checks again. After three days, the CI owner measures main queue p95
(<2 minutes) and verifies no PR Windows leg waited >10 minutes while hosted capacity was idle.

To take a Windows runner out of rotation, the owner/SRE removes its `ab-ci` label with
`DELETE /repos/danswett/agent-bridge/actions/runners/{runner_id}/labels/ab-ci`.
Both the capacity check and job labels require it. Keep the pool labels disjoint
when returning a runner. For Linux, remove `ab-ci-linux` instead.
No machine is hardcoded; the inventory is GitHub's.

### Release pool (ab-ci-release)

Release dispatches (`release=dev|train` or `critical-release`) queued for hosted runners behind PR and main CI, so the
Chief and owner approved a pool only they use. Windows runners `ab-ci-rel-vmN-*` carry `[self-hosted, windows, x64,
ab-ci-release]` and Linux runners `ab-ci-rel-linux-vmN-*` carry `[self-hosted, linux, x64, ab-ci-release]`, with no
`ab-ci`, `ab-ci-main`, `ab-ci-pr` or `ab-ci-linux` label: `ab-ci-smoke.yml` (bare `ab-ci`) and every pull request
never select them, and `runner-pool` never admits them. The one push job that does is `product-complete` on a main push
while `plan`'s `release-in-flight` read found no release of main in flight (Chief interim, Dec 16: it queued 8-33 minutes
behind `ab-ci-main`'s shards while this pool sat idle), spilled or not. That read runs on a main push only with the repository
variable `AB_CI_COMPLETE_ON_RELEASE` `true`. Nothing checks that this pool has a runner online, so while it has none, clear
the variable, or main pushes' `product-complete` (and `main_green`) waits. A release in flight, a failed read or the variable
unset keeps its `ab-ci-main` route (hosted once spilled). Plan's `Product-complete on the release pool` step records the
choice, so `main-spill` doesn't count such a run as holding `ab-ci-main` for its `product-complete`. `plan` stays on `ab-ci-main`: it is the first job, so nothing it could route on
knows about a release yet. A release dispatched after that read can find `product-complete` (about a minute and a half) on one
of its runners. A dispatch takes the pool only with the boolean input
`use_ab_ci` ticked (the routing guard's one alternative; on by default, and `publish-pending`'s train sets it) and
`AB_CI_SELF_HOSTED` `true`; otherwise the run is all hosted. Then `plan`, `product-complete` and every Windows product
shard run on the Windows runners, with no idle check (the run skips `runner-pool` and `main-spill`) or per-VM cap (a shard
queues for the pool, never falls back to hosted or `ab-ci-main`), and `light-node`, `light-dotnet` and `light-pwa` on the
Linux runner, whatever `AB_CI_LINUX_PRODUCT` says. Ubuntu product shards listed in `AB_CI_RELEASE_LINUX_SHARDS` (for
example `4`; never shard 1, whose relay container leaves state behind) queue for the Linux runners the same way. With
the repository variable `AB_CI_RELEASE_RUNNER` `true`, `quality-gate` and `app-gate` (pwsh, `gh` and `dotnet`; no
signing identity, nothing shipped) do too, since hosted Ubuntu starves behind PR runs; unset it to put them back.
`publish-gate` stays hosted: it is on the shipping chain. With both unset (the default) the Ubuntu product shards,
Windows on Arm, `ha-integration`, the app jobs, the other gates, `sign`, `publish`, `attest`, `relay-image-sarif` and
`ring-drift` stay hosted: what ships, and the
signing identity, are built and held only on fresh machines. The runners need what `ab-ci-main` and `ab-ci-linux` have
(`gh`, Git's bash, `AGENT_BRIDGE_NUGET_SOURCE`). To take one out of rotation, remove its `ab-ci-release` label. With none
online a ticked dispatch waits, the train's too: cancel it and dispatch `dev` without `use_ab_ci`. They run on the same
VMs as the other pools, so a busy release runner counts against its VM's `AB_CI_PER_VM_CAP`.

## Owner enablement and rollback checklist

This is a manual checklist for
[the enablement slice](https://github.com/danswett/agent-bridge/issues/5534),
not automation or permission to change infrastructure. Reading or merging it
changes no runner, secret or variable. Only the owner and separately authorized
SRE perform the configuration steps; builders do not provision credentials,
change permissions or activate pools. No live enablement or qualification is
claimed here.

1. **Record the baseline before any change.** The owner records the current
   repository-variable values of `AB_CI_RUNNER_POOLS`, `AB_CI_SELF_HOSTED` and
   `AB_CI_PR_SHARDS`, including unset values, plus runner pool-label membership.
   Record the intended reservation, responsible SRE/CI owner and rollback
   decision in the operational record with a Pacific-time timestamp. Record
   secret presence and approved App/installation identity, never key or token
   values. If pools are already enabled, treat changes as a separate approved
   reconfiguration, not a first enablement.

2. **Label the pools under the owner's authorization.** SRE assigns
   `ab-ci-main` to the reserved main runners and `ab-ci-pr` to the PR runners.
   Every participating runner must also have `self-hosted`, `windows`, `x64`
   and `ab-ci`; no runner may carry both pool labels. Verify the complete
   inventory, not just its first page. Only online, idle, fully labelled
   runners count as currently eligible; registration alone proves no capacity.
   Leave unrelated runners and their labels unchanged.

3. **Provision the pool App through SRE's approved route.** SRE adds repository
   secret `AB_CI_RUNNER_POOL_APP_KEY` and repository variable
   `AB_CI_RUNNER_POOL_APP_ID` together, for an App whose installation covers
   this repository with administration read and nothing else. Until both are
   set, the job uses `AB_CI_AUTOMATION_APP_PRIVATE_KEY` for automation App
   6005029, whose installation must then grant administration read.
   Do not retrieve, print, copy into a worktree or send its key/token in a
   report. Preserve the isolated hosted `runner-pool` job described above:
   its token must never enter a checkout or a job that executes PR code.
   Missing secret or denied inventory access means not ready, not permission
   to widen access or bypass a refusal.

4. **Have the owner enable only the approved switch.** After the label and
   credential checks, the owner sets repository variable `AB_CI_RUNNER_POOLS`
   to the exact value `true`. Self-hosted admission also requires
   `AB_CI_SELF_HOSTED=true`; do not silently enable it. Preserve the approved
   `AB_CI_PR_SHARDS` value: only `true` admits same-repository, non-draft PR
   Windows shards to the PR pool (the admitted ones, or 8-9 with this switch off). Forks, draft PRs and the other hosted jobs stay
   hosted. A missing prerequisite stops activation pending owner/SRE action.
   `AB_CI_BUILD_ONCE` is separate and touches no pool: only `true` lets a pull request's hosted shards share one solution build per system (quality/README.md); unset is the rollback.
   `AB_CI_MAIN_BORROW_PR` is separate too: only `true` lets main's test shards borrow idle `ab-ci-pr` runners (above); unset is the rollback.

5. **Verify routing on ordinary qualifying runs.** The CI owner checks a new
   main product push and, if PR shards are enabled, a same-repository,
   non-draft PR product run. Inspect the `Runner pool:` summary, selected
   shards and actual job labels: main uses `ab-ci-main`, admitted PR shards use
   `ab-ci-pr`, and excess or unavailable capacity selects hosted Windows.
   `unknown` inventory is not zero or passing capacity evidence. Record any
   fallback reason; do not force a push or rerun merely to manufacture proof.
   A snapshot is not a lease and cannot guarantee that a job starts at once.

6. **Measure three continuous days after enablement.** The CI owner records
   the window's offset-qualified start/end clocks and complete run/job
   evidence, including pagination and attempt provenance, under the approved
   read budget; builders do not poll. Use saved snapshots with the
   [offline queue-window report](#offline-queue-window-report).
   Hosted-capacity attestations must independently cover the relevant wait
   intervals; runner counts or missing observations cannot stand in for them.
   The [read-only collector](ci-queue-collection.md) supplies paginated run/job
   evidence and attempt provenance; historical hosted-capacity attestations
   remain caller-supplied. Neither mode infers them or claims live qualification.

7. **Record the qualification decision.** Main queue p95 must be strictly
   below two minutes, and no measured PR Windows leg may wait more than ten
   minutes while compatible hosted Windows capacity is idle. Keep the window,
   report and supporting evidence with the owner's decision. A breach fails
   qualification; incomplete evidence is unknown, never a pass. Misrouting,
   overlapping labels or persistent unavailable inventory also require
   owner/SRE investigation and an explicit retain-or-rollback decision.

8. **Roll back through the owner, then verify new routing.** The owner sets
   `AB_CI_RUNNER_POOLS` to `false`, or removes it if the baseline was unset.
   This disables product's idle-capacity snapshot, not the pool reservation:
   main still requires `ab-ci-main`, and opted-in PR shards 8-9 require `ab-ci-pr` (no other PR shard).
   Main planning and Merge rule's backstop keep their reserved control route; the evaluator stays hosted. If all-hosted
   operation is needed, the owner separately authorizes setting
   `AB_CI_SELF_HOSTED` to a value other than `true`. Leave other variables,
   labels and the secret unchanged unless separately authorized. Existing
   queued jobs and reruns retain their original `runs-on`; the switch does
   not move or cancel them. The CI owner verifies the next ordinary qualifying
   run, records the rollback time/reason and resets the three-day window for
   any separately approved re-enablement.

## Offline queue-window report

`agent-bridge-quality ci-queue --snapshot FILE` reports the reservation's queue
targets from saved evidence, with no GitHub calls, writes, runner or workflow changes.
The snapshot is an object with offset-qualified ISO8601 `from` and `until` clocks,
`workflow_runs`, its `total_count`, and optional `hosted_capacity` arrays. Select runs created in the
half-open window `[from, until)`, with `path` equal to `ci.yml` or
`.github/workflows/ci.yml`: main `push` runs and `pull_request` runs only.
Each run needs a positive unique `id`, `event`, `head_branch`, `path`, `created_at`
and its complete `jobs` array with `jobs_total_count`. Counts must be nonnegative
integers; list/count mismatches are incomplete, never a passing sample.
Each job has `name`, `labels`, `created_at`,
`started_at` and optional `conclusion`; explicitly skipped/cancelled jobs are excluded.
Missing jobs, labels or Windows queue clocks remain unknown, not zero waits.

Windows legs have a `windows` or `windows-*` label (case-insensitive), including
self-hosted Windows. Queue wait is job creation to start, not run creation to start:
dependency execution is not runner queue time. Main p95 is the unrounded
nearest-rank percentile of each measured main run's longest Windows-leg wait.
The report also prints the longest PR Windows wait and each measured PR leg.
Main p95 >=2 minutes breaches; PR waits must be strictly >10 minutes to breach.

Capacity entries have `from`, `until` and `idle` (boolean or null), and cannot overlap.
They attest compatible **hosted Windows** capacity for that entire interval, not
idle self-hosted inventory or an inferred account limit. Any positive-duration idle
overlap with a >10-minute PR wait flags it; a shared endpoint alone does not.
Busy intervals must cover the entire wait to prove no idle-capacity breach;
gaps/null evidence remain unknown. Check every long wait, not just the longest.
Exit 0 means complete evidence without breaches, 1 a breach, 2 incomplete evidence
(with JSON diagnostics) or malformed/unreadable input (stderr, no partial JSON).

This is the first reporting slice of
[5531](https://github.com/danswett/agent-bridge/issues/5531).
[Read-only collection](ci-queue-collection.md) adds complete pagination and attempt
provenance. Historical hosted-capacity attestations remain explicit caller-supplied
evidence; neither mode infers them or claims live qualification.
