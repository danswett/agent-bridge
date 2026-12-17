# Blueprint pack: offline refill launch-request producer

**Design only; not implemented or enabled by this document.**
**Offline preview availability: not implemented. Live admission availability:
unavailable and default-off.**
Part of [session launch reliability](https://github.com/danswett/agent-bridge/issues/5292).
This is the canonical refill-producer design, not a port of
[Fleet PR 1632](https://github.com/danswett/slipgates-fleet/pull/1632).
Its title, body and six changed paths were read once; its code was not imported.
No Fleet files, workflows, grants, host settings or launch caps change here.

## 1. Purpose and boundary

A refill producer answers: given a complete, caller-fetched work snapshot and
caller-authored packets, which additional builder requests could fill the
documented builder floor without conflicting with existing work? It returns
bounded proposals and explicit reasons for every candidate it considered.
It does not fetch issues, write packets, acquire claims or launch agents.
Offline means no GitHub, roster, host, relay, credential or process calls.

The [engine-boundary correction](https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349)
and [blueprint-pack destination](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-engine-boundary-blueprint-pack)
control placement. F7 issue ordering, slice form, holds, hot-file exclusions,
packet selection and reviewer-family policy belong to the agent-bridge
**blueprint pack**, stampable onto other repositories. They do not become
GitHub-specific policy in the generic host.

Proposed native implementation: small offline components and a self-registering
command in `tools/AgentBridge.Quality`, used by pack workflows/config.
That is a repository-side native executable, not a new PowerShell wrapper.
Stamped repositories must obtain its signed, versioned native release artifact
bound by digest in the approved pack revision, not clone agent-bridge or Fleet
at runtime. The existing signed Quality-tool distribution is prior art, not
proof that this command is packaged. Publication and pack artifact verification
are explicit integration prerequisites. A later live submitter uses a separate
native blueprint executable and action scope, not the merge/receipt tool.
The product engine supplies generic work admission, durable records, claims,
session-ID notification and launch/end; the receiving host enforces authority.
The [two-home map](https://github.com/danswett/slipgates-fleet/blob/main/docs/design/f-lane-engine-map.md#the-two-homes)
owns this split. The older engine-owned review/CI-planning wording in
[portable fleet](beta-p0-portable-fleet.md) is not expanded by this note.

**Preview is not authority.** A future live consumer must independently recheck
current policy, snapshot freshness, work ownership, capacity and person-issued
authority before generic engine admission. A successful preview authorizes
neither a launch nor a PR receipt, comment, status, arm or merge.

## 2. Inputs

Use one bounded, versioned snapshot, read completely before producing output.
The exact serialization is proposed, not an already supported wire format.
Required logical fields are:

- Repository/provider identity, base reference, immutable pack revision/digest,
  snapshot identity, observation time and explicit completeness for every input.
- Ordered candidate issues, known state and labels, parent epic and priority/rank
  evidence, slice outcome, acceptance criteria, expected files, size estimate,
  hold group, model/profile requirements and end conditions.
- Complete in-flight work and launch reservations, including unresolved requests,
  exact work identities and expected files/groups. A missing session is not
  proof that an issued launch did not happen.
- Builder target/floor, known working count, total live/reserved count and
  remaining admissible slots. The floor is desired occupancy, not a capacity
  grant; queued/starting/unknown launches consume slots even if not Working.
- A complete reviewer-availability block, with each family explicitly known
  nonnegative or unknown; complete sensitivity evidence from the applicable
  policy; and documented hot-file rules.
- A caller-authored packet catalog: immutable artifact identity/digest, issue
  binding, role, repository/base/workspace binding and reviewed launch settings.
  The preview takes packet references/metadata, not credentials or prompt text.

The caller supplies bounded input limits; the parser rejects unsupported
versions, duplicate fields, invalid identities, negative/overflowing counts and
oversized input. Missing or incomplete global evidence is HOLD, never an empty
array, zero builders, unlimited slots or a successful empty plan.
Explicit complete empty input is valid and means no work.
An absent/incomplete reviewer block or missing sensitivity-policy evidence is
global HOLD. An explicitly unknown count for one required family is instead a
candidate-level reviewer-capacity-unknown decision; no slot is invented.

Ordering is a pack responsibility. For the current product-only F7 direction,
use the approved parent epic's numeric Rank, ascending, then issue number;
proven-unranked items follow ranked items. See the
[priority-board decision](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-5-f7-numeric-rank).
Unknown parent/rank evidence is not proven-unranked. The producer consumes an
already ordered snapshot; it neither reads a Project nor invents a priority.
Other stamped repositories use their own approved mapping.

Packet content is authored upstream, not generated from arbitrary issue text.
Absence or mismatch gives a visible needs-packet decision and processing
continues to later candidates. An estimate within 400 lines is not proof of a
future PR's WHOLE count, and a declared sensitivity flag cannot replace policy.

## 3. Planning and outputs

First validate the whole snapshot and normalize work identities. Identical
duplicate candidates collapse once; conflicting duplicates make the snapshot
HOLD before any proposals are emitted. Seed occupied identities, groups, files
and capacity from all in-flight and unresolved work, not just visible builders.

Consider each distinct candidate once in caller order. Apply existing slice,
hold/group and hot-file rules, then packet/settings validation and capacity.
Explicitly unknown sensitive-family capacity refuses that candidate, not the entire
otherwise valid snapshot. A sensitive proposal reserves each required family
in the hypothetical plan; ordinary proposals also obey their applicable
review policy. Later candidates cannot reuse those planned reviewer slots.
Reservations in this preview are arithmetic only, not engine claims or quotas.

Define occupied builders as the distinct union of all live builders, queued,
starting and unknown launches, and unresolved refill reservations. Working
builders are a subset, never counted twice. The positive floor deficit is the
floor minus that occupied count, clamped at zero. Bound proposals by the smaller
of that deficit and known remaining admissible slots. Never increase a cap to
meet the floor. Only an accepted candidate occupies a new planned slot/group/file;
needs-packet and invalid-record skips do not consume a refill slot or terminate
the pass. Include decisions for candidates deferred because capacity is full.
Re-running identical input produces the same ordered semantic plan.

Output has a version, snapshot/pack binding, explicit hypothetical and
non-authoritative markers, proposals, per-candidate decisions and counts.
Each proposal identifies its work, builder role, exact packet reference/digest,
repository/base/workspace binding, settings requirements and policy evidence.
It contains no target-machine name, live session ID, secret or executable shell
expression. Placement is left to the native engine's fresh offers and gates.
Record no claim acquisition, started session or independent-review receipt.

Distinguish complete-plan, valid-empty-plan and HOLD. Candidate reasons include
already-in-flight, held, group-conflict, hot-file-conflict, needs-packet,
invalid-packet, reviewer-capacity-unknown, reviewer-capacity-full and
builder-capacity-full. They are proposed closed categories, not existing host
exit codes. Parse/completeness failure returns HOLD with no proposals.
Candidate skips remain visible even when a later proposal succeeds.
An output-write failure is a failure, never a successful planned/written count.

The Fleet PR describes an eight-line processed Chief queue shape. Preserve its
intent as input/output evidence, not a second copy of that queue contract.
The new preview is a versioned native artifact; it does not write the Chief's
OneDrive launch queue or translate into its live request files.
No live-path opt-in is provided by the offline command.

## 4. Storage, continuity and failure rules

Offline previews run in the caller's owned workspace on any eligible node.
The artifact is a disposable, caller-owned export, not authoritative fleet state.
Publish a complete sibling temporary file followed by an atomic, no-overwrite
commit under an explicitly selected preview root. Refuse traversal/alias paths,
reparse points in the root or ancestors and escapes discovered at commit time.
Use exclusive creation and a race-safe root/handle boundary, not a path-string
check followed by unrestricted write. An existing different artifact refuses;
an identical existing artifact may be reported as already-present, never newly
written. Remove only the exact temporary file created by this attempt.

If the preview node leaves, no launch or reservation exists to recover.
Another caller can reproduce the preview from the same immutable inputs.
Lost or damaged artifacts never imply successful publication or launch.
No scheduler, named VM, shared mutex or OneDrive file is a system of record.

For a later live path, authoritative proposal/admission/effect records and
claims belong in the product-owned account/project store behind the relay,
as specified by [portable fleet's continuity contract](beta-p0-portable-fleet.md#4-native-interface-contract-and-node-continuity).
Keep only work/artifact digests and bounded metadata there; prompt content uses
the separately approved launch-intent path, not this preview store.
Unavailable durable state is HOLD. A node replacement must reconcile the same
stable operation and payload digest, retaining unresolved reservations.
Lease expiry, a missing roster row or a lost response never permits a second
launch or a different target. Offline artifact names are not live request IDs.

The [native launcher](native-launcher.md) owns execution, request binding,
queueing, source/target rechecks, claims, process identity and restart outcomes.
The [fleet role-permission contract](fleet-launch-by-role.md) owns role authority.
This design supplies neither a new grant nor a new launch path.
Keep person-only trust/permission answers, kill switches, receiving-host caps,
work-preservation gates and no retry after uncertainty. An unsupported requested
launch feature, including end-when-idle, refuses; never drop it silently.

## 5. Built versus missing

Verified at agent-bridge main
[`3b8d77fb`](https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9):

| Evidence | Present source or design | Still missing for this producer |
|---|---|---|
| [slice-form-check](../../tools/AgentBridge.Quality/SliceFormCheckCommand.cs) | Offline nine-field linter, including caller-supplied size; no authority | Reusable bounded parsing/validation seam; packet binding and whole-snapshot validation |
| [dispatch-hold-plan](../../tools/AgentBridge.Quality/DispatchHoldPlanCommand.cs) | Hypothetical group/hold planning and explicit reviewer-family slots | Refill arithmetic, hot-file integration, packet continuation and proposal output |
| [command registry](../../tools/AgentBridge.Quality/CommandRegistry.cs) | Native self-registering repo-tool command pattern | Offline refill command and pack workflow/config integration |
| [request store](../../src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs) | Durable principal-path request metadata, bounded used IDs, forward states, watches | Generic product work-admission/state integration; not an offline proposal store |
| [fleet launch CLI](../../src/AgentBridge.Host/FleetLaunchCommands.cs) | Existing native grant-based launch and truthful uncertain receipt handling | No refill consumer; proposed launcher features are not all supported by this CLI |
| [Fleet PR 1632](https://github.com/danswett/slipgates-fleet/pull/1632) | Open proposal reports validator, serializer, shadow writer and refill tests | Not agent-bridge implementation, installed proof or an approved code port |

The startup overlap batch inspected the named
[busy-delivery PR](https://github.com/danswett/agent-bridge/pull/5462),
[keeper PR](https://github.com/danswett/agent-bridge/pull/5478),
[role-permission slices PR](https://github.com/danswett/agent-bridge/pull/5457)
and [launcher PR](https://github.com/danswett/agent-bridge/pull/5313),
plus launch/blueprint search results. The launcher design is now on main.
None of those named designs supplies offline refill policy; their files remain
untouched. The broad launch search was partial, not an exhaustive open-PR census.
Future builders must check their exact source/test custody and current canonical
designs before accepting any slice; this plan is not a file reservation.

## 6. Small buildable slices

Every estimate below is additions plus deletions, including tests/docs/callers,
strictly below the assigned 400-line soft cap. Measure the actual diff under
[the register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#pr-size-caps)
and [sensitive paths](../../quality/merge-rule.yml); the repository wins.
Paths marked new are proposed, not claimed shipped. Tests fail first.
No slice imports the Fleet module or edits the four named PRs' design files.
All implementation slices below touch sensitive tool, test, workflow, build or
relay paths and require two independent-family exact-head reads. Every existing
file edit requires current writer custody; every new path requires an overlap
check before claim. Neither this forecast nor self-review is a receipt.

1. **Shared policy seams, 280 WHOLE.** Files:
   `tools/AgentBridge.Quality/SliceFormCheckCommand.cs`,
   `DispatchHoldPlanCommand.cs`, new `SliceFormPolicy.cs`, new `DispatchHoldPolicy.cs`;
   existing `tests/AgentBridge.Quality.Tests/SliceFormCheckCommandTests.cs` and
   `DispatchHoldPlanCommandTests.cs`. Extract reusable pure helpers without changing
   existing command output/refusals. Test unchanged nine-field checks, incomplete
   arrays, duplicate keys, holds and family reservations. Overlap: existing repo-tool
   policy owners; obtain custody first. No dependency.
2. **Snapshot and packet contract, 300 WHOLE.** New
   `tools/AgentBridge.Quality/RefillSnapshot.cs` and
   `tests/AgentBridge.Quality.Tests/RefillSnapshotTests.cs`.
   Strict bounded parsing and immutable packet/work binding; tests for incomplete
   global input, invalid counts, duplicate identities, wrong pack/repo/base, missing
   packet and unknown-versus-unranked evidence. Depends on 1; no provider calls.
3. **Pure refill planner, 350 WHOLE.** New
   `tools/AgentBridge.Quality/RefillPlanner.cs` and
   `tests/AgentBridge.Quality.Tests/RefillPlannerTests.cs`.
   Use 1/2; test held/hot-file/group conflicts, distinct work dedupe, missing packet
   followed by valid work, sensitive-family exhaustion, unresolved launches, floor
   deficits and no cap inflation. Overlap: F7 policy only; no placement optimizer.
4. **Deterministic preview serializer, 220 WHOLE.** New
   `tools/AgentBridge.Quality/RefillPreview.cs` and
   `tests/AgentBridge.Quality.Tests/RefillPreviewTests.cs`.
   Depends on 2/3. Test stable semantic ordering, complete skip decisions, HOLD
   versus valid empty, digest binding and absence of secrets/prompt content.
   Not a live launch-request or reviewer-verdict serialization.
5. **Safe no-overwrite artifact writer, 340 WHOLE.** New
   `tools/AgentBridge.Quality/RefillPreviewWriter.cs` and
   `tests/AgentBridge.Quality.Tests/RefillPreviewWriterTests.cs`.
   Depends on 4. Isolated temp-root tests cover traversal, ancestor/reparse escape,
   concurrent same/different writers, commit-time root substitution, interrupted
   writes, write refusal and exact-owned-temp cleanup. No live queue opt-in.
6. **Offline native command, 280 WHOLE including its per-verb JSON pin.** New
   `tools/AgentBridge.Quality/RefillPreviewCommand.cs`,
   `tests/AgentBridge.Quality.Tests/RefillPreviewCommandTests.cs` and
   `tests/AgentBridge.Quality.Tests/CommandPins/<verb>.json`; update only this
   design's offline-preview availability statement. Depends on 1-5.
   Self-register without a shared dispatcher edit. Test invalid arguments, fail-closed outputs, exit
   propagation and successful preview with host/provider access absent.
   Run existing `CommandPinTests` and `CommandRegistryTests` for pin inventory,
   help and dispatch compatibility.
7. **Pack preview caller, 180 WHOLE.** New
   `.github/workflows/refill-preview.yml`, new
   `blueprints/refill-preview.config.json` and new
   `tests/AgentBridge.Quality.Tests/RefillPreviewWorkflowTests.cs`.
   Depends on 6, signed artifact publication/verification and separately accepted
   pack location/schema. Consume a supplied snapshot; no GitHub/host fetching
   or write privileges. Test native caller,
   explicit config/tool-version/digest binding and no live option. No
   stamping/activation is implied.
8. **Generic admission seam, 360 WHOLE.** Proposed new
   `src/AgentBridge.Relay/Coordination/WorkProposalAdmission.cs` and
   `tests/AgentBridge.Transport.Tests/WorkProposalAdmissionTests.cs`.
   Depends on separately implemented, accepted durable account/project state,
   authenticated action scope and atomic claims/effect admission. Add only generic
   work/operation/digest admission, no issue labels or F7 logic. Test concurrent
   duplicate/conflicting proposals, stale fences, store failure, node loss and
   unresolved effects retaining capacity. Overlap: native-state/claims owners;
   extend their canonical seam instead if one already ships. This is not a
   one-PR implementation of the missing state service.
9. **Separate native blueprint executable scaffold, 220 WHOLE.** New
   `tools/AgentBridge.Blueprint/AgentBridge.Blueprint.csproj` and `Program.cs`;
   existing `AgentBridge.slnx`, `tests/AgentBridge.Quality.Tests/AgentBridge.Quality.Tests.csproj`
   and `quality/catalog.yml`; new
   `tests/AgentBridge.Quality.Tests/BlueprintCommandTests.cs`.
   Depends on a separately accepted signed artifact publication/distribution
   contract. Tests cover empty command set, unsupported/live arguments refusing,
   native packaging inventory and no merge/receipt commands or publisher scope.
   No adapter or authority is added; shared build/catalog custody is required.
10. **Default-off pack-to-engine adapter, 350 WHOLE.** New
   `tools/AgentBridge.Blueprint/RefillAdmissionAdapter.cs`; update its `Program.cs`;
   new `tests/AgentBridge.Quality.Tests/RefillAdmissionAdapterTests.cs`.
   Depends on 6/8/9, a separately approved authenticated native submission interface,
   current policy/snapshot reader and role-permission/native-launch prerequisites.
   Recheck before submitting one stable work operation; tests cover drift, revoked
   authority, stale capacity, unsupported settings and lost answers without resend.
   Packet loading stays caller-side under existing launch limits. No generic host
   interprets F7 policy; no worker gains provider publishing authority.
11. **Separate cutover evidence, 200 WHOLE.** Update only
    `.github/workflows/refill-preview.yml`, `blueprints/refill-preview.config.json`,
    its focused workflow tests and this design's live-admission availability
    statement, after 10 and a separately recorded go-live decision.
    Test default-off, dry-run/live separation,
    same-operation reconciliation and pause refusing new effects while preserving
    unresolved work. Quality/SRE own any authorized disposable-Azure acceptance;
    no stress/test-agent runs on live machines. Fleet deletion/retirement is a
    separate owner-scoped packet, not work authorized by this plan.

Pack schema/location, native submission and durable-state dependencies remain
explicit integration gates, not new owner decisions. The offline slices can land
without live grants, role succession, host changes or a Fleet feature.
No slice or this document changes F7 LIVE/caps or satisfies the epic's week-long
launch-reliability acceptance bar.
