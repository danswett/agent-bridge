# Linux CI runners inside existing Windows VMs

**Proposal, 2026-12-05 PT. Docs only: nothing installed, registered or routed.**
Part of [the re-cut issue](https://github.com/danswett/agent-bridge/issues/5502)
and [CI capacity](https://github.com/danswett/agent-bridge/issues/4104).
Owner choices and subsequent reviewed implementation are required before rollout.

## Scope and relationship to existing designs

This is the canonical comparison of WSL2 and nested Hyper-V for existing Windows
capacity. It replaces the unmerged, closed
[previous proposal](https://github.com/danswett/agent-bridge/pull/4072)
at `0db89486e0f55c863e933359aa1ab226eb0a1aed`; no lost text is imported.
That proposal reported two build VMs as `Standard_D32s_v5` and recommended
12 vCPU / 24 GB / three runners per host. Those are historical observations and
unapproved sizing, not fresh eligibility or spare-capacity proof.

The open [dedicated-Linux proposal](https://github.com/danswett/agent-bridge/pull/3965)
was read at `a07a9470f6b35411f024c2cffe99d8ed256814cb`.
It owns dedicated Ubuntu capacity and browser-image requirements; this note does
not copy, approve or supersede it. Both address Linux browser queueing, but only
this note evaluates sharing existing Windows hosts. Choose one deployment path;
do not commission duplicate pools from both proposals.

The [Windows reservation design](ci-runners.md) owns existing Windows routing,
including [reservation work](https://github.com/danswett/agent-bridge/issues/5034).
Its [routing slice](https://github.com/danswett/agent-bridge/pull/5038) was read at
`ee752bcc924102d868a8cf0f484880df2212efc0`; the
[contract pins](https://github.com/danswett/agent-bridge/pull/5338) at
`d7c75c0d597f741038aa9ef9cb24ec65d0c13774`.
This proposal preserves those pools, switches and no-checkout credential boundary.
It neither enables `AB_CI_RUNNER_POOLS` nor asserts that provisioning is complete.

First candidate workload: Chromium `pwa-ui` browser legs, not every Linux job.
Today [FULL](../../.github/workflows/full.yml) runs browser legs on hosted Ubuntu
after proven green main FAST evidence, or through its validated manual dispatch.
They are not FAST PR gates. Reducing their queue would improve FULL completion,
not prove a faster FAST merge gate. WebKit, Docker/service-container jobs, Linux
product shards, signing, publishing and privileged jobs stay hosted initially.

## Options and recommendation

| Option | Isolation and operating cost | Disposition |
| --- | --- | --- |
| WSL2 under a dedicated Windows account | Linux kernel in a utility VM; account-wide resource settings, distro lifecycle and Windows integration complicate containment. Lower provisioning overhead, shared host disk/CPU. | Contingency for trusted workloads only after explicit isolation qualification. |
| Nested Hyper-V Ubuntu guest | Separate guest kernel, filesystem and network policy; disposable guest disks and individual resource controls. Extra boot, image, disk and NAT maintenance. Shares the outer VM's physical resources. | Preferred existing-host pilot, conditional on prerequisites and headroom. |
| Dedicated Linux VMs | Cleaner separation from Windows agents and main CI; additional Azure compute/storage and another managed image/pool. | Alternative owned by the sibling proposal, requires a separate owner cost decision. |
| Keep GitHub-hosted Ubuntu | No fleet maintenance or shared-machine interference; queue/startup and repeated browser provisioning remain. | Safe default and rollback. |
| Linux containers / WSL1 | Containers need a Linux kernel and do not remove the underlying virtualization or shared-kernel risk; WSL1 is not a matching Linux-kernel browser environment. | Not a substitute for the proposed isolation boundary. |

Recommend qualifying **one nested guest, one job at a time, on one eligible host**
before considering a second host. The former build-VM placement is a candidate
set only: current fleet eligibility, live readiness and resource admission win.
No host is a permanent pool home; a lost host must reduce capacity, not stop CI.

[Azure Dsv5][dsv5] documents nested virtualization support, but SKU support is not
installation proof. SRE must confirm current SKU, Windows/Hyper-V prerequisites,
virtualization exposure and security type.
[Microsoft's nested-virtualization guide][nested] requires Azure security type
**Standard**. If the VM uses Trusted Launch, stop for an owner decision; do not
silently downgrade security. Enabling features, rebooting and changing networking
are separately authorized person/SRE work, never builder startup steps.

## Resource budget and cost

Proposed initial ceiling per admitted host: **one guest, 4 vCPU, 8 GiB fixed RAM,
one active runner/job**, with browser worker count explicitly bounded by the
selected workflow. Guest vCPU count limits concurrency, not reserved physical
cores; verify actual Hyper-V CPU controls and observed scheduling contention.
Allocate no second guest while the first is busy.

On a historically reported 32-vCPU / 128-GiB host, that is a nominal 12.5% vCPU
and 6.25% RAM allocation, not proof of available headroom or a performance claim.
Windows agents, Windows CI, guest runtime overhead and host reserve all count.
Main's Windows labels reserve runner assignment, **not underlying CPU or RAM**;
a Linux guest must not consume the resource budget that keeps main responsive.

SRE admission records normal busy-period run queue per logical core, available
memory, disk headroom/IO latency and guest boot time before selecting a host.
Apply the current [fleet load rule][pipeline], not a new CPU-only gate.
On insufficient headroom, keep hosted routing; do not stop agents or increase caps.
No burners, soak, repeated tests or induced host failures on live fleet machines.

Disk budget must include the immutable Ubuntu/browser image, per-job writable
disk, bounded scratch/results and sanitized external logs. Dsv5 has no local
temporary disk; persistent guest storage consumes Azure disk capacity/IOPS.
The initial scratch ceiling is proposed at 40 GiB per guest; image and host reserve
are additional. Disk exhaustion must reject admission rather than damage Windows.

No new outer VM compute is proposed, but this is not zero-cost capacity:
managed disks, image maintenance, cleanup, nested scheduling and displaced Windows
throughput have costs. Measure net completed work and queue latency, including
guest startup/replacement, before increasing concurrency. No savings are claimed.
If Hyper-V must be newly enabled, its host/root-partition scheduling cost can
remain even with no guest running. Compare before enablement, enabled with the
guest absent, and guest active; the guest's allocation does not bound that cost.
This qualification and any required reboot need an approved maintenance window.

## Isolation and runner lifecycle

Repository code is potentially hostile even without secrets. Ephemeral
registration alone does not wipe a machine: [GitHub assigns one job][runners] and
deregisters the runner; **our future controller must destroy the writable guest
disk and create a fresh guest from the approved image before another job**.
One guest runs one runner. A failed teardown quarantines that slot; never reuse it.
No mutable guest checkpoint, home directory, browser profile or workspace survives.

Bake Ubuntu 24.04, reviewed browser/OS dependencies, Node and the runner into a
versioned, integrity-checked image. Pin the Playwright browser revision to the
repository lockfile. A version mismatch routes hosted until the image is rebuilt;
do not grant sudo or perform privileged package installation inside a job.
The image-builder/controller is outside the job's identity and writable filesystem.

For Hyper-V: no Windows folder, host cache, clipboard, enhanced-session drive,
guest-services file-copy channel, fleet pipe or management socket exposed to jobs.
The guest user is unprivileged with no Docker socket or nested virtualization.
Use reviewed outbound NAT, no inbound listener exposure. NAT alone is not isolation:
deny guest access to host/peer management services, private fleet endpoints and
Azure instance metadata, including IPv6/alternate routes; prove required DNS,
GitHub/package access and blocked destinations on disposable infrastructure.
Do not modify the live host's networking as a qualification experiment.

For a WSL2 alternative, use a separate non-fleet Windows account, Linux-native
storage and fresh distro lifecycle; never the owner's existing distro or profile.
Require distro automount off and interop `enabled=false`, `appendWindowsPath=false`,
plus no host mounts or reachable fleet credentials.
[WSL configuration][wsl] separates per-distro settings from account-wide
`.wslconfig` memory/processors/swap limits. A limit is not per-runner, and shutdown
affects the account's running distributions. Settings need effective-state checks.
These settings reduce integration, not establish a hostile-code sandbox; inability
to prove containment rejects WSL2 rather than weakening the requirement.

Neither execution image contains stored gh/agent logins, Azure identities,
registration authority, SSH keys, signing material or repository/App secrets.
Remove inherited host credentials and proxy secrets from the guest environment.
Only the job's least-privilege, short-lived read token is available where required;
checkout disables persisted credentials. Registration is controller-only through
a separately approved short-lived mechanism, never a token in command arguments.
Do not reuse the administration-read inventory identity as registration authority.
An approved external registration service retains minting authority; the local
controller receives only single-use JIT configuration through an authenticated
channel in memory. No durable admin/registration credential is stored on an
admitted Windows host. Mechanism, custody and service availability remain open.

Shared writable caches are disabled initially. Use reviewed immutable image
content and fresh job-local caches; never Windows/fleet homes or PR-written caches
as trusted inputs. Artifacts and runner logs are untrusted: sanitize and bound
them before external retention, never publish raw host/credential dumps.

## Labels, routing and reservation compatibility

Proposed main Linux tuple:
`[self-hosted, linux, x64, ab-ci-linux, ab-ci-linux-main]`.
Reserve `ab-ci-linux-pr` for a possible later PR pool; it must never coexist with
`ab-ci-linux-main` on a runner. Initially **no PR jobs self-host**, same-repo included.
Do not assign Windows `ab-ci`, `ab-ci-main` or `ab-ci-pr` labels to Linux runners.
Names above and `AB_CI_LINUX_SELF_HOSTED` are proposed, not shipped configuration.

Single-use JIT configuration limits a runner to one job; it does not bind that
runner to the intended FULL job. Labels are not authorization: a fork's own
workflow can request the same tuple, bypassing this repository's routing guard
and switch. The [external-contributor approval boundary](../../quality/README.md)
therefore applies even while the Linux switch is off. Before any registration,
verify "Require approval for all external contributors" fail-closed: unreadable
or weaker policy rejects registration and fails the policy gate, not a green
fallback. A person must review each fork run's current changes, including its
workflow routing, before approving it; approved fork runs must remain hosted.

Use the Windows design's reservation semantics, not its shard output unchanged:
capacity is online, idle, fully matching Linux runners, bounded by both guest
admission and workload slots. A separate no-checkout hosted inventory job returns
only non-secret workload admission. Never pass the App token into a checkout job.
Missing/disabled switch, unsupported event, missing credentials, inventory/API
errors, timeout, ambiguous labels or no capacity select the current hosted Ubuntu
target, with an explicit reason. A failed policy-validation job still fails its
gate: fallback cannot turn a failed safety check into green.

**Routing implementation is a prerequisite, not present today.**
[RunnerRouting](../../tools/AgentBridge.Quality/RunnerRouting.cs) currently rejects
self-hosted jobs in workflows accepting `workflow_run` or `pull_request_target`.
FULL uses `workflow_run`; its main-evidence check alone does not satisfy that lint.
Do not simply change `pwa-ui.runs-on` or bypass the guard. A separate reviewed
trusted-main dispatch/routing contract must reconcile FULL's exact tested SHA,
read-only permissions, event restrictions, cache policy and literal pool labels
with the lint and its negative tests before the pilot can run.
Forks, arbitrary refs, unvalidated dispatches and privileged jobs remain hosted.
Before registration, tested admission controls must enforce that contract,
including rejection of fork workflows requesting the Linux labels, same-repo PR
jobs, mismatched FULL SHA/event/ref and missing or weaker approval policy.

An idle inventory snapshot is not a lease. A guest can disappear or become busy
after planning; GitHub does not migrate an already queued `runs-on`, and a rerun
keeps that route. Record the limitation and bound admission/queue handling in the
implementation. A CI owner may request an authorized fresh hosted run after
removing the affected slot; builders never push or reopen merely to retrigger CI.

## Rollout, rollback and owner decisions

1. Owner selects nested Hyper-V, WSL2, dedicated Linux or continued hosted; approves
   host/security-change scope, budget and the initial workload, not blanket setup.
2. Ship the isolation/image/controller, routing contract and focused negative tests
   separately. Qualify disposable Azure infrastructure first, including denied
   host/metadata access, stale image, teardown failure and hosted fallback.
3. SRE verifies one currently eligible host and approved maintenance window.
   Keep the switch off while provisioning; no fleet agent launches are added.
4. CI owner enables one main-only Chromium slot after all prerequisites pass.
   Collect one batched baseline/comparison per measurement, no polling loops.
   Proposed three-day acceptance: main Windows queue p95 remains below two minutes,
   FULL browser queue p95 improves, no isolation/cleanup failures, and no Windows
   throughput regression. Agree sample size and comparison window before enabling.
5. Add a second host/slot only with fresh admission and explicit capacity approval.
   PR routing, WebKit and other Linux workloads need separate reviewed expansion.

Rollback: authorized owner/SRE disables the Linux switch for **new** runs and
removes `ab-ci-linux` from affected runners, stopping new pool admission.
Drain an active job under the CI owner's direction; quarantine failed guests,
then delete only controller-owned disposable disks after required sanitized logs
are retained. The routing rollback does not stop/restart Windows or agent sessions.
Already queued jobs need CI-owner disposition; a switch flip does not reroute them.
If a newly enabled Hyper-V role itself caused regression, undoing it needs a
separate person/SRE-approved maintenance-window role removal and reboot.
Never disable a pre-existing role or other guests as part of this rollback.
Restore only this rollout's specifically approved provisioning changes.

Owner decisions still open: deployment option and acceptable isolation residual;
eligible hosts/security type; guest/disk budget and who maintains images/controller;
external registration mechanism, credential custody and availability;
trusted FULL routing mechanism; initial workload and measurement acceptance;
whether later PR work is ever admitted. No decision is inferred from this PR.

**Portability:** runner/image controllers run on any admitted Windows host;
GitHub inventory and CI records are authoritative, approved image revisions and
sanitized logs live externally, and guest state is disposable. When a node leaves,
admission drops that capacity and new work uses hosted runners. No coordinator,
handoff or durable queue has a machine-specific home.

[pipeline]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md
[nested]: https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/enable-nested-virtualization
[wsl]: https://learn.microsoft.com/en-us/windows/wsl/wsl-config
[dsv5]: https://learn.microsoft.com/en-us/azure/virtual-machines/sizes/general-purpose/dsv5-series
[runners]: https://docs.github.com/en/actions/reference/runners/self-hosted-runners
