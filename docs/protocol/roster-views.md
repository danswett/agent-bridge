# Roster view, shard and manifest vectors

Contract-only cut 2 of [the roster contract](../design/roster-contract.md#ordered-gap-closing-slices),
[issue 6126](https://github.com/danswett/agent-bridge/issues/6126).
Cut 1's [metadata groups and observations](fleet-registry-extension.md) remain
unchanged. This adds no capability advertisement, relay admission/store, stream,
publisher, consumer, authorization or deployment. Those are subsequent cuts.
A precursor to cut 3 ([issue 6127](https://github.com/danswett/agent-bridge/issues/6127)) admits pages
as whole signed records of one revision ([roster.md](roster.md) page sets); it does not yet admit
this byte-split field-group manifest, tracked in [issue 6463](https://github.com/danswett/agent-bridge/issues/6463).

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
and continuation immediately. Subscribe-before-baseline and gap resync are cut 4.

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
