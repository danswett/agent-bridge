# Row 17: reuse plan for native named-field forms

Part of [issue 2400](https://github.com/danswett/agent-bridge/issues/2400),
under [HA retirement](https://github.com/danswett/agent-bridge/issues/1396).
Design only, inspected December 5, 2026 (Pacific), at main
[`3b8d77fb`](https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9).
Nothing here implements, enables or qualifies a client, or closes the issue.

## Requirement and current gaps

The [row-17 matrix](ha-s4-evidence-matrix.md#row-17-native-forms-and-legacy-f1-f12-dropdowns)
and [existing forms design](ha-row17-native-forms.md) retain one named-field
form per client. HA's `f1` to `f12` were positional dropdowns, not function keys.
Drop that workaround from native forms, not the multi-field capability. Do not
delete the live optional-HA compatibility adapter; its replacement belongs to
[issue 2407](https://github.com/danswett/agent-bridge/issues/2407).

The positive form has `colour=green` (choice), `confirm=true` (boolean),
`name=Zo\u00eb \u{1f680}` (decoded Unicode text), `count=3` (JSON number),
and `extras=["x","z"]` (multi-select), together under those names, without Other.
The escapes describe the actual Unicode value, not text to type literally.
Screens or inspectable client output and the actual agent transcript must agree.
Retain the checklist's refusal, unsent-draft/restart and answer-elsewhere cases;
an unavailable Other answer stays refused, not replaced by free text.

Current main is not complete:

| Lane | Observation and remaining boundary |
| --- | --- |
| PWA | Named five-kind builder exists, but [`buildAnswer`](../../pwa/js/answers.js) assigns into `{}`: a `__proto__` field can disappear from JSON. `protocol.js` carries constraints but this app does not yet check them locally; host validation remains required. Browser contract and live evidence remain separate. |
| Android via PWA | Shares the PWA implementation, not its runtime proof. Browser and installed-PWA acceptance remain separate under [issue 2393](https://github.com/danswett/agent-bridge/issues/2393). |
| Windows | [`SaysTheSame`](../../src/AgentBridge.App.Core/QuestionViewModel.cs) ignores field constraints, although submission uses `Answers.Check`. [`SessionCardViewModel`](../../src/AgentBridge.App.Core/SessionCardViewModel.cs) overwrites the previous orphan draft on a later question change. Neither old Windows fix is present. |
| Mac / iOS | [`BridgeQuestion`](../../apple/Sources/AgentBridgeAppleCore/BridgeQuestion.swift) has named five-kind fields, but no constraint projection. [`SessionActions`](../../apple/Apps/SessionActions.swift) resets values on question-id changes; a question draft is not proven durable by reply-draft support. Separate Mac and iOS acceptance remains parked/last under [issue 1882](https://github.com/danswett/agent-bridge/issues/1882), not authorized here. |
| MCP agent | Current [`server.mjs`](../../mcp/src/server.mjs) has no ask/elicitation or named-form submission schema. [MCP C5](mcp-s4-evidence.md#bounded-follow-ups-not-implementation-grants) owns the missing ordinary person-elicitation contract; reading another session's question does not authorize an agent to answer it. |
| Host CLI | Current [`approve`](../../src/AgentBridge.Host/ApproveCommands.cs) supports only an exact ordinary Copilot approval shape, not forms. This supersedes the older inventory's absence of an approval command, but not [CLI C5's](host-cli-s4-evidence.md#c5---specify-native-cli-named-field-forms-before-an-editor-cut) missing named-form editor/submission contract. |
| Optional HA | The existing forms design records positional selects and a one-text-like-field compatibility limit. This cut has not retraced HA discovery/card/delivery, and does not claim that the legacy dropdowns are gone repository-wide. |

These are source/design observations, not new test runs or all-client live proof.
PWA, Windows and Apple named editors do not use HA's twelve helper entities;
MCP/CLI missing editors cannot be counted as successful removal or parity.
Generic PWA evidence cannot qualify Android, and shared Apple source cannot
qualify both operating systems.

## Closed work worth reusing

[PR 2872](https://github.com/danswett/agent-bridge/pull/2872), exact head
[`867c55b5`](https://github.com/danswett/agent-bridge/commit/867c55b51251a338fae17a8f5f7ff75996b98225),
contains 72 WHOLE changed lines: the prototype-free temporary answer dictionary,
an ordinary-object return, canonical five-field JSON tests, five additional
cases naming each field `__proto__`, and an explicitly unit-only design note.
Reuse those form changes, adapted to current main; do not cherry-pick its
unrelated Playwright package-download action and shell-test changes.

The two historical [Sonnet](https://github.com/danswett/agent-bridge/pull/2872#issuecomment-6962457790)
and [Sol](https://github.com/danswett/agent-bridge/pull/2872#issuecomment-6962458320)
reads qualified earlier head `5b9a466c`, not a new re-cut. Both reported exact
own-property JSON round-trips. Only Sonnet noted pre-existing duplicate-name
parsing (P3 information); Sol reported no P0-P3 findings. That observation
remains separate; this plan does not silently change protocol acceptance. The later
[retry-helper finding](https://github.com/danswett/agent-bridge/pull/2872#discussion_r4611424305)
was about the excluded action tests, repaired by local retry settings in a
subshell at the inspected final head. Neither old receipts nor old local-green
counts qualify new code.

[PR 2946](https://github.com/danswett/agent-bridge/pull/2946), exact head
[`bbaf5543`](https://github.com/danswett/agent-bridge/commit/bbaf5543e84696d0bc464d325466ad93d1f180e7),
contains 244 WHOLE lines: constraint-aware form equality, five-kind model tests,
equivalent numeric-bound/reordered-property tests, accumulated orphan drafts
and Windows documentation. Its body still names an older head/155-line count;
the inspected diff, not that body, is the reuse inventory. It has no recorded
reviews or review threads in the startup batch. Reuse its tests and the exact
value comparison, but split equality from orphan retention and validate against
today's card lifecycle. It is not a reviewed or live-qualified implementation.

## Small next slices

Budgets below are planning totals for additions plus deletions, including code,
tests and docs, not per-file allowances. The
[pipeline caps](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#pr-size-caps)
and [merge-rule](../../quality/merge-rule.yml) set sensitive soft 400 / hard 460
WHOLE. Approval/answer paths in `sensitive_paths` apply to implementation cuts;
each proposed packet stays below 400. Measure the actual merge-base delta and
reslice before exceeding its budget; old PR counts do not grant an allowance.
New filenames below are proposals, not claims that the files/tests exist.

1. **PWA field-name preservation; 100 WHOLE.** Files: `pwa/js/answers.js`,
   new `pwa/test/unit/row17-field-names.test.mjs`, and
   `docs/design/ha-row17-native-forms.md`. Add a unit-evidence paragraph using
   2872's unmerged paragraph; main has no such subsection. Reuse its six cases; retain
   ordinary JSON shape and the other prototype-looking field-name cases.
   Tests: focused Node unit file plus existing answer-model tests, with a
   pre-fix failure for each renamed field's serialization. No CI-action repair.
   Overlap: leave 4010's `pwa/test/unit/answers.test.mjs` unchanged; coordinate
   a later fixture consolidation rather than copying its validation suite.

2. **Windows constraint equality; 350 WHOLE.** Files:
   `src/AgentBridge.App.Core/QuestionViewModel.cs`,
   new `tests/AgentBridge.App.Tests/NativeFormContractTests.cs`,
   `tests/AgentBridge.App.Tests/HistoryDrawTests.cs`,
   `tests/AgentBridge.App.Tests/ToastTests.cs`, and `docs/app-windows.md`.
   Reuse 2946's model-only fixture and value-based
   comparator. Changed/added/removed limits rebuild the form; equivalent
   numeric bounds and property order retain it. Tests: all five named values,
   changed text/number/multi bounds refused under the new question, equal
   rehydrated limits retaining drafts, and no delivery on invalid input.
   `HistoryDraw.Row` and `Toasts.Reword` also call `SaysTheSame`: add focused
   cases showing changed limits refresh the closed-question projection and
   quietly replace/withdraw the old toast under existing policy, while equal
   rehydrated limits do neither. No history or notification policy change.
   Dependency: existing `FieldConstraints`/`Answers.Check`, not a new validator.
   Overlap: do not edit the evidence matrix or host form-flow tests.

3. **Windows undismissed drafts; 150 WHOLE.** Files:
   `src/AgentBridge.App.Core/SessionCardViewModel.cs`,
   new `tests/AgentBridge.App.Tests/NativeFormDraftTests.cs`,
   and `docs/app-windows.md`. Reuse 2946's accumulation fix separately from
   equality. Tests: repeated rewording/removal retains every undismissed typed
   draft; explicit dismissal clears it; old choices are never auto-selected
   or resent. Dependency: slice 2 only for changed-constraint cases.
   Overlap: 5469 owns form-wait/protected-input recovery; change no waiting,
   queue, focus, Stop or lifecycle authority.

4. **PWA five-kind UI fixture; 260 WHOLE.** Files:
   new `pwa/test/row17-native-forms.spec.mjs` and
   `docs/design/ha-row17-native-forms.md` (add a fixture-evidence paragraph).
   Reuse `answer.spec.mjs`'s demo-host/DOM pattern,
   not a second answer service. Tests: one form, all five names/types, JSON
   request values, required/type refusal, withdrawal and unsent-draft behavior.
   Dependency: slice 1. Run focused Playwright cases on an approved disposable
   placement; simulated browser results are not Android or live transcript proof.
   Overlap: no edits to 4010's unit tests or 5469's wait-state design.

5. **Windows renderer fixture; 280 WHOLE.** Files:
   new `src/AgentBridge.App/SelfTest.Row17Forms.cs`,
   `src/AgentBridge.App/SelfTest.cs` (registration), and
   `docs/design/ha-row17-native-forms.md` (add a renderer-evidence paragraph).
   Use `SelfTest.AnswerMoves.cs`'s actual app/demo-host harness: verify
   field-labelled WinUI editors/options, disabled submit and changed-question
   controls. Core-only `AgentBridge.App.Tests` cannot exercise those controls.
   Dependencies: slices 2/3; serialize the shared design-file update after
   slice 4. A renderer check runs only in a separately admitted disposable
   Windows app placement, not on a live bridge machine. It is fixture evidence,
   not a real-host transcript receipt; split before exceeding the budget.
   Overlap: no host approval, planner or HA-off attribution test changes.

6. **MCP ordinary elicitation contract; 220 WHOLE.** Files:
   new `docs/design/mcp-row17-form-contract.md` and
   new `mcp/test/row17-form-contract.test.mjs`. Reconcile MCP C5 under
   [issue 45](https://github.com/danswett/agent-bridge/issues/45).
   Mock-person vectors cover one named five-kind form, cancellation, invalid
   values and trust/permission exclusion; zero `session.answer` calls.
   The originating agent requests person input, never answers another session.
   Dependency: agreed elicitation/provider boundary. No server registration
   or write grant in this contract cut; separately slice implementation after
   that boundary is settled. Overlap: leave existing MCP action schemas alone.

7. **Person CLI form contract; 220 WHOLE.** Files:
   new `docs/design/host-cli-row17-form-contract.md` and
   new `tests/AgentBridge.Host.Tests/CliFormContractTests.cs`.
   Reuse [person CLI C1](host-cli-person-contract.md) and CLI C5; fixtures
   specify a usable editor and typed named submission, not raw pipe JSON.
   Tests: person/agent-child/unknown ancestry, whole form, fresh
   session/question/request identity, stale/truncated/at-machine refusal and
   unchanged transcript on refusal. No dispatch/transport change here.
   Dependency: the guarded person transport before an implementation cut.
   Overlap: leave `Program.cs`/`LocalApi.cs` to their existing owners, including
   3124 and 3914; no bypass through `approve`.

8. **Apple retained-gap contract, last/parked; 230 WHOLE.** Files:
   new `docs/design/apple-row17-form-contract.md` and
   new `apple/Tests/AgentBridgeAppleCoreTests/Row17FormContractTests.swift`.
   Reuse `QuestionOperationsTests.swift` and the shared named model. Core
   tests characterize five-kind values and existing stale/refusal behavior.
   Draft reset is a source-only observation in SwiftUI `SessionActions`, not
   state this Core test target can observe. A separate sub-400 implementation
   cut must first extract a testable draft model before testing/fixing retention;
   schema-limit gaps likewise need separate bounded cuts. Do not write passing
   mock-state tests that claim the app's missing behavior already works.
   Dependency: release of the parked Apple work and reconciliation of each
   constraint/draft gap into separate sub-400 implementation cuts.
   Overlap: no changes to shared mutation retry, Stop or push handling.

9. **Per-client acceptance packet; 240 WHOLE, docs only.** File:
   new `docs/design/ha-row17-client-acceptance.md`. Specify an evidence template
   using the [existing checklist](../parity-checklist.md), not a new runtime
   harness. Doc/link checks validate the template. Required live runs are a
   later, separately admitted disposable-VM/device rehearsal after client
   mechanisms land; a template is not a passing contract.
   Overlap: leave the matrix to 4010 and Copilot screen/planner gaps to 4030/4033;
   preserve those gaps until their owners deliver qualified evidence.

The contract-first MCP/CLI/Apple packets deliberately leave runtime work open.
Their subsequent editor, transport and constraint changes need fresh bounded
packets and subject-contract reads; this plan supplies neither authority nor
an estimate that those whole mechanisms fit a single PR.

## Overlap and completion

Startup open-PR inventory:
[4010](https://github.com/danswett/agent-bridge/pull/4010) owns the matrix,
PWA/protocol five-type validation and deny-flow tests;
[4030](https://github.com/danswett/agent-bridge/pull/4030) owns the Copilot
multi-select screen design;
[4033](https://github.com/danswett/agent-bridge/pull/4033) owns planner tests.
[4038](https://github.com/danswett/agent-bridge/pull/4038) owns
`RosterFieldsTests.cs`;
[4041](https://github.com/danswett/agent-bridge/pull/4041) and
[4050](https://github.com/danswett/agent-bridge/pull/4050) own their HA-off
attribution/launch-audit test files;
[5469](https://github.com/danswett/agent-bridge/pull/5469) owns
`docs/design/form-wait-state.md`.
All remain untouched by this new document. This is a startup scope snapshot,
not permission to take those files or a claim about their later heads/status.

Acceptance requires three runs per client per rehearsal stage. Keep generic PWA,
Android browser, Android installed-PWA, Windows, Mac and iOS records distinct;
MCP and CLI need their own inspectable native interaction and transcript proof.
Include refusal and draft checks, builds/versions, stage/run and
host/session/question identity, expected/submitted/actual values and outcome.
Keep sanitized evidence in the existing private rehearsal route, not public
transcripts or machine-specific configuration in this repository.

Forms run in each client's existing UI/provider; the existing host owns delivery
and currentness. No new watcher, fixed fleet machine or shared state service is
introduced. On disconnect/node loss, do not auto-submit or replay uncertain
answers; reconcile current identity and existing delivery results. Draft behavior
is client-owned and must be tested, not inferred to survive restart.

Issue 2400 stays open until the retained mechanisms and every required client
contract are evidenced. Earlier slices use `Part of` the full issue URL;
only the actual last completing slice uses `Fixes`. This docs-only plan is not
a receipt, HA-retirement go-live permission or a change to person-only answers.
