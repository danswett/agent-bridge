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
- Since December 13 the pointer names the 16-hex short id. Its worst case is 129 characters, and
  `Fits` needs the text plus 5 columns (`text.Length + 5`), so the worst case needs 134 columns. A
  120-column console rings while the pointer fits, which holds for small sequence values
  (`MailboxActivationTests.NarrowConsole`, the 120 case), but not at larger ones. The issue's
  120-column case is therefore met only in part; slice 2 closes the rest.
- A console narrower than the pointer is still never rung. `Doorbell.RingHeld` returns
  `doorbell-width`, logs `doorbell refused: reason=width` once per pointer, and journals nothing.
  The mail is accepted and readable, but nobody is told. Reliable mail waits unread with no sign it
  was never rung, and an agent's `fyi` notice is dropped at its 30-minute TTL (`MessageRetention`)
  with reason `ttl`, exactly as one that was rung and ignored. The sender cannot tell the two apart.

The one-row check stays exactly as it is. Neither slice relaxes it, adds a second row, or
presses Enter for text that does not fit.

## Slice 1: "accepted, not rung" (status)

A sender must be able to tell accepted-but-never-rung mail from mail that was rung.

1. **Record.** When `RingHeld` returns `doorbell-width`, the host keeps the pointer's `m` range and
   the time as unrung, minus any part already covered by a sighted ring. Mail a ring already told
   the agent about is never labelled "never rung", even when new mail extends the pointer's range
   back over it (a console that narrows after a successful ring records only the new messages).
   It is kept once per new range, as the log line is now, so a waiting narrow session adds one
   entry per new message, not one per pass.
   **Order and crash recovery.** The mail is accepted (journaled) first, as now; the range is
   recorded only later, when a doorbell pass is refused for width. That pass writes the sidecar
   whole to a temporary file with its MAC, flushes it and renames it over `unrung.txt`, and only
   then returns `doorbell-width`. A crash before the rename leaves the old sidecar intact (a torn
   temporary file is ignored and removed on load) and loses only that one entry, and the entry is
   derived state, not a fact only the sidecar holds: after a restart the doorbell pass runs again
   for every session with queued mail that no sighted ring covers, is refused for width again,
   and records the range again. So nothing is lost while the mail is still queued. The only way to
   lose it for good is a TTL drop before that pass, so after a start the host runs no TTL expiry
   for a session until that session's first doorbell pass has finished.
   **Concurrent writers.** The sidecar is shared by every session, so each change to it (recording
   a range, dropping read or removed mail, closing on a ring, a tombstone, pruning) is one
   read-modify-write under a single host-wide sidecar lock, not a session's ingest lock: the writer
   takes the lock, loads the current sidecar, applies its change, writes a temporary file under a
   name unique to that write, renames it over `unrung.txt`, and only then releases the lock. Two
   sessions' doorbell passes therefore serialize, and neither can rename a copy that lacks the
   other's range.
2. **Where it is kept: a sidecar, never the journal.** The ranges live in `mailbox\unrung.txt`,
   MACed with the journal's HMAC key. The journal gains no record type and no drop reason, so an
   older host replaying this journal parses only what it already knows. A new journal record
   would read as mailbox damage there, and its dispatch would then drop other sessions' restored
   typed payloads; the sidecar avoids that by construction. An unreadable or altered sidecar names
   no mail unrung (status only). A range is kept while any message in it is still in the mailbox,
   however long that is (`MailboxStore.Trim` keeps unread mail, and the TTL expires only agent
   `fyi` notices); a message is dropped from its range once it is read or removed, so its open
   ranges never outgrow the mailbox (the expiry tombstones below are bounded separately, and can
   outlive the mail they describe). An older host ignores the sidecar, so mail it reads or removes
   leaves the ranges stale; the sidecar is therefore never trusted alone. On load, and again
   whenever status or `inbox show` would say `not rung`, each range is intersected with the
   messages the mailbox and journal hold as queued now: a message no longer queued leaves its
   range, an emptied range is removed, and a tombstone is reported only when the journal shows a
   `ttl` drop of that `m` number and message id. The one exception is a TTL drop of a message in an open range:
   the range gives way to an **expiry tombstone** in the same sidecar (the message's `m` number,
   its message id and the drop time, nothing more). A tombstone is kept for 24 hours after the
   drop and at most 256 per session, oldest dropped first, so it is bounded by time and count,
   not by the mailbox: an empty mailbox can still hold up to 256 tombstones for 24 hours. It
   is what lets the sender's status say `expired; ... not rung` after the message itself is gone.
