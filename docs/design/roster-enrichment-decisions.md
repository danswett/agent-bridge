# Roster enrichment: four decisions for owner ruling

Status: proposal for one-pass ruling. Part of
[#6397](https://github.com/danswett/agent-bridge/issues/6397) (descriptor-driven
isolated enrichment producers) and
[#6398](https://github.com/danswett/agent-bridge/issues/6398) (enrichment fields
dropped between producer, relay, list and consumers). Decision 3 is what unblocks
[#6646](https://github.com/danswett/agent-bridge/issues/6646) (`sessionsByState`
all `unknown`). Checked against `main` at `a320792cc`, Dec 11, 2026 PT.

This note proposes only. It changes no code, wire format or other document;
[the contract](roster-contract.md), [the anchor](roster-anchor.md) and the
protocol pages change in the slices that follow each ruling. Every decision gives
a recommendation, the strongest alternative, the cost of both, and a ruling line.

## Where the fields drop today (#6398)

One chain explains #6646 end to end:

1. The relay admits a closed set of record and session members and refuses the
   whole record for any other member (`src/AgentBridge.Relay/RosterFields.cs:46-47`,
   `:87`). `observations`, `errorSupport` and `activationId` are not in that set.
2. So no host can publish them. `FleetPublisher` emits only the lane-parked error
   (`src/AgentBridge.Host/Fleet/FleetPublisher.cs:105-106`), and `activationId`
   exists nowhere in `src` except a comment (`src/AgentBridge.Host/SendCommands.cs:216`).
3. The native reader needs `stale:false` and an `observations` object before it
   reads any decision field (`src/AgentBridge.Host/Fleet/FleetList.Decisions.cs:16-17`).
   Without them, and without fresh `errorSupport:"durable-v1"` plus an observed
   `error`, every row is `unknown` (`:47`).
4. Machine `sessionsByState` counts those rows (`FleetList.Decisions.cs:108-121`),
   so every session lands in `unknown`. That is #6646, and it is correct
   fail-closed behavior, not a counting bug.

Two further drops sit on the consumer side:

