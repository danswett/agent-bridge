# How the host sends replies

`session.reply` ([contract](protocol/v1-sessions.md#sessionreply)) types a prompt into the
agent's own input, as if it had been typed at the machine, the way agent-ha-bridge's reply
box does. It uses everything answers use ([host-answers.md](host-answers.md)): the injector
worker, the agent-ha-bridge guard (G5), the elevation guard, request memory, and one
`DeliveryGate` shared with `AnswerService`, so an answer and a reply can never type into
one session at once.

## Durable owner text replies (first slice)

Authenticated person-app Copilot text replies now enter the existing durable typed lane,
including while working or while the composer cannot be read. `outcome: "queued"` means
the protected payload and journal accepted the reply, not that any key was sent.
The lane waits for its existing verified-empty safe point; this does not relax a submit guard.
The lane types each reply as written, one reply per turn, as the direct path does: the
`[ab:…]` kernel frame stays in the journal and never reaches the person's transcript.
Retries bind the request UUID to its sender, target and normalized body.
Restart recovery revalidates the accepted host account, exact process incarnation and
original person pin generation (or the original local/pins-off admission), not agent grants.
Revocation, expiry, an account/process change, the kill switch, launch holds and read-only
checks still prevent keys. Queued owner text never migrates to a mailbox/doorbell.
Positive drafts keep their existing refusal; attachments and signed clear-and-send keep
their existing direct path. With the lane unavailable, new replies keep the guarded
direct path, without claiming queue acceptance; a saved UUID never falls through, including
one already delivered whose payload was collected (its journal record answers `unconfirmed`;
an unreadable journal fails closed).
App/PWA queued wording and bounded redacted screen samples are the separate second slice.
The PWA treats `queued` as accepted, not final (#7843): it keeps the request UUID across a reload
for the reply memory's 8 minutes (then it stays as last said) and asks the host again with that UUID on reconnect and when the
session's status or turn moves. Only `delivered`, `unconfirmed`, `refused` or `stale` moves it on;
one refused or stale puts its words back into an empty reply box.
Older clients conservatively render the new outcome as unconfirmed.

If a transient redraw stops Enter after an owner-urgent paste, a complete, exact
single-row paste with native proof that no submit key went is submitted at the
next verified safe point, even during a working turn. It does not wait for idle.
Question/trust prompts, shell/vim modes, narrow or unreadable screens, edited
drafts, changed process/authority and worker uncertainty still prevent submission.
Normal/agent delivery and recovery after an uncertain or unrecorded Enter are
unchanged; no text is resent. An owner-urgent recovery's proven zero-write
NothingTyped refusal retains ownership for a fresh, fully fenced look; an unknown
or partial write relinquishes it permanently. The recovery submit key is written
at most once.
Owner urgent always uses Enter, including when an agent's steer budget is spent;
enqueue remains Ctrl+Q. A later owner message stays in the lane behind a parked
handoff instead of mistaking its paste for a person's draft. When it is current,
recovery may clear only native-proven unsent bridge text to free the busy composer;
the interrupted normal message stays unconfirmed and is never resent. A person's
edit or an uncertain submit still parks the lane with the draft/verification reason.

## Assistant receipt journal (first slice of [#5590](https://github.com/danswett/agent-bridge/issues/5590))

`serve`'s single `assistant-receipts.jsonl` writer (an exclusive `.lock` lease refuses a second one) stores Copilot main-agent `assistant.message` receipts,
including skim/schedule/notification replies, in its profile. Each tail read flushes before publication: session,
one-based sequence, zero-based `assistant.turn_start` index, offset, UTF-8 SHA-256 and timestamp, never text.
Replay deduplicates offsets, checks hash/turn/time and detects missing messages on full replay. Unread windows/boundaries/time/text log `transcript-gap`.
Corrupt journals refuse startup. Runtime write/order/hash failures are loud, not receipts, without blocking display; torn appends are truncated/logged and rebuilt.

Retention ([#6429](https://github.com/danswett/agent-bridge/issues/6429)): whenever the file doubles (at least 4,096 lines), it is rewritten
beside itself as `.compact` and renamed over the journal; a leftover `.compact` is deleted at startup. Each session keeps its newest
16 receipts; older ones fold into one checkpoint holding the last folded sequence, turn, offset and time plus a SHA-256 chain over every
folded receipt. A full replay must match both the folded receipt count and hash chain, so dedup and missing/changed detection still cover it;
a session whose pass is still in progress is not folded until that pass ends.
After 7 days without a receipt or replay, optional detail folds into the checkpoint; the last replay evidence is never age-deleted.
Loaded sessions get a fresh retention window because message timestamps do not record replay freshness. Idle live tails continue
appending with uninterrupted sequence numbers, without requiring a reset. Storage is bounded per session, not globally across distinct
unacknowledged sessions: one checkpoint remains for each until an authoritative acknowledgement or evidence transfer permits deletion.
The checkpoint is stored as the session's receipt 1 (its hash is the chain, plus a `Covered` count) and later receipts renumber
from 2, so a build without checkpoints still loads the file and at most logs the folded prefix as inconsistent evidence.

After each whole read of a Copilot transcript, the receipt pass also records how many replies had words and the newest one's record, which history serves as `replyCount` and `lastReply` ([v1-history](protocol/v1-history.md#replies), #9100); it keeps no text.

Remaining: Claude/Codex and served-transcript comparison ([#2144](https://github.com/danswett/agent-bridge/issues/2144) item 4).

## Which agents

The optional host lane uses the shared strict readiness and generation fences for
all three adapters; Claude normal sends wait for idle even with its legacy busy
queue enabled. Journaled handoffs never retry Enter, except the one owner-approved
Copilot Enter in [message delivery](message-delivery.md). Codex's prepared native key is
Tab, still refused without exact adapter/terminal qualification. See
[message delivery](message-delivery.md); no capability or flag default changes.

| Agent | Replies | Why |
|---|---|---|
| Copilot CLI | Yes, typed only into its input box as seen on screen, and only while it is empty and outside shell mode | agent-ha-bridge has long typed replies into it, and its transcript records every prompt (`user.message`) with the text as typed, which confirms one by identity |
| Claude Code | Yes, typed only into its input box as seen on screen | Its transcript records a prompt typed while idle as a `user` entry whose content is the line as typed, and one typed while it works as a `queue-operation` `enqueue` with that content (2.1.312, seen live), which confirms one by identity. agent-ha-bridge confirmed only that *some* prompt was submitted |
| Codex | Yes, typed only into its input box as seen on screen, and only while it is empty | Its rollout records every prompt, idle or mid-turn, as an `item_completed` `UserMessage` with the line as typed (0.165, seen live), which confirms one by identity. agent-ha-bridge typed with no confirmation at all |
| Any, on macOS or Linux | Refused, and `sessions.reply` is not offered | Delivery through tmux comes later |

## The keys (Copilot)

**Slice A (#2808).** A draft returns `refusal: "occupied"` without typing.
Existing working/busy admission stays; no host queue or new-ID deduplication.
A failed paste gets at most one Ctrl+E, Ctrl+U clear, never Enter, only with native
count/hash proof that Enter was not written and an identical complete, anchored,
idle, single-row input outside shell/vim-normal mode. Multiline input is ambiguous
(hard newline or soft wrap), so cleanup ends without keys. An anchored empty box
or any transcript advance after the pre-injection boundary ends cleanup permanently,
including on the final worker check; retyping the same prefix cannot revive it.
Cleanup takes one observation: shell/vim-normal, non-main, unreadable or otherwise
unsafe input ends it permanently. Raw row matching preserves leading-space edits,
excluding only the renderer's glyph and its one padding space.
Process, transcript, G5 and worker
screen guards are rechecked inside the original typing admission, bounded by
submit patience/shutdown. Edited drafts, dialogs or unknown evidence stay untouched;
no ownership or keys survive its uncertain receipt. Logs never contain reply text.
The cleanup key sequence has fake-injector regression coverage only; there is no
live-CLI proof yet.

**Interrupted lane handoffs ([#6266](https://github.com/danswett/agent-bridge/issues/6266)).**
An interrupted Ctrl+Q attempt now offers clear-only recovery at safe points. Native
count/hash proof that no submit key went is still required: uncertain submission
or a person's edited draft gets no recovery key. A proven partial paste is cleared
even after the session becomes idle, never submitted as a truncated message.
Only a complete paste from the Enter path remains eligible for a recovery Enter, and only once the same whole box shows on two looks
`RecoverySettle` (1 s) apart; an absorbed recovery Enter (not recorded, ours still in the box) is cleared once at idle, never re-entered
([interrupted-composer-recovery.md](design/interrupted-composer-recovery.md)).
Removal uses the existing fenced Ctrl+End, Ctrl+U path, with the same exact-own-text,
visible-row-cap, footer, authority, question and worker checks; a generating turn
waits. Nothing is retyped, and the original send stays unconfirmed unless recorded.
Fake-console tests verify that a following person reply is no longer refused as
occupied after the owned text is removed; no live-host test or restart is claimed.

**Initial lane submit ([#6694](https://github.com/danswett/agent-bridge/issues/6694), first half).**
Before either paste or submit, the attached worker repeats the same authority,
question and process fence as the host. After paste, the whole text must match
the visible composer, with only plausible full-column/word wrapping and renderer
padding allowed; added blank rows, premature line breaks and framed leading-space
edits stop submission. An authority refusal before paste is keyless; a stopped submit leaves the
paste unconfirmed, never retyped by a repeated request. Recovery keeps its
stricter ownership rules. This is a legacy compatibility guard, not atomic runtime
ingestion: a hard newline at a legitimate wrap point or an edit after the last
screen check remains indistinguishable. No inbox activation, fallback, default or
route-selection change is made; [the inbox contract](protocol/inbox-contract.md)
still requires exclusive input ownership and a qualified structured adapter.

Ported from agent-ha-bridge (`hooks/decision-inject.ps1`, `Send-CopilotSessionPrompt`):
the words as one burst, 300 ms, then a submit key of its own. The CLI takes a burst
as a paste. Enter submits as before; #2468's queue path uses Ctrl+Q while working.

**One line, always.** agent-ha-bridge replaces every control character with a space
(`Get-CopilotInjectableText`: "it can never submit an extra line into the CLI"), and so does
this host (`InjectableText.Collapse`, the same one answers use; it also turns the Unicode
line and paragraph separators into spaces and a lone surrogate into U+FFFD). The bridge's
own injector notes that a newline inside a paste burst is inserted literally rather than
submitting, which might allow multi-line replies one day, but the bridge never relied on it,
so neither does this.

**A working session (#2468).** The protocol and models are defined in slice 1; host
planning and confirmation follow in slice 2, and sender defaults in slice 3. Until then
the host keeps Enter and does not advertise `sessions.reply.queue`.
The request field is `mode`, distinct from the transcript's `delivery`. Absent means
`steer`, preserving older clients and a person's app/PWA replies. Agent senders on the
mode-capable path request `queue` unless marked urgent, then `steer`; sender defaults
follow in slice 3.

Queue-reply extension **v1** (protocol 1 plus `sessions.reply.queue`, #2468) explicitly
supersedes the base-v1 agent "nothing queued; working reply refused `notIdle`" rule
in [§5.2 and Q35](design/agent-principals.md#52-allowed-actions), on that path only.
All other agent guards remain; the separate AP5-lite profile below is unchanged.

For a working Copilot session, `queue` means text, 300 ms, then Ctrl+Q; `steer` keeps
Enter. All existing screen, shell/vim, 80-column, race and submit-key checks below apply
to either key. An idle session gets Enter, result `mode: "steer"` and transcript
`delivery: "idle"`. The host frees the session for answers once the keys have gone.
A queued prompt seen in the turn row within 5 s of Ctrl+Q
(`CopilotInputBox.TurnSigns`) permits interim `queued` progress. If not seen, omit
that progress and continue the transcript wait: absence never decides the result.
Never follow Ctrl+Q with Enter. A prompt taken within 5 s can be `delivered` without
ever showing a queued screen row, but still needs transcript `delivery: "queued"`
and result `mode: "queue"`.

Only the matching transcript `user.message` with `delivery: "queued"` confirms a queued
Copilot reply. Wait 60 s from typing, extended while the same turn that was running
then still runs, capped at 15 minutes from typing. A later turn never extends it.
At the cap, a queued screen hint without a matching transcript record gives
`unconfirmed`, `stage: "queued"`; otherwise use `typed` or `recorded` as in the
[reply stage table](protocol/v1-sessions.md#reply-stages). A repeat reads again
without typing and becomes `delivered` once confirmed.
`steer` still records `delivery: "steering"` when taken. Result `mode` reports what
actually happened, absent meaning `steer`. A `queue` request taken on the idle Enter
path is confirmed by `delivery: "idle"` and reports `mode: "steer"`, not queued.
`delivery: "steering"` confirms only an actual `steer` path, with `mode: "steer"`;
neither `steering` nor `idle` confirms a selected queue path.
An older host must never be shown as having queued merely because a session was
working ([compatibility](protocol/v1-sessions.md#sessionreply)).

The 15-minute confirmation cap runs from typing; the separate 15-minute request
memory runs from the first settled outcome, including `unconfirmed`. In-flight
repeats wait for that attempt. Read-only rechecks do not restart the memory window,
so a full confirmation wait does not use up the later outcome-lookup window.

**The input box (#825).** A reply is typed only into Copilot's own input box, read off the
screen (`Copilot/CopilotInputBox.cs`), and only while that box is empty and outside shell
mode. Words a person left in the box would be sent with the reply, and in shell mode Enter
runs what the box holds as a shell command. agent-ha-bridge typed without looking; so did
this host until #825. From CLI 1.0.105's own rendering code, the box is drawn one of two
ways: by default as a "rail" (`╻`, `┃` per line, `╹`) beside a `▄`/`▀` box with no prompt
glyph, and with the prompt frame off as a row between two `─` rules led by `❯ ` (or `! ` in
shell mode). Shell mode shows as that glyph, as the empty box's placeholder "Execute shell
command", or as the footer's "Shell" label or "esc exit shell mode" hint. The reply is
`refused`, with nothing typed:

* when the box holds anything, Unicode spaces included (no-break, figure, narrow no-break,
  ideographic): only ASCII spaces, the box's and the window's padding, are trimmed, by the
  worker reading the screen and by the reader. A draft of ASCII spaces alone, or of tabs (the
  CLI draws a tab as four spaces), cannot be told from padding, and reads as empty; idle, the
  footer then drops "/ commands", and the reply is refused all the same. The requesting
  client's reply result says how many
  characters, and shows what, escaped (`ShownText.Reveal`) and cut to 500 characters. That
  text goes nowhere else: the host's log and Home Assistant (which keeps it in its history)
  get the fixed reason and the length only (`ReplyReasons.Shared`), since a draft can hold a
  pasted password or token;
* in shell mode;
* in vim's normal mode (the footer's "-- NORMAL --"), where typed keys are commands;
* when the screen cannot be read, or does not show exactly one box, rail and plain counted
  together, at the bottom: its bottom edge directly over Copilot's footer row (the sidebar,
  mode, commands, shell, or file and issue hints), with nothing but blank rows under that.
  The CLI draws everything else above its input area, and code in the agent's output is
  drawn as plain text, so the agent can print rows that look like the box and its footer;
  printed above the real box, or above a dialog in its place, they are not anchored there.
  An empty box must also show "/ commands" in the footer, which the CLI draws only while
  the box is empty. Under that idle footer the CLI may draw a hint inside the empty box. One
  line of text under a footer with "/ commands" and no "@ files" or "# issues" is read as
  that hint, not a draft; the reply is typed over it and its Enter goes only once the box
  reads back exactly the reply, and a stop types no `/exit` into such a box. While a turn runs, the footer's place holds the turn's own row (spinner,
  "esc interrupt" or another Esc hint, "ctrl+q enqueue"; `LMe`'s activity layout) instead,
  never with "/ commands". CLI 1.0.106 uses "ctrl+c interrupt" or "ctrl+c stop agents"
  when the box is empty (captured live and checked against its rendering code); the Esc
  hints remain supported. That row is taken for the footer when it carries one of those
  interrupt hints or the enqueue hint, the box's own rows decide whether it is empty, and its vim and shell labels
  are read as in the idle footer, so a reply can still steer a working session. In a
  window under 80 columns (measured by the box's own bottom edge, which spans the frame) the
  turn's row leaves those labels out, and a box holding only spaces in shell mode draws as
  empty, so a reply to a working session there is refused ("too narrow to check its input
box; reply once the turn ends, or widen it"). With the
  CLI's hints hidden (`hideToggleHelp`), the idle footer is drawn empty and a reply to an
  idle session is refused; a turn being cancelled shows no hints either, and is refused.

`ReplyService` keeps one host-only background-only wait exception (`AllowBackgroundWait`;
[delivery scope](https://github.com/danswett/agent-bridge/issues/2568), Nov 30), but since
[#6307](https://github.com/danswett/agent-bridge/issues/6307) no agent delivery sets it: that turn resumes on its
own and redraws the box mid-paste, so agent messages are held until it ends. The exception's checks:
the session has no question, reports running background agents or shells, and the
safe empty main box's own footer says `Waiting for background agents` or
`Waiting for background commands`, with `esc stop agents` or `ctrl+c stop agents`
and no interrupt/edit hint. Counts, a waiting tool call or printed output alone
never qualify. These footer checks stay on both the text and Enter; a transition
to generation stops the remaining keys. Once the words are in the box, CLI
1.0.114-1.0.121 draws the same control as `ctrl+c clear input`, with `ctrl+q enqueue`
while it is processing; an active turn's `interrupt` still takes its place, so the
Enter's checks, and the post-paste read, accept that form only while the box holds
text and still refuse any interrupt or edit hint. Before #4791 the Enter refused it
and the words stayed unsubmitted in the box. Only the transcript's own new
`user.message` confirms delivery. Missing confirmation is `unconfirmed`, never
permission to type again. This is Enter, not native Ctrl+Q queue submission.

Whenever the screen shows exactly one box, refused or not, the reader also describes it
(`CopilotInputBoxState`, for #804's Clear and send): its rows, its full text and how many
lines it draws, whether it is in shell mode, its vim mode as the footer shows it (none,
insert or normal), whether it is the prompt's own box at the bottom over the footer, and
whether it is all on screen. A rail box taller than the window,
its top edge scrolled away, is described as cut off; it is refused as before. A plain box
cut off the same way cannot be told from output, so it is not described.

The box is read when the reply arrives, so a draft or shell mode is refused at once, and
read again once the typing turn has come, after the other checks. The words are held to
that read's box rows (`KeySend.Expect`), and to the footer under them (`KeySend.Checks`):
in the same attach, just before the first key, the worker reads the box's rows again, which
must read exactly so, and the footer, which must still be there (one of its own hints or
labels) and show neither shell mode ("Shell", "shell", "esc exit shell mode") nor vim's
normal mode ("-- NORMAL --"), with nothing but blank rows under it to the window's bottom, as
the reader required: the agent can print rows that read like the box and its footer, and
with only those rows held, a real box holding a draft, or a permission dialog, drawn under
them afterwards passed. The box's rows alone cannot say so: '!' then a space enters
shell mode with only a space in the box, which draws as an empty box, and Esc into vim's
normal mode changes only the footer. In a window under 80 columns (the box's bottom edge)
the footer must also not have become a running turn's row (Esc's or Ctrl+C's hint, the enqueue hint):
there that row leaves out the mode labels, so a turn starting after the read would hide
them, and it is refused as one running at the read is. Anything else in the footer (its
spinner, its hints) may change. If a check fails, nothing is typed and the reply is `refused` ("input box
changed just as the reply was to be typed"). The submit key is a send of its own, after
Copilot's 300 ms pause, held to the box's bottom edge and to the same footer checks, and
to the box's first text row not starting with '!' (the frame-off box's shell glyph): if
any fails (a dialog drawn in the input area's place, Home then '!' while the words were
typed, Esc), no submit key goes, and the reply is `unconfirmed`; the guarded cleanup
above clears only proven, unchanged host text. A box that grows down the screen with the words (a short
screen, a long reply) moves its edge too, and is reported the same way; one that grows up a
full screen moves its first text row, which then leaves the '!' check to the footer's. What
no check can close is the moment between the worker's read and the CLI taking the key: a
mode changed at the machine in that moment is not seen. The
screens the tests read are in `tests/fixtures/screens/copilot-input-box.json`, built from
the captured live screen and the CLI's rendering code, each naming its source.

## Guarded clear foundation ([#804](https://github.com/danswett/agent-bridge/issues/804))

The host-only `ReplyRequest.ClearConfirmation` seam accepts a verifier bound to the
whole escaped composer digest, rechecked with person intent, process incarnation,
G5, elevation, launch and transcript guards before clearing and again before replying.
No wire field supplies it. There is deliberately **no production producer or advertised
capability yet**: signed relay-only confirmation, default-off policy and PWA/app UI
remain follow-up slices. The pipe, HA, MCP and agent paths cannot enable it.
Clearing additionally requires host-only `ClearDraftSource`: lossless original composer
text, rechecked before keys. Screen rows alone are insufficient because their ASCII
spaces are normalized. Missing evidence refuses before keys; this source also has no
production producer. The confirmation digest and returned escrow include every space.

This first cut permits only complete, single-row, non-shell Copilot drafts that can be
returned whole within 500 escaped characters. Everything else is refused before keys.
The clear (Ctrl+End, Ctrl+U) is held to the original rows, safe footer and request freshness.
A request stale before the clear deletes nothing and returns `Stale`, without escrow.
Within the same typing slot, two consecutive empty reads must arrive within two seconds,
then the normal guarded reply path runs. Any attempted deletion returns `cleared`
(`text`, host escape `marks`, `truncated: false`), even if later guards refuse the reply.
It is never logged. Request memory binds replies to the sender and target; clear replay
additionally requires the same host verification callbacks and still-current person
intent. Before returning cleared escrow, including a settled or in-flight repeat,
the host-only confirmation callback is rechecked against the saved escaped draft
digest; a revoked confirmation returns no draft and preserves the key disposition.
Signed relay clears use their stable authorization's live disclosure check instead.
A changed authority generation is refused without escrow or progress.
No live key validation or production enablement is claimed by this foundation.

## Attachments (Copilot)

Ported from agent-ha-bridge (`hooks/daemon-replies.ps1`: `New-BridgeAttachmentPrompt`,
`Save-BridgeReplyFile`, `Get-BridgeAttachmentFileName`, `Remove-BridgeStaleAttachment`).
The phone sends each file ahead of the reply (`attachment.start`, `attachment.chunk`); the
`AttachmentStore` holds it in memory for that device, checks its SHA-256, and stages it
only when a reply that names it is about to be typed.

**Large files.** A file over 256 KiB, up to 100 MiB, comes one of two ways, and is held on
disk, never in memory or a shared TEMP:

* From a device through the relay, through the relay's **blob store**
  ([protocol/blobs.md](protocol/blobs.md)): the phone seals it with a key of its own,
  uploads it straight to Azure Storage, and names it in `attachment.start` with that key.
  The host fetches it on its own relay connection (`RelayBlobs`, at most two at once),
  opens it record by record into `<staging>\incoming\<32 hex>.part`, checks its size and
  SHA-256, and deletes the blob from the store, whether it checked out or not. A failure is
  said once, to the next `attachment.start` for it.
* From the app on this machine, in chunks over the **local pipe**
  (`sessions.attach.direct`), written to the same `incoming\` file as it arrives, hashed as
  it goes.

At most 1 GiB of these are held at once. Staging copies one into the staging folder like any
other; once typed, or dropped, its `incoming\` file is deleted, and the sweep deletes any
there no held attachment is using (all of them at start-up).

**How Copilot gets the file.** Exactly as agent-ha-bridge does it: the staged path as an
`@<path>` mention for each file, in order, then the words, trimmed, as one line, typed as
any reply is (one burst, then the submit key chosen by `mode`). Copilot CLI records such a prompt with the mentions
in `content` and one `data.attachments` entry (`type: "file"`, `path`, `displayName`,
`mentionIndex`) for each file it attached, as agent-ha-bridge's replies with images in this
machine's transcripts show. A mention cannot be quoted, so a path with
whitespace is refused rather than sent with some files missing, as there.

**Staging.** `<profile>\attachments` (by default `%LOCALAPPDATA%\AgentBridge\default\attachments`),
narrowed by `PrivateFolder` the way agent-ha-bridge's `Protect-BridgeSecretFile` narrows its
own: a protected DACL granting only the user (as owner) full control, inherited by the
files; mode 0700 and 0600 elsewhere. A link, or a folder that stays readable by anyone else,
is never written to. File names are `<32 random hex>-<safe name>`, the safe name as
agent-ha-bridge makes it (letters, digits, `.`, `-`, `_`; a 48-character stem; a short
alphanumeric extension), with one addition: for PNG, JPEG, GIF, WebP, HEIC/HEIF and PDF the
extension comes from the file's bytes, since Copilot goes by it. agent-ha-bridge gets the
same from Home Assistant's image store, which only takes real images and falls back to
`.png`.

**Cleanup.** The staged copies of a typed reply stay 24 hours (agent-ha-bridge's
`Remove-BridgeStaleAttachment` cutoff), because a working session reads a file only when it
takes the prompt; a sweep at start-up and every 10 minutes deletes older ones. It deletes only
files named as the store names them, and nothing at all when the folder has been replaced by
a link. A reply that
types nothing deletes its copies at once. Held files no reply uses go after 15 minutes. The
log says how many files and how many KiB, never their names.

**Differences from agent-ha-bridge.** Images and other files take one path each way: up to
256 KiB through the end-to-end channel, and up to 100 MiB through the blob store, end to end
encrypted; Home Assistant's image store took images of any size, and other files only up to
256 KiB. Against a relay without a blob store the phone keeps to 256 KiB and shrinks a larger
photo or screenshot to fit (see the PWA). Claude Code and Codex take attachments too (below).

## Claude Code and Codex

The keys are agent-ha-bridge's (`Invoke-DaemonReply`): one line, 300 ms, then Enter on its
own. What guards them is new. agent-ha-bridge's hooks tell it when a permission prompt, an
`AskUserQuestion` or a Codex approval is waiting; this host registers no hooks
([app-windows.md](app-windows.md)), and a reply typed into one of those would answer it
(words pick an option; Enter accepts the highlighted one). Each of them takes the input
box's place on screen, so the host reads the screen first (`AgentReplies/Composer.cs`) and
types only into an **input box that is positively on screen**, with the first send
held to those rows (`KeySend.Expect`), so nothing is typed if they change in between. The
rows are held as the worker reads them, with only the window's padding (ASCII spaces)
trimmed: Claude Code draws its prompt as the pointer and a no-break space, and held with
that space trimmed away, every Claude reply read as a box that had changed and was refused:

- Claude Code 2.1: a row starting `>` at the left edge between two full-width rules. A
  permission prompt shows indented options under one rule; an `AskUserQuestion` shows tabs
  between its rules and "Esc to cancel" beneath. Neither is taken for the box. After a turn
  Claude suggests a next prompt in the empty box, as text a screen read cannot tell from
  typed words (sessions the host launches have suggestions turned off:
  [host-launch.md](host-launch.md#remote-launch-route)), so the box is typed into whatever it shows: words someone left in it would go
  with the reply, and Claude's record of them would leave the reply `unconfirmed`. One
  exception: words starting with `/` or `!` (after whatever shows as nothing) are a command
  held for Enter, which a reply would complete and run. Claude strips invisible characters
  from what it is given and leaves the rest in its box unsent, so a reply `"\u3164/"`
  could leave a bare `/` there ([#448](https://github.com/danswett/agent-bridge/issues/448)).
  A box holding one is refused ("holds a command that a reply would run").
- Claude's top rule may carry a label
  ([#4791](https://github.com/danswett/agent-bridge/issues/4791)). The shape is a hypothesis
  from a person's screenshots of one session, where it looked like the session's name; no such
  screen has been captured. Only this counts: at the left edge, at least seven `─`, one space,
  a label of 1 to 60 characters with no box-drawing, block or control character and no white
  space at either end, one space, then one or more `─` to the end. It counts only as the
  **top** rule: the bottom is still the lowest unlabeled rule, so a labeled line never closes a
  box. Under a labeled top, any labeled line below the bottom refuses the screen; under an
  unlabeled top such a line is ignored. The dialog words refuse from the top rule down, the
  label included. A box found this way is typed into **only while it is empty** (or shows
  exactly `Press up to edit queued messages`), whatever `claudeBusyQueue` says, so a suggested
  prompt in it is refused too. The label is among the rows the first key is held to, so a label
  that changes in between types nothing. Any other line is not a rule, and the box is not found.
- Codex 0.165: the last row starting `›` with "? for shortcuts" in the footer below it,
  which Codex shows only while nothing is typed (idle or working; the box's own text is one
  of several placeholders). An approval's first option also starts `›`, but has no such
  footer and ends "Press enter to confirm or esc to cancel".

Journaled lane handoffs hold only the composer and its closing separator exactly.
Rows from the composer down get case-insensitive dialog checks and, when idle is required,
interrupt/stop checks, so unrelated output and spinner redraws do not reject a reserved
handoff. Only input matching the exact reserved prefix (apart from wrapping whitespace)
is excluded from dialog scanning; borders, labels and surrounding rows remain guarded
before every write and final submit. Authority, account, process incarnation and turn
fences remain, and an uncertain handoff never retries Enter or replays text.
Lane readiness runs the same dialog and interrupt/stop checks on an empty composer, so a
stale Idle status whose screen still shows a turn defers as `busy` before the journal reserves
anything (a dialog already hides the composer, so readiness reads unknown); the handoff repeats
them on a fresh screen before reservation.

Otherwise the reply is `refused` ("input box is not on its screen", for Codex "already
typed in Codex's input box", or a box holding a command), and nothing is typed.

**Confirmed by identity.** Claude: a `user` entry (not meta, not a subagent's, no
`tool_result`) whose content is the line, or, typed while it works, the `queue-operation`
`enqueue` with that content; the `user` entry Claude writes when it later takes a queued
prompt (`promptSource: "queued"`) repeats it and confirms nothing. Codex: an
`item_completed` `UserMessage` whose text is the line (an older `user_message` event is read
too). Each record confirms one reply. Anything else is `unconfirmed`.

**Long text (Claude).** Claude takes a long burst of typed keys for a paste: one of 1000 characters
arrived as about 300 typed and a `[Pasted text]` block, and one of 4514 lost its head (a console input
the host wrote whole, in one `WriteConsoleInput`). Replies, Lite and relay messages alike are therefore
typed as chunks of at most 100 UTF-16 units (`AgentReply.ChunkUnits`, never ending inside a surrogate
pair), 40 ms apart (`ChunkPauseMs`), the Enter only on the last. They go to the worker as one plan
(`agent-bridge-keys 4`: each chunk is a `send` with its pause), the screen check on the first
send only. 4500 characters took about 3 s and arrived whole in the probe below. Copilot and Codex are
typed as before, and a reply of 100 units or fewer is one send. Bracketed paste was not used: Claude
would hold a `[Pasted text]` placeholder, and the recorded prompt could no longer be matched to the
reply. **Owner-approved CHANGE, Nov 23 (Part of #2568).** The probe is
`dotnet run --project tools/AgentBridge.Quality -- claude-typing-probe --target-pid <pid> --injector <exe>`:
synthetic marker text typed into the builder's own disposable session
without Enter, read back from the screen and cleared; never another person's session. Claude's paste
detection depends on timing, so a machine that still folds a chunked reply shows it there first.
Build the injector first with `dotnet build src/AgentBridge.Injector -c Release`.
Defaults are `--sizes 400,1000,4500 --chunk 100 --pause-ms 40`: each size runs as one
burst and then paced chunks, waits 800 ms, reports placeholders and visible markers,
and attempts to clear the box after each probe and on ordinary failures. Forced
termination or Ctrl+C can leave synthetic text behind; inspect the disposable console.
Trimmed empty prompt rows are reported as zero markers rather than aborting later probes.
The native command launches the injector directly,
with a 120-second deadline per call; it does not launch PowerShell. Offline regression
tests exercise the plans and screen reader without touching a console.
Nonzero injector exits are reported on stderr without skipping the remaining probes
or clear passes; the command then exits 1 instead of silently reporting success.

**Long text (Codex), probed Nov 23 on a fleet machine in an idle Codex session, synthetic text, no Enter, cleared:** it does
not need chunking. A single burst of 400 characters shows as typed; of 1000, as typed; of 2500 and of 4500, as
`[Pasted Content 2500 chars]` and `[Pasted Content 4500 chars]` with the whole count, which Codex shows only after
its own paste buffering, two to four seconds later (nothing at 1.5 s). Chunked 100/40 ended the same. A reader of
the box a second after typing therefore sees it empty. Codex also ignores a control character sent as a character
(the injector's Ctrl+U, Backspace): only real key events (virtual-key code set) edit its box, so the probe clears it
with those. A stopped Codex handoff is taken back the same way ([#8504](https://github.com/danswett/agent-bridge/issues/8504)):
the submit key `Clear` is one real Ctrl+U, held to the box and cursor, pressed only while the box begins with exactly what the
sends wrote; its footer's `? for shortcuts`, shown only while nothing is typed, then proves the box empty.

**Enter again.** Claude takes a long burst as a paste and can swallow the Enter after it
(the reason for `Confirm-DaemonClaudeSubmit`); Codex was seen live to make it a new line in
the box instead. If nothing is recorded within 1.5 s, the host reads the screen and presses
Enter alone, held to the box's rows, only if the box still holds exactly this reply; at most
twice. A box still empty or showing only the start of the reply is looked at again (Codex
takes typed keys in slowly while it streams output, seen live). A prompt that has taken the
box's place, or other words in it, stop it.

**Attachments.** Claude reads a file its prompt mentions as `@<path>`, image or text, and
records an `attachment` entry with `filename` set to the path for each (seen live), so the
line is Copilot's. An image too large to go inline gets no such entry; Claude reads it with
its `Read` tool instead (seen live with 290 KiB), and a successful `Read` of the path counts
the same. That `Read` is outside Claude's working directories, so Claude may first ask at the
machine to allow it, which without hooks the card does not show; the reply is then
`unconfirmed` unless it is allowed within the wait. A reply is `delivered` once every staged path has been read (for a queued
reply, once Claude takes it). Codex does not read `@<path>` (left as words, seen live): it
attaches an image when a paste is exactly a path to one, showing `[Image #n]`. Keys that
reach it together are one paste, though: a path and the words sent 500 ms after it were seen
live taken as words. So each image path goes as a paste of its own only once the box shows
the ones before it as `[Image #n]`, and the words and Enter once it shows them all (each
waited for up to 10 s; if the box shows a path as words instead, typing stops there and the
reply is `unconfirmed`). The record must list each as a `local_image`. Codex is sent PNG,
JPEG, GIF and WebP only; a reply with any other file is `refused` before anything is typed,
and its files are kept.

## Before and after typing

In order, for every reply:

1. Platform, agent-ha-bridge, then `Replies.Check` (blank without attachments, over 16 KiB,
   a leading `/` or `!`, more than 10 attachments or a malformed one).
2. The session is live (`stale` otherwise) and is a Copilot, Claude Code or Codex session (`refused` otherwise).
3. One delivery per session (`busy`), shared with answers. Every request's outcome is
   remembered for 15 minutes from its first settled outcome and returned for a
   resend, which types nothing; an in-flight repeat waits for the same attempt.
   Authenticated person replies also use durable, sender/body-bound claims for 24 hours
   across host restarts; uncertain claims never type again. See
   [person reply history](design/reply-deduplication.md#person-replies-6411).
4. No question or permission prompt in the session as reported (`refused`: "answer that
   first", or, for one marked `answerAtMachine`, "answer it there first"). Its attachments
   are held, complete, for this device (`refused` otherwise), and are reserved for this
   reply. The process is the live agent process, and not elevated. A session this host
   launched, resumed or restored without readiness evidence is `refused`: it may
   still show a startup question, folder trust above all, that Enter would answer, and a resume's
   transcript already exists, so the check below never catches it (`LaunchService.HeldForReply`,
   #780). While following it says what the window shows: the folder-trust question (answered from
   a device where allowed, #947, else on that machine), another startup question (on that machine),
   or only "still starting, send it again in a moment" (#1018). Activity in **its own transcript
   after launch began** releases the startup hold, even if following ended unready or the launch
   is `unconfirmed`: any `user.message`, regardless of source, an `assistant.turn_start`,
   tool execution or subagent activity recorded there counts. An unconfirmed launch no longer
   pins an active session. `session.resume` alone, old transcript activity, another session's
   activity or a turn count is not evidence. With no readable transcript or no such activity,
   an unready launch stays refused; there is no timeout release. A window seen ready, or
   registration by an agent that registers only once ready, remains readiness evidence. A Copilot
   window first seen ready only after `ReadyWait` was still drawing its start: replies stay held
   as "still starting" for `LateReadySettle` (10 s) after it is seen ready, since a reply typed at
   that moment was cut partway by the next redraw and left in the box, holding every later message
   (Dec 12 incident). The lane waits and retries; nothing is typed.
   Visible trust/startup questions and open transcript `ask_user`, `permission.requested` or
   trust questions still refuse replies, even after activity; the checks below still apply. A
   session whose own transcript shows activity since the launch and has such a question open (a
   helper's `ask_user` included: it keeps replies refused for as long as it is open, by design,
   since a typed reply could answer it) is refused with words that say so
   (`FirstReplyWords.WaitingForAnAnswer`: "is waiting for an answer to a question or permission
   request, so it can't take a reply yet. Answer that first, then send this again"), never as
   "still starting" or "never showed it was ready", which a working session was told for minutes
   (#3538). A stale question a resume left from a killed CLI keeps the old words.
   Owner-approved change ([#3634](https://github.com/danswett/agent-bridge/issues/3634)):
   owner `ask_user` answer "release on any transcript activity", relayed by Chief S10,
   Nov 21, 2026, ~22:30 PT. The attachments are staged (below).
5. The single typing turn is taken, then, immediately before typing: agent-ha-bridge again,
   the session again, and its transcript: no `ask_user` from any agent without its
   completion or `human_response.recorded`, and no `permission.requested` without its
   `permission.completed`, since the last abort or shutdown. One left open when a new CLI
   resumed the session (`session.resume`, with no end written for it) still counts, since the
   new CLI may show it again without writing it again: until it completes, an abort or shutdown,
   a question the session itself asks since (a subagent's is its own, #855), or a prompt typed at the machine (`refused`, saying it was resumed). The whole transcript counts,
   since a subagent's question stops only that subagent and other work can write any
   amount after it (and the session source does not report a subagent's question): it is
   read from the start once per session, in the background as soon as the session is found
   and again as the session changes or its file is heard written (a 96 to 169 MB `events.jsonl` took 0.3 to 0.6 s, which the first
   reply after a start used to spend before typing, #599), and from where it was
   left on every later read, so the read before typing covers only what was written since. A transcript that cannot be read is `refused`, never taken to
   mean nothing is asking. A Copilot session with no `events.jsonl` yet (its folder there,
   and no transcript ever read for it) is told apart by its window (#1018). Copilot 1.0.105
   creates the file only with the first prompt, and it registers the session while its
   folder-trust question may still be on screen. There, typed words are dropped and Enter
   answers "Yes" (seen live: a reply trusted the folder). Copilot draws that question in place
   of the prompt's box and footer, never beside them (1.0.105 to 1.0.107, seen live), so the
   reply goes only when the window shows the box and its footer and no startup question is
   drawn, and the keys are still held to those rows (the worker types nothing if they change).
   With the trust question showing it is `refused` with words for the phone (`FirstReplyWords`):
   answer it first, from the phone where the host allows that for a session it launched
   (#947), else at the machine. With the window unreadable or not drawn yet it is `refused`
   as "the machine could not read the session's screen to tell it is ready for a reply" or "the machine does not see the session's input box yet, so it can't take a reply" (each ending "Send it again in a moment"; they
   name the check that failed, #3538; the clients read a reason as "The machine refused this reply: {reason}."), and nothing is typed. For a
   launch the bridge follows it names Needs you ("If it asks whether to trust its folder, that shows in Needs you")
   only where remote folder trust is on with a device approved, so a reason never promises a place that is not coming.
   A refused reply stays in the sender's box (only a delivered one comes out), so sending again costs a tap. So a session launched
   with no first prompt takes its first reply from the phone. The point read up to is where
   confirmation starts.
6. The worker types it. Nothing written is `refused`, and the staged files are deleted with
   the attachments kept for another try; a worker that stopped after its first write is
   `unconfirmed`, never retried. Either way once a key may have gone the attachments leave
   memory. The session is released for answers.
7. Up to 60 s (extended for a queued Copilot reply as above), the transcript after that point is watched for a main-agent `user.message`
   with no `source`, whose content equals the typed words with whitespace runs collapsed.
   Each such prompt confirms one reply (claimed by its line's offset), so two replies of the
   same words need two prompts. `delivered` on one whose `attachments` list every staged
   path; `unconfirmed` on one that lacks any (Copilot leaves a mention it could not read as
   text); a `session.shutdown`, or the wait running out, is `unconfirmed`, saying whether
   something else was recorded instead. The transcript is looked at again as soon as the
   session source's file watcher hears it written, and every 250 ms whatever it hears (a
   watcher drops events). Polling alone left 0.66 to 0.86 s between the prompt being recorded
   and `delivered` (#599). The same goes for Claude Code and Codex replies, and for answers
   ([host-answers.md](host-answers.md)).

**What no check can see.** Words somebody left half-typed in the CLI's input are in no
transcript; the reply is added to them, and the prompt recorded differs, so the outcome is
`unconfirmed`. agent-ha-bridge has the same exposure. A question the agent opens in the
moments between the transcript check and the keys landing would take the words; the window
is the worker's start-up, about the same as for an answer.

**What a reason says.** An `unconfirmed` reply's or answer's `reason` states only what
happened, as a lowercase clause with no full stop, naming the agent's session: never where to
look, which the client's receipt already says ("Check the conversation…", #967), and never
"check at the machine" (#995). A refusal is different: nothing was typed, so its reason still
says where the person's next move is ("answer at the machine", "reply at the machine"; Creative,
6680283740 on #995). Where the host itself failed (an exception reading the screen, typing, or
checking the transcript, or the attempt ledger unreadable), the reason is "the machine
couldn't deliver it", and the exception's text goes to the host's log only (#802). Launch and
End session reasons follow the same rule (#1021): fixed words ("the machine couldn't start the
session", "the machine couldn't end the session"), with their "check at the machine" tails
where they had them (#467), and the exception's text in the host's log only.

## Progress and timings

A client that saw `sessions.progress` and sends `"progress": true` hears the reply's stages
before its result ([v1-sessions.md, Progress](protocol/v1-sessions.md#progress)): `received`
as `SessionService` takes the request, before step 1, and `typed` once every key of step 6 has
gone, with `working` when the session was working then (not proof it was queued).
Queue delivery adds `queued` only after Copilot's turn-row evidence, never as a final
outcome. The result then carries `timings`: `typed`, `recorded` (the agent's
own timestamp on the prompt that confirmed it) and `confirmed`, in ms after receipt. A resend
of a reply still being delivered hears the stages it has reached. Frames are queued without
waiting, so a slow or closed channel never holds up the typing.

### Timings

The host log's timestamps are to the second, too coarse to say where a reply's second went
(#597). So every reply, and every answer ([host-answers.md](host-answers.md)), logs one line
of its stages in ms after the request reached the delivery, progress asked for or not,
correlated with the outcome line by the request id's first 8 hex digits. When it reached the
delivery is given in UTC, ISO 8601 with a `Z`, to the millisecond, as diagnostic timestamps
are (the owner's rule on #611): it reads the same on every machine and against agents'
transcripts, which are in UTC too. The log's own prefix stays local time to the second.

```
reply 0b7e3c1d to 99999999: delivered
reply 0b7e3c1d timings (ms after 2026-11-04T06:56:28.441Z): checked 2, turn 3, inject 4-25, typed 25, recorded 1190, confirmed 1361, settled 1361, sent 1362
```

| Stage | When |
|---|---|
| `checked` | The checks before the typing turn passed (steps 1 to 4) |
| `turn` | The single typing turn was taken (step 5) |
| `inject a-b` | The first worker started and the last finished, an Enter pressed again (Claude and Codex replies, Claude's review screen) included |
| `typed` | Every key went; `working` follows it when the session was working |
| `recorded` | The agent's timestamp on the prompt that is the reply |
| `confirmed` | The host matched it (`delivered` only) |
| `settled` | The outcome was known |
| `sent` | Its response left on the channel or pipe of the request that started it (`not sent` if it could not); absent for Home Assistant's, which has none |

A stage not reached is left out: a reply refused at step 1 logs only `settled` and `sent`. The
receipt time is UTC, unlike the log's own local-time prefix, so a line is matched to the lines
around it by its request id, and its times to an agent's transcript as they are, without an offset.

### Confirmation, measured (#1025)

Replies go unconfirmed more often than they fail to arrive, so each reply whose keys went and
whose confirmation ran logs one more line, to measure how long each agent takes to record one:

```
reply 0b7e3c1d to 99999999 confirm: copilot, working, typed 25, recorded never, timeout 60 s, unconfirmed
reply 0b7e3c1d late: recorded 93120
```

The agent; whether the session was `working` or `idle` when the keys went; `typed`, when the
last key had gone; `recorded`, the agent's own time on the prompt that is the reply (`~` and the
host's time where its record has none, `never` if it was not found by the timeout); the timeout
in force; and the outcome. Times are in ms after receipt, as in the timings line. Never the
reply's words.

A reply that timed out with its prompt not found (not recorded, or another message recorded)
keeps its outcome, and the host keeps looking for its prompt, without taking it, for five minutes
more (`ReplyOptions.LateWatch`, every 5 s), and logs a `late:` line: when it was recorded after
all, or `not recorded within 300 s more`. The native quality CLI's `reply-confirm-delays` reads these lines
from the host's log, read-only, into the delay from `typed` to `recorded` per agent and state. It
counts a reply as never recorded only once its late watch is known to be over (its `not recorded`
line, or a log line 300 s after it with no host `stopped` or start line in between); the rest, still
watched or not observable (transcript unreadable, host stopped or started within the watch), are
reported apart.

Run `dotnet run --project tools/AgentBridge.Quality -- reply-confirm-delays` to read every
profile's `host.log.1` and `host.log` (under `%LOCALAPPDATA%\AgentBridge` on Windows,
`~/.agent-bridge` elsewhere), or under an absolute `AGENT_BRIDGE_PROFILE_ROOT` override;
a relative override is refused without falling back. If you redirected the old script with
`LOCALAPPDATA`, use `--path FILE` for those copied logs instead. Repeat `--path FILE` for
explicit logs; add `--as-json` for JSON
instead of the table. Both formats retain the per-agent/state counts, percentiles and timeouts.

## Messages from other own-agents (AP5-lite, #1353)

**Current addressing (ID-first).** [Message delivery](message-delivery.md#overlap-and-dependencies-named-before-any-code),
updated by [PR 3606](https://github.com/danswett/agent-bridge/pull/3606), owns the addressing
contract: sends target a session ID or role ID; names are display only and never route.
A stale or unknown ID fails loudly and holds, naming the target ID, with no name, substring
or HA fallback. A role ID requires exactly one verified live holder; none or two refuses.
Role-ID code, claims and succession remain paused under [role-ids.md](design/role-ids.md);
this is not a claim of built role routing. [Issue 3607](https://github.com/danswett/agent-bridge/issues/3607)
tracks legacy lookup reconciliation. The AP5-lite wire target forms and refusal codes remain
defined by [agent-lite.md](protocol/agent-lite.md#the-plain-limits); that runbook's historical
HA-fallback wording does not authorize a fallback for ID-first messaging.

`LiteDeliver` types a verified lite message into one idle Copilot session (never one in the [background-only wait](protocol/agent-lite.md#copilot-background-only-wait), #6307) behind a one-line provenance marker (sender machine, session, request id). It refuses, typing nothing, with `notReplyTarget` (not a live launch here, in any permission mode, while `agentMessaging.allowAllLaunchedTargets` (on when absent, #5884) is on or `agentMessaging.allowAllTargets` is on and the exact target session id is listed in `agentMessaging.allowAllTargetSessions`; text unbound, empty, over 4096 characters or with a request id that is not a UUID), `busy` (not idle, or over 6 messages a minute per session), `composerNotEmpty`, `noSuchSession` or `notSameAccount` (the host's current account is no longer the one the envelope was signed for, checked on admission, after the typing slot is taken and just before typing starts). The target is the full session id or, as the roster and `fleet.find` publish it, the node id `agent_bridge_<16 lowercase hex>` (#3399); a node id is used only when exactly one live session maps to it and discovery is not held (`ISessionSource.Held`, read before and after the scan, and the node id re-resolved after the typing slot is taken and once more just before typing starts), and every later check (gates, allow-all list, rate, typing) uses that session's full id. Zero or several matches are refused as `noSuchSession`. Its host-only `RequireIdle` condition makes `ReplyService` re-check idle (the background-only wait is not idle) after taking the typing slot; a session that became busy while waiting is refused as `busy`; the refusal stays a failure, not permission to retry over HA. A person's reply can still reach a working session. There is no retry; queueing into a working Copilot session (Ctrl+Q, confirmed only by `delivery:"queued"`) happens only on the delivery lane behind `agentMessaging.copilotBusyQueue` ([busy-session delivery](design/busy-session-delivery.md), #6154). Gates (`IReplyTargetGate`) are OR-composed in `LiteComposition`; the log line carries sender, target, request id and outcome, never the text.

Permission mode does not decide receipt (#6159): an `ask` launch receives under the same grants
(the exact-id grant above, or `agentMessaging.allowAllLaunchedTargets`, on when absent since
#5884 with messaging explicitly on) and guards as an allow-all launch, including queued
dispatch/recovery. The forced-ask gate (`forcedAskUnproven`) governs only answering protected
prompts, not message receipt. An `ask` launch never has a person's draft sent with a message
(#6176): even without a lane, an `ask` Claude or Copilot target (or one whose launch mode is momentarily
unknown) needs a strictly empty composer at preflight and again in the typing slot (`RequireEmptyBox`), else `composerNotEmpty` with no keys,
and is typed through the guarded handoff (a working Claude under `agentMessaging.claudeBusyQueue` too), so a draft typed partway stops it before the next chunk or Enter; Copilot's complete post-paste composer is pinned to Enter only on one row or as the renderer's own soft wrap (a person's hard newline or blank row sends no Enter, recovery included). Claude's readback removes only its two-cell prompt gutter and trailing ASCII screen padding: blank rows and extra continuation indentation are edits, and only wrapping proven in display cells (East Asian wide characters count two) may drop one space (Code 2.1.334 reserves four rule cells for input layout/cursor); joined, combining or invisible characters cannot prove a wrap, but still match exactly on one row. A Copilot message too large to verify in the visible composer is refused as `tooLargeToVerify` before any key, measured after control characters and newlines collapse to spaces as they do for typing. A swallowed Enter gets the handoff's one fenced recovery Enter; recovery takes shared lifecycle admission and holds it through typing and confirmation (the Enter's record is awaited keyless for the confirm window, so one the agent takes a moment late is delivered), so a host stop cannot declare quiet before it finishes or admit a later recovery. Allow-all legacy behavior is unchanged.

Each evaluated gate also logs its name, decision and refusal reason with the target and request id,
never message text. An allowed gate ends evaluation; otherwise every refusal is recorded.

That is the unchanged AP5-lite contract, not the mode-capable queue-reply v1 path.
#2468's Q35 supersession does not remove `RequireIdle`; Lite queueing exists only behind `agentMessaging.copilotBusyQueue` (#6154).


## Native `send` outcomes

`agent-bridge-host send` prints exactly one JSON receipt to stdout. Its `outcome`
and process exit code are paired, for both `--session-id` and the explicit
`--machine` / `--session` form:

| Outcome | Exit | Meaning |
|---|---|---|
| `acknowledged` | 0 | The host returned `delivered`, confirming delivery, not completion of the recipient's work |
| `queued` | 6 | The host returned `queued` or `pending`; accepted but not confirmed delivered. Do not resend |
| `refused` | 1 | The host returned `refused`, `off` or `undeliverable`, or validation/authentication failed before sending; inspect `code` |
| `unconfirmed` | 2 | Delivery is uncertain, including a lost or malformed answer after sending. Do not resend |
| `notSent` | 8 | A vouched busy (`busy`, or the receiver's `inbox-busy: …`) lasted past every retry; nothing was taken (code `busyExhausted`). Resend later |

These are CLI words only: `agent.send`, MCP, the journal and protocol retain their
existing outcomes. Request/correlation IDs and public codes are preserved. A
terminal `discarded` result is reported conservatively as `unconfirmed`, with no
private discard code and no resend.

All argument refusals now exit 1, including the explicit-machine form that
previously used 2. A vouched `busy` refusal retains the existing bounded retries
(30, 90 and 180 s) only when the host proves `nothingSent`; exhausted retries
print `notSent` with code `busyExhausted` and exit 8. A receiver inbox that is
full (`inbox-busy: …`, such as `backpressure: session`) takes nothing, so the
sending host refuses it with `nothingSent` and the CLI retries it the same way;
it is never `queued` (#10725, Dec 30, 2026, when it read exit 6 and mail was
lost). A `--reply-to` send is not retried: its reply marker may already be used
(#10732). Only a refusal known to precede the inbox
taking custody is vouched; an inbox that failed part way or is unavailable may
have taken the message and reads `unconfirmed` (exit 2, do not resend), as does
a not-owned answer read before the request ID check, or a `--request-id` retry
while its earlier attempt runs. Once that attempt ended busy, it is busy again.
MCP `send_to_agent_session` does not retry: it returns that refusal with
`nothingSent`. `unconfirmed`, `queued` and unknown or
lost send results never start another send or fall back to another route.
Diagnostics go to stderr, not additional stdout receipts.

## Agent replies (#720 slice 4, #1335)

`AgentMessageText.Frame` builds the one line typed into a session for another agent's message: `[Slipgates · from an agent on <machine> · not typed by your user] <words>`. It is pure and nothing calls it yet; slice 4's reply wiring will.

- **Header.** Only this host's own machine name goes in, never the sender's session title. The name is cut at 64 characters; `[`, `]`, `"` and `·` (and their look-alike brackets) become `(`, `)`, `'` and `-`, and control, hidden and zero-width characters are removed, so a field cannot close the header or start another.
- **Words.** NFKC-normalised with control and hidden characters removed; newlines and U+2028/2029 become a space, so the result is one line. A bracket followed by the product name, in any case, full-width, with look-alike brackets or letters (a bounded table, not the UTS #39 data) or zero-width joiners, is typed as `(Slipgates`. Other bracketed words are left alone. A token-initial `@` (start or after a space) is typed as U+FF20; a mid-word `@` is not.
- **No prefix.** The same escaping applies, and a leading digit or letter gets one leading space so it cannot answer an option prompt.

This is hygiene, not a security boundary: a model may ignore the marker, and a sender's words may still persuade (design/agent-principals.md §6.4).

### What a refused reply shows (#804 slice 2)

A reply refused because a complete, non-shell Copilot box holds words (refusal `Occupied`)
also returns `input`: the box as the host shows it (hidden characters escaped, host `marks`),
capped at 500 characters, `truncated`, `mode: "text"`, the SHA-256 `digest` of the whole
escaped box, and `clearable`. Only a reply classified as a person's (the same `Steer` provenance the clear requires) gets `input` and the draft in `reason`; an agent, an MCP child or an unclassified sender gets the reason with the draft's length only (`ReplyReasons.Shared`). **Lite never shows the box:** the Lite refusal stays the content-free `composerNotEmpty`, because the box may hold a person's draft that an agent must not read; it may later say only that a person can clear it. Slice 2 only showed. `clearable` is true only for a person-class reply, for a one-row box that fits whole, to a relay device the policy `replies.clearAndSend` and the approved devices accept (slice 3b below); otherwise false. In slice 2 no key is
sent, and nothing is cleared. A cut never splits an escape or a surrogate pair. Shell mode carries no `input` yet. A full Claude or Codex box refused as `Occupied` returns the same `input` to a
person-class reply, with `clearable` always false, since only a Copilot box is cleared (#5802); everyone else gets no `input`. The signed clear and policy follow in later slices.

### Clear and send is wired (#804 slice 3b)

A reply through the relay from an approved person's device may carry `clear`, the command it signed for the box it was shown
(`session.reply:clear`, `target.shown` the `input.digest`). The host checks it with `ReplyClearConfirmations` (relay only, device that signed,
pwa or app kind, approved device, pinned person key, this session, this reply's own request, 5 minutes, and the digest of the box **as read now
in the typing slot**), then runs the guarded clear of the foundation. `replies.clearAndSend` is `off` by default, so nothing clears until it is `confirm`.

**The draft source is the screen (the owner's option A).** The draft is the box as the typing slot's screen read shows it. The one loss is
**outer whitespace**: trailing spaces cannot be told from the row's padding, so leading and trailing spaces are not kept. The digest, the text
a client shows to confirm, and the returned `cleared` text are all that same text, so a person confirms exactly what is deleted as shown. Interior
spaces are kept. Clear is not offered for a visibly working box; its draft is still shown. Everything else the foundation requires stays: Copilot, person intent, one row, at most 500 escaped characters, rows pinned to
the keys, two empty reads. The local pipe, MCP, Lite and Home Assistant lose any `clear` and cannot supply a confirmation or a draft.

A byte-identical signed resend on the same current person-pin generation returns the original outcome and `cleared` without another
clear or reply, including while the first attempt is pending. Fresh ingress/verifier callbacks do not change that identity. The host
revalidates the pin generation, person intent, policy, device approval and signed command before lookup and before returning draft text;
revocation or a changed sender, target or wire request discloses no remembered draft.
An expired signature also discloses nothing; a foreign replay, even with `clear` omitted, does not claim that no earlier keys went or advise a new-request resend.
