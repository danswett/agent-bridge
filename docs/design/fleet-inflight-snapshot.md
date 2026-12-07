# Blueprint pack: counts-only work in flight

Part of https://github.com/danswett/agent-bridge/issues/1885.
Design only, December 5, 2026 PT. No producer, schema, workflow, roster field,
publication, credential, setting or runtime cutover ships in this PR.

This re-cuts [Fleet PR 1624][legacy] into the product repository, not a code
port. Its title, body and six changed paths were read once. The startup head
was `b0b7b0ede307c6bf2ed86f713ea706a370da28f7`; its body describes an older
implementation head. Neither is treated as merged or deployed evidence.
The retained intent is complete batched acquisition, counts-only output,
draft partition, failure-before-armed precedence, the inclusive two-hour stall
boundary and last-good preservation on failure.

The [December 4 destination decision][destination] puts repo-side automation
in an agent-bridge blueprint pack of workflows plus config, stampable onto
other repos. The [engine correction][boundary] keeps PR/CI interpretation out
of the engine. The [retirement execution map](powershell-retirement-map.md)
applies; no new feature or dependency is added to slipgates-fleet.

## Purpose and scope

`fleet-inflight.json` is a proposed bounded overview of **repository work**,
not agents, people, available machines, launch capacity or productivity.
The counting unit is one open PR, deduplicated by immutable repository identity
and PR identity inside the private reducer. Several sessions on one PR still
count once; one session on two PRs does not collapse those PRs.
Issues without a PR, closed/merged PRs and pending launch requests do not count.
This is not the F7 work-in-progress admission limit, which has its own scope.

The native app would put a small "Work in flight" overview beside the fleet
session view, with separate source and freshness labels. It must not replace
the session roster or imply that a pending PR has a working builder.
The public roadmap may consume an independently approved redacted projection;
an authenticated project summary and public publication are separate gates.

The existing [public working-agent stats design](public-fleet-stats.md) remains
canonical for agents working and cost. Its role counts, 30-second cache and
owner-accepted small-count risk do not authorize this different PR feed.
No cost, role breakdown, people count or historical throughput belongs here.

## Proposed counting contract

These names and rules are a blueprint proposal, not a claim about the legacy
file's exact schema or an implemented protocol. A complete capture partitions
all open PRs into drafts and five mutually exclusive non-draft buckets.
Apply the following order once per PR:

| Bucket | Required evidence |
|---|---|
| `blocked` | A known hold, unresolved review thread, or a failed current-head required check/gate. It wins over armed and stalled. Unknown provider results are not a known failure. |
| `stalled` | Not blocked, and at least 7,200 seconds since the last recorded material progress. It wins over armed; an old auto-merge request cannot hide a stall. |
| `armed` | Neither preceding bucket applies, and the provider confirms an existing auto-merge request for the captured PR/head. This is a descriptive request, not proof of permission or imminent merge. |
| `ready` | Neither preceding bucket applies; an authoritative exact-head Quality audit confirms accepted reader compliance, alongside all required checks, no holds/unresolved threads and a clean base comparison. The snapshot never grants readiness itself. |
| `pending` | Complete evidence positively says work is still pending, such as queued/running checks, required receipts confirmed absent by the authoritative audit, or an unfinished base comparison. It is not the fallback for unreadable evidence. |

The current contributor rules explicitly warn that reader enforcement is stale:
green evaluator status alone does not prove reader compliance. Raw receipt
statuses cannot establish poster, model family, independence or exact-head
acceptance. A versioned, authenticated Quality-audit input binding is therefore
missing and blocks activation of this five-bucket proposal. Its owner must
define complete positive/negative evidence and head/policy invalidation.
Missing audit coverage invalidates capture; it is not `pending` or a machine
substitute for Quality judgment. The reducer tests use fixtures until admitted.

Drafts are counted separately even when their checks fail or they are old.
The invariant is: total open PRs equals drafts plus the five primary counts;
non-draft total equals the five primary counts. Every count is a bounded
nonnegative integer. Valid complete empty input produces real zeroes;
missing, partial or inconsistent input produces no new successful snapshot.
An armed request on a blocked or stalled PR contributes only to that primary
bucket, never to a second armed subtotal.

Recommended material progress is a new source head, a head-bound check
transition, a qualified head-bound receipt, or an observed hold/thread/base
transition relevant to the accepted policy. Creation is the initial progress
event. Comments, fetches, heartbeats and reserialization do not reset the clock.
Track original event time in protected repo-side state; generic PR `updatedAt`
alone cannot prove this definition. Missing initial history must be explicitly
bootstrapped or remain unavailable, not assigned the current time.

