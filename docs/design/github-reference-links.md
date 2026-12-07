# GitHub references in Slipgates

Design proposal for [the reference-link issue](https://github.com/danswett/agent-bridge/issues/823),
part of [daily-use reliability](https://github.com/danswett/agent-bridge/issues/750).
This document proposes client display work, not shipped behaviour or permission to
change approval, notification, transport or launch policy. It is the detailed
reference-link contract; [UI section 6.4](ui.md#64-conversation) still owns the
conversation, literal approvals, hidden-text presentation and keyboard behaviour.
An eventual UI pointer should link here, not repeat the parsing rules.

## Purpose and boundaries

An issue, PR, commit or GitHub mention in readable message text should open its
target without making the person find it by hand. The client builds the target
from validated parts. Rendering performs no GitHub API call, existence check,
preview fetch, identity lookup, DNS request or link prefetch. Opening a link is
the person's browser action, not an answer, reply, approval or authenticated
identity proof. An unavailable or ambiguous target remains text.

The issue describes its behaviour as proposed, for review. This proposal makes
two boundaries explicit before building: cross-repository references need an
explicit allowlist, as required by the design assignment; and approvals remain
literal throughout, as required by the current UI contract. The issue's earlier
suggestion of linking approval prose outside a command block does not override
that newer whole-message rule. Enabling links in an approval or changing its
shape/eligibility checks needs a separate approved design change, not a slice here.

## Reference rules

Today's session repository is only an owner/repository string, not provider
evidence: the host can report such a pair from a non-GitHub remote too. Therefore
the string alone never authorises a GitHub target. A reviewed client policy list,
identical in both clients, must explicitly authorise each GitHub repository.
There is no automatic addition of the reported repository or its owner's repos.
The initial list is empty until the implementation packet supplies reviewed
project entries. This work adds no editable setting or host/protocol field.

An implicit target exists only when the session's validated pair matches an
explicit policy entry. That entry deliberately selects GitHub as the target;
it does not claim the host detected the remote's provider. Deployments with
ambiguous same-pair repositories must leave that implicit mapping disabled.
Never infer context from a folder, branch, title or another session. A qualified
reference can work without session context when its repository is allowed.
Invalid, missing or unlisted contexts supply no implicit target.
Neither message content nor a peer can enlarge the policy. GitHub login links
are a separate allowed target class, not permission to navigate to every site path.

| Reference in eligible text | Client-built destination |
|---|---|
| `#123` or `GH-123` | HTTPS github.com, the context repository, `issues/123`. GitHub redirects a PR number; no lookup distinguishes it. |
| `PR #123` or `issue #123` | The same destination; the explicit word supplies the accessible kind, not a network lookup. |
| `owner/repo#123` | `issues/123` in that repository, only if allowed. |
| `@octocat` | HTTPS github.com followed by the validated non-reserved login, never extracted from an email address. |
| A 7-40 character hex SHA immediately after the word `commit` | `commit/<sha>` in the context repository. |
| A single hex SHA in an inline code span embedded in prose | The same commit destination, retaining its monospace appearance. |
| A bare canonical GitHub issue, PR or commit URL | Rebuild from its validated parts; retain the original URL as the displayed and selectable text. |
| A bare canonical GitHub profile URL | Rebuild from its validated non-reserved login; retain the URL as written. |

No URL shortening is included in these packets. The issue's suggested shorter
labels need a separate source-aware selection/copy design; replacing a visible
URL with a label today changes clipboard text on both platforms. Keep the URL
clickable as written, including angle-delimited autolinks; do not hide source text
in the DOM or introduce hidden selectable content to simulate source preservation.
Explicit GitHub URLs recognise only HTTPS on the exact ASCII host github.com,
without credentials, a port, query, fragment or encoded path components. Recognised
paths are an allowed repository followed by `issues/<number>`,
`pull/<number>` or `commit/<sha>`, or one validated login segment. A trailing slash
may be removed. A supported URL outside this grammar is not shortened or rebuilt.
The existing Markdown URL renderer still decides whether such a URL is an ordinary
link; this proposal does not broaden or silently tighten its general policy.

Numbers are positive ASCII decimal digits, at most ten, without leading zeroes;
longer or malformed tokens remain whole text. Owners and logins use GitHub's ASCII
login grammar: 1-39 letters, digits or single interior hyphens, no leading/trailing
or repeated hyphens. Profile targets additionally exclude GitHub site routes,
case-insensitively: at least `login`, `logout`, `settings`, `new`, `issues`,
`pulls`, `orgs`, `sponsors`, `notifications`, `features`, `marketplace`,
`explore`, `topics`, `collections`, `trending`, `search`, `about`, `pricing`,
`security`, `account`, `apps`, `codespaces`, `dashboard`, `join`, `sessions`
and `site`. The reviewed shared case/policy file owns this denylist; additions
require a client policy/test change, never a runtime lookup. Mentions require
start-of-run or whitespace before `@` and are never recognised in code.
Repository names use 1-100 ASCII letters, digits, dots,
underscores or hyphens, excluding `.` and `..`. Compare repository identity
case-insensitively; preserve the original visible reference.

Recognise whole tokens, never a prefix of a longer number, SHA, login or path.
Punctuation around a reference is retained outside its link. Skip email addresses,
shorthand inside URL text and destinations, Markdown link/image labels, raw HTML,
explicit backslash-escaped references and tokens joined to identifier characters.
Hex in arbitrary prose, colours, IDs and branch names is not a commit reference.
The word `commit` must be a separate word and the SHA its next token, separated
only by spaces or tabs. A code span qualifies only when its entire original
content is one SHA and it is part of a prose paragraph, not a command-shaped
paragraph that consists solely of code.

## Parse without changing what was asked

Use the existing Markdown parsers and their bounded-input guards. A small pure
recogniser produces literal pieces and generated reference pieces with visible
text, kind, validated destination and accessible description. Both implementations
consume one shared example table. Do not inject Markdown into the source, rewrite
it with a global regular expression, parse HTML, or walk the rendered DOM looking
for more references.

Only ordinary source text runs in paragraphs, headings, lists, quotes and table
cells are eligible, plus the narrow embedded-code SHA exception above. Track the
original run's eligibility before Markdown escapes/entities are decoded or hidden
characters are revealed. Do not join across styles, lines or parser nodes to
invent a reference. No generated piece is scanned again.

Fenced/indented code, command-shaped code paragraphs, every approval message,
escaped-command confirmation sheets, hidden-text reveals, parser-failure literal
fallbacks and raw tool/command displays are ineligible. A run containing hidden or
bidi controls, right-to-left letters or their displayed escapes is ineligible,
even if a safe-looking substring follows one. An entity that decodes to a hidden
character must not become eligible text. Preserve the current reveal, wrapping,
Copy, refusal and question-identity rules.

Generated references have a separate strict destination check from general
Markdown links. Construct HTTPS URLs from validated path segments, then require
the exact host and permitted target grammar again at activation. Never accept an
agent-supplied href as a generated reference. Reject lookalike hosts, user-info,
protocol-relative URLs, file/command schemes, controls, Unicode confusables in
identifiers, path traversal and percent-encoded separators. Existing authored
Markdown links retain their present safety policy and labels; never nest a new
link inside them or relabel one to imply a trusted GitHub target.

Recognition is a bounded single pass through already eligible runs, with bounded
identifier lengths and no backtracking over the full message. Retain existing
parser input limits rather than creating a second unlimited rendering path.

## PWA and Windows behaviour

Use normal inline links, the existing Bridge accent and visible hover/keyboard
focus treatment. Preserve selection, spacing and wrapping. Tab reaches links in
reading order; Enter opens them without sending a form. Links inside virtualised
Windows blocks follow the existing realise-and-reveal focus rules. High contrast
uses system link colours; meaning must not depend on colour.

The accessible name includes the visible reference and destination meaning, for
example "#123, issue or pull request 123 in owner/repo", or "@octocat, GitHub profile
octocat". State a PR only when the source explicitly says PR or has a pull URL.
Commit links include the displayed SHA and repository. The full destination is
available on hover and keyboard focus; bare URLs retain their full visible text.
This is an implementation requirement, not an already-proven Windows API:
prove native per-link naming/focus in the adapter packet before enabling it.
If the native hyperlink cannot expose the required name within the packet,
report the gap and split/review the accessibility work rather than ship an
inaccessible substitute.

PWA anchors open in a new tab using the current no-opener/no-referrer behaviour.
Windows uses native inline hyperlinks to the default browser. A browser-launch
failure is reported through existing client error presentation, not described as
opened. Merely viewing, hovering or focusing a reference makes no network request.
Do not move focus, scroll the conversation to its end or mark an answer delivered
because a reference opened.

Conversation responses, stored history, ordinary question text and delegate
Task/Latest/summary text in the Inspector use the same rules. Only explicitly
recognised non-approval question kinds opt in; an unknown kind is ineligible,
and remains on the literal protected path for this feature. For plain-text
surfaces, use the recogniser's literal/reference pieces without interpreting that
surface as Markdown. Needs you already derives a plain-text summary of ordinary
question prose from the question's message (`questionLine` in the PWA and
`NeedsYouEntry.LineOf` on Windows) and, when allowed, shows an approval's literal
prompt. Reference links in these summaries are explicitly deferred, not an
unavailable prose surface. Make no linkification or eligibility change there:
its session-open target stays separate and it gets regression checks for no new
anchors. Approval previews/cards stay literal.
Host-owned UI identifiers, schedule counters such as "Scheduled #4", fragments
and status labels are not message prose and never enter the recogniser.

Notification bodies remain escaped plain text on Windows toasts and Web Push,
whose current body contracts do not support inline anchors. Keep the existing
notification click opening its session, not an arbitrary URL, and expose the
reference links after opening that session. No extra notification action,
transport field, credential or host change is required. A platform that later
supports inline body links needs its own reviewed adapter; do not put HTML into
notification XML or push text as a fallback.

A repository-context or policy change invalidates only affected references,
even when the response text is unchanged. It must not recreate answer controls,
reset a form, disturb conversation anchoring or reorder history. Histories and
delegate details use their owning session context, never whichever session was
most recently selected. Do not claim a historical repository snapshot exists:
today history is displayed under the owning session's reported repository.

Windows extends the existing `MdLink`, rather than adding an unrecognised inline
kind: generated-link metadata carries kind, original text and accessible name.
Keep `MdLink` focusability in `ConversationKeyboard` and its visible text in
`ConversationBlocks.TextOf`. The conversation cache key includes the validated
policy/context identity, not just card and response text. Compare source/block
shape separately from generated destinations so a target-only refresh updates
the retained `ConversationBlock`'s presentation in place and notifies its view,
without replacing the collection or resetting scroll. Existing authored-link
comparison stays unchanged. History rows need the same policy/context key and
retained-row update. Test these mechanisms, not just reparsing to a new model.

## Built today and still missing

Source inventory is from [main snapshot 730c8426](https://github.com/danswett/agent-bridge/commit/730c8426968e561b801fdd264cf8df53460a06b4).
[The PWA renderer](../../pwa/js/markdown.js) already builds a restricted DOM tree,
supports explicit links/bare URLs, filters schemes and opens links in a new tab.
Its general policy accepts HTTP, HTTPS and mailto.
[The Windows model](../../src/AgentBridge.App.Core/MarkdownModel.cs) already uses
Markdig without HTML, bounds parsing and accepts HTTP/HTTPS links.
[The Windows view](../../src/AgentBridge.App/MarkdownView.cs) already maps those
links to native hyperlinks. Those general policies are not yet the strict
generated-reference policy above.

Neither renderer implements this issue's context-aware shorthand, mention or
commit rules. Their present render entry points receive no repository context.
Conversation, history, question and delegate call sites need explicit policy/context
plumbing and context-sensitive refresh. Literal approval rendering is already
built and is retained, not a missing linkification feature.
The current host's provider-less `Repository` field is a limitation, not verified
GitHub provenance. This proposal's allowlist-only default avoids pretending that
provider discovery or automatic repository trust has already shipped.

The initial open-PR inventory was read in one paginated batch. No reference-link
design was found in main's docs or the inventoried PR descriptions/path lists.
The inventory is not a receipt or a promise that the backlog cannot change.
[Jump-latest piece 1](https://github.com/danswett/agent-bridge/pull/4493) owns
`pwa/js/ui/session-card.js`, `pwa/app.css` and a UI-doc delta;
[piece 2](https://github.com/danswett/agent-bridge/pull/4495) also owns session-card
and reply-view. [Windows groups G6](https://github.com/danswett/agent-bridge/pull/5164)
owns `docs/design/ui.md`, group views and SessionsPage; its split assignment may
change that ownership. This design PR touches none of those files. Rendering
slices wait for landing or an explicit disjoint handoff, not a copied branch.
[Queue work](https://github.com/danswett/agent-bridge/pull/4899),
[pane containment](https://github.com/danswett/agent-bridge/pull/5152) and
[history expansion](https://github.com/danswett/agent-bridge/pull/2972) also touch
session views or rendering regions named below. Reconfirm ownership at each
implementation cut; the initial inventory is not permission to overwrite them.

## Small implementation slices

These are proposed packets, not launch requests. Each target includes source,
tests, fixture changes and its own doc delta: strictly below 400 WHOLE additions
plus deletions. Budgets are estimates; split a packet before implementation if
its measured whole delta cannot fit. Each behaviour PR cites this contract with
"doc unchanged" and a reason, or updates it when necessary. Actual changed paths
are judged by [the repository merge rule](../../quality/merge-rule.yml), not this
table; Markdown, question, Needs you and approval-adjacent paths are sensitive.

1. **PWA recogniser and shared cases, target 360 WHOLE.** New
   `pwa/js/github-references.js`, `pwa/test/unit/github-references.test.mjs` and
   `docs/design/github-reference-cases.json`. Test every positive rule, token
   boundaries, explicit policy entries, empty policy, no context, emails,
   reserved profile routes and unsafe targets.
   No renderer wiring or current PR file overlap.
2. **Windows recogniser parity, target 380.** New
   `src/AgentBridge.App.Core/GitHubReferences.cs` and
   `tests/AgentBridge.App.Tests/GitHubReferenceTests.cs`; the test project's
   `.csproj` only if needed to include the same fixture. Replay slice 1's cases,
   including refusal parity. Depends on 1; no rendering ownership transfer.
3. **PWA Markdown adapter, target 360.** `pwa/js/markdown.js` and
   `pwa/test/unit/markdown.test.mjs`. Opt-in context, eligible-source provenance,
   strict generated anchors and accessible names. Test existing-link non-nesting,
   all literal exclusions, original URL selection and code-SHA limits.
   Depends on 1; no session-card edit.
4. **Windows Markdown adapter, target 380.** `MarkdownModel.cs`,
   `src/AgentBridge.App/MarkdownView.cs` and `tests/AgentBridge.App.Tests/ModelTests.cs`.
   Extend `MdLink` metadata; preserve run style, literal guards and link-target
   provenance. Test the same exclusions, original URL selection and existing
   explicit-link behaviour. Prove native accessible naming before opt-in.
   Depends on 2; no UI-doc edit.
5. **PWA conversation/history/delegate context, target 350.**
   `pwa/js/ui/session-card.js`, `history-view.js`, `delegates-view.js` and new
   `pwa/test/reference-links.spec.mjs`. Test live/history/Inspector targets,
   no cross-session bleed, context-only refresh and unchanged latest/scroll state.
   Depends on 3; integrate only after the two jump-latest PRs or a disjoint handoff.
6. **Windows retained-block refresh, target 350.**
   `src/AgentBridge.App/SessionView.Conversation.cs`,
   `src/AgentBridge.App.Core/ConversationBlocks.cs`, `ConversationItems.cs` only
   if its retained wrapper needs notification, and
   `tests/AgentBridge.App.Tests/ConversationBlocksTests.cs`.
   Test context-only destination changes with retained block identity, selection,
   source text/search names and unknown context. Assert `ConversationKeyboard`
   still recognises reference-only blocks as link stops. Depends on 4; keep
   group views and SessionsPage out of this packet.
7. **Windows history context, target 350.**
   `src/AgentBridge.App.Core/HistoryDraw.cs`,
   `src/AgentBridge.App/SessionView.History.cs`,
   `tests/AgentBridge.App.Tests/HistoryDrawTests.cs` and `HistoryRowSyncTests.cs`.
   Thread owning context into cached rows, including context-only retained-row
   refresh. Test no cross-session bleed or anchoring reset. Depends on 6;
   coordinate active history/pane PR regions, not the unrelated Panes view model.
8. **PWA questions, target 300.** `pwa/js/ui/question-view.js` and the
   reference-links browser spec. Test known ordinary questions, unknown-kind
   refusal for this feature, unchanged answer controls and zero generated anchors
   in approvals/reveals/Needs you. Depends on 3 and 5; leave `needs-you.js`,
   `needs-you-view.js` and answer services unchanged.
9. **Windows questions and Inspector, target 350.**
   `src/AgentBridge.App/QuestionView.cs`, `DelegateInspector.xaml`,
   `DelegateInspector.xaml.cs` and a new
   `src/AgentBridge.App/SelfTest.ReferenceQuestions.cs` with its registration.
   Bind owning context without rebuilding answer state; prove literal approval
   exclusion and delegate Latest targets. Depends on 4 and 7; leave `NeedsYou.cs`
   and SessionsPage unchanged. Registration must coordinate G6/successors.
10. **Native accessibility and end-to-end parity, target 360.** New
   `src/AgentBridge.App/SelfTest.ReferenceLinks.cs`, its registration in
   `SelfTest.cs`, and the PWA reference-links browser spec. Verify new-tab/browser
   targets through intercepted launch, Tab/Enter order, offscreen block focus,
   high contrast, original-text clipboard content and form-state preservation.
   Depends on 5-9;
   SelfTest registration overlaps G6/successors and needs an explicit clean cut.
   UI/browser execution remains on the repository's approved CI/test placements.
11. **Notification-boundary proof and documentation, target 280.**
    `tests/AgentBridge.App.Tests/ToastTests.cs`, `pwa/test/unit/push.test.mjs`,
    this document and a pointer only in `docs/design/ui.md`. Prove notifications
    remain escaped text and open the owning session; record platform parity and
    literal exclusions without claiming inline notification links shipped.
    Depends on 8-10; wait for overlapping UI-doc deltas. This plan does not close
    the issue while its suggested URL shortening is still deferred. Use `Part of`
    with the full issue URL until all accepted issue requirements are complete;
    only the actual last completion slice then uses `Fixes`.

Run focused unit/vector cases for each cut and the affected existing Markdown,
question and conversation tests. Browser/native checks must prove the requested
visible links, target and keyboard behaviour, not just a parser result. Use fake
launch/navigation boundaries and no live GitHub lookup. No stress tests, test
agent launches, live approvals or host configuration changes are part of this
plan. Docs-only validation uses the shipped offline link/fragment checker.
