# Session set from the relay account registry (roaming D1)

**Dec 9 design amendment, not activation:** [Durable partitioned session
log](durable-partitioned-session-log.md) supplies #6406's stronger service-side
lifecycle/field recovery target, replacing memory-only recovery assumptions below.
Recovered offline rows are not live/actionable; this adds no cross-device Ended
UI, arrangement pruning authority or sync activation. Serving stays single-replica.

**Pending split implementation:** Registry recovery, incremental reduction and
authoritative exact-ID lookup changes below are staged from
[PR 6605](https://github.com/danswett/agent-bridge/pull/6605), not shipped by this docs-only slice.

Design only, for https://github.com/danswett/agent-bridge/issues/759.
Owner direction, Dec 2, 2026, 09:21 PT: the relay account registry supplies the session
set; one sealed, revisioned account record supplies order, pins, groups, names and
membership. Clients cache it and queue edits; CAS conflicts re-read/rebase with the
existing merge function. Collapse stays device-local; hosts never hold the account key.
See [roaming order](session-order-roaming.md) for arrangement limits and merge rules.
The decisions in section 6 supersede conflicting retention/privacy wording there;
they do not approve the remaining proposed CHANGE C1-C6.

**Not an implementation or rollout grant.** Sync and this cutover stay OFF/dark until
signed-roster enforcement and authenticated account-key epoch cutover are complete.
Identity and verification prerequisites below still apply. Registry/channel
disagreement must be visible, not a cutover blocker or a complete-set claim. Today's
channel-backed lists are unchanged by this docs-only decision.

## 1. What main actually supplies

Evidence baseline: main commit `f751b91c6075ccf49a9158d5bda0a1ae8530df59`.
Registry stream PRs https://github.com/danswett/agent-bridge/pull/4814 and
https://github.com/danswett/agent-bridge/pull/4842 were both merged at inspection.
Their revisioned stream is not a durable, complete or universally verified catalogue.

| Visible population | Covered by today's account registry? | Evidence |
|---|---|---|
| Local Windows sessions, including while signed out or sharing off | Only the subset the local host publishes while connected/sharing; the local pipe itself does not need the registry | [Machines.cs:7-20][machines], [FleetPublisher.cs:34-40][publisher] |
| Other machines of this account | Live, publishable rows only; not necessarily every row a channel lists | [FleetPublisher.cs:38-103][publisher], [ISessionSource.cs:6-19][source] |
| Offline machines and previously observed rows | No durable session inventory; relay records are in memory, disappear on disconnect, and become offline after 60 seconds without a heartbeat. A restarted relay shows its last snapshot as stale rows for at most that minute (#6420) | [RosterFields.cs:110-173][registry], [RelayHub.cs:258][hub-drop] |
| Ended rows visible in clients | No: the publisher reads live sessions. Both clients retain up to 20 Ended rows in memory, not a roaming history | [session-order.js:11-12,32,358-388][pwa-order], [SessionOrder.cs:35-48,361-370][win-order] |
| Another account's shared host/sessions | No: registry reads/fanout are own-account only. Current discovery follows its account; the decided Collaborators section uses separate link-grant projections, not this registry | [RelayHub.cs:453-525][hub], [Machines.cs:124-138][machines], [ui.md:723-729,2518-2565][ui] |

Bounds matter even with every host online. Publication skips unusable node IDs but keeps
all usable rows in byte-bounded signed page sets when `registryPagesV1` is negotiated
([roster contract](../protocol/roster.md#session-registry-each-machines-sessions)); older relays refuse oversize snapshots.
A discovery hold omits held agents' rows and sets `truncated`; sharing off publishes an empty set. Neither an empty set nor
`truncated=false` proves the host's discovery is complete. Names are fleet labels,
not the channel's full title/workspace metadata. Full `sessionId` is negotiated and
may be absent; a short node ID is not a collision-free arrangement key.
Evidence: [FleetPublisher.cs][publisher]. Reader page assembly remains #6129:
multi-page reads refuse `update-needed`; this is not yet a complete enumeration contract.

### Publication, signing and freshness

The host owns the snapshot. Its connection owner coalesces changes over 75 ms and
heartbeats every 20 seconds; the relay authenticates a host publisher, binds `machine`
to that connection and bounds/orders the record. It does not establish a session's
existence independently. See [FleetPublication.cs][publication] and
[RelayHub.cs:453-504][hub].

Signing is **conditional today**, not implied by the stream PRs. Production wires
`FleetTrust.Sign`; it requires a currently verified enrollment and then an existing
Windows `hostSign` key. No enrollment, a missing key or another OS can yield unsigned
publication. The domain-separated signature covers the canonical record excluding
`sig`; the helper's crypto check alone proves neither roster authority nor freshness.
See [Program.cs:828-830][wiring], [FleetTrust.cs:7-21][trust] and
[FleetRecordSigning.cs:10-65][signing].

Do not confuse membership filtering with signature verification. The current
`RelayFleetRoster.Parse` constructs rows with `Verified=false`; its surrounding path
filters serving hosts when a roster is pinned, fences account/connection changes,
checks order/time and retains stale rows up to 24 hours, but does not call the signing
verifier. That is not sufficient for the new authority. See
[FleetList.cs:48-128,156-205][reader] and [RelayFleetRoster.Local.cs:105-139][local-reader].
The stream's baseline/revision proves transport continuity, not complete discovery,
signature validity or truthful omission by a host.

Neither client currently derives its session set from this registry. The existing
pure [PWA verifier:10-33,59-82][pwa-reader] requires a signature, pinned roster,
account/generation, freshness and replay checks, but its strict session allow-list
rejects `sessionId` and newer evidence fields. It is not wired into the production
session list. Windows still needs a verifying reader and registry subscription;
the host's `fleet.list` reader is not a substitute for either client. Client-specific
schema/verification and transport slices below must precede projection.

## 2. Client switch contract

These are cutover requirements, not changes to today's clients.

1. **Separate set, arrangement and details.** For the signed-in account, project the
   remote live set from accepted registry enumeration, paging past 64 rows/16 KiB.
   Add only this device's existing local Ended list, never cross-device Ended history.
   Apply the sealed arrangement afterward; an entry alone never creates a live row
   or authorizes a connection. Channels supply detail, transcript, capabilities and fresh action
   checks for that exact machine/session. Registry counts or status never authorize
   replies, approvals, stops, launches or a different session.
2. **Verify before admission.** Require the current account/roster generation, serving
   host membership and its roster-bound signing key; validate schema, signature,
   machine binding, epoch/sequence and freshness. A missing/invalid signature,
   unsupported peer or replay cannot enter as authoritative. Keep previously
   accepted rows visibly stale while reporting the reason; never silently downgrade
   to an unsigned/channel union. Revocation/account change purges the affected view.
   The production verifier integration and cross-account/generation replay binding
   must be specified and tested before activation; existing helpers are not that proof.
   The PWA's schema-updated `FleetRegistryReader` owns JS admission; a C# client reader
   owns Windows admission. Both take independently pinned roster state, not trust
   asserted by the relay or a host-side `Verified` flag.
3. **Resolve identity before deduplication.** Use account + roster generation + stable
   machine ID + full execution session ID. Migrate local-pipe aliases only after
   proving the machine binding; never join by title, role, short node or fuzzy prefix.
   A row lacking full identity stays unavailable to the new live-set projection with
   an explicit compatibility/incomplete reason; unsupported publishers do not block
   switch-over. A verified alias-migration rule must prevent lost or duplicate local
   rows before cutover; that is an identity prerequisite, not a coverage guarantee.
4. **Disagreement is not deletion.** A verified registry row remains listed if its
   channel is unavailable, marked with detail unavailable/offline as appropriate.
   A channel-only remote row is not silently unioned into the account set: while
   awaiting publication, show that condition; beyond the publication delay, show a
   visible "incomplete" state and never block switch-over on that disagreement.
   Preserve cached arrangement and an already-open detail view;
   the channel can still report that an execution ended, but cannot create registry
   membership. A newer registry status never answers or clears a channel question.
5. **Local Windows overlay is separate.** Keep local-pipe discovery working without
   relay sign-in or publication. Label its provenance, deduplicate only with the
   proven full binding, and never upload its rows merely because they are displayed.
   Sharing-off stays private. This overlay is not a second remote set authority.
6. **No omission inference.** Page to completion rather than treating a bounded
   snapshot as the whole set; show sharing-off and discovery-held separately from
   a verified empty enumeration. Truncation, absent/expired record, gap, disconnect
   and unknown hosts mean incomplete/offline, not ended or forgotten.
   Do not feed registry omissions into the clients' complete-channel-snapshot removal,
   pin pruning or 30-day group-membership aging. The current wire shape cannot prove
   every such case; enumeration and owning-machine signed-end representation belong
   in later contract slices, not inferred new fields here. Only a verified signed end
   from the owning machine permits automatic pruning of shared pins/positions.
7. **Preserve Collaborators.** [The decided UI][ui] places link-granted, read-only
   external projections after the person's own sessions, outside their groups and
   Needs you. Do not mix them into this account's registry or sealed arrangement.
   Their separate identities include the owning account and grant scope; this cut
   neither implements collaboration nor broadens its disclosure or action rights.

This deliberately replaces channel-first **session-set** discovery only after the
gates above. [Windows fleet registry adoption](windows-fleet-registry-adoption.md)
describes older channel-first count fallback, not permission to repopulate this set.
Use the [connection-owned stream](relay-registry-stream.md): subscribe before the
baseline, resync detected gaps, fence late completions; no per-row polling or legacy
network fallback on unsupported relays.

## 3. Offline, Ended and arrangement retention

Today's clients retain disconnected host rows for 15 minutes; the host fleet-reader
cache has a separate 24-hour bound. Neither is durable history or an agreed new
client retention period ([host-session.js:42][pwa-links],
[Machines.cs:195][machines], [FleetList.cs:53,70-99][reader]).
The switch must explicitly distinguish fresh, stale, incomplete and unavailable.
No cached row is actionable without current channel authorization. Scope every
cache and pending edit to account/generation; switching accounts must not display or
submit the previous account's data. Reconnect verifies the current roster/epoch before
replay; incompatible or revoked pending edits are withheld with a visible reason.
Arrangement conflicts use the existing CAS re-read/rebase, not last-writer replacement.

Keep today's **device-local, in-memory, newest 20 Ended rows** unchanged: rows age out
by eviction, page/app lifetime and account clearing, not a new TTL. Each device shows
only its own retained Ended list alongside live sessions. Cross-device Ended history
is explicitly out of scope; neither the registry nor pins reconstruct it, and there
is no relay Ended catalogue.

The roaming-order design budgets arrangement storage at 500 rows,
32 groups, 64 KiB; tombstones older than 30 days are reclaimed first. Automatic shared
pin/position pruning, including budget reclamation, requires a verified signed end
from the owning machine; otherwise keep "Not fully synced" with local-only overflow.
Explicit person edits, including unpin and forget, are unchanged. Existing 30-day
unlisted legacy group aging stays local until a shared membership policy has
a proven complete observation; it must never prune shared pins/positions. An offline
timer or truncated baseline is not that proof. Ended display eviction is not authority to
delete a pin/group register or invent a remote end event.

That is not today's local implementation: both order stores cap remembered keys at
300 and trim non-visible keys; `Ended`/`#ended1` immediately remove pins/positions,
and `Synced`/`synced` prune absent channel rows. See
[session-order.js:31,262-268,329-333,358-384][pwa-order] and
[SessionOrder.cs:47,248-255,361-384][win-order].
Before shared writes, keep these automatic paths local-only; any automatic shared
pin/position pruning requires a verified signed end from the owning machine.
Completeness alone never permits it. Never export incidental local pruning as
account-wide tombstones. Reconcile 300 with the 500-row/byte budget without deleting offline
placements. D2/D3 specify and verify owning-machine signed-end evidence before any
shared automatic pin/position pruning, not a shared Ended history or retention catalogue.
The current sealed arrangement alone is not terminal evidence.

## 4. Privacy and authority boundaries

The registry is **not sealed end to end**: the relay learns account/machine linkage,
published short/full IDs, fleet labels, roles, state/timing, and negotiated bounded
owner/PR/finished and attention evidence; it also observes traffic, counts and
presence. Do not copy transcript, prompt/approval text, workspace paths or local-only
titles into its plaintext to fill detail gaps ([FleetPublisher.cs:50-73][publisher]).
For the decided replacement, titles belong in the encrypted account record, while
IDs and state remain plaintext. Authorized clients seal title metadata learned from
detail channels; hosts still never hold the account key. D2/D3 specify payload,
versioning and byte budgets before implementation, without publishing titles in
plaintext labels or other registry fields. This supersedes [ui.md's][ui] older
"never titles or paths" record wording for sealed titles only; paths remain excluded.
The sealed arrangement hides its plaintext from the relay, not object size, revision
or access timing, and does not hide metadata separately published in the registry.
No proposed durable catalogue or wider sharing is authorized by this document.

An enrolled host can publish or omit its own rows, subject to publisher/relay bounds;
it cannot legitimately speak for another host. A compromised host can lie about its
own set. The relay can withhold/delay records; signatures cannot prove completeness
or liveness. Clients may filter locally without editing the account's published set.
Only current person-authorized roster admission/removal changes publishing trust;
arrangement edits cannot admit a host or session. Another account's collaborator
link is not roster membership and must not broaden the own-account registry.

### D2. Representation proposal and acceptance

**PROPOSED representation, not accepted protocol, implementation or activation.**
Section 6's five requirements are decided; the structures below are design inputs
to D3, not new allowed fields, capability names, signing contexts or reserved versions.
Source recheck at `0399840e2651f3a632b4e0f6b9ea55f43f4f96e5`:
[publisher][d2-publisher], [publication][d2-publication], [relay validation][d2-fields],
[JS verifier][d2-js], [C# reader][d2-cs] and
[Windows adoption](windows-fleet-registry-adoption.md). These still supply bounded
snapshots, not the proofs proposed here.

| Concern | PROPOSED representation / admission | Remaining protocol proof |
|---|---|---|
| Publisher enumeration | One immutable discovery snapshot per owning machine, split into ordered, individually signed pages. A signed completion commitment binds that snapshot, the page count/order, row count and page digests. Admit completeness only after all matching pages verify; never combine two snapshots. | D3 specifies canonical bytes, signature coverage, snapshot identifiers, page/aggregate limits and resync. Page completeness proves what that host enumerated, not that it discovered or truthfully reported every execution. |
| Visibility | A verified publisher result distinguishes complete enumeration (possibly zero), sharing-off and discovery-held. Missing, unsupported, unverifiable, expired or interrupted publication is unknown/incomplete, never a zero-row result. Sharing-off carries no private rows. | Today's sharing-off empty record and held silence cannot establish these distinctions remotely; `FleetPublication.Status` is local diagnostics, not signed registry evidence. |
| Execution identity | Scope each row to authenticated account, pinned roster generation, stable machine ID and full execution session ID. Bind pages and completion to that scope and the serving host's roster-add/signing key, then host epoch/sequence. | The relay stream's generation/revision is a separate transport watermark, not roster generation or host epoch. Today's optional `sessionId` and host signature alone do not prove this complete scope binding. |
| Local alias | A verified local machine binding plus an exact full execution ID may map a pipe locator to that same registry execution. Persist the mapping and rekey saved registers atomically, retaining counters/values and an import marker. | No title, role, name, short node or prefix match. Missing/ambiguous binding leaves the labelled local row separate and the remote identity unavailable; it never uploads the private overlay. This is not succession/adoption of a new execution. |
| Terminal evidence | An owning-machine signed end statement binds the exact execution scope and its verified publisher identity; an accepted statement is the only automatic shared pin/position-pruning input. Retain the proof reference with the resulting preference edit for offline/replay validation. | `ending`, channel disappearance, relay `removed`, a completed empty page set or local Ended eviction is not signed end. D3 must specify terminal-event identity, replay/idempotence, retention and current-roster validation across reconnect/key changes. No relay Ended catalogue. |
| Sealed titles | Authorized person clients take titles from exact-bound detail channels and seal bounded title metadata keyed by the execution tuple alongside arrangement metadata. Titles are display text, never identity or authority; missing ciphertext/title uses a neutral unavailable label, not a plaintext registry substitute. | D3 fixes title registers/conflict rules, text validation, byte bounds and negotiated schema. IDs/state stay plaintext in the registry; no paths, prompts, transcripts or account key go to hosts. |
| C# admission | Move `RegistryMachine` and the existing pure `FleetRegistryReader` state/order logic to `AgentBridge.Host.Core`, proposed shared location already referenced by Host and App.Core. Extend that one reader for strict schema, roster-bound signature/page/end verification; both consumers use it. | D4c confirms dependencies on the existing roster/signature helpers, shared vector replay and updated call sites; do not copy the host reader into App.Core or treat today's optional boolean verifier callback as full admission. |

**Enumeration and visibility.** Keep subscribe-before-baseline, one connection-owned
cache and contiguous [revisioned stream](relay-registry-stream.md) resync. Transport
completeness (`part`/`of`, terminal `known`, generation/revision) and verified publisher
page completeness are independent: neither proves the other. Use the existing
verified roster's serving-host population plus presence/known output to expose
unknown/offline publishers, not to manufacture their empty enumerations or a second
remote session authority. A missing `known` population is unknown, not an empty fleet.
A host can omit a real session even from a signed completed enumeration.

Today's `SessionRegistry` retains only one record per account/machine; a new put
replaces it, same-epoch sequence must rise, and 60 seconds without publication
makes it offline. Successive v1 puts cannot retain a page set or accept reordered
puts. D3/D4a must define atomic page-set retention/delivery (or a bounded single-slot
alternative), per-machine memory/page limits and whole-set heartbeat/freshness.
The reordered-page case below concerns delivery under that future contract, not
permission to reorder today's puts.

Each proposed page must fit the current 64-row / 16 KiB completed signed-record and
24 KiB frame ceilings; page rather than discard rows to fit. This does not make
new page fields compatible with strict v1 readers. The stream currently bounds a
baseline to 256 frames / 8 MiB: D3 must reconcile aggregate/page delivery with that
bound before claiming support for a larger fleet. An exceeded resource limit,
missing page, inconsistent count/digest, stream gap or interrupted baseline leaves
the view visibly incomplete; bounded resync never turns it into verified empty.
Retain last accepted rows as stale, nonactionable data, not a current complete set.
Sharing-off withdraws publication, not saved arrangements; previously learned rows
cannot be claimed erased from other devices. It never exports current private rows.

**Aliases, end proofs and persistence.** Apply alias imports before ordinary
register merge, idempotently; an existing newer unpin/move/membership edit wins
under the existing counter/device-tag rules. Crash before commit preserves the
old record; crash after commit must not import it twice. Account/generation or
machine-binding changes invalidate the mapping rather than reusing it for another
execution. Keep device-local discovery usable while signed out or sharing off.
Do not silently drop either source if local persistence fails.

Signed ends are verified client inputs, not a new relay history service or a host
preference-write path. A client creates any consequent shared preference edit using
the ordinary merge/CAS path; receiving an end twice must not mint a higher-counter
delete that overrides a later explicit person edit. A delayed or wrong-scope proof
cannot prune another execution. Unverifiable/revoked-key evidence leaves choices
intact and reports an incomplete reason. D3 must prove how an offline client
obtains and validates retained end evidence without a relay Ended catalogue;
until then automatic shared pruning remains blocked. Only this device's existing
in-memory Ended list is displayed; an end proof does not add a remote Ended row.

**Sealed-record compatibility dependency.** [Order-record v1](../protocol/order-records.md)
accepts only its compact legacy-key maps; it has no title or end-proof field and
rejects unknown members and versions. Its 65,536-byte object includes 106 bytes of
sealing overhead. Do not append these proposals to v1 or use plaintext `name` as a
title escape hatch. The 500-row/32-group budget and older average-row estimate do
not reserve space for full scoped IDs, title text, alias metadata and proof references.
D3 needs measured worst-case canonical UTF-8 plus sealed bytes at the boundary,
including escaped/multibyte titles and concurrent edits. Overflow stays local with
"Not fully synced"; omission/eviction/budget pressure never creates tombstones.
V1 section 5's overflow reclamation from client-only Ended knowledge is superseded
for shared pruning by section 6 item 3 here. D3 must amend that byte-level rule
and specify verifiable end-proof representation; until then shared automatic
pruning remains blocked, not authorized by v1's "client's knowledge" wording.

The [unapproved PC1/CHANGE C1-C6 proposals](session-order-roaming.md#11-stable-presentation-identity-change-c1)
also require typed stable keys and a later order-record version. The roaming
proposal leaves that version unnumbered; order-record v1 calls the future C1
stable-key form `v` 2. D2 reserves neither and does not approve role continuity,
succession, adoption or automatic cross-execution preference migration. Negotiation,
old-writer isolation and a title-capable schema must be reconciled with PC1 before
either publishes a competing format. This is a bounded D3 dependency, not a new
owner question about whether titles are sealed. Keep the existing merge function
and CAS re-read/rebase; unknown/new schema cannot be rewritten by an old client.

**Shared-reader lifetime.** The proposed C# reader runs in each host/client process,
not on a designated machine, with connection/account/generation-scoped in-memory
page/replay state and injected clock/pinned roster. Reuse existing roster verification
and canonical signature helpers rather than introduce another trust root. The
move must preserve the existing 60-second live / 24-hour cache and equal-snapshot
semantics; a duplicate baseline is not a new publisher sequence or fresh heartbeat.
The [JS verifier][d2-js] currently rejects `sessionId` and newer session fields;
the [C# reader][d2-cs] is not currently strict schema/roster admission. Neither is
proof that the proposed contract is implemented. D3/D4 define matched duplicate,
replay and expiry vectors before changing either reader's accepted inputs.
Node departure loses that connection's memory; a replacement verifies a new
baseline, never inherits authority from a cached `Verified` flag. Arrangement
state stays in the sealed relay record and device cache/queue, not that reader.

The following are **required future acceptance cases, NOT executed results**.
Protocol fixtures (D3), publisher/relay (D4a), verifying readers (D4b/c), transport
(D5a/b), projection (D5c/d) and sealed arrangement (D6a) prove their own boundary.
Clients replay the same cases with fake transports/stores and injected clocks.

| Case | Required result / responsible slice |
|---|---|
| 65+ rows; fewer than 64 rows already exceed 16 KiB; signed overhead hits the byte boundary | D3/D4a: preserve every enumerated row across bounded pages, including the final partial page; complete only after the matching completion commitment. No byte-fitting omission. |
| Missing, altered, conflicting duplicate, reordered or mixed-snapshot pages; inconsistent count/digest; host restart mid-enumeration | D3/D4b/c: no fabricated completion; accept reordered valid pages only into their committed positions, identical retransmission idempotently; invalidate an abandoned assembly and retain the previous accepted view as stale. |
| Subscribe/baseline race, revision gap, changed stream generation, reconnect or late old-connection callback; 256-frame / 8 MiB boundary | D5a/b: fence/invalidate/resync under the stream contract; expose resource/continuity refusal, never partial-as-complete or network polling fallback. |
| Signed complete zero vs sharing-off vs held; absent, stale, unsupported or invalidly signed result; offline roster host | D4b/c,D5c/d: distinct visible states; only a verified complete zero is empty for that publisher. No complete-account claim while any expected population is unknown. |
| Wrong account/roster generation/machine, absent full ID, revoked signer, signature mutation or epoch/sequence replay | D3/D4b/c: refuse authority before projection; purge on account/revocation changes, never admit an unsigned/channel fallback. |
| Same short ID/title on two machines; proven pipe alias; crash before/after alias commit; newer saved edit | D5c/d,D6a: no fuzzy deduplication, one exact-bound row after durable migration, no duplicate import/lost registers or overwriting newer edits. Private local discovery still works offline/sharing-off. |
| Registry-only row or channel-only row beyond publication delay; open detail during disagreement | D5c/d: visible nonblocking incomplete/detail-unavailable state; retain detail/arrangement, do not union a remote row or retarget drafts/actions. No new switch-over blocker. |
| Signed owning-machine end vs `ending`, omission, removed machine, timeout, local Ended eviction or storage pressure | D3/D6a: only the verified exact-execution end can trigger automatic shared pin/position pruning; no remote Ended row or incidental tombstone. Explicit person unpin/forget remains available. |
| Duplicate/delayed end, newer person edit, offline replay, wrong generation or removed signer | D3/D6a: idempotent evidence-bound edit; no counter inflation, cross-execution delete or unverifiable pruning. Missing retention/delivery proof blocks shared automatic pruning. |
| Unicode/escaped/maximum title, unknown schema, old writer, simultaneous title/order edits and sealed-size overflow | D3/D6a: safe display, deterministic merge, exact byte limits and old-writer isolation; keep overflow local, no plaintext title leakage or host key access. |
| Host and Windows consume the same frames, equal baseline, freshness/cache boundary and roster change during verification | D4c/D5b: same shared C# admission/replay state machine and vectors; no second host/client implementation, no stale boolean trust, injected-clock expiry. |
| Only local Ended retained; another account's collaborator grant; vacant proposed continuity slot | D5c/d,D6: no relay Ended catalogue, Collaborators disclosure, imported remote history or implicit PC1 adoption. All sync/cutover gates remain OFF/dark. |

## 5. Ordered follow-up slices

Estimates are WHOLE additions + deletions per PR, not approved scope. Every slice
stays at or below 400; split further rather than waive the cap. Sensitivity is a
planning assessment; the fresh-main merge-rule evaluator remains authoritative.
All implementation is dark until the prerequisites above; no slice enables sync.

| Order | Files / bounded work | WHOLE estimate | Sensitive / dependencies |
|---|---|---|---|
| D2 | `docs/design/session-set.md`: representation/acceptance proposal above; not an accepted contract or implemented proof | 100-220 | Design; evaluator decides / section 6 decisions preserved; representation dependencies remain |
| D3 | Existing `docs/protocol/fleet-registry-extension.md` and sealed-record contract plus focused fixtures: reconcile proposed pages/completion/visibility, scope/alias, signed-end delivery/retention and title bytes/schema with v1 and unapproved PC1; no activation | 200-350 | Yes / D2 proposal acceptance and bounded contract reconciliation; split extensions if needed; no relay Ended catalogue or version reservation |
| D4a | Host fleet `FleetPublisher.cs`, `FleetPublication.cs`, relay `RosterFields.cs`, focused tests: paged identity/completeness, sharing-off/held states, signed-end evidence; no plaintext titles | 250-390 | Yes / D3; no cross-device Ended history |
| D4b | `pwa/js/fleet-registry-reader.js`, focused verifier tests: strict schema, identity, signature/roster/replay, page continuity/completeness and sharing-off/held/empty states | 220-380 | Yes / D3; no unsigned fallback; independently pinned roster |
| D4c | Move/extend `src/AgentBridge.Host/Fleet/FleetRegistryReader.cs` into proposed `AgentBridge.Host.Core`, update references and focused tests: C# admission/page/state verification matching D4b, not a second replay implementation | 250-390 | Yes / accepted D3; confirm shared dependencies; signed-roster enforcement; follow Windows adoption's shared-reader rule |
| D5a | `pwa/js/relay.js`, focused transport tests: account/connection-owned registry subscription, paged enumeration and gap invalidation | 220-380 | Yes / D4a-D4b; no per-row polling |
| D5b | `src/AgentBridge.App.Core/Machines.cs`, focused link tests: consume the existing Transport registry stream through D4c and invalidate on scope changes | 220-380 | Yes / D4a-D4c; no UI switch |
| D5c | `pwa/js/host-session.js`, new pure projection module and focused tests: paged live set/cache vs channels, only device-local Ended, nonblocking incomplete state | 220-380 | Trust-sensitive / D5a; no UI switch |
| D5d | `src/AgentBridge.App.Core/Machines.cs`, new pure projection type and focused tests: matching projection, local overlay and alias migration | 220-380 | Trust-sensitive / D5b; same acceptance cases as D5c |
| D6a | PWA/Windows order stores and sealed-record client integration, focused tests, one client per PR: preserve local Ended; signed-end-only automatic shared pin/position pruning; seal titles within budgets | 180-360 each | Trust-sensitive / D2-D3, D5c-D5d; split if needed; preserve merge; no incidental shared tombstones |
| D6b | PWA/Windows list bindings and focused UI tests, one client per PR: provenance/offline/compatibility, sharing-off/held vs empty, nonblocking incomplete state and guarded selection; exact files fixed after D5 | 220-380 each | Trust-sensitive / D6a, full-ID migration, account-key epoch cutover; activation requires separate verified gate evidence, never registry/channel agreement |

## 6. Owner decisions (13:59 PT Dec 2, 2026)

1. Show live sessions plus this device's own Ended sessions only. There is no
   cross-device Ended history. The local/private overlay and separate, decided
   Collaborators projection retain their existing authority boundaries.
2. Assemble bounded registry page sets (#6129). Show sharing-off and held
   discovery distinctly from "no sessions"; a bounded snapshot is not the whole set.
3. Keep today's local Ended behavior. Automatically prune shared pins and positions
   only on a verified signed end from the owning machine; there is no relay Ended
   catalogue. Local eviction, omission or budget pressure cannot supply that evidence.
4. If registry and channel disagree beyond publication delay, show a visible
   "incomplete" state and never block switch-over on that disagreement. Identity,
   signature/roster verification and account-key cutover prerequisites still apply.
5. Seal titles in the encrypted account record. IDs and state remain plaintext;
   hosts never hold the account key. This is decided, not a proposed privacy option.

These decisions close the owner questions for D1. D2/D3 specify their representation
and acceptance cases; they do not reopen these choices or authorize sync activation.

[machines]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.App.Core/Machines.cs
[publisher]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Fleet/FleetPublisher.cs
[source]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host.Core/ISessionSource.cs
[registry]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Relay/RosterFields.cs
[hub-drop]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Relay/RelayHub.cs#L258
[hub]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Relay/RelayHub.cs
[pwa-order]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/pwa/js/session-order.js
[win-order]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.App.Core/SessionOrder.cs
[ui]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/docs/design/ui.md
[publication]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Fleet/FleetPublication.cs
[wiring]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Program.cs#L828-L830
[trust]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Fleet/FleetTrust.cs
[signing]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Fleet/FleetRecordSigning.cs
[reader]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Fleet/FleetList.cs
[local-reader]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/src/AgentBridge.Host/Fleet/RelayFleetRoster.Local.cs
[pwa-links]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/pwa/js/host-session.js
[pwa-reader]: https://github.com/danswett/agent-bridge/blob/f751b91c6075ccf49a9158d5bda0a1ae8530df59/pwa/js/fleet-registry-reader.js
[d2-publisher]: https://github.com/danswett/agent-bridge/blob/0399840e2651f3a632b4e0f6b9ea55f43f4f96e5/src/AgentBridge.Host/Fleet/FleetPublisher.cs
[d2-publication]: https://github.com/danswett/agent-bridge/blob/0399840e2651f3a632b4e0f6b9ea55f43f4f96e5/src/AgentBridge.Host/Fleet/FleetPublication.cs
[d2-fields]: https://github.com/danswett/agent-bridge/blob/0399840e2651f3a632b4e0f6b9ea55f43f4f96e5/src/AgentBridge.Relay/RosterFields.cs
[d2-js]: https://github.com/danswett/agent-bridge/blob/0399840e2651f3a632b4e0f6b9ea55f43f4f96e5/pwa/js/fleet-registry-reader.js
[d2-cs]: https://github.com/danswett/agent-bridge/blob/0399840e2651f3a632b4e0f6b9ea55f43f4f96e5/src/AgentBridge.Host/Fleet/FleetRegistryReader.cs