The private capture fixes the configured repository set, policy revision,
heads and acquisition window. Paginate every outer and nested connection;
validate counts, cursor progress, uniqueness, status vocabulary and required
field coverage before reduction. A missing page, denied repo, quota refusal,
duplicate conflict or changed head invalidates the whole capture. Provider
reads are not an atomic transaction: use bounded reconciliation to prove the
selected open-PR set and head-bound observations still match. Otherwise publish
nothing, not a mixed-generation "fleet total".

No request to render or read the overview performs a GitHub search, invokes a
merge-rule evaluator or repairs missing session facts. Acquisition is bounded
repo-side background work; use events plus a coalesced reconciliation schedule,
ETags/conditional reads, per-role quota budgets and explicit incomplete results.
This proposal adds no worker polling permission.

## Privacy and freshness

Proposed public allowlist: schema version, availability, source watermark,
generation time, expiry, total open, draft total, non-draft total and the five
primary counts. Available values satisfy the partition invariants; unavailable
values are null, never zero. Unknown/duplicate keys, numeric strings, negatives,
overflow, non-finite numbers and oversized output fail validation.

Build a new public object from that allowlist, never serialize a provider
response or private summary object. Forbid repository/project/account names
and IDs, PR/issue IDs and URLs, heads, branches, titles, labels, people,
session/machine/role identities, paths, prompts, transcripts, tokens and raw
errors. No hashed identifiers, arbitrary grouping/filter keys, free-form
reasons, per-repo counts or private metadata in validators/ETags.
Private diagnostics use fixed bounded reason codes; public errors reveal none.

Counts can still disclose private workload and permit differencing, especially
in small cohorts. Public inclusion needs a separately approved publication
cohort and person-controlled admission/withdrawal; installing a pack, sharing
the roster or launching a session is not consent. The initial repo-side build
targets agent-bridge only. It adds no private Fleet inclusion by default and
does not reuse or widen the legacy roadmap writer credentials.

Recommended collection interval is at most five minutes, with fifteen-minute
validity from the oldest complete source watermark, not from upload completion.
Before accepting timings, bound acquisition and scheduling delay and require
validity to exceed two collection intervals plus those bounds. Over-budget
capture refuses publication; missed cycles still expire honestly. Generation
time records successful reduction after all pages complete; it must not renew
old source validity. These defaults await acceptance and do not promise the
session roster's sub-second or two-second visibility targets.

Validate before an atomic replace of one complete generation. A failed read,
reduction or write preserves the previous successful bytes AND timestamps;
record failure privately. Other independently valid legacy outputs may update,
but success logs name only outputs actually committed. Readers independently
expire last-good values and show "Work in flight unavailable", with last-update
time if known. A new HTTP read, `304`, app restart or stopped polling never makes
old data fresh. A public serving adapter returns the fixed null/unavailable
representation after expiry; it cannot serve old counts as live.

## Engine, roster and node continuity

The blueprint owns repository selection, PR/check interpretation, accepted
receipt-policy consumption, progress accounting and the reducer. Its standalone
producer source, tests and command host travel with the stampable pack; they do
not live in or depend on this repo's Quality merge evaluator. Quality retains
reader-audit custody, gating and arming; the pack only consumes admitted audit
evidence. The engine owns generic durable
state, scoped observations, roster projection and notification to an exact
session ID. None of these counts arms, merges, launches, ends, routes to a role
or changes grants, trust, permissions, caps or kill switches.

The [single roster read boundary](roster-consumer-boundary.md) and
[field inventory](roster-contract.md) remain canonical. Their `assignment`,
`completion`, `git` and observation fences are session facts, not this public
aggregate. Do not insert PR buckets into `state`, `displayRole` or machine
capacity. A project-summary binding through that one read surface is a
**missing integration**, to be agreed with its owner, not a new wire field here.
Until it exists, a native card may be built with fixtures but remains unwired;
it must not fetch `fleet-inflight.json`, HA, provider APIs or status files as a
side-read fallback. Public JSON is a projection, never the roster's authority.

Where it runs: acquisition/reduction runs in repository automation, never a
named VM, user task or always-running Fleet worker. Rendering runs in the app;
the approved generic observation projection is served through the roster.
Where state lives: protected, repository-scoped service/workflow storage holds
private progress and capture revisions; the engine's accepted durable store
behind the relay holds admitted observations. Public storage holds only
redacted bytes with expiry. The exact stores/admission are implementation
prerequisites, not new host filesystem paths or permissions chosen here.
When a node leaves: repo automation continues independently; replacement
workers recover protected progress, not a local ledger. Lost input/history
or unavailable observation service makes the affected overview unavailable.
A surviving roster node cannot manufacture coverage or refresh timestamps.

## Built versus missing at the design cut

Baseline: [agent-bridge main][baseline], December 5, 2026 PT; source evidence,
not installed or hosted verification.

