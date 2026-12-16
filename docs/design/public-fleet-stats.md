# Public aggregate fleet stats from the relay

Part of https://github.com/danswett/agent-bridge/issues/5139.
Design only, Dec 2, 2026 PT; no endpoint, collection, setting or rollout ships here.
The [issue][issue] requests live tiles on https://roadmap.slipgates.com, public
aggregates only, a read-only unauthenticated cacheable relay read, security review
and owner opt-in default OFF. Section 7 records the owner's Dec 2 rulings at
16:01 and 16:10 PT, as relayed by Chief S25: the relay is the roadmap source,
exact working counts by role, a 30-second cache, and enablement by configuration
after review and deploy while the code default stays OFF. Other contracts and
numbers remain **recommendations awaiting decisions**. Unknown inputs stay unknown.

The [beta exit][beta] requires installed-product operation without recurring
PowerShell, Home Assistant, a fleet checkout or a machine task. This design must
not turn the present tile producer into a required service.

## 1. Public boundary

Only these measures are candidates for publication, for an explicitly approved
publication cohort (see section 7), never an arbitrary account requested by a caller:

| Measure | Meaning |
|---|---|
| Agents working: builders, reviewers, leads | Exact count of distinct reported session activations whose latest eligible report says `working`, by role; no names or content and no suppression or rounding (see section 7) |
| Cost units per merge today: builders, reviewers, leads | Measured consumption in each role during the chosen day so far, divided by the same complete count of eligible merges during that interval; unavailable pending R7 and accepted unit/precision policy |

These are **agents, not people**. One person may run many agents; this cannot
measure unique people. Recommend changing the tile caption accordingly.
For cost, "per merge" is an aggregate efficiency ratio, not the measured cost of
an individual PR: lead/reviewer work and unsuccessful work remain in the numerator.
Do not charge that numerator only to sessions whose PR happened to merge.

Never expose session names, titles, short/full IDs, activation IDs, node IDs,
repos, projects, branches, PR identities, machines, hostnames, locations, IPs,
prompts, transcripts, questions, answers, commands, paths, account IDs, logins,
vendor account keys, credentials, individual usage or anything per-session or
per-person. Hashed identifiers, stable pseudonyms and links to private evidence
are also forbidden. No raw units, exact merge denominator, cross-role grand total,
role-holder list, model breakdown, free-form labels or historical query dimension
is included. Closed schema/version, day/unit, snapshot freshness and fixed
metric availability states are metadata, not an escape hatch for arbitrary text.
Other product accounts are excluded unless separately and explicitly consented.

## 2. Evidence and missing product sources

Product baseline: [main at 97dbffed2bbcfbac7e8138e4586abddf476002f4][baseline].
This is code evidence, not proof of what is deployed.