- The PWA registry reader (dark: only its tests import it) has a closed session
  allow-list without `sessionId`, `displayRole`, `fieldObservedAt`, evidence or
  screen proof, and accepts only five states (`pwa/js/fleet-registry-reader.js:11`,
  `:42`). Any such member or `awaitingAnswer` silently skips the machine's whole record.
  Fixed for R-F09 (#6407): the reader now takes its members and states from
  `pwa/js/roster/field-catalog.js`, generated from `RosterFieldCatalog` and pinned by
  `RosterFieldCatalogTests.The_pwa_projection_matches_the_catalog`.
- Publisher isolation is partial. Invalid launch offers, model/context and session
  health are omitted alone (`FleetPublisher.cs:64-70`, `:72-79`); screen proof
  and machine health are not pre-checked (`:82`, `:115-118`), so one bad
  value there costs the whole record at the relay (`RosterFields.cs:87`).

## Decision 1: descriptor and versioning for enrichment fields

**Today.** Each producer is a constructor delegate and a negotiated boolean
(`FleetPublisher.cs:11-15`, `:32-35`: 15 `relaySupports*` switches). The relay keeps
fixed member sets and validates the whole record (`RosterFields.cs:46-47`, `:64`
requires `v:1`, `:92-131` per-member checks). R1's role metadata is a strict
one-group tuple envelope (`src/AgentBridge.Roster/RosterRoleMetadata.cs:17-24`).
The anchor wants independent producer groups, each with revision, `observedAt` and
source/trust (`docs/design/roster-anchor.md:60-83`, especially `:78-81`). The
contract wants per-field observations and fail-closed unknowns
(`docs/design/roster-contract.md:31-47`) for the consumer table (`:49-64`;
dashboards at `:63`). R2 says group support must stay separate from byte-cap
advertisement (`docs/design/roster-r2-transport.md:17-36`, `:32`).

**Recommendation: a versioned field-descriptor catalog plus per-group
capabilities, on the existing signed `v:1` record.**

- One static catalog in `AgentBridge.Protocol`. Each entry names a field, its
  type validator, its producer group, its freshness profile (contract `E/S/L/V/U/T`)
  and its default observation source (`H` gives `host-observed`). It is a type
  contract, not an access list: privacy and sharing consent stay where the anchor
  puts them. The catalog has one integer version, bumped only when an entry changes.
- Each producer group carries its own relay capability string, in the existing
  style (`rosterModelContextV1`, `rosterSessionHealthV1`,
  `RegistrySessionStates.RelayCapability`). A group change is a new string
  (`...V2`); groups version independently. Today's strings keep their meaning.
- The relay derives `SessionMembers` and per-member checks from the catalog, so a
  new field is one catalog entry, not a hand edit in three places.
- The publisher validates each group with the same catalog validator the relay
  uses, before signing, and omits only that group (logged once), as it already
  does for model/context. This is the isolation #6397 asks for: the relay stays
  strict because it cannot strip a member from a signed record.
- Observations reuse `fieldObservedAt` (`src/AgentBridge.Protocol/RosterFieldObservedAt.cs:7-30`,
  capability `rosterFieldObservedAt`), widened from its four fixed names (`:26`)
  to catalog names. The reader synthesizes the contract's `observations` object:
  `quality:known` when the value and stamp are present, `observedAt` from the
  stamp, `expiresAt` from the catalog profile, `revision` from the record `seq`,
  `source` from the catalog. No new wire envelope; absent stays unknown.
- Freshness is re-observation, not change. Today unchanged values keep their old
  stamp (`src/AgentBridge.Host/Fleet/FleetPublisher.Observations.cs:24-28`), and the
  decision reader refuses observations older than 60 s (`FleetList.Decisions.cs:84`).
  So the publisher stamps each field it re-read this cycle with the publish time,
  every publish, while `since` stays the time the value last changed. A field the
  host could not re-read keeps its old stamp and expires to unknown, as it should.

**Alternative: generalize R1's `metadata` tuple envelope to every group.** Each
group travels as `[0, value]` with an explicit observation tuple
`[revision, at, source, trust, quality]`, as `RosterRoleMetadata` does now.

| | Recommendation | Alternative |
|---|---|---|
| Slices / lines | 2 slices, about 350 + 300 (catalog with relay derivation; publisher per-group validation and reader synthesis) | 4 slices, about 1,400 (envelope parser in Protocol, relay, host reader, PWA; per-group budgets) |
| Compatibility | None on the wire for existing groups; widened `fieldObservedAt` is behind a new capability | New nested member every reader must parse; old readers lose the moved fields |
| Consumers that change | `FleetPublisher`, `RosterFields`, `RosterFieldObservedAt`, `FleetList` row read | Those plus `RelayFleetRoster`, PWA reader, snapshot export, every group test |
| Gains | Smallest path; one validator for publisher and relay | Explicit per-group source/trust on the wire, not catalog-derived |

Catalog-derived source is enough while every catalog source is host-observed;
the first relay- or person-verified group can add an explicit source then.

Ruling: **accepted as recommended** (owner, Dec 11 2026, relayed by Chief S52): catalog plus per-group capabilities.

## Decision 2: wire version and relay capability for column-selective reads

**Today.** The relay sends each reader whole records, one frame per part, or a
single terminal `update-needed` refusal (`src/AgentBridge.Relay/RelayHub.cs:584-594`,
`:596-611`); change frames go only to sockets that can take them (`:615-625`);
the stream is withheld from a reader whose frame budget any record could exceed
(`:630-634`). Records are host-signed; a relay cannot drop members from one
without breaking the signature the PWA verifies (`fleet-registry-reader.js:88-90`).
Open PR #6857 (`builder/lane-roster-6394-pages`) adds the reader `hello` flag
`registry: { pages: true }` for page sets behind `registryPagesV1`
(`src/AgentBridge.Protocol/RegistryStreamProtocol.cs:13`).

**Recommendation: capability `registryGroupsV1` plus a reader `hello` field
`registry: { fieldGroups: [...] }`, with enrichment in separately signed field-group records.**

- The host publishes a small base record (identity, `state`, `since`, the
  decision fence) and one signed group record per enriched producer group. A
  group record carries the base's `epoch`/`seq` so a reader binds it to one
  revision, and both stay `v:1`.
- The relay advertises `registryGroupsV1`, stores group records per machine and
  group, and sends a reader the base plus only the groups its `hello` names. This
  mirrors `registryPagesV1` and the `registry.pages` flag exactly.
- During rollout the host also keeps publishing today's full `v:1` record as a
  legacy projection, and the relay sends that to any reader that names no field groups
  (older hosts, which read model and role from the session record at
  `FleetList.cs:252-261`, and whose role discovery skips rows without
  `displayRole`, `FleetDiscoveryIndex.cs:16`). Only group-aware readers get base
  plus field groups. The legacy projection is retired once every reader names field groups;
  until then the PWA keeps its current view, and a later slice can move it to base
  only to stay inside its budgets.

PWA impact: its reader accepts at most 16 KiB records and 24 KiB frames
(`fleet-registry-reader.js:74`, `:81`; legacy bound at
`RegistryStreamProtocol.cs:15`). While it names no field groups it gets the legacy full
record, so its budgets are no better than today; the gain (a base record well under
16 KiB, so `RegistryFitsReader` never drops it from the stream) comes only when a
later slice makes the PWA group-aware. Older hosts: an older publisher sends no group records
(readers see unknown, as today); an older reader host sends no `fieldGroups` and keeps
today's view; an older relay lacks the capability and the publisher keeps
today's single record.

**Alternative: a `v:2` record format** with per-group sub-objects, negotiated
by version. The relay must admit both versions, and the host must dual-publish
`v:1` for readers that cannot take `v:2` (`RosterFields.cs:64` refuses anything but
`v:1`).

| | Recommendation | Alternative |
|---|---|---|
| Slices / lines | 4 slices, about 350 + 250 + 350 + 300 (relay group admission/store, relay fan-out by hello, publisher split, reader cache merge) | 5 slices, about 1,800 (v2 schema, relay dual admission, dual publish and signing, host reader, PWA reader) |
| Compatibility | Additive while the legacy full record is kept; costs double publish bytes per machine until readers upgrade | Twice the signing and bytes during rollout; every reader rewrites its schema |
| Consumers that change | `RelayHub`, `RosterFields`, `FleetPublisher`, `RelayRegistryCache`, `FleetList` | Those plus PWA reader, `RosterSnapshotJob`, signature vectors |

Ruling: **accepted as recommended** (owner, Dec 11 2026, relayed by Chief S52): `registryGroupsV1` plus signed field-group
records, **reconciled with the existing cut-3 shard carrier** as below.

**Reconciliation with the cut-3 shard carrier.** Main already admits a dark envelope
(`docs/protocol/roster-views.md` "Cut-3 envelope-first carrier";
`src/AgentBridge.Roster/RosterShardEnvelope.cs`, dispatched from `RosterFields`): a whole
signed record carrying `view,groups,manifest,shards` instead of `sessions`, under a `view`
fence (`scope`, `generation`, lossless `revision`, `complete`, `page`), at most 16 KiB per
carrier, in the existing account/machine staging with its 3 MiB arriving-set cap, and
refused to readers with `update-needed` until shard-aware readers land (cut 4).
Field-group records are built on that carrier, not beside it: each producer field
group is a carrier shard under the same view fence, staging and byte caps, so there is
one roster store and one revision rule, not a second engine. `registryGroupsV1`
advertises reader-selectable field groups over the carrier. The reader `hello` field
is `fieldGroups`, because the carrier's own `groups` member is the snapshot's group
count. Legacy records and carrier pages are never mixed in one set, as the page rules
already require. This ruling therefore also shapes contract cuts 3-6 and 10
(shard admission, streamed page deltas, the host lossless shard publisher and bounded
list pages), not only rows 1 and 14a.

**Deferred (Eng, Dec 12 2026): slices 9-10.** Cuts 4-6 shipped the carrier
(#6982, #6984, #6988), but the cut-5 publisher keys one group per session row
(`session-<hash>`, `launch`, `health`) and packs several groups on a page. Nothing
user-facing waits on selective fan-out, so re-keying a merged carrier for no
consumer is not worth it now. Reopen when a real consumer needs `fieldGroups`.
The intended design then: a base group (identity, `state`, `since`, the decision
fence) plus one group per producer field group (for example `modelContext`,
`sessionHealth`), each on its own **group-homogeneous** signed pages under one view
fence. The relay cannot split a signed page, so only whole pages can be
withheld from a reader that does not name their group. Keeping per-row groups and
dropping selective fan-out was rejected: it drops Decision 2.

## Decision 3: durable-error persistence and the activation fence

**Today.** The contract keys a durable `{kind,category,code,since}` and its
revision by `activationId`, held by the owning host across restart and replay
(`roster-contract.md:208-239`, keyed at `:235`); ended executions keep a tombstone
for 15 minutes (`:93`). The reader is ready
(`FleetList.Decisions.cs:15-50`): it wants `stale:false`, observations,
`errorSupport:"durable-v1"` and an observed `error` or explicit `null`. The host
publishes only the lane-parked error (`FleetPublisher.cs:105-106`) and maps
`Errored` to `waiting` for relays without lane errors (`:56`); the relay validates
`error` only as that lane shape (`src/AgentBridge.Protocol/SessionEvidence.cs:27`).
No `activationId` is minted anywhere.

**Recommendation: host-local, persisted, keyed by `activationId`, published with
`errorSupport:"durable-v1"`.**

- The host mints an opaque `activationId` when it first observes a process for a
  session (a resume as a new process gets a new one) and persists
  `(sessionId, activationId, startedAt)`. A host restart that finds the same live
  process keeps the activation; uncertainty mints a new one, which inherits nothing.
- The durable error record lives beside it, written atomically before the next
  publish: `{activationId, kind, category, code, since, revision}`. Explicit
  recovery writes a cleared record at a higher revision; omission never clears.
- Under a new capability (`rosterDurableErrorV1`) the publisher sends
  `activationId`, `errorSupport:"durable-v1"`, `error` (object or explicit `null`)
  and `fieldObservedAt` stamps for `state`, `error` and `errorSupport`. The reader
  synthesizes `observations` (Decision 1) and `stale` from record freshness.
- Result: `FleetDecisionFields.State` returns real states and `sessionsByState`
  stops being all `unknown` (#6646), with no change to its fail-closed rules.

**Alternative: relay-side durable log.** Record error events in the #6406
fenced session log (`src/AgentBridge.Relay/FencedSessionLog.cs`,
`SessionLogProjection.cs`, both dark from #6772 and #6821) and let the relay project
`errorSupport`. Its target design is chosen
(`docs/design/fleet-session-registry.md:3-7`,
`docs/design/durable-partitioned-session-log.md:6`), but activation is several
dark slices away (`durable-partitioned-session-log.md:422-423`), and the contract
says the relay never invents host observations (`roster-contract.md:74`). The host
would still need an activation identity to key events.

| | Recommendation | Alternative |
|---|---|---|
| Slices / lines | 4 slices, about 300 + 350 + 250 + 300 (activation mint/persist; error store; relay admission; reader synthesis) | Recommendation's activation slice plus log ingress, projection to roster and log activation: 6+ slices, about 2,000 |
| Compatibility | Additive behind a capability; old producers stay `unknown` as the contract requires | Couples #6646 to the log's activation; relay becomes a producer of a host fact |
| Consumers that change | `FleetPublisher`, a new host store, `SessionEvidence`/`RosterFields` error shape, `FleetList` | Those plus relay ingress, `SessionLogProjection`, relay-to-roster projection |
| Fixes #6646 | When slice 4 lands | When the log activates |

The log can later replicate the host's record; choosing the host now does not
block it.

Ruling: **accepted as recommended** (owner, Dec 11 2026, relayed by Chief S52): host-local durable errors keyed by `activationId`.

## Decision 4: state vocabulary

**Today.** The contract allows exactly six states (`roster-contract.md:211`), and
the decision reader knows only those (`FleetList.Decisions.cs:53`, counts at `:114`).
Two more strings exist:

- `awaitingAnswer` is published when the relay offers `rosterAwaitingAnswer`
  (`src/AgentBridge.Protocol/RegistrySessionStates.cs:5-9`; `FleetPublisher.cs:55`),
  admitted by the relay (`RosterFields.cs:112`) and documented on the wire
  (`docs/protocol/roster.md:267-280`). An older relay gets `waiting`, never
  `working` or `idle` (`roster.md:273`).
- `recentlyActive` (#6773, slice 1 of #6764) is minted by the host, never published:
  `RecentFleetActivity.cs:11`, used by `LiteFleetRoster.cs:52-57` and `:72-78` to
  fill a lookup miss from authenticated message activity
  (`docs/design/fleet-session-registry.md:583-603`). That is a second source for a
  fact the boundary says comes only from the roster
  (`docs/design/roster-consumer-boundary.md:20-23`; the #5040 owner bar).

**Recommendation: keep six states; map, do not extend.**

- `awaitingAnswer` becomes `state:"waiting"` plus a wait axis,
  `wait:{kind:"form", since}`. `wait` is already a contract input (Reaper, Chief,
  dashboards rows at `roster-contract.md:51`, `:61`, `:63`), and the
  publisher's own fallback already says a pending form is `waiting`. The relay
  keeps accepting `awaitingAnswer` from older hosts as a legacy alias; readers
  normalize it. The board export keeps printing `awaitingAnswer`.
- `recentlyActive` is not a state. The lookup row says `state:"unknown"` with a
  separate hint `activity:{source:"authenticated-message", at}`. It may route a
  send (which re-fences) but never counts, never enters `sessionsByState`, and
  never qualifies a decision.

**Alternative: extend the enum** to eight (`awaitingAnswer`, `recentlyActive`).

| | Recommendation | Alternative |
|---|---|---|
| Slices / lines | 2 slices, about 300 + 200 (`wait` axis with alias; activity hint) | 1 slice, about 250 |
| Compatibility | No new state for fail-closed readers; alias kept for older hosts | Each new state needs readers upgraded first (`roster.md:279-280`); the next wait reason grows the enum again |
| Boundary | `recentlyActive` labelled as a hint, outside decisions | Writes a non-roster source into the closed decision vocabulary, against `roster-consumer-boundary.md:20` |

Consumers and documents that change under the recommendation (grep on
`awaitingAnswer`, `recentlyActive` and the state literals):

| Place | Change |
|---|---|
| `docs/design/roster-contract.md:211` | Keep six; add the alias and "activity is a hint, not a state". |
| `docs/design/roster-consumer-boundary.md:20` | Name lookup activity as a routing hint outside decision facts. |
| `docs/design/fleet-session-registry.md:594` | Row says `unknown` plus `activity`. |
| `docs/protocol/roster.md:267-280` | `waiting` + `wait`; `awaitingAnswer` as legacy alias. |
| `docs/protocol/agent-operations.md:127-128` | Discovery `state:"awaitingAnswer"` filter becomes an alias for waiting with a form wait. |
| `src/AgentBridge.Host/Fleet/FleetPublisher.cs:55` | Publish `waiting` + `wait` when the relay offers the wait capability. |
| `src/AgentBridge.Relay/RosterFields.cs:112`, `RegistrySessionStates.cs:5-9` | Keep the alias; admit `wait` under its capability. |
| `src/AgentBridge.Host/Fleet/FleetList.cs:253` | Normalize a legacy `awaitingAnswer` row. |
| `FleetList.Decisions.cs:53`, `:114` | No change (stays six). |
| `RosterSnapshotJob.cs:120-121` | Derive the exported `awaitingAnswer` from `waiting` + form wait. |
| `RecentFleetActivity.cs:11`, `:37`; `LiteFleetRoster.cs:72-78` | Emit `unknown` + `activity`. |
| `FleetSessionMatch.cs:7` | Accept the activity hint instead of the `recentlyActive` state. |
| `SessionsFindCommands.cs:157`, used by `SendCommands.cs:221` | Pass the hint into candidate validation so activity-only `unknown` rows stay routable; plain `unknown` stays inactive. Send-routing regression test. |
| `FleetDiscoveryIndex.cs:28-29`, `FleetList.Discovery.cs:25`, `FleetListCommands.Discovery.cs:27` | Map the alias filter. |
| `FleetLookupOutcome.cs` | No change: it holds outcome codes, no state strings. |
| Windows app `StatusRules.cs:86-148`, `SessionCardViewModel.cs` | No change: they read the local `SessionStatus`, not roster `state` (no roster reads in `src/AgentBridge.App*`). |
| PWA `status.js`, `ui/session-card.js` | No change: local session status. |
| PWA `fleet-registry-reader.js:11`, `:42` (dark) | Admit `wait` (or receive the base group only, Decision 2). |
| Tests | `RosterFieldsTests.cs:78-96` and `RegistryContractTests.cs:120` keep the alias; `FleetPublisherTests.AwaitingAnswer.cs`, `FleetFindTests.Cli.cs:19`, `:90`, `FleetFindTests.RoleDiscovery.cs:16-126`, `SessionsFindCommandTests.cs:14-25`, `RosterSnapshotJobTests.cs:32-38`, `RecentFleetActivityTests.cs:171`, `:243` update. |

Under the alternative the same rows change, plus `FleetList.Decisions.cs:53`,
`:114` (an eight-key `sessionsByState` that every placement and dashboard reader
must accept) and the PWA reader's state list.

Ruling: **accepted as recommended** (owner, Dec 11 2026, relayed by Chief S52): keep six states and map. (Options were: keep six and map / extend to eight / keep six and remove
`recentlyActive` lookups entirely.)

## Slices that need no ruling

Both fit the existing contract and wire and can start now:

| Slice | Lines | Red-first, fake-only test |
|---|---|---|
| A. Pre-sign isolation for groups the publisher does not yet check (screen proof, machine health), using the relay's own readers | about 250 | `FleetPublisherTests.An_invalid_screen_proof_omits_only_that_group`: a fake source with a bad proof; today `RosterFields.Check` refuses the record, after it admits it without the proof. |
| B. #6398 survival pin: every currently admitted session member goes publisher, `RosterFields.Check`, `RelayRegistryCache`, `FleetList` JSON | about 300 | `FleetListTests.Every_admitted_member_survives_to_the_list`: fake publish and relay; any red member is a #6398 drop, fixed in the same slice if small, else filed. |

## Slice order after the rulings (recommended options)

Each slice is planned at most 360 lines (`roster-contract.md` slice rule) and admitted at 400 WHOLE (460 is only the ceiling for review fixes), and starts with a failing fake-only test.

| # | Slice | Red-first test |
|---|---|---|
| 1 | Field catalog; relay members derived from it (D1) | `RosterFieldCatalogTests.Relay_session_members_equal_the_catalog` |
| 2 | Per-group catalog validation in the publisher; widened `fieldObservedAt` (D1) | `FleetPublisherTests.A_catalog_invalid_group_is_omitted_alone` |
| 3 | Activation mint and persistence (D3) | `FleetActivationTests.A_restarted_host_keeps_a_surviving_process_activation` |
| 4 | Durable error store keyed by activation (D3) | `DurableSessionErrorTests.Error_survives_restart_and_not_a_new_activation` |
| 5 | Relay admission `rosterDurableErrorV1`; publisher sends `errorSupport`/`error`/`activationId` (D3) | `RosterFieldsTests.Durable_error_members_need_the_capability` |
| 6 | Reader synthesizes `observations`/`stale`; fixes #6646 (D1, D3) | `FleetListTests.SessionsByState_counts_a_durable_v1_row_as_its_state` |
| 7 | `wait` axis with `awaitingAnswer` alias (D4) | `FleetPublisherTests.A_pending_form_is_a_form_wait_on_another_machines_roster_never_busy` |
| 8 | Activity hint replaces `recentlyActive` (D4) | `RecentFleetActivityTests.An_activity_row_is_unknown_with_a_hint` |
| 9 | Field-group shards on the cut-3 carrier and `registry.fieldGroups` fan-out (D2). **Deferred** (see Decision 2) | `RegistryGroupTests.A_reader_without_groups_still_gets_the_legacy_full_record` |
| 10 | Publisher splits groups; reader cache merges by `epoch`/`seq` (D2). **Deferred** (see Decision 2) | `RelayRegistryCacheTests.A_group_from_another_revision_is_not_merged` |

Slices 1-6 do not wait on Decision 2; slices 7-8 do not wait on Decisions 1-3.

**Out of scope here, so these slices do not close #6397 or #6398.** Of #6398's list,
`model` is already read on main (`FleetList.cs:255`); the board export's null
model/compactions is fixed by #6859; `contextUse` and `sessionId` list survival is #6876;
turn and activity producers are contract cut 14 and the completion adapter is cut 19; the null model in the fleet
PowerShell module lives in the slipgates-fleet repository. Of #6397's list, incremental
indexes are on main (#6451, #6467); the fan-out, unused-column byte/parse and blocked
callback measurements belong to #6878 (roster F8) and contract cut 51.
