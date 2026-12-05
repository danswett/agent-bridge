# Roster R2: remaining metadata transport

Status: proposed implementation plan, design only, for
[R2](https://github.com/danswett/agent-bridge/issues/4969), part of
[beta exit](https://github.com/danswett/agent-bridge/issues/4859).
Source snapshot: [730c8426968e561b801fdd264cf8df53460a06b4](https://github.com/danswett/agent-bridge/commit/730c8426968e561b801fdd264cf8df53460a06b4),
Dec 5, 2026 PT. No parser, producer, capability, projection, test, deployment or
runtime permission ships in this document.

The [anchor](roster-anchor.md) owns the broader roster plan; the
[R1 extension](../protocol/fleet-registry-extension.md) owns exact field shapes,
observation tuples, privacy and group limits. This companion does not redefine
them. The [consumer boundary](roster-consumer-boundary.md) owns later cutovers.
The remaining R2 work is strict admission and lossless internal preservation,
not building those producers or exposing their values to consumers.

## Existing work and missing work

The startup overlap read found
[role-only R2](https://github.com/danswett/agent-bridge/pull/5238) open at
`8786fe5cd87323e086c8f0d27b8023880f0360f2`. Its own description excludes
non-role enrichment, publisher and public projection work. Its custody includes
the role parser, relay admission/capability integration, host materialization,
failure handling and role size/transport tests. Do not recreate that cut or
edit its files concurrently. Follow-on implementation integrates only after
that work and its R1 prerequisite are available on the admitted base.

| Layer at the source snapshot | Built | Missing for remaining R2 |
|---|---|---|
| R1 contract | Closed session/machine groups and signed-size fixtures are documented. | A documented field is not an admitted field or a producer. |
| Relay admission | `RosterFields` rejects unknown/duplicate top-level and session members; `SessionRegistry` retains raw accepted records by account and machine. | Neither session `metadata` nor record `machineMetadata` is admitted on this main snapshot. Role-only work is in the open PR, not main. |
| Negotiated limits | `RegistryStreamProtocol` supplies record/frame ceilings and the connection record budget. | Group support must remain separate from a byte-cap advertisement; a large budget alone permits no new metadata. |
| Stream transport | `RelayRegistryCache` retains whole record objects, buffers changes during baseline, checks generation/contiguous revision and publishes immutable snapshots. | End-to-end regressions must prove every newly admitted group survives both paths and a clear never resurrects its previous value. |
| Host materialization | `RelayFleetRoster.Parse` builds legacy session/machine rows; local publication fences account, connection, generation and completion. | No remaining-group preservation in these rows; no negotiated public metadata projection. |
| Publisher | `FleetPublisher` uses negotiated budgets, legacy capability switches and fit-before-sign, but still limits to 64 rows and can trim. | No remaining-group publisher, sharing-consent composition or lossless enriched-publication acceptance. These are separately commissioned producer/projection cuts. |

The [negotiated caps](../protocol/roster.md#negotiated-registry-caps) and
[scale reconciliation](roster-scale.md) supersede the R1 size section's older
16 KiB/24 KiB-only density conclusion. Current ceilings are 96 KiB per signed
record and 128 KiB per registry frame; non-advertising relays retain the 16 KiB
record budget. There are still at most 64 sessions per record. Sharding is
deferred unless measured need returns above 64 sessions per machine.
The 60,000-byte local list-page limit remains independent.
Neither the cap raise nor a synthetic fit proves complete production publication.

## Which groups travel, beyond role

Only R1's existing groups become eligible, one explicitly supported group at a
time. The observation and its value travel together. R1 remains the normative
reference for exact encodings and maximum lengths.

| Group | Information to preserve | Boundary that admission cannot cross |
|---|---|---|
| Session name | Source of the existing friendly name: person, launcher or explicit import. | No workspace-title scraping, name inference, rename service or wider name disclosure. |
| Lifecycle | Policy class/reference and explicit protection, keep-alive and end-when-idle facts. | Unknown protection is not false; a policy label never permits ending. |
| Launch | Exact request, launcher kind and optional paired launcher/lead session and activation identities. | No partial execution pair, grant inheritance, guessed lead or successor substitution. |
| Assignment | Project/provider/repository references, bounded issue/PR refs and optional branch/head/worktree/status identifiers. | References are opaque bounded facts, not paths, commands, query-time fetch instructions or seat custody. |
| Queue | Pending depth and actual oldest enqueue time. | No message bodies; absent is not an empty queue or permission to resend. |
| Usage | Bounded measured provider/unit/window buckets, integer scale and explicit coverage. | No fabricated dollars, replicated allowance or conversion of unknown/partial coverage to complete spend. |
| Machine identity | Person-claimed machine role and observed host version. | Neither is launch admission, a placement verdict or device authority. |
| Machine load | Sampled CPU, cores and available/total memory. | No invented headroom, new load threshold or eligibility calculation. |
| Machine connectivity | Host/relay observations and original last-seen time. | Cannot override authenticated offline state or revive stale rows. |
| Machine counts | Working/waiting/idle/ending counts with explicit completeness. | An incomplete discovery revision never proves capacity or absence. |

Role remains the open role-only cut's responsibility. Class/seat/holder bindings,
custody, stop intents, completion, delivery receipts and request-recovery indices
in the broader inventory have no admitted R1 shape here. Do not accept them as
unknown extensions or infer them from assignment/role strings. They need their
own contract and verified producers; this plan grants no holder authority,
new grant or autonomous succession. The anchor still requires those shapes:
this remaining-group plan does not close R2 or issue 4969 while that contract
gap remains. Commission an R1 contract cut and subsequent R2 admission cut
for them rather than quietly narrowing the anchor's acceptance.

## Admission, bounds and provenance

Use one shared strict validator for relay ingress and host materialization,
extending the role-only groundwork instead of maintaining divergent schemas.
Reject the entire submitted record before committing its revision if a supported
group, observation or nested member is duplicate, unknown, wrongly typed,
out of range or over budget. Also reject extra tuple members, unused observation
entries, malformed execution pairs, unsupported groups and forbidden verified
host claims. No coercion, clamping, generic extension dictionary or partial
success. Diagnostics use existing bounded refusal reasons, never record text.

R1 limits remain 1,024 encoded bytes for session metadata and 512 for machine
metadata, including their keys and charged separators; observation tables remain
bounded to seven and four entries respectively. Charge actual encoded UTF-8,
including escaping and internal whitespace, not only decoded strings.
Carry forward the role-only escaped-key and aggregate-size safeguards.
Every individually valid combination must also fit these aggregate bounds.
Keep raw record, signed record, registry frame, buffered-baseline and list-page
limits independently enforced; do not expand any limit to admit a vector.

Host signatures cover all admitted members through the existing canonical
signing domain. They establish origin, not truth of a policy, assignment or role.
Host-origin observations cannot assert verified trust even by naming a
service/provider source. Independently verified service evidence is separate
work; do not let a relay rewrite a host-signed observation to add verification.
Internally retain unsigned or not-yet-verified metadata as unauthenticated;
a claimed observation source never supplies origin verification. R2 preserves
the existing signature checks, not a new verified-metadata read surface.
R8 must establish pinned-key origin verification and field provenance before
any new public decision projection. A valid host signature still cannot promote
an observation from untrusted to verified.
Keep original observation times/revisions through transport; neither heartbeat,
arrival, unrelated group update nor baseline replay renews them.

Consent and account/content/project/usage authorization gate publication and
later projection as R1 specifies. Admission alone must not serialize internally
retained values into legacy replies or logs. Keep new fields excluded from those
replies until the separately versioned authorized projection is implemented.
Revoked sharing and unavailable facts are unknown, never an empty known value.

## Baselines, deltas, clear and old readers

Keep the existing account-scoped, whole-machine replacement stream, not field
patches. Subscribe before collecting the baseline; apply buffered changes only
within the same generation and contiguous stream revision. Preserve the full
accepted signed record in both baseline and changed frames.
Replace its metadata atomically with the rest of that record: an omitted group
in the new record does not merge back from the previous record. Durable producer
CAS/clear revisions belong to the producer; R2 cannot synthesize a tombstone or
choose a winner between conflicting producers.

An invalid new record is not committed at relay ingress. If malformed data
reaches host materialization, use the role-only cut's explicit publication
invalidation/refusal path, for baseline and delta alike. Never leave a successful
mixed old/new view. A gap, reconnect, scope/account change or disconnect invalidates
the dependent capture; only a valid replacement baseline can recover it.
Existing stale/offline display retention is not fresh decision evidence.

Capability negotiation is connection-local. The envelope capability and each
applicable capability must both be supported; record/frame caps are an additional,
independent requirement. All four machine groups share the single
`rosterMetadataMachineV1` capability: partial machine support cannot advertise it.
Land validators first with their new capabilities OFF and writer ingress rejecting
unadvertised groups; unit fixtures may exercise validators directly.
Advertise only in the final activation slice, after strict validation, internal
preservation and stream acceptance for every field behind that capability.
New hosts omit unsupported groups
before signing, including on reconnect to an older relay; malformed/missing
advertisements do not enable enrichment. Unsupported omission must never be
reported as known empty.

Legacy local list/find replies retain their existing shape and gates. Negotiated
readers may retain newly accepted metadata internally, but R8 owns its public
authorized projection. Do not strip a member from a signed record to satisfy an
old peer: that invalidates the signature. An old transport reader that cannot
accept the complete record/frame gets the existing update-needed refusal, not
trimming or an oversized response. Metadata-tolerant old readers may ignore
unknown groups in their projection while retaining the complete signed object;
test that compatibility explicitly, rather than assuming every old parser does.
No compatibility path bypasses unknown-member rejection at writer ingress.

## Small implementation slices

These are proposed scopes, not concurrent ownership grants. Each estimate is
WHOLE additions plus deletions, including tests/docs/integration. Target at most
390, below the sensitive 400-line soft cap in
[the merge configuration](../../quality/merge-rule.yml); split again if the
actual diff cannot fit. Each cut stays independently testable without enabling
public consumers. A changed shared file must wait for its current owner's cut
to land, not be edited from their worktree.
The shared dispatcher below is `src/AgentBridge.Roster/RosterMetadataGroups.cs`;
relay integration means `src/AgentBridge.Relay/RosterFields.cs` and `RelayHub.cs`.
Reserve same-PR updates to `docs/protocol/fleet-registry-extension.md` in each
estimate, distinguishing implemented-but-unadvertised from admitted fields.
Implementations follow the merge configuration's required independent review;
relay/protocol cuts remain sensitive. Re-measure extraction costs after the
role-only prerequisite lands: moved lines count as deletions plus additions.

1. **Shared validator seam (250-350).** After role-only R2 lands, reuse its
   observation/budget validator; extract only what subsequent groups need.
   Files: `src/AgentBridge.Roster/RosterRoleMetadata.cs`, new
   `src/AgentBridge.Roster/RosterMetadataGroups.cs`, new
   `tests/AgentBridge.Transport.Tests/RegistryMetadataEnvelopeTests.cs`.
   Tests: role behavior unchanged; shared unknown/duplicate/observation,
   escaped-key, exact-limit and one-byte-over rejection.
   Overlap: directly depends on the role parser; no role semantics change.

2. **Name and lifecycle admission (250-380).** Files: new
   `src/AgentBridge.Roster/RosterMetadataIdentity.cs`, the shared group dispatcher,
   relay integration, new Transport
   `RegistryMetadataIdentityTests.cs`. Tests: name/source coupling, all lifecycle
   booleans, known versus unknown, illegal members/types, aggregate budget and
   unadvertised-ingress refusal. Capabilities remain OFF.
   Overlap: relay integration waits for role-only R2;
   friendly-name production remains with
   [R3a](https://github.com/danswett/agent-bridge/issues/4970).

3. **Launch admission (250-380).** Files: new Roster
   `RosterMetadataLaunch.cs`, shared dispatcher, relay admission/capability
   integration, new Transport `RegistryMetadataLaunchTests.cs`.
   Tests: person/agent cases, both execution pairs present/absent, partial pairs,
   malformed UUIDs, unknown observation, host verified claim and encoded bounds.
   Capability remains OFF; public ingress still refuses the group.
   Overlap: integrate after the preceding relay cut; no launcher/lead producer.

4. **Assignment admission (300-390).** Files: new Roster
   `RosterMetadataAssignment.cs`, shared dispatcher, relay integration, new
   Transport `RegistryMetadataAssignmentTests.cs`.
   Tests: bounded refs, PR-only heads, canonical branch segments, opaque IDs,
   wrong types, excess arrays, unknowns and combined metadata overflow.
   Capability remains OFF; public ingress still refuses the group.
   Overlap: same serialized relay seam; no provider fetch, custody or worktree scan.

5. **Queue admission (220-340).** Files: new Roster
   `RosterMetadataQueue.cs`, shared dispatcher, relay integration, new Transport
   `RegistryMetadataQueueTests.cs`. Tests: zero/null and nonzero/time coupling,
   oldest time after observation, count bounds, unknown versus zero and
   unadvertised-ingress refusal. Capability remains OFF.
   Overlap: no scheduler/journal producer or delivery policy.

6. **Usage admission (300-390).** Files: new Roster
   `RosterMetadataUsage.cs`, shared dispatcher, relay integration, new Transport
   `RegistryMetadataUsageTests.cs`. Tests: unit/scale/integer bounds, excess
   buckets, coverage/quality combinations, unknown-null and forbidden verified
   host claims. Capability remains OFF; public ingress still refuses the group.
   Overlap: no metering, pricing or provider allowance producer.

7. **Machine identity and load admission (280-390).** Files: new Roster
   `RosterMachineMetadata.cs`, relay integration, new Transport
   `RegistryMachineIdentityTests.cs`. Tests: role/version, CPU/core/memory bounds,
   available not greater than total, observation references and 512-byte boundary.
   Prepare the `machineMetadata` allow-list entry behind the OFF machine capability;
   public ingress still refuses it while that capability is OFF.
   Overlap: no machine-name, load probe or placement work; relay seam remains serial.

8. **Machine connectivity and counts admission (250-380).** Files: the machine
   helper and relay integration, new Transport `RegistryMachineCountsTests.cs`.
   Tests: booleans/time, counts/complete, unknown versus zero, mixed observations
   and aggregate overflow. Machine capability remains OFF.
   Overlap: no presence/liveness override or capacity rule.

9. **Internal materialization (300-390).** After accepted groups exist, files:
   `src/AgentBridge.Host/Fleet/FleetList.cs`, `RelayFleetRoster.Local.cs`, new Host
   `FleetMetadataMaterializationTests.cs`. Preserve session and machine metadata
   in immutable internal rows with legacy serialization exclusion.
   Tests: all groups round-trip, baseline/delta malformed data explicitly refuses,
   recovery, legacy JSON unchanged, account/completion fences.
   Overlap: extend role-only preservation/error handling after it and the
   exact-ID publication-index cut land; do not change the index/custom reader path.
   R8 still owns public reads; unsigned metadata stays unauthenticated.

10. **Stream replacement acceptance (280-390).** Files: existing Transport
    `RelayRegistryCacheTests.cs`, new `RegistryMetadataStreamTests.cs`, new Host
    `FleetMetadataStreamTests.cs`; change `RelayRegistryCache.cs` only if a
    regression demonstrates a record-replacement bug.
    Tests: all groups baseline/change, remove/unknown/clear without resurrection,
    buffered changes, generation/revision gaps, reconnect/account switch,
    tampering fails `FleetRecordSigning.Verify`, old-peer omission/update-needed
    and exact negotiated     record/frame limits. Construct synthetic records/ready messages through
    existing offline reader/stream test seams while production advertisements
    remain OFF; positive public-ingress acceptance waits for slice 11.
    No configuration/environment/runtime override may activate a group for tests.
    Overlap: extend existing stream tests, not a new stream,
    union reducer, role discovery index or end-to-end load harness.

11. **Advertise completed capabilities (180-300).** Files:
    `src/AgentBridge.Protocol/RegistryStreamProtocol.cs`, relay integration, existing
    Transport `RegistryNegotiationTests.cs` and `RegistryCapTests.cs`.
    Retain existing role/envelope support; enable only fully implemented remaining
    group advertisements after slices 1-10, the machine capability only with all
    four groups. Never disable the role-only cut's existing advertisement.
    Tests: actual ready advertisement, direct accepted ingress and full
    baseline/delta round-trip, old relay/reader refusal or omission, reconnect,
    and unsupported-group rejection. Recheck signed 64-row fixtures against the
    current negotiated budget, including maximum aggregate metadata and permitted
    legacy fields, signature/frame overhead and independent list-page limits.
    A commissioned combination that cannot fit blocks its publication/cutover,
    never justifies trimming. Advertising parser support is not a producer rollout
    or permission to expose a record through an oversized local page.
    Overlap: this alone owns new group capability activation; no producer switch.

Signed synthetic records use ephemeral test keys, never an installed signer,
live host, real profile or provider. Focused fixtures are not scale/runtime proof.
These slices finish only when every listed group has strict admission and
internal baseline/delta round-trip coverage. The broader missing-shape contract
above remains an explicit R2 completion dependency. Publisher, consent composition,
R8 disclosure, role routing and consumer retirement remain explicitly missing;
they cannot be declared complete merely because transport tests pass.