| Input | What exists now | Limit / smallest missing product source |
|---|---|---|
| Working state | [FleetPublisher][publisher] reads the host session source, publishes `state`, identity and optional role fields. [FleetPublication][publication] coalesces changes over 75 ms and heartbeats every 20 s | A reported state, not measured CPU work. During a discovery hold the report keeps held agents' rows and is marked `truncated` (partial); sharing off publishes an empty set. Do not equate missing discovery with zero |
| Three public roles | [DisplayRoles][roles] accepts `builder`, `reviewer`, `lead`, `helper`; production [host wiring][wiring] passes the launcher's display-role lookup into publication | Use display roles for presentation only. `sessionRole` is just `lead` / `one-shot`, not builder vs reviewer. Missing/helper roles are not guessed from names or silently reassigned |
| Current fleet population | [RelayHub][hub] accepts host-only own-machine registry puts within the authenticated account and serves own-account registry reads/subscriptions | [RosterFields / SessionRegistry][registry] admit up to 32 byte-bounded pages per machine, but production paging stays dark pending reader assembly; hosts keep publishing the legacy fitting subset with `truncated`/`total`. Freshness expires 60 s after receipt, records drop on disconnect and are process memory. [Session-set][session-set] explicitly rejects complete/durable catalogue claims |
| Trust and identity | [Registry stream prerequisite][pr4814] supplies account generation/revision continuity; [host-local reader][pr4842] supplies connection-local projections | Neither proves complete discovery or host signature validity. [FleetTrust][trust] signs conditionally; relay acceptance checks signature shape, not roster-bound crypto verification. Require verified enrollment/signature, account/machine binding, freshness/replay and full activation identity before public admission, not a `Verified` flag or stream revision alone |
| Role consumption | [Usage records][usage] hold account allowance windows; Copilot can supply `used` / `limit` in AIC. [Usage attribution design][usage-design] distinguishes these from measured session use | No per-role/session consumption ledger in these reports, no common cross-provider unit and no money. Smallest honest addition is supported provider session-consumption evidence, bound to activation and role interval, deduplicated and durably aggregated; no division of allowance among active agents |
| Merges today | No merge completion stream or denominator exists in the relay, registry or usage inputs above | Add native product-provider completion/reconciliation, stable dedupe and a complete watermark for the approved repo set, including person/provider merges in scope. This is not a request-time GitHub search |
| Existing tile inputs | Legacy [counts producer][producer] delegates people collection to `people.produce`; reads the private `cost-fleet/cost.json` aggregate for cost; copies its units, merges, ratio, role rows and seven-day series. Separate GitHub queries produce fleet-repo counts | The producer is a publisher, not a product cost ledger. Its `Lead` / `Chief` / `Builder` / `Reviewer` / `Other` vocabulary differs from the proposed three roles. Do not relabel old values as product-native measurements or infer a unit from the word `units` |

The [issue][issue] reports a disabled task for 22 hours and stale people data
since Nov 19; no live task or credential inspection was performed here.
[Existing hourly stats][hourly] count HTTP route groups and app timing buckets;
their read is bearer-key protected. [Relay metrics][metrics] count sockets,
frames and outcomes, not sessions working, role spend or merges.
Do not expose that protected endpoint or repurpose socket gauges as these tiles.
[Observability privacy][observability] still applies; no new identifying tags.

Recommend a separate relay-private aggregate projection, not a public wrapper
around `registry-get`. Its internal reducer consumes only approved accounts and
the minimum verified fields; it constructs a fresh allowlisted public DTO.
No object/JSON pass-through, telemetry-label expansion, transcript scraping or
upload of existing private cost files.

Deduplicate by account, verified machine and full activation identity; a short
node or display name cannot substitute. Ignore superseded connections/revisions.
For a complete fleet-total claim, truncated records, missing full identity/role,
unsupported signing, gaps, held discovery and unresolved expected publishers
prevent a complete working count;
return unavailable, not a lower count advertised as the fleet total.
Today's wire cannot distinguish all those conditions, so completeness/visibility
evidence is an explicit prerequisite for that claim, coordinated with
[session-set][session-set], not an inference from `truncated=false` or an empty
array. Completeness (S3) remains an open owner item; the first working-only build
in section 6 precedes it and must not claim complete fleet coverage. At minimum,
a truncated input or no fresh records makes working unavailable, not zero.

A fresh working session with no `displayRole` is unattributed: it counts in none
of the three public roles and does not make the metric unavailable (Chief S53,
Dec 14: the people tile was blank whenever one role-less builder worked). The
role cells are therefore lower bounds over labeled sessions, not a fleet total.
An explicitly labeled `helper` remains excluded, and a nonworking session with no
role does not affect working counts. This does not establish the broader S3
completeness guarantees.

Launchers must explicitly supply `displayRole` (`builder`, `reviewer`, `lead`
or `helper`) on new launches, or `--display-role` with native `fleet launch`.
The publisher sends that recorded claim only after negotiating
`rosterDisplayRole`; missing claims stay unknown. Neither a session name nor
`sessionRole` is a fallback: `one-shot` cannot distinguish builders from reviewers,
and the separate `lead` lifecycle hint is not a display-role claim. Existing
unlabeled sessions are not relabeled by this reducer.

