# Agent usage read: where fleet usage figures come from without Home Assistant (#1405)

**Status: design note. No code changes with it.** Slice S6 of the Home Assistant retirement
epic (#1396); the usage meters are row 9 in fleet `docs/ha-retirement.md`. This note was
written on the belief that the fleet's budget governor reads Home Assistant (HA) usage sensors
(the Copilot plan percentage and the Codex weekly figure); the correction in "Status at main" below
says it does not. This note says what replaces those sensors. Every
claim was checked against the code at the commit this note was written from; file names are
given so a reviewer can check them.

## Owner summary

* **Slipgates already has the figures.** The host reads each agent's allowance and serves it
  on the `usage.get` and `usage.subscribe` ops (`src/AgentBridge.Protocol/Usage.cs`,
  `src/AgentBridge.Host/UsageService.cs`, contract in `docs/protocol/v1-usage.md`). The HA
  sensors are fed from the same readings, so the governor can read the source instead of HA.
* **A process inside an agent session may read them today**, on the machine's local pipe.
  `LocalApi.AgentCapabilities` is `sessions.read` and `usage`, and nothing else
  (`src/AgentBridge.Host/LocalApi.cs:26`).
* **There is no dollar spend figure anywhere.** Slipgates reports how much of an allowance is
  used, as a percent, and for Copilot also credits used and the limit (`AIC`). If the governor
  needs money, nothing today provides it (see "Spend").
* **One small code slice is needed** (about 250 lines, under the 400 limit): a way for a
  script that is not a protocol client to read the figures, plus the comparison check. A relay
  read like #1400's is not needed, for the reason in "Fleet view".

## Where each figure comes from

Both come from the host's own reading of the vendor, then through `usage.get`. Intervals are
the defaults in `UsageOptions` (`src/AgentBridge.Host.Core/Usage/UsageOptions.cs`), changed by
`usage.intervalSeconds` and `usage.idleIntervalSeconds` (`docs/host-config.md`).

| Figure | Window in the report | Read from | How often the host reads |
|---|---|---|---|
| Copilot plan percentage | agent `copilot`, window key `plan` (label `Plan`); `percent` = `100 * used / limit`, with `used`, `limit`, unit `AIC`, `startsAt`, `resetsAt` (`CopilotUsage.cs:165`) | `GET https://api.github.com/copilot_internal/user`, `premium_interactions`. If that fails, Copilot CLI's own cache file, marked `source: cache` with the failure in `error` | Every 120 s while a Copilot session is open on the machine, every 900 s otherwise; never closer than 30 s apart |
| Codex weekly figure | agent `codex`, window key `secondary` (label `Weekly`); `percent` = Codex's `usedPercent` (`CodexUsage.cs:370`) | Codex's own app-server (`account/rateLimits/read`, `source: api`), or the newest `rate_limits` in Codex's recent transcripts (`source: transcript`); the newer wins | Same 120 s and 900 s. The app-server is asked only when the reading is stale: a probe at most every 5 minutes with a Codex session open, every 15 minutes or more without |

A subscriber gets `usage.update` when anything shown changed (at most one per 15 s), and at
least every 30 minutes for an unchanged reading. So the freshest a governor can be is the
host's read interval above plus a few seconds. `measuredAt` says when the vendor was asked;
the governor should use it, not its own receive time, and treat a reading over an hour old as
stale, as every client does.

Look windows up by agent and key, never by position. Read `secondary` as weekly only while its
label is `Weekly` (the host labels by duration, `CodexUsage.cs:356`). Codex has no `startsAt`
because its windows roll. `percent` is always "how much is gone"; the host converts Copilot's
"remaining".

## What an agent credential may read, and may not

As the code stands (`LocalApi.cs`, `RemoteAuthorization.cs`, `AgentCredentials.cs`):

**May read, on the local pipe only:**
* `usage.get` and `usage.subscribe`, including `{ "shared": true }`, which adds the readings
  the host keeps from the account's other machines (below). A launched agent's credential has
  scope `read` (`AgentCredentials.Prepare`), and `agent-launch-scope.md` lists `usage.*` in it.
* Alongside: `sessions.list`, `session.get`, `sessions.subscribe`, `launch.options`.

**May not:**
* Act or manage: `host.*` management ops, `host.peers.*`, `update.*`, and answering, replying,
  stopping or launching sessions (`LocalApi.Acts` and the `host.` guard). Those are for the
  person.
* Read usage over the relay. A person's device may; an agent has no principal on the relay. The
  only relay usage path is host to host (`HostOperations` in `RemoteAuthorization.cs`),
  carrying `hello` and `usage.get` and nothing else.
* Change what is read. `usage.publish`, the paces and `usage.copilotAccounts` are host config,
  set by the person; config changes are refused to agents (guard #67).
* Obtain any vendor credential. Claude's and Codex's are never opened by the host, and Copilot's
  token is not handed out. A report holds percentages, amounts, times, the account name or an
  opaque key, and the plan.

A script that is neither the app nor an agent (another process of the user's) may also call the
usage ops on the pipe, as it may the sessions ops, and no acting ops. A governor run as a plain
scheduled script gets exactly the same read.

**Decision for the owner:** keep usage as a read every launched agent credential holds, as
today. `agent-principals.md` once pencilled usage as a later, separate grant, but the code
already grants it. Narrowing it to the governor alone would change `AgentCapabilities` and the
scope, would be a sensitive slice, and is not needed for this note. Recommended default: leave
it.

## Fleet view without a relay read

The governor wants the account's figures, not one machine's. `usage.get` with `shared: true`
already returns that from the local host: its own readings, then the freshest readings it keeps
from the account's other machines, each marked `readBy` (`UsageShare.Serve`; at most 16 entries
and 48 KiB). Hosts ask each other every 5 minutes (`UsagePeers.cs`, `v1-usage.md` "Shared
readings") over channels between the account's own devices. So no new relay read is needed.

What the governor must know:
* A peer reading can be about 5 minutes older than that machine's own. Use `readBy` and
  `measuredAt`.
* A reading with **no account** is never taken from a peer (#200). Codex's transcript reading has
  no account key; only an app-server reading made while its login held steady has one. So the
  Codex weekly figure is fleet-wide only when a keyed reading exists. Otherwise the governor sees
  the local machine's reading only. "No figure from machine B" is not "nothing used on B".
* A host with `usage.publish` false offers no `usage` at all.
* A failure is a reading with no windows and an `error`; it is not "zero used". An agent that
  has never run on the machine is absent, not zero.

## How the governor's figures are compared with the app's

The app and PWA show one merged report (`pwa/js/usage.js`, `UsageViewModel`): group by agent and
account, a reading beats a failure, then the latest `measuredAt` wins (`UsageShare.Outranks`).
The governor must choose its figure by the same rule, or the two can differ because they picked
different machines' readings, not because anything is wrong.

The check passes only if all of this holds:

1. Take **ten readings**, at least a minute apart.
2. For each, record the governor's figure (agent, window key, `percent`, `measuredAt`, `readBy`)
   and, within 60 seconds, the figure the app shows for the same allowance (read off its merged
   row; for an automated run, `usage.get` with `shared: true` on the app's own host).
3. A reading passes when the two `percent` values differ by **1.0 point or less** and the two
   `measuredAt` values are within one read interval. A pair where the vendor figure changed
   between the two reads is retried once and not counted.
4. All ten pass, for Copilot `plan` and Codex `Weekly` each.
5. The result goes on the issue that retires the HA sensor, as evidence for the usage row of
   the parity checklist and the retirement gate.

The host reports to a tenth and the app shows what it is sent, so the one-point margin covers
rounding; it is there for different machines and read times, not different arithmetic. During
the HA-off rehearsal the governor's figure is also compared once with the HA sensor's, to the
same margin, while both run. After HA is off, the app is the reference.

## Spend

Slipgates has no dollar or token spend figure. Windows carry `percent`, and `used`, `limit` and
`unit` (`AIC`) only where the vendor gives amounts, which today is Copilot. Nothing in
`src/AgentBridge.Protocol/Usage.cs` carries money or tokens. If the governor's "spend" is these
percentages, nothing more is needed. If it needs dollars or tokens per session, that is a new
reading from the vendors, not a repackaging, and it is not sized here. Product should say
which the governor uses before S6 is cut.

## Code slice needed

The figures are exposed, but a search of `src` and `tools` found no command or helper for a
script to read them; the PWA, the app and the HA connector are the only readers. One slice,
estimated **about 250 changed lines (size M), under 400**:

1. A read-only helper any script can call: open the local pipe, `hello`, `usage.get` with
   `shared: true`, print JSON, choosing one figure per allowance by the apps' rule. Reuses
   `UsageShare` and the protocol records; no new op. About 150 lines with tests.
2. The ten-pair comparison above as a script or test tool that writes the pairs and a verdict.
   About 100 lines.

### Status at main 0416b9d7b (the remaining slice)

This status supersedes "Owner summary" and "Code slice needed" above where they disagree.

* **Part 1 landed:** `usage-read` in the rehearsal tool (`tools/AgentBridge.Rehearsal/UsageRead.cs`,
  tests in `UsageReadTests.cs`; #2647, #2656). An MCP usage read also landed (#2824).
* **Part 2 is the remaining slice:** the ten-pair comparison, about 100 lines with
  tests-first RED then GREEN, as a rehearsal-tool command that writes the pairs and a verdict
  under the rules in "How the governor's figures are compared". #1405 is closed, so it has no
  open code issue and no command or verdict format yet; open one first (Part of #1396).
* **Correction to "Owner summary":** the fleet repo has no code that reads the HA usage sensors.
  The budget governor reads spend from the F1 KPI snapshots (`governor/fleet_governor/core.py`,
  `board_spend`), not from `usage_*` sensors, and the quota watch is fed from the machines
  directly and is not built (fleet #63, #64 and #69 are GitHub API quota issues, not an
  agent-usage watch). The sensors are named only in fleet `docs/ha-retirement.md`. So row 9
  (usage meters, slice S6 there; row 14 is other HA uses) needs the comparison and this
  correction, not a consumer switch; a consumer is added later against `usage-read` when the quota watch is built.

Not in the slice: changing what an agent credential may do, relay reads, new readings, spend,
and the HA connector. It does not touch `sensitive_paths` (no protocol, relay, auth or token
change) unless the owner narrows the scope above, which would make it sensitive.

## Not verified

* That the governor's host has peers connected. Without them it sees only its own machine's
  readings, which is what the HA sensors gave from that machine.
* Live read intervals on the owner's machines. These are code defaults; config may differ, and
  the comparison above measures the real result.
* Whether the host classifies a plain scheduled script as an agent or as another caller of the
  user's. Both may call usage, so the result is the same.

## Proposed beta exit contract: project attribution and unknown data

Part of [the usage contract slice](https://github.com/danswett/agent-bridge/issues/4913)
under [installed-product beta exit](https://github.com/danswett/agent-bridge/issues/4859);
extends [account usage](https://github.com/danswett/agent-bridge/issues/172).
**Design and synthetic scenarios only.** This section distinguishes current behavior from
future requirements. It adds no protocol fields, collectors, telemetry, retention, deployment,
budget activation or grants, and does not change the private fleet cost collector.

### Current native evidence, not project spend

The baseline here is `UsageReport` / `AgentUsage` / `UsageWindow` and `UsageShare`
(`src/AgentBridge.Protocol/Usage.cs`), `UsageMerge` (`src/AgentBridge.App.Core/Machines.cs`),
`UsageViewModel` and `UsageCache` (`src/AgentBridge.App.Core/`), and the three collectors
under `src/AgentBridge.Host.Core/Usage/`. The [usage protocol](../protocol/v1-usage.md)
remains the current wire contract. The earlier S6 comparison status is historical:
`UsageCompare.cs` and `UsageCompareTests.cs` now exist; no comparison run is claimed here.

| Quantity | Evidence available now | Meaning and limit |
|---|---|---|
| Allowance percentage | Every reported window's `percent`; provider, account identity, window key, `measuredAt`, source and optional reset bounds | Account allowance used in that provider window, not consumption by a Slipgates session or project |
| Provider-native measured amount | Copilot `plan`: `used`, `limit`, `unit: AIC`, derived from `premium_interactions` entitlement and remaining | Account-window amounts only. Neither an allocation to sessions nor a price |
| Claude allowance | Claude Code cache: `session`, `weekly_all`, `weekly_opus` when present; percentages and reset times | No measured amount/unit in these readings. `Session (5h)` is a provider allowance window, NOT a Slipgates session |
| Codex allowance | App-server or transcript: `primary` / `secondary` percentages, reset times and duration-derived labels | No measured amount/unit here; no start guessed for rolling windows. Keyless transcripts do not identify a fleet-wide account |
| Actual session consumption | Not present in `UsageReport` | Unknown, even if a session is bound to a project and its provider account is known |
| Monetary cost | Not present in `UsageReport` | Unsupported/unknown; neither AIC nor an allowance percent supplies a currency or price |

Keep percentage, native amount, actual session consumption and money as separate dimensions.
Do not sum or average allowance percentages across windows/accounts/providers, convert Claude
percentages into AIC, invent token counts or prices, or divide an account allowance among
active sessions, roles or projects. An account-window difference is not session consumption:
other sessions, external use, resets and delayed readings can explain it.

**Existing display/cache semantics stay unchanged.** One allowance row groups by provider
(`agent`) and `accountKey`, else case-insensitive `account`; keyless readings stay scoped to
the original reader host. Clients stamp a host's own readings with that host before merging.
A reading outranks a failure, then the latest `measuredAt` wins; a newer failure can lend its
error. Account observations from two hosts are alternatives, never additive consumption.
The app's existing keyed/keyless transition rules still apply. Stale means older than one
hour; lapsed windows show `Reset`, not zero or a current percent.

Retain the per-signed-in-account 14-day cache, live-first ties, separate newer failures,
32-allowance bound and 10-minute future-clock limit. Sign-out deletes retained readings;
account changes do not reuse another account's cache; forgotten/removed reader devices are
excluded under the existing roster/presence rules. Offline is not forgotten: an eligible
cached reading may remain visible with its original age and provenance, not as fresh usage.
A device that never saw a reading has no figure. None of this is a durable project ledger.

### Minimum future attribution evidence

The names below describe required evidence, **not shipped fields or an ingestion API**.
Project/session/state identity contracts must be accepted before implementing the binding;
stable role identity follows [role IDs](role-ids.md), whose design is not rollout authority.

| Evidence | Required binding and provenance |
|---|---|
| Attribution | Exact project ID and exact session activation ID; exact stable role ID when a role exists, otherwise explicitly unbound/unknown role. Include account scope, authenticated originating host ID, assignment revision/effective interval and a verifiable reference to the accepted project/session/role assignment |
| Native observation | Provider and native account identity, metric/window key, amount and unit only if supplied, window/reset bounds when known, original `measuredAt`, original reader host ID, `source`, error and ingestion time kept distinct |
| Session consumption event | Provider evidence identifying that exact session/activation, stable event ID or monotonic sequence, native metric/unit, delta or cumulative-counter semantics, event interval, reset/baseline and completeness information, plus the attribution revision valid for that interval |
| Coverage | Which expected session/root sources were readable, absent, offline, stale, unsupported or conflicting, over which interval; accepted source and binding evidence, not a claim that discovery found everything |

Project paths, working directories, host/display names, role labels and model names are not
identity or proof of assignment. A missing root cannot establish absence of consumption.
A rename leaves the stable role ID unchanged; a successor is a different session activation
and needs its own binding. A reassignment splits at the proven effective boundary; if an event
straddles it without a measured split, that event's project/role attribution is unknown.
Do not retrospectively assign earlier use from today's binding.

Retain an unbound/unknown bucket with its reason and evidence reference rather than dropping
unmatched consumption or guessing the project. Conflicting or unverifiable bindings remain
unknown, not whichever label arrived last. No role name, attribution record, observed amount
or budget display authorizes any launch, end, message, deployment or other action.

A future aggregator must deduplicate replayed events by authenticated source/account and
stable event identity; observing the same event on another host does not create another
charge. Sum only non-overlapping, uniquely attributed session measurements with compatible
provider/metric/unit and interval semantics. Cumulative counters need a proved baseline and
reset handling, never summing snapshots; allowance observations never enter that sum.
Keep different units/providers separate. Show a known subtotal with incomplete coverage as
**partial**, with the total unknown; never present it as a complete project total.
An explicit zero needs supported, complete measured evidence for the stated interval.
Missing attribution or unsupported money is **unknown**, never zero, an inferred allowance
share, or a zero-valued fallback. Cost needs independently supported billing evidence with
currency, interval and provenance; this proposal chooses no prices or monetary conversion.

### Synthetic scenario table (acceptance fixtures, not runtime tests)

All identifiers below (`H-A`, `P-A`, `S-A`, `R-A`, `acct-A`, etc.) are deliberately synthetic
aliases, not valid production IDs or protocol vectors. Numbers are invented examples of
real native quantity types, not account, host, project or cost data. `t1 < t2` are relative
observation times; no local roots, prompts, transcripts, credentials or billing data are used.
Every row expects project/session consumption and money to remain unknown unless separately
proven by the proposed session-event evidence; an allowance row alone never proves them.

| Scenario / given evidence | Required result |
|---|---|
| Same allowance on two hosts: Copilot `acct-A/plan`, same reset; H-A at t1 reads 30%, 300/1000 AIC; H-B at t2 reads 40%, 400/1000 AIC | One allowance row: t2, 40%, 400/1000 AIC, read by H-B; NOT 70% or 700 AIC. No project allocation |
| Keyless Codex transcript on H-A and H-B | Two host-scoped rows, not one proved shared account or a summed fleet total; preserve keyed/keyless transition rules when keyed evidence arrives |
| Missing root for expected S-A, or provider never run / no reading seen | Coverage missing with reason; no figure, not zero. P-A's actual consumption total is unknown; any independently known subtotal stays partial |
| H-A offline, eligible account-cache reading last measured two hours ago | Keep it visibly stale with original reader/time, not current usage. After 14 days exclude it; never replace it with zero |
| H-A forgotten or signed-in account changes / signs out | Apply existing removal/account-isolation/deletion rules; do not recover its reading from a peer copy or attribute it to the new account |
| Recent read attempt fails beside an older reading | Retain reading plus newer failure by existing merge rules; show the error when stale or no reading exists. Failure is not zero consumption |
| Window reset since reading, with no newer measurement | Show `Reset`; current-window allowance and consumption are unknown, not zero or the last window's amount |
| S-A exists but no proved project binding (even if its account allowance is 40%) | Project attribution unknown/unbound; do not assign it to the current directory, a similarly named project or a share of the 40% |
| R-A display name changes from `Builder old` to `Builder new`; proved P-A/S-A/R-A IDs unchanged | Same attributed identity, label only changes. Another role with the old name gains neither attribution nor authority |
| S-B succeeds S-A in R-A, or S-A changes from P-A to P-B | Require distinct activation binding / effective revision. Do not copy S-A's consumption into S-B or reassign history; an unsplittable boundary event stays unattributed |
| P-A spans Copilot 400/1000 AIC at 40% and Claude `weekly_all` 25% | Separate account-context rows: Copilot AIC amount and Claude window percent. No 65% total, Claude-to-AIC conversion or price; neither row is measured project consumption |
| Proposed session event E-A is replayed via H-A and H-B; another event has missing/conflicting binding | Count E-A once only if provenance and binding verify; leave the other unbound with reason, mark coverage partial and total unknown. No double-count or silent drop |

### Bounded follow-ups and prerequisites (not enablement)

| Follow-up | Minimum prerequisites and stop condition |
|---|---|
| Ingestion and attribution | Accepted P0 project/session/state and role-identity contracts; authenticated assignment provenance and a supported provider per-session source. Define units, replay/reset and missing-root behavior first. Until that source exists, show allowance context only; no new scraping or invented per-session spending |
| Durable aggregation | Accepted ingestion events plus account-scoped durable-state, idempotency, correction, access, retention/deletion and coverage contracts. No home VM: state must survive any reader/worker leaving, in an approved protected distributed/account service. Until its privacy/storage design is accepted, the existing client cache is not that service |
| App display | Accepted read model and completeness rules; separate account allowance, native session subtotals, attribution unknowns and unsupported money with source/age/coverage. Keep the existing allowance page/cache behavior; no blended project grand total across incompatible units |
| Budget enforcement | Verified complete timely measurements, accepted durable state, explicit budget/unit policy and separately authorized person-issued enforcement/grant contracts, including failure/revocation/audit behavior. Unknown/stale/partial usage cannot be asserted within budget or create authority; stay advisory/unavailable until those prerequisites land |

Future ingestion/aggregation can run on any authorized live worker; losing one must expose a
coverage gap until another resumes from accepted durable state, not reset usage to zero.
This is a requirement for a later design, not a new running component or storage commitment.
Preserve current privacy boundaries: no new vendor credentials, raw identity derivation data,
prompts, transcript contents, local paths or historical backfill are collected by this cut.
Shipping this note is neither a beta-exit pass nor permission to deploy or auto-budget.
