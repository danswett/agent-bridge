# Roster view, shard and manifest vectors

Contract-only cut 2 of [the roster contract](../design/roster-contract.md#ordered-gap-closing-slices),
[issue 6126](https://github.com/danswett/agent-bridge/issues/6126).
Cut 1's [metadata groups and observations](fleet-registry-extension.md) remain
unchanged. Cut 2 added no capability advertisement, relay admission/store, stream,
publisher, consumer, authorization or deployment. The partial admission below is a subsequent cut.
A precursor to cut 3 ([issue 6127](https://github.com/danswett/agent-bridge/issues/6127)) admits pages
as whole signed records of one revision ([roster.md](roster.md) page sets); with the cut-3 carrier
below it admits byte-split field-group pages into a bounded incremental store ([issue 6463](https://github.com/danswett/agent-bridge/issues/6463)).

## Cut-3 envelope-first carrier

The relay now admits a bounded precursor on `registry-put`: the whole-record header
`v,machine,epoch,seq,at,truncated,page,pages,sig` plus `view,groups,manifest,shards`
instead of `sessions`. All members are required; legacy `sessions,total,launch,health`
cannot mix into it. The entire signed carrier must fit 16 KiB, including all shards;
four descriptors are a maximum, not a promise that four full shards fit.
The existing canonical whole-record signature covers the header and nested payload;
the relay requires canonical low-S DER signature framing, while device-key verification
remains a reader responsibility, as for legacy records. Hashes do not grant authority.

The authenticated connection still selects the account and publishing machine.
`scope` is opaque projection metadata, never a lookup key or authorization input;
this carrier creates no caller-chosen cross-account/projection access or continuation API.
Within a legacy page set, scope, generation, lossless revision, coverage, snapshot and
group count must agree; the view index/continuation must agree with `page,pages`.
`truncated` must be the inverse of `view.complete`; each admitted page certifies its
declared shards. Same-generation/scope revisions must rise independently of transport
sequence, including while staging and after expiry; recovery permits confirmation of
the same revision, not rollback. A shard watermark cannot be replaced by a legacy row.

This reuses the existing account/machine staging, not a second store. Staging is
incremental: pages are kept as they arrive and charged by their bytes, never allocated by
the advertised count, so a shard set has no fixed page count (legacy sets keep 32 pages).
Each account and machine has a hard cap of 3 MiB (32 x 96 KiB) for its arriving set,
alongside at most one committed set that passed the same cap. A page that would pass it is
refused with `backpressure`: arrived pages stay, nothing is trimmed or dropped to fit,
the committed set stays visible and the host must publish a smaller revision. One
account's machine never spends another's budget, even with the same machine ID.
A retained envelope is not an admitted cut-1 roster row.

**Cut 4 ([issue 6128](https://github.com/danswett/agent-bridge/issues/6128)).** A shard set
commits only whole: when its last page arrives the relay checks
[assembled group validity and full part/group coverage](#lossless-field-groups) (every
part once under one `parts`, the joined bytes strict UTF-8 JSON, and exactly `groups`
distinct groups when `view.complete`). Anything less refuses that put `bad-record`, commits
nothing and drops the arriving set, so the host can resend the revision whole. A reader
whose `hello.registry` says both `pages` and `shards` is a shard-aware reader: reads include
shard pages, and a committed set streams as one `registry-changed` frame per page, in page
order, on consecutive stream revisions under the account gate, so a set's coverage is contiguous
and of one view revision. A gap in stream revisions makes the reader resync from a baseline
read, and after a disconnect the baseline read returns the whole committed set. Every other
reader and subscriber is served the revision's signed legacy companion instead (`registryShardsV1`, see roster.md Shard companion), reads the machine offline when there is none, and only a subscriber with no companion to receive is refused with `update-needed`.
Minted projection cursors remain later work; the relay advertises the carrier as `registryShardsV1`,
which the host shard publisher (cut 5) requires; sharing defaults are unchanged. The unrestricted logical
contract and vectors below remain the target.

## View fence

Every manifest page and shard carries `view` (the design's `V`):

| Member | Required meaning |
|---|---|
| `scope` | Opaque server-bound account and authorized projection ID, `[A-Za-z0-9_-]{1,128}` as in cut 1; never a raw account ID, path or caller-chosen authority. |
| `generation` | Opaque stream generation ID with the same bound; distinct from signed-device-roster generation and role-holder epoch. |
| `revision` | Nonnegative signed 64-bit integer, decoded losslessly before canonical signature verification, never rounded through a JavaScript Number. |
| `complete` | Producer coverage of the exact requested scope at this revision, not every machine/account. False or absent cannot prove absence or capacity. |
| `page` | Closed `{snapshot,index,next?,complete}`: opaque snapshot ID, nonnegative signed 32-bit index, optional opaque continuation, and verified page coverage. Every ID, including `group`, has the scope ID's grammar/bound. |

These are NEW view-level counters, not cut 1's producer observation revisions or
group counts/amounts, whose 2^53-1 bounds remain unchanged. A future JS reader of
this projection requires lossless integer parsing before signature verification;
ordinary `JSON.parse` is insufficient. No legacy numeric range is widened.

Page indices start at zero and are contiguous. `next` is absent/null only on the
last page; it binds the same snapshot, scope, generation, revision and projection.
There is no fixed page-count, machine-size or session-count limit. Index/part
integers retain their declared representable range; implementations process pages
incrementally, never allocate by an untrusted advertised count.
The vectors use readable `page-N` cursor stand-ins, not a production cursor codec.
Account/projection/credential change or revocation invalidates every cached page
and continuation immediately. Subscribe-before-baseline and gap resync (cut 4) reuse the registry stream's watermark: changes that arrive before the baseline are buffered and replayed, and any skipped revision forces a fresh baseline.

## Lossless field groups

A page is closed `{view,groups,manifest,shards}`. `groups` is the snapshot's total
distinct field-group count (nonnegative signed 64-bit), repeated on every page.
Each group has a unique opaque `group` ID within the fenced snapshot. Its source
is the complete UTF-8 JSON bytes of one cut-1 field group, including its identity
and observation binding; splitting never removes fields or refreshes observations.
The worked payload `{"value":"x"}` is synthetic, not an admitted roster row.

`manifest` contains at most four closed descriptors:
`{group,part,parts,bytes,sha256}`. `part` is zero-based, `parts` is positive, both
signed 32-bit; `bytes` is 1..8192 decoded bytes and `sha256` is 64 lowercase hex
over exactly those bytes. `shards` contains the corresponding closed
`{view,group,part,data}` objects in manifest order; `data` is standard padded
base64 (canonical padding/bits, no whitespace). Each shard repeats the containing page's exact view fence.
The manifest envelope `{view,groups,manifest}` is independently record-sized.
Signing/admission and authenticated ordering remain cut 3, not hash authority.
Existing flat record `sig` is framing metadata, outside these closed payloads.

Split raw bytes, not JSON members or characters. A UTF-8 code point may cross a
boundary: concatenate all parts in ordinal order before strict UTF-8/JSON decoding.
Every ordinal from zero through `parts-1` must occur exactly once with the same
`parts`; groups may span arbitrarily many pages. Descriptor/shard mismatch,
duplicate/conflicting/missing parts, byte/hash mismatch, missing pages or mixed
fences cannot yield a complete view. The complete union must contain `groups`
distinct groups. An empty complete scope is one empty terminal page with zero groups.
`view.page.complete` certifies that page's declared shard coverage; it cannot
replace `view.complete` or full continuation/group coverage. Partial data may be
shown as unknown/incomplete, never as a successful negative lookup.

Keep the 16 KiB signed-record, 24 KiB registry-frame and 60,000-byte reply budgets.
These conservative vector bounds also fit the negotiated 96 KiB/128 KiB registry
caps in [roster.md](roster.md#negotiated-registry-caps); they do not require negotiation.
Measure final serialized envelopes; reject oversize rather than trimming groups.
Four descriptors/shards per page is a bound, not a minimum or a total roster cap.

## Host page assembler (cut 6)

[Issue 6121](https://github.com/danswett/agent-bridge/issues/6121): the host reads a machine's shard pages as one
immutable unit of one revision (`RelayFleetRoster.Shards.cs`). The registry cache assembles a set only from
pages sharing `epoch`, `seq`, `at`, `groups` and the view's `scope`, `generation`, `revision`, `complete` and
`page.snapshot`, in index order and with no fixed page count (the pending frame and byte bounds still apply).
A mixed set makes the reader resync. Assembly then requires every page to pass the carrier check at its own
index, the projection scope `fleet-roster` (scope fence) and, when the device roster is known, a signature
under the machine's serving host key (revocation fence: a revoked or unknown signer admits no page).
Every group must be whole and every session group a row that passes the relay's own legacy row checks (catalog members and values, a string `node` and `since`) before any row is shown. A shard revision is re-assembled on every publication, never reused by bytes, and a device-roster change republishes, so a later revocation removes rows the reader already showed. Any refusal leaves the machine with no rows and
incomplete, never a negative answer. Completeness is recorded per machine (`truncated`, from `view.complete`
and the group count) and per page (`PageComplete`), never fleet-wide. Session groups become rows and the
`launch` group the machine's launch offers; the `health` group is not yet read.

## Replay

[roster-views.json](vectors/roster-views.json) is a hand-maintained oracle with one
literal wire page, deterministic UTF-8 expansion recipes, and exact refusal reasons.
`RosterViewVectorTests` materializes bounded pages and checks byte-for-byte recovery,
oversized multibyte groups, 130 groups and a 257-page single group, empty coverage,
64-bit revisions, strict UTF-8/JSON and base64, ID/part bounds and false completeness.
The size oracle fills all ID/counter widths, reserves a flat 96-character signature,
and measures the established registry envelope plus reply and manifest overhead.
A four-full-shard recipe exercises the maximum page payload, not just small rows.
Its assembler is test-only: C# contract replay, not production admission proof.
PWA/Swift replay and worst-case signed-envelope admission remain later work.

## Host shard publisher (cut 5)

[Issue 6129](https://github.com/danswett/agent-bridge/issues/6129): when the relay flag is on, the host
publishes its roster on this carrier with no row or page cap (`FleetPublisher.Shards.cs`). Each
session row, and the launch offers and machine health, is one field group of its exact bytes
(`session-<SHA-256 of the full session ID>`, since row ids are not unique; `launch`; `health`), split into parts of at most 8 KiB and packed at most four to a
signed page of at most 16 KiB. Nothing is dropped to fit and no cap evicts a row, idle or not; a
session that ended is absent from the next revision. `view` is scope `fleet-roster`, the host
epoch as generation and the publication sequence as revision; `complete` is false (and
`truncated` true) only while an agent kind's discovery is held. Past the relay's 3 MiB
arriving-set budget the host publishes one empty incomplete page, never a trimmed view.

Each shard revision is preceded by its signed legacy companion (roster.md, Shard companion), so readers without `registry.shards` keep reading the machine. A host whose signer has no enrolled custody keeps the legacy publication: every signed page must pass the relay's envelope check first. Publishing stays dark (`relaySupportsShards: false`) until hosts read shard pages (cut 6,
[issue 6121](https://github.com/danswett/agent-bridge/issues/6121)); every other reader refuses them.
A relay that has held a shard revision refuses later legacy records from the same host epoch as
stale until the host reconnects (which drops its held revision), so turning the flag off again, or a host losing signing custody after it has published shards, refuses its legacy heartbeat until then. So a host that loses the carrier after putting a shard page on a connection ends that connection rather than fall back (`ShardFallbackReconnectException`), and the next connection publishes legacy records.