For cost, require compatible native unit, non-overlapping measured events,
role binding effective at the event, dedupe/reset handling and matched merge
scope/day/watermark. Unknown or mixed units, missing roots, role reassignment with
unsplittable use, provider failure or incomplete merges make the ratio unavailable.
Zero merges makes it unavailable, not zero or infinity. A known subtotal must not
be presented as a complete ratio. The existing [usage attribution design][usage-design]
owns that private evidence model; this proposal adds no competing collector.
The owner ruled at 16:01 PT Dec 2 that cost comes later from the relay through
roster R7, https://github.com/danswett/agent-bridge/issues/4975. Until that supported
source exists, cost stays unavailable.

## 3. Candidate public read contract

Recommend one fixed `GET /v1/stats/public/fleet`, HTTPS, no credentials/cookies;
`HEAD` returns the same headers without a body. No account/fleet/repo/date/filter
parameters, path selectors or public writes. Reject query parameters rather than
letting them create cache variants or drive computation. This route does not
subscribe to or authorize any session action.

Illustrative response, **not an implemented protocol or a live measurement**:

```json
{
  "schema": 1,
  "working": {
    "asOf": null,
    "expiresAt": null,
    "state": "unavailable",
    "byRole": {"builders": null, "reviewers": null, "leads": null}
  },
  "costPerMergeToday": {
    "asOf": null,
    "expiresAt": null,
    "day": null,
    "timeZone": "America/Los_Angeles",
    "unit": null,
    "state": "unavailable",
    "byRole": {"builders": null, "reviewers": null, "leads": null}
  }
}
```

Keep all keys fixed, reject unknown/duplicate fields at the producer boundary,
cap serialized output at 2 KiB. Counts are bounded nonnegative integers; ratios
are bounded finite nonnegative numbers in the single explicitly named unit.
Null means no publishable value, never zero. No numeric strings, NaN or infinity.
Each metric's `state` is `available` or `unavailable`; available working counts
are exact, including 0-4, with no rounding to multiples of five. Unavailable
covers missing/incomplete source data without publishing internal reasons and
has all-null cells. Truncated input or no fresh records makes working unavailable.
Private diagnostics retain curated reasons, never identities in logs.
No new public health side channel.

`asOf` / `expiresAt`, when present, are UTC snapshot watermark/expiry times, not
individual event times or the time someone fetched the endpoint. A complete-total
claim needs the oldest complete input watermark; the first working-only slice
does not prove that coverage. Unknown has null times.
Recommend PT calendar day, midnight-to-watermark, with DST-aware boundaries;
the wire uses the IANA zone above. No previous-day number carries into "today".
The unit stays null until an accepted measured-unit source exists; multiple
incompatible units require a separately agreed schema, never an invented sum.

The owner accepted a 30-second cache at 16:10 PT Dec 2. Working counts have no
60-second bucket or bucket-release delay. Recommend page polling every 30 s;
cache/client waits and source freshness still apply, so this is not a promise
of instantaneous activity. Cost remains unavailable pending R7; its eventual
source cadence and precision are not decided here. Replica loss, restart and
deploy resets can make working unavailable indefinitely.
Do not refresh `asOf` when only the HTTP read succeeds.

Recommended headers for a valid public representation:
`Content-Type: application/json`, `X-Content-Type-Options: nosniff`,
`Cache-Control: public, max-age=30, s-maxage=30, must-revalidate`,
`ETag` from the exact already-redacted bytes, and normal `Date` / `Age`.
`304` is permitted only while the configured publication gate and metric expiry
remain valid, with the S2 consent fence when implemented; it must carry the same
cache policy/validator. No stale-while-revalidate or stale-if-error.
Limit TTL to remaining validity; never cache beyond expiry or the next PT day.
Do not include internal generation, account policy revision or host data in ETags.
An ETag may change only with the public representation, not private events.
Use fixed-route CORS for the single roadmap origin `https://roadmap.slipgates.com`,
GET/HEAD, expose ETag/Age, no credential support, no `Set-Cookie`, no reflected
arbitrary Origin/Host.
CORS is browser compatibility, not authorization or protection from non-browsers.

