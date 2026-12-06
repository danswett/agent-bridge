# Shadow finding-to-request classifier for the blueprint pack

**Design only, December 5, 2026 PT.** Part of
[session launch reliability](https://github.com/danswett/agent-bridge/issues/5292).
No executable code, workflow, launch, reader commission, permission, configuration
or activation changes with this document.

This is the design re-cut of
[Fleet PR 1638](https://github.com/danswett/slipgates-fleet/pull/1638),
not a port of its PowerShell module. Its title, body and four-file list were read
at head `2c1ee9346006f4a98cb56f1011d942d6fcccefb9`; no source diff was imported.
The behavioral description below comes from that PR body, not a claim that its
implementation has landed, passed independent review or run live.

## 1. Purpose and the two homes

A repository watcher already holds findings about a particular PR and head.
The classifier turns those findings into **proposed requests**, or an explicit
reason why no request can be prepared. It never gathers evidence or acts.
For example, a supplied CI failure can propose a fixer packet; a new reviewable
head can propose the required reader packets. Classification is not admission.

The newer [engine-boundary and blueprint-pack decision][boundary] controls:

- The installed engine owns generic session health, durable state, roster,
  messaging, launch/end, claims and final action enforcement.
- PR/CI interpretation, review policy, receipts, failure routing and slice/brief
  policy belong to repository automation. The blueprint pack is workflows plus
  config in **agent-bridge**, stampable onto other repositories.

Consequently, the **PR finding classifier belongs to the blueprint pack**, using
a native, compiled repository-policy component, proposed under
`tools/AgentBridge.Quality`. It does not belong in the generic host supervisor.
The host consumes only a separately authorized native launch request, not PR
statuses, verdict text, GitHub credentials or a repository policy interpreter.

The [retirement execution map](powershell-retirement-map.md#destination-and-evidence-rules)
and [supervisor scope](session-supervisor.md#scope-and-existing-work) agree with
this separation. The older
[portable-fleet contract](beta-p0-portable-fleet.md#3-native-ownership-and-minimal-project-pack)
places broader review planning in the engine; that wording does not override the
newer decision. This document adds no second engine or designated coordinator VM.
No new feature is proposed in slipgates-fleet beyond separately authorized
retirement work.

## 2. Caller-held inputs

The future typed contract takes a bounded immutable batch, a policy snapshot,
an explicit evaluation time and caller-held prior classification history.
These are proposed contract requirements, not a new wire schema.

| Input | Required meaning |
|---|---|
| Subject | Provider and canonical repository identity, PR identity and full exact head. A display title or branch name is not identity. |
| Finding | A supported kind with its source/evidence reference and observed head. An unknown kind is explicit unsupported input. |
| Policy | Validated revision and provenance; required review families, sensitivity and relevant routing rules. Unknown is not non-sensitive. |
| Packet | Complete bounded assignment content or a reference whose content the caller already holds; required fields are validated before producing a candidate. |
| CI evidence | Caller-supplied failed checks and enough attribution to distinguish merge-rule-only failure from an actual build/test failure. Missing check detail is not green or actionable red. |
| P1 evidence | Caller-supplied, attributable blocking finding and exact-head verdict reference. The classifier does not open a verdict file or confer receipt qualification. |
| History | Prior outcomes for the exact repository/PR/head/kind episode, including all its family candidates. Missing required history is unavailable, not an empty history. |
| Currentness | Evidence revision and age information evaluated against the injected time and validated policy. Clock rollback, mismatched heads or expired evidence block candidates. |

The caller owns provider reads, original verdict custody, authenticity checks,
history acquisition and any later persistence. The classifier has no filesystem,
network, roster, credential, clock-reading or process dependencies. A packet path
is not permission for it or the host to open an arbitrary file.

PR bodies, comments and verdict summaries are untrusted content. They cannot
override policy, select a credential, name a different receiving account or add
command-line instructions. Where free text is retained for a later packet, it
remains bounded data, not an executable template or an authority field.

## 3. Classification and outputs

Each validated finding returns one explicit disposition, fixed reason and its
subject/evidence correlation. A candidate disposition may contain several
requests, such as one per required reader family. It contains no launch result.

| Finding | Shadow disposition |
|---|---|
| Actual CI red | Propose a bounded fixer when attributable failure evidence and its packet are complete. Merge-rule-only red routes to Quality, never a code fixer inferred from a policy gate. |
| DIRTY merge state | Propose a merge-main fixer packet, preserving the assigned branch's custody and plain-main-merge rule; do not merge anything. |
| Attributable P1 | Propose a verdict-bound fixer only with a substantive P1 finding for this head and a complete packet. An empty section heading or a none/zero-valued summary is not a finding. |
| Fresh reviewable head | Propose one independent FULL-reader request per required family. Fleet requires both families even if a supplied sensitivity flag says non-sensitive; other repositories use their validated review policy. |
| Other recognized policy decision | Route to its configured owner or Quality with evidence; classification does not make their judgment. |
| Incomplete packet | Return `NeedsPacket` with the exact missing requirement and no request. |
| Invalid, unsupported or unavailable evidence | Return the corresponding explicit problem and no request; never a success-shaped empty result. |
| Already settled episode | Return duplicate/terminal history disposition and no new request. |

Review eligibility must itself be caller-supplied and validated: open, unheld,
non-draft, not actual CI red, with no qualifying verdict or reviewer claim under the
[watcher-launched-reader rule][readers]. A fresh head alone is insufficient.
A merge-rule failure attributable solely to missing required review receipts
does not make a head CI-red for reader planning. Failed review verdicts and all
other eligibility checks still apply; missing or ambiguous failure attribution
is unavailable evidence, not an exemption.
Required families come from the applicable policy; no model name is hard-coded
as a universal default.

The output is a **request plan**, not the host's `LaunchRequestRecord`, a review
receipt or an authorization token. It retains exact head, kind, policy/evidence
revision, proposed role/family and packet correlation. The legacy PR's six-field
launch-request shape is an adapter concern; this design neither republishes it
as a native wire contract nor expands the host protocol.

Every candidate is marked shadow-only. The classifier cannot write a queue,
claim, file, GitHub comment/status, verdict, label or live setting. It cannot
launch, end, send, arm, rerun or merge. Its diagnostic output reports planned,
routed, duplicate, incomplete or rejected, never started or delivered.

## 4. Deduplication, failures and safety

An episode is bound to provider/repository, PR, full head and finding kind.
Its reader-family set is one atomic planned result: suppressing a repeated
episode must not accidentally omit the second required family. Duplicate input
within a batch and caller-held history across batches use the same rule.
Conflicting facts or conflicting history for one episode reject that episode;
they do not depend on input ordering.

Owner/Quality routing and a completed candidate disposition are terminal for
that episode. Only `NeedsPacket` permits re-evaluation with a supplied complete
packet under the same unchanged evidence/policy binding. Changed policy or
evidence requires explicit caller reconciliation, not a fabricated new episode
to bypass terminal history. A new PR head is a new subject, never evidence that
the old attempt failed or its work can be discarded.

The pure evaluator returns proposed history updates alongside plans; it never
persists them. A later caller must commit classification results and reconcile
uncertain publication before attempting any effect. Caller-held process memory
is sufficient for offline shadow evaluation, **not** durable launch deduplication
or an authoritative cross-host ledger.

Malformed top-level batches, invalid policy or unreadable required history fail
the evaluation explicitly with no candidates. Per-finding missing packet or
unavailable evidence is reported individually. Batch size, text/reference lengths,
family count and history size have explicit validated limits; overflow refuses
rather than truncating away negative facts. Fixed reasons and counts avoid
logging raw packets, credentials or private verdict contents.

A later effect adapter must preserve native principal/grant/account binding,
capacity, trust, kill-switch, live routing, claim and preservation checks.
Accepted/queued or unconfirmed outcomes never permit automatic resend, target
switching or a second launch. Unsupported `--end-when-idle` remains a refusal,
not a flag silently removed. The [native launcher](native-launcher.md) owns those
generic queue/claim/lifecycle proposals; this classifier cannot implement or
waive them. Reader verdict custody stays in the [canonical reviewer procedure][verdicts],
not a copied filename/header contract here. Author self-review is never a receipt.
Only the authorized Quality/Chief publication and merge paths may act.

## 5. Built versus missing

Source inventory is pinned to agent-bridge main
[`3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9`][main].
Source presence is not installation, activation or end-to-end proof.

| Foundation | Observed source or remaining work |
|---|---|
| Native repository tooling | `tools/AgentBridge.Quality/Program.cs` and `CommandRegistry.cs` provide compiled, self-registering offline commands. No PR finding-to-request classifier was found there. |
| Generic request ledger | `src/AgentBridge.Host.Core/Launch/LaunchRequestStore.cs` provides request-ID records, repeat/conflict/used/full outcomes and durable metadata. It does not provide this repository classifier or a blueprint policy loader. |
| Native launch boundary | Host launch/send/find surfaces and the native-launcher design exist. The complete proposed queued intent, claim and lifecycle behavior is not claimed shipped by this design. |
| Classifier precedent | Fleet PR 1638 describes a shadow-only PowerShell implementation and offline regressions. It is an open PR at the inspected snapshot, not agent-bridge code or retirement evidence. |
| Pack composition | Typed inputs/results, validated pack policy, caller evidence integration, shadow invocation, durable publication reconciliation and stamping remain missing for this classifier. |

The startup open-PR snapshot contained 226 PRs, read as one paginated measurement.
No classifier design was found. The named
[native-launcher PR 5313](https://github.com/danswett/agent-bridge/pull/5313)
was not open in that snapshot; its design is already on main and remains canonical.
Adjacent open work is not imported:
[busy delivery 5462](https://github.com/danswett/agent-bridge/pull/5462),
[keeper clear/send 5478](https://github.com/danswett/agent-bridge/pull/5478),
[role permission 5457](https://github.com/danswett/agent-bridge/pull/5457) and
[placement 5456](https://github.com/danswett/agent-bridge/pull/5456).
The separate ENG21 Fleet-1632 design assignment has no matching open head in this
snapshot; its writer retains custody. Do not edit its eventual files or claim
its work is absent merely because it is unpublished.

## 6. Small buildable slices

All filenames below are **proposals**, not reservations or shipped APIs.
Each estimate counts additions plus deletions, including tests, docs and callers,
against the merge base. Keep each implementation below the 400-line soft cap;
split before authoring if actual scope grows. Quality tooling, its tests and
workflow/config paths are sensitive under `quality/merge-rule.yml`.
No slice grants activation or permission to write an overlapping owner's files.

1. **Typed offline contract, about 180 WHOLE.**
   Proposed files: `tools/AgentBridge.Quality/FindingRequestInput.cs`,
   `tools/AgentBridge.Quality/FindingRequestResult.cs` and
   `tests/AgentBridge.Quality.Tests/FindingRequestContractTests.cs`.
   Define bounded identities, supported kinds, explicit dispositions and injected
   time/policy/history requirements. Tests first: wrong head, unknown kind, missing
   history, malformed policy and overflow produce explicit errors, no candidates.
   No provider adapter or host protocol edits. Later slices depend on this contract.

2. **Fixer and owner-routing evaluator, about 280 WHOLE.**
   Proposed files: `tools/AgentBridge.Quality/FindingRequestClassifier.cs` and
   `tests/AgentBridge.Quality.Tests/FindingRequestClassifierTests.cs`.
   After slice 1, cover CI red versus merge-rule-only, DIRTY and exact-head P1.
   Tests: substantive P1 versus empty/none/zero labels; missing packet; stale or
   contradictory facts; untrusted packet text cannot change routing or policy.
   Reuse validated policy; do not add GitHub reads or verdict-file access.

3. **Reader-family planning, about 220 WHOLE.**
   Proposed files: `tools/AgentBridge.Quality/FindingReaderPlan.cs` and
   `tests/AgentBridge.Quality.Tests/FindingReaderPlanTests.cs`.
   After slice 1, produce the complete family set only for validated eligible heads.
   Tests: Fleet non-sensitive snapshot still requires both families; ordinary
   configured single-family policy; unknown sensitivity; held/red/draft/claimed
   heads; a changed head invalidates the prior evidence.
   Missing-receipt-only merge-rule failure remains eligible; actual CI red,
   failed review verdicts or unattributed failures do not.
   This is planning, not reader commissioning; preserve the watcher owner's custody.

4. **Episode deduplication and reconciliation plan, about 240 WHOLE.**
   Proposed files: `tools/AgentBridge.Quality/FindingEpisodePolicy.cs` and
   `tests/AgentBridge.Quality.Tests/FindingEpisodePolicyTests.cs`.
   After slices 2 and 3, compose results with caller history and proposed updates.
   Tests: same- and cross-batch duplicates, terminal Owner/Quality outcomes,
   `NeedsPacket` retry, conflicting history, both-family atomic planning and
   policy changes that cannot bypass a settled episode. No ledger files or effects.

5. **Strict native shadow command, about 300 WHOLE.**
   Proposed files: `tools/AgentBridge.Quality/FindingRequestCommand.cs`,
   `tests/AgentBridge.Quality.Tests/FindingRequestCommandTests.cs` and
   `tests/AgentBridge.Quality.Tests/CommandPins/finding-requests-shadow.json`.
   After slice 4, register the proposed `finding-requests-shadow` verb through
   the existing `QualityCommand` pattern, including its required command pin, and
   accept bounded caller-supplied input with machine-readable plans/errors.
   Tests: malformed/oversized input, deterministic repeated output, nonzero
   invalid-input exit, all explicit dispositions and no effect-capable dependency.
   Existing command-pin tests must pass with matching order, arguments, exit,
   output and exact usage expectations; the pin is included in the estimate.
   Avoid editing `Program.cs` or the shared registry; do not add a PowerShell wrapper.

6. **One pack shadow caller and policy fixture, about 360 WHOLE.**
   Proposed files: `.github/workflows/finding-requests-shadow.yml`,
   `.github/blueprints/finding-policy.json` and
   `tests/AgentBridge.Quality.Tests/FindingPackShadowTests.cs`.
   Blocked until slice 5 and explicit Fleet-1632 pack-layout/writer agreement;
   revise proposed paths to its accepted layout, never create a competing loader.
   GitHub runs the workflow from `.github/workflows`, not the proposed policy
   directory. A manual shadow workflow uses caller-held fixtures, runs only the
   native command and emits bounded counts/reasons to its job summary or artifact.
   No raw packet/verdict text, PR comment/status, label, receipt or live queue is
   published. Use only `contents: read`, no write permissions or App credentials.
   Tests: pack/policy revision mismatch, missing inputs, output attribution,
   command failure propagation, restricted permissions and absence of
   launch/publisher credentials or effect steps. Recount the whole workflow,
   fixture and tests before authoring; split if they cannot stay below 400.

7. **Later native handoff contract, about 220 WHOLE, separate commission.**
   Proposed files: `tools/AgentBridge.Quality/FindingLaunchHandoff.cs` and
   `tests/AgentBridge.Quality.Tests/FindingLaunchHandoffTests.cs`.
   After slices 4 through 6 and the owning native-launch/claim contracts, define
   an inert mapping to the accepted native request binding, using fake adapters.
   Tests: shadow mode cannot dispatch; missing authority/history refuses;
   rejected/queued/unconfirmed outcomes stay distinct and are never replayed.
   Do not edit `LaunchService`, `LaunchRequestStore`, host protocol or adjacent
   role/placement/delivery designs without their owners' explicit integration cut.
   Durable reconciliation and any actual publisher/effect adapter remain later
   work, not a silent extension of this shadow feature.

Focused tests above run on approved disposable Azure VMs with fake inputs; no
load/stress test or live agent session is needed. Required independent exact-head
review and normal CI remain separate from author self-review. Retirement deletion,
pack stamping and live activation each need their own bounded assignment and
evidence; completing the shadow classifier does not close the launch-reliability
epic or retire the private Fleet repository.

[boundary]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-engine-boundary-blueprint-pack
[readers]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#watcher-launched-readers
[verdicts]: https://github.com/danswett/slipgates-fleet/blob/main/docs/roles/reviewer.md
[main]: https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9
