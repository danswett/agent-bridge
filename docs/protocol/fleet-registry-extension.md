# Session registry process starts and totals

Extension to [the session registry](roster.md#session-registry-each-machines-sessions),
S-N2b of [the registry design](../design/fleet-session-registry.md).

Session entries may include `startedAt`: a host-observed process start in exactly
`YYYY-MM-DDTHH:mm:ssZ` form, UTC whole seconds. Omit unknown starts; explicit null,
offsets, fractions and non-calendar values are refused. Legacy entries without it
remain accepted. No other session field becomes allowed.

An optional `total` is accepted only with `truncated: true` and must be an integer
strictly greater than the number of published sessions, not necessarily greater
than 64. Byte fitting may publish 59 of 64 usable sessions, for example.
The relay's row count is byte-bounded; negotiated limits are now 96 KiB per record and
128 KiB per registry frame ([negotiation](roster.md#negotiated-registry-caps));
hosts retain exactly 16 KiB against non-advertising relays.
Acceptance does not establish verification, enable name selection or authorize deployment.

## R1 additive metadata contract (not admitted)

This section specifies [R1](https://github.com/danswett/agent-bridge/issues/4968),
following [the accepted anchor](https://github.com/danswett/agent-bridge/blob/d6d046ca10b2e12139ee65d77bc32cb62c17a044/docs/design/roster-anchor.md#2-one-projection-explicit-producers)
and [the consumer inventory](../design/roster-contract.md). It is a proposed wire
contract and test-only size proof, NOT relay/parser/publisher admission, deployment,
consumer cutover or completion of the inventory. R2 owns strict admission.
Display role and canonical role ID are descriptive only, as clarified
[Dec 2](https://github.com/danswett/agent-bridge/issues/4968#issuecomment-7362554373).
Holder authority/claims, per-role uniqueness/load enforcement, grants, autonomous
succession and custody routing remain reserved/paused: no fields or vectors here.
Names never infer roles. Legacy `sessionRole` and composer `provenance` retain
their exact meanings; `sessionRoleTrust:"untrusted"` is never promoted.

### Encoding, observations and rejection

Optional session `metadata` and record-level `machineMetadata` are closed JSON
objects. Every member is a group below or `o`, a nonempty observation table of
at most 7 entries (session) / 4 (machine). Each group is exactly `[index,value]`;
index is an integer 0..6 / 0..3 referencing an existing `o` entry. This compact
encoding maps to the logical field names below, not a second consumer model.
An observation is exactly `[revision,observedAt,source,trust,quality]`:

| Member | Exact type and bound |
|---|---|
| revision | Integer 0..9007199254740991, durable producer group revision, not heartbeat count or authority. |
| observedAt | UTC calendar instant, exactly `YYYY-MM-DDTHH:mm:ssZ` (20 ASCII bytes). |
| source | `launcher-claim`, `person-claim`, `host-observed`, `session-claim`, `service-verified`, or `provider-verified`. Names the asserter, not the transport. |
| trust | `untrusted` or `verified`. Same-user-writable inputs, including local launch records, are always untrusted even when host-signed. |
| quality | `known`, `unknown`, or `partial`. Unknown requires null value; known requires the full typed value. Partial permits only usage with explicitly partial coverage. |

Only independently authenticated service/provider evidence at the referenced
revision can be verified; a source string or host signature cannot establish it.
`launcher-claim`, `person-claim`, `host-observed` and `session-claim` MUST be `untrusted`.
`session-claim` is what a session said about itself (its own `fleet.assign`, #9727):
neither a launcher's nor a person's word, nor a host measurement. It is admitted
for `assignment` only, ranks below `launcher-claim` when sources mix, and never
authorizes, routes, grants or names; readers show it as self-reported.
Host-origin records MUST reject `verified`, regardless of their claimed source.
Only authenticated service/provider projections may set `verified`, and only
after independently establishing revision-bound evidence outside the host record;
readers must re-establish that provenance, never trust the bit. No verifier ships here.
Host-observed describes measurement, not person authority. A group with mixed
sources must use its least-trusted claim classification; no stronger member
promotes the rest. Share an observation only for groups actually measured together
with identical revision/source/trust/quality. Otherwise use separate entries.
Do not renew a measurement on heartbeat or unrelated metadata changes.

All strings are JSON strings, no implicit coercion; lengths below count decoded
ASCII bytes. `id` is a typed opaque reference matching `[A-Za-z0-9_-]{1,128}`,
never a path, URL, account identity or dereferenceable permission. `uuid` is a
lowercase hyphenated UUID; `roleId` additionally requires v4. `sha` is 40 or 64
lowercase hex. Counts/amounts are integers 0..9007199254740991 unless narrowed
below; booleans are JSON booleans. Null is allowed only where explicitly stated.
No floats, exponent notation, numeric strings, duplicate members (at any depth),
unknown members, extra tuple elements, unused observation entries, invalid IDs,
wrong types or out-of-range values. Reject the WHOLE record, never trim, clamp,
coerce, truncate an array or silently remove a required group.

New session groups, including the `metadata` key, colon and object, share **1024
encoded UTF-8 bytes**; new machine fields similarly share **512 bytes** including
`machineMetadata`. Count the actual compact wire JSON, including escaping, keys,
commas within the object and observation table; the comma before the key is also
charged. Individual field maxima are not jointly guaranteed to fit: reject any
combination exceeding the aggregate bound. The typical-row target is <=256 new
bytes, not permission to drop data. Record/signature/frame/page budgets below
apply independently. No secrets, credentials, paths, prompts, tool arguments,
questions, replies, message previews or transcript text in ANY field, including IDs.

### Session groups

Every listed payload object is closed; all members shown are required unless `?`.
These are complete groups; unsupported/gated omission is not a known empty value.
`A` means existing same-account metadata authorization AND new explicit sharing
consent (default OFF, including relay-visible disclosure); `C` adds
`include:"content"`; `P` adds project-read scope for every contributing reference;
`U` is A plus existing usage authorization and project scope where attributed.
Gates apply to the observation and value together, per field as listed:

| Group | Exact payload fields and bounds | Source; gate |
|---|---|---|
| name | `{source,cleared?}`; source=`person`/`launcher`/`import`. Describes the existing top-level `name` (1..64 host-permitted ASCII characters); known requires that name. Person override wins until explicitly cleared. A clear is `{source:"person",cleared:true}` under a `person-claim` observation on a row with no `name`: the person's tombstone at that group revision, so a reconnect or an older revision cannot restore the name. `cleared` is only ever `true`. Until R3b's shared service, a host produces it from its own name store (#4971 R3b-2): `fleet-names.json` stays as it was, and a sidecar `fleet-name-sources.json` records who set each name, or a person's clear, at a monotonic revision (the observation's). A name is described only while the two files agree, so a name from before the sidecar, an older host's rename or a title fallback gets no group, and an unusable sidecar describes none. A recorded source, even after a restart, keeps a later launcher name off the row. Held, like launch and assignment, until #8996. | Committed name producer; name and source C. Import is explicit, never workspace scraping. |
| displayRole | `{role,roleId?}`; role=`lead`/`builder`/`reviewer`/`helper`/`manual`; roleId=canonical v4 uuid. Maximum role word is `reviewer` (8). No holder/binding/class/custody fields. | Person or launcher claim; role A, roleId C. Omit roleId independently when gated or unproven; do not infer absence/continuity. |
| lifecycle | `{class,policyRef,protected,keepAlive,endWhenIdle}`; class=`persistent`/`reviewer-once`/`builder-assignment`/`manual`; policyRef=id; remaining fields bool. | Approved policy reference plus launcher claim; A. Unknown protection never means false. No stop permission. |
| launch | `{requestId,launcherKind,launcherSessionId?,launcherActivationId?,leadSessionId?,leadActivationId?}`; IDs uuid; launcherKind=`person`/`agent`. Agent launcher and lead pairs are each both present or both absent; person forbids the launcher pair. Partial pairs reject the whole record. Only a provenance-verified session/activation pair identifies an execution; a session ID alone does not. | Committed host launch provenance; all C. Not composer provenance, grants or successor proof. |
| assignment | `{project,provider,repository,refs,branch?,head?,worktreeId?,statusRef?}`; project/worktreeId/statusRef=id; repository=id, or an `owner/name` label of exactly two 1-100 character `[A-Za-z0-9_.-]` segments, neither starting with `.`, 128 characters at most in all (never a path or URL); provider=`github`/`ado`/`other`; refs=0..4 `{kind,id,head?}`; kind=`issue`/`pr`; id=opaque provider reference; head=sha only for PR. branch=1..128 ASCII `[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*`, no `.`/`..` segments; a branch label, never a filesystem path or executable ref; head=sha. | Durable committed non-seat work claim/provider adapter, or the session's own `session-claim`; all C+P. References never authorize side reads to decide session facts. No assignee-seat/custody meaning. |
| queue | `{depth,oldestAt}`; depth integer 0..2147483647; oldestAt=time or null. Null iff depth=0; nonempty queue requires actual oldest enqueue time <= observation. Counts cover every pending lane once. | Recipient scheduler/journal after commit; A. Derive age at read time; no message content. |
| usage | `{buckets,coverage}`; buckets=0..4 `{provider,unit,used,scale,windowId}`; provider/windowId=id; unit=`tokens`/`credits`; used=bounded integer; scale integer 0..9, amount=used/10^scale; coverage=`complete`/`partial`/`unknown`. Unknown observation has null payload, not buckets=[]. | Measured native attribution/checkpoint producer; all U. Per-execution totals, not replicated account allowance or inferred dollars. |

Group omission, unsupported capability, denied scope or revoked sharing is unknown,
not zero/no work/false/finished or permission. Explicit known empty refs/buckets
requires affirmative complete coverage. Unknown usage coverage is not known spend.
Assignment references may not leak through otherwise ungated counts or observations.
For displayRole, remove only roleId and its stronger provenance when C is denied;
if one observation cannot faithfully describe the remaining role, omit that group.
Never widen legacy name/owner/PR gates through this extension.

Top-level `displayRole` and its `rosterDisplayRole` capability remain unchanged
legacy fields. Read `metadata.displayRole` only after negotiating
`rosterMetadataDisplayRoleV1`; never project `manual` into the legacy field.
If both roles are present and differ, a negotiated reader treats the role as
unknown/conflicting, never chooses one or infers from a name. Producers SHOULD
send equal values or omit one.

Name/displayRole/lifecycle/launch/assignment observations expire after 60 seconds
without revalidation of the backing revision, immediately on revocation or execution
change. Queue expires after 3 seconds; usage after 5 minutes.
Before an earlier provider validity deadline, producers MUST publish a new durable
usage revision with unknown quality/null payload, never wait until after that deadline.
Machine identity/policy expires at 60 seconds, sampled load at 30 seconds,
connectivity/counts at 60 seconds. Re-observe queue at most 2 seconds apart when
needed, load at most 10 seconds, usage and other active facts at most 20 seconds;
also re-observe usage on measurement/checkpoint change. Disconnect, stream gap, scope/generation change,
future timestamp or unverifiable clock makes affected data stale/unknown at once.
Queue refresh must occur immediately before each fixed 75 ms non-sliding coalesced emission,
not wait another 2 seconds after measurement. Account for whole-second timestamp
rounding and transit age against the original 3-second deadline; do not renew at receipt.
Stale values may be displayed with age/source, never qualify an effect; do not
reconstruct missing facts from files, ledgers, HA or transcripts.

### Machine groups

The same `[index,value]` representation and observations apply. Groups with mixed
producer revisions/sources must remain separate; no machine display-name joins.

| Group | Exact closed payload | Source; per-field gate |
|---|---|---|
| identity | `{role,hostVersion}`; role=`general`/`agents`/`coordinators`/`ci-only`/`control-plane`; hostVersion=1..64 ASCII `[A-Za-z0-9_.+-]`. | Person role claim and host version observation, least trust; A. No placement/launch right from the tag. |
| load | `{cpuPercent,cores,availableMemoryMiB,totalMemoryMiB}`; cpuPercent integer 0..100; cores integer 1..65535; memory bounded integers, available<=total. | Host sample; A. CPU is measured, not an eligibility verdict; no rounding up unknown headroom. |
| connectivity | `{hostOnline,relayOnline,lastSeen}`; booleans and time <= observation. Existing relay presence remains authoritative for its own liveness. | Authenticated relay/host observations, least trust; A. Metadata cannot override offline/stale. |
| counts | `{working,waiting,idle,ending,complete}`; counts integer 0..2147483647, complete bool. Counts require a complete discovery revision; incomplete is unknown for capacity. | Host discovery; A. No runner names, jobs, logs or credentials. |

### Negotiation, updates and rollout gate

New capability `rosterMetadataV1` advertises the envelope; separate
`rosterMetadataNameV1`, `rosterMetadataDisplayRoleV1`,
`rosterMetadataLifecycleV1`, `rosterMetadataLaunchV1`,
`rosterMetadataAssignmentV1`, `rosterMetadataQueueV1`,
`rosterMetadataUsageV1`, `rosterMetadataMachineV1` advertise group support.
Publish only the intersection advertised by `ready.capabilities` on THIS
connection, with explicit producer sharing consent. Missing/malformed/unknown
capabilities omit unsupported groups. The relay advertises every group (#4969 R2);
no producer publishes them until reader negotiation and relay-side omission land (#8996).
A signed record with metadata signs `sig` over its base (no session `metadata`,
`machineMetadata` or `msig`) and `msig` over the whole record under
`agent-bridge fleet registry metadata v1`; readers list the groups they take whole
in `hello.registry.metadata` ([roster.md](roster.md)).
Legacy `rosterSessionRole`, `rosterEvidence`, `rosterSessionId` stay independent;
`rosterDisplayRole` retains the coexistence rule above.
Readers must explicitly negotiate the same version/group projection before
requesting it; legacy requests/replies stay unchanged. Authorization still gates
each group/member. Never expose an observation for a wholly gated group.
Relay-first rollout, then producers, then readers; R2 must prove all rejections.

Use the existing whole-record stream replacement and `(epoch,seq,at)` ordering,
fixed 75 ms non-sliding coalescing/20-second heartbeat/60-second liveness. Clearing/updates use
durable group CAS revisions/tombstones, never merge an omitted old value back.
Subscribe-before-baseline, contiguous same-generation revisions and immutable
scope/content/project/usage-fenced snapshots remain required. Queries perform
no producer I/O. Roster origin verification is not truth or action authorization.

### Signed-size proof and supported density

`FleetMetadataSizeTests` builds synthetic vectors and signs with the existing
`FleetRecordSigning.Sign` using ephemeral P-256 test keys, then verifies them.
It reserves 96 base64url signature characters (maximum DER envelope), measures
compact UTF-8 including wrapper overhead, and never invokes the dropping publisher.
The vectors include maximum names and maximum display-role word/UUID on every
enriched row, all seven groups, and all four machine groups.
The representative launch includes its launcher session/activation pair; its
optional lead pair is absent, not a partially known execution.
A separate legacy 64-row vector has no additive groups, by definition; a legacy-plus-role vector
also measures the explicitly requested maximum-role overhead at that density.
The [committed size vectors](vectors/fleet-metadata-size.json) are checked against
fresh signatures on every run; no private key or host data is persisted.
The page bound repeats a full signed record inside the machine summary in addition
to enriched projected rows, with maximum-width paging counters/cursor. It is a
conservative one-machine sizing envelope, not an admitted future list DTO.

| Vector | Rows | Signed record bound | Registry frame bound | Conservative page bound |
|---|---:|---:|---:|---:|
| Representative, all groups | 32 | 37,289 | 37,589 | 80,836 |
| Supported representative density | 13 | 15,572 | 15,872 | 33,583 |
| One beyond supported density | 14 | 16,715 | 17,015 | 36,070 |
| Legacy maximum names, no new fields | 64 | 12,283 | 12,583 | 37,718 |
| Legacy plus maximum display role/ID | 64 | 23,099 | 23,399 | 59,350 |
| Maximum new budgets, all groups | 1 | 1,975 | 2,275 | 3,927 |

Supported density is **13 representative enriched rows**, not 32 or 64. Each uses
955 new session bytes and 462 new machine bytes; the worst new-budget row fills
1024/512 exactly. Maximum legacy names are 64 host-permitted ASCII characters.
These are not a worst case over every optional legacy field or every permitted
R1 combination. A typical role-only addition is 169 bytes (<=256 target); complete
all-group enrichment misses that target and the required density. This shortfall
is blocking evidence, not permission to drop a required group to advertise fit.
The 16 KiB signed record, 24 KiB registry frame and 60,000-byte
list page are UNCHANGED; the relay no longer caps a record at 64 sessions, and
admits signed page sets instead (#6127, [roster.md](roster.md)). A frame/page cannot recover unpublished rows.
Any commissioned density exceeding the measured supported density with all its
required groups blocks production admission/consumer cutover. Negative oversize
vectors preserve every row/group and assert the shortfall, never certify a
truncated record. Lossless negotiated sharding is separate work in the epic.
