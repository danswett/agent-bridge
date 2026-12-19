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

1. **Record.** When `RingHeld` returns `doorbell-width`, the host keeps the pointer's `m` range and
   the time as unrung. It is kept once per new range, as the log line is now, so a waiting narrow
   session adds one entry per new message, not one per pass.
2. **Where it is kept: a sidecar, never the journal.** The ranges live in `mailbox\unrung.txt`,
   MACed with the journal's HMAC key. The journal gains no record type and no drop reason, so an
   older host replaying this journal parses only what it already knows. A new journal record
   would read as mailbox damage there, and its dispatch would then drop other sessions' restored
   typed payloads; the sidecar avoids that by construction. An unreadable or altered sidecar names
   no mail unrung (status only), and ranges older than eight days are forgotten.
3. **What closes it.** Only notification closes it: a later ring covering the range that was
   sighted (`ring-settled`, the agent took the pointer). A ring record is intent, written before
   any key, so a ring that parks, is recovered pending after a crash, or retires unsighted leaves
   the range open. A committed read needs no closure: read mail is no longer queued or
   TTL-dropped, which is all the status describes.
4. **Status.** While open, the sender's status reads `Mailbox: queued; not rung, console too
   narrow.` (`expired; ...` after the TTL), except while a ring is still in flight; a parked ring
   says `doorbell parked` as now. `inbox show` adds `unrung=width`, and the expiry log adds
   `unrung=<count>`. No body, sender or path is added. TTL expiry keeps reason `ttl`.

The relay receipt map and replies filed as mail are unchanged here; adding `accepted-not-rung`
to them is a follow-up, with its own reader-compatibility check.

Size: the sidecar and its MAC, the closure rule, three readers of it, and tests. Estimate 200 to
260 WHOLE.

Tests (fakes only, no live inbox.db): a narrow console keeps one range per new range and none per
pass, across a restart, with no journal line; an altered sidecar names nothing; a later ring
closes it only once sighted, and a parked or recovered-pending ring leaves it open; a reader
without the sidecar (a downgrade) sees no damage and another session's typed enqueue still
delivers; the sender's status says `not rung` while open.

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
   (`ancestry-unreadable`, `ancestry-ambiguous`) and reads nothing. The id-less request only
   resolves: it serves and pins no page. The CLI then takes that session's ingest lock and reads
   by id, so every page is served under the lock. Every other check is the same as an id-named
   read; the id was never the authorization.
4. **Parsing and sightings.** The ring tag, range and ring record are the same, so a sighting of
   the compact text settles its ring as the full one does. `Parse` accepts both forms. Body text
   still cannot form either, because of the existing `[` escape.
5. **Below the compact width** (about 100 columns, with the cursor), slice 1's status is the answer.

### Threat note: reading by ancestry alone

The session id is not a secret. It is typed on the session's own screen and logged, and an
id-named read already has to pass the same ancestry match (`MailboxReader.Bind`). Dropping it
from the pointer therefore removes no check. The threats are to the ancestry match itself, so
slice 2 states how each one is handled and adds the checks marked "new". Every check fails closed:
it refuses and reads nothing, and it never falls through to another session's inbox.

- **Parent-PID spoofing** (`PROC_THREAD_ATTRIBUTE_PARENT_PROCESS`). A caller can name a session's
  copilot.exe as its parent only with `PROCESS_CREATE_PROCESS` on it. That needs the same user at
  the same or a higher integrity level. The host serves only its own user at its own elevation
  (`PeerPolicy.Refusal`), and its pipe denies network SIDs and has the default medium label, so
  a Low-IL or AppContainer caller cannot connect. Whoever passes all of that could also open the
  session's console and its files, so spoofing grants nothing beyond what that caller already
  has. It is the same boundary as an id-named read today. **New:** the immediate peer's integrity
  level must equal the host's (`TargetGuard.IntegrityLevel`). An unreadable level refuses with
  `ancestry-unreadable`.
- **PID reuse.** Each step of the walk must have started no later than its child (one second of
  slack), and a session matches only on its process id and its start time within one second.
  A reused id ends the walk or fails to match. A missing start time refuses with
  `ancestry-unreadable`. Unchanged.
- **A different user or integrity level in the chain.** **New:** every process from the peer up
  to the matched session must run as the host's user at the host's integrity level. A step whose
  owner or level cannot be read refuses with `ancestry-unreadable`, and any other user or level
  refuses with `ancestry-foreign`. A `runas` or elevated shell between the session and the
  caller therefore cannot borrow the session's inbox.
- **Ambiguity, and the explicit-id fallback.** Nested sessions (a session launched inside
  another) put two bound processes in one chain. `Bind` refuses that as `ancestry-ambiguous` today
  even when an id is named, and slice 2 keeps the refusal. **New:** the host never rings the
  compact form to a session whose own chain holds another bound session's process. That session
  gets the full form, or slice 1's unrung status when the full form does not fit. A compact
  pointer therefore only reaches a session where the id-less read resolves. A read without
  `--session-id` that still meets ambiguity refuses, and its message names the full command with
  `--session-id`, which resolves no wider.

Size: the formatter and parser, the reader's resolution, the two new chain checks, the
ring-time nesting guard, and tests. Estimate 190 to 260 WHOLE. It depends on slice 1 only for the
"still too narrow" case.

Tests (fakes): a 105-column console rings the compact form and the full form is never typed; a
reader without an id resolves its own session; two bound targets in the ancestry refuse; a
peer at another integrity level refuses; a chain step owned by another user refuses
`ancestry-foreign`; a nested session is never rung the compact form; a sighting of the compact
text settles the ring; a 120-column console still types the full form.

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
