# Fleet scripts to native commands: parity and caller cutover

Design-only delivery for [5537][issue], under [5434][epic]. This is the
fleet-callers companion to the [PowerShell retirement execution map][retirement],
not another installed-state inventory. No scripts, callers, settings or grants
change here; no runtime proof or retirement is claimed.

Source snapshot: December 7, 2026 PT, agent-bridge
[`9400d738035bd2fa3ec94edfe3f3ed4cd4e0fa4a`][bridge-cut] and slipgates-fleet
[`55a3babe179872eafdc58d44b1963c2d6808c39e`][fleet-cut].
**Present** below means checked-in source, not a deployed capability.
The [interim surface record][interim] owns the earlier supplied send/find runtime
proof and its limitations; this note adds no live experiment.

## Boundary and authority

Follow the [two-home engine boundary][homes]: generic roster, messaging,
launch/end, health and durable claims belong to the product host/engine.
PR/CI interpretation, receipt policy, arming and slice/brief policy belong to
the agent-bridge repo-side blueprint pack, not the generic host.
New work goes to those native homes, never a new PowerShell wrapper.

The [native-command decision][decision] does not grant execution. Preserve
person-issued capped/audited/revocable grants, receiving-host enforcement,
live-registry routing, placement/capacity, permissions, trust and kill switches.
Only the currently authorized actor launches/ends; an agent never answers
a trust or person-confirmation prompt. Display names and display roles are not
message identities. Use an exact session ID; role-ID addressing is a remaining
surface gap, not an invented `send --role` command.

The [file-only reporting interim][file-only] still controls fleet reports.
Documenting `send` neither resumes ordinary native reporting nor creates a
second messaging exception.

## Per-script map

These are the canonical **slipgates-fleet/tools** scripts, not the retired
agent-bridge `tools/agents/reply-session.ps1` HA helper and its test
([5568][retired-reply]). The three entry points also contain the adjacent
read/status/end modes shown below; a mode is not a new script.
All native verbs below start with `agent-bridge-host`.

| Script / mode | Present native surface | Parity boundary or gap |
|---|---|---|
| [reply-session.ps1][reply], ID send | `send --session-id <id> --text <text>` or `--text-file <path\|->`; optional exact `--machine <device-id>` | Native sender authenticates, resolves the exact live own-account target and returns correlated JSON. No name routing or HA fallback. Preserve queued/uncertain outcomes, text limits and composer protection. |
| Same script, attempt log / sender outbox | `sends list [--since <ISO-with-offset>] --json` reads native send audit | Audit records are not the script's per-attempt pair-rate/hourly-report contract. Sender outbox status/drain and bounded busy-retry parity are not established by this verb; keep [5412][rate], [5413][log] and [5414][outbox] as follow-ups, not prerequisites for already-proven ID send. |
| [find-nodes.ps1][find], exact ID / discovery | `sessions find --session-id <id> [--machine <device-id>] --json`; `fleet list --json` | `fleet.find` is a pipe operation, not a `fleet find` CLI verb. List emits one JSON object per machine, not one JSON array. Exact enrolled `sessions find --name <exact>` is discovery only; a workspace title is not enrollment. |
| Same script, HA name/roster path | Native roster and ID lookup above | No automatic HA fallback. Prove complete/fresh snapshot handling, ambiguity and stale/offline refusal. Complete idle/reaper inputs and role-ID holder routing remain separate work; do not infer an end target from a display name. |
| [launch-remote.ps1][launch], launch; `launch-lead.ps1` caller | `fleet launch --json <path\|->` with grant/request/target and the complete binding in JSON; alternatively use launch flags, not both forms | Present, grant-gated, not whole-script parity. Preserve role/brief policy in the pack and host admission. Durable scheduling/claims, fencing the legacy ledger and caller handover follow [native-launcher][launcher]; do not import an open implementation head. |
| Same script, `-Options` / `-List` | `fleet options --target <device-id> --json`; `fleet list --json`; `launches list [--since <minutes>] --json` | Offers, live roster and request history are different views. None alone replaces the legacy launched-session/claim ledger or proves that an uncertain launch failed. |
| Same script, `-Resolve <request>` | `launches status --request <uuid> --json` | Read on the receiving host/profile. A local status read does not route to a remote target, repair a legacy ledger or authorize relaunch. Unknown/expired records retain uncertainty. |
| Same script, `-End` | `fleet end [--grant <uuid>] --request <uuid> --session <id> [--target <device-id>]` | Requires existing grant scope, or in Phase 1 no `--grant` (the all-zero grant) with a canonical id for a session the host's launch record shows an agent started (#6409), and work-preserving exact-target checks; `-Force` and stale-shell termination are not translated into bypasses. End uncertainty is not confirmed exit and cannot free a live claim. |
| Same script, `-EndWhenIdle` / shell lifetime | **No operational equivalent established** | Fleet Host/Slipgates adapters refuse this option. Native `--end-when-idle` ends a session on a target host unless that host states `agents.endWhenIdle.enabled` false (on by default; [fleet-grants-cli.md](fleet-grants-cli.md)); there it stores intent only, and the host log says `end when idle: off (...)`. Never silently omit the requested behavior, detach a surrogate watcher or retry through another transport. |
| Same script, `-Repair`, claim override and transport switches | **No blanket native equivalent** | Ledger repair is not `launches status`; no `--force` claim takeover or implicit HA retry is proposed. Reconcile retained state through the existing owner's authorized handover before retiring it. |

