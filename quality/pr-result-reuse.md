# PR-result reuse: shadow attestation wiring

T4 now adds a protected `workflow_run` producer and `--ci-shadow` main adapter.
Both are OFF unless `AB_CI_RESULT_REUSE=shadow` and
`AB_CI_RESULT_REUSE_KILL_SWITCH=clear`; this PR changes neither setting.
ENFORCE is deliberately unsupported until Quality approves the 50-main-SHA
shadow comparison below. **No tests or required checks are skipped.**
The remaining sections describe the eventual enforcement contract.

The producer checks out its own default-branch workflow SHA, never executes PR
code, and signs `result.json` with GitHub build provenance before immutable
one-day artifact upload. The verifier pins repository, workflow, main ref,
signer/source commit and hosted issuer, then compares every signed record field
against fresh API/git facts. Missing/ambiguous, stale, forked or rerun evidence
fails closed. Lookup is bounded to one page and fails closed on truncation.
Only all eight x64 product shards with full-solution, unfiltered first-pass
TRX proof on the explicit head qualify (normal static/platform skips allowed,
but no original failed test, even when its retry passed). Product uses that head
only when its tree equals the original synthetic merge checkout; otherwise the
existing merge checkout/tests run and no reusable record is made.
The manifest also includes plan, product-complete and quality-gate; other jobs
stay independent. ENG304 is not a dependency: caches are never result evidence.
Left for enforcement: per-job revalidation/success publication and Quality's
race/window approval. Shadow logs are neither skip instructions nor latency claims.

