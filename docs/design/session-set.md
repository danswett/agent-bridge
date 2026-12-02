# Session set from the relay account registry (roaming D1)

Design only, for https://github.com/danswett/agent-bridge/issues/759.
Owner direction, Dec 2, 2026, 09:21 PT: the relay account registry supplies the session
set; one sealed, revisioned account record supplies order, pins, groups, names and
membership. Clients cache it and queue edits; CAS conflicts re-read/rebase with the
existing merge function. Collapse stays device-local; hosts never hold the account key.
See [roaming order](session-order-roaming.md) for arrangement limits and merge rules.
This does not approve that document's proposed CHANGE C1-C6.

**Not an implementation or rollout grant.** Sync and this cutover stay OFF/dark until
signed-roster enforcement and authenticated account-key epoch cutover are complete.
Coverage, identity and verification gaps below also block a complete-set claim.
Existing channel-backed lists remain unchanged until those dependencies are met.

## 1. What main actually supplies

Evidence baseline: main commit `f751b91c6075ccf49a9158d5bda0a1ae8530df59`.
Registry stream PRs https://github.com/danswett/agent-bridge/pull/4814 and
https://github.com/danswett/agent-bridge/pull/4842 were both merged at inspection.
Their revisioned stream is not a durable, complete or universally verified catalogue.

| Visible population | Covered by today's account registry? | Evidence |
|---|---|---|
| Local Windows sessions, including while signed out or sharing off | Only the subset the local host publishes while connected/sharing; the local pipe itself does not need the registry | [Machines.cs:7-20][machines], [FleetPublisher.cs:34-40][publisher] |
| Other machines of this account | Live, publishable rows only; not necessarily every row a channel lists | [FleetPublisher.cs:38-103][publisher], [ISessionSource.cs:6-19][source] |
| Offline machines and previously observed rows | No durable session inventory; relay records are in memory, disappear on disconnect/restart, and become offline after 60 seconds without a heartbeat | [RosterFields.cs:110-173][registry], [RelayHub.cs:258][hub-drop] |
| Ended rows visible in clients | No: the publisher reads live sessions. Both clients retain up to 20 Ended rows in memory, not a roaming history | [session-order.js:11-12,32,358-388][pwa-order], [SessionOrder.cs:35-48,361-370][win-order] |
| Another account's shared host/sessions | No: registry reads/fanout are own-account only. Current discovery follows its account; the decided Collaborators section uses separate link-grant projections, not this registry | [RelayHub.cs:453-525][hub], [Machines.cs:124-138][machines], [ui.md:723-729,2518-2565][ui] |

Bounds matter even with every host online. Publication skips unusable node IDs, selects
at most 64 sessions per machine by latest status change, and drops more rows to fit a
16 KiB completed record, setting `truncated`/`total`. A discovery hold suppresses
publication; sharing off publishes an empty set. Neither an empty set nor
`truncated=false` proves the host's discovery is complete. Names are fleet labels,
not the channel's full title/workspace metadata. Full `sessionId` is negotiated and
may be absent; a short node ID is not a collision-free arrangement key.
Evidence: [FleetPublisher.cs:34-103][publisher].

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
   remote live set from accepted registry snapshots. Apply the sealed arrangement
   afterward; an arrangement entry alone never creates a live row or authorizes a
   connection. Channels supply detail, transcript, capabilities and fresh action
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
   an explicit compatibility/incomplete reason. Keep the existing UI until supported
   publishers and an alias-migration rule prevent lost or duplicate rows.
4. **Disagreement is not deletion.** A verified registry row remains listed if its
   channel is unavailable, marked with detail unavailable/offline as appropriate.
   A channel-only remote row is not silently unioned into the account set: expose an
   incomplete/awaiting-publication condition and block final cutover if it would hide
   supported sessions. Preserve cached arrangement and an already-open detail view;
   the channel can still report that an execution ended, but cannot create registry
   membership. A newer registry status never answers or clears a channel question.
5. **Local Windows overlay is separate.** Keep local-pipe discovery working without
   relay sign-in or publication. Label its provenance, deduplicate only with the
   proven full binding, and never upload its rows merely because they are displayed.
   Sharing-off stays private. This overlay is not a second remote set authority.
6. **No omission inference.** Truncation, discovery hold, absent/expired record, gap,
   disconnect and unknown hosts mean incomplete/offline, not ended or forgotten.
   Do not feed registry omissions into the clients' complete-channel-snapshot removal,
   pin pruning or 30-day group-membership aging. The current wire shape cannot prove
   every such case; a complete-enumeration/terminal-evidence contract is a dependency,
   not an inferred new field in this design.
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

Keep the existing **device-local, in-memory, newest 20 Ended rows** until an owner
chooses otherwise: rows age out by eviction, page/app lifetime and account clearing,
not a new invented TTL. Only trusted, positive end evidence may classify a registry
row as ended; absence alone cannot. A new device cannot reconstruct previously ended
rows from today's registry or from pins. Cross-device ended-session parity therefore
remains an explicit coverage gap, not an acceptance claim for D1.

The roaming-order design budgets arrangement storage at 500 rows,
32 groups, 64 KiB; tombstones older than 30 days are reclaimed first, then ended rows
oldest first, otherwise "Not fully synced" with local-only overflow. Existing
30-day unlisted group aging needs a proven complete observation, not an offline
timer or truncated registry baseline. Ended display eviction is not authority to
delete a pin/group register or invent a remote end event.

