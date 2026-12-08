# Received-image references: host-to-PWA contract

**Status: specification for review; not implemented or enabled.**
Part of [received-image specification](https://github.com/danswett/agent-bridge/issues/2805)
and [HA-off parity](https://github.com/danswett/agent-bridge/issues/3238).
This document is the canonical received-image contract. Its operations, fields and
limits below are proposed requirements for child implementations, not capabilities
that clients can call today. No HA retirement, rollout or issue creation follows.

## Scope and existing contracts

Images emitted by an agent need a host-issued reference, not a Markdown URL or
host filesystem path. This contract covers discovery, recipient-bound retrieval
and eventual rendering; it never turns arbitrary agent text into file-read authority.

Reuse [blob format and relay tickets](../protocol/blobs.md) and
[session channels and attachments](../protocol/v1-sessions.md#attachments).
The existing `attachment.*`, `sessions.attach.direct` and `sessions.attach.blob`
contracts send files **from a client to a host**; they do not authorize this reverse
path. [Host upload bounds](https://github.com/danswett/agent-bridge/issues/2749)
and [PWA upload work](https://github.com/danswett/agent-bridge/issues/2750) keep
their existing upload scope, limits, staging and dependencies. This specification
blocks received-image rendering only, not either upload direction's remaining work.

At the read base
[fdf305db41d6d4faebc33b6c21a0818b2a1b9318](https://github.com/danswett/agent-bridge/commit/fdf305db41d6d4faebc33b6c21a0818b2a1b9318),
no received-image contract exists. The issue currently numbered
[2748](https://github.com/danswett/agent-bridge/issues/2748) concerns hidden-page
timers, not blob retrieval; it is not a dependency here.
Preserve [design section 4.6](../design.md#46-blobs-attachments-transfers):
plaintext remains at the endpoints, keys inside Noise, random storage names,
bounded bulk frames, and large files bypass relay nodes.

## Reference and advertisement

Proposed capability: `sessions.images.receive.v1`, advertised only when the host
can capture, authorize, bound and retrieve images under this whole contract.
A missing capability means an unavailable-image placeholder, never a path fallback.

An authorized session response/history event may contain `receivedImages`, separate
from response Markdown. Each descriptor has this closed version-1 shape:

```json
{
  "version": 1,
  "reference": "<32 random bytes, base64url without padding>",
  "session": "<canonical session id>",
  "message": "<host-owned response generation id>",
  "index": 0,
  "type": "image/png",
  "size": 183204,
  "width": 640,
  "height": 480,
  "expires": "<RFC3339 timestamp with explicit offset>"
}
```

`reference` is 43 characters, cryptographically random, never a content hash,
path, ticket, URL, account identifier or agent-selected value. Collisions require
a fresh value before publication. `index` is a nonnegative image ordinal in that
response. `size` is the exact encoded plaintext byte count, not the padded size.
The host derives MIME type and dimensions from supported image bytes, never
from agent labels. Version 1 permits static PNG, JPEG and WebP only: no SVG,
HTML, animated images or external resource loading. Malformed, duplicate-field,
unknown-version or out-of-bound descriptors are refused by the client.

The host privately binds each reference to the authenticated account, host
incarnation, recipient **device**, session incarnation, response generation and
immutable image snapshot. The displayed fields are consistency checks, not
authority; possession of a reference alone grants nothing. Different authorized
devices receive different references even for the same image.

Capture accepts only an explicit image artifact from the host's recognized agent
adapter. A Markdown image, tool output, attachment upload id or transcript path
cannot create a reference. An adapter lacking a safe artifact source advertises
no support. If capture needs a file, its separate child must prove an allowed
artifact root, private ownership, no links/reparse traversal, and bounded reads;
do not add a generic read-file endpoint. Publish only after complete capture,
format validation and size/dimension validation, never while bytes are arriving.

## Retrieval and authorization

All new operations use the existing authenticated end-to-end session channel;
none is a public HTTP endpoint, GET query string, HA request or bearer-reference
URL. Ordinary session read authorization is necessary but not sufficient.

1. The PWA sends `session.image.open` with `{session, message, reference}` and a
   normal request id. The host resolves authority from the channel's admitted
   account/device, not a request-supplied peer, account or destination.
2. Before opening any bytes, reserving a transfer or minting a storage ticket,
   the host verifies current session read permission and the full private binding,
   including response generation, both incarnations, expiry and immutable source.
   Same-account requests from another device or session are explicitly refused.
3. The host returns a transfer descriptor, inside Noise, bound to this request,
   reference, device and session: `{transfer, mode, size, sha256, expires}`.
   `transfer` is a fresh random id, never an attachment id; `sha256` uses the
   existing 43-character base64url encoding. The descriptor's expiry is no later
   than the reference expiry. It contains no filename or host path.
4. For encoded images at or below 256 KiB, `mode: "channel"` uses
   `session.image.chunk {session, message, reference, transfer, offset}`.
   Each response carries `{offset, data, complete}`, with standard-base64 `data`
   decoding to at most 11,264 bytes. Request one chunk at a time. An identical
   offset retry is idempotent; gaps, negative/out-of-range offsets or a transfer
   from another open fail. Recheck authorization, binding and expiry every chunk.
5. Above 256 KiB, `mode: "blob"` adds `blob: {id, key}` using the existing v1
   sealed/padded format. The host uploads ciphertext for the authenticated PWA
   device, rechecks binding/permission/deadline before returning anything, then
   returns the ticket and fresh key only inside Noise. A failed recheck deletes
   the transfer blob and releases reservations without a descriptor. The PWA uses
   its own admitted relay connection for `blob-get`, verifies permitted origins,
   and downloads ciphertext directly from storage. No large in-relay fallback.
6. The PWA enforces expected ciphertext length, record authentication, final flag,
   padding, plaintext length and SHA-256 as the existing blob protocol requires.
   For channel mode it similarly bounds accumulation and checks length/hash.
   Decode, validate dimensions/type, and display only the fully verified image
   still bound to the currently selected device/session/response generation.

The reverse blob children add explicit bounded-lifetime requests and authenticated
relay capability discovery; today's `blob-put` has neither. A relay advertises
support only when it caps both ticket and URL lifetimes as requested. The host
requires that support before allocating a reverse transfer. Update the canonical
blob protocol in those children, preserving the existing upload request shape
and defaults. Enforce the shorter bounds below without relaxing the existing
format, recipient checks, origin validation or quotas.
If the relay cannot honor those bounds, this mode is unavailable; do not silently
use its current 24-hour ticket or 30-minute URL defaults. Unsupported blob mode
does not prevent bounded small-channel retrieval.

Authorization precedes availability checks. Unknown references, wrong accounts,
devices, sessions, incarnations, generations and revoked permission all return
the identical `not-found` envelope, without revealing whether an image exists.
No unauthorized request receives metadata, bytes, a ticket or key. A URL accepted
for a dev relay must still follow existing disposable-dev restrictions; no
production origin exception, redirect following or URL derived from agent text.

## Independent bounds and failures

Version-1 received-image ceilings are independent of upload settings:

| Bound | Received-image requirement |
| --- | --- |
| Encoded plaintext size | 1 through 8 MiB (8,388,608 bytes), inclusive |
| Decoded size | Width and height each 1 through 8,192; product at most 16,777,216 pixels; decoded RGBA pixel buffer at most 64 MiB, decoder overhead at most 16 MiB per retrieval |
| Reference lifetime | At most 10 minutes from completed capture; fixed, never sliding |
| Transfer lifetime | At most 2 minutes from open, and never beyond reference expiry |
| Storage ticket / read URL | Ticket no later than transfer expiry; each URL at most 60 seconds and never beyond ticket expiry |
| Host retained snapshots | At most 64 MiB across the host, counting shared immutable snapshots once; at most 32 references per recipient device; reserve before capture/publication |
| Concurrent retrieval | At most 2 per recipient device and 8 per host; reserve before opening |
| Repeated opens / storage budget | At most 3 admitted opens per reference; received-image puts at most 256 MiB padded ciphertext per account per rolling 24 hours, within existing shared relay quotas |

These are proposed receiving ceilings, not changes to 100 MiB uploads, 15-minute
upload staging, 24-hour staged files or the relay's general blob settings.
Implementations may advertise stricter receiving bounds, never larger ones under
this capability/version. Fail closed on missing/invalid bounds or arithmetic
overflow. Check encoded limits before allocation and while reading, and decoded
limits before allocating a pixel buffer. A failed reservation publishes no
reference; never evict another live reference silently to admit one.
Each put still consumes the shared relay account allowance and rate limit; the
additional received-image budget limits that consumption, not a promise of
dedicated quota or upload availability. No new dependency is imposed on upload
work. Map relay `quota`/`rate-limited` to `quota`, `too-large` to `too-large`,
`bad-size`/`size-mismatch` to `invalid-image`, `disabled` to `unavailable`,
and preserve `not-found`/`expired`; never forward relay input or exception text.

The host uses a monotonic deadline for live expiry and a nonrenewable absolute
deadline for descriptors/tickets. `now >= deadline` is expired. Clock changes,
reconnects, retries, opens and history reads cannot extend lifetime. The PWA's
clock is advisory; host/relay checks are authoritative. Cancellation and every
terminal outcome release concurrency reservations.

| Failure after binding authorization | Fixed result and behavior |
| --- | --- |
| Missing source/reference | `not-found`; no empty image or successful fallback |
| Expired authorized reference/transfer | `expired`; drop partial data; never reopen under the old reference |
| Encoded, decoded or advertised length exceeded | `too-large`; stop reads/decode and discard partial data |
| Corrupt bytes, digest, AEAD, padding or format | `invalid-image`; nothing renders |
| Capacity quota | `quota`; no transfer admitted |
| Missing path capability | `unavailable`; no HA, host-path or arbitrary URL fallback |
| Transport/storage interruption | `unavailable`; bounded retry only while the same binding/deadline remains valid |
| Invalid request fields/offset | `bad-request`; no echoed input |

Errors use the normal failed-operation envelope with a fixed code and locally
mapped safe text, never raw exceptions. The PWA keeps the surrounding response
and shows "Image unavailable" or a safe size/expiry explanation; it never pretends
retrieval succeeded. It performs no hidden-page polling or automatic reopen loop.

## Lifecycle, privacy and placement

Creation is per-recipient publication after successful capture. A reference is
repeat-readable up to the open-count bound within its original deadline; opens use fresh
transfer ids/keys and never extend the captured snapshot's lifetime. Successfully
fetching a transfer deletes its temporary storage blob, not the reference.
The PWA sends `blob-delete` after verification or failure; the host also owns
bounded cleanup of abandoned transfers. Delete failure is recorded as a fixed
cleanup outcome and retried within the existing ciphertext deletion backstop;
URL/ticket expiry is not proof of physical erasure.

Publish to currently connected, subscribed devices with session read permission,
not every enrolled or offline device. Multiple recipient references may share one
immutable snapshot; charge its physical bytes once against the host-wide 64 MiB
bound and each reference against that device's 32-reference bound. Release bytes
when the last live binding/transfer releases them, never by copying per device.

Invalidate immediately on recipient revocation/sign-out, session ending/removal,
replacement of its incarnation, response deletion/replacement, reference expiry
or host restart. Cancel active channel reads and remove private snapshots.
Invalidate future opens and clean transfer blobs. History returns a placeholder
for an old reference; it cannot resurrect bytes. Host reconnect may keep an
unexpired binding only if the device and both incarnations still match.
After expiry, retain only the private binding/deadline as a tombstone for at most
5 minutes, capped at 256 across the host, with no image bytes. It permits `expired`
only after current permission and the full original recipient/session binding
match. Otherwise return `not-found`. Remove the oldest tombstone if full; after
removal or restart even the original recipient receives `not-found`. Neither
tombstone retention nor a history descriptor renews or retrieves the image.

Already issued storage URLs cannot be revoked by a host binding check, and bytes
already delivered cannot be recalled. Deleting ciphertext limits subsequent
access, but an in-flight download/issued URL has that explicit residual window
(at most 60 seconds and bounded by transfer expiry). The PWA must cancel, drop
partial/decoded bytes and revoke its object URL on authorization or context change;
a completed stale download is never rendered. Do not claim immediate SAS
revocation or that downloaded copies are erased on another device.

| Surface | Privacy requirement |
| --- | --- |
| Channel data | Image metadata, bytes, references, transfer ids, tickets and keys only to the bound authorized endpoint |
| Host storage | Immutable private snapshot, memory first; any spool uses existing private-folder/no-link guarantees and bounded deletion, never a shared temp folder |
| Relay/storage | Existing sealed/padded ciphertext, random names and no content-describing tags; no plaintext/key, filename, MIME or hash |
| Logs, diagnostics, telemetry | Allowlisted operation, fixed outcome, aggregate count and bucketed size/duration only; no bytes, data URLs, reference/transfer/ticket values, image hashes, account/device/session ids or credentials |
| Notifications, errors, activity summaries | Generic image-present/unavailable text only; no image preview, URL, reference, path, request echo or exception message |
| PWA | Bytes/descriptor/object URL in bounded page memory only; no service-worker/HTTP cache, localStorage, IndexedDB, persistent diagnostics or automatic clipboard/export |

No sensitive payload reaches logging APIs before filtering, including failed HTTP
requests, crash breadcrumbs or decoder errors. Storage retrieval must bypass
service-worker caching and use no-store request semantics; suppress sensitive
request URLs from instrumentation. Browser object URLs are local, temporary and
never serialized into response Markdown, notifications or telemetry. Revoke them
on replacement, view exit, expiry, sign-out or authorization change.

Where it runs: the host currently owning the agent session captures/serves the
snapshot; the PWA retrieves while its authorized conversation is open. State lives
in host-incarnation-private bounded memory/spool and PWA page memory, with only
temporary encrypted transfer blobs in the existing distributed store. When the
node leaves, references fail unavailable/expire; no designated machine, singleton
coordinator, persisted authority or migration to another host is required.
This bounded, live-conversation retrieval does not deliver an image to a device
offline beyond its lifetime or satisfy the design's broader offline-delivery goal.
That remains separate work under the existing parity epic; no claim of full
offline-image parity, or change to durable delivery requirements, is made here.

## Tests-first child decomposition

These are proposed slices, not created issues or launched work. Each is at most
**400 WHOLE additions plus deletions**, including tests/docs and unmerged carried
work. Targets leave repair room. Split a child again before exceeding its cap.
Every behavior child first runs focused failing assertions against the pre-change
behavior, then the implementation makes those same tests pass without weakening
them. A red-only publication needs its separately authorized draft/hold process;
this specification authorizes no deliberately red push.

| Child / target WHOLE | Depends on | Scope and acceptance (RED then GREEN) |
| --- | --- | --- |
| R1 / 300 | Reviewed contract | Typed descriptors, snapshot interface and validators only. Unknown versions, malformed descriptors, unsupported/path-only artifacts and excessive encoded/decoded size fail; supported bounded bytes validate with host-derived metadata. No publication, production caller or capability advertisement yet. |
| R1b / 350 | R1 | Recognized real-agent adapter capture, with synthetic adapter events and private filesystem fixtures, not live sessions. Only explicit artifacts enter; arbitrary paths, links, reparse traversal, unsafe ownership and source replacement fail before publication. Capture an immutable bounded snapshot; unsupported adapters remain unavailable. |
| R2 / 350 | R1 | Private binding/deadline store with fake clock and principals. Other-device/session, reused incarnation/generation and revoked permission all get identical `not-found`; exact expiry/restart/end/response replacement invalidate. Test bounded tombstones, nonrenewing open counts and shared snapshot reservation/release before publication. |
| R3 / 380 | R1b, R2 | Small-channel open/chunk with fake authenticated channel; add the canonical session protocol fields/operations. Valid PNG retrieves byte-for-byte and passes length/hash; cross-bound transfer, offsets, revoked/expired mid-read, overrun/corruption and cancellation expose no partial image; concurrency slots release. |
| R4a / 350 | Reviewed contract | Relay/protocol child: bounded ticket/URL request fields and authenticated capability advertisement; update `blobs.md`. Fake/emulated relay proves requested bounds, recipient refusal and fail-closed unsupported discovery. Existing upload defaults/format/tests unchanged; no received-image host caller yet. |
| R4b / 380 | R1b, R2, R4a | Host large-image transfer on storage emulator. Valid sealed image verifies; bad records/padding, missing short-bound support and overrun fail; no large relay payload or plaintext/key/metadata leakage. Test per-reference opens, received/shared quota/rate mapping and terminal cleanup; existing format vectors still pass. |
| R5 / 380 | R3, R4b | PWA retrieval service with stub host/relay and fake decoder/clock. Both modes succeed after complete validation; enforce descriptor/stream/decode bounds; context changes discard late results, cancel work/revoke URLs and never retry expired references. No cache/HA request or arbitrary origin; unsupported hosts degrade safely. |
| R6 / 350 | R5 | Conversation rendering with existing UI patterns and browser fakes. Structured images render only in the bound response, with accessible placeholder/alt text; raw Markdown/path URLs do not retrieve; expiry/view exit/sign-out revoke URLs, hidden pages do no periodic work, surrounding text/upload behavior is unchanged. |
| R7 / 350 | R3, R4b, R6 | Focused privacy/fault tests across capture, retrieval and UI. Mark synthetic bytes/reference/key/URL/path values; success and every refusal/cleanup/error route leak none to logs, diagnostics, telemetry, notifications or caches; exercise the issued-URL residual window without claiming immediate revocation. |
| R8 / 250 | R1b, R3, R4b, R7 | Capability integration and canonical session/UI documentation. Tests first prove advertisement stays absent with missing adapter, incomplete dependencies or unsafe bounds, then present only when the full small/large retrieval and privacy contract is satisfied. No operational rollout or HA removal. |

All children preserve upload tests and cite this contract with any necessary
correction. Use fake clocks, channels, principals, decoder and storage emulator;
no real HA, live host configuration, credentials, restarts or builder stress tests.
Hosted exact-head CI and independent review remain landing gates, not evidence
provided by this document. Rendering is ready only when its dependency chain and
privacy acceptance pass; upload-bound work remains independently ready.
