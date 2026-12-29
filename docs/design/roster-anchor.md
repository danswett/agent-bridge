# Roster as the common fleet anchor

Status: **proposal; docs only, no implementation or rollout authority**.
Owner direction, Dec 1, 2026, 13:31 PT, supplied in this assignment:
"augment the roster with whatever we need ... the roster should be the common
anchor for all of these things."
Parent: [product-only beta exit](https://github.com/danswett/agent-bridge/issues/4859).
This extends [Beta P0](beta-p0-portable-fleet.md), not a second engine or registry.
Sensitive: independent two-family exact-head readers are required after self-review.

## 1. Verified baseline and the missing names

Source baseline: `a7cf6c0e9` on main, Dec 1, 2026 PT.
[Agent operations](../protocol/agent-operations.md#fleetlist) already specifies
optional `name` (only with `include: "content"`), `sessionRole`,
`sessionRoleTrust`, `owner`/`pr`/`finished`, attention, open asks, stale/provenance
evidence and `machines[]`. Contract support does not mean a producer supplies it.

The supplied 13:33 PT measurement reported 187 sessions with zero names or roles.
A single independent `Get-FleetList -Data @{ include = 'content' }` read at
13:34:19 PT returned 186 sessions, all online, zero names, zero roles; 8 of 11
machines were complete. This is observation of returned rows, not proof that
every account session was present. No polling, host changes or HA reads were used.

**Diagnosis: missing host-produced metadata, not tool omission or relay trimming.**
- Canonical Fleet `messenger/FleetRelay.ps1`, `Get-FleetList`, defaults to content,
  clones the request unchanged and adds paging. Later pages retain that projection.
- `FleetPublisher.cs` obtains names from `FleetNames.Get`, wired in `Program.cs`;
  that store is host-owned `fleet-names.json`, not an agent's `workspace.yaml`.
  At this historical baseline, `FleetLaunchNames.cs` accepted only a fixed SG-name list.
  R3a replaces that limit with 1-64 ASCII `A-Za-z0-9 _.+()-`, no surrounding whitespace,
  using `FleetNames.IsValidName` plus the launch trim check.
  Fleet `tools/launch-remote.ps1` also tells agents to set workspace titles;
  that instruction cannot populate the host's name store.
- `LaunchProvenance.SessionRoleOf` emits a known word only for agreeing records
  bound to the current process. The words are only `one-shot` and `lead`, not
  builder/reviewer. Old sessions stay unknown. Fleet's native launch wrapper
  supplies `name`, mapped to `FleetName` by `FleetGrantLaunch`, but its input
  has no `sessionRole`; the wrapper supplies none either.
- `RosterFields.cs` accepts both fields and rejects unknown members rather than
  dropping them. `RelayFleetRoster.Parse` and `FleetList.Project` preserve names
  with content and roles on live rows. Roles additionally require the relay's
  `rosterSessionRole` capability at publication.

Thus main has a publication path, but no general workspace-name ingestion or
builder/reviewer-role producer. This source trace isolates the producer boundary;
it does not inspect installed binaries or distinguish every legacy launch from
an older deployed publisher/capability. No claim is made that hosts can never
publish these fields.

[Role IDs](role-ids.md) remain proposed; the Dec 1 decisions in section 5
partially lift the Nov 19 code pause. [Lookup](https://github.com/danswett/agent-bridge/issues/1399) under
[HA parity](https://github.com/danswett/agent-bridge/issues/1396) is the canonical
home, not a new identity epic. **Correction to "no role-ID code on main":**
`src/AgentBridge.Roster/RoleClaim.cs` already defines unused wire types, UUID
validation and parsing, with `RoleClaimVectorTests`; it explicitly implements no
signing, verification, publication or reader integration. No operational
role-ID lookup, holder or succession system is established by that groundwork.

## 2. One projection, explicit producers

The target is the **single real-time decision authority** for session facts:
Reaper, placement, messaging, routing and dashboards decide from the roster alone,
with no HA, ledger, transcript or per-machine side reads. This follows the
[Dec 1 18:46 PT requirement](https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7333195312).
The roster projects authenticated producers; it does not mint permissions or
replace command authorization, provider adapters or detailed message stores.
Preserve existing fields and their meanings; additions are optional until produced.
Absent means unknown, never zero, no work, finished, trusted or permission.

This document is an interim enrichment plan, not completion of that requirement.
[The real-time authority epic](https://github.com/danswett/agent-bridge/issues/5040)
owns the follow-up consumer/field inventory (`roster-contract.md`), per-field
freshness, bounded paging/indexes, sub-second reads at scale and side-read removal.
Consumers cannot cut over until their decision fields are complete and fresh;
the baseline caps and publish cadence below are not the target's acceptance bar.

Every new metadata group carries `revision`, `observedAt` and a bounded source/
trust classification. Claimed, host-observed and verified-person/service facts
remain distinguishable; a host signature proves origin, not truth of a claim.
`observedAt` is the producer's measurement time, not the consumer's read time.

| Minimal group | Fields and producer | Meaning / consumers |
|---|---|---|
| Execution identity, existing | Account-scoped machine/node; canonical full session UUID when supported; state/since, online/stale/completeness. Host/process observation. | Addresses an execution. Names and role IDs never replace it. |
| Friendly name | Existing `name`; person rename or launcher-supplied initial label, committed by the host after registration. Record the source; a person override wins until explicitly cleared. | Same label in app/CLI/MCP, Chief watcher and session list. A workspace title is only a suggested import, never routing or trusted role evidence. |
| Display role | New `displayRole`: `lead`, `builder`, `reviewer`, `helper`; person-set or bounded launcher claim in the launch record. | Counts and cost grouping, not a routing identity. Do not overload existing `sessionRole` (`one-shot`/`lead`) or infer a role from a name, prompt, folder or model. |
| Role class and seat | `roleClass` (stable class key, e.g. Quality lead), `roleId` (canonical successor-stable seat UUID), class policy revision. Authenticated seat metadata service; section 5's verified binding prerequisites apply. | One class has several stable seats, not one holder. Human-readable seat labels are display-only; class and seat IDs are distinct typed addresses, never friendly-name matching. |
| Current seat holder | `currentHolder`: exact machine/node, session UUID/activation, seat assignment revision/epoch and verification state; verified binding service, observed by the owning host. | At most one current live holder per seat. Duplicate, unknown, stale or conflicting bindings HOLD routing, never select a plausible holder. No authority follows from holding a seat. |
| Subject/lane custody | Seat-scoped, bounded paged `custody` entries: provider/repository + issue/PR or lane ID, owning seat UUID, snapshot revision and completeness; durable engine work claim commits. `seatLoad` is a host/engine-produced bounded work count with measurement time and policy revision. | Class routes choose the subject's custodial seat, otherwise the least-loaded eligible seat in that class. Seat routes resolve only that seat's current holder; no cross-seat fallback when its holder is unavailable. |
| Lifecycle classification | `lifecycle.class`: `persistent`, `reviewer-once`, `builder-assignment`, `manual`; approved policy revision reference. Person-approved project policy, selected by the launcher and recorded by the host. | Supervisor policy hint. A reviewer needs correlated verdict completion plus idle; a builder needs its exact assigned PR's terminal provider evidence. Classification alone never authorizes ending. |
| Launch provenance | New `launch`: opaque request ID, exact launcher session/activation, lead session/activation and optional lead role ID; host-journaled origin, with verified service assignment reference where available. | Routes a finding to the responsible execution and proves who launched whom. Not the existing composer `provenance` field and not a grant. No arbitrary parent chain or prompt. |
| Assignment | `assignment`: project ID, provider/repository binding, work-item ref and optional PR ref, assignee execution, assignment revision/evidence ref. Launcher proposes; durable engine work claim commits; provider adapter supplies PR outcome evidence. | PR owner routing and builder completion. Existing `owner.principal` and integer `pr.number` are retained but are insufficient to identify a repository/PR or prove merge. |
| Queue summary | `queue`: pending depth, oldest pending enqueue UTC instant (null only for a known empty queue), measurement time. Recipient host's scheduler/journal computes after committed changes. | Queue badge, oldest age, backlog detector and supervisor. Age is derived at read/render time; counts cover all pending lanes without double-counting moved items. |
| Usage summary | `usage`: bounded provider/unit/window totals and coverage (`complete`, `partial`, `unknown`), optional priced amount/currency/rate revision. Host usage producer, then native attribution reducer keyed by execution and assignment. | Beta lane 13: role/session/project rollup, not account allowance percentages divided among sessions. Money is absent without a real price source. |
| Machine summary | In `machines[]`: `machineRole` (`general`, `agents`, `coordinators`, `ci-only`), sampled CPU/memory, host version and existing heartbeat/liveness. Person sets role; host observes load; repo adapter may provide bounded runner counts separately. | Machines view and placement inputs. Display role is not launch permission; CI-only exclusion is independently enforced by approved placement policy. |

Keep detailed queue items, previews/actions, audit chains, usage events and provider
results in their existing stores for separately authorized inspection/actions.
Decision facts must be projected into the roster before consumer cutover; a
reference never licenses a side read to fill a missing decision field.

Consumers use the same local typed projection:
- Chief PR watcher: count explicit display roles; join exact provider/repo/PR
  assignment to a live owner activation. Role routes use section 5's class/seat
  resolution and revalidate the exact current-holder binding before delivery.
  Missing, duplicate, stale or conflicting owner evidence means HOLD, not a
  guessed lead or name match.
- [Supervisor](https://github.com/danswett/agent-bridge/issues/4887): deterministic
  host lifecycle and notices. Only an independently authorized, audited lifecycle
  path acts; holds, dirty/unpushed/private work and person/coordinator protections
  remain. Unknown provenance, role or policy cannot unlock an end.
- [Queue view](https://github.com/danswett/agent-bridge/issues/4891) and
  [backlog detection](https://github.com/danswett/agent-bridge/issues/4877):
  share summary semantics; message bodies and deliver/promote/discard stay behind
  separate person-only reads/actions, not `fleet.list`.
- [Machines](https://github.com/danswett/agent-bridge/issues/4944), cost by role
  and [PowerShell retirement](https://github.com/danswett/agent-bridge/issues/4959):
  consume native summaries, with no HA sensors, private launch ledger or script
  regex as an identity source. Engine stays CI/provider-agnostic; PR/CI semantics
  belong to repo-side adapters. ADO first, GitHub second, per Beta P0.

## 3. Trust, privacy and budgets

The authenticated connection pins account and roster generation; project-scoped
assignments/usage require project read scope as well. A request cannot select
another account or widen project access. Reconnect/account change clears cached
views and pending content projections; completion rechecks scope and credentials.
Revocation removes the projection before another read can expose it.

`name` remains content-gated. Also content-gate new free text, assignment/custody/
repository references and launch/holder relationship identifiers: these reveal
work and topology.
Closed display-role/lifecycle words and queue/load counts may be metadata, with
explicit sharing consent and existing read authorization. Usage needs its existing
usage authorization plus project scope; content alone grants neither. Never
include tokens, paths, prompts, questions, message previews, transcript titles
without adoption, or raw provider account identities. A gated omission is not
proof that no assignment/name/cost exists.

`include` gates the caller's projection, **not relay visibility**. The session
registry is relay-visible metadata today. New group sharing defaults OFF until
the person sees that disclosure; do not silently migrate workspace titles.
Durable metadata follows Beta P0's protected account/project store; private
client order/preferences remain sealed under the roaming design.

Proposed ingress limits, to be fixed in the protocol slice:
64 permitted name characters (reuse current host validator); canonical UUIDs/
device IDs; closed enums; at most 4 assignment references, 4 usage buckets and
4 provenance/evidence references per session. References are typed opaque IDs,
at most 128 printable ASCII characters each, never arbitrary URLs or log text.
New session groups share a 1 KiB encoded budget; new machine fields share 512
bytes. Numeric counts are nonnegative bounded integers; times are validated UTC;
usage amounts are nonnegative fixed-point values with explicit unit/scale.
Reject duplicates, unknown members, wrong types and oversize records explicitly.

Seat custody is not capped by those four per-session assignment references.
R1 and the real-time authority follow-up must size bounded roster custody pages
for every admitted seat's lane/open-PR capacity, preserving complete snapshots.
R9 routing cannot enable before that contract and transport exist. Incomplete
custody means unknown/HOLD, never an empty set or a side-store lookup.

Keep the negotiated signed-record and registry-frame caps (roster.md), 64-session and 60,000-byte
list-page limits; budget includes signatures/JSON overhead. Richer rows can reach
the byte cap before 64 sessions: publisher keeps `truncated/total`, reader exposes
`complete:false`, and counts/capacity decisions HOLD on incomplete scope. Paging
cannot recover rows truncated by a publisher. Do not silently drop mandatory
groups to fit or raise caps; any capacity redesign is separately reviewed.
The 1 KiB ceiling is not the expected row size: target at most 256 new encoded
bytes per typical row. R1 must provide signed-size fixtures for 32 representative
fully enriched rows (including maximum names), 64 legacy name/state rows and
the worst-case enriched row. It must state supported enriched density, and each
commissioned machine must fit its admitted session count with all required
groups before enabling consumers. A failed budget test blocks that rollout;
Engineering must cut a separate negotiated capacity change, not accept routine
incompleteness as beta success. No density result is claimed by this design.

No trust promotion is introduced. Existing `sessionRoleTrust: "untrusted"` stays
untrusted until the signing/trusted-reader prerequisites are actually delivered.
Same-user-writable labels, lifecycle words and launch records may block, never
unlock an action. Person authority, exact activation and grant/kill checks remain
independent. Unknown/stale/conflicting values cannot prove absence or eligibility.

## 4. Updates, storage and node loss

Run producers on each owning host; run native projection/attribution jobs on any
eligible host under Beta P0's durable fenced claims. Durable person metadata,
assignments and attribution checkpoints live in its account/project service
behind the relay, not on a designated VM. The host launch journal remains the
local execution evidence; service records keep verified references and bindings.
R3a may first use the existing host-local name store to repair initial-name
publication; that interim capture is not roaming or beta durability completion.
R3b-2 publishes that host-local store's name group, dark, with who set each name
and a durable person clear in a sidecar (fleet-registry-extension.md, name).
R3b moves same-session metadata to the shared service once Beta P0 lane B2's
durable CAS primitive exists; R4's committed assignments also depend on B2.
Until then each owning host keeps its committed assignments as local execution
evidence in `fleet-assignments.json` (#9062), keyed by activation: ids only
(project, owner/name repository, at most four work item and PR numbers), bound
once from the committed launch claim and changed only by an explicit claim or
release from the same activation or a person. The bind happens when the
publisher mints the activation of a process that started inside its launch's
own window (from queued, on the same host clock, to launched plus five minutes'
skew); an earlier process inherits nothing. The launch is owned, in the
launch request store, by the first such process by pid and exact start, so a
later process of the same session (a resume, even inside the window) inherits
nothing; and only a freshly saved activation binds, so a lost assignment file
never replays an old launch to a reused activation. An activation minted while
a launch is still queued or launching stays pending in that host run and is
bound once the launch is launched. No record, or an unusable file
(never overwritten), means unknown, never unassigned. It is capped, oldest
dropped and counted, publishes and enforces nothing, and is not the shared
service record.
If that host leaves, retain truthful offline/stale projection, do not invent a
successor or relocate its queue. Another job owner resumes reconciled durable
work; unavailable service means HOLD for dependent changes/effects.

Mutations are field-group CAS updates against the authoritative revision.
Concurrent rename/adoption conflicts return conflict, never last-arrival wins.
Launcher initials cannot overwrite a later person edit. Clearing has a versioned
tombstone so a reconnect cannot resurrect an old value. Metadata subscriptions
feed the publishing host in the background; a roster query performs **no disk,
provider or network lookup** and waits for no producer.

Extend the existing host snapshot and `registryStreamV1` `registry-changed`
whole-machine replacement payload; do not create an alternate metadata stream
or per-query registry-get. Capability-negotiate new allow-list groups on every
connection: relay first, publishers second, readers tolerate missing fields.
Existing `rosterSessionRole` remains independent; a missing new capability omits
new groups, never makes unknown look complete.

Coalesce identity/queue/load changes with the existing two-second publish cadence;
retain 20-second heartbeat, 60-second liveness and signed `(epoch,seq,at)` ordering.
Usage advances on measurement/checkpoint changes, not each read. A changed group
advances the whole published record; removed/cleared values replace old values,
not merge into stale groups. State age and queue age need no tick publications.
Enrichment must not refresh another producer's measurement time or liveness.

Subscribe before baseline, buffer concurrent deltas, publish only a complete
same-generation baseline and contiguous revisions. Duplicate/old deltas are
idempotent; gap, disconnect or generation replacement invalidates the view and
uses the existing background resync. Stream generation is not roster trust
generation and not role epoch. Preserve immutable snapshots, stale history and
`fresh:true` completion fences from [host-local reads](local-fleet-registry.md);
`fresh` never causes I/O or proves a new relay observation after the request.
All pages keep one scoped snapshot/content projection.

Attribution deduplicates provider usage events by producer/event identity and
durable checkpoint, not heartbeat count. Assign role/project at measurement time;
a later rename/role edit does not rewrite earlier spend. Never sum an account
allowance replicated on several machines or add unlike units/currencies.
Carry partial/unknown coverage through aggregates and mark stale readings.

## 5. Roaming and the recorded role-ID decisions

[Session-order roaming](session-order-roaming.md#11-stable-presentation-identity-change-c1)
already proposes canonical `r:<roleId>` presentation keys, verified continuation
and person adoption. A friendly name must follow its session in every list;
Nov 19 12:10 PT names-display-only/GUID-addressing decision remains unchanged.
This proposal adds the name/role metadata binding, not another row-key scheme.

Only reattachment to the provably same still-running process retains its session
UUID, name/person override, display role and launch evidence. A new activation,
including conversation resume, move or recovery, gets a new session UUID as in
role-ids.md section 1; neither a title nor a copied file establishes continuity.
Use only the canonical account/generation-scoped, explicitly approved continuation
binding with exact predecessor/successor, monotonic assignment/epoch, confirmed
old stop and conflict checks. Preserve the role ID and associated presentation
metadata only after verification; unknown old stop or competing current bindings
freezes inheritance. Keep pins/order/groups through the existing roaming
registers; drafts, approvals, messages, usage events and grants stay execution-
bound. Receiving an ID/name never adopts a row or copies another session's rights.

**Recorded decisions, not an open owner question:** the
[Dec 1 18:42 PT clarification](https://github.com/danswett/agent-bridge/pull/4979#issuecomment-7333095632)
supersedes the narrower 18:40 PT answer: display-role production, canonical
successor-stable role-ID/presentation binding **and role-addressed routing are
unpaused**. Holder authority/grants and autonomous succession remain paused.
Reuse canonical UUID/wire groundwork and verified continuation; no competing
"display lineage ID", label-derived authority or new stop/launch permission.

The [21:45 PT PR correction](https://github.com/danswett/agent-bridge/pull/4979#issuecomment-7336112470)
and [authority-epic correction](https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7336112144)
define **role class -> several stable seats -> one current live holder per seat**.
The successor-stable role UUID identifies a seat, never the whole class.
A verified successor names the predecessor session and seat; lane and open-PR
custody stay with that seat. Person-set ratios/caps govern seat counts; seat
scaling and any launch-permission inheritance require their separately authorized
implementation, not a display label or this design's merge.

A typed class address resolves from roster subject custody (issue/PR/lane),
otherwise least load among fresh, verified eligible seats in that class.
Equal known loads use
canonical seat UUID order. Missing/stale/conflicting custody, load or holder
evidence means HOLD, not "no custody" or zero load. A typed seat-ID address reaches
only that seat's verified current holder across successors. Revalidate the binding
and preserve canonical fencing/no-retarget-on-unknown-outcome delivery rules;
unpausing routing does not bypass signing, authorization or continuation checks.

Durable authenticated adoption, CAS/conflict handling and verified continuation
remain prerequisites. Until they exist, publish no `roleId`; use legacy execution
rows and unknown continuity. Names, display roles and queue summaries need not
wait for full role routing. This document's merge authorizes no rollout or
holder/grant changes; display/lifecycle hints confer no stop/launch authority.

## 6. Implementation slices, dependency order

Each linked issue owns one bounded deliverable, not permission to start overlapping
work. Existing consumer issues retain their implementation owners. Size and split
decisions, including this docs-only design, follow the
[current owner policy](../contributor-workflow.md#current-owner-policy) and the
[Fleet pipeline rules](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md#rules-in-force).

| Order | Slice | Prerequisites / acceptance |
|---|---|---|
| [R1](https://github.com/danswett/agent-bridge/issues/4968) | Strict additive contract and redacted vectors | This design accepted. Exact groups, scopes, caps, source/trust/unknown states and capability; typed class, seat UUID, current holder, per-seat uniqueness and load. Custody pages sized for admitted seat capacity with snapshot completeness, including more than four subjects; legacy projection unchanged. |
| [R2](https://github.com/danswett/agent-bridge/issues/4969) | Relay ingress and stream transport | R1. Allow-list/capability, rejection and byte budgets; round-trip every group including class/seat/holder/custody without trimming; old peers omit safely. |
| [R3a](https://github.com/danswett/agent-bridge/issues/4970) | Friendly-name producer | Existing name contract/store; no R2 or B2 dependency. Native initial label/person rename, generic names, explicit capture failure; no workspace scraping or SG-only requirement. |
| [R3b](https://github.com/danswett/agent-bridge/issues/4971) | Shared same-session metadata | R1-R2, R3a and Beta P0 lane B2 durable CAS primitive. Versioned person override/clear, account-scoped proven same-process reattachment and offline conflict handling; new activations/moves need R9, no successor adoption here. |
| [R4](https://github.com/danswett/agent-bridge/issues/4972) | Launch role/policy/provenance/assignment producer | R1-R2 plus Beta P0 lane B2 for committed assignments/custody. Exact process/launcher/lead bindings, display role separate from class/seat/lifecycle, verified current-holder/custody/load producers; seat bindings wait for R9 verification, not an owner answer. Authority unchanged; old sessions unknown. |
| [R5](https://github.com/danswett/agent-bridge/issues/4973) | Queue summary producer | R1-R2; journal/scheduler owners supply accepted pending state. Enqueue/move/batch/terminal/restart vectors; no body disclosure or duplicate pending count. |
| [R6](https://github.com/danswett/agent-bridge/issues/4974) | Machine summary producer | R1-R2. Person role vs sampled load/version/liveness; no grant from tags; coordinate existing Machines scope. |
| [R7](https://github.com/danswett/agent-bridge/issues/4975) | Usage attribution summary | R1-R2, R4, native usage events and B2 durable checkpoints. Deduped provider units, historical display-role/class/seat attribution at measurement time, unknown/partial coverage and price absence; no fabricated dollars. |
| [R8](https://github.com/danswett/agent-bridge/issues/4976) | Local projection and installed read surfaces | R2; each producer enables independently. Stream-only immutable account/project/content/usage and typed class/seat/holder/custody projections; pagination, scope switch, stale/gap tests and zero query I/O. |
| [R9](https://github.com/danswett/agent-bridge/issues/4977) | Seat ID, routing and roaming binding | Canonical signed-adoption/continuation and fenced-delivery prerequisites, complete paged roster custody, B2, R3b-R4 and R8; no unanswered owner gate. Verified successor preserves seat ID and custody, renews session ID. Class custody/least-load and exact-seat routing vectors; replay, duplicate holders per seat, foreign scope and unknown stop refuse. No holder authority/grants or autonomous succession. |
| [R10](https://github.com/danswett/agent-bridge/issues/4978) | Consumer joins and retirement acceptance | R3a-R8; role routing/stable successor joins additionally wait for R9. Existing watcher/supervisor/queue/backlog/Machines/cost owners use one native roster; no HA/ledger/name regex. Complete decision-field cutover/performance remains the linked real-time authority epic. Product-only proof on disposable Azure VMs only, not live hosts. |

The answered owner gate is removed from R1/R2/R4/R7/R8/R9 for display roles,
successor-stable seat IDs and role routing only. Each cut still needs its listed
verification, capability, privacy and durability prerequisites; holder authority/
grants and autonomous succession remain paused. R4 may publish display roles and
non-seat assignments before R9; verified seat bindings/role routes enable only
after R9, avoiding a prerequisite cycle. R9 does not block execution-ID-only
consumers. B2 remains owned by Beta P0, not this roster plan; unavailable
prerequisites mean HOLD, not a local replacement database.
All eleven implementation issues above carry `beta-exit` and are linked as
sub-issues from the beta-exit parent. This design changes no protocol, runtime,
host or deployment.
