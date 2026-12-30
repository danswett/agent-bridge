# Message delivery: envelope, lanes and journal (#2568)

**Unanchored Copilot recovery ([#6307](https://github.com/danswett/agent-bridge/issues/6307)).**
A parked handoff keeps its existing ownership proof across an `unreadable` look
only when a complete, nonempty box is still drawn without a recognised footer
anchor and its content matches all or a prefix of the owned words. That look
sends no keys and grants no new ownership. Once the box is anchored again, a fresh
look must pass the existing transcript, authority, mode, content, worker and
per-key fences before any recovery action; retaining proof never permits blind
typing, replaying the words or an additional Enter.

Interrupted Copilot handoffs retain request-bound native prefix proof in memory: positively absent submission (including the host's final check refusing Enter before any key) and proven worker exit permit one fenced Enter on a complete paste from the Enter path only, judged on a fresh screen and live state, logging `lane recovered`; the original UUID is journaled delivered only once the transcript records its words, which every later lane pass reads without keys, even behind a person's draft or after an empty box freed the lane (a released lane is watched for 5 minutes, as long as the host's late watch; after that its sends are still read, keyless, on any later pass for that session for 24 hours, and a change of that session alone starts such a read with no screen read, at most 256 such watches, #6858), until another prompt, session end or an unreadable transcript (#6110). A recovery look at a box still drawing the start of the owned words keeps them for the next safe point, and each refused look logs `lane resume <request> refused=<why>` when the reason changes, and the same reason again every 10 minutes marked `still`. A held clear names its own cause (`unrecorded`, `busy`, `capped`, `wrap-unmatched` or `narrow`); `capped` and `wrap-unmatched` add the box's shape as counts only (`lines=`, `height=`, `owned=`), never its words. A park that lets its proof go logs `lane resume <request> released: <why>; session <status>` once: the box read empty (noting `after ours was taken out` or `under a turn`, and whether the transcript recorded the words), or recorded in the transcript. A box read empty under a turn or background wait does not let the proof go (`refused=emptied-under-turn`): live, a box read empty mid-turn showed the host's words again afterwards, and with the proof gone they blocked the lane as `composerNotEmpty` for good. The proof goes on an empty read at idle, a transcript record or the host's own clear; words drawn again after the turn are taken back out as above. #6401: a partial paste's owned words are also kept on disk (`<host>\paste-residue`, one DPAPI CurrentUser file per request, removed as soon as the proof is spent, pruned after 7 days). After a host restart, a record whose session still runs in the same process (id and start time) parks that lane again with a clear-only recovery (`lane resume <request> restored after a host restart`): it takes out only exactly those words, with the same fences, never Enter or a redelivery, and the original stays unconfirmed. A record for another process is dropped; one whose session is not seen yet is kept. A busy look no longer waits on an interrupted prefix, where a person could type after it and submit both (#6199); partial pastes and interrupted Ctrl+Q attempts use this same clear-only recovery even at idle ([#6266](https://github.com/danswett/agent-bridge/issues/6266)): when the footer shows no generating turn (idle, background-wait or stop-agents) and a fresh box draws exactly the owned prefix, on one row or soft-wrapped as the CLI wraps it (each break a dropped space where the next word did not fit, or a full row cut mid-word), in a framed or, by owner decision (A) of Dec 12, a plain box, the host sends one fenced Ctrl+End, Ctrl+U, which deletes the whole unbroken line however it wraps (never Enter or Esc; same authority, question, uncertain-worker and footer checks up to the key), logs `lane resume <request> removed <n> owned characters`, and stays parked until the next look reads the empty box and frees the lane; their UUID stays unconfirmed. Owner decision (A), Dec 12: when that empty look also finds nothing recorded since the handoff, each parked send is offered again under a fresh UUID with the authority it was admitted under, through every normal lane gate (a lapsed authority refuses it); never with Enter on the old prefix. Its saved payload is rebound to the fresh UUID (so it survives a restart and takes the mailbox route when eligible), an FYI stays FYI, a topic is not carried (so a late replacement never supersedes a newer update), and a granted urgent agent send goes normal, a fresh UUID not spending another grant. A durable send whose payload cannot be read then stays unconfirmed rather than being offered memory-only. Any look that reads the box non-empty or unreadable after the clear spends that proof, so text a person restored is never offered again. An active turn, a box with a hard newline or any row that is not the CLI's own wrap of the owned words, a box at its row cap, or a window under 80 columns whose turn or background-wait footer hides the shell and vim labels gets no key and waits; a clear refused before any key reached the console keeps the prefix owned for the next look, while one that may have sent keys gives it up; anything a person added parks `foreign-draft` untouched. Doorbell rings (#6191) are short, park `composer-unverified` on their own path, are never re-typed and get at most one Enter on their own exact prefix; past the 150 s park bound at an idle prompt, a ring cut short or past its re-entries has its own words (a start of its pointer on one exact row of its incarnation's box) removed the same way, at most twice, and then rings afresh, logging `doorbell cleared: reason=own-words-left`; a probe left in the box is removed the same way ([doorbell-mailbox-delivery.md](design/doorbell-mailbox-delivery.md)). Fresh UUIDs drain after positive empty observation; the `lane-parked` error, reason, queued count, oldest remaining item and "clear the input box at the machine" persist until drained. A send whose keys went but whose outcome is not delivered parks the lane even with no handoff proof (journal reason `typed-unconfirmed`, wire reason `composer-unverified`); it never types again, and only a positively empty composer read more than the 3 s screen age after the park unparks it. Until then its receipt reads `unconfirmed: typed-unconfirmed since <time>`. #6858: when the agent took the keys but recorded nothing in time (a busy Copilot session queues what it is sent and clears its box, then submits it at the end of its turn), the park also reads the transcript, keyless: the words recorded at any later pass journal the parked sends delivered, so the receipt follows, and an empty box with nothing recorded yet frees the lane under the same watch as above. Only the first prompt recorded after the handoff can be ours: another prompt first (even one followed by a copy of our words), the session's end or an unreadable transcript leaves them unconfirmed, and that first answer is final (a normal lane send waits for an idle session, so an earlier one is recorded before the next one's boundary; a person's prompt queued ahead of ours fails safe as unconfirmed). A send that proves no key went does not park. #7798: a reserved send whose handoff proves no key went (a fence, a screen change or an injector that never started stopped it before typing) is offered again under a fresh UUID exactly as a cleared park is, through every normal lane gate; the original is journaled unconfirmed with reason `nothing-typed-offered-again` and raises no `not retried` notice. A send offered again this way that again types nothing is offered at most 3 times in a row, then ends unconfirmed as before. An unreadable or nonempty composer without recorded ownership proof also shows `composer-unverified`; a proven `foreign-draft` reason survives later screen deferrals. Foreign or unverified text is never submitted; safe-point and timer retries preserve journal uncertainty, and an uncertain worker stops delivery per [unconfirmed-handoff-safe-point.md](design/unconfirmed-handoff-safe-point.md). Registry compatibility follows [roster.md](protocol/roster.md#session-registry-each-machines-sessions). Typed backlog expiry, topic supersede and the summary line shipped in [#6158](https://github.com/danswett/agent-bridge/issues/6158) (Hygiene, below).

**One owner-approved extra Enter (Copilot, MSGREL-4A).** OWNER DECISION 2026-12-06 15:1x PT: "the host may press ONE more Enter on its OWN fully typed text ONLY when the composer holds EXACTLY its reserved words, after a transcript re-check, claimed once per attempt." It applies only to a whole Copilot handoff whose words and Enter were all written (count and fingerprint) but whose prompt was never recorded while the session stayed idle (a busy session queues it and clears the box); the lane parks `composer-unverified`. At its next safe point the host presses one fenced Enter only when all hold: the transcript still holds its pre-handoff boundary (same file and bytes) at exactly that length, measured on the opened stream, at every recovery step (including its first, keyless read for the record), at every confirmation-wait poll and every late-watch look and again just before the key (any advance, shrink, replacement, creation-time change, sighting of the record or read error relinquishes for good, even if the file is later put back); a fresh complete safe main box draws exactly the reserved words on one row (only the glyph and one padding space dropped; a hard newline, changed or leading whitespace, a wrapped or multi-row box, words ending in whitespace, or an unreadable box fail closed without keys); the session is idle with no question or uncertain worker and sender authority is current; and the attempt's one claim is unused. The claim is spent before the key, `lane recovered` is logged, and the original UUID stays unconfirmed unless the transcript records the words (#6110). A trailing space a person adds draws as nothing and cannot be told apart: OWNER DECISION 2026-12-06 17:36 PT accepts this residual, and any visible edit still blocks the Enter. **Claude and Codex (MSGREL-4B)** get the same one Enter under the same transcript, claim, idle and authority fences, once the whole handoff's words were proven in the box just before its Enter went: the fresh box must be the input box alone on screen with one drawn input row reading exactly the prompt glyph (Claude `>`/`❯`, Codex `›`), one padding space and the reserved words, and the turn/dialog checks of the handoff itself still pass; an empty box releases the lane, other words park `foreign-draft`, and anything else parks `composer-unverified` without keys. On both paths the last fence runs inside the injector worker's attach (#5993): once attached, the worker asks the host before the Enter, and the host re-checks authority, uncertain workers, idleness and the transcript boundary there; any failure, refusal or lost answer ends the worker with no key. For Claude and Codex, once that Enter went the host watches the transcript from the handoff's own boundary, as the send's confirmation does; if the agent records the words, the parked sends are journaled delivered and the lane unparks (#4791 item 4), else it stays parked until a positively empty box.
Status, 2026-12-03 PT: Phase 1 S1-S6 include production Lite composition, dispatch, notices and shutdown wiring; `agentMessaging.laneDelivery` is on when absent, for fresh and upgraded hosts alike ([#6160](https://github.com/danswett/agent-bridge/issues/6160), see host-config.md); a person's explicit `false` stays off. Native queue qualification remains unwired. Inputs: #2568
rulings 6867525734, 6867631192, 6867667571, 6867669427; owner evidence 6867540072. **Change**: a departure, with ID-first addressing approved below.

With the flag on, authorized Copilot, Claude and Codex sends with a verified process binding are held in the **host's** protected queue as `queued`.
The Fleet messenger, `slipgates-fleet/tools/reply-session.ps1`, returns exit 6:
accepted, not yet delivered; never resend or fall back to Home Assistant.
This is not the historical HA-only `agent-bridge/tools/agents/reply-session.ps1`;
the two helpers' exit codes are not interchangeable.
The host waits for a positively idle session (a Copilot turn in the
[background-only wait](protocol/agent-lite.md#copilot-background-only-wait) is held until it ends, #6307), with a positively empty safe main input box,
then makes one fenced, journaled batch handoff. A footer saying waiting-for-background marks a running turn
that resumes on its own, so no agent delivery is typed into it. An already-idle session
with positive background counts also accepts a stop-agents-only footer without that wait label.
`SubmitGuard` owns this distinction for owner, queued, legacy, retry and final-send checks;
its matching per-key checks never admit interrupt/edit/enqueue hints as idle-background evidence.
Unsafe or unreadable composers are unknown, not drafts. Queue screen deferrals log the coarse
reason, tri-state idle/empty readings and only a recognized footer category, at most once per
session per minute; no footer, draft or message text is logged. An unanchored Copilot
box reports `footer=unknown anchor=<code>`, where the closed reason is `cutOff`,
`noFooterRow`, `blankFooter`, `notFooter` or `rowsBelow`; these name a missing or
unsafe anchor, never the row's text. No live footer qualification is claimed.
A Copilot box the host could not check (not found, unanchored, too narrow or without its
idle commands) also keeps a local sample in `<profile>\logs\composer-samples` (#6307),
at most once per session per minute and never sent over the wire: the session id (a digest
for any name that is not a GUID), the CLI version, the anchor code, rows read and the longest
row's length, then at most the last 80 rows of 240 characters, every letter and digit masked
except whole footer labels the CLI itself draws on the row under a whole box, so typed, drafted
or reply text, tokens and paths keep only their shape. The newest 20 samples are kept; when
the oldest cannot be deleted, no new sample is written. A sample that cannot be made is only
logged; it never changes the lane's reading or what delivery does.
Generating turns, unknown/unreadable screens, drafts and questions keep the item waiting.
After two continuous minutes of positively observed draft blocking, the session card
says "Queue blocked by a draft in the input box". Session list/get and subscriptions
carry `queueDeferral` with reason, since, oldest pending time and its age at the last
diagnostic update (at least once/minute while retrying). This read-only projection uses
the shared guard's verdict; unsafe/unreadable boxes never become drafts, and recovery
or a new queue episode resets the continuous draft timer. An observation gap over ten seconds
expires the snapshot and restarts that timer. No draft is cleared or overwritten.
This changes host handoff readiness only, not native queue capability, retry or replay authorization.
The [urgent CLI and capability path](protocol/agent-lite.md#urgent-cli-and-priority-authority) can steer a working Copilot at its next tool boundary, with the same empty-composer and protected-prompt fences.
This is node-bound durable acceptance, not native Ctrl+Q submission: all native queue capabilities remain Unknown.
Claude and unqualified Codex normal sends wait for positive idle and a strictly empty
composer; the legacy Claude busy-queue switch cannot move them onto its mid-turn path.
Positive idle also needs the screen's handoff checks: a stale Idle status over an
interrupt/stop footer defers as `busy` before any reservation; a dialog hides the composer,
so readiness reads unknown and delivery still waits.
They share FIFO batching, journal reservation, authority/process-generation fences and
draft deferrals. Handoff text is reserved before keys and confirms only by its exact
new transcript prompt. Host handoffs never retry Enter, except the one owner-approved Enter above for Copilot, Claude and Codex handoffs; uncertainty never replays keys.
The prepared Codex native path selects Tab, never Enter, and waits for the matching
taken UserMessage, not a key-write success or an invented queued receipt. It remains
unreachable until exact adapter/terminal qualification is supplied; there is no new
Verified capability or live-CLI evidence. Urgent keeps Enter steering, not stop keys.
A restart recovers authenticated never-handed-off payloads after rechecking account, process and current launch/grant authority.
A possibly handed-off item stays `unconfirmed` unless verified delivered,
with no blind key replay. The failed-stop limitation below still applies.

When a lane records delivery, its terminal journal time travels as optional `at`
through the receiver acknowledgement, local `agent.send` reply and CLI JSON result.
It is UTC ISO 8601 and remains the original delivery time on a reoffer or after restart.
Other outcomes, older hosts and deliveries without a recorded time omit it; no layer
substitutes its own clock. Older consumers may ignore the additive field.

## Native expected-reply foundation (S12a; https://github.com/danswett/agent-bridge/issues/5292)
`ReplyExpectations` is an unwired durable engine, not completed S12 or an idle-reaper
permission. It records a fresh correlation, account, full local sender session,
AP1 PID/start incarnation and addressee device/full session before returning.
The private profile snapshot is flushed and atomically replaced; one live store
owns it. Damaged state fails closed; failed writes retain the previous live state.
Queued, held and unknown evidence never clear a marker, including across restart.
Clearance requires verified delivery and a later Working observation attributed
to that exact request and incarnation, or a separately authorized person stop.
A marker unsettled a day after it was written expires (https://github.com/danswett/agent-bridge/issues/6430):
open and each new marker reclaim expired ones, so a full file refuses only while every
marker is younger; open also deletes temp writes a crash left. No eviction,
routing, grants or session termination are introduced.
S12b owns CLI/wire, verified attribution, queue recovery and production wiring.
First S12b slice (https://github.com/danswett/agent-bridge/issues/5658):
`send --session-id <id> --expects-reply` has the host write the marker
before delivery and print its `correlation`. Only an agent session caller with
a full session id and live incarnation may ask; the CLI sends the addressee's full
session id, taking it from the checked `fleet.find` row when given a node id, and
refuses with `badSessionId` before sending when no full id names the routed node.
Off, undeliverable or a refusal the sending host made before anything left it
withdraws the fresh marker. Any receiver refusal (`deliveryFailed`, or `busy`
or `notReplyTarget` when keys may have been typed), any other outcome or an
error keeps it. `expectsReply` must be a
JSON boolean or the send is refused (`badExpectsReply`) before audit or delivery.
A kept receiver refusal reports `unconfirmed` (exit 2, do not resend) with its
code and correlation; busy refusals keep markers until they expire.
A refusal the sending host made before anything left it carries
`nothingSent: true` and stays `refused` (exit 1). An older host ignores
`expectsReply`, writes no marker and cannot tell its refusals apart, so the CLI
reports any `refused` without `nothingSent` (such as `deliveryFailed`, `busy` or
`notReplyTarget`) as `unconfirmed`, keeping its code. Any other possibly sent
reply without a correlation also reports `unconfirmed`.
Limits: the host checks only that the full id names the routed node, and a
marker binds the account signed in when it is written, even if a sign-in
switch lands mid-send. `ReplyMarkers.Delivered` and `Observe` route settlement to
the shared store; the inbound reply attribution that calls them comes later.
`HasOutstanding(account, sender, incarnation)` is the read-only roster seam for
https://github.com/danswett/agent-bridge/issues/5316; inject the shared store's query.
An incomplete process binding returns unknown (`null`), not a false clear signal.
R8n's protocol-surface ruling: `--reply-to` will be authenticated-channel metadata
like priority, checked against verified sender and persisted local AP1 PID/start;
it is not signed data. S12a does not change the signed envelope or ship the flags.

S12c (https://github.com/danswett/agent-bridge/issues/5659): `send --reply-to <correlation>`
claims the asker's marker durably before receiver delivery. Only the recorded
addressee/account/device, original target and persisted AP1 incarnation match.
A repeat refuses `replyMarkerUsed`, even with the same request id after restart;
only an authenticated in-memory replay may query its existing delivery without a new offer.
An absent or already-reclaimed marker refuses `replyMarkerUnknown`; a retained
expired marker refuses `replyMarkerExpired`, and a wrong binding refuses
`replyMarkerBinding`. Claims survive restart and retain the outstanding marker;
they never stand in for delivered plus attributable Working. Delivery/Working
attribution remains unwired. Any admitted attempt keeps the claim, even a delivery
refusal that typed nothing. `--reply-to` therefore never automatically retries busy;
it preserves the first refusal instead of replacing it with `replyMarkerUsed`.
This metadata uses the authenticated Lite channel, not the relay store-and-forward
route, which has no reply metadata contract yet. An older host that ignores it
cannot produce a confirmed successful CLI outcome.

## Ruling deadline planning (part of https://github.com/danswett/agent-bridge/issues/5316)

`RulingDeadlines` is an unwired, side-effect-free 15-minute planner over an existing
`ReplyMarker`, with an injected clock. It returns the original question, its fixed
deadline, a named current-owner route and, at expiry, a Chief escalation record
keyed by the question correlation and deadline. Re-evaluation does not restart
the clock. An attributable answer at or before the deadline prevents escalation;
a later answer retains the expiration record and its ask-to-answer duration.
The record describes a deadline crossing, not an attempted or delivered message.

The caller must supply authenticated, fresh current-holder and Chief routes,
including a verified successor when the original owner ended or handed over.
Each route carries the device, full session and exact process incarnation;
unknown PID/start bindings refuse a plan rather than routing by a short node.
Routing changes preserve the original question's attribution and deadline.
Missing/incomplete routes or nonchronological evidence refuse the plan. This
planner neither verifies holder authority nor sends, clears or persists markers;
`ReplyExpectations` remains their sole producer/store. A caller must retain the
answer event and plan if it needs history after the marker clears.

Production composition, the `awaitingAnswer` roster projection, authenticated
successor resolution, explicit decision-by acknowledgements, durable escalation
delivery/deduplication, the 30-minute owner card and KPI publication remain later
slices. No automatic escalation, live routing, end-when-idle hold or completion
of the issue's acceptance drill is claimed by this foundation.

## Native pending-queue read (part of https://github.com/danswett/agent-bridge/issues/4891)
A person's `session.get { id, include: "queue" }` can observe a bounded snapshot of
the current host lane: sender display, queued time/age, priority, normalized body
size and first-line preview. See [the read contract](protocol/v1-sessions.md#sessionget).
This is observation only: no dispatch, admission, journal write or authority changes.
The existing lane must already be built and enabled; otherwise availability is false.
The read projects session-indexed pending journal records with loaded authenticated payloads,
without scanning other sessions or retained terminal history; normal
startup recovery restores eligible never-handed-off messages, previews and explicit
full text after restart. `durable` is true only with recoverable protected payloads
for every pending entry and a certain journal; memory-only offers or unloaded journal
entries keep it false. Unavailable payloads are excluded from the count and messages.
Recovered previews use the first 160 UTF-8 bytes of the saved normalized body,
not the original first line: line boundaries are not persisted.
The journal contains metadata, not queued text. Pages expose the complete count and
an opaque `next` cursor (`queueCursor` on the next read), at most 20 entries/8 KiB.
Queue changes invalidate cursors. `queueRequest` selects one pending UUID's complete
normalized `text`, never with a cursor and never in ordinary reads or subscriptions;
nonpending requests and text exceeding the 8 KiB queue JSON budget fail explicitly.
All existing person-only gates apply to pages and full text; reads never open a
journal or initiate recovery. Fleet-wide registry propagation remains deferred.
No UI or queue actions are added.

## Never-full lanes (https://github.com/danswett/agent-bridge/issues/4877)
The lane no longer has a per-target item-count ceiling: normal, fyi, owner and system
offers are not refused or dropped because 50 queueable or 10 urgent items are waiting.
Owner/system/granted-agent precedence and queueable FIFO remain; capability expiry
still demotes agent urgent, without evicting another message. Authorization, journal
failure and final typing fences still fail closed.
The core group now adds protected durable payload recovery and startup pump resumption.
Offers without a positive process start stamp remain memory-only `pending`; no recovery guesses a process.
Normalized blank and command-prefixed
new replies are refused before enqueue, regardless of FIFO position; UUID history is checked first.
Authenticated restored blank/command bodies are journal-dropped before authority lookup or FIFO admission.
Per-sender abuse coalescing, backlog metrics and episode alarms are subsequent slices of the issue;
this is not completion of those requirements or permission to enable a flag.

`DeliveryQueueStore` keeps one atomically
renamed, flushed DPAPI CurrentUser blob per UUID in the private `delivery-queue`
directory, binding body, authenticated sender/account and exact target process.
The metadata journal can authenticate a recovered body only for an unambiguous
never-handed-off enqueue/demotion, including a keys-marked handoff whose missing
`typed` marker proves no key went (below). Changed bodies/targets, proven drops and
any other historical handoff cannot become new submissions. Production opens it only with
enabled lane delivery. Payload flush precedes enqueue-journal flush and the `queued`
answer; recovery rechecks current authority and resumes journal FIFO, not file order.
Authenticated `delivered` terminals collect typed bodies; queries/retries retain their outcome.
Startup collects proven-delivered blobs, keeping pending, mailbox-owned and uncertain bodies.
Unresolved raw records (even priority quarantine, overwrite or terminal suppression) hold unmatched
blobs. Missing historical bodies can hold orphan GC indefinitely, not direct delivered cleanup.
Delete failures are logged and retained; orphan deletes retry only at restart, so readmission
cannot lose a new queued body.
Unknown evidence holds; positive account/incarnation revocation drops through the journal.
An unreadable payload is logged and its UUID held unconfirmed, without blocking unrelated queue files.
While disabled, discovery-triggered recovery probes read settings at most every 30 seconds; ingress still reads afresh.
Recovery supplies no receiver capability: recovered agent urgent must pass the existing lapse/demotion path.
Startup dispatch waits until both app Stop checks pass, reply fences are installed and the host serves.
Recovery preserves latest lane-entry order, latches observed revocation and shares per-agent discovery resolution.
A discovery event inside the disabled-probe cooldown retains one deferred wake, rather than losing the final transition.
Per-sender retention/coalescing remain dependent work; this core group stays draft until they are complete.

At a safe point, production dispatch takes a FIFO prefix of the selected urgent or
queueable lane, preserving owner/system/agent urgent precedence, into one submission.
The burst budget is 16 KiB UTF-8 including framing and maximum sequence-stamp space;
an existing oversized single head still goes alone. This is not an admission cap:
the remainder stays queued for subsequent safe points. Each member retains its
original sender, UUID, body, timestamp and sequence, all final authority fences must
pass. Before any batch key, reservations flush as `keys-marked` (#6414), then `KeysGoing`
durably writes each `typed` marker. Marker failure latches uncertainty and stops all keys.
Replay returns only uninterrupted marked reservations/demotions with rising sequences;
every chain MAC must verify before Unconfirmed clears. UUID, original FIFO/enqueue time
survive; sequences stay spent. Possible-send history disqualifies its UUID regardless of order.
Domain-separated `ReplayHmac` independently authenticates new handoff/typed/unconfirmed metadata.
Legacy markers reconcile with retained bodies before marked recovery; unmatched identities
(including changed UUID/session) hold all marked candidates Unconfirmed, possibly indefinitely
when legacy bodies are missing. Every dispatcher calls `KeysGoing` before its first key.
Partial reservation failures type nothing; histories with durable Unconfirmed never replay,
while never-reserved items remain recoverable.
One recorded batch prompt confirms its individual members; an uncertain result
never retries the batch or invents per-item delivery. Inline frames use spaces, not
terminal control characters: attribution requires a verified exact-length predecessor
and each member's own session-bound journal MAC. An agent-containing batch spends
one target handoff slot; a full window never blocks an owner/system-only prefix.
Before reservation, the visible composer further bounds the batch: the framed text must fit the Copilot CLI's visible input lines, max(3, (viewport height - 4) / 2) rows of the box's inner width but never more than the viewport height - 3 rows shown,
word-wrapped as the CLI wraps (a space ends each line, a word that does not fit moves down, wide characters take two cells) (#6110); sizing never removes a still-fitting stale member.
A head larger than a readable visible composer is refused once, before reservation or typing, as
`tooLargeToVerify` (#5875), and later items drain; an unreadable box never refuses and keeps it pending.
Each new Lite offer the lane would type reads the target's composer at send time; a readable too-small read refuses the offer with that code, so its
sender hears it (a wide enough window is delivered, an unreadable read leaves it pending). Mail the mailbox files skips that read, so its
ack never waits on the injector behind typing (owner P0, messages never time out: up to 21 s on Dec 14).
Nothing is pasted into a known undersized box.
After pasting, the whole complete composer is read again and held, with its current
footer and mode, to the separately fenced Enter; while it passes every check and shows only the start of the words it is read again every 50 ms for up to 2 s, as Copilot draws a paste over several frames (#6110). A fresh narrow window rejects a working
footer; an idle-required handoff retains its no-turn guard unless the host-only background-only wait
above (no agent delivery since #6307) was positively verified and remains so through Enter. Each fence snapshots shared
settings once while checking every member's authority and revocation.
Delivered requires the recorded prompt to retain the exact framed text and every separator,
without trimming or whitespace collapsing.

Verified-attributed Lite offers batch only with the same complete verified principal,
framing every member's joined body once for host-only exact-prompt attribution.
After composer sizing trims a batch, that frame and attribution contain only the reserved prefix.
They never batch with recovered payloads lacking that verified principal; those
retain their original journal-envelope presentation without promoted attribution.

**Queue-before-rate (Nov 30, 2026 PT, Chief-approved policy):** a lane-eligible
Copilot offer enters the host queue even after six other offers.
The aggregate six-per-target/minute window limits agent **handoffs**, not
acceptance, and is shared with the legacy path across flag changes. The existing
pump retries pending work when capacity returns; no sender resend is needed.
The per-target depth ceiling is removed above; per-sender6/minute,60/hour limits remain. Questions,
authorization, journal and final-effect fences still refuse or prevent keys.
Target-host `lite refused:` rows contain bounded target/request identifiers and
a closed cause, never message text. `State`, `Question`, `Journal`, `ReplayFull`,
`TargetCap` (legacy admission) and `Rate` distinguish previously flattened busy
causes. A receiver `Delivery` row is the callback boundary; LiteDeliver logs its
specific guard separately. Memory-only `pending` is not durable `queued` acceptance.

## Relay custody foundation (unwired)
For [relay store-and-forward](https://github.com/danswett/agent-bridge/issues/5062),
`RelayMessageQueue` supplies conditional shared-storage acceptance, per-session
heads, request-binding deduplication and sender-scoped receipts. Its inert
reconnect coordinator advances a session only after a durable host confirmation.
Each confirmation wait expires after five seconds, retaining an unconfirmed head
while allowing other sessions to be offered. Admission reserves each queued entry's
possible retirement growth, so an acknowledgement fits even for tiny capsules.
Explicit host acknowledgement commits ciphertext retirement; a socket send never does.
No runtime caller, backend registration or capability advertisement uses it.
Its document ceiling and retained receipts are foundation bounds, not approved
production retention or the complete never-full solution. Production admission,
relay wire/reconnect and durable host-lane integration remain separate slices.
The document ceiling is account-wide; durable queue admission remains unwired.
The unwired `RelayMessageHandlers` core now handles put/subscribe/ack controls on
an authenticated-socket seam, with per-session offers and two-second shared-store
reconciliation while connected. Missing acks back off to thirty seconds; only an
approved target socket's exact-session ack commits retirement. The production
socket adapter/worker lifecycle wiring, capsule/profile and host adapter remain deferred.
An optional `messageTtl` (unset by default) expires queued entries on queue operations,
committing sender-scoped `failed:expired` receipts before returning or forwarding.
Expiry means no host acknowledgement committed before the TTL transition, not proof
that the host never wrote the message: an acknowledgement may be late or lost.
Retries must keep the original request id; never resend an expired message under a new id.
Optional `RelayMessageBounds` limits queued capsule bytes/count per target-host mailbox
and per sender host within that mailbox, across principals/sessions. All are unset by
default; an optional sender share (1-99%) of configured target bounds reserves capacity
for other senders. A new over-bound offer fails `queue-bound`, never evicting accepted
entries; retries keep their receipt. Optional `AccountCount`/`AccountBytes`, also unset
by default, bound queued capsules across all target mailboxes of an account; exceeding
either refuses only the new offer with `account-bound`. The inert v2 store puts all
account mailboxes in one ETag-CAS document, preventing cross-mailbox admission races.
The hard 192 KiB document ceiling now covers the whole account, including terminal
receipts; 1024 entries remains a per-target bound. Acknowledgement or committed
account-wide TTL expiry frees quota, not document space. Sender lookup authorization
and per-mailbox request-id scope are unchanged.
V1 custody is not automatically migrated: an addressed v1 mailbox refuses
`migration-required`, never unknown. A fresh queue store or complete account migration
is required before runtime activation; mixed v1/v2 storage is unsupported.
Optional `receiptRetention` defaults unset (terminal receipts kept forever).
When set, existing queue operations replace receipts after that duration from
host-ack/observed TTL commit with permanent binding/digest tombstones. Authorized
lookup and same-id retries return distinct `expired-retention`, never unknown or
proof of non-delivery; never resend with a new id. There is no timer or GC thread.
Tombstones still consume document/entry capacity. Compaction, scalable account
storage, production policy, durable admission and runtime wiring remain deferred.
An inert `RelayMessageReceiptHandler` answers `message-receipt` using the authenticated
account, sender device/principal and explicit target host/request. Other senders see
byte-identical `not-found` responses to unknown requests; owners see retained states,
including `failed` with reason `expired`, or `expired-retention` tombstones, distinct
from unknown and storage `unavailable`. Results echo the target host and request id
for mailbox correlation. Dispatch, CLI and the legacy replay lookup remain unchanged.
The supported stored states are only `queued`, `delivered-to-host`, `failed:expired`
and `expired-retention`. Session-delivery and non-expiry failure reads are deferred
with their writers and schema support; records using those states return
`unavailable`. Admission refusals such as `queue-bound` are not stored receipts.
There are no stored `Reason` or `ReceiptExpiresAt` fields: the only returned failure
reason is `expired`, and retention uses `TerminalAt` plus configured duration.

`DurableMessageCapsule` is an unwired, independently decryptable encryption-only
foundation using existing P-256 device agreement, HKDF-SHA256 and AES-256-GCM.
Versioned AAD binds account, sender host/principal, target host/session/incarnation
and request. Missing or changed target keys refuse visibly; no resealing occurs.
Decryption is not sender authentication or delivery authority. `DurableMessageAdmission`
is a separate unwired, pure agent-message profile; it does not call the lite validator.
Callers supply the binding used to open the capsule, its claim/body/evidence, and a
trusted current snapshot (account, both device approvals, kill switches, exact target
incarnation, applicable unexpired/unrevoked grant and roster-bound sender keys).
Callers pass the sender's explicit signing version; only claim-signing v2 admits and
any other value refuses as `signing-version` before parsing, so nothing falls back to v1.
The hostSign signs exactly the canonical v2 frame from `DurableMessageClaimBytes.Encode`
([durable-message-claim-bytes.md](design/durable-message-claim-bytes.md)); the codec's own
fixed refusals pass through. A v1 signature or proof never admits. The existing
v2 frame signs explicit Credential/Launcher presence: null is distinct from empty.
`DurableMessageEligibility.Admit` also takes the explicit v2 selector and admits
normal live sessions without those launch fields or a grant; the legacy
`DurableMessageAdmission.Admit` still requires both fields and its current grant.
No launch metadata is synthesized. The existing
`Wire.ProofMac` uses a 32-byte HKDF-SHA256 key from sender/target static ECDH,
with SHA-256 of that frame as salt/nonce. HKDF info is `Framing.F` of
`agent-bridge durable message device proof v2`, account, sender-host and target-host
UTF-8 bytes: relay-connect challenges cannot mint this proof. The MAC also binds
the account. Strict low-S P-256 signatures and SHA-256 bind the
principal, request, exact target, action and body. These are not lite envelopes.
Fixed `CapsuleException.Code` refusals are `signing-version`, `binding`, `principal`, `action`, `signature`,
`device-proof`, `body-hash`, `account`, `killed`, `device-approval`, `target-incarnation`
and `grant`; no refusal returns an admitted message. Device-key agreement failures
(including an unavailable provider) refuse as `device-proof`. The result carries only a
copied body and authenticated identities, never a priority/approval/renewal command.
This is not acceptance storage, lane admission or permission to type: adapters must
retain acceptance evidence, deduplicate reoffers and recheck current authority and
no-answering fences. This stateless check itself can admit the same request again.
Production key discovery/rotation and host lane adapter remain deferred. No priority,
prompt approval, grant renewal or `agentStoreForwardV1` advertisement is enabled.

`RelayTargetKeyStore` is an inert conditional store, rechecking an authenticated
caller's current trusted roster on publish/lookup. Its hostSign low-S DER signature
uses roster `Framing.F` over the v1 label, account, generation, host, invariant decimal
key version and public ECDH point, in that order. Versions increase within that binding;
same-version publication is idempotent. Missing keys return `key-unavailable`;
a pinned version mismatch returns `key-changed`, never resealing an existing capsule.
Fixed refusals: `record` (invalid shape), `account-mismatch`, `host-mismatch`,
`generation-mismatch`, `device-unapproved`, `signature`, `version-rollback`,
and `unavailable` (storage/contended CAS). State is shared through `IRosterStore`;
reopening needs no local cache. No production trust source or wire handler is added.
Serving hosts whose signer keys collide also refuse as `device-unapproved`.
Record-version advances retain the roster ECDH key: replacing it changes host id
under the capsule contract. Cross-identity key replacement and sender wiring remain deferred.

`RelayMessageComposer` is an inert sender-only composer over that store. Fresh
composition resolves the exact authenticated account/host, normalizes key-resolution
refusals to `key-unavailable`, and retains the resolved key version and composition
time beside immutable capsule bytes. A caller retains and supplies that result for
retries: unchanged binding/body returns the original ciphertext without key lookup
or resealing, not fresh authority. Admission, durable sender retention and runtime
wiring remain deferred; no capability is advertised.

### Sender custody for cross-machine sends (#6399, slice 1)

A cross-machine `agent.send` now takes local sender custody before anything
leaves the host. `CustodialLiteLink` (wired in `AgentLiteSender.ForHost` on
Windows) writes the request id with its immutable text, target, sender and
options to `<profile>/lite-outbox`, one DPAPI-protected file per request, before
the relay link sends. A request id is bound to its first text: holding it again
with different content refuses as `requestReused`. Custody is released only when the
last attempt with that request id ends, so the id stays bound to its text while any
attempt may still answer. It is released by a `delivered` answer for that request, by a
durable `queued` answer for it (`durable: true`: the receiver flushed the protected payload and its
journal record first, so it now holds the message; see "No silent drops" below), or, only when no earlier or concurrent attempt
with that request id may have left, by a send that never left (`peerOffline`,
untrusted peer) or a refusal the receiver makes before any delivery attempt (`off`,
including its kill switch, `rate`, `malformed`, `lite-sender`, `lite-add`,
`lite-target`). Any other refusal (`busy`, `notReplyTarget`, `deliveryFailed`, a
refused reoffer) may follow typed keys, so it keeps the item, as does a lost or
ambiguous acknowledgement (`unconfirmed`, memory-only `pending`, a `queued` without
`durable`, such as busy Claude's own queue or an older receiver, a reply for another
request, a transport failure after the send left), so the text survives a restart.
Custody never expires by age, including after 24 hours, a restart or an unrelated
send (#6809). No current sender-custody item opts into disposable-notice expiry.
Only the explicit release conditions above remove an item; unresolved work and
unacknowledged outcomes remain held.
If custody cannot be written (`custodyUnavailable`) or the outbox is full
(`custodyFull`, 1024 retained files, 64 MiB of protected retained bytes, or a
serialized item over 64 KiB), the send
refuses with `nothingSent: true`, whether or not it expects a reply. Same-host sends keep their local fast path
without custody. A send that fails after leaving now echoes a valid
caller-supplied request id instead of an empty one.
`LiteSenderOutbox.ReadUsage` counts every retained `.bin` file and its on-disk bytes,
including corrupt, unreadable, oversized and unrecognizable-name debt.
`ReadAll` returns readable payloads only; skipped payloads still consume capacity.
Admission rechecks disk usage and never deletes retained custody to make room; a temp file
left by a crash mid-publish is deleted when the outbox is next opened.
`host.status` `senderCustody`, shown on the app's Settings host line, tells a person
what is held: `Sender outbox: N held (X MB), M unreadable`, with `; full, cross-machine
sends are refused` once full; absent when the outbox is empty.

Resend (#6952, §5a of no-restart-update-architecture.md, slice 1): an `<id>.idle` marker beside a held item
means none of its attempts may have left. Each attempt first deletes the marker durably. When the last
overlapping attempt ends, the marker is written only if the flight began clean (a fresh item, or one already
idle) and every attempt was refused `peerOffline` before anything left; one possibly-left attempt keeps the item
off resend for good, whatever later attempts do. Every 5 s `LiteSenderResend` sends each idle item again, one at
a time, once its host is present for the same account: same request id, re-sealed for the principal it was
first sealed with (this host, the sender session, its credential tag), same text and options, and `sentAt` from
when custody took it. The custodial link re-checks, under the lock every attempt takes, that the item is still
held and idle, so a stale resend is refused (`resendStale`) and never recreates released custody. The answer
settles or keeps the item as for a first send, except a resend refused before delivery (#6854): `rate` or
`off` leaves it idle, and that loop tries it again 3 minutes after the refusal (past the receiver's rate window and replay
memory; after a host restart, 3 minutes after its idle marker was written). Any other refusal made before delivery (`lite-target`, `lite-sender`, `lite-add`, `malformed`) releases
it, and the host log records the refusal and its code, so the item is never stranded. When a resend ends the
host's custody of an item without delivering it (released, or kept unconfirmed and so never resent), the sending
session gets one `system` notice keyed `lite-resend:<request id>`: the request id, target session, host and code,
never the message text. Only a refusal with positive proof nothing was delivered (`off`, `malformed`,
`lite-sender`, `lite-add`, `lite-target`, `rate`) tells it the message was not delivered and to send it again;
every other refusal (`busy`, `notReplyTarget`, `composerNotEmpty`, `noSuchSession`, `notSameAccount`,
`deliveryFailed`) and an unconfirmed item say the outcome is unknown and to check before resending. So does any code when an agent attempt for the same item overlapped the resend
(#10218). A notice the mailbox cannot take yet is tried again next round (at most 64 wait; an older
one is dropped with a log line). A script's item, or one held before items carried their principal
(which still accepts its unchanged retry), is never resent.

Hold (#6952 slice 2): an agent's cross-machine send whose host is offline is held, not dropped. If the host was
present but its channel failed (`peerOffline`), or it is absent from presence now but this sender saw it present
for the same account within the last 24 hours (memory only, so a sender restart forgets), the item stays in
custody marked idle and the sender answers `pending` with the code `held: that machine is offline; this host
keeps the message and sends it, same request id, when it is back` (CLI exit 6: wait, never resend or fall back).
An absent host is not contacted at all. The answer is the item's fate when the attempt ends, under the custody
lock: with another attempt of that request id still out, or an earlier attempt that may have left, an offline
attempt is `unconfirmed` (code `offline now, but an earlier or overlapping attempt with this request id may have
arrived`), never `undeliverable`, so no caller falls back over it. A retry of a request id custody already holds is answered from
that custody (`pending` when idle, else `unconfirmed`) even after a sender restart or 24 hours. A script's send, a host never seen or not seen for 24 hours, and a send
with no custodial link keep their `undeliverable` or `refused: noSuchMachine` answers.
Not in this slice: upgrading a held lost acknowledgement to `queued`, sender-bound receipt lookup from the outbox, and a way for a person to clear held or unreadable items. No relay, grant, pin or policy gate is added.

## Exact-turn cancel and next-turn send (unwired; part of https://github.com/danswett/agent-bridge/issues/6431)

`Control/TurnControl` cancels the turn the sender saw, or sends a next turn only while the session is idle; it never types Escape or Ctrl+C and adds no vendor hooks. Every control names a fence (runtime epoch, turn id, owner revision) checked against `TurnLedger` after the claim, right before the call. `ControlJournal` keeps one write-through file per control id, publishes it with a no-replace write-through rename on Windows and a hard link on Unix (both fail atomically if the id exists; outcomes then replace it) and flushes its folder and its links (fsync of every ancestor to the root on Unix; `FlushFileBuffers` back to the nearest existing ancestor on Windows, where NTFS logs metadata in order), failing closed if it cannot, before any effect: a claim never overwrites, so one caller in any process owns an id. A replay returns the stored outcome; an unreadable or outcome-less record replays `Uncertain` and is never issued again; the same id with a different request is `IdentityConflict`.

Strict cancel and queue-only intake require a runtime that compares the fence at the effect, for both compare-and-cancel and atomic start-if-idle. `ExactFenceSupported` advertises that guarantee. None does today: Copilot `session.abort`, Claude `interrupt()` and Codex `turn/interrupt` (check and abort not atomic) or `turn/start` (starts or steers). A valid request on an unfenceable runtime therefore records `Unsupported` with `ExactFence=false` without calling it; an already-completed or stale request still reports that state. Its correlated result replays after restart, even if the runtime later gains support. Previously recorded best-effort outcomes remain readable, but new requests never fall back to an unfenced interrupt or start-or-steer. A wrapper mutex or another idle check is not a fence. Provider adapters and live wiring remain deferred.

An outcome is acknowledged as settled only after the journal saves it. If that
write fails, the caller receives `Uncertain`, retaining any observed effect's
scope, affected turn and remaining work. The claimed id still prevents a second
effect. A replay without an outcome remains `Uncertain`; if publication succeeded
before its durability flush failed, a later read may recover that recorded result.
## Owner decisions cited
[Owner decisions](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#nov-19), Nov 19, 2026 PT:
- **12:10:** "It should use GUIDs not names to message. Friendly name should be display only."
- **12:12:** "Perhaps you need two GUIDs: one for the unique session and one for its role (SRE, Chief, etc). That lets you not rely on friendly name which could easily misfire."
- **12:27:** the recorded decision says "The role-ID design is approved (12:27)." Person-signed assignments and per-successor approval are detailed in [#3334](https://github.com/danswett/agent-bridge/pull/3334) and [role-ids.md](design/role-ids.md).
**Nov 21, 2026, 17:05 PT:** the owner re-approved ID-first addressing, per Chief S9 relay to Engineering R6 / brief 313; not yet recorded on main's owner-decisions.md at this edit. This is relayed provenance, not a direct owner quote. Role-ID code remains paused (Nov 19, 17:58 PT); this doc claims no built role routing.
## Phase 1 path: owner decisions, Nov 22, 2026, 14:13 and 14:14 PT
Relayed by Engineering R7 from the recheck plan; recorded in the [fleet decisions](https://github.com/danswett/slipgates-fleet/blob/main/docs/owner-decisions.md#nov-22). At 14:14 PT the owner directed enabling `laneDelivery` on the fleet once S1-S6 landed through the Quality gates, without S8 acceptance; the decision is permission, not evidence of a live flag setting. Since [#5883](https://github.com/danswett/agent-bridge/issues/5883) a fresh install turns it on.
- **Flag:** `agentMessaging.laneDelivery`, on when absent since [#6160](https://github.com/danswett/agent-bridge/issues/6160), so fresh and upgraded hosts match; a person's explicit `false` stays off. `serve` still seeds it on, create-only, for a fresh install's default profile (#5883). Read afresh and fail closed (see host-config.md), and always ANDed with `liteKill.On`. Production `LiteComposition` and `LaneComposition` consume it; the enabled pump resolves the journal/scheduler at startup for recovery, or when later enabled discovery/ingress first resolves it.
- **Slices, all merged:** [S1 flag](https://github.com/danswett/agent-bridge/pull/3735), [S2a composition](https://github.com/danswett/agent-bridge/pull/3737), [S2b screens](https://github.com/danswett/agent-bridge/pull/3738), [S3 dispatch pump](https://github.com/danswett/agent-bridge/pull/3756), [S4 Lite wiring](https://github.com/danswett/agent-bridge/pull/3794), [S5 notices](https://github.com/danswett/agent-bridge/pull/3832), [S6 restart and shutdown](https://github.com/danswett/agent-bridge/pull/3812). Each slice's cap is 400 WHOLE and sensitive (two families through Quality); merged code does not establish a live flag setting.
- **Agent urgent:** the [owner's urgent addition](https://github.com/danswett/agent-bridge/issues/4877#issuecomment-7305076024) supersedes the original Phase 1 exclusion: the CLI/pipe now request urgency against a person-issued capped capability; absent authority demotes to normal.
- **No S8:** the disposable-VM acceptance slice is dropped. The owner's 14:14 PT direction above authorizes fleet enablement once S1-S6 land through their Quality gates, without another enabling decision. A fresh install turns it on (#5883), and since #6160 an absent key reads on everywhere; an explicit `false` stays off. Load and stress tests still never run on live machines.
- **Priority, Option A:** authority lives in memory per host run. The journal is audit and subtract only. A restart voids every capability and the person re-issues it. Slice 3a is respun to this after #3721 lands.
- **Journal cannot open:** with the flag on, Copilot, Claude and Codex delivery refuses and fails closed. There is no legacy typing fallback. The separate legacy `claudeBusyQueue` path applies only with the lane off.
## Inactive qualification source (A-ii-1)
The source-only producer remains unwired: no launch, reply, submit planner, hooks
verification or API invokes it. The later authorized controller/SRE control entry
(A-ii-2) and submit/delivery wiring (B) remain held. No live qualification was run.
`WorkerInjector.CaptureIdentityAsync` uses a read-only worker handshake with the
target process handle held and its PID/creation FILETIME checked. Its snapshot
contains target and injector image paths, file versions/SHA-256, console window
and owner-process incarnation, input mode and key-plan protocol. Missing evidence stays Unknown.
`QueueQualification` captures that snapshot at launch through its host-only seam.
A controller must supply a cursor-bound raw transcript reader for that same target
and an explicit challenge lifetime. Only the exact host-generated, one-shot nonce
in a main-target raw `user.message` with `data.delivery="queued"` while working,
before monotonic expiry and with unchanged identity before/after reading, yields
Verified. Replay, another host/target, stripped delivery, key-write success and
hooks/provider confirmation cannot qualify. No caller supplies a Verified flag.
The older design below does not authorize an idle-Enter fallback or capability table.

## Inactive qualification authority (A-ii-2a)
The host-only grant kernel accepts one approval id once, bound to exact SHA,
disposable VM/run/host identities, the complete `QueueTarget` snapshot and the
exact `QueueQualification` challenge nonce, for at most 60 minutes. Only trusted
owner approval or SRE may issue for a disposable run. A trusted non-personal Fleet
host additionally requires person approval (`OwnerApproval`) to issue; SRE CLI alone
cannot issue a Fleet grant. The existing nonempty host device GUID names exactly
one host, and the complete target snapshot names exactly one scratch session.
Unknown, personal and unrecognized host kinds refuse. The journal retains the
approved host kind with the binding; changing either cannot reuse that approval.
The host-owned trust adapter captures access, host kind and binding as one coherent
immutable snapshot; issuance authorizes and journals that same snapshot, never a later kind read.
Only SRE CLI on the approved disposable or Fleet run may consume by CAS.
Every target field and binding id must be present and well formed, or issue refuses. A nonce is
issued once: any journaled grant holding it, in any state and after restart, refuses a new approval id.
Consume and current-grant checks require that same target and nonce; a second consume or any
different target/challenge refuses. Expiry is journaled when first observed, so a wall-clock
rollback cannot revive it, including consumed replays and mismatched current-grant checks.
The journal durably advances a time high-water before checks; issue, consume, current and revoke
refuse an earlier clock even after restart, and every append atomically fences against that high-water.
Revocation requires SRE CLI with the grant's own binding and retries a competing transition's CAS.
Journal replay preserves binding, state and time high-water, not challenge object references.
Every transition requires an atomic append and durable flush through the Fleet
journal adapter; revocation never erases history. Missing adapters refuse.
This slice supplies only fake adapters in tests: no CLI verb, owner approval UI,
Fleet store writer, qualification keys or live run is enabled.

## Inactive qualification controller (A-ii-2b)
`qualification.start` has a source-only core requiring the grant id and host-owned
approved target/challenge; registration and trusted adapters remain absent, hence
default refusal. Each consumed grant permits that nonce once and at most one minute
of qualification/receipt validity, bounded by the grant. Final-effect fencing,
raw queued correlation and current
identity are mandatory; ambiguity stays Unknown. Explicit unsupported transport
is a negative result, never permission to fall back. Receipt fields contain only
the SHA, hashed bindings/nonce/snapshot, verdict, expiry and content hash, appended
through the durable Fleet boundary. Revocation, expiry or identity change removes
current capability; teardown/failure revokes. No host starts or live keys ran.
Consumers must ask the controller for current capability; a stored receipt alone
never authorizes delivery, and restart defaults to Unknown.

## Problem and cause
Copilot CLI joins steers pending mid-turn with `\n\n` into one user turn (6 of 692 turns in one transcript). The host types bare text and only Lite and `RetryEpisode` set
`RequireIdle` (`ReplyService.cs:422`), so replies land in a working session with no sender boundary
and only the agent's clock. Fix without CLI changes: self-describing deliveries, and no steered fyi.
## Overlap and dependencies, named before any code
- **PR 2546 (#2538, merged)** records the HA sender principal (`PrincipalOf`); reused. Rendering stays there.
- **Host-typing hotfix** (agent text via ctrl+q, default off: `KeyPlan.cs`, `CopilotReply.cs`, `Injector/`),
  then **PR 2469** (#2468, strict `queue|steer` mode, `Protocol/ReplyMode.cs`), then slice 2.
- **[#2574](https://github.com/danswett/agent-bridge/issues/2574):** sends target a SESSION ID or ROLE ID; names are display only and never route.
  A ROLE ID reaches its ONE verified live holder; none or two is refused. A stale or unknown ID fails loudly and holds: NO name, HA or substring fallback.
  Role claims and succession require person-signed approval per [#3334](https://github.com/danswett/agent-bridge/pull/3334) / [role-ids.md](design/role-ids.md); role-ID code stays paused, not built.
- **[#3607](https://github.com/danswett/agent-bridge/issues/3607):** sends and lookups target a live session ID; names are display only. A stale or unknown ID refuses loudly, naming the ID, and holds without name, substring or HA fallback.
  This supersedes #2574's name lookup, per the owner decisions of Nov 19, 2026, 12:10/12:12 PT and the [ID-first design](https://github.com/danswett/agent-bridge/pull/3606). Role-ID code and claims remain paused (#3334).
- **Protected shared store** (own dependency, in no slice estimate): partition identity, lease, fencing, CAS,
  migration. It holds protected queued payloads and cross-node state; if missing, hold (no local fallback).
  **Locality:** the host journal is node-bound injector evidence, not the cross-node payload, outbox or lease
  ledger. Host lost: its unresolved items stay `unconfirmed`; no node infers non-delivery or replays keys.
## Envelope (slice 1)
**Production agent presentation ([#4830](https://github.com/danswett/agent-bridge/issues/4830)):**
the lane and legacy Lite path type the same human-readable
`[Slipgates · from an agent on <machine> · session <session> · request <id> · not typed by your user] <text>`.
The lane still flushes its original body/HMAC and sequence before any key.
The host's exact-prompt driver arm supplies trusted sender metadata to live and
history clients; neither header text nor an unverified journal-looking prefix
can promote a person's prompt. The envelope kernel below remains an audit/parser
contract, not the production agent UI frame or an independently wired UI verifier.
A person's own lane reply is typed as written, one reply per turn, never in the kernel frame.
Restart-recovered durable offers retain that kernel frame without restoring the
memory-only driver arm; clients do not promote them to trusted agent prompts from text.

**One expectation per send ([#6845](https://github.com/danswett/agent-bridge/issues/6845), Part B of #5309):**
each arm returns the send it made (`SessionDriver.ArmDriver`/`ArmAgent`), and the
exact words that send expects are kept under that send, for 24 h, presentation only.
- **Words known after the arm** (a reply-card press arms before the box is read):
  `Expect(text, send)` gives them to that send's own expectation. If another arm
  replaced it meanwhile, the newer arm keeps its own words and the older send still
  claims only its own prompt.
- **A send that fails before its words reach the agent** (refused, or a throw
  in the HA reply path) is retired with `Retire(send)`. Its words go, so a retry's
  identical words are not read as ambiguous, and they cannot claim a later prompt.
  While it is still the armed send, its arm and any turn already awaiting it (Codex
  `task_started`) go too. A newer arm is left as it is.
- **A delivered reply** stamps the arm's window only while the arm is still the
  reply's own (`ours` in `HaConnector.ReplyDoneAsync`), so a retried completion pass
  never extends it again. No separate `CompleteReply` step exists.
- **A busy session typing a batch** keeps each agent member's sender mark. A
  person's prompt is never marked as an agent's. A prompt with no matching
  expectation is the person's.

`[ab:from=<sender>|id=<id>|seq=<lane><n>|at=<time>|pri=<urgent|normal|fyi>|n=<chars>] <text>`, one line. No target field: delivery is to the session the host already resolved by ID.
- **Audit formatter and parser** in `AgentBridge.Protocol` (`DeliveryEnvelope`).
  Production Lite framing is shared by its legacy and lane dispatch paths.
- **`from`** displays the authenticated sender class, never a routing address: `owner` (his HA user or paired device), `system`
  (the host), or agent (agent token or Lite principal). **Owner-approved CHANGE, 14:49 PT Nov 21:**
  `from` carries `owner:<opaque-id>` or `agent:<opaque-id>` (id percent-encoded), optionally followed
  by ` (<display>)`. Display is `[A-Za-z0-9 ._-]{1,48}` only; anything else shows the id alone.
  Slice 1 carries the authenticated HA context user id into host-only `ReplyRequest.Sender`;
  unknown is `agent:unknown`. Payload sender/driver labels never supply this identity or intent.
  Sender and target IDs belong in journal/receipt records, not routing from envelope or body text; receipt names are display labels only. Envelope `id` is the delivery request ID, not a sender or target ID.
- **`at`** is the host's receipt time, Pacific, to the second with offset; it never changes, and any
  clock in the body is ignored. The time typed goes to the journal.
- **`seq`** is per session and lane (`u7`, `q12`), reserved by the flushed pre-key `handoff` record.
  **Change** (ruling: at enqueue): priority and drops reorder the queue; a crash can skip a number.
- **Escape:** the text typed is NFKC with format characters removed; any `[` before text that
  is `ab:` (any case) becomes `(`. **Owner-approved CHANGE, 14:49 PT Nov 21:** full UTS 39
  skeleton matching is deferred to [#3583](https://github.com/danswett/agent-bridge/issues/3583);
  no look-alike list is substituted.
  **`n`** counts UTF-16 units: `héllo 👍` is `n=8`.
- **Parser:** a candidate header starts a turn or follows `\n\n`. An inline batch header may also
  follow one or more spaces immediately after a verified predecessor's exact `n` body units.
  An unverified or length-mismatched predecessor cannot introduce this inline boundary.
  Every member independently needs its own session-bound journal `handoff` verification, including
  its body MAC, before attribution; a verified predecessor never authenticates the next member.
  A candidate's body is the next `n` units (the host types one collapsed line, so `n` is known).
  The rest, up to the next header, is
  `from=console` text kept verbatim, blank lines included: words typed at the machine, which the
  host never sees. **Change:** the ruling labels those `owner`; the host cannot see who typed them.
  If `n` does not match, the body runs to the next `\n\n` and the entry is flagged.
- **Trust:** a header is verified only if it matches this session's journal `handoff` (id, from, seq, at, n and body HMAC); the host checks, the app shows the verdict. Anything else, a pasted header
  included, stays `console`, unverified, and never confirms, dedupes or attributes a delivery.
  Body HMAC encoding uses strict UTF-8: invalid UTF-16 is refused, never replaced with U+FFFD during verification.
## Lanes and key path (slice 2)
Slice 2 is split: **2a** is the inert host-only lane scheduler, overflow notices and journal-backed
sequence reservation/high-water recovery; **2b1** supplies submit keys (`none`, `Enter`, `Queue`,
ctrl+q VK `Q` left-ctrl) and the per-terminal capability table; **2b2** owns production
offer/query by UUID, final fenced/flushed handoff, truthful states and restart classification/replay.
Engineering split 2b2 into P2-only **2b2a** and the host-only adapter **2b2b**, each <=400 WHOLE.
2b2b adds no entry point or second scheduler: trusted ingress must resolve the live target and sender,
then call `Offer(UUID, target, DeliverySender, body, capturedFence)` / `Query(UUID, target, sender)`.
Set `Dispatch` to ReplyService's callback on that same scheduler/gate; `DeliverNextAsync` holds
only lifecycle admission, not ReplyService's claim/typing slot. Its host-only `HandoffText` calls
`ReserveHandoff` in the final fenced typing path and returns the canonical flushed header/frame;
flush failure sends zero keys. Owner or person-capable agent urgent may steer a known working empty box; normal agents wait for
idle, holding through the Copilot background-only wait above, and never steer an actively generating turn.
The host owns protected node-bound queued payloads; missing process identity permits only memory-only `Pending`.
Host restart recovers verified never-handed-off queued payloads. Node/user loss is not cross-node recovery;
prior handoff stays `Unconfirmed`, never resubmitted.
Known UUIDs bind sender class/id, target and canonical body; re-offers neither renew authority nor
promote `Typed`/uncertainty. Post-key journal failure atomically freezes further admission.
The source-only [relay P2 follow-up](https://github.com/danswett/agent-bridge/issues/3717)
adds an optional explicit `Revoked` predicate: `Current=false` alone never drops.
Only positive incarnation (PID/start stamp), account change or explicit revocation
evidence permits a flushed `dropped: revoked authority` and notice before progress
past the stale item. A false authority fence alone stays pending. Independently,
an absent live session or positively ended bound process whose PID matches the committed session
settles never-handed-off items as `dropped` with the named outcome `targetEnded`.
Missing or mismatched process bindings remain pending even after a completed, stable discovery pass;
a failed tracker update can leave the committed session and process binding inconsistent.
Discovery-held or changing evidence, an in-progress `Ending` status, and an unknown
or unreadable live screen are not proof of an ended target. Authenticated node-history
queries retain the UUID's recorded full target without new routing or admission.
State stays node-bound injector evidence; protected cross-node recoverable payloads remain held.
The dispatcher must not hold ReplyService's shared claim/typing slot across its callback.
Phase 1's production dispatch pump wakes on every Offered event, filtered on lane.HasPending, and on session/idle changes, with one
flight and one 250 ms-to-2 s capped retry timer per pending session; drained sessions have no timer.
It refreshes the bounded-age screen before dispatch and retains the existing shared gate and fences.
An Unconfirmed result latches that session until host restart only; removal, re-offer, flag toggles
and pump recreation never clear the latch. Journal/dispatch uncertainty (notice.JournalUncertain or any
pump exception) stops the whole pump. A second pump on one ISessionSource throws: the host owns one.
While stopped, the host publishes `laneDelivery` health and `fleet list --json` shows the machine attention
`lane delivery stopped: <journal|worker|pump-exception> since <t>` (a failed journal write that throws is `journal`);
receipts from that host carry the same `attention`. It clears when delivery resumes ([roster.md](protocol/roster.md#session-registry-each-machines-sessions)).
A queued item's acknowledgement says `accepted; typing at next safe point`, or `held: input box not empty` once a draft
has held the lane for 2 min; past 30 s a same-ID reoffer's also names the lane's
deferral and since when, with `lane-stopped` outranking `busy`, `composerNotEmpty`, `screenUnreadable`
and `lane-parked`, including a parked doorbell ahead of it (audit item 6, [agent-lite.md](protocol/agent-lite.md)).
That acknowledgement is not delivery: once the lane types the item, host.log gets one line per request,
`lane deliver: to <session> request <id>: delivered` or `unconfirmed (<reason>)` (#6258).
Removing a session wakes a final dispatch pass to flush `targetEnded` before removing
pending items. Their authenticated status and same-UUID sender result retain the cause;
no pending items means no retry timer. Known deferral diagnostics name `noBinding`,
`targetEnded` or `screenUnreadable`, never infer end-of-session from screen text.
BeginStop cancels retries and new wakes, never an admitted injector; S6 owns its shutdown wiring.
The composition checks its owning pump before new admission: a stopped/faulted
pump refuses a new UUID without an enqueue or journal write, even if its journal
has not opened yet. A stopped enabled lane never falls through to legacy typing.
An already built lane keeps authenticated same-UUID queries' original sender/target/body
binding and outcome; a cold stopped lane does not open the journal to read history.
Pump shutdown is not evidence that an earlier message was refused.
The laneDelivery flag is on when absent (#6160) and on for a fresh install (#5883); the later urgent CLI path adds person-capped agent urgency, not cross-node queued acceptance.
LiteDeliver uses LaneComposition for Copilot, Claude and Codex targets with laneDelivery on.
With the flag off, Copilot keeps its guarded legacy background-only exception,
Claude keeps its separate legacy path, and Codex Lite remains refused.
An offer goes through composition.Offer, whose Offered event wakes the pump; there is no separate Wake call. With the flag on and
the journal refused, a send is refused busy and never falls back to legacy typing. The host builds one composition and one
pump. Phase 1 S6 stops it: BeginStop runs once a planned stop holds the delivery fence, or a restart commits, and never before,
because a stop the host then refuses (a delivery outlasting 15 s) leaves it running and BeginStop cannot be undone. An admitted
delivery is never aborted; the pump and its composition are disposed when the host run ends, the pump first.
A known limit (#4519): if a stop's lease is released WITHOUT the host exiting (the update apply throws, or the restart handover throws),
the host keeps running but the pump stays stopped until the host restarts, because BeginStop cannot be undone and releasing the lease does
not restart it; items already pending are not typed, and new offers are refused
instead of being accepted without a drainer. Releasing the lease does not reopen
admission; pump failures also refuse new work for that host run, including after
pump/composition recreation. Items already queued are not typed until restart.
The restarted pump recovers durable never-handed-off payloads; memory-only pending items without a recoverable binding still drop.
Phase 1 S5 keeps what to tell the sender of a message the lane dropped or could not confirm, and types into no session (owner
decision, Nov 22 PT, relayed by Engineering Lead R9: changes A, B and C approved; an owner push is out of S5 and becomes a
"Delivery failures" setting in the PWA notifications work). A LaneNoticeSink, built beside the pump and disposed before it at
exit, subscribes to LaneComposition.Notices, as the pump does. Each notice carries a closed DeliveryNoticeCause, and the sink
reads that and the request id, never the reason text. For an overflow drop, a revoked-authority drop or an unconfirmed handoff it
keeps a bounded in-memory line (never message text), deduplicated per id and cause. Only LiteDeliver returns it: when the same
sender offers or replays the same request id, target and body, and the lane reads it dropped or unconfirmed, the answer's code is
`dropped id=<id> reason=<r>` or `unconfirmed id=<id>: may have been delivered; not retried`. A refused reuse of the id gets no
notice. LaneComposition's Query and Status do not carry these words, and no sender in this repository asks again today (each
send makes a new request id), so nobody is told yet.
**Change A:** the sender is to be told through that pull path, not a typed `from=system` fyi to its `reply_to`, which needs a
host-authority sender and the urgent lane and risks recursive notices; a typed notice is a later slice.
**Change B:** notices live in memory for the host run and are not rebuilt on replay (authority is memory-only, Option A); the journal
drop record survives a restart.
**Change C:** S5 adds no 120 s unconfirmed timer and no status-surface warning; a notice is raised when the handoff fails.
The production scheduler is wired, but native queue qualification/submission remains unwired. All table entries remain
Unknown: queueable generating sessions wait in the host; a positively idle session (not the
Copilot background-only wait, #6307) may use host Enter with a positively empty safe main input box.
Worker protocol v3 adds real Tab key records; mismatched worker headers refuse before any keys.

### Shared native-input map (UNVERIFIED; not activated)
`QueueSubmitPolicy.Inputs` owns the documented enqueue/steer/stop map. Qualification is
separate per adapter and terminal: every Copilot/Codex entry is Unknown, and Claude's
strict after-turn enqueue is Unsupported. No capability is made Verified by these mappings.

| Adapter | Strict after-turn enqueue while working | Urgent action | Documented stop (never injected) |
|---|---|---|---|
| Copilot | Ctrl+Q; Kitty's Ctrl+Enter needs separate qualification/support | Enter, steer | Esc Esc, preserves queued work |
| Codex | Tab (VK 0x09, not a pasted tab character) | Enter, steer | Unknown |
| Claude | None: hold in the host until idle | Enter, tool-boundary input | Esc, preserves queued work |

Sources checked Dec 3, 2026: Copilot CLI 1.0.120 built-in input guide ("Sending while
the agent works"); [Codex source](https://github.com/openai/codex/blob/main/codex-rs/tui/src/bottom_pane/chat_composer.rs)
(`submit_keys=Enter`, `queue_keys=Tab`, `handle_submission` queues the latter while running);
[Claude interactive docs](https://code.claude.com/docs/en/interactive-mode#when-claude-code-sends-what-you-queued)
(plain queued messages can be consumed within the same turn, so they are not strict after-turn).
Ctrl+C is never an input action: it drops Copilot's queue and can terminate Codex.
The stop column is descriptive, not an executable plan. Enqueue never appends Enter.

The current lane supports Copilot, Claude and Codex with the shared composer/idle verdict at
admission and final fences. Unknown capability holds normal working sessions in the host,
then sends Enter only when safely ready; urgent stays guarded Enter steer, not interrupt.
Codex native enqueue stays refused pending approved Azure qualification; host-held
delivery uses the fenced idle handoff. Claude's opt-in legacy `claudeBusyQueue`
retains tool-boundary semantics only with laneDelivery off.
Claude/Codex lane handoffs fence each chunk and recheck reserved text and authority after the paste delay.
A stopped Claude/Codex handoff whose words could not be taken back out marks its session, and every later reply to that process is refused as occupied until its box reads empty (#8504). The mark is kept on disk (`<host>\handoff-marks`, one file per session holding only its id, process id and start time, never removed by age), so after a host restart it is obeyed again for the same process (id and start time), held while that start cannot be read, and dropped only for a confirmed other process (#8623). A marks folder that cannot be opened keeps marks in memory only; it never stops the host.
Submit is separate, screen-guarded and immediate. Lost proof stops keys as unconfirmed, without retries or replay.
No live qualification, flag-default change, or native capability advertisement is included.
- **Urgent lane:** owner and system; agent-urgent from slice 3. Text, then Enter (steer), one prefix
  submission at a time via `DeliveryGate`, under the burst budget above. The prefix preserves class
  precedence (owner, system, agent), then arrival within each class; every selected member's current
  authority and the whole ordered prefix are fenced again before keys. There is no per-target
  item-count refusal or capacity demotion; owner precedence does not discard other work.
- Urgent (owner/system or person-capable agent) bypasses `RequireIdle`: session state must be positively known (working or idle)
  AND the input box positively known EMPTY. Unknown state, unknown box or half-typed words = wait, no keys.
  Queueable never bypasses idle readiness, and a Copilot background-only wait is not idle (#6307). A lapsed urgent is a new queueable arrival without eviction;
  capacity does not drop it or another queued item. Historical overflow notices remain readable
  through the existing sender pull path; no typed push notice is added.
- **Every lane** types only into an empty box; half-typed words at the machine make the item wait.
- **Queueable lane (native-submit design, not live Phase 1):** everything else, FIFO per session: envelope text, then ctrl+q, so the CLI queues it
  as its own turn. The host hands the CLI at most 2 and never sends ctrl+c, esc esc or Up. `KeySend.Enter`
  becomes a submit key (none, Enter, Queue); ctrl+q is a console key record (VK `Q`, left-ctrl).
- **Capability:** per terminal kind, default not capable. Not capable or unknown permits no native Queue submission: wait for idle (holding through the Copilot background-only wait, #6307), then host Enter with an empty safe main box; queueable text never steers an actively generating turn (urgent does, by ruling).
  **Change:** no live probe on owner machines; a reviewable per-kind table filled by live test 4.
- `RequireIdle` is the default except on the urgent lane; agents need the person capability below.
  Copilot's host-only `AllowBackgroundWait` admits the guarded exception without clearing `RequireIdle`; no agent delivery sets it (#6307).
  The acknowledgement states distinguish `queued` and `pending` (rule 3); `reply-session.ps1` maps either to exit 6, without resend or HA fallback.
## Priority authority (slice 3) and hygiene (slice 4), as ruled
- **Priority:** product CLI `send --urgent --reason '<text>'`; no reason is refused, naming the target ID; over 3 per principal
  per hour is demoted to normal (owner: no quota). Requests, grants and demotions are journaled and shown
  on the status surface, never paged; the ack says which. **Known limit:** every HA agent shares one
  token, so the quota is per token until host-signed principals exist (follow-up to be filed).
Slice 3a's standalone kernel supports `normal|fyi|urgent`; live `DeliveryPriorityRequest` ingress accepts `normal|urgent`
and `reason` (required for urgent, <=256 characters), and the standalone journal decision kernel.
An agent cannot self-grant: trusted ingress must first authenticate a person's issue and capture
the exact `GrantAudience` device/profile and agent principal. `IssuePriority`/`RevokePriority` are
internal trusted-person seams only; the compatible `GrantIssuer` is already authenticated, not a payload claim.
The separate `PriorityCapability` lives in the existing node-bound DeliveryJournal, not the fleet
GrantStore: it conveys no read/reply/answer/trust authority and is not a fleet launch/stop grant.
Request, issue, grant, consumption, refusal, demotion and revocation are flushed/MACed journal facts.
Priority facts require Priority state, MAC and previous-MAC verification. Relabeled or stripped policy
facts refuse their verified principal/receiver chain: no current authority, replacement capability or quota refund.
Unauthenticated linked/ambiguous facts quarantine all priority bindings and replay Unconfirmed; only MAC-covered fields prove attribution.
Zero-body legacy requires its MAC (a missing MAC is unverifiable evidence, never an exception); a MAC-valid zero-body record linked to refused priority evidence replays Unconfirmed, not Dropped;
unverifiable nonempty history is Unconfirmed/inert only when no priority record exists anywhere,
except that a never-handed-off `Enqueued` or `Demoted` record replays as Dropped when no refused priority evidence links to it (a handoff or refusal link makes it Unconfirmed);
otherwise all bindings are quarantined regardless of record position. Unrelated handoffs stay Unconfirmed and need body-MAC evidence.
Known pre-activation limitation: genuine nonempty history in a journal with any priority record permanently quarantines on restart; whole-design review must resolve this with a body-free authenticated-history design ([#3720](https://github.com/danswett/agent-bridge/issues/3720)).
No missing-body guess or replay-body resolver is introduced; production avoids this mixed-history limitation with a separate priority-only journal per host run (Option A).
Policy facts link their previous MAC. **Journal-only rollback anchor ([#3720](https://github.com/danswett/agent-bridge/issues/3720), owner-approved option A, [approval](https://github.com/danswett/agent-bridge/issues/3720#issuecomment-7092662644)):**
after every priority append the journal seals `{count, tail MAC}` of the authenticated chain in `delivery.head`, a DPAPI CurrentUser blob beside the journal.
On open, the chain must contain the sealed tail at index `count-1`; a missing head over existing priority records, a damaged or mismatching head,
or a journal that is shorter or older than the head quarantines priority, so agent priority is refused with no repair, reset, refund or revival (owner priority is unchanged).
A crash between append and seal leaves the journal ahead of the head: accepted and resealed. A failed seal marks the journal uncertain and grants nothing.
Journals that hold priority records but no head (pre-anchor) refuse. Where it runs, what happens when the node leaves, where state lives: the host node, whose
journal is already node-bound; the head is Windows user and machine bound, so if the node or its user is lost the head is gone and priority refuses (fail closed).
**Documented gap:** rewinding the journal and the head together (a VM snapshot revert, or a restore of both files) is not detected; a TPM or relay-held head (options B, C) stay held.
A quarantined journal never reseals the head, so appends on a refused chain cannot move the head onto it and a second restart stays refused.
**Documented gaps:** DPAPI CurrentUser has no per-process isolation, so any process running as the same Windows user can forge or delete `delivery.head` and can equally read the DPAPI-protected journal key: the head detects a journal-only rollback, not a hostile same-user process (a deleted head over existing priority records does refuse);
a malformed or out-of-range head quarantines rather than throwing. Cost: every priority append now adds one DPAPI protect and one fsynced file replace on top of the journal fsync; the `checked` coalescing (one per second per receiver) bounds the rate, and slice 3b owns any wider bound.
Production uses fresh per-run priority authority; the standalone replay kernel's crash window above (one record appended but not yet sealed) can be rolled back unnoticed.
Every distinct authenticated grant spends quota; no unauthenticated fact refunds it. No refund writer exists in this slice.
Max three grants per principal/receiver rolling hour spans all its capabilities, and the smallest active `Hourly` limit governs; stricter caps,
expiry, revocation and observed clock high-water survive replay. No capability/quota decides normal,
waiting for idle (holding through the Copilot background-only wait); owner urgent retains its existing path without a capability or quota.
The decision's required admission predicate runs before consumption: the standalone decision kernel
can journal `lane-full` and spend nothing, but the scheduler no longer supplies a capacity refusal.
The predicate must not call back into the priority journal: any nested priority call throws.
A same-UUID retry must be unchanged: the `requested` fact stores a
keyed MAC-covered `priorityBinding` over target, sender, exact receiver and canonical body, so a changed body or receiver is refused.
The `requested` header stores the requested priority (`normal` for an invalid value) and `granted`/`consumed` store the effective `urgent`.
Every successful current-authority check appends a `checked` fact that advances the durable time high-water, at most one per second per receiver, so a rolled-back
clock is refused after replay too (a rollback inside the last unrecorded second is accepted); slice 3b still owns the wider record-growth bound. Consumed UUIDs never renew.
Clock refusal before a write does not mark the journal uncertain; actual append failure does.
Slice 3b alone integrates Offer/Query, scheduler-locked preflight and final fenced capability rechecks.
Offer takes an optional `DeliveryPriorityRequest` and receiver binding; only a non-owner explicit non-normal request reaches
`DecidePriority`, whose scheduler admission predicate no longer imposes a lane-count limit.
Agent urgent exists only for a journaled grant; Query reports a
demotion and its reason. The scheduler rechecks `PriorityCurrent` at preflight and in the final fence: a lapsed grant is
journaled `demoted` and waits as normal, never typed urgent, without evicting queued work. A priority append
failure latches the scheduler and the shared gate, so no later owner or lifecycle step proceeds; a clock refusal does not. The demotion
is a journal fact: Query keeps it after handoff, beside any delivery reason. Owner arrivals do not demote other items for capacity.
A person's promotion ([#4891](https://github.com/danswett/agent-bridge/issues/4891)) is journaled `promoted`: the prior `enqueued` or `demoted` header and body with only `priority` set to `urgent`.
Deliver now promotes a message and those queued before it, each a `promoted` fact. It is not a grant, so lapse checks never demote it; replay keeps it urgent and keeps a pre-key handoff lineage through it. Older hosts cannot replay `promoted`.
Nothing calls this yet: no wiring or activation.
No scheduler wiring, issuing UI, registered adapter, second scheduler or activation exists in 3a.
Canonical Fleet flags remain [#651](https://github.com/danswett/slipgates-fleet/issues/651), owned by Fleet Quality.
- **Hygiene (#6158, shipped):** `send --topic <word>` (pipe and wire field `topic`, 1-64 of `A-Za-z0-9._:-`) replaces an
  unsent queued item from the same sender, principal and topic, in its queue place; the old one is journaled `dropped`
  `superseded`. An item trimmed from a dispatch batch, or admitted but never typed, is replaced the same way when that pass ends, and a newer offer   drops every older unsent one. Queued fyi agent items expire on the next dispatch pass, even at a busy target, after 30 min
    (`dropped` `ttl`); normal (reliable) items never expire (#6415), and urgent, owner and system words never expire or merge. Each is told as a drop notice. The next typed
  principal handoff after any drop carries one host-written summary in its provenance line (`q=1 Quality 0 expired 126,
  SRE 1 expired 64`: items still waiting, then per sender label waiting/expired/replaced, with `-<4 hex>` added when two senders share a label; at most 96 characters), only if
  read composer geometry (Copilot, Claude or Codex box) proves the widest frame with it still fits; a Claude or Codex fit only trims the batch and gates the summary, never refuses the head; otherwise, or if no key went, the counts wait for a later handoff. Known limits:
  topics are unsigned (like priority) and only reach the same sender's own items; a restored item keeps no topic; an
  envelope-framed (non-principal) handoff shows no summary.
## Guarantees, each with its hosted-CI test (fakes for console, clock and transcript)
Slice 1 is split at the owner-approved 14:49 PT Nov 21 cap: envelope/HA identity, then the
`DeliveryJournal` writer. It is not yet wired to delivery or acknowledgement paths (slice 2).
The writer leaves `seq` null until supplied by the later reservation; it never reserves one.
Its in-memory handoffs provide the parser verifier; restart classification/replay is slice 2.
The file is `delivery.jsonl`, with a CurrentUser DPAPI-protected `delivery.key` in the same folder.
A key that cannot be read is never replaced; a post-handoff write failure retains uncertainty.
If `delivery.key` is missing beside a nonempty `delivery.jsonl`, opening refuses with
`reason=missingKey`, preserving the journal without generating a replacement key.
An empty journal may initialize a new key. Drops require a matching durable enqueue
or demotion and no historical handoff. Legacy terminal records cannot transition back
to typing, uncertainty or delivery; delivered may only advance to acknowledged.
Authenticated terminal outcomes keep their existing idempotent first-outcome behavior.
1. **Identity and journal.** Every delivery has `from`, `id`, `at`, and a `seq` once reserved. The journal is JSON lines beside the host diagnostics journal: metadata (including sender/target IDs), length and an HMAC-SHA256 under a
   DPAPI-protected host key, never text. `enqueued` (flushed before any ack), `handoff` (pre-key
   reservation), `typed` (post-key: injector result, box check, time), `delivered` (verified header in a user
   turn), `acked`, `dropped`, `unconfirmed`. Failed `enqueued` write: no ack. Failed `handoff` write: no
   keys, no new success ack; an accepted item and its stored payload stay owed. After the first key, a failed
   `typed` write, timeout or unknown result keeps `handoff`: `unconfirmed`, never success or blind retry.
   Tests: records in order, sender/target IDs, display-only labels and no text; full disk refuses; post-key write failure stays `unconfirmed`; stale/unknown IDs or zero/two role holders refuse and hold without name/HA/substring fallback.
2. **Ordering.** Per session: urgent before queueable; urgent by class, then arrival; queueable FIFO.
   Once idle, each lane's `seq` is checked against user turns, skipping numbers the journal explains (dropped, or reserved before a crash); any other gap or reorder is journaled and a status warning,
   never a page. Tests: an urgent overtaking 20 queued warns nothing; a lost `q5` warns once.
3. **No silent drops.** Proven removals (TTL, supersede, overflow, restart before handoff of a `pending`
   item) write `dropped` with the reason in the summary line; ctrl+c, esc esc and other handoffs follow rules
   4-5. A drop sends a `from=system` fyi `dropped id=<id> reason=<r>` to the sender's `reply_to` session
   (from `reply-session.ps1`, kept in `dropped`), rebuilt on replay, no TTL, until seen; never about a
   notice. A notice is not recovery. **Durability** (6870556195): the ack says `queued` (accepted) only once
   the protected payload is recoverable from this host's queue store by the same id, kept until verified `delivered`
   or a proven removal (`queued`, `pending`, timeout or unknown never permit disposal); this does not promise cross-node recovery. Else `pending`,
   promising nothing. Sender retention is not accepted; a cross-machine `queued` says `durable: true`, so the
   sending host releases its own custody (#6809). `queued` is durable only after the payload is flushed, its
   write-through no-replace rename succeeds, and the journal record is flushed; a failed publish is refused,
   never `queued`. A same-id re-offer dedupes, no keys. Tests: no store
   gives `pending`; a re-offer types once.
4. **At-least-once where provable, never duplicated.** Retry (at most twice, same id) only if the exact id is
   absent from the transcript, the session is confirmed idle, and positive proof shows nothing was submitted
   (the injector reports no key went, or the box holds exactly these words). Unknown, busy or
   accepted-pending never authorizes keys. Only the item's own submit key is re-sent, in its lane; queueable
   never gets Enter while a turn is actively generating. Any other item unconfirmed after 120 s (ctrl+q: next idle plus
   60 s) stays `unconfirmed`: journaled, a status warning, the sender told, never retried; a later verified
   sighting promotes it to `delivered`. A repeated id shows once, flagged. Tests: absent id, idle and no key
   went retries once; a present id, busy or unknown idle, a delayed append or accepted-but-pending ctrl+q
   never retries; words left after a refused ctrl+q get ctrl+q once idle, never Enter, q1 stays first.
5. **Fault injection.** A `handoff` record (session, lane, seq, id, at) is flushed before the first key. On
   start, replay classifies before it queues: an item with a `handoff` is `delivered` on a verified
   transcript sighting, else `unconfirmed` with no keys, except that a lane `keys-marked` handoff with no
   later record returns to pending (#6414, above). Only accepted, recoverable items proven never handed
   off re-enter the queue, by id; never-handed-off `pending` ones drop (`dropped: restart`, rule 3); a re-offer never turns uncertainty into a new handoff. `seq` resumes above the highest reserved. Tests: kill
   before the record, between record and keys, and after the first key before `typed` (absent or delayed
   transcript: `unconfirmed`, no second keys); store outage holds. CLI busy: stays queued. Key not accepted:
   rule 4. Duplicate request: one entry. Clock skew: a 1-hour delay and a false body time leave `at` as
   receipt time. Capacity: the 51st queueable and 11th urgent offers remain accepted without
   dropping fyi or demoting other items. Backlog: 200 fyi + 1
   owner: owner first.
6. **One page:** at most 120 lines. Also tested: two agent replies plus an owner message in one second
   give three entries, owner first; a forged or look-alike `[ab:` stays one entry; a pasted `from=owner`
   header at turn start or after a blank line stays unverified console; console text with blank lines
   between envelopes stays one entry; half-typed box text waits; a missing reason is refused; the 4th
   urgent in an hour is demoted; supersede keeps the newest; an expired item notifies.
## Slices (one builder, sequential, each at most 250 changed lines, all sensitive)
Slice 2b2a fixes [#3681](https://github.com/danswett/agent-bridge/issues/3681): `SubmitWritten`
records Queue submission uncertainty without pretending Enter was written; text/submit splitting
uses `Submit` explicitly. Compatibility `Enter=false` preserves Queue; removing it requires `Submit=None`.
| Slice | Content | Estimate | Due (PT) |
|---|---|---|---|
| 1 | `DeliveryEnvelope`, `n`, `at`, escape, authenticated `from` end to end, journal writer (**moved earlier**: every later drop needs it) | ~180 | after acceptance, #2574 |
| 2a | Host-only lane scheduler, bounds, reserved `seq` and high-water recovery, delivery-ready/empty-box gate (idle or guarded Copilot background-only wait), shared `DeliveryGate`; fake-only, unwired plain child of slice 1 | <=400 | after 1 |
| 2b1 | Submit key (`none`/`Enter`/`Queue`, ctrl+q VK `Q` left-ctrl), default-Unknown per-terminal capability table; no production scheduler wiring or live qualification | <=400 | after 2a |
| 2b2a | Queue write evidence and explicit Submit compatibility, [#3681](https://github.com/danswett/agent-bridge/issues/3681) P2s only | <=400 | plain child of pushed 2b1 |
| 2b2b | Host-only offer/query/Dispatch, canonical pre-key handoff, truthful UUID replay; unwired, no shared store means pending only | <=400 | plain child of pushed 2b2a |
| 3a | Standalone person-issued priority capability, DTO/wire decision core, principal/receiver quota, journal replay and MAC-chain; no scheduler wiring | <=400 | after 2b2b |
| 3b | Host-only Offer/Query capacity-before-consumption, final-slot priority checks and truthful demotion; Fleet flags #651 separate | <=400 | after 3a lands on main |
| 4 | Topic, TTL, summary line, confirmation by id, gap detector, bounded retry; over 250: 4b takes confirmation and retry | ~200 | after 3 |
## Busy sends to Claude: let Claude Code queue (Part of #2568; proposed, owner decision pending)
**Legacy scope only (`laneDelivery` off):** this historical proposal, its option-2
coexistence ruling and qualification cases below predate the strict host-held path.
They do not govern lane-enabled Claude: that path always holds normal sends until
idle, uses the lane journal, and ignores `claudeBusyQueue`. No qualification or
activation is granted by retaining this history.
Status: legacy only, as the [`agentMessaging.claudeBusyQueue` row in host-config.md](host-config.md) says: the flag counts only with `laneDelivery` off, and with `laneDelivery` on (the default) Claude sends use the host-held queue whatever it says. The rest of this section is the historical draft. The flag defaults off; slice B (#3843) is merged and does not arm it. Goal: stop refusing a working Claude on the default transport, so a busy refusal no longer needs the HA fallback. Phase 1 lane delivery stays Copilot-only and its journal, scheduler and slices are untouched; this is the Lite/`AgentAsync` typing path Claude uses, and **it stays Claude's path with `laneDelivery` on** (owner option 2, #3901): the lane does not replace it. **Rule: the `claudeBusyQueue` flag stays OFF until all of these have landed: slice C (#3865), D2a (#3869), D2b (#3876, #3926, #3952, #3968, #3973 and #3977: the store, the watcher, the derived slot, the arm keeper and the session-end release described below; #3926 holds a slot that nothing clears until #3952 and #3968 land with it, so those three merge together or in that order) slice E with its exit-6 caller fixes (slipgates-fleet #1148), and the option-2 slice (#3901), because the fleet will run with `laneDelivery` on; arming is then a separate owner act, after the SRE qualification in [busy-claude-queue-qualification.md](design/busy-claude-queue-qualification.md) passes.** Register it in the fleet flag registry ([#651](https://github.com/danswett/slipgates-fleet/issues/651)). Line numbers below are for `LiteDeliver.cs` and `ReplyService.cs` on main 269b9a1 and must be re-checked before a slice cites them.
**Today.** `LiteDeliver` refuses a working Claude unless the flag is on: `Ready(s, busyQueue)` (LiteDeliver.cs:214) is `Question is null && (Status==Idle || busyQueue && Status==Working)`, and the request sets `RequireIdle = !busyQueue` (:133); `AgentAsync` rechecks (ReplyService.cs:715, :749). Lite also checks the composer (:116) and the rate limit. HA replies were removed in H3 (#7686). `ReplyMode {Steer,Queue}` is read by nothing; `QueueSubmit` (ctrl+q) is Copilot-only.
### Verified versus assumed
- **Verified:** a Claude prompt typed while it works is a `queue-operation` `enqueue` with that content (2.1.312, seen live; [host-replies.md](host-replies.md) line 15), which confirms by identity. A prompt typed while idle is a `user` entry with the same content. When Claude takes a queued prompt it records a `user` entry with `promptSource: "queued"` and the same words; the repo's Claude prompt parser (`AgentPrompts.cs`) documents this as seen live on 2.1.312 and already treats it as the enqueued prompt's consumption.
- **Assumed, UNPROVEN until a real-transcript fixture proves each:** the `dequeue`/`remove` (`absorbed_mid_turn`) rows (from a peer builder's read-only notes, not checked here), so **a `remove` does not free the held slot or end a watch as proof of removal until proven**; Claude Code's own queue cap and TTL; what Esc, a Claude restart or a session end does to a queued prompt (assumed: a restart drops the in-memory queue); Claude's suggested-prompt text (below).
### Owner change (the rule, for approval)
For a Claude target on the default transport, a **busy** session (`Working`, no pending `Question`) is not refused: Lite sends with `RequireIdle=false`, the relay types once and Claude Code queues it. Copilot, Codex, the urgent lane and the lane journal are unchanged. Flag `agentMessaging.claudeBusyQueue`, default off, own-account only, ANDed with `liteKill.On`, read afresh, fail closed. Kept: rate limit, pending `Question` refusal, unknown status refusal, `StillCurrent` fence before the first key, `KeysGoing`, and `KeySend.Expect` (the keys are held to the box's rows as read).
### Composer guard: owner decision (a), Nov 22, 2026 PT
Recorded by Chief S16 ([comment](https://github.com/danswett/agent-bridge/pull/3828#issuecomment-7094450173)) and relayed by Engineering R9; not yet in owner-decisions.md. Keep the `composerNotEmpty` guard, type past Claude's suggested-prompt placeholder, refuse if unsure, never type over a real draft. **Recognition is UNPROVEN:** the repo records that a screen read cannot tell Claude's suggestion from typed words (LiteDeliver.cs ~237, ReplyService.cs ~765, host-replies.md line 277), and today's Claude check refuses only a box starting with `/` or `!`. So the rule is: refuse unless the box is positively empty or shows exactly the known hint (`ClaudeComposer.QueuedHint`, `Press up to edit queued messages`). Slice C (#3865) implements this and proves that hint text from a real screen before the flag can be armed; until then busy sends to a non-empty box are refused. Sessions the host launches avoid the placeholder entirely: launches set `CLAUDE_CODE_ENABLE_PROMPT_SUGGESTION=false` ([host-launch.md](host-launch.md#remote-launch-route)); a Claude session the host did not start can still show one.
**A labeled top rule ([#4791](https://github.com/danswett/agent-bridge/issues/4791); the cause is a hypothesis, not reproduced):** a Claude box under a top rule that carries a short label is found, and is typed into only while empty or showing that hint, **with the flag off too**; otherwise `composerNotEmpty`, no keys. The exact shape is in [host-replies.md](host-replies.md#claude-code-and-codex).
### Risks
1. **Duplicate or ambiguous handoff.** Claude is not on the lane, so there is no `handoff` journal. After any key goes, an unknown result is never resent by the relay or `reply-session.ps1`, and never falls back to HA. A retry is allowed only for a refusal, which means nothing was typed ([reply-deduplication.md](design/reply-deduplication.md); [agent-lite.md](protocol/agent-lite.md)).
2. **Screen Expect.** The screen redraws while Claude works; confirmation is the transcript, not the screen.
3. **Ordering.** One relay message per node at a time. A send while another is in flight, Accepted or held is refused `queueHeld` with no keys; it does not wait behind it. No urgent overtaking.
4. **Prompt between check and keys.** The fence is taken before the first key; a question seen then aborts with nothing typed.
5. **Provenance and arming.** The text keeps the framed sender line and arrives as `origin` human. The flag is host config only; no message arms it. See "Provenance past 600 s and after a restart" below.
### States, terminal state and what the sender is told
- **Status store (R9 ruling; slice D2b):** a small host-owned store, separate from the lane journal and never shared with it, **in memory only** (the owner's decision D2 on [#3875](https://github.com/danswett/agent-bridge/pull/3875), relayed by Engineering R9; not yet in owner-decisions.md): nothing is written to disk. One record per send, created before the first key, holding ids, a state and times only: never message text, never the target's name. Fields use the receipt design's vocabulary ([#3875](https://github.com/danswett/agent-bridge/pull/3875), agent-lite.md), whose receipt answers `status: "receipt"` with the journaled outcome in `code`, or `status: "unknown"`, for the asked `request`; so its probe can read this store later: `request` (the signed request id), `principal` (the signed sender principal, kept as in the receipt journal so a probe from anyone else learns nothing), `state` (the acknowledgement kind as the receipt's `code` carries it: `in-flight`, `queued`, `delivered` or `unconfirmed`; `refused:<code>` and `unknown` are never written here, since a refusal before any key writes nothing and an absent record answers `unknown`), `reason` (null, or `noRow`, `watchEnded`, `claudeRestart` or `sessionEnded`; `removed` only once `remove` is proven), `at` (first offer, UTC), `until` (the Accepted time plus 120 s, set when the record becomes `queued`; before that the deadline is the replier's confirm window, 60 s from the keys) and `held` (true while the sent prompt may still sit in Claude's own queue: set when the keys go, cleared by its consumption, or by a Claude restart or session end, never by the 120 s report). Bounds: a record is kept 150 s from `at` (the receiver journal's window), but a `held` record is kept until `held` clears, and the store holds at most 4,096 records (its bound). A send that fails with an error after creating its record and before any key goes removes that record at once, so it never holds the slot for those 150 s ([#6061](https://github.com/danswett/agent-bridge/issues/6061)). A record that cannot be created (the store is full) refuses the send before any key, with the code `statusFull` (never `busy`); one that cannot be read answers `unknown`, never `delivered`. **A host restart forgets every record**, as it does the receipt journal (150 s, memory only): a lookup afterwards answers `unknown`, which for a send that was Accepted is reported `unconfirmed`. The host never re-types after a restart, because the store never held the text; nothing is retried. Surviving a restart would need its own owner decision.
- **Accepted:** the `enqueue` row for this send's content is seen (verified signal), within the replier's confirm window of the last key (**60 s**, `ReplyOptions.ConfirmTimeout`, which the host does not override). A `user` row with the same content, from a session that went idle between the check and the keys, counts the same, so a busy-to-idle flip is not read as `Unconfirmed`.
- **Delivered:** the idle `user` row above, or, for a send that was Accepted, the later `user` entry with `promptSource: "queued"` and the same words, or, for one Claude takes while it works, the `queued_command` attachment of the same words (#6061). A send is Accepted (`queued`) until the watcher (D2b) sees that entry; before then it is not claimed Delivered.
- **Unconfirmed, terminal for the report, not an expiry:** keys went but no `enqueue` or `user` row within the 60 s confirm window (`noRow`; until then the send is in flight and holds the slot); or Accepted and not consumed within an **absolute 120 s** of Accepted, whatever the turn is doing (`watchEnded`; no "next idle" wait, so a stuck turn ends the watch); or the Claude process restarts (`claudeRestart`; a queued result for that send that arrives after this settlement is still acked `unconfirmed`, never `queued`, even once a later send has pruned the settled record, #6061) or the session ends (`sessionEnded`); or the host restarts (the store is memory only, so every pending `in-flight` or `queued` item is lost and is reported `unconfirmed` from then on). **At 120 s the host stops watching and the sender is told `unconfirmed`; the prompt is not removed.** The relay never sends Esc or ctrl+c, so Claude keeps it queued until it takes it, which can be long after (a 15-minute turn). The record stays `held`, and if Claude later takes the prompt (the `promptSource: "queued"` entry, or the `queued_command` attachment of the same words when Claude takes it while it works, #6061) the record moves from `unconfirmed` to `delivered`: a late delivery, which is exactly why a resend would duplicate it. Never retried, never re-typed, never over HA.
- **Told once, and the sender's own limit:** there is no push. The state is held in the status store; the sender is meant to ask for it by request id (pull, as the S5 owner decision says). The lookup op `agent.receipt` of the receipt-lookup design (#3875) is built (#8954); a sender asks it with `agent-bridge-host send status --request <id>` (#6861, [local-pipe.md](protocol/local-pipe.md#agentreceipt-ap5-lite)). An `unconfirmed` answer can later become `delivered` (a late consumption) and never goes back; no answer ever permits a resend. **The sender can only ask while it still holds the sealed envelope: at most 120 s, 64 entries (#3875).** After that its last word stays `unconfirmed`, and a later delivery is visible only in the host's status, not to the sender. After a host restart the store is empty and the lookup answers `unknown`, which the sender reports as `unconfirmed`. Where a notice is shown, it comes from the store and is not the only copy.
- **Timings:** 10 s is the sender's wait for the receiver's acknowledgement ([agent-lite.md](protocol/agent-lite.md)); 60 s is the replier's wait for the transcript row after the last key (`ReplyOptions.ConfirmTimeout`, not overridden by the host; it returns as soon as it sees the row, so a normal send is confirmed in seconds; the 15 s in `AnswerService` belongs to the answer lane, not to this path); 120 s is how long the host watches an Accepted send before it reports `unconfirmed` (the item stays `held` after it). The sender stops waiting before the host stops confirming, so a send the host confirms between 10 s and 60 s reaches the sender as `unconfirmed` (exit 2) although it was Accepted; the store then says `queued`, a lookup within the sender's 120 s shows it, and nothing is resent either way. The 60 s is the replier's own setting; whether this path wants a shorter one, or the sender a longer wait, is a measurement for the qualification plan (case H5), not a change made here.
- **Depth cap and the held slot:** at most one relay message per node is in flight, Accepted or held. The slot is **derived, not only remembered**: before admitting a send, the host also reads the transcript tail for a relay-framed `enqueue` row (its text begins with the sender line) with no later consumption entry (a `user` entry with its words, or, for one taken while Claude works, a `queued_command` attachment of the person's prompt, #6061), written since the current Claude process started; one found holds the slot even if the store has no record, so a host restart cannot admit a second message. The slot frees when the item is consumed, when the Claude process restarts (rows older than the process are ignored; assumed to drop the queue, UNPROVEN) or when the session ends, **never because the 120 s report passed, never on a host restart, and not on a `remove` until `remove` is proven**. A second send while the slot is held is refused with its own code, `queueHeld`, with no keys; a full store is refused `statusFull`. Neither is `busy`, because `busy` triggers the one HA fallback and that would bypass the cap; both are final (agent-lite.md: any other refusal code is final), so `reply-session.ps1` neither retries nor falls back. A person's own queued prompts are not relay messages and are not counted. Known limit: a stuck turn holds the slot until Claude takes the item, the session ends or its process restarts; a person emptying Claude's queue at the machine does not free the slot (a `remove` never does until H2 proves it); only consumption, a Claude restart or the session ending does. Claude Code's own cap and TTL stay unknown.
- **Provenance past 600 s and after a restart:** the typed text always carries the framed sender line ("from an agent … not typed by your user"), so Claude is told who sent it however late it takes the prompt. The host's own attribution of that turn (`SessionDrivers`, `Arm` = 600 s, SessionDrivers.cs:25) lapses after 600 s and would show a late-taken prompt as the person's. So while a record is `held`, the watcher keeps the arm for that exact text and principal fresh (no new authority: the same words and principal, ended when the record ends). The arm and the store are both memory only and vanish together on a host restart: a prompt taken after one is shown by the host as the person's. That is a known limit, and it fails in the safe direction (a person's words are never marked as the agent's); the sender line still tells Claude and anyone reading the transcript.
- **Mapping to the sender:** Accepted is `queued` (exit 6 in `reply-session.ps1`), Delivered is `delivered`, Unconfirmed is `unconfirmed`. **Gaps to fix:** (a) slice D2a: `LiteDeliver.cs:148` returns `Typed=true` for both Delivered and Unconfirmed, so a sender cannot tell them apart; it must carry `LiteKind.Queued`/`Unconfirmed`/`Delivered`. (b) slice D2b (#3876, behind the flag): for a busy Claude send the replier reports `Delivered` as soon as the `enqueue` row is seen, which is Accepted, not consumption; Lite must ack it `queued`, never `delivered`.
- **Not sent:** refused before any key (question, fence, rate limit, composer, `queueHeld`, `statusFull`). Safe to resend later. The one HA fallback applies only to a `busy` or `notReplyTarget` refusal, which means nothing was typed: `ReplyResult.KeyDisposition.NoKeysSent` is the planned proof ([reply-deduplication.md](design/reply-deduplication.md), cut 3) and is not built yet, so until it is a Lite `busy` or `notReplyTarget` refusal is itself the proof, because Lite refuses before any key goes; once it exists the fallback requires it. Never after Accepted or Unconfirmed, and never for `queueHeld` or `statusFull`.
- **Coexistence with `laneDelivery`, settled (owner option 2, relayed by Engineering R9, recorded by Quality on #3866; not yet in owner-decisions.md):** Claude keeps the busy-queue typing path even with `agentMessaging.laneDelivery` on. The lane serves Copilot; it does not replace the Claude path. Before this, Lite refused every non-Copilot target while the lane was on (the gate at LiteDeliver.cs:96), so the flag did nothing then. Slice #3901 (merged) changed that gate: with `claudeBusyQueue` on, a Claude target skips the lane gate and lane block and is typed on the legacy path (its legacy text, guards and replier; Claude's words are not normalised by the lane journal). With the flag off a Claude is still refused `notReplyTarget` while the lane is on, as before. Copilot, Codex, the lane, its journal and scheduler are unchanged.
- **Incomplete history on admission:** without a currently held record, transcript-derived admission requires a readable, complete transcript of at most 4 MiB. An unreadable transcript, an unterminated last row or any larger transcript leaves the slot held/unknown and refuses `queueHeld` with no keys, even before the first relay send on a live host, after a host restart, or when the tail shows consumption or the current process is newer. A missing transcript remains admissible. The consumption/process-restart release rules above require complete history for this admission check; missing earlier rows are never proof the queue is empty. This is a conservative availability limit, not proof of an outstanding relay prompt, and is intended (#6061).
### Tests (RED first)
Busy Claude types once and is Accepted; a Copilot actively generating a turn, or in the [background-only wait](protocol/agent-lite.md#copilot-background-only-wait), still refuses (#6307); question, draft and ambiguous screen refuse with no key; flag off keeps Busy; busy-to-idle flip is not `Unconfirmed`; a keys-went send with no row in the 60 s confirm window is `Unconfirmed` (`noRow`); Accepted not consumed at 120 s is reported `unconfirmed` (`watchEnded`) and stays held; a simulated host restart forgets the record, the lookup answers `unknown` and never Delivered, and nothing is typed again; after a host restart a relay-framed unconsumed `enqueue` in the transcript still holds the slot and a second send is refused `queueHeld`; rows older than the current Claude process do not hold it; Claude restart or session end ends the report and frees the slot; a `remove` row does not free the slot; the held slot survives the 120 s report; a second send while a message is held is refused `queueHeld` with no keys, is not retried by `reply-session.ps1`, and never falls back to HA; a full store is refused `statusFull`; a prompt taken after the 120 s report moves the record from `unconfirmed` to `delivered`; a prompt taken after 600 s is still attributed to the agent (the arm is kept fresh while held); a prompt taken after a host restart is shown as the person's while its text keeps the sender line; a send confirmed at 12 s reaches a 10 s sender as `unconfirmed` and the store says `queued`; a held record outlives the 150 s window until it clears; `enqueue` then `remove` is not Delivered; an unknown result is never resent; an Expect race (the box changes after Lite's read, before the keys) types nothing; with `laneDelivery` on, a busy Claude with the flag on is typed on the legacy path and the lane records nothing, with the flag off it is still refused `notReplyTarget`, Copilot stays on the lane, and Claude's typed words equal the no-lane path.
### Rollback
Turn `claudeBusyQueue` off (the rollback of the qualification plan): `RequireIdle=true` and the Busy refusal return. The status store is memory only and vanishes with the host run; nothing is replayed and there is no migration. With the flag off and no restart, new sends never use the store, a running watch ends at its 120 s deadline, the arm keeper of a held send keeps running (neither reads the flag) until the record is no longer held, and a held record stays held until the session ends, Claude restarts and the flag is on for the next send, or the host restarts; turning the flag back on finds those slots still held (qualification case G5).
### Slices (each at most 250 changed lines, sensitive, after owner approval)
A this doc (#3828) and D1 (docs child: states, timings, depth cap, memory-only status store, reconciled agent-lite, local-pipe and reply-deduplication text). B flag, admission rule and tests, default off ([#3843](https://github.com/danswett/agent-bridge/pull/3843), merged); it does not touch the outcome mapping. C composer rule, empty box or the exact queued hint ([#3865](https://github.com/danswett/agent-bridge/pull/3865), about 70 lines). D2a the `LiteDeliver.cs:148` outcome mapping to `LiteKind` ([#3869](https://github.com/danswett/agent-bridge/pull/3869), about 15 lines). D2b is five slices, each a plain child: D2b-1 the `queued` stage and Lite's `queued` ack ([#3876](https://github.com/danswett/agent-bridge/pull/3876), about 40 lines); D2b-2a the memory-only status store with `held`, `reason`, the `statusFull` and `queueHeld` refusals and the depth cap ([#3926](https://github.com/danswett/agent-bridge/pull/3926), about 290 lines with tests); D2b-2b1 the transcript reader and the lazy check: a prompt Claude takes later frees the held slot and the record becomes `delivered` ([#3952](https://github.com/danswett/agent-bridge/pull/3952), about 200 lines); D2b-2b2 the active watch with the 120 s deadline and the `watchEnded` report ([#3968](https://github.com/danswett/agent-bridge/pull/3968), about 190 lines); D2b-2c the transcript-derived slot after a host restart, the Claude-restart release and the arm kept fresh while held ([#3973](https://github.com/danswett/agent-bridge/pull/3973), about 270 lines with tests). The `noRow` deadline is the replier's existing 60 s confirm window, which Lite records as `unconfirmed` (`noRow`). E `reply-session.ps1` result mapping with its exit-6 caller fixes (slipgates-fleet #1148, about 60 lines). Lane: owner option 2, a Claude keeps the busy-queue path with `laneDelivery` on ([#3901](https://github.com/danswett/agent-bridge/pull/3901), about 15 lines of code and 50 of tests). Retiring the HA fallback is not in these slices: it is an owner act after the held qualification (QUAL-1 witness) and an SRE live test. Coordinate with the Phase 1 builder (S2b, S3, S4, S6): no edits to their branches or the slice table above.
## Live test (SRE Lead, disposable sessions; builder's harness): 1, 3, 4, 5 after slice 2; 2 after 4
1. Urgent, 5 queued and urgent within 2 s: 2 steered entries and 5 separate `queued` turns, in order.
2. ctrl+c, esc esc mid-queue, then a host kill: nothing silently lost or duplicated; replay per rule 5.
3. A long turn plus 20 fyi, then an owner message: the owner message arrives first.
4. Windows Terminal and conhost, kitty and non-kitty: fills the table; not capable permits only safe host Enter (idle, never the Copilot background-only wait), never native Queue submission.
5. `send_session_message` spike: steer or queue, sender, order, confirmation. Not adopted.
## Stale orders (Part of #4435, slice 1, no protocol change)

A relay message that arrives after a NEWER one from the same sender is typed as before and its provenance header adds
`STALE: sent HH:mm PT, a newer message from this sender was delivered first`. Nothing is dropped, reordered or held; a message that
types nothing (busy, refused, unconfirmed) never raises the newest time. The time compared is when the sender first asked to send:
`agent.send` takes an optional `sentAt` (Unix seconds) that a tool retrying a busy send passes on every retry,
because each `agent.send` is a new sealed envelope whose signed lifetime is at most two minutes. It rides beside the envelope, unsigned,
so it is ADDITIVE and OPTIONAL (no version change; a host that does not know it ignores it) and LIMITED: it only orders messages from the
same authenticated sender to the same session and prints the time, and is never read for authorization, expiry, dedupe or anything else.
A `sentAt` more than two minutes ahead, over a day old, or not whole seconds is ignored (on `agent.send` as if none was given; on the
receiver the header says `send time not given`), never trusted. With none, `issuedAt` is used. Strictly older is stale;
equal times are not. The newest time per sender and target lives in memory for the host run (a restart forgets it and marks fewer, never
more). A per-sender `seq` would be a signed-body change (protocol version) and is a later slice.

## Out of scope: app rendering (#2538), the reply slot (#1323), which host types (#2560), CLI changes.
