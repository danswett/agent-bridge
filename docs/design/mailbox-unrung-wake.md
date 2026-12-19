# Mail accepted but not rung: a compact wake-up and an "accepted, not rung" status (#6669)

Answers [issue 6669](https://github.com/danswett/agent-bridge/issues/6669), the live tracker for
M-F07 ([6372](https://github.com/danswett/agent-bridge/issues/6372),
[6412](https://github.com/danswett/agent-bridge/issues/6412)). Read against main
[12bcf998](https://github.com/danswett/agent-bridge/commit/12bcf9984) on December 19, 2026, 12:30 PT.
Sensitive: it changes what is typed into sessions, so it gets two-family review.

## Where main stands

- The doorbell is the only way a console session learns of mail. It is typed into the composer and
  submitted, and Submit proves only one composer row, so the pointer plus cursor must fit that row
  ([doorbell design](doorbell-mailbox-delivery.md), "Narrow consoles").
- Since December 13 the pointer names the 16-hex short id. Its worst case is 129 characters, so a
  120-column console rings (`MailboxActivationTests.NarrowConsole`, the 120 case). The issue's
  120-column case is met.
- A console narrower than the pointer is still never rung. `Doorbell.RingHeld` returns
  `doorbell-width`, logs `doorbell refused: reason=width` once per pointer, and journals nothing.
  The mail is accepted and readable, but nobody is told. At the mailbox TTL it is dropped with
  reason `ttl`, exactly as mail that was rung and ignored. The sender cannot tell the two apart.

The one-row check stays exactly as it is. Neither slice relaxes it, adds a second row, or
presses Enter for text that does not fit.

## Slice 1: "accepted, not rung" (status)

A sender must be able to tell accepted-but-never-rung mail from mail that was rung.

1. **Record.** When `RingHeld` returns `doorbell-width`, the host journals one `unrung` record for
   the session: reason `width`, the pointer's `m` range, and the time. It is written only when the
   reason or range changes, as the log line is now, so a waiting narrow session adds one record per
   new message, not one per pass. A recorded ring for a covering range closes it (`rung`), as does
   any read that commits the range.
2. **Mailbox state.** `inbox show` and the reader page summary report an open `unrung` as
   `accepted, not rung (console too narrow)`, with the count. No body, sender or path is added.
3. **Expiry.** A message dropped by the TTL while its `unrung` is open closes with reason
   `ttl-unrung` instead of `ttl`. Expiry counts, the summary and logs keep both under "expired",
   and name the `unrung` share.
4. **Relay receipt.** In the [receipt map](reply-receipt-lookup.md) (section 6.4), an open
   `unrung` keeps `delivered-to-host` and adds `detail=accepted-not-rung`. A `ttl-unrung` drop maps
   to `failed`, `reason=expired-unrung`, beside `expired-unread`.
5. **Replies.** A person's reply filed as mail (v1-sessions, stage `mailboxed`) carries
   `unrung=width` while the record is open.

Size: the journal record and its replay, the expiry reason, three readers of it, the receipt
mapping, and tests. Estimate 200 to 260 WHOLE.

Tests (fakes only, no live inbox.db): a 100-column console journals one `unrung` per new range and
none per pass; a later wide console rings and closes it; a read closes it; TTL expiry while open
drops with `ttl-unrung` and the receipt says `expired-unrung`; a 120-column console journals none.

## Slice 2: a compact pointer (wake-up)

The full pointer is long because it carries a runnable command with the session id. The reader
does not need the id to be authorized: a read already proves the caller by its process ancestry
against the bound target (doorbell design, section 3), and the id "grants nothing alone".

1. **Compact form.** `[ab:inbox r=<tag> n=<n> seq=m<a>-m<b> run: agent-bridge-host inbox read --through m<b>]`.
   The worst case is 99 characters, against 129 for the full form.
2. **When.** Only when the full pointer does not fit and the compact one does. `Fits` and
   `CanType` judge the compact text exactly as they judge the full one. The full form stays the
   default, so wide consoles and older readers see no change.
3. **Reader.** `inbox read` without `--session-id` resolves the one bound target whose process is
   in the caller's ancestry. None, or more than one, refuses with the existing closed reasons
   (`ancestry-unreadable`, `ancestry-ambiguous`) and reads nothing. Every other check is the same
   as an id-named read; the id was never the authorization.
4. **Parsing and sightings.** The ring tag, range and ring record are the same, so a sighting of
   the compact text settles its ring as the full one does. `Parse` accepts both forms. Body text
   still cannot form either, because of the existing `[` escape.
5. **Below the compact width** (about 100 columns, with the cursor), slice 1's status is the answer.

Size: the formatter and parser, the reader's resolution, and tests. Estimate 150 to 220 WHOLE. It
depends on slice 1 only for the "still too narrow" case.

Tests (fakes): a 105-column console rings the compact form and the full form is never typed; a
reader without an id resolves its own session; two bound targets in the ancestry refuse; a
sighting of the compact text settles the ring; a 120-column console still types the full form.

## Rejected

- **MCP notification.** `read_inbox` is a tool the agent calls. A notification cannot start a turn
  in an idle session, so it wakes nothing.
- **Relaxing the row check, or a two-row pointer.** Submit proves one row only. The issue forbids
  this.
- **Resizing the console.** It belongs to the person, not the host.
- **Dropping the command.** A bare `[ab:inbox m5]` tells the agent nothing it can run. The fleet
  prompt could teach it, but the pointer is meant to be self-explaining.

## Order

Slice 1 first: it ends the silent expiry, which is the P1, for every width. Slice 2 follows as its
own PR. Each stays under the 460 WHOLE cap for sensitive changes.