Recommend each metric expire at five minutes (working) / fifteen minutes (cost)
after its source watermark, or sooner on known source loss or withdrawal
(including S2 consent when implemented). Once expired,
origin serves null/unavailable cells, never stale numbers with a fresh timestamp.
Endpoint OFF returns fixed `404`, `Cache-Control: no-store`; unavailable policy
or reducer/store failure returns fixed `503`, no-store, bounded `Retry-After`.
Enabled but unsupported cost can return `200` with working available and cost
unavailable. No internal error text in any response.

The page independently checks schema, UTC expiry, day and numeric bounds even
on `200`/`304`, accounting for HTTP Age and clock skew. On stale/error/off it
clears the affected current value and shows "Stats unavailable" (or "Not live").
Never show stale last-good numbers as live, a spinner forever, zero or a zero-cost
merge. Recommend no automatic
legacy fallback in this client; the separately labeled legacy-tile transition
remains an owner choice in section 7. A legacy feed is never product-native proof.
Pause in hidden tabs; jitter/back off to five minutes after
errors/429, stop on OFF until a later page visit. A local rendering expiry timer
must clear values even if polling stops while a tab remains open.

## 4. Privacy, opt-in and service ownership

The owner decided at 16:10 PT Dec 2: EXACT counts by role, no 0-4 suppression
and no rounding to multiples of five. Missing role evidence is unavailable,
not an `Other` counter or a guessed zero. Cost stays unavailable; its eventual
unit, precision and privacy policy remain open, with no public numerator or
denominator.

A 30-second cache and absence of historical filters do **not** make exact
counts anonymous or prevent differencing. Exact small counts can reveal an
individual's activity in a small fleet, especially with outside knowledge.
The owner accepted this residual risk on Dec 2 with the 16:10 PT exact-count
ruling, as relayed by Chief S25. Do not claim anonymity or a people threshold.
The future consent preview must disclose this risk and the persistence of
downloaded public copies; no noise or additional small-count withholding is
part of the decided working-count policy.

The owner also decided at 16:10 PT to ENABLE after review and deploy: the code
default stays OFF and configuration flips it at rollout. This design does not
flip configuration or claim a deployment. Person consent (S2) and completeness
(S3) remain open owner items, not implemented by the first S4/S8 working-only
build. The following person-control design remains a recommendation for S2,
not a claim that the first slice implements it or a change to the decided
post-review/deploy configuration rollout.

Candidate person setting: "Publish public fleet aggregates", default OFF,
separate from registry sharing and optional diagnostics consent. The app shows
the exact redacted preview, scope, units, timing and irrevocability of downloaded
public copies. Neither accepting diagnostics nor launching an agent opts in.

Enforce in the relay: an authenticated **person-authorized** consent update binds
the account/cohort, schema/privacy-policy version and monotonic revision in a
protected product store. Device kind `app`/`pwa` or a valid account bearer alone
is not sufficient person authorization; use the accepted person/admission policy.
Hosts, agents, packs, registry fields, display roles and query flags cannot enable
it. This admission/control path is not on the unauthenticated route.
Recommend an operator publication gate in addition to required person consent;
missing, unreadable, expired or unknown-version consent policy denies publication
under that proposed S2 design. New settings, authority, retention and notice
details need section 7 approval, not this PR.

For S2, apply the consent fence before reducing contributions and before each
response or `304`. Withdrawal atomically closes publication, invalidates the snapshot and
purges the controlled edge cache; no re-enable or history/backfill from the OFF
period. Already cached copies may remain for at most the advertised 30 s in
compliant caches, and previously downloaded copies cannot be recalled.
Do not promise instantaneous internet-wide revocation. No consent-state API or
per-account error variant is public.

