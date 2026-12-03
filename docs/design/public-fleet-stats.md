# Public aggregate fleet stats from the relay

Part of https://github.com/danswett/agent-bridge/issues/5139.
Design only, Dec 2, 2026 PT; no endpoint, collection, setting or rollout ships here.
The [issue][issue] requests live tiles on https://roadmap.slipgates.com, public
aggregates only, a read-only unauthenticated cacheable relay read, security review
and owner opt-in default OFF. It does not decide the choices in section 7.
All concrete contracts and numbers below are **recommendations awaiting those
decisions**, not new authority. Unknown inputs must stay unknown.

The [beta exit][beta] requires installed-product operation without recurring
PowerShell, Home Assistant, a fleet checkout or a machine task. This design must
not turn the present tile producer into a required service.

## 1. Public boundary

Only these measures are candidates for publication, for an explicitly approved
publication cohort (see section 7), never an arbitrary account requested by a caller:

| Measure | Meaning |
|---|---|
| Agents working: builders, reviewers, leads | Rounded count of distinct admitted session activations whose latest eligible report says `working`, by an approved closed role mapping (reported display roles recommended; see section 7) |
| Cost units per merge today: builders, reviewers, leads | Rounded measured consumption in each role during the chosen day so far, divided by the same complete count of eligible merges during that interval |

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
is included. Closed schema/version, day/unit, coarse bucket freshness and fixed
metric availability states are metadata, not an escape hatch for arbitrary text.
Other product accounts are excluded unless separately and explicitly consented.

## 2. Evidence and missing product sources

Product baseline: [main at 97dbffed2bbcfbac7e8138e4586abddf476002f4][baseline].
This is code evidence, not proof of what is deployed.

| Input | What exists now | Limit / smallest missing product source |
|---|---|---|
| Working state | [FleetPublisher][publisher] reads the host session source, publishes `state`, identity and optional role fields. [FleetPublication][publication] coalesces changes over 75 ms and heartbeats every 20 s | A reported state, not measured CPU work. No report during a discovery hold; sharing off publishes an empty set. Do not equate missing discovery with zero |
| Three public roles | [DisplayRoles][roles] accepts `builder`, `reviewer`, `lead`, `helper`; production [host wiring][wiring] passes the launcher's display-role lookup into publication | Use display roles for presentation only. `sessionRole` is just `lead` / `one-shot`, not builder vs reviewer. Missing/helper roles are not guessed from names or silently reassigned |
| Current fleet population | [RelayHub][hub] accepts host-only own-machine registry puts within the authenticated account and serves own-account registry reads/subscriptions | [RosterFields / SessionRegistry][registry] allow at most 64 sessions and 16 KiB per machine; freshness expires 60 s after receipt, records drop on disconnect and are process memory. [Session-set][session-set] explicitly rejects complete/durable catalogue claims |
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
Truncated records, missing full identity/role, unsupported signing, gaps, held
discovery and unresolved expected publishers prevent a complete working count;
return unavailable, not a lower count advertised as the fleet total.
Today's wire cannot distinguish all those conditions, so completeness/visibility
evidence is an explicit prerequisite, coordinated with [session-set][session-set],
not an inference from `truncated=false` or an empty array.

