# Sent-image thumbnails from the host

**Status:** slices 1-3 built. Owner ask, tied to #7529.

## Problem

A sent prompt names each staged file as `@<path>` on the **host's** disk, under its
private attachment folder (`AttachmentStore`, `<staging root>\attachments\<guid>-<name>`).
The Windows app draws a sent bubble's images by opening that path. That works only when
the app runs on the host's own machine. For every other host the path is missing, so the
app logs `sent image unavailable: DirectoryNotFoundException` and shows a "Not available on
this device" chip. The PWA never shows sent images at all. Today no protocol message
reads a staged file back. The host deletes staged copies after `KeepStagedFor` (24 h).

## Goal

- The bubble shows an image thumbnail for any host the device can read.
- A placeholder of a fixed size holds the image's place while it loads, so loading never
  changes the row's height twice (the #7529 lesson).
- Nothing new leaves the host that the device could not already ask for: the image was
  sent by one of the person's devices into a session that device can read.

## Two sources, in order

1. **The sending device's own copy.** A delivered reply's result already binds each
   attachment id to its exact `@<staged path>` (`attachments: [{id, ref}]`,
   v1-sessions.md). The app keeps a thumbnail (240 px, PNG) of each image
   it sends, keyed by `(host, ref)`, in its local app data. It keeps at most 200 and none
   older than 30 days. An interrupted write's temporary file goes once it is 10 minutes
   old, never one a save in this app is still writing or moving, however old (#8393).
   This needs no host change and covers most of the owner's pastes.
2. **The host.** For everything else (another device's sends, or a cleared cache) the
   app asks the host, using the new message below.

If neither source has the image, the bubble shows the chip as it does today, but says
"no longer on the host" instead of "Not available on this device".

## Host API: `session.attachment.thumbnail`

Capability `sessions.attach.thumbnail`. The host offers it with `sessions.history`, on the
same terms (to a person's devices and the app; never to the HA connector or an agent on
the pipe).

Request: `{ "session": "<id>", "ref": "@<path>" }`.

The host answers only when **all** of these hold. Otherwise it returns `not-found`, with
no reason, so the reply leaks nothing about which check failed:

- `ref` matches an `@<path>` reference in one of that session's recorded prompts, as
  history already parses them.
- `ref`'s full path, resolved, lies directly inside the store's `attachments` folder, has
  a name the store issued (`<32 hex>-<name>`), and is not a reparse point. On Windows the
  checks are repeated on the opened handles: the folder, held open, is no reparse point, and
  the file's final path sits directly in the folder's final path.
- The file still exists, is an image by extension and by its decoded header, and is at
  most 100 MiB.

Result: `{ "width": <px>, "height": <px>, "type": "image/png" | "image/jpeg", "data": "<base64>" }`.

- Every message is capped at 48 KiB of JSON (v1-sessions.md), so `data` holds at most
  **32 KiB** of image bytes (about 43 KiB as base64, leaving room for the envelope). No
  chunking and no blob store.
- The host decodes the image and scales it to at most 240 px on its longer side. It
  re-encodes it, so EXIF and other metadata are dropped: as PNG first, and if that is over
  32 KiB (photos usually are), as JPEG at quality 80, then 60. If none fits, it answers
  `too-large` and the bubble keeps its placeholder, which says "Preview too large".
  A 240 px JPEG at quality 60 is normally 8 to 20 KiB, so this is rare.
- `width` and `height` give the **original** size, so the bubble's caption and box need
  no second request.
- The host caches thumbnails in memory: 64 entries, LRU. A request runs at most 4 decodes
  at once, and the host answers `busy` beyond that. A decode not done in 10 seconds answers
  `too-large`, is remembered so it is not tried again, and keeps its slot until it ends.
- Read-only: it never resets the sweep's 24 h clock.

## Client behaviour

- The placeholder is sized before any bytes arrive. Images are listed in the prompt text,
  so the bubble draws a 240 x 160 box for each one with the message, then fills it
  (`Stretch.Uniform`). The bubble's height never changes when an image loads or fails.
- One request per `(host, ref)` per app run. In-flight requests are shared, and the app
  runs at most 2 at once per host. Requests start only for bubbles that are realised,
  after `Loaded`, never inside it.
- Results go into the same thumbnail cache as source 1.
- The PWA uses the same message with an `<img>` of fixed size: a follow-up, out of this
  change.

## Security review points (sensitive: gpt + sonnet reads)

- Path confinement: the full-path check, the issued-name check, refusing reparse points,
  and requiring the ref to be in the session's own prompts. This rules out reading any
  other file on the host.
- Re-encoding strips metadata; the decoder runs with a size limit (32 megapixels), only for
  the formats staging takes, preferring Microsoft's codecs.
- Same audience as `session.history`, so no new reader gets access.

## Slices

1. App: the fixed-size placeholder and the sender-side cache (no protocol change).
2. Host: `session.attachment.thumbnail` with protocol vectors and tests, including one that
   the largest reply stays under 48 KiB. `too-large` is sent only after every check above
   passes, so it reveals nothing `not-found` hides.
3. App: fetch from the host for cache misses (built). While a request runs the box shows a
   progress ring; `not-found` says "No longer on the host", `too-large` "Preview too large",
   and `busy` is asked once more, 3 s later, into the same box. Replies are checked (type, size, signature)
   and kept in the same cache. Images behind the "+N" tile are asked for only when it opens; it opens even
   when the boxes before it show nothing, then waits for them, and says "Not available" if none comes (#8391).
   A bubble drawn while its host reconnects asks for the same boxes once the host can answer, without being
   rebuilt; it waits only while it is loaded (#8392).
4. PWA: show sent images.