That is not today's local implementation: both order stores cap remembered keys at
300 and trim non-visible keys; `Ended`/`#ended1` immediately remove pins/positions,
and `Synced`/`synced` prune absent channel rows. See
[session-order.js:31,262-268,329-333,358-384][pwa-order] and
[SessionOrder.cs:47,248-255,361-384][win-order].
Before shared writes, keep these automatic paths local-only or gate them on the
agreed end/completeness policy; never export their incidental pruning as account-wide
tombstones. Reconcile 300 with the 500-row/byte budget without deleting offline
placements. An authenticated shared ended classification and its retention are
unresolved; D2/D3 must settle representation before shared ended-first reclamation
can run. The current sealed arrangement alone is not terminal evidence.

## 4. Privacy and authority boundaries

The registry is **not sealed end to end**: the relay learns account/machine linkage,
published short/full IDs, fleet labels, roles, state/timing, and negotiated bounded
owner/PR/finished and attention evidence; it also observes traffic, counts and
presence. Do not copy transcript, prompt/approval text, workspace paths or local-only
titles into it to fill detail gaps ([FleetPublisher.cs:50-73][publisher]).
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

## 5. Ordered follow-up slices

Estimates are WHOLE additions + deletions per PR, not approved scope. Every slice
stays at or below 400; split further rather than waive the cap. Sensitivity is a
planning assessment; the fresh-main merge-rule evaluator remains authoritative.
All implementation is dark until the prerequisites above; no slice enables sync.

| Order | Files / bounded work | WHOLE estimate | Sensitive / dependencies |
|---|---|---|---|
| D2 | `docs/design/session-set.md`: settle questions below, identity/alias and shared-deletion rules, shared C# reader placement, acceptance cases | 100-220 | Design; evaluator decides / owner answers |
| D3 | Existing `docs/protocol/fleet-registry-extension.md` plus focused new fixtures: completeness, identity and terminal-evidence contract; no activation | 200-350 | Yes / D2; split contract extensions if needed |
| D4a | Host fleet `FleetPublisher.cs`, `FleetPublication.cs`, relay `RosterFields.cs`, focused publisher/relay tests: agreed identity/completeness/end evidence only | 250-390 | Yes / D3; durable history needs separate approved work |
| D4b | `pwa/js/fleet-registry-reader.js`, focused existing verifier tests: strict allow-list for agreed schema, identity, signature/roster/replay admission | 220-380 | Yes / D3; no unsigned fallback; independently pinned roster |
| D4c | Move/extend `src/AgentBridge.Host/Fleet/FleetRegistryReader.cs` into the shared library chosen in D2, update host/client references and focused reader tests: C# verification matching D4b, not a second replay implementation | 250-390 | Yes / D3; signed-roster enforcement; follow Windows adoption's shared-reader rule |
| D5a | `pwa/js/relay.js`, focused transport tests: account/connection-owned registry subscription and gap invalidation | 220-380 | Yes / D4a-D4b; no per-row polling |
| D5b | `src/AgentBridge.App.Core/Machines.cs`, focused link tests: consume the existing Transport registry stream through D4c and invalidate on scope changes | 220-380 | Yes / D4a-D4c; no UI switch |
| D5c | `pwa/js/host-session.js`, new pure session-set projection module and focused tests: registry set/cache vs detail channels | 220-380 | Trust-sensitive / D5a; no UI switch |
| D5d | `src/AgentBridge.App.Core/Machines.cs`, new pure projection type and focused tests: matching projection, local overlay and alias migration | 220-380 | Trust-sensitive / D5b; same acceptance cases as D5c |
| D6a | `pwa/js/session-order.js`, `src/AgentBridge.App.Core/SessionOrder.cs`, focused tests: guard end/snapshot/300-key pruning before shared writes; one client per PR | 180-360 each | Trust-sensitive / D2-D3, D5c-D5d; preserve merge; no incidental shared tombstones |
| D6b | PWA/Windows list bindings and focused UI tests, one client per PR: provenance/offline/compatibility states and guarded selection; exact files fixed after D5 | 220-380 each | Trust-sensitive / D6a, full-ID migration, account-key epoch cutover; activation requires separate verified gate evidence |

## 6. Open questions for the owner

1. Does "same session set" require cross-device Ended history as well as own-account
   live rows and the explicit local overlay? The decided Collaborators projection
   remains separate, not a population added to the own-account registry.
2. Must every discoverable session be enumerable beyond 64 rows/16 KiB, and must
   sharing-off/held discovery be distinguishable from no sessions? Choose the intended
   coverage before D3 specifies pagination/completeness and disclosure changes.
3. What offline client retention/budget and Ended history lifetime are desired?
   Persisting ended IDs/titles, terminal evidence or a relay catalogue changes privacy;
   no such persistence is selected here. Existing local Ended behavior is the default.
   Which authenticated terminal evidence may prune shared pins/positions or reclaim
   ended rows, and how should that classification be represented across devices?
4. If registry and channel disagree for longer than publication delay, is a visible
   incomplete state acceptable, or must the account-list cutover remain blocked?
   Legacy peers without full IDs/verification cannot safely supply the new authority.
5. Is the current plaintext registry metadata acceptable for the whole personal
   session set? Any reduced publication or additional metadata needs an explicit
   privacy choice; the arrangement's encryption does not answer this.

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