Run the reducer and serving read in the relay product service, not on a VM.
The proposed consent store plus any future usage/merge ledger live in protected
product-owned storage; the public cache contains only the redacted snapshot and its expiry.
Exact working data remains transient, bounded to current admission/freshness;
do not persist the registry to create a telemetry history. No new raw telemetry
retention is approved here. Usage retention/deletion follows its separately
accepted ledger contract, not public caching.

Replica loss, restart or deploy discards working state: replacement serves
unavailable until verified publishers bootstrap, not zero. The proposed durable
consent/ledger state survives in the service store.
Do not sum replica-local gauges, cache split registries as the whole fleet, or
double count reconnects. Multi-replica publication requires one coherent fenced
reducer input and one redacted snapshot version in shared storage. Until that is
proved, fail closed on ambiguous topology/coverage; [scale-out design][scale-out]
is not evidence that a shared registry already exists. OFF runs no new reducer
timer or collection. No fixed machine, scheduled task, Pages rebuild or fleet
script is needed for ongoing publication.

## 5. Threat model and bounded abuse

| Threat / unauthenticated capability | Required mitigation in the candidate |
|---|---|
| Enumerate accounts, repos or sessions | One fixed route/representation, no selectors, fixed null/error shapes, no IDs/hashes; reject arbitrary query keys and public writes; existing own-account registry auth unchanged |
| Infer who started work, waits or ended | Working counts only, no names/content, totals, history/filter API or individual event times. Exact small counts and differencing can reveal individual activity in a small fleet; owner accepted this residual Dec 2 at 16:10 PT. The 30-second cache is not anonymity |
| Repeated observations, cost differencing or a dominating agent | Exact working changes remain observable; do not claim suppression, rounding or delayed buckets protect them. Cost is unavailable until R7 and its separately accepted unit/privacy/coverage policy; no raw units/denominator |
| Spoof input / inflate activity or cost | Roster-bound admission/signatures, authoritative binding, replay/dedupe/epoch checks, per-source contribution bounds; a compromised enrolled host can still lie about itself. Label as reported, not audited productivity |
| Abuse / resource or financial amplification | Precompute off request path; fixed output <=2 KiB, no query-triggered provider calls, registry scan, subscription, storage fan-out or signing. Bounded reducer work/queues; reject overload rather than accumulate jobs |
| Bypass rate limits through proxies or many IPs | Dedicated edge budget proposed at 600 reads/s globally with burst 1200, and 30/min per client IP with burst 10; origin hard ceiling 100/s, no queue, bounded limiter cardinality/expiry. Count HEAD/304/errors too; 429 no-store with Retry-After. Distributed floods need edge shedding, not larger origin work |
| Spoof X-Forwarded-For | Trust only configured ingress peers and normalized client address at the edge/origin. [Current forwarded-header configuration][app] clears known-proxy/network lists; do not assume it gives the new public path trustworthy per-IP limits |
| Poison a shared cache | Canonical configured authority/route, no user-dependent response, reject selectors, no arbitrary Vary, error caching disabled; only server-redacted bytes/ETag. Strip client forwarding/cache-control influence; do not let Authorization/cookies choose a cohort |
| Cache survives withdrawal or source loss | Short bounded TTL, publication-gate check before conditional replies (plus consent check in S2), controlled purge and browser expiry; fail closed at origin. Public copies remain public, as the notice states |
| Leak through logs or observability | Fixed status/reason labels only, no raw request/query/header/IP/record/error text; existing privacy tests extended; public response cannot grant a session action |

Rate limits and remaining budgets are deployment proposals requiring approval and bounded
synthetic verification, not claims about existing edge resources or capacity.
No new load test, live-host run or infrastructure resource is authorized here.

## 6. Ordered implementation slices

Each estimate includes tests/docs and stays **<=400 WHOLE** additions+deletions;
split further if measurement exceeds the bound. Sensitive marks are planning
warnings, not a substitute for the actual merge-rule classification. No slice
enables live publication merely by merging.