Shadow implementation for Quality approval, not enabled reuse. Part of
[caching slice 4](https://github.com/danswett/agent-bridge/issues/6330) and
[CI throughput](https://github.com/danswett/agent-bridge/issues/4104).
Workflow wiring is **T4, after T2 and T3**. This cut preserves all existing
required checks, merge rules and cache policies.
It makes no latency or deployed-reuse claim.

## Trust boundary

Main may reuse test results only when `git rev-parse <main-sha>^{tree}`
EXACTLY equals the tree actually tested at the merged PR's head. File lists,
patch IDs, ancestry, a green aggregate badge or a cache hit are not substitutes.
An identical tree alone is insufficient: provenance and current head binding
must pass too. A changed commit with identical files still invalidates its record.

T4 must implement a trusted, pinned CI producer and verifier before using this
decision. A run-scoped immutable attestation is written **only by CI itself**,
after every required reusable test job succeeds on the explicit PR head checkout.
The producer checks actual checkout commit and tree, not the event's default
`github.sha` (a `pull_request` run normally tests a synthetic merge commit).
No contributor upload, cache, comment, commit status, PR-controlled signing step,
`pull_request_target` run or caller-supplied JSON is evidence of provenance.
The head checkout remains untrusted: it must never execute with attestation-write
credentials. Use a protected, pinned producer in a separate clean job, with a
verifier-enforced workflow identity and least-privilege run-scoped authority.
Neither arbitrary head workflow changes nor a successful run can mint trust.

The verifier authenticates signature/issuer, repository ID, protected producer
identity/version, event, PR number, exact head, tested commit/tree, workflow
digest, run ID and attempt, check manifest/results, completion and expiry.
The signed statement binds all these fields. Artifact name and boolean flags
alone never authenticate it. Reject forks even with identical trees.
Fetch the immutable artifact by its authenticated run ID and digest, not a
mutable branch/cache/name lookup; missing, deleted, corrupt, expired, unreadable
or unverifiable artifacts require full CI. No secrets go into the statement.

Use main's trusted policy to expand the entire reusable required-check manifest,
including every matrix leg. Its `WorkflowDigest` is SHA-256 over the exact
workflow file bytes AND the reviewed dependency closure (local actions, planner,
test selection, manifest, build/toolchain pins and reuse policy). Require the
same digest at the tested head and current main execution. Resolve mutable
external dependencies to immutable versions or exclude their checks from reuse.
T2/T3 must not make an incremental/subset run look like a full passing check set.

## Complete, fresh facts or full run

The main-side adapter binds its triggering main SHA to exactly one authoritative
merged PR and its merged head; unassociated, ambiguous or different-tree merges
run fully. It rereads the source head and complete latest runs/jobs immediately
before deciding; a force-push, edited/deleted/unreadable head, partial pagination,
API error or evidence changing during collection means full CI. Race-free binding
and revalidation at consumption are T4 approval prerequisites, not implemented here.
Never choose an older green run over newer failing/running/cancelled evidence.
Any rerun, including a green rerun after a flake or a later rerun of an attested
run, is ineligible: every check must be attempt 1 of the one attested run.
Checks from separate runs/workflows must not be spliced into this record.

Require exactly one verified record, schema version 1, same base/head repository,
same PR and head, tested commit equal to head, exact full lowercase tree hashes,
matching workflow digest, completed/success run, and the complete ordinal check
name set with no duplicates, extras or missing legs. Every check must be
completed/success on that head, run and attempt: skipped, neutral, failed,
cancelled, timed-out or still-running is not reusable success. The proposal's
maximum record lifetime is 24 hours from CI completion, never extendable;
future completion, invalid/unzoned clocks or expiry at/before now fail closed.
Quality must approve this conservative TTL and attempt policy before T4.

## Offline decision interface

The small offline script surface is the native Quality command
`pr-result-reuse --snapshot FILE`, avoiding a new PowerShell script under the
[retirement ratchet](README.md#powershell-retirement-ratchet).
Build the existing tool, then run `agent-bridge-quality pr-result-reuse`.
The code's `Snapshot`, `Context`, `ResultRecord` and `Check` records define the
case-sensitive JSON shape. Every constructor field is required; duplicate,
unknown, null nonnullable or malformed properties are refused.

`Context` supplies trusted main facts, authoritative merged/current head,
required names, explicit offset-bearing clock, mode and kill-switch state.
`SnapshotVerified` means a future trusted collector proved the complete,
current merged-PR/run binding described above; `AttestationVerified` means a
future verifier authenticated the entire record. **These are supplied claims,
not verification performed by this command.** Never deserialize untrusted
flags and treat them as authority; this is an offline policy prototype only.
It has no network, Git subprocess, environment reads or writes.

Output is JSON: `Result` (`reuse` or `full-run`), fixed-code `Reason` and
`WouldReuse`. Ordinary policy refusals exit 0 with `full-run`; unreadable JSON,
file or arguments exit 2 with an explicit `full-run` diagnostic. Any nonzero
exit, absent/invalid output or unknown result MUST select a full run in T4.
There is no signing, artifact download, required-check posting or workflow skip.

## Required names, rollout and Quality gates

T4 must retain every existing required check name on main, including every
matrix instance and aggregate gate. Reuse changes test work inside those jobs,
not their existence. Each reused job must authenticate/revalidate the exact
record and publish a traceable success on the main SHA; missing proof runs
the tests instead. No broad successful placeholder, skipped gate or status
copied from a PR may satisfy main. Signing, packaging, releases, deployments,
independent reviews, CodeQL and merge-rule policy are never inferred from this
test record; their existing independent main/PR execution and gates remain.

Default OFF: unknown/missing mode or kill-switch state runs fully. Quality
must separately approve the protected producer/verifier, least privilege,
fork exclusion, immutable artifact custody, workflow/dependency digest, current
head/rerun race handling, full matrix manifest, TTL, and preserved required-name
and release behavior. No builder may enable settings as part of this proposal.

After T2/T3 and those approvals, T4 starts SHADOW for **N = 50 consecutive main
SHAs** (proposed approval parameter): always run full CI, log would-have-reused
with main/head/tree/run/digest identity, and compare each proposed reused check
against its actual full-run outcome. Missing samples or any mismatch resets the
window and blocks enforcement for Quality investigation. Quality approves the
measured window and explicitly authorizes ENFORCE, never an automatic promotion.
A kill switch overrides both modes, immediately selecting full CI; unknown
switch reads, verifier errors or expired evidence do the same.

Execution is ephemeral in whichever eligible CI runner takes the job; no node
owns the decision. Attested records live in run-scoped GitHub artifact storage,
with retention bounded by expiry; shadow evidence lives with main's CI run.
Runner loss leaves no trusted local state: the replacement runs fully on doubt.
No new daemon, host setting, secret or machine-specific state is introduced.