| Present | What remains missing for this feature |
|---|---|
| [Quality command registry](../../tools/AgentBridge.Quality/CommandRegistry.cs) and [offline snapshot planner](../../tools/AgentBridge.Quality/IssueReconcileCommand.cs) | Reusable standalone-command pattern, not an in-flight acquisition/reducer/publisher. |
| [PublicFleetStats](../../src/AgentBridge.Relay/PublicFleetStats.cs) and [PublicFleetEndpoint](../../src/AgentBridge.Relay/PublicFleetEndpoint.cs) | Working-agent reducer and default-OFF public route exist; neither counts PRs nor accepts this snapshot. Do not extend that route by passing through repo data. |
| Roster consumer boundary and field inventory | Session-fact design and implementation work exist; project-summary admission/read binding, complete PR coverage and native overview wiring are not established. |
| Quality's manual reader verification | An authoritative machine-readable exact-head audit contract for this reducer is not established; evaluator green is insufficient. |
| Fleet PR 1624's described producer | Prior proposed behavior only, not a landed product producer, blueprint stamping or live publication proof. Its Python is not imported here. |

Startup discovery read all 226 open agent-bridge PR records in one paginated
GraphQL batch, without CI/status polling. No title/body/listed path identified
this design. [PR 5128][p5128] has 474 changed files with only 100 returned:
its complete file scope is unknown, so this is not a universal no-overlap proof.
The dedicated document here avoids every returned changed path.
The [role ingress PR][p5238] owns roster protocol ingress;
[backlog projection][p4892] and [backlog UI][p4899] own separate delivery facts.
[Notify-owner design][p5479] is separate. R8n-ROSTER-SLICE-1 and
[the roster epic][roster] keep their files; no roster implementation is taken.
Before a build slice, its lead must resolve actual owner/path overlaps from
the then-current scope, not infer custody from this dated inventory.

## Small implementation slices

All paths below are proposed **new files** unless explicitly marked existing.
Estimates include tests and doc changes; every slice stays below 400 WHOLE
additions plus deletions, measured against its authorized base. Split further
when measured size requires it. Each slice is admitted and lands separately
from fresh main only after its recorded dependencies land; these are not
dependent PR stacks or permission to launch builders. External contract/store
dependencies must be resolved first. Shared shell/wire/store files require
explicit owner coordination; no slice enables public publication.

1. **Closed snapshot model and validator, 180-300 WHOLE.**
   Files under new `blueprints/fleet/inflight/`:
   `src/FleetInflight/FleetInflight.csproj`,
   `src/FleetInflight/FleetInflightSnapshot.cs`,
   `tests/FleetInflight.Tests/FleetInflight.Tests.csproj`,
   `tests/FleetInflight.Tests/FleetInflightSnapshotTests.cs`.
   Tests: exact allowlist, unknown/duplicate fields, bounds, partition sums,
   unavailable nulls, expiry and identifiers rejected. No acquisition.
   Pack-relative paths in 2-6 and 9 use that same prefix; the project and tests
   are independently buildable/stampable, not Quality-tool dependencies.
2. **Pure PR reducer, 220-350 WHOLE; depends on 1.**
   Files: `src/FleetInflight/FleetInflightReducer.cs`,
   `tests/FleetInflight.Tests/FleetInflightReducerTests.cs`.
   Tests: draft partition, precedence, armed suppression, 7,199/7,200-second
   boundary, duplicate PRs and unknown-versus-complete-empty. No live calls.
3. **Capture acquisition, 250-390 WHOLE; depends on 1-2.**
   Files: `src/FleetInflight/FleetInflightCapture.cs`,
   `tests/FleetInflight.Tests/FleetInflightCaptureTests.cs`.
   Tests: outer/nested pagination, cursor loop, denied scope, head drift,
   bounded reconciliation, audit-coverage refusal and fixed diagnostics.
   Live acquisition additionally depends on the Quality owner's admitted
   audit contract and provider transport/auth binding; fixtures build before
   that admission. Do not modify or import merge-rule evaluation.
4. **Protected progress/history, 220-360 WHOLE; depends on 3.**
   Files: `src/FleetInflight/FleetInflightProgress.cs`,
   `tests/FleetInflight.Tests/FleetInflightProgressTests.cs`.
   Tests: event dedupe, head/policy binding, initial-history gap, restart and
   comment/heartbeat non-progress. Requires an accepted protected store seam;
   missing store refuses, never a machine-local ledger.
