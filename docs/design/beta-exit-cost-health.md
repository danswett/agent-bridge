# Beta exit acceptance: cost and health visible in the app

**Status: acceptance design only; NOT RUN.** Delivers the design note for
[the cost/health slice](https://github.com/danswett/agent-bridge/issues/5573) of
[product-only beta exit](https://github.com/danswett/agent-bridge/issues/4859).
This is not implementation, runtime acceptance, a new collector or permission
to enable budgets, supervision, notifications or remote administration.

## Scope and existing evidence

Refines the cost/health row of [the portable-fleet contract](beta-p0-portable-fleet.md#2-exit-acceptance-all-rows-not-a-preview),
not its other exit rows. The [usage attribution contract](agent-usage-read.md#proposed-beta-exit-contract-project-attribution-and-unknown-data),
[roster contract](roster-contract.md) and
[off-host watch proposal](session-watch-off-host-contract.md) own the detailed
identity, coverage and continuity rules; this note adds no wire schema or timers.

Today the Windows app's [Usage view](../../src/AgentBridge.App/UsageView.xaml)
and [PWA Usage page](../../pwa/js/ui/usage-view.js) show account allowances,
not measured project/session spend. [The usage protocol](../protocol/v1-usage.md)
supplies provider/account/window, source, reader, measurement age, percentages
and native amounts where available. Neither those readings nor a green machine
presence indicator proves project cost, a running watch or complete fleet health.

## Required screens and data sources

Screen names below describe required product surfaces, not shipped navigation.
Existing Usage remains account context; the additional projections are beta gaps.
The installed app must expose them without a terminal, scripts or a Fleet checkout;
record the client and route used, including the supported remote/phone view.

| Screen / drill-down | What the person must see | Native source and acceptance boundary |
| --- | --- | --- |
| Usage / account allowances | Provider, account/window, used percent, native amount/unit when supplied, reset, original age/source and reader provenance; absent/stale/error distinguished | Existing host usage collectors through `usage.get` / `usage.subscribe` and account-scoped merge/cache. One allowance seen on two hosts is one observation, not two charges; keyless readings stay host-scoped. |
| Project cost / role / session | Selected project and interval, exact role/session attribution, provider-native measured subtotals, coverage and unbound/unknown use; unsupported money explicitly unknown | Future authenticated session-consumption events and accepted assignment revisions, aggregated in approved durable product state. Account allowance deltas, paths, display names and model labels cannot supply attribution. |
| Project budget | Separate unit/window limits, measured use and outstanding reservations, remaining headroom only when provable, policy revision, advisory/enforced/unavailable status and reason | Person-approved budget policy plus the durable usage/reservation ledger and admission result. A zero limit is no new cost; incompatible units stay separate. Unknown/stale/partial evidence cannot assert within-budget or create available headroom. |
| Machines / sessions | Scoped roster completeness, device online/offline/unknown, session state and state age, error/wait reason, source age and discovery gaps; drill-down to exact execution | Authenticated host observations and native account-scoped roster projection, bound to device/session activation and source revision. Missing/partial rows are not an empty healthy fleet or proof that sessions ended. |
| Fleet health / watch details | Watch expected/enabled/unsupported, last verified progress, discovery coverage and stale/unknown reason, separately from connectivity; any notice's confirmed/refused/unconfirmed outcome | Accepted off-host observer using native presence, admitted watch-progress producer and protected incident state. Roster heartbeat is not watch progress; queued notification is not delivered. Missing producers remain explicit gaps. |

Show source/measurement time, coverage and last verified revision in the relevant
details; receiving or redrawing cached data must not refresh its evidence age.
Use viewer-local UI times; retain unambiguous original times in evidence.
Allowance readings older than one hour remain stale and a lapsed window shows
`Reset`, not zero. Health freshness uses its accepted per-field policy, not the
allowance timer; unsupported watch thresholds stay undecided, not invented here.

Sum only uniquely attributed compatible consumption events with proved interval,
baseline/reset and replay semantics. A known subtotal with missing coverage is
**partial; total unknown**. Keep an unbound bucket with its reason. Money needs
independently supported billing evidence, currency and interval: no estimated
price, percentage-to-token conversion or Claude-to-AIC grand total.
Role renames do not reassign history; succession/reassignment needs its own
activation/effective binding and cannot duplicate or retrospectively move usage.

## Placement, persistence and node loss

Collectors and session observations run in installed hosts on eligible enrolled
machines; generic health observation and app projections belong to the product
engine, not a repo CI/PR interpreter. No named VM or coordinator owns the feature.
Provider/PR policy remains in the agent-bridge blueprint pack, outside this view.

Authoritative project usage, assignments, reservations and health incident/cursor
state must use the accepted protected, account/project-scoped product service
behind the relay. Existing memory-only roster and client usage cache are not
that ledger. Privacy, retention, access and storage approvals remain prerequisites;
this note approves no new collection or retention.

If a collector/observer leaves, preserve its original evidence and expose the
coverage gap. Another admitted product worker resumes from durable verified
state, deduplicating the same events/incidents; it never resets cost, refunds an
uncertain reservation, repeats an uncertain notice or inherits action authority.
No eligible worker or unavailable service means visible unknown/HOLD, not healthy.
Read-only historical data stays labeled historical; no HA/OneDrive fallback.

## Disposable-VM evidence required (NOT RUN)

Use the portable-fleet contract's two clean supported disposable Azure VMs,
one tester and tester-owned project/repository. Install only the signed product,
selected supported agent CLIs and declared project prerequisites after separate
person setup/consent and test authorization. No live-machine experiments,
stress/soak tests, borrowed SG identity or induced production outages.

Deny HA endpoints and Fleet runtime dependencies; no `FLEET_TOOLS`, Fleet clone,
OneDrive ledger, external collector, PowerShell control loop, RDP or terminal
workaround may supply an acceptance row. Test instrumentation may retain redacted
evidence but cannot become the runtime data source or fabricate a live producer.
Any fake-input unit results remain separate from product-only runtime proof.

| Scenario | Product-only evidence needed |
| --- | --- |
| Baseline and cross-machine view | App screenshots plus matching redacted native evidence for both hosts, one selected project and its role/session activations. Correlate each displayed figure/reason with source, interval, revision, age and coverage; prove remote visibility without the collecting host's UI. |
| Allowance merge, native units and reset | Same keyed allowance observed on both hosts appears once; keyless readings remain separate. Provider percentages/native units match their source. A naturally lapsed window without a fresh reading shows `Reset`; missing/newer failed/stale reads never become zero or fresh use. |
| Actual attribution and replay | At least one supported provider supplies real session-consumption evidence with a verified project/role/activation binding. Show the compatible subtotal and source event references; source replay/reconnect cannot double-count. Unbound/conflicting or unsplittable reassignment events remain unknown, not allocated by name. |
| Budget boundary and unavailable usage | Display accepted limits, units, interval, reservations and mode. Under separately authorized bounded admission, show the configured within/at-limit outcome without a cost-generating load test. Missing/stale/partial usage cannot report safe headroom; any unavailable enforcement is visible, not a passing enforced budget. |
| Session state versus host presence | Show a working and a waiting/error or unsupported session fact with its age/reason. An online host with held/incomplete discovery does not show complete health; an absent session is not marked ended without native proof. |
| Watch stops while host stays online | In the authorized disposable scenario, preserve online presence while admitted watch progress stops. App shows the accepted stale-watch reason within its approved bound, or explicitly unknown if the producer/policy is unavailable; a roster heartbeat cannot clear it. |
| Node/source loss and return | Take one test source/observer offline by the authorized VM procedure. The surviving client distinguishes reported-offline, stale watch and unavailable observation. Reconnect restores currentness only after verified resync; original usage/event/incident identity survives without duplicate charges/notices. |
| Protected state or relay unavailable | App labels cached data historical and current coverage unknown; dependent budget admission stays HOLD/unavailable. Recovery reconciles retained reservations/cursors rather than starting an empty, healthy ledger. |

Record exact signed build/client versions, test interval, selected scope,
accepted policy/threshold revisions, enablement and authorized scenario; include
correlated request/event references, source snapshots and before/during/after
screenshots with expected/observed results. Redact credentials, raw account IDs,
paths, prompts and transcript/command contents; use consistent evidence aliases.
Record negative cases individually as PASS, FAIL, INCOMPLETE or NOT RUN.

Only complete matching native evidence plus visible app behavior passes a row.
Correctly showing unknown passes that negative display check, not missing positive
attribution, budget or supervision coverage. If a provider cannot measure session
use, retain allowance context and explicit unknowns; do not certify its project
cost coverage. Missing producers, approved policies, durable state or authorized
runtime evidence leave the affected exit row INCOMPLETE.

Acceptance is read-only visibility plus separately authorized budget evidence,
not permission to end/restart sessions, answer prompts, widen grants or repair
trust/credentials. This design changes no code, switches, authority or receipt
rules. Quality evaluates the eventual evidence; merging this note completes only
the design slice and checks no box on the parent beta-exit issue.
