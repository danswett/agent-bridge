# Standing fleet launch permission by role

Status: implementation plan for [5054](https://github.com/danswett/agent-bridge/issues/5054),
December 1, 2026, Pacific. The 21:35 owner decision replaces per-process grants;
the 21:40 amendment also permits bounded lead succession. This document enables
nothing. Runtime and UI wiring must land before the feature is described as available.

## Contract

The person selects "Leads may launch and end builders and reviewers on fleet VMs".
It is off by default. The person selects the lead-role set, concurrent sessions
per receiving machine and launches per hour per caller. Caps are positive bounded
integers, never unlimited. Only the person enables/disables it, changes roles or
raises caps. Existing host workspace, isolation, extra-argument, permissions,
read-only, disk and exclusion checks continue to narrow it.

Authority comes from the caller's recorded `coordinatorRole`
([4433](https://github.com/danswett/agent-bridge/pull/4433)), never its display name,
prompt, requested role, script credential or a role supplied by the caller.
The source host authenticates the live session/process credential and records the
principal and chain. For remote actions it attests those facts under its device
identity. The receiver verifies same-account fleet-device membership, signed
audience/action/request/payload binding, freshness and replay protection before
using the attestation. A source must not sign a caller-selected role.

Every receiving host rechecks the standing policy at admission and dispatch.
An unknown policy, account, membership, process binding, role, cap state or audit
is a refusal. Legacy agent and script paths must not bypass these checks.
Workers get builder/reviewer roles, not lead authority or permission to answer
questions, trust folders or change permissions. A successor inherits its recorded
lead role, not the predecessor's process credential.

## Durable accounting and audit

Reuse `GateLaunchAudit`, durable request bindings, the existing launch pipeline,
process-generation checks and stop safety checks. Under one receiver admission
lock, reserve before dispatch; pending/uncertain reservations occupy live capacity.
Only proven no-start or exact-process exit releases it. Hourly spend survives
restart and is not refunded by ending a session. Clock rollback refuses admission.
A duplicate request returns its recorded outcome, never another launch; a changed
payload or principal refuses. Audit intent precedes every side effect; audit
failure refuses or returns unconfirmed after a possible effect.

Every launch/end audit includes the authenticated caller principal and chain.
Successors additionally record predecessor and role lineage, for app/roster
projection with [5040](https://github.com/danswett/agent-bridge/issues/5040).
Refusals contain bounded reason codes, no prompt or credential.

## Fleet-wide state and succession

One switch in the app or phone revokes launch, end and successor authority.
A receiver-local config flag or asynchronous best-effort fanout is insufficient
proof of fleet-wide revocation. The runtime cutover requires an authenticated
account-scoped policy/version read at dispatch; an offline or stale read refuses.
Policy writes must require person authority, not merely a same-account host key.
Do not silently enable a fallback when policy storage is unavailable.

Successor requests name the predecessor's exact session and the same recorded
role. Chief successors may be launched by any admitted lead. Other successors may
be launched by Chief or the outgoing holder itself. The predecessor must be ended,
unreachable with authoritative fencing, or handing over. Silence is not proof of
death. An account-wide compare-and-swap role reservation/fence allows at most one
pending successor and one active holder; an outgoing holder loses acting authority
before its successor becomes active. A crash or uncertain registration retains the
reservation until reconciled, never an automatic retry or a second successor.
Creating a new lead role stays person-only.

## Small ordinary PRs

Each PR is fewer than 400 WHOLE added plus removed lines, including tests/docs.
Use ordinary PRs, never native stack registration. Prefer independent foundations
from fresh main; dependent runtime slices wait for their prerequisites or name an
ordinary base-branch dependency explicitly. No builder arms or merges a PR.

1. Policy foundation: strict default-off setting, bounded caps and lead-role
   selections; parser tests. No authority or UI availability claimed.
2. Account policy and kill: person-authenticated persisted/versioned account state,
   app/phone setting and dispatch-time reads; storage/authorization tests.
3. Receiver accounting: durable reservations, hourly/live caps, restart/replay and
   audit failure tests, using existing launch/stop machinery.
4. Local host admission: recorded role plus live credential; builder/reviewer
   launches and safe fleet ends; negative authorization tests.
5. Remote admission: source-host role attestation, receiver membership/binding,
   replay and dispatch rechecks; fake-channel tests only.
6. Lead succession: account-wide fenced role transition and predecessor lineage;
   competing successors, stale holders and uncertain outcomes tested without agents.
7. CLI and `slipgates-fleet` Host transport: versioned no-grant launch/end contract,
   strict receipts, no HA fallback, no retry after uncertainty; mocked CLI tests.
8. Cutover documentation: dated owner decision, superseded per-process grant
   guidance, protocol/UI/accounting limits and deployment ordering.

A foundation landing does not retire enforcement. Per-process documentation is
historical only once the replacement admission is wired and tested; until then
the current host may still refuse a no-grant request. Never remove the old guard
before the replacement gate is reachable from every affected ingress.

## Placement and verification

Receiver admission runs on every receiving host, not a designated VM. A departing
receiver launches/ends nothing; durable reservations are not transferred or reset.
Account policy and successor fencing belong in authenticated relay-backed account
records, not a repository, worktree, agent environment or machine-specific file.
Unknown/unavailable records fail closed. No process credential is inherited.

Use focused unit tests and fake clocks, launchers, process observations and channels.
No live launches, test agent sessions, load tests, host configuration, deployment,
credential repair or kill-switch changes are part of this assignment.