Under the Dec 2 16:01/16:10 PT owner rulings, the first build slice,
`stats-5139-s1`, implements S4 and S8 working-only (relay reducer plus route,
code default OFF) ahead of S2 and S3. It uses exact role counts, a 30-second
cache, unavailable on truncated/no-fresh-record inputs, five-minute working
expiry and cost unavailable. Enable by configuration after review and deploy,
not by changing the default. This is the build sequence, not a shipment claim:
person consent (S2) and completeness (S3) remain open owner items. The table
retains the later full-product scope; its S2/S3 dependencies do not block
building the first default-OFF working-only reducer/route.

| Order | Bounded deliverable / acceptance | WHOLE estimate | Sensitive / prerequisite |
|---|---|---|---|
| S1 | Amend this design with the owner choices, exact consent/cohort/retention and public DTO contract; deterministic synthetic privacy/expiry cases, no protocol implementation | 150-300 | Design/privacy; section 7 rulings |
| S2 | Native person consent, durable revision and revocation tests, app preview OFF; separate relay admission slice if needed | 250-390 each | Yes, auth/settings/relay; S1 and accepted person authority |
| S3 | Reuse/extend [session-set completeness][session-set] and registry admission: full activation, visibility/held/truncation proof, roster verification/replay; one contract, publisher or verifier per PR | 250-390 each | Yes, protocol/relay/trust; S1; do not duplicate that work |
| S4 | Pure working reducer with fixed role map, dedupe, exact-count/expiry tests and bounded relay integration; first working-only build described above | 180-360 each | Yes for relay/trust; first build ahead of S2-S3; later complete coverage still needs S3 |
| S5 | Extend [usage attribution][usage-design] with a supported native consumption source and durable dedupe/bindings/coverage, one source or store adapter per PR | 250-390 each | Yes for ingestion/auth/store; S1; without provider evidence stop, cost stays unavailable |
| S6 | Native provider merge ingestion plus separate durable dedupe/reconciliation and complete watermark slice; no periodic person token step | 220-390 each | Yes for provider credentials/state; S1 and accepted portable-fleet provider contract |
| S7 | Pure same-window/unit cost reducer, accepted privacy/zero/missing/reset cases, then service integration separately | 180-360 each | Yes for service/data boundary; S2, S5-S6 and R7; never allowance allocation |
| S8 | Relay GET/HEAD, strict serialization, OFF/503/304/expiry, bounded dedicated limits/CORS; first working-only route above, edge/cache/proxy configuration and its tests separately | 220-390 each | Yes, public relay/infra; first build with S4 ahead of S2; cost stays unavailable pending R7/S7 |
| S9 | Roadmap client polling, hidden-tab/backoff/expiry and available/unavailable text tests; no automatic legacy fallback unless the section 7 legacy-transition ruling says otherwise | 150-300 | Client; S8, separate roadmap-repo PR |
| S10 | Product-only acceptance and withdrawal/rollover/node-loss checks in an authorized disposable environment; exact-build evidence, without reopening the decided post-review/deploy configuration rollout | 120-250 | Yes for operational acceptance; S8-S9, S2 for person-consent checks and S7 before any cost-live claim |

## 7. Owner decisions and remaining choices

The five DECIDED rows record the Dec 2 owner rulings, relayed by Chief S25,
not new recommendations. Every other row remains open as written. The assigned
issue fixes the public aggregate-only boundary, read-only unauthenticated caching
and default-OFF opt-in; those are requirements, not questions to reopen.

