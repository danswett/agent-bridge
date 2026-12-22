# One shared home for fleet launch brief text

**Decided: Option A (owner, 2026-12-17 via Chief S54).** The composer is a library, `src\AgentBridge.Blueprint` (T1); the native executable that embeds it stays future work.
Part of [launch-brief migration](https://github.com/danswett/agent-bridge/issues/5509)
under [fleet retirement](https://github.com/danswett/agent-bridge/issues/5434).
This note chooses no runtime policy, changes no caller and grants no launch,
credential, trust, capacity, receipt or merge authority.

## Existing boundary and gap

The [native launcher](native-launcher.md) owns generic launch behavior;
the [retirement map](powershell-retirement-map.md#destination-and-evidence-rules)
and [blueprint destination][pack] place repository-specific brief/slice policy
in an agent-bridge blueprint pack, not the generic host.
The [offline refill design](blueprint-offline-refill.md#1-purpose-and-boundary)
already distinguishes caller-authored packets from generic engine admission.
This proposal adds the shared-text composition contract; it does not replace
those designs or their unresolved implementation/authority prerequisites.

At [this source cut][cut], `LaunchService` flattens the caller's
`LaunchRequest.Prompt`; `Launchers.Arguments` receives that prompt, with existing
Agency-profile and attachment additions. No fleet standing-brief resource is
loaded there. Adding host-side automatic injection would therefore be new
behavior, not a repair to an existing shared loader.

Fleet's `tools\FleetSessionBrief.psm1` currently reads `tools\briefs\<role>.txt`
and expands `{{GitHubPolicy}}` from `tools\briefs\github-policy.txt`.
Its callers compose standing text with assignment-specific prompts.
The issue attributes the migration rule to Nov 30, 22:25 PT; the sentence below
is **proposed wording**, not a claimed transcription of that owner statement.
The later [native-command direction][native] and engine boundary still govern.

## Options and recommendation

| Option | Exact proposed text home and loader | Tradeoff |
|---|---|---|
| A, recommended | `blueprints\fleet\briefs\launch-common.txt`, embedded by a future `tools\AgentBridge.Blueprint` native executable; shared composer `Briefs\LaunchBrief.cs` | One editable pack source, no runtime checkout, no fleet policy in the generic host; needs native packaging/caller work. |
| B | `src\AgentBridge.Host.Delivery\Launch\Briefs\launch-common.txt`, embedded and composed in `LaunchService` | Ships with the host, but couples repository policy to the generic engine and risks changing personal/raw launches; rejects the current two-home boundary. |
| C | `docs\design\shared-launch-brief.md`, extracted by a runtime Markdown loader | Easy to edit, but mixes proposal/prose with executable instructions and requires a trusted checkout/parser; not recommended. |

**Recommend A.** This note remains the design; `launch-common.txt` would be
the sole executable common-text source, not a second copy in this document.
Role-specific material would live in sibling `builder.txt`, `reviewer.txt`,
`helper.txt`, `lead.txt` and `quality.txt`, without repeating the common block.
Provider-specific guidance would be a separate pack fragment selected explicitly
for the assigned provider/role; GitHub instructions must not leak into ADO work.
Limits, review policy and dated rulings stay in their canonical policy documents.

The common resource would contain this independently pinned migration sentence:

> Use supported native agent-bridge-host commands and built-in MCP tools for fleet operations, not fleet-control scripts or wrappers; preserve refusals, uncertain outcomes and person-only trust or permission decisions.

The surrounding brief would link the applicable native-surface/gap and interim
routing procedures rather than claim every MCP verb is shipped or override a
temporary routing exception. No unsupported auto-end option is silently dropped.
Project build/test scripts are not fleet-control scripts.

## Loading, composition and admission

All future blueprint fleet launch producers use the same native composer.
It loads common, role and provider resources from its versioned native artifact,
then combines them with the separately authored bounded assignment packet.
Choose role/provider from validated structured inputs, never by parsing names
or task prose. Missing/unknown resources, unresolved placeholders, unavailable
policy input or oversized output refuse visibly before submission.
`fleet launch` takes the role as `--brief-role` or from the role catalog class's
`briefRole` (data, never the class name); both given must match. `--provider`
is always stated with it, never defaulted from the repository URL.
The host records the launch's {role, provider, digest} on its results ledger row
(`launches status`), carried through later outcomes; that ledger keeps rows
for 15 minutes only.

Embed the tracked files at build time; do not duplicate them as C# string
constants or read them from a mutable worktree, `FLEET_TOOLS`, OneDrive or CDN.
Stamped repositories use an approved signed artifact bound by immutable
pack revision/digest, as the refill design proposes, not a runtime Fleet clone.
Artifact verification/distribution and the native executable are future work.
An unavailable or mismatched artifact refuses; no stale/script fallback.

Compose common + role/provider + assignment exactly once per fresh fleet launch.
Do not use assignment `Contains` checks to suppress trusted standing text.
Apply required-text checks to the actual normalized outgoing prompt, within
existing protocol/client/command-line bounds; never trim mandatory instructions.
Submit that complete prompt before the existing request binding/hash is made.
Remote receivers receive the bound composed prompt, not a second composition;
repeated request IDs retain their original binding, never reload newer text.
Personal/raw launches and restores remain unchanged; a resume is not a new
assignment. Brief text never supplies authority: host/grant/claim/kill-switch
checks remain independently enforced by the existing native admission path.

A person's launch form (T5) uses the same composer through the host, never its
own copy: `brief.preview` returns the standing text and digest the form shows,
and `session.launch` sends `launchBrief {role, provider, shownDigest}` with the
assignment as `prompt`. The host composes from its own pack and refuses a stale
digest ([v1-launch.md](../protocol/v1-launch.md#launch-brief)). T5a is the host
side; T5b (Windows) and T5c (PWA) are the forms.

## Required-text assertion and red-first proof

Tests: `tests\AgentBridge.Blueprint.Tests\LaunchBriefTests.cs`.
Before implementation, add fake-only composer/submitter tests with the migration
sentence pinned independently of the production resource, for all five roles.
Assert that the common block is emitted once, the final submitted prompt retains
the sentence, and the assignment and intended provider fragment are preserved;
the same sentence in task text cannot suppress the trusted common block.

Remove the migration sentence from the resource: the required-text test must go
red. Add missing-resource/unknown-role/oversize and already-composed remote
vectors: refusals submit nothing, and forwarding does not append another brief.
Restore the resource, then run the focused tests serially. These are proposed
tests, not results from this docs-only PR; no host, live launch or load test.

## Replacement and retirement

Replace Fleet's standing-text sources: `tools\FleetSessionBrief.psm1`
(`Get-FleetSessionBrief`, `Get-FleetGitHubPolicy`, `Assert-FleetLaunchPrompt`),
`tools\briefs\github-policy.txt` and the five role files named above.
Keep prompt credential/binding guards in the native replacement; moving text
must not remove them. `tools\briefs\reviewer-advisory.txt` is a distinct
response-only mode, not a fresh-session brief; preserve that distinction.

Replace only the standing-block composition in `tools\launch-remote.ps1`,
`tools\launch-lead.ps1`, `tools\New-ReviewerPrompt.ps1`,
`dispatcher\FleetDispatcher.psm1` and `dispatcher\FleetLaunch.psm1`.
`dispatcher\builder-brief.txt` and `dispatcher\reviewer-brief.txt` retain their
assignment fields until native packet migration; they must not own a copied
common block. Reviewer delivery contracts remain in the [reviewer charter][review].
Legacy required-text/negative tests migrate with their corresponding guards.

Run the composer wherever an admitted pack producer runs, not on a named node.
The artifact holds static text; the existing protected request record owns
bound launch intent. Node loss changes neither artifact bytes nor a submitted
binding; reconcile an uncertain request before any retry, with no fallback.
Retire Fleet sources/callers only after native parity, artifact distribution,
caller cutover and retained-state disposition; this PR retires nothing.
Chief/owner must choose A/B/C and approve the composition/injection boundary.
Code, resource creation, guard ports, packaging and caller/deletion slices remain
outside this note; the product issue stays open.

[pack]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-engine-boundary-blueprint-pack
[native]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-native-fleet-commands
[review]: https://github.com/danswett/slipgates-fleet/blob/main/docs/roles/reviewer.md
[cut]: https://github.com/danswett/agent-bridge/commit/6f1adf162a7b85bb38960654157c21d7edb8c969