For cost, require compatible native unit, non-overlapping measured events,
role binding effective at the event, dedupe/reset handling and matched merge
scope/day/watermark. Unknown or mixed units, missing roots, role reassignment with
unsplittable use, provider failure or incomplete merges make the ratio unavailable.
Zero merges makes it unavailable, not zero or infinity. A known subtotal must not
be presented as a complete ratio. The existing [usage attribution design][usage-design]
owns that private evidence model; this proposal adds no competing collector.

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
    "bucketSeconds": 60,
    "asOf": null,
    "expiresAt": null,
    "state": "unavailable",
    "byRole": {"builders": null, "reviewers": null, "leads": null}
  },
  "costPerMergeToday": {
    "bucketSeconds": 300,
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
Each metric's `state` is `available`, `suppressed` or `unavailable`; available may
have suppressed role cells, but at least one numeric cell. Fully privacy-withheld
metrics use suppressed; unavailable covers missing/incomplete source data without
publishing internal reasons. Both have all-null cells. Private diagnostics retain
curated reasons, never identities in logs. No new public health side channel.

`asOf` / `expiresAt`, when present, are UTC fixed-bucket boundaries, not source
event times. They identify the oldest complete input watermark and its validity,
not the time someone fetched the endpoint. Unknown has null times.
Recommend PT calendar day, midnight-to-watermark, with DST-aware boundaries;
the wire uses the IANA zone above. No previous-day number carries into "today".
The unit stays null until an accepted measured-unit source exists; multiple
incompatible units require a separately agreed schema, never an invented sum.

Recommend rebuilding working snapshots at most once per 60-second bucket with
one bucket of release delay; cost at most once per five-minute bucket with a
five-minute release delay. Page polling every 30 s does not improve the source
resolution. Under healthy complete inputs, allow roughly 2-3 minutes for working
and 10-11 minutes for cost, including release delay and cache/client waits; not
15-second individual activity. These estimates exclude replica loss, restart and
deploy resets; source incompleteness can last indefinitely.
Do not refresh `asOf` when only the HTTP read succeeds.

Recommended headers for a valid public representation:
`Content-Type: application/json`, `X-Content-Type-Options: nosniff`,
`Cache-Control: public, max-age=30, s-maxage=30, must-revalidate`,
`ETag` from the exact already-redacted bytes, and normal `Date` / `Age`.
`304` is permitted only while consent and metric expiry remain valid; it must
carry the same cache policy/validator. No stale-while-revalidate or stale-if-error.
Limit TTL to remaining validity; never cache beyond expiry or the next PT day.
Do not include internal generation, account policy revision or host data in ETags.
An ETag may change only with the public representation, not private events.
Use fixed-route CORS for the approved roadmap origin, GET/HEAD, expose ETag/Age,
no credential support, no `Set-Cookie`, no reflected arbitrary Origin/Host.
CORS is browser compatibility, not authorization or protection from non-browsers.

Recommend each metric expire at five minutes (working) / fifteen minutes (cost)
after its source watermark, or sooner on lost completeness/consent. Once expired,
origin serves null/unavailable cells, never stale numbers with a fresh timestamp.
Endpoint OFF returns fixed `404`, `Cache-Control: no-store`; unavailable policy
or reducer/store failure returns fixed `503`, no-store, bounded `Retry-After`.
Enabled but unsupported cost can return `200` with working available and cost
unavailable. No internal error text in any response.

The page independently checks schema, UTC expiry, day and numeric bounds even
on `200`/`304`, accounting for HTTP Age and clock skew. On stale/error/off it
clears the affected current value and shows "Stats unavailable" (or "Not live");
privacy-withheld cells show "Not published". Never show stale last-good numbers
as live, a spinner forever, zero or a zero-cost merge. Recommend no automatic
legacy fallback in this client; the separately labeled legacy-tile transition
remains an owner choice in section 7. A legacy feed is never product-native proof.
Pause in hidden tabs; jitter/back off to five minutes after
errors/429, stop on OFF until a later page visit. A local rendering expiry timer
must clear values even if polling stops while a tab remains open.

## 4. Privacy, opt-in and service ownership

Recommend suppressing counts 0-4 identically (null), then rounding down to
multiples of five. No total or complementary category may reconstruct a hidden
cell. Missing roles are unavailable rather than an `Other` counter.
For each cost role, require at least five distinct contributing activations and
five eligible merges, with no one activation supplying more than 20 percent of
its measured units; otherwise suppress. Round ratios to one significant digit,
with precision recorded as part of the accepted unit policy, never expose exact
numerator/denominator. All thresholds are proposed, not privacy certification.

Fixed delayed release, identical bytes within a bucket and absence of historical
filters limit timing/differencing. They do **not** make this anonymous: one person
can own five agents; external knowledge or crossing a bucket threshold can still
reveal coarse fleet activity. Never claim a session threshold is a people
threshold or promise resistance to arbitrary auxiliary knowledge.
Recommend withholding an entire tiny-fleet publication when a role's activity
can be tied to a known individual despite rounding, rather than weakening the
threshold to populate a tile. The consent preview must explain this residual;
owner acceptance of the privacy/cohort policy is required before enablement.
If stronger guarantees are required, keep live data OFF pending an accepted
delayed/coarser or formally budgeted privacy mechanism; do not improvise noise.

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
missing, unreadable, expired or unknown-version consent policy denies publication. New settings,
authority, retention and notice details need section 7 approval, not this PR.

Apply the consent fence before reducing contributions and before each response
or `304`. Withdrawal atomically closes publication, invalidates the snapshot and
purges the controlled edge cache; no re-enable or history/backfill from the OFF
period. Already cached copies may remain for at most the advertised 30 s in
compliant caches, and previously downloaded copies cannot be recalled.
Do not promise instantaneous internet-wide revocation. No consent-state API or
per-account error variant is public.

Run the reducer and serving read in the relay product service, not on a VM.
Consent plus any future usage/merge ledger live in protected product-owned
storage; the public cache contains only the redacted snapshot and its expiry.
Exact working data remains transient, bounded to current admission/freshness;
do not persist the registry to create a telemetry history. No new raw telemetry
retention is approved here. Usage retention/deletion follows its separately
accepted ledger contract, not public caching.

Replica loss, restart or deploy discards working state: replacement serves
unavailable until verified publishers bootstrap, not zero. Consent/ledger survive
in the service store.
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
| Infer who started work, waits or ended | Only working aggregates, suppression including zero, no totals, bounded precision, delayed fixed buckets, no history/filter API or fine source times; independent outside knowledge remains a disclosed risk |
| Repeated observations, cost differencing or a dominating agent | One redacted value per bucket; suppress tiny/dominated cohorts and low merge counts; no raw units/denominator. Review threshold crossings and day rollover together, not just individual payloads |
| Spoof input / inflate activity or cost | Roster-bound admission/signatures, authoritative binding, replay/dedupe/epoch checks, per-source contribution bounds; a compromised enrolled host can still lie about itself. Label as reported, not audited productivity |
| Abuse / resource or financial amplification | Precompute off request path; fixed output <=2 KiB, no query-triggered provider calls, registry scan, subscription, storage fan-out or signing. Bounded reducer work/queues; reject overload rather than accumulate jobs |
| Bypass rate limits through proxies or many IPs | Dedicated edge budget proposed at 600 reads/s globally with burst 1200, and 30/min per client IP with burst 10; origin hard ceiling 100/s, no queue, bounded limiter cardinality/expiry. Count HEAD/304/errors too; 429 no-store with Retry-After. Distributed floods need edge shedding, not larger origin work |
| Spoof X-Forwarded-For | Trust only configured ingress peers and normalized client address at the edge/origin. [Current forwarded-header configuration][app] clears known-proxy/network lists; do not assume it gives the new public path trustworthy per-IP limits |
| Poison a shared cache | Canonical configured authority/route, no user-dependent response, reject selectors, no arbitrary Vary, error caching disabled; only server-redacted bytes/ETag. Strip client forwarding/cache-control influence; do not let Authorization/cookies choose a cohort |
| Cache survives withdrawal or source loss | Short bounded TTL, consent check before conditional replies, controlled purge and browser expiry; fail closed at origin. Public copies remain public, as the notice states |
| Leak through logs or observability | Fixed status/reason labels only, no raw request/query/header/IP/record/error text; existing privacy tests extended; public response cannot grant a session action |

Rates and thresholds are deployment proposals requiring approval and bounded
synthetic verification, not claims about existing edge resources or capacity.
No new load test, live-host run or infrastructure resource is authorized here.

## 6. Ordered implementation slices

Each estimate includes tests/docs and stays **<=400 WHOLE** additions+deletions;
split further if measurement exceeds the bound. Sensitive marks are planning
warnings, not a substitute for the actual merge-rule classification. No slice
enables live publication merely by merging.

| Order | Bounded deliverable / acceptance | WHOLE estimate | Sensitive / prerequisite |
|---|---|---|---|
| S1 | Amend this design with the owner choices, exact consent/cohort/retention and public DTO contract; deterministic synthetic privacy/expiry cases, no protocol implementation | 150-300 | Design/privacy; section 7 rulings |
| S2 | Native person consent, durable revision and revocation tests, app preview OFF; separate relay admission slice if needed | 250-390 each | Yes, auth/settings/relay; S1 and accepted person authority |
| S3 | Reuse/extend [session-set completeness][session-set] and registry admission: full activation, visibility/held/truncation proof, roster verification/replay; one contract, publisher or verifier per PR | 250-390 each | Yes, protocol/relay/trust; S1; do not duplicate that work |
| S4 | Pure working reducer with fixed role map, dedupe, coverage and privacy tests, then bounded relay integration in a separate PR | 180-360 each | Yes for relay/trust; S2-S3; synthetic tiny-fleet/differencing cases |
| S5 | Extend [usage attribution][usage-design] with a supported native consumption source and durable dedupe/bindings/coverage, one source or store adapter per PR | 250-390 each | Yes for ingestion/auth/store; S1; without provider evidence stop, cost stays unavailable |
| S6 | Native provider merge ingestion plus separate durable dedupe/reconciliation and complete watermark slice; no periodic person token step | 220-390 each | Yes for provider credentials/state; S1 and accepted portable-fleet provider contract |
| S7 | Pure same-window/unit cost reducer, privacy/dominance/zero/missing/reset cases, then service integration separately | 180-360 each | Yes for service/data boundary; S2, S5-S6; never allowance allocation |
| S8 | Relay GET/HEAD, strict serialization, OFF/503/304/expiry, bounded dedicated limits/CORS; edge/cache/proxy configuration and its tests separately | 220-390 each | Yes, public relay/infra; S2, S4; cost may remain unavailable until S7 |
| S9 | Roadmap client polling, hidden-tab/backoff/expiry and unavailable/suppressed text tests; no automatic legacy fallback unless the section 7 legacy-transition ruling says otherwise | 150-300 | Client; S8, separate roadmap-repo PR |
| S10 | Product-only acceptance and withdrawal/rollover/node-loss checks in an authorized disposable environment; exact-build evidence before a separate enablement decision | 120-250 | Yes for operational acceptance; S8-S9 and S7 before any cost-live claim |

## 7. Owner decisions needed

No option below is selected by this document. The assigned issue fixes the public
aggregate-only boundary, read-only unauthenticated caching and default-OFF opt-in;
those are requirements, not questions to reopen.

| Open choice | Options | Recommendation, not a decision |
|---|---|---|
| Publication cohort | One explicitly opted-in fleet/account; or combined consenting accounts | One deployment-selected opted-in fleet initially, no account-addressable URLs; withhold tiny/identifiable cohorts. No automatic inclusion of beta users |
| Role semantics and caption | Reported display roles; or wait for authoritative role bindings; retain "People" or say "Agents" | Reported display roles with verified publisher and complete coverage, caption "Agents working"; never infer people or authority from labels |
| Privacy strength and parameters | Proposed five-count/rounding/delay/dominance policy with residual risk; coarser delayed aggregates; formal privacy budget; or no public values | Withhold tiny/identifiable cohorts; approve a threat-reviewed coarse policy before any live value. Do not lower thresholds for a nicer tile |
| Freshness versus inference | 15-30 s raw updates; proposed 60 s working / 5 min cost delayed buckets; longer delay | Proposed delayed buckets, 30 s page polls, explicit expiry, not a per-agent live feed |
| Cost unit and scope | Supported provider-native measured unit(s); define legacy fleet `units`; or defer cost | Defer until supported session evidence; keep units separate, never add allowance percentages or convert currencies/providers by guess |
| Merge denominator and "today" | Approved product repo set vs a broader scope; PT calendar vs UTC; other efficiency definition | One declared matching cohort/repo set, all deduplicated eligible merges today, PT calendar; no per-PR attribution claim |
| Consent authority, scope and notice | Person account/fleet setting with or without an additional operator gate; person-authorized scoped pilot; no publication | Person-authorized, versioned default-OFF consent plus operator gate, explicit preview/residual/cache withdrawal notice; approve exact person admission before S2 |
| Private retention and corrections | Reuse accepted usage/merge ledger retention/deletion; shorter dedicated retention; no ledger yet | Reuse separately accepted product ledgers; no new raw telemetry retention or historical public API. Cost unavailable until corrections/coverage rules exist |
| API, rate and cache budget | Proposed route/schema, 2 KiB, limits and 30 s cache; alternative fixed approved values | Proposed bounded contract, trusted-ingress validation and purge proof before S8, no new resources or automatic production enablement |
| Staged availability | Working-only while cost unsupported; wait for both; leave all OFF | Working-only after consent/privacy/coverage acceptance, cost explicitly unavailable; separate enablement and measured product-only acceptance, never beta-exit PASS from this design |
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