Use the [direct executable guidance][executable], not `hostw`, another
installation or a new alias/wrapper. Missing executable/capability is an explicit
failure, not permission to repair the host or modify the user's environment.

## Caller-visible contracts to preserve

- **Send:** [SendCommands][send-source] returns 0 for `acknowledged`, 6 for
  `queued`, 2 for `unconfirmed`, and 1 for `refused`, including argument errors
  and `busyExhausted`. See [native send outcomes](../host-replies.md#native-send-outcomes).
  JSON and stderr remain meaningful on nonzero exits.
  Queue acceptance is not final delivery; never replay 2, 6 or an unknown result.
  Script exits 3 (saved outbox), 7 (unreadable switch), 8 (busy exhausted) and
  9 (ineligible target) are not native exit translations. In particular, script
  send exit 7 is not native launch/end exit 7 (unconfirmed).
  A proven pre-send lookup refresh is not a second send.
- **Find/list:** [SessionsFindCommands][find-source] and
  [FleetListCommands][list-source] preserve explicit refusals/errors and exact
  device pins. Script find returns 1 for ordinary failure or 3 for IO failure;
  native find uses 0 found, 2 invalid input, 3 name-not-found, 4 ambiguous,
  5 refused (including ID-not-found/offline) and 6 error. Native ID JSON has
  `result`/`matches`, not the script's `Node`/`Name`/`Source`/`Transport` object;
  name lookup has its own `session`/`candidates` shape. Do not select the first
  ambiguous candidate, discard incomplete snapshot signals or treat an unreadable
  roster as an empty fleet.
- **Launch:** [FleetLaunchCommands][launch-source] confirms only correlated
  `started` plus `registered`, with actual session identity and permissions.
  Exit 7 after submission is unconfirmed: retain the original request and
  reconcile; never mint a fresh ID to retry. Keep host `--profile` separate from
  `--launch-profile`; omitted tuning follows the grant snapshot, not a UI card.
  `--prompt-file <path|->` is present, UTF-8 bounded to 16 KiB, sent whole or
  refused; never trim to a text-box limit. `--wait`/durable queue behavior in the
  launcher design is not a shipped CLI promise at this snapshot.
- **State:** [launch status][status-source] is a read, not a recovery command.
  A successful CLI invocation without validated receipt fields is not success.
  Preserve request/grant binding, duplicate suppression, audit failures,
  quotas and unknown outcomes across caller death or node loss.

## Required parity evidence

These are acceptance cases for subsequent caller cuts, **not results from this
documentation change**. Extend existing fake-based host tests rather than
recreating a script implementation. Compare semantic outcomes and side-effect
counts, not identical stdout or numeric exits where contracts differ.

| Area / existing test home | Cases to retain or add at the caller boundary |
|---|---|
| [SendCommandsTests][send-tests] | Local/remote exact ID and device pin; missing credential, wrong account, ambiguous/stale/incomplete target send nothing; whole UTF-8 stdin/file, blank/control/oversize refusal without text leakage; delivered versus queued/pending/discarded/lost/malformed response; exactly one send and no HA fallback/replay. |
| [SessionsFindCommandTests][find-tests] and list/caller fixtures | All pages and duplicate candidates; exact enrolled names versus workspace titles; zero/one/many matches; malformed page/cursor, offline/incomplete registry and device mismatch fail closed; map script versus native exit codes and ID/name/list JSON shapes by outcome, including one line per machine, without losing state. |
| [FleetLaunchCommandsTests][launch-tests] | Whole prompt and exact UTF-8 boundary; conflicting/invalid inputs refuse before any call; explicit model/effort/context/permission/host-profile binding; registered receipt correlation; malformed/lost reply never retries or claims capacity. |
| [Grant/dispatch tests][host-tests] and native-launcher follow-ons | Expired/revoked/exhausted or wrong-subject grants, trust/kill-switch/capacity denial; same-ID dedupe versus changed binding; restart/caller death; late registration; blocked legacy holder and durable claim fencing. Unsupported required options refuse before a launch. |
| Status/end and caller fixtures | Status on the correct receiving profile; unknown status never means safe relaunch; stale/reused process identity, pending question, protected/unpushed work and unverified tree exit never become an end success or released reservation. |
| Logging/outbox follow-ups | Metadata-only audit, corruption/incomplete-log indication, pair-rate and busy bounds; outbox expiry/capacity/drain and request identity without resend after acceptance or uncertainty. Existing native audit alone is not full script-report parity. |

Unit/caller fixtures use fakes only. Any separately commissioned installed-path,
cross-machine, HA-blocked or lifecycle acceptance runs on disposable Azure VMs,
never live user machines. No load test or test-agent launch follows from this map.

## Dependency order for caller cutover

This proposes dependencies, not backlog rank, launch permission or activation.
The [owner's three stages][decision] are docs/briefs, person grant setup plus
native launch/end, then HA retirement. The finer steps below are this note's
dependency proposal within those stages, not additional owner directions:

1. **Docs/briefs, then read-only consumers.** Name native verbs and remaining
   gaps; port roster parsing and ID lookup with negative fixtures first. Keep
   name discovery separate from routing and preserve file-only reporting.
2. **Proven ID-send callers.** Move each admitted caller directly to native send
   and preserve its nonzero outcome contract. Do not wait for later rate/log/
   outbox improvements, but do not claim those features have migrated.
3. **Person setup, then launch/end consumers.** Existing authorized people set up
   per-target grants separately. Prove offers, explicit tuning, receiving-host
   admission, correlated status and safe lifecycle behavior before cutting the
   authorized launcher, then its `launch-lead`/dispatcher/reader callers.
   Required idle-ending, claims and retained-ledger gaps block only callers
   needing them; never weaken those requirements to make a cutover appear done.
4. **Fence old writers before state handover.** Keep live/in-flight/unknown
   legacy holders blocking until verified drain or durable native migration.
   Replace the second ledger/claim writer only after the [launcher handover
   contract][launcher] holds; missing/offline ownership is not proof of exit.
5. **Retire HA and sources last.** After separately authorized native acceptance,
   cut remaining explicit HA callers and remove obsolete scripts/tests/catalog
   entries with retained parity coverage and evidence. Reconcile installed copies
   separately; source deletion alone does not retire an installed dependency.

Generic effects run on whichever admitted product host owns the session, not a
designated coordinator machine. On node loss, unresolved effects/claims stay
unknown and block unsafe retry until reconciliation. Routing comes from the
product roster/relay; durable coordination follows the [native state
contract][state], with target-host request/provenance records and repo-provider
evidence retaining their specified roles. This map adds no machine-bound
service, OneDrive ledger, watcher, storage authority or autonomous succession.

[issue]: https://github.com/danswett/agent-bridge/issues/5537
[epic]: https://github.com/danswett/agent-bridge/issues/5434
[retirement]: powershell-retirement-map.md
[bridge-cut]: https://github.com/danswett/agent-bridge/commit/9400d738035bd2fa3ec94edfe3f3ed4cd4e0fa4a
[fleet-cut]: https://github.com/danswett/slipgates-fleet/commit/55a3babe179872eafdc58d44b1963c2d6808c39e
[homes]: https://github.com/danswett/slipgates-fleet/blob/main/docs/design/f-lane-engine-map.md#the-two-homes
[decision]: https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#dec-4-native-fleet-commands
[interim]: https://github.com/danswett/slipgates-fleet/blob/main/docs/operations/native-commands-interim.md
[file-only]: https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#interim-manual-doorbell-messaging
[reply]: https://github.com/danswett/slipgates-fleet/blob/55a3babe179872eafdc58d44b1963c2d6808c39e/tools/reply-session.ps1
[find]: https://github.com/danswett/slipgates-fleet/blob/55a3babe179872eafdc58d44b1963c2d6808c39e/tools/find-nodes.ps1
[launch]: https://github.com/danswett/slipgates-fleet/blob/55a3babe179872eafdc58d44b1963c2d6808c39e/tools/launch-remote.ps1
[retired-reply]: https://github.com/danswett/agent-bridge/issues/5568
[rate]: https://github.com/danswett/agent-bridge/issues/5412
[log]: https://github.com/danswett/agent-bridge/issues/5413
[outbox]: https://github.com/danswett/agent-bridge/issues/5414
[launcher]: native-launcher.md
[executable]: native-launcher.md#42-native-verbs-callable-from-any-agent-session
[state]: https://github.com/danswett/slipgates-fleet/blob/main/docs/design/native-fleet-state-contract.md
[send-source]: ../../src/AgentBridge.Host/SendCommands.cs
[find-source]: ../../src/AgentBridge.Host/SessionsFindCommands.cs
[list-source]: ../../src/AgentBridge.Host/FleetListCommands.cs
[launch-source]: ../../src/AgentBridge.Host/FleetLaunchCommands.cs
[status-source]: ../../src/AgentBridge.Host/LaunchStatusCommands.cs
[send-tests]: ../../tests/AgentBridge.Host.Tests/SendCommandsTests.cs
[find-tests]: ../../tests/AgentBridge.Host.Tests/SessionsFindCommandTests.cs
[launch-tests]: ../../tests/AgentBridge.Host.Tests/FleetLaunchCommandsTests.cs
[host-tests]: ../../tests/AgentBridge.Host.Tests