| Choice | Options / decision | Recommendation / scope |
|---|---|---|
| Publication cohort | **DECIDED Dec 2, 2026, 16:01 PT:** roadmap data must not depend on a worker on one machine; the relay public aggregate stats endpoint is the source | CORS-readable by the roadmap page, counts only, no names or content. Person-consent scope/mechanism remains open below; no automatic inclusion of beta users |
| Role semantics and caption | **DECIDED Dec 2, 2026, 16:01 and 16:10 PT:** the relay supplies "people at work" by role, with EXACT counts by role | These measure reported working agents, not unique people or role authority. "Agents working" remains the caption recommendation, not a separately decided label; completeness (S3) remains open |
| Privacy strength and parameters | **DECIDED Dec 2, 2026, 16:10 PT:** EXACT counts by role: no 0-4 suppression and no rounding to multiples of five | Counts only, no names or content. Exact small counts can reveal individual activity in a small fleet; owner accepted this residual Dec 2. Cost policy remains open below |
| Freshness versus inference | **DECIDED Dec 2, 2026, 16:10 PT:** a 30-second cache is fine | No 60-second working bucket delay; retain five-minute expiry and unavailable on truncated/no-fresh-record inputs, not invented zero or stale live values |
| Cost unit and scope | Supported provider-native measured unit(s); define legacy fleet `units`; or defer cost | Defer until supported session evidence; keep units separate, never add allowance percentages or convert currencies/providers by guess |
| Merge denominator and "today" | Approved product repo set vs a broader scope; PT calendar vs UTC; other efficiency definition | One declared matching cohort/repo set, all deduplicated eligible merges today, PT calendar; no per-PR attribution claim |
| Consent authority, scope and notice | Person account/fleet setting with or without an additional operator gate; person-authorized scoped pilot; no publication | Person-authorized, versioned default-OFF consent plus operator gate, explicit preview/residual/cache withdrawal notice; approve exact person admission before S2 |
| Private retention and corrections | Reuse accepted usage/merge ledger retention/deletion; shorter dedicated retention; no ledger yet | Reuse separately accepted product ledgers; no new raw telemetry retention or historical public API. Cost unavailable until corrections/coverage rules exist |
| API, rate and cache budget | Proposed route/schema, 2 KiB, limits and 30 s cache; alternative fixed approved values | Proposed bounded contract, trusted-ingress validation and purge proof before S8, no new resources or automatic production enablement |
| Staged availability | **DECIDED Dec 2, 2026, 16:01 and 16:10 PT:** cost comes later from the relay through roster R7 (https://github.com/danswett/agent-bridge/issues/4975); ENABLE after review and deploy | Code default stays OFF; flip by configuration at rollout. First build is S4/S8 working-only ahead of S2/S3; person consent and completeness remain open owner items. Cost unavailable, no beta-exit PASS from this design |
| Legacy tile/producer transition | Retain legacy feeds until product sources are live; cut over per metric; or show unavailable only | Agree an explicit per-metric transition plan; any retained legacy feed needs its own source/freshness label and is never product-native beta-exit evidence. This PR disables no producer and authorizes no cutover |

[issue]: https://github.com/danswett/agent-bridge/issues/5139
[beta]: https://github.com/danswett/agent-bridge/issues/4859
[baseline]: https://github.com/danswett/agent-bridge/commit/97dbffed2bbcfbac7e8138e4586abddf476002f4
[app]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Relay/RelayApp.cs
[hub]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Relay/RelayHub.cs
[registry]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Relay/RosterFields.cs
[publisher]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Host/Fleet/FleetPublisher.cs
[publication]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Host/Fleet/FleetPublication.cs
[roles]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Protocol/Launch.cs#L353-L358
[wiring]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Host/Program.cs#L833-L834
[trust]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Host/Fleet/FleetTrust.cs
[usage]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Protocol/Usage.cs
[usage-design]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/docs/design/agent-usage-read.md
[session-set]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/docs/design/session-set.md
[pr4814]: https://github.com/danswett/agent-bridge/pull/4814
[pr4842]: https://github.com/danswett/agent-bridge/pull/4842
[producer]: https://github.com/danswett/slipgates-fleet/blob/7b3fe134f75c014578913cbadba071881127ca52/counts/producer.py
[hourly]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Relay/HourlyStats.cs
[metrics]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/src/AgentBridge.Relay/RelayMetrics.cs
[observability]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/docs/design.md#510-observability-required-decided-2026-10-27
[scale-out]: https://github.com/danswett/agent-bridge/blob/97dbffed2bbcfbac7e8138e4586abddf476002f4/docs/design/relay-scale-out.md