3. **What closes it.** Only notification closes it: a later ring that was sighted (`ring-settled`,
   the agent took the pointer). Each sighted ring removes the messages it covers from every open
   range, so a partial overlap closes only what it covers: if m1-m2 was recorded, m1 is read, and
   a later ring for m2 is sighted, nothing stays open. A ring record is intent, written before
   any key, so a ring that parks, is recovered pending after a crash, or retires unsighted leaves
   the range open. A committed read needs no closure: read mail is no longer queued or
   TTL-dropped, which is all the status describes.
4. **Status.** While open, the sender's status reads `Mailbox: queued; not rung, console too
   narrow.`, except while a ring is still in flight; a parked ring says `doorbell parked` as now.
   After a TTL drop, the sender's status for that message reads `Mailbox: expired; not rung,
   console too narrow.` while its tombstone is kept, and plain `expired` after that, as today.
   `inbox show` adds `unrung=width`, and the expiry log adds `unrung=<count>`. No body, sender or
   path is added.

**Not in slice 1, by decision.** The journal gains no `unrung` record (item 2). TTL expiry keeps
reason `ttl`: a new `ttl-unrung` reason is a journal drop reason, which an older host would read
as damage for the same reason. The relay receipt map and replies filed as mail are unchanged; adding
`accepted-not-rung` and `expired-unrung` to them is a follow-up, with its own reader-compatibility
check. The sender learns "not rung" from its status (item 4) and the expiry log, which are local
and need no older reader to understand them.

Size: the sidecar and its MAC, the closure rule, three readers of it, and tests. Estimate 200 to
260 WHOLE.

Tests (fakes only, no live inbox.db): a narrow console keeps one range per new range and none per
pass, across a restart, with no journal line; two sessions refused for width at once both keep
their ranges (a fake that interleaves the two passes between load and rename); a crash after acceptance but before the sidecar
rename (and one that leaves a torn temporary file) re-records the range on the first pass after
restart, before any TTL expiry of that session's mail; a console that narrows after a sighted ring records
only the newer messages; an altered sidecar names nothing; a later ring closes it only once
sighted, and a parked or recovered-pending ring leaves it open; a sighted ring overlapping part of
a range after a partial read leaves nothing open; a range outlives eight days while its mail is
unread; a TTL drop in an open range leaves a tombstone, the sender's status then says `expired; not
rung`, and the tombstone is gone after 24 hours or past 256; a reader without the sidecar (a
downgrade) sees no damage and another session's typed
enqueue still delivers; a downgrade, a read or removal by the older host, and a re-upgrade leave
nothing reported `not rung` for mail no longer queued, and the stale range is trimmed on load;
the sender's status says `not rung` while open.

## Slice 2: a compact pointer (wake-up)

**Superseded by #10113.** The compact line that shipped keeps the short id and drops the range and `--through` instead
(`[ab:inbox r=<tag> n=<n> run: agent-bridge-host inbox read --session-id <id>]`, at most 85 characters), so its read
is an id-named read and needs none of the ancestry checks below ([doorbell design](doorbell-mailbox-delivery.md), "Narrow consoles").
The id-less form below remains a later option for consoles narrower than that.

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
5. **Recovery.** `DoorbellRinger.Check` rebuilds the ring's text for `SubmitOwnPrefix`,
   `ReenterOwn` and `ClearOwn`, and today rebuilds only the id-bearing form. It rebuilds both forms
   from the ring record's tag and range (the compact form needs no id) and offers each under the
   same exact-text fences; only the text the box holds exactly can match, so no key ever goes to
   other words. The journal is unchanged, so this also holds after a restart. An older host
   rebuilds only the full form: compact text left in its box reads as words that are not its own,
   so it parks and keys nothing, as it does now for any foreign text.
6. **Below the compact width** (99 characters plus 5, about 104 columns), slice 1's status is the
   answer.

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
- **PID reuse.** A session matches only on its process id and its start time within one second,
  and the walk ends at a parent that started more than one second after its child, so a reused id
  ends the walk or fails to match. Today that ordering check runs only when both start times can be
  read (`ProcessChain.Walk`), and `MailboxReader.Bind` refuses a missing start time with
  `ancestry-unreadable` only for a process that is a live session's. An intermediate step whose
  start time cannot be read therefore passes. **New:** every step from the peer up to the matched
  session must have a readable start time, or the read refuses with `ancestry-unreadable`. A fake
  process-table test covers an intermediate step with no start time.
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
text settles the ring; a compact paste interrupted before its Enter is submitted by its own exact
text and the full form is never typed; a 120-column console types the full form while it fits and
falls back to the compact form at larger sequence values.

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
