# Bridge Protocol v1: session history

*Proposed for #292, 2026-11-04. The conversation pane's history (ui.md §6.4 History, H0–H8,
decided by the owner on 2026-11-04 as H1–H9 on #292) needs earlier turns than `activity`
carries. This is the wire format for them.*

`activity` ([v1-sessions.md](v1-sessions.md#activity)) carries only a session's latest prompt,
response and reasoning. `session.history` pages back through the turns before it, from the
transcript the host already reads, so a client can draw a session's whole conversation as one
column. Every rule of [v1-sessions.md](v1-sessions.md) holds here: JSON and its sizes, times,
[Malformed records](v1-sessions.md#malformed-records), the channel framing and its deflate.
C# records matching this document are in `src/AgentBridge.Protocol/History.cs`.

## What it needs to do

From ui.md §6.4 H8 and #292:

* turns with stable ids, in order, each with its time;
* a page of turns before a given turn (a before-cursor), and whether older ones remain;
* a flag on a turn cut short or unreadable;
* live turns carrying the same ids, so a turn loaded twice is drawn once;
* the start of the session marked ("Start of session · date", H6), and history that stops short
  of it said so ("Start of available history");
* about 20 turns a page and 500 kept (H3); resolved questions and approvals kept as far back as
  history goes (H4);
* a turn is a prompt and everything until the next prompt, scheduled and agent-sent prompts
  included (H7, #489).

## Measured first

Before choosing caps, the transcripts on one heavily used development machine were measured on
2026-11-04 (counts and sizes only; the script read no content into its output). Copilot: 466
transcripts, 3.6 GB, the largest 482 MB. Claude: 1 small transcript. Codex: none on that
machine, so Codex's numbers come from its recorded fixtures only.

| Copilot, per session | median | p90 | p99 | max |
|---|---|---|---|---|
| Turns | 1 | 20 | 138 | 486 |

| Copilot, per turn | median | p90 | p99 | max |
|---|---|---|---|---|
| Transcript bytes | 177 KB | 1.8 MB | 14.6 MB | 64 MB |
| Prompt text | 491 B | 5.9 KB | 7.4 KB | 12.9 KB |
| Response text (all of the main agent's) | 506 B | 2.6 KB | 11.7 KB | 83 KB |
| Reasoning text | 93 B | 7.5 KB | 126 KB | 1.3 MB |
| Tool calls | 5 | 34 | 206 | 2,257 |
| Questions | 0 | 0 | 3 | 13 |
| Approvals | 0 | 3 | 12 | 120 |
| Delegate starts and ends | 0 | 0 | 6 | 36 |

Reading 20 turns from the end of the three largest transcripts: a full parse took 3.3–8.4 s;
reading backwards to the 21st prompt and parsing only that took 86–784 ms (5–21 MB read). No
session had more than 500 turns. So:

* **A page is read backwards from its cursor**, never by parsing the transcript from the start.
* **A turn is mostly bytes no client sees.** Tool results and delegates' records are most of a
  turn's 177 KB; what a client shows is a few KB. Lines are filtered by a byte search before any
  is parsed as JSON, as the tail already does ([TranscriptTail](#what-a-host-reads)).
* **Reasoning is the long tail.** It is cut per part as `activity.reasoning` is, and goes first
  when a turn is over its budget.
* **A page is bounded by bytes as well as turns.** 20 turns of median size fit one message;
  20 at p90 do not. A host sends as many as fit, at least one, and a client asks again.

## Capability

A host that serves history lists `sessions.history` in `hello`'s capabilities. A client that
does not see it sends no `session.history`, and says "Earlier messages aren't available from this
machine" above the oldest message it has (ui.md §6.4 H5). Older clients never send the op and see
nothing new but `activity.turn` and `activity.responseTurn` ([below](#live-turns-and-history)), which they ignore.

A host that also keeps a journal of the main agent's replies lists `sessions.history.replies`
([Replies](#replies)).

## `session.history`

Request `data`, read as every request a client sends is read today (below, and #897):

```json
{ "id": "4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b", "before": "h1.AAECAwQF…", "limit": 20 }
```

| Field | Notes |
|---|---|
| `id` | The session, as in `session.get` |
| `before` | Absent for the newest page. Otherwise the `before` of the page the client last received for this session: the page holds the turns before it. At most 256 bytes |
| `limit` | Turns wanted, 1 to 50. Absent means 20 (H3). A host may send fewer, never more |
| `replies` | `true` asks for `replyCount` and `lastReplyTurn` on the newest page ([Replies](#replies)). Sent only to a host that lists `sessions.history.replies` |

The result is one of:

| Result | Meaning |
|---|---|
| A page: `{ "turns": [Turn…], "before"?: …, "start"?: {…}, "partial"?: true }` | See below |
| `{ "missing": true }` | The session is not one this host lists now: it has ended and been dropped, or never was. As `session.get` |
| `{ "stale": true }` | `before` is not one this host can continue from: it is malformed, was made for another session or another transcript, its turn is no longer where it was, it aged out of the newest-500 window, or the host could not revalidate it within its read budgets. The client keeps what it has drawn, asks again without `before`, and merges the new pages by turn id ([Live turns and history](#live-turns-and-history)) |
| `{ "unavailable": "<why, in words>" }` | The host has no history for this session: its transcript can't be found or read, or this agent's transcripts aren't read for history. At most 256 bytes. A client shows "Earlier messages aren't available from this machine" (H5) and may show the reason as secondary text |

A request that is not an object, has no `id`, has a `before` that is not a string, a `limit` that
is not a whole number, or either out of range fails as a request (`{"ok": false, "error": …}`),
as for any malformed request. As for every request today, a host reads a number sent as a
string as that number (`"limit": "5"` is 5, then range-checked), matches field names without
regard to case, and ignores fields it does not know. Clients send `limit` as a JSON number and
names as written here; whether hosts should refuse the rest is #897.

### A page

```json
{
  "turns": [
    {
      "id": "w8Vb3l0V7lH2eQ3cXk1rYA",
      "at": "2026-10-28T04:22:43.182Z",
      "prompt": { "text": "Run the tests" },
      "parts": [
        { "id": "Hq2…0", "kind": "reasoning", "at": "2026-10-28T04:22:45.010Z", "text": "The suite is in tests/." },
        { "id": "Hq2…1", "kind": "tool", "at": "2026-10-28T04:22:45.010Z", "tool": { "id": "call_6", "name": "powershell", "summary": "Run the protocol tests", "status": "done", "startedAt": "2026-10-28T04:22:45.010Z", "endedAt": "2026-10-28T04:23:40.000Z" } },
        { "id": "Zp1…0", "kind": "response", "at": "2026-10-28T04:23:41.500Z", "text": "All **47** tests pass." }
      ]
    }
  ],
  "before": "h1.AAECAwQF…",
  "partial": true
}
```

| Field | Notes |
|---|---|
| `turns` | [Turn](#turn)s, **oldest first**: the newest `limit` turns before `before` (or the newest of the session's, without it) that fit the message. At least one unless there are none before it |
| `before` | The cursor for the page before this one: pass it to get older turns. **Absent when nothing older will be served**, and then `start` is present |
| `start` | Present exactly when `before` is absent: this page reaches the start of what the host serves. `{ "at": time }`: the start of the session, its first record's time, for "Start of session · Mon, Nov 9, 8:31 AM PT" (H6). `{ "limited": true }`, with `at` absent: the host serves no more (the 500-turn limit, or a turn longer than it reads back through; [Caps](#caps)), and a client shows "Start of available history" |
| `partial` | Not everything of this page's turns is here: a turn here is `unreadable` or `truncated` (read only in part, or cut to its caps). A client shows what it has. Absent otherwise |

**The typed states**, never a silent empty list:

* **Empty:** `turns` empty, `start.at` present: the transcript is readable and no prompt has
  been sent yet. "No messages yet" (H5).
* **Partial:** `partial` set: the page's `unreadable` and `truncated` turns say where.
* **Unavailable:** the `unavailable` result.
* **Stale cursor:** the `stale` result.
* **Gone:** the `missing` result.

### Turn

A prompt and the work it owns (H7). For Copilot, a prompt queued during an assistant
cycle does not take that cycle's reply: it owns work from the next main-agent
`assistant.turn_start`. Notification and scheduled prompts obey the same boundary,
never borrowing an owner's answer. Cursor identity remains the prompt record; the
cycle boundary is recovered independently of page size and after host restart.
If the bounded read cannot recover ownership, the turn is marked `truncated` rather
than guessing which reply it owns.

| Field | Type | Notes |
|---|---|---|
| `id` | string | **Strict (identity).** Stable: the same turn has the same id on every page, in `activity.turn` while it is the latest (a headless session's says that one as `liveId`), after the host restarts and as the transcript grows. Opaque, at most 64 bytes. Unique within the session |
| `kind` | `"user"` \| `"notification"` \| `"scheduled"`? | Origin marker (#2145). A notification uses its own source-system record's id, never an owner's id. Older hosts omit this; unknown values are `unknown` |
| `at` | time | When the prompt was sent: the transcript's own time on it |
| `prompt` | Prompt? | What started the turn. Absent only on an `unreadable` turn |
| `parts` | Part[] | Everything else in the turn, in the order the transcript has it. Empty when there is nothing (a turn just started, or a prompt the agent never answered) |
| `partsMore` | number? | Parts left out: by the per-turn count caps, or by the turn's budget. Absent when none are |
| `running` | bool? | A headless session's turn still running, served from its keeper (#8288 row 16): more may follow, and it ends as the same turn. Absent otherwise |
| `liveId` | string? | A headless session's turn its keeper names apart from `activity.turn` (#10386): only the newest page's last turn has it, when its prompt is activity's, and it is `activity.turn`. A client holds the turn under `liveId` (one turn, not two), and knows it on a later page without one by its `id` and `at`. Absent otherwise |
| `truncated` | bool? | Something in the turn was cut or left out: a part's text cut (`truncated` on it), parts left out (`partsMore`), or only the end of a long turn read ([Caps](#caps)). A client ends the turn with "Cut short · see the machine" (H5) |
| `unreadable` | bool? | The host found a record that starts a turn here but could not read it (malformed, or longer than the host reads). It holds only `id` and `at` (`at` is the time of the first record after it that has one). A client draws "A turn here couldn't be read" in its place, keeping the turns around it (H5) |

#### Prompt

| Field | Type | Notes |
|---|---|---|
| `text` | string | The prompt as the agent received it, at most **8 KiB**, the **start** kept |
| `truncated` | bool? | `text` was cut |
| `from` | `"person"` \| `"schedule"` \| `"agent"` \| `"other"` \| `"notification"`? | **Strict (security).** Who wrote it when it was not the person typing, exactly as `activity.userMessageFrom` (#489): taken from what the agent's own record says, never parsed from the text, or `agent` for a prompt the host itself knew an agent sent through it (a reply or launch, which the transcript does not mark) and so showed as the agent's while it was the latest; the host keeps that for its newest 500 turns while it runs. Absent means the person. An unknown value reads as `other`, never as the person's |
| `label` | string? | As `activity.userMessageLabel`: a schedule's number, at most 64 bytes |

A prompt that can't be read as its `from` says (a `from` of the wrong type) refuses the turn, as
`activity.userMessageFrom` refuses `activity`: read as absent, an agent's prompt would be drawn as
the person's own words. A refused turn is left out of `turns` (Malformed records rule 2), and the
client reads the page without it.

**What is a prompt.** What makes `activity.userMessage` change, for each agent
([Where a host gets each part](#where-a-host-gets-each-part)). Context an agent is given that no
one sent (Copilot's memory, a skill's context, a shell's completion notice; Claude's task
notifications; Codex's injected instructions and environment) is not a prompt. Copilot
`user.message` records with `source: system` are the exception (#2145): they start
separate notification history turns, including steering delivery, and live in
`activity.notice` without replacing the owner's prompt or response. A scheduled prompt or one
another agent sent **is** a prompt, with its `from`.

#### Part

| Field | Type | Notes |
|---|---|---|
| `id` | string | **Strict (identity).** Stable as a turn's id is, unique within its turn, at most 64 bytes. Made from the record a part starts at, and its place in that record. In a turn read only in part (`truncated`, past the bytes a host reads of one turn), the part of a reply written in several records takes the id of the first one still read, so it can change as the turn grows; clients replace a turn whole by its id (below), so this never duplicates a part |
| `kind` | `"response"` \| `"reasoning"` \| `"tool"` \| `"delegate"` \| `"question"` \| `"plan"` | What it is. A client **skips a part whose kind it doesn't know** (it reads as `unknown`), and draws the rest |
| `at` | time | When it happened: for a tool, a question and a delegate event, when it started or was asked |
| `text` | string? (Markdown for `response`) | `response`: one message of the main agent's, at most **16 KiB**, the **end** kept, as `activity.response`. `reasoning`: one reasoning block of the main agent's, at most **4 KiB**, the end kept, as `activity.reasoning` |
| `truncated` | bool? | `text` was cut, or a question's `answer` was (to its 2 KiB, or left out to fit the turn), or a `plan` was: past its first **50** entries, or an entry's `content` past its 512 bytes |
| `tool` | [ToolCall](v1-sessions.md#toolcall)? | `tool`: the main agent's call, exactly as in `activity.history`: its name, a one-line summary (at most 200 bytes) and status, **never its arguments or results**. A call the transcript never ended reads `running` while the turn is the latest, and `failed` once a later prompt has started (the turn was abandoned), as `activity.history` does after an interruption. A Copilot `session.error` that ends the main agent's turn (the ones live reads as `session.attention`, #841) fails it at once, as live does (#857) |
| `delegate` | [DelegateEvent](#delegateevent)? | `delegate`: one of the main agent's own delegates starting or reporting back (#661) |
| `question` | [Question](v1-sessions.md#question)? | `question`: a question or an approval asked in this turn, exactly as `session.question` carried it while it waited (its `message` at most 8 KiB, the same budget rules), with `answerAtMachine` as it was. Never offered for answering again: a client draws it read-only (H4). A part whose question can't be read (Malformed records rule 3) has no `question`, and a client skips it |
| `outcome` | `"answered"` \| `"approved"` \| `"denied"` \| `"cancelled"` \| `"unknown"`? | **Strict (security).** `question` only. `answered`: a form question got an answer. `approved` and `denied`: an approval's decision, as the agent recorded it. `cancelled`: the turn ended or was interrupted with the question unanswered. `unknown`: in the **latest turn only**, the transcript does not say yet, or it still waits (the question is also `session.question` then); in an earlier turn every question still without an outcome is `cancelled`, since another prompt has started. An unknown value reads as `unknown`, never as `approved` |
| `answer` | string? | `question` with `outcome` `answered`: what the agent recorded as the answer, as plain text, at most **2 KiB**, the start kept. A form's fields are written one per line, `name: value`. Absent when the agent's record has none |
| `answeredAt` | time? | When the outcome was recorded |
| `plan` | [PlanEntry](#planentry)[]? | `plan`: the agent's latest plan in this turn, its entries in order (#8288 row 16). A turn has at most one: each plan update replaces it whole, never adds to it, and the part keeps its first `at`. Only a headless session has one today |

Response and reasoning parts are **the main agent's own**, never a delegate's: a delegate's words
are in its own inspector (`session.get { id, agent }`), and the history never repeats them as the
main agent's. A delegate's tool calls are likewise not in the main agent's turn. A delegate's
**question or approval** is, with `question.agent` naming it, as `session.question` does.

#### PlanEntry

| Field | Type | Notes |
|---|---|---|
| `content` | string | What the step is, at most **512 bytes**, the start kept (the part's `truncated` set) |
| `priority` | `"high"` \| `"medium"` \| `"low"` \| `"unknown"`? | As the agent gave it; a value the host doesn't know is sent as `unknown`, and a value a client doesn't know reads as `unknown` |
| `status` | `"pending"` \| `"inProgress"` \| `"completed"` \| `"unknown"`? | As the agent gave it (ACP's `in_progress` is `inProgress`); a value the host doesn't know is sent as `unknown`, and a value a client doesn't know reads as `unknown` |

A client that doesn't draw plans skips the part by its kind, as any part it doesn't know.

#### DelegateEvent

| Field | Type | Notes |
|---|---|---|
| `agent` | string | **Strict (identity).** The delegate's id, as in `subagents` |
| `event` | `"started"` \| `"reported"` | `started`: the main agent started it. `reported`: it ended a run and its result reached the main agent (#661: "reported back"). A client skips an event it doesn't know |
| `name` | string? | Its name, cleaned as `Subagent.name` is. Absent when the host did not read its start in this page and the session no longer lists it; a client takes it from the start it holds, or shows "a delegate" |
| `kind` | `"background"` \| `"task"`? | With `started` |
| `outcome` | `"done"` \| `"failed"`? | With `reported`: how the run ended |

Only the main agent's own delegates are listed (a nested delegate's events are its parent's, in its
inspector), as #661 decided. ui.md §6.4 D1–D4 say how a client places, merges and folds them.

### Caps

Every turn as sent fits **40 KiB** of JSON (`HistoryBudget.Fit` in C#, measured as
[Session budget](v1-sessions.md#session-budget) measures), so a page of at least one always fits
the 48 KiB message. A page holds the newest turns before `before` that fit 48 KiB with its
envelope, up to `limit`.

| What | Limit | Kept |
|---|---|---|
| `limit` | 1–50, default 20 | |
| Turns served | the newest **500** of the session | Past them, `start.limited` |
| `prompt.text` | 8 KiB | the start |
| A `response` part's `text` | 16 KiB | the end |
| A `reasoning` part's `text` | 4 KiB | the end |
| `tool` parts in a turn | the latest 50 | the rest counted in `partsMore` |
| `delegate` parts in a turn | the latest 50 | |
| A `plan` part's entries | the first 50 | `truncated` set |
| `question` parts in a turn | the latest 20 | |
| `response` and `reasoning` parts in a turn | the latest 50 of each | |
| `answer` | 2 KiB | the start |
| `before` | 256 bytes | |
| `unavailable` | 256 bytes | |

A turn still over 40 KiB is trimmed in this order, each step only until it fits, counting every
part left out in `partsMore` and setting `truncated`:

1. `tool` parts, oldest first.
2. `reasoning` parts, oldest first.
3. `response` parts but the last, oldest first.
4. `delegate` parts, oldest first.
5. The `plan` part.
6. Each `question`'s `message` to its first 2 KiB (`question.truncated` set), then its `fields`,
   as Session budget steps 10 and 11 do, then `answer`.
7. The last `response` to its last 4 KiB.
8. `prompt.text` to its first 2 KiB.
9. Should a turn still not fit (only a pathological number of ids and flags could do that), parts
   from the oldest on.

Never trimmed: ids, times, `from`, `label`, `outcome`, flags. A turn's budget is the session
budget's, so a turn never carries more of any one text than `activity` carries of it, except
the prompt (8 KiB here, 2 KiB in `activity.userMessage`; [Security](#security-and-authorization)).

A question field's `default` nested more than 32 levels deep is left out before its turn is
measured, `question.truncated` and `answerAtMachine` set: a record is read up to 256 levels deep,
but a message is written at most 64 deep, and a default sits about ten levels into a page. A turn
that still could not be written would be `unreadable` in its place, never the page's failure.

**Reading is bounded too**, so a request costs a host a bounded amount whatever a transcript
holds. A host reads at most 256 MiB of transcript backwards per request, finding the end of the
last whole line included (a line still being written that is longer than that leaves nothing to
page, `start.limited` and `partial`). Going back it searches every line whole for the bytes a
turn's record carries (`"user.message"` for Copilot, `"user"` and no tool-result block, `"type":"tool_result"`, for Claude,
`"user_message"` or `"UserMessage"` for Codex: only ever JSON tokens, never text inside a string)
and parses as JSON only the lines that carry them, wherever in the line the writer put them. It
parses at most 32 MiB per request: what it reads of the transcript's first records (the start's time, and whether the oldest turn found is the first) and every line it parses looking for prompts, whether or not it starts a turn, count first, and it stops adding older
turns there, at least one. If it runs out before finding any prompt (after the first line it examines, which is always read), the page has no turns, `start.limited` and `partial`. It parses at most 8 MiB of any one turn (a longer turn is read from
its prompt and its **last** 8 MiB, `truncated` set, and what it skipped counted in neither
`parts` nor `partsMore`). A turn whose prompt is more than 256 MiB before the cursor ends the
history there, with `start.limited`. A transcript line longer than 32 MiB is not read, as the tail
does not; one whose first 4 KiB carry a turn's bytes is an `unreadable` turn, which is all the
live parser can see of it too. Within a turn, a delegate's end withdraws the questions of the
synchronous delegates below it, passing over at most 262,144 of them in the turn (64 times the
4,096 delegates a read keeps); past that, an end withdraws only its own delegate's questions and
the turn is `truncated`. The `pattern`s of every `ask_user` one request reads share one 250 ms,
the time one live `ask_user`'s patterns share: past it a pattern is one the host cannot check, so
its question is answered at the machine, as live. A request that is cancelled stops between
records rather than finishing its page. A host reads at most two pages at once; a further request waits
its turn.

The worst case for one request, every budget spent: it **parses** at most 72 MiB, the 32 MiB above
plus the one line it always examines (at most 32 MiB) and the one turn it always builds (at most
8 MiB). Its **memory** is bounded by the same ceilings, not by one line: the line being read (a
buffer that can grow to about twice the 32 MiB line limit), each record's parsed document while it is
read, and the turns it builds, whose transcript (at most 40 MiB) becomes text of up to about twice
that before the page is cut to its caps. It **reads** at most 256 MiB back from
the cursor or the end looking for prompts, plus one 1 MiB chunk; 64 MiB forward from the start
twice (the start's time, and whether the oldest turn found is the first); 256 MiB forward from a
`before` to find its line's end, and that line (at most 32 MiB) to check its id; and the turns it
builds (at most 40 MiB, by the parsing budget). Each is a fixed ceiling, whatever the transcript
holds.

### The cursor

`before` is **opaque and host-issued**. A client stores it and sends it back unchanged with the
same session's id; it never parses, builds or compares one.

A host makes it from where the page's oldest turn starts in the transcript, that turn's id, how
many turns have been served before it, the last whole line seen, and a fingerprint of the
transcript's first record, and
seals it with an HMAC-SHA256 under a key the host keeps in its profile folder
(`history-cursor.key`: 32 random bytes, made once). So it is the same after the host restarts, and
it stays good as the transcript grows while it remains within the current newest 500 turns.
Nothing in it names a path. A client cannot make one that
reads anything but the turns it could page to, nor skip the 500-turn limit. A host that cannot keep
the key uses one for its run only, and its cursors are then stale after a restart.

A host checks every cursor before using it: its MAC, its session, the transcript's fingerprint,
and that the record where it says the turn starts is still that turn's prompt. Any of those
failing (forged, cut, another session's or another host's, a transcript replaced or rewritten, a
key the host has lost) is `{ "stale": true }`, never a page from somewhere else. The host counts
new prompts since the cursor was issued against the same read budgets; if it cannot complete that
check or no older turn remains within the current window, it returns stale. Cursors from the older
format without a last-whole-line position are stale too.

## Live turns and history

`activity` carries turn identity and optional reply identity:

| Field | Type | Notes |
|---|---|---|
| `turn` | string? | **New (#292).** The id of the latest turn: the one `userMessage`, `reasoning`, `currentTool` and `question` belong to. The same id `session.history` gives that turn. Absent before the first prompt, when the host could not read where the latest turn began (a transcript longer than it reads at first sight), and after a record that may have started a turn but could not be read (not JSON, or a line longer than the host reads), until the next prompt it can read: history shows that turn as `unreadable`. Never trimmed by the session budget |
| `responseTurn` | string? | **New (#292).** The id of the turn the main agent's own latest reply was written in: `own.response` when `source.response` names a delegate, else `response`. It is `turn` once the latest turn has replied; until then the reply still showing is an earlier turn's, as today's clients show it. Absent with no such reply, or when the host does not know its turn. Never trimmed |
| `responseId` | string? | Optional (#2667, #3649), Copilot and unambiguous Claude/Codex replies: the main reply's response-part id in `responseTurn`. It is derived from the assistant record's identity and response part index, exactly as history derives it. Different ids are distinct replies, even with equal text; updates to one id replace only that streaming slot |
| `responseRef` | string? | Optional (#4245), Claude: which reply the latest main reply is, as an opaque token (equality only), present whether or not `responseId` is; a 16-character base64url hash of the message identity, or of the record when no message identity is present, independent of history-part counting. A random 32-character hex token is used when neither identity is available. See `responseRef` in [v1-sessions.md](v1-sessions.md) |

**Reply retention (#2667; owner-approved 14:34 PT Nov 21, 2026).** Distinct history
response-part ids are the source of truth within a turn. Clients retain them in order
and render all replies in the current turn, not just the latest live text. A live
`responseId` is one streaming slot; a page replaces it by the same part id, without a
second copy. Clients must not infer message boundaries from text prefixes. The
existing text/count caps still apply. If `responseId` is absent, the legacy
single-live-reply fallback is unchanged; older hosts omit it. A client applies it to an id-less last part only: a reply with no
id that follows an identified one starts a new part and never rewrites that one (#3649).
When the host cannot say which part a reply is, it sends no id, and two such replies in a row would be one live slot, the second rewriting the first (#4245). So a host sends
`responseRef`, an opaque token that differs for each reply and is the same for updates of one: a client with no id starts a new live part when it differs from the one the last live part
was made under, and updates in place when it is the same. That is the host saying a reply is new, not the client inferring it from text. With no `responseRef` the legacy
single-slot fallback is unchanged.
Older clients ignore the optional field and continue reading `response`/`own.response`.
Codex can revise the same identified slot after a full history page: a part's time
and non-truncated text are not completion markers. Clients accept newer live
revisions, reject older or truncated snapshots that would regress a full reply,
and preserve each revised item received while a history request was in flight,
including when a later item is unchanged. Rejected replies do not freeze tool or
reasoning updates. Accepted partial snapshots also set the freshness floor;
completeness-only updates are item revisions. Codex validates scope on every decoded record,
including non-replies; conflicting or ambiguous metadata disables correlation
until a readable prompt. A native turn first appearing after items were identified
without native scope cannot authenticate those earlier items retroactively.
Once established, omitted optional native metadata alone does not change scope;
only exact item IDs correlate within the still-known readable prompt.
Legacy text dedup counts currently retained texts only.
Claude keeps the first part id across contiguous blocks with the same message id;
a marked delegate notice breaks that continuity, even when live ignores its stale run.
Text after a tool or question in the same record keeps its identity: the index counts those
parts as history does, once per call id in the readable turn. Composite legacy text (one message's
text blocks split by a thinking block, a tool or a delivered notice, shown live as one reply whose text
grows) keeps the id its FIRST part had, which does not change as it grows (#3649: with no id a client
rewrote the last reply's part, so a Chief's briefing was replaced); history then shows the parts. A
composite that crosses a turn, or whose first part had no id, has none. It omits identity for duplicate
records, an unreadable record, a turn whose prompt was not read, or more than 4,096 assistant records
in a turn. A window that opens
inside a turn whose prompt was read (a long turn) keeps identity for each text record whose message
id first appears in the window, because the id is the record's hash and its index in that record,
which unread earlier records cannot change. History skips a repeated tool call without a part, so
the doubt stays open through tool-only records until the first record with text or thinking: every
message seen up to and including that record may continue an earlier response, and those messages,
and text after a tool in the same record, stay without identity. An unreadable record (a complete line that is
not valid JSON, or one over the line cap) opens the same doubt, since it may have held text of a message that
continues after it: the first message after it has no identity and the replies after that keep theirs (#3649;
a client rewrites the last reply's part for a reply with no identity), except that an unreadable record that
may start a turn leaves the turn unknown. A readable new prompt
reestablishes identity; text never supplies an id.
Codex joins only explicit nonempty, exact assistant-item ids within a readable turn, keeping
the first record's part id across both streams and updates. Distinct ids retain equal
text replies. Missing ids, flat events and `last_agent_message` never inherit identity;
conflicting or malformed native turn ids, duplicate identity fields, unread/skimmed/skipped beginnings,
or more than 4,096 item ids omit it until a readable prompt. Neither text, time nor
record order correlates unidentified records. Legacy text dedup remains unchanged.
History seeds correlation from validated prompt/native-turn fields and invalidates it
on `task_started`, unreadable/nonobject records and dropped lines too:
unknown identity never updates an earlier response by item id.
These are history identities, not delivery sender identities; [message delivery](../message-delivery.md)
remains the canonical delivery design, without routing or authentication changes.

**The dedup key is the turn id**, within a session. Part ids dedupe within a turn. A client holds
a session's turns in the order the host gave them, keyed by id:

1. **Opening a session** (H2): it subscribes as now, then asks `session.history` without
   `before`. The newest page's last turn is normally `activity.turn`.
2. **Drawing the latest turn:** the turn whose id is `activity.turn` is drawn from the live
   session: `activity` and `question` say its prompt, reasoning and Now line, as today, and its
   parts from the page (tools, delegate events, resolved questions) are drawn with them. Its reply
   is the main agent's live reply only when `responseTurn` equals `turn`; otherwise the latest turn
   has not replied yet, and the reply showing belongs to the turn `responseTurn` names, never under
   the new prompt. Reasoning is drawn only when `source.reasoning` is absent (a delegate's thinking
   is its own). A live field wins over the same field from a page, being newer.
3. **A new turn:** when `activity.turn` changes to an id the client does not hold, the turn goes
   after every turn it holds. It never goes between them: the host never starts a turn before one
   it has served.
4. **Finishing the old one:** the turn that was latest keeps what it was drawn with. A client that
   wants it whole (its tools and delegate events) asks for the newest page again, without
   `before`; each turn on it whose id it holds **replaces that turn in place**, and nothing moves.
5. **Loading earlier** (H1): `before` from the oldest page it holds; the turns go above the oldest
   it holds, in the page's order. One whose id it already holds replaces it in place.
6. **A stale cursor or a restart:** ids are stable, so asking again without `before` and merging by
   id draws each turn once.

`activity.turn` is absent in a host without history and before a session's first prompt. A client
then draws the live exchange after the history it holds, as the newest, and merges it with the
newest page once `turn` appears.

## Where a host gets each part

From the same transcript `activity` comes from ([v1-sessions.md](v1-sessions.md#where-a-host-gets-each-field)),
by the same readers' rules, so a turn's prompt is exactly what `activity.userMessage` was while the
turn was the latest, with the same `from`.

| | Copilot `events.jsonl` | Claude `<id>.jsonl` | Codex rollout |
|---|---|---|---|
| A turn starts | `user.message` of the main agent (no `agentId`) with text, whose `data.source` is not `memory`, `system` or `skill-…`. `from` and `label` from `data.source` (#489) | A `user` entry, not a sidechain's, meta or a compaction summary, with text and no `tool_result`, that is not a task notification Claude marked as one or "[Request interrupted by user…]"; **or the person's message sent while it worked (owner-approved CHANGE, P1 Nov 22):** an `attachment` entry, not a sidechain's, with `attachment.type` `queued_command`, `origin.kind` `human` and `commandMode` `prompt`, whose `attachment.prompt` is the text. It starts a turn at its place in the transcript, as `activity.userMessage` takes it; a notice's attachment (`origin.kind` `task-notification`) never does | `event_msg` `user_message`, or `item_completed` `UserMessage`, with text |
| `response` | `assistant.message` `content`, main agent's, the CLI's turn-error notice shown as `activity.response` shows it: the host's sentence for the error its turn ended with, none of its words (#846) | `assistant` `text` blocks | `agent_message`; `item_completed` `AgentMessage`; an assistant `message` response item; `task_complete`'s `last_agent_message`. Codex writes a reply in more than one of these: the same text is one part |
| `reasoning` | `assistant.message` `reasoningText`, main agent's | `thinking` blocks | `agent_reasoning`; a `reasoning` response item's `summary`; `Reasoning` `summary_text` (only when the user asked for summaries); one part per summary, the same text once |
| `tool` | `tool.execution_start` and `_complete`, main agent's | `tool_use`, ended by its `tool_result` | `exec_command_*`, `patch_apply_*`, `mcp_tool_call_*`, `CommandExecution`, function, custom, shell and web search calls |
| `question` (form) | `ask_user`'s `tool.execution_start`, a delegate's too (with its `agent`, as live; the delegate's call is no `tool` part); `answered` at `human_response.recorded` (its content is the `answer`) or the call's end; `cancelled` when the delegate asking aborts, shuts down or fails, or its synchronous `task` call returns, or any of these ends a synchronous delegate it was started by (as far up as a background one), as live; a main agent's also at once on a `session.error` that ends the main agent's turn (#857) | `AskUserQuestion`'s `tool_use`; `answered` at its `tool_result` (its text is the `answer`) | none: Codex asks nothing as a form |
| `question` (approval) | `permission.requested`; `approved` or `denied` from `permission.completed`'s `result.kind`; `cancelled` as a form question's, for a delegate's; a main agent's left with no `permission.completed` stays `unknown` in the latest turn, as it stays pending live, and is `cancelled` once a later prompt starts, or at once on a `session.error` that ends the main agent's turn, which live removes it on (#857); a delegate's stays `unknown` then, as it stays pending live | not in the transcript (agent-ha-bridge's hook only): none | `exec_approval_request`, `apply_patch_approval_request`, always `answerAtMachine`; `approved` when the call then starts, else `unknown` in the latest turn and `cancelled` in an earlier one |
| `delegate` `started` | `subagent.started` with no parent, named as the session names it, else from its `task` call; not one whose `task` call a delegate made (a nested delegate's start may name its parent only by that call's stamp) | an `Agent` call's `tool_result` with `async_launched` | `CollabAgentToolCall` `spawn_agent` the session itself called |
| `delegate` `reported` | `subagent.completed` (`done`), `subagent.failed` (`failed`), or an `agent_idle` notification (`done`) | a task notification Claude marked as one | a `subagent_notification` that says it completed (`done`), errored or was interrupted (`failed`), or the session's own multi-agent call (a wait) returning that state |
| The start | the first record's time | the first record's time | `session_meta`'s time |

**A headless session** (one a keeper runs over ACP, inbox-contract §11.4a, #8288 row 16) is read from its keeper's transcript, `inbox/transcripts/<id>.json` beside the store, not the table above: `user_message_chunk` starts a turn (`scheduled` when the keeper itself started it), `agent_message_chunk` is `response`, `agent_thought_chunk` is `reasoning`, and a `tool_call` with its `tool_call_update`s is one `tool` part by `toolCallId` (its `kind` as the name, its `rawInput.description` as the summary, #10499; its `title`, the command, is never kept), and a `plan` is the turn's one `plan` part, which each later `plan` replaces. The running turn is served as it goes, marked `running`; the keeper writes it whole at each turn's end, keeping the newest turns these limits allow. A turn's id comes from its position in the session and its prompt, so it is the same after a resume. It is not the id `activity.turn` gives the same turn, so the newest page's last turn also says that one as `liveId` when its prompt is activity's (its line endings and ends aside, or its start where either was cut to its limit) and no turn on the page already has it (#10386). That turn's `response` parts then have the ids `activity` gives the turn's replies, in order, the latest named only when it takes `activity`'s whole words (the main agent's own, as the card draws them), which are not cut, so a client holds each reply once and tells two of the same words apart; not when the keeper has more replies than `activity` has named or has dropped parts (#10719). The page then holds as many of its newest turns as fit, as any page does. A load's replay rebuilds the turns it covers rather than adding to them, and never drops saved turns older than its first (a compacted session replays less). A replay merges into a saved turn only when its prompt and text match that turn alone (the replayed text may have grown), and the matched turn keeps its id. A replay carries no sender: a replayed prompt keeps the `from` saved for it, and one never saved is `other`, never the person's. A steer the keeper injects into a running turn is kept as its own turn after the turn it went into, served while that turn runs, and holds what the turn said after it was admitted, told by order, not time, and kept across a replay of the turn (as `activity` starts its next turn there), so the steer's reply is drawn once, under it (#10386). A steer is `kind` `notification` with its sender's `from`, except the person's own (typed while the turn ran), which is `user` with no `from`. Activity's prompt is the keeper's when it differs only by the `[Resource link: <uri>]` lines Copilot's record adds at its end, one for each file sent with it. A running turn is capped at the kept limit too. A headless session with no transcript yet reads as above.

A delegate is reported **once per run within a turn**, as the live list counts runs: a message to
it (Copilot's stamped `user.message`, Codex's `send_input`, `resume_agent`, `send_message` or
`followup_task`) starts another run. Claude says a run's end only by its notice, so a turn reports
each different notice once (its `<usage>` aside, since Claude fires a run's notice again,
sometimes hours later, and live takes it once), and for a delegate whose start is in the turn no
more than one for each run the turn can hold: one for the run its start began, and one more for
each `SendMessage` to the delegate, even while a run is going or its notice is still to come (a
message can wake it after one run stopped and before that run's notice is delivered, and the next
notice then ends the run it started). A turn cannot see how many runs began before it (a message
in an earlier turn can leave two notices to land in this one), so for a delegate started earlier
it drops only repeated notices (#830). A notice fired again in a later turn is reported again
there: a turn cannot tell it from one in an earlier turn, so here history does not match live. A run's end
said by the run itself (a completion, a failure, a Codex wait) and then by a notice in the same turn is one report: the
notice is spent on that run, never on one a message has started since. Each turn decides its
reports from its own records alone, so **a turn reads the same whatever page it is on**: a run's end
said in one turn and the notice the main agent took in a later turn is reported in each, as each
turn heard it. Reports are for the main agent's own delegates that this read saw start, or that
the session still knows (not only those `subagents` lists, which is capped at 20), named as the
session names them where it does.

A question still waiting is in its turn with `outcome` `unknown`, and is also `session.question`,
which is the one a client answers (§5.3's answer guard, #491). A question whose turn ended without
an answer (the user interrupted, the session shut down, another prompt started) is `cancelled`.

**Transcripts a host can't read** are reported, never shown as an empty history: no transcript
yet, or one that can't be found, is `unavailable` ("this session's transcript can't be found"); one
that can't be opened or read part-way is `unavailable` ("this session's transcript can't be read");
a line in a turn that isn't JSON is skipped and the turn marked `truncated`, and a turn-starting
line that isn't is an `unreadable` turn with `partial` on its page. Live `activity.turn` is then
absent until the next prompt the host can read, so nothing after that line is drawn under the
prompt before it. A record that is JSON but that the host does not use (an event type it does not
know, or one whose fields are missing or of another type) adds nothing to its turn and does not
mark it, as live ignores it; only a line that can't be read at all marks the turn `truncated`.

Half a surrogate pair escaped in a record (`"\uD800"`, as Node writes when it cuts a tool's
output mid-emoji), and bytes that are not UTF-8, are read as the replacement character (U+FFFD),
live and here alike, so the record and everything it carries is kept; a turn's id is still hashed
from the bytes as written.

## Security and authorization

* **Who gets it.** Exactly the principals that may read this session's content today **as a
  person**: a person's paired devices through the relay (role `person`), and the Slipgates app
  and the user's other non-agent processes on the local pipe, as `session.get`. **Not** an agent
  on the pipe (CallerGuard's `Agent`): it is refused (`refused: … reading a session's history is
  for the person …`), and its hello omits `sessions.history`, until agents have a principal of
  their own (design §5.5, #45). An agent can read the latest exchange today; a whole past
  conversation of every session on the machine, including words the person pasted into other
  sessions, is more than it needs. Not a `host` peer (another machine), and not a `service` peer.
* **Only in enforcing mode.** The relay roles above are checked only with
  [`permissions.trustedPeers`](../host-config.md#trusted-peers-disposable-host-foundation) on. With
  it off (the default, legacy mode) the host checks no remote peer's role for any op, so every
  peer the relay connects may call `session.history`, as it may every other op, and its hello is
  not shaped by role: "a person's devices only" holds in enforcing mode alone. That was so before
  history. The local pipe's refusal of an agent does not depend on it.
* **Home Assistant.** The HA connector (`service` role) gets **no history**: `session.history` is
  not among the reads its role allows, a `service` peer's hello never lists `sessions.history`, and
  the [connector read profile](connector-read.md) (`hello`, `sessions.list`, `session.get`,
  `sessions.subscribe`) is unchanged. (Its recording, taken from a host without pinned peers, shows
  the capability in `hello`, as it shows `sessions.patch`; the profile uses neither.) It keeps what
  it has today: the latest exchange in `activity` (with `activity.turn` and `responseTurn`, which it may ignore), the
  question, and the counts.
* **Nothing new in kind.** History is `activity` applied to earlier turns: prompts, the main
  agent's responses and reasoning, tool names and one-line summaries, questions and approvals as
  `session.question` showed them, delegate names. Never tool arguments or results, file contents,
  attachments or blobs (an attachment's file is never read; the prompt's text is what the agent
  received), delegates' own words, hook or usage records, paths of transcripts, or anything from
  another session. Approvals keep `CopilotPermission`'s rendering, drawn as written and escaped.
  The prompt is the one text longer than in `activity` (8 KiB, not 2 KiB), to the same principals.
  A text `activity` redacts is redacted alike here: Copilot's turn-error notice is read through
  the same function for both, with the error its own turn read, so it shows the host's sentence
  for that error and none of the notice's words (#846).
* **Relay.** The op rides the existing end-to-end channel, so the relay sees only its size. Its
  request is at most 512 bytes and its result one message (at most 48 KiB of JSON, deflated when
  both sides offer it), so it needs no new frame kind or limit. A page costs a host at most the
  reading budget above; a client asks for the next page only as the reader scrolls (H1).
* **Read-only.** A history request types nothing, approves nothing and changes no session. The
  questions it carries are never answerable from it: `session.answer` still answers only
  `session.question`, by its id.

### Replies

So a reader can tell that it holds the agent's newest reply (#9100), a host listing
`sessions.history.replies` adds these fields to a page when the request has `"replies": true` and
no `before`. It adds none to any other page, so a client that does not ask never sees them.

| Field | Notes |
|---|---|
| `replyCount` | The main agent's messages with words in the session, each one a `response` part. A message that only calls tools is not counted |
| `lastReply` | The id of the newest such message's transcript record. Each of its `response` parts has an `id` starting with this value followed by `.`, whatever page the reader holds |
| `lastReplyTurn` | The `id` of the turn on this page holding that message. Absent when none does, because the message is older than the page |

All three are absent until the host has read the session's whole transcript once since it
started. A later read that cannot get through the whole transcript leaves the last whole read's
values in place. The host keeps no reply text for this. Today only Copilot sessions report replies.

## Versioning

* New: the `sessions.history` capability, the `session.history` op, `activity.turn` and `activity.responseTurn`, and the
  records above. Hosts never remove or rename a field within v1.
* An older client never sends the op, and ignores `activity.turn` and `responseTurn`.
* An older host does not list the capability; a client sending the op anyway gets `unknown op`.
* Later: `sessions.history.replies`, the request's `replies` and the page's `replyCount`, `lastReply` and
  `lastReplyTurn` (#9100). An older host ignores `replies`; a client that does not send it gets
  pages as before.
* New part kinds, delegate events or outcomes may be added; a client skips a part or event it
  doesn't know and reads an unknown outcome as `unknown`.

## Shared vectors

[vectors/history.json](vectors/history.json): the request (with and without a cursor, the
limits, malformed ones refused), a page (paging, the start of a session, the 500-turn limit, an
empty history, a partial page with an unreadable and a truncated turn), each part kind, `from`
attribution (and a `from` that refuses its turn), questions and approvals with each outcome,
delegate events, and the `missing`, `stale` and `unavailable` results. `activity.turn` and `responseTurn` are in
[vectors/sessions.json](vectors/sessions.json). C# replays them in `ProtocolVectorTests`, and the
PWA in `pwa/test/unit/protocol-vectors.test.mjs` (the request is checked and built through
`HostClient.history`, the page and its records read by `pwa/js/history.js`).

## Open questions

Recommended defaults, in force until the owner decides otherwise:

1. **Agents on the pipe.** Recommended: refused, as above, until #45 gives agents a principal.
   Alternative: as `session.get`. *Raised to the coordinator.*
2. **Prompt length.** Recommended: 8 KiB, the start kept (p99 of prompts is 7.4 KB). Alternative:
   2 KiB, as `activity.userMessage`, cutting about one prompt in ten.
3. **Older than 500 turns.** Recommended: the host stops at 500 (`start.limited`), matching what a
   client keeps (H3). No session measured had more than 486.
