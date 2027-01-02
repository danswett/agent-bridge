# A bad Windows release

**Alert:** A-RELEASE (once OBS-2 and the channels of #451 ship). Today, the signs are:
- machines going offline after an update (the PWA's machine list, status.md's table);
- the HA dashboard's update entities;
- a report from a machine.

## How releases reach machines today

Every merge to `main` whose CI builds the app publishes a GitHub **pre-release** (`v0.1.<run>`), with x64 (`win`) and
Arm64 (`win-arm64`) channels. Installed apps check every 30 minutes and download a release they
find in the background, then wait: nothing installs until a person presses **Restart to update**
at the machine, or **Install** on another device (which then installs at once, over turns and questions;
#6496, AutoUpdater.cs), unless **When an update is
ready** is **Install between turns**, which installs at the first gap between turns or at the
six-hour backstop. A package is installed only if its bytes match its release's checksum, checked again in a copy
in the profile's own folder that is what `Update.exe` installs (#984). The app downloads full packages only, so a
release's delta is published but not used by it. An app from before #516
still installs by itself once the host is idle, or after 6 hours regardless. Hosts check too, for
the session watch's update notice, and install nothing: the Home Assistant update path is removed
(#8411). They read releases **anonymously** from the GitHub API (`GithubSource` with no token:
src/AgentBridge.App/Platform.cs, src/AgentBridge.Host/HostUpdates.cs), so they never see draft
releases. Until the Dev and Beta
channels (#451) and the halt list (REL-2) exist, that's the only lever. Once they do, a bad
build is stopped by not promoting it past Dev, and machines on Beta never see it.

**After an update, the app watches its host for 10 minutes** (HostWatch, #1308). If the host fails to
start three times, or has not connected to the relay in that time while the relay's `/healthz` answers,
the update is recorded as `failed` with a plain-sentence reason (Settings and the banner show it).
A host that connects, a relay that does not answer, and a signed-out host are not blamed. While the
host has failed, the app looks for a newer build every 5 minutes instead of 30, until one is found
ready. It never rolls back by itself (owner decision, #568): the fix is a newer build, or the
Mitigate steps below.

## Mitigate

**Reviewed halt policy (clients that use the halt list, #884 S1 / #1307):**
add the bad version to `ops/halts.json` in a PR, preserving existing halts.
Quality merges; **Upload release halt policy** (`halts-upload.yml`) validates
with the client's exact `Assert-ReleaseHaltList` schema and uploads `halts.json`
to the release clients select: the highest canonical numeric `v0.1.N` in the
anonymous API's newest 100 releases, skipping drafts and including pre-releases,
without a checkout or build. Metadata reads do not use the write token, so private
drafts cannot shift the client's window. It uses that same selection for the post-upload recheck, so a
later-created lower or noncanonical tag cannot divert a halt. It replaces the
asset with `--clobber` and verifies its SHA-256 digest.
Check the successful run's verified tag against the newest release before calling
the halt effective. If it failed, or publication advanced with an older policy,
resolve the failure and dispatch the workflow from `main` again. Invalid policy
or no published release fails before any upload. Failures stay in GitHub;
escalate only to the Chief of Staff, with no owner paging or alerting.
This does not make older clients honor halts or downgrade installed machines;
use the steps below for those. See [the halt contract](../../docs/host-lifecycle.md)
for validation and race handling.

1. **Stop more machines taking it (Owner, or a session with the owner's go-ahead).** Turn the
   release back into a draft. Anonymous clients stop seeing it at their next check, and the
   newest published release becomes the latest again.
   ```powershell
   gh release edit v0.1.<run> -R danswett/agent-bridge --draft=true
   ```
   Machines that already **downloaded** it (downloads start as soon as a release is seen;
   the install waits for the person's Restart to update, #516, unless When an update is ready
   is Install between turns) may still install it. Treat them as affected.
2. **Stop the next merge shipping the same bug.** Revert the PR on `main` (through a PR, with
   Quality as merge coordinator, AGENTS.md), or land the fix. Every green `main` run publishes
   a new release, which supersedes the draft.

   **A publish that failed, or a `main` run that never published, is recovered by a new `main`
   run only:** a fresh push to `main` (the next merge, through Quality, who owns recovery and
   admission), whose run uses the current workflow and recomputes its plan, from the last green
   `main` run, and every gate. A run by hand (`workflow_dispatch`) refuses `main` and never
   publishes. **Never re-run a `main` run started before #938 queued publishes (`queue: max`),
   neither all of it (`gh run rerun`) nor its failed jobs (`gh run rerun --failed`):** a re-run
   keeps the workflow its run started
   with, so its publish waits under the old concurrency, where the next to arrive replaces the
   one waiting, and can evict a newer run's waiting publish (docs/app-windows.md).
   **Dispatching while a release is running** (`ci.yml` by hand: `critical-release`, or `release` `dev` or `train`):
   the new run waits, shown as pending, until the running one ends; it isn't refused and nothing is cancelled. To get
   a critical fix out first, cancel the running release (`gh run cancel <id> -R danswett/agent-bridge`) unless its
   `publish` job has started; the waiting run starts at once and holds that commit too. Don't dispatch the same commit
   twice: the second one waits, then stops in `plan` once the first has published it. A third arrival (a dispatch, or
   a re-run of an older release run) replaces the one waiting. **An evicted release shows as cancelled with no jobs
   run** (no job ever started, and no one cancelled it); nothing announces it, so check the run list after
   dispatching beside others, and dispatch it again. A release that hangs holds every later one until it is cancelled.
3. **Machines that installed it.** Installs never downgrade (owner's rule, #451), so the fix
   is a newer build. **Owner, at the machine** (guard #67: host management isn't done from
   agent sessions):
   - if the host still runs and reaches the relay, wait for the reverted release (step 2):
     it's a higher version. The app downloads it, then waits for **Restart to update** at the
     machine, or **Install** pressed from another device; it doesn't install by itself unless
     **When an update is ready** is **Install between turns**, which installs it at the next gap;
   - if it doesn't, wait for step 2's release (the revert or fix, a **higher** version), then
     install that release by hand from its GitHub release page (`Setup.exe` for the machine's
     architecture). Don't install an older release: that's a downgrade.
4. **Machines not yet updated:** on a current app set to **Restart to update**, nothing
   installs until someone presses it (or Install on another device). One set to **Install
   between turns** (an agent machine) installs a release it has downloaded, the bad one
   included, at the next gap between turns or at the six-hour backstop, with nobody pressing
   anything: hold it back by setting **When an update is ready** to **Restart to update**, or
   turn off **Download updates automatically**, in the app's Settings. Turning downloads off
   also stops one even downloading it. An app from before #516 still
   installs by itself once the host is idle, or after 6 hours, including a bad release it has
   already downloaded: on those, turn off **Install updates automatically** in Settings.

## Confirm

Each affected machine is back online in the PWA, reporting the expected version.

## Afterwards

- What did main CI not cover? Add the test.
- A review if the release reached more than one machine. The Dev and Beta channels (#451),
  gated by ring 3 on PPE (plan §6.0), are how one bad release stops reaching everyone.