5. **Atomic redacted publisher, 220-360 WHOLE; depends on 1-4.**
   Files: `src/FleetInflight/FleetInflightPublishCommand.cs`,
   `src/FleetInflight/CommandRegistry.cs`, `src/FleetInflight/Program.cs`,
   `tests/FleetInflight.Tests/FleetInflightPublishTests.cs`,
   existing `src/FleetInflight/FleetInflight.csproj` from 1 for the entry point.
   Tests: failed late page/write keeps bytes and timestamps, concurrent
   generation fence, exact output and truthful partial-success logging.
   Use standalone self-registration, borrowing the pattern, not the Quality
   evaluator dependency; output admission/credentials remain separate.
6. **Blueprint workflow/config binding, 180-300 WHOLE; depends on 5.**
   Pack files: `workflow.yml`, `config.yml`,
   `tests/FleetInflight.Tests/FleetInflightWorkflowTests.cs`;
   plus `blueprints/fleet/README.md` and the agent-bridge-specific binding
   `.github/workflows/fleet-inflight.yml`. Stamping includes source, project,
   tests, workflow and config, not just a reference to unstamped repo tools.
   Tests: offline workflow/config contract cases in
   the pack test file.
   Agree the pack layout first. Preserve main-only trusted execution, no PR
   code with writer secrets, least privilege, coalescing and explicit failures.
   Sensitive workflow paths need the normal two-family gate.
7. **Generic project-summary roster binding, 250-390 WHOLE.**
   Depends on 5 and external roster-owner admission of project-summary
   scope/wire/observation custody, including the outcomes of [PR 5238][p5238]
   and R8n-ROSTER-SLICE-1. Do not take those owners' files or unresolved scope.
   Candidate files: `src/AgentBridge.Roster/ProjectSummary.cs`,
   `tests/AgentBridge.Roster.Tests/ProjectSummaryTests.cs`.
   Tests: authenticated project scope, revision/expiry, node loss and a
   consumer refusing any side read. The roster owner chooses the actual
   adapter/wire paths; split its producer and projection if needed. Not ready
   for implementation before that contract/custody, and no CI parser in engine.
8. **Native overview card, 180-320 WHOLE; depends on 1.**
   Fixtures may precede 7; real wiring additionally depends on 7 and its
   external roster-owner contract/ingress admission.
   Files: `src/AgentBridge.App.Core/FleetInflightViewModel.cs`,
   `src/AgentBridge.App/FleetInflightView.xaml` and its code-behind,
   `tests/AgentBridge.App.Tests/FleetInflightViewModelTests.cs`.
   Tests: expiry while visible, unavailable not zero, draft label, scope change
   and separation from agents/capacity. Shell attachment is a later <=200-WHOLE
   cut after 7, using the app/roster owner's chosen existing fleet-view file;
   no guessed shared-shell edit or hidden network fallback in this cut.
9. **Public read policy, 180-300 WHOLE; depends on 5.**
   Files: `src/FleetInflight/FleetInflightPublicRead.cs`,
   `tests/FleetInflight.Tests/FleetInflightPublicReadTests.cs`.
   Tests: strict redaction, fixed response, atomic expiry, no identifier-based
   cache keys and withdrawal. A pure adapter over redacted bytes, not a relay
   endpoint. Live serving depends on explicit cohort/consent/store/destination
   decisions and a separate caller cut; the working-agent route stays unchanged.
10. **Stampable roadmap client, 180-300 WHOLE; depends on 1, 6 and 9.**
    Files: `blueprints/fleet/web/inflight.js`,
    `blueprints/fleet/web/inflight.test.mjs`,
    existing `blueprints/fleet/README.md` from 6.
    Tests: strict schema, expired/offline/hidden-tab clearing, safe labels and
    no automatic legacy fallback. This is a proposed pack module, not a port
    or edit of the roadmap repo. Its owner admits the later caller cut there.
    Authorized disposable-VM acceptance later proves node loss and recovery;
    no stress/soak run or test agent on live machines.

Open inputs for later admission: exact schema/bucket vocabulary and progress
history bootstrap, authoritative Quality-audit input, accepted cadence/expiry
and acquisition-delay bounds, protected storage and generic
project-summary seam, pack layout, public cohort/consent/withdrawal and serving
destination. Leads route these to the deciding authority. No defaults here
change effective policy, grant a publisher or claim beta-exit completion.

[legacy]: https://github.com/danswett/slipgates-fleet/pull/1624
[destination]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-engine-boundary-blueprint-pack
[boundary]: https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349
[baseline]: https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9
[roster]: https://github.com/danswett/agent-bridge/issues/5040
[p5128]: https://github.com/danswett/agent-bridge/pull/5128
[p5238]: https://github.com/danswett/agent-bridge/pull/5238
[p4892]: https://github.com/danswett/agent-bridge/pull/4892
[p4899]: https://github.com/danswett/agent-bridge/pull/4899
[p5479]: https://github.com/danswett/agent-bridge/pull/5479
